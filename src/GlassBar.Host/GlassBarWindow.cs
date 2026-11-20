using System.Drawing;
using System.Globalization;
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

internal sealed class GlassBarWindow : IDisposable
{
    private const float ShadowPadTopDip = 20f;
    private const float ShadowPadBottomDip = 34f;
    private const float ShadowPadSideDip = 20f;

    private const nuint HitTestTimerId = 1001;
    private const uint CmdToggleTheme = 1;
    private const uint CmdToggleCompact = 2;
    private const uint CmdToggleFilterByMonitor = 3;
    private const uint CmdReloadMonitors = 4;
    private const uint CmdQuit = 5;

    private readonly MonitorDescriptor _monitor;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private readonly Action _onToggleTheme;
    private readonly Action _onToggleCompact;
    private readonly Action _onToggleFilterByMonitor;
    private readonly Action _onReloadMonitors;
    private readonly Action _onQuit;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _leftCapsule;
    private readonly LiquidGlassCapsule _centerCapsule;
    private readonly LiquidGlassCapsule _rightCapsule;

    private GlassTheme _theme;
    private IReadOnlyList<TrackedWindow> _visibleWindows = [];

    private float _barWidthDip;
    private float _barHeightDip;
    private float _dpiScale;
    private bool _isClickThrough = true;
    private bool _trackingMouseLeave;
    private bool _disposed;

    // Interactive hit zones (in window client DIPs)
    private readonly record struct HitZone(string Id, float X, float Y, float W, float H, nint TargetHwnd = 0);
    private readonly List<HitZone> _leftZones = [];
    private readonly List<HitZone> _centerZones = [];
    private readonly List<HitZone> _rightZones = [];

    private string? _hoveredZoneId;
    private int _hoveredCapsuleIndex = -1; // 0=left, 1=center, 2=right

