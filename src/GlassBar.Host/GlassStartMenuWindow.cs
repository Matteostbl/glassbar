using System.Diagnostics;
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
/// Sleek dark Liquid Glass Spotlight / Start Menu modeled directly on the user's dark Liquid Glass reference:
/// - Ultra-rounded dark smoky Liquid Glass shell spanning the exact centered width of the dock
/// - Iconic concentric satin-white top search pill with instant Spotlight filtering
/// - Centered minimalist outlined-white icon switcher: Favoris | Toutes | Dossiers (macOS blue folders + live counts) | Système | Alimentation
/// - Centered frosted action pill at the bottom ("Toutes les applications" / "Retour aux Favoris" / "Ouvrir l'Explorateur")
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 26f;
    private const float CardH = 356f;
    private const float OuterRadius = 30f;

    private const float SearchMargin = 12f;
    private const float SearchH = 52f;
    private const float SearchRadius = 21f;

    private const float TabRowY = SearchMargin + SearchH + 14f; // 78
    private const float BodyTop = TabRowY + 42f;               // 120
    private const float BottomPillH = 32f;
    private const float BottomPillY = CardH - BottomPillH - 16f;
    private const float BodyBottom = BottomPillY - 12f;
    private const float CellH = 88f;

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

    private sealed record FolderCardItem(string Name, string Path, string CountLabel);
    private List<FolderCardItem> _folders = [];

    // 0 = Favoris, 1 = Toutes les apps, 2 = Dossiers, 3 = Système, 4 = Alimentation
    private int _activeTab;
    private string _searchQuery = string.Empty;
    private float _scrollOffset;
    private float _maxScroll;

    private string? _hoveredId;
    private int _hoveredAppIndex = -1;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(RectangleF Rect, int Index)> _appHits = [];
    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _btnHits = [];

    private readonly IDWriteTextFormat _searchFont;
    private readonly IDWriteTextFormat _badgeFont;
    private readonly IDWriteTextFormat _itemNameFont;
    private readonly IDWriteTextFormat _itemSubFont;
    private readonly IDWriteTextFormat _pillBtnFont;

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

        float usableGridW = _cardW - 52f;
        _cols = Math.Clamp((int)MathF.Floor(usableGridW / 116f), 4, 7);
        _cellW = usableGridW / _cols;

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        SeedFavoritesIfNeeded();
        InitFoldersAndLoadCountsAsync();
        RebuildDisplayedApps();

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _searchFont = MakeFmt(dw, font, FontWeight.Normal, 16.5f);
        _badgeFont = MakeFmt(dw, font, FontWeight.SemiBold, 11.0f);
        _itemNameFont = MakeFmt(dw, font, FontWeight.Medium, 12.2f);
        _itemSubFont = MakeFmt(dw, font, FontWeight.Normal, 10.4f);
        _pillBtnFont = MakeFmt(dw, font, FontWeight.Medium, 12.0f);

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
            TintOpacityMultiplier = 0.26f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, _cardW, CardH, OuterRadius, _dpiScale, animatePosition: false);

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

    private void InitFoldersAndLoadCountsAsync()
    {
        string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        (string Name, string Path)[] defs =
        [
            ("Téléchargements", Path.Combine(userProf, "Downloads")),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("Images", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("Bureau", Environment.GetFolderPath(Environment.SpecialFolder.Desktop)),
            ("Vidéos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos))
        ];

        _folders = defs.Select(d => new FolderCardItem(d.Name, d.Path, "Dossier")).ToList();

        _ = Task.Run(() =>
        {
            var updated = new List<FolderCardItem>(defs.Length);
            foreach (var d in defs)
            {
                string label = "Dossier";
                try
                {
                    if (Directory.Exists(d.Path))
                    {
                        int count = Directory.EnumerateFileSystemEntries(d.Path).Take(1000).Count();
                        label = count >= 1000 ? "999+ éléments" : $"{count} élément{(count > 1 ? "s" : "")}";
                    }
                }
                catch { }
                updated.Add(new FolderCardItem(d.Name, d.Path, label));
            }
            _folders = updated;
        });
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
        else if (_activeTab == 1)
        {
            _displayedApps = _allApps.ToList();
        }
        else
        {
            _displayedApps = _favoritesStore.Items
                .Select(f => new StartMenuAppItem(f.Name, f.LaunchPath))
                .ToList();
        }

        float viewH = BodyBottom - BodyTop;
        int rows = (int)Math.Ceiling(_displayedApps.Count / (float)_cols);
        float contentH = rows * CellH + 8f;
        _maxScroll = MathF.Max(0f, contentH - viewH);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
    }

    private void Redraw()
    {
        if (_disposed) return;

        _appHits.Clear();
        _btnHits.Clear();

        bool dark = _theme.IsDark;
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.80f, 0.83f, 0.88f, 0.62f) : new Color4(0.22f, 0.25f, 0.30f, 0.58f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);

        _card.Redraw((dc, w, h) =>
        {
            // Silky dark Frosted Glass base (Image 1 & Image 2 unified!)
            Color4 glassBase = dark
                ? new Color4(0.12f, 0.13f, 0.14f, 0.14f)
                : new Color4(0.96f, 0.98f, 1.00f, 0.16f);
            using (var bg = dc.CreateSolidColorBrush(glassBase))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), OuterRadius - 0.5f, OuterRadius - 0.5f), bg);

            DrawConcentricSearchPill(dc, w, dark, searching);
            DrawCenteredModeIconRow(dc, w, dark, primary, secondary, searching);

            if (searching || _activeTab is 0 or 1)
                DrawAppsBody(dc, w, dark, primary, secondary, macBlue, searching);
            else if (_activeTab == 2)
                DrawFoldersBody(dc, w, dark, primary, secondary);
            else if (_activeTab == 3)
                DrawSystemBody(dc, w, dark, primary, secondary, macBlue);
            else
                DrawPowerBody(dc, w, dark, primary, secondary, macBlue, macRed);

            DrawCenteredBottomPill(dc, w, dark, primary, searching);
        });
    }

    /// <summary>
    /// Iconic concentric frosted-white top search pill (exact signature element from both reference images!).
    /// </summary>
    private void DrawConcentricSearchPill(ID2D1DeviceContext dc, float w, bool dark, bool searching)
    {
        var pillRect = new RectangleF(SearchMargin, SearchMargin, w - SearchMargin * 2f, SearchH);

        // Satin pearl-white frosted pill (high contrast & ultra-clean just like Image 2!)
        Color4 pillFill = dark
            ? new Color4(0.90f, 0.91f, 0.93f, 0.90f)
            : new Color4(1.00f, 1.00f, 1.00f, 0.92f);
        using (var pb = dc.CreateSolidColorBrush(pillFill))
            dc.FillRoundedRectangle(new RoundedRectangle(pillRect, SearchRadius, SearchRadius), pb);

        using (var prim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.65f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(pillRect, SearchRadius, SearchRadius), prim, 0.9f);

        float cy = pillRect.Y + pillRect.Height * 0.5f;

        // Left dark minimalist computer/dock icon (matching Image 2!)
        float ix = pillRect.X + 24f;
        using (var iconBrush = dc.CreateSolidColorBrush(new Color4(0.14f, 0.16f, 0.20f, 0.92f)))
        {
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(ix - 8f, cy - 6.5f, 16f, 11.5f), 3.0f, 3.0f), iconBrush, 1.7f);
            dc.DrawLine(new Vector2(ix - 9.5f, cy + 7.2f), new Vector2(ix + 9.5f, cy + 7.2f), iconBrush, 1.7f);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(ix - 3.6f, cy - 2.6f, 2.2f, 4.4f), 0.9f, 0.9f), iconBrush);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(ix + 1.4f, cy - 2.6f, 2.2f, 4.4f), 0.9f, 0.9f), iconBrush);
        }

        // Teal/sky-blue vertical caret bar (signature detail from Image 1 & 2!)
        float caretX = pillRect.X + 46f;
        using (var caretBrush = dc.CreateSolidColorBrush(new Color4(0.18f, 0.56f, 0.66f, 0.90f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(caretX, cy - 11.5f, 2.0f, 23f), 1.0f, 1.0f), caretBrush);

        float textX = caretX + 7f;
        float rightReserved = 136f;

        _searchFont.TextAlignment = TextAlignment.Leading;
        if (!searching)
        {
            using var phBrush = dc.CreateSolidColorBrush(new Color4(0.38f, 0.40f, 0.44f, 0.85f));
            dc.DrawText("Rechercher une application…", _searchFont,
                new Vortice.Mathematics.Rect(textX, pillRect.Y, pillRect.Width - (textX - pillRect.X) - rightReserved, pillRect.Height),
                phBrush);
        }
        else
        {
            using var txtBrush = dc.CreateSolidColorBrush(new Color4(0.08f, 0.10f, 0.14f, 0.96f));
            dc.DrawText(_searchQuery, _searchFont,
                new Vortice.Mathematics.Rect(textX, pillRect.Y, pillRect.Width - (textX - pillRect.X) - rightReserved, pillRect.Height),
                txtBrush);
        }

        // Subtle soft-blue info chip inside pill (like "5 tools" in Image 1!)
        string chipText = searching
            ? $"{_displayedApps.Count} résultat{(_displayedApps.Count > 1 ? "s" : "")}"
            : $"{_favoritesStore.Items.Count} favoris";
        float chipW = 74f;
        var chipRect = new RectangleF(pillRect.Right - chipW - 44f, cy - 12f, chipW, 24f);
        _btnHits.Add(("pill_chip", chipRect, () =>
        {
            _searchQuery = string.Empty;
            _activeTab = _activeTab == 0 ? 1 : 0;
            _scrollOffset = 0;
            RebuildDisplayedApps();
            Redraw();
        }));

        bool chipHov = _hoveredId == "pill_chip";
        using (var cbg = dc.CreateSolidColorBrush(new Color4(0.75f, 0.86f, 0.96f, chipHov ? 0.95f : 0.72f)))
            dc.FillRoundedRectangle(new RoundedRectangle(chipRect, 9f, 9f), cbg);
        using (var ctxt = dc.CreateSolidColorBrush(new Color4(0.08f, 0.44f, 0.76f, 0.98f)))
        {
            _badgeFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(chipText, _badgeFont, new Vortice.Mathematics.Rect(chipRect.X, chipRect.Y, chipRect.Width, chipRect.Height), ctxt);
        }

        // Far-right minimalist '+' (browse/add favorite) or '×' (clear search) button inside the white pill
        var plusRect = new RectangleF(pillRect.Right - 36f, cy - 14f, 28f, 28f);
        bool plusHov = _hoveredId == "pill_plus";
        if (plusHov)
        {
            using var pHov = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.08f));
            dc.FillEllipse(new Ellipse(new Vector2(plusRect.X + 14f, plusRect.Y + 14f), 13f, 13f), pHov);
        }

        using var plusBrush = dc.CreateSolidColorBrush(new Color4(0.32f, 0.35f, 0.40f, 0.92f));
        float px = plusRect.X + 14f;
        float py = plusRect.Y + 14f;

        if (searching)
        {
            _btnHits.Add(("pill_plus", plusRect, () => { _searchQuery = string.Empty; _scrollOffset = 0; RebuildDisplayedApps(); Redraw(); }));
            dc.DrawLine(new Vector2(px - 4.8f, py - 4.8f), new Vector2(px + 4.8f, py + 4.8f), plusBrush, 1.6f);
            dc.DrawLine(new Vector2(px + 4.8f, py - 4.8f), new Vector2(px - 4.8f, py + 4.8f), plusBrush, 1.6f);
        }
        else
        {
            _btnHits.Add(("pill_plus", plusRect, () =>
            {
                _activeTab = 1;
                _scrollOffset = 0;
                RebuildDisplayedApps();
                Redraw();
            }));
            dc.DrawLine(new Vector2(px - 5.5f, py), new Vector2(px + 5.5f, py), plusBrush, 1.65f);
            dc.DrawLine(new Vector2(px, py - 5.5f), new Vector2(px, py + 5.5f), plusBrush, 1.65f);
        }
    }

    /// <summary>
    /// Centered minimalist outlined white icon bar right beneath the search pill (exact Image 2 design!).
    /// [★ Favoris] [⊞ Toutes] [📁 Dossiers] [⚙ Système]  |  [⏻ Alimentation]
    /// </summary>
    private void DrawCenteredModeIconRow(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, bool searching)
    {
        const float btnSize = 32f;
        const float gap = 12f;
        const float divGap = 16f;
        float totalW = btnSize * 5f + gap * 3f + divGap;
        float startX = (w - totalW) * 0.5f;

        for (int i = 0; i < 5; i++)
        {
            int tabIdx = i;
            float x = startX + i * (btnSize + gap) + (i == 4 ? (divGap - gap) : 0f);

            // Subtle vertical hairline before the Power icon (matching Image 2's divider!)
            if (i == 4)
            {
                float divX = x - divGap * 0.5f;
                using var divB = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.14f));
                dc.DrawLine(new Vector2(divX, TabRowY + 7f), new Vector2(divX, TabRowY + btnSize - 7f), divB, 0.9f);
            }

            var rect = new RectangleF(x, TabRowY, btnSize, btnSize);
            string id = $"mode_{i}";
            _btnHits.Add((id, rect, () =>
            {
                _searchQuery = string.Empty;
                _activeTab = tabIdx;
                _scrollOffset = 0;
                RebuildDisplayedApps();
                Redraw();
            }));

            bool active = !searching && _activeTab == i;
            bool hovered = _hoveredId == id;

            if (active || hovered)
            {
                using var selBg = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, active ? 0.15f : 0.08f)
                    : new Color4(0f, 0f, 0f, active ? 0.10f : 0.05f));
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 9f, 9f), selBg);
            }

            using var iconBrush = dc.CreateSolidColorBrush(active || hovered ? primary : new Color4(primary.R, primary.G, primary.B, 0.72f));
            DrawModeBarIcon(dc, i, rect.X + btnSize * 0.5f, rect.Y + btnSize * 0.5f, iconBrush);
        }
    }

    private void DrawAppsBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, bool searching)
    {
        float gridLeft = 26f;
        float viewH = BodyBottom - BodyTop;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var hoverBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.06f));
        using var topMatchBg = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, 0.24f));
        using var topMatchRim = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, 0.55f));
        using var favDot = dc.CreateSolidColorBrush(new Color4(0.98f, 0.74f, 0.18f, 0.96f));

        if (_displayedApps.Count == 0)
        {
            _itemNameFont.TextAlignment = TextAlignment.Center;
            string msg = searching
                ? "Aucune application trouvée"
                : "Aucun favori — cliquez sur « Toutes les applications » puis clic droit";
            dc.DrawText(msg, _itemNameFont, new Vortice.Mathematics.Rect(24f, BodyTop + viewH * 0.36f, w - 48f, 24f), sBrush);
            return;
        }

        // Vertically center neatly when there's only 1 row (like Image 2's clean horizontal row!)
        int totalRows = (int)Math.Ceiling(_displayedApps.Count / (float)_cols);
        float verticalCenterOffset = totalRows == 1 ? MathF.Max(0f, (viewH - CellH) * 0.42f) : 0f;

        dc.PushAxisAlignedClip(new Vortice.RawRectF(14f, BodyTop, w - 12f, BodyBottom), AntialiasMode.PerPrimitive);
        try
        {
            for (int i = 0; i < _displayedApps.Count; i++)
            {
                int row = i / _cols;
                int col = i % _cols;

                // Center single row horizontally if fewer items than columns
                int itemsInThisRow = row == totalRows - 1 ? _displayedApps.Count - row * _cols : _cols;
                float rowLeft = totalRows == 1
                    ? (w - itemsInThisRow * _cellW) * 0.5f
                    : gridLeft;

                float cx = rowLeft + col * _cellW;
                float cy = BodyTop + verticalCenterOffset + row * CellH - _scrollOffset;

                if (cy + CellH < BodyTop - 4f || cy > BodyBottom + 4f)
                    continue;

                var cellRect = new RectangleF(cx + 5f, cy + 2f, _cellW - 10f, CellH - 4f);
                if (cy >= BodyTop - 16f && cy + CellH <= BodyBottom + 16f)
                    _appHits.Add((cellRect, i));

                bool hovered = _hoveredAppIndex == i;
                bool isTopMatch = searching && i == 0;

                if (isTopMatch && !hovered)
                {
                    var rr = new RoundedRectangle(cellRect, 14f, 14f);
                    dc.FillRoundedRectangle(rr, topMatchBg);
                    dc.DrawRoundedRectangle(rr, topMatchRim, 0.9f);
                }
                else if (hovered)
                {
                    dc.FillRoundedRectangle(new RoundedRectangle(cellRect, 14f, 14f), hoverBg);
                }

                var app = _displayedApps[i];
                nint hIcon = _iconService.GetIconForPath(app.LaunchPath);
                float iconSize = hovered ? 44f : 40f;
                float ix = cellRect.X + (cellRect.Width - iconSize) * 0.5f;
                float iy = cellRect.Y + 8f - (hovered ? 2.2f : 0f);

                using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, hovered ? 0.22f : 0.12f)))
                    dc.FillEllipse(new Ellipse(new Vector2(ix + iconSize * 0.5f, iy + iconSize + 1.5f), iconSize * 0.34f, 2.4f), sh);

                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, hIcon);
                if (bmp is not null)
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);

                if ((_activeTab == 1 || searching) && _favoritesStore.IsFavorite(app.LaunchPath))
                    dc.FillEllipse(new Ellipse(new Vector2(cellRect.Right - 10f, cellRect.Y + 10f), 2.6f, 2.6f), favDot);

                string label = app.Name.Length <= 13 ? app.Name : app.Name[..12] + "…";
                _itemNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(label, _itemNameFont,
                    new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Bottom - 26f, cellRect.Width - 4f, 18f), pBrush);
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
            float thumbY = BodyTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.22f) : new Color4(0f, 0f, 0f, 0.16f));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(w - 10f, thumbY, 3.5f, thumbH), 1.75f, 1.75f), sb);
        }
    }

    /// <summary>
    /// Exact visual replica of Image 2's macOS Sky-Blue Folders row with live element counts!
    /// </summary>
    private void DrawFoldersBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary)
    {
        float viewH = BodyBottom - BodyTop;
        int count = _folders.Count;
        float slotW = MathF.Min(118f, (w - 48f) / Math.Max(1, count));
        float startX = (w - slotW * count) * 0.5f;
        float rowY = BodyTop + MathF.Max(0f, (viewH - 96f) * 0.44f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var hoverBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(0f, 0f, 0f, 0.06f));

        for (int i = 0; i < count; i++)
        {
            var folder = _folders[i];
            var rect = new RectangleF(startX + i * slotW + 4f, rowY, slotW - 8f, 94f);
            string id = $"fld_{i}";
            string path = folder.Path;
            _btnHits.Add((id, rect, () =>
            {
                Close();
                try { Process.Start(new ProcessStartInfo { FileName = Directory.Exists(path) ? path : "explorer.exe", UseShellExecute = true }); } catch { }
            }));

            bool hovered = _hoveredId == id;
            if (hovered)
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 14f, 14f), hoverBg);

            float fW = hovered ? 46f : 43f;
            float fH = hovered ? 36f : 33.5f;
            float fx = rect.X + (rect.Width - fW) * 0.5f;
            float fy = rect.Y + 12f - (hovered ? 2f : 0f);
            DrawMacBlueFolderIcon(dc, fx, fy, fW, fH);

            _itemNameFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(folder.Name, _itemNameFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 54f, rect.Width, 18f), pBrush);

            _itemSubFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(folder.CountLabel, _itemSubFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 72f, rect.Width, 15f), sBrush);
        }
    }

    private void DrawMacBlueFolderIcon(ID2D1DeviceContext dc, float x, float y, float w, float h)
    {
        // Back tab (macOS sky-blue folder back)
        using (var tabBrush = dc.CreateSolidColorBrush(new Color4(0.14f, 0.62f, 0.94f, 1f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(x, y, w * 0.44f, h * 0.34f), 4.5f, 4.5f), tabBrush);

        // Front vibrant gradient body
        var bodyRect = new RectangleF(x, y + h * 0.15f, w, h * 0.85f);
        GradientStop[] stops =
        [
            new GradientStop(0.0f, new Color4(0.28f, 0.78f, 1.00f, 1f)),
            new GradientStop(1.0f, new Color4(0.02f, 0.54f, 0.92f, 1f))
        ];
        using var sc = dc.CreateGradientStopCollection(stops);
        using var grad = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(x, bodyRect.Top), new Vector2(x, bodyRect.Bottom)), sc);
        dc.FillRoundedRectangle(new RoundedRectangle(bodyRect, 5.5f, 5.5f), grad);

        // Subtle specular top lip
        using var lip = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.34f));
        dc.DrawLine(new Vector2(x + 5f, bodyRect.Top + 1.2f), new Vector2(x + w - 5f, bodyRect.Top + 1.2f), lip, 1.0f);
    }

    private void DrawSystemBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue)
    {
        (string Id, string Title, string Sub, Color4 Accent, int IconKind, Action OnClick)[] items =
        [
            ("sys_gb", "Réglages GlassBar", "Apparence & dock", new Color4(0.36f, 0.42f, 0.98f, 1f), 2, () => { Close(); _onOpenSettings(); }),
            ("sys_win", "Paramètres", "Système Windows", new Color4(0.04f, 0.56f, 0.98f, 1f), 3, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:"); }),
            ("sys_tm", "Tâches", "Performances PC", new Color4(0.18f, 0.78f, 0.45f, 1f), 5, () => { Close(); ShellActions.OpenSettingsUri("taskmgr.exe"); }),
            ("sys_ws", "Menu Windows", "Menu natif", new Color4(0.54f, 0.58f, 0.68f, 1f), 4, () => { Close(); _onOpenNativeStart(); })
        ];

        DrawIconCardRow(dc, w, dark, primary, secondary, items);
    }

    private void DrawPowerBody(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed)
    {
        (string Id, string Title, string Sub, Color4 Accent, int IconKind, Action OnClick)[] items =
        [
            ("pwr_lock", "Verrouiller", "Session Windows", new Color4(0.04f, 0.56f, 0.98f, 1f), 10, () => { Close(); ShellActions.LockSession(); }),
            ("pwr_sleep", "Mettre en veille", "Économie d'énergie", new Color4(0.56f, 0.38f, 0.96f, 1f), 11, () => { Close(); ShellActions.SleepComputer(); }),
            ("pwr_rst", "Redémarrer", "Relancer le PC", new Color4(0.96f, 0.62f, 0.16f, 1f), 12, () => { Close(); ShellActions.RestartComputer(); }),
            ("pwr_off", "Éteindre", "Arrêter le PC", macRed, 13, () => { Close(); ShellActions.ShutdownComputer(); })
        ];

        DrawIconCardRow(dc, w, dark, primary, secondary, items);
    }

    private void DrawIconCardRow(
        ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary,
        (string Id, string Title, string Sub, Color4 Accent, int IconKind, Action OnClick)[] items)
    {
        float viewH = BodyBottom - BodyTop;
        float slotW = MathF.Min(132f, (w - 48f) / items.Length);
        float startX = (w - slotW * items.Length) * 0.5f;
        float rowY = BodyTop + MathF.Max(0f, (viewH - 96f) * 0.44f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
        using var hoverBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(0f, 0f, 0f, 0.06f));

        for (int i = 0; i < items.Length; i++)
        {
            var it = items[i];
            var rect = new RectangleF(startX + i * slotW + 5f, rowY, slotW - 10f, 94f);
            _btnHits.Add((it.Id, rect, it.OnClick));
            bool hov = _hoveredId == it.Id;

            if (hov)
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 14f, 14f), hoverBg);

            float bSize = hov ? 44f : 40f;
            var badge = new RectangleF(rect.X + (rect.Width - bSize) * 0.5f, rect.Y + 8f - (hov ? 2f : 0f), bSize, bSize);
            using (var bBg = dc.CreateSolidColorBrush(new Color4(it.Accent.R, it.Accent.G, it.Accent.B, hov ? 0.96f : 0.84f)))
                dc.FillRoundedRectangle(new RoundedRectangle(badge, 12f, 12f), bBg);
            using (var bRim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.28f)))
                dc.DrawRoundedRectangle(new RoundedRectangle(badge, 12f, 12f), bRim, 0.8f);

            DrawCenterGlyph(dc, it.IconKind, badge.X + bSize * 0.5f, badge.Y + bSize * 0.5f, whiteBrush);

            _itemNameFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(it.Title, _itemNameFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 54f, rect.Width, 18f), pBrush);

            _itemSubFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(it.Sub, _itemSubFont, new Vortice.Mathematics.Rect(rect.X, rect.Y + 72f, rect.Width, 15f), sBrush);
        }
    }

    /// <summary>
    /// Centered translucent frosted bottom pill button (exact replica of "Choose Folder" in Image 2!).
    /// </summary>
    private void DrawCenteredBottomPill(ID2D1DeviceContext dc, float w, bool dark, Color4 primary, bool searching)
    {
        string label;
        Action onClick;

        if (searching)
        {
            label = "Effacer la recherche";
            onClick = () => { _searchQuery = string.Empty; _scrollOffset = 0; RebuildDisplayedApps(); Redraw(); };
        }
        else if (_activeTab == 0)
        {
            label = "Toutes les applications";
            onClick = () => { _activeTab = 1; _scrollOffset = 0; RebuildDisplayedApps(); Redraw(); };
        }
        else if (_activeTab == 1)
        {
            label = "Retour aux Favoris";
            onClick = () => { _activeTab = 0; _scrollOffset = 0; RebuildDisplayedApps(); Redraw(); };
        }
        else if (_activeTab == 2)
        {
            label = "Ouvrir l'Explorateur";
            onClick = () => { Close(); ShellActions.OpenExplorer(); };
        }
        else
        {
            label = "Réglages GlassBar";
            onClick = () => { Close(); _onOpenSettings(); };
        }

        float pillW = MathF.Max(148f, label.Length * 7.2f + 34f);
        var rect = new RectangleF((w - pillW) * 0.5f, BottomPillY, pillW, BottomPillH);
        _btnHits.Add(("bottom_pill", rect, onClick));

        bool hov = _hoveredId == "bottom_pill";
        Color4 bgCol = dark
            ? new Color4(1f, 1f, 1f, hov ? 0.22f : 0.12f)
            : new Color4(0f, 0f, 0f, hov ? 0.14f : 0.08f);
        Color4 rimCol = dark
            ? new Color4(1f, 1f, 1f, hov ? 0.26f : 0.14f)
            : new Color4(0f, 0f, 0f, 0.08f);

        using var bg = dc.CreateSolidColorBrush(bgCol);
        using var rim = dc.CreateSolidColorBrush(rimCol);
        using var txt = dc.CreateSolidColorBrush(primary);

        var rr = new RoundedRectangle(rect, 10f, 10f);
        dc.FillRoundedRectangle(rr, bg);
        dc.DrawRoundedRectangle(rr, rim, 0.8f);

        _pillBtnFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(label, _pillBtnFont, new Vortice.Mathematics.Rect(rect.X, rect.Y, rect.Width, rect.Height), txt);
    }

    private static void DrawModeBarIcon(ID2D1DeviceContext dc, int idx, float cx, float cy, ID2D1Brush brush)
    {
        switch (idx)
        {
            case 0: // Favoris (clean star / sparkle outline)
                dc.DrawLine(new Vector2(cx, cy - 6.8f), new Vector2(cx, cy + 6.8f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 6.8f, cy), new Vector2(cx + 6.8f, cy), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 4.4f, cy - 4.4f), new Vector2(cx + 4.4f, cy + 4.4f), brush, 1.2f);
                dc.DrawLine(new Vector2(cx + 4.4f, cy - 4.4f), new Vector2(cx - 4.4f, cy + 4.4f), brush, 1.2f);
                break;

            case 1: // Toutes les apps (2x2 clean outlined grid)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy - 6.2f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.0f, cy - 6.2f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy + 1.0f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.0f, cy + 1.0f, 5.2f, 5.2f), 1.4f, 1.4f), brush, 1.35f);
                break;

            case 2: // Dossiers (clean outlined folder matching Image 2!)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.0f, cy - 4.2f, 14.0f, 9.6f), 2.0f, 2.0f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 6.8f, cy - 4.2f), new Vector2(cx - 1.5f, cy - 6.4f), brush, 1.4f);
                dc.DrawLine(new Vector2(cx - 1.5f, cy - 6.4f), new Vector2(cx + 1.5f, cy - 4.2f), brush, 1.4f);
                break;

            case 3: // Système (clean sliders)
                dc.DrawLine(new Vector2(cx - 6.8f, cy - 3.0f), new Vector2(cx + 6.8f, cy - 3.0f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.2f, cy - 3.0f), 2.3f, 2.3f), brush);
                dc.DrawLine(new Vector2(cx - 6.8f, cy + 3.0f), new Vector2(cx + 6.8f, cy + 3.0f), brush, 1.4f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.2f, cy + 3.0f), 2.3f, 2.3f), brush);
                break;

            case 4: // Alimentation (clean power symbol)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 1.0f), 5.6f, 5.6f), brush, 1.45f);
                dc.DrawLine(new Vector2(cx, cy - 6.5f), new Vector2(cx, cy + 0.2f), brush, 1.55f);
                break;
        }
    }

    private static void DrawCenterGlyph(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush brush)
    {
        switch (kind)
        {
            case 2: // Sliders
                dc.DrawLine(new Vector2(cx - 7f, cy - 3.5f), new Vector2(cx + 7f, cy - 3.5f), brush, 1.7f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.4f, cy - 3.5f), 2.8f, 2.8f), brush);
                dc.DrawLine(new Vector2(cx - 7f, cy + 3.5f), new Vector2(cx + 7f, cy + 3.5f), brush, 1.7f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.4f, cy + 3.5f), 2.8f, 2.8f), brush);
                break;
            case 3: // Settings gear
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.2f, 6.2f), brush, 1.75f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.4f, 2.4f), brush, 1.5f);
                break;
            case 4: // Windows 4 tiles
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy - 6.2f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.8f, cy - 6.2f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.2f, cy + 0.8f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 0.8f, cy + 0.8f, 5.4f, 5.4f), 1.3f, 1.3f), brush);
                break;
            case 5: // Task Manager pulse
                dc.DrawLine(new Vector2(cx - 7.5f, cy + 1.5f), new Vector2(cx - 3.2f, cy + 1.5f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx - 3.2f, cy + 1.5f), new Vector2(cx - 0.6f, cy - 6.0f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx - 0.6f, cy - 6.0f), new Vector2(cx + 2.2f, cy + 5.2f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx + 2.2f, cy + 5.2f), new Vector2(cx + 4.2f, cy + 0.8f), brush, 1.75f);
                dc.DrawLine(new Vector2(cx + 4.2f, cy + 0.8f), new Vector2(cx + 7.5f, cy + 0.8f), brush, 1.75f);
                break;
            case 10: // Lock
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.6f, cy - 0.6f, 11.2f, 8.0f), 2.0f, 2.0f), brush, 1.7f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 3.4f, cy - 6.8f, 6.8f, 7.0f), 3.4f, 3.4f), brush, 1.65f);
                break;
            case 11: // Sleep
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.2f, 6.2f), brush, 1.75f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.6f, cy - 2.2f), 2.6f, 2.6f), brush);
                break;
            case 12: // Restart
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 6.0f, 6.0f), brush, 1.75f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 4.2f, cy - 3.8f), 2.3f, 2.3f), brush);
                break;
            case 13: // Power
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 1.0f), 6.0f, 6.0f), brush, 1.8f);
                dc.DrawLine(new Vector2(cx, cy - 7.2f), new Vector2(cx, cy + 0.4f), brush, 1.95f);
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
                    else if (_activeTab != 0)
                    {
                        _activeTab = 0;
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
                if (vk == HostWin32.VK_RETURN && _displayedApps.Count > 0 && (!string.IsNullOrWhiteSpace(_searchQuery) || _activeTab is 0 or 1))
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
                if (_maxScroll > 0f && (!string.IsNullOrWhiteSpace(_searchQuery) || _activeTab is 0 or 1))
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
        if (nextBtn is null && ly >= BodyTop && ly <= BodyBottom)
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
        _badgeFont.Dispose();
        _itemNameFont.Dispose();
        _itemSubFont.Dispose();
        _pillBtnFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
