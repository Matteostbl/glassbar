using System.Diagnostics;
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
    Folder,
    Widgets,
    Style,
    Size,
    Position,
    Animations,
    Image
}

internal sealed record GlassMenuEntry(
    string Label,
    bool IsChecked = false,
    bool IsSeparator = false,
    bool IsDanger = false,
    string? Shortcut = null,
    Action? OnClick = null,
    GlassMenuIcon Icon = GlassMenuIcon.None,
    bool HasSubmenu = false,
    IReadOnlyList<GlassMenuEntry>? SubItems = null);

internal enum GlassPopupMode
{
    Menu,
    BackgroundApps,
    AudioControl,
    BrightnessControl
}

/// <summary>
/// Authentic macOS Liquid Glass floating popup window:
/// 1) Single-surface translucent macOS Context Menus (clean typography, thin hairline section dividers,
///    subtle chevrons &amp; right-aligned shortcuts, crisp macOS #0A84FF selection bar — zero nested card clutter)
/// 2) Background / Tray Apps Flyout above '^'
/// 3) Clean single-surface macOS Control Center Liquid Glass Audio &amp; Brightness cards
/// </summary>
internal sealed class GlassPopupWindow : IDisposable
{
    private const float PadDip = 22f;

    private readonly string _windowClassName;
    private readonly MonitorDescriptor _monitor;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly CompositionBrush _glassBrush;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly Action _onClosed;
    private readonly bool _isChildSubmenu;
    private readonly Action? _onRootCloseRequested;

    private readonly int _winScreenX;
    private readonly int _winScreenY;
    private readonly float _cardWDip;
    private readonly float _cardHDip;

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

    // Cascading hover submenu state
    private GlassPopupWindow? _childSubmenu;
    private int _openSubmenuIndex = -1;
    private bool _isSpawningChild;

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

    // Flat macOS / Lucent cascading menu layout
    private readonly List<float> _separatorYs = [];
    private readonly List<(RectangleF Rect, int Index)> _hitRects = [];
    private bool _menuHasAnyCheckmark;
    private bool _menuHasAnyIcon;
    private RectangleF _footerBtnRect;
    private int _hoveredIndex = -1;
    private bool _footerHovered;
    private bool _trackingLeave;
    private bool _disposed;

    // 144Hz gliding selection highlight pill for menus
    private readonly HighResFramePacer _framePacer;
    private volatile bool _animActive;
    private long _lastAnimTicks;
    private float _highlightY = -1f;
    private float _highlightAlpha;
    private bool _highlightDanger;

    private readonly IDWriteTextFormat _itemFont;
    private readonly IDWriteTextFormat _shortcutFont;
    private readonly IDWriteTextFormat _headerFont;
    private readonly IDWriteTextFormat _cardTitleFont;
    private readonly IDWriteTextFormat _cardPctFont;
    private readonly IDWriteTextFormat _subFont;

