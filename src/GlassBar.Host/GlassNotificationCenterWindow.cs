using System.Drawing;
using System.Globalization;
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
/// Authentic macOS Sequoia Notification Center panel sliding in from the right edge of the monitor.
/// Displays recent GlassBar notifications (Calendar reminders, live app unread alerts, system notices),
/// a 1-click Do Not Disturb (Moon) toggle, individual dismiss & Clear All controls,
/// upcoming Calendar preview, test trigger, and a quick fallback link to Windows Notification Center.
/// </summary>
internal sealed class GlassNotificationCenterWindow : IDisposable
{
    private const float PadDip = 38f;
    private const float CardW = 382f;
    private const float MinCardH = 310f;
    private const float MaxCardH = 620f;
    private const float HeaderH = 64f;
    private const float FooterH = 48f;
    private const float ItemCardH = 74f;
    private const float ItemGap = 9f;

    private readonly MonitorDescriptor _monitor;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassBarSettings _settings;
    private GlassTheme _theme;
    private readonly float _dpiScale;

    private readonly Func<IReadOnlyList<GlassNotificationItem>> _getHistory;
    private readonly Func<CalendarSnapshot> _getCalendar;
    private readonly Action<string> _onDismissOne;
    private readonly Action _onClearAll;
    private readonly Action _onToggleDnd;
    private readonly Action _onTestNotification;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _dateFont;
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _itemTitleFont;
    private readonly IDWriteTextFormat _itemSubFont;
    private readonly IDWriteTextFormat _itemBodyFont;
    private readonly IDWriteTextFormat _timeFont;
    private readonly IDWriteTextFormat _pillFont;
    private readonly IDWriteTextFormat _badgeMonthFont;
    private readonly IDWriteTextFormat _badgeDayFont;

    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _hits = [];
    private string? _hoveredId;
    private bool _trackingLeave;
    private float _cardH = 360f;
    private float _scrollY;
    private float _maxScrollY;
    private bool _disposed;

    public nint Hwnd { get; }

