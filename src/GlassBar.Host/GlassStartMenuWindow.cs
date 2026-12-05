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
using Windows.Graphics.DirectX;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinSize = Windows.Foundation.Size;

namespace GlassBar.Host;

/// <summary>
/// Compact opaque matte Start Menu modeled on the Lucent design language:
/// - Compact 468x448 matte card with independent Dark &amp; Light themes configurable in GlassBar Settings (zero translucent glass)
/// - Full-width search pill with live Spotlight filtering (apps + 60+ Windows Settings) and 144Hz gliding caret
/// - 6-column Pinned / All Apps grid with GPU-cached high-res icons and right-click context menu
/// - Clean 2x3 quick-options grid (Wi-Fi, Luminosité, Bluetooth, Son, Paramètres Windows, Réglages GlassBar) without toggle clutter
/// - Tinted bottom profile &amp; action bar (user profile, settings sliders, all-apps grid toggle, inline power menu)
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 24f;
    private const float CardW = 468f;
    private const float CardH = 448f;
    private const float OuterRadius = 18f;

    private const float SearchX = 14f;
    private const float SearchY = 14f;
    private const float SearchW = CardW - 28f;
    private const float SearchH = 34f;
    private const float SearchRadius = 11f;

    private const float SectionHeaderY = 58f;
    private const float AppsGridTop = 82f;
    private const float HomeAppsGridBottom = 220f;
    private const float DividerY = 228f;
    private const float QuickGridTop = 238f;
    private const float FooterH = 48f;
    private const float FooterY = CardH - FooterH; // 400
    private const float FullAppsBottom = FooterY - 8f; // 392

    private const int Cols = 6;
    private const float GridPadX = 14f;
    private const float CellW = (CardW - GridPadX * 2f) / Cols; // 73.33
    private const float CellH = 68f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private readonly float _dpiScale;

    private readonly PinnedAppsStore _pinnedStore;
    private readonly StartFavoritesStore _favoritesStore;
    private readonly PinnedAppIconService _iconService;
    private readonly string _networkStatus;
    private readonly string _audioStatus;
    private readonly string _brightnessStatus;
    private readonly Action _onOpenSettings;
    private readonly Action _onOpenNetwork;
    private readonly Action _onOpenBrightness;
    private readonly Action _onOpenAudio;
    private readonly Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> _onShowItemContextMenu;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly SpriteVisual _shadowVisual;
    private readonly DropShadow _dropShadow;
    private readonly SpriteVisual _cardVisual;
    private readonly CompositionDrawingSurface _surface;
    private readonly CompositionSurfaceBrush _surfaceBrush;

    private sealed record DisplayedEntry(StartMenuAppItem? App, WindowsSettingSearchItem? Setting)
    {
        public string DisplayName => App?.Name ?? Setting!.Title;
        public string? Subtitle => Setting?.Category;
        public bool IsSetting => Setting is not null;
    }

    private readonly IReadOnlyList<StartMenuAppItem> _allApps;
    private List<DisplayedEntry> _displayedItems = [];

    private bool _showAllApps;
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

    private float _contentTransitionElapsed;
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
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _itemNameFont;
    private readonly IDWriteTextFormat _itemSubFont;
    private readonly IDWriteTextFormat _optionTitleFont;
    private readonly IDWriteTextFormat _optionSubFont;
    private readonly IDWriteTextFormat _footerUserFont;
    private readonly IDWriteTextFormat _badgeFont;

    public nint Hwnd { get; }
    public bool SuppressAutoClose { get; set; }

    private bool IsDark => string.Equals(_settings.StartMenuTheme, "dark", StringComparison.OrdinalIgnoreCase);

    public GlassStartMenuWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int dockTopY,
        Compositor compositor,
        Direct2DContext d2d,
        GlassTheme theme,
        GlassBarSettings settings,
        PinnedAppsStore pinnedStore,
        StartFavoritesStore favoritesStore,
        PinnedAppIconService iconService,
        string networkStatus,
        string audioStatus,
        string brightnessStatus,
        Action onOpenSettings,
        Action onOpenNetwork,
        Action onOpenBrightness,
        Action onOpenAudio,
        Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> onShowItemContextMenu,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _settings = settings;
        _dpiScale = monitor.ScaleFactor;
        _pinnedStore = pinnedStore;
        _favoritesStore = favoritesStore;
        _iconService = iconService;
        _networkStatus = networkStatus;
        _audioStatus = audioStatus;
        _brightnessStatus = brightnessStatus;
        _onOpenSettings = onOpenSettings;
        _onOpenNetwork = onOpenNetwork;
        _onOpenBrightness = onOpenBrightness;
        _onOpenAudio = onOpenAudio;
        _onShowItemContextMenu = onShowItemContextMenu;
        _onClosed = onClosed;

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        SeedFavoritesIfNeeded();
        RebuildDisplayedApps();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _searchFont = MakeFmt(dw, font, FontWeight.Normal, 13.0f);
        _sectionFont = MakeFmt(dw, font, FontWeight.SemiBold, 11.8f);
        _itemNameFont = MakeFmt(dw, font, FontWeight.Normal, 10.3f);
        _itemSubFont = MakeFmt(dw, font, FontWeight.Normal, 9.6f);
        _optionTitleFont = MakeFmt(dw, font, FontWeight.Medium, 11.6f);
        _optionSubFont = MakeFmt(dw, font, FontWeight.Normal, 10.0f);
        _footerUserFont = MakeFmt(dw, font, FontWeight.Medium, 12.0f);
        _badgeFont = MakeFmt(dw, font, FontWeight.SemiBold, 10.4f);

        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        // Anchor left edge cleanly above the Start button / left side of the dock (matching reference!)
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

        int cardWPx = (int)MathF.Ceiling(CardW * _dpiScale);
        int cardHPx = (int)MathF.Ceiling(CardH * _dpiScale);
        float cardXPx = MathF.Round(PadDip * _dpiScale);
        float cardYPx = MathF.Round(PadDip * _dpiScale);

        // Soft diffused shadow behind the compact matte card
        _shadowVisual = _compositor.CreateSpriteVisual();
        _shadowVisual.Size = new Vector2(cardWPx, cardHPx);
        _shadowVisual.Offset = new Vector3(cardXPx, cardYPx, 0f);
        _dropShadow = _compositor.CreateDropShadow();
        _dropShadow.BlurRadius = 26f * _dpiScale;
        _dropShadow.Offset = new Vector3(0f, 8f * _dpiScale, 0f);
        _dropShadow.Color = Windows.UI.Color.FromArgb(95, 0, 0, 0);
        _shadowVisual.Shadow = _dropShadow;

        // Opaque matte Direct2D card surface (zero translucent HostBackdropBrush)
        _surface = _d2d.GraphicsDevice.CreateDrawingSurface(
            new WinSize(cardWPx, cardHPx),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);
        _surfaceBrush = _compositor.CreateSurfaceBrush(_surface);
        _surfaceBrush.Stretch = CompositionStretch.None;
        _surfaceBrush.HorizontalAlignmentRatio = 0f;
        _surfaceBrush.VerticalAlignmentRatio = 0f;

        _cardVisual = _compositor.CreateSpriteVisual();
        _cardVisual.Size = new Vector2(cardWPx, cardHPx);
        _cardVisual.Offset = new Vector3(cardXPx, cardYPx, 0f);
        _cardVisual.Brush = _surfaceBrush;

        _rootVisual.Children.InsertAtBottom(_shadowVisual);
        _rootVisual.Children.InsertAtTop(_cardVisual);

        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, monitor.RefreshRateHz, $"GlassStartMenu-{monitor.RefreshRateHz}Hz");
        HostWin32.SetTimer(Hwnd, CaretTimerId, 520, 0);

        TriggerContentTransition(soft: false);
        Redraw();
        PlayEntranceAnimation(cardXPx, cardYPx, cardWPx, cardHPx);
        HostWin32.SetForegroundWindow(Hwnd);
    }

    public void RefreshThemeLive()
    {
        if (_disposed) return;
        Redraw();
    }

    private void PlayEntranceAnimation(float xPx, float yPx, float wPx, float hPx)
    {
        var targets = new Visual[] { _shadowVisual, _cardVisual };
        foreach (var v in targets)
        {
            v.CenterPoint = new Vector3(wPx * 0.25f, hPx * 0.92f, 0f);
            v.Scale = new Vector3(0.94f, 0.94f, 1f);
            v.Offset = new Vector3(xPx, yPx + 14f * _dpiScale, 0f);
            v.Opacity = 0f;

            var scaleSpring = _compositor.CreateSpringVector3Animation();
            scaleSpring.FinalValue = Vector3.One;
            scaleSpring.DampingRatio = 0.78f;
            scaleSpring.Period = TimeSpan.FromMilliseconds(52);
            v.StartAnimation(nameof(Visual.Scale), scaleSpring);

            var offsetSpring = _compositor.CreateSpringVector3Animation();
            offsetSpring.FinalValue = new Vector3(xPx, yPx, 0f);
            offsetSpring.DampingRatio = 0.80f;
            offsetSpring.Period = TimeSpan.FromMilliseconds(54);
            v.StartAnimation(nameof(Visual.Offset), offsetSpring);

            var fade = _compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(170);
            v.StartAnimation(nameof(Visual.Opacity), fade);
        }
    }

    private void TriggerContentTransition(bool soft = false)
    {
        _contentTransitionElapsed = 0f;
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

        if (_contentTransitionElapsed < 0.42f)
        {
            _contentTransitionElapsed = MathF.Min(0.42f, _contentTransitionElapsed + dt);
            if (_contentTransitionElapsed < 0.42f)
                stillMoving = true;
        }

        // Smooth inertia scroll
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

        float hoverFactor = 1f - MathF.Exp(-22f * dt);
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
                foreach (int k in toRemove) _tileHover.Remove(k);
            }
        }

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
                foreach (string k in toRemove) _btnHover.Remove(k);
            }
        }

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

        float targetCaret = _caretVisible ? 0.92f : 0.14f;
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
            if (match is not null && seeds.Count < Cols * 2)
                seeds.Add(new StartFavoriteEntry(match.Name, match.LaunchPath));
        }

        _favoritesStore.SeedDefaultsIfEmpty(seeds);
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
        else if (_showAllApps)
        {
            _displayedItems = _allApps
                .Select(a => new DisplayedEntry(a, null))
                .ToList();
        }
        else
        {
            // Home view: show pinned dock apps + saved favorites (deduplicated)
            var items = new List<DisplayedEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pin in _pinnedStore.Items)
            {
                if (pin.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen.Add(pin.Name))
                    items.Add(new DisplayedEntry(new StartMenuAppItem(pin.Name, pin.ExecutablePath), null));
            }

            foreach (var fav in _favoritesStore.Items)
            {
                if (fav.LaunchPath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen.Add(fav.Name))
                    items.Add(new DisplayedEntry(new StartMenuAppItem(fav.Name, fav.LaunchPath), null));
            }

            _displayedItems = items;
        }

        float viewH = (searching || _showAllApps) ? (FullAppsBottom - AppsGridTop) : (HomeAppsGridBottom - AppsGridTop);
        int rows = (int)Math.Ceiling(_displayedItems.Count / (float)Cols);
        float contentH = rows * CellH + 4f;
        _maxScroll = MathF.Max(0f, contentH - viewH);
        _targetScrollOffset = Math.Clamp(_targetScrollOffset, 0f, _maxScroll);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
    }

    private void Redraw()
    {
        if (_disposed) return;

        _appHits.Clear();
        _btnHits.Clear();

        bool dark = IsDark;
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        // Refined opaque matte palette (matching Lucent warm cream Light & velvety charcoal Dark)
        Color4 cardBg = dark
            ? new Color4(0.106f, 0.114f, 0.137f, 1.0f)   // #1B1D23
            : new Color4(0.957f, 0.953f, 0.937f, 1.0f);  // #F4F3EF
        Color4 footerBg = dark
            ? new Color4(0.082f, 0.090f, 0.110f, 1.0f)   // #15171C
            : new Color4(0.918f, 0.914f, 0.894f, 1.0f);  // #EAE9E4
        Color4 searchBg = dark
            ? new Color4(0.153f, 0.165f, 0.200f, 1.0f)   // #272A33
            : new Color4(0.863f, 0.859f, 0.839f, 1.0f);  // #DCDCD6
        Color4 outerRim = dark
            ? new Color4(1f, 1f, 1f, 0.11f)
            : new Color4(0f, 0f, 0f, 0.10f);
        Color4 dividerCol = dark
            ? new Color4(1f, 1f, 1f, 0.08f)
            : new Color4(0f, 0f, 0f, 0.08f);
        Color4 primary = dark
            ? new Color4(0.95f, 0.96f, 0.98f, 0.98f)
            : new Color4(0.09f, 0.10f, 0.13f, 0.96f);
        Color4 secondary = dark
            ? new Color4(0.60f, 0.63f, 0.70f, 0.92f)
            : new Color4(0.41f, 0.43f, 0.48f, 0.92f);
        Color4 accent = dark
            ? new Color4(0.31f, 0.61f, 1.00f, 1.0f)
            : new Color4(0.17f, 0.45f, 0.85f, 1.0f);

        nint dcPtr = CompositionInterop.BeginDraw(_surface, out var offset);
        try
        {
            using var dc = new ID2D1DeviceContext(dcPtr);
            dc.AntialiasMode = AntialiasMode.PerPrimitive;
            dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            dc.Transform = Matrix3x2.CreateScale(_dpiScale, _dpiScale) * Matrix3x2.CreateTranslation(offset.X, offset.Y);
            dc.Clear(new Color4(0f, 0f, 0f, 0f));

            // Clip everything cleanly to the rounded matte card silhouette
            var cardRect = new RectangleF(0f, 0f, CardW, CardH);
            var cardRr = new RoundedRectangle(cardRect, OuterRadius, OuterRadius);
            using var cardGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(cardRr);
            var layerParams = new LayerParameters1
            {
                ContentBounds = new Vortice.RawRectF(0f, 0f, CardW, CardH),
                GeometricMask = cardGeo,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1f,
                LayerOptions = LayerOptions1.None
            };
            dc.PushLayer(layerParams, null!);

            try
            {
                using (var bgBrush = dc.CreateSolidColorBrush(cardBg))
                    dc.FillRectangle(new Vortice.RawRectF(0f, 0f, CardW, CardH), bgBrush);

                // 1. Top Search Pill
                DrawSearchBar(dc, dark, searchBg, primary, secondary, accent, searching);

                // 2. Section header + App grid
                float gridBottom = (searching || _showAllApps) ? FullAppsBottom : HomeAppsGridBottom;
                DrawAppsSection(dc, dark, primary, secondary, accent, searching, gridBottom);

                // 3. Lower Quick Options (Home view only — clean action shortcuts, NO toggle switches)
                if (!searching && !_showAllApps)
                {
                    using (var divBrush = dc.CreateSolidColorBrush(dividerCol))
                        dc.DrawLine(new Vector2(18f, DividerY), new Vector2(CardW - 18f, DividerY), divBrush, 1.0f);

                    DrawQuickOptionsGrid(dc, dark, primary, secondary, accent);
                }

                // 4. Subtle tinted bottom footer strip (profile + settings + all apps + power)
                DrawFooterBar(dc, dark, footerBg, dividerCol, primary, secondary, accent);

                // 5. Inline matte Power popover (drawn on top when Power button is clicked)
                if (_powerMenuOpen)
                    DrawInlinePowerPopover(dc, dark, cardBg, outerRim, primary, secondary);
            }
            finally
            {
                dc.PopLayer();
            }

            // Crisp 1px outer matte edge border
            using var rimBrush = dc.CreateSolidColorBrush(outerRim);
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, CardW - 1f, CardH - 1f), OuterRadius - 0.5f, OuterRadius - 0.5f), rimBrush, 1.0f);
        }
        finally
        {
            CompositionInterop.EndDraw(_surface);
        }
    }

    private void DrawSearchBar(ID2D1DeviceContext dc, bool dark, Color4 searchBg, Color4 primary, Color4 secondary, Color4 accent, bool searching)
    {
        var rect = new RectangleF(SearchX, SearchY, SearchW, SearchH);
        var rr = new RoundedRectangle(rect, SearchRadius, SearchRadius);

        using (var fill = dc.CreateSolidColorBrush(searchBg))
            dc.FillRoundedRectangle(rr, fill);

        using (var rim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.06f) : new Color4(0f, 0f, 0f, 0.05f)))
            dc.DrawRoundedRectangle(rr, rim, 0.8f);

        // Crisp accent-blue magnifying glass
        float iconCx = SearchX + 18f;
        float iconCy = SearchY + SearchH * 0.5f;
        using (var magBrush = dc.CreateSolidColorBrush(accent))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(iconCx - 1.2f, iconCy - 1.2f), 4.8f, 4.8f), magBrush, 1.65f);
            dc.DrawLine(new Vector2(iconCx + 2.3f, iconCy + 2.3f), new Vector2(iconCx + 5.4f, iconCy + 5.4f), magBrush, 1.75f);
        }

        float textX = SearchX + 34f;
        float textW = SearchW - (searching ? 64f : 44f);
        _searchFont.TextAlignment = TextAlignment.Leading;

        if (string.IsNullOrEmpty(_searchQuery))
        {
            _targetCaretOffsetDip = 0f;
            using var phBrush = dc.CreateSolidColorBrush(secondary);
            dc.DrawText("Rechercher des applications ou paramètres…", _searchFont,
                new Vortice.Mathematics.Rect(textX + 2f, SearchY, textW, SearchH), phBrush);
        }
        else
        {
            using var txtBrush = dc.CreateSolidColorBrush(primary);
            using var layout = _d2d.DWriteFactory.CreateTextLayout(_searchQuery, _searchFont, textW, SearchH);
            var metrics = layout.Metrics;
            _targetCaretOffsetDip = Math.Clamp(metrics.WidthIncludingTrailingWhitespace + 2f, 0f, textW - 2f);
            dc.DrawTextLayout(new Vector2(textX, SearchY), layout, txtBrush);

            // Clear '×' button
            var clearRect = new RectangleF(SearchX + SearchW - 28f, SearchY + (SearchH - 20f) * 0.5f, 20f, 20f);
            _btnHits.Add(("clear_search", clearRect, () =>
            {
                _searchQuery = string.Empty;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                ResetCaretBlink();
                RebuildDisplayedApps();
                TriggerContentTransition(soft: true);
                Redraw();
            }));

            float chov = GetBtnHover("clear_search");
            float ccx = clearRect.X + clearRect.Width * 0.5f;
            float ccy = clearRect.Y + clearRect.Height * 0.5f;
            using (var cb = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.10f + 0.12f * chov)
                : new Color4(0f, 0f, 0f, 0.08f + 0.08f * chov)))
                dc.FillEllipse(new Ellipse(new Vector2(ccx, ccy), 8.5f, 8.5f), cb);

            using var xBrush = dc.CreateSolidColorBrush(secondary);
            dc.DrawLine(new Vector2(ccx - 2.8f, ccy - 2.8f), new Vector2(ccx + 2.8f, ccy + 2.8f), xBrush, 1.35f);
            dc.DrawLine(new Vector2(ccx + 2.8f, ccy - 2.8f), new Vector2(ccx - 2.8f, ccy + 2.8f), xBrush, 1.35f);
        }

        // Smooth 144Hz gliding caret tracking text width
        float caretX = textX + _caretOffsetDip;
        using var caretBrush = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, _caretAlpha));
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(caretX, SearchY + 8.5f, 1.7f, SearchH - 17f), 0.85f, 0.85f), caretBrush);
    }

    private void DrawAppsSection(
        ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent,
        bool searching, float gridBottom)
    {
        // Header row: "Épinglées" + "Toutes ›" pill (or "Toutes les applications" + "‹ Retour")
        string heading = searching
            ? $"Résultats ({_displayedItems.Count})"
            : (_showAllApps ? "Toutes les applications" : "Épinglées");

        using (var hBrush = dc.CreateSolidColorBrush(primary))
        {
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(heading, _sectionFont, new Vortice.Mathematics.Rect(16f, SectionHeaderY, 240f, 20f), hBrush);
        }

        if (!searching)
        {
            string toggleLabel = _showAllApps ? "‹ Épinglées" : "Toutes  ›";
            float pillW = _showAllApps ? 84f : 72f;
            var pillRect = new RectangleF(CardW - 16f - pillW, SectionHeaderY - 1f, pillW, 22f);
            _btnHits.Add(("toggle_all_apps", pillRect, () =>
            {
                _powerMenuOpen = false;
                _showAllApps = !_showAllApps;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                _tileHover.Clear();
                RebuildDisplayedApps();
                TriggerContentTransition(soft: true);
                Redraw();
            }));

            float thov = GetBtnHover("toggle_all_apps");
            Color4 pillBg = dark
                ? new Color4(1f, 1f, 1f, 0.06f + 0.08f * thov)
                : new Color4(0f, 0f, 0f, 0.05f + 0.06f * thov);
            using (var pb = dc.CreateSolidColorBrush(pillBg))
                dc.FillRoundedRectangle(new RoundedRectangle(pillRect, 7f, 7f), pb);

            using var tb = dc.CreateSolidColorBrush(thov > 0.2f ? primary : secondary);
            _badgeFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(toggleLabel, _badgeFont, new Vortice.Mathematics.Rect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height), tb);
        }

        // Scrollable 6-column icon grid
        dc.PushAxisAlignedClip(new Vortice.RawRectF(0f, AppsGridTop, CardW, gridBottom), AntialiasMode.PerPrimitive);

        if (_displayedItems.Count == 0)
        {
            using var sBrush = dc.CreateSolidColorBrush(secondary);
            _optionTitleFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(searching ? $"Aucun résultat pour « {_searchQuery} »" : "Aucune application épinglée",
                _optionTitleFont, new Vortice.Mathematics.Rect(20f, AppsGridTop + 34f, CardW - 40f, 28f), sBrush);
        }
        else
        {
            for (int i = 0; i < _displayedItems.Count; i++)
            {
                int row = i / Cols;
                int col = i % Cols;
                float cx = GridPadX + col * CellW;
                float cy = AppsGridTop + row * CellH - _scrollOffset;

                if (cy + CellH < AppsGridTop - 4f || cy > gridBottom + 4f)
                    continue;

                var cellRect = new RectangleF(cx + 2f, cy + 2f, CellW - 4f, CellH - 4f);
                if (!_powerMenuOpen)
                    _appHits.Add((cellRect, i));

                float hov = GetTileHover(i);
                bool pressed = _pressedAppIndex == i;

                float delay = MathF.Min(i, 12) * 0.010f;
                float ct = Math.Clamp((_contentTransitionElapsed - delay) / (_isSoftTransition ? 0.16f : 0.22f), 0f, 1f);
                float ease = EaseOutCubic(ct);
                float itemAlpha = _isSoftTransition ? (0.5f + 0.5f * ease) : ease;
                float itemDy = (1f - ease) * (_isSoftTransition ? 4f : 8f);
                float pressScale = pressed ? (1f - 0.06f * _pressSquish) : 1f;

                var drawRect = new RectangleF(cellRect.X, cellRect.Y + itemDy, cellRect.Width, cellRect.Height);

                if (hov > 0.01f)
                {
                    Color4 hovBg = dark
                        ? new Color4(1f, 1f, 1f, 0.085f * hov * itemAlpha)
                        : new Color4(0f, 0f, 0f, 0.055f * hov * itemAlpha);
                    using var hb = dc.CreateSolidColorBrush(hovBg);
                    dc.FillRoundedRectangle(new RoundedRectangle(drawRect, 10f, 10f), hb);
                }

                var entry = _displayedItems[i];
                float baseIcon = 34f;
                float iconSize = baseIcon * (1f + 0.06f * hov) * pressScale;
                float iconCx = drawRect.X + drawRect.Width * 0.5f;
                float iconCy = drawRect.Y + 23f - 1.0f * hov;
                var iconRect = new RectangleF(iconCx - iconSize * 0.5f, iconCy - iconSize * 0.5f, iconSize, iconSize);

                if (entry.App is not null)
                {
                    nint hIcon = _iconService.GetIconForPath(entry.App.LaunchPath);
                    if (hIcon != 0)
                    {
                        string cacheKey = $"start_matte|{hIcon}|{entry.App.LaunchPath}";
                        ID2D1Bitmap1? baked = _d2d.GetOrBakeTileBitmap(cacheKey, 128, (bdc, sz) =>
                        {
                            using ID2D1Bitmap? raw = _d2d.CreateBitmapFromHIcon(bdc, hIcon);
                            if (raw is not null)
                            {
                                bdc.DrawBitmap(raw, new Vortice.RawRectF(0f, 0f, sz, sz),
                                    1f, InterpolationMode.HighQualityCubic, null, null);
                            }
                        });

                        if (baked is not null)
                        {
                            dc.DrawBitmap(baked, new Vortice.RawRectF(iconRect.X, iconRect.Y, iconRect.Right, iconRect.Bottom),
                                itemAlpha, InterpolationMode.HighQualityCubic, null, null);
                        }
                    }
                    else
                    {
                        DrawFallbackInitialBadge(dc, iconRect, entry.DisplayName, accent, itemAlpha);
                    }
                }
                else if (entry.Setting is not null)
                {
                    DrawSettingBadge(dc, iconRect, entry.Setting.IconKind, accent, itemAlpha);
                }

                // Crisp centered label directly under icon (matching screenshot typography!)
                string label = Truncate(entry.DisplayName, 11);
                using var lblBrush = dc.CreateSolidColorBrush(WithAlpha(hov > 0.25f ? primary : new Color4(primary.R, primary.G, primary.B, 0.88f), itemAlpha));
                _itemNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(label, _itemNameFont,
                    new Vortice.Mathematics.Rect(drawRect.X + 1f, drawRect.Y + 44f, drawRect.Width - 2f, 16f), lblBrush);
            }
        }

        dc.PopAxisAlignedClip();

        // Sleek minimal scrollbar when scrollable
        if (_maxScroll > 1f)
        {
            float viewH = gridBottom - AppsGridTop;
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(26f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = AppsGridTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sbBrush = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.28f * _scrollBarAlpha)
                : new Color4(0f, 0f, 0f, 0.24f * _scrollBarAlpha));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(CardW - 7f, thumbY, 3.2f, thumbH), 1.6f, 1.6f), sbBrush);
        }
    }

    private void DrawQuickOptionsGrid(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent)
    {
        bool startDark = IsDark;
        (string Id, string Title, string Sub, int IconKind, Action OnClick)[] options =
        [
            ("opt_wifi", "Wi-Fi & Réseau", _networkStatus, 0, () => { Close(); _onOpenNetwork(); }),
            ("opt_bright", "Luminosité", _brightnessStatus, 1, () => { Close(); _onOpenBrightness(); }),
            ("opt_bt", "Bluetooth", "Appareils & audio", 2, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:bluetooth"); }),
            ("opt_audio", "Son & Volume", _audioStatus, 3, () => { Close(); _onOpenAudio(); }),
            ("opt_winset", "Paramètres Windows", "Système Windows 11", 4, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:"); }),
            ("opt_glassset", "Réglages GlassBar", startDark ? "Thème sombre · Changer" : "Thème clair · Changer", 5, () => { Close(); _onOpenSettings(); })
        ];

        const float padX = 14f;
        const float gapX = 10f;
        const float gapY = 4f;
        float colW = (CardW - padX * 2f - gapX) * 0.5f; // 215
        const float rowH = 44f;

        for (int i = 0; i < options.Length; i++)
        {
            var opt = options[i];
            int r = i / 2;
            int c = i % 2;
            float rx = padX + c * (colW + gapX);
            float ry = QuickGridTop + r * (rowH + gapY);
            var rect = new RectangleF(rx, ry, colW, rowH);

            if (!_powerMenuOpen)
                _btnHits.Add((opt.Id, rect, opt.OnClick));

            float hov = GetBtnHover(opt.Id);
            bool pressed = _pressedBtnId == opt.Id;
            float shiftY = pressed ? 0.6f * _pressSquish : 0f;
            var drawRect = new RectangleF(rect.X, rect.Y + shiftY, rect.Width, rect.Height);

            if (hov > 0.01f)
            {
                Color4 hBg = dark
                    ? new Color4(1f, 1f, 1f, 0.075f * hov)
                    : new Color4(0f, 0f, 0f, 0.052f * hov);
                using var hb = dc.CreateSolidColorBrush(hBg);
                dc.FillRoundedRectangle(new RoundedRectangle(drawRect, 10f, 10f), hb);
            }

            // Soft circular/squircle icon chip on left
            float chipSize = 28f;
            float chipX = drawRect.X + 8f;
            float chipY = drawRect.Y + (drawRect.Height - chipSize) * 0.5f;
            var chipRect = new RectangleF(chipX, chipY, chipSize, chipSize);
            Color4 chipBg = dark
                ? new Color4(1f, 1f, 1f, 0.07f + 0.06f * hov)
                : new Color4(0f, 0f, 0f, 0.055f + 0.045f * hov);
            using (var cb = dc.CreateSolidColorBrush(chipBg))
                dc.FillRoundedRectangle(new RoundedRectangle(chipRect, 8f, 8f), cb);

            Color4 iconCol = opt.IconKind switch
            {
                0 => accent,                                          // Wi-Fi blue
                1 => new Color4(0.95f, 0.62f, 0.14f, 1f),             // Brightness warm amber
                2 => accent,                                          // Bluetooth blue
                3 => new Color4(0.20f, 0.74f, 0.48f, 1f),             // Audio emerald
                4 => secondary,                                       // Windows Settings
                _ => new Color4(0.56f, 0.42f, 0.96f, 1f)              // GlassBar Settings violet
            };
            using (var ib = dc.CreateSolidColorBrush(iconCol))
                DrawQuickOptionIcon(dc, opt.IconKind, chipX + chipSize * 0.5f, chipY + chipSize * 0.5f, ib);

            // Title + live status subtitle
            float textX = chipRect.Right + 9f;
            float textW = drawRect.Right - textX - 18f;
            using (var pb = dc.CreateSolidColorBrush(primary))
            {
                _optionTitleFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(opt.Title, _optionTitleFont, new Vortice.Mathematics.Rect(textX, drawRect.Y + 6.5f, textW, 15.5f), pb);
            }
            using (var sb = dc.CreateSolidColorBrush(secondary))
            {
                _optionSubFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(Truncate(opt.Sub, 24), _optionSubFont, new Vortice.Mathematics.Rect(textX, drawRect.Y + 22.5f, textW, 14f), sb);
            }

            // Minimal right chevron '>'
            float chevX = drawRect.Right - 12f + 1.5f * hov;
            float chevY = drawRect.Y + drawRect.Height * 0.5f;
            using var chevBrush = dc.CreateSolidColorBrush(WithAlpha(secondary, 0.55f + 0.45f * hov));
            dc.DrawLine(new Vector2(chevX - 2.2f, chevY - 3.6f), new Vector2(chevX + 1.6f, chevY), chevBrush, 1.35f);
            dc.DrawLine(new Vector2(chevX + 1.6f, chevY), new Vector2(chevX - 2.2f, chevY + 3.6f), chevBrush, 1.35f);
        }
    }

    private void DrawFooterBar(ID2D1DeviceContext dc, bool dark, Color4 footerBg, Color4 dividerCol, Color4 primary, Color4 secondary, Color4 accent)
    {
        using (var fb = dc.CreateSolidColorBrush(footerBg))
            dc.FillRectangle(new Vortice.RawRectF(0f, FooterY, CardW, CardH), fb);

        using (var db = dc.CreateSolidColorBrush(dividerCol))
            dc.DrawLine(new Vector2(0f, FooterY + 0.5f), new Vector2(CardW, FooterY + 0.5f), db, 1.0f);

        // Left: Outlined user avatar circle + Windows username (exact reference match!)
        float cy = FooterY + FooterH * 0.5f;
        float avCx = 27f;
        using (var avRim = dc.CreateSolidColorBrush(WithAlpha(primary, 0.55f)))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(avCx, cy), 11f, 11f), avRim, 1.25f);
            dc.DrawEllipse(new Ellipse(new Vector2(avCx, cy - 2.4f), 3.0f, 3.0f), avRim, 1.25f);
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(avCx - 5.2f, cy + 2.2f, 10.4f, 4.8f), 3.0f, 3.0f), avRim, 1.2f);
        }

        string userName = string.IsNullOrWhiteSpace(Environment.UserName) ? "Utilisateur" : Environment.UserName;
        using (var uBrush = dc.CreateSolidColorBrush(primary))
        {
            _footerUserFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(userName, 24), _footerUserFont, new Vortice.Mathematics.Rect(46f, FooterY, 220f, FooterH), uBrush);
        }

        // Right: 3 sleek icon buttons (Settings Sliders | All Apps 2x2 Grid | Power)
        const float btnSize = 30f;
        const float btnGap = 6f;
        float powerX = CardW - 14f - btnSize;
        float appsX = powerX - btnGap - btnSize;
        float settingsX = appsX - btnGap - btnSize;
        float btnY = FooterY + (FooterH - btnSize) * 0.5f;

        (string Id, float X, int Kind, bool Active, Action OnClick)[] footerBtns =
        [
            ("foot_settings", settingsX, 0, false, () => { Close(); _onOpenSettings(); }),
            ("foot_allapps", appsX, 1, _showAllApps, () =>
            {
                _powerMenuOpen = false;
                _searchQuery = string.Empty;
                _showAllApps = !_showAllApps;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                RebuildDisplayedApps();
                TriggerContentTransition(soft: true);
                Redraw();
            }),
            ("foot_power", powerX, 2, _powerMenuOpen, () =>
            {
                _powerMenuOpen = !_powerMenuOpen;
                Redraw();
            })
        ];

        foreach (var b in footerBtns)
        {
            var rect = new RectangleF(b.X, btnY, btnSize, btnSize);
            _btnHits.Add((b.Id, rect, b.OnClick));

            float hov = GetBtnHover(b.Id);
            if (b.Active || hov > 0.01f)
            {
                Color4 bg = b.Active
                    ? new Color4(accent.R, accent.G, accent.B, dark ? 0.24f : 0.16f)
                    : (dark ? new Color4(1f, 1f, 1f, 0.10f * hov) : new Color4(0f, 0f, 0f, 0.07f * hov));
                using var bb = dc.CreateSolidColorBrush(bg);
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 8f, 8f), bb);
            }

            Color4 col = b.Active ? accent : (hov > 0.2f ? primary : WithAlpha(primary, 0.78f));
            using var ib = dc.CreateSolidColorBrush(col);
            DrawFooterIcon(dc, b.Kind, rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f, ib);
        }
    }

    private void DrawInlinePowerPopover(ID2D1DeviceContext dc, bool dark, Color4 cardBg, Color4 rimCol, Color4 primary, Color4 secondary)
    {
        const float popW = 166f;
        const float itemH = 34f;
        const float pad = 6f;
        float popH = pad * 2f + itemH * 4f;
        float popX = CardW - 14f - popW;
        float popY = FooterY - popH - 6f;
        var popRect = new RectangleF(popX, popY, popW, popH);
        var popRr = new RoundedRectangle(popRect, 12f, 12f);

        // Soft grounding shadow
        using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.42f : 0.18f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(popX, popY + 3f, popW, popH), 12f, 12f), sh);

        Color4 popFill = dark ? new Color4(0.145f, 0.155f, 0.185f, 1f) : new Color4(0.985f, 0.983f, 0.975f, 1f);
        using (var fb = dc.CreateSolidColorBrush(popFill))
            dc.FillRoundedRectangle(popRr, fb);
        using (var rb = dc.CreateSolidColorBrush(rimCol))
            dc.DrawRoundedRectangle(popRr, rb, 1.0f);

        Color4 macRed = new(0.95f, 0.28f, 0.26f, 1f);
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
            _btnHits.Add((a.Id, r, a.OnClick));

            float hov = GetBtnHover(a.Id);
            if (hov > 0.01f)
            {
                Color4 hBg = a.Danger
                    ? new Color4(macRed.R, macRed.G, macRed.B, 0.15f * hov)
                    : (dark ? new Color4(1f, 1f, 1f, 0.09f * hov) : new Color4(0f, 0f, 0f, 0.06f * hov));
                using var hb = dc.CreateSolidColorBrush(hBg);
                dc.FillRoundedRectangle(new RoundedRectangle(r, 8f, 8f), hb);
            }

            using var tb = dc.CreateSolidColorBrush(a.Danger ? macRed : primary);
            _optionTitleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(a.Label, _optionTitleFont, new Vortice.Mathematics.Rect(r.X + 12f, r.Y, r.Width - 20f, r.Height), tb);
        }
    }

    private static void DrawQuickOptionIcon(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case 0: // Wi-Fi
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 4.4f), 1.5f, 1.5f), b);
                dc.DrawLine(new Vector2(cx - 3.2f, cy + 1.4f), new Vector2(cx, cy - 0.3f), b, 1.45f);
                dc.DrawLine(new Vector2(cx, cy - 0.3f), new Vector2(cx + 3.2f, cy + 1.4f), b, 1.45f);
                dc.DrawLine(new Vector2(cx - 5.8f, cy - 1.6f), new Vector2(cx, cy - 4.4f), b, 1.5f);
                dc.DrawLine(new Vector2(cx, cy - 4.4f), new Vector2(cx + 5.8f, cy - 1.6f), b, 1.5f);
                break;

            case 1: // Brightness sun
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 3.3f, 3.3f), b, 1.45f);
                for (int i = 0; i < 8; i++)
                {
                    float ang = i * MathF.PI / 4f;
                    dc.DrawLine(
                        new Vector2(cx + MathF.Cos(ang) * 5.0f, cy + MathF.Sin(ang) * 5.0f),
                        new Vector2(cx + MathF.Cos(ang) * 6.8f, cy + MathF.Sin(ang) * 6.8f),
                        b, 1.3f);
                }
                break;

            case 2: // Bluetooth
                dc.DrawLine(new Vector2(cx, cy - 6.0f), new Vector2(cx, cy + 6.0f), b, 1.45f);
                dc.DrawLine(new Vector2(cx, cy - 6.0f), new Vector2(cx + 3.8f, cy - 2.6f), b, 1.45f);
                dc.DrawLine(new Vector2(cx + 3.8f, cy - 2.6f), new Vector2(cx - 3.4f, cy + 2.8f), b, 1.45f);
                dc.DrawLine(new Vector2(cx, cy + 6.0f), new Vector2(cx + 3.8f, cy + 2.6f), b, 1.45f);
                dc.DrawLine(new Vector2(cx + 3.8f, cy + 2.6f), new Vector2(cx - 3.4f, cy - 2.8f), b, 1.45f);
                break;

            case 3: // Audio speaker
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.6f, cy - 2.2f, 3.0f, 4.4f), 0.7f, 0.7f), b);
                dc.DrawLine(new Vector2(cx - 2.6f, cy - 2.2f), new Vector2(cx + 1.2f, cy - 5.2f), b, 1.45f);
                dc.DrawLine(new Vector2(cx + 1.2f, cy - 5.2f), new Vector2(cx + 1.2f, cy + 5.2f), b, 1.45f);
                dc.DrawLine(new Vector2(cx - 2.6f, cy + 2.2f), new Vector2(cx + 1.2f, cy + 5.2f), b, 1.45f);
                dc.DrawLine(new Vector2(cx + 3.6f, cy - 2.2f), new Vector2(cx + 4.8f, cy), b, 1.35f);
                dc.DrawLine(new Vector2(cx + 4.8f, cy), new Vector2(cx + 3.6f, cy + 2.2f), b, 1.35f);
                break;

            case 4: // Gear (Windows Settings)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 3.1f, 3.1f), b, 1.45f);
                for (int i = 0; i < 6; i++)
                {
                    float ang = i * MathF.PI / 3f;
                    dc.DrawLine(
                        new Vector2(cx + MathF.Cos(ang) * 4.4f, cy + MathF.Sin(ang) * 4.4f),
                        new Vector2(cx + MathF.Cos(ang) * 6.4f, cy + MathF.Sin(ang) * 6.4f),
                        b, 1.55f);
                }
                break;

            case 5: // Sliders (GlassBar Settings)
                DrawFooterIcon(dc, 0, cx, cy, b);
                break;
        }
    }

    private static void DrawFooterIcon(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case 0: // 3 horizontal sliders (matching screenshot!)
                dc.DrawLine(new Vector2(cx - 5.8f, cy - 4.0f), new Vector2(cx + 5.8f, cy - 4.0f), b, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.0f, cy - 4.0f), 1.8f, 1.8f), b);
                dc.DrawLine(new Vector2(cx - 5.8f, cy), new Vector2(cx + 5.8f, cy), b, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.2f, cy), 1.8f, 1.8f), b);
                dc.DrawLine(new Vector2(cx - 5.8f, cy + 4.0f), new Vector2(cx + 5.8f, cy + 4.0f), b, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 0.8f, cy + 4.0f), 1.8f, 1.8f), b);
                break;

            case 1: // 2x2 outlined rounded squares (All apps, matching screenshot!)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.4f, cy - 5.4f, 4.5f, 4.5f), 1.2f, 1.2f), b, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.9f, cy - 5.4f, 4.5f, 4.5f), 1.2f, 1.2f), b, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.4f, cy + 0.9f, 4.5f, 4.5f), 1.2f, 1.2f), b, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.9f, cy + 0.9f, 4.5f, 4.5f), 1.2f, 1.2f), b, 1.35f);
                break;

            case 2: // Power glyph (matching screenshot!)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.8f), 5.2f, 5.2f), b, 1.45f);
                dc.DrawLine(new Vector2(cx, cy - 5.8f), new Vector2(cx, cy + 0.4f), b, 1.6f);
                break;
        }
    }

    private void DrawFallbackInitialBadge(ID2D1DeviceContext dc, RectangleF r, string name, Color4 accent, float alpha)
    {
        using var bg = dc.CreateSolidColorBrush(WithAlpha(accent, 0.88f * alpha));
        dc.FillRoundedRectangle(new RoundedRectangle(r, 9f, 9f), bg);

        string ch = string.IsNullOrWhiteSpace(name) ? "A" : name.Trim()[0].ToString().ToUpperInvariant();
        using var wb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f * alpha));
        _sectionFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(ch, _sectionFont, new Vortice.Mathematics.Rect(r.X, r.Y, r.Width, r.Height), wb);
    }

    private static void DrawSettingBadge(ID2D1DeviceContext dc, RectangleF r, SettingIconKind kind, Color4 accent, float alpha)
    {
        Color4 bgCol = kind switch
        {
            SettingIconKind.Wifi or SettingIconKind.Network or SettingIconKind.Bluetooth or SettingIconKind.Globe => accent,
            SettingIconKind.Display or SettingIconKind.Palette => new Color4(0.56f, 0.38f, 0.95f, 1f),
            SettingIconKind.Sound or SettingIconKind.Mic => new Color4(0.95f, 0.34f, 0.42f, 1f),
            SettingIconKind.Battery or SettingIconKind.Shield => new Color4(0.18f, 0.74f, 0.46f, 1f),
            _ => new Color4(0.45f, 0.48f, 0.54f, 1f)
        };

        using var bg = dc.CreateSolidColorBrush(WithAlpha(bgCol, 0.92f * alpha));
        dc.FillRoundedRectangle(new RoundedRectangle(r, 9f, 9f), bg);

        using var wb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f * alpha));
        DrawQuickOptionIcon(dc, kind switch
        {
            SettingIconKind.Wifi => 0,
            SettingIconKind.Display => 1,
            SettingIconKind.Bluetooth => 2,
            SettingIconKind.Sound => 3,
            _ => 4
        }, r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, wb);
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
                    if (_powerMenuOpen)
                    {
                        _powerMenuOpen = false;
                        Redraw();
                    }
                    else if (!string.IsNullOrEmpty(_searchQuery))
                    {
                        _searchQuery = string.Empty;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        _tileHover.Clear();
                        ResetCaretBlink();
                        RebuildDisplayedApps();
                        TriggerContentTransition(soft: true);
                        Redraw();
                    }
                    else if (_showAllApps)
                    {
                        _showAllApps = false;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        RebuildDisplayedApps();
                        TriggerContentTransition(soft: true);
                        Redraw();
                    }
                    else
                    {
                        Close();
                    }
                    return 0;
                }
                if (vk == HostWin32.VK_BACK && _searchQuery.Length > 0)
                {
                    _powerMenuOpen = false;
                    _searchQuery = _searchQuery[..^1];
                    _scrollOffset = 0f;
                    _targetScrollOffset = 0f;
                    _tileHover.Clear();
                    ResetCaretBlink();
                    RebuildDisplayedApps();
                    TriggerContentTransition(soft: true);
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
                    _tileHover.Clear();
                    ResetCaretBlink();
                    RebuildDisplayedApps();
                    TriggerContentTransition(soft: true);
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
        // Iterate backwards so inline power popover hits take priority over buttons underneath
        for (int i = _btnHits.Count - 1; i >= 0; i--)
        {
            if (_btnHits[i].Rect.Contains(lx, ly))
            {
                nextBtn = _btnHits[i].Id;
                break;
            }
        }

        int nextApp = -1;
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);
        float gridBottom = (searching || _showAllApps) ? FullAppsBottom : HomeAppsGridBottom;
        if (nextBtn is null && !_powerMenuOpen && ly >= AppsGridTop && ly <= gridBottom)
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
            for (int i = _btnHits.Count - 1; i >= 0; i--)
            {
                if (_btnHits[i].Id == _hoveredId)
                {
                    _btnHits[i].OnClick?.Invoke();
                    return;
                }
            }
        }

        if (_powerMenuOpen)
        {
            _powerMenuOpen = false;
            Redraw();
            return;
        }

        if (_hoveredAppIndex >= 0 && _hoveredAppIndex < _displayedItems.Count)
            LaunchEntry(_displayedItems[_hoveredAppIndex]);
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
        _cardVisual.Brush = null;
        _surfaceBrush.Dispose();
        _surface.Dispose();
        _cardVisual.Dispose();
        _shadowVisual.Shadow = null;
        _dropShadow.Dispose();
        _shadowVisual.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _searchFont.Dispose();
        _sectionFont.Dispose();
        _itemNameFont.Dispose();
        _itemSubFont.Dispose();
        _optionTitleFont.Dispose();
        _optionSubFont.Dispose();
        _footerUserFont.Dispose();
        _badgeFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
