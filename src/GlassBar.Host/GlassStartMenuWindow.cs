using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using GlassBar.Core.Config;
using GlassBar.Core.DesignSystem;
using GlassBar.Core.Models;
using GlassBar.Rendering;
using GlassBar.Shell;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace GlassBar.Host;

/// <summary>
/// Harmonized Windows 11-inspired Start Menu featuring:
/// - Unified smoked-acrylic / satin-alabaster surface matching Control Center &amp; all GlassBar popups
/// - Top Spotlight search bar with live app + 60+ Windows Settings search and 144Hz gliding caret
/// - Windows 11 25H2-style App Category Folder Cards (3 direct-launch icons + 2x2 mini-cluster to expand each group)
/// - Clean harmonized Settings &amp; Quick Controls strip below the app groups
/// - Bottom profile &amp; action bar (user avatar, settings, all-apps toggle, inline power popover)
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 26f;
    private const float CardW = 668f;
    private const float CardH = 670f;
    private const float OuterRadius = 22f;

    private const float SearchX = 20f;
    private const float SearchY = 20f;
    private const float SearchW = CardW - 40f;
    private const float SearchH = 46f;
    private const float SearchRadius = 14f;

    private const float HeaderY = 80f;
    private const float GroupsTop = 112f;
    private const float SettingsHeaderY = 486f;
    private const float SettingsRowY = 514f;
    private const float FooterH = 62f;
    private const float FooterY = CardH - FooterH; // 608
    private const float FullAppsBottom = FooterY - 12f; // 596

    private const int AllAppsCols = 6;
    private const float GridPadX = 20f;
    private const float AllAppsCellW = (CardW - GridPadX * 2f) / AllAppsCols;
    private const float AllAppsCellH = 88f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private GlassTheme _theme;
    private readonly float _dpiScale;

    private readonly PinnedAppsStore _pinnedStore;
    private readonly StartFavoritesStore _favoritesStore;
    private readonly PinnedAppIconService _iconService;
    private readonly string _networkStatus;
    private readonly string _audioStatus;
    private readonly string _brightnessStatus;
    private readonly Action _onOpenSettings;
    private readonly Action _onOpenControls;
    private readonly Action _onOpenNetwork;
    private readonly Action _onOpenBrightness;
    private readonly Action _onOpenAudio;
    private readonly Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> _onShowItemContextMenu;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private sealed record DisplayedEntry(StartMenuAppItem? App, WindowsSettingSearchItem? Setting)
    {
        public string DisplayName => App?.Name ?? Setting!.Title;
        public bool IsSetting => Setting is not null;
    }

    private sealed record AppCategoryGroup(string Name, List<StartMenuAppItem> Apps);

    private readonly IReadOnlyList<StartMenuAppItem> _allApps;
    private List<AppCategoryGroup> _categoryGroups = [];
    private List<DisplayedEntry> _displayedItems = [];

    private bool _showAllApps;
    private AppCategoryGroup? _expandedGroup;
    private bool _powerMenuOpen;
    private string _searchQuery = string.Empty;
    private float _scrollOffset;
    private float _targetScrollOffset;
    private float _maxScroll;

    // 144Hz animation state
    private const nuint CaretTimerId = 9001;
    private readonly HighResFramePacer _framePacer;
    private volatile bool _animActive;
    private long _lastAnimTicks;

    private float _contentTransitionElapsed = 0.24f;
    private int _transitionDir = 1;
    private float _powerMenuAnim;
    private float _scrollBarAlpha = 0.35f;
    private bool _caretVisible = true;
    private float _caretAlpha = 0.92f;
    private float _caretOffsetDip;
    private float _targetCaretOffsetDip;
    private readonly Dictionary<string, float> _btnHover = new(StringComparer.Ordinal);
    private string? _hoveredId;
    private string? _pressedId;
    private float _pressSquish;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(string Id, RectangleF Rect, Action OnClick, StartMenuAppItem? App, WindowsSettingSearchItem? Setting)> _hits = [];

    private readonly IDWriteTextFormat _searchFont;
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _groupLabelFont;
    private readonly IDWriteTextFormat _itemNameFont;
    private readonly IDWriteTextFormat _optionTitleFont;
    private readonly IDWriteTextFormat _optionSubFont;
    private readonly IDWriteTextFormat _footerUserFont;
    private readonly IDWriteTextFormat _badgeFont;

    public nint Hwnd { get; }
    public bool SuppressAutoClose { get; set; }

    private bool IsDark => _theme.IsDark;

    public GlassStartMenuWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int dockTopY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        GlassBarSettings settings,
        PinnedAppsStore pinnedStore,
        StartFavoritesStore favoritesStore,
        PinnedAppIconService iconService,
        string networkStatus,
        string audioStatus,
        string brightnessStatus,
        Action onOpenSettings,
        Action onOpenControls,
        Action onOpenNetwork,
        Action onOpenBrightness,
        Action onOpenAudio,
        Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> onShowItemContextMenu,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _settings = settings;
        _dpiScale = monitor.ScaleFactor;
        _pinnedStore = pinnedStore;
        _favoritesStore = favoritesStore;
        _iconService = iconService;
        _networkStatus = networkStatus;
        _audioStatus = audioStatus;
        _brightnessStatus = brightnessStatus;
        _onOpenSettings = onOpenSettings;
        _onOpenControls = onOpenControls;
        _onOpenNetwork = onOpenNetwork;
        _onOpenBrightness = onOpenBrightness;
        _onOpenAudio = onOpenAudio;
        _onShowItemContextMenu = onShowItemContextMenu;
        _onClosed = onClosed;

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        BuildCategoryGroups();
        RebuildDisplayedApps();

        string font = theme.Typography.FontFamily;
        _searchFont = MakeFmt(_d2d, font, FontWeight.Normal, 15.6f);
        _sectionFont = MakeFmt(_d2d, font, FontWeight.SemiBold, 15.0f);
        _groupLabelFont = MakeFmt(_d2d, font, FontWeight.Medium, 13.4f);
        _itemNameFont = MakeFmt(_d2d, font, FontWeight.Normal, 12.6f);
        _optionTitleFont = MakeFmt(_d2d, font, FontWeight.Medium, 13.6f);
        _optionSubFont = MakeFmt(_d2d, font, FontWeight.Normal, 11.8f);
        _footerUserFont = MakeFmt(_d2d, font, FontWeight.Medium, 14.2f);
        _badgeFont = MakeFmt(_d2d, font, FontWeight.SemiBold, 12.8f);

        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int idealX = anchorScreenX - (int)MathF.Round((PadDip + 22f) * _dpiScale);
        int idealY = dockTopY - winH + padPx;

        int winX = Math.Clamp(idealX, monitor.Bounds.Left - padPx, monitor.Bounds.Right - winW + padPx);
        int winY = Math.Clamp(idealY, monitor.Bounds.Top - padPx, monitor.Bounds.Bottom - winH + padPx);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarStartMenu", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassStartMenuWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        // Unified harmonized smoked-acrylic / satin surface matching Control Center & all popups!
        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.14f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, CardW, CardH, OuterRadius, _dpiScale, animatePosition: false);

        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, monitor.RefreshRateHz, $"GlassStartMenu-{monitor.RefreshRateHz}Hz");
        HostWin32.SetTimer(Hwnd, CaretTimerId, 520, 0);

        TriggerContentTransition();
        Redraw();
        _card.PlayEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush glassBrush)
    {
        if (_disposed) return;
        _theme = theme;
        _card.UpdateGlassBrush(glassBrush);
        _card.ApplyTheme(theme);
        Redraw();
    }

    public void RefreshThemeLive()
    {
        if (_disposed) return;
        Redraw();
    }

    private static IDWriteTextFormat MakeFmt(Direct2DContext d2d, string font, FontWeight w, float size)
    {
        var f = d2d.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    private void BuildCategoryGroups()
    {
        // Combine pinned apps first (so user's key apps appear prominently as direct-launch icons!), then all installed apps
        var unified = new List<StartMenuAppItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pin in _pinnedStore.Items)
        {
            if (pin.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
                continue;
            if (seen.Add(pin.Name))
                unified.Add(new StartMenuAppItem(pin.Name, pin.ExecutablePath));
        }
        foreach (var app in _allApps)
        {
            if (seen.Add(app.Name))
                unified.Add(app);
        }

        var buckets = new Dictionary<string, List<StartMenuAppItem>>(StringComparer.Ordinal)
        {
            ["Navigateurs & IA"] = [],
            ["Création & Design"] = [],
            ["Développement"] = [],
            ["Bureautique"] = [],
            ["Jeux"] = [],
            ["Communication"] = [],
            ["Média & Audio"] = [],
            ["Système & Outils"] = []
        };

        foreach (var app in unified)
        {
            string cat = ClassifyApp(app.Name, app.LaunchPath);
            buckets[cat].Add(app);
        }

        // Keep up to 8 non-empty groups in balanced 4x2 square folder grid
        _categoryGroups = buckets
            .Where(kv => kv.Value.Count > 0)
            .Select(kv => new AppCategoryGroup(kv.Key, kv.Value))
            .Take(8)
            .ToList();
    }

    private static string ClassifyApp(string name, string path)
    {
        string n = $"{name} {path}".ToLowerInvariant();

        if (ContainsAny(n, "brave", "chrome", "edge", "firefox", "opera", "vivaldi", "arc", "comet", "chatgpt", "openai", "claude", "perplexity", "gemini"))
            return "Navigateurs & IA";

        if (ContainsAny(n, "figma", "photoshop", "illustrator", "premiere", "after effects", "indesign", "lightroom", "adobe", "davinci", "blender", "canva", "gimp", "inkscape", "krita", "obs", "affinity", "framer", "capcut", "sketch", "paint"))
            return "Création & Design";

        if (ContainsAny(n, "discord", "slack", "whatsapp", "telegram", "teams", "signal", "zoom", "messenger", "skype", "thunderbird", "mail", "courrier"))
            return "Communication";

        if (ContainsAny(n, "steam", "curseforge", "epic games", "riot", "valorant", "league", "battle.net", "ubisoft", "ea app", "ea fc", "fc 2", "fc2", "xbox", "minecraft", "twitch", "gog", "launcher", "game"))
            return "Jeux";

        if (ContainsAny(n, "spotify", "vlc", "music", "audio", "audacity", "peace", "voicemeeter", "itunes", "deezer", "tidal", "soundcloud", "plex", "mpv", "lecteur multimédia", "films", "photos"))
            return "Média & Audio";

        if (ContainsAny(n, "visual studio", "code", "antigravity", "cursor", "rider", "webstorm", "pycharm", "intellij", "github", "git", "terminal", "postman", "docker", "wsl", "powershell", "python", "node", "sdk"))
            return "Développement";

        if (ContainsAny(n, "notion", "obsidian", "word", "excel", "powerpoint", "onenote", "outlook", "libreoffice", "acrobat", "pdf", "bloc-notes", "notepad", "calculatrice", "calendrier", "office", "docs"))
            return "Bureautique";

        return "Système & Outils";
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        for (int i = 0; i < needles.Length; i++)
        {
            if (haystack.Contains(needles[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void RebuildDisplayedApps()
    {
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        if (searching)
        {
            string q = _searchQuery.Trim();
            var ranked = new List<(DisplayedEntry Entry, int Score)>();
            var seenNormNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var app in _allApps)
            {
                int score = WindowsSettingsCatalog.ScoreAppName(app.Name, q);
                if (score > 0)
                {
                    ranked.Add((new DisplayedEntry(app, null), score));
                    seenNormNames.Add(WindowsSettingsCatalog.NormalizeForSearch(app.Name));
                }
            }

            foreach (var match in WindowsSettingsCatalog.Search(q, maxResults: 18))
            {
                string normSettingTitle = WindowsSettingsCatalog.NormalizeForSearch(match.Item.Title);
                if (seenNormNames.Contains(normSettingTitle))
                    continue;
                ranked.Add((new DisplayedEntry(null, match.Item), match.Score));
            }

            _displayedItems = ranked
                .OrderByDescending(r => r.Score)
                .ThenBy(r => r.Entry.IsSetting)
                .ThenBy(r => r.Entry.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(r => r.Entry)
                .ToList();
        }
        else if (_expandedGroup is not null)
        {
            _displayedItems = _expandedGroup.Apps
                .Select(a => new DisplayedEntry(a, null))
                .ToList();
        }
        else if (_showAllApps)
        {
            _displayedItems = _allApps
                .Select(a => new DisplayedEntry(a, null))
                .ToList();
        }
        else
        {
            _displayedItems = [];
        }

        float viewH = FullAppsBottom - GroupsTop;
        int rows = (int)Math.Ceiling(_displayedItems.Count / (float)AllAppsCols);
        float contentH = rows * AllAppsCellH + 8f;
        _maxScroll = (searching || _showAllApps || _expandedGroup is not null) ? MathF.Max(0f, contentH - viewH) : 0f;
        _targetScrollOffset = Math.Clamp(_targetScrollOffset, 0f, _maxScroll);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
    }

    private void TriggerContentTransition(int dir = 1)
    {
        _transitionDir = dir;
        _contentTransitionElapsed = 0f;
        EnsureAnimRunning();
    }

    private void ResetCaretBlink()
    {
        _caretVisible = true;
        _caretAlpha = 0.92f;
        if (Hwnd != 0 && !_disposed)
            HostWin32.SetTimer(Hwnd, CaretTimerId, 520, 0);
    }

    private void EnsureAnimRunning()
    {
        if (_disposed || _animActive) return;
        _lastAnimTicks = Stopwatch.GetTimestamp();
        _animActive = true;
        _framePacer.Start();
    }

    private void StepAnimations()
    {
        if (_disposed) return;

        long now = Stopwatch.GetTimestamp();
        float dt = (float)((now - _lastAnimTicks) / (double)Stopwatch.Frequency);
        _lastAnimTicks = now;
        dt = Math.Clamp(dt, 0.001f, 0.05f);

        bool stillMoving = false;

        if (_contentTransitionElapsed < 0.24f)
        {
            _contentTransitionElapsed = MathF.Min(0.24f, _contentTransitionElapsed + dt);
            if (_contentTransitionElapsed < 0.24f)
                stillMoving = true;
        }

        float targetPwr = _powerMenuOpen ? 1f : 0f;
        float pwrDelta = targetPwr - _powerMenuAnim;
        if (MathF.Abs(pwrDelta) > 0.005f)
        {
            _powerMenuAnim += pwrDelta * (1f - MathF.Exp(-24f * dt));
            stillMoving = true;
        }
        else _powerMenuAnim = targetPwr;

        float scrollDelta = _targetScrollOffset - _scrollOffset;
        if (MathF.Abs(scrollDelta) > 0.12f)
        {
            _scrollOffset += scrollDelta * (1f - MathF.Exp(-16f * dt));
            _scrollBarAlpha += (1f - _scrollBarAlpha) * (1f - MathF.Exp(-14f * dt));
            stillMoving = true;
        }
        else
        {
            _scrollOffset = _targetScrollOffset;
            float targetSb = 0.35f;
            if (MathF.Abs(targetSb - _scrollBarAlpha) > 0.01f)
            {
                _scrollBarAlpha += (targetSb - _scrollBarAlpha) * (1f - MathF.Exp(-7f * dt));
                stillMoving = true;
            }
            else _scrollBarAlpha = targetSb;
        }

        float hoverFactor = 1f - MathF.Exp(-22f * dt);
        if (_hoveredId is not null && !_btnHover.ContainsKey(_hoveredId))
            _btnHover[_hoveredId] = 0f;

        if (_btnHover.Count > 0)
        {
            List<string>? toRemove = null;
            foreach (string key in _btnHover.Keys.ToList())
            {
                float target = key == _hoveredId ? 1f : 0f;
                float val = _btnHover[key];
                val += (target - val) * hoverFactor;
                if (MathF.Abs(target - val) > 0.005f)
                {
                    _btnHover[key] = val;
                    stillMoving = true;
                }
                else if (target == 0f) (toRemove ??= []).Add(key);
                else _btnHover[key] = 1f;
            }
            if (toRemove is not null)
                foreach (string k in toRemove) _btnHover.Remove(k);
        }

        float targetPress = _pressedId is not null ? 1f : 0f;
        if (MathF.Abs(targetPress - _pressSquish) > 0.008f)
        {
            _pressSquish += (targetPress - _pressSquish) * (1f - MathF.Exp(-26f * dt));
            stillMoving = true;
        }
        else _pressSquish = targetPress;

        float targetCaret = _caretVisible ? 0.92f : 0.14f;
        if (MathF.Abs(targetCaret - _caretAlpha) > 0.01f)
        {
            _caretAlpha += (targetCaret - _caretAlpha) * (1f - MathF.Exp(-14f * dt));
            stillMoving = true;
        }
        else _caretAlpha = targetCaret;

        if (MathF.Abs(_targetCaretOffsetDip - _caretOffsetDip) > 0.12f)
        {
            _caretOffsetDip += (_targetCaretOffsetDip - _caretOffsetDip) * (1f - MathF.Exp(-28f * dt));
            stillMoving = true;
        }
        else _caretOffsetDip = _targetCaretOffsetDip;

        if (!stillMoving)
        {
            _animActive = false;
            _framePacer.Stop();
        }

        Redraw();
    }

    private float GetHover(string id) => _btnHover.TryGetValue(id, out float v) ? v : (id == _hoveredId ? 1f : 0f);
    private static Color4 WithAlpha(Color4 c, float mult) => new(c.R, c.G, c.B, c.A * mult);

    private void Redraw()
    {
        if (_disposed) return;
        _hits.Clear();

        bool dark = IsDark;
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        Color4 primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.98f) : new Color4(0.08f, 0.09f, 0.12f, 0.96f);
        Color4 secondary = dark ? new Color4(0.70f, 0.74f, 0.81f, 0.78f) : new Color4(0.32f, 0.35f, 0.42f, 0.78f);
        Color4 accentBlue = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        Color4 softBlue = new(
            accentBlue.R + (1f - accentBlue.R) * 0.28f,
            accentBlue.G + (1f - accentBlue.G) * 0.28f,
            accentBlue.B + (1f - accentBlue.B) * 0.28f,
            1.0f);
        Color4 dividerCol = dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.08f);

        _card.Redraw((dc, w, h) =>
        {
            // 1. Top Search Pill
            DrawSearchBar(dc, dark, primary, secondary, accentBlue, searching);

            // 2. Section Header (Groupes / Catégorie / Toutes / Résultats)
            DrawSectionHeader(dc, dark, primary, secondary, accentBlue, searching);

            // 3. Body: Smooth 144Hz directional slide + fade between Category Folder Cards & Expanded/Search Grid!
            float transT = Math.Clamp(_contentTransitionElapsed / 0.24f, 0f, 1f);
            float transEase = 1f - MathF.Pow(1f - transT, 3f);
            bool animatingBody = transT < 0.998f;
            Matrix3x2 savedTransform = dc.Transform;

            if (animatingBody)
            {
                dc.PushLayer(new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0f, HeaderY, CardW, FooterY),
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = Math.Clamp(0.15f + 0.85f * transEase, 0f, 1f)
                }, null!);
                float slideX = (1f - transEase) * 26f * _transitionDir;
                dc.Transform = Matrix3x2.CreateTranslation(slideX, 0f) * savedTransform;
            }

            try
            {
                if (!searching && !_showAllApps && _expandedGroup is null)
                {
                    DrawCategoryFolderCards(dc, dark, primary, secondary, accentBlue);
                    DrawSettingsQuickStrip(dc, dark, primary, secondary, accentBlue, softBlue, dividerCol);
                }
                else
                {
                    DrawExpandedAppsGrid(dc, dark, primary, secondary, accentBlue, searching);
                }
            }
            finally
            {
                if (animatingBody)
                {
                    dc.Transform = savedTransform;
                    dc.PopLayer();
                }
            }

            // 4. Bottom Profile & Action Footer Bar
            DrawFooterBar(dc, dark, dividerCol, primary, secondary, accentBlue);

            // 5. Smooth 144Hz Animated Inline Power Popover
            if (_powerMenuAnim > 0.015f)
            {
                float pEase = Math.Clamp(_powerMenuAnim, 0f, 1f);
                Matrix3x2 pSaved = dc.Transform;
                dc.PushLayer(new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0f, 0f, CardW, CardH),
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = pEase
                }, null!);
                dc.Transform = Matrix3x2.CreateTranslation(0f, (1f - pEase) * 10f) * pSaved;
                try
                {
                    DrawInlinePowerPopover(dc, dark, primary);
                }
                finally
                {
                    dc.Transform = pSaved;
                    dc.PopLayer();
                }
            }
        });
    }

    private void DrawSearchBar(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent, bool searching)
    {
        var rect = new RectangleF(SearchX, SearchY, SearchW, SearchH);
        var rr = new RoundedRectangle(rect, SearchRadius, SearchRadius);

        Color4 fill = dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.065f);
        Color4 rim = dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.08f);
        using (var fb = dc.CreateSolidColorBrush(fill)) dc.FillRoundedRectangle(rr, fb);
        using (var rb = dc.CreateSolidColorBrush(rim)) dc.DrawRoundedRectangle(rr, rb, 0.9f);

        float iconCx = SearchX + 20f;
        float iconCy = SearchY + SearchH * 0.5f;
        using (var mag = dc.CreateSolidColorBrush(accent))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(iconCx - 1.2f, iconCy - 1.2f), 5.0f, 5.0f), mag, 1.65f);
            dc.DrawLine(new Vector2(iconCx + 2.5f, iconCy + 2.5f), new Vector2(iconCx + 5.8f, iconCy + 5.8f), mag, 1.75f);
        }

        float textX = SearchX + 38f;
        float textW = SearchW - (searching ? 68f : 48f);
        _searchFont.TextAlignment = TextAlignment.Leading;

        if (string.IsNullOrEmpty(_searchQuery))
        {
            _targetCaretOffsetDip = 0f;
            using var ph = dc.CreateSolidColorBrush(secondary);
            dc.DrawText("Rechercher des applications, fichiers et paramètres…", _searchFont,
                new Vortice.Mathematics.Rect(textX + 2f, SearchY, textW, SearchH), ph);
        }
        else
        {
            using var tb = dc.CreateSolidColorBrush(primary);
            using var layout = _d2d.DWriteFactory.CreateTextLayout(_searchQuery, _searchFont, textW, SearchH);
            _targetCaretOffsetDip = Math.Clamp(layout.Metrics.WidthIncludingTrailingWhitespace + 2f, 0f, textW - 2f);
            dc.DrawTextLayout(new Vector2(textX, SearchY), layout, tb);

            var clearRect = new RectangleF(SearchX + SearchW - 30f, SearchY + (SearchH - 22f) * 0.5f, 22f, 22f);
            _hits.Add(("clear_search", clearRect, () =>
            {
                _searchQuery = string.Empty;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                ResetCaretBlink();
                RebuildDisplayedApps();
                Redraw();
            }, null, null));

            float chov = GetHover("clear_search");
            float ccx = clearRect.X + 11f, ccy = clearRect.Y + 11f;
            using (var cb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f + 0.12f * chov) : new Color4(0f, 0f, 0f, 0.08f + 0.08f * chov)))
                dc.FillEllipse(new Ellipse(new Vector2(ccx, ccy), 9f, 9f), cb);
            using var xb = dc.CreateSolidColorBrush(secondary);
            dc.DrawLine(new Vector2(ccx - 3f, ccy - 3f), new Vector2(ccx + 3f, ccy + 3f), xb, 1.35f);
            dc.DrawLine(new Vector2(ccx + 3f, ccy - 3f), new Vector2(ccx - 3f, ccy + 3f), xb, 1.35f);
        }

        float caretX = textX + _caretOffsetDip;
        using var caretBrush = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, _caretAlpha));
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(caretX, SearchY + 9.5f, 1.8f, SearchH - 19f), 0.9f, 0.9f), caretBrush);
    }

    private void DrawSectionHeader(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent, bool searching)
    {
        if (searching)
        {
            using var pb = dc.CreateSolidColorBrush(primary);
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText($"Résultats ({_displayedItems.Count})", _sectionFont, new Vortice.Mathematics.Rect(20f, HeaderY, 260f, 22f), pb);
            return;
        }

        if (_expandedGroup is not null)
        {
            var backRect = new RectangleF(16f, HeaderY - 2f, 240f, 26f);
            _hits.Add(("group_back", backRect, () =>
            {
                _expandedGroup = null;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                RebuildDisplayedApps();
                TriggerContentTransition(dir: -1);
                Redraw();
            }, null, null));

            float bhov = GetHover("group_back");
            if (bhov > 0.01f)
            {
                using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f * bhov) : new Color4(0f, 0f, 0f, 0.06f * bhov));
                dc.FillRoundedRectangle(new RoundedRectangle(backRect, 8f, 8f), hb);
            }
            using var pb = dc.CreateSolidColorBrush(primary);
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText($"‹  {_expandedGroup.Name}", _sectionFont, new Vortice.Mathematics.Rect(backRect.X + 6f, backRect.Y, backRect.Width - 6f, backRect.Height), pb);
            return;
        }

        using (var pb = dc.CreateSolidColorBrush(primary))
        {
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(_showAllApps ? "Toutes les applications" : "Groupes d’applications",
                _sectionFont, new Vortice.Mathematics.Rect(20f, HeaderY, 260f, 22f), pb);
        }

        // Right pill toggle: "Toutes ›" / "‹ Groupes"
        string pillText = _showAllApps ? "‹  Groupes" : "Toutes  ›";
        float pillW = _showAllApps ? 110f : 96f;
        var pillRect = new RectangleF(CardW - 20f - pillW, HeaderY - 2f, pillW, 28f);
        _hits.Add(("toggle_all_apps", pillRect, () =>
        {
            _powerMenuOpen = false;
            _expandedGroup = null;
            _showAllApps = !_showAllApps;
            _scrollOffset = 0f;
            _targetScrollOffset = 0f;
            RebuildDisplayedApps();
            TriggerContentTransition(dir: _showAllApps ? 1 : -1);
            Redraw();
        }, null, null));

        float thov = GetHover("toggle_all_apps");
        using (var pb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.07f + 0.08f * thov) : new Color4(0f, 0f, 0f, 0.055f + 0.06f * thov)))
            dc.FillRoundedRectangle(new RoundedRectangle(pillRect, 8f, 8f), pb);
        using (var tb = dc.CreateSolidColorBrush(thov > 0.2f ? primary : secondary))
        {
            _badgeFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(pillText, _badgeFont, new Vortice.Mathematics.Rect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height), tb);
        }
    }

    /// <summary>
    /// Windows 11 25H2 Square Category Folder Cards:
    /// 4x2 grid of true 1:1 square rounded category folders (145x145) aligned directly with the 4 Settings cards below.
    /// Each holds 3 crisp rounded-square direct-launch icons + a 2x2 mini-cluster with balanced symmetric padding on all 4 sides!
    /// </summary>
    private void DrawCategoryFolderCards(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent)
    {
        const int cols = 4;
        const float padX = 20f;
        const float gapX = 16f;
        const float gapY = 12f;
        float cardW = (CardW - padX * 2f - gapX * (cols - 1)) / cols; // 145.0 DIP exact square!
        float folderBoxH = cardW; // True 1:1 square folder card (145 x 145) -> zero awkward empty side space!
        const float labelH = 26f;
        float totalRowH = folderBoxH + labelH; // 171

        for (int g = 0; g < _categoryGroups.Count; g++)
        {
            var group = _categoryGroups[g];
            int row = g / cols;
            int col = g % cols;
            float gx = padX + col * (cardW + gapX);
            float gy = GroupsTop + row * (totalRowH + gapY);

            var folderRect = new RectangleF(gx, gy, cardW, folderBoxH);
            string groupId = $"grp_{g}";
            float ghov = GetHover(groupId);

            // Soft inset Windows 11 square category folder box
            Color4 boxFill = dark
                ? new Color4(1f, 1f, 1f, 0.055f + 0.035f * ghov)
                : new Color4(0f, 0f, 0f, 0.045f + 0.030f * ghov);
            Color4 boxRim = dark
                ? new Color4(1f, 1f, 1f, 0.09f + 0.06f * ghov)
                : new Color4(0f, 0f, 0f, 0.07f + 0.05f * ghov);
            var folderRr = new RoundedRectangle(folderRect, 18f, 18f);
            using (var fb = dc.CreateSolidColorBrush(boxFill)) dc.FillRoundedRectangle(folderRr, fb);
            using (var rb = dc.CreateSolidColorBrush(boxRim)) dc.DrawRoundedRectangle(folderRr, rb, 0.85f);

            // Symmetric 2x2 square slots filling the square folder evenly on all 4 sides (12px outer pad, 9px inner gap!)
            const float innerPad = 12f;
            const float innerGap = 9f;
            float slotSize = (cardW - innerPad * 2f - innerGap) * 0.5f; // 56 x 56 square slot
            float gridStartX = gx + innerPad;
            float gridStartY = gy + innerPad;
            float iconSize = slotSize - 8f; // 48 x 48 crisp rounded-square icon!

            int directCount = group.Apps.Count > 4 ? 3 : group.Apps.Count;
            for (int s = 0; s < directCount; s++)
            {
                int sr = s / 2;
                int sc = s % 2;
                float sx = gridStartX + sc * (slotSize + innerGap);
                float sy = gridStartY + sr * (slotSize + innerGap);
                var app = group.Apps[s];
                string appHitId = $"grp_{g}_app_{s}";
                var slotRect = new RectangleF(sx, sy, slotSize, slotSize);

                if (!_powerMenuOpen)
                    _hits.Add((appHitId, slotRect, () => LaunchApp(app), app, null));

                float ahov = GetHover(appHitId);
                if (ahov > 0.01f)
                {
                    using var ahb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.13f * ahov) : new Color4(0f, 0f, 0f, 0.08f * ahov));
                    dc.FillRoundedRectangle(new RoundedRectangle(slotRect, 12f, 12f), ahb);
                }

                float drawSz = iconSize * (1f + 0.07f * ahov);
                float icx = sx + slotSize * 0.5f;
                float icy = sy + slotSize * 0.5f;
                DrawAppIcon(dc, app, new RectangleF(icx - drawSz * 0.5f, icy - drawSz * 0.5f, drawSz, drawSz), accent, 1f);
            }

            // 4th slot: 2x2 mini-cluster when category has > 4 apps (EXACT Windows 11 / Image 1 signature!)
            if (group.Apps.Count > 4)
            {
                float sx = gridStartX + (slotSize + innerGap);
                float sy = gridStartY + (slotSize + innerGap);
                var clusterRect = new RectangleF(sx, sy, slotSize, slotSize);
                string clusterId = $"grp_{g}_more";
                float chov = GetHover(clusterId);

                if (!_powerMenuOpen)
                {
                    _hits.Add((clusterId, clusterRect, () =>
                    {
                        _expandedGroup = group;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        RebuildDisplayedApps();
                        TriggerContentTransition(dir: 1);
                        Redraw();
                    }, null, null));
                }

                float boxSz = iconSize;
                var miniBgRect = new RectangleF(sx + (slotSize - boxSz) * 0.5f, sy + (slotSize - boxSz) * 0.5f, boxSz, boxSz);
                using (var mbg = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, 0.09f + 0.09f * chov)
                    : new Color4(0f, 0f, 0f, 0.07f + 0.06f * chov)))
                    dc.FillRoundedRectangle(new RoundedRectangle(miniBgRect, 11f, 11f), mbg);

                float miniIco = (boxSz - 10f) * 0.5f;
                for (int m = 0; m < 4 && (3 + m) < group.Apps.Count; m++)
                {
                    int mr = m / 2;
                    int mc = m % 2;
                    float mx = miniBgRect.X + 3.5f + mc * (miniIco + 3f);
                    float my = miniBgRect.Y + 3.5f + mr * (miniIco + 3f);
                    DrawAppIcon(dc, group.Apps[3 + m], new RectangleF(mx, my, miniIco, miniIco), accent, 0.96f);
                }
            }

            // Clicking the folder title below expands the entire category group
            var titleRect = new RectangleF(gx, gy + folderBoxH + 2f, cardW, labelH);
            if (!_powerMenuOpen)
            {
                _hits.Add((groupId, titleRect, () =>
                {
                    _expandedGroup = group;
                    _scrollOffset = 0f;
                    _targetScrollOffset = 0f;
                    RebuildDisplayedApps();
                    TriggerContentTransition();
                    Redraw();
                }, null, null));
            }

            using var lb = dc.CreateSolidColorBrush(ghov > 0.15f ? primary : new Color4(primary.R, primary.G, primary.B, 0.90f));
            _groupLabelFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(group.Name, _groupLabelFont, new Vortice.Mathematics.Rect(titleRect.X, titleRect.Y, titleRect.Width, titleRect.Height), lb);
        }
    }

    private void DrawSettingsQuickStrip(
        ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary,
        Color4 accentBlue, Color4 softBlue, Color4 dividerCol)
    {
        using (var db = dc.CreateSolidColorBrush(dividerCol))
            dc.DrawLine(new Vector2(20f, SettingsHeaderY - 10f), new Vector2(CardW - 20f, SettingsHeaderY - 10f), db, 0.9f);

        using (var pb = dc.CreateSolidColorBrush(secondary))
        {
            _badgeFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Paramètres & Contrôles rapides", _badgeFont, new Vortice.Mathematics.Rect(22f, SettingsHeaderY, 320f, 22f), pb);
        }

        (string Id, string Title, string Sub, int Kind, Action OnClick)[] quickCards =
        [
            ("q_controls", "Contrôles", $"{_audioStatus} · {_brightnessStatus}", 0, () => { Close(); _onOpenControls(); }),
            ("q_wifi", "Wi-Fi & Réseau", _networkStatus, 1, () => { Close(); _onOpenNetwork(); }),
            ("q_winset", "Paramètres", "Windows 11", 2, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:"); }),
            ("q_glass", "GlassBar", dark ? "Thème sombre" : "Thème clair", 3, () => { Close(); _onOpenSettings(); })
        ];

        const float padX = 20f;
        const float gap = 16f;
        float wCard = (CardW - padX * 2f - gap * 3f) / 4f; // 145 — aligned 1:1 with the 4 square folder columns above!
        const float hCard = 78f;

        for (int i = 0; i < quickCards.Length; i++)
        {
            var q = quickCards[i];
            float rx = padX + i * (wCard + gap);
            var rect = new RectangleF(rx, SettingsRowY, wCard, hCard);

            if (!_powerMenuOpen)
                _hits.Add((q.Id, rect, q.OnClick, null, null));

            float hov = GetHover(q.Id);
            Color4 bg = dark
                ? new Color4(1f, 1f, 1f, 0.055f + 0.055f * hov)
                : new Color4(0f, 0f, 0f, 0.045f + 0.045f * hov);
            Color4 rim = dark
                ? new Color4(1f, 1f, 1f, 0.09f + 0.06f * hov)
                : new Color4(0f, 0f, 0f, 0.07f + 0.05f * hov);
            var rr = new RoundedRectangle(rect, 15f, 15f);
            using (var fb = dc.CreateSolidColorBrush(bg)) dc.FillRoundedRectangle(rr, fb);
            using (var rb = dc.CreateSolidColorBrush(rim)) dc.DrawRoundedRectangle(rr, rb, 0.8f);

            // Harmonized Orchard sky-blue / tinted circular badge at top-left
            float cx = rect.X + 23f;
            float cy = rect.Y + 23f;
            Color4 circleCol = q.Kind switch
            {
                0 => accentBlue,
                1 => softBlue,
                _ => dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.08f)
            };
            using (var cb = dc.CreateSolidColorBrush(circleCol))
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 13.5f, 13.5f), cb);

            Color4 glyphCol = q.Kind == 0
                ? new Color4(1f, 1f, 1f, 0.98f)
                : (q.Kind == 1 ? new Color4(0.06f, 0.08f, 0.14f, 0.96f) : primary);
            using (var gb = dc.CreateSolidColorBrush(glyphCol))
                DrawQuickGlyph(dc, q.Kind, cx, cy, gb);

            using (var pb = dc.CreateSolidColorBrush(primary))
            using (var sb = dc.CreateSolidColorBrush(secondary))
            {
                _optionTitleFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(q.Title, _optionTitleFont, new Vortice.Mathematics.Rect(rect.X + 12f, rect.Y + 41f, rect.Width - 20f, 18f), pb);
                _optionSubFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(Truncate(q.Sub, 19), _optionSubFont, new Vortice.Mathematics.Rect(rect.X + 12f, rect.Y + 58f, rect.Width - 20f, 15f), sb);
            }
        }
    }

    private void DrawExpandedAppsGrid(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent, bool searching)
    {
        dc.PushAxisAlignedClip(new Vortice.RawRectF(0f, GroupsTop, CardW, FullAppsBottom), AntialiasMode.PerPrimitive);

        if (_displayedItems.Count == 0)
        {
            using var sb = dc.CreateSolidColorBrush(secondary);
            _optionTitleFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(searching ? $"Aucun résultat pour « {_searchQuery} »" : "Aucune application",
                _optionTitleFont, new Vortice.Mathematics.Rect(20f, GroupsTop + 40f, CardW - 40f, 28f), sb);
        }
        else
        {
            for (int i = 0; i < _displayedItems.Count; i++)
            {
                int row = i / AllAppsCols;
                int col = i % AllAppsCols;
                float cx = GridPadX + col * AllAppsCellW;
                float cy = GroupsTop + row * AllAppsCellH - _scrollOffset;

                if (cy + AllAppsCellH < GroupsTop - 4f || cy > FullAppsBottom + 4f)
                    continue;

                var entry = _displayedItems[i];
                var cellRect = new RectangleF(cx + 2f, cy + 2f, AllAppsCellW - 4f, AllAppsCellH - 4f);
                string hitId = $"exp_item_{i}";
                if (!_powerMenuOpen)
                    _hits.Add((hitId, cellRect, () => LaunchEntry(entry), entry.App, entry.Setting));

                float hov = GetHover(hitId);
                if (hov > 0.01f)
                {
                    using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f * hov) : new Color4(0f, 0f, 0f, 0.06f * hov));
                    dc.FillRoundedRectangle(new RoundedRectangle(cellRect, 11f, 11f), hb);
                }

                float iconSize = 38f * (1f + 0.06f * hov);
                float icx = cellRect.X + cellRect.Width * 0.5f;
                float icy = cellRect.Y + 29f - 1f * hov;
                var iconRect = new RectangleF(icx - iconSize * 0.5f, icy - iconSize * 0.5f, iconSize, iconSize);

                if (entry.App is not null)
                    DrawAppIcon(dc, entry.App, iconRect, accent, 1f);
                else if (entry.Setting is not null)
                    DrawSettingTile(dc, iconRect, entry.Setting.IconKind, accent);

                using var lb = dc.CreateSolidColorBrush(hov > 0.25f ? primary : new Color4(primary.R, primary.G, primary.B, 0.90f));
                _itemNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(Truncate(entry.DisplayName, 14), _itemNameFont,
                    new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Y + 55f, cellRect.Width - 4f, 22f), lb);
            }
        }

        dc.PopAxisAlignedClip();

        if (_maxScroll > 1f)
        {
            float viewH = FullAppsBottom - GroupsTop;
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(28f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = GroupsTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.28f * _scrollBarAlpha)
                : new Color4(0f, 0f, 0f, 0.24f * _scrollBarAlpha));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(CardW - 7f, thumbY, 3.2f, thumbH), 1.6f, 1.6f), sb);
        }
    }

    private void DrawAppIcon(ID2D1DeviceContext dc, StartMenuAppItem app, RectangleF rect, Color4 accent, float alpha)
    {
        nint hIcon = _iconService.GetIconForPath(app.LaunchPath);
        if (hIcon != 0)
        {
            string cacheKey = $"start_sqtile|{hIcon}|{app.Name}";
            ID2D1Bitmap1? baked = _d2d.GetOrBakeTileBitmap(cacheKey, 128, (bdc, sz) =>
            {
                IconTileAnalysis analysis = _d2d.AnalyzeHIcon(hIcon);
                var (fullBleed, topBg, botBg, isBrand) = ResolveStartTileStyle(app, analysis);

                float tileR = sz * 0.23f;
                var tileRect = new RectangleF(0f, 0f, sz, sz);
                var rr = new RoundedRectangle(tileRect, tileR, tileR);

                GradientStop[] stops =
                [
                    new GradientStop(0f, topBg),
                    new GradientStop(1f, botBg)
                ];
                using (var sc = bdc.CreateGradientStopCollection(stops))
                using (var bg = bdc.CreateLinearGradientBrush(new LinearGradientBrushProperties(new Vector2(0f, 0f), new Vector2(0f, sz)), sc))
                    bdc.FillRoundedRectangle(rr, bg);

                using ID2D1Bitmap? raw = _d2d.CreateBitmapFromHIcon(bdc, hIcon);
                if (raw is not null)
                {
                    var bmpSz = raw.Size;
                    float bw = MathF.Max(1f, bmpSz.Width);
                    float bh = MathF.Max(1f, bmpSz.Height);
                    var srcRect = new Vortice.RawRectF(
                        analysis.CropLeft * bw,
                        analysis.CropTop * bh,
                        MathF.Max(analysis.CropLeft * bw + 1f, analysis.CropRight * bw),
                        MathF.Max(analysis.CropTop * bh + 1f, analysis.CropBottom * bh));
                    float srcW = MathF.Max(1f, srcRect.Right - srcRect.Left);
                    float srcH = MathF.Max(1f, srcRect.Bottom - srcRect.Top);

                    if (fullBleed)
                    {
                        using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(rr);
                        bdc.PushLayer(new LayerParameters1
                        {
                            ContentBounds = new Vortice.RawRectF(0f, 0f, sz, sz),
                            GeometricMask = clipGeo,
                            MaskAntialiasMode = AntialiasMode.PerPrimitive,
                            MaskTransform = Matrix3x2.Identity,
                            Opacity = 1f
                        }, null!);
                        float over = sz * 0.04f;
                        bdc.DrawBitmap(raw, new Vortice.RawRectF(-over, -over, sz + over, sz + over), 1f, InterpolationMode.HighQualityCubic, srcRect, null);
                        bdc.PopLayer();
                    }
                    else
                    {
                        float maxGlyph = sz * (isBrand ? 0.78f : 0.72f);
                        float fit = MathF.Min(maxGlyph / srcW, maxGlyph / srcH);
                        float dw = srcW * fit;
                        float dh = srcH * fit;
                        float dx = (sz - dw) * 0.5f;
                        float dy = (sz - dh) * 0.5f;
                        bdc.DrawBitmap(raw, new Vortice.RawRectF(dx, dy, dx + dw, dy + dh), 1f, InterpolationMode.HighQualityCubic, srcRect, null);
                    }
                }

                // Subtle macOS rounded-square top specular rim
                GradientStop[] rimStops =
                [
                    new GradientStop(0.00f, new Color4(1f, 1f, 1f, 0.36f)),
                    new GradientStop(0.45f, new Color4(1f, 1f, 1f, 0.08f)),
                    new GradientStop(1.00f, new Color4(0f, 0f, 0f, 0.16f))
                ];
                using var rCol = bdc.CreateGradientStopCollection(rimStops);
                using var rBrush = bdc.CreateLinearGradientBrush(new LinearGradientBrushProperties(new Vector2(0f, 0f), new Vector2(0f, sz)), rCol);
                bdc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(1f, 1f, sz - 2f, sz - 2f), tileR - 1f, tileR - 1f), rBrush, 2.0f);
            });

            if (baked is not null)
            {
                dc.DrawBitmap(baked, new Vortice.RawRectF(rect.X, rect.Y, rect.Right, rect.Bottom), alpha, InterpolationMode.HighQualityCubic, null, null);
                return;
            }
        }

        using var bgFallback = dc.CreateSolidColorBrush(WithAlpha(accent, 0.85f * alpha));
        dc.FillRoundedRectangle(new RoundedRectangle(rect, rect.Width * 0.23f, rect.Width * 0.23f), bgFallback);
        string ch = string.IsNullOrWhiteSpace(app.Name) ? "A" : app.Name.Trim()[0].ToString().ToUpperInvariant();
        using var wb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f * alpha));
        _sectionFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(ch, _sectionFont, new Vortice.Mathematics.Rect(rect.X, rect.Y, rect.Width, rect.Height), wb);
    }

    private static (bool FullBleed, Color4 TopBg, Color4 BotBg, bool IsBrand) ResolveStartTileStyle(
        StartMenuAppItem app, IconTileAnalysis analysis)
    {
        string n = $"{app.Name} {app.LaunchPath}";

        if (n.Contains("Discord", StringComparison.OrdinalIgnoreCase))
        {
            var blurple = new Color4(0.345f, 0.396f, 0.949f, 1f);
            return (false, blurple, blurple, true);
        }

        if (n.Contains("Steam", StringComparison.OrdinalIgnoreCase))
        {
            return (false, new Color4(0.13f, 0.28f, 0.46f, 1f), new Color4(0.07f, 0.13f, 0.23f, 1f), true);
        }

        if (n.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
        {
            return (false, new Color4(0.11f, 0.12f, 0.14f, 1f), new Color4(0.06f, 0.07f, 0.08f, 1f), true);
        }

        if (analysis.IsAlreadySquareTile)
        {
            Color4 c = analysis.HasBorderColor ? analysis.BorderColor : new Color4(0.96f, 0.97f, 0.99f, 1f);
            return (true, c, new Color4(c.R * 0.88f, c.G * 0.88f, c.B * 0.88f, 1f), true);
        }

        if (analysis.AverageLuminance >= 0.82f)
        {
            return (false, new Color4(0.16f, 0.18f, 0.24f, 1f), new Color4(0.09f, 0.10f, 0.14f, 1f), true);
        }

        return (false, new Color4(0.99f, 0.99f, 1.00f, 1f), new Color4(0.90f, 0.92f, 0.95f, 1f), false);
    }

    private static void DrawSettingTile(ID2D1DeviceContext dc, RectangleF r, SettingIconKind kind, Color4 accent)
    {
        Color4 col = kind switch
        {
            SettingIconKind.Wifi or SettingIconKind.Network or SettingIconKind.Bluetooth or SettingIconKind.Globe => accent,
            SettingIconKind.Display or SettingIconKind.Palette => new Color4(0.56f, 0.38f, 0.95f, 1f),
            SettingIconKind.Sound or SettingIconKind.Mic => new Color4(0.95f, 0.34f, 0.42f, 1f),
            SettingIconKind.Battery or SettingIconKind.Shield => new Color4(0.18f, 0.74f, 0.46f, 1f),
            _ => new Color4(0.45f, 0.48f, 0.54f, 1f)
        };
        using var bg = dc.CreateSolidColorBrush(col);
        dc.FillRoundedRectangle(new RoundedRectangle(r, 9f, 9f), bg);
        using var wb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f));
        DrawQuickGlyph(dc, 2, r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, wb);
    }

    private void DrawFooterBar(ID2D1DeviceContext dc, bool dark, Color4 dividerCol, Color4 primary, Color4 secondary, Color4 accent)
    {
        using (var fb = dc.CreateSolidColorBrush(dark ? new Color4(0f, 0f, 0f, 0.16f) : new Color4(0f, 0f, 0f, 0.04f)))
            dc.FillRectangle(new Vortice.RawRectF(0f, FooterY, CardW, CardH), fb);

        using (var db = dc.CreateSolidColorBrush(dividerCol))
            dc.DrawLine(new Vector2(0f, FooterY + 0.5f), new Vector2(CardW, FooterY + 0.5f), db, 0.9f);

        float cy = FooterY + FooterH * 0.5f;
        float avCx = 34f;
        using (var av = dc.CreateSolidColorBrush(WithAlpha(primary, 0.65f)))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(avCx, cy), 13.0f, 13.0f), av, 1.4f);
            dc.DrawEllipse(new Ellipse(new Vector2(avCx, cy - 2.6f), 3.4f, 3.4f), av, 1.3f);
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(avCx - 5.8f, cy + 2.4f, 11.6f, 5.4f), 3.2f, 3.2f), av, 1.3f);
        }

        string userName = string.IsNullOrWhiteSpace(Environment.UserName) ? "Utilisateur" : Environment.UserName;
        using (var ub = dc.CreateSolidColorBrush(primary))
        {
            _footerUserFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(userName, 28), _footerUserFont, new Vortice.Mathematics.Rect(56f, FooterY, 280f, FooterH), ub);
        }

        const float btnSize = 36f;
        const float btnGap = 8f;
        float powerX = CardW - 20f - btnSize;
        float appsX = powerX - btnGap - btnSize;
        float settingsX = appsX - btnGap - btnSize;
        float btnY = FooterY + (FooterH - btnSize) * 0.5f;

        (string Id, float X, int Kind, bool Active, Action OnClick)[] btns =
        [
            ("foot_settings", settingsX, 0, false, () => { Close(); _onOpenSettings(); }),
            ("foot_allapps", appsX, 1, _showAllApps, () =>
            {
                _powerMenuOpen = false;
                _expandedGroup = null;
                _searchQuery = string.Empty;
                _showAllApps = !_showAllApps;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                RebuildDisplayedApps();
                TriggerContentTransition(dir: _showAllApps ? 1 : -1);
                Redraw();
            }),
            ("foot_power", powerX, 2, _powerMenuOpen, () =>
            {
                _powerMenuOpen = !_powerMenuOpen;
                EnsureAnimRunning();
                Redraw();
            })
        ];

        foreach (var b in btns)
        {
            var r = new RectangleF(b.X, btnY, btnSize, btnSize);
            _hits.Add((b.Id, r, b.OnClick, null, null));

            float hov = GetHover(b.Id);
            if (b.Active || hov > 0.01f)
            {
                Color4 bg = b.Active
                    ? new Color4(accent.R, accent.G, accent.B, dark ? 0.26f : 0.16f)
                    : (dark ? new Color4(1f, 1f, 1f, 0.10f * hov) : new Color4(0f, 0f, 0f, 0.07f * hov));
                using var bb = dc.CreateSolidColorBrush(bg);
                dc.FillRoundedRectangle(new RoundedRectangle(r, 9f, 9f), bb);
            }

            using var ib = dc.CreateSolidColorBrush(b.Active ? accent : (hov > 0.2f ? primary : WithAlpha(primary, 0.80f)));
            DrawFooterGlyph(dc, b.Kind, r.X + btnSize * 0.5f, r.Y + btnSize * 0.5f, ib);
        }
    }

    private void DrawInlinePowerPopover(ID2D1DeviceContext dc, bool dark, Color4 primary)
    {
        const float popW = 204f;
        const float itemH = 40f;
        const float pad = 7f;
        float popH = pad * 2f + itemH * 4f;
        float popX = CardW - 20f - popW;
        float popY = FooterY - popH - 6f;
        var popRect = new RectangleF(popX, popY, popW, popH);
        var popRr = new RoundedRectangle(popRect, 13f, 13f);

        using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.48f : 0.20f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(popX, popY + 3f, popW, popH), 13f, 13f), sh);

        Color4 fill = dark ? new Color4(0.11f, 0.12f, 0.15f, 0.98f) : new Color4(0.98f, 0.98f, 0.97f, 0.98f);
        Color4 rim = dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f);
        using (var fb = dc.CreateSolidColorBrush(fill)) dc.FillRoundedRectangle(popRr, fb);
        using (var rb = dc.CreateSolidColorBrush(rim)) dc.DrawRoundedRectangle(popRr, rb, 0.9f);

        Color4 macRed = new(0.95f, 0.30f, 0.28f, 1f);
        (string Id, string Label, bool Danger, Action OnClick)[] actions =
        [
            ("pwr_lock", "Verrouiller", false, () => { Close(); ShellActions.LockSession(); }),
            ("pwr_sleep", "Mettre en veille", false, () => { Close(); ShellActions.SleepComputer(); }),
            ("pwr_restart", "Redémarrer", false, () => { Close(); ShellActions.RestartComputer(); }),
            ("pwr_shutdown", "Éteindre", true, () => { Close(); ShellActions.ShutdownComputer(); })
        ];

        for (int i = 0; i < actions.Length; i++)
        {
            var a = actions[i];
            var r = new RectangleF(popX + pad, popY + pad + i * itemH, popW - pad * 2f, itemH);
            _hits.Add((a.Id, r, a.OnClick, null, null));

            float hov = GetHover(a.Id);
            if (hov > 0.01f)
            {
                Color4 hBg = a.Danger
                    ? new Color4(macRed.R, macRed.G, macRed.B, 0.16f * hov)
                    : (dark ? new Color4(1f, 1f, 1f, 0.10f * hov) : new Color4(0f, 0f, 0f, 0.06f * hov));
                using var hb = dc.CreateSolidColorBrush(hBg);
                dc.FillRoundedRectangle(new RoundedRectangle(r, 8f, 8f), hb);
            }

            using var tb = dc.CreateSolidColorBrush(a.Danger ? macRed : primary);
            _optionTitleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(a.Label, _optionTitleFont, new Vortice.Mathematics.Rect(r.X + 12f, r.Y, r.Width - 20f, r.Height), tb);
        }
    }

    private static void DrawQuickGlyph(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case 0: // Control Center dual toggles
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy - 4.4f, 10.4f, 3.8f), 1.9f, 1.9f), b, 1.15f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.8f, cy - 2.5f), 1.4f, 1.4f), b);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy + 0.6f, 10.4f, 3.8f), 1.9f, 1.9f), b, 1.15f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.8f, cy + 2.5f), 1.4f, 1.4f), b);
                break;

            case 1: // Wi-Fi
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 3.6f), 1.3f, 1.3f), b);
                dc.DrawLine(new Vector2(cx - 2.6f, cy + 1.0f), new Vector2(cx, cy - 0.3f), b, 1.3f);
                dc.DrawLine(new Vector2(cx, cy - 0.3f), new Vector2(cx + 2.6f, cy + 1.0f), b, 1.3f);
                dc.DrawLine(new Vector2(cx - 4.8f, cy - 1.4f), new Vector2(cx, cy - 3.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx, cy - 3.6f), new Vector2(cx + 4.8f, cy - 1.4f), b, 1.35f);
                break;

            case 2: // Gear
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.5f, 2.5f), b, 1.3f);
                for (int i = 0; i < 6; i++)
                {
                    float ang = i * MathF.PI / 3f;
                    dc.DrawLine(new Vector2(cx + MathF.Cos(ang) * 3.6f, cy + MathF.Sin(ang) * 3.6f),
                                new Vector2(cx + MathF.Cos(ang) * 5.2f, cy + MathF.Sin(ang) * 5.2f), b, 1.35f);
                }
                break;

            case 3: // Sliders
                DrawFooterGlyph(dc, 0, cx, cy, b);
                break;
        }
    }

    private static void DrawFooterGlyph(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case 0: // Sliders
                dc.DrawLine(new Vector2(cx - 5.5f, cy - 3.8f), new Vector2(cx + 5.5f, cy - 3.8f), b, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.8f, cy - 3.8f), 1.7f, 1.7f), b);
                dc.DrawLine(new Vector2(cx - 5.5f, cy), new Vector2(cx + 5.5f, cy), b, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.0f, cy), 1.7f, 1.7f), b);
                dc.DrawLine(new Vector2(cx - 5.5f, cy + 3.8f), new Vector2(cx + 5.5f, cy + 3.8f), b, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 0.6f, cy + 3.8f), 1.7f, 1.7f), b);
                break;

            case 1: // 2x2 Grid
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy - 5.2f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.3f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.9f, cy - 5.2f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.3f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy + 0.9f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.3f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.9f, cy + 0.9f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.3f);
                break;

            case 2: // Power
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.8f), 5.0f, 5.0f), b, 1.4f);
                dc.DrawLine(new Vector2(cx, cy - 5.6f), new Vector2(cx, cy + 0.4f), b, 1.55f);
                break;
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE && !SuppressAutoClose)
                    Close();
                return 0;

            case HostWin32.WM_APP_VSYNC_TICK:
                _framePacer.AcknowledgeTick();
                StepAnimations();
                return 0;

            case HostWin32.WM_TIMER when (nuint)wParam == CaretTimerId:
                _caretVisible = !_caretVisible;
                EnsureAnimRunning();
                return 0;

            case HostWin32.WM_KEYDOWN:
                int vk = (int)wParam;
                if (vk == HostWin32.VK_ESCAPE)
                {
                    if (_powerMenuOpen) { _powerMenuOpen = false; Redraw(); }
                    else if (!string.IsNullOrEmpty(_searchQuery))
                    {
                        _searchQuery = string.Empty;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        ResetCaretBlink();
                        RebuildDisplayedApps();
                        Redraw();
                    }
                    else if (_expandedGroup is not null)
                    {
                        _expandedGroup = null;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        RebuildDisplayedApps();
                        Redraw();
                    }
                    else if (_showAllApps)
                    {
                        _showAllApps = false;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        RebuildDisplayedApps();
                        Redraw();
                    }
                    else Close();
                    return 0;
                }
                if (vk == HostWin32.VK_BACK && _searchQuery.Length > 0)
                {
                    _powerMenuOpen = false;
                    _searchQuery = _searchQuery[..^1];
                    _scrollOffset = 0f;
                    _targetScrollOffset = 0f;
                    ResetCaretBlink();
                    RebuildDisplayedApps();
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_RETURN && _displayedItems.Count > 0)
                {
                    LaunchEntry(_displayedItems[0]);
                    return 0;
                }
                return 0;

            case HostWin32.WM_CHAR:
                char ch = (char)wParam;
                if (!char.IsControl(ch) && _searchQuery.Length < 44)
                {
                    _powerMenuOpen = false;
                    _searchQuery += ch;
                    _scrollOffset = 0f;
                    _targetScrollOffset = 0f;
                    ResetCaretBlink();
                    RebuildDisplayedApps();
                    Redraw();
                }
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_maxScroll > 0f && !_powerMenuOpen)
                {
                    _targetScrollOffset = Math.Clamp(_targetScrollOffset - (delta > 0 ? 74f : -74f), 0f, _maxScroll);
                    EnsureAnimRunning();
                }
                return 0;

            case HostWin32.WM_MOUSEMOVE:
                if (!_trackingLeave)
                {
                    var tme = new HostWin32.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<HostWin32.TRACKMOUSEEVENT>(),
                        dwFlags = HostWin32.TME_LEAVE,
                        hwndTrack = Hwnd
                    };
                    HostWin32.TrackMouseEvent(ref tme);
                    _trackingLeave = true;
                }
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_hoveredId is not null || _pressedId is not null)
                {
                    _hoveredId = null;
                    _pressedId = null;
                    EnsureAnimRunning();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                _pressedId = _hoveredId;
                EnsureAnimRunning();
                return 0;

            case HostWin32.WM_LBUTTONUP:
                _pressedId = null;
                EnsureAnimRunning();
                HandleLeftClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_RBUTTONUP:
                HandleRightClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        string? next = null;
        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            if (_hits[i].Rect.Contains(lx, ly))
            {
                next = _hits[i].Id;
                break;
            }
        }

        if (next != _hoveredId)
        {
            _hoveredId = next;
            EnsureAnimRunning();
        }
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredId is not null)
        {
            for (int i = _hits.Count - 1; i >= 0; i--)
            {
                if (_hits[i].Id == _hoveredId)
                {
                    _hits[i].OnClick?.Invoke();
                    return;
                }
            }
        }

        if (_powerMenuOpen)
        {
            _powerMenuOpen = false;
            Redraw();
        }
    }

    private void HandleRightClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredId is null) return;

        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            if (_hits[i].Id == _hoveredId && (_hits[i].App is not null || _hits[i].Setting is not null))
            {
                if (HostWin32.GetCursorPos(out var pt))
                    _onShowItemContextMenu(_hits[i].App, _hits[i].Setting, pt.X, pt.Y);
                return;
            }
        }
    }

    private void LaunchApp(StartMenuAppItem app)
    {
        Close();
        StartMenuAppsScanner.Launch(app);
    }

    private void LaunchEntry(DisplayedEntry entry)
    {
        Close();
        if (entry.App is not null)
            StartMenuAppsScanner.Launch(entry.App);
        else if (entry.Setting is not null)
            WindowsSettingsCatalog.Launch(entry.Setting, _onOpenSettings);
    }

    public void RefreshAfterContextAction()
    {
        if (_disposed) return;
        BuildCategoryGroups();
        RebuildDisplayedApps();
        Redraw();
    }

    public void Close()
    {
        if (_disposed) return;
        Dispose();
        _onClosed();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _animActive = false;
        _framePacer.Dispose();

        HostWin32.KillTimer(Hwnd, CaretTimerId);
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _searchFont.Dispose();
        _sectionFont.Dispose();
        _groupLabelFont.Dispose();
        _itemNameFont.Dispose();
        _optionTitleFont.Dispose();
        _optionSubFont.Dispose();
        _footerUserFont.Dispose();
        _badgeFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
