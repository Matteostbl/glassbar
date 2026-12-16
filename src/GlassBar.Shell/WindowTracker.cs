using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using GlassBar.Core.Models;

namespace GlassBar.Shell;

public readonly record struct AppBadgeInfo(int UnreadCount, bool HasUnreadBadge);

public sealed class WindowTracker : IDisposable
{
    private static readonly HashSet<string> BadgeAppProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord", "discordptb", "discordcanary", "vesktop",
        "slack",
        "teams", "ms-teams",
        "whatsapp", "whatsapp.root",
        "telegram", "ayugram",
        "signal", "messenger",
        "outlook", "olk", "hxoutlook", "thunderbird",
        "zoom", "beeper", "element", "mattermost", "skype"
    };

    private static readonly Regex LeadingCountRegex = new(@"^\s*[\(\[](\d{1,4})\+?[\)\]]\s", RegexOptions.Compiled);
    private static readonly Regex TrailingCountRegex = new(@"\s\((\d{1,4})\+?\)(\s*[-–|]\s*(Slack|Discord|Teams|WhatsApp|Telegram))?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InlineUnreadRegex = new(@"\b(\d{1,4})\s+(?:new\s+items?|nouveaux?\s+éléments?|unread|non\s+lus?|mentions?)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly List<nint> _hooks = [];
    private readonly NativeWin32.WinEventDelegate _hookProc;
    private readonly Dictionary<nint, (nint Icon, string IconKey)> _ownedIconCache = [];
    private readonly HashSet<nint> _flashingHwnds = [];
    private readonly Dictionary<nint, (List<nint> Hwnds, nint ActiveHwnd)> _revealedDesktopByMonitor = [];
    private Dictionary<string, AppBadgeInfo> _backgroundBadgesByProcess = new(StringComparer.OrdinalIgnoreCase);
    private readonly uint _ownProcessId;
    private bool _disposed;

    private static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid FMTID_AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1;
        public ushort r2;
        public ushort r3;
        public nint ptr;
        public nint ptr2;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(
        nint hwnd,
        ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    public event Action? WindowsChanged;
    public event Action<nint>? WindowMinimizeStarting;
    public event Action<nint>? WindowMinimizeEnded;
    public event Action<nint>? WindowDestroyed;

    public enum RevealDesktopActionKind { None, Minimize, Restore }
    public readonly record struct RevealDesktopPlan(RevealDesktopActionKind Action, IReadOnlyList<nint> Hwnds, nint ActiveHwnd);

    public IReadOnlyList<TrackedWindow> CurrentWindows { get; private set; } = [];

    public WindowTracker()
    {
        _ownProcessId = (uint)Environment.ProcessId;
        _hookProc = OnWinEvent;
    }

    public void Start()
    {
        InstallHook(NativeWin32.EVENT_SYSTEM_FOREGROUND, NativeWin32.EVENT_SYSTEM_FOREGROUND);
        InstallHook(NativeWin32.EVENT_SYSTEM_MOVESIZEEND, NativeWin32.EVENT_SYSTEM_MOVESIZEEND);
        InstallHook(NativeWin32.EVENT_SYSTEM_MINIMIZESTART, NativeWin32.EVENT_SYSTEM_MINIMIZEEND);
        InstallHook(NativeWin32.EVENT_OBJECT_CREATE, NativeWin32.EVENT_OBJECT_HIDE);
        InstallHook(NativeWin32.EVENT_OBJECT_NAMECHANGE, NativeWin32.EVENT_OBJECT_NAMECHANGE);
        InstallHook(NativeWin32.EVENT_OBJECT_CLOAKED, NativeWin32.EVENT_OBJECT_UNCLOAKED);

        Refresh();
    }

    private void InstallHook(uint min, uint max)
    {
        nint hook = NativeWin32.SetWinEventHook(
            min, max, 0, _hookProc, 0, 0,
            NativeWin32.WINEVENT_OUTOFCONTEXT | NativeWin32.WINEVENT_SKIPOWNPROCESS);
        if (hook != 0)
            _hooks.Add(hook);
    }

    private void OnWinEvent(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (hwnd == 0 || idObject != 0) // OBJID_WINDOW == 0
            return;

        if (eventType == NativeWin32.EVENT_OBJECT_DESTROY)
        {
            if (_ownedIconCache.Remove(hwnd, out var oldEntry) && oldEntry.Icon != 0)
                NativeWin32.DestroyIcon(oldEntry.Icon);
            WindowDestroyed?.Invoke(hwnd);
        }
        else if (eventType == NativeWin32.EVENT_SYSTEM_MINIMIZESTART)
        {
            WindowMinimizeStarting?.Invoke(hwnd);
        }
        else if (eventType == NativeWin32.EVENT_SYSTEM_MINIMIZEEND)
        {
            WindowMinimizeEnded?.Invoke(hwnd);
        }

        Refresh();
    }

    public void NotifyWindowFlashed(nint hwnd)
    {
        if (hwnd == 0 || _disposed) return;
        if (hwnd == NativeWin32.GetForegroundWindow()) return;
        if (_flashingHwnds.Add(hwnd))
            Refresh();
    }

    public AppBadgeInfo GetBackgroundBadge(string? executablePath, string? appName)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string proc = Path.GetFileNameWithoutExtension(executablePath);
            if (_backgroundBadgesByProcess.TryGetValue(proc, out var byExe))
                return byExe;
        }
        if (!string.IsNullOrWhiteSpace(appName))
        {
            string norm = appName.Trim().Split(' ')[0];
            if (_backgroundBadgesByProcess.TryGetValue(norm, out var byName))
                return byName;
        }
        return default;
    }

    private static bool IsBadgeEligibleApp(string processName, string title)
    {
        if (BadgeAppProcesses.Contains(processName))
            return true;

        // Also support Discord/Slack/Teams/WhatsApp web apps or PWAs
        if (title.EndsWith("- Discord", StringComparison.OrdinalIgnoreCase) ||
            title.EndsWith("- Slack", StringComparison.OrdinalIgnoreCase) ||
            title.EndsWith("| Slack", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith("Slack |", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static readonly Regex SlackMentionCountRegex = new(@"\b(\d{1,4})\s+(?:mentions?|messages?\s+directs?|direct\s+messages?|dm)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static AppBadgeInfo ParseNotificationBadge(string processName, string title, bool isFlashing)
    {
        if (!IsBadgeEligibleApp(processName, title))
            return default;

        bool isSlack = processName.Equals("slack", StringComparison.OrdinalIgnoreCase) ||
                       title.EndsWith("- Slack", StringComparison.OrdinalIgnoreCase) ||
                       title.EndsWith("| Slack", StringComparison.OrdinalIgnoreCase) ||
                       title.StartsWith("Slack |", StringComparison.OrdinalIgnoreCase);

        if (isSlack)
        {
            // Slack puts "* " / "• " or "N new items" for regular unread channel noise.
            // Only treat @mentions and Direct Messages as alerts:
            //   - Leading numeric badge "(1)" / "[1]"
            //   - Explicit "!" prefix (Slack's mention/DM title marker)
            //   - Explicit mention/DM wording
            //   - Taskbar window flash (HSHELL_FLASH, fired only on mentions/DMs)
            int slackCount = 0;
            bool hasSlackMentionMarker = false;
            if (!string.IsNullOrWhiteSpace(title))
            {
                Match m = LeadingCountRegex.Match(title);
                if (!m.Success) m = SlackMentionCountRegex.Match(title);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed) && parsed > 0)
                    slackCount = Math.Min(parsed, 999);

                string trimmedSlack = title.TrimStart();
                if (trimmedSlack.StartsWith("! ", StringComparison.Ordinal) ||
                    trimmedSlack.StartsWith("!", StringComparison.Ordinal) && trimmedSlack.Length > 1 && char.IsWhiteSpace(trimmedSlack[1]))
                {
                    hasSlackMentionMarker = true;
                }
            }

            if (slackCount > 0)
                return new AppBadgeInfo(slackCount, true);

            return new AppBadgeInfo(0, hasSlackMentionMarker || isFlashing);
        }

        int count = 0;
        if (!string.IsNullOrWhiteSpace(title))
        {
            Match m = LeadingCountRegex.Match(title);
            if (!m.Success) m = InlineUnreadRegex.Match(title);
            if (!m.Success) m = TrailingCountRegex.Match(title);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed) && parsed > 0)
                count = Math.Min(parsed, 999);
        }

        if (count > 0)
            return new AppBadgeInfo(count, true);

        bool hasUnreadMarker = false;
        if (!string.IsNullOrWhiteSpace(title))
        {
            string trimmed = title.TrimStart();
            if (trimmed.StartsWith("• ", StringComparison.Ordinal) ||
                trimmed.StartsWith("● ", StringComparison.Ordinal) ||
                trimmed.StartsWith("· ", StringComparison.Ordinal) ||
                trimmed.StartsWith("▪ ", StringComparison.Ordinal) ||
                trimmed.StartsWith("* ", StringComparison.Ordinal) ||
                trimmed.StartsWith("! ", StringComparison.Ordinal))
            {
                hasUnreadMarker = true;
            }
        }

        return new AppBadgeInfo(0, hasUnreadMarker || isFlashing);
    }

    public void Refresh()
    {
        nint foreground = NativeWin32.GetForegroundWindow();
        if (foreground != 0)
            _flashingHwnds.Remove(foreground);

        var list = new List<TrackedWindow>();
        var seenHwnds = new HashSet<nint>();
        var bgBadges = new Dictionary<string, AppBadgeInfo>(StringComparer.OrdinalIgnoreCase);

        NativeWin32.EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarWindow(hwnd))
            {
                // Still inspect hidden top-level windows of pinned messaging apps (e.g. Discord/Slack minimized to tray!)
                bool isFlashing = _flashingHwnds.Contains(hwnd);
                string hiddenTitle = GetWindowTitle(hwnd);
                bool mayHaveBadge = isFlashing || (hiddenTitle.Length >= 2 && (
                    hiddenTitle[0] is '(' or '[' or '•' or '●' or '·' or '▪' or '*' or '!' ||
                    hiddenTitle.Contains("Slack", StringComparison.OrdinalIgnoreCase) ||
                    hiddenTitle.Contains("Discord", StringComparison.OrdinalIgnoreCase)));
                if (mayHaveBadge)
                {
                    NativeWin32.GetWindowThreadProcessId(hwnd, out uint hPid);
                    if (hPid != 0 && hPid != _ownProcessId)
                    {
                        string hExe = GetProcessExePath(hPid);
                        string hProc = string.IsNullOrEmpty(hExe) ? string.Empty : Path.GetFileNameWithoutExtension(hExe);
                        if (!string.IsNullOrEmpty(hProc) && BadgeAppProcesses.Contains(hProc))
                        {
                            var b = ParseNotificationBadge(hProc, hiddenTitle, isFlashing);
                            if (b.HasUnreadBadge)
                            {
                                if (!bgBadges.TryGetValue(hProc, out var prev) || b.UnreadCount > prev.UnreadCount)
                                    bgBadges[hProc] = new AppBadgeInfo(Math.Max(prev.UnreadCount, b.UnreadCount), true);
                            }
                        }
                    }
                }
                return true;
            }

            seenHwnds.Add(hwnd);
            NativeWin32.GetWindowThreadProcessId(hwnd, out uint pid);
            string title = GetWindowTitle(hwnd);
            string exePath = GetProcessExePath(pid);
            string processName = string.IsNullOrEmpty(exePath) ? "App" : Path.GetFileNameWithoutExtension(exePath);
            nint monitor = NativeWin32.MonitorFromWindow(hwnd, NativeWin32.MONITOR_DEFAULTTONEAREST);
            var (aumid, relaunchCmd, relaunchName, relaunchIconPath) = ReadWindowShellProps(hwnd);
            nint icon = GetOrExtractIcon(hwnd, exePath, relaunchIconPath);
            var badge = ParseNotificationBadge(processName, title, _flashingHwnds.Contains(hwnd));

            list.Add(new TrackedWindow
            {
                Hwnd = hwnd,
                Title = title,
                ProcessName = processName,
                ExecutablePath = exePath,
                AppUserModelId = aumid,
                RelaunchCommand = relaunchCmd,
                RelaunchDisplayName = relaunchName,
                RelaunchIconPath = relaunchIconPath,
                ProcessId = pid,
                MonitorHandle = monitor,
                IsActive = hwnd == foreground,
                IsMinimized = NativeWin32.IsIconic(hwnd),
                IconHandle = icon,
                UnreadCount = badge.UnreadCount,
                HasUnreadBadge = badge.HasUnreadBadge
            });

            return true;
        }, 0);

        // Clean up flashing entries & icons for windows that no longer exist
        _flashingHwnds.RemoveWhere(h => !seenHwnds.Contains(h));
        var stale = _ownedIconCache.Keys.Where(k => !seenHwnds.Contains(k)).ToList();
        foreach (nint hwnd in stale)
        {
            if (_ownedIconCache.Remove(hwnd, out var entry) && entry.Icon != 0)
                NativeWin32.DestroyIcon(entry.Icon);
        }

        _backgroundBadgesByProcess = bgBadges;
        CurrentWindows = list;
        WindowsChanged?.Invoke();
    }

    private bool IsTaskbarWindow(nint hwnd)
    {
        if (!NativeWin32.IsWindowVisible(hwnd))
            return false;

        NativeWin32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownProcessId)
            return false;

        nint exStyle = NativeWin32.GetWindowLongPtr(hwnd, NativeWin32.GWL_EXSTYLE);
        bool isAppWindow = (exStyle & (nint)NativeWin32.WS_EX_APPWINDOW) != 0;
        bool isToolWindow = (exStyle & (nint)NativeWin32.WS_EX_TOOLWINDOW) != 0;
        bool isNoActivate = (exStyle & (nint)NativeWin32.WS_EX_NOACTIVATE) != 0;

        if (isToolWindow && !isAppWindow)
            return false;

        if (isNoActivate && !isAppWindow)
            return false;

        nint owner = NativeWin32.GetWindow(hwnd, NativeWin32.GW_OWNER);
        if (owner != 0 && !isAppWindow)
            return false;

        // Check Windows 11 DWM cloaking (hidden UWP apps, other Virtual Desktops)
        if (NativeWin32.DwmGetWindowAttribute(hwnd, NativeWin32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        int titleLen = NativeWin32.GetWindowTextLengthW(hwnd);
        if (titleLen == 0)
            return false;

        string className = GetClassName(hwnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
            return false;

        return true;
    }

    private static string GetWindowTitle(nint hwnd)
    {
        int len = NativeWin32.GetWindowTextLengthW(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        NativeWin32.GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetClassName(nint hwnd)
    {
        var sb = new StringBuilder(128);
        NativeWin32.GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetProcessExePath(uint pid)
    {
        nint proc = NativeWin32.OpenProcess(NativeWin32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (proc == 0) return string.Empty;
        try
        {
            var sb = new StringBuilder(512);
            uint size = (uint)sb.Capacity;
            return NativeWin32.QueryFullProcessImageNameW(proc, 0, sb, ref size) ? sb.ToString() : string.Empty;
        }
        finally
        {
            NativeWin32.CloseHandle(proc);
        }
    }

    private static (string Aumid, string RelaunchCmd, string RelaunchName, string RelaunchIconPath) ReadWindowShellProps(nint hwnd)
    {
        try
        {
            Guid iid = IID_IPropertyStore;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out object? obj) != 0 || obj is not IPropertyStore store)
                return (string.Empty, string.Empty, string.Empty, string.Empty);

            try
            {
                string aumid = ReadStringProp(store, 5);        // PKEY_AppUserModel_ID
                string relaunchCmd = ReadStringProp(store, 2);  // PKEY_AppUserModel_RelaunchCommand
                string relaunchIconRaw = ReadStringProp(store, 3); // PKEY_AppUserModel_RelaunchIconResource
                string relaunchName = ReadStringProp(store, 4); // PKEY_AppUserModel_RelaunchDisplayNameResource
                string relaunchIconPath = CleanIconResourcePath(relaunchIconRaw);
                return (aumid, relaunchCmd, relaunchName, relaunchIconPath);
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }
        catch
        {
            return (string.Empty, string.Empty, string.Empty, string.Empty);
        }
    }

    private static string ReadStringProp(IPropertyStore store, uint pid)
    {
        var key = new PROPERTYKEY { fmtid = FMTID_AppUserModel, pid = pid };
        var pv = default(PROPVARIANT);
        try
        {
            if (store.GetValue(ref key, out pv) == 0 && pv.vt == 31 /* VT_LPWSTR */ && pv.ptr != 0)
                return Marshal.PtrToStringUni(pv.ptr)?.Trim() ?? string.Empty;
        }
        catch { }
        finally
        {
            if (pv.vt != 0)
                PropVariantClear(ref pv);
        }
        return string.Empty;
    }

    private static string CleanIconResourcePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim().Trim('"');
        int comma = s.LastIndexOf(',');
        if (comma > 2 && int.TryParse(s[(comma + 1)..].Trim(), out _))
            s = s[..comma].Trim().Trim('"');
        return s.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && File.Exists(s) ? s : string.Empty;
    }

    private nint GetOrExtractIcon(nint hwnd, string exePath, string relaunchIconPath)
    {
        string desiredKey = !string.IsNullOrEmpty(relaunchIconPath) ? relaunchIconPath : exePath;
        if (_ownedIconCache.TryGetValue(hwnd, out var cached) && cached.Icon != 0 &&
            string.Equals(cached.IconKey, desiredKey, StringComparison.OrdinalIgnoreCase))
        {
            return cached.Icon;
        }

        if (_ownedIconCache.Remove(hwnd, out var old) && old.Icon != 0)
            NativeWin32.DestroyIcon(old.Icon);

        // 0. Profile-specific .ico file from PKEY_AppUserModel_RelaunchIconResource (e.g. Brave/Chrome profiles!)
        if (!string.IsNullOrEmpty(relaunchIconPath) && File.Exists(relaunchIconPath))
        {
            nint hProfileIcon = HighResIconExtractor.ExtractBestIcon(exePath, relaunchIconPath, desiredSize: 256);
            if (hProfileIcon != 0)
            {
                _ownedIconCache[hwnd] = (hProfileIcon, desiredKey);
                return hProfileIcon;
            }
        }

        // 1. Prefer crisp 256x256 PE executable icon for regular desktop apps (Discord, CurseForge, Slack, Steam, etc.)
        //    since WM_GETICON returns blurry 32x32 bitmaps on Electron/WPF apps at 100% DPI!
        //    Keep WM_GETICON first for ApplicationFrameHost (UWP) and explorer.exe (per-folder window icons).
        string exeFileName = string.IsNullOrEmpty(exePath) ? string.Empty : Path.GetFileName(exePath);
        bool preferWindowIcon = string.IsNullOrEmpty(exePath) ||
                                exeFileName.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase) ||
                                exeFileName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);

        if (!preferWindowIcon)
        {
            nint hHdIcon = HighResIconExtractor.ExtractBestIcon(exePath, null, desiredSize: 256);
            if (hHdIcon != 0)
            {
                _ownedIconCache[hwnd] = (hHdIcon, desiredKey);
                return hHdIcon;
            }
        }

        nint rawIcon = 0;

        // 2. WM_GETICON (ICON_BIG)
        NativeWin32.SendMessageTimeoutW(hwnd, NativeWin32.WM_GETICON, NativeWin32.ICON_BIG, 0,
            NativeWin32.SMTO_ABORTIFHUNG, 60, out rawIcon);

        // 3. Class icon
        if (rawIcon == 0)
            rawIcon = NativeWin32.GetClassLongPtr(hwnd, NativeWin32.GCLP_HICON);

        // 4. WM_GETICON (ICON_SMALL2)
        if (rawIcon == 0)
        {
            NativeWin32.SendMessageTimeoutW(hwnd, NativeWin32.WM_GETICON, NativeWin32.ICON_SMALL2, 0,
                NativeWin32.SMTO_ABORTIFHUNG, 60, out rawIcon);
        }

        if (rawIcon != 0)
        {
            nint copy = NativeWin32.CopyIcon(rawIcon);
            if (copy != 0)
            {
                _ownedIconCache[hwnd] = (copy, desiredKey);
                return copy;
            }
        }

        // 5. Fallback: High-res Shell icon from executable path
        if (!string.IsNullOrEmpty(exePath))
        {
            nint hFallback = HighResIconExtractor.ExtractBestIcon(exePath, null, desiredSize: 256);
            if (hFallback != 0)
            {
                _ownedIconCache[hwnd] = (hFallback, desiredKey);
                return hFallback;
            }
        }

        return 0;
    }

    public static void FocusWindow(nint hwnd)
    {
        if (!NativeWin32.IsWindow(hwnd))
            return;

        if (NativeWin32.IsIconic(hwnd))
            NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_RESTORE);
        NativeWin32.SetForegroundWindow(hwnd);
    }

    public static void ActivateOrToggleMinimize(nint hwnd)
    {
        if (!NativeWin32.IsWindow(hwnd))
            return;

        nint foreground = NativeWin32.GetForegroundWindow();
        if (hwnd == foreground && !NativeWin32.IsIconic(hwnd))
        {
            NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_MINIMIZE);
        }
        else
        {
            if (NativeWin32.IsIconic(hwnd))
                NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_RESTORE);
            NativeWin32.SetForegroundWindow(hwnd);
        }
    }

    public static void CloseWindow(nint hwnd)
    {
        if (!NativeWin32.IsWindow(hwnd))
            return;

        // Graceful standard Windows close (prompts to save unsaved work just like clicking X)
        NativeWin32.PostMessageW(hwnd, NativeWin32.WM_CLOSE, 0, 0);
    }

    /// <summary>
    /// macOS-style temporary "Reveal Desktop" toggle for a specific monitor:
    /// - 1st click on the empty bottom area beside the dock smoothly minimizes all open windows
    ///   on that monitor (saving their exact Z-order and active window) so you can view/click the Desktop.
    /// - 2nd click restores all saved windows right back to their exact previous Z-order, maximized state, and focus.
    /// </summary>
    public RevealDesktopPlan PrepareRevealDesktopAction(nint monitorHandle)
    {
        Refresh();

        var openOnMonitor = CurrentWindows
            .Where(w => w.MonitorHandle == monitorHandle &&
                        !w.IsMinimized &&
                        !w.ProcessName.Equals("GlassBar.Host", StringComparison.OrdinalIgnoreCase) &&
                        !w.ProcessName.Equals("GlassBar.Watchdog", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (_revealedDesktopByMonitor.TryGetValue(monitorHandle, out var saved))
        {
            var stillMinimized = saved.Hwnds
                .Where(h => NativeWin32.IsWindow(h) && NativeWin32.IsIconic(h))
                .ToList();

            if (openOnMonitor.Count == 0 && stillMinimized.Count > 0)
            {
                _revealedDesktopByMonitor.Remove(monitorHandle);
                return new RevealDesktopPlan(RevealDesktopActionKind.Restore, stillMinimized, saved.ActiveHwnd);
            }
        }

        if (openOnMonitor.Count > 0)
        {
            nint fg = NativeWin32.GetForegroundWindow();
            nint activeOnMon = openOnMonitor.Any(w => w.Hwnd == fg) ? fg : openOnMonitor[0].Hwnd;
            var hwnds = openOnMonitor.Select(w => w.Hwnd).ToList();
            _revealedDesktopByMonitor[monitorHandle] = (hwnds, activeOnMon);
            return new RevealDesktopPlan(RevealDesktopActionKind.Minimize, hwnds, activeOnMon);
        }

        return new RevealDesktopPlan(RevealDesktopActionKind.None, [], 0);
    }

    public bool ToggleRevealDesktop(nint monitorHandle)
    {
        var plan = PrepareRevealDesktopAction(monitorHandle);
        if (plan.Action == RevealDesktopActionKind.Restore)
        {
            // Restore bottom-to-top so original Z-order is preserved cleanly
            for (int i = plan.Hwnds.Count - 1; i >= 0; i--)
                NativeWin32.ShowWindowAsync(plan.Hwnds[i], NativeWin32.SW_RESTORE);

            if (plan.ActiveHwnd != 0 && NativeWin32.IsWindow(plan.ActiveHwnd))
                NativeWin32.SetForegroundWindow(plan.ActiveHwnd);

            return false;
        }

        if (plan.Action == RevealDesktopActionKind.Minimize)
        {
            foreach (nint h in plan.Hwnds)
                NativeWin32.ShowWindowAsync(h, NativeWin32.SW_MINIMIZE);
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (nint hook in _hooks)
            NativeWin32.UnhookWinEvent(hook);
        _hooks.Clear();

        foreach (var entry in _ownedIconCache.Values)
        {
            if (entry.Icon != 0) NativeWin32.DestroyIcon(entry.Icon);
        }
        _ownedIconCache.Clear();
    }
}