    private IDWriteTextFormat _clockTextFormat;
    private IDWriteTextFormat _dateTextFormat;
    private IDWriteTextFormat _labelTextFormat;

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
        Action onReloadMonitors,
        Action onQuit)
    {
        _monitor = monitor;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _settings = settings;
        _onToggleTheme = onToggleTheme;
        _onToggleCompact = onToggleCompact;
        _onToggleFilterByMonitor = onToggleFilterByMonitor;
        _onReloadMonitors = onReloadMonitors;
        _onQuit = onQuit;
        _dpiScale = monitor.ScaleFactor;

        (_clockTextFormat, _dateTextFormat, _labelTextFormat) = CreateTextFormats(theme);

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

        _leftCapsule = new LiquidGlassCapsule(_compositor, _d2d, sharedGlassBrush, theme);
        _centerCapsule = new LiquidGlassCapsule(_compositor, _d2d, sharedGlassBrush, theme);
        _rightCapsule = new LiquidGlassCapsule(_compositor, _d2d, sharedGlassBrush, theme);

        _rootVisual.Children.InsertAtTop(_leftCapsule.RootVisual);
        _rootVisual.Children.InsertAtTop(_centerCapsule.RootVisual);
        _rootVisual.Children.InsertAtTop(_rightCapsule.RootVisual);

        LayoutAndRender(animateCenter: false);

        if (_settings.EnableAnimations)
        {
            _leftCapsule.PlayEntranceAnimation();
            _centerCapsule.PlayEntranceAnimation();
            _rightCapsule.PlayEntranceAnimation();
        }

        // Ultra-lightweight cursor hit-test check (toggles WS_EX_TRANSPARENT only on capsule enter/leave)
        HostWin32.SetTimer(Hwnd, HitTestTimerId, 20, 0);
    }

    private (IDWriteTextFormat clock, IDWriteTextFormat date, IDWriteTextFormat label) CreateTextFormats(GlassTheme theme)
    {
        string font = theme.Typography.FontFamily;
        var clock = _d2d.DWriteFactory.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, _settings.IsCompactMode ? 12.5f : 13.5f);
        clock.TextAlignment = TextAlignment.Trailing;
        clock.ParagraphAlignment = ParagraphAlignment.Center;

        var date = _d2d.DWriteFactory.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 10.5f);
        date.TextAlignment = TextAlignment.Trailing;
        date.ParagraphAlignment = ParagraphAlignment.Center;

        var label = _d2d.DWriteFactory.CreateTextFormat(font, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, _settings.IsCompactMode ? 11.5f : 12.5f);
        label.TextAlignment = TextAlignment.Leading;
        label.ParagraphAlignment = ParagraphAlignment.Center;

        return (clock, date, label);
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx()
    {
        float capsuleH = _settings.IsCompactMode ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
        _barHeightDip = capsuleH + ShadowPadTopDip + ShadowPadBottomDip;
        _barWidthDip = _monitor.WorkArea.Width / _dpiScale;

        int winW = _monitor.WorkArea.Width;
        int winH = (int)MathF.Ceiling(_barHeightDip * _dpiScale);
        int winX = _monitor.WorkArea.Left;

        // Float gracefully above the bottom of the WorkArea (stays cleanly above native Windows taskbar in Phase 0.5)
        float capsuleBottomFromWinBottom = ShadowPadBottomDip;
        int desiredCapsuleBottomY = _monitor.WorkArea.Bottom - (int)MathF.Round(_theme.Layout.BottomMargin * _dpiScale);
        int winY = desiredCapsuleBottomY - winH + (int)MathF.Round(capsuleBottomFromWinBottom * _dpiScale);

        return (winX, winY, winW, winH);
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush sharedGlassBrush)
    {
        _theme = theme;
        _clockTextFormat.Dispose();
        _dateTextFormat.Dispose();
        _labelTextFormat.Dispose();
        (_clockTextFormat, _dateTextFormat, _labelTextFormat) = CreateTextFormats(theme);

        _leftCapsule.UpdateGlassBrush(sharedGlassBrush);
        _centerCapsule.UpdateGlassBrush(sharedGlassBrush);
        _rightCapsule.UpdateGlassBrush(sharedGlassBrush);

        _leftCapsule.ApplyTheme(theme);
        _centerCapsule.ApplyTheme(theme);
        _rightCapsule.ApplyTheme(theme);

        RepositionWindow();
        LayoutAndRender(animateCenter: false);
    }

    public void UpdateWindows(IReadOnlyList<TrackedWindow> allWindows)
    {
        _visibleWindows = _settings.FilterWindowsByMonitor
            ? allWindows.Where(w => w.MonitorHandle == _monitor.Handle).ToList()
            : allWindows;

        LayoutAndRender(animateCenter: _settings.EnableAnimations);
    }

    public void TickClock()
    {
        RedrawRightCapsule();
    }

    private void RepositionWindow()
    {
        var (winX, winY, winW, winH) = ComputeWindowRectPx();
        HostWin32.SetWindowPos(
            Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
            HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);
    }

    public void LayoutAndRender(bool animateCenter)
    {
        float capsuleH = _settings.IsCompactMode ? _theme.Layout.CompactCapsuleHeight : _theme.Layout.CapsuleHeight;
        float radius = MathF.Min(_theme.Layout.CornerRadius, capsuleH * 0.5f);
        float sideMargin = _theme.Layout.SideMargin;
        float pad = _theme.Layout.HorizontalPadding;
        float yDip = ShadowPadTopDip;
        bool narrow = _barWidthDip < 1150f || _monitor.IsPortrait;

        // 1. Left Capsule (Start + Search)
        float startBtnW = _settings.IsCompactMode ? 34f : 38f;
        float searchW = narrow ? (_settings.IsCompactMode ? 34f : 38f) : (_settings.IsCompactMode ? 116f : 132f);
        float leftW = pad + startBtnW + 8f + searchW + pad;
        float leftX = MathF.Max(sideMargin, ShadowPadSideDip);

        _leftCapsule.SetBounds(leftX, yDip, leftW, capsuleH, radius, _dpiScale, animatePosition: false);
        _leftZones.Clear();
        _leftZones.Add(new HitZone("start", leftX + pad, yDip + 4f, startBtnW, capsuleH - 8f));
        _leftZones.Add(new HitZone("search", leftX + pad + startBtnW + 8f, yDip + 4f, searchW, capsuleH - 8f));

        // 2. Right Capsule (Theme toggle + Clock/Date)
        float themeBtnW = _settings.IsCompactMode ? 30f : 34f;
        float clockW = narrow ? 54f : 86f;
        float rightW = pad + themeBtnW + 10f + clockW + pad;
        float rightX = _barWidthDip - MathF.Max(sideMargin, ShadowPadSideDip) - rightW;

        _rightCapsule.SetBounds(rightX, yDip, rightW, capsuleH, radius, _dpiScale, animatePosition: false);
        _rightZones.Clear();
        _rightZones.Add(new HitZone("theme", rightX + pad, yDip + 4f, themeBtnW, capsuleH - 8f));
        _rightZones.Add(new HitZone("clock", rightX + pad + themeBtnW + 10f, yDip + 4f, clockW, capsuleH - 8f));

        // 3. Center Capsule (Open Windows — dynamically centered between Left & Right)
        float slotW = _settings.IsCompactMode ? 34f : _theme.Layout.IconSlotWidth;
        float slotGap = _theme.Layout.IconSlotGap;
        float maxCenterW = MathF.Max(120f, rightX - (leftX + leftW) - _theme.Layout.CapsuleGap * 2f);
        int maxIcons = Math.Max(1, (int)((maxCenterW - pad * 2f + slotGap) / (slotW + slotGap)));
        int displayCount = Math.Min(_visibleWindows.Count, maxIcons);

        float centerW = displayCount > 0
            ? pad * 2f + displayCount * slotW + Math.Max(0, displayCount - 1) * slotGap
            : 136f;

        float idealCenterX = (_barWidthDip - centerW) * 0.5f;
        float minCenterX = leftX + leftW + _theme.Layout.CapsuleGap;
        float maxCenterX = rightX - _theme.Layout.CapsuleGap - centerW;
        float centerX = Math.Clamp(idealCenterX, minCenterX, MathF.Max(minCenterX, maxCenterX));

        _centerCapsule.SetBounds(centerX, yDip, centerW, capsuleH, radius, _dpiScale, animatePosition: animateCenter);
        _centerZones.Clear();
        for (int i = 0; i < displayCount; i++)
        {
            float ix = centerX + pad + i * (slotW + slotGap);
            _centerZones.Add(new HitZone($"win_{i}", ix, yDip + 3f, slotW, capsuleH - 6f, _visibleWindows[i].Hwnd));
        }

        RedrawLeftCapsule();
        RedrawCenterCapsule(displayCount);
        RedrawRightCapsule();
    }

    private void RedrawLeftCapsule()
    {
        bool narrow = _barWidthDip < 1150f || _monitor.IsPortrait;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var hoverFill = _theme.IsDark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(1f, 1f, 1f, 0.42f);
        var pillFill = _theme.IsDark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f);
        var pillBorder = _theme.IsDark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.10f);

        _leftCapsule.Redraw((dc, w, h) =>
        {
            float pad = _theme.Layout.HorizontalPadding;
            float startW = _settings.IsCompactMode ? 34f : 38f;
            float cy = h * 0.5f;

            // Start button hover pill
            bool startHovered = _hoveredZoneId == "start";
            if (startHovered)
            {
                using var hBrush = dc.CreateSolidColorBrush(hoverFill);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(pad, 6f, startW, h - 12f), (h - 12f) * 0.5f, (h - 12f) * 0.5f), hBrush);
            }

            // Sleek 4-pane Liquid Glass Start Emblem
            float glyphSize = _settings.IsCompactMode ? 14f : 16f;
            float tile = (glyphSize - 2.4f) * 0.5f;
            float gx = pad + (startW - glyphSize) * 0.5f;
            float gy = cy - glyphSize * 0.5f;
            using (var startBrush = dc.CreateSolidColorBrush(startHovered ? accent : primary))
            {
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx, gy, tile, tile), 2f, 2f), startBrush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx + tile + 2.4f, gy, tile, tile), 2f, 2f), startBrush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx, gy + tile + 2.4f, tile, tile), 2f, 2f), startBrush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(gx + tile + 2.4f, gy + tile + 2.4f, tile, tile), 2f, 2f), startBrush);
            }

            // Search Pill
            float sx = pad + startW + 8f;
            float sw = w - sx - pad;
            float pillH = h - 14f;
            float py = (h - pillH) * 0.5f;
            bool searchHovered = _hoveredZoneId == "search";

            using (var pBrush = dc.CreateSolidColorBrush(searchHovered ? hoverFill : pillFill))
            using (var bBrush = dc.CreateSolidColorBrush(pillBorder))
            {
                var rr = new RoundedRectangle(new RectangleF(sx, py, sw, pillH), pillH * 0.5f, pillH * 0.5f);
                dc.FillRoundedRectangle(rr, pBrush);
                dc.DrawRoundedRectangle(rr, bBrush, 0.85f);
            }

            // Magnifying glass vector icon
            float iconCx = narrow ? sx + sw * 0.5f - 1f : sx + 15f;
            float iconCy = cy - 1f;
            using (var iconBrush = dc.CreateSolidColorBrush(searchHovered ? primary : secondary))
            {
                dc.DrawEllipse(new Ellipse(new Vector2(iconCx, iconCy), 4.8f, 4.8f), iconBrush, 1.5f);
                dc.DrawLine(new Vector2(iconCx + 3.4f, iconCy + 3.4f), new Vector2(iconCx + 6.8f, iconCy + 6.8f), iconBrush, 1.6f);
            }

            if (!narrow)
            {
                using var txtBrush = dc.CreateSolidColorBrush(searchHovered ? primary : secondary);
                dc.DrawText("Rechercher", _labelTextFormat, new Rect(sx + 27f, py, sw - 32f, pillH), txtBrush);
            }
        });
    }

    private void RedrawCenterCapsule(int displayCount)
    {
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var hoverFill = _theme.IsDark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(1f, 1f, 1f, 0.48f);
        var activeFill = _theme.IsDark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(1f, 1f, 1f, 0.34f);

        _centerCapsule.Redraw((dc, w, h) =>
        {
            if (displayCount == 0)
            {
                using var txtBrush = dc.CreateSolidColorBrush(secondary);
                using var fmt = _d2d.DWriteFactory.CreateTextFormat(_theme.Typography.FontFamily, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, 12f);
                fmt.TextAlignment = TextAlignment.Center;
                fmt.ParagraphAlignment = ParagraphAlignment.Center;
                dc.DrawText("GlassBar · Prêt", fmt, new Rect(0, 0, w, h), txtBrush);
                return;
            }

            float pad = _theme.Layout.HorizontalPadding;
            float slotW = _settings.IsCompactMode ? 34f : _theme.Layout.IconSlotWidth;
            float slotGap = _theme.Layout.IconSlotGap;
            float iconSize = _settings.IsCompactMode ? 21f : _theme.Layout.IconSize;

            for (int i = 0; i < displayCount; i++)
            {
                TrackedWindow win = _visibleWindows[i];
                float sx = pad + i * (slotW + slotGap);
                bool hovered = _hoveredZoneId == $"win_{i}";

                // Background glass pill for active or hovered app
                if (hovered || win.IsActive)
                {
                    using var pillBrush = dc.CreateSolidColorBrush(hovered ? hoverFill : activeFill);
                    var pillRect = new RoundedRectangle(new RectangleF(sx + 2f, 5f, slotW - 4f, h - 10f), 12f, 12f);
                    dc.FillRoundedRectangle(pillRect, pillBrush);
                }

                // Draw app icon (slightly lifted & scaled on hover)
                float scale = hovered ? 1.10f : 1.0f;
                float drawSize = iconSize * scale;
                float ix = sx + (slotW - drawSize) * 0.5f;
                float iy = (h - drawSize) * 0.5f - (hovered ? 2.5f : 1.0f);

                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, win.IconHandle);
                if (bmp is not null)
                {
                    float opacity = win.IsMinimized && !hovered ? 0.65f : 1.0f;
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
                    // Sleek fallback glass monogram if an app exposes no icon
                    using var fallbackBg = dc.CreateSolidColorBrush(_theme.IsDark ? new Color4(1, 1, 1, 0.18f) : new Color4(0, 0, 0, 0.12f));
                    dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(ix, iy, drawSize, drawSize), 7f, 7f), fallbackBg);
                }

                // Active / Open window luminous indicator pill at bottom
                float indW = win.IsActive ? 16f : 6f;
                float indH = 2.8f;
                float indX = sx + (slotW - indW) * 0.5f;
                float indY = h - 6.2f;
                var indColor = win.IsActive
                    ? accent
                    : new Color4(primary.R, primary.G, primary.B, win.IsMinimized ? 0.30f : 0.58f);

                using var indBrush = dc.CreateSolidColorBrush(indColor);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(indX, indY, indW, indH), indH * 0.5f, indH * 0.5f), indBrush);
            }
        });
    }

    private void RedrawRightCapsule()
    {
        bool narrow = _barWidthDip < 1150f || _monitor.IsPortrait;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var hoverFill = _theme.IsDark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(1f, 1f, 1f, 0.42f);

        DateTime now = DateTime.Now;
        var frCulture = CultureInfo.GetCultureInfo("fr-FR");
        string timeText = now.ToString("HH:mm", frCulture);
        string dateText = frCulture.TextInfo.ToTitleCase(now.ToString("ddd d MMM", frCulture));

        _rightCapsule.Redraw((dc, w, h) =>
        {
            float pad = _theme.Layout.HorizontalPadding;
            float themeBtnW = _settings.IsCompactMode ? 30f : 34f;
            float cy = h * 0.5f;

            // Theme toggle icon button (Moon for Dark, Sun for Light)
            bool themeHovered = _hoveredZoneId == "theme";
            if (themeHovered)
            {
                using var hBrush = dc.CreateSolidColorBrush(hoverFill);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(pad, 6f, themeBtnW, h - 12f), (h - 12f) * 0.5f, (h - 12f) * 0.5f), hBrush);
            }

            float icx = pad + themeBtnW * 0.5f;
            using (var iconBrush = dc.CreateSolidColorBrush(themeHovered ? accent : primary))
            {
                if (_theme.IsDark)
                {
                    // Crescent moon ring
                    dc.DrawEllipse(new Ellipse(new Vector2(icx, cy), 6.2f, 6.2f), iconBrush, 1.5f);
                    dc.FillEllipse(new Ellipse(new Vector2(icx - 1.5f, cy), 2.5f, 2.5f), iconBrush);
                }
                else
                {
                    // Crisp sun
                    dc.FillEllipse(new Ellipse(new Vector2(icx, cy), 4.0f, 4.0f), iconBrush);
                    for (int a = 0; a < 8; a++)
                    {
                        float rad = a * MathF.PI / 4f;
                        dc.DrawLine(
                            new Vector2(icx + MathF.Cos(rad) * 6.0f, cy + MathF.Sin(rad) * 6.0f),
                            new Vector2(icx + MathF.Cos(rad) * 8.0f, cy + MathF.Sin(rad) * 8.0f),
                            iconBrush, 1.3f);
                    }
                }
            }

            // Subtle glass divider
            float divX = pad + themeBtnW + 4.5f;
            using (var divBrush = dc.CreateSolidColorBrush(new Color4(primary.R, primary.G, primary.B, 0.16f)))
            {
                dc.DrawLine(new Vector2(divX, 12f), new Vector2(divX, h - 12f), divBrush, 1f);
            }

            // Live Clock & Date
            float clockX = pad + themeBtnW + 10f;
            float clockW = w - clockX - pad;

            using var primaryBrush = dc.CreateSolidColorBrush(primary);
            using var secondaryBrush = dc.CreateSolidColorBrush(secondary);

            if (narrow || _settings.IsCompactMode)
            {
                dc.DrawText(timeText, _clockTextFormat, new Rect(clockX, 0, clockW, h), primaryBrush);
            }
            else
            {
                dc.DrawText(timeText, _clockTextFormat, new Rect(clockX, 5f, clockW, h * 0.48f), primaryBrush);
                dc.DrawText(dateText, _dateTextFormat, new Rect(clockX, h * 0.46f, clockW, h * 0.42f), secondaryBrush);
            }
        });
    }

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_MOUSEACTIVATE:
                // CRITICAL for Gaming & Focus: never steal focus from games or active apps!
                return HostWin32.MA_NOACTIVATE;

            case HostWin32.WM_TIMER when (nuint)wParam == HitTestTimerId:
                UpdateClickThroughAndHoverFromCursor();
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

            case HostWin32.WM_DPICHANGED:
                int newDpi = (int)(wParam & 0xFFFF);
                if (newDpi >= 96)
                {
                    _dpiScale = newDpi / 96f;
                    RepositionWindow();
                    LayoutAndRender(animateCenter: false);
                }
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateClickThroughAndHoverFromCursor()
    {
        if (!HostWin32.GetCursorPos(out var pt))
            return;

        HostWin32.ScreenToClient(Hwnd, ref pt);
        float xDip = pt.X / _dpiScale;
        float yDip = pt.Y / _dpiScale;

        bool overCapsule =
            _leftCapsule.ContainsDip(xDip, yDip) ||
            _centerCapsule.ContainsDip(xDip, yDip) ||
            _rightCapsule.ContainsDip(xDip, yDip);

        if (overCapsule && _isClickThrough)
        {
            SetClickThrough(false);
        }
        else if (!overCapsule && !_isClickThrough)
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

        int capsuleIdx = _leftCapsule.ContainsDip(xDip, yDip) ? 0
            : _centerCapsule.ContainsDip(xDip, yDip) ? 1
            : _rightCapsule.ContainsDip(xDip, yDip) ? 2 : -1;

        if (capsuleIdx != _hoveredCapsuleIndex)
        {
            if (_settings.EnableAnimations)
            {
                if (_hoveredCapsuleIndex == 0) _leftCapsule.AnimateHoverLift(false);
                if (_hoveredCapsuleIndex == 1) _centerCapsule.AnimateHoverLift(false);
                if (_hoveredCapsuleIndex == 2) _rightCapsule.AnimateHoverLift(false);

                if (capsuleIdx == 0) _leftCapsule.AnimateHoverLift(true);
                if (capsuleIdx == 1) _centerCapsule.AnimateHoverLift(true);
                if (capsuleIdx == 2) _rightCapsule.AnimateHoverLift(true);
            }
            _hoveredCapsuleIndex = capsuleIdx;
        }

        string? hitId = FindZoneAt(xDip, yDip)?.Id;
        if (hitId != _hoveredZoneId)
        {
            _hoveredZoneId = hitId;
            RedrawLeftCapsule();
            RedrawCenterCapsule(_centerZones.Count);
            RedrawRightCapsule();
        }
    }

    private void ClearHover()
    {
        if (_hoveredCapsuleIndex != -1 && _settings.EnableAnimations)
        {
            if (_hoveredCapsuleIndex == 0) _leftCapsule.AnimateHoverLift(false);
            if (_hoveredCapsuleIndex == 1) _centerCapsule.AnimateHoverLift(false);
            if (_hoveredCapsuleIndex == 2) _rightCapsule.AnimateHoverLift(false);
        }
        _hoveredCapsuleIndex = -1;

        if (_hoveredZoneId is not null)
        {
            _hoveredZoneId = null;
            RedrawLeftCapsule();
            RedrawCenterCapsule(_centerZones.Count);
            RedrawRightCapsule();
        }
    }

    private HitZone? FindZoneAt(float xDip, float yDip)
    {
        foreach (var z in _leftZones)
            if (xDip >= z.X && xDip <= z.X + z.W && yDip >= z.Y && yDip <= z.Y + z.H) return z;
        foreach (var z in _centerZones)
            if (xDip >= z.X && xDip <= z.X + z.W && yDip >= z.Y && yDip <= z.Y + z.H) return z;
        foreach (var z in _rightZones)
            if (xDip >= z.X && xDip <= z.X + z.W && yDip >= z.Y && yDip <= z.Y + z.H) return z;
        return null;
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        float xDip = clientX / _dpiScale;
        float yDip = clientY / _dpiScale;
        HitZone? zone = FindZoneAt(xDip, yDip);
        if (zone is null)
            return;

        if (zone.Value.Id == "start")
        {
            ShellActions.OpenStartMenu();
        }
        else if (zone.Value.Id == "search")
        {
            ShellActions.OpenWindowsSearch();
        }
        else if (zone.Value.Id == "theme")
        {
            _onToggleTheme();
        }
        else if (zone.Value.TargetHwnd != 0)
        {
            WindowTracker.ActivateOrToggleMinimize(zone.Value.TargetHwnd);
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
                ? "Passer au thème Liquid Glass Clair"
                : "Passer au thème Liquid Glass Sombre";

            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdToggleTheme, themeLabel);
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.IsCompactMode ? HostWin32.MF_CHECKED : 0), CmdToggleCompact, "Mode Compact");
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING | (_settings.FilterWindowsByMonitor ? HostWin32.MF_CHECKED : 0), CmdToggleFilterByMonitor, "Filtrer les apps par écran");
            HostWin32.AppendMenuW(menu, HostWin32.MF_SEPARATOR, 0, null);
            HostWin32.AppendMenuW(menu, HostWin32.MF_STRING, CmdReloadMonitors, $"Recharger les écrans ({_monitor.FriendlyName} · {_monitor.Bounds.Width}×{_monitor.Bounds.Height} · {(int)(_dpiScale * 100)}%)");
            HostWin32.AppendMenuW(menu, HostWin32.MF_SEPARATOR, 0, null);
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
                case CmdReloadMonitors: _onReloadMonitors(); break;
                case CmdQuit: _onQuit(); break;
            }
        }
        finally
        {
            HostWin32.DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        HostWin32.KillTimer(Hwnd, HitTestTimerId);
        _leftCapsule.Dispose();
        _centerCapsule.Dispose();
        _rightCapsule.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _clockTextFormat.Dispose();
        _dateTextFormat.Dispose();
        _labelTextFormat.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
