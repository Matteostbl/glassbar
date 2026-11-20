using System.Drawing;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using GlassBar.Core.Config;
using GlassBar.Core.DesignSystem;
using GlassBar.Core.Models;
using GlassBar.Rendering;
using GlassBar.Shell;
using GlassBar.Widgets;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Windows.Graphics.DirectX;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinSize = Windows.Foundation.Size;

namespace GlassBar.Host;

/// <summary>
/// Unified floating Liquid Glass dock window per monitor:
/// [Start] [Date & Clock] [Gemini Usage] [Media] | [Apps with macOS Magnification] [^]
/// Replaces the native Windows 11 taskbar safely at the bottom edge of each monitor.
/// </summary>
internal sealed class GlassBarWindow : IDisposable
{
    private const float ShadowPadTopDip = 48f; // Generous headroom for macOS magnified icons + floating tooltip
    private const float ShadowPadBottomDip = 26f;
    private const float ShadowPadSideDip = 22f;

    private const nuint HitTestTimerId = 1001;
    private const nuint MagnifyTimerId = 1002;

    private const uint CmdToggleTheme = 1;
    private const uint CmdToggleCompact = 2;
    private const uint CmdToggleFilterByMonitor = 3;
    private const uint CmdToggleNativeTaskbar = 4;
    private const uint CmdToggleClockWidget = 5;
    private const uint CmdToggleGeminiWidget = 6;
    private const uint CmdToggleMediaCard = 7;
    private const uint CmdResetGeminiSession = 8;
    private const uint CmdReloadMonitors = 9;
    private const uint CmdQuit = 10;

    private readonly MonitorDescriptor _monitor;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private readonly Action _onToggleTheme;
    private readonly Action _onToggleCompact;
    private readonly Action _onToggleFilterByMonitor;
    private readonly Action _onToggleNativeTaskbar;
    private readonly Action<string> _onToggleWidget;
    private readonly Action _onOpenGeminiDashboard;
    private readonly Action _onResetGeminiSession;
    private readonly Action _onReloadMonitors;
    private readonly Action _onQuit;
    private readonly Action _onMediaPlayPause;
    private readonly Action<bool> _onMediaSkip;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _dockCapsule;

    // Dedicated transparent foreground surface above the dock for macOS-style icon magnification & tooltips
    private readonly SpriteVisual _iconOverlayVisual;
    private CompositionDrawingSurface? _iconOverlaySurface;
    private CompositionSurfaceBrush? _iconOverlayBrush;
    private int _overlayWpx;
    private int _overlayHpx;

    private GlassTheme _theme;
    private IReadOnlyList<TrackedWindow> _visibleWindows = [];
    private GeminiUsageSnapshot _gemini = new(0, 0, "5h 00m", "Lun", false);
    private MediaSnapshot _media = new(false, string.Empty, string.Empty, false, null, 0);

    private float _barWidthDip;
    private float _barHeightDip;
    private float _dpiScale;
    private bool _isClickThrough = true;
    private bool _trackingMouseLeave;
    private bool _disposed;

    // macOS magnification animation state
    private float[] _appScales = [];
    private float _mouseClientXDip = -1000f;
    private bool _mouseInAppsBand;
    private bool _magnifyTimerActive;

    // Interactive hit zones (in dock-local DIP coordinates)
    private readonly record struct HitZone(string Id, float X, float Y, float W, float H, nint TargetHwnd = 0);
    private readonly List<HitZone> _zones = [];
    private string? _hoveredZoneId;

    // Left-to-right layout rects (dock-local DIPs): ALL widgets on the left of the apps
    private RectangleF _startRect;
    private RectangleF _clockRect;
    private bool _showClock;
    private RectangleF _geminiRect;
    private bool _showGemini;
    private RectangleF _mediaRect;
    private bool _showMedia;
    private float _dividerX;
    private bool _hasDivider;
    private readonly List<(RectangleF Rect, TrackedWindow Window)> _appSlots = [];
    private RectangleF _chevronRect;

    private IDWriteTextFormat _bold11;
    private IDWriteTextFormat _bold13;
    private IDWriteTextFormat _bold15;
    private IDWriteTextFormat _bold16;
    private IDWriteTextFormat _regular10;
    private IDWriteTextFormat _microBold9;

    public nint Hwnd { get; }
    public MonitorDescriptor Monitor => _monitor;

    public int ReservedBottomHeightPx
    {
        get
        {
            float dockH = _settings.IsCompactMode ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
            return (int)MathF.Round((dockH + _theme.Layout.BottomMargin + 4f) * _dpiScale);
        }
    }

