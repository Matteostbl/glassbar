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

internal enum BrightnessPopupView
{
    Compact,
    MonitorPicker,
    AllMonitorsMixer
}

/// <summary>
/// Frosted Liquid Glass Brightness Control — exact visual sibling of GlassAudioWindow:
/// - Clickable active monitor title above the pill -> switch monitor or sync all monitors
/// - Nested silky Frosted Glass full-pill brightness slider (real hardware DDC/CI) with Sun icon &amp; numeric value
/// - Right-click (on pill or navbar sun icon) -> opens Multi-Monitor Brightness Mixer for all 3 displays
/// </summary>
internal sealed class GlassBrightnessWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float CardW = 308f;
    private const float OuterPillH = 54f;
    private const float HeaderH = 30f;

    private readonly MonitorDescriptor _anchorMonitor;
    private readonly IReadOnlyList<MonitorDescriptor> _allMonitors;
    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly MonitorBrightnessProvider _brightnessProvider;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private BrightnessPopupView _view;
    private nint _selectedMonitorHandle; // 0 = All Monitors synced!
    private readonly Dictionary<nint, int> _levels = [];

    private float _cardH;
    private RectangleF _titleRect;
    private RectangleF _mainPillRect;
    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _clickHits = [];
    private readonly List<(nint Handle, RectangleF PillRect)> _mixerHits = [];

    private nint? _draggingHandle; // null = none, 0 = all synced, else monitor handle
    private RectangleF _draggingTrackRect;
    private string? _hoveredId;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _numFont;
    private readonly IDWriteTextFormat _rowFont;
    private readonly IDWriteTextFormat _subFont;

    public nint Hwnd { get; }

    public GlassBrightnessWindow(
        string windowClassName,
        MonitorDescriptor anchorMonitor,
        IReadOnlyList<MonitorDescriptor> allMonitors,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        MonitorBrightnessProvider brightnessProvider,
        Action onClosed,
        BrightnessPopupView initialView = BrightnessPopupView.Compact)
    {
        _anchorMonitor = anchorMonitor;
        _allMonitors = allMonitors;
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = anchorMonitor.ScaleFactor;
        _brightnessProvider = brightnessProvider;
        _onClosed = onClosed;
        _view = initialView;
        _selectedMonitorHandle = anchorMonitor.Handle;

        foreach (var m in _allMonitors)
            _levels[m.Handle] = _brightnessProvider.GetBrightness(m.Handle);

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _titleFont = MakeFmt(dw, font, FontWeight.SemiBold, 12.2f);
        _numFont = MakeFmt(dw, font, FontWeight.SemiBold, 15.5f);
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
            exStyle, windowClassName, "GlassBarBrightness", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassBrightnessWindow.");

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
        if (_view == BrightnessPopupView.MonitorPicker)
        {
            int rows = _allMonitors.Count + (_allMonitors.Count > 1 ? 1 : 0);
            return baseH + 12f + rows * 30f + 8f;
        }
        if (_view == BrightnessPopupView.AllMonitorsMixer)
        {
            return baseH + 28f + _allMonitors.Count * 52f + 10f;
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
        int winX = Math.Clamp(idealX, _anchorMonitor.Bounds.Left - padPx, _anchorMonitor.Bounds.Right - winW + padPx);
        int winY = Math.Clamp(idealY, _anchorMonitor.Bounds.Top - padPx, _anchorMonitor.Bounds.Bottom - winH + padPx);
        return (winX, winY, winW, winH);
    }

    private void ApplyCardBounds(bool animate)
    {
        _cardH = ComputeCardHeight();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);
        HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH, HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);

        float radius = _view == BrightnessPopupView.Compact ? 26f : 22f;
        _card.SetBounds(PadDip, PadDip, CardW, _cardH, radius, _dpiScale, animatePosition: animate);
    }

    private void SwitchView(BrightnessPopupView next)
    {
        _view = next;
        ApplyCardBounds(animate: false);
        Redraw();
    }

    private int GetSelectedLevel()
    {
        if (_selectedMonitorHandle == 0)
            return _levels.Count > 0 ? (int)MathF.Round((float)_levels.Values.Average()) : 70;
        return _levels.TryGetValue(_selectedMonitorHandle, out int v) ? v : 70;
    }

    private string GetMonitorDisplayLabel(MonitorDescriptor m, int index) =>
        m.IsPrimary ? $"Écran principal ({m.Bounds.Width}×{m.Bounds.Height})"
                    : $"Écran {index + 1} ({m.Bounds.Width}×{m.Bounds.Height})";

    private string GetCurrentHeaderTitle()
    {
        if (_selectedMonitorHandle == 0)
            return $"Tous les écrans ({_allMonitors.Count})";

        for (int i = 0; i < _allMonitors.Count; i++)
        {
            if (_allMonitors[i].Handle == _selectedMonitorHandle)
                return GetMonitorDisplayLabel(_allMonitors[i], i);
        }
        return "Luminosité";
    }

    private void Redraw()
    {
        if (_disposed) return;

        _clickHits.Clear();
        _mixerHits.Clear();

        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.97f, 0.98f, 1.00f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.84f, 0.86f, 0.90f, 0.68f) : new Color4(0.22f, 0.25f, 0.30f, 0.62f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);

        _card.Redraw((dc, w, h) =>
        {
            // 1. Clickable Monitor Title Header above the Frosted Brightness Pill
            _titleRect = new RectangleF(14f, 10f, w - 28f, HeaderH);
            _clickHits.Add(("mon_title", _titleRect, () =>
            {
                SwitchView(_view == BrightnessPopupView.MonitorPicker ? BrightnessPopupView.Compact : BrightnessPopupView.MonitorPicker);
            }));

            bool titleHov = _hoveredId == "mon_title";
            if (titleHov || _view == BrightnessPopupView.MonitorPicker)
            {
                using var tBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.06f));
                dc.FillRoundedRectangle(new RoundedRectangle(_titleRect, 10f, 10f), tBg);
            }

            using var pBrush = dc.CreateSolidColorBrush(primary);
            using var sBrush = dc.CreateSolidColorBrush(secondary);
            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

            string titleText = GetCurrentHeaderTitle() + (_view == BrightnessPopupView.MonitorPicker ? " ⌃" : " ⌄");
            _titleFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(titleText, _titleFont,
                new Vortice.Mathematics.Rect(_titleRect.X + 8f, _titleRect.Y, _titleRect.Width - 16f, _titleRect.Height), pBrush);

            // 2. Silky Frosted Nested Brightness Pill (identical aesthetic to GlassAudioWindow!)
            float pillY = 12f + HeaderH + 4f;
            _mainPillRect = new RectangleF(12f, pillY, w - 24f, OuterPillH);
            int curLevel = GetSelectedLevel();
            DrawFrostedBrightnessPill(dc, _mainPillRect, curLevel, isMini: false, dark, primary);

            // 3. Expanded View: Monitor Picker OR All-Monitors Brightness Mixer
            float extraY = _mainPillRect.Bottom + 10f;
            if (_view == BrightnessPopupView.MonitorPicker)
                DrawMonitorPickerList(dc, w, extraY, dark, primary, macBlue, whiteBrush);
            else if (_view == BrightnessPopupView.AllMonitorsMixer)
                DrawAllMonitorsMixer(dc, w, extraY, dark, primary, secondary);
        });
    }

    private void DrawFrostedBrightnessPill(ID2D1DeviceContext dc, RectangleF outer, int percent, bool isMini, bool dark, Color4 primary)
    {
        float outerR = outer.Height * 0.5f;
        float fraction = Math.Clamp(percent / 100f, 0f, 1f);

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

        // Nested Inner Silky Frosted Glass Pill (zero glowing orb!)
        float inset = isMini ? 2.5f : 3.5f;
        float innerH = outer.Height - inset * 2f;
        float innerR = innerH * 0.5f;
        float minInnerW = isMini ? 56f : 92f;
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
            dc.DrawRoundedRectangle(new RoundedRectangle(innerRect, innerR, innerR), irBrush, isMini ? 0.9f : 1.05f);
        }

        // Crisp 8-ray Sun Icon + Numeric Brightness inside the left of the inner pill
        using var fgBrush = dc.CreateSolidColorBrush(primary);
        float scx = innerRect.X + (isMini ? 15f : 23f);
        float scy = innerRect.Y + innerH * 0.5f;
        float s = isMini ? 0.76f : 1.0f;

        dc.DrawEllipse(new Ellipse(new Vector2(scx, scy), 3.6f * s, 3.6f * s), fgBrush, 1.5f * s);
        for (int i = 0; i < 8; i++)
        {
            float rad = i * MathF.PI / 4f;
            dc.DrawLine(
                new Vector2(scx + MathF.Cos(rad) * 5.8f * s, scy + MathF.Sin(rad) * 5.8f * s),
                new Vector2(scx + MathF.Cos(rad) * 7.9f * s, scy + MathF.Sin(rad) * 7.9f * s),
                fgBrush, 1.45f * s);
        }

        var numFmt = isMini ? _rowFont : _numFont;
        numFmt.TextAlignment = TextAlignment.Leading;
        dc.DrawText($"{percent}", numFmt, new Vortice.Mathematics.Rect(scx + (isMini ? 13f : 19f), innerRect.Y, 44f, innerH), fgBrush);
    }

    private void DrawMonitorPickerList(
        ID2D1DeviceContext dc, float w, float startY, bool dark,
        Color4 primary, Color4 macBlue, ID2D1Brush whiteBrush)
    {
        using var sep = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f));
        dc.DrawLine(new Vector2(16f, startY), new Vector2(w - 16f, startY), sep, 0.85f);

        float y = startY + 7f;
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var blueSel = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.84f : 0.90f));

        for (int i = 0; i < _allMonitors.Count; i++)
        {
            var m = _allMonitors[i];
            nint hMon = m.Handle;
            var rect = new RectangleF(10f, y, w - 20f, 28f);
            string id = $"mon_{i}";
            _clickHits.Add((id, rect, () =>
            {
                _selectedMonitorHandle = hMon;
                SwitchView(BrightnessPopupView.Compact);
            }));

            bool hov = _hoveredId == id;
            if (hov) dc.FillRoundedRectangle(new RoundedRectangle(rect, 8f, 8f), blueSel);

            if (_selectedMonitorHandle == hMon)
                DrawCheck(dc, rect.X + 12f, rect.Y + rect.Height * 0.5f, hov ? whiteBrush : pBrush);

            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(GetMonitorDisplayLabel(m, i), _rowFont,
                new Vortice.Mathematics.Rect(rect.X + 26f, rect.Y, rect.Width - 34f, rect.Height),
                hov ? whiteBrush : pBrush);
            y += 30f;
        }

        if (_allMonitors.Count > 1)
        {
            var allRect = new RectangleF(10f, y, w - 20f, 28f);
            _clickHits.Add(("mon_all", allRect, () =>
            {
                _selectedMonitorHandle = 0;
                SwitchView(BrightnessPopupView.Compact);
            }));

            bool hov = _hoveredId == "mon_all";
            if (hov) dc.FillRoundedRectangle(new RoundedRectangle(allRect, 8f, 8f), blueSel);

            if (_selectedMonitorHandle == 0)
                DrawCheck(dc, allRect.X + 12f, allRect.Y + allRect.Height * 0.5f, hov ? whiteBrush : pBrush);

            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText($"Tous les écrans ({_allMonitors.Count} synchronisés)", _rowFont,
                new Vortice.Mathematics.Rect(allRect.X + 26f, allRect.Y, allRect.Width - 34f, allRect.Height),
                hov ? whiteBrush : pBrush);
        }
    }

    private void DrawAllMonitorsMixer(ID2D1DeviceContext dc, float w, float startY, bool dark, Color4 primary, Color4 secondary)
    {
        using var sep = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f));
        dc.DrawLine(new Vector2(16f, startY), new Vector2(w - 16f, startY), sep, 0.85f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Luminosité par écran (DDC/CI)", _subFont, new Vortice.Mathematics.Rect(16f, startY + 5f, 220f, 18f), sBrush);

        float y = startY + 26f;
        for (int i = 0; i < _allMonitors.Count; i++)
        {
            var m = _allMonitors[i];
            int level = _levels.TryGetValue(m.Handle, out int v) ? v : 70;

            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(GetMonitorDisplayLabel(m, i), _rowFont, new Vortice.Mathematics.Rect(16f, y, w - 32f, 20f), pBrush);

            var pillRect = new RectangleF(14f, y + 21f, w - 28f, 26f);
            _mixerHits.Add((m.Handle, pillRect));
            DrawFrostedBrightnessPill(dc, pillRect, level, isMini: true, dark, primary);

            y += 52f;
        }
    }

    private static void DrawCheck(ID2D1DeviceContext dc, float cx, float cy, ID2D1Brush brush)
    {
        dc.DrawLine(new Vector2(cx - 3.6f, cy), new Vector2(cx - 0.8f, cy + 2.8f), brush, 1.6f);
        dc.DrawLine(new Vector2(cx - 0.8f, cy + 2.8f), new Vector2(cx + 4.0f, cy - 3.0f), brush, 1.6f);
    }

    private void ApplyBrightness(nint handle, int pct)
    {
        pct = Math.Clamp(pct, 0, 100);
        if (handle == 0)
        {
            foreach (var m in _allMonitors)
            {
                _levels[m.Handle] = pct;
                _brightnessProvider.SetBrightness(m.Handle, pct);
            }
        }
        else
        {
            _levels[handle] = pct;
            _brightnessProvider.SetBrightness(handle, pct);
        }
    }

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
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (_draggingHandle.HasValue)
                    ApplySliderDrag(mx);
                else
                    UpdateHover(mx, my);
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (!_draggingHandle.HasValue && _hoveredId is not null)
                {
                    _hoveredId = null;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
            {
                int dx = (short)(lParam & 0xFFFF);
                int dy = (short)((lParam >> 16) & 0xFFFF);
                float lx = dx / _dpiScale - PadDip;
                float ly = dy / _dpiScale - PadDip;

                if (_mainPillRect.Contains(lx, ly))
                {
                    _draggingHandle = _selectedMonitorHandle;
                    _draggingTrackRect = _mainPillRect;
                    HostWin32.SetCapture(Hwnd);
                    ApplySliderDrag(dx);
                    return 0;
                }

                foreach (var (hMon, rect) in _mixerHits)
                {
                    if (rect.Contains(lx, ly))
                    {
                        _draggingHandle = hMon;
                        _draggingTrackRect = rect;
                        HostWin32.SetCapture(Hwnd);
                        ApplySliderDrag(dx);
                        return 0;
                    }
                }
                return 0;
            }

            case 0x0215: // WM_CAPTURECHANGED
                _draggingHandle = null;
                return 0;

            case HostWin32.WM_LBUTTONUP:
            {
                int ux = (short)(lParam & 0xFFFF);
                int uy = (short)((lParam >> 16) & 0xFFFF);
                if (_draggingHandle.HasValue)
                {
                    ApplySliderDrag(ux);
                    _draggingHandle = null;
                    HostWin32.ReleaseCapture();
                    return 0;
                }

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
                SwitchView(_view == BrightnessPopupView.AllMonitorsMixer ? BrightnessPopupView.Compact : BrightnessPopupView.AllMonitorsMixer);
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
            {
                short delta = (short)((wParam >> 16) & 0xFFFF);
                int next = Math.Clamp(GetSelectedLevel() + (delta > 0 ? 5 : -5), 0, 100);
                ApplyBrightness(_selectedMonitorHandle, next);
                Redraw();
                return 0;
            }
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void ApplySliderDrag(int clientX)
    {
        if (!_draggingHandle.HasValue) return;
        float lx = clientX / _dpiScale - PadDip;
        bool isMain = _draggingTrackRect == _mainPillRect;
        float minW = isMain ? 92f : 56f;
        float startX = _draggingTrackRect.X + minW * 0.55f;
        float span = MathF.Max(20f, _draggingTrackRect.Right - startX - 6f);
        float frac = Math.Clamp((lx - startX) / span, 0f, 1f);
        int pct = (int)MathF.Round(frac * 100f);

        ApplyBrightness(_draggingHandle.Value, pct);
        Redraw();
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
        if (_draggingHandle.HasValue)
            HostWin32.ReleaseCapture();

        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _titleFont.Dispose();
        _numFont.Dispose();
        _rowFont.Dispose();
        _subFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
