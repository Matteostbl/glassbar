using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace GlassBar.Widgets;

public sealed record CalendarSourceConfig(string Name, string IcsUrl, string AccentColorHex = "#FFF59E0B");

public sealed record CalendarEventItem(
    string Title,
    string CalendarName,
    string AccentColorHex,
    DateTime StartLocal,
    DateTime EndLocal,
    bool IsAllDay,
    string? MeetingUrl = null,
    string? Location = null)
{
    public bool IsHappeningNow(DateTime now) => !IsAllDay && StartLocal <= now && EndLocal > now;

    public bool IsImminent(DateTime now)
    {
        if (IsAllDay || StartLocal <= now) return false;
        return (StartLocal - now).TotalMinutes <= 15.0;
    }

    public float GetProgress(DateTime now)
    {
        if (!IsHappeningNow(now)) return 0f;
        double total = (EndLocal - StartLocal).TotalSeconds;
        if (total <= 1.0) return 0f;
        return (float)Math.Clamp((now - StartLocal).TotalSeconds / total, 0.0, 1.0);
    }

    public string FormatTimeRange()
    {
        if (IsAllDay) return "Journée";
        return $"{StartLocal:HH:mm} – {EndLocal:HH:mm}";
    }

    public string FormatSubtitle(DateTime now)
    {
        if (IsAllDay)
        {
            if (StartLocal.Date == now.Date) return "Aujourd'hui · Journée";
            if (StartLocal.Date == now.Date.AddDays(1)) return "Demain · Journée";
            var fr = CultureInfo.GetCultureInfo("fr-FR");
            return $"{fr.TextInfo.ToTitleCase(StartLocal.ToString("ddd d MMM", fr))} · Journée";
        }

        string timeStr = StartLocal.ToString("HH:mm");
        if (StartLocal <= now && EndLocal > now)
        {
            int leftMin = Math.Max(1, (int)Math.Ceiling((EndLocal - now).TotalMinutes));
            return $"En cours · {leftMin} min";
        }

        TimeSpan until = StartLocal - now;
        if (until.TotalMinutes < 60)
        {
            int m = Math.Max(1, (int)Math.Ceiling(until.TotalMinutes));
            return $"Dans {m} min · {timeStr}";
        }

        if (StartLocal.Date == now.Date)
        {
            int h = (int)until.TotalHours;
            int m = until.Minutes;
            return m > 0 ? $"Dans {h}h{m:D2} · {timeStr}" : $"Dans {h}h · {timeStr}";
        }

        if (StartLocal.Date == now.Date.AddDays(1))
            return $"Demain · {timeStr}";

        var frCulture = CultureInfo.GetCultureInfo("fr-FR");
        string day = frCulture.TextInfo.ToTitleCase(StartLocal.ToString("ddd d", frCulture)).Replace(".", "");
        return $"{day} · {timeStr}";
    }
}

public sealed record CalendarSnapshot(
    bool HasConfiguredCalendars,
    int CalendarCount,
    CalendarEventItem? NextEvent,
    IReadOnlyList<CalendarEventItem> UpcomingEvents,
    string? LastError,
    CalendarEventItem? CurrentEvent = null,
    DateTime? LastSyncedLocal = null);