    public nint Hwnd { get; }
    public bool ClosedByMenuAction { get; private set; }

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
        Action onClosed,
        bool isChildSubmenu = false,
        int childParentCardLeftPx = 0,
        int childParentCardRightPx = 0,
        Action? onRootCloseRequested = null)
    {
        _windowClassName = windowClassName;
        _monitor = monitor;
        _compositor = compositor;
        _d2d = d2d;
        _glassBrush = glassBrush;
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
        _isChildSubmenu = isChildSubmenu;
        _onRootCloseRequested = onRootCloseRequested;

        string font = theme.Typography.FontFamily;
        var dw = _d2d;

        // Crisp Lucent/macOS menu typography
        _itemFont = dw.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 14.8f);
        _itemFont.ParagraphAlignment = ParagraphAlignment.Center;
        _itemFont.WordWrapping = WordWrapping.NoWrap;

        _shortcutFont = dw.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 13.0f);
        _shortcutFont.ParagraphAlignment = ParagraphAlignment.Center;
        _shortcutFont.WordWrapping = WordWrapping.NoWrap;

        _headerFont = dw.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 13.6f);
        _headerFont.ParagraphAlignment = ParagraphAlignment.Center;
        _headerFont.WordWrapping = WordWrapping.NoWrap;

        _cardTitleFont = dw.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 15.2f);
        _cardTitleFont.ParagraphAlignment = ParagraphAlignment.Center;
        _cardTitleFont.WordWrapping = WordWrapping.NoWrap;

        _cardPctFont = dw.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 14.6f);
        _cardPctFont.ParagraphAlignment = ParagraphAlignment.Center;
        _cardPctFont.WordWrapping = WordWrapping.NoWrap;

        _subFont = dw.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12.2f);
        _subFont.ParagraphAlignment = ParagraphAlignment.Center;
        _subFont.WordWrapping = WordWrapping.NoWrap;

        var (cardW, cardH) = ComputeLayout();
        _cardWDip = cardW;
        _cardHDip = cardH;
        float cardRadius = mode switch
        {
            GlassPopupMode.Menu => 14f,
            GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl => 18f,
            _ => 14f
        };

        float winWDip = cardW + PadDip * 2f;
        float winHDip = cardH + PadDip * 2f;
        int winWPx = (int)MathF.Ceiling(winWDip * _dpiScale);
        int winHPx = (int)MathF.Ceiling(winHDip * _dpiScale);
        int padFullPx = (int)MathF.Round(PadDip * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int idealX;
        int idealY;
        bool submenuOpenedRight = true;
        if (isChildSubmenu)
        {
            int gapPx = (int)MathF.Round(5f * _dpiScale);
            int cardWPx = (int)MathF.Ceiling(cardW * _dpiScale);
            int rightCardX = childParentCardRightPx + gapPx;
            int leftCardX = childParentCardLeftPx - gapPx - cardWPx;
            submenuOpenedRight = rightCardX + cardWPx <= monitor.Bounds.Right - 6;
            int chosenCardX = submenuOpenedRight ? rightCardX : leftCardX;
            idealX = chosenCardX - padFullPx;
            idealY = anchorScreenY - padFullPx - (int)MathF.Round(6f * _dpiScale);
        }
        else
        {
            idealX = anchorScreenX - winWPx / 2;
            idealY = anchorScreenY - winHPx + padPx;
        }

        int winX = Math.Clamp(idealX, monitor.Bounds.Left - padPx, monitor.Bounds.Right - winWPx + padPx);
        int winY = Math.Clamp(idealY, monitor.Bounds.Top - padPx, monitor.Bounds.Bottom - winHPx + padPx);
        _winScreenX = winX;
        _winScreenY = winY;

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP |
            (isChildSubmenu ? NativeWin32.WS_EX_NOACTIVATE : 0u);

        uint style = isChildSubmenu
            ? NativeWin32.WS_POPUP
            : (NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE);

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, isChildSubmenu ? "GlassBarSubmenu" : "GlassBarPopup", style,
            winX, winY, winWPx, winHPx,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassPopupWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winWPx, winHPx);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.14f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, cardW, cardH, cardRadius, _dpiScale, animatePosition: false);
        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, monitor.RefreshRateHz, $"GlassPopup-{monitor.RefreshRateHz}Hz");
        Redraw();
        if (isChildSubmenu)
        {
            NativeWin32.ShowWindow(Hwnd, 4 /* SW_SHOWNOACTIVATE */);
            _card.PlaySubmenuEntranceAnimation(slideFromLeft: submenuOpenedRight);
        }
        else
        {
            _card.PlayEntranceAnimation();
        }

        if (!isChildSubmenu)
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
        _separatorYs.Clear();

        if (_mode == GlassPopupMode.Menu)
        {
            _menuHasAnyCheckmark = _menuItems.Any(m => m.IsChecked);
            _menuHasAnyIcon = _menuItems.Any(m => m.Icon != GlassMenuIcon.None);
            bool hasLongShortcut = _menuItems.Any(m => (m.Shortcut?.Length ?? 0) > 10);
            bool hasLongLabel = _menuItems.Any(m => m.Label.Length > 26);

            float cardW = _isChildSubmenu
                ? (hasLongLabel ? 270f : 228f)
                : (hasLongShortcut ? 326f : (hasLongLabel || _menuHasAnyIcon ? 304f : 276f));

            const float padY = 7f;
            const float padX = 7f;
            float rowH = _menuHasAnyIcon ? 37f : 33f;
            const float sepH = 12f;

            float y = padY;

            if (!string.IsNullOrWhiteSpace(_menuHeader))
            {
                y += 30f;
                _separatorYs.Add(y + sepH * 0.5f);
                y += sepH;
            }

            for (int i = 0; i < _menuItems.Count; i++)
            {
                if (_menuItems[i].IsSeparator)
                {
                    _separatorYs.Add(y + sepH * 0.5f);
                    y += sepH;
                }
                else
                {
                    _hitRects.Add((new RectangleF(padX, y, cardW - padX * 2f, rowH), i));
                    y += rowH;
                }
            }

            return (cardW, y + padY);
        }

        if (_mode is GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl)
        {
            // Clean single-surface macOS Control Center Liquid Glass card (no nested boxes)
            const float cardW = 282f;
            const float cardH = 96f;
            _muteBtnRect = new RectangleF(14f, 13f, 26f, 26f);
            _pillTrackRect = new RectangleF(14f, 52f, cardW - 28f, 26f);
            return (cardW, cardH);
        }

        // BackgroundApps
        {
            const int cols = 4;
            const float cellW = 68f;
            const float cellH = 64f;
            const float gap = 8f;
            const float pad = 12f;
            float cardW = pad * 2f + cols * cellW + (cols - 1) * gap;

            float y = 38f;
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
            float footerY = gridBottom + 12f;
            _footerBtnRect = new RectangleF(pad, footerY, cardW - pad * 2f, 34f);
            return (cardW, footerY + 34f + pad);
        }
    }

    private void Redraw()
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.95f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.76f, 0.80f, 0.87f, 0.62f) : new Color4(0.22f, 0.25f, 0.30f, 0.58f);
        var macBlue = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);   // macOS #FF5F57

        float radius = _mode switch
        {
            GlassPopupMode.Menu => 10f,
            GlassPopupMode.AudioControl or GlassPopupMode.BrightnessControl => 18f,
            _ => 14f
        };

        _card.Redraw((dc, w, h) =>
        {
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

    /// <summary>
    /// Authentic macOS menu (like Apple menu / Dock menu):
    /// Single unified translucent glass sheet, crisp regular text, hairline dividers only between sections,
    /// subtle right-aligned shortcuts &amp; chevrons, macOS #0A84FF selection pill on hover.
    /// </summary>
    private void DrawMenuContent(
        ID2D1DeviceContext dc, float w, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var iconMutedBrush = dc.CreateSolidColorBrush(dark ? new Color4(0.84f, 0.87f, 0.93f, 0.78f) : new Color4(0.22f, 0.25f, 0.30f, 0.78f));
        using var dangerBrush = dc.CreateSolidColorBrush(macRed);
        using var shortcutBrush = dc.CreateSolidColorBrush(dark ? new Color4(0.84f, 0.87f, 0.92f, 0.48f) : new Color4(0.18f, 0.21f, 0.26f, 0.46f));
        using var chevronBrush = dc.CreateSolidColorBrush(dark ? new Color4(0.88f, 0.91f, 0.96f, 0.58f) : new Color4(0.16f, 0.19f, 0.24f, 0.56f));
        using var hoverFillBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.075f));
        using var dangerHoverBrush = dc.CreateSolidColorBrush(new Color4(macRed.R, macRed.G, macRed.B, dark ? 0.18f : 0.12f));
        using var sepBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.09f));

        // Clean compact optional header
        if (!string.IsNullOrWhiteSpace(_menuHeader))
        {
            float hx = 14f;
            float hy = 7f;

            if (_headerIconHandle != 0)
            {
                using ID2D1Bitmap? appBmp = _d2d.CreateBitmapFromHIcon(dc, _headerIconHandle);
                if (appBmp is not null)
                    dc.DrawBitmap(appBmp, new Vortice.RawRectF(hx, hy + 6f, hx + 18f, hy + 24f),
                        1f, InterpolationMode.HighQualityCubic, null, null);
                hx += 24f;
            }

            _headerFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(_menuHeader, _headerFont, new Vortice.Mathematics.Rect(hx, hy, w - hx - 14f, 30f), secondaryBrush);
        }

        // Thin hairline section separators
        foreach (float sy in _separatorYs)
            dc.DrawLine(new Vector2(14f, sy), new Vector2(w - 14f, sy), sepBrush, 0.85f);

        float textPadLeft = _menuHasAnyIcon ? 36f : (_menuHasAnyCheckmark ? 28f : 12f);

        // 144Hz silky gliding selection highlight pill
        int activeHighlightIdx = _hoveredIndex >= 0 ? _hoveredIndex : _openSubmenuIndex;
        if (_highlightAlpha > 0.01f && _hitRects.Count > 0)
        {
            var sampleRect = _hitRects[0].Rect;
            float pillY = _highlightY >= 0f ? _highlightY : sampleRect.Y;
            var glideRect = new RectangleF(sampleRect.X, pillY, sampleRect.Width, sampleRect.Height);
            Color4 pillCol = _highlightDanger
                ? new Color4(macRed.R, macRed.G, macRed.B, (dark ? 0.18f : 0.12f) * _highlightAlpha)
                : (dark ? new Color4(1f, 1f, 1f, 0.11f * _highlightAlpha) : new Color4(0f, 0f, 0f, 0.075f * _highlightAlpha));
            using var glideBrush = dc.CreateSolidColorBrush(pillCol);
            dc.FillRoundedRectangle(new RoundedRectangle(glideRect, 8f, 8f), glideBrush);
        }

        for (int h = 0; h < _hitRects.Count; h++)
        {
            var (rect, itemIdx) = _hitRects[h];
            GlassMenuEntry item = _menuItems[itemIdx];
            bool hasSub = item.HasSubmenu || (item.SubItems is { Count: > 0 });
            bool highlighted = activeHighlightIdx == itemIdx;

            float cy = rect.Y + rect.Height * 0.5f;

            if (_menuHasAnyIcon && item.Icon != GlassMenuIcon.None)
            {
                float icx = rect.X + 15f;
                DrawMenuIcon(dc, item.Icon, icx, cy, item.IsDanger ? dangerBrush : (highlighted ? primaryBrush : iconMutedBrush));
            }
            else if (item.IsChecked)
            {
                float cx = rect.X + 12f;
                var chkBrush = primaryBrush;
                dc.DrawLine(new Vector2(cx - 3.6f, cy + 0.1f), new Vector2(cx - 0.9f, cy + 2.8f), chkBrush, 1.5f);
                dc.DrawLine(new Vector2(cx - 0.9f, cy + 2.8f), new Vector2(cx + 3.8f, cy - 2.9f), chkBrush, 1.5f);
            }

            float rightReserve = hasSub ? 24f : (string.IsNullOrEmpty(item.Shortcut) ? 10f : 110f);
            _itemFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(
                item.Label,
                _itemFont,
                new Vortice.Mathematics.Rect(rect.X + textPadLeft, rect.Y, rect.Width - textPadLeft - rightReserve, rect.Height),
                item.IsDanger ? dangerBrush : primaryBrush);

            if (!string.IsNullOrEmpty(item.Shortcut))
            {
                _shortcutFont.TextAlignment = TextAlignment.Trailing;
                dc.DrawText(
                    item.Shortcut,
                    _shortcutFont,
                    new Vortice.Mathematics.Rect(rect.Right - 114f, rect.Y, 105f, rect.Height),
                    shortcutBrush);
            }
            else if (hasSub)
            {
                float cx = rect.Right - 11.5f;
                var chev = highlighted ? primaryBrush : chevronBrush;
                dc.DrawLine(new Vector2(cx - 2.3f, cy - 3.7f), new Vector2(cx + 1.6f, cy), chev, 1.45f);
                dc.DrawLine(new Vector2(cx + 1.6f, cy), new Vector2(cx - 2.3f, cy + 3.7f), chev, 1.45f);
            }
        }
    }

    private static void DrawMenuIcon(ID2D1DeviceContext dc, GlassMenuIcon icon, float cx, float cy, ID2D1Brush b)
    {
        switch (icon)
        {
            case GlassMenuIcon.Widgets: // 2x2 outlined rounded squares
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy - 5.2f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.25f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.9f, cy - 5.2f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.25f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy + 0.9f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.25f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.9f, cy + 0.9f, 4.3f, 4.3f), 1.1f, 1.1f), b, 1.25f);
                break;

            case GlassMenuIcon.Style:
            case GlassMenuIcon.Theme: // Palette
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 5.6f, 5.6f), b, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.2f, cy - 1.5f), 1.0f, 1.0f), b);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 1.4f, cy - 2.3f), 1.0f, 1.0f), b);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.6f, cy + 2.2f), 1.0f, 1.0f), b);
                break;

            case GlassMenuIcon.Size:
            case GlassMenuIcon.Compact: // Diagonal ruler
                dc.DrawLine(new Vector2(cx - 4.8f, cy + 2.0f), new Vector2(cx + 2.0f, cy - 4.8f), b, 1.3f);
                dc.DrawLine(new Vector2(cx - 2.0f, cy + 4.8f), new Vector2(cx + 4.8f, cy - 2.0f), b, 1.3f);
                dc.DrawLine(new Vector2(cx - 4.8f, cy + 2.0f), new Vector2(cx - 2.0f, cy + 4.8f), b, 1.3f);
                dc.DrawLine(new Vector2(cx + 2.0f, cy - 4.8f), new Vector2(cx + 4.8f, cy - 2.0f), b, 1.3f);
                dc.DrawLine(new Vector2(cx - 1.8f, cy - 0.8f), new Vector2(cx - 0.4f, cy + 0.6f), b, 1.15f);
                dc.DrawLine(new Vector2(cx + 0.4f, cy - 3.0f), new Vector2(cx + 1.8f, cy - 1.6f), b, 1.15f);
                break;

            case GlassMenuIcon.Position:
            case GlassMenuIcon.Monitor: // Stacked layers
                dc.DrawLine(new Vector2(cx, cy - 5.2f), new Vector2(cx + 5.6f, cy - 2.2f), b, 1.25f);
                dc.DrawLine(new Vector2(cx + 5.6f, cy - 2.2f), new Vector2(cx, cy + 0.8f), b, 1.25f);
                dc.DrawLine(new Vector2(cx, cy + 0.8f), new Vector2(cx - 5.6f, cy - 2.2f), b, 1.25f);
                dc.DrawLine(new Vector2(cx - 5.6f, cy - 2.2f), new Vector2(cx, cy - 5.2f), b, 1.25f);
                dc.DrawLine(new Vector2(cx - 5.2f, cy + 1.2f), new Vector2(cx, cy + 4.0f), b, 1.25f);
                dc.DrawLine(new Vector2(cx, cy + 4.0f), new Vector2(cx + 5.2f, cy + 1.2f), b, 1.25f);
                break;

            case GlassMenuIcon.Animations: // Lightning bolt
                dc.DrawLine(new Vector2(cx + 1.2f, cy - 5.6f), new Vector2(cx - 3.8f, cy + 0.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx - 3.8f, cy + 0.6f), new Vector2(cx + 0.4f, cy + 0.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx + 0.4f, cy + 0.6f), new Vector2(cx - 1.2f, cy + 5.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx - 1.2f, cy + 5.6f), new Vector2(cx + 3.8f, cy - 0.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx + 3.8f, cy - 0.6f), new Vector2(cx - 0.4f, cy - 0.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx - 0.4f, cy - 0.6f), new Vector2(cx + 1.2f, cy - 5.6f), b, 1.35f);
                break;

            case GlassMenuIcon.Settings: // Gear
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.8f, 2.8f), b, 1.35f);
                for (int i = 0; i < 6; i++)
                {
                    float ang = i * MathF.PI / 3f;
                    dc.DrawLine(
                        new Vector2(cx + MathF.Cos(ang) * 4.0f, cy + MathF.Sin(ang) * 4.0f),
                        new Vector2(cx + MathF.Cos(ang) * 5.8f, cy + MathF.Sin(ang) * 5.8f),
                        b, 1.45f);
                }
                break;

            case GlassMenuIcon.Power: // Power icon
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.8f), 4.8f, 4.8f), b, 1.35f);
                dc.DrawLine(new Vector2(cx, cy - 5.4f), new Vector2(cx, cy + 0.2f), b, 1.45f);
                break;

            case GlassMenuIcon.Pin: // Pin / Plus circle
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 5.2f, 5.2f), b, 1.3f);
                dc.DrawLine(new Vector2(cx - 2.6f, cy), new Vector2(cx + 2.6f, cy), b, 1.3f);
                dc.DrawLine(new Vector2(cx, cy - 2.6f), new Vector2(cx, cy + 2.6f), b, 1.3f);
                break;

            case GlassMenuIcon.Image: // Picture frame + mountain + tiny '+' (matching screenshot!)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.6f, cy - 4.4f, 10.6f, 9.2f), 1.6f, 1.6f), b, 1.25f);
                dc.DrawLine(new Vector2(cx - 4.4f, cy + 3.6f), new Vector2(cx - 1.4f, cy + 0.4f), b, 1.2f);
                dc.DrawLine(new Vector2(cx - 1.4f, cy + 0.4f), new Vector2(cx + 0.8f, cy + 2.4f), b, 1.2f);
                dc.DrawLine(new Vector2(cx + 0.8f, cy + 2.4f), new Vector2(cx + 2.6f, cy + 0.8f), b, 1.2f);
                dc.DrawLine(new Vector2(cx + 2.6f, cy + 0.8f), new Vector2(cx + 4.4f, cy + 3.4f), b, 1.2f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.4f, cy - 1.8f), 1.1f, 1.1f), b);
                // Small '+' at top-right corner
                dc.DrawLine(new Vector2(cx + 3.4f, cy - 5.2f), new Vector2(cx + 6.4f, cy - 5.2f), b, 1.25f);
                dc.DrawLine(new Vector2(cx + 4.9f, cy - 6.7f), new Vector2(cx + 4.9f, cy - 3.7f), b, 1.25f);
                break;

            default:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.5f, 4.5f), b, 1.3f);
                break;
        }
    }

    /// <summary>
    /// Clean single-surface macOS Control Center Liquid Glass Brightness Card:
    /// Sun icon + Luminosité + clean right-aligned % + thick pure-white Liquid Glass pill bar.
    /// </summary>
    private void DrawBrightnessPillCard(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary)
    {
        float scx = 24f;
        float scy = 26f;
        using (var sunBrush = dc.CreateSolidColorBrush(primary))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(scx, scy), 3.8f, 3.8f), sunBrush, 1.55f);
            for (int i = 0; i < 8; i++)
            {
                float rad = i * MathF.PI / 4f;
                dc.DrawLine(
                    new Vector2(scx + MathF.Cos(rad) * 6.0f, scy + MathF.Sin(rad) * 6.0f),
                    new Vector2(scx + MathF.Cos(rad) * 8.1f, scy + MathF.Sin(rad) * 8.1f),
                    sunBrush, 1.55f);
            }
        }

        using var titleBrush = dc.CreateSolidColorBrush(primary);
        using var pctBrush = dc.CreateSolidColorBrush(secondary);

        _cardTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Luminosité", _cardTitleFont, new Vortice.Mathematics.Rect(42f, 14f, 160f, 24f), titleBrush);

        _cardPctFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText($"{_brightnessPercent}%", _cardPctFont, new Vortice.Mathematics.Rect(w - 76f, 14f, 62f, 24f), pctBrush);

        Color4 fillCol = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(1f, 1f, 1f, 0.98f);
        DrawThickPillBar(dc, _pillTrackRect, _brightnessPercent / 100f, fillCol, dark);
    }

    /// <summary>
    /// Clean single-surface macOS Control Center Liquid Glass Audio Card:
    /// Clickable circular frosted mute icon + Haut-parleurs + clean right-aligned % + thick #0A84FF pill bar.
    /// </summary>
    private void DrawAudioPillCard(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed)
    {
        float bcx = _muteBtnRect.X + _muteBtnRect.Width * 0.5f;
        float bcy = _muteBtnRect.Y + _muteBtnRect.Height * 0.5f;

        Color4 circleBg = _audio.IsMuted
            ? new Color4(macRed.R, macRed.G, macRed.B, _muteHovered ? 0.36f : 0.22f)
            : (dark
                ? (_muteHovered ? new Color4(1f, 1f, 1f, 0.18f) : new Color4(1f, 1f, 1f, 0.08f))
                : (_muteHovered ? new Color4(0f, 0f, 0f, 0.12f) : new Color4(0f, 0f, 0f, 0.06f)));

        using (var cBrush = dc.CreateSolidColorBrush(circleBg))
            dc.FillEllipse(new Ellipse(new Vector2(bcx, bcy), 13f, 13f), cBrush);

        using (var spkBrush = dc.CreateSolidColorBrush(_audio.IsMuted ? macRed : primary))
        {
            float sx = bcx - 1.5f;
            float sy = bcy;
            using (var cone = _d2d.D2DFactory.CreatePathGeometry())
            {
                using (var sink = cone.Open())
                {
                    sink.BeginFigure(new Vector2(sx - 5.0f, sy - 2.2f), FigureBegin.Filled);
                    sink.AddLine(new Vector2(sx - 2.2f, sy - 2.2f));
                    sink.AddLine(new Vector2(sx + 1.2f, sy - 5.1f));
                    sink.AddLine(new Vector2(sx + 1.2f, sy + 5.1f));
                    sink.AddLine(new Vector2(sx - 2.2f, sy + 2.2f));
                    sink.AddLine(new Vector2(sx - 5.0f, sy + 2.2f));
                    sink.EndFigure(FigureEnd.Closed);
                    sink.Close();
                }
                dc.FillGeometry(cone, spkBrush);
            }

            if (_audio.IsMuted || _audio.VolumePercent == 0)
            {
                dc.DrawLine(new Vector2(sx + 3.5f, sy - 2.4f), new Vector2(sx + 7.1f, sy + 2.4f), spkBrush, 1.45f);
                dc.DrawLine(new Vector2(sx + 7.1f, sy - 2.4f), new Vector2(sx + 3.5f, sy + 2.4f), spkBrush, 1.45f);
            }
            else
            {
                dc.DrawLine(new Vector2(sx + 3.8f, sy - 2.3f), new Vector2(sx + 3.8f, sy + 2.3f), spkBrush, 1.4f);
                if (_audio.VolumePercent >= 45)
                    dc.DrawLine(new Vector2(sx + 6.2f, sy - 3.9f), new Vector2(sx + 6.2f, sy + 3.9f), spkBrush, 1.4f);
            }
        }

        using var titleBrush = dc.CreateSolidColorBrush(primary);
        using var pctBrush = dc.CreateSolidColorBrush(_audio.IsMuted ? macRed : secondary);

        _cardTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Haut-parleurs", _cardTitleFont, new Vortice.Mathematics.Rect(48f, 14f, 150f, 24f), titleBrush);

        _cardPctFont.TextAlignment = TextAlignment.Trailing;
        string pctTxt = _audio.IsMuted ? "Muet" : $"{_audio.VolumePercent}%";
        dc.DrawText(pctTxt, _cardPctFont, new Vortice.Mathematics.Rect(w - 76f, 14f, 62f, 24f), pctBrush);

        float frac = _audio.IsMuted ? 0f : _audio.VolumePercent / 100f;
        Color4 blueFill = _audio.IsMuted
            ? new Color4(0.45f, 0.48f, 0.54f, 0.82f)
            : new Color4(macBlue.R, macBlue.G, macBlue.B, 0.95f);
        DrawThickPillBar(dc, _pillTrackRect, frac, blueFill, dark);
    }

    private void DrawThickPillBar(ID2D1DeviceContext dc, RectangleF track, float fraction, Color4 fillColor, bool dark)
    {
        float r = track.Height * 0.5f;
        fraction = Math.Clamp(fraction, 0f, 1f);

        Color4 trackCol = dark
            ? (_sliderHovered || _isDraggingSlider ? new Color4(1f, 1f, 1f, 0.20f) : new Color4(1f, 1f, 1f, 0.13f))
            : new Color4(0f, 0f, 0f, 0.10f);
        Color4 trackRim = dark
            ? new Color4(1f, 1f, 1f, 0.18f)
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

            // Soft Liquid Glass top sheen on the active pill fill
            GradientStop[] sheenStops =
            [
                new GradientStop(0.0f, new Color4(1f, 1f, 1f, 0.24f)),
                new GradientStop(0.55f, new Color4(1f, 1f, 1f, 0.02f)),
                new GradientStop(1.0f, new Color4(0f, 0f, 0f, 0.06f))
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

    private void DrawBackgroundAppsContent(
        ID2D1DeviceContext dc, float w, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
        using var blueBrush = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.84f : 0.90f));
        using var tileHoverBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.06f));
        using var sepBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.10f));

        _headerFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Applications en arrière-plan", _headerFont, new Vortice.Mathematics.Rect(12f, 8f, w - 50f, 20f), secondaryBrush);
        _subFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText($"{_bgApps.Count}", _subFont, new Vortice.Mathematics.Rect(w - 42f, 8f, 30f, 20f), secondaryBrush);

        if (_bgApps.Count == 0)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucune app en arrière-plan", _subFont, new Vortice.Mathematics.Rect(10f, 36f, w - 20f, 24f), secondaryBrush);
        }
        else
        {
            for (int i = 0; i < _hitRects.Count; i++)
            {
                var (rect, appIdx) = _hitRects[i];
                var app = _bgApps[appIdx];
                bool hovered = _hoveredIndex == appIdx;

                if (hovered)
                    dc.FillRoundedRectangle(new RoundedRectangle(rect, 9f, 9f), tileHoverBg);

                float iconSize = 24f;
                float ix = rect.X + (rect.Width - iconSize) * 0.5f;
                float iy = rect.Y + 7f;
                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, app.IconHandle);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);

                string shortName = app.Name.Length <= 8 ? app.Name : app.Name[..7] + "…";
                _subFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(shortName, _subFont,
                    new Vortice.Mathematics.Rect(rect.X + 2f, rect.Bottom - 17f, rect.Width - 4f, 14f),
                    hovered ? primaryBrush : secondaryBrush);
            }
        }

        dc.DrawLine(new Vector2(12f, _footerBtnRect.Y - 5f), new Vector2(w - 12f, _footerBtnRect.Y - 5f), sepBrush, 0.9f);
        if (_footerHovered)
            dc.FillRoundedRectangle(new RoundedRectangle(_footerBtnRect, 6f, 6f), blueBrush);

        _itemFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Réglages GlassBar…", _itemFont,
            new Vortice.Mathematics.Rect(_footerBtnRect.X + 8f, _footerBtnRect.Y, _footerBtnRect.Width - 28f, _footerBtnRect.Height),
            _footerHovered ? whiteBrush : primaryBrush);

        // macOS chevron on right
        float cx = _footerBtnRect.Right - 10f;
        float cy = _footerBtnRect.Y + _footerBtnRect.Height * 0.5f;
        var chevBrush = _footerHovered ? whiteBrush : secondaryBrush;
        dc.DrawLine(new Vector2(cx - 2.4f, cy - 3.6f), new Vector2(cx + 1.6f, cy), chevBrush, 1.45f);
        dc.DrawLine(new Vector2(cx + 1.6f, cy), new Vector2(cx - 2.4f, cy + 3.6f), chevBrush, 1.45f);
    }

    public bool TryHandleMessage(nint hwnd, uint msg, nint wParam, nint lParam, out nint result)
    {
        if (hwnd == Hwnd)
        {
            result = HandleMessage(msg, wParam, lParam);
            return true;
        }
        if (_childSubmenu is not null && _childSubmenu.TryHandleMessage(hwnd, msg, wParam, lParam, out result))
            return true;

        result = 0;
        return false;
    }

    private bool IsOwnedInChain(nint hwnd) =>
        hwnd != 0 && (hwnd == Hwnd || (_childSubmenu is not null && _childSubmenu.IsOwnedInChain(hwnd)));

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_APP_VSYNC_TICK:
                _framePacer.AcknowledgeTick();
                StepAnimations();
                return 0;

            case HostWin32.WM_MOUSEACTIVATE when _isChildSubmenu:
                return HostWin32.MA_NOACTIVATE;

            case HostWin32.WM_ACTIVATE:
                if (!_isChildSubmenu && !_isSpawningChild && (wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                {
                    if (!IsOwnedInChain(lParam))
                        Close();
                }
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
                    EnsureAnimRunning();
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

            if (_mode == GlassPopupMode.Menu)
            {
                SyncHoverSubmenu(nextHover);
                EnsureAnimRunning();
            }

            Redraw();
        }
    }

    private void EnsureAnimRunning()
    {
        if (_disposed || _animActive || _mode != GlassPopupMode.Menu) return;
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
        dt = Math.Clamp(dt, 0.001f, 0.04f);

        int activeIdx = _hoveredIndex >= 0 ? _hoveredIndex : _openSubmenuIndex;
        bool hasTarget = false;
        float targetY = _highlightY;
        bool targetDanger = false;

        if (activeIdx >= 0)
        {
            foreach (var (rect, idx) in _hitRects)
            {
                if (idx == activeIdx)
                {
                    targetY = rect.Y;
                    targetDanger = _menuItems[idx].IsDanger;
                    hasTarget = true;
                    break;
                }
            }
        }

        bool stillMoving = false;
        float targetAlpha = hasTarget ? 1f : 0f;
        if (hasTarget && _highlightY < 0f)
            _highlightY = targetY;

        if (hasTarget)
        {
            _highlightDanger = targetDanger;
            float dy = targetY - _highlightY;
            if (MathF.Abs(dy) > 0.15f)
            {
                _highlightY += dy * (1f - MathF.Exp(-28f * dt));
                stillMoving = true;
            }
            else _highlightY = targetY;
        }

        float da = targetAlpha - _highlightAlpha;
        if (MathF.Abs(da) > 0.008f)
        {
            _highlightAlpha += da * (1f - MathF.Exp(-24f * dt));
            stillMoving = true;
        }
        else _highlightAlpha = targetAlpha;

        if (!stillMoving)
        {
            _animActive = false;
            _framePacer.Stop();
        }

        Redraw();
    }

    private void SyncHoverSubmenu(int hoveredIndex)
    {
        if (hoveredIndex < 0 || hoveredIndex >= _menuItems.Count)
            return;

        var item = _menuItems[hoveredIndex];
        if (item.SubItems is { Count: > 0 })
        {
            if (_openSubmenuIndex == hoveredIndex && _childSubmenu is not null)
                return;

            CloseChildSubmenu();

            RectangleF rowRect = default;
            foreach (var (r, idx) in _hitRects)
            {
                if (idx == hoveredIndex) { rowRect = r; break; }
            }

            int cardLeftPx = _winScreenX + (int)MathF.Round(PadDip * _dpiScale);
            int cardRightPx = cardLeftPx + (int)MathF.Ceiling(_cardWDip * _dpiScale);
            int rowTopScreenY = _winScreenY + (int)MathF.Round((PadDip + rowRect.Y) * _dpiScale);

            _openSubmenuIndex = hoveredIndex;
            _isSpawningChild = true;
            try
            {
                _childSubmenu = new GlassPopupWindow(
                    _windowClassName, _monitor,
                    anchorScreenX: cardRightPx,
                    anchorScreenY: rowTopScreenY,
                    _compositor, _d2d, _glassBrush, _theme,
                    GlassPopupMode.Menu,
                    null, 0, null,
                    item.SubItems, [], null, default, 0, null, null,
                    onClosed: () =>
                    {
                        _childSubmenu = null;
                        _openSubmenuIndex = -1;
                    },
                    isChildSubmenu: true,
                    childParentCardLeftPx: cardLeftPx,
                    childParentCardRightPx: cardRightPx,
                    onRootCloseRequested: _onRootCloseRequested ?? Close);
            }
            finally
            {
                _isSpawningChild = false;
            }
        }
        else if (_childSubmenu is not null)
        {
            CloseChildSubmenu();
        }
    }

    private void CloseChildSubmenu()
    {
        if (_childSubmenu is not null)
        {
            var child = _childSubmenu;
            _childSubmenu = null;
            _openSubmenuIndex = -1;
            child.Dispose();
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
            if (_hoveredIndex >= 0 && _hoveredIndex < _menuItems.Count)
            {
                var clickedItem = _menuItems[_hoveredIndex];
                if (clickedItem.SubItems is { Count: > 0 } && clickedItem.OnClick is null)
                {
                    SyncHoverSubmenu(_hoveredIndex);
                    return;
                }

                Action? action = clickedItem.OnClick;
                ClosedByMenuAction = action is not null;
                if (_isChildSubmenu && _onRootCloseRequested is not null)
                    _onRootCloseRequested();
                else
                    Close();
                action?.Invoke();
                return;
            }
            Close();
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

        CloseChildSubmenu();

        if (_isDraggingSlider)
            HostWin32.ReleaseCapture();

        _animActive = false;
        _framePacer.Dispose();
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _itemFont.Dispose();
        _shortcutFont.Dispose();
        _headerFont.Dispose();
        _cardTitleFont.Dispose();
        _cardPctFont.Dispose();
        _subFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
