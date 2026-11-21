using System.Drawing;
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
/// 100% native macOS Launchpad + Spotlight Liquid Glass Start Menu for Windows 11.
/// Features ultra-translucent HostBackdropBrush glass, instant keyboard Spotlight search across all installed apps,
/// 5-column scrollable icon grid, right-click to pin/unpin apps to the dock, and a safe inline macOS power bar.
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 24f;
    private const float CardW = 548f;
    private const float CardH = 468f;
    private const int Cols = 5;
    private const float CellW = 98f;
    private const float CellH = 82f;
    private const float GridTop = 94f;
    private const float GridBottom = CardH - 52f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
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
    private bool _powerExpanded;
    private float _scrollOffset;
    private float _maxScroll;

    private string? _hoveredId;
    private int _hoveredAppIndex = -1;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(RectangleF Rect, int FilteredIndex)> _appHits = [];
    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _btnHits = [];

    private readonly IDWriteTextFormat _searchFont;
    private readonly IDWriteTextFormat _tabFont;
    private readonly IDWriteTextFormat _appNameFont;
    private readonly IDWriteTextFormat _footerFont;
    private readonly IDWriteTextFormat _microFont;

    public nint Hwnd { get; }

    public GlassStartMenuWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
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

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        RebuildFilteredList();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _searchFont = MakeFmt(dw, font, FontWeight.Normal, 13.2f);
        _tabFont = MakeFmt(dw, font, FontWeight.Medium, 11.4f);
        _appNameFont = MakeFmt(dw, font, FontWeight.Normal, 11.0f);
        _footerFont = MakeFmt(dw, font, FontWeight.Medium, 12.0f);
        _microFont = MakeFmt(dw, font, FontWeight.Normal, 10.2f);

        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);

        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);
        int idealX = anchorScreenX - winW / 2;
        int idealY = anchorScreenY - winH + padPx;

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
            TintOpacityMultiplier = 0.42f
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, CardW, CardH, 18f, _dpiScale, animatePosition: false);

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
        int rows = (int)Math.Ceiling(_filteredApps.Count / (float)Cols);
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
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.95f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.76f, 0.80f, 0.88f, 0.62f) : new Color4(0.22f, 0.25f, 0.30f, 0.60f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);

        _card.Redraw((dc, w, h) =>
        {
            // Airy translucent Liquid Glass sheet (matches menus & settings!)
            Color4 frostWash = dark
                ? new Color4(0.08f, 0.10f, 0.16f, 0.07f)
                : new Color4(0.97f, 0.98f, 1.00f, 0.20f);
            using (var bg = dc.CreateSolidColorBrush(frostWash))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 17.5f, 17.5f), bg);

            DrawSpotlightSearchBar(dc, w, dark, primary, secondary);
            DrawSectionHeaderRow(dc, w, dark, primary, secondary, macBlue);
            DrawAppsGrid(dc, w, dark, primary, secondary, macBlue);
            DrawBottomBar(dc, w, h, dark, primary, secondary, macBlue, macRed);
        });
    }

    private void DrawSpotlightSearchBar(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary)
    {
        var barRect = new RectangleF(16f, 14f, w - 32f, 36f);
        using (var sbBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(1f, 1f, 1f, 0.48f)))
            dc.FillRoundedRectangle(new RoundedRectangle(barRect, 11f, 11f), sbBg);
        using (var sbRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.09f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(barRect, 11f, 11f), sbRim, 0.85f);

        // Crisp Spotlight magnifying glass
        float gx = barRect.X + 18f;
        float gy = barRect.Y + barRect.Height * 0.5f - 1f;
        using (var gBrush = dc.CreateSolidColorBrush(secondary))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(gx, gy), 5.0f, 5.0f), gBrush, 1.5f);
            dc.DrawLine(new Vector2(gx + 3.6f, gy + 3.6f), new Vector2(gx + 7.0f, gy + 7.0f), gBrush, 1.6f);
        }

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        _searchFont.TextAlignment = TextAlignment.Leading;

        if (string.IsNullOrEmpty(_searchQuery))
        {
            dc.DrawText("Rechercher une application…", _searchFont,
                new Vortice.Mathematics.Rect(barRect.X + 36f, barRect.Y, barRect.Width - 52f, barRect.Height), sBrush);
        }
        else
        {
            dc.DrawText(_searchQuery + "│", _searchFont,
                new Vortice.Mathematics.Rect(barRect.X + 36f, barRect.Y, barRect.Width - 72f, barRect.Height), pBrush);

            var clearRect = new RectangleF(barRect.Right - 30f, barRect.Y + 6f, 24f, 24f);
            _btnHits.Add(("clear_search", clearRect, () => { _searchQuery = string.Empty; _scrollOffset = 0; RebuildFilteredList(); Redraw(); }));
            if (_hoveredId == "clear_search")
            {
                using var hBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.08f));
                dc.FillEllipse(new Ellipse(new Vector2(clearRect.X + 12f, clearRect.Y + 12f), 10f, 10f), hBg);
            }
            dc.DrawLine(new Vector2(clearRect.X + 8.5f, clearRect.Y + 8.5f), new Vector2(clearRect.X + 15.5f, clearRect.Y + 15.5f), sBrush, 1.4f);
            dc.DrawLine(new Vector2(clearRect.X + 15.5f, clearRect.Y + 8.5f), new Vector2(clearRect.X + 8.5f, clearRect.Y + 15.5f), sBrush, 1.4f);
        }
    }

    private void DrawSectionHeaderRow(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue)
    {
        float y = 58f;

        // Segmented macOS tab switcher: [ Toutes ] [ Épinglées ]
        var segBgRect = new RectangleF(16f, y, 186f, 26f);
        using (var bg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.07f) : new Color4(0f, 0f, 0f, 0.06f)))
            dc.FillRoundedRectangle(new RoundedRectangle(segBgRect, 8f, 8f), bg);

        var allRect = new RectangleF(segBgRect.X + 2f, segBgRect.Y + 2f, 90f, 22f);
        var pinRect = new RectangleF(segBgRect.X + 94f, segBgRect.Y + 2f, 90f, 22f);

        _btnHits.Add(("tab_all", allRect, () => { if (_pinnedOnlyTab) { _pinnedOnlyTab = false; _scrollOffset = 0; RebuildFilteredList(); Redraw(); } }));
        _btnHits.Add(("tab_pin", pinRect, () => { if (!_pinnedOnlyTab) { _pinnedOnlyTab = true; _scrollOffset = 0; RebuildFilteredList(); Redraw(); } }));

        bool allActive = !_pinnedOnlyTab || !string.IsNullOrWhiteSpace(_searchQuery);
        using (var sel = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.82f : 0.90f)))
            dc.FillRoundedRectangle(new RoundedRectangle(allActive ? allRect : pinRect, 6.5f, 6.5f), sel);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var wBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

        _tabFont.TextAlignment = TextAlignment.Center;
        dc.DrawText("Applications", _tabFont, new Vortice.Mathematics.Rect(allRect.X, allRect.Y, allRect.Width, allRect.Height), allActive ? wBrush : pBrush);
        dc.DrawText("Épinglées", _tabFont, new Vortice.Mathematics.Rect(pinRect.X, pinRect.Y, pinRect.Width, pinRect.Height), !allActive ? wBrush : pBrush);

        // Helpful subtle hint on right
        _microFont.TextAlignment = TextAlignment.Trailing;
        string hint = string.IsNullOrWhiteSpace(_searchQuery)
            ? $"{_filteredApps.Count} apps · Clic droit pour épingler"
            : $"{_filteredApps.Count} résultat(s) · Entrée pour lancer";
        dc.DrawText(hint, _microFont, new Vortice.Mathematics.Rect(212f, y, w - 228f, 26f), sBrush);
    }

    private void DrawAppsGrid(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue)
    {
        float gridLeft = (w - Cols * CellW) * 0.5f;
        float viewH = GridBottom - GridTop;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var hoverBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.07f));
        using var pinDotBrush = dc.CreateSolidColorBrush(macBlue);

        if (_filteredApps.Count == 0)
        {
            _searchFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucune application trouvée", _searchFont,
                new Vortice.Mathematics.Rect(20f, GridTop + viewH * 0.35f, w - 40f, 28f), sBrush);
            return;
        }

        // Clip cleanly to grid viewport
        dc.PushAxisAlignedClip(new Vortice.RawRectF(8f, GridTop, w - 8f, GridBottom), AntialiasMode.PerPrimitive);
        try
        {
            for (int i = 0; i < _filteredApps.Count; i++)
            {
                int row = i / Cols;
                int col = i % Cols;
                float cx = gridLeft + col * CellW;
                float cy = GridTop + row * CellH - _scrollOffset;

                if (cy + CellH < GridTop - 4f || cy > GridBottom + 4f)
                    continue;

                var cellRect = new RectangleF(cx + 3f, cy + 2f, CellW - 6f, CellH - 4f);
                if (cy >= GridTop - 16f && cy + CellH <= GridBottom + 16f)
                    _appHits.Add((cellRect, i));

                bool hovered = _hoveredAppIndex == i;
                if (hovered)
                    dc.FillRoundedRectangle(new RoundedRectangle(cellRect, 12f, 12f), hoverBg);

                var app = _filteredApps[i];
                nint hIcon = _iconService.GetIconForPath(app.LaunchPath);
                float iconSize = hovered ? 36f : 33f;
                float ix = cellRect.X + (cellRect.Width - iconSize) * 0.5f;
                float iy = cellRect.Y + 10f - (hovered ? 1.5f : 0f);

                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, hIcon);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);

                // Tiny macOS dot if already pinned to dock
                if (_pinnedStore.IsPinned(app.LaunchPath))
                    dc.FillEllipse(new Ellipse(new Vector2(cellRect.Right - 10f, cellRect.Y + 10f), 2.5f, 2.5f), pinDotBrush);

                string label = app.Name.Length <= 13 ? app.Name : app.Name[..12] + "…";
                _appNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(label, _appNameFont,
                    new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Bottom - 24f, cellRect.Width - 4f, 18f),
                    hovered ? pBrush : primary.A > 0 ? pBrush : sBrush);
            }
        }
        finally
        {
            dc.PopAxisAlignedClip();
        }

        // Subtle macOS floating scrollbar pill when scrollable
        if (_maxScroll > 1f)
        {
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(28f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = GridTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.22f) : new Color4(0f, 0f, 0f, 0.18f));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(w - 11f, thumbY, 4f, thumbH), 2f, 2f), sb);
        }
    }

    private void DrawBottomBar(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed)
    {
        float barY = GridBottom + 4f;
        using var sep = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.09f));
        dc.DrawLine(new Vector2(14f, barY), new Vector2(w - 14f, barY), sep, 0.85f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

        // Left: User avatar initial + username
        string user = Environment.UserName;
        string initial = string.IsNullOrWhiteSpace(user) ? "U" : user[..1].ToUpperInvariant();
        var avCenter = new Vector2(30f, barY + 24f);
        using (var avBg = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, 0.72f)))
            dc.FillEllipse(new Ellipse(avCenter, 12f, 12f), avBg);
        _tabFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(initial, _tabFont, new Vortice.Mathematics.Rect(avCenter.X - 12f, avCenter.Y - 12f, 24f, 24f), whiteBrush);

        _footerFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(user, _footerFont, new Vortice.Mathematics.Rect(48f, barY + 10f, 130f, 28f), pBrush);

        // Right: Inline macOS power bar or quick actions
        if (_powerExpanded)
        {
            float rx = w - 16f;
            rx = DrawFooterPill(dc, rx, barY + 10f, 70f, "pwr_off", "Arrêter", dark, macRed, true, () => { Close(); ShellActions.ShutdownComputer(); });
            rx = DrawFooterPill(dc, rx - 6f, barY + 10f, 84f, "pwr_rst", "Redémarrer", dark, primary, false, () => { Close(); ShellActions.RestartComputer(); });
            rx = DrawFooterPill(dc, rx - 6f, barY + 10f, 58f, "pwr_slp", "Veille", dark, primary, false, () => { Close(); ShellActions.SleepComputer(); });
            rx = DrawFooterPill(dc, rx - 6f, barY + 10f, 78f, "pwr_lck", "Verrouiller", dark, primary, false, () => { Close(); ShellActions.LockSession(); });
            DrawFooterPill(dc, rx - 6f, barY + 10f, 28f, "pwr_back", "✕", dark, secondary, false, () => { _powerExpanded = false; Redraw(); });
        }
        else
        {
            float rx = w - 16f;
            rx = DrawFooterPill(dc, rx, barY + 10f, 96f, "btn_power", "Alimentation", dark, primary, false, () => { _powerExpanded = true; Redraw(); });
            rx = DrawFooterPill(dc, rx - 6f, barY + 10f, 78f, "btn_settings", "Réglages", dark, primary, false, () => { Close(); _onOpenSettings(); });
            rx = DrawFooterPill(dc, rx - 6f, barY + 10f, 86f, "btn_files", "Explorateur", dark, primary, false, () => { Close(); ShellActions.OpenExplorer(); });
            DrawFooterPill(dc, rx - 6f, barY + 10f, 74f, "btn_win", "Windows", dark, secondary, false, () => { Close(); _onOpenNativeStart(); });
        }
    }

    private float DrawFooterPill(
        ID2D1DeviceContext dc, float rightEdgeX, float y, float width,
        string id, string label, bool dark, Color4 textColor, bool dangerHover, Action onClick)
    {
        var rect = new RectangleF(rightEdgeX - width, y, width, 28f);
        _btnHits.Add((id, rect, onClick));

        bool hovered = _hoveredId == id;
        Color4 bgCol = hovered
            ? (dangerHover ? new Color4(1.00f, 0.37f, 0.34f, 0.86f) : new Color4(0.04f, 0.52f, 1.00f, 0.84f))
            : (dark ? new Color4(1f, 1f, 1f, 0.07f) : new Color4(0f, 0f, 0f, 0.06f));

        using (var bg = dc.CreateSolidColorBrush(bgCol))
            dc.FillRoundedRectangle(new RoundedRectangle(rect, 8f, 8f), bg);

        using var txt = dc.CreateSolidColorBrush(hovered ? new Color4(1f, 1f, 1f, 0.98f) : textColor);
        _tabFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(label, _tabFont, new Vortice.Mathematics.Rect(rect.X, rect.Y, rect.Width, rect.Height), txt);

        return rect.X;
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
                if (!char.IsControl(ch) && _searchQuery.Length < 40)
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
                    _scrollOffset = Math.Clamp(_scrollOffset - (delta > 0 ? 52f : -52f), 0f, _maxScroll);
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
        foreach (var (id, rect, _) in _btnHits)
        {
            if (rect.Contains(lx, ly))
            {
                nextBtn = id;
                break;
            }
        }

        int nextApp = -1;
        if (nextBtn is null && ly >= GridTop && ly <= GridBottom)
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
        _tabFont.Dispose();
        _appNameFont.Dispose();
        _footerFont.Dispose();
        _microFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
