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
/// Harmonized Windows 11-inspired Start Menu featuring:
/// - Unified smoked-acrylic / satin-alabaster surface matching Control Center &amp; all GlassBar popups
/// - Top Spotlight search bar with live app + 60+ Windows Settings search and 144Hz gliding caret
/// - Windows 11 25H2-style App Category Folder Cards (3 direct-launch icons + 2x2 mini-cluster to expand each group)
/// - Clean harmonized Settings &amp; Quick Controls strip below the app groups
/// - Bottom profile &amp; action bar (user avatar, settings, all-apps toggle, inline power popover)
/// </summary>
internal sealed class GlassStartMenuWindow : IDisposable
{
    private const float PadDip = 26f;
    private const float CardW = 1020f;
    private const float CardH = 624f;
    private const float OuterRadius = 26f;

    private const float SearchX = 34f;
    private const float SearchY = 24f;
    private const float SearchW = CardW - 68f;
    private const float SearchH = 48f;
    private const float SearchRadius = 16f;

    private const float HeaderY = 88f;
    private const float GroupsTop = 122f;
    private const float FooterH = 60f;
    private const float FooterY = CardH - FooterH; // 564
    private const float FullAppsBottom = FooterY - 12f; // 552

    private const int AllAppsCols = 7;
    private const float GridPadX = 34f;
    private const float AllAppsCellW = (CardW - GridPadX * 2f) / AllAppsCols; // 136 DIP
    private const float AllAppsCellH = 102f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private GlassTheme _theme;
    private readonly float _dpiScale;

    private readonly PinnedAppsStore _pinnedStore;
    private readonly StartFavoritesStore _favoritesStore;
    private readonly StartCategoriesStore _categoriesStore;
    private readonly PinnedAppIconService _iconService;
    private readonly string _networkStatus;
    private readonly string _audioStatus;
    private readonly string _brightnessStatus;
    private readonly Action _onOpenSettings;
    private readonly Action _onOpenControls;
    private readonly Action _onOpenNetwork;
    private readonly Action _onOpenBrightness;
    private readonly Action _onOpenAudio;
    private readonly Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> _onShowItemContextMenu;
    private readonly Action<string, string, int, int> _onShowCategoryContextMenu;
    private readonly Action<int, int> _onShowProfileMenu;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private sealed record DisplayedEntry(StartMenuAppItem? App, WindowsSettingSearchItem? Setting)
    {
        public string DisplayName => App?.Name ?? Setting!.Title;
        public bool IsSetting => Setting is not null;
    }

    private sealed record AppCategoryGroup(string Id, string Name, bool IsCustom, List<StartMenuAppItem> Apps);

    private readonly IReadOnlyList<StartMenuAppItem> _allApps;
    private List<AppCategoryGroup> _categoryGroups = [];
    private List<DisplayedEntry> _displayedItems = [];

    private bool _showAllApps;
    private AppCategoryGroup? _expandedGroup;
    private bool _powerMenuOpen;
    private bool _categoryEditorOpen;
    private bool _editingProfileName;
    private string? _editingCategoryId; // null = creating new category, non-null = renaming existing category
    private string _categoryEditorText = string.Empty;
    private string _searchQuery = string.Empty;
    private int _caretIndex;
    private int _selectionAnchor;
    private float _searchScrollX;
    private long _lastSearchClickTicks;
    private bool _isOverSearchBar;
    private bool HasSelection => _selectionAnchor != _caretIndex;
    private int SelStart => Math.Min(_caretIndex, _selectionAnchor);
    private int SelEnd => Math.Max(_caretIndex, _selectionAnchor);
    private float _scrollOffset;
    private float _targetScrollOffset;
    private float _maxScroll;

    // 144Hz animation state
    private const nuint CaretTimerId = 9001;
    private readonly HighResFramePacer _framePacer;
    private volatile bool _animActive;
    private long _lastAnimTicks;

    private float _contentTransitionElapsed = 0.24f;
    private int _transitionDir = 1;
    private float _powerMenuAnim;
    private float _scrollBarAlpha = 0.35f;
    private bool _caretVisible = true;
    private float _caretAlpha = 0.92f;
    private float _caretOffsetDip;
    private float _targetCaretOffsetDip;
    private readonly Dictionary<string, float> _btnHover = new(StringComparer.Ordinal);
    private string? _hoveredId;
    private string? _pressedId;
    private float _pressSquish;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(string Id, RectangleF Rect, Action OnClick, StartMenuAppItem? App, WindowsSettingSearchItem? Setting)> _hits = [];

    private readonly IDWriteTextFormat _searchFont;
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _groupLabelFont;
    private readonly IDWriteTextFormat _itemNameFont;
    private readonly IDWriteTextFormat _optionTitleFont;
    private readonly IDWriteTextFormat _optionSubFont;
    private readonly IDWriteTextFormat _footerUserFont;
    private readonly IDWriteTextFormat _badgeFont;

    public nint Hwnd { get; }
    public bool SuppressAutoClose { get; set; }

    private bool IsDark => _theme.IsDark;

    public GlassStartMenuWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int dockTopY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        GlassBarSettings settings,
        PinnedAppsStore pinnedStore,
        StartFavoritesStore favoritesStore,
        StartCategoriesStore categoriesStore,
        PinnedAppIconService iconService,
        string networkStatus,
        string audioStatus,
        string brightnessStatus,
        Action onOpenSettings,
        Action onOpenControls,
        Action onOpenNetwork,
        Action onOpenBrightness,
        Action onOpenAudio,
        Action<StartMenuAppItem?, WindowsSettingSearchItem?, int, int> onShowItemContextMenu,
        Action<string, string, int, int> onShowCategoryContextMenu,
        Action<int, int> onShowProfileMenu,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _settings = settings;
        _dpiScale = monitor.ScaleFactor;
        _pinnedStore = pinnedStore;
        _favoritesStore = favoritesStore;
        _categoriesStore = categoriesStore;
        _iconService = iconService;
        _networkStatus = networkStatus;
        _audioStatus = audioStatus;
        _brightnessStatus = brightnessStatus;
        _onOpenSettings = onOpenSettings;
        _onOpenControls = onOpenControls;
        _onOpenNetwork = onOpenNetwork;
        _onOpenBrightness = onOpenBrightness;
        _onOpenAudio = onOpenAudio;
        _onShowItemContextMenu = onShowItemContextMenu;
        _onShowCategoryContextMenu = onShowCategoryContextMenu;
        _onShowProfileMenu = onShowProfileMenu;
        _onClosed = onClosed;

        // Keep unused constructor status/callbacks referenced cleanly
        _ = _networkStatus;
        _ = _audioStatus;
        _ = _brightnessStatus;
        _ = _onOpenNetwork;
        _ = _onOpenBrightness;
        _ = _onOpenAudio;

        _allApps = StartMenuAppsScanner.GetInstalledApps();
        BuildCategoryGroups();
        RebuildDisplayedApps();

        string font = theme.Typography.FontFamily;
        _searchFont = MakeFmt(_d2d, font, FontWeight.Normal, 15.6f);
        _sectionFont = MakeFmt(_d2d, font, FontWeight.SemiBold, 15.0f);
        _groupLabelFont = MakeFmt(_d2d, font, FontWeight.Medium, 13.4f);
        _itemNameFont = MakeFmt(_d2d, font, FontWeight.Normal, 12.6f);
        _optionTitleFont = MakeFmt(_d2d, font, FontWeight.Medium, 13.6f);
        _optionSubFont = MakeFmt(_d2d, font, FontWeight.Normal, 11.8f);
        _footerUserFont = MakeFmt(_d2d, font, FontWeight.Medium, 14.2f);
        _badgeFont = MakeFmt(_d2d, font, FontWeight.SemiBold, 12.8f);

        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        // Horizontally centered on the active monitor above the Dock
        _ = anchorScreenX;
        int idealX = monitor.WorkArea.Left + (monitor.WorkArea.Width - winW) / 2;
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

