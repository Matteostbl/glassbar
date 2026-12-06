using System.Diagnostics;
using System.Drawing;
using System.Globalization;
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

/// <summary>
/// Frosted Glass Monthly Calendar popup anchored above the Date &amp; Clock pill:
/// - Live French date &amp; clock header + one-click "Aujourd’hui" return pill
/// - Smooth month navigation (‹ / › buttons, mouse wheel, Left/Right arrows)
/// - French Monday-first 7-column calendar grid with macOS #0A84FF Today badge, Frosted selected ring &amp; live event dots
/// - Interactive selected-day agenda strip synced with GoogleCalendarProvider + shortcut to full Agenda
/// </summary>
internal sealed class GlassCalendarWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float CardW = 368f;
    private const float CardRadius = 24f;
    private const float GridPadX = 18f;
    private const float DayRowH = 40f;
    private const nuint ClockTimerId = 4101;

    private static readonly string[] FrenchDaysShort = ["L", "M", "M", "J", "V", "S", "D"];
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly MonitorDescriptor _monitor;
    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly GoogleCalendarProvider? _calendarProvider;
    private readonly Action _onOpenFullAgenda;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private DateTime _viewMonth;     // Always 1st of displayed month
    private DateTime _selectedDate;  // Selected calendar date
    private CalendarSnapshot _snapshot;
    private float _cardH;

    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _clickHits = [];
    private string? _hoveredId;
    private bool _trackingLeave;
    private bool _disposed;

    // 144Hz directional month slide transition
    private readonly HighResFramePacer _framePacer;
    private volatile bool _animActive;
    private long _lastAnimTicks;
    private float _monthTransT = 1f;
    private int _monthSlideDir = 1;

    private readonly IDWriteTextFormat _dateHeaderFont;
    private readonly IDWriteTextFormat _clockSubFont;
    private readonly IDWriteTextFormat _monthFont;
    private readonly IDWriteTextFormat _weekdayFont;
    private readonly IDWriteTextFormat _dayFont;
    private readonly IDWriteTextFormat _dayBoldFont;
    private readonly IDWriteTextFormat _pillFont;
    private readonly IDWriteTextFormat _eventTitleFont;
    private readonly IDWriteTextFormat _eventTimeFont;

    public nint Hwnd { get; }

    public GlassCalendarWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        GoogleCalendarProvider? calendarProvider,
        Action onOpenFullAgenda,
        Action onClosed)
    {
        _monitor = monitor;
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _calendarProvider = calendarProvider;
        _onOpenFullAgenda = onOpenFullAgenda;
        _onClosed = onClosed;

        DateTime today = DateTime.Today;
        _selectedDate = today;
        _viewMonth = new DateTime(today.Year, today.Month, 1);
        _snapshot = _calendarProvider?.GetLiveSnapshot(DateTime.Now)
                    ?? new CalendarSnapshot(false, 0, null, [], null);

        string font = theme.Typography.FontFamily;
        var dw = _d2d;
        _dateHeaderFont = MakeFmt(dw, font, FontWeight.SemiBold, 16.0f);
        _clockSubFont = MakeFmt(dw, font, FontWeight.Normal, 13.0f);
        _monthFont = MakeFmt(dw, font, FontWeight.SemiBold, 15.0f);
        _weekdayFont = MakeFmt(dw, font, FontWeight.SemiBold, 12.2f);
        _dayFont = MakeFmt(dw, font, FontWeight.Normal, 14.4f);
        _dayBoldFont = MakeFmt(dw, font, FontWeight.SemiBold, 14.4f);
        _pillFont = MakeFmt(dw, font, FontWeight.Medium, 12.6f);
        _eventTitleFont = MakeFmt(dw, font, FontWeight.Medium, 13.6f);
        _eventTimeFont = MakeFmt(dw, font, FontWeight.Normal, 12.4f);

        _cardH = ComputeCardHeight();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarCalendar", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassCalendarWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.13f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        ApplyCardBounds(animate: false);
        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, monitor.RefreshRateHz, $"GlassCal-{monitor.RefreshRateHz}Hz");

        Redraw();
        _card.PlayEntranceAnimation();
        HostWin32.SetTimer(Hwnd, ClockTimerId, 1000, 0);
        HostWin32.SetForegroundWindow(Hwnd);
    }

    private static IDWriteTextFormat MakeFmt(Direct2DContext dw, string font, FontWeight w, float size)
    {
        var f = dw.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    public void UpdateSnapshot(CalendarSnapshot snapshot)
    {
        if (_disposed) return;
        _snapshot = snapshot;
        ApplyCardBounds(animate: false);
        Redraw();
    }

    private List<CalendarEventItem> GetEventsForDate(DateTime date)
    {
        DateTime d = date.Date;
        return _snapshot.UpcomingEvents
            .Where(ev =>
            {
                if (ev.IsAllDay)
                {
                    DateTime endInclusive = ev.EndLocal > ev.StartLocal ? ev.EndLocal.AddSeconds(-1).Date : ev.StartLocal.Date;
                    return d >= ev.StartLocal.Date && d <= endInclusive;
                }
                return ev.StartLocal.Date == d;
            })
            .OrderBy(ev => ev.IsAllDay ? 0 : 1)
            .ThenBy(ev => ev.StartLocal)
            .ToList();
    }

    private Dictionary<DateTime, string> BuildEventDotMap()
    {
        var map = new Dictionary<DateTime, string>();
        foreach (var ev in _snapshot.UpcomingEvents)
        {
            DateTime d = ev.StartLocal.Date;
            if (!map.ContainsKey(d))
                map[d] = ev.AccentColorHex;
        }
        return map;
    }

    private float ComputeCardHeight()
    {
        // Header (58) + Month nav (34) + Weekdays (22) + 6 rows * 34 (204) + Footer header (32) + events/empty + bottom pad
        const float gridBottomY = 122f + 6f * DayRowH; // 326
        var dayEvents = GetEventsForDate(_selectedDate);
        int shown = Math.Min(dayEvents.Count, 3);
        float eventsH = shown > 0 ? shown * 34f : 28f;
        return gridBottomY + 12f + 26f + eventsH + 12f;
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx(float cardH)
    {
        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((cardH + PadDip * 2f) * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int idealX = _anchorX - winW / 2;
        int idealY = _anchorY - winH + padPx;
        int winX = Math.Clamp(idealX, _monitor.Bounds.Left - padPx, _monitor.Bounds.Right - winW + padPx);
        int winY = Math.Clamp(idealY, _monitor.Bounds.Top - padPx, _monitor.Bounds.Bottom - winH + padPx);
        return (winX, winY, winW, winH);
    }

    private void ApplyCardBounds(bool animate)
    {
        float nextH = ComputeCardHeight();
        bool changed = MathF.Abs(nextH - _cardH) > 0.5f;
        _cardH = nextH;

        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);
        if (changed || !animate)
        {
            HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
                HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
            _rootVisual.Size = new Vector2(winW, winH);
        }

        _card.SetBounds(PadDip, PadDip, CardW, _cardH, CardRadius, _dpiScale, animatePosition: animate);
    }

    private void NavigateMonth(int deltaMonths)
    {
        _monthSlideDir = deltaMonths >= 0 ? 1 : -1;
        _monthTransT = 0f;
        _viewMonth = _viewMonth.AddMonths(deltaMonths);
        EnsureAnimRunning();
        Redraw();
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

        if (_monthTransT < 1f)
        {
            _monthTransT = MathF.Min(1f, _monthTransT + dt / 0.21f);
        }
        if (_monthTransT >= 1f)
        {
            _animActive = false;
            _framePacer.Stop();
        }
        Redraw();
    }

    private void JumpToToday()
    {
        DateTime today = DateTime.Today;
        _selectedDate = today;
        _viewMonth = new DateTime(today.Year, today.Month, 1);
        ApplyCardBounds(animate: false);
        Redraw();
    }

    private void SelectDate(DateTime date)
    {
        _selectedDate = date.Date;
        if (date.Year != _viewMonth.Year || date.Month != _viewMonth.Month)
            _viewMonth = new DateTime(date.Year, date.Month, 1);

        ApplyCardBounds(animate: false);
        Redraw();
    }

    private void Redraw()
    {
        if (_disposed) return;

        _clickHits.Clear();

        DateTime now = DateTime.Now;
        DateTime today = now.Date;
        bool dark = _theme.IsDark;

        Color4 primary = dark ? new Color4(0.97f, 0.98f, 1.00f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        Color4 secondary = dark ? new Color4(0.84f, 0.87f, 0.92f, 0.64f) : new Color4(0.22f, 0.25f, 0.30f, 0.58f);
        Color4 mutedOutMonth = dark ? new Color4(0.82f, 0.85f, 0.90f, 0.30f) : new Color4(0.20f, 0.23f, 0.28f, 0.30f);
        Color4 weekendCol = dark ? new Color4(0.84f, 0.87f, 0.92f, 0.48f) : new Color4(0.22f, 0.25f, 0.30f, 0.44f);
        Color4 macBlue = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        Color4 sepCol = dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.10f);

        var dotMap = BuildEventDotMap();
        var dayEvents = GetEventsForDate(_selectedDate);

        _card.Redraw((dc, w, h) =>
        {
            using var primaryBrush = dc.CreateSolidColorBrush(primary);
            using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
            using var mutedBrush = dc.CreateSolidColorBrush(mutedOutMonth);
            using var weekendBrush = dc.CreateSolidColorBrush(weekendCol);
            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
            using var blueBrush = dc.CreateSolidColorBrush(macBlue);
            using var sepBrush = dc.CreateSolidColorBrush(sepCol);
            using var hoverFill = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.07f));
            using var pillBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.06f));
            using var pillBgHov = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.19f) : new Color4(0f, 0f, 0f, 0.12f));
            using var pillRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.24f) : new Color4(0f, 0f, 0f, 0.14f));
            using var selFill = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.09f));
            using var selRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.50f) : new Color4(0.04f, 0.52f, 1f, 0.55f));

            // 1. Live Date & Time Header
            string fullDateTitle = CapitalizeFirst(now.ToString("dddd d MMMM", Fr));
            int weekNum = ISOWeek.GetWeekOfYear(now);
            string clockSub = $"{now:HH:mm:ss}  ·  Semaine {weekNum}";

            _dateHeaderFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(fullDateTitle, _dateHeaderFont, new Vortice.Mathematics.Rect(18f, 13f, w - 108f, 22f), primaryBrush);

            _clockSubFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(clockSub, _clockSubFont, new Vortice.Mathematics.Rect(18f, 35f, w - 108f, 18f), secondaryBrush);

            bool awayFromToday = _viewMonth.Year != today.Year || _viewMonth.Month != today.Month || _selectedDate != today;
            if (awayFromToday)
            {
                var todayBtn = new RectangleF(w - 110f, 18f, 92f, 28f);
                _clickHits.Add(("today_btn", todayBtn, JumpToToday));
                bool hov = _hoveredId == "today_btn";
                var rr = new RoundedRectangle(todayBtn, 14f, 14f);
                dc.FillRoundedRectangle(rr, hov ? pillBgHov : pillBg);
                dc.DrawRoundedRectangle(rr, pillRim, 0.85f);

                _pillFont.TextAlignment = TextAlignment.Center;
                dc.DrawText("Aujourd’hui", _pillFont, new Vortice.Mathematics.Rect(todayBtn.X, todayBtn.Y, todayBtn.Width, todayBtn.Height), primaryBrush);
            }

            // Hairline separator
            dc.DrawLine(new Vector2(16f, 60f), new Vector2(w - 16f, 60f), sepBrush, 0.9f);

            // 2. Month Title + Prev/Next Navigation Buttons
            string monthTitle = CapitalizeFirst(_viewMonth.ToString("MMMM yyyy", Fr));
            _monthFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(monthTitle, _monthFont, new Vortice.Mathematics.Rect(18f, 68f, w - 100f, 26f), primaryBrush);

            var prevBtn = new RectangleF(w - 72f, 68f, 26f, 26f);
            var nextBtn = new RectangleF(w - 42f, 68f, 26f, 26f);
            _clickHits.Add(("prev_month", prevBtn, () => NavigateMonth(-1)));
            _clickHits.Add(("next_month", nextBtn, () => NavigateMonth(+1)));

            DrawNavChevronButton(dc, prevBtn, isNext: false, _hoveredId == "prev_month", pillBg, pillBgHov, pillRim, primaryBrush);
            DrawNavChevronButton(dc, nextBtn, isNext: true, _hoveredId == "next_month", pillBg, pillBgHov, pillRim, primaryBrush);

            // 3. Weekday Headers (L M M J V S D)
            float gridW = w - GridPadX * 2f;
            float colW = gridW / 7f;
            _weekdayFont.TextAlignment = TextAlignment.Center;
            for (int c = 0; c < 7; c++)
            {
                float cx = GridPadX + c * colW;
                var wBrush = c >= 5 ? weekendBrush : secondaryBrush;
                dc.DrawText(FrenchDaysShort[c], _weekdayFont, new Vortice.Mathematics.Rect(cx, 100f, colW, 18f), wBrush);
            }

            // 4. 6x7 Month Calendar Grid (with smooth 144Hz directional slide on month change!)
            float mEase = 1f - MathF.Pow(1f - Math.Clamp(_monthTransT, 0f, 1f), 3f);
            bool slidingMonth = _monthTransT < 0.998f;
            Matrix3x2 savedMonthXform = dc.Transform;
            if (slidingMonth)
            {
                dc.PushLayer(new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0f, 118f, w, 122f + 6f * DayRowH + 4f),
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = Math.Clamp(0.2f + 0.8f * mEase, 0f, 1f)
                }, null!);
                dc.Transform = Matrix3x2.CreateTranslation((1f - mEase) * 26f * _monthSlideDir, 0f) * savedMonthXform;
            }

            int startOffset = ((int)_viewMonth.DayOfWeek + 6) % 7; // Monday = 0 .. Sunday = 6
            DateTime gridStart = _viewMonth.AddDays(-startOffset);

            for (int i = 0; i < 42; i++)
            {
                int r = i / 7;
                int c = i % 7;
                DateTime cellDate = gridStart.AddDays(i);
                bool inMonth = cellDate.Month == _viewMonth.Month && cellDate.Year == _viewMonth.Year;
                bool isToday = cellDate == today;
                bool isSelected = cellDate == _selectedDate;

                var cellRect = new RectangleF(GridPadX + c * colW, 122f + r * DayRowH, colW, DayRowH);
                string cellId = $"day_{i}";
                DateTime captured = cellDate;
                _clickHits.Add((cellId, cellRect, () => SelectDate(captured)));

                bool isHovered = _hoveredId == cellId;
                float centerX = cellRect.X + cellRect.Width * 0.5f;
                float centerY = cellRect.Y + cellRect.Height * 0.5f - 1f;
                var circle = new Ellipse(new Vector2(centerX, centerY), 16.8f, 16.8f);

                if (isToday)
                {
                    dc.FillEllipse(circle, blueBrush);
                    if (isSelected && !isHovered)
                        dc.DrawEllipse(new Ellipse(new Vector2(centerX, centerY), 17.8f, 17.8f), whiteBrush, 0.95f);
                }
                else if (isSelected)
                {
                    dc.FillEllipse(circle, selFill);
                    dc.DrawEllipse(circle, selRim, 1.0f);
                }
                else if (isHovered)
                {
                    dc.FillEllipse(circle, hoverFill);
                }

                var numFmt = isToday || isSelected ? _dayBoldFont : _dayFont;
                numFmt.TextAlignment = TextAlignment.Center;
                ID2D1Brush numBrush = isToday
                    ? whiteBrush
                    : (!inMonth ? mutedBrush : (c >= 5 && !isSelected ? weekendBrush : primaryBrush));

                dc.DrawText(
                    cellDate.Day.ToString(CultureInfo.InvariantCulture),
                    numFmt,
                    new Vortice.Mathematics.Rect(cellRect.X, cellRect.Y - 1f, cellRect.Width, cellRect.Height),
                    numBrush);

                // Subtle event indicator dot if calendar has an event on this date
                if (dotMap.TryGetValue(cellDate, out string? hexColor))
                {
                    Color4 dotColor = isToday
                        ? new Color4(1f, 1f, 1f, 0.92f)
                        : ParseHexColor(hexColor, macBlue);
                    using var dotBrush = dc.CreateSolidColorBrush(dotColor);
                    dc.FillEllipse(new Ellipse(new Vector2(centerX, cellRect.Bottom - 4.2f), 2.0f, 2.0f), dotBrush);
                }
            }

            if (slidingMonth)
            {
                dc.Transform = savedMonthXform;
                dc.PopLayer();
            }

            // 5. Selected Day Footer Strip (Synced with GoogleCalendarProvider)
            float footerTop = 122f + 6f * DayRowH + 6f;
            dc.DrawLine(new Vector2(16f, footerTop), new Vector2(w - 16f, footerTop), sepBrush, 0.9f);

            float headY = footerTop + 6f;
            string selectedLabel = _selectedDate == today
                ? "Aujourd’hui"
                : (_selectedDate == today.AddDays(1)
                    ? "Demain"
                    : CapitalizeFirst(_selectedDate.ToString("dddd d MMMM", Fr)));

            _pillFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(selectedLabel, _pillFont, new Vortice.Mathematics.Rect(18f, headY, w - 108f, 22f), secondaryBrush);

            var agendaLinkRect = new RectangleF(w - 100f, headY, 82f, 24f);
            _clickHits.Add(("open_agenda", agendaLinkRect, () =>
            {
                Close();
                _onOpenFullAgenda();
            }));
            if (_hoveredId == "open_agenda")
                dc.FillRoundedRectangle(new RoundedRectangle(agendaLinkRect, 8f, 8f), hoverFill);

            _pillFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText("Agenda ›", _pillFont, new Vortice.Mathematics.Rect(agendaLinkRect.X, agendaLinkRect.Y, agendaLinkRect.Width - 6f, agendaLinkRect.Height),
                _hoveredId == "open_agenda" ? primaryBrush : secondaryBrush);

            float rowY = headY + 25f;
            if (dayEvents.Count == 0)
            {
                string emptyText = _snapshot.HasConfiguredCalendars
                    ? "Aucun événement prévu"
                    : "Connecter Google Agenda…";
                var emptyRect = new RectangleF(14f, rowY, w - 28f, 26f);
                if (!_snapshot.HasConfiguredCalendars)
                {
                    _clickHits.Add(("connect_cal", emptyRect, () =>
                    {
                        Close();
                        _onOpenFullAgenda();
                    }));
                    if (_hoveredId == "connect_cal")
                        dc.FillRoundedRectangle(new RoundedRectangle(emptyRect, 8f, 8f), hoverFill);
                }

                _eventTimeFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(emptyText, _eventTimeFont, new Vortice.Mathematics.Rect(18f, rowY, w - 36f, 26f),
                    !_snapshot.HasConfiguredCalendars && _hoveredId == "connect_cal" ? primaryBrush : secondaryBrush);
            }
            else
            {
                int count = Math.Min(dayEvents.Count, 3);
                for (int e = 0; e < count; e++)
                {
                    var ev = dayEvents[e];
                    var rowRect = new RectangleF(12f, rowY + e * 34f, w - 24f, 30f);
                    string evId = $"ev_{e}";
                    bool hasUrl = !string.IsNullOrWhiteSpace(ev.MeetingUrl);
                    if (hasUrl)
                    {
                        string url = ev.MeetingUrl!;
                        _clickHits.Add((evId, rowRect, () =>
                        {
                            Close();
                            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                        }));
                    }

                    bool hov = hasUrl && _hoveredId == evId;
                    if (hov)
                        dc.FillRoundedRectangle(new RoundedRectangle(rowRect, 9f, 9f), hoverFill);

                    Color4 accent = ParseHexColor(ev.AccentColorHex, macBlue);
                    using (var barBrush = dc.CreateSolidColorBrush(accent))
                        dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(rowRect.X + 6f, rowRect.Y + 6f, 2.8f, rowRect.Height - 12f), 1.4f, 1.4f), barBrush);

                    string timeStr = ev.IsAllDay ? "Journée" : ev.StartLocal.ToString("HH:mm");
                    _eventTitleFont.TextAlignment = TextAlignment.Leading;
                    dc.DrawText(
                        Truncate(ev.Title, 26),
                        _eventTitleFont,
                        new Vortice.Mathematics.Rect(rowRect.X + 15f, rowRect.Y, rowRect.Width - 78f, rowRect.Height),
                        primaryBrush);

                    _eventTimeFont.TextAlignment = TextAlignment.Trailing;
                    dc.DrawText(
                        timeStr,
                        _eventTimeFont,
                        new Vortice.Mathematics.Rect(rowRect.Right - 64f, rowRect.Y, 56f, rowRect.Height),
                        secondaryBrush);
                }
            }
        });
    }

    private static void DrawNavChevronButton(
        ID2D1DeviceContext dc, RectangleF r, bool isNext, bool hovered,
        ID2D1Brush bg, ID2D1Brush bgHov, ID2D1Brush rim, ID2D1Brush fg)
    {
        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        var circle = new Ellipse(new Vector2(cx, cy), r.Width * 0.5f - 0.5f, r.Height * 0.5f - 0.5f);
        dc.FillEllipse(circle, hovered ? bgHov : bg);
        dc.DrawEllipse(circle, rim, 0.8f);

        if (isNext)
        {
            dc.DrawLine(new Vector2(cx - 1.8f, cy - 4.0f), new Vector2(cx + 2.4f, cy), fg, 1.55f);
            dc.DrawLine(new Vector2(cx + 2.4f, cy), new Vector2(cx - 1.8f, cy + 4.0f), fg, 1.55f);
        }
        else
        {
            dc.DrawLine(new Vector2(cx + 1.8f, cy - 4.0f), new Vector2(cx - 2.4f, cy), fg, 1.55f);
            dc.DrawLine(new Vector2(cx - 2.4f, cy), new Vector2(cx + 1.8f, cy + 4.0f), fg, 1.55f);
        }
    }

    private static string CapitalizeFirst(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0], Fr) + s[1..];

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    private static Color4 ParseHexColor(string hex, Color4 fallback)
    {
        try
        {
            var c = RgbaColor.ParseHex(hex);
            return new Color4(c.R / 255f, c.G / 255f, c.B / 255f, 1f);
        }
        catch { return fallback; }
    }

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_APP_VSYNC_TICK:
                _framePacer.AcknowledgeTick();
                StepAnimations();
                return 0;

            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                    Close();
                return 0;

            case HostWin32.WM_TIMER when (nuint)wParam == ClockTimerId:
                Redraw();
                return 0;

            case HostWin32.WM_KEYDOWN:
                int vk = (int)wParam;
                if (vk == HostWin32.VK_ESCAPE)
                    Close();
                else if (vk == 0x25 /* VK_LEFT */)
                    NavigateMonth(-1);
                else if (vk == 0x27 /* VK_RIGHT */)
                    NavigateMonth(+1);
                else if (vk == 'T')
                    JumpToToday();
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (delta != 0)
                    NavigateMonth(delta > 0 ? -1 : +1);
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
                HandleClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        string? next = null;
        for (int i = _clickHits.Count - 1; i >= 0; i--)
        {
            if (_clickHits[i].Rect.Contains(lx, ly))
            {
                next = _clickHits[i].Id;
                break;
            }
        }

        if (next != _hoveredId)
        {
            _hoveredId = next;
            Redraw();
        }
    }

    private void HandleClick(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        for (int i = _clickHits.Count - 1; i >= 0; i--)
        {
            if (_clickHits[i].Rect.Contains(lx, ly))
            {
                _clickHits[i].OnClick();
                return;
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

        HostWin32.KillTimer(Hwnd, ClockTimerId);
        _animActive = false;
        _framePacer.Dispose();
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _dateHeaderFont.Dispose();
        _clockSubFont.Dispose();
        _monthFont.Dispose();
        _weekdayFont.Dispose();
        _dayFont.Dispose();
        _dayBoldFont.Dispose();
        _pillFont.Dispose();
        _eventTitleFont.Dispose();
        _eventTimeFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
