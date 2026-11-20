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

internal enum GlassMenuIcon
{
    None,
    Window,
    Launch,
    Close,
    MoveLeft,
    MoveRight,
    Unpin,
    Pin,
    Settings,
    Theme,
    Compact,
    Taskbar,
    Monitor,
    Calendar,
    Paste,
    Globe,
    Refresh,
    Power,
    Folder
}

internal sealed record GlassMenuEntry(
    string Label,
    bool IsChecked = false,
    bool IsSeparator = false,
    bool IsDanger = false,
    string? Shortcut = null,
    Action? OnClick = null,
    GlassMenuIcon Icon = GlassMenuIcon.None);

internal enum GlassPopupMode
{
    Menu,
    BackgroundApps,
    AudioControl,
    BrightnessControl
}

/// <summary>
/// 100% native macOS Liquid Glass floating popup window synchronized with GlassSettingsWindow:
/// 1) Right-click App, Bar, Pin &amp; Calendar Context Menus with grouped frosted cards, app icon header,
///    Direct2D vector icons, and macOS #0A84FF / #FF453A selection pills
/// 2) Background / Tray Apps Flyout above '^'
/// 3) macOS Control Center Liquid Glass Audio Output Card (thick #0A84FF glass pill + mute badge)
/// 4) macOS Control Center Liquid Glass Brightness Card (thick pure-white glass pill + amber sun badge, real DDC/CI)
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
    private readonly nint _headerIconHandle;
    private readonly string? _subtitleText;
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
    private RectangleF _controlCardRect;
    private bool _isDraggingSlider;
    private bool _muteHovered;
    private bool _sliderHovered;

    // Menu grouped cards layout
    private readonly List<RectangleF> _menuGroupCards = [];
    private readonly List<(RectangleF Rect, int Index)> _hitRects = [];
    private RectangleF _bgGridCardRect;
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
        nint headerIconHandle,
        string? subtitleText,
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
        _headerIconHandle = headerIconHandle;
        _subtitleText = subtitleText;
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

        _headerFont = dw.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 12.4f);
        _headerFont.ParagraphAlignment = ParagraphAlignment.Center;
        _headerFont.WordWrapping = WordWrapping.NoWrap;

        _cardTitleFont = dw.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13.8f);
        _cardTitleFont.ParagraphAlignment = ParagraphAlignment.Center;
        _cardTitleFont.WordWrapping = WordWrapping.NoWrap;

        _cardPctFont = dw.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 12.2f);
        _cardPctFont.ParagraphAlignment = ParagraphAlignment.Center;
        _cardPctFont.WordWrapping = WordWrapping.NoWrap;

        var (cardW, cardH) = ComputeLayout();
        float cardRadius = mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl ? 20f : 16f;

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
        IReadOnlyList<GlassMenuEntry> items, Action onClosed, string? headerTitle = null, nint headerIconHandle = 0) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.Menu, headerTitle, headerIconHandle, null, items, [], null, default, 0, null, null, onClosed);

    public static GlassPopupWindow ShowBackgroundApps(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        IReadOnlyList<BackgroundAppItem> apps, Action onOpenSettingsMenu, Action onClosed) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.BackgroundApps, null, 0, null, [], apps, onOpenSettingsMenu, default, 0, null, null, onClosed);

    public static GlassPopupWindow ShowAudioControl(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        AudioSnapshot audio, Action<int> onSetVolume, Action onToggleMute, Action onClosed) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.AudioControl, null, 0, "Audio système", [], [], null, audio, 0, onSetVolume, onToggleMute, onClosed);

    public static GlassPopupWindow ShowBrightnessControl(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        int brightnessPercent, Action<int> onSetBrightness, Action onClosed, string? monitorSubtitle = null) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            GlassPopupMode.BrightnessControl, null, 0, monitorSubtitle ?? monitor.FriendlyName, [], [], null, default, brightnessPercent, onSetBrightness, null, onClosed);

    public void UpdateAudioSnapshot(AudioSnapshot audio)
    {
        if (_mode != GlassPopupMode.AudioControl || _disposed || _isDraggingSlider) return;
        _audio = audio;
        Redraw();
    }

    private (float cardW, float cardH) ComputeLayout()
    {
        _hitRects.Clear();
        _menuGroupCards.Clear();

        if (_mode == GlassPopupMode.Menu)
        {
            const float cardW = 304f;
            const float pad = 10f;
            const float rowH = 32f;
            float y = pad;

            if (!string.IsNullOrWhiteSpace(_menuHeader))
                y += 36f;

            // Split items into macOS grouped frosted cards separated by IsSeparator
            int i = 0;
            while (i < _menuItems.Count)
            {
                if (_menuItems[i].IsSeparator)
                {
                    i++;
                    continue;
                }

                float groupTop = y;
                int countInGroup = 0;
                while (i < _menuItems.Count && !_menuItems[i].IsSeparator)
                {
                    float rowY = groupTop + 4f + countInGroup * rowH;
                    _hitRects.Add((new RectangleF(pad + 4f, rowY, cardW - pad * 2f - 8f, rowH - 2f), i));
                    countInGroup++;
                    i++;
                }

                if (countInGroup > 0)
                {
                    float groupH = countInGroup * rowH + 6f;
                    _menuGroupCards.Add(new RectangleF(pad, groupTop, cardW - pad * 2f, groupH));
                    y = groupTop + groupH + 8f;
                }
            }

            return (cardW, MathF.Max(60f, y - 8f + pad));
        }

        if (_mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl)
        {
            // macOS Control Center Liquid Glass Card synchronized with GlassSettingsWindow
            const float cardW = 304f;
            const float cardH = 114f;
            _controlCardRect = new RectangleF(10f, 10f, cardW - 20f, cardH - 20f);
            _muteBtnRect = new RectangleF(20f, 20f, 28f, 28f);
            _pillTrackRect = new RectangleF(20f, 62f, cardW - 40f, 28f);
            return (cardW, cardH);
        }

        // BackgroundApps
        {
            const int cols = 4;
            const float cellW = 60f;
            const float cellH = 56f;
            const float gap = 6f;
            const float pad = 10f;
            const float innerPad = 6f;
            float gridW = cols * cellW + (cols - 1) * gap;
            float cardW = pad * 2f + innerPad * 2f + gridW;

            float y = 36f;
            int rows = Math.Max(1, (int)Math.Ceiling(_bgApps.Count / (float)cols));
            float gridH = _bgApps.Count > 0 ? rows * cellH + (rows - 1) * gap : 36f;
            _bgGridCardRect = new RectangleF(pad, y, cardW - pad * 2f, gridH + innerPad * 2f);

            for (int i = 0; i < _bgApps.Count; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float cx = pad + innerPad + c * (cellW + gap);
                float cy = y + innerPad + r * (cellH + gap);
                _hitRects.Add((new RectangleF(cx, cy, cellW, cellH), i));
            }

            float footerY = _bgGridCardRect.Bottom + 10f;
            _footerBtnRect = new RectangleF(pad, footerY, cardW - pad * 2f, 34f);
            return (cardW, footerY + 34f + pad);
        }
    }

    private void Redraw()
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);  // macOS #0A84FF
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);   // macOS #FF5F57

        bool isPillCard = _mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl;
        float radius = isPillCard ? 19.5f : 15.5f;

        _card.Redraw((dc, w, h) =>
        {
            // Exact same airy translucent Liquid Glass base as GlassSettingsWindow!
            Color4 cardBg = dark
                ? new Color4(0.07f, 0.09f, 0.14f, 0.22f)
                : new Color4(0.95f, 0.97f, 1.00f, 0.36f);

            using (var backing = dc.CreateSolidColorBrush(cardBg))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), radius, radius), backing);

            switch (_mode)
            {
                case GlassPopupMode.Menu:
                    DrawMenuContent(dc, w, dark, primary, secondary, macBlue, macRed);
                    break;
                case GlassPopupMode.BackgroundApps:
                    DrawBackgroundAppsContent(dc, w, dark, primary, secondary, macBlue);
                    break;
                case GlassPopupMode.AudioControl:
                    DrawAudioPillCard(dc, w, dark, primary, secondary, macBlue, macRed);
                    break;
                case GlassPopupMode.BrightnessControl:
                    DrawBrightnessPillCard(dc, w, dark, primary, secondary);
                    break;
            }
        });
    }

    // ---- Shared macOS Liquid Glass Primitives (identical to GlassSettingsWindow) ----

    private static void DrawGroupedCard(ID2D1DeviceContext dc, RectangleF rect, bool dark, float radius = 12f)
    {
        using var bg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.055f) : new Color4(1f, 1f, 1f, 0.44f));
        using var rim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.08f));
        var rr = new RoundedRectangle(rect, radius, radius);
        dc.FillRoundedRectangle(rr, bg);
        dc.DrawRoundedRectangle(rr, rim, 0.8f);
    }

    private static void DrawRowDivider(ID2D1DeviceContext dc, float x, float y, float w, bool dark)
    {
        using var d = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.07f));
        dc.DrawLine(new Vector2(x + 12f, y), new Vector2(x + w - 12f, y), d, 0.75f);
    }

    /// <summary>
    /// macOS Control Center Liquid Glass Brightness Card:
    /// Frosted inner card + warm amber rounded-square sun badge + monitor caption + frosted % pill +
    /// thick pure-white Liquid Glass pill slider with specular sheen.
    /// </summary>
    private void DrawBrightnessPillCard(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary)
    {
        DrawGroupedCard(dc, _controlCardRect, dark, 13.5f);

        // macOS amber-gold rounded-square icon badge
        var badgeRect = new RectangleF(20f, 20f, 28f, 28f);
        using (var badgeBg = dc.CreateSolidColorBrush(new Color4(0.98f, 0.68f, 0.16f, dark ? 0.88f : 0.94f)))
            dc.FillRoundedRectangle(new RoundedRectangle(badgeRect, 8f, 8f), badgeBg);
        using (var badgeRim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.28f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(badgeRect, 8f, 8f), badgeRim, 0.75f);

        // Crisp 8-ray white Sun glyph centered inside badge
        float scx = badgeRect.X + badgeRect.Width * 0.5f;
        float scy = badgeRect.Y + badgeRect.Height * 0.5f;
        using (var sunBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f)))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(scx, scy), 3.6f, 3.6f), sunBrush, 1.55f);
            for (int i = 0; i < 8; i++)
            {
                float rad = i * MathF.PI / 4f;
                dc.DrawLine(
                    new Vector2(scx + MathF.Cos(rad) * 5.8f, scy + MathF.Sin(rad) * 5.8f),
                    new Vector2(scx + MathF.Cos(rad) * 7.8f, scy + MathF.Sin(rad) * 7.8f),
                    sunBrush, 1.55f);
            }
        }

        // Bold title + monitor subtitle
        using var titleBrush = dc.CreateSolidColorBrush(primary);
        using var subBrush = dc.CreateSolidColorBrush(secondary);

        _cardTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Luminosité", _cardTitleFont, new Vortice.Mathematics.Rect(56f, 16f, 150f, 19f), titleBrush);

        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(_subtitleText ?? "Écran", _subFont, new Vortice.Mathematics.Rect(56f, 34f, 155f, 15f), subBrush);

        // Right-aligned frosted glass % pill badge
        DrawValuePillBadge(dc, w - 74f, 22f, 54f, 24f, $"{_brightnessPercent}%", dark, primary, false);

        // Thick pure-white Liquid Glass full-pill bar
        Color4 fillCol = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(1f, 1f, 1f, 0.98f);
        DrawThickPillBar(dc, _pillTrackRect, _brightnessPercent / 100f, fillCol, dark);
    }

    /// <summary>
    /// macOS Control Center Liquid Glass Audio Output Card:
    /// Frosted inner card + interactive macOS #0A84FF/#FF453A rounded-square speaker mute badge +
    /// frosted % pill + thick #0A84FF Liquid Glass pill slider with specular sheen.
    /// </summary>
    private void DrawAudioPillCard(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed)
    {
        DrawGroupedCard(dc, _controlCardRect, dark, 13.5f);

        // Interactive macOS rounded-square speaker button (click to Mute/Unmute!)
        Color4 badgeCol = _audio.IsMuted
            ? new Color4(macRed.R, macRed.G, macRed.B, _muteHovered ? 0.96f : 0.84f)
            : new Color4(macBlue.R, macBlue.G, macBlue.B, _muteHovered ? 0.96f : 0.84f);

        using (var cBrush = dc.CreateSolidColorBrush(badgeCol))
            dc.FillRoundedRectangle(new RoundedRectangle(_muteBtnRect, 8f, 8f), cBrush);
        using (var cRim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.28f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(_muteBtnRect, 8f, 8f), cRim, 0.75f);

        float bcx = _muteBtnRect.X + _muteBtnRect.Width * 0.5f;
        float bcy = _muteBtnRect.Y + _muteBtnRect.Height * 0.5f;

        using (var spkBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f)))
        {
            float sx = bcx - 1.5f;
            float sy = bcy;
            using (var cone = _d2d.D2DFactory.CreatePathGeometry())
            {
                using (var sink = cone.Open())
                {
                    sink.BeginFigure(new Vector2(sx - 5.2f, sy - 2.3f), FigureBegin.Filled);
                    sink.AddLine(new Vector2(sx - 2.4f, sy - 2.3f));
                    sink.AddLine(new Vector2(sx + 1.2f, sy - 5.3f));
                    sink.AddLine(new Vector2(sx + 1.2f, sy + 5.3f));
                    sink.AddLine(new Vector2(sx - 2.4f, sy + 2.3f));
                    sink.AddLine(new Vector2(sx - 5.2f, sy + 2.3f));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                dc.FillGeometry(cone, spkBrush);
            }

            if (_audio.IsMuted || _audio.VolumePercent == 0)
            {
                dc.DrawLine(new Vector2(sx + 3.6f, sy - 2.5f), new Vector2(sx + 7.4f, sy + 2.5f), spkBrush, 1.5f);
                dc.DrawLine(new Vector2(sx + 7.4f, sy - 2.5f), new Vector2(sx + 3.6f, sy + 2.5f), spkBrush, 1.5f);
            }
            else
            {
                dc.DrawLine(new Vector2(sx + 3.9f, sy - 2.4f), new Vector2(sx + 3.9f, sy + 2.4f), spkBrush, 1.45f);
                if (_audio.VolumePercent >= 45)
                    dc.DrawLine(new Vector2(sx + 6.4f, sy - 4.0f), new Vector2(sx + 6.4f, sy + 4.0f), spkBrush, 1.45f);
            }
        }

        // Bold title + subtitle
        using var titleBrush = dc.CreateSolidColorBrush(primary);
        using var subBrush = dc.CreateSolidColorBrush(secondary);

        _cardTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Haut-parleurs", _cardTitleFont, new Vortice.Mathematics.Rect(56f, 16f, 150f, 19f), titleBrush);

        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(_audio.IsMuted ? "Son coupé · cliquer l'icône" : (_subtitleText ?? "Audio système"), _subFont,
            new Vortice.Mathematics.Rect(56f, 34f, 165f, 15f), subBrush);

        string pctTxt = _audio.IsMuted ? "Muet" : $"{_audio.VolumePercent}%";
        DrawValuePillBadge(dc, w - 74f, 22f, 54f, 24f, pctTxt, dark, _audio.IsMuted ? macRed : primary, _audio.IsMuted);

        // Thick Apple Electric Blue (#0A84FF) Liquid Glass full-pill bar
        float frac = _audio.IsMuted ? 0f : _audio.VolumePercent / 100f;
        Color4 blueFill = _audio.IsMuted
            ? new Color4(0.45f, 0.48f, 0.54f, 0.85f)
            : new Color4(0.04f, 0.52f, 1.00f, 0.96f);
        DrawThickPillBar(dc, _pillTrackRect, frac, blueFill, dark);
    }

    private void DrawValuePillBadge(ID2D1DeviceContext dc, float x, float y, float w, float h, string text, bool dark, Color4 textColor, bool dangerTint)
    {
        var rect = new RectangleF(x, y, w, h);
        Color4 bgCol = dangerTint
            ? new Color4(1.00f, 0.37f, 0.34f, 0.16f)
            : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
        Color4 rimCol = dangerTint
            ? new Color4(1.00f, 0.37f, 0.34f, 0.34f)
            : (dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.09f));

        using var bg = dc.CreateSolidColorBrush(bgCol);
        using var rim = dc.CreateSolidColorBrush(rimCol);
        using var txt = dc.CreateSolidColorBrush(textColor);

        var rr = new RoundedRectangle(rect, h * 0.5f, h * 0.5f);
        dc.FillRoundedRectangle(rr, bg);
        dc.DrawRoundedRectangle(rr, rim, 0.75f);

        _cardPctFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(text, _cardPctFont, new Vortice.Mathematics.Rect(x, y, w, h), txt);
    }

    private void DrawThickPillBar(ID2D1DeviceContext dc, RectangleF track, float fraction, Color4 fillColor, bool dark)
    {
        float r = track.Height * 0.5f;
        fraction = Math.Clamp(fraction, 0f, 1f);

        // Recessed translucent Liquid Glass track with crisp specular hairline rim
        Color4 trackCol = dark
            ? (_sliderHovered || _isDraggingSlider ? new Color4(1f, 1f, 1f, 0.18f) : new Color4(1f, 1f, 1f, 0.12f))
            : new Color4(0f, 0f, 0f, 0.10f);
        Color4 trackRim = dark
            ? new Color4(1f, 1f, 1f, 0.17f)
            : new Color4(0f, 0f, 0f, 0.12f);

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
            using (var fillBrush = dc.CreateSolidColorBrush(fillColor))
                dc.FillRectangle(new Vortice.RawRectF(track.X, track.Y, track.X + fillW, track.Bottom), fillBrush);

            // Subtle top specular Liquid Glass sheen on the filled pill bar
            GradientStop[] sheenStops =
            [
                new GradientStop(0.0f, new Color4(1f, 1f, 1f, 0.28f)),
                new GradientStop(0.5f, new Color4(1f, 1f, 1f, 0.04f)),
                new GradientStop(1.0f, new Color4(0f, 0f, 0f, 0.08f))
            ];
            using (var stopCol = dc.CreateGradientStopCollection(sheenStops))
            using (var sheen = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(track.X, track.Y), new Vector2(track.X, track.Bottom)), stopCol))
            {
                dc.FillRectangle(new Vortice.RawRectF(track.X, track.Y, track.X + fillW, track.Bottom), sheen);
            }

            dc.PopLayer();
        }

        using (var rimBrush = dc.CreateSolidColorBrush(trackRim))
            dc.DrawRoundedRectangle(new RoundedRectangle(track, r, r), rimBrush, 0.85f);
    }

    private void DrawMenuContent(
        ID2D1DeviceContext dc, float w, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
        using var blueBrush = dc.CreateSolidColorBrush(macBlue);
        using var dangerBrush = dc.CreateSolidColorBrush(macRed);
        using var blueSelBrush = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.82f : 0.90f));
        using var dangerSelBrush = dc.CreateSolidColorBrush(new Color4(macRed.R, macRed.G, macRed.B, dark ? 0.82f : 0.88f));

        // Optional macOS frosted header strip (shows real app icon when right-clicking an app!)
        if (!string.IsNullOrWhiteSpace(_menuHeader))
        {
            float hx = 14f;
            float hy = 12f;
            float textStartX = hx;

            if (_headerIconHandle != 0)
            {
                var iconBox = new RectangleF(hx, hy + 1f, 24f, 24f);
                using (var ibg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(1f, 1f, 1f, 0.55f)))
                    dc.FillRoundedRectangle(new RoundedRectangle(iconBox, 7f, 7f), ibg);
                using (var irim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.08f)))
                    dc.DrawRoundedRectangle(new RoundedRectangle(iconBox, 7f, 7f), irim, 0.75f);

                using ID2D1Bitmap? appBmp = _d2d.CreateBitmapFromHIcon(dc, _headerIconHandle);
                if (appBmp is not null)
                    dc.DrawBitmap(appBmp, new Vortice.RawRectF(iconBox.X + 3f, iconBox.Y + 3f, iconBox.Right - 3f, iconBox.Bottom - 3f),
                        1f, InterpolationMode.HighQualityCubic, null, null);

                textStartX = iconBox.Right + 10f;
            }

            _headerFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(_menuHeader, _headerFont, new Vortice.Mathematics.Rect(textStartX, hy, w - textStartX - 14f, 26f), primaryBrush);
        }

        // Draw macOS grouped frosted card containers (identical style to GlassSettingsWindow!)
        foreach (var groupRect in _menuGroupCards)
            DrawGroupedCard(dc, groupRect, dark, 11.5f);

        // Draw menu rows inside their grouped cards
        for (int h = 0; h < _hitRects.Count; h++)
        {
            var (rect, itemIdx) = _hitRects[h];
            GlassMenuEntry item = _menuItems[itemIdx];
            bool hovered = _hoveredIndex == itemIdx;

            // Subtle hairline divider between items inside the same group card
            if (h > 0 && _hitRects[h - 1].Index == itemIdx - 1 && !hovered && _hoveredIndex != _hitRects[h - 1].Index)
                DrawRowDivider(dc, rect.X - 4f, rect.Y - 1f, rect.Width + 8f, dark);

            if (hovered)
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 8.5f, 8.5f), item.IsDanger ? dangerSelBrush : blueSelBrush);

            ID2D1Brush fgBrush = hovered ? whiteBrush : (item.IsDanger ? dangerBrush : primaryBrush);
            ID2D1Brush iconBrush = hovered ? whiteBrush : (item.IsDanger ? dangerBrush : (item.IsChecked ? blueBrush : secondaryBrush));

            // Left check mark or crisp Direct2D vector icon
            float iconCx = rect.X + 16f;
            float iconCy = rect.Y + rect.Height * 0.5f;
            if (item.IsChecked)
            {
                dc.DrawLine(new Vector2(iconCx - 4.0f, iconCy + 0.2f), new Vector2(iconCx - 1.0f, iconCy + 3.2f), hovered ? whiteBrush : blueBrush, 1.8f);
                dc.DrawLine(new Vector2(iconCx - 1.0f, iconCy + 3.2f), new Vector2(iconCx + 4.4f, iconCy - 3.2f), hovered ? whiteBrush : blueBrush, 1.8f);
            }
            else if (item.Icon != GlassMenuIcon.None)
            {
                DrawMenuVectorIcon(dc, item.Icon, iconCx, iconCy, iconBrush);
            }

            float textLeft = rect.X + (item.Icon != GlassMenuIcon.None || item.IsChecked ? 32f : 14f);
            float rightReserve = string.IsNullOrEmpty(item.Shortcut) ? 12f : 102f;

            _itemFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(
                item.Label,
                _itemFont,
                new Vortice.Mathematics.Rect(textLeft, rect.Y, rect.Width - (textLeft - rect.X) - rightReserve, rect.Height),
                fgBrush);

            if (!string.IsNullOrEmpty(item.Shortcut))
            {
                float pillW = MathF.Min(92f, MathF.Max(46f, item.Shortcut.Length * 5.8f + 14f));
                var pillRect = new RectangleF(rect.Right - pillW - 6f, rect.Y + 5f, pillW, rect.Height - 10f);
                using var pillBg = dc.CreateSolidColorBrush(hovered
                    ? new Color4(1f, 1f, 1f, 0.20f)
                    : (dark ? new Color4(1f, 1f, 1f, 0.07f) : new Color4(0f, 0f, 0f, 0.06f)));
                dc.FillRoundedRectangle(new RoundedRectangle(pillRect, 6f, 6f), pillBg);

                _subFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(item.Shortcut, _subFont,
                    new Vortice.Mathematics.Rect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height),
                    hovered ? whiteBrush : secondaryBrush);
            }
        }
    }

    private static void DrawMenuVectorIcon(ID2D1DeviceContext dc, GlassMenuIcon icon, float cx, float cy, ID2D1Brush brush)
    {
        switch (icon)
        {
            case GlassMenuIcon.Window:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.5f, cy - 4.5f, 11f, 9f), 2f, 2f), brush, 1.3f);
                dc.DrawLine(new Vector2(cx - 5.2f, cy - 1.5f), new Vector2(cx + 5.2f, cy - 1.5f), brush, 1.1f);
                break;

            case GlassMenuIcon.Launch:
                dc.DrawLine(new Vector2(cx - 4f, cy + 4f), new Vector2(cx + 4f, cy - 4f), brush, 1.45f);
                dc.DrawLine(new Vector2(cx - 0.5f, cy - 4f), new Vector2(cx + 4f, cy - 4f), brush, 1.45f);
                dc.DrawLine(new Vector2(cx + 4f, cy - 4f), new Vector2(cx + 4f, cy + 0.5f), brush, 1.45f);
                break;

            case GlassMenuIcon.Close:
                dc.DrawLine(new Vector2(cx - 4f, cy - 4f), new Vector2(cx + 4f, cy + 4f), brush, 1.55f);
                dc.DrawLine(new Vector2(cx + 4f, cy - 4f), new Vector2(cx - 4f, cy + 4f), brush, 1.55f);
                break;

            case GlassMenuIcon.MoveLeft:
                dc.DrawLine(new Vector2(cx + 4.5f, cy), new Vector2(cx - 4.5f, cy), brush, 1.45f);
                dc.DrawLine(new Vector2(cx - 1.2f, cy - 3.4f), new Vector2(cx - 4.6f, cy), brush, 1.45f);
                dc.DrawLine(new Vector2(cx - 1.2f, cy + 3.4f), new Vector2(cx - 4.6f, cy), brush, 1.45f);
                break;

            case GlassMenuIcon.MoveRight:
                dc.DrawLine(new Vector2(cx - 4.5f, cy), new Vector2(cx + 4.5f, cy), brush, 1.45f);
                dc.DrawLine(new Vector2(cx + 1.2f, cy - 3.4f), new Vector2(cx + 4.6f, cy), brush, 1.45f);
                dc.DrawLine(new Vector2(cx + 1.2f, cy + 3.4f), new Vector2(cx + 4.6f, cy), brush, 1.45f);
                break;

            case GlassMenuIcon.Unpin:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.8f, 4.8f), brush, 1.35f);
                dc.DrawLine(new Vector2(cx - 2.6f, cy), new Vector2(cx + 2.6f, cy), brush, 1.45f);
                break;

            case GlassMenuIcon.Pin:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.8f, 4.8f), brush, 1.35f);
                dc.DrawLine(new Vector2(cx - 2.6f, cy), new Vector2(cx + 2.6f, cy), brush, 1.4f);
                dc.DrawLine(new Vector2(cx, cy - 2.6f), new Vector2(cx, cy + 2.6f), brush, 1.4f);
                break;

            case GlassMenuIcon.Settings:
                dc.DrawLine(new Vector2(cx - 5f, cy - 2.4f), new Vector2(cx + 5f, cy - 2.4f), brush, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 1.8f, cy - 2.4f), 2.0f, 2.0f), brush);
                dc.DrawLine(new Vector2(cx - 5f, cy + 2.4f), new Vector2(cx + 5f, cy + 2.4f), brush, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.8f, cy + 2.4f), 2.0f, 2.0f), brush);
                break;

            case GlassMenuIcon.Theme:
                dc.DrawEllipse(new Ellipse(new Vector2(cx - 1.8f, cy - 1.2f), 3.2f, 3.2f), brush, 1.25f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 1.8f, cy + 1.2f), 3.0f, 3.0f), brush);
                break;

            case GlassMenuIcon.Compact:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.5f, cy - 2.6f, 11f, 5.2f), 2.6f, 2.6f), brush, 1.3f);
                break;

            case GlassMenuIcon.Taskbar:
            case GlassMenuIcon.Monitor:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.5f, cy - 4.4f, 11f, 8.8f), 1.8f, 1.8f), brush, 1.25f);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 3.2f, cy + 1.4f, 6.4f, 1.6f), 0.8f, 0.8f), brush);
                break;

            case GlassMenuIcon.Calendar:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5f, cy - 4.5f, 10f, 9f), 1.8f, 1.8f), brush, 1.25f);
                dc.DrawLine(new Vector2(cx - 5f, cy - 1.5f), new Vector2(cx + 5f, cy - 1.5f), brush, 1.1f);
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 1.8f), 1.3f, 1.3f), brush);
                break;

            case GlassMenuIcon.Paste:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.2f, cy - 4.6f, 8.4f, 9.6f), 1.6f, 1.6f), brush, 1.25f);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 2.2f, cy - 5.8f, 4.4f, 2.2f), 0.9f, 0.9f), brush);
                break;

            case GlassMenuIcon.Globe:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.8f, 4.8f), brush, 1.25f);
                dc.DrawLine(new Vector2(cx - 4.6f, cy), new Vector2(cx + 4.6f, cy), brush, 1.0f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.2f, 4.8f), brush, 1.0f);
                break;

            case GlassMenuIcon.Refresh:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.4f, 4.4f), brush, 1.35f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 3.2f, cy - 3.0f), 1.6f, 1.6f), brush);
                break;

            case GlassMenuIcon.Folder:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.4f, cy - 3.4f, 10.8f, 7.6f), 1.6f, 1.6f), brush, 1.25f);
                dc.DrawLine(new Vector2(cx - 5.2f, cy - 3.4f), new Vector2(cx - 1.2f, cy - 5.0f), brush, 1.25f);
                break;

            case GlassMenuIcon.Power:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.6f), 4.4f, 4.4f), brush, 1.35f);
                dc.DrawLine(new Vector2(cx, cy - 5.2f), new Vector2(cx, cy + 0.2f), brush, 1.5f);
                break;
        }
    }

    private void DrawBackgroundAppsContent(
        ID2D1DeviceContext dc, float w, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
        using var blueBrush = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.80f : 0.88f));
        using var tileBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.055f) : new Color4(1f, 1f, 1f, 0.42f));
        using var tileRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.08f));

        _headerFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Arrière-plan", _headerFont, new Vortice.Mathematics.Rect(14f, 10f, w - 64f, 20f), primaryBrush);
        DrawValuePillBadge(dc, w - 44f, 10f, 32f, 20f, $"{_bgApps.Count}", dark, primary, false);

        // macOS grouped frosted card around the tile grid
        DrawGroupedCard(dc, _bgGridCardRect, dark, 12f);

        if (_bgApps.Count == 0)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucune app en arrière-plan détectée", _subFont,
                new Vortice.Mathematics.Rect(_bgGridCardRect.X + 8f, _bgGridCardRect.Y + 10f, _bgGridCardRect.Width - 16f, 26f), secondaryBrush);
        }
        else
        {
            for (int i = 0; i < _hitRects.Count; i++)
            {
                var (rect, appIdx) = _hitRects[i];
                var app = _bgApps[appIdx];
                bool hovered = _hoveredIndex == appIdx;

                var rr = new RoundedRectangle(rect, 10f, 10f);
                dc.FillRoundedRectangle(rr, hovered ? blueBrush : tileBg);
                dc.DrawRoundedRectangle(rr, tileRim, 0.75f);

                float iconSize = 24f;
                float ix = rect.X + (rect.Width - iconSize) * 0.5f;
                float iy = rect.Y + 8f;
                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, app.IconHandle);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);

                string shortName = app.Name.Length <= 8 ? app.Name : app.Name[..7] + "…";
                _subFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(shortName, _subFont,
                    new Vortice.Mathematics.Rect(rect.X + 2f, rect.Bottom - 18f, rect.Width - 4f, 15f),
                    hovered ? whiteBrush : secondaryBrush);
            }
        }

        // macOS Liquid Glass footer pill button ("Réglages GlassBar…")
        var fRr = new RoundedRectangle(_footerBtnRect, 10f, 10f);
        dc.FillRoundedRectangle(fRr, _footerHovered ? blueBrush : tileBg);
        dc.DrawRoundedRectangle(fRr, tileRim, 0.8f);

        DrawMenuVectorIcon(dc, GlassMenuIcon.Settings, _footerBtnRect.X + 22f, _footerBtnRect.Y + _footerBtnRect.Height * 0.5f,
            _footerHovered ? whiteBrush : primaryBrush);

        _itemFont.TextAlignment = TextAlignment.Center;
        dc.DrawText("Réglages GlassBar…", _itemFont,
            new Vortice.Mathematics.Rect(_footerBtnRect.X + 12f, _footerBtnRect.Y, _footerBtnRect.Width - 12f, _footerBtnRect.Height),
            _footerHovered ? whiteBrush : primaryBrush);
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

            case 0x0215: // WM_CAPTURECHANGED
                _isDraggingSlider = false;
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
