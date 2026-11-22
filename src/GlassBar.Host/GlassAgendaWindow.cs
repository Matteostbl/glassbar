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
/// Dedicated macOS Liquid Glass Live Agenda Flyout:
/// - Real-time active meeting card with live progress bar and 1-click Join (Meet/Zoom/Teams)
/// - Day-grouped scrollable timeline (Aujourd'hui, Demain, Cette semaine)
/// - Built-in 2-step Google Calendar (.ics) linking with instant status feedback
/// </summary>
internal sealed class GlassAgendaWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float CardW = 360f;
    private const float CardH = 416f;
    private const float HeaderH = 54f;
    private const float FooterH = 44f;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly GoogleCalendarProvider _provider;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private CalendarSnapshot _snapshot;
    private string? _statusMessage;
    private bool _statusIsError;
    private bool _showAddForm;
    private float _scrollOffset;
    private float _maxScroll;
    private string? _hoveredId;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _hits = [];

    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _dayHeaderFont;
    private readonly IDWriteTextFormat _eventTitleFont;
    private readonly IDWriteTextFormat _subFont;
    private readonly IDWriteTextFormat _btnFont;

    public nint Hwnd { get; }

    public GlassAgendaWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        GoogleCalendarProvider provider,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _provider = provider;
        _onClosed = onClosed;
        _snapshot = provider.GetLiveSnapshot(DateTime.Now);
        _showAddForm = !_snapshot.HasConfiguredCalendars;

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _titleFont = MakeFmt(dw, font, FontWeight.SemiBold, 14.2f);
        _dayHeaderFont = MakeFmt(dw, font, FontWeight.SemiBold, 10.2f);
        _eventTitleFont = MakeFmt(dw, font, FontWeight.Medium, 12.2f);
        _subFont = MakeFmt(dw, font, FontWeight.Normal, 10.6f);
        _btnFont = MakeFmt(dw, font, FontWeight.Medium, 11.4f);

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
            exStyle, windowClassName, "GlassBarAgenda", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassAgendaWindow.");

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

    public void UpdateSnapshot(CalendarSnapshot snapshot)
    {
        if (_disposed) return;
        _snapshot = snapshot;
        if (_snapshot.HasConfiguredCalendars && _showAddForm && _statusMessage is not null && !_statusIsError)
            _showAddForm = false;
        Redraw();
    }

    private void Redraw()
    {
        if (_disposed) return;

        _hits.Clear();
        DateTime now = DateTime.Now;
        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.76f, 0.80f, 0.88f, 0.64f) : new Color4(0.22f, 0.25f, 0.30f, 0.60f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var macGreen = new Color4(0.19f, 0.84f, 0.45f, 1f);
        var macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);
        var hairline = dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.09f);

        _card.Redraw((dc, w, h) =>
        {
            Color4 frostWash = dark
                ? new Color4(0.08f, 0.10f, 0.16f, 0.06f)
                : new Color4(0.98f, 0.99f, 1.00f, 0.18f);
            using (var bg = dc.CreateSolidColorBrush(frostWash))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 17.5f, 17.5f), bg);

            DrawHeader(dc, w, now, dark, primary, secondary, macBlue, hairline);

            float bodyTop = HeaderH + 6f;
            float bodyBottom = h - FooterH - 4f;

            if (_showAddForm || !_snapshot.HasConfiguredCalendars)
            {
                DrawSetupView(dc, w, bodyTop, bodyBottom, dark, primary, secondary, macBlue, macGreen, macRed);
            }
            else
            {
                DrawTimelineView(dc, w, bodyTop, bodyBottom, now, dark, primary, secondary, macBlue, macGreen);
            }

            DrawFooter(dc, w, h, dark, primary, secondary, macBlue, macRed, hairline);
        });
    }

    private void DrawHeader(
        ID2D1DeviceContext dc, float w, DateTime now, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 hairline)
    {
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        string todayTitle = fr.TextInfo.ToTitleCase(now.ToString("dddd d MMMM", fr));

        int todayCount = _snapshot.UpcomingEvents.Count(e => e.StartLocal.Date == now.Date || (e.StartLocal <= now && e.EndLocal > now));
        string sub = !_snapshot.HasConfiguredCalendars
            ? "Connectez Google Calendar pour le suivi en direct"
            : todayCount == 0
                ? "Journée libre · Synchronisé en direct"
                : $"{todayCount} événement{(todayCount > 1 ? "s" : "")} aujourd'hui";

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        _titleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(todayTitle, _titleFont, new Vortice.Mathematics.Rect(16f, 10f, w - 96f, 20f), pBrush);

        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(sub, _subFont, new Vortice.Mathematics.Rect(16f, 30f, w - 96f, 16f), sBrush);

        // Top-right circular buttons: (+) Add Calendar & (↻) Refresh
        if (_snapshot.HasConfiguredCalendars)
        {
            DrawHeaderCircleBtn(dc, w - 74f, 14f, "hdr_add", _showAddForm ? "✕" : "+", dark, primary, macBlue,
                () => { _showAddForm = !_showAddForm; _statusMessage = null; Redraw(); });

            DrawHeaderCircleBtn(dc, w - 42f, 14f, "hdr_refresh", "↻", dark, primary, macBlue, () =>
            {
                _statusMessage = "Actualisation en cours…";
                _statusIsError = false;
                Redraw();
                _ = _provider.RefreshAsync();
            });
        }

        using var hl = dc.CreateSolidColorBrush(hairline);
        dc.DrawLine(new Vector2(14f, HeaderH), new Vector2(w - 14f, HeaderH), hl, 0.85f);
    }

    private void DrawHeaderCircleBtn(
        ID2D1DeviceContext dc, float x, float y, string id, string glyph,
        bool dark, Color4 primary, Color4 macBlue, Action onClick)
    {
        var rect = new RectangleF(x, y, 26f, 26f);
        _hits.Add((id, rect, onClick));
        bool hov = _hoveredId == id;

        Color4 bgCol = hov
            ? new Color4(macBlue.R, macBlue.G, macBlue.B, 0.85f)
            : (dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
        using (var bg = dc.CreateSolidColorBrush(bgCol))
            dc.FillEllipse(new Ellipse(new Vector2(x + 13f, y + 13f), 13f, 13f), bg);

        using var txt = dc.CreateSolidColorBrush(hov ? new Color4(1f, 1f, 1f, 0.98f) : primary);
        _titleFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(glyph, _titleFont, new Vortice.Mathematics.Rect(x, y - 1f, 26f, 26f), txt);
    }

    private void DrawSetupView(
        ID2D1DeviceContext dc, float w, float top, float bottom,
        bool dark, Color4 primary, Color4 secondary, Color4 macBlue, Color4 macGreen, Color4 macRed)
    {
        float x = 16f;
        float cw = w - 32f;
        float y = top + 8f;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);

        // Frosted setup card
        var cardRect = new RectangleF(x, y, cw, 212f);
        using (var bg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.055f) : new Color4(1f, 1f, 1f, 0.44f)))
        using (var rim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.11f) : new Color4(0f, 0f, 0f, 0.08f)))
        {
            var rr = new RoundedRectangle(cardRect, 13f, 13f);
            dc.FillRoundedRectangle(rr, bg);
            dc.DrawRoundedRectangle(rr, rim, 0.8f);
        }

        _eventTitleFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Synchroniser votre Google Calendar", _eventTitleFont, new Vortice.Mathematics.Rect(x + 14f, y + 12f, cw - 28f, 20f), pBrush);

        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("1. Ouvrez vos paramètres Google Calendar", _subFont, new Vortice.Mathematics.Rect(x + 14f, y + 38f, cw - 28f, 16f), sBrush);
        dc.DrawText("2. Cliquez sur votre agenda → Intégrer l'agenda", _subFont, new Vortice.Mathematics.Rect(x + 14f, y + 56f, cw - 28f, 16f), sBrush);
        dc.DrawText("3. Copiez « Adresse secrète au format iCal »", _subFont, new Vortice.Mathematics.Rect(x + 14f, y + 74f, cw - 28f, 16f), sBrush);
        dc.DrawText("4. Cliquez sur Coller ci-dessous (sync auto live)", _subFont, new Vortice.Mathematics.Rect(x + 14f, y + 92f, cw - 28f, 16f), sBrush);

        DrawActionPill(dc, x + 14f, y + 120f, cw - 28f, 34f, "setup_open", "1. Ouvrir les paramètres Google Calendar", dark, primary, false,
            () => ShellActions.OpenSettingsUri("https://calendar.google.com/calendar/u/0/r/settings"));

        DrawActionPill(dc, x + 14f, y + 162f, cw - 28f, 34f, "setup_paste", "2. Coller le lien iCal copié (.ics)", dark, primary, true, PasteIcsFromClipboard);

        if (!string.IsNullOrWhiteSpace(_statusMessage))
        {
            var statusColor = _statusIsError ? macRed : macGreen;
            using var stBrush = dc.CreateSolidColorBrush(statusColor);
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(_statusMessage, _subFont, new Vortice.Mathematics.Rect(x, cardRect.Bottom + 12f, cw, 22f), stBrush);
        }
    }

    private void PasteIcsFromClipboard()
    {
        string? clip = HostWin32.ReadClipboardText();
        if (string.IsNullOrWhiteSpace(clip))
        {
            _statusMessage = "Presse-papiers vide — copiez d'abord votre lien .ics";
            _statusIsError = true;
            Redraw();
            return;
        }

        _statusMessage = "Vérification et synchronisation…";
        _statusIsError = false;
        Redraw();

        _ = Task.Run(async () =>
        {
            var res = await _provider.AddCalendarUrlAsync(clip);
            _statusMessage = res.Message;
            _statusIsError = !res.Ok;
        });
    }

    private void DrawTimelineView(
        ID2D1DeviceContext dc, float w, float top, float bottom, DateTime now,
        bool dark, Color4 primary, Color4 secondary, Color4 macBlue, Color4 macGreen)
    {
        float viewH = bottom - top;
        float x = 14f;
        float cw = w - 28f;

        using var pBrush = dc.CreateSolidColorBrush(primary);
        using var sBrush = dc.CreateSolidColorBrush(secondary);
        using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));

        if (_snapshot.UpcomingEvents.Count == 0)
        {
            _maxScroll = 0f;
            _scrollOffset = 0f;
            _eventTitleFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucun événement dans les 14 prochains jours", _eventTitleFont,
                new Vortice.Mathematics.Rect(x, top + viewH * 0.36f, cw, 24f), sBrush);
            return;
        }

        dc.PushAxisAlignedClip(new Vortice.RawRectF(0f, top, w, bottom), AntialiasMode.PerPrimitive);
        float y = top + 4f - _scrollOffset;

        try
        {
            // 1. Live Active Event Card at very top (if an event is happening RIGHT NOW!)
            if (_snapshot.CurrentEvent is { } liveEv)
            {
                float liveH = string.IsNullOrEmpty(liveEv.MeetingUrl) ? 68f : 76f;
                var liveRect = new RectangleF(x, y, cw, liveH);

                using (var lbg = dc.CreateSolidColorBrush(new Color4(0.18f, 0.84f, 0.45f, dark ? 0.16f : 0.14f)))
                using (var lrim = dc.CreateSolidColorBrush(new Color4(0.22f, 0.88f, 0.50f, 0.42f)))
                {
                    var lrr = new RoundedRectangle(liveRect, 12f, 12f);
                    dc.FillRoundedRectangle(lrr, lbg);
                    dc.DrawRoundedRectangle(lrr, lrim, 0.9f);
                }

                // Pulsing green LIVE dot + badge
                using (var dot = dc.CreateSolidColorBrush(macGreen))
                    dc.FillEllipse(new Ellipse(new Vector2(liveRect.X + 14f, liveRect.Y + 15f), 3.5f, 3.5f), dot);

                _dayHeaderFont.TextAlignment = TextAlignment.Leading;
                using (var gTxt = dc.CreateSolidColorBrush(macGreen))
                    dc.DrawText($"EN DIRECT · {liveEv.FormatSubtitle(now)}", _dayHeaderFont,
                        new Vortice.Mathematics.Rect(liveRect.X + 24f, liveRect.Y + 7f, cw - 110f, 16f), gTxt);

                float titleMaxW = string.IsNullOrEmpty(liveEv.MeetingUrl) ? cw - 24f : cw - 108f;
                _eventTitleFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(Truncate(liveEv.Title, 28), _eventTitleFont,
                    new Vortice.Mathematics.Rect(liveRect.X + 12f, liveRect.Y + 25f, titleMaxW, 20f), pBrush);

                if (!string.IsNullOrEmpty(liveEv.MeetingUrl))
                {
                    string url = liveEv.MeetingUrl;
                    DrawActionPill(dc, liveRect.Right - 88f, liveRect.Y + 14f, 76f, 26f, "live_join", "Rejoindre", dark, primary, true, () =>
                    {
                        Close();
                        ShellActions.OpenSettingsUri(url);
                    });
                }

                // Live horizontal progress bar
                float barY = liveRect.Bottom - 13f;
                float barW = cw - 24f;
                using (var trk = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.18f) : new Color4(0f, 0f, 0f, 0.12f)))
                    dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(liveRect.X + 12f, barY, barW, 4f), 2f, 2f), trk);

                float prog = liveEv.GetProgress(now);
                using (var fl = dc.CreateSolidColorBrush(macGreen))
                    dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(liveRect.X + 12f, barY, MathF.Max(6f, barW * prog), 4f), 2f, 2f), fl);

                y += liveH + 10f;
            }

            // 2. Day-grouped timeline of upcoming events
            DateTime? currentGroupDate = null;
            var fr = CultureInfo.GetCultureInfo("fr-FR");
            int idx = 0;

            foreach (var ev in _snapshot.UpcomingEvents)
            {
                if (_snapshot.CurrentEvent == ev) continue;

                DateTime day = ev.StartLocal.Date;
                if (currentGroupDate != day)
                {
                    currentGroupDate = day;
                    string dayLabel = day == now.Date
                        ? "AUJOURD'HUI"
                        : day == now.Date.AddDays(1)
                            ? "DEMAIN"
                            : fr.TextInfo.ToTitleCase(day.ToString("dddd d MMM", fr)).ToUpperInvariant();

                    _dayHeaderFont.TextAlignment = TextAlignment.Leading;
                    dc.DrawText(dayLabel, _dayHeaderFont, new Vortice.Mathematics.Rect(x + 4f, y, cw - 8f, 18f), sBrush);
                    y += 20f;
                }

                var rowRect = new RectangleF(x, y, cw, 44f);
                string hitId = $"ev_{idx++}";
                string targetUrl = ev.MeetingUrl ?? "https://calendar.google.com";
                if (rowRect.Bottom >= top && rowRect.Top <= bottom)
                    _hits.Add((hitId, rowRect, () => { Close(); ShellActions.OpenSettingsUri(targetUrl); }));

                bool hovered = _hoveredId == hitId;
                Color4 rowBg = hovered
                    ? new Color4(macBlue.R, macBlue.G, macBlue.B, dark ? 0.82f : 0.90f)
                    : (dark ? new Color4(1f, 1f, 1f, 0.045f) : new Color4(1f, 1f, 1f, 0.36f));

                using (var rb = dc.CreateSolidColorBrush(rowBg))
                    dc.FillRoundedRectangle(new RoundedRectangle(rowRect, 10f, 10f), rb);

                // Calendar color vertical pill bar
                Color4 barCol = hovered ? new Color4(1f, 1f, 1f, 0.95f) : Direct2DContext.ToColor4(RgbaColor.ParseHex(ev.AccentColorHex));
                using (var bb = dc.CreateSolidColorBrush(barCol))
                    dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(rowRect.X + 8f, rowRect.Y + 8f, 3.2f, rowRect.Height - 16f), 1.6f, 1.6f), bb);

                float rightPad = string.IsNullOrEmpty(ev.MeetingUrl) ? 10f : 68f;
                _eventTitleFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(Truncate(ev.Title, 28), _eventTitleFont,
                    new Vortice.Mathematics.Rect(rowRect.X + 18f, rowRect.Y + 5f, rowRect.Width - 18f - rightPad, 18f),
                    hovered ? whiteBrush : pBrush);

                _subFont.TextAlignment = TextAlignment.Leading;
                string meta = $"{ev.FormatTimeRange()}  ·  {Truncate(ev.CalendarName, 16)}";
                dc.DrawText(meta, _subFont,
                    new Vortice.Mathematics.Rect(rowRect.X + 18f, rowRect.Y + 23f, rowRect.Width - 18f - rightPad, 15f),
                    hovered ? whiteBrush : sBrush);

                if (!string.IsNullOrEmpty(ev.MeetingUrl))
                {
                    var joinPill = new RectangleF(rowRect.Right - 64f, rowRect.Y + 11f, 54f, 22f);
                    using var jbg = dc.CreateSolidColorBrush(hovered ? new Color4(1f, 1f, 1f, 0.22f) : new Color4(macBlue.R, macBlue.G, macBlue.B, 0.20f));
                    using var jtxt = dc.CreateSolidColorBrush(hovered ? new Color4(1f, 1f, 1f, 0.98f) : macBlue);
                    dc.FillRoundedRectangle(new RoundedRectangle(joinPill, 6.5f, 6.5f), jbg);
                    _dayHeaderFont.TextAlignment = TextAlignment.Center;
                    dc.DrawText("Visio", _dayHeaderFont, new Vortice.Mathematics.Rect(joinPill.X, joinPill.Y, joinPill.Width, joinPill.Height), jtxt);
                }

                y += 48f;
            }

            float totalContentH = (y + _scrollOffset) - (top + 4f);
            _maxScroll = MathF.Max(0f, totalContentH - viewH);
            _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);
        }
        finally
        {
            dc.PopAxisAlignedClip();
        }

        if (_maxScroll > 1f)
        {
            float trackH = viewH - 10f;
            float thumbH = MathF.Max(26f, trackH * (viewH / (viewH + _maxScroll)));
            float thumbY = top + 5f + (trackH - thumbH) * (_scrollOffset / _maxScroll);
            using var sb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.22f) : new Color4(0f, 0f, 0f, 0.16f));
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(w - 8f, thumbY, 3.5f, thumbH), 1.75f, 1.75f), sb);
        }
    }

    private void DrawFooter(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 macBlue, Color4 macRed, Color4 hairline)
    {
        float fy = h - FooterH;
        using (var hl = dc.CreateSolidColorBrush(hairline))
            dc.DrawLine(new Vector2(14f, fy), new Vector2(w - 14f, fy), hl, 0.85f);

        using var sBrush = dc.CreateSolidColorBrush(secondary);
        _subFont.TextAlignment = TextAlignment.Leading;

        string syncTxt = _snapshot.HasConfiguredCalendars
            ? (_snapshot.LastSyncedLocal.HasValue
                ? $"{_snapshot.CalendarCount} agenda(s) · sync {_snapshot.LastSyncedLocal.Value:HH:mm}"
                : $"{_snapshot.CalendarCount} agenda(s) connecté(s)")
            : "Google Calendar · Temps réel";

        dc.DrawText(syncTxt, _subFont, new Vortice.Mathematics.Rect(14f, fy + 10f, w - 180f, 24f), sBrush);

        if (_snapshot.HasConfiguredCalendars)
        {
            DrawActionPill(dc, w - 104f, fy + 9f, 90f, 26f, "ftr_disconn", "Déconnecter", dark, macRed, false, () =>
            {
                _provider.RemoveAllCalendars();
                _showAddForm = true;
                _statusMessage = "Calendriers déconnectés.";
                _statusIsError = false;
                Redraw();
            });
            DrawActionPill(dc, w - 184f, fy + 9f, 74f, 26f, "ftr_gcal", "Ouvrir", dark, primary, false, () =>
            {
                Close();
                ShellActions.OpenSettingsUri("https://calendar.google.com");
            });
        }
    }

    private void DrawActionPill(
        ID2D1DeviceContext dc, float x, float y, float w, float h,
        string id, string label, bool dark, Color4 textColor, bool primaryAccent, Action onClick)
    {
        var rect = new RectangleF(x, y, w, h);
        _hits.Add((id, rect, onClick));
        bool hov = _hoveredId == id;

        Color4 bgCol = primaryAccent
            ? new Color4(0.04f, 0.52f, 1.00f, hov ? 0.94f : 0.82f)
            : (dark ? new Color4(1f, 1f, 1f, hov ? 0.14f : 0.08f) : new Color4(0f, 0f, 0f, hov ? 0.12f : 0.06f));

        using (var bg = dc.CreateSolidColorBrush(bgCol))
            dc.FillRoundedRectangle(new RoundedRectangle(rect, 8.5f, 8.5f), bg);

        using var txt = dc.CreateSolidColorBrush(primaryAccent ? new Color4(1f, 1f, 1f, 0.98f) : textColor);
        _btnFont.TextAlignment = TextAlignment.Center;
        dc.DrawText(label, _btnFont, new Vortice.Mathematics.Rect(x, y, w, h), txt);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                    Close();
                return 0;

            case HostWin32.WM_KEYDOWN when (int)wParam == HostWin32.VK_ESCAPE:
                Close();
                return 0;

            case HostWin32.WM_MOUSEWHEEL:
                short delta = (short)((wParam >> 16) & 0xFFFF);
                if (_maxScroll > 0f)
                {
                    _scrollOffset = Math.Clamp(_scrollOffset - (delta > 0 ? 46f : -46f), 0f, _maxScroll);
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
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                if (_hoveredId is not null)
                {
                    var hit = _hits.FirstOrDefault(h => h.Id == _hoveredId);
                    hit.OnClick?.Invoke();
                }
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        string? next = null;
        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            if (_hits[i].Rect.Contains(lx, ly))
            {
                next = _hits[i].Id;
                break;
            }
        }

        if (next != _hoveredId)
        {
            _hoveredId = next;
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
        _dayHeaderFont.Dispose();
        _eventTitleFont.Dispose();
        _subFont.Dispose();
        _btnFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