        // Unified harmonized smoked-acrylic / satin surface matching Control Center & all popups!
        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.14f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, CardW, CardH, OuterRadius, _dpiScale, animatePosition: false);

        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, monitor.RefreshRateHz, $"GlassStartMenu-{monitor.RefreshRateHz}Hz");
        HostWin32.SetTimer(Hwnd, CaretTimerId, 520, 0);

        TriggerContentTransition();
        Redraw();
        _card.PlayEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);
        HostWin32.SetFocus(Hwnd);
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush glassBrush)
    {
        if (_disposed) return;
        _theme = theme;
        _card.UpdateGlassBrush(glassBrush);
        _card.ApplyTheme(theme);
        Redraw();
    }

    public void RefreshThemeLive()
    {
        if (_disposed) return;
        Redraw();
    }

    private static IDWriteTextFormat MakeFmt(Direct2DContext d2d, string font, FontWeight w, float size)
    {
        var f = d2d.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    public void BeginCreateCategory()
    {
        if (_disposed) return;
        _powerMenuOpen = false;
        _categoryEditorOpen = true;
        _editingProfileName = false;
        _editingCategoryId = null;
        _categoryEditorText = string.Empty;
        HostWin32.SetForegroundWindow(Hwnd);
        HostWin32.SetFocus(Hwnd);
        ResetCaretBlink(snapPosition: true);
        Redraw();
    }

    public void BeginRenameCategory(string categoryId, string currentName)
    {
        if (_disposed) return;
        _powerMenuOpen = false;
        _categoryEditorOpen = true;
        _editingProfileName = false;
        _editingCategoryId = categoryId;
        _categoryEditorText = currentName;
        HostWin32.SetForegroundWindow(Hwnd);
        HostWin32.SetFocus(Hwnd);
        ResetCaretBlink(snapPosition: true);
        Redraw();
    }

    public void BeginEditProfileName()
    {
        if (_disposed) return;
        _powerMenuOpen = false;
        _categoryEditorOpen = true;
        _editingProfileName = true;
        _editingCategoryId = null;
        _categoryEditorText = GetEffectiveProfileName();
        HostWin32.SetForegroundWindow(Hwnd);
        HostWin32.SetFocus(Hwnd);
        ResetCaretBlink(snapPosition: true);
        Redraw();
    }

    private string GetEffectiveProfileName()
    {
        if (!string.IsNullOrWhiteSpace(_settings.StartMenuProfileName))
            return _settings.StartMenuProfileName.Trim();
        return string.IsNullOrWhiteSpace(Environment.UserName) ? "Utilisateur" : Environment.UserName;
    }

    public void OpenCategoryById(string categoryId)
    {
        if (_disposed) return;
        var grp = _categoryGroups.FirstOrDefault(g => string.Equals(g.Id, categoryId, StringComparison.OrdinalIgnoreCase));
        if (grp is null) return;
        _powerMenuOpen = false;
        _categoryEditorOpen = false;
        _showAllApps = false;
        _expandedGroup = grp;
        _scrollOffset = 0f;
        _targetScrollOffset = 0f;
        RebuildDisplayedApps();
        TriggerContentTransition(dir: 1);
        Redraw();
    }

    private void CommitCategoryEditor()
    {
        string trimmed = _categoryEditorText.Trim();
        if (_editingProfileName)
        {
            _settings.StartMenuProfileName = trimmed.Length > 0 ? trimmed : null;
            _settings.Save();
            _categoryEditorOpen = false;
            _editingProfileName = false;
            _editingCategoryId = null;
            _categoryEditorText = string.Empty;
            Redraw();
            return;
        }

        if (trimmed.Length == 0)
        {
            _categoryEditorOpen = false;
            Redraw();
            return;
        }

        if (_editingCategoryId is null)
            _categoriesStore.AddCategory(trimmed);
        else
            _categoriesStore.RenameCategory(_editingCategoryId, trimmed);

        _categoryEditorOpen = false;
        _editingCategoryId = null;
        _categoryEditorText = string.Empty;
        BuildCategoryGroups();
        RebuildDisplayedApps();
        Redraw();
    }

    private void BuildCategoryGroups()
    {
        // Combine pinned apps first (so user's key apps appear prominently as preview icons!), then all installed apps
        var unified = new List<StartMenuAppItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pin in _pinnedStore.Items)
        {
            if (pin.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
                continue;
            if (seen.Add(pin.Name))
                unified.Add(new StartMenuAppItem(pin.Name, pin.ExecutablePath));
        }
        foreach (var app in _allApps)
        {
            if (seen.Add(app.Name))
                unified.Add(app);
        }

        var buckets = new Dictionary<string, List<StartMenuAppItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in _categoriesStore.Categories)
            buckets[cat.Id] = [];

        foreach (var app in unified)
        {
            string catId = _categoriesStore.ResolveCategoryIdForApp(app.Name, app.LaunchPath);
            if (!buckets.TryGetValue(catId, out var list) && _categoriesStore.Categories.Count > 0)
                list = buckets[_categoriesStore.Categories[^1].Id];
            list?.Add(app);
        }

        string? prevExpandedId = _expandedGroup?.Id;
        _categoryGroups = _categoriesStore.Categories
            .Select(cat => new AppCategoryGroup(cat.Id, cat.Name, cat.IsCustom, buckets.TryGetValue(cat.Id, out var apps) ? apps : []))
            .ToList();

        if (prevExpandedId is not null)
        {
            _expandedGroup = _categoryGroups.FirstOrDefault(g => string.Equals(g.Id, prevExpandedId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void RebuildDisplayedApps()
    {
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        if (searching)
        {
            string q = _searchQuery.Trim();
            var ranked = new List<(DisplayedEntry Entry, int Score)>();
            var seenNormNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var app in _allApps)
            {
                int score = WindowsSettingsCatalog.ScoreAppName(app.Name, q);
                if (score > 0)
                {
                    ranked.Add((new DisplayedEntry(app, null), score));
                    seenNormNames.Add(WindowsSettingsCatalog.NormalizeForSearch(app.Name));
                }
            }

            foreach (var match in WindowsSettingsCatalog.Search(q, maxResults: 18))
            {
                string normSettingTitle = WindowsSettingsCatalog.NormalizeForSearch(match.Item.Title);
                if (seenNormNames.Contains(normSettingTitle))
                    continue;
                ranked.Add((new DisplayedEntry(null, match.Item), match.Score));
            }

            _displayedItems = ranked
                .OrderByDescending(r => r.Score)
                .ThenBy(r => r.Entry.IsSetting)
                .ThenBy(r => r.Entry.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(r => r.Entry)
                .ToList();
        }
        else if (_expandedGroup is not null)
        {
            _displayedItems = _expandedGroup.Apps
                .Select(a => new DisplayedEntry(a, null))
                .ToList();
        }
        else if (_showAllApps)
        {
            _displayedItems = _allApps
                .Select(a => new DisplayedEntry(a, null))
                .ToList();
        }
        else
        {
            _displayedItems = [];
        }

        float viewH = FullAppsBottom - GroupsTop;
        if (searching || _showAllApps || _expandedGroup is not null)
        {
            int rows = (int)Math.Ceiling(_displayedItems.Count / (float)AllAppsCols);
            float contentH = rows * AllAppsCellH + 8f;
            _maxScroll = MathF.Max(0f, contentH - viewH);
        }
        else
        {
            int groupRows = (int)Math.Ceiling(_categoryGroups.Count / 4.0);
            float contentH = groupRows * 220f - 14f;
            _maxScroll = MathF.Max(0f, contentH - viewH);
        }
        _targetScrollOffset = Math.Clamp(_targetScrollOffset, 0f, _maxScroll);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
    }

    private void TriggerContentTransition(int dir = 1)
    {
        _transitionDir = dir;
        _contentTransitionElapsed = 0f;
        EnsureAnimRunning();
    }

    private void ResetCaretBlink(bool snapPosition = false)
    {
        _caretVisible = true;
        _caretAlpha = 0.95f;
        UpdateTargetCaretOffset(snapPosition);
        if (Hwnd != 0 && !_disposed)
            HostWin32.SetTimer(Hwnd, CaretTimerId, 520, 0);
        EnsureAnimRunning();
    }

    private float GetSearchTextWidthDip() => SearchW - (_searchQuery.Length > 0 ? 74f : 50f);

    private float MeasureCaretDip(int charIndex)
    {
        if (string.IsNullOrEmpty(_searchQuery) || charIndex <= 0)
            return 0f;

        int clamped = Math.Clamp(charIndex, 0, _searchQuery.Length);
        string prefix = clamped == _searchQuery.Length ? _searchQuery : _searchQuery[..clamped];
        using var layout = _d2d.DWriteFactory.CreateTextLayout(prefix, _searchFont, 4096f, SearchH);
        return layout.Metrics.WidthIncludingTrailingWhitespace;
    }

    private void UpdateTargetCaretOffset(bool snap)
    {
        float rawCaretX = MeasureCaretDip(_caretIndex);
        float visibleW = MathF.Max(40f, GetSearchTextWidthDip() - 4f);

        // Auto-pan horizontal scroll inside search bar if user types a long query
        if (rawCaretX - _searchScrollX > visibleW)
            _searchScrollX = rawCaretX - visibleW;
        else if (rawCaretX - _searchScrollX < 0f)
            _searchScrollX = rawCaretX;
        if (string.IsNullOrEmpty(_searchQuery))
            _searchScrollX = 0f;

        _targetCaretOffsetDip = Math.Clamp(rawCaretX - _searchScrollX, 0f, visibleW + 2f);
        if (snap)
            _caretOffsetDip = _targetCaretOffsetDip;
    }

    private void SetSearchQuery(string next, int nextCaret, int? nextAnchor = null, bool snapCaret = true)
    {
        _powerMenuOpen = false;
        _searchQuery = next;
        _caretIndex = Math.Clamp(nextCaret, 0, _searchQuery.Length);
        _selectionAnchor = Math.Clamp(nextAnchor ?? _caretIndex, 0, _searchQuery.Length);
        _scrollOffset = 0f;
        _targetScrollOffset = 0f;
        ResetCaretBlink(snapPosition: snapCaret);
        RebuildDisplayedApps();
        Redraw();
    }

    private void InsertSearchText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        int start = HasSelection ? SelStart : _caretIndex;
        int end = HasSelection ? SelEnd : _caretIndex;
        string cleaned = text.Replace("\r", "").Replace("\n", " ");
        int maxAllowed = Math.Max(0, 64 - (_searchQuery.Length - (end - start)));
        if (maxAllowed <= 0) return;
        if (cleaned.Length > maxAllowed) cleaned = cleaned[..maxAllowed];

        string next = _searchQuery[..start] + cleaned + _searchQuery[end..];
        SetSearchQuery(next, start + cleaned.Length, snapCaret: true);
    }

    private int HitTestSearchCharIndex(float localDipX)
    {
        if (string.IsNullOrEmpty(_searchQuery)) return 0;
        float textX = SearchX + 38f;
        float relX = MathF.Max(0f, (localDipX - textX) + _searchScrollX);

        int bestIdx = 0;
        float bestDist = MathF.Abs(relX);
        for (int i = 1; i <= _searchQuery.Length; i++)
        {
            float cx = MeasureCaretDip(i);
            float dist = MathF.Abs(relX - cx);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
            if (cx > relX + 12f)
                break;
        }
        return bestIdx;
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
        dt = Math.Clamp(dt, 0.001f, 0.05f);

        bool stillMoving = false;

        if (_contentTransitionElapsed < 0.24f)
        {
            _contentTransitionElapsed = MathF.Min(0.24f, _contentTransitionElapsed + dt);
            if (_contentTransitionElapsed < 0.24f)
                stillMoving = true;
        }

        float targetPwr = _powerMenuOpen ? 1f : 0f;
        float pwrDelta = targetPwr - _powerMenuAnim;
        if (MathF.Abs(pwrDelta) > 0.005f)
        {
            _powerMenuAnim += pwrDelta * (1f - MathF.Exp(-24f * dt));
            stillMoving = true;
        }
        else _powerMenuAnim = targetPwr;

        float scrollDelta = _targetScrollOffset - _scrollOffset;
        if (MathF.Abs(scrollDelta) > 0.12f)
        {
            _scrollOffset += scrollDelta * (1f - MathF.Exp(-16f * dt));
            _scrollBarAlpha += (1f - _scrollBarAlpha) * (1f - MathF.Exp(-14f * dt));
            stillMoving = true;
        }
        else
        {
            _scrollOffset = _targetScrollOffset;
            float targetSb = 0.35f;
            if (MathF.Abs(targetSb - _scrollBarAlpha) > 0.01f)
            {
                _scrollBarAlpha += (targetSb - _scrollBarAlpha) * (1f - MathF.Exp(-7f * dt));
                stillMoving = true;
            }
            else _scrollBarAlpha = targetSb;
        }

        float hoverFactor = 1f - MathF.Exp(-22f * dt);
        if (_hoveredId is not null && !_btnHover.ContainsKey(_hoveredId))
            _btnHover[_hoveredId] = 0f;

        if (_btnHover.Count > 0)
        {
            List<string>? toRemove = null;
            foreach (string key in _btnHover.Keys.ToList())
            {
                float target = key == _hoveredId ? 1f : 0f;
                float val = _btnHover[key];
                val += (target - val) * hoverFactor;
                if (MathF.Abs(target - val) > 0.005f)
                {
                    _btnHover[key] = val;
                    stillMoving = true;
                }
                else if (target == 0f) (toRemove ??= []).Add(key);
                else _btnHover[key] = 1f;
            }
            if (toRemove is not null)
                foreach (string k in toRemove) _btnHover.Remove(k);
        }

        float targetPress = _pressedId is not null ? 1f : 0f;
        if (MathF.Abs(targetPress - _pressSquish) > 0.008f)
        {
            _pressSquish += (targetPress - _pressSquish) * (1f - MathF.Exp(-26f * dt));
            stillMoving = true;
        }
        else _pressSquish = targetPress;

        float targetCaret = _caretVisible ? 0.92f : 0.14f;
        if (MathF.Abs(targetCaret - _caretAlpha) > 0.01f)
        {
            _caretAlpha += (targetCaret - _caretAlpha) * (1f - MathF.Exp(-14f * dt));
            stillMoving = true;
        }
        else _caretAlpha = targetCaret;

        if (MathF.Abs(_targetCaretOffsetDip - _caretOffsetDip) > 0.12f)
        {
            _caretOffsetDip += (_targetCaretOffsetDip - _caretOffsetDip) * (1f - MathF.Exp(-28f * dt));
            stillMoving = true;
        }
        else _caretOffsetDip = _targetCaretOffsetDip;

        if (!stillMoving)
        {
            _animActive = false;
            _framePacer.Stop();
        }

        Redraw();
    }

    private float GetHover(string id) => _btnHover.TryGetValue(id, out float v) ? v : (id == _hoveredId ? 1f : 0f);
    private static Color4 WithAlpha(Color4 c, float mult) => new(c.R, c.G, c.B, c.A * mult);

    private void Redraw()
    {
        if (_disposed) return;
        _hits.Clear();

        bool dark = IsDark;
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);

        Color4 primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.98f) : new Color4(0.08f, 0.09f, 0.12f, 0.96f);
        Color4 secondary = dark ? new Color4(0.70f, 0.74f, 0.81f, 0.78f) : new Color4(0.32f, 0.35f, 0.42f, 0.78f);
        Color4 accentBlue = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        Color4 dividerCol = dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.08f);

        _card.Redraw((dc, w, h) =>
        {
            // 1. Top Search Pill
            DrawSearchBar(dc, dark, primary, secondary, accentBlue, searching);

            // 2. Section Header (Groupes / Catégorie / Toutes / Résultats)
            DrawSectionHeader(dc, dark, primary, secondary, accentBlue, searching);

            // 3. Body: Smooth 144Hz directional slide + fade between Category Folder Cards & Expanded/Search Grid!
            float transT = Math.Clamp(_contentTransitionElapsed / 0.24f, 0f, 1f);
            float transEase = 1f - MathF.Pow(1f - transT, 3f);
            bool animatingBody = transT < 0.998f;
            Matrix3x2 savedTransform = dc.Transform;

            if (animatingBody)
            {
                dc.PushLayer(new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0f, HeaderY, CardW, FooterY),
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = Math.Clamp(0.15f + 0.85f * transEase, 0f, 1f)
                }, null!);
                float slideX = (1f - transEase) * 26f * _transitionDir;
                dc.Transform = Matrix3x2.CreateTranslation(slideX, 0f) * savedTransform;
            }

            try
            {
                if (!searching && !_showAllApps && _expandedGroup is null)
                {
                    DrawCategoryFolderCards(dc, dark, primary, secondary, accentBlue);
                }
                else
                {
                    DrawExpandedAppsGrid(dc, dark, primary, secondary, accentBlue, searching);
                }
            }
            finally
            {
                if (animatingBody)
                {
                    dc.Transform = savedTransform;
                    dc.PopLayer();
                }
            }

            // 4. Bottom Profile & Action Footer Bar
            DrawFooterBar(dc, dark, dividerCol, primary, secondary, accentBlue);

            // 5. Smooth 144Hz Animated Inline Power Popover
            if (_powerMenuAnim > 0.015f)
            {
                float pEase = Math.Clamp(_powerMenuAnim, 0f, 1f);
                Matrix3x2 pSaved = dc.Transform;
                dc.PushLayer(new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0f, 0f, CardW, CardH),
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = pEase
                }, null!);
                dc.Transform = Matrix3x2.CreateTranslation(0f, (1f - pEase) * 10f) * pSaved;
                try
                {
                    DrawInlinePowerPopover(dc, dark, primary);
                }
                finally
                {
                    dc.Transform = pSaved;
                    dc.PopLayer();
                }
            }

            // 6. Inline Category Create / Rename Dialog (Fluent style)
            if (_categoryEditorOpen)
                DrawCategoryEditorOverlay(dc, dark, primary, secondary, accentBlue);
        });
    }

    private void DrawSearchBar(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent, bool searching)
    {
        var rect = new RectangleF(SearchX, SearchY, SearchW, SearchH);
        var rr = new RoundedRectangle(rect, SearchRadius, SearchRadius);
        bool hasText = _searchQuery.Length > 0;
        _ = searching;

        Color4 fill = dark ? new Color4(0f, 0f, 0f, 0.24f) : new Color4(0f, 0f, 0f, 0.065f);
        Color4 rim = dark
            ? new Color4(1f, 1f, 1f, _isOverSearchBar || hasText ? 0.22f : 0.13f)
            : new Color4(0f, 0f, 0f, _isOverSearchBar || hasText ? 0.16f : 0.09f);
        using (var fb = dc.CreateSolidColorBrush(fill)) dc.FillRoundedRectangle(rr, fb);
        using (var rb = dc.CreateSolidColorBrush(rim)) dc.DrawRoundedRectangle(rr, rb, 0.95f);

        float iconCx = SearchX + 20f;
        float iconCy = SearchY + SearchH * 0.5f;
        using (var mag = dc.CreateSolidColorBrush(accent))
        {
            dc.DrawEllipse(new Ellipse(new Vector2(iconCx - 1.2f, iconCy - 1.2f), 5.0f, 5.0f), mag, 1.65f);
            dc.DrawLine(new Vector2(iconCx + 2.5f, iconCy + 2.5f), new Vector2(iconCx + 5.8f, iconCy + 5.8f), mag, 1.75f);
        }

        float textX = SearchX + 38f;
        float textW = GetSearchTextWidthDip();
        _searchFont.TextAlignment = TextAlignment.Leading;

        dc.PushAxisAlignedClip(new Vortice.RawRectF(textX - 2f, SearchY + 2f, textX + textW + 4f, SearchY + SearchH - 2f), AntialiasMode.PerPrimitive);

        if (!hasText)
        {
            _targetCaretOffsetDip = 0f;
            _caretOffsetDip = 0f;
            using var ph = dc.CreateSolidColorBrush(secondary);
            dc.DrawText("Rechercher des applications, fichiers et paramètres…", _searchFont,
                new Vortice.Mathematics.Rect(textX + 5f, SearchY, textW - 5f, SearchH), ph);
        }
        else
        {
            using var layout = _d2d.DWriteFactory.CreateTextLayout(_searchQuery, _searchFont, 4096f, SearchH);

            // Selection highlight rectangle (Ctrl+A / Shift+Arrows / Double-click)
            if (HasSelection)
            {
                float x1 = MeasureCaretDip(SelStart) - _searchScrollX;
                float x2 = MeasureCaretDip(SelEnd) - _searchScrollX;
                if (x2 > x1)
                {
                    using var selBrush = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, dark ? 0.36f : 0.24f));
                    dc.FillRoundedRectangle(
                        new RoundedRectangle(new RectangleF(textX + x1, SearchY + 9f, x2 - x1, SearchH - 18f), 4f, 4f),
                        selBrush);
                }
            }

            using var tb = dc.CreateSolidColorBrush(primary);
            dc.DrawTextLayout(new Vector2(textX - _searchScrollX, SearchY), layout, tb);
        }

        float caretX = textX + _caretOffsetDip;
        using (var caretBrush = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, _caretAlpha)))
        {
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(caretX, SearchY + 10f, 1.9f, SearchH - 20f), 0.95f, 0.95f), caretBrush);
        }

        dc.PopAxisAlignedClip();

        if (hasText)
        {
            var clearRect = new RectangleF(SearchX + SearchW - 32f, SearchY + (SearchH - 22f) * 0.5f, 22f, 22f);
            _hits.Add(("clear_search", clearRect, () => SetSearchQuery(string.Empty, 0, snapCaret: true), null, null));

            float chov = GetHover("clear_search");
            float ccx = clearRect.X + 11f, ccy = clearRect.Y + 11f;
            using (var cb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.12f + 0.12f * chov) : new Color4(0f, 0f, 0f, 0.08f + 0.08f * chov)))
                dc.FillEllipse(new Ellipse(new Vector2(ccx, ccy), 9.5f, 9.5f), cb);
            using var xb = dc.CreateSolidColorBrush(chov > 0.2f ? primary : secondary);
            dc.DrawLine(new Vector2(ccx - 3f, ccy - 3f), new Vector2(ccx + 3f, ccy + 3f), xb, 1.35f);
            dc.DrawLine(new Vector2(ccx + 3f, ccy - 3f), new Vector2(ccx - 3f, ccy + 3f), xb, 1.35f);
        }
    }

    private void DrawSectionHeader(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent, bool searching)
    {
        if (searching)
        {
            using var pb = dc.CreateSolidColorBrush(primary);
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText($"Résultats ({_displayedItems.Count})", _sectionFont, new Vortice.Mathematics.Rect(34f, HeaderY, 260f, 22f), pb);
            return;
        }

        if (_expandedGroup is not null)
        {
            var backRect = new RectangleF(30f, HeaderY - 2f, 340f, 26f);
            _hits.Add(("group_back", backRect, () =>
            {
                _expandedGroup = null;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                RebuildDisplayedApps();
                TriggerContentTransition(dir: -1);
                Redraw();
            }, null, null));

            float bhov = GetHover("group_back");
            if (bhov > 0.01f)
            {
                using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f * bhov) : new Color4(0f, 0f, 0f, 0.06f * bhov));
                dc.FillRoundedRectangle(new RoundedRectangle(backRect, 8f, 8f), hb);
            }
            using var pb = dc.CreateSolidColorBrush(primary);
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText($"‹  {_expandedGroup.Name}", _sectionFont, new Vortice.Mathematics.Rect(backRect.X + 6f, backRect.Y, backRect.Width - 6f, backRect.Height), pb);

            // Rename pill next to app count inside an opened category
            var expGroup = _expandedGroup;
            var renRect = new RectangleF(CardW - 34f - 96f, HeaderY - 2f, 96f, 28f);
            if (!_categoryEditorOpen && !_powerMenuOpen)
                _hits.Add(("cat_rename_hdr", renRect, () => BeginRenameCategory(expGroup.Id, expGroup.Name), null, null));
            float rhov = GetHover("cat_rename_hdr");
            using (var rbg = dc.CreateSolidColorBrush(dark ? new Color4(0f, 0f, 0f, 0.22f + 0.14f * rhov) : new Color4(0f, 0f, 0f, 0.055f + 0.06f * rhov)))
                dc.FillRoundedRectangle(new RoundedRectangle(renRect, 7f, 7f), rbg);
            using (var rtb = dc.CreateSolidColorBrush(rhov > 0.2f ? primary : secondary))
            {
                _badgeFont.TextAlignment = TextAlignment.Center;
                dc.DrawText("Renommer", _badgeFont, new Vortice.Mathematics.Rect(renRect.X, renRect.Y, renRect.Width, renRect.Height), rtb);
            }

            using var sb = dc.CreateSolidColorBrush(secondary);
            _badgeFont.TextAlignment = TextAlignment.Trailing;
            string countText = _expandedGroup.Apps.Count <= 1 ? $"{_expandedGroup.Apps.Count} app" : $"{_expandedGroup.Apps.Count} apps";
            dc.DrawText(countText, _badgeFont, new Vortice.Mathematics.Rect(renRect.X - 98f, HeaderY, 88f, 22f), sb);
            return;
        }

        using (var pb = dc.CreateSolidColorBrush(primary))
        {
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(_showAllApps ? "Toutes les applications" : "Groupes d’applications",
                _sectionFont, new Vortice.Mathematics.Rect(34f, HeaderY, 300f, 22f), pb);
        }

        // Right pill toggle: "Toutes ›" / "‹ Groupes"
        string pillText = _showAllApps ? "‹  Groupes" : "Toutes  ›";
        float pillW = _showAllApps ? 114f : 100f;
        var pillRect = new RectangleF(CardW - 34f - pillW, HeaderY - 2f, pillW, 28f);
        if (!_categoryEditorOpen)
        {
            _hits.Add(("toggle_all_apps", pillRect, () =>
            {
                _powerMenuOpen = false;
                _expandedGroup = null;
                _showAllApps = !_showAllApps;
                _scrollOffset = 0f;
                _targetScrollOffset = 0f;
                RebuildDisplayedApps();
                TriggerContentTransition(dir: _showAllApps ? 1 : -1);
                Redraw();
            }, null, null));
        }

        float thov = GetHover("toggle_all_apps");
        using (var pb = dc.CreateSolidColorBrush(dark ? new Color4(0f, 0f, 0f, 0.22f + 0.14f * thov) : new Color4(0f, 0f, 0f, 0.055f + 0.06f * thov)))
            dc.FillRoundedRectangle(new RoundedRectangle(pillRect, 7f, 7f), pb);
        using (var tb = dc.CreateSolidColorBrush(thov > 0.2f ? primary : secondary))
        {
            _badgeFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(pillText, _badgeFont, new Vortice.Mathematics.Rect(pillRect.X, pillRect.Y, pillRect.Width, pillRect.Height), tb);
        }

        // "+ Catégorie" pill right next to "Toutes ›" when viewing Category Folders
        if (!_showAllApps)
        {
            const float addW = 118f;
            var addRect = new RectangleF(pillRect.X - 10f - addW, HeaderY - 2f, addW, 28f);
            if (!_categoryEditorOpen)
                _hits.Add(("add_category", addRect, BeginCreateCategory, null, null));

            float ahov = GetHover("add_category");
            using var abg = dc.CreateSolidColorBrush(dark ? new Color4(0f, 0f, 0f, 0.22f + 0.14f * ahov) : new Color4(0f, 0f, 0f, 0.055f + 0.06f * ahov));
            dc.FillRoundedRectangle(new RoundedRectangle(addRect, 7f, 7f), abg);
            using var atb = dc.CreateSolidColorBrush(ahov > 0.2f ? primary : secondary);
            _badgeFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("+  Catégorie", _badgeFont, new Vortice.Mathematics.Rect(addRect.X, addRect.Y, addRect.Width, addRect.Height), atb);
        }
    }

    /// <summary>
    /// Spacious panoramic Orchard-style Square Category Folder Cards (4 columns, scrollable when > 8 folders).
    /// Left-click opens all apps inside; Right-click opens Windows 11 Fluent category menu (Rename / Move / Delete / New).
    /// </summary>
    private void DrawCategoryFolderCards(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent)
    {
        const int cols = 4;
        const float padX = 34f;
        const float gapX = 36f;
        const float gapY = 14f;
        float cardW = (CardW - padX * 2f - gapX * (cols - 1)) / cols; // 211 DIP wide panoramic folders!
        float folderBoxH = 180f;
        const float labelH = 26f;
        float totalRowH = folderBoxH + labelH; // 206

        dc.PushAxisAlignedClip(new Vortice.RawRectF(0f, GroupsTop - 2f, CardW, FullAppsBottom + 2f), AntialiasMode.PerPrimitive);

        for (int g = 0; g < _categoryGroups.Count; g++)
        {
            var group = _categoryGroups[g];
            int row = g / cols;
            int col = g % cols;
            float gx = padX + col * (cardW + gapX);
            float gy = GroupsTop + row * (totalRowH + gapY) - _scrollOffset;

            if (gy + totalRowH < GroupsTop - 8f || gy > FullAppsBottom + 8f)
                continue;

            var folderRect = new RectangleF(gx, gy, cardW, folderBoxH);
            var titleRect = new RectangleF(gx, gy + folderBoxH + 3f, cardW, labelH);
            var fullCardHitRect = new RectangleF(gx, gy, cardW, folderBoxH + labelH + 3f);
            string groupId = $"grp_{group.Id}";
            float ghov = GetHover(groupId);

            // Clicking anywhere on the folder card (or its label) opens all apps inside that category
            if (!_powerMenuOpen && !_categoryEditorOpen)
            {
                _hits.Add((groupId, fullCardHitRect, () =>
                {
                    _expandedGroup = group;
                    _scrollOffset = 0f;
                    _targetScrollOffset = 0f;
                    RebuildDisplayedApps();
                    TriggerContentTransition(dir: 1);
                    Redraw();
                }, null, null));
            }

            // Orchard smoked-glass recessed folder container (contrasts crisply over translucent Liquid Glass!)
            Color4 boxFill = dark
                ? new Color4(0f, 0f, 0f, 0.24f + 0.12f * ghov)
                : new Color4(0f, 0f, 0f, 0.055f + 0.040f * ghov);
            Color4 boxRim = dark
                ? new Color4(1f, 1f, 1f, 0.10f + 0.12f * ghov)
                : new Color4(0f, 0f, 0f, 0.08f + 0.08f * ghov);
            var folderRr = new RoundedRectangle(folderRect, 22f, 22f);
            using (var fb = dc.CreateSolidColorBrush(boxFill)) dc.FillRoundedRectangle(folderRr, fb);
            using (var rb = dc.CreateSolidColorBrush(boxRim)) dc.DrawRoundedRectangle(folderRr, rb, 0.9f + 0.35f * ghov);

            if (group.Apps.Count == 0)
            {
                // Empty custom folder visual: subtle centered '+' emblem
                float ecx = gx + cardW * 0.5f;
                float ecy = gy + folderBoxH * 0.5f;
                using var plusB = dc.CreateSolidColorBrush(WithAlpha(secondary, 0.55f + 0.30f * ghov));
                dc.DrawLine(new Vector2(ecx - 12f, ecy), new Vector2(ecx + 12f, ecy), plusB, 2.0f);
                dc.DrawLine(new Vector2(ecx, ecy - 12f), new Vector2(ecx, ecy + 12f), plusB, 2.0f);
            }
            else
            {
                // Spacious symmetric 2x2 icon grid centered inside the folder
                const float innerGap = 14f;
                float iconSize = 64f;
                float gridW = iconSize * 2f + innerGap;
                float gridH = iconSize * 2f + innerGap;
                float gridStartX = gx + (cardW - gridW) * 0.5f;
                float gridStartY = gy + (folderBoxH - gridH) * 0.5f;
                float hoverIconScale = 1f + 0.045f * ghov;

                int directCount = group.Apps.Count > 4 ? 3 : group.Apps.Count;
                for (int s = 0; s < directCount; s++)
                {
                    int sr = s / 2;
                    int sc = s % 2;
                    float icx = gridStartX + sc * (iconSize + innerGap) + iconSize * 0.5f;
                    float icy = gridStartY + sr * (iconSize + innerGap) + iconSize * 0.5f;
                    float drawSz = iconSize * hoverIconScale;
                    DrawAppIcon(dc, group.Apps[s], new RectangleF(icx - drawSz * 0.5f, icy - drawSz * 0.5f, drawSz, drawSz), accent, 1f);
                }

                // 4th slot: crisp 2x2 mini-cluster when category has > 4 apps
                if (group.Apps.Count > 4)
                {
                    float icx = gridStartX + (iconSize + innerGap) + iconSize * 0.5f;
                    float icy = gridStartY + (iconSize + innerGap) + iconSize * 0.5f;
                    float boxSz = iconSize * hoverIconScale;
                    var miniBgRect = new RectangleF(icx - boxSz * 0.5f, icy - boxSz * 0.5f, boxSz, boxSz);
                    using (var mbg = dc.CreateSolidColorBrush(dark
                        ? new Color4(1f, 1f, 1f, 0.09f + 0.08f * ghov)
                        : new Color4(0f, 0f, 0f, 0.07f + 0.06f * ghov)))
                        dc.FillRoundedRectangle(new RoundedRectangle(miniBgRect, 13f, 13f), mbg);

                    float miniIco = (boxSz - 12f) * 0.5f;
                    for (int m = 0; m < 4 && (3 + m) < group.Apps.Count; m++)
                    {
                        int mr = m / 2;
                        int mc = m % 2;
                        float mx = miniBgRect.X + 4f + mc * (miniIco + 4f);
                        float my = miniBgRect.Y + 4f + mr * (miniIco + 4f);
                        DrawAppIcon(dc, group.Apps[3 + m], new RectangleF(mx, my, miniIco, miniIco), accent, 0.96f);
                    }
                }
            }

            using var lb = dc.CreateSolidColorBrush(ghov > 0.15f ? primary : new Color4(primary.R, primary.G, primary.B, 0.90f));
            _groupLabelFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(Truncate(group.Name, 22), _groupLabelFont, new Vortice.Mathematics.Rect(titleRect.X, titleRect.Y, titleRect.Width, titleRect.Height), lb);
        }

        dc.PopAxisAlignedClip();

        if (_maxScroll > 1f)
        {
            float viewH = FullAppsBottom - GroupsTop;
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(28f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = GroupsTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.28f * _scrollBarAlpha)
                : new Color4(0f, 0f, 0f, 0.24f * _scrollBarAlpha));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(CardW - 7f, thumbY, 3.2f, thumbH), 1.6f, 1.6f), sb);
        }
    }

    private void DrawCategoryEditorOverlay(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent)
    {
        // Soft backdrop scrim inside Start Menu
        using (var scrim = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.54f : 0.24f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0f, 0f, CardW, CardH), OuterRadius, OuterRadius), scrim);

        const float dlgW = 410f;
        const float dlgH = 166f;
        float dx = (CardW - dlgW) * 0.5f;
        float dy = (CardH - dlgH) * 0.5f - 24f;
        var dlgRect = new RectangleF(dx, dy, dlgW, dlgH);
        var dlgRr = new RoundedRectangle(dlgRect, 10f, 10f);

        using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.55f : 0.22f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(dx, dy + 4f, dlgW, dlgH), 10f, 10f), sh);
        using (var bg = dc.CreateSolidColorBrush(dark ? new Color4(0.13f, 0.13f, 0.14f, 0.98f) : new Color4(0.98f, 0.98f, 0.98f, 0.99f)))
            dc.FillRoundedRectangle(dlgRr, bg);
        using (var rim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.10f)))
            dc.DrawRoundedRectangle(dlgRr, rim, 1f);

        using var pb = dc.CreateSolidColorBrush(primary);
        using var sb = dc.CreateSolidColorBrush(secondary);

        string title = _editingProfileName
            ? "Modifier le nom du profil"
            : (_editingCategoryId is null ? "Nouvelle catégorie" : "Renommer la catégorie");
        _sectionFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(title, _sectionFont, new Vortice.Mathematics.Rect(dx + 20f, dy + 16f, dlgW - 40f, 24f), pb);

        // Input box (Windows 11 Fluent bottom accent line)
        var boxRect = new RectangleF(dx + 20f, dy + 54f, dlgW - 40f, 38f);
        var boxRr = new RoundedRectangle(boxRect, 6f, 6f);
        using (var ibg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.07f) : new Color4(0f, 0f, 0f, 0.05f)))
            dc.FillRoundedRectangle(boxRr, ibg);
        using (var irim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.14f)))
            dc.DrawRoundedRectangle(boxRr, irim, 0.9f);
        using (var accLine = dc.CreateSolidColorBrush(accent))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(boxRect.X + 2f, boxRect.Bottom - 2f, boxRect.Width - 4f, 2f), 1f, 1f), accLine);

        float textX = boxRect.X + 12f;
        float textW = boxRect.Width - 24f;
        _searchFont.TextAlignment = TextAlignment.Leading;
        float caretX = textX;
        if (string.IsNullOrEmpty(_categoryEditorText))
        {
            string placeholder = _editingProfileName ? "Ton pseudo / prénom…" : "Ex : École, Travail, Musique…";
            dc.DrawText(placeholder, _searchFont, new Vortice.Mathematics.Rect(textX + 2f, boxRect.Y, textW, boxRect.Height), sb);
        }
        else
        {
            using var layout = _d2d.DWriteFactory.CreateTextLayout(_categoryEditorText, _searchFont, textW, boxRect.Height);
            dc.DrawTextLayout(new Vector2(textX, boxRect.Y), layout, pb);
            caretX = MathF.Min(boxRect.Right - 10f, textX + layout.Metrics.WidthIncludingTrailingWhitespace + 1.5f);
        }

        using (var cb = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, _caretAlpha)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(caretX, boxRect.Y + 8f, 1.8f, boxRect.Height - 16f), 0.9f, 0.9f), cb);

        // Action buttons (Cancel + Save/Create)
        const float btnW = 104f;
        const float btnH = 32f;
        float btnY = dy + dlgH - btnH - 18f;
        var okRect = new RectangleF(dx + dlgW - 20f - btnW, btnY, btnW, btnH);
        var cancelRect = new RectangleF(okRect.X - 10f - btnW, btnY, btnW, btnH);

        _hits.Add(("cat_dlg_cancel", cancelRect, () =>
        {
            _categoryEditorOpen = false;
            Redraw();
        }, null, null));
        _hits.Add(("cat_dlg_ok", okRect, CommitCategoryEditor, null, null));

        bool cHov = _hoveredId == "cat_dlg_cancel";
        bool oHov = _hoveredId == "cat_dlg_ok";
        using (var cbg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, cHov ? 0.14f : 0.08f) : new Color4(0f, 0f, 0f, cHov ? 0.10f : 0.06f)))
            dc.FillRoundedRectangle(new RoundedRectangle(cancelRect, 6f, 6f), cbg);
        _badgeFont.TextAlignment = TextAlignment.Center;
        dc.DrawText("Annuler", _badgeFont, new Vortice.Mathematics.Rect(cancelRect.X, cancelRect.Y, cancelRect.Width, cancelRect.Height), pb);

        float accLuma = 0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B;
        Color4 onAccent = accLuma > 0.70f ? new Color4(0.08f, 0.09f, 0.12f, 0.96f) : new Color4(1f, 1f, 1f, 0.98f);
        using (var obg = dc.CreateSolidColorBrush(new Color4(accent.R, accent.G, accent.B, oHov ? 1.0f : 0.88f)))
            dc.FillRoundedRectangle(new RoundedRectangle(okRect, 6f, 6f), obg);
        using (var ofg = dc.CreateSolidColorBrush(onAccent))
            dc.DrawText(_editingProfileName || _editingCategoryId is not null ? "Enregistrer" : "Ajouter", _badgeFont,
                new Vortice.Mathematics.Rect(okRect.X, okRect.Y, okRect.Width, okRect.Height), ofg);
    }

    private void DrawExpandedAppsGrid(ID2D1DeviceContext dc, bool dark, Color4 primary, Color4 secondary, Color4 accent, bool searching)
    {
        dc.PushAxisAlignedClip(new Vortice.RawRectF(0f, GroupsTop, CardW, FullAppsBottom), AntialiasMode.PerPrimitive);

        if (_displayedItems.Count == 0)
        {
            using var sb = dc.CreateSolidColorBrush(secondary);
            _optionTitleFont.TextAlignment = TextAlignment.Center;
            string emptyMsg = searching
                ? $"Aucun résultat pour « {_searchQuery} »"
                : (_expandedGroup is not null
                    ? $"Catégorie vide · Clic droit sur une application → Déplacer vers « {_expandedGroup.Name} »"
                    : "Aucune application");
            dc.DrawText(emptyMsg, _optionTitleFont, new Vortice.Mathematics.Rect(28f, GroupsTop + 48f, CardW - 56f, 28f), sb);
        }
        else
        {
            for (int i = 0; i < _displayedItems.Count; i++)
            {
                int row = i / AllAppsCols;
                int col = i % AllAppsCols;
                float cx = GridPadX + col * AllAppsCellW;
                float cy = GroupsTop + row * AllAppsCellH - _scrollOffset;

                if (cy + AllAppsCellH < GroupsTop - 4f || cy > FullAppsBottom + 4f)
                    continue;

                var entry = _displayedItems[i];
                var cellRect = new RectangleF(cx + 2f, cy + 2f, AllAppsCellW - 4f, AllAppsCellH - 4f);
                string hitId = $"exp_item_{i}";
                if (!_powerMenuOpen)
                    _hits.Add((hitId, cellRect, () => LaunchEntry(entry), entry.App, entry.Setting));

                float hov = GetHover(hitId);
                if (hov > 0.01f)
                {
                    using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f * hov) : new Color4(0f, 0f, 0f, 0.06f * hov));
                    dc.FillRoundedRectangle(new RoundedRectangle(cellRect, 11f, 11f), hb);
                }

                float iconSize = 48f * (1f + 0.06f * hov);
                float icx = cellRect.X + cellRect.Width * 0.5f;
                float icy = cellRect.Y + 36f - 1f * hov;
                var iconRect = new RectangleF(icx - iconSize * 0.5f, icy - iconSize * 0.5f, iconSize, iconSize);

                if (entry.App is not null)
                    DrawAppIcon(dc, entry.App, iconRect, accent, 1f);
                else if (entry.Setting is not null)
                    DrawSettingTile(dc, iconRect, entry.Setting, accent);

                using var lb = dc.CreateSolidColorBrush(hov > 0.25f ? primary : new Color4(primary.R, primary.G, primary.B, 0.90f));
                _itemNameFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(Truncate(entry.DisplayName, 16), _itemNameFont,
                    new Vortice.Mathematics.Rect(cellRect.X + 2f, cellRect.Y + 67f, cellRect.Width - 4f, 22f), lb);
            }
        }

        dc.PopAxisAlignedClip();

        if (_maxScroll > 1f)
        {
            float viewH = FullAppsBottom - GroupsTop;
            float trackH = viewH - 12f;
            float thumbH = MathF.Max(28f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = GroupsTop + 6f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.28f * _scrollBarAlpha)
                : new Color4(0f, 0f, 0f, 0.24f * _scrollBarAlpha));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(CardW - 7f, thumbY, 3.2f, thumbH), 1.6f, 1.6f), sb);
        }
    }

    private void DrawAppIcon(ID2D1DeviceContext dc, StartMenuAppItem app, RectangleF rect, Color4 accent, float alpha)
    {
        if (app.LaunchPath.Equals("ms-settings:", StringComparison.OrdinalIgnoreCase))
        {
            DrawVectorSettingTile(dc, rect, SettingIconKind.Gear, accent);
            return;
        }

        nint hIcon = _iconService.GetIconForPath(app.LaunchPath);
        if (hIcon != 0)
        {
            string cacheKey = $"start_sqtile|{hIcon}|{app.Name}";
            ID2D1Bitmap1? baked = _d2d.GetOrBakeTileBitmap(cacheKey, 128, (bdc, sz) =>
            {
                IconTileAnalysis analysis = _d2d.AnalyzeHIcon(hIcon);
                var (fullBleed, topBg, botBg, isBrand) = ResolveStartTileStyle(app, analysis);

                float tileR = sz * 0.23f;
                var tileRect = new RectangleF(0f, 0f, sz, sz);
                var rr = new RoundedRectangle(tileRect, tileR, tileR);

                GradientStop[] stops =
                [
                    new GradientStop(0f, topBg),
                    new GradientStop(1f, botBg)
                ];
                using (var sc = bdc.CreateGradientStopCollection(stops))
                using (var bg = bdc.CreateLinearGradientBrush(new LinearGradientBrushProperties(new Vector2(0f, 0f), new Vector2(0f, sz)), sc))
                    bdc.FillRoundedRectangle(rr, bg);

                using ID2D1Bitmap? raw = _d2d.CreateBitmapFromHIcon(bdc, hIcon);
                if (raw is not null)
                {
                    var bmpSz = raw.Size;
                    float bw = MathF.Max(1f, bmpSz.Width);
                    float bh = MathF.Max(1f, bmpSz.Height);
                    var srcRect = new Vortice.RawRectF(
                        analysis.CropLeft * bw,
                        analysis.CropTop * bh,
                        MathF.Max(analysis.CropLeft * bw + 1f, analysis.CropRight * bw),
                        MathF.Max(analysis.CropTop * bh + 1f, analysis.CropBottom * bh));
                    float srcW = MathF.Max(1f, srcRect.Right - srcRect.Left);
                    float srcH = MathF.Max(1f, srcRect.Bottom - srcRect.Top);

                    if (fullBleed)
                    {
                        using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(rr);
                        bdc.PushLayer(new LayerParameters1
                        {
                            ContentBounds = new Vortice.RawRectF(0f, 0f, sz, sz),
                            GeometricMask = clipGeo,
                            MaskAntialiasMode = AntialiasMode.PerPrimitive,
                            MaskTransform = Matrix3x2.Identity,
                            Opacity = 1f
                        }, null!);
                        float over = sz * 0.04f;
                        bdc.DrawBitmap(raw, new Vortice.RawRectF(-over, -over, sz + over, sz + over), 1f, InterpolationMode.HighQualityCubic, srcRect, null);
                        bdc.PopLayer();
                    }
                    else
                    {
                        float maxGlyph = sz * (isBrand ? 0.78f : 0.72f);
                        float fit = MathF.Min(maxGlyph / srcW, maxGlyph / srcH);
                        float dw = srcW * fit;
                        float dh = srcH * fit;
                        float dx = (sz - dw) * 0.5f;
                        float dy = (sz - dh) * 0.5f;
                        bdc.DrawBitmap(raw, new Vortice.RawRectF(dx, dy, dx + dw, dy + dh), 1f, InterpolationMode.HighQualityCubic, srcRect, null);
                    }
                }

                // Subtle macOS rounded-square top specular rim
                GradientStop[] rimStops =
                [
                    new GradientStop(0.00f, new Color4(1f, 1f, 1f, 0.36f)),
                    new GradientStop(0.45f, new Color4(1f, 1f, 1f, 0.08f)),
                    new GradientStop(1.00f, new Color4(0f, 0f, 0f, 0.16f))
                ];
                using var rCol = bdc.CreateGradientStopCollection(rimStops);
                using var rBrush = bdc.CreateLinearGradientBrush(new LinearGradientBrushProperties(new Vector2(0f, 0f), new Vector2(0f, sz)), rCol);
                bdc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(1f, 1f, sz - 2f, sz - 2f), tileR - 1f, tileR - 1f), rBrush, 2.0f);
            });

            if (baked is not null)
            {
                dc.DrawBitmap(baked, new Vortice.RawRectF(rect.X, rect.Y, rect.Right, rect.Bottom), alpha, InterpolationMode.HighQualityCubic, null, null);
                return;
            }
        }

        using var bgFallback = dc.CreateSolidColorBrush(WithAlpha(accent, 0.85f * alpha));
        dc.FillRoundedRectangle(new RoundedRectangle(rect, rect.Width * 0.23f, rect.Width * 0.23f), bgFallback);
        string ch = string.IsNullOrWhiteSpace(app.Name) ? "A" : app.Name.Trim()[0].ToString().ToUpperInvariant();
        using var wb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f * alpha));
        _sectionFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(ch, _sectionFont, new Vortice.Mathematics.Rect(rect.X, rect.Y, rect.Width, rect.Height), wb);
    }

    private static (bool FullBleed, Color4 TopBg, Color4 BotBg, bool IsBrand) ResolveStartTileStyle(
        StartMenuAppItem app, IconTileAnalysis analysis)
    {
        string n = $"{app.Name} {app.LaunchPath}";

        if (n.Contains("Discord", StringComparison.OrdinalIgnoreCase))
        {
            var blurple = new Color4(0.345f, 0.396f, 0.949f, 1f);
            return (false, blurple, blurple, true);
        }

        if (n.Contains("Steam", StringComparison.OrdinalIgnoreCase))
        {
            return (false, new Color4(0.13f, 0.28f, 0.46f, 1f), new Color4(0.07f, 0.13f, 0.23f, 1f), true);
        }

        if (n.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
        {
            return (false, new Color4(0.11f, 0.12f, 0.14f, 1f), new Color4(0.06f, 0.07f, 0.08f, 1f), true);
        }

        if (analysis.IsAlreadySquareTile)
        {
            Color4 c = analysis.HasBorderColor ? analysis.BorderColor : new Color4(0.96f, 0.97f, 0.99f, 1f);
            return (true, c, new Color4(c.R * 0.88f, c.G * 0.88f, c.B * 0.88f, 1f), true);
        }

        if (analysis.AverageLuminance >= 0.82f)
        {
            return (false, new Color4(0.16f, 0.18f, 0.24f, 1f), new Color4(0.09f, 0.10f, 0.14f, 1f), true);
        }

        return (false, new Color4(0.99f, 0.99f, 1.00f, 1f), new Color4(0.90f, 0.92f, 0.95f, 1f), false);
    }

    private static string? ResolveNativeWindowsToolPath(WindowsSettingSearchItem setting)
    {
        string target = setting.Target?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(target) || target.Contains(':'))
            return null;

        // Special case: Environment Variables launches rundll32 with sysdm.cpl
        if (target.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) &&
            setting.Arguments is not null && setting.Arguments.Contains("sysdm.cpl", StringComparison.OrdinalIgnoreCase))
        {
            target = "sysdm.cpl";
        }

        string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        string sysPath = Path.Combine(sysDir, target);
        if (File.Exists(sysPath)) return sysPath;

        string winPath = Path.Combine(winDir, target);
        if (File.Exists(winPath)) return winPath;

        // PowerShell lives inside System32\WindowsPowerShell\v1.0
        if (target.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
        {
            string psPath = Path.Combine(sysDir, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(psPath)) return psPath;
        }

        return null;
    }

    private void DrawSettingTile(ID2D1DeviceContext dc, RectangleF r, WindowsSettingSearchItem setting, Color4 accent)
    {
        // 1. For real Windows system tools (Control Panel, Task Manager, Registry, CPL/MSC tools),
        // extract and render their authentic high-res Windows icon inside our macOS squircle!
        string? nativePath = ResolveNativeWindowsToolPath(setting);
        if (nativePath is not null && _iconService.GetIconForPath(nativePath) != 0)
        {
            DrawAppIcon(dc, new StartMenuAppItem(setting.Title, nativePath), r, accent, 1f);
            return;
        }

        // 2. For modern Windows Settings (ms-settings:) & GlassBar settings, draw a crisp dedicated vector icon tile
        DrawVectorSettingTile(dc, r, setting.IconKind, accent);
    }

    private void DrawVectorSettingTile(ID2D1DeviceContext dc, RectangleF r, SettingIconKind kind, Color4 accent)
    {
        Color4 topCol = kind switch
        {
            SettingIconKind.Wifi or SettingIconKind.Network or SettingIconKind.Bluetooth or SettingIconKind.Update or SettingIconKind.User => new Color4(0.08f, 0.56f, 1.00f, 1f),
            SettingIconKind.GlassBar => accent,
            SettingIconKind.Display or SettingIconKind.Clock or SettingIconKind.Camera => new Color4(0.36f, 0.42f, 0.96f, 1f),
            SettingIconKind.Palette or SettingIconKind.Apps => new Color4(0.68f, 0.34f, 0.96f, 1f),
            SettingIconKind.Sound or SettingIconKind.Mic or SettingIconKind.Bell => new Color4(0.96f, 0.30f, 0.38f, 1f),
            SettingIconKind.Battery or SettingIconKind.Shield or SettingIconKind.Game => new Color4(0.18f, 0.78f, 0.44f, 1f),
            SettingIconKind.Globe => new Color4(0.10f, 0.68f, 0.88f, 1f),
            SettingIconKind.Lock => new Color4(0.96f, 0.60f, 0.14f, 1f),
            SettingIconKind.Terminal => new Color4(0.16f, 0.18f, 0.22f, 1f),
            _ => new Color4(0.46f, 0.50f, 0.58f, 1f)
        };
        Color4 botCol = new(topCol.R * 0.74f, topCol.G * 0.74f, topCol.B * 0.80f, 1f);
        float rad = r.Width * 0.23f;
        var rr = new RoundedRectangle(r, rad, rad);

        GradientStop[] stops = [new(0f, topCol), new(1f, botCol)];
        using (var sc = dc.CreateGradientStopCollection(stops))
        using (var bg = dc.CreateLinearGradientBrush(new LinearGradientBrushProperties(new Vector2(r.X, r.Y), new Vector2(r.X, r.Bottom)), sc))
            dc.FillRoundedRectangle(rr, bg);

        using (var rim = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.22f)))
            dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f), rad - 0.5f, rad - 0.5f), rim, 1f);

        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        float s = r.Width / 44f; // normalized scale around 44px tile
        float sw = MathF.Max(1.4f, 1.85f * s);
        using var wb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.97f));

        switch (kind)
        {
            case SettingIconKind.Wifi:
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 5.5f * s), 2.1f * s, 2.1f * s), wb);
                DrawWifiArc(dc, cx, cy + 5.5f * s, 6.2f * s, wb, sw);
                DrawWifiArc(dc, cx, cy + 5.5f * s, 10.6f * s, wb, sw);
                break;

            case SettingIconKind.Bluetooth:
                dc.DrawLine(new Vector2(cx, cy - 8.5f * s), new Vector2(cx, cy + 8.5f * s), wb, sw);
                dc.DrawLine(new Vector2(cx, cy - 8.5f * s), new Vector2(cx + 5.2f * s, cy - 4.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx + 5.2f * s, cy - 4.2f * s), new Vector2(cx - 4.6f * s, cy + 3.6f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 4.6f * s, cy - 3.6f * s), new Vector2(cx + 5.2f * s, cy + 4.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx + 5.2f * s, cy + 4.2f * s), new Vector2(cx, cy + 8.5f * s), wb, sw);
                break;

            case SettingIconKind.Display:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 9.5f * s, cy - 7.5f * s, 19f * s, 12.5f * s), 2.2f * s, 2.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx, cy + 5.0f * s), new Vector2(cx, cy + 8.5f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 4.8f * s, cy + 8.5f * s), new Vector2(cx + 4.8f * s, cy + 8.5f * s), wb, sw);
                break;

            case SettingIconKind.Sound:
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 8.2f * s, cy - 3.2f * s, 4.2f * s, 6.4f * s), 1.2f * s, 1.2f * s), wb);
                using (var cone = _d2d.D2DFactory.CreatePathGeometry())
                {
                    using (var sink = cone.Open())
                    {
                        sink.BeginFigure(new Vector2(cx - 4.4f * s, cy - 3.2f * s), FigureBegin.Filled);
                        sink.AddLine(new Vector2(cx + 0.6f * s, cy - 7.0f * s));
                        sink.AddLine(new Vector2(cx + 0.6f * s, cy + 7.0f * s));
                        sink.AddLine(new Vector2(cx - 4.4f * s, cy + 3.2f * s));
                        sink.EndFigure(FigureEnd.Closed);
                        sink.Close();
                    }
                    dc.FillGeometry(cone, wb);
                }
                dc.DrawLine(new Vector2(cx + 4.2f * s, cy - 3.6f * s), new Vector2(cx + 4.2f * s, cy + 3.6f * s), wb, sw);
                dc.DrawLine(new Vector2(cx + 7.6f * s, cy - 6.0f * s), new Vector2(cx + 7.6f * s, cy + 6.0f * s), wb, sw);
                break;

            case SettingIconKind.Mic:
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 3.4f * s, cy - 8.5f * s, 6.8f * s, 10.6f * s), 3.4f * s, 3.4f * s), wb);
                dc.DrawLine(new Vector2(cx - 6.2f * s, cy + 0.5f * s), new Vector2(cx - 6.2f * s, cy + 3.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx + 6.2f * s, cy + 0.5f * s), new Vector2(cx + 6.2f * s, cy + 3.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 6.2f * s, cy + 3.2f * s), new Vector2(cx + 6.2f * s, cy + 3.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx, cy + 3.2f * s), new Vector2(cx, cy + 8.0f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 3.8f * s, cy + 8.0f * s), new Vector2(cx + 3.8f * s, cy + 8.0f * s), wb, sw);
                break;

            case SettingIconKind.Bell:
                _d2d.DrawBellIcon(dc, cx, cy, 19f * s, wb, strokeWidth: sw, fillBrush: wb);
                break;

            case SettingIconKind.Battery:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 9.5f * s, cy - 5.2f * s, 17.5f * s, 10.4f * s), 2.4f * s, 2.4f * s), wb, sw);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.8f * s, cy - 2.6f * s, 10.8f * s, 5.2f * s), 1.2f * s, 1.2f * s), wb);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 8.8f * s, cy - 2.4f * s, 2.2f * s, 4.8f * s), 1f * s, 1f * s), wb);
                break;

            case SettingIconKind.Storage:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 9.2f * s, cy - 6.5f * s, 18.4f * s, 13.0f * s), 2.8f * s, 2.8f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 8.5f * s, cy + 1.5f * s), new Vector2(cx + 8.5f * s, cy + 1.5f * s), wb, sw * 0.85f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 5.2f * s, cy + 4.0f * s), 1.3f * s, 1.3f * s), wb);
                break;

            case SettingIconKind.Shield:
                using (var sh = _d2d.D2DFactory.CreatePathGeometry())
                {
                    using (var sink = sh.Open())
                    {
                        sink.BeginFigure(new Vector2(cx, cy - 9.2f * s), FigureBegin.Filled);
                        sink.AddLine(new Vector2(cx + 7.8f * s, cy - 5.6f * s));
                        sink.AddLine(new Vector2(cx + 7.0f * s, cy + 1.8f * s));
                        sink.AddBezier(new BezierSegment(new Vector2(cx + 6.2f * s, cy + 6.4f * s), new Vector2(cx + 2.5f * s, cy + 8.5f * s), new Vector2(cx, cy + 9.6f * s)));
                        sink.AddBezier(new BezierSegment(new Vector2(cx - 2.5f * s, cy + 8.5f * s), new Vector2(cx - 6.2f * s, cy + 6.4f * s), new Vector2(cx - 7.0f * s, cy + 1.8f * s)));
                        sink.AddLine(new Vector2(cx - 7.8f * s, cy - 5.6f * s));
                        sink.EndFigure(FigureEnd.Closed);
                        sink.Close();
                    }
                    dc.DrawGeometry(sh, wb, sw);
                }
                dc.DrawLine(new Vector2(cx - 3.0f * s, cy + 0.4f * s), new Vector2(cx - 0.6f * s, cy + 2.8f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 0.6f * s, cy + 2.8f * s), new Vector2(cx + 3.8f * s, cy - 2.6f * s), wb, sw);
                break;

            case SettingIconKind.Palette:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 8.6f * s, 8.6f * s), wb, sw);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 3.4f * s, cy - 2.2f * s), 1.7f * s, 1.7f * s), wb);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 1.0f * s, cy - 4.0f * s), 1.7f * s, 1.7f * s), wb);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 4.0f * s, cy - 0.4f * s), 1.7f * s, 1.7f * s), wb);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.2f * s, cy + 3.2f * s), 1.8f * s, 1.8f * s), wb);
                break;

            case SettingIconKind.Apps:
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.8f * s, cy - 7.8f * s, 6.6f * s, 6.6f * s), 1.8f * s, 1.8f * s), wb);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.2f * s, cy - 7.8f * s, 6.6f * s, 6.6f * s), 1.8f * s, 1.8f * s), wb);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.8f * s, cy + 1.2f * s, 6.6f * s, 6.6f * s), 1.8f * s, 1.8f * s), wb);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.2f * s, cy + 1.2f * s, 6.6f * s, 6.6f * s), 1.8f * s, 1.8f * s), wb);
                break;

            case SettingIconKind.User:
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy - 3.8f * s), 3.6f * s, 3.6f * s), wb);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.2f * s, cy + 1.8f * s, 14.4f * s, 6.8f * s), 4.2f * s, 4.2f * s), wb);
                break;

            case SettingIconKind.Lock:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.2f * s, cy - 8.6f * s, 8.4f * s, 8.4f * s), 4.2f * s, 4.2f * s), wb, sw);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.0f * s, cy - 1.6f * s, 14.0f * s, 10.2f * s), 2.4f * s, 2.4f * s), wb);
                break;

            case SettingIconKind.Clock:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 8.6f * s, 8.6f * s), wb, sw);
                dc.DrawLine(new Vector2(cx, cy), new Vector2(cx, cy - 4.8f * s), wb, sw);
                dc.DrawLine(new Vector2(cx, cy), new Vector2(cx + 4.2f * s, cy + 2.2f * s), wb, sw);
                break;

            case SettingIconKind.Globe or SettingIconKind.Network:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 8.6f * s, 8.6f * s), wb, sw);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.0f * s, 8.6f * s), wb, sw * 0.8f);
                dc.DrawLine(new Vector2(cx - 8.4f * s, cy), new Vector2(cx + 8.4f * s, cy), wb, sw * 0.8f);
                break;

            case SettingIconKind.Camera:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 9.0f * s, cy - 5.2f * s, 18.0f * s, 12.2f * s), 2.8f * s, 2.8f * s), wb, sw);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 3.6f * s, cy - 7.6f * s, 7.2f * s, 2.6f * s), 1.2f * s, 1.2f * s), wb);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.8f * s), 3.4f * s, 3.4f * s), wb, sw);
                break;

            case SettingIconKind.Mouse:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.6f * s, cy - 8.6f * s, 11.2f * s, 17.2f * s), 5.6f * s, 5.6f * s), wb, sw);
                dc.DrawLine(new Vector2(cx, cy - 5.0f * s), new Vector2(cx, cy - 1.4f * s), wb, sw);
                break;

            case SettingIconKind.Keyboard:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 9.6f * s, cy - 5.6f * s, 19.2f * s, 11.2f * s), 2.2f * s, 2.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 5.6f * s, cy - 1.6f * s), new Vector2(cx + 5.6f * s, cy - 1.6f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 4.2f * s, cy + 2.4f * s), new Vector2(cx + 4.2f * s, cy + 2.4f * s), wb, sw);
                break;

            case SettingIconKind.Printer:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 8.6f * s, cy - 2.6f * s, 17.2f * s, 8.2f * s), 2.0f * s, 2.0f * s), wb, sw);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.0f * s, cy - 8.2f * s, 10.0f * s, 5.6f * s), 1.2f * s, 1.2f * s), wb, sw * 0.9f);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 4.6f * s, cy + 3.0f * s, 9.2f * s, 5.2f * s), 1.0f * s, 1.0f * s), wb);
                break;

            case SettingIconKind.Game:
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 9.5f * s, cy - 5.2f * s, 19.0f * s, 10.8f * s), 5.2f * s, 5.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 6.0f * s, cy + 0.2f * s), new Vector2(cx - 2.0f * s, cy + 0.2f * s), wb, sw);
                dc.DrawLine(new Vector2(cx - 4.0f * s, cy - 1.8f * s), new Vector2(cx - 4.0f * s, cy + 2.2f * s), wb, sw);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 4.8f * s, cy - 1.2f * s), 1.4f * s, 1.4f * s), wb);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.6f * s, cy + 1.6f * s), 1.4f * s, 1.4f * s), wb);
                break;

            case SettingIconKind.Update:
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 7.6f * s, 7.6f * s), wb, sw);
                dc.DrawLine(new Vector2(cx + 4.2f * s, cy - 6.8f * s), new Vector2(cx + 8.0f * s, cy - 3.6f * s), wb, sw);
                dc.DrawLine(new Vector2(cx + 8.0f * s, cy - 3.6f * s), new Vector2(cx + 4.4f * s, cy - 1.4f * s), wb, sw);
                break;

            case SettingIconKind.Terminal:
                dc.DrawLine(new Vector2(cx - 7.0f * s, cy - 4.4f * s), new Vector2(cx - 2.0f * s, cy), wb, sw);
                dc.DrawLine(new Vector2(cx - 2.0f * s, cy), new Vector2(cx - 7.0f * s, cy + 4.4f * s), wb, sw);
                dc.DrawLine(new Vector2(cx + 0.5f * s, cy + 4.4f * s), new Vector2(cx + 7.2f * s, cy + 4.4f * s), wb, sw);
                break;

            case SettingIconKind.GlassBar:
                dc.DrawEllipse(new Ellipse(new Vector2(cx - 3.2f * s, cy - 1.8f * s), 5.2f * s, 5.2f * s), wb, sw);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 3.2f * s, cy + 2.0f * s), 5.0f * s, 5.0f * s), wb);
                break;

            case SettingIconKind.Tool:
                DrawFooterGlyph(dc, 0, cx, cy, wb);
                break;

            default: // Gear (Settings)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.2f * s, 4.2f * s), wb, sw);
                for (int i = 0; i < 8; i++)
                {
                    float ang = i * MathF.PI / 4f;
                    dc.DrawLine(
                        new Vector2(cx + MathF.Cos(ang) * 5.8f * s, cy + MathF.Sin(ang) * 5.8f * s),
                        new Vector2(cx + MathF.Cos(ang) * 8.8f * s, cy + MathF.Sin(ang) * 8.8f * s),
                        wb, sw * 1.15f);
                }
                break;
        }
    }

    private void DrawWifiArc(ID2D1DeviceContext dc, float cx, float cy, float radius, ID2D1Brush brush, float strokeWidth)
    {
        float dx = radius * 0.72f;
        float dy = radius * 0.69f;
        using var geo = _d2d.D2DFactory.CreatePathGeometry();
        using (var sink = geo.Open())
        {
            sink.BeginFigure(new Vector2(cx - dx, cy - dy), FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = new Vector2(cx + dx, cy - dy),
                Size = new Vortice.Mathematics.Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = SweepDirection.Clockwise,
                ArcSize = ArcSize.Small
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }
        dc.DrawGeometry(geo, brush, strokeWidth);
    }

    private void DrawFooterBar(ID2D1DeviceContext dc, bool dark, Color4 dividerCol, Color4 primary, Color4 secondary, Color4 accent)
    {
        using (var fb = dc.CreateSolidColorBrush(dark ? new Color4(0f, 0f, 0f, 0.14f) : new Color4(0f, 0f, 0f, 0.035f)))
            dc.FillRectangle(new Vortice.RawRectF(0f, FooterY, CardW, CardH), fb);

        using (var db = dc.CreateSolidColorBrush(dividerCol))
            dc.DrawLine(new Vector2(34f, FooterY + 0.5f), new Vector2(CardW - 34f, FooterY + 0.5f), db, 0.9f);

        float cy = FooterY + FooterH * 0.5f;
        float avCx = 50f;
        const float avR = 16f;

        string userName = Truncate(GetEffectiveProfileName(), 30);
        float nameW = 90f;
        using (var nameLayout = _d2d.DWriteFactory.CreateTextLayout(userName, _footerUserFont, 320f, FooterH))
            nameW = Math.Clamp(nameLayout.Metrics.WidthIncludingTrailingWhitespace, 48f, 320f);

        var profileRect = new RectangleF(26f, FooterY + 9f, 52f + nameW + 14f, FooterH - 18f);
        if (!_categoryEditorOpen && !_powerMenuOpen)
        {
            _hits.Add(("foot_profile", profileRect, () =>
            {
                if (HostWin32.GetCursorPos(out var pt))
                    _onShowProfileMenu(pt.X, pt.Y);
            }, null, null));
        }

        float profHov = GetHover("foot_profile");
        if (profHov > 0.01f)
        {
            using var phb = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, 0.09f * profHov)
                : new Color4(0f, 0f, 0f, 0.06f * profHov));
            dc.FillRoundedRectangle(new RoundedRectangle(profileRect, 7f, 7f), phb);
        }

        // Custom circular profile picture (PP) if configured, otherwise crisp vector avatar
        var profMedia = _d2d.GetOrLoadProfileMedia(_settings.StartMenuProfileImagePath);
        if (profMedia is not null && profMedia.Frames.Count > 0)
        {
            var bmp = profMedia.Frames[0].Bitmap;
            var avBounds = new RectangleF(avCx - avR, cy - avR, avR * 2f, avR * 2f);
            float imgW = MathF.Max(1f, profMedia.Width);
            float imgH = MathF.Max(1f, profMedia.Height);
            float scale = MathF.Max(avBounds.Width / imgW, avBounds.Height / imgH);
            float dw = imgW * scale;
            float dh = imgH * scale;
            float dxImg = avCx - dw * 0.5f;
            float dyImg = cy - dh * 0.5f;

            using var ellipseGeo = _d2d.D2DFactory.CreateEllipseGeometry(new Ellipse(new Vector2(avCx, cy), avR, avR));
            dc.PushLayer(new LayerParameters1
            {
                ContentBounds = new Vortice.RawRectF(avBounds.X, avBounds.Y, avBounds.Right, avBounds.Bottom),
                GeometricMask = ellipseGeo,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1f,
                LayerOptions = LayerOptions1.None
            }, null!);
            try
            {
                dc.DrawBitmap(bmp, new Vortice.RawRectF(dxImg, dyImg, dxImg + dw, dyImg + dh), 1f, InterpolationMode.HighQualityCubic, null, null);
            }
            finally
            {
                dc.PopLayer();
            }

            using var avRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.22f) : new Color4(0f, 0f, 0f, 0.14f));
            dc.DrawEllipse(new Ellipse(new Vector2(avCx, cy), avR, avR), avRim, 0.9f);
        }
        else
        {
            using (var avBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.08f)))
                dc.FillEllipse(new Ellipse(new Vector2(avCx, cy), 14.5f, 14.5f), avBg);
            using (var av = dc.CreateSolidColorBrush(WithAlpha(primary, 0.80f)))
            {
                dc.DrawEllipse(new Ellipse(new Vector2(avCx, cy - 2.6f), 3.4f, 3.4f), av, 1.35f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(avCx - 5.8f, cy + 2.4f, 11.6f, 5.4f), 3.2f, 3.2f), av, 1.35f);
            }
        }

        using (var ub = dc.CreateSolidColorBrush(primary))
        {
            _footerUserFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(userName, _footerUserFont, new Vortice.Mathematics.Rect(74f, FooterY, 340f, FooterH), ub);
        }

        // Right Orchard-style quick action icon bar: Explorer, Downloads, Controls, Settings, Power
        const float btnSize = 40f;
        const float btnGap = 8f;
        float powerX = CardW - 34f - btnSize;
        float settingsX = powerX - btnGap - btnSize;
        float controlsX = settingsX - btnGap - btnSize;
        float downloadsX = controlsX - btnGap - btnSize;
        float folderX = downloadsX - btnGap - btnSize;
        float btnY = FooterY + (FooterH - btnSize) * 0.5f;

        (string Id, float X, int Kind, bool Active, Action OnClick)[] btns =
        [
            ("foot_explorer", folderX, 3, false, () => { Close(); ShellActions.OpenExplorer(); }),
            ("foot_downloads", downloadsX, 4, false, () => { Close(); ShellActions.OpenDownloads(); }),
            ("foot_controls", controlsX, 0, false, () => { Close(); _onOpenControls(); }),
            ("foot_settings", settingsX, 5, false, () => { Close(); _onOpenSettings(); }),
            ("foot_power", powerX, 2, _powerMenuOpen, () =>
            {
                _powerMenuOpen = !_powerMenuOpen;
                EnsureAnimRunning();
                Redraw();
            })
        ];

        foreach (var b in btns)
        {
            var r = new RectangleF(b.X, btnY, btnSize, btnSize);
            _hits.Add((b.Id, r, b.OnClick, null, null));

            float hov = GetHover(b.Id);
            if (b.Active || hov > 0.01f)
            {
                Color4 bg = b.Active
                    ? new Color4(accent.R, accent.G, accent.B, dark ? 0.28f : 0.16f)
                    : (dark ? new Color4(1f, 1f, 1f, 0.12f * hov) : new Color4(0f, 0f, 0f, 0.08f * hov));
                using var bb = dc.CreateSolidColorBrush(bg);
                dc.FillRoundedRectangle(new RoundedRectangle(r, 10f, 10f), bb);
            }

            using var ib = dc.CreateSolidColorBrush(b.Active ? accent : (hov > 0.2f ? primary : WithAlpha(primary, 0.82f)));
            DrawFooterGlyph(dc, b.Kind, r.X + btnSize * 0.5f, r.Y + btnSize * 0.5f, ib);
        }
    }

    private void DrawInlinePowerPopover(ID2D1DeviceContext dc, bool dark, Color4 primary)
    {
        const float popW = 212f;
        const float itemH = 34f;
        const float padX = 4f;
        const float padY = 5f;
        const float sepH = 9f;
        float popH = padY * 2f + itemH * 4f + sepH;
        float popX = CardW - 34f - popW;
        float popY = FooterY - popH - 6f;
        var popRect = new RectangleF(popX, popY, popW, popH);
        var popRr = new RoundedRectangle(popRect, 9f, 9f);

        using (var sh = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.44f : 0.18f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(popX, popY + 3f, popW, popH), 9f, 9f), sh);

        Color4 fill = dark ? new Color4(0.12f, 0.12f, 0.12f, 0.96f) : new Color4(0.97f, 0.97f, 0.97f, 0.97f);
        Color4 rim = dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.09f);
        using (var fb = dc.CreateSolidColorBrush(fill)) dc.FillRoundedRectangle(popRr, fb);
        using (var rb = dc.CreateSolidColorBrush(rim)) dc.DrawRoundedRectangle(popRr, rb, 0.9f);

        Color4 winRed = new(0.96f, 0.34f, 0.32f, 1f);
        (string Id, string Label, int IconKind, bool Danger, Action OnClick)[] actions =
        [
            ("pwr_lock", "Verrouiller", 0, false, () => { Close(); ShellActions.LockSession(); }),
            ("pwr_sleep", "Mettre en veille", 1, false, () => { Close(); ShellActions.SleepComputer(); }),
            ("pwr_restart", "Redémarrer", 2, false, () => { Close(); ShellActions.RestartComputer(); }),
            ("pwr_shutdown", "Éteindre", 3, true, () => { Close(); ShellActions.ShutdownComputer(); })
        ];

        using var sepBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(0f, 0f, 0f, 0.08f));
        float curY = popY + padY;

        for (int i = 0; i < actions.Length; i++)
        {
            if (i == 3)
            {
                dc.DrawLine(new Vector2(popX, curY + sepH * 0.5f), new Vector2(popX + popW, curY + sepH * 0.5f), sepBrush, 0.85f);
                curY += sepH;
            }

            var a = actions[i];
            var r = new RectangleF(popX + padX, curY, popW - padX * 2f, itemH);
            curY += itemH;
            _hits.Add((a.Id, r, a.OnClick, null, null));

            float hov = GetHover(a.Id);
            if (hov > 0.01f)
            {
                Color4 hBg = a.Danger
                    ? new Color4(winRed.R, winRed.G, winRed.B, 0.15f * hov)
                    : (dark ? new Color4(1f, 1f, 1f, 0.08f * hov) : new Color4(0f, 0f, 0f, 0.055f * hov));
                using var hb = dc.CreateSolidColorBrush(hBg);
                dc.FillRoundedRectangle(new RoundedRectangle(r, 5f, 5f), hb);
            }

            using var tb = dc.CreateSolidColorBrush(a.Danger ? winRed : primary);
            float icx = r.X + 18f;
            float icy = r.Y + r.Height * 0.5f;
            switch (a.IconKind)
            {
                case 0: // Lock
                    dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(icx - 2.6f, icy - 5.2f, 5.2f, 5.0f), 2.5f, 2.5f), tb, 1.2f);
                    dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(icx - 4.4f, icy - 0.8f, 8.8f, 6.2f), 1.4f, 1.4f), tb, 1.2f);
                    break;
                case 1: // Crescent moon (Sleep)
                    dc.DrawEllipse(new Ellipse(new Vector2(icx, icy), 4.6f, 4.6f), tb, 1.2f);
                    dc.DrawLine(new Vector2(icx - 1.4f, icy - 1.2f), new Vector2(icx + 2.0f, icy - 1.2f), tb, 1.1f);
                    dc.DrawLine(new Vector2(icx + 2.0f, icy - 1.2f), new Vector2(icx - 1.4f, icy + 1.8f), tb, 1.1f);
                    dc.DrawLine(new Vector2(icx - 1.4f, icy + 1.8f), new Vector2(icx + 2.0f, icy + 1.8f), tb, 1.1f);
                    break;
                case 2: // Restart circular arrow
                    dc.DrawEllipse(new Ellipse(new Vector2(icx, icy), 4.6f, 4.6f), tb, 1.2f);
                    dc.DrawLine(new Vector2(icx + 2.5f, icy - 4.2f), new Vector2(icx + 5.2f, icy - 2.0f), tb, 1.2f);
                    dc.DrawLine(new Vector2(icx + 5.2f, icy - 2.0f), new Vector2(icx + 2.4f, icy - 0.8f), tb, 1.2f);
                    break;
                default: // Power
                    dc.DrawEllipse(new Ellipse(new Vector2(icx, icy + 0.6f), 4.4f, 4.4f), tb, 1.25f);
                    dc.DrawLine(new Vector2(icx, icy - 5.0f), new Vector2(icx, icy + 0.2f), tb, 1.3f);
                    break;
            }

            _optionTitleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(a.Label, _optionTitleFont, new Vortice.Mathematics.Rect(r.X + 36f, r.Y, r.Width - 42f, r.Height), tb);
        }
    }

    private static void DrawQuickGlyph(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case 0: // Control Center dual toggles
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy - 4.4f, 10.4f, 3.8f), 1.9f, 1.9f), b, 1.15f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.8f, cy - 2.5f), 1.4f, 1.4f), b);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.2f, cy + 0.6f, 10.4f, 3.8f), 1.9f, 1.9f), b, 1.15f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.8f, cy + 2.5f), 1.4f, 1.4f), b);
                break;

            case 1: // Wi-Fi
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 3.6f), 1.3f, 1.3f), b);
                dc.DrawLine(new Vector2(cx - 2.6f, cy + 1.0f), new Vector2(cx, cy - 0.3f), b, 1.3f);
                dc.DrawLine(new Vector2(cx, cy - 0.3f), new Vector2(cx + 2.6f, cy + 1.0f), b, 1.3f);
                dc.DrawLine(new Vector2(cx - 4.8f, cy - 1.4f), new Vector2(cx, cy - 3.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx, cy - 3.6f), new Vector2(cx + 4.8f, cy - 1.4f), b, 1.35f);
                break;

            case 2: // Gear
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.5f, 2.5f), b, 1.3f);
                for (int i = 0; i < 6; i++)
                {
                    float ang = i * MathF.PI / 3f;
                    dc.DrawLine(new Vector2(cx + MathF.Cos(ang) * 3.6f, cy + MathF.Sin(ang) * 3.6f),
                                new Vector2(cx + MathF.Cos(ang) * 5.2f, cy + MathF.Sin(ang) * 5.2f), b, 1.35f);
                }
                break;

            case 3: // Sliders
                DrawFooterGlyph(dc, 0, cx, cy, b);
                break;
        }
    }

    private static void DrawFooterGlyph(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case 0: // Sliders (17×15)
                dc.DrawLine(new Vector2(cx - 8.2f, cy - 5.4f), new Vector2(cx + 8.2f, cy - 5.4f), b, 1.65f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 2.6f, cy - 5.4f), 2.4f, 2.4f), b);
                dc.DrawLine(new Vector2(cx - 8.2f, cy), new Vector2(cx + 8.2f, cy), b, 1.65f);
                dc.FillEllipse(new Ellipse(new Vector2(cx + 2.8f, cy), 2.4f, 2.4f), b);
                dc.DrawLine(new Vector2(cx - 8.2f, cy + 5.4f), new Vector2(cx + 8.2f, cy + 5.4f), b, 1.65f);
                dc.FillEllipse(new Ellipse(new Vector2(cx - 1.0f, cy + 5.4f), 2.4f, 2.4f), b);
                break;

            case 1: // 2x2 Grid (16×16)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.6f, cy - 7.6f, 6.4f, 6.4f), 1.6f, 1.6f), b, 1.6f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.2f, cy - 7.6f, 6.4f, 6.4f), 1.6f, 1.6f), b, 1.6f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 7.6f, cy + 1.2f, 6.4f, 6.4f), 1.6f, 1.6f), b, 1.6f);
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx + 1.2f, cy + 1.2f, 6.4f, 6.4f), 1.6f, 1.6f), b, 1.6f);
                break;

            case 2: // Power (16×17)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 1.1f), 7.2f, 7.2f), b, 1.7f);
                dc.DrawLine(new Vector2(cx, cy - 8.0f), new Vector2(cx, cy + 0.6f), b, 1.85f);
                break;

            case 3: // Folder (Explorer, 18×15)
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 9.0f, cy - 4.8f, 18.0f, 12.2f), 2.8f, 2.8f), b, 1.65f);
                dc.DrawLine(new Vector2(cx - 8.0f, cy - 7.2f), new Vector2(cx - 1.2f, cy - 7.2f), b, 1.7f);
                break;

            case 4: // Downloads arrow (16×16)
                dc.DrawLine(new Vector2(cx, cy - 7.8f), new Vector2(cx, cy + 3.4f), b, 1.7f);
                dc.DrawLine(new Vector2(cx - 4.6f, cy - 0.8f), new Vector2(cx, cy + 3.8f), b, 1.7f);
                dc.DrawLine(new Vector2(cx + 4.6f, cy - 0.8f), new Vector2(cx, cy + 3.8f), b, 1.7f);
                dc.DrawLine(new Vector2(cx - 7.6f, cy + 7.4f), new Vector2(cx + 7.6f, cy + 7.4f), b, 1.75f);
                break;

            case 5: // Settings Gear (17×17, crisp 8-tooth gear)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.0f, 4.0f), b, 1.65f);
                for (int i = 0; i < 8; i++)
                {
                    float ang = i * MathF.PI / 4f;
                    dc.DrawLine(
                        new Vector2(cx + MathF.Cos(ang) * 5.6f, cy + MathF.Sin(ang) * 5.6f),
                        new Vector2(cx + MathF.Cos(ang) * 8.2f, cy + MathF.Sin(ang) * 8.2f),
                        b, 1.75f);
                }
                break;
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE && !SuppressAutoClose)
                    Close();
                return 0;

            case HostWin32.WM_APP_VSYNC_TICK:
                _framePacer.AcknowledgeTick();
                StepAnimations();
                return 0;

            case HostWin32.WM_TIMER when (nuint)wParam == CaretTimerId:
                _caretVisible = !_caretVisible;
                EnsureAnimRunning();
                return 0;

            case HostWin32.WM_SETCURSOR:
                if (_isOverSearchBar && _hoveredId != "clear_search")
                {
                    HostWin32.SetCursor(HostWin32.LoadCursorW(0, HostWin32.IDC_IBEAM));
                    return 1;
                }
                HostWin32.SetCursor(HostWin32.LoadCursorW(0, HostWin32.IDC_ARROW));
                return 1;

            case HostWin32.WM_KEYDOWN:
                int vk = (int)wParam;
                bool ctrl = HostWin32.IsKeyDown(HostWin32.VK_CONTROL);
                bool shift = HostWin32.IsKeyDown(HostWin32.VK_SHIFT);

                // Route keyboard input to inline Category Create/Rename modal while open
                if (_categoryEditorOpen)
                {
                    if (vk == HostWin32.VK_ESCAPE)
                    {
                        _categoryEditorOpen = false;
                        Redraw();
                        return 0;
                    }
                    if (vk == HostWin32.VK_RETURN)
                    {
                        CommitCategoryEditor();
                        return 0;
                    }
                    if (vk == HostWin32.VK_BACK && _categoryEditorText.Length > 0)
                    {
                        _categoryEditorText = ctrl ? string.Empty : _categoryEditorText[..^1];
                        ResetCaretBlink(snapPosition: true);
                        Redraw();
                        return 0;
                    }
                    if (ctrl && vk == HostWin32.VK_V)
                    {
                        string? clip = HostWin32.ReadClipboardText()?.Replace("\r", "").Replace("\n", " ").Trim();
                        if (!string.IsNullOrEmpty(clip))
                        {
                            _categoryEditorText = (_categoryEditorText + clip);
                            if (_categoryEditorText.Length > 26) _categoryEditorText = _categoryEditorText[..26];
                            ResetCaretBlink(snapPosition: true);
                            Redraw();
                        }
                        return 0;
                    }
                    return 0;
                }

                if (vk == HostWin32.VK_ESCAPE)
                {
                    if (_powerMenuOpen) { _powerMenuOpen = false; Redraw(); }
                    else if (!string.IsNullOrEmpty(_searchQuery))
                    {
                        SetSearchQuery(string.Empty, 0, snapCaret: true);
                    }
                    else if (_expandedGroup is not null)
                    {
                        _expandedGroup = null;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        RebuildDisplayedApps();
                        TriggerContentTransition(dir: -1);
                        Redraw();
                    }
                    else if (_showAllApps)
                    {
                        _showAllApps = false;
                        _scrollOffset = 0f;
                        _targetScrollOffset = 0f;
                        RebuildDisplayedApps();
                        TriggerContentTransition(dir: -1);
                        Redraw();
                    }
                    else Close();
                    return 0;
                }
                if (ctrl && vk == HostWin32.VK_A)
                {
                    if (_searchQuery.Length > 0)
                    {
                        _selectionAnchor = 0;
                        _caretIndex = _searchQuery.Length;
                        ResetCaretBlink(snapPosition: true);
                        Redraw();
                    }
                    return 0;
                }
                if (ctrl && (vk == HostWin32.VK_C || vk == HostWin32.VK_X))
                {
                    if (HasSelection)
                    {
                        string selected = _searchQuery[SelStart..SelEnd];
                        HostWin32.WriteClipboardText(selected);
                        if (vk == HostWin32.VK_X)
                        {
                            string next = _searchQuery[..SelStart] + _searchQuery[SelEnd..];
                            SetSearchQuery(next, SelStart, snapCaret: true);
                        }
                    }
                    return 0;
                }
                if (ctrl && vk == HostWin32.VK_V)
                {
                    string? clip = HostWin32.ReadClipboardText();
                    if (!string.IsNullOrEmpty(clip))
                        InsertSearchText(clip);
                    return 0;
                }
                if (vk == HostWin32.VK_LEFT)
                {
                    int nextPos = (!shift && HasSelection) ? SelStart : Math.Max(0, _caretIndex - 1);
                    _caretIndex = nextPos;
                    if (!shift) _selectionAnchor = nextPos;
                    ResetCaretBlink(snapPosition: true);
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_RIGHT)
                {
                    int nextPos = (!shift && HasSelection) ? SelEnd : Math.Min(_searchQuery.Length, _caretIndex + 1);
                    _caretIndex = nextPos;
                    if (!shift) _selectionAnchor = nextPos;
                    ResetCaretBlink(snapPosition: true);
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_HOME)
                {
                    _caretIndex = 0;
                    if (!shift) _selectionAnchor = 0;
                    ResetCaretBlink(snapPosition: true);
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_END)
                {
                    _caretIndex = _searchQuery.Length;
                    if (!shift) _selectionAnchor = _searchQuery.Length;
                    ResetCaretBlink(snapPosition: true);
                    Redraw();
                    return 0;
                }
                if (vk == HostWin32.VK_BACK)
                {
                    if (HasSelection)
                    {
                        string next = _searchQuery[..SelStart] + _searchQuery[SelEnd..];
                        SetSearchQuery(next, SelStart, snapCaret: true);
                    }
                    else if (_caretIndex > 0)
                    {
                        int cutStart = _caretIndex - 1;
                        if (ctrl)
                        {
                            while (cutStart > 0 && char.IsWhiteSpace(_searchQuery[cutStart])) cutStart--;
                            while (cutStart > 0 && !char.IsWhiteSpace(_searchQuery[cutStart - 1])) cutStart--;
                        }
                        string next = _searchQuery[..cutStart] + _searchQuery[_caretIndex..];
                        SetSearchQuery(next, cutStart, snapCaret: true);
                    }
                    return 0;
                }
                if (vk == HostWin32.VK_DELETE)
                {
                    if (HasSelection)
                    {
                        string next = _searchQuery[..SelStart] + _searchQuery[SelEnd..];
                        SetSearchQuery(next, SelStart, snapCaret: true);
                    }
                    else if (_caretIndex < _searchQuery.Length)
                    {
                        string next = _searchQuery[.._caretIndex] + _searchQuery[(_caretIndex + 1)..];
                        SetSearchQuery(next, _caretIndex, snapCaret: true);
                    }
                    return 0;
                }
                if (vk == HostWin32.VK_RETURN && _displayedItems.Count > 0)
                {
                    LaunchEntry(_displayedItems[0]);
                    return 0;
                }
                return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);

            case HostWin32.WM_CHAR:
                char ch = (char)wParam;
                if (_categoryEditorOpen)
                {
                    if (!char.IsControl(ch) && _categoryEditorText.Length < 26)
                    {
                        _categoryEditorText += ch;
                        ResetCaretBlink(snapPosition: true);
                        Redraw();
                    }
                    return 0;
                }
                if (!char.IsControl(ch))
                    InsertSearchText(ch.ToString());
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_maxScroll > 0f && !_powerMenuOpen)
                {
                    _targetScrollOffset = Math.Clamp(_targetScrollOffset - (delta > 0 ? 74f : -74f), 0f, _maxScroll);
                    EnsureAnimRunning();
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
                if (_hoveredId is not null || _pressedId is not null)
                {
                    _hoveredId = null;
                    _pressedId = null;
                    EnsureAnimRunning();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                _pressedId = _hoveredId;
                EnsureAnimRunning();
                return 0;

            case HostWin32.WM_LBUTTONUP:
                _pressedId = null;
                EnsureAnimRunning();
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

        bool overSearch = lx >= SearchX && lx <= SearchX + SearchW && ly >= SearchY && ly <= SearchY + SearchH;
        bool searchHoverChanged = overSearch != _isOverSearchBar;
        _isOverSearchBar = overSearch;

        string? next = null;
        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            if (_hits[i].Rect.Contains(lx, ly))
            {
                next = _hits[i].Id;
                break;
            }
        }

        if (next != _hoveredId || searchHoverChanged)
        {
            _hoveredId = next;
            EnsureAnimRunning();
        }
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredId is not null)
        {
            for (int i = _hits.Count - 1; i >= 0; i--)
            {
                if (_hits[i].Id == _hoveredId)
                {
                    _hits[i].OnClick?.Invoke();
                    return;
                }
            }
        }

        // Clicking inside the search bar focuses input & places the caret at the clicked character (double-click selects all)
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;
        if (lx >= SearchX && lx <= SearchX + SearchW && ly >= SearchY && ly <= SearchY + SearchH)
        {
            HostWin32.SetFocus(Hwnd);
            long now = Stopwatch.GetTimestamp();
            double msSinceLast = (now - _lastSearchClickTicks) * 1000.0 / Stopwatch.Frequency;
            _lastSearchClickTicks = now;

            if (msSinceLast < 380.0 && _searchQuery.Length > 0)
            {
                _selectionAnchor = 0;
                _caretIndex = _searchQuery.Length;
            }
            else
            {
                int idx = HitTestSearchCharIndex(lx);
                _caretIndex = idx;
                _selectionAnchor = idx;
            }
            ResetCaretBlink(snapPosition: true);
            Redraw();
            return;
        }

        if (_powerMenuOpen)
        {
            _powerMenuOpen = false;
            Redraw();
        }
    }

    private void HandleRightClick(int clientX, int clientY)
    {
        if (_categoryEditorOpen) return;
        UpdateHover(clientX, clientY);
        if (_hoveredId is null) return;

        // Right-clicking the profile avatar/name opens the same Profile customization menu
        if (_hoveredId == "foot_profile")
        {
            if (HostWin32.GetCursorPos(out var ppt))
                _onShowProfileMenu(ppt.X, ppt.Y);
            return;
        }

        // Right-clicking a category folder opens the Windows 11 category management menu (Rename / Move / Delete / New)
        if (_hoveredId.StartsWith("grp_", StringComparison.Ordinal))
        {
            string catId = _hoveredId[4..];
            var grp = _categoryGroups.FirstOrDefault(g => string.Equals(g.Id, catId, StringComparison.OrdinalIgnoreCase));
            if (grp is not null && HostWin32.GetCursorPos(out var gpt))
                _onShowCategoryContextMenu(grp.Id, grp.Name, gpt.X, gpt.Y);
            return;
        }

        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            if (_hits[i].Id == _hoveredId && (_hits[i].App is not null || _hits[i].Setting is not null))
            {
                if (HostWin32.GetCursorPos(out var pt))
                    _onShowItemContextMenu(_hits[i].App, _hits[i].Setting, pt.X, pt.Y);
                return;
            }
        }
    }

    private void LaunchApp(StartMenuAppItem app)
    {
        Close();
        StartMenuAppsScanner.Launch(app);
    }

    private void LaunchEntry(DisplayedEntry entry)
    {
        Close();
        if (entry.App is not null)
            StartMenuAppsScanner.Launch(entry.App);
        else if (entry.Setting is not null)
            WindowsSettingsCatalog.Launch(entry.Setting, _onOpenSettings);
    }

    public void RefreshAfterContextAction()
    {
        if (_disposed) return;
        BuildCategoryGroups();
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
        _animActive = false;
        _framePacer.Dispose();

        HostWin32.KillTimer(Hwnd, CaretTimerId);
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _searchFont.Dispose();
        _sectionFont.Dispose();
        _groupLabelFont.Dispose();
        _itemNameFont.Dispose();
        _optionTitleFont.Dispose();
        _optionSubFont.Dispose();
        _footerUserFont.Dispose();
        _badgeFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
