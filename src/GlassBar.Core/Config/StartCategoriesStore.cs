using System.Text.Json;

namespace GlassBar.Core.Config;

public sealed class StartCategoryDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsCustom { get; set; }
}

/// <summary>
/// Persists customizable Start Menu category folders (create, rename, reorder, delete,
/// and per-app category overrides) in %LocalAppData%\GlassBar\start-categories.json.
/// </summary>
public sealed class StartCategoriesStore
{
    private sealed class StoreData
    {
        public List<StartCategoryDefinition> Categories { get; set; } = [];
        public Dictionary<string, string> AppCategoryOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly (string Id, string Name)[] DefaultCategories =
    [
        ("browsers", "Navigateurs & IA"),
        ("design", "Création & Design"),
        ("dev", "Développement"),
        ("office", "Bureautique"),
        ("games", "Jeux"),
        ("comm", "Communication"),
        ("media", "Média & Audio"),
        ("system", "Système & Outils")
    ];

    private readonly string _path;
    private StoreData _data = new();

    public IReadOnlyList<StartCategoryDefinition> Categories => _data.Categories;

    public StartCategoriesStore()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlassBar");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "start-categories.json");
        Load();
    }

    public StartCategoryDefinition? AddCategory(string rawName)
    {
        string name = CleanName(rawName);
        if (string.IsNullOrEmpty(name))
            return null;

        if (_data.Categories.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            return null;

        var created = new StartCategoryDefinition
        {
            Id = $"cat_{Guid.NewGuid():N}"[..12],
            Name = name,
            IsCustom = true
        };
        _data.Categories.Add(created);
        Save();
        return created;
    }

    public bool RenameCategory(string categoryId, string rawNewName)
    {
        string name = CleanName(rawNewName);
        if (string.IsNullOrEmpty(name))
            return false;

        var cat = _data.Categories.FirstOrDefault(c => string.Equals(c.Id, categoryId, StringComparison.OrdinalIgnoreCase));
        if (cat is null)
            return false;

        if (_data.Categories.Any(c => !string.Equals(c.Id, categoryId, StringComparison.OrdinalIgnoreCase) &&
                                      string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            return false;

        cat.Name = name;
        Save();
        return true;
    }

    public bool DeleteCategory(string categoryId)
    {
        if (_data.Categories.Count <= 1)
            return false;

        int idx = _data.Categories.FindIndex(c => string.Equals(c.Id, categoryId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            return false;

        _data.Categories.RemoveAt(idx);

        // Remove overrides that pointed to the deleted category
        foreach (string key in _data.AppCategoryOverrides
            .Where(kv => string.Equals(kv.Value, categoryId, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList())
        {
            _data.AppCategoryOverrides.Remove(key);
        }

        Save();
        return true;
    }

    public bool MoveCategory(string categoryId, int delta)
    {
        int idx = _data.Categories.FindIndex(c => string.Equals(c.Id, categoryId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;
        int target = idx + delta;
        if (target < 0 || target >= _data.Categories.Count) return false;

        var item = _data.Categories[idx];
        _data.Categories.RemoveAt(idx);
        _data.Categories.Insert(target, item);
        Save();
        return true;
    }

    public void AssignAppToCategory(string appName, string categoryId)
    {
        if (string.IsNullOrWhiteSpace(appName)) return;
        if (!_data.Categories.Any(c => string.Equals(c.Id, categoryId, StringComparison.OrdinalIgnoreCase)))
            return;

        _data.AppCategoryOverrides[appName.Trim()] = categoryId;
        Save();
    }

    public void ResetDefaults()
    {
        _data = CreateDefaultData();
        Save();
    }

    public string ResolveCategoryIdForApp(string appName, string launchPath)
    {
        if (_data.Categories.Count == 0)
            _data = CreateDefaultData();

        if (!string.IsNullOrWhiteSpace(appName) &&
            _data.AppCategoryOverrides.TryGetValue(appName.Trim(), out string? overrideId) &&
            _data.Categories.Any(c => string.Equals(c.Id, overrideId, StringComparison.OrdinalIgnoreCase)))
        {
            return overrideId;
        }

        string autoId = ClassifyDefaultCategoryId(appName, launchPath);
        if (_data.Categories.Any(c => string.Equals(c.Id, autoId, StringComparison.OrdinalIgnoreCase)))
            return autoId;

        if (_data.Categories.Any(c => string.Equals(c.Id, "system", StringComparison.OrdinalIgnoreCase)))
            return "system";

        return _data.Categories[^1].Id;
    }

    public static string ClassifyDefaultCategoryId(string name, string path)
    {
        string n = $"{name} {path}".ToLowerInvariant();

        if (ContainsAny(n, "brave", "chrome", "edge", "firefox", "opera", "vivaldi", "arc", "comet", "chatgpt", "openai", "claude", "perplexity", "gemini"))
            return "browsers";

        if (ContainsAny(n, "figma", "photoshop", "illustrator", "premiere", "after effects", "indesign", "lightroom", "adobe", "davinci", "blender", "canva", "gimp", "inkscape", "krita", "obs", "affinity", "framer", "capcut", "sketch", "paint"))
            return "design";

        if (ContainsAny(n, "discord", "slack", "whatsapp", "telegram", "teams", "signal", "zoom", "messenger", "skype", "thunderbird", "mail", "courrier"))
            return "comm";

        if (ContainsAny(n, "steam", "curseforge", "epic games", "riot", "valorant", "league", "battle.net", "ubisoft", "ea app", "ea fc", "fc 2", "fc2", "xbox", "minecraft", "twitch", "gog", "launcher", "game"))
            return "games";

        if (ContainsAny(n, "spotify", "vlc", "music", "audio", "audacity", "peace", "voicemeeter", "itunes", "deezer", "tidal", "soundcloud", "plex", "mpv", "lecteur multimédia", "films", "photos"))
            return "media";

        if (ContainsAny(n, "visual studio", "code", "antigravity", "cursor", "rider", "webstorm", "pycharm", "intellij", "github", "git", "terminal", "postman", "docker", "wsl", "powershell", "python", "node", "sdk"))
            return "dev";

        if (ContainsAny(n, "notion", "obsidian", "word", "excel", "powerpoint", "onenote", "outlook", "libreoffice", "acrobat", "pdf", "bloc-notes", "notepad", "calculatrice", "calendrier", "office", "docs"))
            return "office";

        return "system";
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        for (int i = 0; i < needles.Length; i++)
        {
            if (haystack.Contains(needles[i], StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string CleanName(string? raw)
    {
        string s = (raw ?? string.Empty).Trim();
        if (s.Length > 26) s = s[..26].Trim();
        return s;
    }

    private static StoreData CreateDefaultData()
    {
        var data = new StoreData();
        foreach (var (id, name) in DefaultCategories)
            data.Categories.Add(new StartCategoryDefinition { Id = id, Name = name, IsCustom = false });
        return data;
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<StoreData>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null && loaded.Categories.Count > 0)
                {
                    loaded.Categories = loaded.Categories
                        .Where(c => !string.IsNullOrWhiteSpace(c.Id) && !string.IsNullOrWhiteSpace(c.Name))
                        .ToList();
                    loaded.AppCategoryOverrides ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (loaded.Categories.Count > 0)
                    {
                        _data = loaded;
                        return;
                    }
                }
            }
        }
        catch { }

        _data = CreateDefaultData();
        Save();
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_data, JsonOptions));
        }
        catch { }
    }
}
