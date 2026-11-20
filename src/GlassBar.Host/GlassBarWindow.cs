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
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace GlassBar.Host;

/// <summary>
/// Unified floating Liquid Glass dock window per monitor, featuring nested squircle glass tiles:
/// [Start] [CPU/RAM 2-Bar Card] [Open Apps Squircles] [Media / Calendar Card] [Liquid Wave Volume] [^] [Date & Clock]
/// </summary>
internal sealed class GlassBarWindow : IDisposable
{
    private const float ShadowPadTopDip = 20f;
    private const float ShadowPadBottomDip = 34f;
    private const float ShadowPadSideDip = 22f;

    private const nuint HitTestTimerId = 1001;

    private const uint CmdToggleTheme = 1;
    private const uint CmdToggleCompact = 2;
    private const uint CmdToggleFilterByMonitor = 3;
    private const uint CmdToggleSystemStats = 4;
    private const uint CmdToggleMediaCard = 5;
    private const uint CmdToggleVolumeWidget = 6;
    private const uint CmdReloadMonitors = 7;
    private const uint CmdQuit = 8;

    private readonly MonitorDescriptor _monitor;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private readonly Action _onToggleTheme;
    private readonly Action _onToggleCompact;
    private readonly Action _onToggleFilterByMonitor;
    private readonly Action<string> _onToggleWidget;
    private readonly Action _onReloadMonitors;
    private readonly Action _onQuit;
    private readonly Action<int> _onVolumeScroll;
    private readonly Action _onVolumeMuteToggle;
    private readonly Action _onMediaPlayPause;
    private readonly Action<bool> _onMediaSkip;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _dockCapsule;

    private GlassTheme _theme;
    private IReadOnlyList<TrackedWindow> _visibleWindows = [];
    private SystemStatsSnapshot _stats = new(0, 0, 0, 0);
    private AudioSnapshot _audio = new(78, false, true);
    private MediaSnapshot _media = new(false, string.Empty, string.Empty, false, null, 0);

    private float _barWidthDip;
    private float _barHeightDip;
    private float _dpiScale;
    private float _wavePhase;
    private bool _isClickThrough = true;
    private bool _trackingMouseLeave;
    private bool _isDockHovered;
    private bool _disposed;

    // Interactive hit zones (in dock-local DIP coordinates relative to _dockCapsule top-left)
    private readonly record struct HitZone(string Id, float X, float Y, float W, float H, nint TargetHwnd = 0);
    private readonly List<HitZone> _zones = [];
    private string? _hoveredZoneId;

    // Layout rects inside the unified dock (dock-local DIPs)
    private RectangleF _startRect;
    private RectangleF _statsRect;
    private bool _showStats;
    private readonly List<(RectangleF Rect, TrackedWindow Window)> _appSlots = [];
    private RectangleF _mediaRect;
    private bool _showMedia;
    private RectangleF _volumeRect;
    private bool _showVolume;
    private RectangleF _chevronRect;
    private RectangleF _clockRect;

    private IDWriteTextFormat _bold11;
    private IDWriteTextFormat _bold13;
    private IDWriteTextFormat _bold15;
    private IDWriteTextFormat _bold16;
    private IDWriteTextFormat _regular10;
    private IDWriteTextFormat _regular11;
    private IDWriteTextFormat _microBold9;

    public nint Hwnd { get; }
    public MonitorDescriptor Monitor => _monitor;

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
        Action<string> onToggleWidget,
        Action onReloadMonitors,
        Action onQuit,
        Action<int> onVolumeScroll,
        Action onVolumeMuteToggle,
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
        _onToggleWidget = onToggleWidget;
        _onReloadMonitors = onReloadMonitors;
        _onQuit = onQuit;
        _onVolumeScroll = onVolumeScroll;
        _onVolumeMuteToggle = onVolumeMuteToggle;
        _onMediaPlayPause = onMediaPlayPause;
        _onMediaSkip = onMediaSkip;
        _dpiScale = monitor.ScaleFactor;

        (_bold11, _bold13, _bold15, _bold16, _regular10, _regular11, _microBold9) = CreateTextFormats(theme);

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

        LayoutAndRender(animateDock: false);

        if (_settings.EnableAnimations)
            _dockCapsule.PlayEntranceAnimation();

