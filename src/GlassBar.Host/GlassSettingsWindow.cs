using System.Diagnostics;
using System.Drawing;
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
/// Authentic macOS System Settings window rendered in 100% native GPU Liquid Glassmorphism.
/// Features macOS traffic lights, draggable titlebar, frosted sidebar, grouped inset cards,
/// iOS/macOS green pill toggle switches, segmented controls, and real-time live sliders.
/// </summary>
internal sealed class GlassSettingsWindow : IDisposable
{
    private const float PadDip = 26f;
    private const float CardW = 812f;
    private const float CardH = 604f;
    private const float SidebarW = 224f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private readonly PinnedAppsStore _pinnedStore;
    private readonly PinnedAppIconService _pinnedIcons;
    private readonly GoogleCalendarProvider _calendarProvider;

    private readonly Action _onAppearanceChanged;
    private readonly Action _onLayoutOrMonitorsChanged;
    private readonly Action _onToggleNativeTaskbar;
    private readonly Action _onPinnedAppsChanged;
    private readonly Action _onPasteCalendarIcs;
    private readonly Action _onTestCalendarToast;
    private readonly Action _onQuit;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _windowCard;

    private GlassTheme _theme;
    private float _dpiScale;
    private int _winX;
    private int _winY;
    private int _activeTab; // 0=Apparence, 1=Dock, 2=Applications, 3=Widgets, 4=Système
    private bool _disposed;

    // Dragging state (window move & slider drag)
    private bool _isDraggingWindow;
    private HostWin32.POINT _dragStartCursor;
    private int _dragStartWinX;
    private int _dragStartWinY;

    private string? _draggingSliderId;
    private RectangleF _draggingSliderTrack;
    private string? _hoveredControlId;
    private bool _trackingLeave;

    // 144Hz gliding sidebar selection pill + tab content transition
    private readonly HighResFramePacer _framePacer;
    private volatile bool _animActive;
    private long _lastAnimTicks;
    private float _sidebarPillY = 58f;
    private float _tabTransT = 1f;

    private readonly record struct ControlHit(string Id, RectangleF Rect, string Kind, float Min = 0, float Max = 1, Action? OnClick = null, Action<float>? OnSlide = null);
    private readonly List<ControlHit> _hits = [];

    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _sidebarFont;
    private readonly IDWriteTextFormat _labelFont;
    private readonly IDWriteTextFormat _subFont;
    private readonly IDWriteTextFormat _valueFont;
    private readonly IDWriteTextFormat _btnFont;

    public nint Hwnd { get; }

    public GlassSettingsWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush sharedGlassBrush,
        GlassTheme theme,
        GlassBarSettings settings,
        PinnedAppsStore pinnedStore,
        PinnedAppIconService pinnedIcons,
        GoogleCalendarProvider calendarProvider,
        Action onAppearanceChanged,
        Action onLayoutOrMonitorsChanged,
        Action onToggleNativeTaskbar,
        Action onPinnedAppsChanged,
        Action onPasteCalendarIcs,
        Action onTestCalendarToast,
        Action onQuit,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _settings = settings;
        _pinnedStore = pinnedStore;
        _pinnedIcons = pinnedIcons;
        _calendarProvider = calendarProvider;
        _onAppearanceChanged = onAppearanceChanged;
        _onLayoutOrMonitorsChanged = onLayoutOrMonitorsChanged;
        _onToggleNativeTaskbar = onToggleNativeTaskbar;
        _onPinnedAppsChanged = onPinnedAppsChanged;
        _onPasteCalendarIcs = onPasteCalendarIcs;
        _onTestCalendarToast = onTestCalendarToast;
        _onQuit = onQuit;
        _onClosed = onClosed;
        _dpiScale = monitor.ScaleFactor;

