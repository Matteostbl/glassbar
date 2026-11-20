using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GlassBar.Shell;

public sealed record BackgroundAppItem(string Name, string ExecutablePath, int ProcessId, nint MainHwnd, nint IconHandle);

/// <summary>
/// Discovers real running background / system-tray desktop applications (Discord, Steam, Spotify, NVIDIA, OBS, OneDrive, etc.)
/// without hooking explorer.exe, so GlassBar can display them inside a Liquid Glass background-apps flyout.
/// </summary>
public sealed class BackgroundAppsScanner : IDisposable
{
    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "svchost", "csrss", "smss", "wininit", "winlogon", "services", "lsass",
        "dwm", "conhost", "fontdrvhost", "sihost", "taskhostw", "ctfmon", "dllhost", "rundll32",
        "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost",
        "RuntimeBroker", "ApplicationFrameHost", "SystemSettings", "WidgetService", "Widgets",
        "GlassBar.Host", "GlassBar.Watchdog", "msedgewebview2", "crashpad_handler", "audiodg",
        "WmiPrvSE", "spoolsv", "SecurityHealthSystray", "SecurityHealthService", "SearchIndexer",
        "PhoneExperienceHost", "CrossDeviceResume", "LockApp", "MoUsoCoreWorker", "TiWorker"
    };

    private readonly Dictionary<string, nint> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<BackgroundAppItem> ScanBackgroundApps(HashSet<uint> visibleTaskbarPids)
    {
        var found = new Dictionary<string, BackgroundAppItem>(StringComparer.OrdinalIgnoreCase);

        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                if (proc.SessionId == 0) continue; // Ignore Windows system services
                string name = proc.ProcessName;
                if (IgnoredProcesses.Contains(name)) continue;
                if (visibleTaskbarPids.Contains((uint)proc.Id)) continue;
                if (found.ContainsKey(name)) continue;

                string? exePath = null;
                try { exePath = proc.MainModule?.FileName; } catch { continue; }
                if (string.IsNullOrEmpty(exePath)) continue;

                // Keep user-installed apps (Program Files, AppData, etc.), skip raw Windows\System32 internals
                if (exePath.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Prefer processes that own a window or tray presence (MainWindowHandle or known desktop apps)
                string displayName = GetFriendlyName(exePath, name);
                nint icon = GetOrExtractExeIcon(exePath);
                if (icon == 0) continue;

                found[name] = new BackgroundAppItem(displayName, exePath, proc.Id, proc.MainWindowHandle, icon);
            }
            catch
            {
                // Access denied on elevated / protected processes
            }
            finally
            {
                proc.Dispose();
            }
        }

        return found.Values
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(16)
            .ToList();
    }

    public static void LaunchOrFocus(BackgroundAppItem app)
    {
        try
        {
            if (app.MainHwnd != 0 && NativeWin32.IsWindow(app.MainHwnd))
            {
                NativeWin32.ShowWindow(app.MainHwnd, NativeWin32.SW_RESTORE);
                NativeWin32.SetForegroundWindow(app.MainHwnd);
                return;
            }

            // Re-launching single-instance tray apps (Discord, Steam, Spotify, etc.) brings their window up cleanly
            Process.Start(new ProcessStartInfo
            {
                FileName = app.ExecutablePath,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static string GetFriendlyName(string exePath, string fallback)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(fvi.ProductName) && fvi.ProductName.Length <= 26)
                return fvi.ProductName.Trim();
            if (!string.IsNullOrWhiteSpace(fvi.FileDescription) && fvi.FileDescription.Length <= 26)
                return fvi.FileDescription.Trim();
        }
        catch { }
        return fallback;
    }

    private nint GetOrExtractExeIcon(string exePath)
    {
        if (_iconCache.TryGetValue(exePath, out nint cached))
            return cached;

        var shfi = new NativeWin32.SHFILEINFOW();
        nint res = NativeWin32.SHGetFileInfoW(
            exePath, 0, ref shfi, (uint)Marshal.SizeOf<NativeWin32.SHFILEINFOW>(),
            NativeWin32.SHGFI_ICON | NativeWin32.SHGFI_LARGEICON);

        if (res != 0 && shfi.hIcon != 0)
        {
            _iconCache[exePath] = shfi.hIcon;
            return shfi.hIcon;
        }
        return 0;
    }

    public void Dispose()
    {
        foreach (nint icon in _iconCache.Values)
            if (icon != 0) NativeWin32.DestroyIcon(icon);
        _iconCache.Clear();
    }
}
