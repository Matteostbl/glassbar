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

internal enum AudioPopupView
{
    Compact,
    DevicePicker,
    AppMixer
}

/// <summary>
/// Frosted Liquid Glass Audio Control inspired by the user's Frosted Concept &amp; Nested Glass Pill references:
/// - Clickable current Windows audio device title above the pill -> switches default output device live
/// - Nested Liquid Glass full-pill volume slider with speaker icon, numeric volume ("52"), luminous rim &amp; right-tip specular glint
/// - Right-click (on pill or navbar speaker icon) -> opens live Windows Per-App Volume Mixer with individual Frosted sliders
/// </summary>
internal sealed class GlassAudioWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float CardW = 308f;
    private const float OuterPillH = 54f;
    private const float DeviceHeaderH = 30f;

    private readonly MonitorDescriptor _monitor;
    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly CoreAudioProvider _audioProvider;
    private readonly PinnedAppIconService _iconService;
    private readonly Action _onVolumeChanged;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private AudioPopupView _view;
    private AudioSnapshot _master;
    private List<AudioOutputDeviceItem> _devices = [];
    private List<AppAudioSessionItem> _sessions = [];

    private float _cardH;
    private RectangleF _deviceTitleRect;
    private RectangleF _masterPillRect;
    private RectangleF _masterMuteRect;

    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _clickHits = [];
    private readonly List<(string SessionKey, RectangleF PillRect, RectangleF MuteRect, int AppIndex)> _mixerHits = [];

    private string? _draggingSessionKey; // null = none, "__master__" = master, else sessionKey
    private RectangleF _draggingTrackRect;
    private string? _hoveredId;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly IDWriteTextFormat _deviceFont;
    private readonly IDWriteTextFormat _numFont;
    private readonly IDWriteTextFormat _rowFont;
    private readonly IDWriteTextFormat _subFont;

    public nint Hwnd { get; }

    public GlassAudioWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        CoreAudioProvider audioProvider,
        PinnedAppIconService iconService,
        Action onVolumeChanged,
        Action onClosed,
        AudioPopupView initialView = AudioPopupView.Compact)
    {
        _monitor = monitor;
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _audioProvider = audioProvider;
        _iconService = iconService;
        _onVolumeChanged = onVolumeChanged;
        _onClosed = onClosed;
        _view = initialView;

        _master = _audioProvider.Sample();
        _devices = _audioProvider.GetOutputDevices();
        if (_view == AudioPopupView.AppMixer)
            _sessions = _audioProvider.GetActiveAppSessions();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _deviceFont = MakeFmt(dw, font, FontWeight.SemiBold, 12.2f);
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
            exStyle, windowClassName, "GlassBarAudio", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassAudioWindow.");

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
        float baseH = 12f + DeviceHeaderH + 6f + OuterPillH + 12f; // 114 DIP
        if (_view == AudioPopupView.DevicePicker)
        {
            int rows = Math.Max(1, Math.Min(_devices.Count, 7));
            return baseH + 12f + rows * 30f + 8f;
        }
        if (_view == AudioPopupView.AppMixer)
        {
            int rows = Math.Max(1, Math.Min(_sessions.Count, 6));
            return baseH + 28f + rows * 52f + 10f;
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

        float radius = _view == AudioPopupView.Compact ? 26f : 22f;
        _card.SetBounds(PadDip, PadDip, CardW, _cardH, radius, _dpiScale, animatePosition: animate);
    }

    public void UpdateAudioSnapshot(AudioSnapshot snapshot)
    {
        if (_disposed || _draggingSessionKey is not null) return;
        _master = snapshot;
        Redraw();
    }

    private void SwitchView(AudioPopupView next)
    {
        _view = next;
        if (_view == AudioPopupView.DevicePicker)
            _devices = _audioProvider.GetOutputDevices();
        else if (_view == AudioPopupView.AppMixer)
            _sessions = _audioProvider.GetActiveAppSessions();

        ApplyCardBounds(animate: false);
        Redraw();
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
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);

        _card.Redraw((dc, w, h) =>
        {
            // 1. Clickable Output Device Title right above the Frosted Volume Pill!
            _deviceTitleRect = new RectangleF(14f, 10f, w - 28f, DeviceHeaderH);
            _clickHits.Add(("device_title", _deviceTitleRect, () =>
            {
                SwitchView(_view == AudioPopupView.DevicePicker ? AudioPopupView.Compact : AudioPopupView.DevicePicker);
            }));

            bool titleHov = _hoveredId == "device_title";
            if (titleHov || _view == AudioPopupView.DevicePicker)
            {
                using var tBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.06f));
                dc.FillRoundedRectangle(new RoundedRectangle(_deviceTitleRect, 10f, 10f), tBg);
            }

            string devName = Truncate(_audioProvider.CurrentDeviceName, 30);
            string chevron = _view == AudioPopupView.DevicePicker ? " ⌃" : " ⌄";
            using var pBrush = dc.CreateSolidColorBrush(primary);
            using var sBrush = dc.CreateSolidColorBrush(secondary);
            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

            _deviceFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(devName + chevron, _deviceFont,
                new Vortice.Mathematics.Rect(_deviceTitleRect.X + 8f, _deviceTitleRect.Y, _deviceTitleRect.Width - 16f, _deviceTitleRect.Height),
                pBrush);

            // 2. Signature Nested Frosted Liquid Glass Volume Pill (EXACT Image 2 style!)
            float pillY = 12f + DeviceHeaderH + 4f;
            _masterPillRect = new RectangleF(12f, pillY, w - 24f, OuterPillH);
            _masterMuteRect = new RectangleF(_masterPillRect.X + 8f, _masterPillRect.Y + 6f, 40f, OuterPillH - 12f);

            DrawFrostedNestedSliderPill(
                dc,
                _masterPillRect,
                _master.IsMuted ? 0f : _master.VolumePercent / 100f,
                _master.VolumePercent,
                _master.IsMuted,
                isMini: false,
                dark,
                primary,
                macRed);

            // 3. Expanded Content: Output Device Picker OR Per-App Audio Mixer
            float extraY = _masterPillRect.Bottom + 10f;
            if (_view == AudioPopupView.DevicePicker)
                DrawDevicePickerList(dc, w, extraY, dark, primary, secondary, macBlue, whiteBrush);
            else if (_view == AudioPopupView.AppMixer)
                DrawAppMixerSection(dc, w, extraY, dark, primary, secondary, macRed);
        });
    }

    /// <summary>
    /// Faithful Direct2D rendering of Image 2's iconic Nested Frosted Liquid Glass Volume Pill:
    /// - Outer frosted glass capsule with crisp luminous white rim
    /// - Nested inner smoky Liquid Glass pill extending to volume %, with luminous white-cyan rim,
    ///   curved specular light reflection inside the right end, crisp speaker icon &amp; numeric volume ("52").
    /// </summary>
    internal void DrawFrostedNestedSliderPill(
        ID2D1DeviceContext dc, RectangleF outer, float fraction, int volumePct, bool isMuted,
        bool isMini, bool dark, Color4 primary, Color4 macRed)
    {
        float outerR = outer.Height * 0.5f;
        fraction = Math.Clamp(fraction, 0f, 1f);

        // Outer pill track (creamy smoky frosted glass matching Image 2)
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

        // Outer crisp 1px frosted border
        using (var oRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.30f) : new Color4(0f, 0f, 0f, 0.15f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(outer, outerR, outerR), oRim, 0.95f);

        // Inner nested Liquid Glass slider pill!
        float inset = isMini ? 2.5f : 3.5f;
        float innerH = outer.Height - inset * 2f;
        float innerR = innerH * 0.5f;
        float minInnerW = isMini ? 52f : 92f;
        float maxInnerW = outer.Width - inset * 2f;
        float innerW = minInnerW + (maxInnerW - minInnerW) * fraction;
        var innerRect = new RectangleF(outer.X + inset, outer.Y + inset, innerW, innerH);

        using var innerGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(innerRect, innerR, innerR));

        // Smoky luminous glass fill inside inner pill
        GradientStop[] fillStops =
        [
            new GradientStop(0.0f, dark ? new Color4(0.20f, 0.22f, 0.26f, 0.52f) : new Color4(1f, 1f, 1f, 0.82f)),
            new GradientStop(0.65f, dark ? new Color4(0.14f, 0.16f, 0.20f, 0.44f) : new Color4(0.92f, 0.95f, 1f, 0.72f)),
            new GradientStop(1.0f, dark ? new Color4(0.24f, 0.28f, 0.35f, 0.50f) : new Color4(0.86f, 0.92f, 1f, 0.80f))
        ];
        using (var fCol = dc.CreateGradientStopCollection(fillStops))
        using (var fBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(innerRect.X, innerRect.Y), new Vector2(innerRect.Right, innerRect.Bottom)), fCol))
        {
            dc.FillGeometry(innerGeo, fBrush);
        }

        // Signature curved specular highlight glowing inside the right tip of the inner glass pill (Image 2 signature!)
        var lp = new LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(innerRect.X, innerRect.Y, innerRect.Right, innerRect.Bottom),
            GeometricMask = innerGeo,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = 1.0f,
            LayerOptions = LayerOptions1.None
        };
        dc.PushLayer(lp, null!);
        {
            float gx = innerRect.Right - innerR * 0.62f;
            float gy = innerRect.Y + innerH * 0.28f;
            GradientStop[] glintStops =
            [
                new GradientStop(0.00f, new Color4(0.84f, 0.93f, 1.00f, isMuted ? 0.16f : 0.62f)),
                new GradientStop(0.48f, new Color4(0.45f, 0.74f, 1.00f, isMuted ? 0.06f : 0.26f)),
                new GradientStop(1.00f, new Color4(1f, 1f, 1f, 0.00f))
            ];
            using var gCol = dc.CreateGradientStopCollection(glintStops);
            using var rad = dc.CreateRadialGradientBrush(
                new RadialGradientBrushProperties(new Vector2(gx, gy), Vector2.Zero, innerR * 0.95f, innerR * 0.72f), gCol);
            dc.FillEllipse(new Ellipse(new Vector2(gx, gy), innerR * 0.95f, innerR * 0.72f), rad);
        }
        dc.PopLayer();

        // Crisp luminous optical border around the inner glass pill (brighter on right curve!)
        GradientStop[] innerRimStops =
        [
            new GradientStop(0.00f, new Color4(1f, 1f, 1f, dark ? 0.32f : 0.65f)),
            new GradientStop(0.65f, new Color4(1f, 1f, 1f, dark ? 0.42f : 0.72f)),
            new GradientStop(1.00f, new Color4(0.84f, 0.94f, 1.00f, dark ? 0.82f : 0.92f))
        ];
        using (var irCol = dc.CreateGradientStopCollection(innerRimStops))
        using (var irBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(innerRect.X, innerRect.Y), new Vector2(innerRect.Right, innerRect.Y)), irCol))
        {
            dc.DrawRoundedRectangle(new RoundedRectangle(innerRect, innerR, innerR), irBrush, isMini ? 0.95f : 1.15f);
        }

        // Speaker icon + numeric volume inside the left of the inner pill (exact Image 2 typography!)
        Color4 fgCol = isMuted ? macRed : primary;
        using var fgBrush = dc.CreateSolidColorBrush(fgCol);

        float spkX = innerRect.X + (isMini ? 14f : 22f);
        float spkY = innerRect.Y + innerH * 0.5f;
        DrawSpeakerGlyph(dc, spkX, spkY, isMini ? 0.82f : 1.08f, isMuted || volumePct == 0, volumePct >= 45, fgBrush);

        var numFmt = isMini ? _rowFont : _numFont;
        numFmt.TextAlignment = TextAlignment.Leading;
        string numText = isMuted ? "0" : $"{volumePct}";
        float numX = spkX + (isMini ? 13f : 19f);
        dc.DrawText(numText, numFmt, new Vortice.Mathematics.Rect(numX, innerRect.Y, 44f, innerH), fgBrush);
    }

    private void DrawSpeakerGlyph(ID2D1DeviceContext dc, float cx, float cy, float s, bool muted, bool loud, ID2D1Brush brush)
    {
        using (var cone = _d2d.D2DFactory.CreatePathGeometry())
        {
            using (var sink = cone.Open())
            {
                sink.BeginFigure(new Vector2(cx - 5.2f * s, cy - 2.3f * s), FigureBegin.Filled);
                sink.AddLine(new Vector2(cx - 2.2f * s, cy - 2.3f * s));
                sink.AddLine(new Vector2(cx + 1.4f * s, cy - 5.4f * s));
                sink.AddLine(new Vector2(cx + 1.4f * s, cy + 5.4f * s));
                sink.AddLine(new Vector2(cx - 2.2f * s, cy + 2.3f * s));
                sink.AddLine(new Vector2(cx - 5.2f * s, cy + 2.3f * s));
                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }
            dc.FillGeometry(cone, brush);
        }

        if (muted)
        {
            dc.DrawLine(new Vector2(cx + 3.6f * s, cy - 2.6f * s), new Vector2(cx + 7.4f * s, cy + 2.6f * s), brush, 1.5f * s);
            dc.DrawLine(new Vector2(cx + 7.4f * s, cy - 2.6f * s), new Vector2(cx + 3.6f * s, cy + 2.6f * s), brush, 1.5f * s);
        }
        else
        {
            dc.DrawLine(new Vector2(cx + 4.0f * s, cy - 2.4f * s), new Vector2(cx + 4.0f * s, cy + 2.4f * s), brush, 1.45f * s);
            if (loud)
                dc.DrawLine(new Vector2(cx + 6.6f * s, cy - 4.1f * s), new Vector2(cx + 6.6f * s, cy + 4.1f * s), brush, 1.45f * s);
        }
    }

    private void DrawDevicePickerList(
        ID2D1DeviceContext dc, float w, float startY, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, ID2D1Brush whiteBrush)
    {
        using var sep = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f));
        dc.DrawLine(new Vector2(16f, startY), new Vector2(w - 16f, startY), sep, 0.85f);

        float y = startY + 7f;
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var blueSel = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.84f : 0.90f));

        if (_devices.Count == 0)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucun périphérique audio actif", _subFont, new Vortice.Mathematics.Rect(14f, y, w - 28f, 24f), sBrush);
            return;
        }

        int maxShow = Math.Min(_devices.Count, 7);
        for (int i = 0; i < maxShow; i++)
        {
            var dev = _devices[i];
            var rect = new RectangleF(10f, y, w - 20f, 28f);
            string id = $"dev_{i}";
            string devId = dev.Id;

            _clickHits.Add((id, rect, () =>
            {
                _audioProvider.SetDefaultOutputDevice(devId);
                _master = _audioProvider.Sample();
                _devices = _audioProvider.GetOutputDevices();
                _onVolumeChanged();
                SwitchView(AudioPopupView.Compact);
            }));

            bool hov = _hoveredId == id;
            if (hov)
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 8f, 8f), blueSel);

            if (dev.IsDefault)
            {
                float cx = rect.X + 12f;
                float cy = rect.Y + rect.Height * 0.5f;
                var chk = hov ? whiteBrush : pBrush;
                dc.DrawLine(new Vector2(cx - 3.6f, cy), new Vector2(cx - 0.8f, cy + 2.8f), chk, 1.6f);
                dc.DrawLine(new Vector2(cx - 0.8f, cy + 2.8f), new Vector2(cx + 4.0f, cy - 3.0f), chk, 1.6f);
            }

            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(dev.FriendlyName, 32), _rowFont,
                new Vortice.Mathematics.Rect(rect.X + 26f, rect.Y, rect.Width - 34f, rect.Height),
                hov ? whiteBrush : pBrush);

            y += 30f;
        }
    }

    private void DrawAppMixerSection(
        ID2D1DeviceContext dc, float w, float startY, bool dark,
        Color4 primary, Color4 secondary, Color4 macRed)
    {
        using var sep = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f));
        dc.DrawLine(new Vector2(16f, startY), new Vector2(w - 16f, startY), sep, 0.85f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Mixeur de volume", _subFont, new Vortice.Mathematics.Rect(16f, startY + 5f, 160f, 18f), sBrush);

        _subFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText($"{_sessions.Count} app{(_sessions.Count > 1 ? "s" : "")}", _subFont, new Vortice.Mathematics.Rect(w - 90f, startY + 5f, 74f, 18f), sBrush);

        float y = startY + 26f;

        if (_sessions.Count == 0)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucune application audio active", _subFont, new Vortice.Mathematics.Rect(14f, y + 6f, w - 28f, 24f), sBrush);
            return;
        }

        int maxShow = Math.Min(_sessions.Count, 6);
        for (int i = 0; i < maxShow; i++)
        {
            var sess = _sessions[i];

            // App icon + Name row
            float iconSize = 18f;
            float ix = 16f;
            float iy = y + 1f;
            if (!sess.IsSystemSounds && !string.IsNullOrEmpty(sess.ExecutablePath))
            {
                nint hIcon = _iconService.GetIconForPath(sess.ExecutablePath);
                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, hIcon);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);
            }
            else
            {
                DrawSpeakerGlyph(dc, ix + 9f, iy + 9f, 0.72f, sess.IsMuted, true, sBrush);
            }

            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(sess.DisplayName, 26), _rowFont, new Vortice.Mathematics.Rect(ix + 24f, y, w - 56f, 20f), pBrush);

            // Mini Frosted Nested Slider Pill per app!
            var pillRect = new RectangleF(14f, y + 21f, w - 28f, 26f);
            var muteRect = new RectangleF(pillRect.X + 4f, pillRect.Y, 30f, 26f);
            _mixerHits.Add((sess.SessionKey, pillRect, muteRect, i));

            DrawFrostedNestedSliderPill(
                dc, pillRect,
                sess.IsMuted ? 0f : sess.VolumePercent / 100f,
                sess.VolumePercent,
                sess.IsMuted,
                isMini: true,
                dark,
                primary,
                macRed);

            y += 52f;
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
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (_draggingSessionKey is not null)
                    ApplySliderDrag(mx);
                else
                    UpdateHover(mx, my);
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_draggingSessionKey is null && _hoveredId is not null)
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

                if (_masterPillRect.Contains(lx, ly) && !_masterMuteRect.Contains(lx, ly))
                {
                    _draggingSessionKey = "__master__";
                    _draggingTrackRect = _masterPillRect;
                    HostWin32.SetCapture(Hwnd);
                    ApplySliderDrag(dx);
                    return 0;
                }

                foreach (var m in _mixerHits)
                {
                    if (m.PillRect.Contains(lx, ly) && !m.MuteRect.Contains(lx, ly))
                    {
                        _draggingSessionKey = m.SessionKey;
                        _draggingTrackRect = m.PillRect;
                        HostWin32.SetCapture(Hwnd);
                        ApplySliderDrag(dx);
                        return 0;
                    }
                }
                return 0;
            }

            case 0x0215: // WM_CAPTURECHANGED
                _draggingSessionKey = null;
                return 0;

            case HostWin32.WM_LBUTTONUP:
            {
                int ux = (short)(lParam & 0xFFFF);
                int uy = (short)((lParam >> 16) & 0xFFFF);
                if (_draggingSessionKey is not null)
                {
                    ApplySliderDrag(ux);
                    _draggingSessionKey = null;
                    HostWin32.ReleaseCapture();
                    return 0;
                }

                float lx = ux / _dpiScale - PadDip;
                float ly = uy / _dpiScale - PadDip;

                if (_masterMuteRect.Contains(lx, ly))
                {
                    _audioProvider.ToggleMute();
                    _master = _audioProvider.Sample();
                    _onVolumeChanged();
                    Redraw();
                    return 0;
                }

                foreach (var m in _mixerHits)
                {
                    if (m.MuteRect.Contains(lx, ly))
                    {
                        _audioProvider.ToggleAppSessionMute(m.SessionKey);
                        _sessions = _audioProvider.GetActiveAppSessions();
                        Redraw();
                        return 0;
                    }
                }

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
                // Right-click on the sound card opens / toggles the full live Windows Volume Mixer!
                SwitchView(_view == AudioPopupView.AppMixer ? AudioPopupView.Compact : AudioPopupView.AppMixer);
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
            {
                short delta = (short)((wParam >> 16) & 0xFFFF);
                int step = delta > 0 ? 4 : -4;
                int next = Math.Clamp(_master.VolumePercent + step, 0, 100);
                _audioProvider.SetVolume(next);
                _master = _audioProvider.Sample();
                _onVolumeChanged();
                Redraw();
                return 0;
            }
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void ApplySliderDrag(int clientX)
    {
        float lx = clientX / _dpiScale - PadDip;
        float minW = _draggingSessionKey == "__master__" ? 92f : 52f;
        float startX = _draggingTrackRect.X + minW * 0.55f;
        float span = MathF.Max(20f, _draggingTrackRect.Right - startX - 6f);
        float frac = Math.Clamp((lx - startX) / span, 0f, 1f);
        int pct = (int)MathF.Round(frac * 100f);

        if (_draggingSessionKey == "__master__")
        {
            _audioProvider.SetVolume(pct);
            _master = new AudioSnapshot(pct, pct == 0 && _master.IsMuted, true);
            _onVolumeChanged();
        }
        else if (_draggingSessionKey is not null)
        {
            _audioProvider.SetAppSessionVolume(_draggingSessionKey, pct);
            for (int i = 0; i < _sessions.Count; i++)
            {
                if (_sessions[i].SessionKey == _draggingSessionKey)
                    _sessions[i] = _sessions[i] with { VolumePercent = pct, IsMuted = pct == 0 && _sessions[i].IsMuted };
            }
        }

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

        if (_draggingSessionKey is not null)
            HostWin32.ReleaseCapture();

        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _deviceFont.Dispose();
        _numFont.Dispose();
        _rowFont.Dispose();
        _subFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
