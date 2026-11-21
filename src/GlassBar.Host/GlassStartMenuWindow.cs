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

/// <summary>
/// Dock-width macOS Spotlight + Liquid Glass Launchpad Start Menu:
/// - Spans the exact centered width of the floating dock right beneath it
/// - Ultra-transparent crystal Liquid Glass (matching menus &amp; settings)
/// - Full-width Spotlight command search bar with instant keyboard filtering &amp; Enter-to-launch
/// - Spacious frameless macOS Launchpad icon grid on the left (right-click any app to pin/unpin)
/// - Minimalist macOS Finder-style right sidebar (profile, quick folders/settings, circular power dock)
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 24f;
    private const float CardH = 446f;
    private const float SearchBarH = 54f;
    private const float GridTop = SearchBarH + 40f;
    private const float GridBottom = CardH - 16f;
    private const float SidebarWidth = 232f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly float _cardW;
    private readonly bool _showSidebar;
    private readonly float _appsAreaW;
    private readonly int _cols;
    private readonly float _cellW;
    private const float CellH = 88f;

    private readonly PinnedAppsStore _pinnedStore;
    private readonly PinnedAppIconService _iconService;
    private readonly Action _onPinnedChanged;
    private readonly Action _onOpenSettings;
    private readonly Action _onOpenNativeStart;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private readonly IReadOnlyList<StartMenuAppItem> _allApps;
    private List<StartMenuAppItem> _filteredApps = [];

    private string _searchQuery = string.Empty;
    private bool _pinnedOnlyTab;
    private float _scrollOffset;
    private float _maxScroll;

    private string? _hoveredId;
    private int _hoveredAppIndex = -1;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(RectangleF Rect, int FilteredIndex)> _appHits = [];
    private readonly List<(string Id, RectangleF Rect, string? Tooltip, Action OnClick)> _btnHits = [];

    private readonly IDWriteTextFormat _searchFont;
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _tabFont;
    private readonly IDWriteTextFormat _appNameFont;
    private readonly IDWriteTextFormat _sidebarItemFont;
    private readonly IDWriteTextFormat _userNameFont;
    private readonly IDWriteTextFormat _microFont;

    public nint Hwnd { get; }

    public GlassStartMenuWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int dockCenterX,
        int dockTopY,
        float dockWidthDip,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        PinnedAppsStore pinnedStore,
        PinnedAppIconService iconService,
        Action onPinnedChanged,
        Action onOpenSettings,
        Action onOpenNativeStart,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _pinnedStore = pinnedStore;
        _iconService = iconService;
        _onPinnedChanged = onPinnedChanged;
        _onOpenSettings = onOpenSettings;
        _onOpenNativeStart = onOpenNativeStart;
        _onClosed = onClosed;

        // Match the exact width of the dock capsule, clamped cleanly to monitor bounds
        float monitorW = monitor.Bounds.Width / _dpiScale;
        _cardW = Math.Clamp(dockWidthDip, 520f, MathF.Max(520f, monitorW - 36f));
        _showSidebar = _cardW >= 640f;
        _appsAreaW = _showSidebar ? _cardW - SidebarWidth : _cardW;

        float usableGridW = _appsAreaW - 32f;
        _cols = Math.Clamp((int)MathF.Floor(usableGridW / 96f), 4, 8);
        _cellW = usableGridW / _cols;

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        RebuildFilteredList();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _searchFont = MakeFmt(dw, font, FontWeight.Normal, 15.0f);
        _sectionFont = MakeFmt(dw, font, FontWeight.SemiBold, 11.5f);
        _tabFont = MakeFmt(dw, font, FontWeight.Medium, 11.4f);
        _appNameFont = MakeFmt(dw, font, FontWeight.Normal, 11.4f);
        _sidebarItemFont = MakeFmt(dw, font, FontWeight.Normal, 12.6f);
        _userNameFont = MakeFmt(dw, font, FontWeight.SemiBold, 13.5f);
        _microFont = MakeFmt(dw, font, FontWeight.Normal, 10.6f);

        int winW = (int)MathF.Ceiling((_cardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);

        int padPx = (int)MathF.Round((PadDip - 10f) * _dpiScale);
        int idealX = dockCenterX - winW / 2;
        int idealY = dockTopY - winH + padPx;

        int winX = Math.Clamp(idealX, monitor.Bounds.Left - padPx, monitor.Bounds.Right - winW + padPx);
        int winY = Math.Clamp(idealY, monitor.Bounds.Top - padPx, monitor.Bounds.Bottom - winH + padPx);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarStartMenu", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassStartMenuWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.36f
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, _cardW, CardH, 22f, _dpiScale, animatePosition: false);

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

    private void RebuildFilteredList()
    {
        IEnumerable<StartMenuAppItem> source;
        if (_pinnedOnlyTab && string.IsNullOrWhiteSpace(_searchQuery))
        {
            source = _pinnedStore.Items.Select(p => new StartMenuAppItem(p.Name, p.ExecutablePath));
        }
        else
        {
            source = _allApps;
            if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                string q = _searchQuery.Trim();
                source = source
                    .Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(a => a.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase);
            }
        }

        _filteredApps = source.ToList();
        int rows = (int)Math.Ceiling(_filteredApps.Count / (float)_cols);
        float contentH = rows * CellH + 8f;
        float viewportH = GridBottom - GridTop;
        _maxScroll = MathF.Max(0f, contentH - viewportH);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
    }

    private void Redraw()
    {
        if (_disposed) return;

        _appHits.Clear();
        _btnHits.Clear();

        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.78f, 0.82f, 0.89f, 0.62f) : new Color4(0.22f, 0.25f, 0.30f, 0.58f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);
        var hairline = dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.09f);

        _card.Redraw((dc, w, h) =>
        {
            // Crystal-clear Liquid Glass wash matching the dock & macOS menus
            Color4 frostWash = dark
                ? new Color4(0.08f, 0.10f, 0.16f, 0.05f)
                : new Color4(0.98f, 0.99f, 1.00f, 0.16f);
            using (var bg = dc.CreateSolidColorBrush(frostWash))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 21.5f, 21.5f), bg);

            // Subtle frosted wash for right macOS sidebar (clipped neatly to capsule)
            if (_showSidebar)
            {
                using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(new RectangleF(1f, 1f, w - 2f, h - 2f), 21f, 21f));
                var lp = new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(_appsAreaW, SearchBarH, w, h),
                    GeometricMask = clipGeo,
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = 1.0f,
                    LayerOptions = LayerOptions1.None
                };
                dc.PushLayer(lp, null!);
                using (var sbWash = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.03f) : new Color4(1f, 1f, 1f, 0.22f)))
                    dc.FillRectangle(new Vortice.RawRectF(_appsAreaW, SearchBarH, w, h), sbWash);
                dc.PopLayer();
            }

            DrawSpotlightHeader(dc, w, dark, primary, secondary, hairline);
            DrawLaunchpadHeader(dc, dark, primary, secondary, macBlue);
            DrawLaunchpadGrid(dc, dark, primary, secondary, macBlue);

            if (_showSidebar)
                DrawRightSidebar(dc, w, h, dark, primary, secondary, macBlue, macRed, hairline);
        });
    }

    private void DrawSpotlightHeader(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 hairline)
    {
        // Pure macOS Spotlight top bar — zero nested box, just generous glass space + hairline below
        float cy = SearchBarH * 0.5f;
        float gx = 26f;

        using (var gBrush = dc.CreateSolidColorBrush(secondary))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(gx, cy - 1f), 6.2f, 6.2f), gBrush, 1.7f);
            dc.DrawLine(new Vector2(gx + 4.5f, cy + 3.5f), new Vector2(gx + 8.6f, cy + 7.6f), gBrush, 1.85f);
        }

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        _searchFont.TextAlignment = TextAlignment.Leading;

        if (string.IsNullOrEmpty(_searchQuery))
        {
            dc.DrawText("Rechercher une application…", _searchFont,
                new Vortice.Mathematics.Rect(48f, 0f, w - 160f, SearchBarH), sBrush);

            // Subtle right-aligned keycap hint "Échap"
            DrawHintBadge(dc, w - 72f, cy - 11f, 52f, 22f, "Échap", dark, secondary);
        }
        else
        {
            dc.DrawText(_searchQuery + "│", _searchFont,
                new Vortice.Mathematics.Rect(48f, 0f, w - 170f, SearchBarH), pBrush);

            DrawHintBadge(dc, w - 114f, cy - 11f, 60f, 22f, "Entrée ↵", dark, primary);

            var clearRect = new RectangleF(w - 46f, cy - 12f, 24f, 24f);
            _btnHits.Add(("clear_search", clearRect, null, () => { _searchQuery = string.Empty; _scrollOffset = 0; RebuildFilteredList(); Redraw(); }));
            if (_hoveredId == "clear_search")
            {
                using var hBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.08f));
                dc.FillEllipse(new Ellipse(new Vector2(clearRect.X + 12f, clearRect.Y + 12f), 10f, 10f), hBg);
            }
            dc.DrawLine(new Vector2(clearRect.X + 8.5f, clearRect.Y + 8.5f), new Vector2(clearRect.X + 15.5f, clearRect.Y + 15.5f), sBrush, 1.5f);
            dc.DrawLine(new Vector2(clearRect.X + 15.5f, clearRect.Y + 8.5f), new Vector2(clearRect.X + 8.5f, clearRect.Y + 15.5f), sBrush, 1.5f);
        }

        using var hl = dc.CreateSolidColorBrush(hairline);
        dc.DrawLine(new Vector2(16f, SearchBarH), new Vector2(w - 16f, SearchBarH), hl, 0.85f);
    }

    private void DrawHintBadge(ID2D1DeviceContext dc, float x, float y, float w, float h, string text, bool dark, Color4 fg)
    {
        var rect = new RectangleF(x, y, w, h);
        using var bg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
        using var txt = dc.CreateSolidColorBrush(fg);
        dc.FillRoundedRectangle(new RoundedRectangle(rect, 6.5f, 6.5f), bg);
        _microFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(text, _microFont, new Vortice.Mathematics.Rect(x, y, w, h), txt);
    }

    private void DrawLaunchpadHeader(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 macBlue)
    {
        float y = SearchBarH + 10f;
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

        string title = string.IsNullOrWhiteSpace(_searchQuery)
            ? (_pinnedOnlyTab ? "Épinglées sur le dock" : $"Applications  ·  {_filteredApps.Count}")
            : $"Résultats  ·  {_filteredApps.Count}";

        _sectionFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(title, _sectionFont, new Vortice.Mathematics.Rect(20f, y, 220f, 24f), sBrush);

        if (string.IsNullOrWhiteSpace(_searchQuery))
        {
            // Minimalist translucent segmented toggle on right of Launchpad header
            float segW = 156f;
            var segRect = new RectangleF(_appsAreaW - segW - 18f, y, segW, 24f);
            using (var segBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.07f) : new Color4(0f, 0f, 0f, 0.06f)))
                dc.FillRoundedRectangle(new RoundedRectangle(segRect, 7.5f, 7.5f), segBg);

            var allRect = new RectangleF(segRect.X + 2f, segRect.Y + 2f, 76f, 20f);
            var pinRect = new RectangleF(segRect.X + 78f, segRect.Y + 2f, 76f, 20f);

            _btnHits.Add(("tab_all", allRect, null, () => { if (_pinnedOnlyTab) { _pinnedOnlyTab = false; _scrollOffset = 0; RebuildFilteredList(); Redraw(); } }));
            _btnHits.Add(("tab_pin", pinRect, null, () => { if (!_pinnedOnlyTab) { _pinnedOnlyTab = true; _scrollOffset = 0; RebuildFilteredList(); Redraw(); } }));

            using (var activePill = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(1f, 1f, 1f, 0.78f)))
                dc.FillRoundedRectangle(new RoundedRectangle(!_pinnedOnlyTab ? allRect : pinRect, 6f, 6f), activePill);

            _tabFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Toutes", _tabFont, new Vortice.Mathematics.Rect(allRect.X, allRect.Y, allRect.Width, allRect.Height), !_pinnedOnlyTab ? pBrush : sBrush);
            dc.DrawText("Épinglées", _tabFont, new Vortice.Mathematics.Rect(pinRect.X, pinRect.Y, pinRect.Width, pinRect.Height), _pinnedOnlyTab ? pBrush : sBrush);
        }
    }

    private void DrawLaunchpadGrid(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 macBlue)
    {
        float gridLeft = 16f;
        float viewH = GridBottom - GridTop;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var hoverBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(0f, 0f, 0f, 0.06f));
        using var topMatchBg = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.22f : 0.16f));
        using var topMatchRim = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, 0.55f));
        using var pinDotBrush = dc.CreateSolidColorBrush(macBlue);

        if (_filteredApps.Count == 0)
        {
            _searchFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucune application trouvée", _searchFont,
                new Vortice.Mathematics.Rect(20f, GridTop + viewH * 0.36f, _appsAreaW - 40f, 28f), sBrush);
            return;
        }

        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        dc.PushAxisAlignedClip(new Vortice.RawRectF(10f, GridTop, _appsAreaW - 8f, GridBottom), AntialiasMode.PerPrimitive);
        try
        {
            for (int i = 0; i < _filteredApps.Count; i++)
            {
                int row = i / _cols;
                int col = i % _cols;
                float cx = gridLeft + col * _cellW;
                float cy = GridTop + row * CellH - _scrollOffset;

                if (cy + CellH < GridTop - 4f || cy > GridBottom + 4f)
                    continue;

                var cellRect = new RectangleF(cx + 4f, cy + 2f, _cellW - 8f, CellH - 4f);
                if (cy >= GridTop - 16f && cy + CellH <= GridBottom + 16f)
                    _appHits.Add((cellRect, i));

                bool hovered = _hoveredAppIndex == i;
                bool isTopSearchMatch = searching && i == 0;

                if (isTopSearchMatch && !hovered)
                {
                    var rr = new RoundedRectangle(cellRect, 14f, 14f);
                    dc.FillRoundedRectangle(rr, topMatchBg);
                    dc.DrawRoundedRectangle(rr, topMatchRim, 0.9f);
                }
                else if (hovered)
                {
                    dc.FillRoundedRectangle(new RoundedRectangle(cellRect, 14f, 14f), hoverBg);
                }

                var app = _filteredApps[i];
                nint hIcon = _iconService.GetIconForPath(app.LaunchPath);
                float iconSize = hovered ? 42f : 38f;
                float ix = cellRect.X + (cellRect.Width - iconSize) * 0.5f;
                float iy = cellRect.Y + 10f - (hovered ? 2.2f : 0f);

                // Soft ambient icon grounding shadow (macOS Launchpad depth)
                using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, hovered ? 0.22f : 0.13f)))
                    dc.FillEllipse(new Ellipse(new Vector2(ix + iconSize * 0.5f, iy + iconSize + 1.5f), iconSize * 0.34f, 2.5f), sh);

                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, hIcon);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);

                // Subtle dot when pinned to dock
                if (_pinnedStore.IsPinned(app.LaunchPath))
                    dc.FillEllipse(new Ellipse(new Vector2(cellRect.Right - 10f, cellRect.Y + 10f), 2.4f, 2.4f), pinDotBrush);

                string label = app.Name.Length <= 13 ? app.Name : app.Name[..12] + "…";
                _appNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(label, _appNameFont,
                    new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Bottom - 24f, cellRect.Width - 4f, 18f),
                    pBrush);
            }
        }
        finally
        {
            dc.PopAxisAlignedClip();
        }

        // Hair-thin translucent macOS scrollbar
        if (_maxScroll > 1f)
        {
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(28f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = GridTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.20f) : new Color4(0f, 0f, 0f, 0.16f));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(_appsAreaW - 8f, thumbY, 3.5f, thumbH), 1.75f, 1.75f), sb);
        }
    }

    private void DrawRightSidebar(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed, Color4 hairline)
    {
        float sx = _appsAreaW;
        using (var hl = dc.CreateSolidColorBrush(hairline))
            dc.DrawLine(new Vector2(sx, SearchBarH + 8f), new Vector2(sx, h - 14f), hl, 0.85f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
        using var blueSel = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.84f : 0.92f));

        // 1. macOS Profile & Today Date
        float py = SearchBarH + 18f;
        string user = Environment.UserName;
        string initial = string.IsNullOrWhiteSpace(user) ? "U" : user[..1].ToUpperInvariant();

        var avCenter = new Vector2(sx + 34f, py + 17f);
        GradientStop[] avStops =
        [
            new GradientStop(0f, new Color4(0.18f, 0.62f, 1.00f, 1f)),
            new GradientStop(1f, new Color4(0.42f, 0.36f, 0.96f, 1f))
        ];
        using (var avCol = dc.CreateGradientStopCollection(avStops))
        using (var avBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(avCenter.X - 16f, avCenter.Y - 16f), new Vector2(avCenter.X + 16f, avCenter.Y + 16f)), avCol))
        {
            dc.FillEllipse(new Ellipse(avCenter, 16f, 16f), avBrush);
        }
        _userNameFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(initial, _userNameFont, new Vortice.Mathematics.Rect(avCenter.X - 16f, avCenter.Y - 16f, 32f, 32f), whiteBrush);

        _userNameFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(user, _userNameFont, new Vortice.Mathematics.Rect(sx + 58f, py + 1f, SidebarWidth - 70f, 18f), pBrush);

        var fr = CultureInfo.GetCultureInfo("fr-FR");
        string today = fr.TextInfo.ToTitleCase(DateTime.Now.ToString("dddd d MMM", fr));
        _microFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(today, _microFont, new Vortice.Mathematics.Rect(sx + 58f, py + 19f, SidebarWidth - 70f, 16f), sBrush);

        // 2. Clean macOS Finder-Style Quick Access List
        float listY = py + 54f;
        _sectionFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Raccourcis", _sectionFont, new Vortice.Mathematics.Rect(sx + 20f, listY, SidebarWidth - 36f, 18f), sBrush);
        listY += 24f;

        (string Id, string Label, int IconKind, Action OnClick)[] quickItems =
        [
            ("q_files", "Explorateur", 0, () => { Close(); ShellActions.OpenExplorer(); }),
            ("q_dl", "Téléchargements", 1, () => { Close(); ShellActions.OpenDownloads(); }),
            ("q_settings", "Réglages GlassBar…", 2, () => { Close(); _onOpenSettings(); }),
            ("q_winset", "Paramètres Windows", 3, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:"); }),
            ("q_winstart", "Menu Windows natif", 4, () => { Close(); _onOpenNativeStart(); })
        ];

        foreach (var item in quickItems)
        {
            var rowRect = new RectangleF(sx + 12f, listY, SidebarWidth - 24f, 30f);
            _btnHits.Add((item.Id, rowRect, null, item.OnClick));
            bool hovered = _hoveredId == item.Id;

            if (hovered)
                dc.FillRoundedRectangle(new RoundedRectangle(rowRect, 8f, 8f), blueSel);

            var fg = hovered ? whiteBrush : pBrush;
            var ic = hovered ? whiteBrush : sBrush;
            DrawSidebarVectorIcon(dc, item.IconKind, rowRect.X + 16f, rowRect.Y + rowRect.Height * 0.5f, ic);

            _sidebarItemFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(item.Label, _sidebarItemFont,
                new Vortice.Mathematics.Rect(rowRect.X + 34f, rowRect.Y, rowRect.Width - 42f, rowRect.Height), fg);

            listY += 32f;
        }

        // 3. Bottom macOS Circular Power Dock (4 pure frosted circles + hover caption)
        float pwrBtnSize = 38f;
        float pwrGap = 12f;
        float pwrTotalW = pwrBtnSize * 4f + pwrGap * 3f;
        float pwrStartX = sx + (SidebarWidth - pwrTotalW) * 0.5f;
        float pwrY = h - 62f;

        using (var hl2 = dc.CreateSolidColorBrush(hairline))
            dc.DrawLine(new Vector2(sx + 18f, pwrY - 26f), new Vector2(w - 18f, pwrY - 26f), hl2, 0.8f);

        (string Id, string Tip, int Kind, bool Danger, Action OnClick)[] powerBtns =
        [
            ("pwr_lock", "Verrouiller", 0, false, () => { Close(); ShellActions.LockSession(); }),
            ("pwr_sleep", "Mettre en veille", 1, false, () => { Close(); ShellActions.SleepComputer(); }),
            ("pwr_restart", "Redémarrer", 2, false, () => { Close(); ShellActions.RestartComputer(); }),
            ("pwr_off", "Éteindre", 3, true, () => { Close(); ShellActions.ShutdownComputer(); })
        ];

        string? activePowerTip = null;
        for (int i = 0; i < powerBtns.Length; i++)
        {
            var pb = powerBtns[i];
            var rect = new RectangleF(pwrStartX + i * (pwrBtnSize + pwrGap), pwrY, pwrBtnSize, pwrBtnSize);
            _btnHits.Add((pb.Id, rect, pb.Tip, pb.OnClick));

            bool hovered = _hoveredId == pb.Id;
            if (hovered) activePowerTip = pb.Tip;

            float cx = rect.X + rect.Width * 0.5f;
            float cy = rect.Y + rect.Height * 0.5f;
            float r = pwrBtnSize * 0.5f;

            Color4 fill = hovered
                ? (pb.Danger ? new Color4(macRed.R, macRed.G, macRed.B, 0.88f) : new Color4(macBlue.R, macBlue.G, macBlue.B, 0.86f))
                : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
            Color4 rim = hovered
                ? new Color4(1f, 1f, 1f, 0.30f)
                : (dark ? new Color4(1f, 1f, 1f, 0.13f) : new Color4(0f, 0f, 0f, 0.09f));

            using (var fb = dc.CreateSolidColorBrush(fill))
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy), r, r), fb);
            using (var rb = dc.CreateSolidColorBrush(rim))
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), r, r), rb, 0.8f);

            var glyphBrush = hovered ? whiteBrush : (pb.Danger ? dc.CreateSolidColorBrush(new Color4(macRed.R, macRed.G, macRed.B, 0.90f)) : pBrush);
            try
            {
                DrawPowerVectorIcon(dc, pb.Kind, cx, cy, glyphBrush);
            }
            finally
            {
                if (!hovered && pb.Danger) glyphBrush.Dispose();
            }
        }

        // Clean centered label above the power circles
        _microFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(activePowerTip ?? "Alimentation", _microFont,
            new Vortice.Mathematics.Rect(sx + 12f, pwrY - 21f, SidebarWidth - 24f, 16f),
            activePowerTip is not null ? pBrush : sBrush);
    }

    private static void DrawSidebarVectorIcon(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush brush)
    {
        switch (kind)
        {
            case 0: // Explorateur (folder)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.6f, cy - 3.4f, 11.2f, 7.8f), 1.6f, 1.6f), brush, 1.3f);
                dc.DrawLine(new Vector2(cx - 5.4f, cy - 3.4f), new Vector2(cx - 1.2f, cy - 5.2f), brush, 1.3f);
                break;

            case 1: // Téléchargements (down arrow into tray)
                dc.DrawLine(new Vector2(cx, cy - 5.2f), new Vector2(cx, cy + 2.4f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 3.0f, cy - 0.5f), new Vector2(cx, cy + 2.6f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx + 3.0f, cy - 0.5f), new Vector2(cx, cy + 2.6f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 4.8f, cy + 5.0f), new Vector2(cx + 4.8f, cy + 5.0f), brush, 1.4f);
                break;

            case 2: // Réglages GlassBar (sliders)
                dc.DrawLine(new Vector2(cx - 5.4f, cy - 2.6f), new Vector2(cx + 5.4f, cy - 2.6f), brush, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 1.8f, cy - 2.6f), 2.1f, 2.1f), brush);
                dc.DrawLine(new Vector2(cx - 5.4f, cy + 2.6f), new Vector2(cx + 5.4f, cy + 2.6f), brush, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.8f, cy + 2.6f), 2.1f, 2.1f), brush);
                break;

            case 3: // Paramètres Windows (gear circle)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.6f, 4.6f), brush, 1.35f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 1.7f, 1.7f), brush, 1.25f);
                break;

            case 4: // Menu Windows natif (4 squares)
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.8f, cy - 4.8f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.7f, cy - 4.8f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.8f, cy + 0.7f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.7f, cy + 0.7f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                break;
        }
    }

    private static void DrawPowerVectorIcon(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush brush)
    {
        switch (kind)
        {
            case 0: // Lock
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.8f, cy - 0.8f, 9.6f, 7.0f), 1.8f, 1.8f), brush, 1.4f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 3.0f, cy - 6.0f, 6.0f, 6.2f), 3.0f, 3.0f), brush, 1.35f);
                break;

            case 1: // Sleep (crescent moon)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 5.2f, 5.2f), brush, 1.45f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.2f, cy - 2.0f), 2.3f, 2.3f), brush);
                break;

            case 2: // Restart (circular arrow)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 5.0f, 5.0f), brush, 1.45f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 3.6f, cy - 3.4f), 2.0f, 2.0f), brush);
                break;

            case 3: // Shutdown (power symbol)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.8f), 5.0f, 5.0f), brush, 1.5f);
                dc.DrawLine(new Vector2(cx, cy - 6.2f), new Vector2(cx, cy + 0.4f), brush, 1.65f);
                break;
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

            case HostWin32.WM_KEYDOWN:
                int vk = (int)wParam;
                if (vk == HostWin32.VK_ESCAPE)
                {
                    if (!string.IsNullOrEmpty(_searchQuery))
                    {
                        _searchQuery = string.Empty;
                        _scrollOffset = 0;
                        RebuildFilteredList();
                        Redraw();
                    }
                    else
                    {
                        Close();
                    }
                    return 0;
                }
                if (vk == HostWin32.VK_BACK && _searchQuery.Length > 0)
                {
                    _searchQuery = _searchQuery[..^1];
                    _scrollOffset = 0;
                    RebuildFilteredList();
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_RETURN && _filteredApps.Count > 0)
                {
                    var top = _filteredApps[0];
                    Close();
                    StartMenuAppsScanner.Launch(top);
                    return 0;
                }
                return 0;

            case HostWin32.WM_CHAR:
                char ch = (char)wParam;
                if (!char.IsControl(ch) && _searchQuery.Length < 44)
                {
                    _searchQuery += ch;
                    _scrollOffset = 0;
                    RebuildFilteredList();
                    Redraw();
                }
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_maxScroll > 0f)
                {
                    _scrollOffset = Math.Clamp(_scrollOffset - (delta > 0 ? 58f : -58f), 0f, _maxScroll);
                    Redraw();
                }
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
                if (_hoveredId is not null || _hoveredAppIndex != -1)
                {
                    _hoveredId = null;
                    _hoveredAppIndex = -1;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONUP:
                HandleLeftClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_RBUTTONUP:
                HandleRightClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        string? nextBtn = null;
        foreach (var (id, rect, _, _) in _btnHits)
        {
            if (rect.Contains(lx, ly))
            {
                nextBtn = id;
                break;
            }
        }

        int nextApp = -1;
        if (nextBtn is null && lx < _appsAreaW && ly >= GridTop && ly <= GridBottom)
        {
            foreach (var (rect, idx) in _appHits)
            {
                if (rect.Contains(lx, ly))
                {
                    nextApp = idx;
                    break;
                }
            }
        }

        if (nextBtn != _hoveredId || nextApp != _hoveredAppIndex)
        {
            _hoveredId = nextBtn;
            _hoveredAppIndex = nextApp;
            Redraw();
        }
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);

        if (_hoveredId is not null)
        {
            var hit = _btnHits.FirstOrDefault(b => b.Id == _hoveredId);
            hit.OnClick?.Invoke();
            return;
        }

        if (_hoveredAppIndex >= 0 && _hoveredAppIndex < _filteredApps.Count)
        {
            var app = _filteredApps[_hoveredAppIndex];
            Close();
            StartMenuAppsScanner.Launch(app);
        }
    }

    private void HandleRightClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredAppIndex < 0 || _hoveredAppIndex >= _filteredApps.Count) return;

        var app = _filteredApps[_hoveredAppIndex];
        if (_pinnedStore.IsPinned(app.LaunchPath))
            _pinnedStore.Unpin(app.LaunchPath);
        else
            _pinnedStore.Pin(new PinnedAppEntry(app.Name, app.LaunchPath));

        _onPinnedChanged();
        if (_pinnedOnlyTab) RebuildFilteredList();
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

        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _searchFont.Dispose();
        _sectionFont.Dispose();
        _tabFont.Dispose();
        _appNameFont.Dispose();
        _sidebarItemFont.Dispose();
        _userNameFont.Dispose();
        _microFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
