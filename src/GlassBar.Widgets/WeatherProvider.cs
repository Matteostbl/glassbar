using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace GlassBar.Widgets;

public enum WeatherCondition
{
    ClearDay,
    ClearNight,
    PartlyCloudy,
    Cloudy,
    Fog,
    Rain,
    Snow,
    Storm
}

public sealed record WeatherSnapshot(
    bool HasData,
    int TemperatureC,
    WeatherCondition Condition,
    string City,
    string Description);

/// <summary>
/// Real-time local weather provider using free, zero-API-key Open-Meteo + automatic IP geolocation.
/// Caches last known location &amp; weather locally in %LocalAppData%\GlassBar\weather-cache.json
/// for instant startup rendering and refreshes asynchronously every 15 minutes.
/// </summary>
public sealed class WeatherProvider : IDisposable
{
    private sealed record WeatherCacheDto(
        double Latitude,
        double Longitude,
        string City,
        int TemperatureC,
        int WeatherCode,
        bool IsDay,
        DateTime UpdatedUtc);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string _cachePath;
    private double? _lat;
    private double? _lon;
    private string _city = string.Empty;
    private bool _disposed;

    public event Action? WeatherChanged;

    public WeatherSnapshot Current { get; private set; } = new(false, 0, WeatherCondition.PartlyCloudy, string.Empty, string.Empty);

    public WeatherProvider()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassBar");
        Directory.CreateDirectory(dir);
        _cachePath = Path.Combine(dir, "weather-cache.json");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("GlassBar/1.0");
        LoadCache();
    }

    public async Task RefreshAsync()
    {
        if (_disposed) return;

        try
        {
            if (_lat is null || _lon is null)
                await ResolveLocationAsync();

            if (_lat is null || _lon is null || _disposed)
                return;

            string latStr = _lat.Value.ToString("0.####", CultureInfo.InvariantCulture);
            string lonStr = _lon.Value.ToString("0.####", CultureInfo.InvariantCulture);
            string url = $"https://api.open-meteo.com/v1/forecast?latitude={latStr}&longitude={lonStr}&current=temperature_2m,weather_code,is_day&timezone=auto";

            using var resp = await _http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return;

            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("current", out var cur))
                return;

            double tempRaw = cur.TryGetProperty("temperature_2m", out var tEl) ? tEl.GetDouble() : 0;
            int wmo = cur.TryGetProperty("weather_code", out var cEl) ? cEl.GetInt32() : 0;
            bool isDay = !cur.TryGetProperty("is_day", out var dEl) || dEl.GetInt32() != 0;

            int tempC = (int)Math.Round(tempRaw, MidpointRounding.AwayFromZero);
            var (cond, desc) = MapWmoCode(wmo, isDay);

            Current = new WeatherSnapshot(true, tempC, cond, _city, desc);
            SaveCache(new WeatherCacheDto(_lat.Value, _lon.Value, _city, tempC, wmo, isDay, DateTime.UtcNow));
            WeatherChanged?.Invoke();
        }
        catch
        {
            // Keep cached weather silently if offline
        }
    }

    private async Task ResolveLocationAsync()
    {
        // Primary: ipwho.is (HTTPS, fast, zero key)
        try
        {
            string json = await _http.GetStringAsync("https://ipwho.is/");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool ok = !root.TryGetProperty("success", out var sEl) || sEl.GetBoolean();
            if (ok &&
                root.TryGetProperty("latitude", out var latEl) &&
                root.TryGetProperty("longitude", out var lonEl))
            {
                _lat = latEl.GetDouble();
                _lon = lonEl.GetDouble();
                _city = root.TryGetProperty("city", out var cityEl) ? (cityEl.GetString() ?? string.Empty) : string.Empty;
                return;
            }
        }
        catch { }

        // Fallback: ip-api.com
        try
        {
            string json = await _http.GetStringAsync("http://ip-api.com/json/?fields=status,city,lat,lon");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var st) && st.GetString() == "success" &&
                root.TryGetProperty("lat", out var latEl) &&
                root.TryGetProperty("lon", out var lonEl))
            {
                _lat = latEl.GetDouble();
                _lon = lonEl.GetDouble();
                _city = root.TryGetProperty("city", out var cityEl) ? (cityEl.GetString() ?? string.Empty) : string.Empty;
            }
        }
        catch { }
    }

    private static (WeatherCondition Condition, string Description) MapWmoCode(int wmo, bool isDay) => wmo switch
    {
        0 => (isDay ? WeatherCondition.ClearDay : WeatherCondition.ClearNight, isDay ? "Ensoleillé" : "Ciel dégagé"),
        1 or 2 => (WeatherCondition.PartlyCloudy, "Éclaircies"),
        3 => (WeatherCondition.Cloudy, "Nuageux"),
        45 or 48 => (WeatherCondition.Fog, "Brouillard"),
        >= 51 and <= 67 => (WeatherCondition.Rain, "Pluie"),
        >= 71 and <= 77 => (WeatherCondition.Snow, "Neige"),
        >= 80 and <= 82 => (WeatherCondition.Rain, "Averses"),
        85 or 86 => (WeatherCondition.Snow, "Averses de neige"),
        >= 95 and <= 99 => (WeatherCondition.Storm, "Orage"),
        _ => (WeatherCondition.PartlyCloudy, "Variable")
    };

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            var dto = JsonSerializer.Deserialize<WeatherCacheDto>(File.ReadAllText(_cachePath), JsonOptions);
            if (dto is null) return;

            _lat = dto.Latitude;
            _lon = dto.Longitude;
            _city = dto.City ?? string.Empty;

            if ((DateTime.UtcNow - dto.UpdatedUtc).TotalHours < 12)
            {
                var (cond, desc) = MapWmoCode(dto.WeatherCode, dto.IsDay);
                Current = new WeatherSnapshot(true, dto.TemperatureC, cond, _city, desc);
            }
        }
        catch { }
    }

    private void SaveCache(WeatherCacheDto dto)
    {
        try
        {
            File.WriteAllText(_cachePath, JsonSerializer.Serialize(dto, JsonOptions));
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
