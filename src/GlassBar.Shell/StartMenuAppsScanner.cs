using System.Diagnostics;

namespace GlassBar.Shell;

public sealed record StartMenuAppItem(string Name, string LaunchPath);

/// <summary>
/// Scans installed Windows Start Menu shortcuts (.lnk / .url / .exe) across user and machine directories,
/// filtering out noise (uninstallers, manuals, help links) and returning a clean, deduplicated alphabetical catalog.
/// </summary>
public static class StartMenuAppsScanner
{
    private static readonly string[] ExcludedTerms =
    [
        "uninstall", "désinstaller", "desinstaller", "remove ", "readme", "lisez-moi",
        "license", "licence", "manual", "documentation", "release notes", "changelog",
        "website", "homepage", "visit ", "help ", "aide ", "report a bug", "command prompt"
    ];

    private static IReadOnlyList<StartMenuAppItem>? _cache;
    private static DateTime _cacheTimeUtc = DateTime.MinValue;

    public static IReadOnlyList<StartMenuAppItem> GetInstalledApps(bool forceRefresh = false)
    {
        if (!forceRefresh && _cache is not null && (DateTime.UtcNow - _cacheTimeUtc).TotalMinutes < 5)
            return _cache;

        var byName = new Dictionary<string, StartMenuAppItem>(StringComparer.OrdinalIgnoreCase);

        string[] roots =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
        ];

        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;

            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(file).Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string lower = name.ToLowerInvariant();
                    if (ExcludedTerms.Any(lower.Contains))
                        continue;

                    if (!byName.ContainsKey(name))
                        byName[name] = new StartMenuAppItem(name, file);
                }
            }
            catch { }
        }

        // Always ensure essential built-in Windows apps are easy to reach
        TryAddBuiltin(byName, "Explorateur de fichiers", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
        TryAddBuiltin(byName, "Bloc-notes", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe"));
        TryAddBuiltin(byName, "Calculatrice", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "calc.exe"));
        TryAddBuiltin(byName, "Gestionnaire des tâches", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "taskmgr.exe"));

        var list = byName.Values
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _cache = list;
        _cacheTimeUtc = DateTime.UtcNow;
        return list;
    }

    private static void TryAddBuiltin(Dictionary<string, StartMenuAppItem> map, string name, string exePath)
    {
        if (File.Exists(exePath) && !map.ContainsKey(name))
            map[name] = new StartMenuAppItem(name, exePath);
    }

    public static void Launch(StartMenuAppItem app)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = app.LaunchPath,
                UseShellExecute = true
            });
        }
        catch { }
    }
}
