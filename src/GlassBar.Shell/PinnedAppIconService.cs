using System.Diagnostics;
using System.Runtime.InteropServices;
using GlassBar.Core.Config;
using GlassBar.Core.Models;

namespace GlassBar.Shell;

/// <summary>
/// Manages launching pinned apps, extracting crisp high-res icons by executable path,
/// seeding sensible default pinned apps from the machine, and picking .exe/.lnk via native Win32 dialog.
/// </summary>
public sealed class PinnedAppIconService : IDisposable
{
    private readonly Dictionary<string, nint> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public int lStructSize;
        public nint hwndOwner;
        public nint hInstance;
        public string lpstrFilter;
        public nint lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public nint lpstrFile;
        public int nMaxFile;
        public nint lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public nint lCustData;
        public nint lpfnHook;
        public string? lpTemplateName;
        public nint pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    public nint GetIconForPath(string exePath, string? customIconPath = null)
    {
        string cacheKey = !string.IsNullOrWhiteSpace(customIconPath) && File.Exists(customIconPath)
            ? $"custom:{customIconPath}"
            : exePath;

        if (string.IsNullOrWhiteSpace(cacheKey)) return 0;
        if (_iconCache.TryGetValue(cacheKey, out nint cached)) return cached;

        // If a versioned Squirrel (Discord\app-1.0.xxxx) or MSIX WindowsApps (OpenAI.Codex_26.xxxx) path
        // was replaced by an auto-update, resolve automatically to the current installed version!
        string resolvedPath = exePath;
        if (!string.IsNullOrWhiteSpace(resolvedPath) && !File.Exists(resolvedPath))
        {
            string? fallback = TryResolveUpdatedWindowsAppsExe(resolvedPath)
                               ?? TryResolveUpdatedSquirrelExe(resolvedPath);
            if (!string.IsNullOrEmpty(fallback))
                resolvedPath = fallback;
        }

        nint hIcon = HighResIconExtractor.ExtractBestIcon(resolvedPath, customIconPath, desiredSize: 256);
        if (hIcon != 0)
        {
            _iconCache[cacheKey] = hIcon;
            return hIcon;
        }

        return 0;
    }