    public GlassBarWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush sharedGlassBrush,
        GlassTheme theme,
        GlassBarSettings settings,
        Action onToggleTheme,
        Action onToggleCompact,
        Action onToggleFilterByMonitor,
        Action onToggleNativeTaskbar,
        Action<string> onToggleWidget,
        Action onOpenGeminiDashboard,
        Action onResetGeminiSession,
        Action onReloadMonitors,
        Action onQuit,
        Action onMediaPlayPause,
        Action<bool> onMediaSkip)
    {
        _monitor = monitor;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _settings = settings;
        _onToggleTheme = onToggleTheme;
        _onToggleCompact = onToggleCompact;
        _onToggleFilterByMonitor = onToggleFilterByMonitor;
        _onToggleNativeTaskbar = onToggleNativeTaskbar;
        _onToggleWidget = onToggleWidget;
        _onOpenGeminiDashboard = onOpenGeminiDashboard;
        _onResetGeminiSession = onResetGeminiSession;
        _onReloadMonitors = onReloadMonitors;
        _onQuit = onQuit;
        _onMediaPlayPause = onMediaPlayPause;
        _onMediaSkip = onMediaSkip;
        _dpiScale = monitor.ScaleFactor;

        (_bold11, _bold13, _bold15, _bold16, _regular10, _microBold9) = CreateTextFormats(theme);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOACTIVATE |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP |
            NativeWin32.WS_EX_TRANSPARENT;

        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        var (winX, winY, winW, winH) = ComputeWindowRectPx();

        Hwnd = HostWin32.CreateWindowExW(
            exStyle,
            windowClassName,
            $"GlassBar - {monitor.FriendlyName}",
            style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException($"CreateWindowExW failed for monitor {monitor.DeviceName}");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _dockCapsule = new LiquidGlassCapsule(_compositor, _d2d, sharedGlassBrush, theme);
        _rootVisual.Children.InsertAtTop(_dockCapsule.RootVisual);

        _iconOverlayVisual = _compositor.CreateSpriteVisual();
        _iconOverlayVisual.Size = new Vector2(winW, winH);
        _rootVisual.Children.InsertAtTop(_iconOverlayVisual);
        EnsureOverlaySurface(winW, winH);

        LayoutAndRender(animateDock: false);

        if (_settings.EnableAnimations)
            _dockCapsule.PlayEntranceAnimation();

        HostWin32.SetTimer(Hwnd, HitTestTimerId, 16, 0);
    }

    private (IDWriteTextFormat b11, IDWriteTextFormat b13, IDWriteTextFormat b15, IDWriteTextFormat b16, IDWriteTextFormat r10, IDWriteTextFormat m9)
        CreateTextFormats(GlassTheme theme)
    {
        string font = theme.Typography.FontFamily;
        var f = _d2d.DWriteFactory;

        var b11 = f.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 11f);
        b11.WordWrapping = WordWrapping.NoWrap;
        b11.ParagraphAlignment = ParagraphAlignment.Center;

        var b13 = f.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13f);
        b13.WordWrapping = WordWrapping.NoWrap;
        b13.ParagraphAlignment = ParagraphAlignment.Center;

        var b15 = f.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 15f);
        b15.WordWrapping = WordWrapping.NoWrap;
        b15.ParagraphAlignment = ParagraphAlignment.Center;

        var b16 = f.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 16.5f);
        b16.WordWrapping = WordWrapping.NoWrap;
        b16.ParagraphAlignment = ParagraphAlignment.Center;

        var r10 = f.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 10f);
        r10.WordWrapping = WordWrapping.NoWrap;
        r10.ParagraphAlignment = ParagraphAlignment.Center;

        var m9 = f.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 8.8f);
        m9.WordWrapping = WordWrapping.NoWrap;
        m9.ParagraphAlignment = ParagraphAlignment.Center;

        return (b11, b13, b15, b16, r10, m9);
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx()
    {
        float capsuleH = _settings.IsCompactMode ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
        _barHeightDip = capsuleH + ShadowPadTopDip + ShadowPadBottomDip;

        // When replacing the native taskbar, anchor directly to physical monitor Bounds!
        PixelRect anchor = _settings.HideNativeTaskbar ? _monitor.Bounds : _monitor.WorkArea;
        _barWidthDip = anchor.Width / _dpiScale;

        int winW = anchor.Width;
        int winH = (int)MathF.Ceiling(_barHeightDip * _dpiScale);
        int winX = anchor.Left;

        int desiredCapsuleBottomY = anchor.Bottom - (int)MathF.Round(_theme.Layout.BottomMargin * _dpiScale);
        int winY = desiredCapsuleBottomY - winH + (int)MathF.Round(ShadowPadBottomDip * _dpiScale);

        return (winX, winY, winW, winH);
    }

    private void EnsureOverlaySurface(int widthPx, int heightPx)
    {
        widthPx = Math.Max(1, widthPx);
        heightPx = Math.Max(1, heightPx);
        if (_iconOverlaySurface is not null && _overlayWpx == widthPx && _overlayHpx == heightPx)
            return;

        _overlayWpx = widthPx;
        _overlayHpx = heightPx;

        if (_iconOverlaySurface is null)
        {
            _iconOverlaySurface = _d2d.GraphicsDevice.CreateDrawingSurface(
                new WinSize(widthPx, heightPx),
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                DirectXAlphaMode.Premultiplied);
            _iconOverlayBrush = _compositor.CreateSurfaceBrush(_iconOverlaySurface);
            _iconOverlayBrush.Stretch = CompositionStretch.Fill;
            _iconOverlayVisual.Brush = _iconOverlayBrush;
        }
        else
        {
            CompositionInterop.ResizeSurface(_iconOverlaySurface, widthPx, heightPx);
        }

        _iconOverlayVisual.Size = new Vector2(widthPx, heightPx);
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush sharedGlassBrush)
    {
        _theme = theme;
        DisposeTextFormats();
        (_bold11, _bold13, _bold15, _bold16, _regular10, _microBold9) = CreateTextFormats(theme);

        _dockCapsule.UpdateGlassBrush(sharedGlassBrush);
        _dockCapsule.ApplyTheme(theme);

        RepositionWindow();
        LayoutAndRender(animateDock: false);
    }

    public void RepositionWindow()
    {
        var (winX, winY, winW, winH) = ComputeWindowRectPx();
        HostWin32.SetWindowPos(
            Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
            HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);
        EnsureOverlaySurface(winW, winH);
    }

    public void UpdateWindows(IReadOnlyList<TrackedWindow> allWindows)
    {
        _visibleWindows = _settings.FilterWindowsByMonitor
            ? allWindows.Where(w => w.MonitorHandle == _monitor.Handle).ToList()
            : allWindows;

        LayoutAndRender(animateDock: _settings.EnableAnimations);
    }

    public void UpdateWidgets(GeminiUsageSnapshot gemini, MediaSnapshot media)
    {
        _gemini = gemini;
        _media = media;
        RedrawDock();
    }

    public void LayoutAndRender(bool animateDock)
    {
        bool compact = _settings.IsCompactMode;
        float dockH = compact ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
        float radius = MathF.Min(_theme.Layout.CornerRadius, dockH * 0.5f);
        float padX = compact ? 6f : _theme.Layout.HorizontalPadding;
        float tilePadY = compact ? 4f : 5.5f;
        float tileH = dockH - tilePadY * 2f;
        float gap = compact ? 4.5f : _theme.Layout.CapsuleGap;
        float maxDockW = _barWidthDip - MathF.Max(_theme.Layout.SideMargin, ShadowPadSideDip) * 2f;

        bool isNarrow = _barWidthDip < 1200f || _monitor.IsPortrait;

        float startW = tileH;
        float clockW = isNarrow ? 94f : (compact ? 136f : 154f);
        float geminiW = compact ? 186f : 212f;
        float mediaW = compact ? 174f : 202f;
        float dividerSpace = 10f;
        float chevronW = compact ? 26f : 32f;
        float appSlotW = tileH;

        _showClock = _settings.ShowClockWidget;
        _showGemini = _settings.ShowGeminiWidget && !isNarrow;
        _showMedia = _settings.ShowMediaCardWidget && !isNarrow;

        bool anyWidget = _showClock || _showGemini || _showMedia;
        float fixedWidth = padX * 2f + startW + gap + chevronW;
        if (_showClock) fixedWidth += clockW + gap;
        if (_showGemini) fixedWidth += geminiW + gap;
        if (_showMedia) fixedWidth += mediaW + gap;
        if (anyWidget) fixedWidth += dividerSpace;

        float remainingForApps = MathF.Max(appSlotW, maxDockW - fixedWidth - gap);
        int maxApps = Math.Max(1, (int)((remainingForApps + gap) / (appSlotW + gap)));
        int appCount = Math.Min(_visibleWindows.Count, maxApps);

        float appsWidth = appCount > 0 ? appCount * appSlotW + (appCount - 1) * gap : 0f;
        float totalDockW = MathF.Min(maxDockW, fixedWidth + (appCount > 0 ? appsWidth + gap : 0f));

        float dockX = (_barWidthDip - totalDockW) * 0.5f;
        float dockY = ShadowPadTopDip;

        // Preserve existing magnification scales when window list refreshes
        var nextScales = new float[appCount];
        for (int i = 0; i < appCount; i++)
            nextScales[i] = i < _appScales.Length ? _appScales[i] : 1.0f;
        _appScales = nextScales;

        _zones.Clear();
        _appSlots.Clear();

        float cursor = padX;

        // 1. Start Squircle (far left)
        _startRect = new RectangleF(cursor, tilePadY, startW, tileH);
        _zones.Add(new HitZone("start", cursor, tilePadY, startW, tileH));
        cursor += startW + gap;

        // 2. ALL APPLICATIONS ON THE LEFT (with macOS hover magnification!)
        for (int i = 0; i < appCount; i++)
        {
            var r = new RectangleF(cursor, tilePadY, appSlotW, tileH);
            _appSlots.Add((r, _visibleWindows[i]));
            _zones.Add(new HitZone($"app_{i}", r.X, r.Y, r.Width, r.Height, _visibleWindows[i].Hwnd));
            cursor += appSlotW + gap;
        }

        // Subtle glass divider separating Left Apps from Right Widgets
        _hasDivider = anyWidget && appCount > 0;
        if (_hasDivider)
        {
            _dividerX = cursor + 2f;
            cursor += dividerSpace;
        }

        // 3. ALL WIDGETS & DATE/CLOCK ON THE RIGHT
        if (_showGemini)
        {
            _geminiRect = new RectangleF(cursor, tilePadY, geminiW, tileH);
            _zones.Add(new HitZone("gemini", cursor, tilePadY, geminiW, tileH));
            cursor += geminiW + gap;
        }

        if (_showMedia)
        {
            _mediaRect = new RectangleF(cursor, tilePadY, mediaW, tileH);
            _zones.Add(new HitZone("media", cursor, tilePadY, mediaW, tileH));
            cursor += mediaW + gap;
        }

        // Quick Menu Chevron (^) right before Date & Clock
        _chevronRect = new RectangleF(cursor, tilePadY, chevronW, tileH);
        _zones.Add(new HitZone("chevron", cursor, tilePadY, chevronW, tileH));
        cursor += chevronW + gap;

        // Date & Clock anchored cleanly at the far right
        if (_showClock)
        {
            _clockRect = new RectangleF(cursor, tilePadY, clockW, tileH);
            _zones.Add(new HitZone("clock", cursor, tilePadY, clockW, tileH));
        }

        float exactRight = _showClock ? _clockRect.Right : _chevronRect.Right;
        totalDockW = exactRight + padX;
        dockX = (_barWidthDip - totalDockW) * 0.5f;

        _dockCapsule.SetBounds(dockX, dockY, totalDockW, dockH, radius, _dpiScale, animatePosition: animateDock);
        RedrawDock();
        RedrawMagnifiedIconsOverlay();
    }

    private void RedrawDock()
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));

        _dockCapsule.Redraw((dc, w, h) =>
        {
            float tileRadius = _settings.IsCompactMode ? 11f : 13f;

            // 1. Start Squircle
            DrawStartTile(dc, _startRect, tileRadius, dark, primary, accent);

            // 2. Left Widgets
            if (_showClock)
                DrawDateClockCard(dc, _clockRect, tileRadius, dark, primary, secondary);

            if (_showGemini)
                DrawGeminiUsageCard(dc, _geminiRect, tileRadius, dark, primary, secondary);

            if (_showMedia)
                DrawMediaOrCalendarCard(dc, _mediaRect, tileRadius, dark, primary, secondary);

            // Subtle glass vertical separator between widgets and apps
            if (_hasDivider)
            {
                using var divBrush = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, 0.14f)
                    : new Color4(0f, 0f, 0f, 0.14f));
                dc.DrawLine(new Vector2(_dividerX, 12f), new Vector2(_dividerX, h - 12f), divBrush, 1.0f);
            }

            // 3. App squircle frames & active dots (the icons themselves draw on _iconOverlayVisual for macOS pop-out!)
            for (int i = 0; i < _appSlots.Count; i++)
            {
                var (rect, win) = _appSlots[i];
                bool hovered = _hoveredZoneId == $"app_{i}";
                DrawAppTileBackdrop(dc, rect, tileRadius, win, hovered, dark, accent);
            }

            // 4. Quick Menu Chevron (^)
            DrawChevronTile(dc, _chevronRect, tileRadius, dark, primary, accent);
        });
    }

    /// <summary>
    /// Draws magnified macOS-style app icons (physically rising above the glass bar edge!)
    /// and a crisp glass tooltip pill above the hovered app.
    /// </summary>
    private void RedrawMagnifiedIconsOverlay()
    {
        if (_iconOverlaySurface is null || _disposed)
            return;

        nint dcPtr = CompositionInterop.BeginDraw(_iconOverlaySurface, out var offset);
        try
        {
            using var dc = new ID2D1DeviceContext(dcPtr);
            dc.AntialiasMode = AntialiasMode.PerPrimitive;
            dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            dc.Transform =
                Matrix3x2.CreateScale(_dpiScale, _dpiScale) *
                Matrix3x2.CreateTranslation(offset.X, offset.Y);

            dc.Clear(new Color4(0, 0, 0, 0));

            float baseIcon = _settings.IsCompactMode ? 22f : _theme.Layout.IconSize;
            float dockX = _dockCapsule.X;
            float dockY = _dockCapsule.Y;
            float maxScale = MathF.Max(1.1f, _theme.Motion.HoverScale);

            int hoveredIndex = -1;

            for (int i = 0; i < _appSlots.Count; i++)
            {
                var (rect, win) = _appSlots[i];
                float scale = i < _appScales.Length ? _appScales[i] : 1.0f;
                bool isHovered = _hoveredZoneId == $"app_{i}";
                if (isHovered) hoveredIndex = i;

                float progress = Math.Clamp((scale - 1.0f) / (maxScale - 1.0f), 0f, 1f);
                float drawSize = baseIcon * scale;

                // Lift smoothly upward as scale increases (macOS dock pop-out!)
                float liftY = progress * 14f;
                float cx = dockX + rect.X + rect.Width * 0.5f;
                float cy = dockY + rect.Y + rect.Height * 0.5f - 1.2f - liftY;
                float ix = cx - drawSize * 0.5f;
                float iy = cy - drawSize * 0.5f;

                // Soft glow / grounding shadow beneath lifted icon
                if (progress > 0.05f)
                {
                    using var shadowBrush = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.28f * progress));
                    dc.FillEllipse(new Ellipse(new Vector2(cx, dockY + rect.Bottom - 8f), drawSize * 0.34f, 3.2f), shadowBrush);
                }

                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, win.IconHandle);
                if (bmp is not null)
                {
                    float opacity = win.IsMinimized && !isHovered ? 0.68f : 1.0f;
                    dc.DrawBitmap(
                        bmp,
                        new Vortice.RawRectF(ix, iy, ix + drawSize, iy + drawSize),
                        opacity,
                        InterpolationMode.HighQualityCubic,
                        null,
                        null);
                }
                else
                {
                    using var fb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.22f));
                    dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(ix, iy, drawSize, drawSize), 8f, 8f), fb);
                }
            }

            // Floating frosted tooltip pill right above the hovered app (macOS style!)
            if (hoveredIndex >= 0 && hoveredIndex < _appSlots.Count)
            {
                var (rect, win) = _appSlots[hoveredIndex];
                string tipText = Truncate(string.IsNullOrWhiteSpace(win.ProcessName) ? win.Title : win.ProcessName, 24);
                float tipW = Math.Clamp(tipText.Length * 7.2f + 20f, 54f, 190f);
                float tipH = 22f;
                float cx = dockX + rect.X + rect.Width * 0.5f;
                float tipX = Math.Clamp(cx - tipW * 0.5f, 8f, _barWidthDip - tipW - 8f);
                float tipY = dockY - 34f;

                var tipRect = new RectangleF(tipX, tipY, tipW, tipH);
                using var tipBg = dc.CreateSolidColorBrush(_theme.IsDark
                    ? new Color4(0.06f, 0.08f, 0.13f, 0.84f)
                    : new Color4(0.97f, 0.98f, 1f, 0.90f));
                using var tipBorder = dc.CreateSolidColorBrush(_theme.IsDark
                    ? new Color4(1f, 1f, 1f, 0.24f)
                    : new Color4(0f, 0f, 0f, 0.14f));
                using var tipTxt = dc.CreateSolidColorBrush(Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor)));

                var rr = new RoundedRectangle(tipRect, tipH * 0.5f, tipH * 0.5f);
                dc.FillRoundedRectangle(rr, tipBg);
                dc.DrawRoundedRectangle(rr, tipBorder, 0.85f);

                _bold11.TextAlignment = TextAlignment.Center;
                dc.DrawText(tipText, _bold11, new Vortice.Mathematics.Rect(tipX, tipY, tipW, tipH), tipTxt);
            }
        }
        finally
        {
            CompositionInterop.EndDraw(_iconOverlaySurface);
        }
    }

    private void DrawGlassTile(ID2D1DeviceContext dc, RectangleF rect, float radius, bool dark, bool hovered, bool emphasize = false)
    {
        Color4 fill = dark
            ? hovered ? new Color4(1f, 1f, 1f, 0.11f) : (emphasize ? new Color4(0.05f, 0.07f, 0.11f, 0.36f) : new Color4(0.05f, 0.07f, 0.11f, 0.24f))
            : hovered ? new Color4(1f, 1f, 1f, 0.48f) : new Color4(1f, 1f, 1f, 0.24f);

        using (var bgBrush = dc.CreateSolidColorBrush(fill))
            dc.FillRoundedRectangle(new RoundedRectangle(rect, radius, radius), bgBrush);

        // Whisper-thin, refined specular glass border (much softer than before)
        float topAlpha = dark ? (hovered ? 0.36f : 0.21f) : (hovered ? 0.72f : 0.48f);
        float botAlpha = dark ? (hovered ? 0.14f : 0.07f) : (hovered ? 0.28f : 0.16f);

        GradientStop[] rimStops =
        [
            new GradientStop(0.00f, new Color4(1f, 1f, 1f, topAlpha)),
            new GradientStop(0.45f, new Color4(1f, 1f, 1f, topAlpha * 0.26f)),
            new GradientStop(1.00f, new Color4(1f, 1f, 1f, botAlpha))
        ];

        using var stopCol = dc.CreateGradientStopCollection(rimStops);
        using var rimBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(rect.X, rect.Y), new Vector2(rect.Right, rect.Bottom)),
            stopCol);

        var insetRect = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f);
        dc.DrawRoundedRectangle(new RoundedRectangle(insetRect, radius, radius), rimBrush, 0.85f);
    }

    private void DrawStartTile(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        bool hovered = _hoveredZoneId == "start";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        float inset = 5f;
        var inner = new RectangleF(r.X + inset, r.Y + inset, r.Width - inset * 2f, r.Height - inset * 2f);
        using (var innerBg = dc.CreateSolidColorBrush(dark ? new Color4(0.08f, 0.09f, 0.12f, 0.68f) : new Color4(1f, 1f, 1f, 0.50f)))
            dc.FillRoundedRectangle(new RoundedRectangle(inner, 8f, 8f), innerBg);

        float glyphSize = r.Width * 0.40f;
        float gap = 2.4f;
        float pane = (glyphSize - gap) * 0.5f;
        float gx = r.X + (r.Width - glyphSize) * 0.5f;
        float gy = r.Y + (r.Height - glyphSize) * 0.5f;

        Color4 topPane = hovered ? accent : primary;
        Color4 botPane = hovered ? accent : new Color4(primary.R, primary.G, primary.B, primary.A * 0.78f);

        using var bTop = dc.CreateSolidColorBrush(topPane);
        using var bBot = dc.CreateSolidColorBrush(botPane);
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx, gy, pane, pane), 1.8f, 1.8f), bTop);
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx + pane + gap, gy, pane, pane), 1.8f, 1.8f), bTop);
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx, gy + pane + gap, pane, pane), 1.8f, 1.8f), bBot);
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx + pane + gap, gy + pane + gap, pane, pane), 1.8f, 1.8f), bBot);
    }

    private void DrawAppTileBackdrop(ID2D1DeviceContext dc, RectangleF r, float radius, TrackedWindow win, bool hovered, bool dark, Color4 accent)
    {
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: win.IsActive);

        float dotW = win.IsActive ? 12f : 4f;
        float dotH = 3.0f;
        float dx = r.X + (r.Width - dotW) * 0.5f;
        float dy = r.Bottom - 4.8f;
        var dotColor = win.IsActive
            ? accent
            : new Color4(0.22f, 0.74f, 0.98f, win.IsMinimized ? 0.42f : 0.90f);

        using var dotBrush = dc.CreateSolidColorBrush(dotColor);
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(dx, dy, dotW, dotH), dotH * 0.5f, dotH * 0.5f), dotBrush);
    }

    /// <summary>
    /// Gemini Usage / Credits 2-Bar Card (Session & Weekly) with iconic 4-point Gemini sparkle badge.
    /// </summary>
    private void DrawGeminiUsageCard(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 secondary)
    {
        bool hovered = _hoveredZoneId == "gemini";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        // Left rounded white/dark badge with Gemini 4-point Sparkle
        float badgeSize = r.Height - 10f;
        var badgeRect = new RectangleF(r.X + 5f, r.Y + 5f, badgeSize, badgeSize);
        using (var badgeBg = dc.CreateSolidColorBrush(dark ? new Color4(0.96f, 0.97f, 1f, 0.95f) : new Color4(0.08f, 0.10f, 0.16f, 0.94f)))
            dc.FillRoundedRectangle(new RoundedRectangle(badgeRect, 9f, 9f), badgeBg);

        // Draw iconic 4-point Gemini star with blue -> indigo -> cyan gradient
        float cx = badgeRect.X + badgeRect.Width * 0.5f;
        float cy = badgeRect.Y + badgeRect.Height * 0.5f;
        float outerR = badgeSize * 0.36f;
        float ctrl = outerR * 0.20f;

        using (var starGeo = _d2d.D2DFactory.CreatePathGeometry())
        {
            using (var sink = starGeo.Open())
            {
                sink.BeginFigure(new Vector2(cx, cy - outerR), FigureBegin.Filled);
                sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = new Vector2(cx + ctrl, cy - ctrl), Point2 = new Vector2(cx + outerR, cy) });
                sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = new Vector2(cx + ctrl, cy + ctrl), Point2 = new Vector2(cx, cy + outerR) });
                sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = new Vector2(cx - ctrl, cy + ctrl), Point2 = new Vector2(cx - outerR, cy) });
                sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = new Vector2(cx - ctrl, cy - ctrl), Point2 = new Vector2(cx, cy - outerR) });
                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }

            GradientStop[] gemStops =
            [
                new GradientStop(0.00f, new Color4(0.24f, 0.55f, 1.00f, 1f)),
                new GradientStop(0.55f, new Color4(0.58f, 0.38f, 0.98f, 1f)),
                new GradientStop(1.00f, new Color4(0.18f, 0.80f, 0.96f, 1f))
            ];
            using var gemStopCol = dc.CreateGradientStopCollection(gemStops);
            using var gemBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(cx - outerR, cy - outerR), new Vector2(cx + outerR, cy + outerR)),
                gemStopCol);
            dc.FillGeometry(starGeo, gemBrush);
        }

        // Tiny live green status dot on badge corner when Gemini / Antigravity is actively tracked
        if (_gemini.IsGeminiActiveNow)
        {
            using var liveDot = dc.CreateSolidColorBrush(new Color4(0.20f, 0.86f, 0.45f, 1f));
            dc.FillEllipse(new Ellipse(new Vector2(badgeRect.Right - 4f, badgeRect.Top + 4f), 2.8f, 2.8f), liveDot);
        }

        // Right 2 rows: Session & Semaine (matching the exact typography & layout of the reference!)
        float contentX = badgeRect.Right + 8f;
        float contentW = r.Right - contentX - 9f;
        float rowH = (r.Height - 10f) * 0.5f;
        float row1Y = r.Y + 5f;
        float row2Y = row1Y + rowH;

        DrawGeminiRow(dc, contentX, row1Y, contentW, rowH, "Session", _gemini.SessionPercent, _gemini.SessionSublabel, primary, secondary, dark);
        DrawGeminiRow(dc, contentX, row2Y, contentW, rowH, "Semaine", _gemini.WeeklyPercent, _gemini.WeeklySublabel, primary, secondary, dark);
    }

    private void DrawGeminiRow(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string label, int percent, string subLabel,
        Color4 primary, Color4 secondary, bool dark)
    {
        float labelW = 46f;
        float pctW = 30f;
        float subW = 40f;
        float barX = x + labelW + 2f;
        float barW = MathF.Max(22f, w - labelW - subW - pctW - 8f);
        float barH = 4.0f;
        float barY = y + (h - barH) * 0.5f;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _bold11.TextAlignment = TextAlignment.Leading;
        dc.DrawText(label, _bold11, new Vortice.Mathematics.Rect(x, y, labelW, h), pBrush);

        using (var trackBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.13f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(barX, barY, barW, barH), barH * 0.5f, barH * 0.5f), trackBrush);

        Color4 fillCol = percent >= 88
            ? new Color4(0.96f, 0.30f, 0.34f, 1f)
            : percent >= 70
                ? new Color4(0.98f, 0.72f, 0.18f, 1f)
                : new Color4(0.20f, 0.86f, 0.45f, 1f);

        float fillW = MathF.Max(barH, barW * Math.Clamp(percent / 100f, 0.04f, 1f));
        using (var fillBrush = dc.CreateSolidColorBrush(fillCol))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(barX, barY, fillW, barH), barH * 0.5f, barH * 0.5f), fillBrush);

        _regular10.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(subLabel, _regular10, new Vortice.Mathematics.Rect(barX + barW + 2f, y, subW, h), sBrush);

        _bold11.TextAlignment = TextAlignment.Trailing;
        dc.DrawText($"{percent}%", _bold11, new Vortice.Mathematics.Rect(x + w - pctW, y, pctW, h), pBrush);
    }

    private void DrawMediaOrCalendarCard(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 secondary)
    {
        bool hovered = _hoveredZoneId == "media";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        float thumbSize = r.Height - 10f;
        var leftTile = new RectangleF(r.X + 5f, r.Y + 5f, thumbSize, thumbSize);

        bool hasMedia = _media.HasSession;

        if (hasMedia)
        {
            using ID2D1Bitmap? cover = _d2d.CreateBitmapFromBytes(dc, _media.ThumbnailBytes);
            if (cover is not null)
            {
                using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(leftTile, 8.5f, 8.5f));
                var lp = new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(leftTile.X, leftTile.Y, leftTile.Right, leftTile.Bottom),
                    GeometricMask = clipGeo,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1.0f,
                    LayerOptions = LayerOptions1.None
                };
                dc.PushLayer(lp, null!);
                dc.DrawBitmap(cover, new Vortice.RawRectF(leftTile.X, leftTile.Y, leftTile.Right, leftTile.Bottom), 1f, InterpolationMode.HighQualityCubic, null, null);
                dc.PopLayer();
            }
            else
            {
                using var bg = dc.CreateSolidColorBrush(new Color4(0.16f, 0.18f, 0.25f, 0.85f));
                dc.FillRoundedRectangle(new RoundedRectangle(leftTile, 8.5f, 8.5f), bg);
                using var noteBrush = dc.CreateSolidColorBrush(primary);
                _bold13.TextAlignment = TextAlignment.Center;
                dc.DrawText(_media.IsPlaying ? "♫" : "❚❚", _bold13, new Vortice.Mathematics.Rect(leftTile.X, leftTile.Y, leftTile.Width, leftTile.Height), noteBrush);
            }
        }
        else
        {
            using (var calBg = dc.CreateSolidColorBrush(dark ? new Color4(0.14f, 0.16f, 0.21f, 0.72f) : new Color4(1f, 1f, 1f, 0.65f)))
                dc.FillRoundedRectangle(new RoundedRectangle(leftTile, 8.5f, 8.5f), calBg);

            var fr = CultureInfo.GetCultureInfo("fr-FR");
            DateTime now = DateTime.Now;
            string shortDay = now.ToString("ddd", fr).TrimEnd('.').ToUpperInvariant();
            string dayNum = now.ToString("dd", fr);

            using var redBrush = dc.CreateSolidColorBrush(new Color4(0.96f, 0.32f, 0.28f, 1f));
            using var whiteBrush = dc.CreateSolidColorBrush(primary);

            _microBold9.TextAlignment = TextAlignment.Center;
            dc.DrawText(shortDay, _microBold9, new Vortice.Mathematics.Rect(leftTile.X, leftTile.Y + 2f, leftTile.Width, 12f), redBrush);

            _bold15.TextAlignment = TextAlignment.Center;
            dc.DrawText(dayNum, _bold15, new Vortice.Mathematics.Rect(leftTile.X, leftTile.Y + 12f, leftTile.Width, leftTile.Height - 13f), whiteBrush);
        }

        float textX = leftTile.Right + 8f;
        float textW = r.Right - textX - 8f;
        float line1Y = r.Y + 7f;
        float line2Y = r.Y + r.Height * 0.50f;

        Color4 accentBarColor = hasMedia
            ? (_media.IsPlaying ? new Color4(0.20f, 0.86f, 0.45f, 1f) : new Color4(0.96f, 0.62f, 0.14f, 1f))
            : new Color4(0.96f, 0.62f, 0.14f, 1f);

        using (var barBrush = dc.CreateSolidColorBrush(accentBarColor))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(textX, line1Y + 2f, 2.5f, 12.5f), 1.25f, 1.25f), barBrush);

        string title = hasMedia ? Truncate(_media.Title, 19) : "Rechercher";
        string subtitle = hasMedia
            ? $"{(_media.IsPlaying ? "▶" : "❚❚")} {Truncate(string.IsNullOrEmpty(_media.Artist) ? "Lecture en cours" : _media.Artist, 18)}"
            : "Aucun média actif";

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _bold11.TextAlignment = TextAlignment.Leading;
        dc.DrawText(title, _bold11, new Vortice.Mathematics.Rect(textX + 6.5f, line1Y, textW - 6.5f, 16f), pBrush);

        _regular10.TextAlignment = TextAlignment.Leading;
        dc.DrawText(subtitle, _regular10, new Vortice.Mathematics.Rect(textX, line2Y, textW, 15f), sBrush);
    }

    private void DrawChevronTile(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        bool hovered = _hoveredZoneId == "chevron";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: false);

        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        using var brush = dc.CreateSolidColorBrush(hovered ? accent : primary);
        dc.DrawLine(new Vector2(cx - 4.5f, cy + 2f), new Vector2(cx, cy - 2.5f), brush, 1.6f);
        dc.DrawLine(new Vector2(cx, cy - 2.5f), new Vector2(cx + 4.5f, cy + 2f), brush, 1.6f);
    }

    private void DrawDateClockCard(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 secondary)
    {
        bool hovered = _hoveredZoneId == "clock";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        var fr = CultureInfo.GetCultureInfo("fr-FR");
        DateTime now = DateTime.Now;
        string dayName = now.ToString("dddd", fr).ToUpperInvariant();
        string dateStr = fr.TextInfo.ToTitleCase(now.ToString("d MMM", fr));
        string timeStr = now.ToString("HH:mm", fr);

        using var redBrush = dc.CreateSolidColorBrush(new Color4(0.96f, 0.32f, 0.28f, 1f));
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);

        bool narrowClock = r.Width < 120f;
        if (narrowClock)
        {
            _bold15.TextAlignment = TextAlignment.Center;
            dc.DrawText(timeStr, _bold15, new Vortice.Mathematics.Rect(r.X, r.Y + 4f, r.Width, r.Height * 0.52f), primaryBrush);
            _regular10.TextAlignment = TextAlignment.Center;
            dc.DrawText(dateStr, _regular10, new Vortice.Mathematics.Rect(r.X, r.Y + r.Height * 0.52f, r.Width, r.Height * 0.40f), secondaryBrush);
            return;
        }

        float leftX = r.X + 10f;
        float leftW = r.Width * 0.52f;
        _microBold9.TextAlignment = TextAlignment.Leading;
        dc.DrawText(dayName, _microBold9, new Vortice.Mathematics.Rect(leftX, r.Y + 8f, leftW, 13f), redBrush);

        _bold13.TextAlignment = TextAlignment.Leading;
        dc.DrawText(dateStr, _bold13, new Vortice.Mathematics.Rect(leftX, r.Y + 21f, leftW, 18f), primaryBrush);

        float rightW = r.Width * 0.44f;
        float rightX = r.Right - rightW - 10f;
        _bold16.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(timeStr, _bold16, new Vortice.Mathematics.Rect(rightX, r.Y + 5f, rightW, 21f), primaryBrush);

        _regular10.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(dark ? "Sombre" : "Clair", _regular10, new Vortice.Mathematics.Rect(rightX, r.Y + 25f, rightW, 14f), secondaryBrush);
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..(maxChars - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_MOUSEACTIVATE:
                return HostWin32.MA_NOACTIVATE;

            case HostWin32.WM_TIMER when (nuint)wParam == HitTestTimerId:
                UpdateClickThroughFromCursor();
                return 0;

            case HostWin32.WM_TIMER when (nuint)wParam == MagnifyTimerId:
                StepMagnificationAnimation();
                return 0;

            case HostWin32.WM_MOUSEMOVE:
                if (!_trackingMouseLeave)
                {
                    var tme = new HostWin32.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<HostWin32.TRACKMOUSEEVENT>(),
                        dwFlags = HostWin32.TME_LEAVE,
                        hwndTrack = Hwnd
                    };
                    HostWin32.TrackMouseEvent(ref tme);
                    _trackingMouseLeave = true;
                }
                UpdateHoverFromClientPoint((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingMouseLeave = false;
                ClearHover();
                return 0;

            case HostWin32.WM_LBUTTONUP:
                HandleLeftClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_RBUTTONUP:
                ShowContextMenu();
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_hoveredZoneId == "media" && _media.HasSession)
                    _onMediaSkip(delta > 0);
                return 0;

            case HostWin32.WM_DPICHANGED:
                int newDpi = (int)(wParam & 0xFFFF);
                if (newDpi >= 96)
                {
                    _dpiScale = newDpi / 96f;
                    RepositionWindow();
                    LayoutAndRender(animateDock: false);
                }
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateClickThroughFromCursor()
    {
        if (!HostWin32.GetCursorPos(out var pt))
            return;

        HostWin32.ScreenToClient(Hwnd, ref pt);
        float xDip = pt.X / _dpiScale;
        float yDip = pt.Y / _dpiScale;

        // Include slightly raised magnified icons area when already hovering apps
        bool overDock = _dockCapsule.ContainsDip(xDip, yDip) ||
            (_mouseInAppsBand && xDip >= _dockCapsule.X && xDip <= _dockCapsule.X + _dockCapsule.WidthDip &&
             yDip >= _dockCapsule.Y - 16f && yDip <= _dockCapsule.Y + _dockCapsule.HeightDip);

        if (overDock && _isClickThrough)
            SetClickThrough(false);
        else if (!overDock && !_isClickThrough)
        {
            SetClickThrough(true);
            ClearHover();
        }
    }

    private void SetClickThrough(bool clickThrough)
    {
        _isClickThrough = clickThrough;
        nint exStyle = NativeWin32.GetWindowLongPtr(Hwnd, NativeWin32.GWL_EXSTYLE);
        if (clickThrough)
            exStyle |= (nint)NativeWin32.WS_EX_TRANSPARENT;
        else
            exStyle &= ~(nint)NativeWin32.WS_EX_TRANSPARENT;
        NativeWin32.SetWindowLongPtr(Hwnd, NativeWin32.GWL_EXSTYLE, exStyle);
    }

    private void UpdateHoverFromClientPoint(int clientX, int clientY)
    {
        float xDip = clientX / _dpiScale;
        float yDip = clientY / _dpiScale;
        _mouseClientXDip = xDip;

        // Check whether cursor is inside the Apps band for macOS fisheye magnification
        bool inApps = false;
        if (_appSlots.Count > 0)
        {
            float appsLeft = _dockCapsule.X + _appSlots[0].Rect.X - 6f;
            float appsRight = _dockCapsule.X + _appSlots[^1].Rect.Right + 6f;
            inApps = xDip >= appsLeft && xDip <= appsRight &&
                     yDip >= _dockCapsule.Y - 16f && yDip <= _dockCapsule.Y + _dockCapsule.HeightDip;
        }
        _mouseInAppsBand = inApps;

        if (_settings.EnableAnimations && _appSlots.Count > 0)
            EnsureMagnifyTimerRunning();

        string? hitId = FindZoneAtClientDip(xDip, yDip)?.Id;
        if (hitId != _hoveredZoneId)
        {
            _hoveredZoneId = hitId;
            RedrawDock();
            RedrawMagnifiedIconsOverlay();
        }
    }

    private void ClearHover()
    {
        _mouseInAppsBand = false;
        _mouseClientXDip = -1000f;

        if (_settings.EnableAnimations && _appSlots.Count > 0)
            EnsureMagnifyTimerRunning();

        if (_hoveredZoneId is not null)
        {
            _hoveredZoneId = null;
            RedrawDock();
            RedrawMagnifiedIconsOverlay();
        }
    }

    private void EnsureMagnifyTimerRunning()
    {
        if (_magnifyTimerActive) return;
        _magnifyTimerActive = true;
        HostWin32.SetTimer(Hwnd, MagnifyTimerId, 16, 0); // 60 FPS smooth easing while hovering/settling
    }

    private void StepMagnificationAnimation()
    {
        if (_appSlots.Count == 0 || _appScales.Length != _appSlots.Count)
        {
            StopMagnifyTimer();
            return;
        }

        float maxScale = MathF.Max(1.1f, _theme.Motion.HoverScale); // 1.48x macOS magnification
        const float spreadDip = 104f; // Smooth bell wave reaching 1-2 neighbor icons
        const float easing = 0.28f;

        bool anyMoving = false;
        float dockX = _dockCapsule.X;

        for (int i = 0; i < _appSlots.Count; i++)
        {
            float targetScale = 1.0f;
            if (_mouseInAppsBand)
            {
                float iconCenterX = dockX + _appSlots[i].Rect.X + _appSlots[i].Rect.Width * 0.5f;
                float dist = MathF.Abs(_mouseClientXDip - iconCenterX);
                if (dist < spreadDip)
                {
                    float t = 1f - dist / spreadDip;
                    // Smooth raised-cosine bell curve (authentic macOS Dock magnification curve)
                    float curve = 0.5f - 0.5f * MathF.Cos(t * MathF.PI);
                    targetScale = 1.0f + (maxScale - 1.0f) * curve;
                }
            }

            float current = _appScales[i];
            float delta = targetScale - current;
            if (MathF.Abs(delta) > 0.004f)
            {
                _appScales[i] = current + delta * easing;
                anyMoving = true;
            }
            else
            {
                _appScales[i] = targetScale;
            }
        }

        RedrawMagnifiedIconsOverlay();

        if (!anyMoving && !_mouseInAppsBand)
            StopMagnifyTimer();
    }

    private void StopMagnifyTimer()
    {
        if (!_magnifyTimerActive) return;
        _magnifyTimerActive = false;
        HostWin32.KillTimer(Hwnd, MagnifyTimerId);
    }

    private HitZone? FindZoneAtClientDip(float clientXDip, float clientYDip)
    {
        float localX = clientXDip - _dockCapsule.X;
        float localY = clientYDip - _dockCapsule.Y;
        foreach (var z in _zones)
        {
            float extraTop = z.Id.StartsWith("app_", StringComparison.Ordinal) && _mouseInAppsBand ? 14f : 0f;
            if (localX >= z.X && localX <= z.X + z.W && localY >= z.Y - extraTop && localY <= z.Y + z.H)
                return z;
        }
        return null;
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        HitZone? zone = FindZoneAtClientDip(clientX / _dpiScale, clientY / _dpiScale);
        if (zone is null) return;

        switch (zone.Value.Id)
        {
            case "start":
                ShellActions.OpenStartMenu();
                break;
            case "clock":
                _onToggleTheme();
                break;
            case "gemini":
                _onOpenGeminiDashboard();
                break;
            case "media":
                if (_media.HasSession) _onMediaPlayPause();
                else ShellActions.OpenWindowsSearch();
                break;
            case "chevron":
                ShowContextMenu();
                break;
            default:
                if (zone.Value.TargetHwnd != 0)
                    WindowTracker.ActivateOrToggleMinimize(zone.Value.TargetHwnd);
                break;
        }
    }

    private void ShowContextMenu()
    {
        if (!HostWin32.GetCursorPos(out var pt))
            return;

        nint menu = HostWin32.CreatePopupMenu();
        try
        {
            string themeLabel = _theme.IsDark
                ? "Passer au verre Crystal Clair"
                : "Passer au verre Crystal Sombre";

            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdToggleTheme, themeLabel);
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.IsCompactMode ? HostWin32.MF_CHECKED : 0), CmdToggleCompact, "Mode Compact");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.FilterWindowsByMonitor ? HostWin32.MF_CHECKED : 0), CmdToggleFilterByMonitor, "Filtrer les apps par écran");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.HideNativeTaskbar ? HostWin32.MF_CHECKED : 0), CmdToggleNativeTaskbar, "Remplacer la barre Windows native");
            HostWin32.AppendMenuW(menu, HostWin32.MF_SEPARATOR, 0, null);
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.ShowClockWidget ? HostWin32.MF_CHECKED : 0), CmdToggleClockWidget, "Widget : Date & Heure");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.ShowGeminiWidget ? HostWin32.MF_CHECKED : 0), CmdToggleGeminiWidget, "Widget : Crédits / Usage Gemini");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.ShowMediaCardWidget ? HostWin32.MF_CHECKED : 0), CmdToggleMediaCard, "Widget : Lecteur Média / Calendrier");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdResetGeminiSession, "Réinitialiser la session Gemini (0%)");
            HostWin32.AppendMenuW(menu, HostWin32.MF_SEPARATOR, 0, null);
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdReloadMonitors, $"Recharger les écrans ({_monitor.FriendlyName})");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdQuit, "Quitter & restaurer la barre Windows (Ctrl+Alt+Shift+Q)");

            HostWin32.SetForegroundWindow(Hwnd);
            uint cmd = HostWin32.TrackPopupMenu(
                menu,
                HostWin32.TPM_RETURNCMD | HostWin32.TPM_RIGHTBUTTON,
                pt.X, pt.Y, 0, Hwnd, 0);

            switch (cmd)
            {
                case CmdToggleTheme: _onToggleTheme(); break;
                case CmdToggleCompact: _onToggleCompact(); break;
                case CmdToggleFilterByMonitor: _onToggleFilterByMonitor(); break;
                case CmdToggleNativeTaskbar: _onToggleNativeTaskbar(); break;
                case CmdToggleClockWidget: _onToggleWidget("clock"); break;
                case CmdToggleGeminiWidget: _onToggleWidget("gemini"); break;
                case CmdToggleMediaCard: _onToggleWidget("media"); break;
                case CmdResetGeminiSession: _onResetGeminiSession(); break;
                case CmdReloadMonitors: _onReloadMonitors(); break;
                case CmdQuit: _onQuit(); break;
            }
        }
        finally
        {
            HostWin32.DestroyMenu(menu);
        }
    }

    private void DisposeTextFormats()
    {
        _bold11.Dispose();
        _bold13.Dispose();
        _bold15.Dispose();
        _bold16.Dispose();
        _regular10.Dispose();
        _microBold9.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopMagnifyTimer();
        HostWin32.KillTimer(Hwnd, HitTestTimerId);
        _iconOverlayBrush?.Dispose();
        _iconOverlaySurface?.Dispose();
        _iconOverlayVisual.Dispose();
        _dockCapsule.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        DisposeTextFormats();
        HostWin32.DestroyWindow(Hwnd);
    }
}
