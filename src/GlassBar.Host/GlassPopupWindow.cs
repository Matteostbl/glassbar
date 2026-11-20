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

internal sealed record GlassMenuEntry(
    string Label,
    bool IsChecked = false,
    bool IsSeparator = false,
    bool IsDanger = false,
    string? Shortcut = null,
    Action? OnClick = null);

internal enum GlassPopupMode
{
    Menu,
    BackgroundApps,
    AudioControl,
    BrightnessControl
}

/// <summary>
/// 100% native Liquid Glass floating popup window supporting:
/// 1) Themed GlassBar & Per-App Context Menus
/// 2) Background / Tray Apps Flyout above '^'
/// 3) Apple-style thick pill Audio Output Control Card (#0A84FF blue bar + circular mute button)
/// 4) Apple-style thick pill Brightness Control Card (pure white bar + sun glyph, real DDC/CI hardware control)
/// </summary>
internal sealed class GlassPopupWindow : IDisposable
{
    private const float PadDip = 22f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private readonly GlassPopupMode _mode;
    private readonly string? _menuHeader;
    private readonly IReadOnlyList<GlassMenuEntry> _menuItems;
    private readonly IReadOnlyList<BackgroundAppItem> _bgApps;
    private readonly Action? _onOpenSettingsMenu;

    // Shared thick-pill slider state (used by AudioControl & BrightnessControl)
    private AudioSnapshot _audio;
    private int _brightnessPercent;
    private readonly Action<int>? _onSliderValueChanged;
    private readonly Action? _onToggleMute;
    private RectangleF _muteBtnRect;
    private RectangleF _pillTrackRect;
    private bool _isDraggingSlider;
    private bool _muteHovered;
    private bool _sliderHovered;

    private readonly List<(RectangleF Rect, int Index)> _hitRects = [];
    private RectangleF _footerBtnRect;
    private int _hoveredIndex = -1;
    private bool _footerHovered;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly IDWriteTextFormat _itemFont;
    private readonly IDWriteTextFormat _subFont;
    private readonly IDWriteTextFormat _headerFont;
    private readonly IDWriteTextFormat _cardTitleFont;
    private readonly IDWriteTextFormat _cardPctFont;

    public nint Hwnd { get; }

    private GlassPopupWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        GlassPopupMode mode,
        string? menuHeader,
        IReadOnlyList<GlassMenuEntry> menuItems,
        IReadOnlyList<BackgroundAppItem> bgApps,
        Action? onOpenSettingsMenu,
        AudioSnapshot audio,
        int brightnessPercent,
        Action<int>? onSliderValueChanged,
        Action? onToggleMute,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _mode = mode;
        _menuHeader = menuHeader;
        _menuItems = menuItems;
        _bgApps = bgApps;
        _onOpenSettingsMenu = onOpenSettingsMenu;
        _audio = audio;
        _brightnessPercent = brightnessPercent;
        _onSliderValueChanged = onSliderValueChanged;
        _onToggleMute = onToggleMute;
        _onClosed = onClosed;

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;

        _itemFont = dw.CreateTextFormat(font, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, 12.2f);
        _itemFont.ParagraphAlignment = ParagraphAlignment.Center;
        _itemFont.WordWrapping = WordWrapping.NoWrap;