    private static string? TryResolveUpdatedWindowsAppsExe(string stalePath)
    {
        try
        {
            const string marker = @"\WindowsApps\";
            int idx = stalePath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            string after = stalePath[(idx + marker.Length)..];
            int slash = after.IndexOf('\\');
            if (slash <= 0 || slash + 1 >= after.Length) return null;

            string oldPkgFolder = after[..slash];        // e.g. OpenAI.Codex_26.1120.6357.0_x64__2p2nqsd0c76g0
            string relPath = after[(slash + 1)..];       // e.g. app\ChatGPT.exe

            int firstUnderscore = oldPkgFolder.IndexOf('_');
            int lastUnderscore = oldPkgFolder.LastIndexOf('_');
            if (firstUnderscore <= 0 || lastUnderscore <= firstUnderscore + 1) return null;

            string pkgName = oldPkgFolder[..firstUnderscore];
            string publisherId = oldPkgFolder[(lastUnderscore + 1)..];
            if (string.IsNullOrWhiteSpace(pkgName) || string.IsNullOrWhiteSpace(publisherId)) return null;

            string familyName = $"{pkgName}_{publisherId}";

            uint count = 0;
            uint bufLen = 0;
            int rc = FindPackagesByPackageFamily(familyName, PACKAGE_FILTER_HEAD, ref count, null, ref bufLen, null, null);
            if (rc != ERROR_INSUFFICIENT_BUFFER || count == 0 || bufLen == 0)
                return null;

            var fullNamePtrs = new nint[count];
            var buffer = new char[bufLen];
            rc = FindPackagesByPackageFamily(familyName, PACKAGE_FILTER_HEAD, ref count, fullNamePtrs, ref bufLen, buffer, null);
            if (rc != 0 || count == 0)
                return null;

            for (int i = 0; i < count; i++)
            {
                string? fullName = Marshal.PtrToStringUni(fullNamePtrs[i]);
                if (string.IsNullOrWhiteSpace(fullName)) continue;

                uint pathLen = 0;
                if (GetPackagePathByFullName(fullName, ref pathLen, null) == ERROR_INSUFFICIENT_BUFFER && pathLen > 0)
                {
                    var pathBuf = new char[pathLen];
                    if (GetPackagePathByFullName(fullName, ref pathLen, pathBuf) == 0)
                    {
                        string installDir = new string(pathBuf).TrimEnd('\0');
                        string candidate = Path.Combine(installDir, relPath);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                }
            }
        }
        catch { }

        return null;
    }

    private const uint PACKAGE_FILTER_HEAD = 0x00000010;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int FindPackagesByPackageFamily(
        string packageFamilyName,
        uint packageFilters,
        ref uint count,
        [Out] nint[]? packageFullNames,
        ref uint bufferLength,
        [Out] char[]? buffer,
        [Out] uint[]? packageProperties);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagePathByFullName(
        string packageFullName,
        ref uint pathLength,
        [Out] char[]? path);

    private static string? TryResolveUpdatedSquirrelExe(string stalePath)
    {
        try
        {
            string fileName = Path.GetFileName(stalePath);
            string? verDir = Path.GetDirectoryName(stalePath);
            string? appRoot = verDir is not null ? Path.GetDirectoryName(verDir) : null;
            if (string.IsNullOrWhiteSpace(appRoot) || !Directory.Exists(appRoot))
                return null;

            string? latest = Directory.EnumerateDirectories(appRoot, "app-*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => Path.Combine(d, fileName))
                .FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(latest))
                return latest;

            string siblingIco = Path.Combine(appRoot, "app.ico");
            return File.Exists(siblingIco) ? siblingIco : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Launch(string exePath, string? arguments = null)
    {
        try
        {
            // Support Microsoft Store / MSIX packaged apps cleanly via shell:AppsFolder\<AUMID>
            if (!string.IsNullOrWhiteSpace(arguments) &&
                arguments.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = arguments,
                    UseShellExecute = true
                });
                return;
            }

            string launchExe = exePath;
            if (!string.IsNullOrWhiteSpace(launchExe) && !File.Exists(launchExe))
            {
                string? updated = TryResolveUpdatedWindowsAppsExe(launchExe)
                                  ?? TryResolveUpdatedSquirrelExe(launchExe);
                if (!string.IsNullOrEmpty(updated) && updated.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    launchExe = updated;
            }
            if (Path.GetFileName(launchExe).Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase))
            {
                string? dir = Path.GetDirectoryName(launchExe);
                for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(dir); depth++)
                {
                    string steamExe = Path.Combine(dir, "steam.exe");
                    if (File.Exists(steamExe))
                    {
                        launchExe = steamExe;
                        break;
                    }
                    dir = Path.GetDirectoryName(dir);
                }
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = launchExe,
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static List<PinnedAppEntry> DiscoverInitialPins(IReadOnlyList<TrackedWindow> currentlyOpen)
    {
        var list = new List<PinnedAppEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string name, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            if (seen.Add(path))
                list.Add(new PinnedAppEntry(name, path));
        }

        // Always start with Windows File Explorer
        TryAdd("Explorateur", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));

        // Seed from the user's actual currently open main apps so their favorite apps are immediately pinned!
        foreach (var win in currentlyOpen)
        {
            if (list.Count >= 6) break;
            if (string.IsNullOrWhiteSpace(win.ExecutablePath)) continue;
            if (win.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) continue;

            string friendly = GetFriendlyAppName(win.ExecutablePath, win.ProcessName);
            TryAdd(friendly, win.ExecutablePath);
        }

        return list;
    }

    public static string GetFriendlyAppName(string exePath, string fallback)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(fvi.ProductName) && fvi.ProductName.Length <= 24)
                return fvi.ProductName.Trim();
            if (!string.IsNullOrWhiteSpace(fvi.FileDescription) && fvi.FileDescription.Length <= 24)
                return fvi.FileDescription.Trim();
        }
        catch { }
        return string.IsNullOrWhiteSpace(fallback) ? Path.GetFileNameWithoutExtension(exePath) : fallback;
    }

    public static PinnedAppEntry? BrowseForApplication(nint ownerHwnd)
    {
        const int maxChars = 1024;
        nint fileBuf = Marshal.AllocHGlobal(maxChars * 2);
        try
        {
            Marshal.WriteInt16(fileBuf, 0);
            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = "Applications (*.exe;*.lnk)\0*.exe;*.lnk\0Tous les fichiers (*.*)\0*.*\0\0",
                lpstrFile = fileBuf,
                nMaxFile = maxChars,
                lpstrTitle = "Épingler une application dans GlassBar",
                Flags = 0x00080000 | 0x00001000 | 0x00000800 // OFN_EXPLORER | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST
            };

            if (GetOpenFileNameW(ref ofn))
            {
                string? path = Marshal.PtrToStringUni(fileBuf);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    string name = GetFriendlyAppName(path, Path.GetFileNameWithoutExtension(path));
                    return new PinnedAppEntry(name, path);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuf);
        }

        return null;
    }

    public void Dispose()
    {
        foreach (nint icon in _iconCache.Values)
            if (icon != 0) NativeWin32.DestroyIcon(icon);
        _iconCache.Clear();
    }
}
