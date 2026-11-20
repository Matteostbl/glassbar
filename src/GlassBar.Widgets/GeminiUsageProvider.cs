using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace GlassBar.Widgets;

public sealed record GeminiUsageSnapshot(
    int SessionPercent,
    int WeeklyPercent,
    string SessionSublabel,
    string WeeklySublabel,
    bool IsGeminiActiveNow);

/// <summary>
/// Tracks active Gemini / Antigravity session & weekly usage cleanly in %LocalAppData%\GlassBar\gemini-usage.json.
/// Automatically detects when Antigravity, Gemini, or Google AI Studio is open/active,
/// persists totals across restarts, supports quick mouse-wheel calibration, and opens Google AI Studio usage on click.
/// </summary>
public sealed class GeminiUsageProvider
{
    private sealed class PersistedUsage
    {
        public DateTime SessionWindowStartUtc { get; set; } = DateTime.UtcNow;
        public double SessionActiveMinutes { get; set; } = 0;
        public double SessionBudgetMinutes { get; set; } = 120; // 2h active session window
        public DateTime WeekStartUtc { get; set; } = GetStartOfWeekUtc(DateTime.UtcNow);
        public double WeeklyActiveMinutes { get; set; } = 0;
        public double WeeklyBudgetMinutes { get; set; } = 1200; // 20h active weekly window
        public string UsageDashboardUrl { get; set; } = "https://aistudio.google.com/usage";
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _statePath;
    private PersistedUsage _state;
    private DateTime _lastTickUtc = DateTime.UtcNow;
    private DateTime _lastSaveUtc = DateTime.UtcNow;

    public GeminiUsageSnapshot Current { get; private set; }

    public GeminiUsageProvider()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassBar");
        Directory.CreateDirectory(dir);
        _statePath = Path.Combine(dir, "gemini-usage.json");
        _state = Load();
        Current = BuildSnapshot(isGeminiActive: false);
    }

    public GeminiUsageSnapshot Tick(string? activeWindowTitle, string? activeProcessName, bool anyGeminiWindowOpen)
    {
        DateTime now = DateTime.UtcNow;
        double elapsedMin = Math.Clamp((now - _lastTickUtc).TotalMinutes, 0, 2);
        _lastTickUtc = now;

        // Roll over rolling 5h window if expired
        if ((now - _state.SessionWindowStartUtc).TotalHours >= 5.0)
        {
            _state.SessionWindowStartUtc = now;
            _state.SessionActiveMinutes = 0;
        }

        // Roll over weekly bucket on Monday 00:00 UTC
        DateTime currentWeekStart = GetStartOfWeekUtc(now);
        if (currentWeekStart > _state.WeekStartUtc)
        {
            _state.WeekStartUtc = currentWeekStart;
            _state.WeeklyActiveMinutes = 0;
        }

        bool isForegroundGemini = IsGeminiWindow(activeWindowTitle, activeProcessName);
        if (elapsedMin > 0)
        {
            if (isForegroundGemini)
            {
                _state.SessionActiveMinutes += elapsedMin;
                _state.WeeklyActiveMinutes += elapsedMin;
            }
            else if (anyGeminiWindowOpen)
            {
                // Light background weight when Gemini/Antigravity is open on another monitor
                _state.SessionActiveMinutes += elapsedMin * 0.25;
                _state.WeeklyActiveMinutes += elapsedMin * 0.25;
            }
        }

        if ((now - _lastSaveUtc).TotalSeconds >= 15)
        {
            Save();
            _lastSaveUtc = now;
        }

        Current = BuildSnapshot(isForegroundGemini || anyGeminiWindowOpen);
        return Current;
    }

    /// <summary>
    /// Allows quick +/-% calibration via mouse wheel so the user can align the bar with their real Gemini quota.
    /// </summary>
    public void AdjustSessionPercent(int deltaPercent)
    {
        double deltaMin = (deltaPercent / 100.0) * _state.SessionBudgetMinutes;
        _state.SessionActiveMinutes = Math.Clamp(_state.SessionActiveMinutes + deltaMin, 0, _state.SessionBudgetMinutes);
        _state.WeeklyActiveMinutes = Math.Clamp(_state.WeeklyActiveMinutes + deltaMin, 0, _state.WeeklyBudgetMinutes);
        Save();
        Current = BuildSnapshot(Current.IsGeminiActiveNow);
    }

    public void ResetSession()
    {
        _state.SessionWindowStartUtc = DateTime.UtcNow;
        _state.SessionActiveMinutes = 0;
        Save();
        Current = BuildSnapshot(Current.IsGeminiActiveNow);
    }

    public void OpenDashboard()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _state.UsageDashboardUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private GeminiUsageSnapshot BuildSnapshot(bool isGeminiActive)
    {
        int sessionPct = _state.SessionBudgetMinutes > 0
            ? Math.Clamp((int)Math.Round((_state.SessionActiveMinutes / _state.SessionBudgetMinutes) * 100.0), 0, 100)
            : 0;

        int weeklyPct = _state.WeeklyBudgetMinutes > 0
            ? Math.Clamp((int)Math.Round((_state.WeeklyActiveMinutes / _state.WeeklyBudgetMinutes) * 100.0), 0, 100)
            : 0;

        int sessMin = (int)Math.Round(_state.SessionActiveMinutes);
        string sessionSub = sessMin >= 60
            ? $"{sessMin / 60}h{sessMin % 60:D2}"
            : $"{sessMin}m";

        var fr = CultureInfo.GetCultureInfo("fr-FR");
        DateTime nextReset = _state.WeekStartUtc.AddDays(7).ToLocalTime();
        string weeklySub = fr.TextInfo.ToTitleCase(nextReset.ToString("ddd d", fr)).Replace(".", "");

        return new GeminiUsageSnapshot(sessionPct, weeklyPct, sessionSub, weeklySub, isGeminiActive);
    }

    public static bool IsGeminiWindow(string? title, string? processName)
    {
        if (!string.IsNullOrEmpty(title))
        {
            if (title.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("AI Studio", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("GlassBar", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (!string.IsNullOrEmpty(processName))
        {
            if (processName.Contains("antigravity", StringComparison.OrdinalIgnoreCase) ||
                processName.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static DateTime GetStartOfWeekUtc(DateTime utc)
    {
        int diff = (7 + (utc.DayOfWeek - DayOfWeek.Monday)) % 7;
        return utc.Date.AddDays(-diff);
    }

    private PersistedUsage Load()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var loaded = JsonSerializer.Deserialize<PersistedUsage>(File.ReadAllText(_statePath), JsonOptions);
                if (loaded is not null)
                {
                    if (loaded.SessionBudgetMinutes > 180) loaded.SessionBudgetMinutes = 120;
                    if (loaded.WeeklyBudgetMinutes > 1800) loaded.WeeklyBudgetMinutes = 1200;
                    return loaded;
                }
            }
        }
        catch { }

        var fresh = new PersistedUsage();
        Save(fresh);
        return fresh;
    }

    public void Save() => Save(_state);

    private void Save(PersistedUsage data)
    {
        try
        {
            File.WriteAllText(_statePath, JsonSerializer.Serialize(data, JsonOptions));
        }
        catch { }
    }
}