        _subFont = dw.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 10.2f);
        _subFont.ParagraphAlignment = ParagraphAlignment.Center;
        _subFont.WordWrapping = WordWrapping.NoWrap;

        _headerFont = dw.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 11.8f);
        _headerFont.ParagraphAlignment = ParagraphAlignment.Center;
        _headerFont.WordWrapping = WordWrapping.NoWrap;

        _cardTitleFont = dw.CreateTextFormat(font, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, 14.5f);
        _cardTitleFont.ParagraphAlignment = ParagraphAlignment.Center;
        _cardTitleFont.WordWrapping = WordWrapping.NoWrap;

        _cardPctFont = dw.CreateTextFormat(font, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, 14.5f);
        _cardPctFont.ParagraphAlignment = ParagraphAlignment.Center;
        _cardPctFont.WordWrapping = WordWrapping.NoWrap;

        var (cardW, cardH) = ComputeLayout();
        float cardRadius = mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl ? 22f : 16f;

        float winWDip = cardW + PadDip * 2f;
        float winHDip = cardH + PadDip * 2f;
        int winWPx = (int)MathF.Ceiling(winWDip * _dpiScale);
        int winHPx = (int)MathF.Ceiling(winHDip * _dpiScale);

        int idealX = anchorScreenX - winWPx / 2;
        int idealY = anchorScreenY - winHPx + (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);
        int winX = Math.Clamp(idealX, monitor.Bounds.Left - padPx, monitor.Bounds.Right - winWPx + padPx);
        int winY = Math.Clamp(idealY, monitor.Bounds.Top - padPx, monitor.Bounds.Bottom - winHPx + padPx);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;

        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarPopup", style,
            winX, winY, winWPx, winHPx,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassPopupWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winWPx, winHPx);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, cardW, cardH, cardRadius, _dpiScale, animatePosition: false);
        Redraw();
        _card.PlayEntranceAnimation();

        HostWin32.SetForegroundWindow(Hwnd);
    }

    public static GlassPopupWindow ShowMenu(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        IReadOnlyList<GlassMenuEntry> items, Action onClosed, string? headerTitle = null) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.Menu, headerTitle, items, [], null, default, 0, null, null, onClosed);

    public static GlassPopupWindow ShowBackgroundApps(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        IReadOnlyList<BackgroundAppItem> apps, Action onOpenSettingsMenu, Action onClosed) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.BackgroundApps, null, [], apps, onOpenSettingsMenu, default, 0, null, null, onClosed);

    public static GlassPopupWindow ShowAudioControl(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        AudioSnapshot audio, Action<int> onSetVolume, Action onToggleMute, Action onClosed) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.AudioControl, null, [], [], null, audio, 0, onSetVolume, onToggleMute, onClosed);

    public static GlassPopupWindow ShowBrightnessControl(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        int brightnessPercent, Action<int> onSetBrightness, Action onClosed) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.BrightnessControl, null, [], [], null, default, brightnessPercent, onSetBrightness, null, onClosed);

    public void UpdateAudioSnapshot(AudioSnapshot audio)
    {
        if (_mode != GlassPopupMode.AudioControl || _disposed || _isDraggingSlider) return;
        _audio = audio;
        Redraw();
    }

    private (float cardW, float cardH) ComputeLayout()
    {
        _hitRects.Clear();

        if (_mode == GlassPopupMode.Menu)
        {
            const float cardW = 296f;
            float y = 8f;
            if (!string.IsNullOrWhiteSpace(_menuHeader))
                y += 28f;

            for (int i = 0; i < _menuItems.Count; i++)
            {
                if (_menuItems[i].IsSeparator)
                {
                    y += 9f;
                }
                else
                {
                    _hitRects.Add((new RectangleF(7f, y, cardW - 14f, 30f), i));
                    y += 32f;
                }
            }
            return (cardW, y + 6f);
        }

        if (_mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl)
        {
            // Exact proportions from the user's reference Brightness & Audio Output cards!
            const float cardW = 286f;
            const float cardH = 98f;
            _muteBtnRect = new RectangleF(16f, 13f, 28f, 28f);
            _pillTrackRect = new RectangleF(16f, 52f, cardW - 32f, 28f);
            return (cardW, cardH);
        }

        // BackgroundApps
        {
            const int cols = 4;
            const float cellW = 60f;
            const float cellH = 56f;
            const float gap = 6f;
            const float pad = 10f;
            float cardW = pad * 2f + cols * cellW + (cols - 1) * gap;

            float y = 34f;
            int rows = Math.Max(1, (int)Math.Ceiling(_bgApps.Count / (float)cols));

            for (int i = 0; i < _bgApps.Count; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float cx = pad + c * (cellW + gap);
                float cy = y + r * (cellH + gap);
                _hitRects.Add((new RectangleF(cx, cy, cellW, cellH), i));
            }

            float gridBottom = _bgApps.Count > 0 ? y + rows * cellH + (rows - 1) * gap : y + 36f;
            float footerY = gridBottom + 10f;
            _footerBtnRect = new RectangleF(pad, footerY, cardW - pad * 2f, 30f);
            return (cardW, footerY + 30f + pad);
        }
    }

    private void Redraw()
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var danger = new Color4(0.98f, 0.38f, 0.36f, 1f);
        var hoverBg = dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(1f, 1f, 1f, 0.48f);
        var sepColor = dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.09f);

        bool isPillCard = _mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl;
        float radius = isPillCard ? 21.5f : 15.5f;

        _card.Redraw((dc, w, h) =>
        {
            // Airy iOS / macOS Frosted Glassmorphism backing (lets blurred saturated desktop colors glow through!)
            Color4 cardBg = dark
                ? (isPillCard ? new Color4(0.08f, 0.10f, 0.15f, 0.36f) : new Color4(0.07f, 0.09f, 0.14f, 0.34f))
                : new Color4(0.96f, 0.98f, 1f, 0.48f);

            using (var backing = dc.CreateSolidColorBrush(cardBg))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(1f, 1f, w - 2f, h - 2f), radius, radius), backing);

            switch (_mode)
            {
                case GlassPopupMode.Menu:
                    DrawMenuContent(dc, w, primary, secondary, accent, danger, hoverBg, sepColor);
                    break;
                case GlassPopupMode.BackgroundApps:
                    DrawBackgroundAppsContent(dc, w, dark, primary, secondary, accent, hoverBg, sepColor);
                    break;
                case GlassPopupMode.AudioControl:
                    DrawAudioPillCard(dc, w, dark, primary, secondary, danger);
                    break;
                case GlassPopupMode.BrightnessControl:
                    DrawBrightnessPillCard(dc, w, dark, primary, secondary);
                    break;
            }
        });
    }

    /// <summary>
    /// Exact visual replica of the reference Brightness card:
    /// [☀ Brightness       70%]
    /// [████████████░░░░░░░░░░]  (thick pure-white full-pill bar on charcoal track)
    /// </summary>
    private void DrawBrightnessPillCard(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary)
    {
        var iconColor = dark ? new Color4(0.62f, 0.65f, 0.70f, 1f) : secondary;
        var pctColor = dark ? new Color4(0.62f, 0.65f, 0.70f, 1f) : secondary;

        // Crisp 8-ray Sun icon on top-left
        float scx = 26f;
        float scy = 27f;
        using (var sunBrush = dc.CreateSolidColorBrush(iconColor))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(scx, scy), 4.0f, 4.0f), sunBrush, 1.6f);
            for (int i = 0; i < 8; i++)
            {
                float rad = i * MathF.PI / 4f;
                dc.DrawLine(
                    new Vector2(scx + MathF.Cos(rad) * 6.4f, scy + MathF.Sin(rad) * 6.4f),
                    new Vector2(scx + MathF.Cos(rad) * 8.6f, scy + MathF.Sin(rad) * 8.6f),
                    sunBrush, 1.6f);
            }
        }

        // Bold title + silver %
        using var titleBrush = dc.CreateSolidColorBrush(primary);
        using var pctBrush = dc.CreateSolidColorBrush(pctColor);

        _cardTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Luminosité", _cardTitleFont, new Vortice.Mathematics.Rect(44f, 14f, 150f, 26f), titleBrush);

        _cardPctFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText($"{_brightnessPercent}%", _cardPctFont, new Vortice.Mathematics.Rect(w - 86f, 14f, 70f, 26f), pctBrush);

        // Thick pure-white full-pill bar (exact reference match!)
        Color4 fillCol = dark ? new Color4(0.95f, 0.96f, 0.98f, 1f) : new Color4(1f, 1f, 1f, 0.96f);
        DrawThickPillBar(dc, _pillTrackRect, _brightnessPercent / 100f, fillCol, dark);
    }

    /// <summary>
    /// Exact visual replica of the reference Audio Output card:
    /// [(🔊) Haut-parleurs  62%]
    /// [███████████░░░░░░░░░░░]  (thick #0A84FF Apple Electric Blue full-pill bar on charcoal track)
    /// </summary>
    private void DrawAudioPillCard(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 danger)
    {
        var iconColor = _audio.IsMuted ? danger : (dark ? new Color4(0.64f, 0.67f, 0.72f, 1f) : secondary);
        var pctColor = _audio.IsMuted ? danger : (dark ? new Color4(0.62f, 0.65f, 0.70f, 1f) : secondary);

        // Circular dark button around speaker icon (clickable to Mute/Unmute!)
        float bcx = _muteBtnRect.X + _muteBtnRect.Width * 0.5f;
        float bcy = _muteBtnRect.Y + _muteBtnRect.Height * 0.5f;
        Color4 circleBg = dark
            ? (_muteHovered ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(1f, 1f, 1f, 0.08f))
            : (_muteHovered ? new Color4(0f, 0f, 0f, 0.14f) : new Color4(0f, 0f, 0f, 0.07f));

        using (var cBrush = dc.CreateSolidColorBrush(circleBg))
            dc.FillEllipse(new Ellipse(new Vector2(bcx, bcy), 14f, 14f), cBrush);

        // Crisp outlined Speaker glyph inside the circle
        using (var spkBrush = dc.CreateSolidColorBrush(iconColor))
        {
            float sx = bcx - 1.5f;
            float sy = bcy;
            using (var cone = _d2d.D2DFactory.CreatePathGeometry())
            {
                using (var sink = cone.Open())
                {
                    sink.BeginFigure(new Vector2(sx - 5.5f, sy - 2.4f), FigureBegin.Hollow);
                    sink.AddLine(new Vector2(sx - 2.6f, sy - 2.4f));
                    sink.AddLine(new Vector2(sx + 1.2f, sy - 5.6f));
                    sink.AddLine(new Vector2(sx + 1.2f, sy + 5.6f));
                    sink.AddLine(new Vector2(sx - 2.6f, sy + 2.4f));
                    sink.AddLine(new Vector2(sx - 5.5f, sy + 2.4f));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                dc.DrawGeometry(cone, spkBrush, 1.35f);
            }

            if (_audio.IsMuted || _audio.VolumePercent == 0)
            {
                dc.DrawLine(new Vector2(sx + 3.8f, sy - 2.6f), new Vector2(sx + 7.8f, sy + 2.6f), spkBrush, 1.4f);
                dc.DrawLine(new Vector2(sx + 7.8f, sy - 2.6f), new Vector2(sx + 3.8f, sy + 2.6f), spkBrush, 1.4f);
            }
            else
            {
                dc.DrawLine(new Vector2(sx + 4.0f, sy - 2.5f), new Vector2(sx + 4.0f, sy + 2.5f), spkBrush, 1.35f);
                if (_audio.VolumePercent >= 45)
                    dc.DrawLine(new Vector2(sx + 6.6f, sy - 4.2f), new Vector2(sx + 6.6f, sy + 4.2f), spkBrush, 1.35f);
            }
        }

        // Bold title + silver %
        using var titleBrush = dc.CreateSolidColorBrush(primary);
        using var pctBrush = dc.CreateSolidColorBrush(pctColor);

        _cardTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Haut-parleurs", _cardTitleFont, new Vortice.Mathematics.Rect(52f, 14f, 150f, 26f), titleBrush);

        _cardPctFont.TextAlignment = TextAlignment.Trailing;
        string pctTxt = _audio.IsMuted ? "Muet" : $"{_audio.VolumePercent}%";
        dc.DrawText(pctTxt, _cardPctFont, new Vortice.Mathematics.Rect(w - 86f, 14f, 70f, 26f), pctBrush);

        // Thick Apple Electric Blue (#0A84FF) full-pill bar (exact reference match!)
        float frac = _audio.IsMuted ? 0f : _audio.VolumePercent / 100f;
        Color4 blueFill = _audio.IsMuted
            ? new Color4(0.45f, 0.48f, 0.54f, 0.85f)
            : new Color4(0.04f, 0.52f, 1.00f, 1.00f); // #0A84FF
        DrawThickPillBar(dc, _pillTrackRect, frac, blueFill, dark);
    }

    private void DrawThickPillBar(ID2D1DeviceContext dc, RectangleF track, float fraction, Color4 fillColor, bool dark)
    {
        float r = track.Height * 0.5f;
        fraction = Math.Clamp(fraction, 0f, 1f);

        // Frosted glass track (translucent iOS Control Center slider track!)
        Color4 trackCol = dark
            ? (_sliderHovered || _isDraggingSlider ? new Color4(1f, 1f, 1f, 0.24f) : new Color4(1f, 1f, 1f, 0.17f))
            : new Color4(0f, 0f, 0f, 0.14f);

        using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(track, r, r));
        using (var trackBrush = dc.CreateSolidColorBrush(trackCol))
            dc.FillGeometry(clipGeo, trackBrush);

        if (fraction > 0.004f)
        {
            var lp = new LayerParameters1
            {
                ContentBounds = new Vortice.RawRectF(track.X, track.Y, track.Right, track.Bottom),
                GeometricMask = clipGeo,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1.0f,
                LayerOptions = LayerOptions1.None
            };
            dc.PushLayer(lp, null!);

            float fillW = track.Width * fraction;
            using var fillBrush = dc.CreateSolidColorBrush(fillColor);
            dc.FillRectangle(new Vortice.RawRectF(track.X, track.Y, track.X + fillW, track.Bottom), fillBrush);

            dc.PopLayer();
        }
    }

    private void DrawMenuContent(
        ID2D1DeviceContext dc, float w,
        Color4 primary, Color4 secondary, Color4 accent, Color4 danger, Color4 hoverBg, Color4 sepColor)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var accentBrush = dc.CreateSolidColorBrush(accent);
        using var dangerBrush = dc.CreateSolidColorBrush(danger);
        using var hoverBrush = dc.CreateSolidColorBrush(hoverBg);
        using var sepBrush = dc.CreateSolidColorBrush(sepColor);

        float y = 8f;
        if (!string.IsNullOrWhiteSpace(_menuHeader))
        {
            _headerFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(_menuHeader, _headerFont, new Vortice.Mathematics.Rect(14f, y, w - 28f, 22f), secondaryBrush);
            dc.DrawLine(new Vector2(14f, y + 25f), new Vector2(w - 14f, y + 25f), sepBrush, 0.85f);
            y += 28f;
        }

        int hitCursor = 0;

        for (int i = 0; i < _menuItems.Count; i++)
        {
            GlassMenuEntry item = _menuItems[i];
            if (item.IsSeparator)
            {
                dc.DrawLine(new Vector2(14f, y + 4.5f), new Vector2(w - 14f, y + 4.5f), sepBrush, 0.9f);
                y += 9f;
                continue;
            }

            var rect = _hitRects[hitCursor++].Rect;
            bool hovered = _hoveredIndex == i;

            if (hovered)
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 9f, 9f), hoverBrush);

            if (item.IsChecked)
            {
                float cx = rect.X + 12f;
                float cy = rect.Y + rect.Height * 0.5f;
                dc.DrawLine(new Vector2(cx - 3.5f, cy), new Vector2(cx - 0.8f, cy + 3.0f), accentBrush, 1.8f);
                dc.DrawLine(new Vector2(cx - 0.8f, cy + 3.0f), new Vector2(cx + 4.5f, cy - 3.2f), accentBrush, 1.8f);
            }

            _itemFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(
                item.Label,
                _itemFont,
                new Vortice.Mathematics.Rect(rect.X + 26f, rect.Y, rect.Width - (item.Shortcut is null ? 34f : 104f), rect.Height),
                item.IsDanger ? dangerBrush : primaryBrush);

            if (!string.IsNullOrEmpty(item.Shortcut))
            {
                _subFont.TextAlignment = TextAlignment.Trailing;
                dc.DrawText(
                    item.Shortcut,
                    _subFont,
                    new Vortice.Mathematics.Rect(rect.Right - 96f, rect.Y, 86f, rect.Height),
                    secondaryBrush);
            }

            y += 32f;
        }
    }

    private void DrawBackgroundAppsContent(
        ID2D1DeviceContext dc, float w, bool dark,
        Color4 primary, Color4 secondary, Color4 accent, Color4 hoverBg, Color4 sepColor)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var accentBrush = dc.CreateSolidColorBrush(accent);
        using var hoverBrush = dc.CreateSolidColorBrush(hoverBg);
        using var tileBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.05f) : new Color4(1f, 1f, 1f, 0.30f));
        using var tileRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.09f));
        using var sepBrush = dc.CreateSolidColorBrush(sepColor);

        _headerFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Applications en arrière-plan", _headerFont, new Vortice.Mathematics.Rect(12f, 8f, w - 50f, 20f), primaryBrush);
        _subFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText($"{_bgApps.Count}", _subFont, new Vortice.Mathematics.Rect(w - 44f, 8f, 32f, 20f), accentBrush);

        if (_bgApps.Count == 0)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucune app en arrière-plan détectée", _subFont, new Vortice.Mathematics.Rect(10f, 38f, w - 20f, 26f), secondaryBrush);
        }
        else
        {
            for (int i = 0; i < _hitRects.Count; i++)
            {
                var (rect, appIdx) = _hitRects[i];
                var app = _bgApps[appIdx];
                bool hovered = _hoveredIndex == appIdx;

                var rr = new RoundedRectangle(rect, 11f, 11f);
                dc.FillRoundedRectangle(rr, hovered ? hoverBrush : tileBg);
                dc.DrawRoundedRectangle(rr, tileRim, 0.8f);

                float iconSize = 24f;
                float ix = rect.X + (rect.Width - iconSize) * 0.5f;
                float iy = rect.Y + 8f;
                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, app.IconHandle);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);

                string shortName = app.Name.Length <= 8 ? app.Name : app.Name[..7] + "…";
                _subFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(shortName, _subFont, new Vortice.Mathematics.Rect(rect.X + 2f, rect.Bottom - 18f, rect.Width - 4f, 15f), hovered ? primaryBrush : secondaryBrush);
            }
        }

        dc.DrawLine(new Vector2(12f, _footerBtnRect.Y - 5f), new Vector2(w - 12f, _footerBtnRect.Y - 5f), sepBrush, 0.85f);
        var fRr = new RoundedRectangle(_footerBtnRect, 9f, 9f);
        dc.FillRoundedRectangle(fRr, _footerHovered ? hoverBrush : tileBg);
        dc.DrawRoundedRectangle(fRr, tileRim, 0.8f);

        _itemFont.TextAlignment = TextAlignment.Center;
        dc.DrawText("⚙  Réglages GlassBar…", _itemFont, new Vortice.Mathematics.Rect(_footerBtnRect.X, _footerBtnRect.Y, _footerBtnRect.Width, _footerBtnRect.Height), primaryBrush);
    }

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                    Close();
                return 0;

            case HostWin32.WM_KEYDOWN:
                if ((int)wParam == HostWin32.VK_ESCAPE)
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
                if (_isDraggingSlider)
                    UpdateSliderFromClientX(mx);
                else
                    UpdateHover(mx, my);
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (!_isDraggingSlider && (_hoveredIndex != -1 || _footerHovered || _muteHovered || _sliderHovered))
                {
                    _hoveredIndex = -1;
                    _footerHovered = false;
                    _muteHovered = false;
                    _sliderHovered = false;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
                if (_mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl)
                {
                    int dx = (short)(lParam & 0xFFFF);
                    int dy = (short)((lParam >> 16) & 0xFFFF);
                    float lx = dx / _dpiScale - PadDip;
                    float ly = dy / _dpiScale - PadDip;
                    var hit = new RectangleF(_pillTrackRect.X - 4f, _pillTrackRect.Y - 6f, _pillTrackRect.Width + 8f, _pillTrackRect.Height + 12f);
                    if (hit.Contains(lx, ly))
                    {
                        _isDraggingSlider = true;
                        HostWin32.SetCapture(Hwnd);
                        UpdateSliderFromClientX(dx);
                    }
                }
                return 0;

            case HostWin32.WM_LBUTTONUP:
                int ux = (short)(lParam & 0xFFFF);
                int uy = (short)((lParam >> 16) & 0xFFFF);
                if (_isDraggingSlider)
                {
                    _isDraggingSlider = false;
                    HostWin32.ReleaseCapture();
                    UpdateSliderFromClientX(ux);
                    return 0;
                }
                HandleClick(ux, uy);
                return 0;

            case HostWin32.WM_RBUTTONUP:
                if (_mode == GlassPopupMode.AudioControl)
                {
                    Close();
                    ShellActions.OpenSettingsUri("ms-settings:apps-volume");
                }
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_mode == GlassPopupMode.AudioControl)
                {
                    int next = Math.Clamp(_audio.VolumePercent + (delta > 0 ? 4 : -4), 0, 100);
                    _audio = new AudioSnapshot(next, false, true);
                    _onSliderValueChanged?.Invoke(next);
                    Redraw();
                }
                else if (_mode == GlassPopupMode.BrightnessControl)
                {
                    int next = Math.Clamp(_brightnessPercent + (delta > 0 ? 5 : -5), 0, 100);
                    _brightnessPercent = next;
                    _onSliderValueChanged?.Invoke(next);
                    Redraw();
                }
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateSliderFromClientX(int clientX)
    {
        float lx = clientX / _dpiScale - PadDip;
        float frac = Math.Clamp((lx - _pillTrackRect.X) / _pillTrackRect.Width, 0f, 1f);
        int pct = (int)MathF.Round(frac * 100f);

        if (_mode == GlassPopupMode.AudioControl)
            _audio = new AudioSnapshot(pct, pct == 0 && _audio.IsMuted, true);
        else if (_mode == GlassPopupMode.BrightnessControl)
            _brightnessPercent = pct;

        _onSliderValueChanged?.Invoke(pct);
        Redraw();
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float localX = clientX / _dpiScale - PadDip;
        float localY = clientY / _dpiScale - PadDip;

        if (_mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl)
        {
            bool nextMute = _mode == GlassPopupMode.AudioControl && _muteBtnRect.Contains(localX, localY);
            bool nextSlider = _pillTrackRect.Contains(localX, localY);
            if (nextMute != _muteHovered || nextSlider != _sliderHovered)
            {
                _muteHovered = nextMute;
                _sliderHovered = nextSlider;
                Redraw();
            }
            return;
        }

        int nextHover = -1;
        foreach (var (rect, idx) in _hitRects)
        {
            if (rect.Contains(localX, localY))
            {
                nextHover = idx;
                break;
            }
        }

        bool nextFooter = _mode == GlassPopupMode.BackgroundApps && _footerBtnRect.Contains(localX, localY);

        if (nextHover != _hoveredIndex || nextFooter != _footerHovered)
        {
            _hoveredIndex = nextHover;
            _footerHovered = nextFooter;
            Redraw();
        }
    }

    private void HandleClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);

        if (_mode == GlassPopupMode.AudioControl)
        {
            if (_muteHovered)
                _onToggleMute?.Invoke();
            return;
        }

        if (_mode == GlassPopupMode.BrightnessControl)
            return;

        if (_mode == GlassPopupMode.Menu)
        {
            Action? action = _hoveredIndex >= 0 && _hoveredIndex < _menuItems.Count
                ? _menuItems[_hoveredIndex].OnClick
                : null;
            Close();
            action?.Invoke();
        }
        else
        {
            if (_footerHovered)
            {
                Action? openMenu = _onOpenSettingsMenu;
                Close();
                openMenu?.Invoke();
                return;
            }

            if (_hoveredIndex >= 0 && _hoveredIndex < _bgApps.Count)
            {
                var app = _bgApps[_hoveredIndex];
                Close();
                BackgroundAppsScanner.LaunchOrFocus(app);
            }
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

        if (_isDraggingSlider)
            HostWin32.ReleaseCapture();

        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _itemFont.Dispose();
        _subFont.Dispose();
        _headerFont.Dispose();
        _cardTitleFont.Dispose();
        _cardPctFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