        HostWin32.SetTimer(Hwnd, HitTestTimerId, 20, 0);
    }

    private (IDWriteTextFormat b11, IDWriteTextFormat b13, IDWriteTextFormat b15, IDWriteTextFormat b16, IDWriteTextFormat r10, IDWriteTextFormat r11, IDWriteTextFormat m9)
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

        var r11 = f.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11f);
        r11.WordWrapping = WordWrapping.NoWrap;
        r11.ParagraphAlignment = ParagraphAlignment.Center;

        var m9 = f.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 8.8f);
        m9.WordWrapping = WordWrapping.NoWrap;
        m9.ParagraphAlignment = ParagraphAlignment.Center;

        return (b11, b13, b15, b16, r10, r11, m9);
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx()
    {
        float capsuleH = _settings.IsCompactMode ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
        _barHeightDip = capsuleH + ShadowPadTopDip + ShadowPadBottomDip;
        _barWidthDip = _monitor.WorkArea.Width / _dpiScale;

        int winW = _monitor.WorkArea.Width;
        int winH = (int)MathF.Ceiling(_barHeightDip * _dpiScale);
        int winX = _monitor.WorkArea.Left;

        int desiredCapsuleBottomY = _monitor.WorkArea.Bottom - (int)MathF.Round(_theme.Layout.BottomMargin * _dpiScale);
        int winY = desiredCapsuleBottomY - winH + (int)MathF.Round(ShadowPadBottomDip * _dpiScale);

        return (winX, winY, winW, winH);
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush sharedGlassBrush)
    {
        _theme = theme;
        DisposeTextFormats();
        (_bold11, _bold13, _bold15, _bold16, _regular10, _regular11, _microBold9) = CreateTextFormats(theme);

        _dockCapsule.UpdateGlassBrush(sharedGlassBrush);
        _dockCapsule.ApplyTheme(theme);

        RepositionWindow();
        LayoutAndRender(animateDock: false);
    }

    public void UpdateWindows(IReadOnlyList<TrackedWindow> allWindows)
    {
        _visibleWindows = _settings.FilterWindowsByMonitor
            ? allWindows.Where(w => w.MonitorHandle == _monitor.Handle).ToList()
            : allWindows;

        LayoutAndRender(animateDock: _settings.EnableAnimations);
    }

    public void UpdateWidgets(SystemStatsSnapshot stats, AudioSnapshot audio, MediaSnapshot media, bool advanceWave = true)
    {
        _stats = stats;
        _audio = audio;
        _media = media;
        if (advanceWave && !_settings.PerformanceMode)
            _wavePhase = (_wavePhase + 0.55f) % (MathF.PI * 2f);

        RedrawDock();
    }

    private void RepositionWindow()
    {
        var (winX, winY, winW, winH) = ComputeWindowRectPx();
        HostWin32.SetWindowPos(
            Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
            HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);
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

        // Fixed tile widths (matching the reference proportions)
        float startW = tileH;
        float statsW = compact ? 168f : 194f;
        float mediaW = compact ? 176f : 204f;
        float volumeW = tileH;
        float chevronW = compact ? 26f : 32f;
        float clockW = isNarrow ? 94f : (compact ? 142f : 160f);
        float appSlotW = tileH;

        _showStats = _settings.ShowSystemStatsWidget && !isNarrow;
        _showMedia = _settings.ShowMediaCardWidget && !isNarrow;
        _showVolume = _settings.ShowLiquidVolumeWidget;

        float fixedWidth = padX * 2f + startW + gap + chevronW + gap + clockW;
        if (_showStats) fixedWidth += statsW + gap;
        if (_showMedia) fixedWidth += mediaW + gap;
        if (_showVolume) fixedWidth += volumeW + gap;

        // Compute how many app icons fit cleanly without overflowing
        float remainingForApps = MathF.Max(appSlotW, maxDockW - fixedWidth);
        int maxApps = Math.Max(1, (int)((remainingForApps + gap) / (appSlotW + gap)));
        int appCount = Math.Min(_visibleWindows.Count, maxApps);

        float appsWidth = appCount > 0 ? appCount * appSlotW + (appCount - 1) * gap : 0f;
        float totalDockW = MathF.Min(maxDockW, fixedWidth + (appCount > 0 ? appsWidth + gap : 0f));

        float dockX = (_barWidthDip - totalDockW) * 0.5f;
        float dockY = ShadowPadTopDip;

        // Build exact tile rects from left to right (dock-local DIP coordinates)
        _zones.Clear();
        _appSlots.Clear();

        float cursor = padX;

        // 1. Start squircle
        _startRect = new RectangleF(cursor, tilePadY, startW, tileH);
        _zones.Add(new HitZone("start", cursor, tilePadY, startW, tileH));
        cursor += startW + gap;

        // 2. First 3 quick/open apps (like Explorer/VSCode/Telegram before the card) or all if stats hidden
        int preCardApps = _showStats && appCount > 3 ? 3 : (_showStats ? Math.Min(appCount, 2) : appCount);
        for (int i = 0; i < preCardApps; i++)
        {
            var r = new RectangleF(cursor, tilePadY, appSlotW, tileH);
            _appSlots.Add((r, _visibleWindows[i]));
            _zones.Add(new HitZone($"app_{i}", r.X, r.Y, r.Width, r.Height, _visibleWindows[i].Hwnd));
            cursor += appSlotW + gap;
        }

        // 3. CPU / RAM 2-Bar Liquid Glass Card (matches the 2-bar card in screenshot!)
        if (_showStats)
        {
            _statsRect = new RectangleF(cursor, tilePadY, statsW, tileH);
            _zones.Add(new HitZone("stats", cursor, tilePadY, statsW, tileH));
            cursor += statsW + gap;
        }

        // 4. Remaining open app squircles
        for (int i = preCardApps; i < appCount; i++)
        {
            var r = new RectangleF(cursor, tilePadY, appSlotW, tileH);
            _appSlots.Add((r, _visibleWindows[i]));
            _zones.Add(new HitZone($"app_{i}", r.X, r.Y, r.Width, r.Height, _visibleWindows[i].Hwnd));
            cursor += appSlotW + gap;
        }

        // 5. Media / Calendar Wide Card (matches FRI 20 | Calculus lecture card in screenshot!)
        if (_showMedia)
        {
            _mediaRect = new RectangleF(cursor, tilePadY, mediaW, tileH);
            _zones.Add(new HitZone("media", cursor, tilePadY, mediaW, tileH));
            cursor += mediaW + gap;
        }

        // 6. Liquid Wave Volume Squircle (matches the glowing blue water-wave squircle!)
        if (_showVolume)
        {
            _volumeRect = new RectangleF(cursor, tilePadY, volumeW, tileH);
            _zones.Add(new HitZone("volume", cursor, tilePadY, volumeW, tileH));
            cursor += volumeW + gap;
        }

        // 7. Quick Menu Chevron Squircle (^)
        _chevronRect = new RectangleF(cursor, tilePadY, chevronW, tileH);
        _zones.Add(new HitZone("chevron", cursor, tilePadY, chevronW, tileH));
        cursor += chevronW + gap;

        // 8. Right Date & Clock Capsule
        _clockRect = new RectangleF(cursor, tilePadY, clockW, tileH);
        _zones.Add(new HitZone("clock", cursor, tilePadY, clockW, tileH));

        _dockCapsule.SetBounds(dockX, dockY, totalDockW, dockH, radius, _dpiScale, animatePosition: animateDock);
        RedrawDock();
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

            // 2. CPU / RAM 2-Bar Card
            if (_showStats)
                DrawSystemStatsCard(dc, _statsRect, tileRadius, dark, primary, secondary);

            // 3. Open App Squircles
            for (int i = 0; i < _appSlots.Count; i++)
            {
                var (rect, win) = _appSlots[i];
                bool hovered = _hoveredZoneId == $"app_{i}";
                DrawAppTile(dc, rect, tileRadius, win, hovered, dark, primary, accent);
            }

            // 4. Media / Calendar Card
            if (_showMedia)
                DrawMediaOrCalendarCard(dc, _mediaRect, tileRadius, dark, primary, secondary);

            // 5. Liquid Wave Volume Squircle
            if (_showVolume)
                DrawLiquidVolumeTile(dc, _volumeRect, tileRadius, dark);

            // 6. Chevron Tile (^)
            DrawChevronTile(dc, _chevronRect, tileRadius, dark, primary, accent);

            // 7. Date & Clock Right Card
            DrawDateClockCard(dc, _clockRect, tileRadius, dark, primary, secondary);
        });
    }

    private void DrawGlassTile(ID2D1DeviceContext dc, RectangleF rect, float radius, bool dark, bool hovered, bool emphasize = false)
    {
        Color4 fill = dark
            ? hovered ? new Color4(1f, 1f, 1f, 0.14f) : (emphasize ? new Color4(0.06f, 0.08f, 0.12f, 0.42f) : new Color4(0.05f, 0.07f, 0.11f, 0.30f))
            : hovered ? new Color4(1f, 1f, 1f, 0.56f) : new Color4(1f, 1f, 1f, 0.28f);

        using (var bgBrush = dc.CreateSolidColorBrush(fill))
            dc.FillRoundedRectangle(new RoundedRectangle(rect, radius, radius), bgBrush);

        // Razor-thin Liquid Glass specular rim around every nested tile (signature look of the reference!)
        float topAlpha = dark ? (hovered ? 0.58f : 0.34f) : (hovered ? 0.90f : 0.65f);
        float botAlpha = dark ? (hovered ? 0.24f : 0.13f) : (hovered ? 0.42f : 0.24f);

        GradientStop[] rimStops =
        [
            new GradientStop(0.00f, new Color4(1f, 1f, 1f, topAlpha)),
            new GradientStop(0.45f, new Color4(1f, 1f, 1f, topAlpha * 0.30f)),
            new GradientStop(1.00f, new Color4(1f, 1f, 1f, botAlpha))
        ];

        using var stopCol = dc.CreateGradientStopCollection(rimStops);
        using var rimBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(rect.X, rect.Y), new Vector2(rect.Right, rect.Bottom)),
            stopCol);

        var insetRect = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1f, rect.Height - 1f);
        dc.DrawRoundedRectangle(new RoundedRectangle(insetRect, radius, radius), rimBrush, 0.95f);
    }

    private void DrawStartTile(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        bool hovered = _hoveredZoneId == "start";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        // Inner dark smoked glass keycap (like the Start button in the reference!)
        float inset = 5f;
        var inner = new RectangleF(r.X + inset, r.Y + inset, r.Width - inset * 2f, r.Height - inset * 2f);
        using (var innerBg = dc.CreateSolidColorBrush(dark ? new Color4(0.08f, 0.09f, 0.12f, 0.72f) : new Color4(1f, 1f, 1f, 0.55f)))
            dc.FillRoundedRectangle(new RoundedRectangle(inner, 8f, 8f), innerBg);

        // 4 luminous silver-white rounded panes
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

    private void DrawAppTile(ID2D1DeviceContext dc, RectangleF r, float radius, TrackedWindow win, bool hovered, bool dark, Color4 primary, Color4 accent)
    {
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: win.IsActive);

        float baseIcon = _settings.IsCompactMode ? 22f : _theme.Layout.IconSize;
        float size = hovered ? baseIcon * 1.09f : baseIcon;
        float ix = r.X + (r.Width - size) * 0.5f;
        float iy = r.Y + (r.Height - size) * 0.5f - (hovered ? 2.2f : 1.0f);

        using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, win.IconHandle);
        if (bmp is not null)
        {
            float opacity = win.IsMinimized && !hovered ? 0.65f : 1.0f;
            dc.DrawBitmap(
                bmp,
                new Vortice.RawRectF(ix, iy, ix + size, iy + size),
                opacity,
                InterpolationMode.HighQualityCubic,
                null,
                null);
        }
        else
        {
            using var fb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.22f));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(ix, iy, size, size), 7f, 7f), fb);
        }

        // Crisp glowing blue dot / active pill underneath (matching reference blue dot under VSCode & Telegram!)
        float dotW = win.IsActive ? 12f : 4f;
        float dotH = 3.2f;
        float dx = r.X + (r.Width - dotW) * 0.5f;
        float dy = r.Bottom - 5.0f;
        var dotColor = win.IsActive
            ? accent
            : new Color4(0.22f, 0.74f, 0.98f, win.IsMinimized ? 0.45f : 0.92f);

        using var dotBrush = dc.CreateSolidColorBrush(dotColor);
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(dx, dy, dotW, dotH), dotH * 0.5f, dotH * 0.5f), dotBrush);
    }

    private void DrawSystemStatsCard(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 secondary)
    {
        bool hovered = _hoveredZoneId == "stats";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        // Left crisp white rounded-square badge (exact visual twin of the white icon tile in the screenshot!)
        float badgeSize = r.Height - 10f;
        var badgeRect = new RectangleF(r.X + 5f, r.Y + 5f, badgeSize, badgeSize);
        using (var whiteBg = dc.CreateSolidColorBrush(dark ? new Color4(0.97f, 0.98f, 1f, 0.96f) : new Color4(0.12f, 0.15f, 0.22f, 0.92f)))
            dc.FillRoundedRectangle(new RoundedRectangle(badgeRect, 9f, 9f), whiteBg);

        // Minimalist dark processor chip glyph inside the white badge
        Color4 chipColor = dark ? new Color4(0.08f, 0.10f, 0.15f, 1f) : new Color4(1f, 1f, 1f, 0.96f);
        using (var chipBrush = dc.CreateSolidColorBrush(chipColor))
        {
            float cSize = badgeSize * 0.46f;
            float cx = badgeRect.X + (badgeRect.Width - cSize) * 0.5f;
            float cy = badgeRect.Y + (badgeRect.Height - cSize) * 0.5f;
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx, cy, cSize, cSize), 2.8f, 2.8f), chipBrush, 1.8f);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 4f, cy + 4f, cSize - 8f, cSize - 8f), 1.5f, 1.5f), chipBrush);
            // Tiny chip pins
            float midX = cx + cSize * 0.5f;
            float midY = cy + cSize * 0.5f;
            dc.DrawLine(new Vector2(midX - 3f, cy - 3.5f), new Vector2(midX - 3f, cy - 0.5f), chipBrush, 1.5f);
            dc.DrawLine(new Vector2(midX + 3f, cy - 3.5f), new Vector2(midX + 3f, cy - 0.5f), chipBrush, 1.5f);
            dc.DrawLine(new Vector2(midX - 3f, cy + cSize + 0.5f), new Vector2(midX - 3f, cy + cSize + 3.5f), chipBrush, 1.5f);
            dc.DrawLine(new Vector2(midX + 3f, cy + cSize + 0.5f), new Vector2(midX + 3f, cy + cSize + 3.5f), chipBrush, 1.5f);
            dc.DrawLine(new Vector2(cx - 3.5f, midY - 3f), new Vector2(cx - 0.5f, midY - 3f), chipBrush, 1.5f);
            dc.DrawLine(new Vector2(cx - 3.5f, midY + 3f), new Vector2(cx - 0.5f, midY + 3f), chipBrush, 1.5f);
            dc.DrawLine(new Vector2(cx + cSize + 0.5f, midY - 3f), new Vector2(cx + cSize + 3.5f, midY - 3f), chipBrush, 1.5f);
            dc.DrawLine(new Vector2(cx + cSize + 0.5f, midY + 3f), new Vector2(cx + cSize + 3.5f, midY + 3f), chipBrush, 1.5f);
        }

        // Right 2 rows: CPU & RAM progress bars (vibrant green -> amber -> red)
        float contentX = badgeRect.Right + 8f;
        float contentW = r.Right - contentX - 9f;
        float rowH = (r.Height - 10f) * 0.5f;
        float row1Y = r.Y + 5f;
        float row2Y = row1Y + rowH;

        DrawStatRow(dc, contentX, row1Y, contentW, rowH, "CPU", _stats.CpuPercent, $"{_stats.CpuPercent}%", primary, secondary, dark);
        DrawStatRow(dc, contentX, row2Y, contentW, rowH, "RAM", _stats.RamPercent, $"{_stats.RamPercent}%", primary, secondary, dark);
    }

    private void DrawStatRow(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string label, int percent, string rightText,
        Color4 primary, Color4 secondary, bool dark)
    {
        float labelW = 34f;
        float pctW = 32f;
        float barX = x + labelW + 4f;
        float barW = MathF.Max(24f, w - labelW - pctW - 10f);
        float barH = 4.2f;
        float barY = y + (h - barH) * 0.5f;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        _bold11.TextAlignment = TextAlignment.Leading;
        dc.DrawText(label, _bold11, new Vortice.Mathematics.Rect(x, y, labelW, h), pBrush);

        // Track
        using (var trackBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.14f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(barX, barY, barW, barH), barH * 0.5f, barH * 0.5f), trackBrush);

        // Vibrant fill (emerald green #22C55E like screenshot, shifts amber >72%, coral >88%)
        Color4 fillCol = percent >= 88
            ? new Color4(0.96f, 0.30f, 0.34f, 1f)
            : percent >= 72
                ? new Color4(0.98f, 0.72f, 0.18f, 1f)
                : new Color4(0.20f, 0.86f, 0.45f, 1f);

        float fillW = MathF.Max(barH, barW * Math.Clamp(percent / 100f, 0.03f, 1f));
        using (var fillBrush = dc.CreateSolidColorBrush(fillCol))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(barX, barY, fillW, barH), barH * 0.5f, barH * 0.5f), fillBrush);

        // Right-aligned bold %
        _bold11.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(rightText, _bold11, new Vortice.Mathematics.Rect(x + w - pctW, y, pctW, h), pBrush);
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
            // Rounded Album Art Squircle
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
            // Exact Mini Calendar Squircle from the screenshot: dark tile + red uppercase day (VEN) + bold white date (20)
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

        // Right text column with amber/orange vertical accent bar (exact match to "| Calculus lecture"!)
        float textX = leftTile.Right + 8f;
        float textW = r.Right - textX - 8f;
        float line1Y = r.Y + 7f;
        float line2Y = r.Y + r.Height * 0.50f;

        Color4 accentBarColor = hasMedia
            ? (_media.IsPlaying ? new Color4(0.20f, 0.86f, 0.45f, 1f) : new Color4(0.96f, 0.62f, 0.14f, 1f))
            : new Color4(0.96f, 0.62f, 0.14f, 1f);

        using (var barBrush = dc.CreateSolidColorBrush(accentBarColor))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(textX, line1Y + 2f, 2.5f, 12.5f), 1.25f, 1.25f), barBrush);

        string title = hasMedia ? Truncate(_media.Title, 19) : "Rechercher Windows";
        string subtitle = hasMedia
            ? $"{(_media.IsPlaying ? "▶" : "❚❚")} {Truncate(string.IsNullOrEmpty(_media.Artist) ? "Lecture en cours" : _media.Artist, 18)}"
            : "Aucun média · Cliquer ici";

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _bold11.TextAlignment = TextAlignment.Leading;
        dc.DrawText(title, _bold11, new Vortice.Mathematics.Rect(textX + 6.5f, line1Y, textW - 6.5f, 16f), pBrush);

        _regular10.TextAlignment = TextAlignment.Leading;
        dc.DrawText(subtitle, _regular10, new Vortice.Mathematics.Rect(textX, line2Y, textW, 15f), sBrush);
    }

    private void DrawLiquidVolumeTile(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark)
    {
        bool hovered = _hoveredZoneId == "volume";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        float pct = _audio.IsMuted ? 0f : Math.Clamp(_audio.VolumePercent / 100f, 0f, 1f);
        float fillPct = _audio.IsMuted ? 0.18f : Math.Clamp(0.12f + pct * 0.82f, 0.12f, 0.94f);
        float waterTopY = r.Bottom - r.Height * fillPct;

        // Clip liquid wave strictly inside the rounded squircle
        var innerClip = new RectangleF(r.X + 1.2f, r.Y + 1.2f, r.Width - 2.4f, r.Height - 2.4f);
        using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(innerClip, radius - 1f, radius - 1f));
        var volLayerParams = new LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(innerClip.X, innerClip.Y, innerClip.Right, innerClip.Bottom),
            GeometricMask = clipGeo,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            LayerOptions = LayerOptions1.None
        };
        dc.PushLayer(volLayerParams, null!);

        // Build smooth sinusoidal wave polygon
        using (var waveGeo = _d2d.D2DFactory.CreatePathGeometry())
        {
            using (var sink = waveGeo.Open())
            {
                const int segments = 16;
                float amp = _audio.IsMuted ? 0.8f : 2.2f;
                Vector2 startPt = new(innerClip.X, waterTopY + MathF.Sin(_wavePhase) * amp);
                sink.BeginFigure(startPt, FigureBegin.Filled);
                for (int i = 1; i <= segments; i++)
                {
                    float t = i / (float)segments;
                    float x = innerClip.X + innerClip.Width * t;
                    float y = waterTopY + MathF.Sin(_wavePhase + t * MathF.PI * 2.2f) * amp;
                    sink.AddLine(new Vector2(x, y));
                }
                sink.AddLine(new Vector2(innerClip.Right, innerClip.Bottom + 2f));
                sink.AddLine(new Vector2(innerClip.X, innerClip.Bottom + 2f));
                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }

            // Glowing azure/cyan liquid gradient (matches the iconic blue liquid squircle in screenshot!)
            GradientStop[] waterStops = _audio.IsMuted
                ? [
                    new GradientStop(0.0f, new Color4(0.55f, 0.60f, 0.68f, 0.68f)),
                    new GradientStop(1.0f, new Color4(0.32f, 0.36f, 0.44f, 0.78f))
                  ]
                : [
                    new GradientStop(0.0f, new Color4(0.36f, 0.82f, 1.00f, 0.90f)),
                    new GradientStop(0.45f, new Color4(0.16f, 0.64f, 0.98f, 0.92f)),
                    new GradientStop(1.0f, new Color4(0.09f, 0.40f, 0.92f, 0.96f))
                  ];

            using var wStopCol = dc.CreateGradientStopCollection(waterStops);
            using var wBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(r.X, waterTopY), new Vector2(r.X, r.Bottom)),
                wStopCol);
            dc.FillGeometry(waveGeo, wBrush);

            // Bright liquid meniscus crest highlight
            using var crestBrush = dc.CreateSolidColorBrush(_audio.IsMuted
                ? new Color4(0.85f, 0.88f, 0.94f, 0.55f)
                : new Color4(0.75f, 0.96f, 1.00f, 0.90f));
            dc.DrawGeometry(waveGeo, crestBrush, 1.3f);
        }

        // Tiny glowing rising bubbles inside the liquid
        if (!_audio.IsMuted && _audio.VolumePercent > 15)
        {
            using var bubbleBrush = dc.CreateSolidColorBrush(new Color4(0.82f, 0.96f, 1f, 0.42f));
            dc.FillEllipse(new Ellipse(new Vector2(r.X + r.Width * 0.28f, r.Bottom - 8f), 1.4f, 1.4f), bubbleBrush);
            dc.FillEllipse(new Ellipse(new Vector2(r.X + r.Width * 0.70f, r.Bottom - 12f), 1.8f, 1.8f), bubbleBrush);
            dc.FillEllipse(new Ellipse(new Vector2(r.X + r.Width * 0.60f, r.Bottom - 6f), 1.1f, 1.1f), bubbleBrush);
        }

        dc.PopLayer();

        // Crisp white volume text centered over the liquid (matches "⚡ 78" look!)
        string volLabel = _audio.IsMuted ? "✕" : $"{_audio.VolumePercent}";
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
        _bold13.TextAlignment = TextAlignment.Center;
        dc.DrawText(volLabel, _bold13, new Vortice.Mathematics.Rect(r.X, r.Y, r.Width, r.Height), whiteBrush);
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
        using var sunBrush = dc.CreateSolidColorBrush(new Color4(0.98f, 0.78f, 0.18f, 1f));

        bool narrowClock = r.Width < 120f;
        if (narrowClock)
        {
            _bold15.TextAlignment = TextAlignment.Center;
            dc.DrawText(timeStr, _bold15, new Vortice.Mathematics.Rect(r.X, r.Y + 4f, r.Width, r.Height * 0.52f), primaryBrush);
            _regular10.TextAlignment = TextAlignment.Center;
            dc.DrawText(dateStr, _regular10, new Vortice.Mathematics.Rect(r.X, r.Y + r.Height * 0.52f, r.Width, r.Height * 0.40f), secondaryBrush);
            return;
        }

        // Left Column: Red uppercase day (VENDREDI) + Bold white date (20 Nov) — exact match to reference!
        float leftX = r.X + 11f;
        float leftW = r.Width * 0.50f;
        _microBold9.TextAlignment = TextAlignment.Leading;
        dc.DrawText(dayName, _microBold9, new Vortice.Mathematics.Rect(leftX, r.Y + 8f, leftW, 13f), redBrush);

        _bold13.TextAlignment = TextAlignment.Leading;
        dc.DrawText(dateStr, _bold13, new Vortice.Mathematics.Rect(leftX, r.Y + 21f, leftW, 18f), primaryBrush);

        // Right Column: Large Bold Time (21:39) + Crisp Sun/Moon Theme indicator underneath!
        float rightW = r.Width * 0.46f;
        float rightX = r.Right - rightW - 10f;
        _bold16.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(timeStr, _bold16, new Vortice.Mathematics.Rect(rightX, r.Y + 5f, rightW, 21f), primaryBrush);

        // Sun / Moon theme icon + label ("Clair" / "Sombre")
        float iconY = r.Y + 32f;
        float iconX = r.Right - 46f;
        if (dark)
        {
            dc.FillEllipse(new Ellipse(new Vector2(iconX, iconY), 3.3f, 3.3f), sunBrush);
            for (int a = 0; a < 8; a++)
            {
                float rad = a * MathF.PI / 4f;
                dc.DrawLine(
                    new Vector2(iconX + MathF.Cos(rad) * 4.8f, iconY + MathF.Sin(rad) * 4.8f),
                    new Vector2(iconX + MathF.Cos(rad) * 6.4f, iconY + MathF.Sin(rad) * 6.4f),
                    sunBrush, 1.1f);
            }
        }
        else
        {
            dc.DrawEllipse(new Ellipse(new Vector2(iconX, iconY), 4.2f, 4.2f), secondaryBrush, 1.3f);
        }

        _regular10.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(dark ? "Glass" : "Clair", _regular10, new Vortice.Mathematics.Rect(rightX, r.Y + 25f, rightW, 14f), secondaryBrush);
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
                HandleMouseWheel(delta);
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

        bool overDock = _dockCapsule.ContainsDip(xDip, yDip);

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

        bool overDock = _dockCapsule.ContainsDip(xDip, yDip);
        if (overDock != _isDockHovered)
        {
            _isDockHovered = overDock;
            if (_settings.EnableAnimations)
                _dockCapsule.AnimateHoverLift(overDock);
        }

        string? hitId = FindZoneAtClientDip(xDip, yDip)?.Id;
        if (hitId != _hoveredZoneId)
        {
            _hoveredZoneId = hitId;
            RedrawDock();
        }
    }

    private void ClearHover()
    {
        if (_isDockHovered)
        {
            _isDockHovered = false;
            if (_settings.EnableAnimations)
                _dockCapsule.AnimateHoverLift(false);
        }

        if (_hoveredZoneId is not null)
        {
            _hoveredZoneId = null;
            RedrawDock();
        }
    }

    private HitZone? FindZoneAtClientDip(float clientXDip, float clientYDip)
    {
        float localX = clientXDip - _dockCapsule.X;
        float localY = clientYDip - _dockCapsule.Y;
        foreach (var z in _zones)
        {
            if (localX >= z.X && localX <= z.X + z.W && localY >= z.Y && localY <= z.Y + z.H)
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
            case "media":
                if (_media.HasSession) _onMediaPlayPause();
                else ShellActions.OpenWindowsSearch();
                break;
            case "volume":
                _onVolumeMuteToggle();
                break;
            case "chevron":
                ShowContextMenu();
                break;
            case "clock":
                _onToggleTheme();
                break;
            default:
                if (zone.Value.TargetHwnd != 0)
                    WindowTracker.ActivateOrToggleMinimize(zone.Value.TargetHwnd);
                break;
        }
    }

    private void HandleMouseWheel(short delta)
    {
        if (_hoveredZoneId == "volume")
        {
            _onVolumeScroll(delta > 0 ? 4 : -4);
        }
        else if (_hoveredZoneId == "media" && _media.HasSession)
        {
            _onMediaSkip(delta > 0);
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
            HostWin32.AppendMenuW(menu, HostWin32.MF_SEPARATOR, 0, null);
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.ShowSystemStatsWidget ? HostWin32.MF_CHECKED : 0), CmdToggleSystemStats, "Widget : CPU / RAM (2 barres)");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.ShowMediaCardWidget ? HostWin32.MF_CHECKED : 0), CmdToggleMediaCard, "Widget : Lecteur Média / Calendrier");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.ShowLiquidVolumeWidget ? HostWin32.MF_CHECKED : 0), CmdToggleVolumeWidget, "Widget : Volume Liquide (molette)");
            HostWin32.AppendMenuW(menu, HostWin32.MF_SEPARATOR, 0, null);
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdReloadMonitors, $"Recharger les écrans ({_monitor.FriendlyName})");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdQuit, "Quitter GlassBar (Ctrl+Alt+Shift+Q)");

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
                case CmdToggleSystemStats: _onToggleWidget("stats"); break;
                case CmdToggleMediaCard: _onToggleWidget("media"); break;
                case CmdToggleVolumeWidget: _onToggleWidget("volume"); break;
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
        _regular11.Dispose();
        _microBold9.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        HostWin32.KillTimer(Hwnd, HitTestTimerId);
        _dockCapsule.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        DisposeTextFormats();
        HostWin32.DestroyWindow(Hwnd);
    }
}
