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
/// Sleek dark Liquid Glass Spotlight / Start Menu modeled directly on the user's dark Liquid Glass reference:
/// - Ultra-rounded dark smoky Liquid Glass shell spanning the exact centered width of the dock
/// - Iconic concentric satin-white top search pill with instant Spotlight filtering
/// - Centered minimalist outlined-white icon switcher: Favoris | Toutes | Dossiers (macOS blue folders + live counts) | Système | Alimentation
/// - Centered frosted action pill at the bottom ("Toutes les applications" / "Retour aux Favoris" / "Ouvrir l'Explorateur")
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 26f;
    private const float CardH = 356f;
    private const float OuterRadius = 30f;

    private const float SearchMargin = 12f;
    private const float SearchH = 52f;
    private const float SearchRadius = 21f;

    private const float TabRowY = SearchMargin + SearchH + 14f; // 78
    private const float BodyTop = TabRowY + 42f;               // 120
    private const float BottomPillH = 32f;
    private const float BottomPillY = CardH - BottomPillH - 16f;
    private const float BodyBottom = BottomPillY - 12f;
    private const float CellH = 88f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly float _cardW;
    private readonly int _cols;
    private readonly float _cellW;

    private readonly PinnedAppsStore _pinnedStore;
    private readonly StartFavoritesStore _favoritesStore;
    private readonly PinnedAppIconService _iconService;
    private readonly Action _onOpenSettings;
    private readonly Action _onOpenNativeStart;
    private readonly Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> _onShowItemContextMenu;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private sealed record DisplayedEntry(StartMenuAppItem? App, WindowsSettingSearchItem? Setting)
    {
        public string DisplayName => App?.Name ?? Setting!.Title;
        public string? Subtitle => Setting?.Category;
        public bool IsSetting => Setting is not null;
    }

    private readonly IReadOnlyList<StartMenuAppItem> _allApps;
    private List<DisplayedEntry> _displayedItems = [];

    private sealed record FolderCardItem(string Name, string Path, string CountLabel);
    private List<FolderCardItem> _folders = [];

    // 0 = Favoris, 1 = Toutes les apps, 2 = Dossiers, 3 = Système, 4 = Alimentation
    private int _activeTab;
    private string _searchQuery = string.Empty;
    private float _scrollOffset;
    private float _targetScrollOffset;
    private float _maxScroll;

    // True 144Hz High-Resolution Kernel Frame Pacer state
    private const nuint CaretTimerId = 9001;
    private readonly HighResFramePacer _framePacer;
    private volatile bool _animActive;
    private long _lastAnimTicks;

    private float _tabPillX;
    private float _tabPillAlpha = 1f;
    private float _contentTransitionElapsed;
    private float _contentSlideDir;
    private bool _isSoftTransition;
    private float _scrollBarAlpha = 0.35f;
    private bool _caretVisible = true;
    private float _caretAlpha = 0.92f;
    private float _caretOffsetDip;
    private float _targetCaretOffsetDip;
    private readonly Dictionary<int, float> _tileHover = [];
    private readonly Dictionary<string, float> _btnHover = new(StringComparer.Ordinal);
    private int _pressedAppIndex = -1;
    private string? _pressedBtnId;
    private float _pressSquish;

    private string? _hoveredId;
    private int _hoveredAppIndex = -1;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(RectangleF Rect, int Index)> _appHits = [];
    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _btnHits = [];

    private readonly IDWriteTextFormat _searchFont;
    private readonly IDWriteTextFormat _badgeFont;
    private readonly IDWriteTextFormat _itemNameFont;
    private readonly IDWriteTextFormat _itemSubFont;
    private readonly IDWriteTextFormat _pillBtnFont;

    public nint Hwnd { get; }
    public bool SuppressAutoClose { get; set; }

    public GlassStartMenuWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int dockCenterX,
        int dockTopY,
        float dockWidthDip,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        PinnedAppsStore pinnedStore,
        StartFavoritesStore favoritesStore,
        PinnedAppIconService iconService,
        Action onOpenSettings,
        Action onOpenNativeStart,
        Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> onShowItemContextMenu,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _pinnedStore = pinnedStore;
        _favoritesStore = favoritesStore;
        _iconService = iconService;
        _onOpenSettings = onOpenSettings;
        _onOpenNativeStart = onOpenNativeStart;
        _onShowItemContextMenu = onShowItemContextMenu;
        _onClosed = onClosed;

        float monitorW = monitor.Bounds.Width / _dpiScale;
        _cardW = Math.Clamp(dockWidthDip, 540f, MathF.Max(540f, monitorW - 36f));

        float usableGridW = _cardW - 52f;
        _cols = Math.Clamp((int)MathF.Floor(usableGridW / 116f), 4, 7);
        _cellW = usableGridW / _cols;

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        SeedFavoritesIfNeeded();
        InitFoldersAndLoadCountsAsync();
        RebuildDisplayedApps();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _searchFont = MakeFmt(dw, font, FontWeight.Normal, 16.5f);
        _badgeFont = MakeFmt(dw, font, FontWeight.SemiBold, 11.0f);
        _itemNameFont = MakeFmt(dw, font, FontWeight.Medium, 12.2f);
        _itemSubFont = MakeFmt(dw, font, FontWeight.Normal, 10.4f);
        _pillBtnFont = MakeFmt(dw, font, FontWeight.Medium, 12.0f);

        int winW = (int)MathF.Ceiling((_cardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);

        int padPx = (int)MathF.Round((PadDip - 10f) * _dpiScale);
        int idealX = dockCenterX - winW / 2;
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

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.14f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, _cardW, CardH, OuterRadius, _dpiScale, animatePosition: false);
        _tabPillX = GetTabX(_activeTab, _cardW);

        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, monitor.RefreshRateHz, $"GlassStartMenu-{monitor.RefreshRateHz}Hz");

        HostWin32.SetTimer(Hwnd, CaretTimerId, 520, 0);

        TriggerContentTransition(0f);
        Redraw();
        PlayStartMenuEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);
    }

    private void PlayStartMenuEntranceAnimation()
    {
        float wPx = MathF.Round(_cardW * _dpiScale);
        float hPx = MathF.Round(CardH * _dpiScale);
        float xPx = MathF.Round(PadDip * _dpiScale);
        float yPx = MathF.Round(PadDip * _dpiScale);

        var rv = _card.RootVisual;
        rv.CenterPoint = new Vector3(wPx * 0.5f, hPx * 0.86f, 0f);
        rv.Scale = new Vector3(0.92f, 0.92f, 1f);
        rv.Offset = new Vector3(xPx, yPx + 20f * _dpiScale, 0f);
        rv.Opacity = 0f;

        var scaleSpring = _compositor.CreateSpringVector3Animation();
        scaleSpring.FinalValue = Vector3.One;
        scaleSpring.DampingRatio = 0.72f;
        scaleSpring.Period = TimeSpan.FromMilliseconds(56);
        rv.StartAnimation(nameof(Visual.Scale), scaleSpring);

        var offsetSpring = _compositor.CreateSpringVector3Animation();
        offsetSpring.FinalValue = new Vector3(xPx, yPx, 0f);
        offsetSpring.DampingRatio = 0.74f;
        offsetSpring.Period = TimeSpan.FromMilliseconds(58);
        rv.StartAnimation(nameof(Visual.Offset), offsetSpring);

        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f);
        fade.Duration = TimeSpan.FromMilliseconds(210);
        rv.StartAnimation(nameof(Visual.Opacity), fade);
    }

    private static float GetTabX(int tabIndex, float w)
    {
        const float btnSize = 32f;
        const float gap = 12f;
        const float divGap = 16f;
        float totalW = btnSize * 5f + gap * 3f + divGap;
        float startX = (w - totalW) * 0.5f;
        return startX + tabIndex * (btnSize + gap) + (tabIndex == 4 ? (divGap - gap) : 0f);
    }

    private void SwitchTab(int nextTab, bool clearSearch = true)
    {
        float slideDir = nextTab > _activeTab ? 1f : (nextTab < _activeTab ? -1f : 0f);
        if (clearSearch)
            _searchQuery = string.Empty;
        _activeTab = nextTab;
        _scrollOffset = 0f;
        _targetScrollOffset = 0f;
        _tileHover.Clear();
        _hoveredAppIndex = -1;
        RebuildDisplayedApps();
        TriggerContentTransition(slideDir);
        Redraw();
    }

    private void TriggerContentTransition(float slideDir = 0f, bool soft = false)
    {
        _contentTransitionElapsed = 0f;
        _contentSlideDir = slideDir;
        _isSoftTransition = soft;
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
        if (_disposed) return;
        if (_animActive) return;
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
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        // 1. Staggered content cascade entrance
        if (_contentTransitionElapsed < 0.56f)
        {
            _contentTransitionElapsed = MathF.Min(0.56f, _contentTransitionElapsed + dt);
            if (_contentTransitionElapsed < 0.56f)
                stillMoving = true;
        }

        // 2. Sliding active tab indicator pill
        float targetTabX = GetTabX(_activeTab, _cardW);
        float tabFactor = 1f - MathF.Exp(-19f * dt);
        _tabPillX += (targetTabX - _tabPillX) * tabFactor;
        if (MathF.Abs(targetTabX - _tabPillX) > 0.15f)
            stillMoving = true;
        else
            _tabPillX = targetTabX;

        float targetTabAlpha = searching ? 0f : 1f;
        _tabPillAlpha += (targetTabAlpha - _tabPillAlpha) * (1f - MathF.Exp(-16f * dt));
        if (MathF.Abs(targetTabAlpha - _tabPillAlpha) > 0.008f)
            stillMoving = true;
        else
            _tabPillAlpha = targetTabAlpha;

        // 3. Smooth inertia scroll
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
            else
            {
                _scrollBarAlpha = targetSb;
            }
        }

        // 4. Per-tile smooth hover spring
        float hoverFactor = 1f - MathF.Exp(-21f * dt);
        if (_hoveredAppIndex >= 0 && !_tileHover.ContainsKey(_hoveredAppIndex))
            _tileHover[_hoveredAppIndex] = 0f;

        if (_tileHover.Count > 0)
        {
            List<int>? toRemove = null;
            foreach (int key in _tileHover.Keys.ToList())
            {
                float target = key == _hoveredAppIndex ? 1f : 0f;
                float val = _tileHover[key];
                val += (target - val) * hoverFactor;
                if (MathF.Abs(target - val) > 0.005f)
                {
                    _tileHover[key] = val;
                    stillMoving = true;
                }
                else if (target == 0f)
                {
                    (toRemove ??= []).Add(key);
                }
                else
                {
                    _tileHover[key] = 1f;
                }
            }
            if (toRemove is not null)
            {
                foreach (int k in toRemove)
                    _tileHover.Remove(k);
            }
        }

        // 5. Per-button / card smooth hover spring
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
                else if (target == 0f)
                {
                    (toRemove ??= []).Add(key);
                }
                else
                {
                    _btnHover[key] = 1f;
                }
            }
            if (toRemove is not null)
            {
                foreach (string k in toRemove)
                    _btnHover.Remove(k);
            }
        }

        // 6. Tactile click press squish
        float targetPress = (_pressedAppIndex >= 0 || _pressedBtnId is not null) ? 1f : 0f;
        if (MathF.Abs(targetPress - _pressSquish) > 0.008f)
        {
            _pressSquish += (targetPress - _pressSquish) * (1f - MathF.Exp(-26f * dt));
            stillMoving = true;
        }
        else
        {
            _pressSquish = targetPress;
        }

        // 7. Smooth search caret breathing fade & horizontal tracking glide
        float targetCaret = _caretVisible ? 0.92f : 0.16f;
        if (MathF.Abs(targetCaret - _caretAlpha) > 0.01f)
        {
            _caretAlpha += (targetCaret - _caretAlpha) * (1f - MathF.Exp(-14f * dt));
            stillMoving = true;
        }
        else
        {
            _caretAlpha = targetCaret;
        }

        if (MathF.Abs(_targetCaretOffsetDip - _caretOffsetDip) > 0.12f)
        {
            _caretOffsetDip += (_targetCaretOffsetDip - _caretOffsetDip) * (1f - MathF.Exp(-28f * dt));
            stillMoving = true;
        }
        else
        {
            _caretOffsetDip = _targetCaretOffsetDip;
        }

        if (!stillMoving)
        {
            _animActive = false;
            _framePacer.Stop();
        }

        Redraw();
    }

    private float GetTileHover(int idx) => _tileHover.TryGetValue(idx, out float v) ? v : (idx == _hoveredAppIndex ? 1f : 0f);
    private float GetBtnHover(string id) => _btnHover.TryGetValue(id, out float v) ? v : (id == _hoveredId ? 1f : 0f);

    private static float EaseOutCubic(float t)
    {
        float inv = 1f - t;
        return 1f - inv * inv * inv;
    }

    private static float EaseOutBack(float t)
    {
        const float c1 = 1.25f;
        const float c3 = c1 + 1f;
        float tm1 = t - 1f;
        return 1f + c3 * tm1 * tm1 * tm1 + c1 * tm1 * tm1;
    }

    private void ComputeItemCascade(int visualIndex, out float alpha, out float scale, out float dx, out float dy)
    {
        float delay = MathF.Min(visualIndex, 14) * (_isSoftTransition ? 0.010f : 0.015f);
        float dur = _isSoftTransition ? 0.16f : 0.24f;
        float t = Math.Clamp((_contentTransitionElapsed - delay) / dur, 0f, 1f);
        float ease = EaseOutCubic(t);
        if (_isSoftTransition)
        {
            alpha = 0.45f + 0.55f * ease;
            scale = 0.94f + 0.06f * EaseOutBack(t);
            dy = (1f - ease) * 5f;
            dx = 0f;
        }
        else
        {
            alpha = ease;
            scale = 0.87f + 0.13f * EaseOutBack(t);
            dy = (1f - ease) * 11f;
            dx = (1f - ease) * _contentSlideDir * 14f;
        }
    }

    private static Color4 WithAlpha(Color4 c, float mult) => new(c.R, c.G, c.B, c.A * mult);

    private void SeedFavoritesIfNeeded()
    {
        var seeds = new List<StartFavoriteEntry>();
        foreach (var pin in _pinnedStore.Items)
            seeds.Add(new StartFavoriteEntry(pin.Name, pin.ExecutablePath));

        string[] popularHints = ["Spotify", "Visual Studio Code", "Figma", "Notion", "OBS", "VLC", "Calculatrice", "Bloc-notes"];
        foreach (string hint in popularHints)
        {
            var match = _allApps.FirstOrDefault(a => a.Name.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (match is not null && seeds.Count < _cols * 2)
                seeds.Add(new StartFavoriteEntry(match.Name, match.LaunchPath));
        }

        _favoritesStore.SeedDefaultsIfEmpty(seeds);
    }

    private void InitFoldersAndLoadCountsAsync()
    {
        string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        (string Name, string Path)[] defs =
        [
            ("Téléchargements", Path.Combine(userProf, "Downloads")),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("Images", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("Bureau", Environment.GetFolderPath(Environment.SpecialFolder.Desktop)),
            ("Vidéos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos))
        ];

        _folders = defs.Select(d => new FolderCardItem(d.Name, d.Path, "Dossier")).ToList();

        _ = Task.Run(() =>
        {
            var updated = new List<FolderCardItem>(defs.Length);
            foreach (var d in defs)
            {
                string label = "Dossier";
                try
                {
                    if (Directory.Exists(d.Path))
                    {
                        int count = Directory.EnumerateFileSystemEntries(d.Path).Take(1000).Count();
                        label = count >= 1000 ? "999+ éléments" : $"{count} élément{(count > 1 ? "s" : "")}";
                    }
                }
                catch { }
                updated.Add(new FolderCardItem(d.Name, d.Path, label));
            }
            _folders = updated;
        });
    }

    private static IDWriteTextFormat MakeFmt(IDWriteFactory dw, string font, FontWeight w, float size)
    {
        var f = dw.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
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
        else if (_activeTab == 1)
        {
            _displayedItems = _allApps
                .Select(a => new DisplayedEntry(a, null))
                .ToList();
        }
        else
        {
            _displayedItems = _favoritesStore.Items
                .Select(f => new DisplayedEntry(new StartMenuAppItem(f.Name, f.LaunchPath), null))
                .ToList();
        }

        float viewH = BodyBottom - BodyTop;
        int rows = (int)Math.Ceiling(_displayedItems.Count / (float)_cols);
        float contentH = rows * CellH + 8f;
        _maxScroll = MathF.Max(0f, contentH - viewH);
        _targetScrollOffset = Math.Clamp(_targetScrollOffset, 0f, _maxScroll);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
    }

    private void Redraw()
    {
        if (_disposed) return;

        _appHits.Clear();
        _btnHits.Clear();

        bool dark = _theme.IsDark;
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.80f, 0.83f, 0.88f, 0.62f) : new Color4(0.22f, 0.25f, 0.30f, 0.58f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);

        _card.Redraw((dc, w, h) =>
        {
            DrawConcentricSearchPill(dc, w, dark, searching);
            DrawCenteredModeIconRow(dc, w, dark, primary, secondary, searching);

            if (searching || _activeTab is 0 or 1)
                DrawAppsBody(dc, w, dark, primary, secondary, macBlue, searching);
            else if (_activeTab == 2)
                DrawFoldersBody(dc, w, dark, primary, secondary);
            else if (_activeTab == 3)
                DrawSystemBody(dc, w, dark, primary, secondary, macBlue);
            else
                DrawPowerBody(dc, w, dark, primary, secondary, macBlue, macRed);

            DrawCenteredBottomPill(dc, w, dark, primary, searching);
        });
    }

    /// <summary>
    /// Iconic concentric frosted-white top search pill (exact signature element from both reference images!).
    /// </summary>
    private void DrawConcentricSearchPill(ID2D1DeviceContext dc, float w, bool dark, bool searching)
    {
        var pillRect = new RectangleF(SearchMargin, SearchMargin, w - SearchMargin * 2f, SearchH);

        // Satin pearl-white frosted pill (high contrast & ultra-clean just like Image 2!)
        Color4 pillFill = dark
            ? new Color4(0.90f, 0.91f, 0.93f, 0.90f)
            : new Color4(1.00f, 1.00f, 1.00f, 0.92f);
        using (var pb = dc.CreateSolidColorBrush(pillFill))
            dc.FillRoundedRectangle(new RoundedRectangle(pillRect, SearchRadius, SearchRadius), pb);

        using (var prim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.65f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(pillRect, SearchRadius, SearchRadius), prim, 0.9f);

        float cy = pillRect.Y + pillRect.Height * 0.5f;

        // Left minimalist magnifying glass (loupe) icon
        float ix = pillRect.X + 24f;
        using (var iconBrush = dc.CreateSolidColorBrush(new Color4(0.14f, 0.16f, 0.20f, 0.90f)))
        {
            var lensCenter = new Vector2(ix - 1.6f, cy - 1.6f);
            float lensR = 6.0f;
            dc.DrawEllipse(new Ellipse(lensCenter, lensR, lensR), iconBrush, 1.85f);
            float d = lensR * 0.7071f;
            dc.DrawLine(
                new Vector2(lensCenter.X + d, lensCenter.Y + d),
                new Vector2(lensCenter.X + d + 4.4f, lensCenter.Y + d + 4.4f),
                iconBrush,
                2.0f);
        }

        float baseTextX = pillRect.X + 46f;
        float rightReserved = 136f;
        float maxTextW = MathF.Max(40f, pillRect.Width - (baseTextX - pillRect.X) - rightReserved);
        bool hasRawQuery = _searchQuery.Length > 0;

        // Measure exact typed text width (including trailing spaces) so the caret follows smoothly at 144Hz
        float desiredCaretOffset = 0f;
        if (hasRawQuery)
        {
            using var layout = _d2d.DWriteFactory.CreateTextLayout(_searchQuery, _searchFont, maxTextW, pillRect.Height);
            desiredCaretOffset = MathF.Min(maxTextW - 2f, layout.Metrics.WidthIncludingTrailingWhitespace + 2.5f);
        }
        if (MathF.Abs(desiredCaretOffset - _targetCaretOffsetDip) > 0.05f)
        {
            _targetCaretOffsetDip = desiredCaretOffset;
            EnsureAnimRunning();
        }

        _searchFont.TextAlignment = TextAlignment.Leading;
        if (!hasRawQuery)
        {
            using var phBrush = dc.CreateSolidColorBrush(new Color4(0.38f, 0.40f, 0.44f, 0.85f));
            dc.DrawText("Rechercher une app ou un paramètre…", _searchFont,
                new Vortice.Mathematics.Rect(baseTextX + 7f, pillRect.Y, maxTextW - 7f, pillRect.Height),
                phBrush);
        }
        else
        {
            using var txtBrush = dc.CreateSolidColorBrush(new Color4(0.08f, 0.10f, 0.14f, 0.96f));
            dc.DrawText(_searchQuery, _searchFont,
                new Vortice.Mathematics.Rect(baseTextX, pillRect.Y, maxTextW, pillRect.Height),
                txtBrush);
        }

        // Teal/sky-blue vertical caret bar smoothly gliding right after the typed text
        float caretX = baseTextX + Math.Clamp(_caretOffsetDip, 0f, maxTextW - 2f);
        using (var caretBrush = dc.CreateSolidColorBrush(new Color4(0.18f, 0.56f, 0.66f, _caretAlpha)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(caretX, cy - 11.5f, 2.0f, 23f), 1.0f, 1.0f), caretBrush);

        // Subtle soft-blue info chip inside pill (like "5 tools" in Image 1!)
        string chipText = searching
            ? $"{_displayedItems.Count} résultat{(_displayedItems.Count > 1 ? "s" : "")}"
            : $"{_favoritesStore.Items.Count} favoris";
        float chipW = 74f;
        var chipRect = new RectangleF(pillRect.Right - chipW - 44f, cy - 12f, chipW, 24f);
        _btnHits.Add(("pill_chip", chipRect, () => SwitchTab(_activeTab == 0 ? 1 : 0, clearSearch: true)));

        float chipHov = GetBtnHover("pill_chip");
        using (var cbg = dc.CreateSolidColorBrush(new Color4(0.75f, 0.86f, 0.96f, 0.72f + chipHov * 0.24f)))
            dc.FillRoundedRectangle(new RoundedRectangle(chipRect, 9f, 9f), cbg);
        using (var ctxt = dc.CreateSolidColorBrush(new Color4(0.08f, 0.44f, 0.76f, 0.98f)))
        {
            _badgeFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(chipText, _badgeFont, new Vortice.Mathematics.Rect(chipRect.X, chipRect.Y, chipRect.Width, chipRect.Height), ctxt);
        }

        // Far-right minimalist '+' (browse/add favorite) or '×' (clear search) button inside the white pill
        var plusRect = new RectangleF(pillRect.Right - 36f, cy - 14f, 28f, 28f);
        float plusHov = GetBtnHover("pill_plus");
        if (plusHov > 0.01f)
        {
            using var pHov = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.09f * plusHov));
            dc.FillEllipse(new Ellipse(new Vector2(plusRect.X + 14f, plusRect.Y + 14f), 11.5f + plusHov * 2.0f, 11.5f + plusHov * 2.0f), pHov);
        }

        using var plusBrush = dc.CreateSolidColorBrush(new Color4(0.32f, 0.35f, 0.40f, 0.92f));
        float px = plusRect.X + 14f;
        float py = plusRect.Y + 14f;

        if (searching)
        {
            _btnHits.Add(("pill_plus", plusRect, () =>
            {
                _searchQuery = string.Empty;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                _tileHover.Clear();
                RebuildDisplayedApps();
                TriggerContentTransition(0f);
                Redraw();
            }));
            dc.DrawLine(new Vector2(px - 4.8f, py - 4.8f), new Vector2(px + 4.8f, py + 4.8f), plusBrush, 1.6f);
            dc.DrawLine(new Vector2(px + 4.8f, py - 4.8f), new Vector2(px - 4.8f, py + 4.8f), plusBrush, 1.6f);
        }
        else
        {
            _btnHits.Add(("pill_plus", plusRect, () => SwitchTab(1, clearSearch: true)));
            dc.DrawLine(new Vector2(px - 5.5f, py), new Vector2(px + 5.5f, py), plusBrush, 1.65f);
            dc.DrawLine(new Vector2(px, py - 5.5f), new Vector2(px, py + 5.5f), plusBrush, 1.65f);
        }
    }

    /// <summary>
    /// Centered minimalist outlined white icon bar right beneath the search pill with a 144Hz gliding glass indicator!
    /// [★ Favoris] [⊞ Toutes] [📁 Dossiers] [⚙ Système]  |  [⏻ Alimentation]
    /// </summary>
    private void DrawCenteredModeIconRow(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, bool searching)
    {
        const float btnSize = 32f;
        const float divGap = 16f;

        // Gliding active tab glass pill indicator
        if (_tabPillAlpha > 0.01f)
        {
            var pillRect = new RectangleF(_tabPillX, TabRowY, btnSize, btnSize);
            using var pillBg = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.16f * _tabPillAlpha)
                : new Color4(0f, 0f, 0f, 0.11f * _tabPillAlpha));
            using var pillRim = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.24f * _tabPillAlpha)
                : new Color4(0f, 0f, 0f, 0.10f * _tabPillAlpha));
            var rr = new RoundedRectangle(pillRect, 9f, 9f);
            dc.FillRoundedRectangle(rr, pillBg);
            dc.DrawRoundedRectangle(rr, pillRim, 0.8f);
        }

        for (int i = 0; i < 5; i++)
        {
            int tabIdx = i;
            float x = GetTabX(i, w);

            // Subtle vertical hairline before the Power icon
            if (i == 4)
            {
                float divX = x - divGap * 0.5f;
                using var divB = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.14f));
                dc.DrawLine(new Vector2(divX, TabRowY + 7f), new Vector2(divX, TabRowY + btnSize - 7f), divB, 0.9f);
            }

            var rect = new RectangleF(x, TabRowY, btnSize, btnSize);
            string id = $"mode_{i}";
            _btnHits.Add((id, rect, () => SwitchTab(tabIdx, clearSearch: true)));

            bool active = !searching && _activeTab == i;
            float hov = GetBtnHover(id);

            if (!active && hov > 0.01f)
            {
                using var hovBg = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, 0.09f * hov)
                    : new Color4(0f, 0f, 0f, 0.06f * hov));
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 9f, 9f), hovBg);
            }

            float iconAlpha = active ? 1f : (0.68f + 0.32f * hov);
            using var iconBrush = dc.CreateSolidColorBrush(new Color4(primary.R, primary.G, primary.B, primary.A * iconAlpha));
            DrawModeBarIcon(dc, i, rect.X + btnSize * 0.5f, rect.Y + btnSize * 0.5f, iconBrush);
        }
    }

    private void DrawAppsBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, bool searching)
    {
        float gridLeft = 26f;
        float viewH = BodyBottom - BodyTop;

        using var sBrushBase = dc.CreateSolidColorBrush(secondary);

        if (_displayedItems.Count == 0)
        {
            _itemNameFont.TextAlignment = TextAlignment.Center;
            string msg = searching
                ? "Aucun résultat trouvé"
                : "Aucun favori — cliquez sur « Toutes les applications » puis clic droit";
            dc.DrawText(msg, _itemNameFont, new Vortice.Mathematics.Rect(24f, BodyTop + viewH * 0.36f, w - 48f, 24f), sBrushBase);
            return;
        }

        // Vertically center neatly when there's only 1 row (like Image 2's clean horizontal row!)
        int totalRows = (int)Math.Ceiling(_displayedItems.Count / (float)_cols);
        float verticalCenterOffset = totalRows == 1 ? MathF.Max(0f, (viewH - CellH) * 0.42f) : 0f;

        Matrix3x2 savedTransform = dc.Transform;
        int visibleOrder = 0;

        dc.PushAxisAlignedClip(new Vortice.RawRectF(14f, BodyTop, w - 12f, BodyBottom), AntialiasMode.PerPrimitive);
        try
        {
            for (int i = 0; i < _displayedItems.Count; i++)
            {
                int row = i / _cols;
                int col = i % _cols;

                // Center single row horizontally if fewer items than columns
                int itemsInThisRow = row == totalRows - 1 ? _displayedItems.Count - row * _cols : _cols;
                float rowLeft = totalRows == 1
                    ? (w - itemsInThisRow * _cellW) * 0.5f
                    : gridLeft;

                float cx = rowLeft + col * _cellW;
                float cy = BodyTop + verticalCenterOffset + row * CellH - _scrollOffset;

                if (cy + CellH < BodyTop - 4f || cy > BodyBottom + 4f)
                    continue;

                var cellRect = new RectangleF(cx + 5f, cy + 2f, _cellW - 10f, CellH - 4f);
                if (cy >= BodyTop - 16f && cy + CellH <= BodyBottom + 16f)
                    _appHits.Add((cellRect, i));

                ComputeItemCascade(visibleOrder++, out float itemAlpha, out float itemScale, out float slideDx, out float slideDy);
                if (itemAlpha <= 0.01f)
                    continue;

                float hov = GetTileHover(i);
                bool isTopMatch = searching && i == 0;
                float press = i == _pressedAppIndex ? _pressSquish : 0f;
                float combinedScale = itemScale * (1f - press * 0.055f);

                float centerX = cellRect.X + cellRect.Width * 0.5f;
                float centerY = cellRect.Y + cellRect.Height * 0.5f;
                if (MathF.Abs(combinedScale - 1f) > 0.001f || MathF.Abs(slideDx) > 0.05f || MathF.Abs(slideDy) > 0.05f)
                {
                    var local = Matrix3x2.CreateScale(combinedScale, combinedScale, new Vector2(centerX, centerY))
                                * Matrix3x2.CreateTranslation(slideDx, slideDy);
                    dc.Transform = local * savedTransform;
                }
                else
                {
                    dc.Transform = savedTransform;
                }

                if (isTopMatch)
                {
                    var rr = new RoundedRectangle(cellRect, 14f, 14f);
                    using var topBg = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, (0.22f + 0.12f * hov) * itemAlpha));
                    using var topRim = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, (0.50f + 0.25f * hov) * itemAlpha));
                    dc.FillRoundedRectangle(rr, topBg);
                    dc.DrawRoundedRectangle(rr, topRim, 0.95f);
                }
                else if (hov > 0.01f)
                {
                    using var hovBg = dc.CreateSolidColorBrush(dark
                        ? new Color4(1f, 1f, 1f, 0.11f * hov * itemAlpha)
                        : new Color4(0f, 0f, 0f, 0.07f * hov * itemAlpha));
                    dc.FillRoundedRectangle(new RoundedRectangle(cellRect, 14f, 14f), hovBg);
                }

                var entry = _displayedItems[i];
                float iconSize = 40f + 5.5f * hov;
                float ix = cellRect.X + (cellRect.Width - iconSize) * 0.5f;
                float iy = cellRect.Y + (entry.IsSetting ? 6f : 8f) - 3.2f * hov;

                using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, (0.12f + 0.12f * hov) * itemAlpha)))
                    dc.FillEllipse(new Ellipse(new Vector2(ix + iconSize * 0.5f, iy + iconSize + 1.5f + hov * 1.4f), iconSize * (0.33f + 0.04f * hov), 2.3f + hov * 0.5f), sh);

                using var pBrush = dc.CreateSolidColorBrush(WithAlpha(primary, itemAlpha));
                using var sBrush = dc.CreateSolidColorBrush(WithAlpha(secondary, itemAlpha));

                if (entry.App is not null)
                {
                    nint hIcon = _iconService.GetIconForPath(entry.App.LaunchPath);
                    ID2D1Bitmap1? bmp = GetCachedStartIconBitmap(hIcon);
                    if (bmp is not null)
                        dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), itemAlpha, InterpolationMode.HighQualityCubic, null, null);

                    if ((_activeTab == 1 || searching) && _favoritesStore.IsFavorite(entry.App.LaunchPath))
                    {
                        using var favDot = dc.CreateSolidColorBrush(new Color4(0.98f, 0.74f, 0.18f, 0.96f * itemAlpha));
                        dc.FillEllipse(new Ellipse(new Vector2(cellRect.Right - 10f, cellRect.Y + 10f), 2.6f, 2.6f), favDot);
                    }

                    string label = entry.DisplayName.Length <= 13 ? entry.DisplayName : entry.DisplayName[..12] + "…";
                    _itemNameFont.TextAlignment = TextAlignment.Center;
                    dc.DrawText(label, _itemNameFont,
                        new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Bottom - 26f, cellRect.Width - 4f, 18f), pBrush);
                }
                else if (entry.Setting is not null)
                {
                    DrawSettingTileBadge(dc, entry.Setting.IconKind, ix, iy, iconSize, hov, itemAlpha);

                    string label = entry.DisplayName.Length <= 14 ? entry.DisplayName : entry.DisplayName[..13] + "…";
                    _itemNameFont.TextAlignment = TextAlignment.Center;
                    dc.DrawText(label, _itemNameFont,
                        new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Bottom - 30f, cellRect.Width - 4f, 16f), pBrush);

                    if (!string.IsNullOrEmpty(entry.Subtitle))
                    {
                        _itemSubFont.TextAlignment = TextAlignment.Center;
                        dc.DrawText(entry.Subtitle, _itemSubFont,
                            new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Bottom - 15f, cellRect.Width - 4f, 13f), sBrush);
                    }
                }
            }
        }
        finally
        {
            dc.Transform = savedTransform;
            dc.PopAxisAlignedClip();
        }

        if (_maxScroll > 1f)
        {
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(26f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = BodyTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.34f * _scrollBarAlpha)
                : new Color4(0f, 0f, 0f, 0.24f * _scrollBarAlpha));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(w - 10f, thumbY, 3.5f, thumbH), 1.75f, 1.75f), sb);
        }
    }

    private ID2D1Bitmap1? GetCachedStartIconBitmap(nint hIcon)
    {
        if (hIcon == 0) return null;
        return _d2d.GetOrBakeTileBitmap($"start_hicon_{hIcon}", 96, (offDc, sz) =>
        {
            using ID2D1Bitmap? raw = _d2d.CreateBitmapFromHIcon(offDc, hIcon);
            if (raw is not null)
                offDc.DrawBitmap(raw, new Vortice.RawRectF(0f, 0f, sz, sz), 1f, InterpolationMode.HighQualityCubic, null, null);
        });
    }

    /// <summary>
    /// Exact visual replica of Image 2's macOS Sky-Blue Folders row with live element counts!
    /// </summary>
    private void DrawFoldersBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary)
    {
        float viewH = BodyBottom - BodyTop;
        int count = _folders.Count;
        float slotW = MathF.Min(118f, (w - 48f) / Math.Max(1, count));
        float startX = (w - slotW * count) * 0.5f;
        float rowY = BodyTop + MathF.Max(0f, (viewH - 96f) * 0.44f);

        Matrix3x2 savedTransform = dc.Transform;
        try
        {
            for (int i = 0; i < count; i++)
            {
                var folder = _folders[i];
                var rect = new RectangleF(startX + i * slotW + 4f, rowY, slotW - 8f, 94f);
                string id = $"fld_{i}";
                string path = folder.Path;
                _btnHits.Add((id, rect, () =>
                {
                    Close();
                    try { Process.Start(new ProcessStartInfo { FileName = Directory.Exists(path) ? path : "explorer.exe", UseShellExecute = true }); } catch { }
                }));

                ComputeItemCascade(i, out float alpha, out float scale, out float dx, out float dy);
                if (alpha <= 0.01f) continue;

                float hov = GetBtnHover(id);
                float press = id == _pressedBtnId ? _pressSquish : 0f;
                float s = scale * (1f - press * 0.055f);

                var local = Matrix3x2.CreateScale(s, s, new Vector2(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f))
                            * Matrix3x2.CreateTranslation(dx, dy);
                dc.Transform = local * savedTransform;

                if (hov > 0.01f)
                {
                    using var hoverBg = dc.CreateSolidColorBrush(dark
                        ? new Color4(1f, 1f, 1f, 0.11f * hov * alpha)
                        : new Color4(0f, 0f, 0f, 0.07f * hov * alpha));
                    dc.FillRoundedRectangle(new RoundedRectangle(rect, 14f, 14f), hoverBg);
                }

                float fW = 43f + 4.5f * hov;
                float fH = 33.5f + 3.5f * hov;
                float fx = rect.X + (rect.Width - fW) * 0.5f;
                float fy = rect.Y + 12f - 3.2f * hov;
                DrawMacBlueFolderIcon(dc, fx, fy, fW, fH, alpha);

                using var pBrush = dc.CreateSolidColorBrush(WithAlpha(primary, alpha));
                using var sBrush = dc.CreateSolidColorBrush(WithAlpha(secondary, alpha));

                _itemNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(folder.Name, _itemNameFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 54f, rect.Width, 18f), pBrush);

                _itemSubFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(folder.CountLabel, _itemSubFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 72f, rect.Width, 15f), sBrush);
            }
        }
        finally
        {
            dc.Transform = savedTransform;
        }
    }

    private void DrawMacBlueFolderIcon(ID2D1DeviceContext dc, float x, float y, float w, float h, float alpha = 1f)
    {
        // Back tab (macOS sky-blue folder back)
        using (var tabBrush = dc.CreateSolidColorBrush(new Color4(0.14f, 0.62f, 0.94f, alpha)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(x, y, w * 0.44f, h * 0.34f), 4.5f, 4.5f), tabBrush);

        // Front vibrant gradient body
        var bodyRect = new RectangleF(x, y + h * 0.15f, w, h * 0.85f);
        GradientStop[] stops =
        [
            new GradientStop(0.0f, new Color4(0.28f, 0.78f, 1.00f, alpha)),
            new GradientStop(1.0f, new Color4(0.02f, 0.54f, 0.92f, alpha))
        ];
        using var sc = dc.CreateGradientStopCollection(stops);
        using var grad = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(x, bodyRect.Top), new Vector2(x, bodyRect.Bottom)), sc);
        dc.FillRoundedRectangle(new RoundedRectangle(bodyRect, 5.5f, 5.5f), grad);

        // Subtle specular top lip
        using var lip = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.34f * alpha));
        dc.DrawLine(new Vector2(x + 5f, bodyRect.Top + 1.2f), new Vector2(x + w - 5f, bodyRect.Top + 1.2f), lip, 1.0f);
    }

    private void DrawSystemBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue)
    {
        (string Id, string Title, string Sub, Color4 Accent, int IconKind, Action OnClick)[] items =
        [
            ("sys_gb", "Réglages GlassBar", "Apparence & dock", new Color4(0.36f, 0.42f, 0.98f, 1f), 2, () => { Close(); _onOpenSettings(); }),
            ("sys_win", "Paramètres", "Système Windows", new Color4(0.04f, 0.56f, 0.98f, 1f), 3, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:"); }),
            ("sys_tm", "Tâches", "Performances PC", new Color4(0.18f, 0.78f, 0.45f, 1f), 5, () => { Close(); ShellActions.OpenSettingsUri("taskmgr.exe"); }),
            ("sys_ws", "Menu Windows", "Menu natif", new Color4(0.54f, 0.58f, 0.68f, 1f), 4, () => { Close(); _onOpenNativeStart(); })
        ];

        DrawIconCardRow(dc, w, dark, primary, secondary, items);
    }

    private void DrawPowerBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed)
    {
        (string Id, string Title, string Sub, Color4 Accent, int IconKind, Action OnClick)[] items =
        [
            ("pwr_lock", "Verrouiller", "Session Windows", new Color4(0.04f, 0.56f, 0.98f, 1f), 10, () => { Close(); ShellActions.LockSession(); }),
            ("pwr_sleep", "Mettre en veille", "Économie d'énergie", new Color4(0.56f, 0.38f, 0.96f, 1f), 11, () => { Close(); ShellActions.SleepComputer(); }),
            ("pwr_rst", "Redémarrer", "Relancer le PC", new Color4(0.96f, 0.62f, 0.16f, 1f), 12, () => { Close(); ShellActions.RestartComputer(); }),
            ("pwr_off", "Éteindre", "Arrêter le PC", macRed, 13, () => { Close(); ShellActions.ShutdownComputer(); })
        ];

        DrawIconCardRow(dc, w, dark, primary, secondary, items);
    }

    private void DrawIconCardRow(
        ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary,
        (string Id, string Title, string Sub, Color4 Accent, int IconKind, Action OnClick)[] items)
    {
        float viewH = BodyBottom - BodyTop;
        float slotW = MathF.Min(132f, (w - 48f) / items.Length);
        float startX = (w - slotW * items.Length) * 0.5f;
        float rowY = BodyTop + MathF.Max(0f, (viewH - 96f) * 0.44f);

        Matrix3x2 savedTransform = dc.Transform;
        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                var it = items[i];
                var rect = new RectangleF(startX + i * slotW + 5f, rowY, slotW - 10f, 94f);
                _btnHits.Add((it.Id, rect, it.OnClick));

                ComputeItemCascade(i, out float alpha, out float scale, out float dx, out float dy);
                if (alpha <= 0.01f) continue;

                float hov = GetBtnHover(it.Id);
                float press = it.Id == _pressedBtnId ? _pressSquish : 0f;
                float s = scale * (1f - press * 0.055f);

                var local = Matrix3x2.CreateScale(s, s, new Vector2(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f))
                            * Matrix3x2.CreateTranslation(dx, dy);
                dc.Transform = local * savedTransform;

                if (hov > 0.01f)
                {
                    using var hoverBg = dc.CreateSolidColorBrush(dark
                        ? new Color4(1f, 1f, 1f, 0.11f * hov * alpha)
                        : new Color4(0f, 0f, 0f, 0.07f * hov * alpha));
                    dc.FillRoundedRectangle(new RoundedRectangle(rect, 14f, 14f), hoverBg);
                }

                float bSize = 40f + 5.0f * hov;
                var badge = new RectangleF(rect.X + (rect.Width - bSize) * 0.5f, rect.Y + 8f - 3.0f * hov, bSize, bSize);
                using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, (0.12f + 0.12f * hov) * alpha)))
                    dc.FillEllipse(new Ellipse(new Vector2(badge.X + bSize * 0.5f, badge.Bottom + 1.5f + hov), bSize * 0.34f, 2.2f), sh);

                using (var bBg = dc.CreateSolidColorBrush(new Color4(it.Accent.R, it.Accent.G, it.Accent.B, (0.84f + 0.14f * hov) * alpha)))
                    dc.FillRoundedRectangle(new RoundedRectangle(badge, 12f, 12f), bBg);
                using (var bRim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, (0.28f + 0.16f * hov) * alpha)))
                    dc.DrawRoundedRectangle(new RoundedRectangle(badge, 12f, 12f), bRim, 0.85f);

                using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f * alpha));
                DrawCenterGlyph(dc, it.IconKind, badge.X + bSize * 0.5f, badge.Y + bSize * 0.5f, whiteBrush);

                using var pBrush = dc.CreateSolidColorBrush(WithAlpha(primary, alpha));
                using var sBrush = dc.CreateSolidColorBrush(WithAlpha(secondary, alpha));

                _itemNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(it.Title, _itemNameFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 54f, rect.Width, 18f), pBrush);

                _itemSubFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(it.Sub, _itemSubFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 72f, rect.Width, 15f), sBrush);
            }
        }
        finally
        {
            dc.Transform = savedTransform;
        }
    }

    /// <summary>
    /// Centered translucent frosted bottom pill button with smooth 144Hz hover glow & tactile press!
    /// </summary>
    private void DrawCenteredBottomPill(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, bool searching)
    {
        string label;
        Action onClick;

        if (searching)
        {
            label = "Effacer la recherche";
            onClick = () =>
            {
                _searchQuery = string.Empty;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                _tileHover.Clear();
                RebuildDisplayedApps();
                TriggerContentTransition(0f);
                Redraw();
            };
        }
        else if (_activeTab == 0)
        {
            label = "Toutes les applications";
            onClick = () => SwitchTab(1, clearSearch: true);
        }
        else if (_activeTab == 1)
        {
            label = "Retour aux Favoris";
            onClick = () => SwitchTab(0, clearSearch: true);
        }
        else if (_activeTab == 2)
        {
            label = "Ouvrir l'Explorateur";
            onClick = () => { Close(); ShellActions.OpenExplorer(); };
        }
        else
        {
            label = "Réglages GlassBar";
            onClick = () => { Close(); _onOpenSettings(); };
        }

        float pillW = MathF.Max(148f, label.Length * 7.2f + 34f);
        var rect = new RectangleF((w - pillW) * 0.5f, BottomPillY, pillW, BottomPillH);
        _btnHits.Add(("bottom_pill", rect, onClick));

        float hov = GetBtnHover("bottom_pill");
        float press = _pressedBtnId == "bottom_pill" ? _pressSquish : 0f;
        float s = 1f + 0.025f * hov - 0.045f * press;

        Matrix3x2 savedTransform = dc.Transform;
        if (MathF.Abs(s - 1f) > 0.001f)
            dc.Transform = Matrix3x2.CreateScale(s, s, new Vector2(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f)) * savedTransform;

        try
        {
            Color4 bgCol = dark
                ? new Color4(1f, 1f, 1f, 0.12f + 0.11f * hov)
                : new Color4(0f, 0f, 0f, 0.08f + 0.07f * hov);
            Color4 rimCol = dark
                ? new Color4(1f, 1f, 1f, 0.14f + 0.14f * hov)
                : new Color4(0f, 0f, 0f, 0.08f + 0.06f * hov);

            using var bg = dc.CreateSolidColorBrush(bgCol);
            using var rim = dc.CreateSolidColorBrush(rimCol);
            using var txt = dc.CreateSolidColorBrush(primary);

            var rr = new RoundedRectangle(rect, 10f, 10f);
            dc.FillRoundedRectangle(rr, bg);
            dc.DrawRoundedRectangle(rr, rim, 0.8f);

            _pillBtnFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(label, _pillBtnFont, new Vortice.Mathematics.Rect(rect.X, rect.Y, rect.Width, rect.Height), txt);
        }
        finally
        {
            dc.Transform = savedTransform;
        }
    }

    private static void DrawModeBarIcon(ID2D1DeviceContext dc, int idx, float cx, float cy, ID2D1Brush brush)
    {
        switch (idx)
        {
            case 0: // Favoris (clean star / sparkle outline)
                dc.DrawLine(new Vector2(cx, cy - 6.8f), new Vector2(cx, cy + 6.8f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 6.8f, cy), new Vector2(cx + 6.8f, cy), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 4.4f, cy - 4.4f), new Vector2(cx + 4.4f, cy + 4.4f), brush, 1.2f);
                dc.DrawLine(new Vector2(cx + 4.4f, cy - 4.4f), new Vector2(cx - 4.4f, cy + 4.4f), brush, 1.2f);
                break;

            case 1: // Toutes les apps (2x2 clean outlined grid)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy - 6.2f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.0f, cy - 6.2f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy + 1.0f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.0f, cy + 1.0f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                break;

            case 2: // Dossiers (clean outlined folder matching Image 2!)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.0f, cy - 4.2f, 14.0f, 9.6f), 2.0f, 2.0f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 6.8f, cy - 4.2f), new Vector2(cx - 1.5f, cy - 6.4f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 1.5f, cy - 6.4f), new Vector2(cx + 1.5f, cy - 4.2f), brush, 1.4f);
                break;

            case 3: // Système (clean sliders)
                dc.DrawLine(new Vector2(cx - 6.8f, cy - 3.0f), new Vector2(cx + 6.8f, cy - 3.0f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.2f, cy - 3.0f), 2.3f, 2.3f), brush);
                dc.DrawLine(new Vector2(cx - 6.8f, cy + 3.0f), new Vector2(cx + 6.8f, cy + 3.0f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.2f, cy + 3.0f), 2.3f, 2.3f), brush);
                break;

            case 4: // Alimentation (clean power symbol)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 1.0f), 5.6f, 5.6f), brush, 1.45f);
                dc.DrawLine(new Vector2(cx, cy - 6.5f), new Vector2(cx, cy + 0.2f), brush, 1.55f);
                break;
        }
    }

    private static void DrawCenterGlyph(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush brush)
    {
        switch (kind)
        {
            case 2: // Sliders
                dc.DrawLine(new Vector2(cx - 7f, cy - 3.5f), new Vector2(cx + 7f, cy - 3.5f), brush, 1.7f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.4f, cy - 3.5f), 2.8f, 2.8f), brush);
                dc.DrawLine(new Vector2(cx - 7f, cy + 3.5f), new Vector2(cx + 7f, cy + 3.5f), brush, 1.7f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.4f, cy + 3.5f), 2.8f, 2.8f), brush);
                break;
            case 3: // Settings gear
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.2f, 6.2f), brush, 1.75f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.4f, 2.4f), brush, 1.5f);
                break;
            case 4: // Windows 4 tiles
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy - 6.2f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.8f, cy - 6.2f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy + 0.8f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.8f, cy + 0.8f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                break;
            case 5: // Task Manager pulse
                dc.DrawLine(new Vector2(cx - 7.5f, cy + 1.5f), new Vector2(cx - 3.2f, cy + 1.5f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx - 3.2f, cy + 1.5f), new Vector2(cx - 0.6f, cy - 6.0f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx - 0.6f, cy - 6.0f), new Vector2(cx + 2.2f, cy + 5.2f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx + 2.2f, cy + 5.2f), new Vector2(cx + 4.2f, cy + 0.8f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx + 4.2f, cy + 0.8f), new Vector2(cx + 7.5f, cy + 0.8f), brush, 1.75f);
                break;
            case 10: // Lock
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.6f, cy - 0.6f, 11.2f, 8.0f), 2.0f, 2.0f), brush, 1.7f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 3.4f, cy - 6.8f, 6.8f, 7.0f), 3.4f, 3.4f), brush, 1.65f);
                break;
            case 11: // Sleep
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.2f, 6.2f), brush, 1.75f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.6f, cy - 2.2f), 2.6f, 2.6f), brush);
                break;
            case 12: // Restart
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.0f, 6.0f), brush, 1.75f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 4.2f, cy - 3.8f), 2.3f, 2.3f), brush);
                break;
            case 13: // Power
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 1.0f), 6.0f, 6.0f), brush, 1.8f);
                dc.DrawLine(new Vector2(cx, cy - 7.2f), new Vector2(cx, cy + 0.4f), brush, 1.95f);
                break;
        }
    }

    private static void DrawSettingTileBadge(ID2D1DeviceContext dc, SettingIconKind kind, float x, float y, float size, float hover, float alpha = 1f)
    {
        (Color4 topCol, Color4 botCol) = kind switch
        {
            SettingIconKind.GlassBar  => (new Color4(0.42f, 0.48f, 1.00f, 1f), new Color4(0.24f, 0.30f, 0.88f, 1f)),
            SettingIconKind.Display   => (new Color4(0.18f, 0.66f, 1.00f, 1f), new Color4(0.04f, 0.44f, 0.92f, 1f)),
            SettingIconKind.Sound     => (new Color4(1.00f, 0.40f, 0.48f, 1f), new Color4(0.86f, 0.22f, 0.34f, 1f)),
            SettingIconKind.Bell      => (new Color4(1.00f, 0.46f, 0.36f, 1f), new Color4(0.88f, 0.28f, 0.22f, 1f)),
            SettingIconKind.Battery   => (new Color4(0.26f, 0.84f, 0.48f, 1f), new Color4(0.12f, 0.66f, 0.34f, 1f)),
            SettingIconKind.Storage   => (new Color4(0.56f, 0.60f, 0.68f, 1f), new Color4(0.38f, 0.42f, 0.50f, 1f)),
            SettingIconKind.Bluetooth => (new Color4(0.14f, 0.54f, 1.00f, 1f), new Color4(0.04f, 0.36f, 0.88f, 1f)),
            SettingIconKind.Wifi      => (new Color4(0.12f, 0.58f, 1.00f, 1f), new Color4(0.02f, 0.42f, 0.90f, 1f)),
            SettingIconKind.Network   => (new Color4(0.16f, 0.68f, 0.96f, 1f), new Color4(0.04f, 0.48f, 0.82f, 1f)),
            SettingIconKind.Palette   => (new Color4(0.84f, 0.38f, 0.96f, 1f), new Color4(0.58f, 0.22f, 0.84f, 1f)),
            SettingIconKind.Apps      => (new Color4(0.24f, 0.60f, 1.00f, 1f), new Color4(0.10f, 0.40f, 0.88f, 1f)),
            SettingIconKind.User      => (new Color4(0.46f, 0.54f, 0.98f, 1f), new Color4(0.28f, 0.36f, 0.84f, 1f)),
            SettingIconKind.Lock      => (new Color4(0.36f, 0.50f, 0.96f, 1f), new Color4(0.20f, 0.34f, 0.80f, 1f)),
            SettingIconKind.Clock     => (new Color4(0.26f, 0.28f, 0.34f, 1f), new Color4(0.14f, 0.16f, 0.20f, 1f)),
            SettingIconKind.Globe     => (new Color4(0.14f, 0.72f, 0.82f, 1f), new Color4(0.06f, 0.52f, 0.66f, 1f)),
            SettingIconKind.Game      => (new Color4(0.62f, 0.38f, 0.98f, 1f), new Color4(0.42f, 0.22f, 0.82f, 1f)),
            SettingIconKind.Shield    => (new Color4(0.20f, 0.78f, 0.46f, 1f), new Color4(0.10f, 0.58f, 0.34f, 1f)),
            SettingIconKind.Update    => (new Color4(0.14f, 0.62f, 1.00f, 1f), new Color4(0.04f, 0.42f, 0.86f, 1f)),
            SettingIconKind.Camera    => (new Color4(0.48f, 0.52f, 0.60f, 1f), new Color4(0.30f, 0.34f, 0.42f, 1f)),
            SettingIconKind.Mic       => (new Color4(0.98f, 0.44f, 0.34f, 1f), new Color4(0.82f, 0.26f, 0.20f, 1f)),
            SettingIconKind.Terminal  => (new Color4(0.24f, 0.26f, 0.30f, 1f), new Color4(0.12f, 0.14f, 0.18f, 1f)),
            SettingIconKind.Tool      => (new Color4(0.56f, 0.60f, 0.68f, 1f), new Color4(0.36f, 0.40f, 0.48f, 1f)),
            _                         => (new Color4(0.60f, 0.64f, 0.70f, 1f), new Color4(0.40f, 0.44f, 0.50f, 1f))
        };

        var rect = new RectangleF(x, y, size, size);
        float radius = size * 0.27f;

        GradientStop[] stops =
        [
            new GradientStop(0.0f, WithAlpha(topCol, alpha)),
            new GradientStop(1.0f, WithAlpha(botCol, alpha))
        ];
        using (var sc = dc.CreateGradientStopCollection(stops))
        using (var grad = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(x, y), new Vector2(x, y + size)), sc))
        {
            dc.FillRoundedRectangle(new RoundedRectangle(rect, radius, radius), grad);
        }

        using (var rim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, (0.26f + 0.18f * hover) * alpha)))
            dc.DrawRoundedRectangle(new RoundedRectangle(rect, radius, radius), rim, 0.85f);

        using var white = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f * alpha));
        float cx = x + size * 0.5f;
        float cy = y + size * 0.5f;
        DrawSettingGlyph(dc, kind, cx, cy, white);
    }

    private static void DrawSettingGlyph(ID2D1DeviceContext dc, SettingIconKind kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case SettingIconKind.GlassBar:
                DrawCenterGlyph(dc, 2, cx, cy, b);
                break;

            case SettingIconKind.Display:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 8f, cy - 6.2f, 16f, 10.2f), 1.8f, 1.8f), b, 1.65f);
                dc.DrawLine(new Vector2(cx, cy + 4.0f), new Vector2(cx, cy + 7.0f), b, 1.65f);
                dc.DrawLine(new Vector2(cx - 4.2f, cy + 7.2f), new Vector2(cx + 4.2f, cy + 7.2f), b, 1.65f);
                break;

            case SettingIconKind.Sound:
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.2f, cy - 2.6f, 3.6f, 5.2f), 0.9f, 0.9f), b);
                dc.DrawLine(new Vector2(cx - 3.6f, cy - 2.6f), new Vector2(cx + 0.6f, cy - 5.8f), b, 1.6f);
                dc.DrawLine(new Vector2(cx - 3.6f, cy + 2.6f), new Vector2(cx + 0.6f, cy + 5.8f), b, 1.6f);
                dc.DrawLine(new Vector2(cx + 0.6f, cy - 5.8f), new Vector2(cx + 0.6f, cy + 5.8f), b, 1.6f);
                dc.DrawLine(new Vector2(cx + 3.8f, cy - 2.8f), new Vector2(cx + 3.8f, cy + 2.8f), b, 1.55f);
                dc.DrawLine(new Vector2(cx + 6.8f, cy - 4.8f), new Vector2(cx + 6.8f, cy + 4.8f), b, 1.55f);
                break;

            case SettingIconKind.Bell:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy - 6.2f, 10.4f, 9.6f), 4.8f, 4.8f), b, 1.65f);
                dc.DrawLine(new Vector2(cx - 7.0f, cy + 3.4f), new Vector2(cx + 7.0f, cy + 3.4f), b, 1.65f);
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 6.2f), 1.8f, 1.8f), b);
                break;

            case SettingIconKind.Battery:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 8.2f, cy - 4.4f, 14.4f, 8.8f), 2.0f, 2.0f), b, 1.6f);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.8f, cy - 2.2f, 8.4f, 4.4f), 1.0f, 1.0f), b);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 6.8f, cy - 2.0f, 2.0f, 4.0f), 0.8f, 0.8f), b);
                break;

            case SettingIconKind.Storage:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.8f, cy - 4.6f, 15.6f, 9.2f), 2.2f, 2.2f), b, 1.6f);
                dc.DrawLine(new Vector2(cx - 5.0f, cy + 1.2f), new Vector2(cx + 1.5f, cy + 1.2f), b, 1.5f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 4.8f, cy + 1.2f), 1.3f, 1.3f), b);
                break;

            case SettingIconKind.Bluetooth:
                dc.DrawLine(new Vector2(cx, cy - 7.4f), new Vector2(cx, cy + 7.4f), b, 1.6f);
                dc.DrawLine(new Vector2(cx, cy - 7.4f), new Vector2(cx + 4.6f, cy - 3.2f), b, 1.55f);
                dc.DrawLine(new Vector2(cx + 4.6f, cy - 3.2f), new Vector2(cx - 4.2f, cy + 3.4f), b, 1.55f);
                dc.DrawLine(new Vector2(cx, cy + 7.4f), new Vector2(cx + 4.6f, cy + 3.2f), b, 1.55f);
                dc.DrawLine(new Vector2(cx + 4.6f, cy + 3.2f), new Vector2(cx - 4.2f, cy - 3.4f), b, 1.55f);
                break;

            case SettingIconKind.Wifi:
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 5.2f), 1.8f, 1.8f), b);
                dc.DrawLine(new Vector2(cx - 3.6f, cy + 1.6f), new Vector2(cx, cy - 0.2f), b, 1.6f);
                dc.DrawLine(new Vector2(cx, cy - 0.2f), new Vector2(cx + 3.6f, cy + 1.6f), b, 1.6f);
                dc.DrawLine(new Vector2(cx - 6.8f, cy - 1.8f), new Vector2(cx, cy - 4.8f), b, 1.65f);
                dc.DrawLine(new Vector2(cx, cy - 4.8f), new Vector2(cx + 6.8f, cy - 1.8f), b, 1.65f);
                break;

            case SettingIconKind.Network:
            case SettingIconKind.Globe:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.8f, 6.8f), b, 1.6f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 3.2f, 6.8f), b, 1.3f);
                dc.DrawLine(new Vector2(cx - 6.6f, cy), new Vector2(cx + 6.6f, cy), b, 1.35f);
                break;

            case SettingIconKind.Mouse:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.8f, cy - 7.0f, 9.6f, 14.0f), 4.8f, 4.8f), b, 1.65f);
                dc.DrawLine(new Vector2(cx, cy - 4.2f), new Vector2(cx, cy - 1.2f), b, 1.65f);
                break;

            case SettingIconKind.Keyboard:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 8.0f, cy - 4.8f, 16.0f, 9.6f), 2.0f, 2.0f), b, 1.55f);
                dc.DrawLine(new Vector2(cx - 5.2f, cy - 1.5f), new Vector2(cx + 5.2f, cy - 1.5f), b, 1.4f);
                dc.DrawLine(new Vector2(cx - 4.0f, cy + 2.0f), new Vector2(cx + 4.0f, cy + 2.0f), b, 1.4f);
                break;

            case SettingIconKind.Printer:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.4f, cy - 2.6f, 14.8f, 7.2f), 1.8f, 1.8f), b, 1.55f);
                dc.DrawRectangle(new Vortice.RawRectF(cx - 4.4f, cy - 6.6f, cx + 4.4f, cy - 2.6f), b, 1.45f);
                dc.DrawRectangle(new Vortice.RawRectF(cx - 4.4f, cy + 2.0f, cx + 4.4f, cy + 6.8f), b, 1.45f);
                break;

            case SettingIconKind.Palette:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.6f, 6.6f), b, 1.65f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.6f, cy - 2.0f), 1.4f, 1.4f), b);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.0f, cy - 2.6f), 1.4f, 1.4f), b);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.2f, cy + 2.4f), 1.4f, 1.4f), b);
                break;

            case SettingIconKind.Apps:
                DrawCenterGlyph(dc, 4, cx, cy, b);
                break;

            case SettingIconKind.User:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy - 3.2f), 3.2f, 3.2f), b, 1.65f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy + 1.6f, 12.4f, 5.8f), 3.6f, 3.6f), b, 1.65f);
                break;

            case SettingIconKind.Lock:
                DrawCenterGlyph(dc, 10, cx, cy, b);
                break;

            case SettingIconKind.Clock:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.8f, 6.8f), b, 1.65f);
                dc.DrawLine(new Vector2(cx, cy), new Vector2(cx, cy - 4.2f), b, 1.6f);
                dc.DrawLine(new Vector2(cx, cy), new Vector2(cx + 3.4f, cy + 1.6f), b, 1.6f);
                break;

            case SettingIconKind.Game:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.8f, cy - 4.2f, 15.6f, 8.4f), 3.8f, 3.8f), b, 1.6f);
                dc.DrawLine(new Vector2(cx - 4.6f, cy), new Vector2(cx - 1.4f, cy), b, 1.45f);
                dc.DrawLine(new Vector2(cx - 3.0f, cy - 1.6f), new Vector2(cx - 3.0f, cy + 1.6f), b, 1.45f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 3.8f, cy - 1.0f), 1.2f, 1.2f), b);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.0f, cy + 1.4f), 1.2f, 1.2f), b);
                break;

            case SettingIconKind.Shield:
                dc.DrawLine(new Vector2(cx, cy - 7.2f), new Vector2(cx + 6.0f, cy - 4.2f), b, 1.65f);
                dc.DrawLine(new Vector2(cx + 6.0f, cy - 4.2f), new Vector2(cx + 4.8f, cy + 2.6f), b, 1.65f);
                dc.DrawLine(new Vector2(cx + 4.8f, cy + 2.6f), new Vector2(cx, cy + 7.2f), b, 1.65f);
                dc.DrawLine(new Vector2(cx, cy + 7.2f), new Vector2(cx - 4.8f, cy + 2.6f), b, 1.65f);
                dc.DrawLine(new Vector2(cx - 4.8f, cy + 2.6f), new Vector2(cx - 6.0f, cy - 4.2f), b, 1.65f);
                dc.DrawLine(new Vector2(cx - 6.0f, cy - 4.2f), new Vector2(cx, cy - 7.2f), b, 1.65f);
                break;

            case SettingIconKind.Update:
                DrawCenterGlyph(dc, 12, cx, cy, b);
                break;

            case SettingIconKind.Camera:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.6f, cy - 4.6f, 15.2f, 10.0f), 2.2f, 2.2f), b, 1.6f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.4f), 2.8f, 2.8f), b, 1.55f);
                break;

            case SettingIconKind.Mic:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 2.8f, cy - 7.0f, 5.6f, 8.8f), 2.8f, 2.8f), b, 1.6f);
                dc.DrawLine(new Vector2(cx, cy + 4.2f), new Vector2(cx, cy + 7.2f), b, 1.6f);
                dc.DrawLine(new Vector2(cx - 3.6f, cy + 7.2f), new Vector2(cx + 3.6f, cy + 7.2f), b, 1.6f);
                break;

            case SettingIconKind.Terminal:
                dc.DrawLine(new Vector2(cx - 6.2f, cy - 3.4f), new Vector2(cx - 2.0f, cy), b, 1.75f);
                dc.DrawLine(new Vector2(cx - 2.0f, cy), new Vector2(cx - 6.2f, cy + 3.4f), b, 1.75f);
                dc.DrawLine(new Vector2(cx + 0.6f, cy + 3.4f), new Vector2(cx + 6.4f, cy + 3.4f), b, 1.75f);
                break;

            case SettingIconKind.Tool:
            case SettingIconKind.Gear:
            default:
                DrawCenterGlyph(dc, 3, cx, cy, b);
                break;
        }
    }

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
                    if (!string.IsNullOrEmpty(_searchQuery))
                    {
                        _searchQuery = string.Empty;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        _tileHover.Clear();
                        ResetCaretBlink();
                        RebuildDisplayedApps();
                        TriggerContentTransition(0f);
                        Redraw();
                    }
                    else if (_activeTab != 0)
                    {
                        ResetCaretBlink();
                        SwitchTab(0, clearSearch: true);
                    }
                    else
                    {
                        Close();
                    }
                    return 0;
                }
                if (vk == HostWin32.VK_BACK && _searchQuery.Length > 0)
                {
                    _searchQuery = _searchQuery[..^1];
                    _scrollOffset = 0f;
                    _targetScrollOffset = 0f;
                    _tileHover.Clear();
                    ResetCaretBlink();
                    RebuildDisplayedApps();
                    TriggerContentTransition(0f, soft: true);
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_RETURN && _displayedItems.Count > 0 && (!string.IsNullOrWhiteSpace(_searchQuery) || _activeTab is 0 or 1))
                {
                    var top = _displayedItems[0];
                    LaunchEntry(top);
                    return 0;
                }
                return 0;

            case HostWin32.WM_CHAR:
                char ch = (char)wParam;
                if (!char.IsControl(ch) && _searchQuery.Length < 44)
                {
                    _searchQuery += ch;
                    _scrollOffset = 0f;
                    _targetScrollOffset = 0f;
                    _tileHover.Clear();
                    ResetCaretBlink();
                    RebuildDisplayedApps();
                    TriggerContentTransition(0f, soft: true);
                    Redraw();
                }
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_maxScroll > 0f && (!string.IsNullOrWhiteSpace(_searchQuery) || _activeTab is 0 or 1))
                {
                    _targetScrollOffset = Math.Clamp(_targetScrollOffset - (delta > 0 ? 78f : -78f), 0f, _maxScroll);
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
                if (_hoveredId is not null || _hoveredAppIndex != -1 || _pressedAppIndex != -1 || _pressedBtnId is not null)
                {
                    _hoveredId = null;
                    _hoveredAppIndex = -1;
                    _pressedAppIndex = -1;
                    _pressedBtnId = null;
                    EnsureAnimRunning();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                _pressedBtnId = _hoveredId;
                _pressedAppIndex = _hoveredAppIndex;
                EnsureAnimRunning();
                return 0;

            case HostWin32.WM_LBUTTONUP:
                _pressedBtnId = null;
                _pressedAppIndex = -1;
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

        string? nextBtn = null;
        foreach (var (id, rect, _) in _btnHits)
        {
            if (rect.Contains(lx, ly))
            {
                nextBtn = id;
                break;
            }
        }

        int nextApp = -1;
        if (nextBtn is null && ly >= BodyTop && ly <= BodyBottom)
        {
            foreach (var (rect, idx) in _appHits)
            {
                if (rect.Contains(lx, ly))
                {
                    nextApp = idx;
                    break;
                }
            }
        }

        if (nextBtn != _hoveredId || nextApp != _hoveredAppIndex)
        {
            _hoveredId = nextBtn;
            _hoveredAppIndex = nextApp;
            EnsureAnimRunning();
        }
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);

        if (_hoveredId is not null)
        {
            var hit = _btnHits.FirstOrDefault(b => b.Id == _hoveredId);
            hit.OnClick?.Invoke();
            return;
        }

        if (_hoveredAppIndex >= 0 && _hoveredAppIndex < _displayedItems.Count)
        {
            var entry = _displayedItems[_hoveredAppIndex];
            LaunchEntry(entry);
        }
    }

    private void LaunchEntry(DisplayedEntry entry)
    {
        Close();
        if (entry.App is not null)
            StartMenuAppsScanner.Launch(entry.App);
        else if (entry.Setting is not null)
            WindowsSettingsCatalog.Launch(entry.Setting, _onOpenSettings);
    }

    private void HandleRightClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredAppIndex < 0 || _hoveredAppIndex >= _displayedItems.Count) return;

        var entry = _displayedItems[_hoveredAppIndex];
        if (!HostWin32.GetCursorPos(out var pt))
            return;

        _onShowItemContextMenu(entry.App, entry.Setting, pt.X, pt.Y);
    }

    public void RefreshAfterContextAction()
    {
        if (_disposed) return;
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
        _badgeFont.Dispose();
        _itemNameFont.Dispose();
        _itemSubFont.Dispose();
        _pillBtnFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