/// <summary>
/// Synchronizes multiple Google Calendars cleanly via their official private iCal (.ics) URLs.
/// Zero OAuth client secrets or expiring tokens required. Refreshes asynchronously in the background.
/// Persists sources in %LocalAppData%\GlassBar\google-calendars.json.
/// </summary>
public sealed class GoogleCalendarProvider : IDisposable
{
    private static readonly string[] Palette =
    [
        "#FFF59E0B", // Amber
        "#FF38BDF8", // Sky Blue
        "#FFA855F7", // Purple
        "#FF22C55E", // Emerald
        "#FFF43F5E"  // Rose
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly string _configPath;
    private readonly List<CalendarSourceConfig> _sources = [];
    private readonly object _syncLock = new();
    private bool _disposed;

    public event Action? CalendarChanged;

    public CalendarSnapshot Current { get; private set; } = new(false, 0, null, [], null);

    public IReadOnlyList<CalendarSourceConfig> Sources
    {
        get { lock (_syncLock) return _sources.ToList(); }
    }

    public GoogleCalendarProvider()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassBar");
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "google-calendars.json");
        LoadSources();
        Current = new CalendarSnapshot(_sources.Count > 0, _sources.Count, null, [], null);
    }

    public async Task<(bool Ok, string Message)> AddCalendarUrlAsync(string rawUrl, string? customName = null)
    {
        string url = rawUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return (false, "URL invalide (copie l'adresse iCal .ics depuis Google Calendar).");
        }

        // Validate it actually returns an iCalendar payload
        string content;
        try
        {
            content = await _http.GetStringAsync(uri);
        }
        catch (Exception ex)
        {
            return (false, $"Impossible de charger le calendrier ({ex.Message}).");
        }

        if (!content.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
            return (false, "Ce lien ne contient pas un fichier iCalendar (.ics) valide.");

        string detectedName = customName ?? ExtractCalendarName(content) ?? $"Google Calendar {_sources.Count + 1}";

        lock (_syncLock)
        {
            if (!_sources.Any(s => string.Equals(s.IcsUrl, url, StringComparison.OrdinalIgnoreCase)))
            {
                string color = Palette[_sources.Count % Palette.Length];
                _sources.Add(new CalendarSourceConfig(detectedName, url, color));
                SaveSources();
            }
        }

        await RefreshAsync();
        return (true, $"Calendrier « {detectedName} » synchronisé !");
    }

    private List<CalendarEventItem> _cachedEvents = [];
    private DateTime? _lastSyncedLocal;
    private string? _lastError;

    public CalendarSnapshot GetLiveSnapshot(DateTime now)
    {
        int count;
        List<CalendarEventItem> events;
        DateTime? synced;
        string? err;
        lock (_syncLock)
        {
            count = _sources.Count;
            events = _cachedEvents;
            synced = _lastSyncedLocal;
            err = _lastError;
        }

        if (count == 0)
            return new CalendarSnapshot(false, 0, null, [], null, null, synced);

        var upcoming = events
            .Where(e => e.EndLocal > now || (e.IsAllDay && e.StartLocal.Date >= now.Date))
            .OrderBy(e => e.StartLocal)
            .ThenBy(e => e.IsAllDay ? 1 : 0)
            .Take(24)
            .ToList();

        CalendarEventItem? current = upcoming.FirstOrDefault(e => e.IsHappeningNow(now));
        CalendarEventItem? next = current ?? upcoming.FirstOrDefault(e => !e.IsAllDay) ?? upcoming.FirstOrDefault();

        return new CalendarSnapshot(true, count, next, upcoming, err, current, synced);
    }

    public void RemoveAllCalendars()
    {
        lock (_syncLock)
        {
            _sources.Clear();
            _cachedEvents = [];
            _lastSyncedLocal = null;
            _lastError = null;
            SaveSources();
        }
        Current = new CalendarSnapshot(false, 0, null, [], null);
        CalendarChanged?.Invoke();
    }

    public async Task RefreshAsync()
    {
        if (_disposed) return;

        List<CalendarSourceConfig> snapshotSources;
        lock (_syncLock)
            snapshotSources = _sources.ToList();

        if (snapshotSources.Count == 0)
        {
            Current = new CalendarSnapshot(false, 0, null, [], null);
            CalendarChanged?.Invoke();
            return;
        }

        DateTime now = DateTime.Now;
        DateTime windowEnd = now.AddDays(14);
        var allEvents = new List<CalendarEventItem>();
        string? lastError = null;

        foreach (var src in snapshotSources)
        {
            try
            {
                string ics = await _http.GetStringAsync(src.IcsUrl);
                var parsed = ParseIcsEvents(ics, src.Name, src.AccentColorHex, now, windowEnd);
                allEvents.AddRange(parsed);
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        lock (_syncLock)
        {
            _cachedEvents = allEvents;
            _lastSyncedLocal = DateTime.Now;
            _lastError = lastError;
        }

        Current = GetLiveSnapshot(DateTime.Now);
        CalendarChanged?.Invoke();
    }

    private static string? ExtractCalendarName(string ics)
    {
        foreach (string line in UnfoldLines(ics))
        {
            if (line.StartsWith("X-WR-CALNAME:", StringComparison.OrdinalIgnoreCase))
            {
                string name = UnescapeIcsText(line["X-WR-CALNAME:".Length..].Trim());
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
            if (line.StartsWith("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
                break;
        }
        return null;
    }

    private static List<CalendarEventItem> ParseIcsEvents(
        string ics, string calName, string accentHex, DateTime now, DateTime windowEnd)
    {
        var results = new List<CalendarEventItem>();
        bool inEvent = false;
        string summary = string.Empty;
        string? location = null;
        string? meetingUrl = null;
        DateTime? dtStart = null;
        DateTime? dtEnd = null;
        bool isAllDay = false;
        string? rrule = null;
        var exDates = new HashSet<DateTime>();

        foreach (string line in UnfoldLines(ics))
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                summary = string.Empty;
                location = null;
                meetingUrl = null;
                dtStart = null;
                dtEnd = null;
                isAllDay = false;
                rrule = null;
                exDates.Clear();
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (inEvent && dtStart.HasValue && !string.IsNullOrWhiteSpace(summary))
                {
                    DateTime start = dtStart.Value;
                    DateTime end = dtEnd ?? (isAllDay ? start.AddDays(1) : start.AddHours(1));
                    TimeSpan duration = end > start ? end - start : TimeSpan.FromHours(1);

                    if (string.IsNullOrWhiteSpace(rrule))
                    {
                        if (end > now && start <= windowEnd)
                            results.Add(new CalendarEventItem(summary, calName, accentHex, start, end, isAllDay, meetingUrl, location));
                    }
                    else
                    {
                        ExpandRecurringEvent(summary, calName, accentHex, start, duration, isAllDay, meetingUrl, location, rrule, exDates, now, windowEnd, results);
                    }
                }
                inEvent = false;
                continue;
            }

            if (!inEvent) continue;

            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string keyPart = line[..colon];
            string valuePart = line[(colon + 1)..];
            string propName = keyPart.Split(';')[0].ToUpperInvariant();

            switch (propName)
            {
                case "SUMMARY":
                    summary = UnescapeIcsText(valuePart);
                    break;
                case "LOCATION":
                    location = UnescapeIcsText(valuePart);
                    meetingUrl ??= TryExtractMeetingUrl(location);
                    break;
                case "X-GOOGLE-CONFERENCE":
                case "URL":
                    meetingUrl ??= TryExtractMeetingUrl(UnescapeIcsText(valuePart));
                    break;
                case "DESCRIPTION":
                    meetingUrl ??= TryExtractMeetingUrl(UnescapeIcsText(valuePart));
                    break;
                case "DTSTART":
                    if (TryParseIcsDate(keyPart, valuePart, out DateTime s, out bool allDay))
                    {
                        dtStart = s;
                        isAllDay = allDay;
                    }
                    break;
                case "DTEND":
                    if (TryParseIcsDate(keyPart, valuePart, out DateTime e, out _))
                        dtEnd = e;
                    break;
                case "RRULE":
                    rrule = valuePart;
                    break;
                case "EXDATE":
                    foreach (string part in valuePart.Split(','))
                    {
                        if (TryParseIcsDate(keyPart, part, out DateTime ex, out _))
                            exDates.Add(ex.Date);
                    }
                    break;
            }
        }

        return results;
    }

    private static string? TryExtractMeetingUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string[] hosts = ["https://meet.google.com/", "https://zoom.us/", "https://us0", "https://teams.microsoft.com/", "https://discord.gg/"];
        foreach (string h in hosts)
        {
            int idx = text.IndexOf(h, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            int end = idx;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not '<' and not '>' and not '"' and not '\'' and not ')')
                end++;
            string candidate = text[idx..end].TrimEnd('.', ',', ';');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out _))
                return candidate;
        }
        return null;
    }

    private static void ExpandRecurringEvent(
        string summary, string calName, string accentHex,
        DateTime start, TimeSpan duration, bool isAllDay,
        string? meetingUrl, string? location,
        string rrule, HashSet<DateTime> exDates,
        DateTime now, DateTime windowEnd,
        List<CalendarEventItem> results)
    {
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string kv in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            if (eq > 0) parts[kv[..eq]] = kv[(eq + 1)..];
        }

        if (!parts.TryGetValue("FREQ", out string? freq)) return;
        int interval = parts.TryGetValue("INTERVAL", out string? ivStr) && int.TryParse(ivStr, out int iv) && iv > 0 ? iv : 1;
        int maxCount = parts.TryGetValue("COUNT", out string? cStr) && int.TryParse(cStr, out int c) && c > 0 ? c : int.MaxValue;
        DateTime until = windowEnd;
        if (parts.TryGetValue("UNTIL", out string? uStr) && TryParseIcsDate("UNTIL", uStr, out DateTime parsedUntil, out _))
            until = parsedUntil < windowEnd ? parsedUntil : windowEnd;

        HashSet<DayOfWeek>? byDays = null;
        if (parts.TryGetValue("BYDAY", out string? byDayStr))
        {
            byDays = [];
            foreach (string tok in byDayStr.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string code = tok.Length >= 2 ? tok[^2..] : tok;
                DayOfWeek? dow = code.ToUpperInvariant() switch
                {
                    "MO" => DayOfWeek.Monday,
                    "TU" => DayOfWeek.Tuesday,
                    "WE" => DayOfWeek.Wednesday,
                    "TH" => DayOfWeek.Thursday,
                    "FR" => DayOfWeek.Friday,
                    "SA" => DayOfWeek.Saturday,
                    "SU" => DayOfWeek.Sunday,
                    _ => null
                };
                if (dow.HasValue) byDays.Add(dow.Value);
            }
        }

        DateTime cur = start;
        int occurrences = 0;

        // Fast-forward old recurring events close to today
        if (freq.Equals("DAILY", StringComparison.OrdinalIgnoreCase) && cur < now.AddDays(-2) && maxCount == int.MaxValue)
        {
            int skip = (int)((now.AddDays(-2) - cur).TotalDays / interval);
            if (skip > 0) cur = cur.AddDays(skip * interval);
        }
        else if (freq.Equals("WEEKLY", StringComparison.OrdinalIgnoreCase) && cur < now.AddDays(-14) && maxCount == int.MaxValue)
        {
            int skipWeeks = (int)((now.AddDays(-14) - cur).TotalDays / (7 * interval));
            if (skipWeeks > 0) cur = cur.AddDays(skipWeeks * 7 * interval);
        }

        int safety = 0;
        while (cur <= until && occurrences < maxCount && safety++ < 2500)
        {
            if (freq.Equals("WEEKLY", StringComparison.OrdinalIgnoreCase) && byDays is not null && byDays.Count > 0)
            {
                DateTime weekBase = cur.Date.AddDays(-(((int)cur.DayOfWeek + 6) % 7));
                for (int d = 0; d < 7; d++)
                {
                    DateTime candidate = weekBase.AddDays(d).Add(start.TimeOfDay);
                    if (candidate < start || candidate > until) continue;
                    if (!byDays.Contains(candidate.DayOfWeek)) continue;

                    occurrences++;
                    if (occurrences > maxCount) break;
                    DateTime candEnd = candidate + duration;
                    if (!exDates.Contains(candidate.Date) && candEnd > now && candidate <= windowEnd)
                        results.Add(new CalendarEventItem(summary, calName, accentHex, candidate, candEnd, isAllDay, meetingUrl, location));
                }
                cur = cur.AddDays(7 * interval);
            }
            else
            {
                occurrences++;
                DateTime curEnd = cur + duration;
                if (!exDates.Contains(cur.Date) && curEnd > now && cur <= windowEnd)
                    results.Add(new CalendarEventItem(summary, calName, accentHex, cur, curEnd, isAllDay, meetingUrl, location));

                cur = freq.ToUpperInvariant() switch
                {
                    "DAILY" => cur.AddDays(interval),
                    "WEEKLY" => cur.AddDays(7 * interval),
                    "MONTHLY" => cur.AddMonths(interval),
                    "YEARLY" => cur.AddYears(interval),
                    _ => until.AddDays(1)
                };
            }
        }
    }

    private static bool TryParseIcsDate(string keyPart, string rawValue, out DateTime localDateTime, out bool isAllDay)
    {
        localDateTime = default;
        isAllDay = false;
        string val = rawValue.Trim();

        // All-day date: YYYYMMDD
        if (val.Length == 8 && DateTime.TryParseExact(val, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d))
        {
            localDateTime = d;
            isAllDay = true;
            return true;
        }

        // UTC timestamp: YYYYMMDDTHHMMSSZ
        if (val.EndsWith('Z') && DateTime.TryParseExact(val, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime utc))
        {
            localDateTime = utc.ToLocalTime();
            return true;
        }

        // Local or TZID timestamp: YYYYMMDDTHHMMSS
        if (DateTime.TryParseExact(val, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime loc))
        {
            localDateTime = DateTime.SpecifyKind(loc, DateTimeKind.Local);
            return true;
        }

        return false;
    }

    private static IEnumerable<string> UnfoldLines(string ics)
    {
        using var reader = new StringReader(ics);
        var current = new StringBuilder();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                current.Append(line.AsSpan(1));
            }
            else
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
                current.Append(line);
            }
        }
        if (current.Length > 0)
            yield return current.ToString();
    }

    private static string UnescapeIcsText(string s) =>
        s.Replace(@"\,", ",").Replace(@"\;", ";").Replace(@"\n", " ").Replace(@"\N", " ").Replace(@"\\", @"\").Trim();

    private void LoadSources()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var loaded = JsonSerializer.Deserialize<List<CalendarSourceConfig>>(File.ReadAllText(_configPath), JsonOptions);
                if (loaded is not null)
                {
                    _sources.Clear();
                    _sources.AddRange(loaded);
                }
            }
        }
        catch { }
    }

    private void SaveSources()
    {
        try
        {
            File.WriteAllText(_configPath, JsonSerializer.Serialize(_sources, JsonOptions));
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}
