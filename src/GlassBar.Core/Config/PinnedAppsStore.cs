using System.Text.Json;

namespace GlassBar.Core.Config;

public sealed record PinnedAppEntry(
    string Name,
    string ExecutablePath,
    string? Arguments = null,
    string? AppUserModelId = null,
    string? IconPath = null);

/// <summary>
/// Persists the user's fixed pinned dock applications in %LocalAppData%\GlassBar\pinned-apps.json.
/// Supports pinning, unpinning, and reordering cleanly.
/// </summary>
public sealed class PinnedAppsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly List<PinnedAppEntry> _items = [];

    public IReadOnlyList<PinnedAppEntry> Items => _items;

    public PinnedAppsStore()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassBar");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "pinned-apps.json");
        Load();
    }

    public bool IsFirstRunEmpty => _items.Count == 0 && !File.Exists(_path);

    public void SeedDefaultsIfNeeded(IEnumerable<PinnedAppEntry> defaults)
    {
        if (_items.Count > 0 || File.Exists(_path))
            return;

        foreach (var entry in defaults)
        {
            if (!_items.Any(x => PathEquals(x.ExecutablePath, entry.ExecutablePath)))
                _items.Add(entry);
        }
        Save();
    }

    public bool IsPinned(string? exePath, string? arguments = null, string? appUserModelId = null)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        return _items.Any(x => EntryMatches(x, exePath, arguments, appUserModelId));
    }

    public bool Pin(PinnedAppEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ExecutablePath)) return false;
        if (IsPinned(entry.ExecutablePath, entry.Arguments, entry.AppUserModelId)) return false;
        _items.Add(entry);
        Save();
        return true;
    }

    public bool Unpin(string exePath, string? arguments = null, string? appUserModelId = null)
    {
        int idx = _items.FindIndex(x => EntryMatches(x, exePath, arguments, appUserModelId));
        if (idx < 0) return false;
        _items.RemoveAt(idx);
        Save();
        return true;
    }

    public bool Move(string exePath, int delta, string? arguments = null, string? appUserModelId = null)
    {
        int idx = _items.FindIndex(x => EntryMatches(x, exePath, arguments, appUserModelId));
        if (idx < 0) return false;
        int next = Math.Clamp(idx + delta, 0, _items.Count - 1);
        return MoveTo(idx, next);
    }

    public bool MoveTo(int fromIndex, int toIndex)
    {
        if (fromIndex < 0 || fromIndex >= _items.Count) return false;
        toIndex = Math.Clamp(toIndex, 0, _items.Count - 1);
        if (fromIndex == toIndex) return false;

        var item = _items[fromIndex];
        _items.RemoveAt(fromIndex);
        _items.Insert(toIndex, item);
        Save();
        return true;
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<List<PinnedAppEntry>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                {
                    _items.Clear();
                    _items.AddRange(loaded.Where(x => !string.IsNullOrWhiteSpace(x.ExecutablePath)));
                }
            }
        }
        catch { }
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_items, JsonOptions));
        }
        catch { }
    }

    public static bool PathEquals(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static bool EntryMatches(PinnedAppEntry entry, string? exePath, string? arguments, string? appUserModelId)
    {
        if (!PathEquals(entry.ExecutablePath, exePath))
            return false;

        if (!string.IsNullOrWhiteSpace(entry.AppUserModelId) || !string.IsNullOrWhiteSpace(appUserModelId))
        {
            if (!string.IsNullOrWhiteSpace(entry.AppUserModelId) && !string.IsNullOrWhiteSpace(appUserModelId))
                return string.Equals(entry.AppUserModelId.Trim(), appUserModelId.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        string a = entry.Arguments?.Trim() ?? string.Empty;
        string b = arguments?.Trim() ?? string.Empty;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