    public GlassNotificationCenterWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        GlassBarSettings settings,
        Func<IReadOnlyList<GlassNotificationItem>> getHistory,
        Func<CalendarSnapshot> getCalendar,
        Action<string> onDismissOne,
        Action onClearAll,
        Action onToggleDnd,
        Action onTestNotification,
        Action onClosed)
    {
        _monitor = monitor;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _settings = settings;
        _dpiScale = monitor.ScaleFactor;
        _getHistory = getHistory;
        _getCalendar = getCalendar;
        _onDismissOne = onDismissOne;
        _onClearAll = onClearAll;
        _onToggleDnd = onToggleDnd;
        _onTestNotification = onTestNotification;
        _onClosed = onClosed;

        string font = theme.Typography.FontFamily;
        _titleFont = MakeFmt(d2d, font, FontWeight.SemiBold, 17.5f);
        _dateFont = MakeFmt(d2d, font, FontWeight.Normal, 11.4f);
        _sectionFont = MakeFmt(d2d, font, FontWeight.SemiBold, 11.0f);
        _itemTitleFont = MakeFmt(d2d, font, FontWeight.SemiBold, 13.0f);
        _itemSubFont = MakeFmt(d2d, font, FontWeight.Medium, 11.2f);
        _itemBodyFont = MakeFmt(d2d, font, FontWeight.Normal, 10.9f);
        _timeFont = MakeFmt(d2d, font, FontWeight.Normal, 10.2f);
        _pillFont = MakeFmt(d2d, font, FontWeight.SemiBold, 11.2f);
        _badgeMonthFont = MakeFmt(d2d, font, FontWeight.Bold, 7.6f);
        _badgeDayFont = MakeFmt(d2d, font, FontWeight.Bold, 14.8f);

        _cardH = ComputeDesiredHeight();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarNotificationCenter", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassNotificationCenterWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.24f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, CardW, _cardH, 12f, _dpiScale, animatePosition: false);

        Redraw();
        _card.PlaySlideFromRightEntranceAnimation(46f);
        HostWin32.SetForegroundWindow(Hwnd);
    }

    private float ComputeDesiredHeight()
    {
        int count = _getHistory().Count;
        bool hasNextEv = _getCalendar().NextEvent is not null;

        float contentH;
        if (count == 0)
        {
            contentH = hasNextEv ? 220f : 196f;
        }
        else
        {
            contentH = count * ItemCardH + Math.Max(0, count - 1) * ItemGap + 12f;
            if (hasNextEv)
                contentH += 94f;
        }

        float total = HeaderH + contentH + FooterH + 10f;
        return Math.Clamp(total, MinCardH, MaxCardH);
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx(float cardH)
    {
        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((cardH + PadDip * 2f) * _dpiScale);
        int marginRightPx = (int)MathF.Round(16f * _dpiScale);
        int marginBottomPx = (int)MathF.Round(14f * _dpiScale);
        int padPx = (int)MathF.Round(PadDip * _dpiScale);

        int winX = _monitor.WorkArea.Right - winW + padPx - marginRightPx;
        int winY = _monitor.WorkArea.Bottom - winH + padPx - marginBottomPx;
        if (winY < _monitor.WorkArea.Top - padPx + 10)
            winY = _monitor.WorkArea.Top - padPx + 10;
        return (winX, winY, winW, winH);
    }

    private void SyncWindowHeight()
    {
        float nextH = ComputeDesiredHeight();
        if (MathF.Abs(nextH - _cardH) > 1f)
        {
            _cardH = nextH;
            var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);
            HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH, HostWin32.SWP_SHOWWINDOW);
            _rootVisual.Size = new Vector2(winW, winH);
            _card.SetBounds(PadDip, PadDip, CardW, _cardH, 12f, _dpiScale, animatePosition: false);
        }
    }

    public void RefreshData()
    {
        if (_disposed) return;
        SyncWindowHeight();
        Redraw();
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush glassBrush)
    {
        if (_disposed) return;
        _theme = theme;
        _card.UpdateGlassBrush(glassBrush);
        _card.ApplyTheme(theme);
        Redraw();
    }

    private static IDWriteTextFormat MakeFmt(Direct2DContext d2d, string font, FontWeight w, float size)
    {
        var f = d2d.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        using var ellipsis = d2d.DWriteFactory.CreateEllipsisTrimmingSign(f);
        f.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, ellipsis);
        return f;
    }

    private void Redraw()
    {
        if (_disposed) return;

        _hits.Clear();
        DateTime now = DateTime.Now;
        var history = _getHistory();
        var cal = _getCalendar();
        bool dark = _theme.IsDark;
        bool dnd = _settings.DoNotDisturb;

        var primary = dark ? new Color4(0.97f, 0.98f, 1.00f, 0.97f) : new Color4(0.07f, 0.08f, 0.11f, 0.94f);
        var secondary = dark ? new Color4(0.76f, 0.80f, 0.88f, 0.66f) : new Color4(0.24f, 0.27f, 0.34f, 0.66f);
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var onAccent = (0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B) > 0.62f
            ? new Color4(0.08f, 0.09f, 0.12f, 0.96f)
            : new Color4(1f, 1f, 1f, 0.98f);

        _card.Redraw((dc, w, h) =>
        {
            const float pad = 16f;
            float contentW = w - pad * 2f;

            using var pBrush = dc.CreateSolidColorBrush(primary);
            using var sBrush = dc.CreateSolidColorBrush(secondary);
            using var accentBrush = dc.CreateSolidColorBrush(accent);
            using var divBrush = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.07f));

            // ---- HEADER ----
            var fr = CultureInfo.GetCultureInfo("fr-FR");
            string dateLabel = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(now.ToString("dddd d MMMM", fr));

            _titleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Notifications", _titleFont, new Vortice.Mathematics.Rect(pad, 13f, 170f, 24f), pBrush);

            _dateFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(dnd ? "Ne pas déranger activé" : dateLabel, _dateFont,
                new Vortice.Mathematics.Rect(pad, 36f, 200f, 17f),
                dnd ? accentBrush : sBrush);

            // Top-right controls: Clear All pill (when history > 0) + DND Moon circle
            float rightX = w - pad;

            // DND Moon toggle circle (32×32)
            var dndRect = new RectangleF(rightX - 32f, 17f, 32f, 32f);
            bool dndHov = _hoveredId == "nc_dnd";
            _hits.Add(("nc_dnd", dndRect, () =>
            {
                _onToggleDnd();
                Redraw();
            }));
            DrawDndCircleButton(dc, dndRect, dnd, dndHov, dark, primary, accent, onAccent);
            rightX = dndRect.X - 8f;

            if (history.Count > 0)
            {
                var clearRect = new RectangleF(rightX - 88f, 19f, 88f, 28f);
                bool clrHov = _hoveredId == "nc_clear";
                _hits.Add(("nc_clear", clearRect, () =>
                {
                    _scrollY = 0f;
                    _onClearAll();
                    SyncWindowHeight();
                    Redraw();
                }));

                using var clrBg = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, clrHov ? 0.18f : 0.10f)
                    : new Color4(0f, 0f, 0f, clrHov ? 0.12f : 0.06f));
                dc.FillRoundedRectangle(new RoundedRectangle(clearRect, 14f, 14f), clrBg);

                _pillFont.TextAlignment = TextAlignment.Center;
                dc.DrawText("Tout effacer", _pillFont,
                    new Vortice.Mathematics.Rect(clearRect.X, clearRect.Y, clearRect.Width, clearRect.Height), pBrush);
            }

            dc.DrawLine(new Vector2(pad, HeaderH - 1f), new Vector2(w - pad, HeaderH - 1f), divBrush, 0.8f);

            // ---- SCROLLABLE CONTENT AREA ----
            float bodyTop = HeaderH + 6f;
            float bodyBottom = h - FooterH - 4f;
            float viewportH = MathF.Max(60f, bodyBottom - bodyTop);

            // Calculate virtual height for smooth scrolling
            float virtualH = 0f;
            if (history.Count == 0)
            {
                virtualH = 122f;
            }
            else
            {
                virtualH = history.Count * ItemCardH + Math.Max(0, history.Count - 1) * ItemGap + 4f;
            }
            if (cal.NextEvent is not null)
                virtualH += 94f;

            _maxScrollY = MathF.Max(0f, virtualH - viewportH);
            _scrollY = Math.Clamp(_scrollY, 0f, _maxScrollY);

            dc.PushAxisAlignedClip(new Vortice.RawRectF(0f, bodyTop, w, bodyBottom), AntialiasMode.PerPrimitive);

            float y = bodyTop - _scrollY + 4f;

            if (history.Count == 0)
            {
                // Elegant macOS empty state
                float cx = w * 0.5f;
                float cy = y + 34f;
                using (var cBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.06f) : new Color4(0f, 0f, 0f, 0.05f)))
                    dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 22f, 22f), cBg);

                // Crisp flared notification bell inside empty badge
                _d2d.DrawBellIcon(dc, cx, cy, 18f, sBrush, strokeWidth: 1.55f);

                _itemTitleFont.TextAlignment = TextAlignment.Center;
                dc.DrawText("Aucune notification", _itemTitleFont,
                    new Vortice.Mathematics.Rect(pad, cy + 28f, contentW, 20f), pBrush);

                _itemBodyFont.TextAlignment = TextAlignment.Center;
                dc.DrawText("Les rappels d'agenda et alertes d'apps apparaîtront ici.", _itemBodyFont,
                    new Vortice.Mathematics.Rect(pad, cy + 48f, contentW, 18f), sBrush);

                y += 118f;
            }
            else
            {
                for (int i = 0; i < history.Count; i++)
                {
                    var item = history[i];
                    var cardRect = new RectangleF(pad, y, contentW, ItemCardH);
                    if (cardRect.Bottom >= bodyTop - 10f && cardRect.Top <= bodyBottom + 10f)
                        DrawNotificationCard(dc, cardRect, item, now, dark, primary, secondary, accent, onAccent, bodyTop, bodyBottom);
                    y += ItemCardH + ItemGap;
                }
            }

            // Optional "À venir · Agenda" card underneath
            if (cal.NextEvent is { } nextEv)
            {
                y += 4f;
                _sectionFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText("À VENIR · AGENDA", _sectionFont,
                    new Vortice.Mathematics.Rect(pad + 2f, y, contentW, 16f), sBrush);
                y += 20f;

                var evRect = new RectangleF(pad, y, contentW, 66f);
                if (evRect.Bottom >= bodyTop - 10f && evRect.Top <= bodyBottom + 10f)
                    DrawUpcomingEventCard(dc, evRect, nextEv, dark, primary, secondary, accent, onAccent, bodyTop, bodyBottom);
            }

            dc.PopAxisAlignedClip();

            // ---- FOOTER ----
            float footerY = h - FooterH;
            dc.DrawLine(new Vector2(pad, footerY), new Vector2(w - pad, footerY), divBrush, 0.8f);

            var testRect = new RectangleF(pad, footerY + 10f, 84f, 28f);
            bool testHov = _hoveredId == "nc_test";
            _hits.Add(("nc_test", testRect, () => _onTestNotification()));
            using (var tBg = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, testHov ? 0.14f : 0.08f)
                : new Color4(0f, 0f, 0f, testHov ? 0.10f : 0.055f)))
                dc.FillRoundedRectangle(new RoundedRectangle(testRect, 6f, 6f), tBg);

            _pillFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Tester", _pillFont,
                new Vortice.Mathematics.Rect(testRect.X, testRect.Y, testRect.Width, testRect.Height), pBrush);

            var setRect = new RectangleF(testRect.Right + 8f, footerY + 10f, 108f, 28f);
            bool setHov = _hoveredId == "nc_set";
            _hits.Add(("nc_set", setRect, () =>
            {
                Close();
                ShellActions.OpenSettingsUri("ms-settings:notifications");
            }));
            using (var stBg = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, setHov ? 0.14f : 0.08f)
                : new Color4(0f, 0f, 0f, setHov ? 0.10f : 0.055f)))
                dc.FillRoundedRectangle(new RoundedRectangle(setRect, 6f, 6f), stBg);
            dc.DrawText("Paramètres", _pillFont,
                new Vortice.Mathematics.Rect(setRect.X, setRect.Y, setRect.Width, setRect.Height), setHov ? pBrush : sBrush);

            var winRect = new RectangleF(w - pad - 134f, footerY + 10f, 134f, 28f);
            bool winHov = _hoveredId == "nc_win";
            _hits.Add(("nc_win", winRect, () =>
            {
                Close();
                ShellActions.OpenNotificationCenter();
            }));
            _pillFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText("Windows ›", _pillFont,
                new Vortice.Mathematics.Rect(winRect.X, winRect.Y, winRect.Width, winRect.Height),
                winHov ? pBrush : sBrush);
        });
    }

    private void DrawDndCircleButton(
        ID2D1DeviceContext dc, RectangleF r, bool active, bool hovered, bool dark,
        Color4 primary, Color4 accent, Color4 onAccent)
    {
        Color4 bgCol = active
            ? new Color4(accent.R, accent.G, accent.B, hovered ? 1.0f : 0.90f)
            : (dark
                ? new Color4(1f, 1f, 1f, hovered ? 0.18f : 0.10f)
                : new Color4(0f, 0f, 0f, hovered ? 0.12f : 0.06f));

        using (var bg = dc.CreateSolidColorBrush(bgCol))
            dc.FillEllipse(new Ellipse(new Vector2(r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f), r.Width * 0.5f, r.Height * 0.5f), bg);

        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        Color4 fgCol = active ? onAccent : primary;

        // Crisp crescent moon vector
        using var fg = dc.CreateSolidColorBrush(fgCol);
        using var cut = dc.CreateSolidColorBrush(bgCol);
        dc.FillEllipse(new Ellipse(new Vector2(cx - 0.5f, cy), 6.2f, 6.2f), fg);
        dc.FillEllipse(new Ellipse(new Vector2(cx + 2.8f, cy - 2.0f), 5.2f, 5.2f), cut);
    }

    private void DrawNotificationCard(
        ID2D1DeviceContext dc, RectangleF r, GlassNotificationItem item, DateTime now,
        bool dark, Color4 primary, Color4 secondary, Color4 accent, Color4 onAccent,
        float clipTop, float clipBottom)
    {
        string cardId = $"nc_item_{item.Id}";
        string dismissId = $"nc_x_{item.Id}";
        bool isCardHov = _hoveredId == cardId || _hoveredId == dismissId;
        bool isXHov = _hoveredId == dismissId;

        var xRect = new RectangleF(r.Right - 26f, r.Y + 8f, 18f, 18f);

        // Register dismiss button BEFORE card hit so clicking '×' wins
        if (r.Y >= clipTop - 10f && r.Bottom <= clipBottom + 10f)
        {
            _hits.Add((dismissId, xRect, () =>
            {
                _onDismissOne(item.Id);
                SyncWindowHeight();
                Redraw();
            }));
            _hits.Add((cardId, r, () => ActivateItem(item)));
        }

        Color4 fill = dark
            ? new Color4(1f, 1f, 1f, isCardHov ? 0.105f : 0.065f)
            : new Color4(1f, 1f, 1f, isCardHov ? 0.68f : 0.50f);
        Color4 rim = dark
            ? new Color4(1f, 1f, 1f, isCardHov ? 0.17f : 0.10f)
            : new Color4(0f, 0f, 0f, isCardHov ? 0.11f : 0.07f);

        using (var bg = dc.CreateSolidColorBrush(fill))
        using (var bd = dc.CreateSolidColorBrush(rim))
        {
            var rr = new RoundedRectangle(r, 9f, 9f);
            dc.FillRoundedRectangle(rr, bg);
            dc.DrawRoundedRectangle(rr, bd, 0.8f);
        }

        // Left squircle icon (38×38)
        var iconRect = new RectangleF(r.X + 12f, r.Y + (r.Height - 38f) * 0.5f, 38f, 38f);
        DrawMiniIcon(dc, iconRect, item, dark, accent, onAccent);

        float tx = iconRect.Right + 11f;
        float tw = r.Right - tx - 14f;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _itemTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(item.Title, _itemTitleFont,
            new Vortice.Mathematics.Rect(tx, r.Y + 11f, tw - 66f, 18f), pBrush, DrawTextOptions.Clip);

        if (isCardHov)
        {
            using var xBg = dc.CreateSolidColorBrush(dark
                ? new Color4(1f, 1f, 1f, isXHov ? 0.24f : 0.12f)
                : new Color4(0f, 0f, 0f, isXHov ? 0.16f : 0.08f));
            dc.FillEllipse(new Ellipse(new Vector2(xRect.X + 9f, xRect.Y + 9f), 9f, 9f), xBg);
            var xb = isXHov ? pBrush : sBrush;
            dc.DrawLine(new Vector2(xRect.X + 6f, xRect.Y + 6f), new Vector2(xRect.X + 12f, xRect.Y + 12f), xb, 1.35f);
            dc.DrawLine(new Vector2(xRect.X + 12f, xRect.Y + 6f), new Vector2(xRect.X + 6f, xRect.Y + 12f), xb, 1.35f);
        }
        else
        {
            _timeFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText(item.FormatRelativeTime(now), _timeFont,
                new Vortice.Mathematics.Rect(r.Right - 76f, r.Y + 12f, 64f, 16f), sBrush);
        }

        string line2 = !string.IsNullOrWhiteSpace(item.Subtitle) ? item.Subtitle : item.AppName;
        _itemSubFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(line2, _itemSubFont,
            new Vortice.Mathematics.Rect(tx, r.Y + 31f, tw, 16f), pBrush, DrawTextOptions.Clip);

        if (!string.IsNullOrWhiteSpace(item.Body))
        {
            _itemBodyFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(item.Body, _itemBodyFont,
                new Vortice.Mathematics.Rect(tx, r.Y + 48f, tw, 16f), sBrush, DrawTextOptions.Clip);
        }
    }

    private void DrawUpcomingEventCard(
        ID2D1DeviceContext dc, RectangleF r, CalendarEventItem ev,
        bool dark, Color4 primary, Color4 secondary, Color4 accent, Color4 onAccent,
        float clipTop, float clipBottom)
    {
        bool hov = _hoveredId == "nc_upcoming";
        bool hasJoin = !string.IsNullOrWhiteSpace(ev.MeetingUrl);
        if (r.Y >= clipTop - 10f && r.Bottom <= clipBottom + 10f)
        {
            _hits.Add(("nc_upcoming", r, () =>
            {
                string url = hasJoin ? ev.MeetingUrl! : "https://calendar.google.com";
                Close();
                ShellActions.OpenSettingsUri(url);
            }));
        }

        using (var bg = dc.CreateSolidColorBrush(dark
            ? new Color4(1f, 1f, 1f, hov ? 0.10f : 0.055f)
            : new Color4(1f, 1f, 1f, hov ? 0.65f : 0.45f)))
        using (var rim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.07f)))
        {
            var rr = new RoundedRectangle(r, 15f, 15f);
            dc.FillRoundedRectangle(rr, bg);
            dc.DrawRoundedRectangle(rr, rim, 0.8f);
        }

        var tempItem = GlassNotificationItem.FromCalendarEvent(ev);
        var iconRect = new RectangleF(r.X + 12f, r.Y + (r.Height - 38f) * 0.5f, 38f, 38f);
        DrawMiniIcon(dc, iconRect, tempItem, dark, accent, onAccent);

        float tx = iconRect.Right + 11f;
        float tw = r.Right - tx - (hasJoin ? 84f : 14f);

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _itemTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(Truncate(ev.Title, hasJoin ? 20 : 28), _itemTitleFont,
            new Vortice.Mathematics.Rect(tx, r.Y + 13f, tw, 18f), pBrush);

        _itemBodyFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(Truncate(ev.FormatTimeRange(), 32), _itemBodyFont,
            new Vortice.Mathematics.Rect(tx, r.Y + 34f, tw, 16f), sBrush);

        if (hasJoin)
        {
            var jRect = new RectangleF(r.Right - 78f, r.Y + (r.Height - 24f) * 0.5f, 66f, 24f);
            using var jBg = dc.CreateSolidColorBrush(accent);
            using var jFg = dc.CreateSolidColorBrush(onAccent);
            dc.FillRoundedRectangle(new RoundedRectangle(jRect, 8f, 8f), jBg);
            _pillFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Rejoindre", _pillFont, new Vortice.Mathematics.Rect(jRect.X, jRect.Y, jRect.Width, jRect.Height), jFg);
        }
    }

    private void DrawMiniIcon(ID2D1DeviceContext dc, RectangleF r, GlassNotificationItem item, bool dark, Color4 accent, Color4 onAccent)
    {
        const float rad = 10f;
        if (item.Kind == GlassNotificationKind.Calendar && item.CalendarEvent is not null)
        {
            var hdr = Direct2DContext.ToColor4(RgbaColor.ParseHex(item.AccentColorHex));
            if (hdr.R < 0.15f && hdr.G < 0.15f && hdr.B < 0.15f)
                hdr = new Color4(1f, 0.27f, 0.23f, 1f);

            using (var page = dc.CreateSolidColorBrush(new Color4(0.97f, 0.98f, 0.99f, 0.98f)))
                dc.FillRoundedRectangle(new RoundedRectangle(r, rad, rad), page);
            using (var hb = dc.CreateSolidColorBrush(hdr))
            {
                var band = new RectangleF(r.X + 1f, r.Y + 1f, r.Width - 2f, 12f);
                dc.FillRoundedRectangle(new RoundedRectangle(band, 8f, 8f), hb);
                dc.FillRectangle(new Vortice.RawRectF(band.X, band.Y + 6f, band.Right, band.Bottom), hb);
            }

            var fr = CultureInfo.GetCultureInfo("fr-FR");
            string shortDay = item.CalendarEvent.StartLocal.ToString("ddd", fr).TrimEnd('.').ToUpperInvariant();
            string dayNum = item.CalendarEvent.StartLocal.ToString("dd", fr);
            using var white = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
            using var ink = dc.CreateSolidColorBrush(new Color4(0.10f, 0.11f, 0.14f, 0.96f));
            _badgeMonthFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(shortDay, _badgeMonthFont, new Vortice.Mathematics.Rect(r.X, r.Y + 1f, r.Width, 12f), white);
            _badgeDayFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(dayNum, _badgeDayFont, new Vortice.Mathematics.Rect(r.X, r.Y + 14f, r.Width, 22f), ink);
            return;
        }

        if (item.AppIconHandle != 0)
        {
            using var bmp = _d2d.CreateBitmapFromHIcon(dc, item.AppIconHandle);
            if (bmp is not null)
            {
                var analysis = _d2d.AnalyzeHIcon(item.AppIconHandle);
                bool isDiscord = item.AppName.Contains("Discord", StringComparison.OrdinalIgnoreCase);
                bool isSteam = item.AppName.Contains("Steam", StringComparison.OrdinalIgnoreCase);
                bool isSpotify = item.AppName.Contains("Spotify", StringComparison.OrdinalIgnoreCase);
                Color4 tileBg = isDiscord
                    ? new Color4(88f / 255f, 101f / 255f, 242f / 255f, 1f)
                    : (isSteam ? new Color4(0.11f, 0.23f, 0.39f, 1f)
                    : (isSpotify ? new Color4(0.09f, 0.10f, 0.12f, 1f)
                    : (analysis.IsAlreadySquareTile && analysis.HasBorderColor ? analysis.BorderColor
                    : (analysis.AverageLuminance >= 0.84f ? new Color4(0.14f, 0.15f, 0.18f, 1f)
                    : new Color4(0.98f, 0.98f, 0.99f, 1f)))));
                using (var bg = dc.CreateSolidColorBrush(tileBg))
                    dc.FillRoundedRectangle(new RoundedRectangle(r, rad, rad), bg);
                float inset = (analysis.IsAlreadySquareTile && !isDiscord) ? 2f : 4.5f;
                dc.DrawBitmap(bmp, new Vortice.RawRectF(r.X + inset, r.Y + inset, r.Right - inset, r.Bottom - inset),
                    1f, InterpolationMode.HighQualityCubic, null, null);
                if (item.UnreadCount > 0)
                {
                    string badgeTxt = item.UnreadCount > 99 ? "99+" : item.UnreadCount.ToString(CultureInfo.InvariantCulture);
                    float bw = badgeTxt.Length > 1 ? 18f : 14f;
                    const float bh = 14f;
                    var br = new RectangleF(r.Right - bw * 0.6f, r.Y - bh * 0.3f, bw, bh);
                    using var rb = dc.CreateSolidColorBrush(new Color4(1f, 0.27f, 0.23f, 1f));
                    using var wb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.99f));
                    dc.FillRoundedRectangle(new RoundedRectangle(br, bh * 0.5f, bh * 0.5f), rb);
                    _badgeMonthFont.TextAlignment = TextAlignment.Center;
                    dc.DrawText(badgeTxt, _badgeMonthFont, new Vortice.Mathematics.Rect(br.X, br.Y, br.Width, br.Height), wb);
                }
                return;
            }
        }

        using (var bg = dc.CreateSolidColorBrush(accent))
            dc.FillRoundedRectangle(new RoundedRectangle(r, rad, rad), bg);
        using var fg = dc.CreateSolidColorBrush(onAccent);
        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        _d2d.DrawBellIcon(dc, cx, cy, 16f, fg, strokeWidth: 1.5f, fillBrush: fg);
    }

    private void ActivateItem(GlassNotificationItem item)
    {
        var onActivate = item.OnActivate;
        nint targetHwnd = item.TargetHwnd;
        string? url = item.ActionUrl;
        _onDismissOne(item.Id);
        Close();

        if (onActivate is not null)
            onActivate();
        else if (targetHwnd != 0)
            WindowTracker.ActivateOrToggleMinimize(targetHwnd);
        else if (!string.IsNullOrWhiteSpace(url))
            ShellActions.OpenSettingsUri(url);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_ACTIVATE:
                if (((int)wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                    Close();
                return 0;

            case HostWin32.WM_KEYDOWN when (int)wParam == HostWin32.VK_ESCAPE:
                Close();
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                if (_maxScrollY > 0.5f)
                {
                    short delta = (short)((wParam >> 16) & 0xFFFF);
                    _scrollY = Math.Clamp(_scrollY - (delta / 120f) * 38f, 0f, _maxScrollY);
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
                if (_hoveredId is not null)
                {
                    _hoveredId = null;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONUP:
                float lx = (short)(lParam & 0xFFFF) / _dpiScale - PadDip;
                float ly = (short)((lParam >> 16) & 0xFFFF) / _dpiScale - PadDip;
                for (int i = 0; i < _hits.Count; i++)
                {
                    if (_hits[i].Rect.Contains(lx, ly))
                    {
                        _hits[i].OnClick();
                        return 0;
                    }
                }
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        string? hit = null;
        for (int i = 0; i < _hits.Count; i++)
        {
            if (_hits[i].Rect.Contains(lx, ly))
            {
                hit = _hits[i].Id;
                break;
            }
        }

        if (hit != _hoveredId)
        {
            _hoveredId = hit;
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
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _titleFont.Dispose();
        _dateFont.Dispose();
        _sectionFont.Dispose();
        _itemTitleFont.Dispose();
        _itemSubFont.Dispose();
        _itemBodyFont.Dispose();
        _timeFont.Dispose();
        _pillFont.Dispose();
        _badgeMonthFont.Dispose();
        _badgeDayFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
