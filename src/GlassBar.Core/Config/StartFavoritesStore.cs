using System.Text.Json;

namespace GlassBar.Core.Config;

public sealed record StartFavoriteEntry(string Name, string LaunchPath);

/// <summary>
/// Persists the user's favorite Start Menu applications in %LocalAppData%\GlassBar\start-favorites.json.
/// </summary>
public sealed class StartFavoritesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly List<StartFavoriteEntry> _items = [];

    public IReadOnlyList<StartFavoriteEntry> Items => _items;

    public StartFavoritesStore()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassBar");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "start-favorites.json");
        Load();
    }

    public void SeedDefaultsIfEmpty(IEnumerable<StartFavoriteEntry> defaults)
    {
        if (_items.Count > 0 || File.Exists(_path))
            return;

        foreach (var entry in defaults)
        {
            if (!string.IsNullOrWhiteSpace(entry.LaunchPath) &&
                !_items.Any(x => PathEquals(x.LaunchPath, entry.LaunchPath)))
            {
                _items.Add(entry);
            }
        }
        Save();
    }

    public bool IsFavorite(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return _items.Any(x => PathEquals(x.LaunchPath, path));
    }

    public bool ToggleFavorite(string name, string launchPath)
    {
        int idx = _items.FindIndex(x => PathEquals(x.LaunchPath, launchPath));
        if (idx >= 0)
        {
            _items.RemoveAt(idx);
            Save();
            return false;
        }

        _items.Add(new StartFavoriteEntry(name, launchPath));
        Save();
        return true;
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<List<StartFavoriteEntry>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                {
                    _items.Clear();
                    _items.AddRange(loaded.Where(x => !string.IsNullOrWhiteSpace(x.LaunchPath)));
                }
            }
        }
        catch { }
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_items, JsonOptions));
        }
        catch { }
    }

    private static bool PathEquals(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
