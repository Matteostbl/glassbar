using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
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

internal enum NetworkPopupView
{
    Compact,
    WifiList,
    Details
}

/// <summary>
/// Frosted Liquid Glass Network &amp; Wi-Fi Control — exact visual sibling of GlassAudioWindow &amp; GlassBrightnessWindow:
/// - Clickable current network title above the pill -> opens available Wi-Fi networks &amp; quick switcher
/// - Nested silky Frosted Glass status pill showing live Ethernet link speed or Wi-Fi signal strength + local IP
/// - Right-click (on pill or navbar network icon) -> opens Network Details &amp; quick Windows Network/Wi-Fi/Bluetooth shortcuts
/// </summary>
internal sealed class GlassNetworkWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float CardW = 308f;
    private const float OuterPillH = 54f;
    private const float HeaderH = 30f;

    private readonly MonitorDescriptor _monitor;
    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly NetworkStatusProvider _networkProvider;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private NetworkPopupView _view;
    private NetworkDetailedStatus _status;
    private List<WifiNetworkEntry> _wifiNetworks = [];
    private bool _isScanningWifi;

    private float _cardH;
    private RectangleF _titleRect;
    private RectangleF _mainPillRect;
    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _clickHits = [];
    private string? _hoveredId;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _mainStatFont;
    private readonly IDWriteTextFormat _rowFont;
    private readonly IDWriteTextFormat _subFont;

    public nint Hwnd { get; }

    public GlassNetworkWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        NetworkStatusProvider networkProvider,
        Action onClosed,
        NetworkPopupView initialView = NetworkPopupView.Compact)
    {
        _monitor = monitor;
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _networkProvider = networkProvider;
        _onClosed = onClosed;
        _view = initialView;

        _status = _networkProvider.GetDetailedStatus();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _titleFont = MakeFmt(dw, font, FontWeight.SemiBold, 12.2f);
        _mainStatFont = MakeFmt(dw, font, FontWeight.SemiBold, 14.2f);
        _rowFont = MakeFmt(dw, font, FontWeight.Medium, 12.0f);
        _subFont = MakeFmt(dw, font, FontWeight.Normal, 10.6f);

        _cardH = ComputeCardHeight();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarNetwork", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassNetworkWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.22f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        ApplyCardBounds(animate: false);

        Redraw();
        _card.PlayEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);

        if (_view == NetworkPopupView.WifiList)
            StartWifiScanAsync();
    }

    private static IDWriteTextFormat MakeFmt(IDWriteFactory dw, string font, FontWeight w, float size)
    {
        var f = dw.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    private float ComputeCardHeight()
    {
        float baseH = 12f + HeaderH + 6f + OuterPillH + 12f;
        if (_view == NetworkPopupView.WifiList)
        {
            int rows = _isScanningWifi ? 1 : Math.Max(1, Math.Min(_wifiNetworks.Count, 6));
            return baseH + 14f + rows * 30f + 42f;
        }
        if (_view == NetworkPopupView.Details)
        {
            return baseH + 132f;
        }
        return baseH;
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx(float cardH)
    {
        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((cardH + PadDip * 2f) * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int idealX = _anchorX - winW / 2;
        int idealY = _anchorY - winH + padPx;
        int winX = Math.Clamp(idealX, _monitor.Bounds.Left - padPx, _monitor.Bounds.Right - winW + padPx);
        int winY = Math.Clamp(idealY, _monitor.Bounds.Top - padPx, _monitor.Bounds.Bottom - winH + padPx);
        return (winX, winY, winW, winH);
    }

    private void ApplyCardBounds(bool animate)
    {
        _cardH = ComputeCardHeight();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);
        HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH, HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);

        float radius = _view == NetworkPopupView.Compact ? 26f : 22f;
        _card.SetBounds(PadDip, PadDip, CardW, _cardH, radius, _dpiScale, animatePosition: animate);
    }

    private void SwitchView(NetworkPopupView next)
    {
        _view = next;
        _status = _networkProvider.GetDetailedStatus();
        if (_view == NetworkPopupView.WifiList)
            StartWifiScanAsync();

        ApplyCardBounds(animate: false);
        Redraw();
    }

    private void StartWifiScanAsync()
    {
        _isScanningWifi = true;
        _ = Task.Run(() =>
        {
            var nets = _networkProvider.ScanWifiNetworks();
            _wifiNetworks = nets;
            _isScanningWifi = false;
        });
    }

    public void RefreshIfNeeded()
    {
        if (_disposed) return;
        if (_view == NetworkPopupView.WifiList && !_isScanningWifi)
        {
            float targetH = ComputeCardHeight();
            if (MathF.Abs(targetH - _cardH) > 1f)
                ApplyCardBounds(animate: false);
            Redraw();
        }
    }

    private void Redraw()
    {
        if (_disposed) return;

        _clickHits.Clear();

        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.97f, 0.98f, 1.00f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.84f, 0.86f, 0.90f, 0.68f) : new Color4(0.22f, 0.25f, 0.30f, 0.62f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var macGreen = new Color4(0.20f, 0.86f, 0.46f, 1f);
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);

        _card.Redraw((dc, w, h) =>
        {
            // 1. Clickable Network Title Header right above the Frosted Pill
            _titleRect = new RectangleF(14f, 10f, w - 28f, HeaderH);
            _clickHits.Add(("net_title", _titleRect, () =>
            {
                SwitchView(_view == NetworkPopupView.WifiList ? NetworkPopupView.Compact : NetworkPopupView.WifiList);
            }));

            bool titleHov = _hoveredId == "net_title";
            if (titleHov || _view == NetworkPopupView.WifiList)
            {
                using var tBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.06f));
                dc.FillRoundedRectangle(new RoundedRectangle(_titleRect, 10f, 10f), tBg);
            }

            using var pBrush = dc.CreateSolidColorBrush(primary);
            using var sBrush = dc.CreateSolidColorBrush(secondary);
            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

            string headerLabel = _status.IsConnected
                ? $"{Truncate(_status.DisplayName, 24)} · {(_status.Kind == NetworkKind.Ethernet ? "Ethernet" : "Wi-Fi")}"
                : "Hors ligne · Réseau";
            string chevron = _view == NetworkPopupView.WifiList ? " ⌃" : " ⌄";

            _titleFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(headerLabel + chevron, _titleFont,
                new Vortice.Mathematics.Rect(_titleRect.X + 8f, _titleRect.Y, _titleRect.Width - 16f, _titleRect.Height), pBrush);

            // 2. Silky Frosted Nested Status Pill (exact visual sibling of Audio & Brightness!)
            float pillY = 12f + HeaderH + 4f;
            _mainPillRect = new RectangleF(12f, pillY, w - 24f, OuterPillH);
            _clickHits.Add(("net_pill", _mainPillRect, () =>
            {
                SwitchView(_view == NetworkPopupView.WifiList ? NetworkPopupView.Compact : NetworkPopupView.WifiList);
            }));

            DrawFrostedNetworkPill(dc, _mainPillRect, dark, primary, secondary, macGreen, macRed);

            // 3. Expanded Content: Wi-Fi Networks Picker OR Network Details & Tools
            float extraY = _mainPillRect.Bottom + 10f;
            if (_view == NetworkPopupView.WifiList)
                DrawWifiListSection(dc, w, extraY, dark, primary, secondary, macBlue, whiteBrush);
            else if (_view == NetworkPopupView.Details)
                DrawNetworkDetailsSection(dc, w, extraY, dark, primary, secondary, macBlue, whiteBrush);
        });
    }

    private void DrawFrostedNetworkPill(
        ID2D1DeviceContext dc, RectangleF outer, bool dark,
        Color4 primary, Color4 secondary, Color4 macGreen, Color4 macRed)
    {
        float outerR = outer.Height * 0.5f;
        float fraction = _status.IsConnected ? Math.Clamp(_status.StrengthPercent / 100f, 0.15f, 1f) : 0f;

        // Outer Frosted Pill Track
        GradientStop[] trackStops =
        [
            new GradientStop(0.0f, dark ? new Color4(0.08f, 0.09f, 0.11f, 0.34f) : new Color4(0f, 0f, 0f, 0.12f)),
            new GradientStop(0.55f, dark ? new Color4(0.65f, 0.68f, 0.72f, 0.18f) : new Color4(0f, 0f, 0f, 0.07f)),
            new GradientStop(1.0f, dark ? new Color4(0.28f, 0.30f, 0.34f, 0.26f) : new Color4(0f, 0f, 0f, 0.10f))
        ];
        using (var tCol = dc.CreateGradientStopCollection(trackStops))
        using (var tBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(outer.X, outer.Y), new Vector2(outer.Right, outer.Bottom)), tCol))
        {
            dc.FillRoundedRectangle(new RoundedRectangle(outer, outerR, outerR), tBrush);
        }

        using (var oRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.30f) : new Color4(0f, 0f, 0f, 0.15f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(outer, outerR, outerR), oRim, 0.95f);

        // Nested Inner Silky Frosted Glass Pill
        float inset = 3.5f;
        float innerH = outer.Height - inset * 2f;
        float innerR = innerH * 0.5f;
        float minInnerW = 136f;
        float maxInnerW = outer.Width - inset * 2f;
        float innerW = minInnerW + (maxInnerW - minInnerW) * fraction;
        var innerRect = new RectangleF(outer.X + inset, outer.Y + inset, innerW, innerH);

        GradientStop[] fillStops =
        [
            new GradientStop(0.00f, dark ? new Color4(0.92f, 0.94f, 0.97f, 0.22f) : new Color4(1f, 1f, 1f, 0.84f)),
            new GradientStop(0.48f, dark ? new Color4(0.84f, 0.86f, 0.90f, 0.13f) : new Color4(0.95f, 0.97f, 1f, 0.72f)),
            new GradientStop(1.00f, dark ? new Color4(0.88f, 0.90f, 0.94f, 0.17f) : new Color4(0.96f, 0.98f, 1f, 0.78f))
        ];
        using (var fCol = dc.CreateGradientStopCollection(fillStops))
        using (var fBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(innerRect.X, innerRect.Y), new Vector2(innerRect.X + innerW * 0.25f, innerRect.Bottom)), fCol))
        {
            dc.FillRoundedRectangle(new RoundedRectangle(innerRect, innerR, innerR), fBrush);
        }

        GradientStop[] innerRimStops =
        [
            new GradientStop(0.00f, new Color4(1f, 1f, 1f, dark ? 0.50f : 0.78f)),
            new GradientStop(0.50f, new Color4(1f, 1f, 1f, dark ? 0.24f : 0.45f)),
            new GradientStop(1.00f, new Color4(1f, 1f, 1f, dark ? 0.38f : 0.62f))
        ];
        using (var irCol = dc.CreateGradientStopCollection(innerRimStops))
        using (var irBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(innerRect.X, innerRect.Y), new Vector2(innerRect.Right, innerRect.Bottom)), irCol))
        {
            dc.DrawRoundedRectangle(new RoundedRectangle(innerRect, innerR, innerR), irBrush, 1.05f);
        }

        // Crisp Wi-Fi / Ethernet Icon + Speed/Signal inside left of pill
        using var fgBrush = dc.CreateSolidColorBrush(_status.IsConnected ? primary : macRed);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        float icx = innerRect.X + 24f;
        float icy = innerRect.Y + innerH * 0.5f;
        DrawNetworkGlyph(dc, icx, icy, _status.Kind, fgBrush);

        _mainStatFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(_status.SpeedOrSignalLabel, _mainStatFont,
            new Vortice.Mathematics.Rect(icx + 17f, innerRect.Y, 110f, innerH), fgBrush);

        // Right side: local IP + subtle status dot
        if (_status.IsConnected && _status.LocalIp != "—")
        {
            using var dotB = dc.CreateSolidColorBrush(macGreen);
            dc.FillEllipse(new Ellipse(new Vector2(outer.Right - 18f, icy), 3.2f, 3.2f), dotB);

            _subFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText(_status.LocalIp, _subFont,
                new Vortice.Mathematics.Rect(outer.Right - 118f, innerRect.Y, 92f, innerH), sBrush);
        }
    }

    private void DrawNetworkGlyph(ID2D1DeviceContext dc, float cx, float cy, NetworkKind kind, ID2D1Brush brush)
    {
        if (kind == NetworkKind.Ethernet)
        {
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.5f, cy - 6.0f, 15f, 9.6f), 2.0f, 2.0f), brush, 1.5f);
            dc.DrawLine(new Vector2(cx - 4.0f, cy + 6.4f), new Vector2(cx + 4.0f, cy + 6.4f), brush, 1.55f);
            dc.DrawLine(new Vector2(cx, cy + 3.6f), new Vector2(cx, cy + 6.4f), brush, 1.55f);
        }
        else
        {
            // Clean 3-arc Wi-Fi signal icon
            dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 4.8f), 1.6f, 1.6f), brush);
            DrawWifiArc(dc, cx, cy + 4.8f, 4.8f, brush, 1.5f);
            DrawWifiArc(dc, cx, cy + 4.8f, 8.6f, brush, 1.5f);
            DrawWifiArc(dc, cx, cy + 4.8f, 12.2f, brush, 1.5f);
        }
    }

    private void DrawWifiArc(ID2D1DeviceContext dc, float cx, float cy, float radius, ID2D1Brush brush, float stroke)
    {
        float ang = MathF.PI * 0.27f;
        var start = new Vector2(cx - MathF.Sin(ang) * radius, cy - MathF.Cos(ang) * radius);
        var end = new Vector2(cx + MathF.Sin(ang) * radius, cy - MathF.Cos(ang) * radius);
        using var geo = _d2d.D2DFactory.CreatePathGeometry();
        using (var sink = geo.Open())
        {
            sink.BeginFigure(start, FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = end,
                Size = new Vortice.Mathematics.Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = ArcSize.Small
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }
        dc.DrawGeometry(geo, brush, stroke);
    }

    private void DrawWifiListSection(
        ID2D1DeviceContext dc, float w, float startY, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, ID2D1Brush whiteBrush)
    {
        using var sep = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f));
        dc.DrawLine(new Vector2(16f, startY), new Vector2(w - 16f, startY), sep, 0.85f);

        float y = startY + 8f;
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var blueSel = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.84f : 0.90f));

        if (_isScanningWifi)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Recherche des réseaux Wi-Fi…", _subFont, new Vortice.Mathematics.Rect(14f, y, w - 28f, 26f), sBrush);
            y += 30f;
        }
        else if (_wifiNetworks.Count == 0)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(_status.HasWifiAdapter ? "Aucun réseau Wi-Fi détecté" : "Connexion filaire (Ethernet actif)",
                _subFont, new Vortice.Mathematics.Rect(14f, y, w - 28f, 26f), sBrush);
            y += 30f;
        }
        else
        {
            int maxShow = Math.Min(_wifiNetworks.Count, 6);
            for (int i = 0; i < maxShow; i++)
            {
                var net = _wifiNetworks[i];
                var rect = new RectangleF(10f, y, w - 20f, 28f);
                string id = $"wifi_{i}";
                string ssid = net.Ssid;

                _clickHits.Add((id, rect, () =>
                {
                    if (!_networkProvider.TryConnectWifiProfile(ssid))
                        ShellActions.OpenSettingsUri("ms-settings:network-wifi");
                    Close();
                }));

                bool hov = _hoveredId == id;
                if (hov) dc.FillRoundedRectangle(new RoundedRectangle(rect, 8f, 8f), blueSel);

                if (net.IsConnected)
                {
                    float cx = rect.X + 12f;
                    float cy = rect.Y + rect.Height * 0.5f;
                    var chk = hov ? whiteBrush : pBrush;
                    dc.DrawLine(new Vector2(cx - 3.6f, cy), new Vector2(cx - 0.8f, cy + 2.8f), chk, 1.6f);
                    dc.DrawLine(new Vector2(cx - 0.8f, cy + 2.8f), new Vector2(cx + 4.0f, cy - 3.0f), chk, 1.6f);
                }

                _rowFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(Truncate(net.Ssid, 24), _rowFont,
                    new Vortice.Mathematics.Rect(rect.X + 26f, rect.Y, rect.Width - 76f, rect.Height),
                    hov ? whiteBrush : pBrush);

                _subFont.TextAlignment = TextAlignment.Trailing;
                dc.DrawText($"{net.SignalPercent}%", _subFont,
                    new Vortice.Mathematics.Rect(rect.Right - 46f, rect.Y, 36f, rect.Height),
                    hov ? whiteBrush : sBrush);

                y += 30f;
            }
        }

        // Bottom quick shortcut to Windows Network & Wi-Fi Settings
        var btnRect = new RectangleF(14f, y + 6f, w - 28f, 28f);
        _clickHits.Add(("open_win_wifi", btnRect, () =>
        {
            Close();
            ShellActions.OpenSettingsUri(_status.Kind == NetworkKind.Ethernet ? "ms-settings:network-ethernet" : "ms-settings:network-wifi");
        }));

        bool bHov = _hoveredId == "open_win_wifi";
        using (var bg = dc.CreateSolidColorBrush(bHov
            ? new Color4(macBlue.R, macBlue.G, macBlue.B, 0.84f)
            : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f))))
            dc.FillRoundedRectangle(new RoundedRectangle(btnRect, 8.5f, 8.5f), bg);

        _rowFont.TextAlignment = TextAlignment.Center;
        dc.DrawText("Paramètres Réseau & Wi-Fi…", _rowFont,
            new Vortice.Mathematics.Rect(btnRect.X, btnRect.Y, btnRect.Width, btnRect.Height),
            bHov ? whiteBrush : pBrush);
    }

    private void DrawNetworkDetailsSection(
        ID2D1DeviceContext dc, float w, float startY, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, ID2D1Brush whiteBrush)
    {
        using var sep = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f));
        dc.DrawLine(new Vector2(16f, startY), new Vector2(w - 16f, startY), sep, 0.85f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        float y = startY + 8f;
        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Adaptateur", _subFont, new Vortice.Mathematics.Rect(16f, y, 80f, 18f), sBrush);
        _subFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(Truncate(_status.AdapterDescription, 28), _subFont, new Vortice.Mathematics.Rect(98f, y, w - 114f, 18f), pBrush);

        y += 20f;
        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Adresse IPv4", _subFont, new Vortice.Mathematics.Rect(16f, y, 90f, 18f), sBrush);
        _subFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(_status.LocalIp, _subFont, new Vortice.Mathematics.Rect(110f, y, w - 126f, 18f), pBrush);

        y += 28f;
        (string Id, string Label, string Uri)[] actions =
        [
            ("det_wifi", "Wi-Fi", "ms-settings:network-wifi"),
            ("det_eth", "Réseau", "ms-settings:network-status"),
            ("det_bt", "Bluetooth", "ms-settings:bluetooth")
        ];

        float btnGap = 8f;
        float btnW = (w - 28f - btnGap * 2f) / 3f;
        for (int i = 0; i < actions.Length; i++)
        {
            var act = actions[i];
            var rect = new RectangleF(14f + i * (btnW + btnGap), y, btnW, 30f);
            string uri = act.Uri;
            _clickHits.Add((act.Id, rect, () => { Close(); ShellActions.OpenSettingsUri(uri); }));

            bool hov = _hoveredId == act.Id;
            using var bg = dc.CreateSolidColorBrush(hov
                ? new Color4(macBlue.R, macBlue.G, macBlue.B, 0.86f)
                : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f)));
            dc.FillRoundedRectangle(new RoundedRectangle(rect, 8.5f, 8.5f), bg);

            _rowFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(act.Label, _rowFont, new Vortice.Mathematics.Rect(rect.X, rect.Y, rect.Width, rect.Height), hov ? whiteBrush : pBrush);
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                    Close();
                return 0;

            case HostWin32.WM_KEYDOWN when (int)wParam == HostWin32.VK_ESCAPE:
                Close();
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
                if (_hoveredId is not null)
                {
                    _hoveredId = null;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONUP:
            {
                int ux = (short)(lParam & 0xFFFF);
                int uy = (short)((lParam >> 16) & 0xFFFF);
                float lx = ux / _dpiScale - PadDip;
                float ly = uy / _dpiScale - PadDip;
                foreach (var hit in _clickHits)
                {
                    if (hit.Rect.Contains(lx, ly))
                    {
                        hit.OnClick();
                        return 0;
                    }
                }
                return 0;
            }

            case HostWin32.WM_RBUTTONUP:
                SwitchView(_view == NetworkPopupView.Details ? NetworkPopupView.Compact : NetworkPopupView.Details);
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        string? next = null;
        foreach (var hit in _clickHits)
        {
            if (hit.Rect.Contains(lx, ly))
            {
                next = hit.Id;
                break;
            }
        }

        if (next != _hoveredId)
        {
            _hoveredId = next;
            Redraw();
        }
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
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _titleFont.Dispose();
        _mainStatFont.Dispose();
        _rowFont.Dispose();
        _subFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
