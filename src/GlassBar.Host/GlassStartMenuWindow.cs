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
/// Dock-width Windows 11–inspired Start Menu rendered in authentic macOS Liquid Glassmorphism:
/// - Exact centered width aligned with the floating dock underneath
/// - Top Spotlight / Windows search bar (type immediately, Enter launches top match)
/// - Default Home View: Favorite Apps grid at top + "Toutes les applications ›" button + Quick Access 2-column section
/// - All Apps View: "‹ Retour" button + scrollable grid of all installed apps (right-click toggles Favorite!)
/// - Clean Windows 11 / macOS Liquid Glass footer (profile on left, circular power dock on right)
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 24f;
    private const float CardH = 476f;
    private const float SearchBarH = 54f;
    private const float FooterH = 54f;
    private const float ContentTop = SearchBarH + 42f;
    private const float ContentBottom = CardH - FooterH - 8f;
    private const float CellH = 84f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly float _cardW;
    private readonly int _cols;
    private readonly float _cellW;

    private readonly PinnedAppsStore _pinnedStore;
    private readonly StartFavoritesStore _favoritesStore;
    private readonly PinnedAppIconService _iconService;
    private readonly Action _onOpenSettings;
    private readonly Action _onOpenNativeStart;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private readonly IReadOnlyList<StartMenuAppItem> _allApps;
    private List<StartMenuAppItem> _displayedApps = [];

    private string _searchQuery = string.Empty;
    private bool _showingAllApps;
    private float _scrollOffset;
    private float _maxScroll;

    private string? _hoveredId;
    private int _hoveredAppIndex = -1;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(RectangleF Rect, int Index)> _appHits = [];
    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _btnHits = [];

    private readonly IDWriteTextFormat _searchFont;
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _pillBtnFont;
    private readonly IDWriteTextFormat _appNameFont;
    private readonly IDWriteTextFormat _quickTitleFont;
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
        StartFavoritesStore favoritesStore,
        PinnedAppIconService iconService,
        Action onOpenSettings,
        Action onOpenNativeStart,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _pinnedStore = pinnedStore;
        _favoritesStore = favoritesStore;
        _iconService = iconService;
        _onOpenSettings = onOpenSettings;
        _onOpenNativeStart = onOpenNativeStart;
        _onClosed = onClosed;

        float monitorW = monitor.Bounds.Width / _dpiScale;
        _cardW = Math.Clamp(dockWidthDip, 540f, MathF.Max(540f, monitorW - 36f));

        float usableGridW = _cardW - 44f;
        _cols = Math.Clamp((int)MathF.Floor(usableGridW / 108f), 4, 8);
        _cellW = usableGridW / _cols;

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        SeedFavoritesIfNeeded();
        RebuildDisplayedApps();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _searchFont = MakeFmt(dw, font, FontWeight.Normal, 14.5f);
        _sectionFont = MakeFmt(dw, font, FontWeight.SemiBold, 13.0f);
        _pillBtnFont = MakeFmt(dw, font, FontWeight.Medium, 11.6f);
        _appNameFont = MakeFmt(dw, font, FontWeight.Normal, 11.4f);
        _quickTitleFont = MakeFmt(dw, font, FontWeight.Medium, 12.2f);
        _userNameFont = MakeFmt(dw, font, FontWeight.SemiBold, 13.0f);
        _microFont = MakeFmt(dw, font, FontWeight.Normal, 10.4f);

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

    private void SeedFavoritesIfNeeded()
    {
        var seeds = new List<StartFavoriteEntry>();
        foreach (var pin in _pinnedStore.Items)
            seeds.Add(new StartFavoriteEntry(pin.Name, pin.ExecutablePath));

        string[] popularHints = ["Spotify", "Visual Studio Code", "Figma", "Notion", "OBS", "VLC", "Calculatrice", "Bloc-notes"];
        foreach (string hint in popularHints)
        {
            var match = _allApps.FirstOrDefault(a => a.Name.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (match is not null && seeds.Count < _cols * 2)
                seeds.Add(new StartFavoriteEntry(match.Name, match.LaunchPath));
        }

        _favoritesStore.SeedDefaultsIfEmpty(seeds);
    }

    private static IDWriteTextFormat MakeFmt(IDWriteFactory dw, string font, FontWeight w, float size)
    {
        var f = dw.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    private void RebuildDisplayedApps()
    {
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        if (searching)
        {
            string q = _searchQuery.Trim();
            _displayedApps = _allApps
                .Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        else if (_showingAllApps)
        {
            _displayedApps = _allApps.ToList();
        }
        else
        {
            _displayedApps = _favoritesStore.Items
                .Select(f => new StartMenuAppItem(f.Name, f.LaunchPath))
                .ToList();
        }

        float viewportH = GetAppsViewportBottom() - ContentTop;
        int rows = (int)Math.Ceiling(_displayedApps.Count / (float)_cols);
        float contentH = rows * CellH + 8f;
        _maxScroll = MathF.Max(0f, contentH - viewportH);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
    }

    private float GetAppsViewportBottom()
    {
        bool isHomeFavoritesView = !_showingAllApps && string.IsNullOrWhiteSpace(_searchQuery);
        return isHomeFavoritesView ? ContentTop + CellH * 2f + 10f : ContentBottom;
    }

    private void Redraw()
    {
        if (_disposed) return;

        _appHits.Clear();
        _btnHits.Clear();

        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.78f, 0.82f, 0.89f, 0.64f) : new Color4(0.22f, 0.25f, 0.30f, 0.60f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);
        var hairline = dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.09f);

        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);
        bool isHomeView = !_showingAllApps && !searching;

        _card.Redraw((dc, w, h) =>
        {
            Color4 frostWash = dark
                ? new Color4(0.08f, 0.10f, 0.16f, 0.05f)
                : new Color4(0.98f, 0.99f, 1.00f, 0.16f);
            using (var bg = dc.CreateSolidColorBrush(frostWash))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 21.5f, 21.5f), bg);

            DrawSearchHeader(dc, w, dark, primary, secondary, hairline);
            DrawSectionHeader(dc, w, dark, primary, secondary, macBlue, searching);
            DrawAppsGrid(dc, w, dark, primary, secondary, macBlue, searching);

            if (isHomeView)
                DrawQuickAccessSection(dc, w, dark, primary, secondary, macBlue, hairline);

            DrawFooterBar(dc, w, h, dark, primary, secondary, macBlue, macRed, hairline);
        });
    }

    private void DrawSearchHeader(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 hairline)
    {
        float cy = SearchBarH * 0.5f;
        var pillRect = new RectangleF(20f, 10f, w - 40f, 34f);

        using (var pbg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.075f) : new Color4(1f, 1f, 1f, 0.48f)))
            dc.FillRoundedRectangle(new RoundedRectangle(pillRect, 17f, 17f), pbg);
        using (var prim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.13f) : new Color4(0f, 0f, 0f, 0.08f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(pillRect, 17f, 17f), prim, 0.8f);

        float gx = pillRect.X + 18f;
        using (var gBrush = dc.CreateSolidColorBrush(secondary))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(gx, cy - 0.8f), 5.4f, 5.4f), gBrush, 1.6f);
            dc.DrawLine(new Vector2(gx + 3.9f, cy + 3.1f), new Vector2(gx + 7.4f, cy + 6.6f), gBrush, 1.7f);
        }

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        _searchFont.TextAlignment = TextAlignment.Leading;

        if (string.IsNullOrEmpty(_searchQuery))
        {
            dc.DrawText("Rechercher des applications…", _searchFont,
                new Vortice.Mathematics.Rect(pillRect.X + 38f, pillRect.Y, pillRect.Width - 60f, pillRect.Height), sBrush);
        }
        else
        {
            dc.DrawText(_searchQuery + "│", _searchFont,
                new Vortice.Mathematics.Rect(pillRect.X + 38f, pillRect.Y, pillRect.Width - 110f, pillRect.Height), pBrush);

            var clearRect = new RectangleF(pillRect.Right - 30f, pillRect.Y + 5f, 24f, 24f);
            _btnHits.Add(("clear_search", clearRect, () => { _searchQuery = string.Empty; _scrollOffset = 0; RebuildDisplayedApps(); Redraw(); }));
            if (_hoveredId == "clear_search")
            {
                using var hBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.15f) : new Color4(0f, 0f, 0f, 0.08f));
                dc.FillEllipse(new Ellipse(new Vector2(clearRect.X + 12f, clearRect.Y + 12f), 10f, 10f), hBg);
            }
            dc.DrawLine(new Vector2(clearRect.X + 8.5f, clearRect.Y + 8.5f), new Vector2(clearRect.X + 15.5f, clearRect.Y + 15.5f), sBrush, 1.45f);
            dc.DrawLine(new Vector2(clearRect.X + 15.5f, clearRect.Y + 8.5f), new Vector2(clearRect.X + 8.5f, clearRect.Y + 15.5f), sBrush, 1.45f);
        }
    }

    private void DrawSectionHeader(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, bool searching)
    {
        float y = SearchBarH + 8f;
        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        if (searching)
        {
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText($"Résultats ({_displayedApps.Count})", _sectionFont, new Vortice.Mathematics.Rect(24f, y, 220f, 26f), pBrush);

            _microFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText("Entrée pour lancer · Clic droit = favori", _microFont, new Vortice.Mathematics.Rect(w - 260f, y, 236f, 26f), sBrush);
            return;
        }

        if (_showingAllApps)
        {
            // Windows 11–style "‹ Retour" button on right + "Toutes les applications" on left
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText($"Toutes les applications ({_allApps.Count})", _sectionFont, new Vortice.Mathematics.Rect(24f, y, 240f, 26f), pBrush);

            _microFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Clic droit sur une app pour l'épingler aux favoris", _microFont, new Vortice.Mathematics.Rect(250f, y, w - 390f, 26f), sBrush);

            DrawHeaderActionPill(dc, w - 116f, y, 92f, 26f, "btn_back", "‹  Retour", dark, primary, macBlue, () =>
            {
                _showingAllApps = false;
                _scrollOffset = 0;
                RebuildDisplayedApps();
                Redraw();
            });
        }
        else
        {
            // Exact Windows 11 Start top header: "Favoris" on left + "Toutes les applications ›" button on right!
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Favoris", _sectionFont, new Vortice.Mathematics.Rect(24f, y, 160f, 26f), pBrush);

            DrawHeaderActionPill(dc, w - 190f, y, 166f, 26f, "btn_all_apps", "Toutes les applications  ›", dark, primary, macBlue, () =>
            {
                _showingAllApps = true;
                _scrollOffset = 0;
                RebuildDisplayedApps();
                Redraw();
            });
        }
    }

    private void DrawHeaderActionPill(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string id, string label, bool dark, Color4 primary, Color4 macBlue, Action onClick)
    {
        var rect = new RectangleF(x, y, w, h);
        _btnHits.Add((id, rect, onClick));
        bool hov = _hoveredId == id;

        Color4 bgCol = hov
            ? new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.84f : 0.92f)
            : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
        Color4 rimCol = hov
            ? new Color4(1f, 1f, 1f, 0.28f)
            : (dark ? new Color4(1f, 1f, 1f, 0.13f) : new Color4(0f, 0f, 0f, 0.08f));

        using var bg = dc.CreateSolidColorBrush(bgCol);
        using var rim = dc.CreateSolidColorBrush(rimCol);
        using var txt = dc.CreateSolidColorBrush(hov ? new Color4(1f, 1f, 1f, 0.98f) : primary);

        var rr = new RoundedRectangle(rect, 8f, 8f);
        dc.FillRoundedRectangle(rr, bg);
        dc.DrawRoundedRectangle(rr, rim, 0.75f);

        _pillBtnFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(label, _pillBtnFont, new Vortice.Mathematics.Rect(x, y, w, h), txt);
    }

    private void DrawAppsGrid(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, bool searching)
    {
        float gridLeft = 22f;
        float viewBottom = GetAppsViewportBottom();
        float viewH = viewBottom - ContentTop;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var hoverBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.095f) : new Color4(0f, 0f, 0f, 0.06f));
        using var topMatchBg = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.22f : 0.16f));
        using var topMatchRim = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, 0.55f));
        using var favDotBrush = dc.CreateSolidColorBrush(new Color4(0.98f, 0.72f, 0.16f, 0.95f));

        if (_displayedApps.Count == 0)
        {
            _searchFont.TextAlignment = TextAlignment.Center;
            string emptyMsg = searching
                ? "Aucune application trouvée"
                : "Cliquez sur « Toutes les applications › » puis clic droit pour ajouter des favoris";
            dc.DrawText(emptyMsg, _pillBtnFont, new Vortice.Mathematics.Rect(24f, ContentTop + viewH * 0.35f, w - 48f, 28f), sBrush);
            return;
        }

        dc.PushAxisAlignedClip(new Vortice.RawRectF(14f, ContentTop, w - 12f, viewBottom), AntialiasMode.PerPrimitive);
        try
        {
            for (int i = 0; i < _displayedApps.Count; i++)
            {
                int row = i / _cols;
                int col = i % _cols;
                float cx = gridLeft + col * _cellW;
                float cy = ContentTop + row * CellH - _scrollOffset;

                if (cy + CellH < ContentTop - 4f || cy > viewBottom + 4f)
                    continue;

                var cellRect = new RectangleF(cx + 4f, cy + 2f, _cellW - 8f, CellH - 4f);
                if (cy >= ContentTop - 16f && cy + CellH <= viewBottom + 16f)
                    _appHits.Add((cellRect, i));

                bool hovered = _hoveredAppIndex == i;
                bool isTopSearchMatch = searching && i == 0;

                if (isTopSearchMatch && !hovered)
                {
                    var rr = new RoundedRectangle(cellRect, 13f, 13f);
                    dc.FillRoundedRectangle(rr, topMatchBg);
                    dc.DrawRoundedRectangle(rr, topMatchRim, 0.9f);
                }
                else if (hovered)
                {
                    dc.FillRoundedRectangle(new RoundedRectangle(cellRect, 13f, 13f), hoverBg);
                }

                var app = _displayedApps[i];
                nint hIcon = _iconService.GetIconForPath(app.LaunchPath);
                float iconSize = hovered ? 40f : 36f;
                float ix = cellRect.X + (cellRect.Width - iconSize) * 0.5f;
                float iy = cellRect.Y + 9f - (hovered ? 2.0f : 0f);

                using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, hovered ? 0.22f : 0.13f)))
                    dc.FillEllipse(new Ellipse(new Vector2(ix + iconSize * 0.5f, iy + iconSize + 1.5f), iconSize * 0.34f, 2.4f), sh);

                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, hIcon);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);

                // Subtle golden dot in All Apps / Search view when app is already in Favoris
                if ((_showingAllApps || searching) && _favoritesStore.IsFavorite(app.LaunchPath))
                    dc.FillEllipse(new Ellipse(new Vector2(cellRect.Right - 10f, cellRect.Y + 10f), 2.5f, 2.5f), favDotBrush);

                string label = app.Name.Length <= 13 ? app.Name : app.Name[..12] + "…";
                _appNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(label, _appNameFont,
                    new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Bottom - 23f, cellRect.Width - 4f, 18f),
                    pBrush);
            }
        }
        finally
        {
            dc.PopAxisAlignedClip();
        }

        if (_maxScroll > 1f)
        {
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(26f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = ContentTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.22f) : new Color4(0f, 0f, 0f, 0.16f));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(w - 10f, thumbY, 3.5f, thumbH), 1.75f, 1.75f), sb);
        }
    }

    private void DrawQuickAccessSection(
        ID2D1DeviceContext dc, float w, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 hairline)
    {
        float secY = GetAppsViewportBottom() + 6f;

        using (var hl = dc.CreateSolidColorBrush(hairline))
            dc.DrawLine(new Vector2(22f, secY), new Vector2(w - 22f, secY), hl, 0.8f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

        _sectionFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Accès rapide", _sectionFont, new Vortice.Mathematics.Rect(24f, secY + 8f, 180f, 22f), pBrush);

        (string Id, string Title, string Sub, int IconKind, Action OnClick)[] quickItems =
        [
            ("q_files", "Explorateur de fichiers", "Dossiers & disques", 0, () => { Close(); ShellActions.OpenExplorer(); }),
            ("q_dl", "Téléchargements", "Fichiers récents", 1, () => { Close(); ShellActions.OpenDownloads(); }),
            ("q_settings", "Réglages GlassBar", "Apparence, dock & widgets", 2, () => { Close(); _onOpenSettings(); }),
            ("q_winset", "Paramètres Windows", "Système & périphériques", 3, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:"); }),
            ("q_taskmgr", "Gestionnaire des tâches", "Processus & performances", 5, () => { Close(); ShellActions.OpenSettingsUri("taskmgr.exe"); }),
            ("q_winstart", "Menu Windows natif", "Ouvrir le menu Windows", 4, () => { Close(); _onOpenNativeStart(); })
        ];

        int qCols = w >= 720f ? 3 : 2;
        float gapX = 12f;
        float gapY = 8f;
        float gridLeft = 22f;
        float itemW = (w - 44f - gapX * (qCols - 1)) / qCols;
        float itemH = 44f;
        float startY = secY + 36f;

        for (int i = 0; i < quickItems.Length; i++)
        {
            var item = quickItems[i];
            int r = i / qCols;
            int c = i % qCols;
            var rect = new RectangleF(gridLeft + c * (itemW + gapX), startY + r * (itemH + gapY), itemW, itemH);
            if (rect.Bottom > ContentBottom + 4f) continue;

            _btnHits.Add((item.Id, rect, item.OnClick));
            bool hovered = _hoveredId == item.Id;

            Color4 bgCol = hovered
                ? new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.82f : 0.90f)
                : (dark ? new Color4(1f, 1f, 1f, 0.045f) : new Color4(1f, 1f, 1f, 0.32f));
            using (var bg = dc.CreateSolidColorBrush(bgCol))
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 10f, 10f), bg);

            // Subtle frosted icon tile on left
            var iconBox = new RectangleF(rect.X + 8f, rect.Y + 8f, 28f, 28f);
            using (var ibg = dc.CreateSolidColorBrush(hovered
                ? new Color4(1f, 1f, 1f, 0.22f)
                : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f))))
                dc.FillRoundedRectangle(new RoundedRectangle(iconBox, 7.5f, 7.5f), ibg);

            DrawQuickVectorIcon(dc, item.IconKind, iconBox.X + 14f, iconBox.Y + 14f, hovered ? whiteBrush : primaryBrushOrWhite(pBrush));

            _quickTitleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(item.Title, _quickTitleFont,
                new Vortice.Mathematics.Rect(iconBox.Right + 10f, rect.Y + 5f, rect.Width - 52f, 18f),
                hovered ? whiteBrush : pBrush);

            _microFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(item.Sub, _microFont,
                new Vortice.Mathematics.Rect(iconBox.Right + 10f, rect.Y + 23f, rect.Width - 52f, 15f),
                hovered ? whiteBrush : sBrush);
        }

        static ID2D1Brush primaryBrushOrWhite(ID2D1Brush b) => b;
    }

    private void DrawFooterBar(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed, Color4 hairline)
    {
        float fy = h - FooterH;
        using (var hl = dc.CreateSolidColorBrush(hairline))
            dc.DrawLine(new Vector2(18f, fy), new Vector2(w - 18f, fy), hl, 0.85f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

        // Left: User profile avatar + username + date
        string user = Environment.UserName;
        string initial = string.IsNullOrWhiteSpace(user) ? "U" : user[..1].ToUpperInvariant();
        var avCenter = new Vector2(36f, fy + FooterH * 0.5f);

        GradientStop[] avStops =
        [
            new GradientStop(0f, new Color4(0.18f, 0.62f, 1.00f, 1f)),
            new GradientStop(1f, new Color4(0.42f, 0.36f, 0.96f, 1f))
        ];
        using (var avCol = dc.CreateGradientStopCollection(avStops))
        using (var avBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(avCenter.X - 14f, avCenter.Y - 14f), new Vector2(avCenter.X + 14f, avCenter.Y + 14f)), avCol))
        {
            dc.FillEllipse(new Ellipse(avCenter, 14f, 14f), avBrush);
        }
        _userNameFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(initial, _userNameFont, new Vortice.Mathematics.Rect(avCenter.X - 14f, avCenter.Y - 14f, 28f, 28f), whiteBrush);

        _userNameFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(user, _userNameFont, new Vortice.Mathematics.Rect(58f, fy + 9f, 160f, 18f), pBrush);

        var fr = CultureInfo.GetCultureInfo("fr-FR");
        string today = fr.TextInfo.ToTitleCase(DateTime.Now.ToString("dddd d MMM", fr));
        _microFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(today, _microFont, new Vortice.Mathematics.Rect(58f, fy + 27f, 180f, 16f), sBrush);

        // Right: 4 crisp circular frosted power buttons + hover caption
        float pwrSize = 32f;
        float pwrGap = 10f;
        float pwrY = fy + (FooterH - pwrSize) * 0.5f;

        (string Id, string Tip, int Kind, bool Danger, Action OnClick)[] powerBtns =
        [
            ("pwr_lock", "Verrouiller", 0, false, () => { Close(); ShellActions.LockSession(); }),
            ("pwr_sleep", "Mettre en veille", 1, false, () => { Close(); ShellActions.SleepComputer(); }),
            ("pwr_restart", "Redémarrer", 2, false, () => { Close(); ShellActions.RestartComputer(); }),
            ("pwr_off", "Éteindre", 3, true, () => { Close(); ShellActions.ShutdownComputer(); })
        ];

        float totalPwrW = pwrSize * 4f + pwrGap * 3f;
        float pwrStartX = w - totalPwrW - 22f;
        string? activePowerTip = null;

        for (int i = 0; i < powerBtns.Length; i++)
        {
            var pb = powerBtns[i];
            var rect = new RectangleF(pwrStartX + i * (pwrSize + pwrGap), pwrY, pwrSize, pwrSize);
            _btnHits.Add((pb.Id, rect, pb.OnClick));

            bool hovered = _hoveredId == pb.Id;
            if (hovered) activePowerTip = pb.Tip;

            float cx = rect.X + pwrSize * 0.5f;
            float cy = rect.Y + pwrSize * 0.5f;
            float r = pwrSize * 0.5f;

            Color4 fill = hovered
                ? (pb.Danger ? new Color4(macRed.R, macRed.G, macRed.B, 0.88f) : new Color4(macBlue.R, macBlue.G, macBlue.B, 0.86f))
                : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
            Color4 rim = hovered
                ? new Color4(1f, 1f, 1f, 0.28f)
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

        if (activePowerTip is not null)
        {
            _pillBtnFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText(activePowerTip, _pillBtnFont, new Vortice.Mathematics.Rect(pwrStartX - 150f, fy, 138f, FooterH), pBrush);
        }
    }

    private static void DrawQuickVectorIcon(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush brush)
    {
        switch (kind)
        {
            case 0: // Folder
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.6f, cy - 3.4f, 11.2f, 7.8f), 1.6f, 1.6f), brush, 1.3f);
                dc.DrawLine(new Vector2(cx - 5.4f, cy - 3.4f), new Vector2(cx - 1.2f, cy - 5.2f), brush, 1.3f);
                break;
            case 1: // Downloads
                dc.DrawLine(new Vector2(cx, cy - 5.2f), new Vector2(cx, cy + 2.4f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 3.0f, cy - 0.5f), new Vector2(cx, cy + 2.6f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx + 3.0f, cy - 0.5f), new Vector2(cx, cy + 2.6f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 4.8f, cy + 5.0f), new Vector2(cx + 4.8f, cy + 5.0f), brush, 1.4f);
                break;
            case 2: // Sliders (GlassBar Settings)
                dc.DrawLine(new Vector2(cx - 5.4f, cy - 2.6f), new Vector2(cx + 5.4f, cy - 2.6f), brush, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 1.8f, cy - 2.6f), 2.1f, 2.1f), brush);
                dc.DrawLine(new Vector2(cx - 5.4f, cy + 2.6f), new Vector2(cx + 5.4f, cy + 2.6f), brush, 1.3f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.8f, cy + 2.6f), 2.1f, 2.1f), brush);
                break;
            case 3: // Settings gear
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.6f, 4.6f), brush, 1.35f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 1.7f, 1.7f), brush, 1.25f);
                break;
            case 4: // Native Windows 4 squares
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.8f, cy - 4.8f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.7f, cy - 4.8f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.8f, cy + 0.7f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.7f, cy + 0.7f, 4.1f, 4.1f), 1.0f, 1.0f), brush);
                break;
            case 5: // Task Manager pulse graph
                dc.DrawLine(new Vector2(cx - 5.8f, cy + 1.2f), new Vector2(cx - 2.4f, cy + 1.2f), brush, 1.35f);
                dc.DrawLine(new Vector2(cx - 2.4f, cy + 1.2f), new Vector2(cx - 0.5f, cy - 4.4f), brush, 1.35f);
                dc.DrawLine(new Vector2(cx - 0.5f, cy - 4.4f), new Vector2(cx + 1.6f, cy + 3.8f), brush, 1.35f);
                dc.DrawLine(new Vector2(cx + 1.6f, cy + 3.8f), new Vector2(cx + 3.2f, cy + 0.6f), brush, 1.35f);
                dc.DrawLine(new Vector2(cx + 3.2f, cy + 0.6f), new Vector2(cx + 5.8f, cy + 0.6f), brush, 1.35f);
                break;
        }
    }

    private static void DrawPowerVectorIcon(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush brush)
    {
        switch (kind)
        {
            case 0:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.4f, cy - 0.6f, 8.8f, 6.4f), 1.6f, 1.6f), brush, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 2.7f, cy - 5.4f, 5.4f, 5.6f), 2.7f, 2.7f), brush, 1.3f);
                break;
            case 1:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.8f, 4.8f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.0f, cy - 1.8f), 2.1f, 2.1f), brush);
                break;
            case 2:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.6f, 4.6f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 3.3f, cy - 3.1f), 1.8f, 1.8f), brush);
                break;
            case 3:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.7f), 4.6f, 4.6f), brush, 1.45f);
                dc.DrawLine(new Vector2(cx, cy - 5.6f), new Vector2(cx, cy + 0.3f), brush, 1.6f);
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
                        RebuildDisplayedApps();
                        Redraw();
                    }
                    else if (_showingAllApps)
                    {
                        _showingAllApps = false;
                        _scrollOffset = 0;
                        RebuildDisplayedApps();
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
                    RebuildDisplayedApps();
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_RETURN && _displayedApps.Count > 0)
                {
                    var top = _displayedApps[0];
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
                    RebuildDisplayedApps();
                    Redraw();
                }
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_maxScroll > 0f)
                {
                    _scrollOffset = Math.Clamp(_scrollOffset - (delta > 0 ? 54f : -54f), 0f, _maxScroll);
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
        float viewBottom = GetAppsViewportBottom();
        if (nextBtn is null && ly >= ContentTop && ly <= viewBottom)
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

        if (_hoveredAppIndex >= 0 && _hoveredAppIndex < _displayedApps.Count)
        {
            var app = _displayedApps[_hoveredAppIndex];
            Close();
            StartMenuAppsScanner.Launch(app);
        }
    }

    private void HandleRightClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredAppIndex < 0 || _hoveredAppIndex >= _displayedApps.Count) return;

        var app = _displayedApps[_hoveredAppIndex];
        _favoritesStore.ToggleFavorite(app.Name, app.LaunchPath);
        RebuildDisplayedApps();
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
        _pillBtnFont.Dispose();
        _appNameFont.Dispose();
        _quickTitleFont.Dispose();
        _userNameFont.Dispose();
        _microFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
