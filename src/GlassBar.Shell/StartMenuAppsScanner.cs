using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace GlassBar.Shell;

public sealed record StartMenuAppItem(string Name, string LaunchPath);

public sealed record ResolvedAppTarget(string ExecutablePath, string? Arguments, string? IconPath);

/// <summary>
/// Scans installed Windows Start Menu shortcuts (.lnk / .url / .exe) across user and machine directories,
/// filtering out noise (uninstallers, manuals, help links) and returning a clean, deduplicated alphabetical catalog.
/// </summary>
public static class StartMenuAppsScanner
{
    // Windows system/admin/accessibility subfolders that clutter the Applications grid
    // (the useful system tools remain instantly accessible via Search and the Système tab)
    private static readonly string[] ExcludedFolders =
    [
        "Accessibility",
        "Accessories",
        "Administrative Tools",
        "Maintenance",
        "System Tools",
        "Windows Accessories",
        "Windows Administrative Tools",
        "Windows Ease of Access",
        "Windows PowerShell",
        "Windows System",
        "SDK"
    ];

    private static readonly string[] ExcludedExactNames =
    [
        "Administrative Tools",
        "File Explorer",
        "Benchmark",
        "Samples",
        "Run",
        "Control Panel",
        "Command Prompt",
        "Task Manager"
    ];

    private static readonly string[] ExcludedTerms =
    [
        "uninstall", "désinstaller", "desinstaller", "remove ", "readme", "lisez-moi",
        "license", "licence", "manual", "documentation", "release notes", "changelog",
        "website", "homepage", "page d'accueil", "web pages", "visit ", "help ", "aide ",
        "report a bug", "error reporter", "command prompt", "updater", "mise à jour",
        "mises à jour", "app recovery", "setup -", "reference", "tutorial", "pydoc",
        "config file", "a propos de ", "à propos de ", "configurer ", "install additional tools",
        "device selector", "idle ("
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
                    if (IsInExcludedFolder(root, file))
                        continue;

                    string name = Path.GetFileNameWithoutExtension(file).Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    if (ExcludedExactNames.Any(ex => string.Equals(name, ex, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    string lower = name.ToLowerInvariant();
                    if (ExcludedTerms.Any(lower.Contains))
                        continue;

                    if (!byName.ContainsKey(name))
                        byName[name] = new StartMenuAppItem(name, file);
                }
            }
            catch { }
        }

        // Keep the most useful everyday built-in Windows apps & system settings tools in the Apps list
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        TryAddBuiltin(byName, "Explorateur de fichiers", Path.Combine(winDir, "explorer.exe"));
        TryAddBuiltin(byName, "Bloc-notes", Path.Combine(sysDir, "notepad.exe"));
        TryAddBuiltin(byName, "Calculatrice", Path.Combine(sysDir, "calc.exe"));
        TryAddBuiltin(byName, "Panneau de configuration", Path.Combine(sysDir, "control.exe"));
        TryAddBuiltin(byName, "Gestionnaire des tâches", Path.Combine(sysDir, "Taskmgr.exe"));
        if (!byName.ContainsKey("Paramètres"))
            byName["Paramètres"] = new StartMenuAppItem("Paramètres", "ms-settings:");

        var list = byName.Values
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _cache = list;
        _cacheTimeUtc = DateTime.UtcNow;
        return list;
    }

    private static bool IsInExcludedFolder(string root, string filePath)
    {
        string rel = Path.GetRelativePath(root, filePath);
        string? dir = Path.GetDirectoryName(rel);
        if (string.IsNullOrWhiteSpace(dir))
            return false;

        string[] segments = dir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (ExcludedFolders.Any(ex => string.Equals(seg, ex, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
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

    public static void LaunchAsAdmin(StartMenuAppItem app)
    {
        try
        {
            var resolved = ResolveLaunchTarget(app.LaunchPath);
            var psi = new ProcessStartInfo
            {
                FileName = resolved.ExecutablePath,
                Arguments = resolved.Arguments ?? string.Empty,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
        }
        catch { }
    }

    public static void OpenFileLocation(StartMenuAppItem app)
    {
        try
        {
            var resolved = ResolveLaunchTarget(app.LaunchPath);
            string target = File.Exists(resolved.ExecutablePath) ? resolved.ExecutablePath : app.LaunchPath;
            if (!File.Exists(target))
                return;

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{target}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void ShowPropertiesDialog(StartMenuAppItem app)
    {
        try
        {
            var resolved = ResolveLaunchTarget(app.LaunchPath);
            string target = File.Exists(resolved.ExecutablePath) ? resolved.ExecutablePath : app.LaunchPath;
            if (!File.Exists(target))
                return;

            var info = new SHELLEXECUTEINFOW
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFOW>(),
                fMask = SEE_MASK_INVOKEIDLIST,
                lpVerb = "properties",
                lpFile = target,
                nShow = SW_SHOW
            };
            ShellExecuteExW(ref info);
        }
        catch { }
    }

    public static ResolvedAppTarget ResolveLaunchTarget(string launchPath)
    {
        if (string.IsNullOrWhiteSpace(launchPath))
            return new ResolvedAppTarget(launchPath, null, null);

        if (!launchPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(launchPath))
            return new ResolvedAppTarget(launchPath, null, null);

        try
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                ((IPersistFile)link).Load(launchPath, 0);

                var pathBuf = new StringBuilder(1024);
                link.GetPath(pathBuf, pathBuf.Capacity, 0, 0);
                string targetPath = pathBuf.ToString().Trim();

                var argsBuf = new StringBuilder(1024);
                link.GetArguments(argsBuf, argsBuf.Capacity);
                string args = argsBuf.ToString().Trim();

                var iconBuf = new StringBuilder(1024);
                link.GetIconLocation(iconBuf, iconBuf.Capacity, out _);
                string iconLoc = iconBuf.ToString().Trim();
                string? icoPath = !string.IsNullOrWhiteSpace(iconLoc) &&
                                  iconLoc.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) &&
                                  File.Exists(iconLoc)
                    ? iconLoc
                    : null;

                if (!string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath))
                {
                    // For Squirrel wrappers (e.g. Update.exe --processStart Discord.exe), keep the .lnk
                    // unless an explicit .ico was resolved, so the dock shows the real app icon cleanly.
                    if (Path.GetFileName(targetPath).Equals("Update.exe", StringComparison.OrdinalIgnoreCase) && icoPath is null)
                        return new ResolvedAppTarget(launchPath, null, null);

                    return new ResolvedAppTarget(
                        targetPath,
                        string.IsNullOrWhiteSpace(args) ? null : args,
                        icoPath);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
        catch { }

        return new ResolvedAppTarget(launchPath, null, null);
    }

    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const int SW_SHOW = 5;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFOW
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor;
        public nint hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW lpExecInfo);

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, nint pfd, uint fFlags);
        void GetIDList(out nint ppidl);
        void SetIDList(nint pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(nint hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
