using System.Diagnostics;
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
/// macOS / iOS Liquid Glassmorphism floating dock window per monitor:
/// [Start] [Fixed Pinned Apps — frameless icons with macOS wave magnification] | [Gemini] [Media] [^] [Net · Sun · Vol] [Date & Clock]
/// </summary>
internal sealed class GlassBarWindow : IDisposable
{
    private const float ShadowPadTopDip = 52f;
    private const float ShadowPadBottomDip = 28f;
    private const float ShadowPadSideDip = 24f;

    private const nuint HitTestTimerId = 1001;
    private const nuint MagnifyTimerId = 1002;

    private readonly MonitorDescriptor _monitor;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;

    private readonly Action<GlassBarWindow, int, int> _onShowThemedMenu;
    private readonly Action<GlassBarWindow, DockAppItem, int, int> _onShowAppContextMenu;
    private readonly Action<GlassBarWindow, int, int> _onShowBackgroundApps;
    private readonly Action<GlassBarWindow, int, int, bool> _onShowNetworkFlyout;
    private readonly Action<GlassBarWindow, int, int, bool> _onShowAudioFlyout;
    private readonly Action<GlassBarWindow, int, int, bool> _onShowBrightnessFlyout;
    private readonly Action<GlassBarWindow, int, int> _onShowCalendarFlyout;
    private readonly Action<GlassBarWindow, int, int> _onShowStartMenu;
    private readonly Action<int, int> _onReorderPinnedApp;
    private readonly Action<string, string> _onReorderSection;
    private readonly Action _onSectionOrderCommitted;
    private readonly Action<GlassBarWindow, int, int> _onShowClockCalendar;
    private readonly Action<GlassBarWindow> _onOpenSettings;
    private readonly Action<GlassBarWindow, DockAppItem, int, int> _onShowWindowPicker;
    private readonly Action _onMediaPlayPause;
    private readonly Action<bool> _onMediaSkip;
    private readonly Action<int> _onVolumeScroll;
    private readonly Action _onVolumeMuteToggle;
    private readonly Action<nint, int> _onBrightnessScroll;
    private readonly Action<GlassBarWindow> _onToggleRevealDesktop;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _dockCapsule;

    private readonly SpriteVisual _iconOverlayVisual;
    private CompositionDrawingSurface? _iconOverlaySurface;
    private CompositionSurfaceBrush? _iconOverlayBrush;
    private int _overlayCapWpx;
    private int _overlayHpx;
    private float _overlayLeftDip;

    // GPU-baked static Left/Right dock widget clusters (0.02ms blit during 144Hz dock resize!)
    private ID2D1Bitmap1? _leftClusterBmp;
    private ID2D1Bitmap1? _rightClusterBmp;
    private float _leftClusterWDip;
    private float _rightClusterWDip;
    private bool _widgetsCacheDirty = true;

    private GlassTheme _theme;
    private IReadOnlyList<DockAppItem> _dockApps = [];
    private MediaSnapshot _media = new(false, string.Empty, string.Empty, false, null, 0);
    private CalendarSnapshot _calendar = new(false, 0, null, [], null);
    private AudioSnapshot _audio = new(75, false, true);
    private NetworkSnapshot _network = new(NetworkKind.Ethernet, "Ethernet", true);
    private WeatherSnapshot _weather = new(false, 0, WeatherCondition.PartlyCloudy, string.Empty, string.Empty);

    private float _barWidthDip;
    private float _barHeightDip;
    private float _dpiScale;
    private int _winScreenX;
    private int _winScreenY;
    private bool _isClickThrough = true;
    private bool _trackingMouseLeave;
    private bool _hiddenForFullscreen;
    private bool _disposed;

    private sealed class AnimatedAppSlot
    {
        public required string Key { get; init; }
        public required DockAppItem App { get; set; }
        public float Presence { get; set; } = 1f;
        public float PresenceVel { get; set; }
        public float TargetPresence { get; set; } = 1f;
        public bool IsClosing { get; set; }
        public float HoverScale { get; set; } = 1f;
    }

    // macOS magnification & smooth 144Hz critically-damped spring layout state (true native DWM VSync pacer)
    private readonly List<AnimatedAppSlot> _animatedSlots = [];
    private bool _hasInitialDockLayout;
    private float _pinnedOpenDividerPresence;
    private float _musicPresence;
    private float _musicPresenceVel;
    private float _targetMusicPresence;
    private MediaSnapshot _lastVisibleMedia = new(false, string.Empty, string.Empty, false, null, 0);
    private float _mouseClientXDip = -1000f;
    private bool _mouseInAppsBand;
    private volatile bool _magnifyTimerActive;
    private long _lastAnimTicks;

    // 144Hz Dock circular widget & Start button micro-animations
    private float _startHoverAnim;
    private float _startSheenT = 1f;
    private bool _wasStartHovered;
    private float _bgAppsFlipAnim;
    private float _bgAppsHoverAnim;
    private float _notifHoverAnim;
    private int _unreadNotificationCount;
    private float _controlsHoverAnim;
    private float _brightHoverAnim;
    private float _volHoverAnim;
    private float _displayBrightAnim = 80f;
    private float _displayVolAnim = 75f;

    public bool IsAnimating => _magnifyTimerActive;
    public Action? OnAnimationStarted { get; set; }
    public Action<nint>? OnActivateOrToggleWindow { get; set; }
    public Action<GlassBarWindow, int, int>? OnShowStartContextMenu { get; set; }
    public Action<float, bool>? OnStartButtonWidthChanged { get; set; }
    public Action<GlassBarWindow, int, int>? OnShowControlCenter { get; set; }
    public Action<GlassBarWindow>? OnShowNotifications { get; set; }

    public void SetNotificationIndicator(int unreadCount)
    {
        if (_disposed) return;
        int clamped = Math.Max(0, unreadCount);
        if (clamped == _unreadNotificationCount) return;
        _unreadNotificationCount = clamped;
        LayoutAndRender(animateDock: false);
    }

    /// <summary>
    /// Returns the exact physical screen coordinates (center X, dock top entry Y, tile width px)
    /// of the dock icon associated with <paramref name="hwnd"/> on this monitor, falling back to
    /// the dock center if no matching icon slot is present.
    /// </summary>
    public (int ScreenX, int ScreenY, float IconWidthPx) GetAppIconScreenAnchor(nint hwnd)
    {
        float dockTopDip = _dockCapsule.Y + 4f;
        int screenY = _winScreenY + (int)MathF.Round(dockTopDip * _dpiScale);
        float iconWidthPx = MathF.Max(28f, _theme.Layout.IconSize * _dpiScale);

        for (int i = 0; i < _appSlots.Count; i++)
        {
            var slot = _appSlots[i];
            if (slot.IsClosing) continue;
            bool match = slot.App.RunningHwnd == hwnd;
            if (!match && slot.App.OpenWindows.Count > 0)
            {
                for (int w = 0; w < slot.App.OpenWindows.Count; w++)
                {
                    if (slot.App.OpenWindows[w].Hwnd == hwnd)
                    {
                        match = true;
                        break;
                    }
                }
            }

            if (match)
            {
                float centerClientDip = _dockCapsule.X + slot.Rect.X + slot.Rect.Width * 0.5f;
                int screenX = _winScreenX + (int)MathF.Round(centerClientDip * _dpiScale);
                return (screenX, screenY, iconWidthPx);
            }
        }

        // Fallback: center of dock capsule on this monitor
        float fallbackCenterDip = _dockCapsule.X + _dockCapsule.WidthDip * 0.5f;
        return (_winScreenX + (int)MathF.Round(fallbackCenterDip * _dpiScale), screenY, iconWidthPx);
    }

    private readonly record struct HitZone(string Id, float X, float Y, float W, float H, int AppIndex = -1);
    private readonly List<HitZone> _zones = [];
    private readonly List<(string SectionId, RectangleF Rect)> _sectionBounds = [];
    private string? _hoveredZoneId;

    // Live drag-and-drop state for apps, navbar sections, and Start button live edge resize
    private enum DragMode { None, App, Section, StartResize }
    private DragMode _pressMode = DragMode.None;
    private bool _isDragging;
    private int _dragAppIndex = -1;
    private string? _dragSectionId;
    private float _pressStartClientXDip;
    private float _dragCursorClientXDip;
    private float _resizeStartWidthDip;
    private bool _hoverStartResizeEdge;

    // Layout rects (dock-local DIPs)
    private RectangleF _startRect;
    private readonly List<(RectangleF Rect, DockAppItem App, float Presence, bool IsClosing, float HoverScale)> _appSlots = [];
    private float _pinnedOpenDividerX;
    private bool _hasPinnedOpenDivider;
    private float _dividerX;
    private bool _hasDivider;
    private RectangleF _musicRect;
    private RectangleF _musicPrevRect;
    private RectangleF _musicPlayRect;
    private RectangleF _musicNextRect;
    private bool _showMusic;
    private RectangleF _calendarRect;
    private bool _showCalendar;
    private RectangleF _bgAppsRect;
    private bool _bgAppsOpen;
    private RectangleF _networkRect;
    private RectangleF _controlsPillRect;
    private RectangleF _controlsBtnRect;
    private RectangleF _brightnessRect;
    private RectangleF _volumeRect;
    private RectangleF _notifRect;
    private int _brightnessPercent = 80;
    private bool _showSystem;
    private RectangleF _clockRect;
    private bool _showClock;

    private IDWriteTextFormat _bold11;
    private IDWriteTextFormat _bold13;
    private IDWriteTextFormat _bold15;
    private IDWriteTextFormat _bold16;
    private IDWriteTextFormat _regular10;
    private IDWriteTextFormat _microBold9;

    public nint Hwnd { get; }
    public MonitorDescriptor Monitor => _monitor;
    public bool IsHiddenForFullscreen => _hiddenForFullscreen;
    public Func<bool>? CanAssertTopmost { get; set; }

    public void EnsureTopmost()
    {
        if (_disposed || _hiddenForFullscreen) return;
        if (CanAssertTopmost is not null && !CanAssertTopmost()) return;
        HostWin32.SetWindowPos(
            Hwnd, HostWin32.HWND_TOPMOST, 0, 0, 0, 0,
            HostWin32.SWP_NOMOVE | HostWin32.SWP_NOSIZE | HostWin32.SWP_NOACTIVATE);
    }

    public int ReservedBottomHeightPx
    {
        get
        {
            float dockH = _settings.IsCompactMode ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
            return (int)MathF.Round((dockH + _theme.Layout.BottomMargin + 6f) * _dpiScale);
        }
    }

    public void SetHiddenForFullscreen(bool hidden)
    {
        if (_hiddenForFullscreen == hidden) return;
        _hiddenForFullscreen = hidden;
        if (hidden)
        {
            NativeWin32.ShowWindow(Hwnd, NativeWin32.SW_HIDE);
        }
        else
        {
            HostWin32.SetWindowPos(
                Hwnd, HostWin32.HWND_TOPMOST, 0, 0, 0, 0,
                HostWin32.SWP_NOMOVE | HostWin32.SWP_NOSIZE | HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        }
    }

    public void SetBackgroundAppsOpen(bool isOpen)
    {
        if (_bgAppsOpen == isOpen || _disposed) return;
        _bgAppsOpen = isOpen;
        _widgetsCacheDirty = true;
        if (_settings.EnableAnimations)
            EnsureMagnifyTimerRunning();
        else
            _bgAppsFlipAnim = isOpen ? 1f : 0f;
        RedrawDock();
    }

    public GlassBarWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush sharedGlassBrush,
        GlassTheme theme,
        GlassBarSettings settings,
        Action<GlassBarWindow, int, int> onShowThemedMenu,
        Action<GlassBarWindow, DockAppItem, int, int> onShowAppContextMenu,
        Action<GlassBarWindow, int, int> onShowBackgroundApps,
        Action<GlassBarWindow, int, int, bool> onShowNetworkFlyout,
        Action<GlassBarWindow, int, int, bool> onShowAudioFlyout,
        Action<GlassBarWindow, int, int, bool> onShowBrightnessFlyout,
        Action<GlassBarWindow, int, int> onShowCalendarFlyout,
        Action<GlassBarWindow, int, int> onShowStartMenu,
        Action<int, int> onReorderPinnedApp,
        Action<string, string> onReorderSection,
        Action onSectionOrderCommitted,
        Action<GlassBarWindow, int, int> onShowClockCalendar,
        Action<GlassBarWindow> onOpenSettings,
        Action<GlassBarWindow, DockAppItem, int, int> onShowWindowPicker,
        Action onMediaPlayPause,
        Action<bool> onMediaSkip,
        Action<int> onVolumeScroll,
        Action onVolumeMuteToggle,
        Action<nint, int> onBrightnessScroll,
        Action<GlassBarWindow> onToggleRevealDesktop)
    {
        _monitor = monitor;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _settings = settings;
        _onShowThemedMenu = onShowThemedMenu;
        _onShowAppContextMenu = onShowAppContextMenu;
        _onShowBackgroundApps = onShowBackgroundApps;
        _onShowNetworkFlyout = onShowNetworkFlyout;
        _onShowAudioFlyout = onShowAudioFlyout;
        _onShowBrightnessFlyout = onShowBrightnessFlyout;
        _onShowCalendarFlyout = onShowCalendarFlyout;
        _onShowStartMenu = onShowStartMenu;
        _onReorderPinnedApp = onReorderPinnedApp;
        _onReorderSection = onReorderSection;
        _onSectionOrderCommitted = onSectionOrderCommitted;
        _onShowClockCalendar = onShowClockCalendar;
        _onOpenSettings = onOpenSettings;
        _onShowWindowPicker = onShowWindowPicker;
        _onMediaPlayPause = onMediaPlayPause;
        _onMediaSkip = onMediaSkip;
        _onVolumeScroll = onVolumeScroll;
        _onVolumeMuteToggle = onVolumeMuteToggle;
        _onBrightnessScroll = onBrightnessScroll;
        _onToggleRevealDesktop = onToggleRevealDesktop;
        _dpiScale = ComputeEffectiveVisualScale(monitor);

        (_bold11, _bold13, _bold15, _bold16, _regular10, _microBold9) = CreateTextFormats(theme);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOACTIVATE |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP |
            NativeWin32.WS_EX_LAYERED |
            NativeWin32.WS_EX_TRANSPARENT;

        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        var (winX, winY, winW, winH) = ComputeWindowRectPx();
        _winScreenX = winX;
        _winScreenY = winY;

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
        EnsureOverlaySurface(Math.Min(winW, 768), winH);

        LayoutAndRender(animateDock: false);

        EnsureTopmost();
        HostWin32.SetTimer(Hwnd, HitTestTimerId, 16, 0);
    }

    private void PlayUnifiedDockEntrance()
    {
        if (_disposed || !_settings.EnableAnimations) return;
        float liftPx = 16f * _dpiScale;
        _rootVisual.Offset = new Vector3(0f, liftPx, 0f);
        _rootVisual.Opacity = 0f;

        var offsetY = _compositor.CreateSpringScalarAnimation();
        offsetY.FinalValue = 0f;
        offsetY.DampingRatio = 0.82f;
        offsetY.Period = TimeSpan.FromMilliseconds(56);
        _rootVisual.StartAnimation("Offset.Y", offsetY);

        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(200);
        _rootVisual.StartAnimation(nameof(Visual.Opacity), fade);
    }

    private (IDWriteTextFormat b11, IDWriteTextFormat b13, IDWriteTextFormat b15, IDWriteTextFormat b16, IDWriteTextFormat r10, IDWriteTextFormat m9)
        CreateTextFormats(GlassTheme theme)
    {
        string font = theme.Typography.FontFamily;
        var f = _d2d;

        var b11 = f.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 12.6f);
        b11.WordWrapping = WordWrapping.NoWrap;
        b11.ParagraphAlignment = ParagraphAlignment.Center;
        ApplyEllipsisTrimming(b11);

