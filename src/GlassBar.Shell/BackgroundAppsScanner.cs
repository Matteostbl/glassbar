using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GlassBar.Shell;

public sealed record BackgroundAppItem(
    string Name,
    string ProcessName,
    string ExecutablePath,
    int ProcessId,
    nint MainHwnd,
    nint IconHandle);

/// <summary>
/// Discovers real Windows 11 system-tray / background applications cleanly without hooking explorer.exe:
/// 1) Cross-references Windows' own HKCU\Control Panel\NotifyIconSettings registry (exact tray apps, including elevated ones
///    like NVIDIA, LittleBigMouse, MSI Center, Riot Vanguard, Windows Security, Steam, Discord, f.lux, Handy, etc.)
///    against currently running user-session processes.
/// 2) Falls back to genuine non-helper user apps running in background without a taskbar window.
/// </summary>
public sealed class BackgroundAppsScanner : IDisposable
{
    private static readonly Dictionary<string, string> KnownFolderPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{6D809377-6AF0-444B-8957-A3773F02200E}"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        ["{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ["{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}"] = Environment.GetFolderPath(Environment.SpecialFolder.System),
        ["{F38BF404-1D43-42F2-9305-67DE0B28FC23}"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        ["{905E63B6-C1BF-494E-B29C-65B732D3D21A}"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        ["{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ["{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    };

    private static readonly HashSet<string> AlwaysIgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "svchost", "csrss", "smss", "wininit", "winlogon", "services", "lsass",
        "dwm", "conhost", "fontdrvhost", "sihost", "taskhostw", "ctfmon", "dllhost", "rundll32",
        "SearchHost", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost",
        "RuntimeBroker", "ApplicationFrameHost", "SystemSettings", "WidgetService", "Widgets",
        "GlassBar.Host", "GlassBar.Watchdog", "lumabar", "msedgewebview2", "crashpad_handler", "audiodg",
        "WmiPrvSE", "spoolsv", "SecurityHealthService", "SearchIndexer", "Taskmgr",
        "PhoneExperienceHost", "CrossDeviceResume", "LockApp", "MoUsoCoreWorker", "TiWorker",
        "GameInputRawInputProxy", "GameInputRedistService", "RiotClientCrashHandler",
        "steamwebhelper", "language_server", "XboxService", "SnippingTool"
    };

    // Normal desktop browsers / IDEs that might appear once in NotifyIconSettings from a transient toast
    // but are NOT permanent tray apps when already open on the taskbar.
    private static readonly HashSet<string> NonTrayDesktopApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Antigravity", "Code", "Cursor", "devenv", "rider64", "idea64",
        "brave", "chrome", "msedge", "firefox", "opera", "vivaldi", "arc", "zen",
        "WindowsTerminal", "cmd", "powershell", "pwsh", "notepad", "Figma"
    };

    private static readonly Dictionary<string, string> FriendlyOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SecurityHealthSystray"] = "Sécurité Windows",
        ["vgtray"] = "Riot Vanguard",
        ["flux"] = "f.lux",
        ["DCv2"] = "MSI Center",
        ["RiotClientServices"] = "Riot Client",
        ["Riot Client"] = "Riot Client",
        ["NVDisplay.Container"] = "Paramètres NVIDIA",
        ["nvcontainer"] = "Paramètres NVIDIA",
        ["NVIDIA Share"] = "NVIDIA App",
        ["NVIDIA Overlay"] = "NVIDIA Overlay",
        ["LittleBigMouse.Ui.Avalonia"] = "LittleBigMouse",
        ["steam"] = "Steam",
        ["Discord"] = "Discord",
        ["handy"] = "Handy",
        ["OneDrive"] = "OneDrive",
        ["Spotify"] = "Spotify",
        ["obs64"] = "OBS Studio",
        ["RazerAppEngine"] = "Razer Synapse",
        ["Synapse3"] = "Razer Synapse",
        ["Peace"] = "Peace Equalizer",
        ["parsecd"] = "Parsec",
        ["stremio"] = "Stremio",
        ["slack"] = "Slack",
        ["Zoom"] = "Zoom",
        ["Medal"] = "Medal"
    };

    private sealed record TrayRegistryEntry(string ExecutablePath, string? InitialTooltip);

    private readonly Dictionary<string, nint> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<BackgroundAppItem> ScanBackgroundApps(
        HashSet<uint> visibleTaskbarPids,
        HashSet<string>? visibleTaskbarProcessNames = null)
    {
        var trayRegistry = ReadWindowsNotifyIconRegistry();
        var foundByDisplayName = new Dictionary<string, BackgroundAppItem>(StringComparer.OrdinalIgnoreCase);

        // Snapshot running user-session processes grouped by ProcessName so multi-process apps
        // (Discord, Steam, Riot, etc.) resolve to their primary process with MainWindowHandle if present.
        var runningByProcName = new Dictionary<string, (int Pid, nint Hwnd, string? ExePath)>(StringComparer.OrdinalIgnoreCase);

        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                if (proc.SessionId == 0) continue;
                string procName = proc.ProcessName;
                if (string.IsNullOrWhiteSpace(procName) || AlwaysIgnoredProcesses.Contains(procName))
                    continue;

                nint hwnd = 0;
                try { hwnd = proc.MainWindowHandle; } catch { }

                string? exePath = null;
                try { exePath = proc.MainModule?.FileName; } catch { }

                if (!runningByProcName.TryGetValue(procName, out var existing))
                {
                    runningByProcName[procName] = (proc.Id, hwnd, exePath);
                }
                else
                {
                    // Prefer the instance that owns a real window or has a readable exePath
                    bool betterHwnd = existing.Hwnd == 0 && hwnd != 0;
                    bool betterPath = string.IsNullOrEmpty(existing.ExePath) && !string.IsNullOrEmpty(exePath);
                    if (betterHwnd || betterPath)
                    {
                        runningByProcName[procName] = (
                            betterHwnd ? proc.Id : existing.Pid,
                            hwnd != 0 ? hwnd : existing.Hwnd,
                            !string.IsNullOrEmpty(exePath) ? exePath : existing.ExePath);
                    }
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        // Pass 1: Real Windows 11 System Tray apps from HKCU\Control Panel\NotifyIconSettings
        foreach (var (procName, info) in runningByProcName)
        {
            if (!trayRegistry.TryGetValue(procName, out var regEntry))
                continue;

            // Skip browsers / editors that are normal desktop apps
            if (NonTrayDesktopApps.Contains(procName))
                continue;

            string? exePath = !string.IsNullOrEmpty(info.ExePath) ? info.ExePath : regEntry.ExecutablePath;
            if (string.IsNullOrWhiteSpace(exePath))
                continue;

            string displayName = ResolveCleanDisplayName(procName, exePath, regEntry.InitialTooltip);
            if (foundByDisplayName.ContainsKey(displayName))
                continue;

            nint icon = GetOrExtractExeIcon(exePath);
            if (icon == 0)
                continue;

            foundByDisplayName[displayName] = new BackgroundAppItem(
                displayName, procName, exePath, info.Pid, info.Hwnd, icon);
        }

        // Pass 2: Fallback for newly installed user background apps not yet cached in NotifyIconSettings
        // (only genuine user-folder apps that own a hidden/tray window, never services/crashpad/helpers)
        foreach (var (procName, info) in runningByProcName)
        {
            if (trayRegistry.ContainsKey(procName) || NonTrayDesktopApps.Contains(procName))
                continue;
            if (visibleTaskbarPids.Contains((uint)info.Pid))
                continue;
            if (visibleTaskbarProcessNames is not null && visibleTaskbarProcessNames.Contains(procName))
                continue;
            if (IsLikelyHelperProcess(procName))
                continue;
            if (string.IsNullOrEmpty(info.ExePath) ||
                info.ExePath.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase))
                continue;

            // Only include in fallback if it has a real window handle (i.e. minimized/tray GUI app, not a headless daemon)
            if (info.Hwnd == 0)
                continue;

            string displayName = ResolveCleanDisplayName(procName, info.ExePath, null);
            if (foundByDisplayName.ContainsKey(displayName))
                continue;

            nint icon = GetOrExtractExeIcon(info.ExePath);
            if (icon == 0)
                continue;

            foundByDisplayName[displayName] = new BackgroundAppItem(
                displayName, procName, info.ExePath, info.Pid, info.Hwnd, icon);
        }

        return foundByDisplayName.Values
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(25)
            .ToList();
    }

    public static void LaunchOrFocus(BackgroundAppItem app)
    {
        try
        {
            // 1. Check direct handle first
            if (app.MainHwnd != 0 && NativeWin32.IsWindow(app.MainHwnd))
            {
                NativeWin32.ShowWindow(app.MainHwnd, NativeWin32.SW_RESTORE);
                NativeWin32.SetForegroundWindow(app.MainHwnd);
                return;
            }

            // 2. Check all processes sharing this process name for an active/hidden main window
            foreach (var p in Process.GetProcessesByName(app.ProcessName))
            {
                try
                {
                    if (p.MainWindowHandle != 0 && NativeWin32.IsWindow(p.MainWindowHandle))
                    {
                        NativeWin32.ShowWindow(p.MainWindowHandle, NativeWin32.SW_RESTORE);
                        NativeWin32.SetForegroundWindow(p.MainWindowHandle);
                        return;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            // 3. Special case: RiotClientServices -> focus Riot Client UI if running
            if (app.ProcessName.Equals("RiotClientServices", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var p in Process.GetProcessesByName("Riot Client"))
                {
                    try
                    {
                        if (p.MainWindowHandle != 0 && NativeWin32.IsWindow(p.MainWindowHandle))
                        {
                            NativeWin32.ShowWindow(p.MainWindowHandle, NativeWin32.SW_RESTORE);
                            NativeWin32.SetForegroundWindow(p.MainWindowHandle);
                            return;
                        }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }

            // 4. Special cases: UWP / headless container tray apps whose UI lives in a dedicated app/URI
            if (app.ProcessName.Equals("SecurityHealthSystray", StringComparison.OrdinalIgnoreCase))
            {
                OpenUri("windowsdefender:");
                return;
            }
            if (app.ProcessName.Equals("NVDisplay.Container", StringComparison.OrdinalIgnoreCase) ||
                app.ProcessName.Equals("nvcontainer", StringComparison.OrdinalIgnoreCase))
            {
                OpenNvidiaControlPanel();
                return;
            }
            if (app.ProcessName.Equals("NVIDIA Share", StringComparison.OrdinalIgnoreCase) ||
                app.ProcessName.Equals("NVIDIA Overlay", StringComparison.OrdinalIgnoreCase))
            {
                OpenNvidiaApp();
                return;
            }
            if (app.ProcessName.Equals("DCv2", StringComparison.OrdinalIgnoreCase))
            {
                OpenShellApp("9426MICRO-STARINTERNATION.MSICenter_kzh8wxbdkxb8p!App");
                return;
            }
            if (app.ProcessName.Equals("RazerAppEngine", StringComparison.OrdinalIgnoreCase) ||
                app.ProcessName.Equals("Synapse3", StringComparison.OrdinalIgnoreCase))
            {
                OpenShellApp("Razer.Synapse.4");
                return;
            }

            // 5. Re-launching single-instance tray apps (Discord, Steam, f.lux, Handy, Spotify, etc.) brings up their UI cleanly
            if (!string.IsNullOrWhiteSpace(app.ExecutablePath) && File.Exists(app.ExecutablePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = app.ExecutablePath,
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    public static void OpenNvidiaControlPanel()
    {
        try
        {
            string classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "Control Panel Client", "nvcplui.exe");
            if (File.Exists(classic))
            {
                Process.Start(new ProcessStartInfo { FileName = classic, UseShellExecute = true });
                return;
            }

            // Modern Windows 11 DCH NVIDIA Control Panel (Microsoft Store app)
            OpenShellApp("NVIDIACorp.NVIDIAControlPanel_56jybvy8sckqj!NVIDIACorp.NVIDIAControlPanel");
        }
        catch { }
    }

    public static void OpenNvidiaApp()
    {
        try
        {
            string nvAppExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVIDIA App", "CEF", "NVIDIA App.exe");
            if (File.Exists(nvAppExe))
            {
                Process.Start(new ProcessStartInfo { FileName = nvAppExe, UseShellExecute = true });
                return;
            }

            OpenShellApp("com.nvidia.nvapp");
        }
        catch { }
    }

    public static void OpenShellApp(string appUserModelId)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{appUserModelId}",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void OpenUri(string uriOrCommand)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uriOrCommand,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void LaunchAsAdmin(BackgroundAppItem app)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(app.ExecutablePath) || !File.Exists(app.ExecutablePath))
                return;

            Process.Start(new ProcessStartInfo
            {
                FileName = app.ExecutablePath,
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch { }
    }

    public static void ShowProperties(BackgroundAppItem app)
    {
        if (string.IsNullOrWhiteSpace(app.ExecutablePath) || !File.Exists(app.ExecutablePath))
            return;

        StartMenuAppsScanner.ShowPropertiesDialog(new StartMenuAppItem(app.Name, app.ExecutablePath));
    }

    public static void RestartApp(BackgroundAppItem app)
    {
        string exe = app.ExecutablePath;
        QuitApp(app);
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(750);
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = true
                });
            }
            catch { }
        });
    }

    public static void OpenFileLocation(BackgroundAppItem app)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(app.ExecutablePath) && File.Exists(app.ExecutablePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{app.ExecutablePath}\"",
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    public static void QuitApp(BackgroundAppItem app)
    {
        try
        {
            var procs = Process.GetProcessesByName(app.ProcessName);
            foreach (var p in procs)
            {
                try
                {
                    if (p.SessionId == 0) continue;
                    if (!p.CloseMainWindow())
                        p.Kill(entireProcessTree: false);
                    else if (!p.WaitForExit(450))
                        p.Kill(entireProcessTree: false);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
    }

    private static Dictionary<string, TrayRegistryEntry> ReadWindowsNotifyIconRegistry()
    {
        var result = new Dictionary<string, TrayRegistryEntry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using RegistryKey? root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root is null) return result;

            foreach (string subName in root.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? sub = root.OpenSubKey(subName);
                    if (sub is null) continue;

                    string? rawExe = sub.GetValue("ExecutablePath") as string;
                    if (string.IsNullOrWhiteSpace(rawExe)) continue;

                    string resolvedExe = ResolveKnownFolderPath(rawExe);
                    string procName = Path.GetFileNameWithoutExtension(resolvedExe);
                    if (string.IsNullOrWhiteSpace(procName) || AlwaysIgnoredProcesses.Contains(procName))
                        continue;

                    string? tooltip = sub.GetValue("InitialTooltip") as string;
                    if (string.IsNullOrWhiteSpace(tooltip))
                        tooltip = null;

                    if (!result.TryGetValue(procName, out var existing))
                    {
                        result[procName] = new TrayRegistryEntry(resolvedExe, tooltip);
                    }
                    else
                    {
                        bool newExists = File.Exists(resolvedExe);
                        bool oldExists = File.Exists(existing.ExecutablePath);
                        bool betterTooltip = existing.InitialTooltip is null && tooltip is not null;
                        if ((newExists && !oldExists) || (newExists == oldExists && betterTooltip))
                        {
                            result[procName] = new TrayRegistryEntry(
                                newExists ? resolvedExe : existing.ExecutablePath,
                                tooltip ?? existing.InitialTooltip);
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return result;
    }

    private static string ResolveKnownFolderPath(string rawPath)
    {
        foreach (var (guid, folder) in KnownFolderPrefixes)
        {
            if (!string.IsNullOrEmpty(folder) && rawPath.StartsWith(guid, StringComparison.OrdinalIgnoreCase))
                return folder + rawPath[guid.Length..];
        }
        return rawPath;
    }

    private static bool IsLikelyHelperProcess(string procName)
    {
        return procName.Contains("helper", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("service", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("crash", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("proxy", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("updater", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("broker", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("daemon", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("server", StringComparison.OrdinalIgnoreCase) ||
               procName.Contains("webview", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveCleanDisplayName(string procName, string exePath, string? initialTooltip)
    {
        if (FriendlyOverrides.TryGetValue(procName, out string? mapped))
            return mapped;

        if (!string.IsNullOrWhiteSpace(initialTooltip))
        {
            string cleaned = CleanTooltip(initialTooltip);
            if (!string.IsNullOrWhiteSpace(cleaned) && cleaned.Length <= 32)
                return cleaned;
        }

        try
        {
            if (File.Exists(exePath))
            {
                var fvi = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(fvi.ProductName) && fvi.ProductName.Length <= 30)
                    return fvi.ProductName.Trim();
                if (!string.IsNullOrWhiteSpace(fvi.FileDescription) && fvi.FileDescription.Length <= 30)
                    return fvi.FileDescription.Trim();
            }
        }
        catch { }

        return procName;
    }

    private static string CleanTooltip(string raw)
    {
        string s = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        // Trim dynamic status suffixes ("Steam - Synchronisation" -> "Steam", "Zoom – Non connecté." -> "Zoom")
        int dashIdx = s.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 2) s = s[..dashIdx].Trim();
        int enDashIdx = s.IndexOf(" – ", StringComparison.Ordinal);
        if (enDashIdx > 2) s = s[..enDashIdx].Trim();
        int nbspDashIdx = s.IndexOf("\u00A0– ", StringComparison.Ordinal);
        if (nbspDashIdx > 2) s = s[..nbspDashIdx].Trim();

        // Strip trailing version numbers like "Handy v0.8.3" -> "Handy"
        s = Regex.Replace(s, @"\s+v?\d+(\.\d+)+.*$", string.Empty, RegexOptions.IgnoreCase).Trim();
        return s;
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
