using System.Globalization;
using GlassBar.Widgets;

namespace GlassBar.Host;

internal enum GlassNotificationKind
{
    Calendar,
    AppUnread,
    System
}

/// <summary>
/// Unified macOS-style notification item rendered both in floating top-right banners
/// (GlassNotificationToast) and in the macOS Notification Center drawer.
/// </summary>
internal sealed class GlassNotificationItem
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public GlassNotificationKind Kind { get; init; }
    public string AppName { get; init; } = "GlassBar";
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public string AccentColorHex { get; init; } = "#FF0A84FF";
    public DateTime TimestampLocal { get; init; } = DateTime.Now;
    public CalendarEventItem? CalendarEvent { get; init; }
    public nint AppIconHandle { get; init; }
    public string? ExecutablePath { get; init; }
    public nint TargetHwnd { get; init; }
    public string? ActionLabel { get; init; }
    public string? ActionUrl { get; init; }
    public Action? OnActivate { get; init; }

    public string FormatRelativeTime(DateTime now)
    {
        if (Kind == GlassNotificationKind.Calendar && CalendarEvent is not null)
        {
            int minsLeft = (int)Math.Ceiling((CalendarEvent.StartLocal - now).TotalMinutes);
            if (minsLeft > 1 && minsLeft <= 60)
                return $"dans {minsLeft} min";
            if (minsLeft == 1)
                return "dans 1 min";
            if (minsLeft <= 0 && (now - CalendarEvent.StartLocal).TotalMinutes < 10)
                return "maintenant";
        }

        var elapsed = now - TimestampLocal;
        if (elapsed.TotalSeconds < 45)
            return "maintenant";
        if (elapsed.TotalMinutes < 60)
            return $"il y a {(int)elapsed.TotalMinutes} min";
        if (elapsed.TotalHours < 24 && TimestampLocal.Date == now.Date)
            return TimestampLocal.ToString("HH:mm", CultureInfo.GetCultureInfo("fr-FR"));
        return TimestampLocal.ToString("dd MMM", CultureInfo.GetCultureInfo("fr-FR"));
    }

    public static GlassNotificationItem FromCalendarEvent(CalendarEventItem ev, bool isPreview = false)
    {
        string body = string.IsNullOrWhiteSpace(ev.Location)
            ? ev.FormatTimeRange()
            : $"{ev.FormatTimeRange()} · {ev.Location}";

        return new GlassNotificationItem
        {
            Kind = GlassNotificationKind.Calendar,
            AppName = isPreview ? "Calendrier" : (string.IsNullOrWhiteSpace(ev.CalendarName) ? "Calendrier" : ev.CalendarName),
            Title = ev.Title,
            Subtitle = string.IsNullOrWhiteSpace(ev.CalendarName) ? "Agenda" : ev.CalendarName,
            Body = body,
            AccentColorHex = string.IsNullOrWhiteSpace(ev.AccentColorHex) ? "#FFFF453A" : ev.AccentColorHex,
            TimestampLocal = DateTime.Now,
            CalendarEvent = ev,
            ActionLabel = !string.IsNullOrWhiteSpace(ev.MeetingUrl) ? "Rejoindre" : "Ouvrir",
            ActionUrl = !string.IsNullOrWhiteSpace(ev.MeetingUrl) ? ev.MeetingUrl : "https://calendar.google.com"
        };
    }
}