        var b13 = f.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 14.0f);
        b13.WordWrapping = WordWrapping.NoWrap;
        b13.ParagraphAlignment = ParagraphAlignment.Center;
        ApplyEllipsisTrimming(b13);

        var b15 = f.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 16.5f);
        b15.WordWrapping = WordWrapping.NoWrap;
        b15.ParagraphAlignment = ParagraphAlignment.Center;

        var b16 = f.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 18.2f);
        b16.WordWrapping = WordWrapping.NoWrap;
        b16.ParagraphAlignment = ParagraphAlignment.Center;

        var r10 = f.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.4f);
        r10.WordWrapping = WordWrapping.NoWrap;
        r10.ParagraphAlignment = ParagraphAlignment.Center;
        ApplyEllipsisTrimming(r10);

        var m9 = f.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 10.0f);
        m9.WordWrapping = WordWrapping.NoWrap;
        m9.ParagraphAlignment = ParagraphAlignment.Center;

        return (b11, b13, b15, b16, r10, m9);
    }

    private void ApplyEllipsisTrimming(IDWriteTextFormat fmt)
    {
        using var ellipsis = _d2d.DWriteFactory.CreateEllipsisTrimmingSign(fmt);
        fmt.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, ellipsis);
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx()
    {
        float capsuleH = _settings.IsCompactMode ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
        _barHeightDip = capsuleH + ShadowPadTopDip + ShadowPadBottomDip;

        PixelRect anchor = _settings.HideNativeTaskbar ? _monitor.Bounds : _monitor.WorkArea;
        _barWidthDip = anchor.Width / _dpiScale;

        int winW = anchor.Width;
        int winH = (int)MathF.Ceiling(_barHeightDip * _dpiScale);
        int winX = anchor.Left;

        int desiredCapsuleBottomY = anchor.Bottom - (int)MathF.Round(_theme.Layout.BottomMargin * _dpiScale);
        int winY = desiredCapsuleBottomY - winH + (int)MathF.Round(ShadowPadBottomDip * _dpiScale);

        return (winX, winY, winW, winH);
    }

    private void EnsureOverlaySurface(int requiredWidthPx, int heightPx)
    {
        requiredWidthPx = Math.Max(64, requiredWidthPx);
        heightPx = Math.Max(1, heightPx);

        if (_iconOverlaySurface is null)
        {
            _overlayCapWpx = requiredWidthPx + 192;
            _overlayHpx = heightPx;
            _iconOverlaySurface = _d2d.GraphicsDevice.CreateDrawingSurface(
                new WinSize(_overlayCapWpx, _overlayHpx),
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                DirectXAlphaMode.Premultiplied);
            _iconOverlayBrush = _compositor.CreateSurfaceBrush(_iconOverlaySurface);
            _iconOverlayBrush.Stretch = CompositionStretch.None;
            _iconOverlayBrush.HorizontalAlignmentRatio = 0f;
            _iconOverlayBrush.VerticalAlignmentRatio = 0f;
            _iconOverlayVisual.Brush = _iconOverlayBrush;
        }
        else if (requiredWidthPx > _overlayCapWpx || heightPx != _overlayHpx || _overlayCapWpx > requiredWidthPx + 768)
        {
            _overlayCapWpx = requiredWidthPx + 192;
            _overlayHpx = heightPx;
            CompositionInterop.ResizeSurface(_iconOverlaySurface, _overlayCapWpx, _overlayHpx);
        }

        _iconOverlayVisual.Size = new Vector2(requiredWidthPx, heightPx);
    }

    private void InvalidateWidgetClusterCache()
    {
        _widgetsCacheDirty = true;
    }

    private void DisposeWidgetClusterBitmaps()
    {
        _leftClusterBmp?.Dispose();
        _leftClusterBmp = null;
        _rightClusterBmp?.Dispose();
        _rightClusterBmp = null;
        _leftClusterWDip = 0f;
        _rightClusterWDip = 0f;
        _widgetsCacheDirty = true;
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush sharedGlassBrush)
    {
        _theme = theme;
        DisposeTextFormats();
        (_bold11, _bold13, _bold15, _bold16, _regular10, _microBold9) = CreateTextFormats(theme);

        _dockCapsule.UpdateGlassBrush(sharedGlassBrush);
        _dockCapsule.ApplyTheme(theme);
        DisposeWidgetClusterBitmaps();

        RepositionWindow();
        LayoutAndRender(animateDock: false);
    }

    public void RepositionWindow()
    {
        var (winX, winY, winW, winH) = ComputeWindowRectPx();
        _winScreenX = winX;
        _winScreenY = winY;
        HostWin32.SetWindowPos(
            Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
            HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);
        EnsureOverlaySurface(Math.Min(winW, 768), winH);
        DisposeWidgetClusterBitmaps();
    }

    private static string GetDockAppKey(DockAppItem app) =>
        $"{app.ExecutablePath}|{app.Arguments ?? string.Empty}|{app.AppUserModelId ?? string.Empty}|{app.Name}";

    /// <summary>
    /// Exact analytical critically-damped 2nd-order macOS spring solver (zeta = 1.0).
    /// Produces a natural S-curve with zero initial jerk, silky liquid momentum, zero overshoot,
    /// and 100% symmetrical ease-in-out for both opening (0 -> 1) and closing (1 -> 0) at any refresh rate.
    /// </summary>
    private static bool StepCriticallyDampedSpring(ref float value, ref float velocity, float target, float omega, float dt)
    {
        float x = value - target;
        if (MathF.Abs(x) <= 0.0012f && MathF.Abs(velocity) <= 0.01f)
        {
            bool snapped = value != target;
            value = target;
            velocity = 0f;
            return snapped;
        }

        float exp = MathF.Exp(-omega * dt);
        float c1 = x;
        float c2 = velocity + omega * x;
        float poly = c1 + c2 * dt;
        value = target + poly * exp;
        velocity = (c2 - omega * poly) * exp;

        if (MathF.Abs(value - target) <= 0.0012f && MathF.Abs(velocity) <= 0.01f)
        {
            value = target;
            velocity = 0f;
        }
        return true;
    }

    public void UpdateDockApps(IReadOnlyList<DockAppItem> dockApps)
    {
        _dockApps = dockApps;

        if (!_hasInitialDockLayout || !_settings.EnableAnimations)
        {
            bool isFirstLayout = !_hasInitialDockLayout;
            _animatedSlots.Clear();
            foreach (var app in dockApps)
            {
                _animatedSlots.Add(new AnimatedAppSlot
                {
                    Key = GetDockAppKey(app),
                    App = app,
                    Presence = 1f,
                    TargetPresence = 1f,
                    IsClosing = false,
                    HoverScale = 1f
                });
            }
            _hasInitialDockLayout = true;
            LayoutAndRender(animateDock: false, isLiveFrame: false);
            if (isFirstLayout)
                PlayUnifiedDockEntrance();
            return;
        }

        var existingByKey = new Dictionary<string, (AnimatedAppSlot Slot, int OldIndex)>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _animatedSlots.Count; i++)
        {
            var s = _animatedSlots[i];
            if (!existingByKey.ContainsKey(s.Key))
                existingByKey[s.Key] = (s, i);
        }

        var incomingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<AnimatedAppSlot>(dockApps.Count + 2);

        foreach (var app in dockApps)
        {
            string key = GetDockAppKey(app);
            incomingKeys.Add(key);

            if (existingByKey.TryGetValue(key, out var found))
            {
                found.Slot.App = app;
                found.Slot.IsClosing = false;
                found.Slot.TargetPresence = 1f;
                merged.Add(found.Slot);
            }
            else
            {
                merged.Add(new AnimatedAppSlot
                {
                    Key = key,
                    App = app,
                    Presence = 0.02f,
                    TargetPresence = 1f,
                    IsClosing = false,
                    HoverScale = 1f
                });
            }
        }

        // Keep recently closed/unpinned apps in-place so their slot & icon smoothly shrink and collapse at 144Hz
        int insertedClosing = 0;
        for (int i = 0; i < _animatedSlots.Count; i++)
        {
            var old = _animatedSlots[i];
            if (incomingKeys.Contains(old.Key))
                continue;

            if (old.Presence > 0.015f)
            {
                old.IsClosing = true;
                old.TargetPresence = 0f;
                int insertAt = Math.Clamp(i, 0, merged.Count);
                merged.Insert(insertAt, old);
                insertedClosing++;
            }
        }

        _animatedSlots.Clear();
        _animatedSlots.AddRange(merged);

        bool needsAnim = insertedClosing > 0 ||
            _animatedSlots.Any(s => MathF.Abs(s.Presence - s.TargetPresence) > 0.004f);

        if (needsAnim)
        {
            LayoutAndRender(animateDock: false, isLiveFrame: true);
            EnsureMagnifyTimerRunning();
        }
        else
        {
            LayoutAndRender(animateDock: false, isLiveFrame: false);
        }
    }

    public void UpdateWidgets(MediaSnapshot media, CalendarSnapshot calendar, AudioSnapshot audio, NetworkSnapshot network, WeatherSnapshot weather, int brightnessPercent = -1)
    {
        if (brightnessPercent >= 0)
            _brightnessPercent = Math.Clamp(brightnessPercent, 0, 100);
        bool hadActiveMusic = _showMusic;
        _media = media;
        if (media.HasSession)
            _lastVisibleMedia = media;
        _calendar = calendar;
        _audio = audio;
        _network = network;
        _weather = weather;
        InvalidateWidgetClusterCache();

        bool isNarrow = _barWidthDip < 1200f || _monitor.IsPortrait;
        bool wantMusic = _settings.ShowMusicWidget && !isNarrow && _media.HasSession;
        _targetMusicPresence = wantMusic ? 1f : 0f;

        if (!_settings.EnableAnimations)
        {
            _musicPresence = _targetMusicPresence;
            if (hadActiveMusic != wantMusic)
            {
                if (!wantMusic && _hoveredZoneId is "music" or "music_play" or "music_next")
                    _hoveredZoneId = null;
                LayoutAndRender(animateDock: false, isLiveFrame: false);
            }
            else
            {
                RedrawDock();
            }
            return;
        }

        if (MathF.Abs(_musicPresence - _targetMusicPresence) > 0.004f)
        {
            if (!wantMusic && _hoveredZoneId is "music" or "music_play" or "music_next")
                _hoveredZoneId = null;
            LayoutAndRender(animateDock: false, isLiveFrame: true);
            EnsureMagnifyTimerRunning();
        }
        else
        {
            float targetVol = _audio.IsMuted ? 0f : _audio.VolumePercent;
            if (MathF.Abs(_displayBrightAnim - _brightnessPercent) > 0.25f || MathF.Abs(_displayVolAnim - targetVol) > 0.25f)
                EnsureMagnifyTimerRunning();
            RedrawDock();
        }
    }

    public (int screenX, int screenY) DockTopAnchorForZone(RectangleF dockLocalRect)
    {
        int x = _winScreenX + (int)MathF.Round((_dockCapsule.X + dockLocalRect.X + dockLocalRect.Width * 0.5f) * _dpiScale);
        int y = _winScreenY + (int)MathF.Round(_dockCapsule.Y * _dpiScale);
        return (x, y);
    }

    public (int screenX, int screenY) StartButtonAnchor() => DockTopAnchorForZone(_startRect);

    private static float ComputeEffectiveVisualScale(MonitorDescriptor monitor)
    {
        // Balanced per-monitor scaling: 1440p -> 1.00x (64px tall), 1080p -> 0.875x (56px tall — crisp & well proportioned)
        float shortEdgeDip = MathF.Min(monitor.Bounds.Width, monitor.Bounds.Height) / MathF.Max(0.5f, monitor.ScaleFactor);
        float resolutionScale = Math.Clamp(0.50f + 0.50f * (shortEdgeDip / 1440f), 0.86f, 1.08f);
        return monitor.ScaleFactor * resolutionScale;
    }

    public (int centerX, int topY, float dockWidthDip) DockAnchorGeometry()
    {
        int centerX = _winScreenX + (int)MathF.Round((_dockCapsule.X + _dockCapsule.WidthDip * 0.5f) * _dpiScale);
        int topY = _winScreenY + (int)MathF.Round(_dockCapsule.Y * _dpiScale);
        float monitorDipWidth = _dockCapsule.WidthDip * (_dpiScale / MathF.Max(0.5f, _monitor.ScaleFactor));
        return (centerX, topY, monitorDipWidth);
    }

    public (int x, int y) StartButtonScreenAnchor() => DockTopAnchorForZone(_startRect);
    public (int x, int y) NetworkButtonScreenAnchor() => DockTopAnchorForZone(_controlsPillRect.Width > 0 ? _controlsPillRect : _startRect);
    public (int x, int y) BrightnessButtonScreenAnchor() => DockTopAnchorForZone(_controlsPillRect.Width > 0 ? _controlsPillRect : _startRect);
    public (int x, int y) VolumeButtonScreenAnchor() => DockTopAnchorForZone(_controlsPillRect.Width > 0 ? _controlsPillRect : _startRect);

    public void LayoutAndRender(bool animateDock, bool isLiveFrame = false)
    {
        bool compact = _settings.IsCompactMode;
        float dockH = compact ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
        float radius = MathF.Min(_theme.Layout.CornerRadius, dockH * 0.5f);
        float padX = compact ? 7f : _theme.Layout.HorizontalPadding;
        float tilePadY = compact ? 4.5f : 6f;
        float tileH = dockH - tilePadY * 2f;
        float gap = compact ? 5f : _theme.Layout.CapsuleGap;
        float maxDockW = _barWidthDip - MathF.Max(_theme.Layout.SideMargin, ShadowPadSideDip) * 2f;

        bool isNarrow = _barWidthDip < 1200f || _monitor.IsPortrait;

        float startW = _settings.StartButtonWidth >= 40f
            ? Math.Clamp(_settings.StartButtonWidth, 40f, 180f)
            : tileH;
        float musicW = compact ? 220f : 254f;
        float calendarW = compact ? 184f : 212f;
        float roundBtnSize = MathF.Min(tileH - 2f, 42f); // Crisp perfect circular buttons for '^' & Notification bell
        float roundBtnY = tilePadY + (tileH - roundBtnSize) * 0.5f;
        float circleBtnSize = roundBtnSize;
        float circlePadY = roundBtnY;
        float circleGap = compact ? 5f : 6f;
        float clockW = isNarrow ? 104f : (compact ? 148f : 168f);
        float dividerSpace = 14f;
        float appSlotW = compact ? 38f : _theme.Layout.IconSlotWidth;
        float appGap = compact ? 5.5f : _theme.Layout.IconSlotGap;

        float musicEase = Math.Clamp(_musicPresence, 0f, 1f);
        _showMusic = _settings.ShowMusicWidget && !isNarrow && musicEase > 0.004f;
        _showCalendar = _settings.ShowCalendarWidget && !isNarrow;
        _showSystem = _settings.ShowSystemClusterWidget;
        _showClock = _settings.ShowClockWidget;

        float curMusicW = _showMusic ? musicW * musicEase : 0f;

        bool anyRightItem = _showMusic || _showCalendar || _showSystem || _showClock;
        float fixedWidth = padX * 2f + startW + gap + roundBtnSize + circleGap;
        if (_showMusic) fixedWidth += curMusicW + gap * musicEase;
        float ringSizeLayout = MathF.Min(tileH - 5f, 38f);
        float controlsPillW = 10f + ringSizeLayout * 3f + 10f;
        float notifBtnW = roundBtnSize;
        if (_showCalendar) fixedWidth += calendarW + gap;
        if (_showSystem) fixedWidth += controlsPillW + circleGap + notifBtnW + circleGap;
        if (_showClock) fixedWidth += clockW;
        if (anyRightItem) fixedWidth += dividerSpace;

        float remainingForApps = MathF.Max(appSlotW, maxDockW - fixedWidth - gap);
        int maxApps = Math.Max(1, (int)((remainingForApps + appGap) / (appSlotW + appGap)));

        // Count active slots + include any currently closing slots so they finish shrinking cleanly
        var slotsToLayout = new List<AnimatedAppSlot>(_animatedSlots.Count);
        int activeCount = 0;
        foreach (var s in _animatedSlots)
        {
            if (s.IsClosing)
            {
                slotsToLayout.Add(s);
            }
            else if (activeCount < maxApps)
            {
                slotsToLayout.Add(s);
                activeCount++;
            }
        }

        _zones.Clear();
        _appSlots.Clear();
        _sectionBounds.Clear();
        _networkRect = RectangleF.Empty;
        _controlsPillRect = RectangleF.Empty;
        _controlsBtnRect = RectangleF.Empty;
        _brightnessRect = RectangleF.Empty;
        _volumeRect = RectangleF.Empty;
        _notifRect = RectangleF.Empty;
        _hasDivider = false;
        _hasPinnedOpenDivider = false;
        _pinnedOpenDividerPresence = 0f;

        _settings.NormalizeSectionOrder();

        // Determine visible ordered sections so gaps and the macOS divider place cleanly in ANY user order
        var visibleSections = new List<string>();
        foreach (string sec in _settings.SectionOrder)
        {
            bool visible = sec switch
            {
                "start" => true,
                "apps" => slotsToLayout.Count > 0,
                "music" => _showMusic,
                "calendar" => _showCalendar,
                "bgapps" => true,
                "network" => false,    // Moved into Start Menu quick options
                "brightness" => false, // Moved into Start Menu quick options
                "volume" => _showSystem,
                "clock" => _showClock,
                _ => false
            };
            if (visible) visibleSections.Add(sec);
        }

        static bool IsCircleBtn(string id) => id is "bgapps" or "network" or "brightness" or "volume";

        float cursor = padX;
        for (int sIdx = 0; sIdx < visibleSections.Count; sIdx++)
        {
            string sec = visibleSections[sIdx];
            string? nextSec = sIdx + 1 < visibleSections.Count ? visibleSections[sIdx + 1] : null;
            float nextGap = nextSec is null ? 0f : (IsCircleBtn(sec) && IsCircleBtn(nextSec) ? circleGap : gap);

            switch (sec)
            {
                case "start":
                    _startRect = new RectangleF(cursor, tilePadY, startW, tileH);
                    _zones.Add(new HitZone("start", cursor, tilePadY, startW, tileH));
                    _sectionBounds.Add(("start", _startRect));
                    cursor += startW + (nextSec == "apps" ? gap + 2f : nextGap);
                    break;

                case "apps":
                {
                    float appsLeft = cursor;
                    bool hasPinned = slotsToLayout.Any(s => s.App.IsPinned && s.Presence > 0.006f);
                    float maxUnpinnedP = 0f;
                    foreach (var s in slotsToLayout)
                    {
                        if (!s.App.IsPinned && s.Presence > maxUnpinnedP)
                            maxUnpinnedP = s.Presence;
                    }
                    _pinnedOpenDividerPresence = hasPinned ? maxUnpinnedP : 0f;

                    bool insertedPinnedDivider = false;
                    float sumP = 0f;

                    for (int i = 0; i < slotsToLayout.Count; i++)
                    {
                        var slot = slotsToLayout[i];
                        // Subtle hairline separator between Fixed Pinned Apps and Currently Open Unpinned Apps
                        // Smoothly collapses its 9px width and opacity when the last unpinned app closes!
                        if (!insertedPinnedDivider && hasPinned && !slot.App.IsPinned && _pinnedOpenDividerPresence > 0.004f)
                        {
                            insertedPinnedDivider = true;
                            _hasPinnedOpenDivider = true;
                            float divW = 9f * Math.Clamp(_pinnedOpenDividerPresence, 0f, 1f);
                            _pinnedOpenDividerX = cursor + divW * 0.40f;
                            cursor += divW;
                        }

                        float p = Math.Clamp(slot.Presence, 0f, 1f);
                        float slotW = appSlotW * p;
                        var r = new RectangleF(cursor, tilePadY, slotW, tileH);
                        _appSlots.Add((r, slot.App, slot.Presence, slot.IsClosing, slot.HoverScale));

                        if (!slot.IsClosing && p > 0.25f)
                            _zones.Add(new HitZone($"app_{i}", r.X, r.Y, r.Width, r.Height, AppIndex: i));

                        cursor += (appSlotW + appGap) * p;
                        sumP += p;
                    }

                    // Remove trailing inter-slot gap smoothly so removing first, middle, or last app NEVER jumps!
                    if (sumP > 0f)
                        cursor -= appGap * MathF.Min(1f, sumP);

                    _sectionBounds.Add(("apps", new RectangleF(appsLeft, tilePadY, MathF.Max(0f, cursor - appsLeft), tileH)));

                    if (nextSec is not null && nextSec != "start")
                    {
                        _hasDivider = true;
                        _dividerX = cursor + gap + 2f;
                        cursor += gap + dividerSpace;
                    }
                    else
                    {
                        cursor += nextGap;
                    }
                    break;
                }

                case "music":
                {
                    _musicRect = new RectangleF(cursor, tilePadY, MathF.Max(1f, curMusicW), tileH);
                    float skipBtnSize = 20f;
                    float playBtnSize = MathF.Min(28f, tileH - 12f);
                    float controlsCy = _musicRect.Y + (_musicRect.Height - 4f) * 0.5f;
                    _musicNextRect = new RectangleF(_musicRect.Right - skipBtnSize - 7f, controlsCy - skipBtnSize * 0.5f, skipBtnSize, skipBtnSize);
                    _musicPlayRect = new RectangleF(_musicNextRect.X - playBtnSize - 4f, controlsCy - playBtnSize * 0.5f, playBtnSize, playBtnSize);
                    _musicPrevRect = new RectangleF(_musicPlayRect.X - skipBtnSize - 4f, controlsCy - skipBtnSize * 0.5f, skipBtnSize, skipBtnSize);

                    if (_targetMusicPresence > 0.5f && _musicPresence > 0.4f)
                    {
                        // Register interactive prev, play & next buttons first so they take priority over body hit
                        _zones.Add(new HitZone("music_prev", _musicPrevRect.X, _musicPrevRect.Y, _musicPrevRect.Width, _musicPrevRect.Height));
                        _zones.Add(new HitZone("music_play", _musicPlayRect.X, _musicPlayRect.Y, _musicPlayRect.Width, _musicPlayRect.Height));
                        _zones.Add(new HitZone("music_next", _musicNextRect.X, _musicNextRect.Y, _musicNextRect.Width, _musicNextRect.Height));
                        _zones.Add(new HitZone("music", cursor, tilePadY, curMusicW, tileH));
                    }
                    _sectionBounds.Add(("music", _musicRect));
                    cursor += curMusicW + nextGap * musicEase;
                    break;
                }

                case "calendar":
                    _calendarRect = new RectangleF(cursor, tilePadY, calendarW, tileH);
                    _zones.Add(new HitZone("calendar", cursor, tilePadY, calendarW, tileH));
                    _sectionBounds.Add(("calendar", _calendarRect));
                    cursor += calendarW + nextGap;
                    break;

                case "bgapps":
                    _bgAppsRect = new RectangleF(cursor, circlePadY, circleBtnSize, circleBtnSize);
                    _zones.Add(new HitZone("bgapps", _bgAppsRect.X, _bgAppsRect.Y, _bgAppsRect.Width, _bgAppsRect.Height));
                    _sectionBounds.Add(("bgapps", _bgAppsRect));
                    cursor += circleBtnSize + nextGap;
                    break;

                case "network":
                    _networkRect = new RectangleF(cursor, circlePadY, circleBtnSize, circleBtnSize);
                    _zones.Add(new HitZone("network", _networkRect.X, _networkRect.Y, _networkRect.Width, _networkRect.Height));
                    _sectionBounds.Add(("network", _networkRect));
                    cursor += circleBtnSize + nextGap;
                    break;

                case "brightness":
                    _brightnessRect = new RectangleF(cursor, circlePadY, circleBtnSize, circleBtnSize);
                    _zones.Add(new HitZone("brightness", _brightnessRect.X, _brightnessRect.Y, _brightnessRect.Width, _brightnessRect.Height));
                    _sectionBounds.Add(("brightness", _brightnessRect));
                    cursor += circleBtnSize + nextGap;
                    break;

                case "volume":
                {
                    // Unified Orchard circular control pill: [🎛️  (☀️ ring)  (🔊 ring)] + [🔔 bell]
                    float ringSize = MathF.Min(tileH - 5f, 38f);
                    float innerGap = 5f;
                    float padPill = 5f;
                    float pillW = padPill * 2f + ringSize * 3f + innerGap * 2f;
                    float ringY = tilePadY + (tileH - ringSize) * 0.5f;

                    _controlsPillRect = new RectangleF(cursor, tilePadY, pillW, tileH);
                    _controlsBtnRect = new RectangleF(cursor + padPill, ringY, ringSize, ringSize);
                    _brightnessRect = new RectangleF(_controlsBtnRect.Right + innerGap, ringY, ringSize, ringSize);
                    _volumeRect = new RectangleF(_brightnessRect.Right + innerGap, ringY, ringSize, ringSize);

                    _zones.Add(new HitZone("controls", _controlsBtnRect.X, _controlsBtnRect.Y, _controlsBtnRect.Width, _controlsBtnRect.Height));
                    _zones.Add(new HitZone("brightness", _brightnessRect.X, _brightnessRect.Y, _brightnessRect.Width, _brightnessRect.Height));
                    _zones.Add(new HitZone("volume", _volumeRect.X, _volumeRect.Y, _volumeRect.Width, _volumeRect.Height));

                    float notifX = _controlsPillRect.Right + circleGap;
                    _notifRect = new RectangleF(notifX, circlePadY, notifBtnW, circleBtnSize);
                    _zones.Add(new HitZone("notif", _notifRect.X, _notifRect.Y, _notifRect.Width, _notifRect.Height));

                    var totalSysRect = new RectangleF(cursor, tilePadY, (_notifRect.Right - cursor), tileH);
                    _sectionBounds.Add(("volume", totalSysRect));
                    cursor = _notifRect.Right + nextGap;
                    break;
                }

                case "clock":
                    _clockRect = new RectangleF(cursor, tilePadY, clockW, tileH);
                    _zones.Add(new HitZone("clock", cursor, tilePadY, clockW, tileH));
                    _sectionBounds.Add(("clock", _clockRect));
                    cursor += clockW + nextGap;
                    break;
            }
        }

        float totalDockW = cursor + padX;
        float dockX = (_barWidthDip - totalDockW) * 0.5f;
        float dockY = ShadowPadTopDip;

        if (!isLiveFrame)
            InvalidateWidgetClusterCache();

        // Always keep _dockCapsule.RootVisual.Offset.X strictly locked to _iconOverlayVisual.Offset.X (never animate Offset.X independently)
        _dockCapsule.SetBounds(dockX, dockY, totalDockW, dockH, radius, _dpiScale, animatePosition: false, isLiveLayoutFrame: isLiveFrame);
        RedrawDock(isLiveFrame);
        RedrawMagnifiedIconsOverlay();
    }

    private void EnsureWidgetClustersBaked(float w, float h, float tileRadius, bool dark, Color4 primary, Color4 secondary, Color4 accent)
    {
        if (!_widgetsCacheDirty && _leftClusterBmp is not null && _rightClusterBmp is not null)
            return;

        DisposeWidgetClusterBitmaps();

        // Find the horizontal span of the "apps" section so we can split non-app widgets into:
        // - Left cluster (anchored to x = 0)
        // - Right cluster (anchored to x = w - rightW)
        float appsLeft = 0f;
        float appsRight = 0f;
        bool hasAppsSection = false;
        foreach (var (secId, rect) in _sectionBounds)
        {
            if (secId == "apps")
            {
                appsLeft = rect.Left;
                appsRight = rect.Right;
                hasAppsSection = true;
                break;
            }
        }

        float leftEnd = hasAppsSection ? MathF.Max(0f, appsLeft - 1f) : w;
        float rightStart = hasAppsSection
            ? (_hasDivider ? MathF.Max(appsRight, _dividerX - 3f) : appsRight + 1f)
            : w;

        float leftW = MathF.Ceiling(Math.Clamp(leftEnd, 0f, w));
        float rightW = MathF.Ceiling(Math.Clamp(w - rightStart, 0f, w));
        int hPx = Math.Max(1, (int)MathF.Ceiling(h * _dpiScale));

        if (leftW >= 2f)
        {
            int leftPx = Math.Max(1, (int)MathF.Ceiling(leftW * _dpiScale));
            _leftClusterBmp = _d2d.BakeOffscreenBitmap(leftPx, hPx, _dpiScale, bdc =>
            {
                DrawNonAppSections(bdc, h, tileRadius, dark, primary, secondary, accent, minX: -10f, maxX: leftEnd + 1f);
            });
            _leftClusterWDip = leftPx / _dpiScale;
        }

        if (rightW >= 2f)
        {
            int rightPx = Math.Max(1, (int)MathF.Ceiling(rightW * _dpiScale));
            float shiftX = w - (rightPx / _dpiScale);
            _rightClusterBmp = _d2d.BakeOffscreenBitmap(rightPx, hPx, _dpiScale, bdc =>
            {
                bdc.Transform = Matrix3x2.CreateTranslation(-shiftX, 0f) * Matrix3x2.CreateScale(_dpiScale, _dpiScale);
                if (_hasDivider && _dividerX >= shiftX - 2f)
                {
                    using var divBrush = bdc.CreateSolidColorBrush(dark
                        ? new Color4(1f, 1f, 1f, 0.12f)
                        : new Color4(0f, 0f, 0f, 0.11f));
                    bdc.DrawLine(new Vector2(_dividerX, 13f), new Vector2(_dividerX, h - 13f), divBrush, 0.9f);
                }
                DrawNonAppSections(bdc, h, tileRadius, dark, primary, secondary, accent, minX: rightStart - 2f, maxX: w + 10f);
            });
            _rightClusterWDip = rightPx / _dpiScale;
        }

        _widgetsCacheDirty = false;
    }

    private void DrawNonAppSections(
        ID2D1DeviceContext dc, float h, float tileRadius, bool dark,
        Color4 primary, Color4 secondary, Color4 accent,
        float minX, float maxX)
    {
        if (_startRect.Width > 0 && _startRect.X >= minX && _startRect.X <= maxX)
            DrawStartTile(dc, _startRect, tileRadius, dark, primary, accent);

        if (_showMusic && _musicRect.X >= minX && _musicRect.X <= maxX)
            DrawNowPlayingCard(dc, _musicRect, tileRadius, dark, primary, secondary);

        if (_showCalendar && _calendarRect.X >= minX && _calendarRect.X <= maxX)
            DrawCalendarCard(dc, _calendarRect, tileRadius, dark, primary, secondary);

        if (_bgAppsRect.Width > 0 && _bgAppsRect.X >= minX && _bgAppsRect.X <= maxX)
            DrawBgAppsCircleButton(dc, _bgAppsRect, tileRadius, dark, primary, accent);

        if (_showSystem)
        {
            if (_controlsPillRect.Width > 0 && _controlsPillRect.X >= minX && _controlsPillRect.X <= maxX)
                DrawOrchardControlsPill(dc, tileRadius, dark, primary, accent);
            if (_notifRect.Width > 0 && _notifRect.X >= minX && _notifRect.X <= maxX)
                DrawNotificationBellButton(dc, _notifRect, tileRadius, dark, primary, accent);
        }

        if (_showClock && _clockRect.X >= minX && _clockRect.X <= maxX)
            DrawDateClockCard(dc, _clockRect, tileRadius, dark, primary, secondary);
    }

    private void RedrawDock(bool isLiveFrame = false)
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        float tileRadius = _settings.IsCompactMode ? 11f : 13.5f;

        bool musicSettled = _musicPresence <= 0.004f || _musicPresence >= 0.996f;
        bool useFastBakedClusters = isLiveFrame && musicSettled && !_isDragging;
        if (useFastBakedClusters)
        {
            EnsureWidgetClustersBaked(_dockCapsule.WidthDip, _dockCapsule.HeightDip, tileRadius, dark, primary, secondary, accent);
        }

        _dockCapsule.Redraw((dc, w, h) =>
        {
            if (useFastBakedClusters && (_leftClusterBmp is not null || _rightClusterBmp is not null))
            {
                // Ultra-fast 144Hz GPU blit path (~0.04ms — zero DirectWrite text layout, zero PathGeometry!)
                if (_leftClusterBmp is not null)
                {
                    dc.DrawBitmap(_leftClusterBmp, new Vortice.RawRectF(0f, 0f, _leftClusterWDip, h), 1f, InterpolationMode.Linear, null, null);
                }

                // Dynamic app running dots & pinned/unpinned hairline divider
                for (int i = 0; i < _appSlots.Count; i++)
                {
                    var slot = _appSlots[i];
                    if (slot.Presence > 0.01f)
                        DrawMacOsRunningDot(dc, slot.Rect, slot.App, dark, primary, accent, Math.Clamp(slot.Presence, 0f, 1f));
                }

                if (_hasPinnedOpenDivider && _pinnedOpenDividerPresence > 0.01f)
                {
                    float divAlpha = Math.Clamp(_pinnedOpenDividerPresence, 0f, 1f);
                    using var pDiv = dc.CreateSolidColorBrush(dark
                        ? new Color4(1f, 1f, 1f, 0.13f * divAlpha)
                        : new Color4(0f, 0f, 0f, 0.12f * divAlpha));
                    dc.DrawLine(new Vector2(_pinnedOpenDividerX, 16f), new Vector2(_pinnedOpenDividerX, h - 16f), pDiv, 0.85f);
                }

                if (_rightClusterBmp is not null)
                {
                    float rx = w - _rightClusterWDip;
                    dc.DrawBitmap(_rightClusterBmp, new Vortice.RawRectF(rx, 0f, w, h), 1f, InterpolationMode.Linear, null, null);
                }
                return;
            }

            // Full crisp render path (used when idle, hovering widgets, animating music card, or dragging sections)
            DrawStartTile(dc, _startRect, tileRadius, dark, primary, accent);

            for (int i = 0; i < _appSlots.Count; i++)
            {
                var slot = _appSlots[i];
                if (slot.Presence > 0.01f)
                    DrawMacOsRunningDot(dc, slot.Rect, slot.App, dark, primary, accent, Math.Clamp(slot.Presence, 0f, 1f));
            }

            if (_hasPinnedOpenDivider && _pinnedOpenDividerPresence > 0.01f)
            {
                float divAlpha = Math.Clamp(_pinnedOpenDividerPresence, 0f, 1f);
                using var pDiv = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, 0.13f * divAlpha)
                    : new Color4(0f, 0f, 0f, 0.12f * divAlpha));
                dc.DrawLine(new Vector2(_pinnedOpenDividerX, 16f), new Vector2(_pinnedOpenDividerX, h - 16f), pDiv, 0.85f);
            }

            if (_hasDivider)
            {
                using var divBrush = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, 0.12f)
                    : new Color4(0f, 0f, 0f, 0.11f));
                dc.DrawLine(new Vector2(_dividerX, 13f), new Vector2(_dividerX, h - 13f), divBrush, 0.9f);
            }

            if (_showMusic)
                DrawNowPlayingCard(dc, _musicRect, tileRadius, dark, primary, secondary);

            if (_showCalendar)
                DrawCalendarCard(dc, _calendarRect, tileRadius, dark, primary, secondary);

            DrawBgAppsCircleButton(dc, _bgAppsRect, tileRadius, dark, primary, accent);

            if (_showSystem)
            {
                if (_controlsPillRect.Width > 0)
                    DrawOrchardControlsPill(dc, tileRadius, dark, primary, accent);
                if (_notifRect.Width > 0)
                    DrawNotificationBellButton(dc, _notifRect, tileRadius, dark, primary, accent);
            }

            if (_showClock)
                DrawDateClockCard(dc, _clockRect, tileRadius, dark, primary, secondary);

            if (_isDragging && _pressMode == DragMode.Section && _dragSectionId is not null)
            {
                var dragged = _sectionBounds.FirstOrDefault(s => s.SectionId == _dragSectionId);
                if (dragged.Rect.Width > 0)
                {
                    float r = tileRadius;
                    using var haloFill = dc.CreateSolidColorBrush(new Color4(0.04f, 0.52f, 1.00f, 0.16f));
                    using var haloRim = dc.CreateSolidColorBrush(new Color4(0.24f, 0.68f, 1.00f, 0.85f));
                    var rr = new RoundedRectangle(dragged.Rect, r, r);
                    dc.FillRoundedRectangle(rr, haloFill);
                    dc.DrawRoundedRectangle(rr, haloRim, 1.5f);
                }
            }
        });
    }

    private void RedrawMagnifiedIconsOverlay()
    {
        if (_disposed)
            return;

        // Size & position the icon overlay surface tightly around ONLY the apps strip (+72 DIP headroom)
        // instead of clearing & uploading a full 2560px monitor-wide texture on every 144Hz frame!
        float bandLeftDip = 0f;
        float bandWidthDip = _barWidthDip;
        if (_appSlots.Count > 0)
        {
            const float pad = 72f;
            float dockX0 = _dockCapsule.X;
            bandLeftDip = MathF.Max(0f, dockX0 + _appSlots[0].Rect.X - pad);
            float bandRightDip = MathF.Min(_barWidthDip, dockX0 + _appSlots[^1].Rect.Right + pad);
            bandWidthDip = MathF.Max(120f, bandRightDip - bandLeftDip);
        }

        _overlayLeftDip = bandLeftDip;
        int reqWpx = Math.Max(64, (int)MathF.Ceiling(bandWidthDip * _dpiScale));
        int hPx = Math.Max(1, _overlayHpx > 0 ? _overlayHpx : (int)MathF.Ceiling(_barHeightDip * _dpiScale));
        EnsureOverlaySurface(reqWpx, hPx);
        _iconOverlayVisual.Offset = new Vector3(_overlayLeftDip * _dpiScale, 0f, 0f);

        if (_iconOverlaySurface is null)
            return;

        nint dcPtr = CompositionInterop.BeginDraw(_iconOverlaySurface, out var offset);
        try
        {
            using var dc = new ID2D1DeviceContext(dcPtr);
            dc.AntialiasMode = AntialiasMode.PerPrimitive;
            dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            dc.Transform =
                Matrix3x2.CreateTranslation(-_overlayLeftDip, 0f) *
                Matrix3x2.CreateScale(_dpiScale, _dpiScale) *
                Matrix3x2.CreateTranslation(offset.X, offset.Y);

            dc.Clear(new Color4(0, 0, 0, 0));

            float baseIcon = _settings.IsCompactMode ? 22f : _theme.Layout.IconSize;
            float appSlotW = _settings.IsCompactMode ? 38f : _theme.Layout.IconSlotWidth;
            float dockX = _dockCapsule.X;
            float dockY = _dockCapsule.Y;
            float maxScale = MathF.Max(1.1f, _theme.Motion.HoverScale);

            // Draw regular icons first, then hovered/dragged icon last so magnified squircle floats cleanly on top
            int topIndex = -1;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < _appSlots.Count; i++)
                {
                    var slot = _appSlots[i];
                    if (slot.Presence <= 0.01f) continue;

                    bool isHovered = !slot.IsClosing && _hoveredZoneId == $"app_{i}";
                    bool isDraggedApp = !slot.IsClosing && _isDragging && _pressMode == DragMode.App && _dragAppIndex == i;
                    bool isPriority = isDraggedApp || isHovered;

                    if (pass == 0)
                    {
                        if (isPriority) { topIndex = i; continue; }
                    }
                    else if (i != topIndex)
                    {
                        continue;
                    }

                    var rect = slot.Rect;
                    var app = slot.App;
                    float easeP = Math.Clamp(slot.Presence, 0f, 1f);
                    float presenceScale = 0.34f + 0.66f * easeP;
                    float scale = slot.IsClosing ? 1.0f : slot.HoverScale;
                    float progress = isDraggedApp ? 0.55f : Math.Clamp((scale - 1.0f) / (maxScale - 1.0f), 0f, 1f);

                    float restTileSize = MathF.Min(baseIcon + 10f, MathF.Min(appSlotW - 2f, rect.Height - 8f));
                    float tileSize = (isDraggedApp ? restTileSize * 1.18f : restTileSize * scale) * presenceScale;
                    float liftY = (isDraggedApp ? 11f : progress * 13f) * easeP;
                    float dropY = (1f - easeP) * 6.5f;

                    float cx = isDraggedApp
                        ? Math.Clamp(_dragCursorClientXDip, dockX + _appSlots[0].Rect.X, dockX + _appSlots[^1].Rect.Right)
                        : dockX + rect.X + rect.Width * 0.5f;
                    float cy = dockY + rect.Y + rect.Height * 0.5f - 2.6f - liftY + dropY;

                    var tileRect = new RectangleF(cx - tileSize * 0.5f, cy - tileSize * 0.5f, tileSize, tileSize);

                    // 1. Soft ambient grounding shadow underneath the macOS squircle
                    using (var shadowBrush = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, (0.28f + 0.22f * progress) * easeP)))
                        dc.FillEllipse(new Ellipse(new Vector2(cx, dockY + rect.Bottom - 6.2f), tileSize * 0.37f, 3.0f), shadowBrush);

                    // 2. Single-call GPU draw of pre-baked 256x256 Retina opaque macOS squircle tile (~0.05ms -> rock-solid 144Hz!)
                    string tileCacheKey = app.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase)
                        ? "glassbar://settings"
                        : $"{app.IconHandle}|{app.ExecutablePath}|{app.Name}";

                    ID2D1Bitmap1? bakedTile = _d2d.GetOrBakeTileBitmap(tileCacheKey, 256, (bdc, size) => BakeMacOsAppTile(bdc, size, app));
                    if (bakedTile is not null)
                    {
                        float opacity = (app.IsMinimized && !isHovered ? 0.80f : 1.0f) * easeP;
                        dc.DrawBitmap(
                            bakedTile,
                            new Vortice.RawRectF(tileRect.X, tileRect.Y, tileRect.Right, tileRect.Bottom),
                            opacity,
                            InterpolationMode.HighQualityCubic,
                            null,
                            null);
                    }

                    // 3. Authentic macOS / iOS red unread notification badge (Discord, Slack, Teams, WhatsApp, etc.)
                    if (app.UnreadCount > 0 || app.HasUnreadBadge)
                    {
                        DrawNotificationBadge(dc, tileRect, app.UnreadCount, scale * presenceScale, easeP);
                    }
                }
            }
        }
        finally
        {
            CompositionInterop.EndDraw(_iconOverlaySurface);
        }
    }

    private void DrawNotificationBadge(ID2D1DeviceContext dc, RectangleF tileRect, int unreadCount, float scaleFactor, float opacity)
    {
        if (opacity <= 0.02f) return;

        float s = Math.Clamp(scaleFactor, 0.5f, 1.38f);
        float centerX = tileRect.Right - 2.0f * s;
        float centerY = tileRect.Top + 2.0f * s;

        if (unreadCount <= 0)
        {
            // Sleek solid macOS red unread dot (Slack * / !, Discord •, window flash)
            float r = 5.4f * s;
            using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.34f * opacity)))
                dc.FillEllipse(new Ellipse(new Vector2(centerX, centerY + 1.0f * s), r + 0.6f, r + 0.6f), sh);

            GradientStop[] dotStops =
            [
                new GradientStop(0f, new Color4(1.00f, 0.27f, 0.23f, opacity)),
                new GradientStop(1f, new Color4(0.88f, 0.14f, 0.14f, opacity))
            ];
            using (var sc = dc.CreateGradientStopCollection(dotStops))
            using (var grad = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(centerX, centerY - r), new Vector2(centerX, centerY + r)), sc))
            {
                dc.FillEllipse(new Ellipse(new Vector2(centerX, centerY), r, r), grad);
            }

            using var rim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.32f * opacity));
            dc.DrawEllipse(new Ellipse(new Vector2(centerX, centerY), r - 0.35f, r - 0.35f), rim, 0.75f);
            return;
        }

        string text = unreadCount > 99 ? "99+" : unreadCount.ToString();
        float badgeH = 16.5f * s;
        float badgeW = text.Length switch
        {
            1 => badgeH,
            2 => badgeH + 4.8f * s,
            _ => badgeH + 9.2f * s
        };
        float radius = badgeH * 0.5f;

        // Slightly shift wider pills inward so they stay gracefully balanced on the top-right corner
        float rx = centerX - badgeW * 0.5f - (text.Length > 1 ? 1.8f * s : 0f);
        float ry = centerY - badgeH * 0.5f;
        var badgeRect = new RectangleF(rx, ry, badgeW, badgeH);

        // Soft drop shadow
        using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.36f * opacity)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(rx, ry + 1.1f * s, badgeW, badgeH), radius, radius), sh);

        // Vibrant macOS coral-red gradient pill
        GradientStop[] stops =
        [
            new GradientStop(0f, new Color4(1.00f, 0.27f, 0.23f, opacity)),
            new GradientStop(1f, new Color4(0.86f, 0.13f, 0.13f, opacity))
        ];
        using (var sc = dc.CreateGradientStopCollection(stops))
        using (var grad = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(rx, ry), new Vector2(rx, ry + badgeH)), sc))
        {
            dc.FillRoundedRectangle(new RoundedRectangle(badgeRect, radius, radius), grad);
        }

        // Delicate specular rim
        using (var rim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.30f * opacity)))
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(rx + 0.35f, ry + 0.35f, badgeW - 0.7f, badgeH - 0.7f), radius, radius), rim, 0.75f);

        // Crisp bold white count centered inside the red pill
        using var txtBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f * opacity));
        var fmt = text.Length >= 3 ? _microBold9 : _bold11;
        fmt.TextAlignment = TextAlignment.Center;
        dc.DrawText(text, fmt, new Vortice.Mathematics.Rect(rx, ry - 0.4f, badgeW, badgeH), txtBrush);
    }

    private void BakeMacOsAppTile(ID2D1DeviceContext dc, float tileSize, DockAppItem app)
    {
        float tileRadius = tileSize * 0.24f;
        var tileRect = new RectangleF(0f, 0f, tileSize, tileSize);
        var tileRr = new RoundedRectangle(tileRect, tileRadius, tileRadius);
        float cx = tileSize * 0.5f;
        float cy = tileSize * 0.5f;

        if (app.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
        {
            DrawOpaqueMacOsSquircleBase(
                dc, tileRect, tileRadius,
                new Color4(0.89f, 0.91f, 0.94f, 1f),
                new Color4(0.62f, 0.66f, 0.72f, 1f));
            DrawSettingsGearIcon(dc, cx, cy, tileSize * 0.74f, dark: false);
            DrawMacOsSquircleFinish(dc, tileRect, tileRadius, emphasized: false);
            return;
        }

        var analysis = _d2d.AnalyzeHIcon(app.IconHandle);
        var (fullBleed, topBg, botBg, isBrandTile) = ResolveMacOsAppTileStyle(app, analysis);

        DrawOpaqueMacOsSquircleBase(dc, tileRect, tileRadius, topBg, botBg);

        using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, app.IconHandle);
        if (bmp is not null)
        {
            var bsz = bmp.Size;
            var srcRect = new Vortice.RawRectF(
                analysis.CropLeft * bsz.Width,
                analysis.CropTop * bsz.Height,
                analysis.CropRight * bsz.Width,
                analysis.CropBottom * bsz.Height);

            float srcW = MathF.Max(1f, srcRect.Right - srcRect.Left);
            float srcH = MathF.Max(1f, srcRect.Bottom - srcRect.Top);

            if (fullBleed)
            {
                using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(tileRr);
                var lp = new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0f, 0f, tileSize, tileSize),
                    GeometricMask = clipGeo,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1f,
                    LayerOptions = LayerOptions1.None
                };
                dc.PushLayer(lp, null!);
                bool isDiscord = Path.GetFileNameWithoutExtension(app.ExecutablePath).Equals("Discord", StringComparison.OrdinalIgnoreCase) ||
                                 app.Name.Contains("Discord", StringComparison.OrdinalIgnoreCase);
                // Discord's Windows .ico is a Blurple circle; overzoom 1.25x so its circular contour lies
                // completely outside the macOS squircle clip (zero visible ring seam, pure Blurple + crisp Clyde!)
                float over = tileSize * (isDiscord && !analysis.IsAlreadySquareTile ? 0.135f : 0.03f);
                dc.DrawBitmap(
                    bmp,
                    new Vortice.RawRectF(-over, -over, tileSize + over, tileSize + over),
                    1f,
                    InterpolationMode.HighQualityCubic,
                    srcRect,
                    null);
                dc.PopLayer();
            }
            else
            {
                float maxGlyph = tileSize * (isBrandTile ? 0.78f : 0.74f);
                float fitScale = MathF.Min(maxGlyph / srcW, maxGlyph / srcH);
                float drawW = srcW * fitScale;
                float drawH = srcH * fitScale;
                float ix = cx - drawW * 0.5f;
                float iy = cy - drawH * 0.5f;

                dc.DrawBitmap(
                    bmp,
                    new Vortice.RawRectF(ix, iy, ix + drawW, iy + drawH),
                    1f,
                    InterpolationMode.HighQualityCubic,
                    srcRect,
                    null);
            }
        }

        DrawMacOsSquircleFinish(dc, tileRect, tileRadius, emphasized: false);
    }

    private static (bool FullBleed, Color4 TopBg, Color4 BotBg, bool IsBrandTile) ResolveMacOsAppTileStyle(
        DockAppItem app, IconTileAnalysis analysis)
    {
        string exeName = Path.GetFileNameWithoutExtension(app.ExecutablePath);
        string name = app.Name;

        // 1. Iconic brand-colored macOS squircles
        if (exeName.Equals("Discord", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Discord", StringComparison.OrdinalIgnoreCase))
        {
            // Discord: seamless official Discord Blurple (#5865F2) squircle with authentic balanced breathing room around Clyde
            var blurple = new Color4(0.345f, 0.396f, 0.949f, 1f);
            return (false, blurple, blurple, true);
        }

        if (exeName.Contains("steam", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Steam", StringComparison.OrdinalIgnoreCase))
        {
            return (false,
                new Color4(0.13f, 0.28f, 0.46f, 1f),
                new Color4(0.07f, 0.13f, 0.23f, 1f),
                true);
        }

        if (exeName.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Spotify", StringComparison.OrdinalIgnoreCase))
        {
            return (false,
                new Color4(0.11f, 0.12f, 0.14f, 1f),
                new Color4(0.06f, 0.07f, 0.08f, 1f),
                true);
        }

        // 2. Icons that are ALREADY a solid square/rounded-square (Photoshop, Figma, Notion, Slack, Teams, etc.)
        if (analysis.IsAlreadySquareTile)
        {
            Color4 c = analysis.HasBorderColor ? analysis.BorderColor : new Color4(0.96f, 0.97f, 0.99f, 1f);
            Color4 cDark = new(c.R * 0.88f, c.G * 0.88f, c.B * 0.88f, 1f);
            return (true, c, cDark, true);
        }

        // 3. Pure white / very bright floating glyphs (e.g. Antigravity) -> sleek solid dark obsidian macOS squircle
        if (analysis.AverageLuminance >= 0.82f)
        {
            return (false,
                new Color4(0.16f, 0.18f, 0.24f, 1f),
                new Color4(0.09f, 0.10f, 0.14f, 1f),
                true);
        }

        // 4. Classic macOS Big Sur / Sequoia solid satin-white squircle (Brave, Explorer, ChatGPT, VS Code, Chrome, etc.)
        return (false,
            new Color4(0.99f, 0.99f, 1.00f, 1f),
            new Color4(0.90f, 0.92f, 0.95f, 1f),
            false);
    }

    private static void DrawOpaqueMacOsSquircleBase(
        ID2D1DeviceContext dc, RectangleF tileRect, float tileRadius, Color4 topColor, Color4 botColor)
    {
        var rr = new RoundedRectangle(tileRect, tileRadius, tileRadius);
        GradientStop[] stops =
        [
            new GradientStop(0.00f, topColor),
            new GradientStop(1.00f, botColor)
        ];
        using var stopCol = dc.CreateGradientStopCollection(stops);
        using var fillBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(tileRect.X, tileRect.Y), new Vector2(tileRect.X, tileRect.Bottom)),
            stopCol);
        dc.FillRoundedRectangle(rr, fillBrush);
    }

    private static void DrawMacOsSquircleFinish(ID2D1DeviceContext dc, RectangleF tileRect, float tileRadius, bool emphasized)
    {
        // Delicate top highlight bevel & crisp edge definition (authentic macOS icon polish)
        GradientStop[] rimStops =
        [
            new GradientStop(0.00f, new Color4(1f, 1f, 1f, emphasized ? 0.58f : 0.40f)),
            new GradientStop(0.45f, new Color4(1f, 1f, 1f, 0.10f)),
            new GradientStop(1.00f, new Color4(0f, 0f, 0f, 0.18f))
        ];
        using var rCol = dc.CreateGradientStopCollection(rimStops);
        using var rBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(tileRect.X, tileRect.Y), new Vector2(tileRect.X, tileRect.Bottom)),
            rCol);
        var insetRect = new RectangleF(tileRect.X + 0.5f, tileRect.Y + 0.5f, tileRect.Width - 1f, tileRect.Height - 1f);
        dc.DrawRoundedRectangle(
            new RoundedRectangle(insetRect, MathF.Max(1f, tileRadius - 0.5f), MathF.Max(1f, tileRadius - 0.5f)),
            rBrush,
            0.95f);
    }

    private static void DrawSettingsGearIcon(ID2D1DeviceContext dc, float cx, float cy, float size, bool dark)
    {
        // Authentic macOS System Settings metallic-frosted cogwheel vector glyph
        float outerR = size * 0.44f;
        float ringR = size * 0.29f;
        float holeR = size * 0.14f;
        float toothW = MathF.Max(2.4f, size * 0.125f);

        var metalLight = dark ? new Color4(0.92f, 0.94f, 0.98f, 0.96f) : new Color4(0.24f, 0.27f, 0.34f, 0.95f);
        var metalMid = dark ? new Color4(0.68f, 0.72f, 0.80f, 0.94f) : new Color4(0.42f, 0.46f, 0.54f, 0.92f);
        var innerDark = dark ? new Color4(0.14f, 0.16f, 0.22f, 0.88f) : new Color4(0.92f, 0.94f, 0.97f, 0.92f);

        GradientStop[] gearStops =
        [
            new GradientStop(0f, metalLight),
            new GradientStop(1f, metalMid)
        ];
        using var gCol = dc.CreateGradientStopCollection(gearStops);
        using var gearBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(cx, cy - outerR), new Vector2(cx, cy + outerR)), gCol);
        using var holeBrush = dc.CreateSolidColorBrush(innerDark);

        // 8 evenly spaced precision teeth
        for (int t = 0; t < 8; t++)
        {
            float a = t * MathF.PI / 4f;
            dc.DrawLine(
                new Vector2(cx + MathF.Cos(a) * (ringR * 0.78f), cy + MathF.Sin(a) * (ringR * 0.78f)),
                new Vector2(cx + MathF.Cos(a) * outerR, cy + MathF.Sin(a) * outerR),
                gearBrush,
                toothW);
        }

        // Main gear body + inner bearing ring + dark center axle
        dc.FillEllipse(new Ellipse(new Vector2(cx, cy), ringR, ringR), gearBrush);
        dc.FillEllipse(new Ellipse(new Vector2(cx, cy), holeR, holeR), holeBrush);
        dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), holeR, holeR), gearBrush, MathF.Max(1.0f, size * 0.045f));
    }

    /// <summary>
    /// Uniform, understated frosted glass-on-glass inner pill (minimal white edge, cohesive across every widget).
    /// </summary>
    private void DrawGlassTile(ID2D1DeviceContext dc, RectangleF rect, float radius, bool dark, bool hovered, bool emphasize = false)
    {
        Color4 fill = dark
            ? hovered ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(1f, 1f, 1f, 0.055f)
            : hovered ? new Color4(1f, 1f, 1f, 0.48f) : new Color4(1f, 1f, 1f, 0.28f);

        using (var bgBrush = dc.CreateSolidColorBrush(fill))
            dc.FillRoundedRectangle(new RoundedRectangle(rect, radius, radius), bgBrush);

        float topAlpha = dark ? (hovered ? 0.24f : 0.13f) : (hovered ? 0.60f : 0.40f);
        float botAlpha = dark ? (hovered ? 0.10f : 0.05f) : (hovered ? 0.24f : 0.14f);

        GradientStop[] rimStops =
        [
            new GradientStop(0.00f, new Color4(1f, 1f, 1f, topAlpha)),
            new GradientStop(0.50f, new Color4(1f, 1f, 1f, topAlpha * 0.35f)),
            new GradientStop(1.00f, new Color4(1f, 1f, 1f, botAlpha))
        ];

        using var stopCol = dc.CreateGradientStopCollection(rimStops);
        using var rimBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(rect.X, rect.Y), new Vector2(rect.Right, rect.Bottom)),
            stopCol);

        var insetRect = new RectangleF(rect.X + 0.45f, rect.Y + 0.45f, rect.Width - 0.9f, rect.Height - 0.9f);
        dc.DrawRoundedRectangle(new RoundedRectangle(insetRect, radius, radius), rimBrush, 0.78f);
    }

    public void RedrawForStartMediaChange()
    {
        if (_disposed) return;
        InvalidateWidgetClusterCache();
        LayoutAndRender(animateDock: false);
    }

    public void RedrawStartGifTick()
    {
        if (_disposed || _hiddenForFullscreen) return;
        InvalidateWidgetClusterCache();
        RedrawDock(isLiveFrame: false);
    }

    private void DrawStartTile(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        bool hovered = _hoveredZoneId == "start" && !_hoverStartResizeEdge;
        float hov = _startHoverAnim;
        LoadedMediaAsset? media = _d2d.GetOrLoadStartMedia(_settings.StartButtonImagePath);

        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        if (media is not null)
        {
            ID2D1Bitmap1 bmp = media.GetFrameBitmapAt(Stopwatch.GetTimestamp());
            float bw = MathF.Max(1f, media.Width);
            float bh = MathF.Max(1f, media.Height);

            using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(r, radius, radius));
            var clipParams = new LayerParameters1
            {
                ContentBounds = new Vortice.RawRectF(r.X, r.Y, r.Right, r.Bottom),
                GeometricMask = clipGeo,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1f,
                LayerOptions = LayerOptions1.None
            };
            dc.PushLayer(clipParams, null!);
            try
            {
                // Silky 144Hz hover zoom-in (1.00x -> 1.11x) clipped cleanly inside the rounded glass pill!
                float hoverZoom = 1f + 0.11f * hov;
                if (_settings.StartButtonImageFill)
                {
                    // Cover-crop ("Remplir"): fills the entire Start pill cleanly with smooth hover zoom
                    float scale = MathF.Max(r.Width / bw, r.Height / bh) * hoverZoom;
                    float drawW = bw * scale;
                    float drawH = bh * scale;
                    float dx = r.X + (r.Width - drawW) * 0.5f;
                    float dy = r.Y + (r.Height - drawH) * 0.5f;
                    dc.DrawBitmap(
                        bmp,
                        new Vortice.RawRectF(dx, dy, dx + drawW, dy + drawH),
                        0.93f + 0.07f * hov,
                        InterpolationMode.HighQualityCubic,
                        null,
                        null);
                }
                else
                {
                    // Aspect-fit ("Image entière"): shows the full image/GIF with smooth hover zoom
                    float pad = 3.5f;
                    float availW = MathF.Max(8f, r.Width - pad * 2f);
                    float availH = MathF.Max(8f, r.Height - pad * 2f);
                    float scale = MathF.Min(availW / bw, availH / bh) * hoverZoom;
                    float drawW = bw * scale;
                    float drawH = bh * scale;
                    float dx = r.X + (r.Width - drawW) * 0.5f;
                    float dy = r.Y + (r.Height - drawH) * 0.5f;
                    dc.DrawBitmap(
                        bmp,
                        new Vortice.RawRectF(dx, dy, dx + drawW, dy + drawH),
                        1.0f,
                        InterpolationMode.HighQualityCubic,
                        null,
                        null);
                }

                // Subtle top luminous gloss lift on hover
                if (hov > 0.01f)
                {
                    GradientStop[] liftStops =
                    [
                        new GradientStop(0.0f, new Color4(1f, 1f, 1f, 0.16f * hov)),
                        new GradientStop(0.55f, new Color4(1f, 1f, 1f, 0.02f * hov)),
                        new GradientStop(1.0f, new Color4(1f, 1f, 1f, 0f))
                    ];
                    using var lCol = dc.CreateGradientStopCollection(liftStops);
                    using var lBrush = dc.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties(new Vector2(r.X, r.Y), new Vector2(r.X, r.Bottom)), lCol);
                    dc.FillRectangle(new Vortice.RawRectF(r.X, r.Y, r.Right, r.Bottom), lBrush);
                }

                // Luxury diagonal glass sheen sweep when entering hover!
                if (_startSheenT > 0.005f && _startSheenT < 0.995f)
                {
                    float ease = 1f - MathF.Pow(1f - _startSheenT, 2.4f);
                    float sweepCenterX = (r.X - r.Width * 0.55f) + (r.Width * 2.10f) * ease;
                    float bandHalf = MathF.Max(22f, r.Width * 0.28f);
                    float fadeEnv = MathF.Sin(_startSheenT * MathF.PI);

                    GradientStop[] sheenStops =
                    [
                        new GradientStop(0.00f, new Color4(1f, 1f, 1f, 0f)),
                        new GradientStop(0.50f, new Color4(1f, 1f, 1f, 0.34f * fadeEnv)),
                        new GradientStop(1.00f, new Color4(1f, 1f, 1f, 0f))
                    ];
                    using var sCol = dc.CreateGradientStopCollection(sheenStops);
                    using var sBrush = dc.CreateLinearGradientBrush(
                        new LinearGradientBrushProperties(
                            new Vector2(sweepCenterX - bandHalf, r.Y),
                            new Vector2(sweepCenterX + bandHalf, r.Bottom)),
                        sCol);
                    dc.FillRectangle(new Vortice.RawRectF(r.X, r.Y, r.Right, r.Bottom), sBrush);
                }
            }
            finally
            {
                dc.PopLayer();
            }

            // Luminous animated specular glass rim on top of custom image/GIF
            float rimAlpha = dark ? (0.16f + 0.30f * hov) : (0.42f + 0.32f * hov);
            using var rim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, rimAlpha));
            var inset = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1.0f, r.Height - 1.0f);
            dc.DrawRoundedRectangle(new RoundedRectangle(inset, radius, radius), rim, 0.85f + 0.35f * hov);
        }
        else
        {
            // Smooth 144Hz scale + 4-pane outward bloom + accent color glide for default Windows glyph
            float glyphSize = MathF.Min(r.Width, r.Height) * (0.42f + 0.05f * hov);
            float gap = 2.6f + 0.9f * hov;
            float pane = (glyphSize - gap) * 0.5f;
            float gx = r.X + (r.Width - glyphSize) * 0.5f;
            float gy = r.Y + (r.Height - glyphSize) * 0.5f;

            Color4 topPane = LerpColor(primary, accent, hov);
            Color4 botBase = new(primary.R, primary.G, primary.B, primary.A * 0.80f);
            Color4 botPane = LerpColor(botBase, accent, hov);

            using var bTop = dc.CreateSolidColorBrush(topPane);
            using var bBot = dc.CreateSolidColorBrush(botPane);
            float pr = 2.2f + 0.5f * hov;
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx, gy, pane, pane), pr, pr), bTop);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx + pane + gap, gy, pane, pane), pr, pr), bTop);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx, gy + pane + gap, pane, pane), pr, pr), bBot);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx + pane + gap, gy + pane + gap, pane, pane), pr, pr), bBot);
        }

        // Sleek vertical resize indicator right on the right border when hovering/dragging to resize width
        if (_hoverStartResizeEdge || _pressMode == DragMode.StartResize)
        {
            float handleX = r.Right + 2.2f;
            float handleH = MathF.Min(20f, r.Height * 0.44f);
            float handleY = r.Y + (r.Height - handleH) * 0.5f;
            using var handleBrush = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, _pressMode == DragMode.StartResize ? 0.88f : 0.58f)
                : new Color4(0.10f, 0.12f, 0.16f, _pressMode == DragMode.StartResize ? 0.78f : 0.48f));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(handleX - 1.2f, handleY, 2.4f, handleH), 1.2f, 1.2f), handleBrush);
        }
    }

    private static void DrawMacOsRunningDot(ID2D1DeviceContext dc, RectangleF r, DockAppItem app, bool dark, Color4 primary, Color4 accent, float opacity = 1f)
    {
        if (!app.IsRunning || opacity <= 0.01f)
            return;

        float dotH = 3.8f;
        float dy = r.Bottom - 2.4f;
        Color4 baseColor = app.IsActive
            ? accent
            : (dark ? new Color4(1f, 1f, 1f, 0.84f) : new Color4(0.10f, 0.14f, 0.22f, 0.72f));
        Color4 dotColor = new(baseColor.R, baseColor.G, baseColor.B, baseColor.A * opacity);

        using var dotBrush = dc.CreateSolidColorBrush(dotColor);

        if (app.OpenWindows.Count > 1)
        {
            // Clean dual-dot indicator showing 2+ open windows for this app
            float w1 = app.IsActive ? 8.5f : 4.2f;
            float w2 = 4.2f;
            float gap = 3.0f;
            float totalW = w1 + gap + w2;
            float sx = r.X + (r.Width - totalW) * 0.5f;
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(sx, dy, w1, dotH), dotH * 0.5f, dotH * 0.5f), dotBrush);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(sx + w1 + gap, dy, w2, dotH), dotH * 0.5f, dotH * 0.5f), dotBrush);
            return;
        }

        float dotW = app.IsActive ? 10.5f : 4.2f;
        float dx = r.X + (r.Width - dotW) * 0.5f;
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(dx, dy, dotW, dotH), dotH * 0.5f, dotH * 0.5f), dotBrush);
    }

    /// <summary>
    /// Full-bleed album-artwork backdrop Now Playing capsule matching the user's inspiration:
    /// Full-card album cover background with soft edge scrim, crisp left title &amp; artist,
    /// right 3-button transport cluster (⏮ [🔵 ⏸/▶] ⏭), and full-width bottom progress bar.
    /// </summary>
    private void DrawNowPlayingCard(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 secondary)
    {
        if (r.Width < 10f || _musicPresence <= 0.01f)
            return;

        MediaSnapshot shown = _media.HasSession ? _media : _lastVisibleMedia;
        bool isFading = _musicPresence < 0.995f;
        float cardOpacity = Math.Clamp(_musicPresence, 0f, 1f);
        float effRadius = MathF.Min(radius, MathF.Min(r.Width, r.Height) * 0.5f);

        using var cardClip = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(r, effRadius, effRadius));
        var cardLayer = new LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(r.X, r.Y, r.Right, r.Bottom),
            GeometricMask = cardClip,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = cardOpacity,
            LayerOptions = LayerOptions1.None
        };
        dc.PushLayer(cardLayer, null!);

        try
        {
            bool hovered = !isFading && _hoveredZoneId is "music" or "music_prev" or "music_play" or "music_next";

            // 1. Full-bleed GPU-cached album artwork filling the entire rounded music capsule
            ID2D1Bitmap1? cover = shown.HasSession && shown.ThumbnailBytes is { Length: > 0 }
                ? _d2d.GetOrBakeTileBitmap($"media_fullbg_{shown.ThumbnailVersion}", 256, (bdc, sz) =>
                {
                    using ID2D1Bitmap? raw = _d2d.CreateBitmapFromBytes(bdc, shown.ThumbnailBytes);
                    if (raw is null) return;
                    var rsz = raw.Size;
                    float bw = MathF.Max(1f, rsz.Width);
                    float bh = MathF.Max(1f, rsz.Height);
                    // Preserve full image for aspect-correct cover crop when drawing into wide music pill
                    bdc.DrawBitmap(raw, new Vortice.RawRectF(0f, 0f, sz, sz), 1f, InterpolationMode.HighQualityCubic,
                        new Vortice.RawRectF(0f, 0f, bw, bh), null);
                })
                : null;

            if (cover is not null)
            {
                // Cover-crop cleanly across the full card width so artwork shines brightly in the center
                float drawW = r.Width;
                float drawH = MathF.Max(r.Height, r.Width * 0.85f);
                float dy = r.Y + (r.Height - drawH) * 0.5f;
                dc.DrawBitmap(
                    cover,
                    new Vortice.RawRectF(r.X, dy, r.X + drawW, dy + drawH),
                    hovered ? 1.0f : 0.95f,
                    InterpolationMode.HighQualityCubic,
                    null,
                    null);
            }
            else
            {
                // Rich atmospheric deep blue/cyan gradient fallback matching the screenshot aesthetic
                GradientStop[] fallbackStops =
                [
                    new GradientStop(0.00f, new Color4(0.05f, 0.08f, 0.22f, 0.96f)),
                    new GradientStop(0.48f, new Color4(0.09f, 0.34f, 0.54f, 0.94f)),
                    new GradientStop(1.00f, new Color4(0.05f, 0.09f, 0.24f, 0.96f))
                ];
                using var fbSc = dc.CreateGradientStopCollection(fallbackStops);
                using var fbGrad = dc.CreateLinearGradientBrush(
                    new LinearGradientBrushProperties(new Vector2(r.X, r.Y), new Vector2(r.Right, r.Bottom)), fbSc);
                dc.FillRectangle(new Vortice.RawRectF(r.X, r.Y, r.Right, r.Bottom), fbGrad);
            }

            // Smooth horizontal edge scrim: dark behind left text & right transport controls, open window in center so album art glows!
            GradientStop[] scrimStops =
            [
                new GradientStop(0.00f, new Color4(0.03f, 0.05f, 0.12f, hovered ? 0.68f : 0.76f)),
                new GradientStop(0.36f, new Color4(0.03f, 0.06f, 0.14f, hovered ? 0.40f : 0.48f)),
                new GradientStop(0.58f, new Color4(0.03f, 0.05f, 0.12f, hovered ? 0.22f : 0.30f)),
                new GradientStop(0.80f, new Color4(0.03f, 0.05f, 0.12f, hovered ? 0.52f : 0.60f)),
                new GradientStop(1.00f, new Color4(0.03f, 0.05f, 0.12f, hovered ? 0.72f : 0.80f))
            ];
            using (var sc = dc.CreateGradientStopCollection(scrimStops))
            using (var scrimBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(r.X, r.Y), new Vector2(r.Right, r.Y)), sc))
            {
                dc.FillRectangle(new Vortice.RawRectF(r.X, r.Y, r.Right, r.Bottom), scrimBrush);
            }

            // Subtle bottom grounding shadow for the white progress bar
            GradientStop[] botStops =
            [
                new GradientStop(0.00f, new Color4(0f, 0f, 0f, 0f)),
                new GradientStop(1.00f, new Color4(0f, 0f, 0f, 0.42f))
            ];
            using (var bsc = dc.CreateGradientStopCollection(botStops))
            using (var bGrad = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(r.X, r.Bottom - 16f), new Vector2(r.X, r.Bottom)), bsc))
            {
                dc.FillRectangle(new Vortice.RawRectF(r.X, r.Bottom - 16f, r.Right, r.Bottom), bGrad);
            }

            // 2. Right 3-Button Transport Layout (⏮  [🔵 ⏸/▶]  ⏭)
            float fullMusicW = _settings.IsCompactMode ? 220f : 254f;
            float skipBtnSize = 20f;
            float playBtnSize = MathF.Min(28f, r.Height - 12f);
            float controlsCy = r.Y + (r.Height - 4f) * 0.5f;

            float virtualNextX = r.X + fullMusicW - skipBtnSize - 7f;
            float virtualPlayX = virtualNextX - playBtnSize - 4f;
            float virtualPrevX = virtualPlayX - skipBtnSize - 4f;

            var prevRect = isFading
                ? new RectangleF(virtualPrevX, controlsCy - skipBtnSize * 0.5f, skipBtnSize, skipBtnSize)
                : _musicPrevRect;
            var playRect = isFading
                ? new RectangleF(virtualPlayX, controlsCy - playBtnSize * 0.5f, playBtnSize, playBtnSize)
                : _musicPlayRect;
            var nextRect = isFading
                ? new RectangleF(virtualNextX, controlsCy - skipBtnSize * 0.5f, skipBtnSize, skipBtnSize)
                : _musicNextRect;

            // 3. Left Crisp White Title & Muted White Artist (pixel-exact DirectWrite ellipsis + strict clip)
            float textX = r.X + 12f;
            float textW = MathF.Max(46f, prevRect.X - textX - 6f);

            string title = shown.HasSession ? shown.Title : "Musique";
            string artist = shown.HasSession
                ? (string.IsNullOrWhiteSpace(shown.Artist) ? "Lecture en cours" : shown.Artist)
                : "Aucune lecture";

            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
            using var subWhiteBrush = dc.CreateSolidColorBrush(new Color4(0.92f, 0.94f, 0.98f, 0.78f));
            using var shadowTxtBrush = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.45f));

            float stackTop = r.Y + (r.Height - 36f) * 0.5f - 1.5f;
            float titleY = stackTop;
            float artistY = stackTop + 18.0f;

            _bold13.TextAlignment = TextAlignment.Leading;
            dc.DrawText(title, _bold13, new Vortice.Mathematics.Rect(textX, titleY + 0.8f, textW, 18.5f), shadowTxtBrush, DrawTextOptions.Clip);
            dc.DrawText(title, _bold13, new Vortice.Mathematics.Rect(textX, titleY, textW, 18.5f), whiteBrush, DrawTextOptions.Clip);

            _regular10.TextAlignment = TextAlignment.Leading;
            dc.DrawText(artist, _regular10, new Vortice.Mathematics.Rect(textX, artistY, textW, 15.5f), subWhiteBrush, DrawTextOptions.Clip);

            // 4. Previous Track Button (⏮ solid crisp white)
            bool prevHov = !isFading && _hoveredZoneId == "music_prev";
            float prx = prevRect.X + prevRect.Width * 0.5f;
            float pry = prevRect.Y + prevRect.Height * 0.5f;
            if (prevHov)
            {
                using var phb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.16f));
                dc.FillEllipse(new Ellipse(new Vector2(prx, pry), 9.5f, 9.5f), phb);
            }
            using (var prevCol = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, prevHov ? 1.0f : 0.88f)))
            {
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(prx - 4.6f, pry - 4.2f, 1.7f, 8.4f), 0.7f, 0.7f), prevCol);
                using var prevTri = _d2d.D2DFactory.CreatePathGeometry();
                using (var sink = prevTri.Open())
                {
                    sink.BeginFigure(new Vector2(prx + 4.4f, pry - 4.2f), FigureBegin.Filled);
                    sink.AddLine(new Vector2(prx - 2.4f, pry));
                    sink.AddLine(new Vector2(prx + 4.4f, pry + 4.2f));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                dc.FillGeometry(prevTri, prevCol);
            }

            // 5. Vibrant macOS Blue Circular Play/Pause Button (matching screenshot!)
            bool playHov = !isFading && _hoveredZoneId == "music_play";
            float pcx = playRect.X + playRect.Width * 0.5f;
            float pcy = playRect.Y + playRect.Height * 0.5f;
            float pr = playRect.Width * 0.5f;

            using (var playShadow = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.32f)))
                dc.FillEllipse(new Ellipse(new Vector2(pcx, pcy + 1.0f), pr, pr), playShadow);

            Color4 acc = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
            Color4 blueFill = playHov
                ? new Color4(MathF.Min(1f, acc.R + 0.10f), MathF.Min(1f, acc.G + 0.08f), MathF.Min(1f, acc.B + 0.08f), 1.0f)
                : acc;
            using (var pb = dc.CreateSolidColorBrush(blueFill))
                dc.FillEllipse(new Ellipse(new Vector2(pcx, pcy), pr, pr), pb);

            if (shown.HasSession && shown.IsPlaying)
            {
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(pcx - 3.6f, pcy - 4.5f, 2.5f, 9.0f), 1.0f, 1.0f), whiteBrush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(pcx + 1.1f, pcy - 4.5f, 2.5f, 9.0f), 1.0f, 1.0f), whiteBrush);
            }
            else
            {
                using var tri = _d2d.D2DFactory.CreatePathGeometry();
                using (var sink = tri.Open())
                {
                    sink.BeginFigure(new Vector2(pcx - 2.5f, pcy - 4.6f), FigureBegin.Filled);
                    sink.AddLine(new Vector2(pcx + 4.6f, pcy));
                    sink.AddLine(new Vector2(pcx - 2.5f, pcy + 4.6f));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                dc.FillGeometry(tri, whiteBrush);
            }

            // 6. Next Track Button (⏭ solid crisp white)
            bool nextHov = !isFading && _hoveredZoneId == "music_next";
            float ncx = nextRect.X + nextRect.Width * 0.5f;
            float ncy = nextRect.Y + nextRect.Height * 0.5f;
            if (nextHov)
            {
                using var nhb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.16f));
                dc.FillEllipse(new Ellipse(new Vector2(ncx, ncy), 9.5f, 9.5f), nhb);
            }
            using (var nextCol = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, nextHov ? 1.0f : 0.88f)))
            {
                using var nextTri = _d2d.D2DFactory.CreatePathGeometry();
                using (var sink = nextTri.Open())
                {
                    sink.BeginFigure(new Vector2(ncx - 4.4f, ncy - 4.2f), FigureBegin.Filled);
                    sink.AddLine(new Vector2(ncx + 2.4f, ncy));
                    sink.AddLine(new Vector2(ncx - 4.4f, ncy + 4.2f));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                dc.FillGeometry(nextTri, nextCol);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(ncx + 2.9f, ncy - 4.2f, 1.7f, 8.4f), 0.7f, 0.7f), nextCol);
            }

            // 7. Full-Width Bottom Progress Bar (matching screenshot!)
            float barX = r.X + 10f;
            float barW = MathF.Max(20f, r.Width - 20f);
            float barH = 2.6f;
            float barY = r.Bottom - 5.2f;
            using (var trackBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.24f)))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(barX, barY, barW, barH), barH * 0.5f, barH * 0.5f), trackBrush);

            float progress = shown.HasSession ? shown.GetCurrentProgress() : 0f;
            if (progress > 0.006f)
            {
                float fillW = MathF.Max(barH, barW * progress);
                using var fillBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f));
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(barX, barY, fillW, barH), barH * 0.5f, barH * 0.5f), fillBrush);
            }
        }
        finally
        {
            dc.PopLayer();
        }

        // Delicate specular glass rim around the capsule
        using var outerRim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, dark ? 0.22f : 0.42f));
        var rimInset = new RectangleF(r.X + 0.45f, r.Y + 0.45f, r.Width - 0.9f, r.Height - 0.9f);
        dc.DrawRoundedRectangle(new RoundedRectangle(rimInset, effRadius, effRadius), outerRim, 0.8f);
    }

    private void DrawCalendarCard(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 secondary)
    {
        DateTime now = DateTime.Now;
        var ev = _calendar.CurrentEvent ?? _calendar.NextEvent;
        bool isLive = ev is not null && ev.IsHappeningNow(now);

        bool hovered = _hoveredZoneId == "calendar";
        DrawGlassTile(dc, r, radius, dark, hovered, emphasize: true);

        // Left compact rounded date badge (red uppercase weekday + bold day number, matching reference!)
        float thumbSize = r.Height - 10f;
        var leftTile = new RectangleF(r.X + 5f, r.Y + 5f, thumbSize, thumbSize);

        using (var calBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.065f) : new Color4(0f, 0f, 0f, 0.055f)))
        using (var calRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.08f)))
        {
            var crr = new RoundedRectangle(leftTile, 8.5f, 8.5f);
            dc.FillRoundedRectangle(crr, calBg);
            dc.DrawRoundedRectangle(crr, calRim, 0.75f);
        }

        var fr = CultureInfo.GetCultureInfo("fr-FR");
        DateTime tileDate = ev?.StartLocal ?? now;
        string shortDay = tileDate.ToString("ddd", fr).TrimEnd('.').ToUpperInvariant();
        if (shortDay.Length > 3) shortDay = shortDay[..3];
        string dayNum = tileDate.ToString("dd", fr);

        Color4 coralRed = new(1.00f, 0.34f, 0.31f, 1.0f);
        using var redBrush = dc.CreateSolidColorBrush(coralRed);
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        float tileMidY = leftTile.Y + leftTile.Height * 0.5f;
        _microBold9.TextAlignment = TextAlignment.Center;
        dc.DrawText(shortDay, _microBold9, new Vortice.Mathematics.Rect(leftTile.X, tileMidY - 16.0f, leftTile.Width, 13.5f), redBrush);

        _bold15.TextAlignment = TextAlignment.Center;
        dc.DrawText(dayNum, _bold15, new Vortice.Mathematics.Rect(leftTile.X, tileMidY - 3.0f, leftTile.Width, 20.5f), pBrush);

        // Right clean 2-line stack: Title on top, Time · Coral countdown below (pixel-exact DirectWrite ellipsis + strict clip)
        float textX = leftTile.Right + 9f;
        float textW = MathF.Max(40f, r.Right - textX - 11f);

        string title;
        string leftMeta;
        string? accentMeta = null;
        bool highlightAccent = false;

        if (ev is not null)
        {
            title = ev.Title;
            if (ev.IsAllDay)
            {
                leftMeta = ev.StartLocal.Date == now.Date
                    ? "Toute la journée"
                    : ev.StartLocal.ToString("ddd d MMM", fr);
            }
            else
            {
                leftMeta = ev.StartLocal.Date == now.Date
                    ? ev.StartLocal.ToString("HH:mm", fr)
                    : (ev.StartLocal.Date == now.Date.AddDays(1)
                        ? $"Demain {ev.StartLocal:HH:mm}"
                        : ev.StartLocal.ToString("ddd HH:mm", fr));

                if (isLive)
                {
                    double remMins = Math.Max(1, Math.Ceiling((ev.EndLocal - now).TotalMinutes));
                    accentMeta = remMins < 60 ? $"En cours · {remMins:0} min" : "En cours";
                    highlightAccent = true;
                }
                else if (ev.StartLocal > now)
                {
                    double minsUntil = (ev.StartLocal - now).TotalMinutes;
                    if (minsUntil < 60)
                    {
                        accentMeta = $"Dans {Math.Max(1, (int)Math.Ceiling(minsUntil))} min";
                        highlightAccent = true;
                    }
                    else if (minsUntil < 180)
                    {
                        int h = (int)(minsUntil / 60);
                        int m = (int)(minsUntil % 60);
                        accentMeta = m > 0 ? $"Dans {h}h{m:00}" : $"Dans {h} h";
                        highlightAccent = true;
                    }
                    else if (ev.StartLocal.Date == now.Date)
                    {
                        accentMeta = $"Dans {(int)Math.Round(minsUntil / 60.0)} h";
                        highlightAccent = false;
                    }
                }
            }
        }
        else if (_calendar.HasConfiguredCalendars)
        {
            title = "Agenda libre";
            leftMeta = "Aucun événement";
        }
        else
        {
            title = "Calendrier";
            leftMeta = "Cliquer pour lier";
        }

        float stackTop = r.Y + (r.Height - 35f) * 0.5f;
        float line1Y = stackTop;
        float line2Y = stackTop + 18.5f;

        dc.PushAxisAlignedClip(new Vortice.RawRectF(textX, r.Y + 2f, textX + textW, r.Bottom - 2f), AntialiasMode.PerPrimitive);
        try
        {
            _bold13.TextAlignment = TextAlignment.Leading;
            dc.DrawText(title, _bold13, new Vortice.Mathematics.Rect(textX, line1Y, textW, 18.5f), pBrush, DrawTextOptions.Clip);

            _regular10.TextAlignment = TextAlignment.Leading;
            if (!string.IsNullOrEmpty(accentMeta))
            {
                string prefix = $"{leftMeta} · ";
                using var prefixLayout = _d2d.DWriteFactory.CreateTextLayout(prefix, _regular10, textW, 16f);
                float prefixW = prefixLayout.Metrics.WidthIncludingTrailingWhitespace;
                dc.DrawTextLayout(new Vector2(textX, line2Y), prefixLayout, sBrush, DrawTextOptions.Clip);

                float remW = textW - prefixW;
                if (remW > 18f)
                {
                    dc.DrawText(
                        accentMeta,
                        _regular10,
                        new Vortice.Mathematics.Rect(textX + prefixW, line2Y, remW, 16f),
                        highlightAccent ? redBrush : sBrush,
                        DrawTextOptions.Clip);
                }
            }
            else
            {
                dc.DrawText(leftMeta, _regular10, new Vortice.Mathematics.Rect(textX, line2Y, textW, 16f), sBrush, DrawTextOptions.Clip);
            }
        }
        finally
        {
            dc.PopAxisAlignedClip();
        }
    }

    private static void DrawCircularQuickToggle(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, bool hovered, bool activeBlue = false, bool alertRed = false)
    {
        Color4 fill;
        Color4 rim;
        if (alertRed)
        {
            fill = new Color4(0.96f, 0.30f, 0.30f, hovered ? 0.24f : 0.16f);
            rim = new Color4(1.00f, 0.38f, 0.36f, hovered ? 0.65f : 0.45f);
        }
        else if (activeBlue)
        {
            fill = new Color4(0.04f, 0.46f, 0.96f, hovered ? 0.30f : 0.20f);
            rim = new Color4(0.14f, 0.62f, 1.00f, hovered ? 0.78f : 0.56f);
        }
        else
        {
            fill = dark
                ? new Color4(1f, 1f, 1f, hovered ? 0.14f : 0.065f)
                : new Color4(1f, 1f, 1f, hovered ? 0.52f : 0.30f);
            rim = dark
                ? new Color4(1f, 1f, 1f, hovered ? 0.26f : 0.13f)
                : new Color4(1f, 1f, 1f, hovered ? 0.64f : 0.40f);
        }

        var insetRect = new RectangleF(r.X + 0.45f, r.Y + 0.45f, r.Width - 0.9f, r.Height - 0.9f);
        using var bgBrush = dc.CreateSolidColorBrush(fill);
        using var rimBrush = dc.CreateSolidColorBrush(rim);
        dc.FillRoundedRectangle(new RoundedRectangle(r, radius, radius), bgBrush);
        dc.DrawRoundedRectangle(new RoundedRectangle(insetRect, radius, radius), rimBrush, 0.85f);
    }

    private void DrawBgAppsCircleButton(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        float hov = Math.Clamp(MathF.Max(_bgAppsHoverAnim, _bgAppsOpen ? 0.65f : 0f), 0f, 1f);
        float circleRad = MathF.Min(r.Width, r.Height) * 0.5f;
        DrawTrueCircleGlassButton(dc, r, dark, hov, activeAccent: _bgAppsOpen, accent: accent);

        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        Color4 col = _bgAppsOpen || hov > 0.35f
            ? LerpColor(primary, accent, _bgAppsOpen ? 1f : hov)
            : primary;

        using var brush = dc.CreateSolidColorBrush(col);
        // Smooth 144Hz 180-degree rotation from '^' (closed) to 'v' (open) + subtle lift on hover
        float angleRad = _bgAppsFlipAnim * MathF.PI;
        float scale = 1f + 0.08f * hov;
        var prev = dc.Transform;
        dc.Transform = Matrix3x2.CreateScale(scale, scale) *
                       Matrix3x2.CreateRotation(angleRad) *
                       Matrix3x2.CreateTranslation(cx, cy - 0.5f * hov) *
                       prev;
        dc.DrawLine(new Vector2(-4.4f, 1.9f), new Vector2(0f, -2.5f), brush, 1.65f);
        dc.DrawLine(new Vector2(0f, -2.5f), new Vector2(4.4f, 1.9f), brush, 1.65f);
        dc.Transform = prev;
        _ = (radius, circleRad);
    }

    private static void DrawTrueCircleGlassButton(ID2D1DeviceContext dc, RectangleF r, bool dark, float hoverT, bool activeAccent = false, Color4 accent = default)
    {
        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        float rad = MathF.Min(r.Width, r.Height) * 0.5f - 0.5f;

        Color4 acc = accent.A > 0.01f ? accent : new Color4(0.23f, 0.56f, 1.00f, 1f);
        Color4 fill = activeAccent
            ? new Color4(acc.R, acc.G, acc.B, 0.22f + 0.08f * hoverT)
            : (dark
                ? new Color4(1f, 1f, 1f, 0.065f + 0.095f * hoverT)
                : new Color4(1f, 1f, 1f, 0.32f + 0.24f * hoverT));
        Color4 rim = activeAccent
            ? new Color4(MathF.Min(1f, acc.R + 0.16f), MathF.Min(1f, acc.G + 0.16f), MathF.Min(1f, acc.B + 0.16f), 0.55f + 0.25f * hoverT)
            : (dark
                ? new Color4(1f, 1f, 1f, 0.16f + 0.18f * hoverT)
                : new Color4(1f, 1f, 1f, 0.48f + 0.26f * hoverT));

        using var fb = dc.CreateSolidColorBrush(fill);
        using var rb = dc.CreateSolidColorBrush(rim);
        dc.FillEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), fb);
        dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), rb, 0.95f);
    }

    private static Color4 LerpColor(Color4 a, Color4 b, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        return new Color4(a.R + (b.R - a.R) * k, a.G + (b.G - a.G) * k, a.B + (b.B - a.B) * k, a.A + (b.A - a.A) * k);
    }

    private void DrawNetworkCircleButton(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        bool hovered = _hoveredZoneId == "network";
        bool connected = _network.IsConnected;
        // Neutral frosted glass tile matching Start / Agenda / Clock — soft red only when offline
        DrawCircularQuickToggle(dc, r, radius, dark, hovered, activeBlue: false, alertRed: !connected);

        float ncx = r.X + r.Width * 0.5f;
        float ncy = r.Y + r.Height * 0.5f;
        Color4 iconCol = !connected
            ? new Color4(1.00f, 0.42f, 0.40f, 1f)
            : (hovered ? accent : primary);

        using var netBrush = dc.CreateSolidColorBrush(iconCol);
        if (_network.Kind == NetworkKind.Ethernet)
        {
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(ncx - 6f, ncy - 5.5f, 12f, 8.5f), 1.8f, 1.8f), netBrush, 1.4f);
            dc.DrawLine(new Vector2(ncx, ncy + 3f), new Vector2(ncx, ncy + 6f), netBrush, 1.4f);
            dc.DrawLine(new Vector2(ncx - 4f, ncy + 6f), new Vector2(ncx + 4f, ncy + 6f), netBrush, 1.4f);
        }
        else if (_network.Kind == NetworkKind.Wifi)
        {
            dc.FillEllipse(new Ellipse(new Vector2(ncx, ncy + 4.5f), 1.5f, 1.5f), netBrush);
            DrawWifiArc(dc, ncx, ncy + 4.5f, 4.4f, netBrush);
            DrawWifiArc(dc, ncx, ncy + 4.5f, 7.9f, netBrush);
        }
        else
        {
            dc.DrawEllipse(new Ellipse(new Vector2(ncx, ncy), 5.6f, 5.6f), netBrush, 1.4f);
            dc.DrawLine(new Vector2(ncx - 4.8f, ncy - 4.8f), new Vector2(ncx + 4.8f, ncy + 4.8f), netBrush, 1.4f);
        }
    }

    /// <summary>
    /// Orchard-inspired unified Control Pill: [🎛️ Controls] [☀️ Brightness Circular Arc Ring] [🔊 Volume Circular Arc Ring]
    /// </summary>
    private void DrawOrchardControlsPill(ID2D1DeviceContext dc, float tileRadius, bool dark, Color4 primary, Color4 accent)
    {
        float pillRadius = _controlsPillRect.Height * 0.5f;
        bool pillHovered = _hoveredZoneId is "controls" or "brightness" or "volume";
        DrawGlassTile(dc, _controlsPillRect, pillRadius, dark, hovered: pillHovered, emphasize: true);

        // 1. Control Center toggles icon (🎛️)
        {
            var r = _controlsBtnRect;
            float hov = _controlsHoverAnim;
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            float rad = r.Width * 0.5f;
            if (hov > 0.01f)
            {
                using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f * hov) : new Color4(0f, 0f, 0f, 0.09f * hov));
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), hb);
            }
            using var b = dc.CreateSolidColorBrush(LerpColor(primary, accent, hov));
            // Two minimalist macOS Control Center pill toggles stacked
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy - 5.2f, 12.4f, 4.4f), 2.2f, 2.2f), b, 1.25f);
            dc.FillEllipse(new Ellipse(new Vector2(cx + 3.4f - 1.4f * hov, cy - 3.0f), 1.7f, 1.7f), b);
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy + 0.8f, 12.4f, 4.4f), 2.2f, 2.2f), b, 1.25f);
            dc.FillEllipse(new Ellipse(new Vector2(cx - 3.4f + 1.4f * hov, cy + 3.0f), 1.7f, 1.7f), b);
        }

        // 2. Circular Brightness Progress Ring (☀️)
        {
            var r = _brightnessRect;
            float hov = _brightHoverAnim;
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            float rad = r.Width * 0.5f - 1.5f;
            DrawCircularProgressRing(dc, cx, cy, rad, _displayBrightAnim / 100f, dark, hov > 0.35f,
                arcColor: dark ? new Color4(0.97f, 0.98f, 1.0f, 0.94f) : new Color4(0.12f, 0.14f, 0.20f, 0.88f));

            using var sunBrush = dc.CreateSolidColorBrush(LerpColor(primary, accent, hov));
            float rot = hov * 0.35f;
            dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.8f, 2.8f), sunBrush, 1.35f);
            for (int a = 0; a < 8; a++)
            {
                float ang = a * MathF.PI / 4f + rot;
                dc.DrawLine(
                    new Vector2(cx + MathF.Cos(ang) * 4.5f, cy + MathF.Sin(ang) * 4.5f),
                    new Vector2(cx + MathF.Cos(ang) * 6.0f, cy + MathF.Sin(ang) * 6.0f),
                    sunBrush, 1.25f);
            }
        }

        // 3. Circular Volume Progress Ring (🔊)
        {
            var r = _volumeRect;
            float hov = _volHoverAnim;
            bool muted = _audio.IsMuted || _audio.VolumePercent == 0;
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            float rad = r.Width * 0.5f - 1.5f;
            Color4 arcCol = muted
                ? new Color4(1.00f, 0.38f, 0.36f, 0.90f)
                : (dark ? new Color4(0.97f, 0.98f, 1.0f, 0.96f) : new Color4(0.12f, 0.14f, 0.20f, 0.88f));
            DrawCircularProgressRing(dc, cx, cy, rad, muted ? 0f : (_displayVolAnim / 100f), dark, hov > 0.35f, arcColor: arcCol, alertRed: muted);

            Color4 volCol = muted ? new Color4(1.00f, 0.42f, 0.40f, 1f) : LerpColor(primary, accent, hov);
            using var vb = dc.CreateSolidColorBrush(volCol);
            float sx = cx - 1.2f;
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(sx - 4.4f, cy - 2.0f, 2.6f, 4.0f), 0.7f, 0.7f), vb);
            dc.DrawLine(new Vector2(sx - 1.8f, cy - 2.0f), new Vector2(sx + 1.4f, cy - 4.5f), vb, 1.35f);
            dc.DrawLine(new Vector2(sx + 1.4f, cy - 4.5f), new Vector2(sx + 1.4f, cy + 4.5f), vb, 1.35f);
            dc.DrawLine(new Vector2(sx - 1.8f, cy + 2.0f), new Vector2(sx + 1.4f, cy + 4.5f), vb, 1.35f);
            if (muted)
            {
                dc.DrawLine(new Vector2(sx + 3.2f, cy - 2.4f), new Vector2(sx + 6.4f, cy + 2.4f), vb, 1.35f);
                dc.DrawLine(new Vector2(sx + 6.4f, cy - 2.4f), new Vector2(sx + 3.2f, cy + 2.4f), vb, 1.35f);
            }
            else
            {
                dc.DrawLine(new Vector2(sx + 3.4f, cy - 2.0f), new Vector2(sx + 4.8f, cy), vb, 1.3f);
                dc.DrawLine(new Vector2(sx + 4.8f, cy), new Vector2(sx + 3.4f, cy + 2.0f), vb, 1.3f);
            }
        }
        _ = tileRadius;
    }

    private void DrawCircularProgressRing(
        ID2D1DeviceContext dc, float cx, float cy, float radius, float fraction,
        bool dark, bool hovered, Color4 arcColor, bool alertRed = false)
    {
        Color4 innerFill = alertRed
            ? new Color4(0.95f, 0.28f, 0.28f, hovered ? 0.24f : 0.14f)
            : (dark ? new Color4(1f, 1f, 1f, hovered ? 0.13f : 0.06f) : new Color4(0f, 0f, 0f, hovered ? 0.10f : 0.05f));
        using (var fb = dc.CreateSolidColorBrush(innerFill))
            dc.FillEllipse(new Ellipse(new Vector2(cx, cy), radius, radius), fb);

        // Background track ring
        using (var tb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.18f) : new Color4(0f, 0f, 0f, 0.15f)))
            dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), radius, radius), tb, 2.2f);

        // Live clockwise progress arc starting at 12 o'clock (-90 deg)
        float f = Math.Clamp(fraction, 0f, 1f);
        if (f <= 0.01f) return;

        using var ab = dc.CreateSolidColorBrush(arcColor);
        if (f >= 0.992f)
        {
            dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), radius, radius), ab, 2.3f);
            return;
        }

        float startAngle = -MathF.PI * 0.5f;
        float sweepAngle = f * MathF.PI * 2f;
        float endAngle = startAngle + sweepAngle;
        var startPt = new Vector2(cx + MathF.Cos(startAngle) * radius, cy + MathF.Sin(startAngle) * radius);
        var endPt = new Vector2(cx + MathF.Cos(endAngle) * radius, cy + MathF.Sin(endAngle) * radius);

        using var arcGeo = _d2d.D2DFactory.CreatePathGeometry();
        using (var sink = arcGeo.Open())
        {
            sink.BeginFigure(startPt, FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = endPt,
                Size = new Vortice.Mathematics.Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = sweepAngle > MathF.PI ? ArcSize.Large : ArcSize.Small
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }
        dc.DrawGeometry(arcGeo, ab, 2.3f);
    }

    private void DrawNotificationBellButton(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        float hov = _notifHoverAnim;
        bool dnd = _settings.DoNotDisturb;
        DrawTrueCircleGlassButton(dc, r, dark, hov);

        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        Color4 iconCol = dnd ? accent : LerpColor(primary, accent, hov);
        using var b = dc.CreateSolidColorBrush(iconCol);

        // Subtle joyful micro-tilt & scale on hover
        float swing = MathF.Sin(hov * MathF.PI) * 0.16f;
        float scale = 1f + 0.07f * hov;
        var prev = dc.Transform;
        dc.Transform = Matrix3x2.CreateScale(scale, scale) *
                       Matrix3x2.CreateRotation(swing) *
                       Matrix3x2.CreateTranslation(cx, cy) *
                       prev;

        if (dnd)
        {
            // Authentic macOS Do Not Disturb crescent moon when DND is active
            dc.FillEllipse(new Ellipse(new Vector2(-0.6f, 0f), 5.8f, 5.8f), b);
            using var cut = dc.CreateSolidColorBrush(dark
                ? new Color4(0.11f, 0.12f, 0.16f, 0.96f)
                : new Color4(0.92f, 0.94f, 0.97f, 0.96f));
            dc.FillEllipse(new Ellipse(new Vector2(2.6f, -1.9f), 4.8f, 4.8f), cut);
        }
        else
        {
            // Authentic Apple SF Symbols flared notification bell with subtle hover glow fill
            using var hoverFill = hov > 0.02f
                ? dc.CreateSolidColorBrush(new Color4(iconCol.R, iconCol.G, iconCol.B, 0.22f * hov))
                : null;
            _d2d.DrawBellIcon(dc, 0f, 0f, 15.2f, b, strokeWidth: 1.5f, fillBrush: hoverFill);
        }
        dc.Transform = prev;

        // Subtle macOS unread dot on the top-right edge of the bell icon when notifications exist
        if (!dnd && _unreadNotificationCount > 0)
        {
            using var dotB = dc.CreateSolidColorBrush(accent);
            dc.FillEllipse(new Ellipse(new Vector2(cx + 6.4f, cy - 6.0f), 2.8f, 2.8f), dotB);
        }
        _ = radius;
    }

    private void DrawBrightnessCircleButton(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        bool hovered = _hoveredZoneId == "brightness";
        DrawCircularQuickToggle(dc, r, radius, dark, hovered);

        float bcx = r.X + r.Width * 0.5f;
        float bcy = r.Y + r.Height * 0.5f;
        using var sunBrush = dc.CreateSolidColorBrush(hovered ? accent : primary);
        dc.DrawEllipse(new Ellipse(new Vector2(bcx, bcy), 3.4f, 3.4f), sunBrush, 1.45f);
        for (int a = 0; a < 8; a++)
        {
            float rad = a * MathF.PI / 4f;
            dc.DrawLine(
                new Vector2(bcx + MathF.Cos(rad) * 5.4f, bcy + MathF.Sin(rad) * 5.4f),
                new Vector2(bcx + MathF.Cos(rad) * 7.2f, bcy + MathF.Sin(rad) * 7.2f),
                sunBrush, 1.4f);
        }
    }

    private void DrawVolumeCircleButton(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, Color4 primary, Color4 accent)
    {
        bool hovered = _hoveredZoneId == "volume";
        bool muted = _audio.IsMuted || _audio.VolumePercent == 0;
        DrawCircularQuickToggle(dc, r, radius, dark, hovered, alertRed: muted);

        float scx = r.X + r.Width * 0.5f - 1.5f;
        float scy = r.Y + r.Height * 0.5f;
        Color4 volCol = muted ? new Color4(1.00f, 0.42f, 0.40f, 1f) : (hovered ? accent : primary);

        using var volBrush = dc.CreateSolidColorBrush(volCol);
        using (var cone = _d2d.D2DFactory.CreatePathGeometry())
        {
            using (var sink = cone.Open())
            {
                sink.BeginFigure(new Vector2(scx - 5.5f, scy - 2.4f), FigureBegin.Hollow);
                sink.AddLine(new Vector2(scx - 2.6f, scy - 2.4f));
                sink.AddLine(new Vector2(scx + 1.0f, scy - 5.4f));
                sink.AddLine(new Vector2(scx + 1.0f, scy + 5.4f));
                sink.AddLine(new Vector2(scx - 2.6f, scy + 2.4f));
                sink.AddLine(new Vector2(scx - 5.5f, scy + 2.4f));
                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }
            dc.DrawGeometry(cone, volBrush, 1.35f);
        }

        if (muted)
        {
            dc.DrawLine(new Vector2(scx + 3.4f, scy - 2.6f), new Vector2(scx + 7.4f, scy + 2.6f), volBrush, 1.4f);
            dc.DrawLine(new Vector2(scx + 7.4f, scy - 2.6f), new Vector2(scx + 3.4f, scy + 2.6f), volBrush, 1.4f);
        }
        else
        {
            dc.DrawLine(new Vector2(scx + 3.8f, scy - 2.4f), new Vector2(scx + 3.8f, scy + 2.4f), volBrush, 1.35f);
            if (_audio.VolumePercent >= 45)
                dc.DrawLine(new Vector2(scx + 6.4f, scy - 4.2f), new Vector2(scx + 6.4f, scy + 4.2f), volBrush, 1.35f);
        }
    }

    private void DrawWifiArc(ID2D1DeviceContext dc, float cx, float cy, float radius, ID2D1Brush brush)
    {
        using var geo = _d2d.D2DFactory.CreatePathGeometry();
        using (var sink = geo.Open())
        {
            float a1 = -MathF.PI * 0.78f;
            float a2 = -MathF.PI * 0.22f;
            sink.BeginFigure(new Vector2(cx + MathF.Cos(a1) * radius, cy + MathF.Sin(a1) * radius), FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = new Vector2(cx + MathF.Cos(a2) * radius, cy + MathF.Sin(a2) * radius),
                Size = new Vortice.Mathematics.Size(radius, radius),
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = ArcSize.Small
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }
        dc.DrawGeometry(geo, brush, 1.4f);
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

        using var redBrush = dc.CreateSolidColorBrush(new Color4(1.00f, 0.35f, 0.32f, 1f));
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);

        bool narrowClock = r.Width < 120f;
        if (narrowClock)
        {
            _bold15.TextAlignment = TextAlignment.Center;
            dc.DrawText(timeStr, _bold15, new Vortice.Mathematics.Rect(r.X, r.Y + 4f, r.Width, r.Height * 0.50f), primaryBrush);
            string sub = _weather.HasData ? $"{dateStr} · {_weather.TemperatureC}°" : dateStr;
            _regular10.TextAlignment = TextAlignment.Center;
            dc.DrawText(sub, _regular10, new Vortice.Mathematics.Rect(r.X, r.Y + r.Height * 0.52f, r.Width, r.Height * 0.42f), secondaryBrush);
            return;
        }

        // Left half: Day (coral-red uppercase) + Date (bold white), cleanly vertically centered!
        float midY = r.Y + r.Height * 0.5f;
        float leftX = r.X + 12f;
        float leftW = r.Width * 0.52f;

        _microBold9.TextAlignment = TextAlignment.Leading;
        dc.DrawText(dayName, _microBold9, new Vortice.Mathematics.Rect(leftX, midY - 17.0f, leftW, 14.5f), redBrush);

        _bold13.TextAlignment = TextAlignment.Leading;
        dc.DrawText(dateStr, _bold13, new Vortice.Mathematics.Rect(leftX, midY - 2.0f, leftW, 20.5f), primaryBrush);

        // Right half: Bold time at top + crisp live weather icon & temperature underneath (no divider line!)
        float rightEdge = r.Right - 12f;
        float rightW = r.Width * 0.44f;
        float rightX = rightEdge - rightW;

        if (_weather.HasData)
        {
            _bold15.TextAlignment = TextAlignment.Trailing;
            dc.DrawText(timeStr, _bold15, new Vortice.Mathematics.Rect(rightX, midY - 19.5f, rightW, 21f), primaryBrush);

            string tempStr = $"{_weather.TemperatureC}°";
            float tempW = tempStr.Length >= 3 ? 28f : 22f;
            float tempY = midY + 1.5f;
            float iconCenterY = tempY + 8.5f;
            float iconCenterX = rightEdge - tempW - 9.5f;

            DrawWeatherGlyph(dc, iconCenterX, iconCenterY, _weather.Condition, dark);

            _bold11.TextAlignment = TextAlignment.Trailing;
            dc.DrawText(tempStr, _bold11, new Vortice.Mathematics.Rect(rightEdge - tempW - 2f, tempY, tempW + 2f, 17f), secondaryBrush);
        }
        else
        {
            _bold16.TextAlignment = TextAlignment.Trailing;
            dc.DrawText(timeStr, _bold16, new Vortice.Mathematics.Rect(rightX, r.Y, rightW, r.Height), primaryBrush);
        }
    }

    private void DrawWeatherGlyph(ID2D1DeviceContext dc, float cx, float cy, WeatherCondition cond, bool dark)
    {
        var sunYellow = new Color4(1.00f, 0.82f, 0.08f, 1f);
        var cloudLight = dark ? new Color4(0.90f, 0.94f, 0.99f, 0.92f) : new Color4(0.42f, 0.48f, 0.58f, 0.92f);
        var rainBlue = new Color4(0.26f, 0.72f, 1.00f, 1f);

        switch (cond)
        {
            case WeatherCondition.ClearDay:
            {
                using var sb = dc.CreateSolidColorBrush(sunYellow);
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 3.1f, 3.1f), sb);
                for (int i = 0; i < 8; i++)
                {
                    float a = i * MathF.PI / 4f;
                    dc.DrawLine(
                        new Vector2(cx + MathF.Cos(a) * 4.5f, cy + MathF.Sin(a) * 4.5f),
                        new Vector2(cx + MathF.Cos(a) * 5.9f, cy + MathF.Sin(a) * 5.9f),
                        sb, 1.15f);
                }
                break;
            }
            case WeatherCondition.ClearNight:
            {
                using var mb = dc.CreateSolidColorBrush(new Color4(0.96f, 0.86f, 0.48f, 1f));
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.0f, 4.0f), mb, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.2f, cy + 0.6f), 2.2f, 2.2f), mb);
                break;
            }
            case WeatherCondition.PartlyCloudy:
            {
                using var sb = dc.CreateSolidColorBrush(sunYellow);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.1f, cy - 1.6f), 2.7f, 2.7f), sb);
                using var cb = dc.CreateSolidColorBrush(cloudLight);
                DrawMiniCloud(dc, cx + 1.0f, cy + 1.4f, cb);
                break;
            }
            case WeatherCondition.Rain:
            {
                using var cb = dc.CreateSolidColorBrush(cloudLight);
                DrawMiniCloud(dc, cx, cy - 0.8f, cb);
                using var rb = dc.CreateSolidColorBrush(rainBlue);
                dc.DrawLine(new Vector2(cx - 2.2f, cy + 3.0f), new Vector2(cx - 3.0f, cy + 5.2f), rb, 1.15f);
                dc.DrawLine(new Vector2(cx + 0.6f, cy + 3.0f), new Vector2(cx - 0.2f, cy + 5.2f), rb, 1.15f);
                dc.DrawLine(new Vector2(cx + 3.2f, cy + 3.0f), new Vector2(cx + 2.4f, cy + 5.2f), rb, 1.15f);
                break;
            }
            case WeatherCondition.Snow:
            {
                using var cb = dc.CreateSolidColorBrush(cloudLight);
                DrawMiniCloud(dc, cx, cy - 0.8f, cb);
                using var sn = dc.CreateSolidColorBrush(new Color4(0.86f, 0.94f, 1.00f, 0.96f));
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.4f, cy + 4.2f), 1.0f, 1.0f), sn);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 0.4f, cy + 4.6f), 1.0f, 1.0f), sn);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 3.0f, cy + 4.1f), 1.0f, 1.0f), sn);
                break;
            }
            case WeatherCondition.Storm:
            {
                using var cb = dc.CreateSolidColorBrush(cloudLight);
                DrawMiniCloud(dc, cx, cy - 1.0f, cb);
                using var bolt = dc.CreateSolidColorBrush(sunYellow);
                dc.DrawLine(new Vector2(cx + 0.6f, cy + 1.8f), new Vector2(cx - 1.2f, cy + 4.0f), bolt, 1.25f);
                dc.DrawLine(new Vector2(cx - 1.2f, cy + 4.0f), new Vector2(cx + 0.8f, cy + 4.0f), bolt, 1.25f);
                dc.DrawLine(new Vector2(cx + 0.8f, cy + 4.0f), new Vector2(cx - 0.6f, cy + 6.0f), bolt, 1.25f);
                break;
            }
            default: // Cloudy / Fog
            {
                using var cb = dc.CreateSolidColorBrush(cloudLight);
                DrawMiniCloud(dc, cx, cy + 0.6f, cb);
                break;
            }
        }
    }

    private static void DrawMiniCloud(ID2D1DeviceContext dc, float cx, float cy, ID2D1Brush brush)
    {
        dc.FillEllipse(new Ellipse(new Vector2(cx - 2.3f, cy + 0.6f), 2.5f, 2.3f), brush);
        dc.FillEllipse(new Ellipse(new Vector2(cx + 0.4f, cy - 0.8f), 3.0f, 2.8f), brush);
        dc.FillEllipse(new Ellipse(new Vector2(cx + 3.1f, cy + 0.8f), 2.2f, 2.1f), brush);
        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.6f, cy + 0.4f, 9.6f, 2.6f), 1.3f, 1.3f), brush);
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..(maxChars - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_MOUSEACTIVATE:
                return HostWin32.MA_NOACTIVATE;

            case HostWin32.WM_SETCURSOR:
                if (_hoverStartResizeEdge || _pressMode == DragMode.StartResize)
                {
                    HostWin32.SetCursor(HostWin32.LoadCursorW(0, HostWin32.IDC_SIZEWE));
                    return 1;
                }
                break;

            case HostWin32.WM_TIMER when (nuint)wParam == HitTestTimerId:
                UpdateClickThroughFromCursor();
                return 0;

            case HostWin32.WM_APP_VSYNC_TICK:
                StepMagnificationAnimation();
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
                int moveX = (short)(lParam & 0xFFFF);
                int moveY = (short)((lParam >> 16) & 0xFFFF);
                if (_pressMode != DragMode.None)
                {
                    HandleDragMove(moveX);
                    return 0;
                }
                UpdateHoverFromClientPoint(moveX, moveY);
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingMouseLeave = false;
                if (!_isDragging)
                    ClearHover();
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
                BeginPotentialDrag((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case 0x0215: // WM_CAPTURECHANGED
                FinishDrag(saveSections: true);
                return 0;

            case HostWin32.WM_LBUTTONUP:
                int upX = (short)(lParam & 0xFFFF);
                int upY = (short)((lParam >> 16) & 0xFFFF);
                bool wasDragging = _isDragging;
                FinishDrag(saveSections: wasDragging);
                if (!wasDragging)
                    HandleLeftClick(upX, upY);
                return 0;

            case HostWin32.WM_RBUTTONUP:
                HandleRightClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_MBUTTONUP:
                HandleMiddleClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_hoveredZoneId == "volume")
                    _onVolumeScroll(delta > 0 ? 4 : -4);
                else if (_hoveredZoneId == "brightness")
                    _onBrightnessScroll(_monitor.Handle, delta > 0 ? 5 : -5);
                else if (_hoveredZoneId is "music" or "music_prev" or "music_play" or "music_next" && _media.HasSession)
                    _onMediaSkip(delta > 0);
                return 0;

            case HostWin32.WM_DPICHANGED:
                int newDpi = (int)(wParam & 0xFFFF);
                if (newDpi >= 96)
                {
                    _dpiScale = ComputeEffectiveVisualScale(_monitor with { DpiX = (uint)newDpi, DpiY = (uint)newDpi });
                    RepositionWindow();
                    LayoutAndRender(animateDock: false);
                }
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateClickThroughFromCursor()
    {
        if (_isDragging) return;

        if (!HostWin32.GetCursorPos(out var screenPt))
            return;

        // Strictly stay inside this monitor's physical bounds so a top monitor's bottom shadow padding
        // can NEVER intercept clicks at the top edge of the monitor positioned below it!
        bool insideOwnMonitor =
            screenPt.X >= _monitor.Bounds.Left && screenPt.X < _monitor.Bounds.Right &&
            screenPt.Y >= _monitor.Bounds.Top && screenPt.Y < _monitor.Bounds.Bottom;

        var pt = screenPt;
        HostWin32.ScreenToClient(Hwnd, ref pt);
        float xDip = pt.X / _dpiScale;
        float yDip = pt.Y / _dpiScale;

        bool overDock = insideOwnMonitor && _dockCapsule.ContainsDip(xDip, yDip);
        bool overEmptyBottomStrip =
            insideOwnMonitor &&
            xDip >= 0f && xDip <= _barWidthDip &&
            yDip >= _dockCapsule.Y && yDip <= _dockCapsule.Y + _dockCapsule.HeightDip;
        bool interactive = overDock || overEmptyBottomStrip;

        if (interactive && _isClickThrough)
            SetClickThrough(false);
        else if (!interactive && !_isClickThrough)
        {
            SetClickThrough(true);
            ClearHover();
        }
    }

    private void SetClickThrough(bool clickThrough)
    {
        _isClickThrough = clickThrough;
        nint exStyle = NativeWin32.GetWindowLongPtr(Hwnd, NativeWin32.GWL_EXSTYLE);
        nint clickThroughMask = (nint)(NativeWin32.WS_EX_LAYERED | NativeWin32.WS_EX_TRANSPARENT);
        if (clickThrough)
            exStyle |= clickThroughMask;
        else
            exStyle &= ~clickThroughMask;
        NativeWin32.SetWindowLongPtr(Hwnd, NativeWin32.GWL_EXSTYLE, exStyle);

        // Re-assert HWND_TOPMOST when hovering the Dock so magnified icons always float cleanly ABOVE maximized apps!
        if (!clickThrough)
            EnsureTopmost();
    }

    private void UpdateHoverFromClientPoint(int clientX, int clientY)
    {
        float xDip = clientX / _dpiScale;
        float yDip = clientY / _dpiScale;
        _mouseClientXDip = xDip;

        bool inApps = false;
        if (_appSlots.Count > 0)
        {
            float appsLeft = _dockCapsule.X + _appSlots[0].Rect.X - 6f;
            float appsRight = _dockCapsule.X + _appSlots[^1].Rect.Right + 6f;
            inApps = xDip >= appsLeft && xDip <= appsRight &&
                     yDip >= _dockCapsule.Y && yDip <= _dockCapsule.Y + _dockCapsule.HeightDip;
        }
        _mouseInAppsBand = inApps;

        if (_settings.EnableAnimations && _appSlots.Count > 0)
            EnsureMagnifyTimerRunning();

        bool overResize = IsOverStartResizeEdge(xDip, yDip);
        bool resizeChanged = overResize != _hoverStartResizeEdge;
        _hoverStartResizeEdge = overResize;

        string? hitId = FindZoneAtClientDip(xDip, yDip)?.Id;
        if (hitId != _hoveredZoneId || resizeChanged)
        {
            bool wasApp = _hoveredZoneId is not null && _hoveredZoneId.StartsWith("app_", StringComparison.Ordinal);
            bool isApp = hitId is not null && hitId.StartsWith("app_", StringComparison.Ordinal);
            _hoveredZoneId = hitId;

            // Avoid redundant synchronous dock redraws while sweeping across app icons at 1000Hz mouse polling
            if (!wasApp || !isApp || resizeChanged)
            {
                InvalidateWidgetClusterCache();
                if (_settings.EnableAnimations)
                    EnsureMagnifyTimerRunning();
                RedrawDock();
            }
            if (!_magnifyTimerActive)
                RedrawMagnifiedIconsOverlay();
        }
    }

    private bool IsOverStartResizeEdge(float clientXDip, float clientYDip)
    {
        if (_startRect.Width <= 0f) return false;
        float localX = clientXDip - _dockCapsule.X;
        float localY = clientYDip - _dockCapsule.Y;
        return MathF.Abs(localX - _startRect.Right) <= 6.5f &&
               localY >= _startRect.Y && localY <= _startRect.Bottom;
    }

    private void ClearHover()
    {
        _mouseInAppsBand = false;
        _mouseClientXDip = -1000f;

        if (_settings.EnableAnimations && _appSlots.Count > 0)
            EnsureMagnifyTimerRunning();

        bool hadResizeHover = _hoverStartResizeEdge;
        _hoverStartResizeEdge = false;

        if (_hoveredZoneId is not null || hadResizeHover)
        {
            bool wasApp = _hoveredZoneId is not null && _hoveredZoneId.StartsWith("app_", StringComparison.Ordinal);
            _hoveredZoneId = null;
            if (!wasApp || hadResizeHover)
            {
                InvalidateWidgetClusterCache();
                if (_settings.EnableAnimations)
                    EnsureMagnifyTimerRunning();
                RedrawDock();
            }
            if (!_magnifyTimerActive)
                RedrawMagnifiedIconsOverlay();
        }
    }

    public void TickAnimationFrame()
    {
        if (_magnifyTimerActive)
            StepMagnificationAnimation();
    }

    private void EnsureMagnifyTimerRunning()
    {
        if (_magnifyTimerActive) return;
        _lastAnimTicks = Stopwatch.GetTimestamp();
        _magnifyTimerActive = true;
        OnAnimationStarted?.Invoke();
    }

    private void StepMagnificationAnimation()
    {
        if (_disposed)
        {
            StopMagnifyTimer();
            return;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        float dt = _lastAnimTicks == 0
            ? (1f / 144f)
            : (float)((nowTicks - _lastAnimTicks) / (double)Stopwatch.Frequency);
        _lastAnimTicks = nowTicks;
        dt = Math.Clamp(dt, 0.001f, 0.033f);

        // 1. True critically-damped 2nd-order macOS spring for app slot open/close & dock resize (144Hz)
        const float slotSpringOmega = 16.5f;
        const float musicSpringOmega = 14.5f;
        bool layoutMoved = false;
        bool layoutStillMoving = false;

        for (int i = _animatedSlots.Count - 1; i >= 0; i--)
        {
            var slot = _animatedSlots[i];
            float p = slot.Presence;
            float v = slot.PresenceVel;
            if (StepCriticallyDampedSpring(ref p, ref v, slot.TargetPresence, slotSpringOmega, dt))
            {
                slot.Presence = p;
                slot.PresenceVel = v;
                layoutMoved = true;
                if (MathF.Abs(slot.TargetPresence - p) > 0.0012f || MathF.Abs(v) > 0.01f)
                    layoutStillMoving = true;
            }

            if (slot.IsClosing && slot.Presence <= 0.004f)
            {
                _animatedSlots.RemoveAt(i);
                layoutMoved = true;
            }
        }

        if (StepCriticallyDampedSpring(ref _musicPresence, ref _musicPresenceVel, _targetMusicPresence, musicSpringOmega, dt))
        {
            layoutMoved = true;
            if (MathF.Abs(_targetMusicPresence - _musicPresence) > 0.0012f || MathF.Abs(_musicPresenceVel) > 0.01f)
                layoutStillMoving = true;
        }

        // 2. True framerate-independent exponential hover magnification (silky & identical speed at 60Hz, 144Hz, 240Hz)
        float hoverAlpha = 1f - MathF.Exp(-24f * dt);
        float maxScale = MathF.Max(1.1f, _theme.Motion.HoverScale);
        const float spreadDip = 112f;

        bool hoverMoving = false;
        float dockX = _dockCapsule.X;
        int visibleCount = Math.Min(_appSlots.Count, _animatedSlots.Count);

        for (int i = 0; i < visibleCount; i++)
        {
            var slot = _animatedSlots[i];
            float targetScale = 1.0f;
            if (_mouseInAppsBand && !slot.IsClosing)
            {
                float iconCenterX = dockX + _appSlots[i].Rect.X + _appSlots[i].Rect.Width * 0.5f;
                float dist = MathF.Abs(_mouseClientXDip - iconCenterX);
                if (dist < spreadDip)
                {
                    float t = 1f - dist / spreadDip;
                    float curve = 0.5f - 0.5f * MathF.Cos(t * MathF.PI);
                    targetScale = 1.0f + (maxScale - 1.0f) * curve;
                }
            }

            float delta = targetScale - slot.HoverScale;
            if (MathF.Abs(delta) > 0.0008f)
            {
                slot.HoverScale += delta * hoverAlpha;
                hoverMoving = true;
            }
            else
            {
                slot.HoverScale = targetScale;
            }
        }

        // 3. 144Hz circular button hover/chevron-flip & brightness/volume ring arc glide
        bool widgetMicroMoving = false;
        float microAlpha = 1f - MathF.Exp(-20f * dt);
        float ringAlpha = 1f - MathF.Exp(-18f * dt);
        static bool StepSmooth(ref float current, float target, float alpha, float eps = 0.004f)
        {
            float d = target - current;
            if (MathF.Abs(d) > eps) { current += d * alpha; return true; }
            current = target;
            return false;
        }

        bool startNowHov = _hoveredZoneId == "start" && !_hoverStartResizeEdge;
        if (startNowHov && !_wasStartHovered)
            _startSheenT = 0.001f;
        _wasStartHovered = startNowHov;

        widgetMicroMoving |= StepSmooth(ref _startHoverAnim, startNowHov ? 1f : 0f, 1f - MathF.Exp(-16f * dt));
        if (_startSheenT < 1f)
        {
            _startSheenT = MathF.Min(1f, _startSheenT + dt / 0.46f);
            widgetMicroMoving = true;
        }

        widgetMicroMoving |= StepSmooth(ref _bgAppsFlipAnim, _bgAppsOpen ? 1f : 0f, microAlpha);
        widgetMicroMoving |= StepSmooth(ref _bgAppsHoverAnim, _hoveredZoneId == "bgapps" ? 1f : 0f, microAlpha);
        widgetMicroMoving |= StepSmooth(ref _notifHoverAnim, _hoveredZoneId == "notif" ? 1f : 0f, microAlpha);
        widgetMicroMoving |= StepSmooth(ref _controlsHoverAnim, _hoveredZoneId == "controls" ? 1f : 0f, microAlpha);
        widgetMicroMoving |= StepSmooth(ref _brightHoverAnim, _hoveredZoneId == "brightness" ? 1f : 0f, microAlpha);
        widgetMicroMoving |= StepSmooth(ref _volHoverAnim, _hoveredZoneId == "volume" ? 1f : 0f, microAlpha);
        widgetMicroMoving |= StepSmooth(ref _displayBrightAnim, _brightnessPercent, ringAlpha, 0.15f);
        widgetMicroMoving |= StepSmooth(ref _displayVolAnim, _audio.IsMuted ? 0f : _audio.VolumePercent, ringAlpha, 0.15f);

        if (layoutMoved)
        {
            // During active frames, isLiveFrame=true avoids GPU texture reallocation;
            // on the final settled frame (layoutStillMoving==false), shadow mask snaps crisp!
            LayoutAndRender(animateDock: false, isLiveFrame: layoutStillMoving);
        }
        else
        {
            if (widgetMicroMoving)
            {
                InvalidateWidgetClusterCache();
                RedrawDock(isLiveFrame: false);
            }
            if (hoverMoving || _mouseInAppsBand)
            {
                // Keep _appSlots' cached HoverScale tuples in sync and redraw only the lightweight icon overlay
                for (int i = 0; i < visibleCount; i++)
                {
                    var tup = _appSlots[i];
                    _appSlots[i] = (tup.Rect, tup.App, tup.Presence, tup.IsClosing, _animatedSlots[i].HoverScale);
                }
                RedrawMagnifiedIconsOverlay();
            }
        }

        if (!layoutStillMoving && !hoverMoving && !widgetMicroMoving && !_mouseInAppsBand)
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
            if (localX >= z.X && localX <= z.X + z.W && localY >= z.Y && localY <= z.Y + z.H)
                return z;
        }
        return null;
    }

    private void BeginPotentialDrag(int clientX, int clientY)
    {
        float xDip = clientX / _dpiScale;
        float yDip = clientY / _dpiScale;

        // Priority 1: Live horizontal drag-resize on the right edge of the Start button
        if (IsOverStartResizeEdge(xDip, yDip))
        {
            _pressMode = DragMode.StartResize;
            _pressStartClientXDip = xDip;
            _dragCursorClientXDip = xDip;
            _resizeStartWidthDip = _startRect.Width;
            _isDragging = true;
            HostWin32.SetCapture(Hwnd);
            HostWin32.SetCursor(HostWin32.LoadCursorW(0, HostWin32.IDC_SIZEWE));
            RedrawDock();
            return;
        }

        HitZone? zone = FindZoneAtClientDip(xDip, yDip);
        if (zone is null)
        {
            _pressMode = DragMode.None;
            return;
        }

        _pressStartClientXDip = xDip;
        _dragCursorClientXDip = xDip;
        _isDragging = false;

        if (zone.Value.AppIndex >= 0 && zone.Value.AppIndex < _appSlots.Count)
        {
            if (_appSlots[zone.Value.AppIndex].App.IsPinned)
            {
                _pressMode = DragMode.App;
                _dragAppIndex = zone.Value.AppIndex;
                _dragSectionId = null;
            }
            else
            {
                _pressMode = DragMode.None;
            }
        }
        else
        {
            _pressMode = DragMode.Section;
            _dragSectionId = zone.Value.Id is "music_prev" or "music_play" or "music_next" ? "music" : zone.Value.Id;
            _dragAppIndex = -1;
        }
    }

    private void HandleDragMove(int clientX)
    {
        float xDip = clientX / _dpiScale;
        _dragCursorClientXDip = xDip;

        if (_pressMode == DragMode.StartResize)
        {
            float deltaDip = xDip - _pressStartClientXDip;
            // Dock is centered so expanding Start shifts its left edge by -delta/2; scale by 1.35 for direct cursor feel
            float nextW = Math.Clamp(_resizeStartWidthDip + deltaDip * 1.35f, 40f, 180f);
            OnStartButtonWidthChanged?.Invoke(nextW, false);
            return;
        }

        float threshold = _pressMode == DragMode.App ? 8f : 12f;
        if (!_isDragging)
        {
            if (MathF.Abs(xDip - _pressStartClientXDip) < threshold)
                return;

            _isDragging = true;
            HostWin32.SetCapture(Hwnd);
            RedrawDock();
            RedrawMagnifiedIconsOverlay();
        }

        float localX = xDip - _dockCapsule.X;

        if (_pressMode == DragMode.App && _dragAppIndex >= 0 && _dragAppIndex < _appSlots.Count)
        {
            for (int i = 0; i < _appSlots.Count; i++)
            {
                if (i == _dragAppIndex || _appSlots[i].IsClosing || !_appSlots[i].App.IsPinned) continue;
                var slot = _appSlots[i].Rect;
                float center = slot.X + slot.Width * 0.5f;
                if ((i < _dragAppIndex && localX < center) || (i > _dragAppIndex && localX > center))
                {
                    int from = _dragAppIndex;
                    _dragAppIndex = i;
                    _onReorderPinnedApp(from, i);
                    break;
                }
            }
            RedrawMagnifiedIconsOverlay();
        }
        else if (_pressMode == DragMode.Section && _dragSectionId is not null)
        {
            for (int i = 0; i < _sectionBounds.Count; i++)
            {
                var (secId, rect) = _sectionBounds[i];
                if (secId == _dragSectionId) continue;

                int myIdx = _sectionBounds.FindIndex(s => s.SectionId == _dragSectionId);
                if (myIdx < 0) break;

                float center = rect.X + rect.Width * 0.5f;
                if ((i < myIdx && localX < center) || (i > myIdx && localX > center))
                {
                    _onReorderSection(_dragSectionId, secId);
                    break;
                }
            }
        }
    }

    private void FinishDrag(bool saveSections)
    {
        bool hadDrag = _isDragging;
        bool wasSection = _pressMode == DragMode.Section;
        bool wasStartResize = _pressMode == DragMode.StartResize;

        _pressMode = DragMode.None;
        _isDragging = false;
        _dragAppIndex = -1;
        _dragSectionId = null;

        if (hadDrag)
        {
            HostWin32.ReleaseCapture();
            if (wasStartResize)
                OnStartButtonWidthChanged?.Invoke(_settings.StartButtonWidth, true);
            else if (saveSections && wasSection)
                _onSectionOrderCommitted();
            InvalidateWidgetClusterCache();
            RedrawDock();
            RedrawMagnifiedIconsOverlay();
        }
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        float xDip = clientX / _dpiScale;
        float yDip = clientY / _dpiScale;
        HitZone? zone = FindZoneAtClientDip(xDip, yDip);
        if (zone is null)
        {
            // Click on the empty bottom wallpaper strip left or right of the floating dock -> macOS Reveal Desktop toggle!
            // Guard strictly against this monitor's bounds & dock height so a top monitor never captures clicks on the monitor below!
            int screenY = _winScreenY + clientY;
            if (screenY < _monitor.Bounds.Bottom &&
                !_dockCapsule.ContainsDip(xDip, yDip) &&
                yDip >= _dockCapsule.Y && yDip <= _dockCapsule.Y + _dockCapsule.HeightDip)
            {
                _onToggleRevealDesktop(this);
            }
            return;
        }

        switch (zone.Value.Id)
        {
            case "start":
                var (sx, sy) = DockTopAnchorForZone(_startRect);
                _onShowStartMenu(this, sx, sy);
                break;
            case "clock":
                var (cx, cy) = DockTopAnchorForZone(_clockRect);
                _onShowClockCalendar(this, cx, cy);
                break;
            case "music_prev":
                _onMediaSkip(false);
                break;
            case "music":
            case "music_play":
                _onMediaPlayPause();
                break;
            case "music_next":
                _onMediaSkip(true);
                break;
            case "calendar":
                var (mx, my) = DockTopAnchorForZone(_calendarRect);
                _onShowCalendarFlyout(this, mx, my);
                break;
            case "bgapps":
                var (ax, ay) = DockTopAnchorForZone(_bgAppsRect);
                _onShowBackgroundApps(this, ax, ay);
                break;
            case "network":
                var (nx, ny) = DockTopAnchorForZone(_networkRect);
                _onShowNetworkFlyout(this, nx, ny, false);
                break;
            case "controls":
                var (ctlX, ctlY) = DockTopAnchorForZone(_controlsPillRect);
                OnShowControlCenter?.Invoke(this, ctlX, ctlY);
                break;
            case "notif":
                OnShowNotifications?.Invoke(this);
                break;
            case "brightness":
                var (bx, by) = DockTopAnchorForZone(_controlsPillRect.Width > 0 ? _controlsPillRect : _brightnessRect);
                _onShowBrightnessFlyout(this, bx, by, false);
                break;
            case "volume":
                var (vx, vy) = DockTopAnchorForZone(_controlsPillRect.Width > 0 ? _controlsPillRect : _volumeRect);
                _onShowAudioFlyout(this, vx, vy, false);
                break;
            default:
                if (zone.Value.AppIndex >= 0 && zone.Value.AppIndex < _appSlots.Count)
                {
                    var clickedSlot = _appSlots[zone.Value.AppIndex];
                    if (clickedSlot.IsClosing)
                        break;
                    var slotRect = clickedSlot.Rect;
                    var app = clickedSlot.App;
                    if (app.OpenWindows.Count > 1)
                    {
                        var (px, py) = DockTopAnchorForZone(slotRect);
                        _onShowWindowPicker(this, app, px, py);
                    }
                    else if (app.IsRunning && app.RunningHwnd != 0)
                    {
                        if (OnActivateOrToggleWindow is not null)
                            OnActivateOrToggleWindow(app.RunningHwnd);
                        else
                            WindowTracker.ActivateOrToggleMinimize(app.RunningHwnd);
                    }
                    else if (app.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
                        ShellActions.OpenSettingsUri("ms-settings:");
                    else
                        PinnedAppIconService.Launch(app.ExecutablePath, app.Arguments);
                }
                break;
        }
    }

    private void HandleRightClick(int clientX, int clientY)
    {
        int anchorY = _winScreenY + (int)MathF.Round(_dockCapsule.Y * _dpiScale);
        int anchorX = _winScreenX + clientX;

        HitZone? zone = FindZoneAtClientDip(clientX / _dpiScale, clientY / _dpiScale);
        if (zone is not null && zone.Value.Id == "start")
        {
            var (sx, sy) = DockTopAnchorForZone(_startRect);
            OnShowStartContextMenu?.Invoke(this, sx, sy);
            return;
        }
        if (zone is not null && zone.Value.Id == "volume")
        {
            var (vx, vy) = DockTopAnchorForZone(_volumeRect);
            _onShowAudioFlyout(this, vx, vy, true);
            return;
        }
        if (zone is not null && zone.Value.Id == "brightness")
        {
            var (bx, by) = DockTopAnchorForZone(_brightnessRect);
            _onShowBrightnessFlyout(this, bx, by, true);
            return;
        }
        if (zone is not null && zone.Value.Id == "notif")
        {
            ShellActions.OpenNotificationCenter();
            return;
        }
        if (zone is not null && zone.Value.Id == "network")
        {
            var (nx, ny) = DockTopAnchorForZone(_networkRect);
            _onShowNetworkFlyout(this, nx, ny, true);
            return;
        }
        if (zone is not null && zone.Value.AppIndex >= 0 && zone.Value.AppIndex < _appSlots.Count)
        {
            _onShowAppContextMenu(this, _appSlots[zone.Value.AppIndex].App, anchorX, anchorY);
            return;
        }

        _onShowThemedMenu(this, anchorX, anchorY);
    }

    private void HandleMiddleClick(int clientX, int clientY)
    {
        HitZone? zone = FindZoneAtClientDip(clientX / _dpiScale, clientY / _dpiScale);
        if (zone is null) return;

        if (zone.Value.Id == "volume")
        {
            _onVolumeMuteToggle();
        }
        else if (zone.Value.AppIndex >= 0 && zone.Value.AppIndex < _appSlots.Count)
        {
            DockAppItem app = _appSlots[zone.Value.AppIndex].App;
            if (app.IsRunning && app.RunningHwnd != 0)
                WindowTracker.CloseWindow(app.RunningHwnd);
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
        DisposeWidgetClusterBitmaps();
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