        string font = theme.Typography.FontFamily;
        var dw = _d2d;
        _titleFont = MakeFmt(dw, font, FontWeight.Bold, 19.0f);
        _sectionFont = MakeFmt(dw, font, FontWeight.SemiBold, 13.2f);
        _sidebarFont = MakeFmt(dw, font, FontWeight.Medium, 14.4f);
        _labelFont = MakeFmt(dw, font, FontWeight.Normal, 14.2f);
        _subFont = MakeFmt(dw, font, FontWeight.Normal, 12.2f);
        _valueFont = MakeFmt(dw, font, FontWeight.SemiBold, 13.2f);
        _btnFont = MakeFmt(dw, font, FontWeight.Medium, 13.4f);

        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);
        _winX = monitor.Bounds.Left + (monitor.Bounds.Width - winW) / 2;
        _winY = monitor.Bounds.Top + (monitor.Bounds.Height - winH) / 2;

        uint exStyle = NativeWin32.WS_EX_TOPMOST | NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "Réglages GlassBar", style,
            _winX, _winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassSettingsWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _windowCard = new LiquidGlassCapsule(_compositor, _d2d, sharedGlassBrush, theme)
        {
            TintOpacityMultiplier = 0.16f,
            UseFrostedStyle = true
        };
        _windowCard.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_windowCard.RootVisual);
        _windowCard.SetBounds(PadDip, PadDip, CardW, CardH, 18f, _dpiScale, animatePosition: false);
        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, monitor.RefreshRateHz, $"GlassSettings-{monitor.RefreshRateHz}Hz");

        Redraw();
        _windowCard.PlayEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);
    }

    private static IDWriteTextFormat MakeFmt(Direct2DContext dw, string font, FontWeight w, float size)
    {
        var f = dw.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush glassBrush)
    {
        if (_disposed) return;
        _theme = theme;
        _windowCard.UpdateGlassBrush(glassBrush);
        _windowCard.ApplyTheme(theme);
        Redraw();
    }

    public void RefreshUi()
    {
        if (!_disposed) Redraw();
    }

    private void Redraw()
    {
        if (_disposed) return;

        _hits.Clear();
        bool dark = _theme.IsDark;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var macGreen = new Color4(0.19f, 0.82f, 0.35f, 1f); // macOS #30D158
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);   // macOS #FF5F57

        _windowCard.Redraw((dc, w, h) =>
        {
            // Ultra-airy translucent macOS System Settings Frosted Glass base
            Color4 mainGlass = dark ? new Color4(0.07f, 0.09f, 0.14f, 0.02f) : new Color4(0.95f, 0.97f, 1f, 0.06f);
            Color4 sidebarGlass = dark ? new Color4(1f, 1f, 1f, 0.025f) : new Color4(1f, 1f, 1f, 0.14f);
            Color4 hairline = dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.08f);

            using (var bg = dc.CreateSolidColorBrush(mainGlass))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 17.5f, 17.5f), bg);

            // Frosted left sidebar panel (clipped cleanly to left half)
            using (var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(new RectangleF(1f, 1f, w - 2f, h - 2f), 17f, 17f)))
            {
                var lp = new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0, 0, SidebarW, h),
                    GeometricMask = clipGeo,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1.0f,
                    LayerOptions = LayerOptions1.None
                };
                dc.PushLayer(lp, null!);
                using (var sbBrush = dc.CreateSolidColorBrush(sidebarGlass))
                    dc.FillRectangle(new Vortice.RawRectF(0, 0, SidebarW, h), sbBrush);
                dc.PopLayer();
            }

            // Vertical macOS sidebar hairline
            using (var hl = dc.CreateSolidColorBrush(hairline))
                dc.DrawLine(new Vector2(SidebarW, 1f), new Vector2(SidebarW, h - 1f), hl, 0.9f);

            DrawTrafficLightsAndSidebar(dc, w, dark, primary, secondary, accent);
            DrawActiveTabContent(dc, w, h, dark, primary, secondary, accent, macGreen, macRed);
        });
    }

    private void DrawTrafficLightsAndSidebar(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 accent)
    {
        // Clean harmonized top-right Windows-style window controls (Minimize '—' & Close '✕')
        const float btnSize = 28f;
        const float btnY = 16f;
        var closeRect = new RectangleF(w - 16f - btnSize, btnY, btnSize, btnSize);
        var minRect = new RectangleF(closeRect.X - 8f - btnSize, btnY, btnSize, btnSize);

        _hits.Add(new ControlHit("min_win", minRect, "btn", OnClick: () => NativeWin32.ShowWindow(Hwnd, NativeWin32.SW_MINIMIZE)));
        _hits.Add(new ControlHit("close", closeRect, "btn", OnClick: Close));

        bool minHover = _hoveredControlId == "min_win";
        Color4 minBg = dark
            ? new Color4(1f, 1f, 1f, minHover ? 0.14f : 0.06f)
            : new Color4(0f, 0f, 0f, minHover ? 0.10f : 0.05f);
        using (var mb = dc.CreateSolidColorBrush(minBg))
            dc.FillEllipse(new Ellipse(new Vector2(minRect.X + btnSize * 0.5f, minRect.Y + btnSize * 0.5f), btnSize * 0.5f, btnSize * 0.5f), mb);
        using (var mLine = dc.CreateSolidColorBrush(minHover ? primary : secondary))
            dc.DrawLine(
                new Vector2(minRect.X + 9f, minRect.Y + btnSize * 0.5f),
                new Vector2(minRect.Right - 9f, minRect.Y + btnSize * 0.5f),
                mLine, 1.5f);

        bool closeHover = _hoveredControlId == "close";
        Color4 closeBg = closeHover
            ? new Color4(0.95f, 0.27f, 0.25f, 0.94f)
            : (dark ? new Color4(1f, 1f, 1f, 0.06f) : new Color4(0f, 0f, 0f, 0.05f));
        using (var cb = dc.CreateSolidColorBrush(closeBg))
            dc.FillEllipse(new Ellipse(new Vector2(closeRect.X + btnSize * 0.5f, closeRect.Y + btnSize * 0.5f), btnSize * 0.5f, btnSize * 0.5f), cb);
        using (var xBrush = dc.CreateSolidColorBrush(closeHover ? new Color4(1f, 1f, 1f, 0.98f) : secondary))
        {
            float cx = closeRect.X + btnSize * 0.5f;
            float cy = closeRect.Y + btnSize * 0.5f;
            dc.DrawLine(new Vector2(cx - 4.2f, cy - 4.2f), new Vector2(cx + 4.2f, cy + 4.2f), xBrush, 1.55f);
            dc.DrawLine(new Vector2(cx + 4.2f, cy - 4.2f), new Vector2(cx - 4.2f, cy + 4.2f), xBrush, 1.55f);
        }

        // Sidebar Header (cleanly aligned with right-panel section title!)
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        _sectionFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Réglages GlassBar", _sectionFont, new Vortice.Mathematics.Rect(18f, 22f, SidebarW - 28f, 22f), sBrush);

        (string Name, Color4 BadgeCol)[] tabs =
        [
            ("Apparence", new Color4(0.36f, 0.38f, 0.96f, 1f)),
            ("Dock & Écrans", new Color4(0.04f, 0.56f, 0.98f, 1f)),
            ("Applications", new Color4(0.66f, 0.34f, 0.96f, 1f)),
            ("Widgets", new Color4(0.18f, 0.78f, 0.42f, 1f)),
            ("Système", new Color4(0.96f, 0.56f, 0.14f, 1f))
        ];

        // Gliding 144Hz active tab highlight pill behind sidebar items
        var glidePillRect = new RectangleF(10f, _sidebarPillY, SidebarW - 20f, 36f);
        using (var selBrush = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, dark ? 0.78f : 0.88f)))
            dc.FillRoundedRectangle(new RoundedRectangle(glidePillRect, 10f, 10f), selBrush);

        float y = 58f;
        for (int i = 0; i < tabs.Length; i++)
        {
            int idx = i;
            var rowRect = new RectangleF(10f, y, SidebarW - 20f, 36f);
            string id = $"tab_{i}";
            _hits.Add(new ControlHit(id, rowRect, "btn", OnClick: () =>
            {
                if (_activeTab != idx)
                {
                    _activeTab = idx;
                    _tabTransT = 0f;
                    EnsureAnimRunning();
                    Redraw();
                }
            }));

            bool selected = _activeTab == i;
            bool hovered = _hoveredControlId == id;

            if (!selected && hovered)
            {
                using var hovBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
                dc.FillRoundedRectangle(new RoundedRectangle(rowRect, 10f, 10f), hovBrush);
            }

            // macOS rounded square icon badge with crisp native Direct2D vector glyph
            var iconRect = new RectangleF(rowRect.X + 8f, rowRect.Y + 7f, 22f, 22f);
            using (var badge = dc.CreateSolidColorBrush(selected ? new Color4(1f, 1f, 1f, 0.24f) : tabs[i].BadgeCol))
                dc.FillRoundedRectangle(new RoundedRectangle(iconRect, 6f, 6f), badge);

            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
            float accLuma = 0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B;
            using var activeLabelBrush = dc.CreateSolidColorBrush(accLuma > 0.72f ? new Color4(0.08f, 0.09f, 0.12f, 0.96f) : new Color4(1f, 1f, 1f, 0.98f));
            DrawSidebarBadgeIcon(dc, i, iconRect.X + iconRect.Width * 0.5f, iconRect.Y + iconRect.Height * 0.5f, selected ? activeLabelBrush : whiteBrush);

            _sidebarFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(tabs[i].Name, _sidebarFont,
                new Vortice.Mathematics.Rect(iconRect.Right + 10f, rowRect.Y, rowRect.Width - 44f, rowRect.Height),
                selected ? activeLabelBrush : pBrush);

            y += 40f;
        }

        // Subtle version footer at bottom of sidebar
        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("GlassBar · Windows 11", _subFont, new Vortice.Mathematics.Rect(18f, CardH - 28f, SidebarW - 28f, 18f), sBrush);
    }

    private static void DrawSidebarBadgeIcon(ID2D1DeviceContext dc, int tabIndex, float cx, float cy, ID2D1Brush brush)
    {
        switch (tabIndex)
        {
            case 0: // Apparence: overlapping translucent circles (macOS Appearance / liquid glass)
                dc.DrawEllipse(new Ellipse(new Vector2(cx - 2.2f, cy - 1.5f), 3.6f, 3.6f), brush, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.2f, cy + 1.5f), 3.4f, 3.4f), brush);
                break;

            case 1: // Dock & Écrans: display frame with bottom dock pill
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6f, cy - 4.8f, 12f, 9.6f), 2f, 2f), brush, 1.3f);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 3.6f, cy + 1.6f, 7.2f, 1.8f), 0.9f, 0.9f), brush);
                break;

            case 2: // Applications: 2x2 macOS Launchpad rounded squares
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy - 5.2f, 4.4f, 4.4f), 1.2f, 1.2f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.8f, cy - 5.2f, 4.4f, 4.4f), 1.2f, 1.2f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy + 0.8f, 4.4f, 4.4f), 1.2f, 1.2f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.8f, cy + 0.8f, 4.4f, 4.4f), 1.2f, 1.2f), brush);
                break;

            case 3: // Widgets: macOS bento widget layout
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.5f, cy - 5f, 5f, 10f), 1.5f, 1.5f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.1f, cy - 5f, 4.4f, 4.4f), 1.4f, 1.4f), brush);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.1f, cy + 0.8f, 4.4f, 4.2f), 1.3f, 1.3f), brush, 1.2f);
                break;

            case 4: // Système: two macOS control sliders
                dc.DrawLine(new Vector2(cx - 5.5f, cy - 2.6f), new Vector2(cx + 5.5f, cy - 2.6f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 1.8f, cy - 2.6f), 2.1f, 2.1f), brush);
                dc.DrawLine(new Vector2(cx - 5.5f, cy + 2.6f), new Vector2(cx + 5.5f, cy + 2.6f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.8f, cy + 2.6f), 2.1f, 2.1f), brush);
                break;
        }
    }

    private void DrawActiveTabContent(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 accent, Color4 macGreen, Color4 macRed)
    {
        float x = SidebarW + 24f;
        float contentW = w - x - 24f;

        string[] titles = ["Apparence", "Dock & Écrans", "Applications épinglées", "Widgets", "Système & Performances"];
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        float t = Math.Clamp(_tabTransT, 0f, 1f);
        float ease = 1f - MathF.Pow(1f - t, 3f);
        bool animatingTab = t < 0.998f;
        Matrix3x2 saved = dc.Transform;
        if (animatingTab)
        {
            dc.PushLayer(new LayerParameters1
            {
                ContentBounds = new Vortice.RawRectF(SidebarW + 2f, 0f, w, h),
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = Math.Clamp(0.15f + 0.85f * ease, 0f, 1f)
            }, null!);
            dc.Transform = Matrix3x2.CreateTranslation(0f, (1f - ease) * 14f) * saved;
        }

        try
        {
            _titleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(titles[_activeTab], _titleFont, new Vortice.Mathematics.Rect(x, 18f, contentW, 28f), pBrush);

            float y = 58f;

            switch (_activeTab)
            {
                case 0: // Apparence
                    DrawAppearanceTab(dc, x, y, contentW, dark, primary, secondary, accent);
                    break;
                case 1: // Dock & Écrans
                    DrawDockTab(dc, x, y, contentW, dark, primary, secondary, accent, macGreen);
                    break;
                case 2: // Applications épinglées
                    DrawPinnedAppsTab(dc, x, y, contentW, dark, primary, secondary, accent, macRed);
                    break;
                case 3: // Widgets
                    DrawWidgetsTab(dc, x, y, contentW, dark, primary, secondary, accent, macGreen);
                    break;
                case 4: // Système
                    DrawSystemTab(dc, x, y, contentW, dark, primary, secondary, accent, macGreen, macRed);
                    break;
            }
        }
        finally
        {
            if (animatingTab)
            {
                dc.Transform = saved;
                dc.PopLayer();
            }
        }
    }

    private void DrawAppearanceTab(ID2D1DeviceContext dc, float x, float y, float w, bool dark, Color4 primary, Color4 secondary, Color4 accent)
    {
        // Group 1: Global Theme + UI Accent Color Swatches + 1-click Designer Material Presets (3 rows)
        const float topRowH = 44f;
        DrawGroupedCardBackground(dc, x, y, w, topRowH * 3, dark);
        DrawRowLabel(dc, x + 14f, y, 220f, topRowH, "Thème (Dock & Menus)", primary);
        DrawSegmentedControl(dc, x + w - 186f, y + 8f, 172f, 28f, "Sombre", "Clair", _theme.IsDark, dark, primary, accent,
            onLeft: () =>
            {
                _settings.ActiveThemeId = "liquid-glass-dark";
                _settings.StartMenuTheme = "dark";
                _settings.Save();
                _onAppearanceChanged();
            },
            onRight: () =>
            {
                _settings.ActiveThemeId = "liquid-glass-light";
                _settings.StartMenuTheme = "light";
                _settings.Save();
                _onAppearanceChanged();
            });
        DrawRowDivider(dc, x, y + topRowH, w, dark);

        // Row 2: Live UI Accent Color Swatches + Custom Windows Color Wheel '+'
        float accRowY = y + topRowH;
        DrawRowLabel(dc, x + 14f, accRowY, 175f, topRowH, "Couleur d’accent", primary);
        (string Id, string Hex)[] swatches =
        [
            ("acc_blue",    "#FF3A8EFF"),
            ("acc_indigo",  "#FF6366F1"),
            ("acc_violet",  "#FFA855F7"),
            ("acc_pink",    "#FFEC4899"),
            ("acc_coral",   "#FFFF5757"),
            ("acc_orange",  "#FFFF8A1F"),
            ("acc_emerald", "#FF22C55E"),
            ("acc_silver",  "#FFCBD5E1")
        ];

        const float dotSize = 22f;
        const float dotGap = 9f;
        int totalDots = swatches.Length + 1; // +1 for custom '+' color picker
        float dotsW = totalDots * dotSize + (totalDots - 1) * dotGap;
        float dotStartX = x + w - 14f - dotsW;
        float dotCy = accRowY + topRowH * 0.5f;
        bool matchedPresetSwatch = false;

        for (int i = 0; i < swatches.Length; i++)
        {
            var sw = swatches[i];
            float cx = dotStartX + i * (dotSize + dotGap) + dotSize * 0.5f;
            var hitR = new RectangleF(cx - 13f, dotCy - 13f, 26f, 26f);
            bool isSelected = string.Equals(_settings.AccentColorHex, sw.Hex, StringComparison.OrdinalIgnoreCase);
            if (isSelected) matchedPresetSwatch = true;
            bool isHov = _hoveredControlId == sw.Id;

            _hits.Add(new ControlHit(sw.Id, hitR, "btn", OnClick: () =>
            {
                _settings.AccentColorHex = sw.Hex;
                _settings.Save();
                _onAppearanceChanged();
            }));

            float rad = isSelected ? 9.5f : (isHov ? 10.2f : 9.0f);
            Color4 swCol = Direct2DContext.ToColor4(RgbaColor.ParseHex(sw.Hex));
            using (var sb = dc.CreateSolidColorBrush(swCol))
                dc.FillEllipse(new Ellipse(new Vector2(cx, dotCy), rad, rad), sb);

            if (isSelected)
            {
                using var ring = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.95f) : new Color4(0.12f, 0.14f, 0.18f, 0.92f));
                dc.DrawEllipse(new Ellipse(new Vector2(cx, dotCy), 12.2f, 12.2f), ring, 1.8f);
            }
            else if (isHov)
            {
                using var ring = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.45f) : new Color4(0f, 0f, 0f, 0.35f));
                dc.DrawEllipse(new Ellipse(new Vector2(cx, dotCy), 11.8f, 11.8f), ring, 1.3f);
            }
        }

        // Custom color picker '+' button
        {
            float cx = dotStartX + swatches.Length * (dotSize + dotGap) + dotSize * 0.5f;
            var hitR = new RectangleF(cx - 13f, dotCy - 13f, 26f, 26f);
            bool isCustomActive = !matchedPresetSwatch;
            bool isHov = _hoveredControlId == "acc_custom";

            _hits.Add(new ControlHit("acc_custom", hitR, "btn", OnClick: () =>
            {
                string? picked = HostWin32.BrowseForAccentColor(Hwnd, _settings.AccentColorHex);
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    _settings.AccentColorHex = picked;
                    _settings.Save();
                    _onAppearanceChanged();
                }
            }));

            Color4 customFill = isCustomActive
                ? accent
                : (dark ? new Color4(1f, 1f, 1f, isHov ? 0.20f : 0.12f) : new Color4(0f, 0f, 0f, isHov ? 0.15f : 0.09f));
            using (var cb = dc.CreateSolidColorBrush(customFill))
                dc.FillEllipse(new Ellipse(new Vector2(cx, dotCy), isHov ? 10.2f : 9.2f, isHov ? 10.2f : 9.2f), cb);

            using (var pb = dc.CreateSolidColorBrush(isCustomActive ? new Color4(1f, 1f, 1f, 0.96f) : primary))
            {
                dc.DrawLine(new Vector2(cx - 4.0f, dotCy), new Vector2(cx + 4.0f, dotCy), pb, 1.55f);
                dc.DrawLine(new Vector2(cx, dotCy - 4.0f), new Vector2(cx, dotCy + 4.0f), pb, 1.55f);
            }

            if (isCustomActive)
            {
                using var ring = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.95f) : new Color4(0.12f, 0.14f, 0.18f, 0.92f));
                dc.DrawEllipse(new Ellipse(new Vector2(cx, dotCy), 12.2f, 12.2f), ring, 1.8f);
            }
        }

        DrawRowDivider(dc, x, y + topRowH * 2, w, dark);

        // Row 3: 1-click glass presets
        float preRowY = y + topRowH * 2;
        DrawRowLabel(dc, x + 14f, preRowY, 175f, topRowH, "Style de verre", primary);
        (string Id, string Label, float Blur, float Frost, float DockOp, float MenuOp)[] presets =
        [
            ("pre_cristal", "Cristal", 16f, 22f, 14f, 52f),
            ("pre_givre",   "Givré",   34f, 68f, 24f, 74f),
            ("pre_fume",    "Fumé",    26f, 34f, 38f, 84f),
            ("pre_onyx",    "Onyx",    18f, 12f, 74f, 94f)
        ];
        float pillW = 74f;
        float pillGap = 6f;
        float totalPillsW = presets.Length * pillW + (presets.Length - 1) * pillGap;
        float px = x + w - 14f - totalPillsW;
        float py = preRowY + 8f;
        for (int i = 0; i < presets.Length; i++)
        {
            var p = presets[i];
            bool activePreset =
                MathF.Abs(_settings.BlurRadius - p.Blur) <= 2f &&
                MathF.Abs(_settings.FrostIntensityPercent - p.Frost) <= 5f &&
                MathF.Abs(_settings.TintOpacityPercent - p.DockOp) <= 5f &&
                MathF.Abs(_settings.MenuBackgroundOpacityPercent - p.MenuOp) <= 5f;
            DrawPillButton(dc, px + i * (pillW + pillGap), py, pillW, 28f, p.Id, p.Label, dark, primary, activePreset, () =>
            {
                _settings.BlurRadius = p.Blur;
                _settings.FrostIntensityPercent = p.Frost;
                _settings.TintOpacityPercent = p.DockOp;
                _settings.MenuBackgroundOpacityPercent = p.MenuOp;
                _settings.Save();
                _onAppearanceChanged();
            });
        }

        y += topRowH * 3 + 12f;

        // Group 2: Live Material Sliders — Blur, Frost, Black Background Opacity (Dock & Menus), Vibrance (5 rows)
        const float rH = 42f;
        DrawGroupedCardBackground(dc, x, y, w, rH * 5, dark);
        DrawSliderRow(dc, x, y, w, rH, "blur", "Intensité du flou", $"{_settings.BlurRadius:0} px",
            _settings.BlurRadius, 0f, 60f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v); if (MathF.Abs(r - _settings.BlurRadius) >= 0.5f) { _settings.BlurRadius = r; _onAppearanceChanged(); } });
        DrawRowDivider(dc, x, y + rH, w, dark);

        DrawSliderRow(dc, x, y + rH, w, rH, "frost", "Intensité du frost", $"{_settings.FrostIntensityPercent:0} %",
            _settings.FrostIntensityPercent, 0f, 100f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v); if (MathF.Abs(r - _settings.FrostIntensityPercent) >= 0.5f) { _settings.FrostIntensityPercent = r; _onAppearanceChanged(); } });
        DrawRowDivider(dc, x, y + rH * 2, w, dark);

        DrawSliderRow(dc, x, y + rH * 2, w, rH, "tint", "Opacité fond noir (Dock)", $"{_settings.TintOpacityPercent:0} %",
            _settings.TintOpacityPercent, 0f, 95f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v); if (MathF.Abs(r - _settings.TintOpacityPercent) >= 0.5f) { _settings.TintOpacityPercent = r; _onAppearanceChanged(); } });
        DrawRowDivider(dc, x, y + rH * 3, w, dark);

        DrawSliderRow(dc, x, y + rH * 3, w, rH, "menuop", "Opacité fond noir (Menus)", $"{_settings.MenuBackgroundOpacityPercent:0} %",
            _settings.MenuBackgroundOpacityPercent, 10f, 98f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v); if (MathF.Abs(r - _settings.MenuBackgroundOpacityPercent) >= 0.5f) { _settings.MenuBackgroundOpacityPercent = r; _onAppearanceChanged(); } });
        DrawRowDivider(dc, x, y + rH * 4, w, dark);

        DrawSliderRow(dc, x, y + rH * 4, w, rH, "sat", "Vibrance des couleurs", $"{_settings.Saturation:0.00}×",
            _settings.Saturation, 1.0f, 2.0f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v * 20f) / 20f; if (MathF.Abs(r - _settings.Saturation) >= 0.01f) { _settings.Saturation = r; _onAppearanceChanged(); } });

        y += rH * 5 + 12f;

        // Group 3: Geometry sliders (3 rows)
        DrawGroupedCardBackground(dc, x, y, w, rH * 3, dark);
        DrawSliderRow(dc, x, y, w, rH, "height", "Hauteur de la barre", $"{_settings.CapsuleHeight:0} px",
            _settings.CapsuleHeight, 44f, 78f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v); if (MathF.Abs(r - _settings.CapsuleHeight) >= 0.5f) { _settings.CapsuleHeight = r; _onAppearanceChanged(); } });
        DrawRowDivider(dc, x, y + rH, w, dark);

        DrawSliderRow(dc, x, y + rH, w, rH, "radius", "Arrondi des coins", $"{_settings.CornerRadius:0} px",
            _settings.CornerRadius, 10f, 34f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v); if (MathF.Abs(r - _settings.CornerRadius) >= 0.5f) { _settings.CornerRadius = r; _onAppearanceChanged(); } });
        DrawRowDivider(dc, x, y + rH * 2, w, dark);

        DrawSliderRow(dc, x, y + rH * 2, w, rH, "iconsize", "Taille des icônes", $"{_settings.IconSize:0} px",
            _settings.IconSize, 22f, 42f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v); if (MathF.Abs(r - _settings.IconSize) >= 0.5f) { _settings.IconSize = r; _onAppearanceChanged(); } });
    }

    private void DrawDockTab(ID2D1DeviceContext dc, float x, float y, float w, bool dark, Color4 primary, Color4 secondary, Color4 accent, Color4 macGreen)
    {
        const float rH = 42f;
        DrawGroupedCardBackground(dc, x, y, w, rH * 5, dark);
        DrawToggleRow(dc, x, y, w, rH, "hidewin", "Remplacer la barre Windows native", _settings.HideNativeTaskbar, dark, primary, macGreen,
            () => _onToggleNativeTaskbar());
        DrawRowDivider(dc, x, y + rH, w, dark);

        DrawToggleRow(dc, x, y + rH, w, rH, "startmenu", "Menu Démarrer Liquid Glass (clic + touche Win)", _settings.UseGlassStartMenu, dark, primary, macGreen,
            () => { _settings.UseGlassStartMenu = !_settings.UseGlassStartMenu; _settings.Save(); _onAppearanceChanged(); });
        DrawRowDivider(dc, x, y + rH * 2, w, dark);

        DrawToggleRow(dc, x, y + rH * 2, w, rH, "allmon", "Afficher sur tous les écrans (3 moniteurs)", _settings.ShowOnAllMonitors, dark, primary, macGreen,
            () => { _settings.ShowOnAllMonitors = !_settings.ShowOnAllMonitors; _settings.Save(); _onLayoutOrMonitorsChanged(); });
        DrawRowDivider(dc, x, y + rH * 3, w, dark);

        DrawToggleRow(dc, x, y + rH * 3, w, rH, "compact", "Mode Compact", _settings.IsCompactMode, dark, primary, macGreen,
            () => { _settings.IsCompactMode = !_settings.IsCompactMode; _settings.Save(); _onLayoutOrMonitorsChanged(); });
        DrawRowDivider(dc, x, y + rH * 4, w, dark);

        bool startupOn = StartupManager.IsEnabled();
        DrawToggleRow(dc, x, y + rH * 4, w, rH, "startup", "Lancer automatiquement avec Windows", startupOn, dark, primary, macGreen,
            () => { bool next = !StartupManager.IsEnabled(); StartupManager.SetEnabled(next); _settings.StartWithWindows = next; _settings.Save(); Redraw(); });

        y += rH * 5 + 12f;

        DrawGroupedCardBackground(dc, x, y, w, rH * 2, dark);
        DrawToggleRow(dc, x, y, w, rH, "anims", "Grossissement au survol façon macOS", _settings.EnableAnimations, dark, primary, macGreen,
            () => { _settings.EnableAnimations = !_settings.EnableAnimations; _settings.Save(); _onAppearanceChanged(); });
        DrawRowDivider(dc, x, y + rH, w, dark);

        DrawSliderRow(dc, x, y + rH, w, rH, "zoom", "Amplitude du grossissement", $"{_settings.HoverScale:0.00}×",
            _settings.HoverScale, 1.10f, 1.65f, dark, primary, secondary, accent,
            v => { float r = MathF.Round(v * 20f) / 20f; if (MathF.Abs(r - _settings.HoverScale) >= 0.01f) { _settings.HoverScale = r; _onAppearanceChanged(); } });

        y += rH * 2 + 12f;

        DrawGroupedCardBackground(dc, x, y, w, rH, dark);
        DrawRowLabel(dc, x + 14f, y, 310f, rH, "Glissez-déposez les éléments directement sur la barre", secondary);
        DrawPillButton(dc, x + w - 144f, y + 7f, 130f, 28f, "reset_order", "Réinitialiser l'ordre", dark, primary, false, () =>
        {
            _settings.ResetSectionOrder();
            _settings.Save();
            _onAppearanceChanged();
        });
    }

    private void DrawPinnedAppsTab(ID2D1DeviceContext dc, float x, float y, float w, bool dark, Color4 primary, Color4 secondary, Color4 accent, Color4 macRed)
    {
        var items = _pinnedStore.Items;
        int showCount = Math.Min(items.Count, 8);
        float rowH = 42f;
        float listH = Math.Max(rowH, showCount * rowH);

        DrawGroupedCardBackground(dc, x, y, w, listH, dark);

        if (showCount == 0)
        {
            DrawRowLabel(dc, x + 14f, y, w - 28f, rowH, "Aucune application épinglée.", secondary);
        }
        else
        {
            for (int i = 0; i < showCount; i++)
            {
                var pin = items[i];
                float ry = y + i * rowH;
                if (i > 0) DrawRowDivider(dc, x, ry, w, dark);

                if (pin.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
                {
                    float gx = x + 24f;
                    float gy = ry + 21f;
                    using var gb = dc.CreateSolidColorBrush(primary);
                    for (int t = 0; t < 8; t++)
                    {
                        float a = t * MathF.PI / 4f;
                        dc.DrawLine(new Vector2(gx + MathF.Cos(a) * 4.5f, gy + MathF.Sin(a) * 4.5f),
                                    new Vector2(gx + MathF.Cos(a) * 8.0f, gy + MathF.Sin(a) * 8.0f), gb, 2.2f);
                    }
                    dc.DrawEllipse(new Ellipse(new Vector2(gx, gy), 5.2f, 5.2f), gb, 2.2f);
                }
                else
                {
                    nint hIcon = _pinnedIcons.GetIconForPath(pin.ExecutablePath, pin.IconPath);
                    using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, hIcon);
                    if (bmp is not null)
                        dc.DrawBitmap(bmp, new Vortice.RawRectF(x + 12f, ry + 9f, x + 36f, ry + 33f), 1f, InterpolationMode.HighQualityCubic, null, null);
                }

                DrawRowLabel(dc, x + 46f, ry, w - 190f, rowH, pin.Name, primary);

                string exe = pin.ExecutablePath;
                DrawPillButton(dc, x + w - 134f, ry + 8f, 26f, 26f, $"up_{i}", "↑", dark, primary, false,
                    () => { _pinnedStore.Move(exe, -1); _onPinnedAppsChanged(); Redraw(); });
                DrawPillButton(dc, x + w - 104f, ry + 8f, 26f, 26f, $"dn_{i}", "↓", dark, primary, false,
                    () => { _pinnedStore.Move(exe, +1); _onPinnedAppsChanged(); Redraw(); });
                DrawPillButton(dc, x + w - 72f, ry + 8f, 60f, 26f, $"rm_{i}", "Retirer", dark, macRed, false,
                    () => { _pinnedStore.Unpin(exe); _onPinnedAppsChanged(); Redraw(); });
            }
        }

        float btnY = y + listH + 14f;
        DrawPillButton(dc, x, btnY, 240f, 34f, "add_exe", "📂  Épingler une application (.exe / .lnk)", dark, primary, true, () =>
        {
            var picked = PinnedAppIconService.BrowseForApplication(Hwnd);
            if (picked is not null)
            {
                _pinnedStore.Pin(picked);
                _onPinnedAppsChanged();
                Redraw();
            }
        });
    }

    private void DrawWidgetsTab(ID2D1DeviceContext dc, float x, float y, float w, bool dark, Color4 primary, Color4 secondary, Color4 accent, Color4 macGreen)
    {
        // Card 1: Dock Widgets (4 toggles)
        const float rH = 38f;
        DrawGroupedCardBackground(dc, x, y, w, rH * 4, dark);
        DrawToggleRow(dc, x, y, w, rH, "w_music", "Widget : Lecteur Musique (Now Playing)", _settings.ShowMusicWidget, dark, primary, macGreen,
            () => { _settings.ShowMusicWidget = !_settings.ShowMusicWidget; _settings.Save(); _onAppearanceChanged(); });
        DrawRowDivider(dc, x, y + rH, w, dark);

        DrawToggleRow(dc, x, y + rH, w, rH, "w_cal", "Widget : Agenda en direct (Google Calendar)", _settings.ShowCalendarWidget, dark, primary, macGreen,
            () => { _settings.ShowCalendarWidget = !_settings.ShowCalendarWidget; _settings.Save(); _onAppearanceChanged(); });
        DrawRowDivider(dc, x, y + rH * 2, w, dark);

        DrawToggleRow(dc, x, y + rH * 2, w, rH, "w_sys", "Boutons rapides (Réseau · Luminosité · Son)", _settings.ShowSystemClusterWidget, dark, primary, macGreen,
            () => { _settings.ShowSystemClusterWidget = !_settings.ShowSystemClusterWidget; _settings.Save(); _onAppearanceChanged(); });
        DrawRowDivider(dc, x, y + rH * 3, w, dark);

        DrawToggleRow(dc, x, y + rH * 3, w, rH, "w_clock", "Widget : Date & Heure", _settings.ShowClockWidget, dark, primary, macGreen,
            () => { _settings.ShowClockWidget = !_settings.ShowClockWidget; _settings.Save(); _onAppearanceChanged(); });

        y += rH * 4 + 12f;

        // Card 2: macOS Notifications & Sound
        const float soundRowH = 44f;
        const float volRowH = 38f;
        float notifCardH = rH * 3 + soundRowH + volRowH;
        DrawGroupedCardBackground(dc, x, y, w, notifCardH, dark);

        DrawToggleRow(dc, x, y, w, rH, "w_calnotif", "Rappels Agenda macOS (15 min avant)", _settings.EnableCalendarNotifications, dark, primary, macGreen,
            () => { _settings.EnableCalendarNotifications = !_settings.EnableCalendarNotifications; _settings.Save(); Redraw(); });
        DrawRowDivider(dc, x, y + rH, w, dark);

        DrawToggleRow(dc, x, y + rH, w, rH, "w_appnotif", "Bannières macOS pour nouveaux messages (Discord…)", _settings.EnableAppUnreadBanners, dark, primary, macGreen,
            () => { _settings.EnableAppUnreadBanners = !_settings.EnableAppUnreadBanners; _settings.Save(); Redraw(); });
        DrawRowDivider(dc, x, y + rH * 2, w, dark);

        DrawToggleRow(dc, x, y + rH * 2, w, rH, "w_dnd", "Ne pas déranger (silencieux)", _settings.DoNotDisturb, dark, primary, macGreen,
            () => { _settings.DoNotDisturb = !_settings.DoNotDisturb; _settings.Save(); _onAppearanceChanged(); });
        DrawRowDivider(dc, x, y + rH * 3, w, dark);

        // Sound preset selector row (5 macOS chimes — clicking selects AND previews instantly!)
        float soundY = y + rH * 3;
        DrawRowLabel(dc, x + 14f, soundY, 150f, soundRowH, "Son des notifs", primary);

        var presets = MacNotificationSound.Presets;
        float pillsRight = x + w - 14f;
        float pillGap = 5f;
        float pillsTotalW = w - 172f;
        float pillW = (pillsTotalW - pillGap * (presets.Length - 1)) / presets.Length;
        float pillH = 26f;
        float pillY = soundY + (soundRowH - pillH) * 0.5f;
        var onAccent = (0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B) > 0.62f
            ? new Color4(0.08f, 0.09f, 0.12f, 0.96f)
            : new Color4(1f, 1f, 1f, 0.98f);

        for (int i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            float px = pillsRight - pillsTotalW + i * (pillW + pillGap);
            var pr = new RectangleF(px, pillY, pillW, pillH);
            string hitId = $"nsound_{preset.Id}";
            bool isSel = _settings.NotificationSound.Equals(preset.Id, StringComparison.OrdinalIgnoreCase);
            bool isHov = _hoveredControlId == hitId;

            _hits.Add(new ControlHit(hitId, pr, "btn", OnClick: () =>
            {
                _settings.NotificationSound = preset.Id;
                _settings.Save();
                if (!preset.Id.Equals("none", StringComparison.OrdinalIgnoreCase))
                    MacNotificationSound.Play(preset.Id, _settings.NotificationSoundVolume, ignoreMuteSetting: true);
                Redraw();
            }));

            Color4 pBg = isSel
                ? accent
                : (dark
                    ? new Color4(1f, 1f, 1f, isHov ? 0.16f : 0.085f)
                    : new Color4(0f, 0f, 0f, isHov ? 0.11f : 0.06f));
            Color4 pFg = isSel ? onAccent : primary;

            using var bBg = dc.CreateSolidColorBrush(pBg);
            using var bFg = dc.CreateSolidColorBrush(pFg);
            dc.FillRoundedRectangle(new RoundedRectangle(pr, 8f, 8f), bBg);
            _btnFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(preset.Label, _btnFont, new Vortice.Mathematics.Rect(pr.X, pr.Y, pr.Width, pr.Height), bFg);
        }

        DrawRowDivider(dc, x, soundY + soundRowH, w, dark);

        // Sound volume slider
        float volY = soundY + soundRowH;
        int volPct = (int)MathF.Round(_settings.NotificationSoundVolume * 100f);
        DrawSliderRow(dc, x, volY, w, volRowH, "nsound_vol", "Volume du son", $"{volPct} %",
            _settings.NotificationSoundVolume, 0f, 1f, dark, primary, secondary, accent, v =>
            {
                _settings.NotificationSoundVolume = Math.Clamp(v, 0f, 1f);
                _settings.Save();
                Redraw();
            });

        y += notifCardH + 12f;

        // Card 3: Google Calendar quick sync & Notification test
        int calCount = _calendarProvider.Current.CalendarCount;
        DrawGroupedCardBackground(dc, x, y, w, 84f, dark);
        DrawRowLabel(dc, x + 14f, y + 4f, w - 154f, 30f,
            calCount > 0 ? $"Google Calendar · {calCount} agenda(s) connecté(s)" : "Google Calendar · Aucun agenda lié",
            primary);
        DrawPillButton(dc, x + w - 138f, y + 6f, 124f, 26f, "test_notif", "Tester la notif", dark, primary, true,
            () => _onTestCalendarToast());

        DrawPillButton(dc, x + 14f, y + 42f, 224f, 32f, "cal_paste", "Coller un lien iCal (.ics)", dark, primary, false, () =>
        {
            _onPasteCalendarIcs();
            Redraw();
        });
        DrawPillButton(dc, x + 248f, y + 42f, 196f, 32f, "cal_open", "Ouvrir Google Calendar", dark, primary, false,
            () => ShellActions.OpenSettingsUri("https://calendar.google.com/calendar/u/0/r/settings"));
    }

    private void DrawSystemTab(ID2D1DeviceContext dc, float x, float y, float w, bool dark, Color4 primary, Color4 secondary, Color4 accent, Color4 macGreen, Color4 macRed)
    {
        DrawGroupedCardBackground(dc, x, y, w, 46f, dark);
        DrawToggleRow(dc, x, y, w, 46f, "perf", "Mode Performances (réduit le flou et les animations)", _settings.PerformanceMode, dark, primary, macGreen, () =>
        {
            _settings.PerformanceMode = !_settings.PerformanceMode;
            if (_settings.PerformanceMode)
            {
                _settings.BlurRadius = 10f;
                _settings.EnableAnimations = false;
            }
            else
            {
                _settings.BlurRadius = 26f;
                _settings.EnableAnimations = true;
            }
            _settings.Save();
            _onAppearanceChanged();
        });

        y += 62f;

        DrawGroupedCardBackground(dc, x, y, w, 46f * 2, dark);
        DrawRowLabel(dc, x + 14f, y, 290f, 46f, "Restaurer l'apparence Liquid Glass par défaut", primary);
        DrawPillButton(dc, x + w - 122f, y + 9f, 108f, 28f, "reset_def", "Réinitialiser", dark, primary, false, () =>
        {
            _settings.ResetAppearanceDefaults();
            _settings.Save();
            _onAppearanceChanged();
        });
        DrawRowDivider(dc, x, y + 46f, w, dark);

        DrawRowLabel(dc, x + 14f, y + 46f, 290f, 46f, "Dossier des configurations & thèmes locaux", primary);
        DrawPillButton(dc, x + w - 122f, y + 55f, 108f, 28f, "open_dir", "📂 Ouvrir", dark, primary, false, () =>
        {
            try { Process.Start(new ProcessStartInfo { FileName = GlassBarSettings.SettingsDirectory, UseShellExecute = true }); } catch { }
        });

        y += 46f * 2 + 24f;
        DrawPillButton(dc, x, y, 260f, 36f, "quit_app", "Quitter GlassBar & restaurer Windows", dark, macRed, false, () =>
        {
            Close();
            _onQuit();
        });
    }

    // ---- Reusable macOS Settings Primitives ----

    private void DrawGroupedCardBackground(ID2D1DeviceContext dc, float x, float y, float w, float h, bool dark)
    {
        var rect = new RectangleF(x, y, w, h);
        using var bg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.055f) : new Color4(1f, 1f, 1f, 0.44f));
        using var rim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.08f));
        var rr = new RoundedRectangle(rect, 12f, 12f);
        dc.FillRoundedRectangle(rr, bg);
        dc.DrawRoundedRectangle(rr, rim, 0.8f);
    }

    private void DrawRowDivider(ID2D1DeviceContext dc, float x, float y, float w, bool dark)
    {
        using var d = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.07f));
        dc.DrawLine(new Vector2(x + 14f, y), new Vector2(x + w - 14f, y), d, 0.75f);
    }

    private void DrawRowLabel(ID2D1DeviceContext dc, float x, float y, float w, float h, string text, Color4 color)
    {
        using var b = dc.CreateSolidColorBrush(color);
        _labelFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(text, _labelFont, new Vortice.Mathematics.Rect(x, y, w, h), b);
    }

    private void DrawToggleRow(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string id, string label, bool isOn, bool dark, Color4 primary, Color4 macGreen, Action onToggle)
    {
        DrawRowLabel(dc, x + 14f, y, w - 80f, h, label, primary);

        float swW = 38f;
        float swH = 22f;
        var swRect = new RectangleF(x + w - swW - 14f, y + (h - swH) * 0.5f, swW, swH);
        _hits.Add(new ControlHit(id, swRect, "btn", OnClick: onToggle));

        Color4 trackCol = isOn
            ? macGreen
            : (dark ? new Color4(1f, 1f, 1f, 0.18f) : new Color4(0f, 0f, 0f, 0.16f));

        using (var tb = dc.CreateSolidColorBrush(trackCol))
            dc.FillRoundedRectangle(new RoundedRectangle(swRect, swH * 0.5f, swH * 0.5f), tb);

        float knobR = 8.8f;
        float knobX = isOn ? swRect.Right - knobR - 2.2f : swRect.X + knobR + 2.2f;
        float knobY = swRect.Y + swH * 0.5f;
        using (var shadow = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.25f)))
            dc.FillEllipse(new Ellipse(new Vector2(knobX, knobY + 1f), knobR, knobR), shadow);
        using (var knob = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f)))
            dc.FillEllipse(new Ellipse(new Vector2(knobX, knobY), knobR, knobR), knob);
    }

    private void DrawSliderRow(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string id, string label, string valueText, float val, float min, float max,
        bool dark, Color4 primary, Color4 secondary, Color4 accent, Action<float> onSlide)
    {
        DrawRowLabel(dc, x + 14f, y, 232f, h, label, primary);

        float valW = 56f;
        float trackW = MathF.Max(100f, w - 236f - valW - 32f);
        float trackH = 5.4f;
        var trackRect = new RectangleF(x + 244f, y + (h - trackH) * 0.5f, trackW, trackH);
        var hitRect = new RectangleF(trackRect.X - 6f, y + 6f, trackRect.Width + 12f, h - 12f);

        _hits.Add(new ControlHit(id, hitRect, "slider", min, max, OnSlide: onSlide));

        float frac = Math.Clamp((val - min) / (max - min), 0f, 1f);
        using (var trBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.14f)))
            dc.FillRoundedRectangle(new RoundedRectangle(trackRect, 2.5f, 2.5f), trBg);

        if (frac > 0.005f)
        {
            using var fl = dc.CreateSolidColorBrush(accent);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(trackRect.X, trackRect.Y, trackRect.Width * frac, trackH), 2.5f, 2.5f), fl);
        }

        float kx = trackRect.X + trackRect.Width * frac;
        float ky = trackRect.Y + trackH * 0.5f;
        float kr = _draggingSliderId == id || _hoveredControlId == id ? 8.2f : 7.2f;
        using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.28f)))
            dc.FillEllipse(new Ellipse(new Vector2(kx, ky + 1.2f), kr, kr), sh);
        using (var kb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f)))
            dc.FillEllipse(new Ellipse(new Vector2(kx, ky), kr, kr), kb);

        using var vBrush = dc.CreateSolidColorBrush(secondary);
        _valueFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText(valueText, _valueFont, new Vortice.Mathematics.Rect(x + w - valW - 14f, y, valW, h), vBrush);
    }

    private void DrawSegmentedControl(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string leftLabel, string rightLabel, bool leftActive,
        bool dark, Color4 primary, Color4 accent, Action onLeft, Action onRight)
    {
        var bgRect = new RectangleF(x, y, w, h);
        using (var bg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(0f, 0f, 0f, 0.08f)))
            dc.FillRoundedRectangle(new RoundedRectangle(bgRect, 8f, 8f), bg);

        float halfW = (w - 4f) * 0.5f;
        var leftRect = new RectangleF(x + 2f, y + 2f, halfW, h - 4f);
        var rightRect = new RectangleF(x + 2f + halfW, y + 2f, halfW, h - 4f);

        _hits.Add(new ControlHit("seg_left", leftRect, "btn", OnClick: onLeft));
        _hits.Add(new ControlHit("seg_right", rightRect, "btn", OnClick: onRight));

        var activeRect = leftActive ? leftRect : rightRect;
        using (var sel = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, 0.85f)))
            dc.FillRoundedRectangle(new RoundedRectangle(activeRect, 6.5f, 6.5f), sel);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        float segLuma = 0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B;
        using var wBrush = dc.CreateSolidColorBrush(segLuma > 0.72f ? new Color4(0.08f, 0.09f, 0.12f, 0.96f) : new Color4(1f, 1f, 1f, 0.98f));

        _btnFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(leftLabel, _btnFont, new Vortice.Mathematics.Rect(leftRect.X, leftRect.Y, leftRect.Width, leftRect.Height), leftActive ? wBrush : pBrush);
        dc.DrawText(rightLabel, _btnFont, new Vortice.Mathematics.Rect(rightRect.X, rightRect.Y, rightRect.Width, rightRect.Height), !leftActive ? wBrush : pBrush);
    }

    private void DrawPillButton(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string id, string label, bool dark, Color4 textColor, bool primaryAccent, Action onClick)
    {
        var rect = new RectangleF(x, y, w, h);
        _hits.Add(new ControlHit(id, rect, "btn", OnClick: onClick));

        bool hovered = _hoveredControlId == id;
        Color4 acc = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        Color4 bgCol = primaryAccent
            ? new Color4(acc.R, acc.G, acc.B, hovered ? 0.94f : 0.80f)
            : (dark ? new Color4(1f, 1f, 1f, hovered ? 0.14f : 0.08f) : new Color4(1f, 1f, 1f, hovered ? 0.65f : 0.42f));
        Color4 rimCol = primaryAccent
            ? new Color4(MathF.Min(1f, acc.R + 0.18f), MathF.Min(1f, acc.G + 0.18f), MathF.Min(1f, acc.B + 0.18f), 0.58f)
            : (dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f));

        using var bg = dc.CreateSolidColorBrush(bgCol);
        using var rim = dc.CreateSolidColorBrush(rimCol);
        var rr = new RoundedRectangle(rect, 9f, 9f);
        dc.FillRoundedRectangle(rr, bg);
        dc.DrawRoundedRectangle(rr, rim, 0.8f);

        // Keep dark text on very bright accent colors (like Silver/White) for crisp contrast!
        float accLuma = 0.299f * acc.R + 0.587f * acc.G + 0.114f * acc.B;
        Color4 activeTxtCol = accLuma > 0.72f ? new Color4(0.08f, 0.09f, 0.12f, 0.96f) : new Color4(1f, 1f, 1f, 0.98f);
        using var txt = dc.CreateSolidColorBrush(primaryAccent ? activeTxtCol : textColor);
        _btnFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(label, _btnFont, new Vortice.Mathematics.Rect(x, y, w, h), txt);
    }

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_APP_VSYNC_TICK:
                _framePacer.AcknowledgeTick();
                StepAnimations();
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

                if (_isDraggingWindow && HostWin32.GetCursorPos(out var curPt))
                {
                    _winX = _dragStartWinX + (curPt.X - _dragStartCursor.X);
                    _winY = _dragStartWinY + (curPt.Y - _dragStartCursor.Y);
                    HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, _winX, _winY, 0, 0,
                        0x0001 /* SWP_NOSIZE */ | HostWin32.SWP_NOACTIVATE);
                    return 0;
                }

                if (_draggingSliderId is not null)
                {
                    ApplySliderDrag(mx);
                    return 0;
                }

                UpdateHover(mx, my);
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_hoveredControlId is not null)
                {
                    _hoveredControlId = null;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
                int dx = (short)(lParam & 0xFFFF);
                int dy = (short)((lParam >> 16) & 0xFFFF);
                float lx = dx / _dpiScale - PadDip;
                float ly = dy / _dpiScale - PadDip;

                // Check sliders first
                foreach (var hit in _hits)
                {
                    if (hit.Kind == "slider" && hit.Rect.Contains(lx, ly))
                    {
                        _draggingSliderId = hit.Id;
                        _draggingSliderTrack = new RectangleF(hit.Rect.X + 6f, hit.Rect.Y, hit.Rect.Width - 12f, hit.Rect.Height);
                        HostWin32.SetCapture(Hwnd);
                        ApplySliderDrag(dx);
                        return 0;
                    }
                }

                // Check buttons so close button works instead of dragging titlebar
                bool hitAnyBtn = _hits.Any(h => h.Kind == "btn" && h.Rect.Contains(lx, ly));
                if (!hitAnyBtn && ly >= 0 && ly <= 44f && lx >= 0 && lx <= CardW)
                {
                    if (HostWin32.GetCursorPos(out var startPt))
                    {
                        _isDraggingWindow = true;
                        _dragStartCursor = startPt;
                        _dragStartWinX = _winX;
                        _dragStartWinY = _winY;
                        HostWin32.SetCapture(Hwnd);
                    }
                }
                return 0;

            case 0x0215: // WM_CAPTURECHANGED
                if (_draggingSliderId is not null)
                {
                    _settings.Save();
                    _draggingSliderId = null;
                    Redraw();
                }
                _isDraggingWindow = false;
                return 0;

            case HostWin32.WM_LBUTTONUP:
                int ux = (short)(lParam & 0xFFFF);
                int uy = (short)((lParam >> 16) & 0xFFFF);

                if (_isDraggingWindow)
                {
                    _isDraggingWindow = false;
                    HostWin32.ReleaseCapture();
                    return 0;
                }

                if (_draggingSliderId is not null)
                {
                    ApplySliderDrag(ux);
                    _draggingSliderId = null;
                    _settings.Save();
                    HostWin32.ReleaseCapture();
                    Redraw();
                    return 0;
                }

                float clx = ux / _dpiScale - PadDip;
                float cly = uy / _dpiScale - PadDip;
                var clicked = _hits.FirstOrDefault(h => h.Kind == "btn" && h.Rect.Contains(clx, cly));
                clicked.OnClick?.Invoke();
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void ApplySliderDrag(int clientX)
    {
        var hit = _hits.FirstOrDefault(h => h.Id == _draggingSliderId);
        if (hit.OnSlide is null || _draggingSliderTrack.Width <= 1f) return;

        float lx = clientX / _dpiScale - PadDip;
        float frac = Math.Clamp((lx - _draggingSliderTrack.X) / _draggingSliderTrack.Width, 0f, 1f);
        float val = hit.Min + frac * (hit.Max - hit.Min);
        hit.OnSlide(val);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        string? next = null;
        foreach (var h in _hits)
        {
            if (h.Rect.Contains(lx, ly))
            {
                next = h.Id;
                break;
            }
        }

        if (next != _hoveredControlId)
        {
            _hoveredControlId = next;
            Redraw();
        }
    }

    private void EnsureAnimRunning()
    {
        if (_disposed || _animActive) return;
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

        bool stillMoving = false;

        float targetPillY = 58f + _activeTab * 40f;
        float dy = targetPillY - _sidebarPillY;
        if (MathF.Abs(dy) > 0.15f)
        {
            _sidebarPillY += dy * (1f - MathF.Exp(-24f * dt));
            stillMoving = true;
        }
        else _sidebarPillY = targetPillY;

        if (_tabTransT < 1f)
        {
            _tabTransT = MathF.Min(1f, _tabTransT + dt / 0.20f);
            if (_tabTransT < 1f) stillMoving = true;
        }

        if (!stillMoving)
        {
            _animActive = false;
            _framePacer.Stop();
        }

        Redraw();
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

        if (_isDraggingWindow || _draggingSliderId is not null)
            HostWin32.ReleaseCapture();

        _animActive = false;
        _framePacer.Dispose();
        _windowCard.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _titleFont.Dispose();
        _sectionFont.Dispose();
        _sidebarFont.Dispose();
        _labelFont.Dispose();
        _subFont.Dispose();
        _valueFont.Dispose();
        _btnFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
