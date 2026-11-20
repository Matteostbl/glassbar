using System.Runtime.InteropServices;
using System.Text;
using GlassBar.Core.Models;

namespace GlassBar.Shell;

public sealed class WindowTracker : IDisposable
{
    private readonly List<nint> _hooks = [];
    private readonly NativeWin32.WinEventDelegate _hookProc;
    private readonly Dictionary<nint, nint> _ownedIconCache = [];
    private readonly uint _ownProcessId;
    private bool _disposed;

    public event Action? WindowsChanged;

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

        if (eventType == NativeWin32.EVENT_OBJECT_DESTROY && _ownedIconCache.Remove(hwnd, out nint oldIcon))
        {
            NativeWin32.DestroyIcon(oldIcon);
        }

        Refresh();
    }

    public void Refresh()
    {
        nint foreground = NativeWin32.GetForegroundWindow();
        var list = new List<TrackedWindow>();
        var seenHwnds = new HashSet<nint>();

        NativeWin32.EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarWindow(hwnd))
                return true;

            seenHwnds.Add(hwnd);
            NativeWin32.GetWindowThreadProcessId(hwnd, out uint pid);
            string title = GetWindowTitle(hwnd);
            string exePath = GetProcessExePath(pid);
            string processName = string.IsNullOrEmpty(exePath) ? "App" : Path.GetFileNameWithoutExtension(exePath);
            nint monitor = NativeWin32.MonitorFromWindow(hwnd, NativeWin32.MONITOR_DEFAULTTONEAREST);
            nint icon = GetOrExtractIcon(hwnd, exePath);

            list.Add(new TrackedWindow
            {
                Hwnd = hwnd,
                Title = title,
                ProcessName = processName,
                ExecutablePath = exePath,
                ProcessId = pid,
                MonitorHandle = monitor,
                IsActive = hwnd == foreground,
                IsMinimized = NativeWin32.IsIconic(hwnd),
                IconHandle = icon
            });

            return true;
        }, 0);

        // Clean up icons for windows that no longer exist
        var stale = _ownedIconCache.Keys.Where(k => !seenHwnds.Contains(k)).ToList();
        foreach (nint hwnd in stale)
        {
            if (_ownedIconCache.Remove(hwnd, out nint icon))
                NativeWin32.DestroyIcon(icon);
        }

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

    private nint GetOrExtractIcon(nint hwnd, string exePath)
    {
        if (_ownedIconCache.TryGetValue(hwnd, out nint cached) && cached != 0)
            return cached;

        nint rawIcon = 0;

        // 1. WM_GETICON (ICON_BIG)
        NativeWin32.SendMessageTimeoutW(hwnd, NativeWin32.WM_GETICON, NativeWin32.ICON_BIG, 0,
            NativeWin32.SMTO_ABORTIFHUNG, 60, out rawIcon);

        // 2. Class icon
        if (rawIcon == 0)
            rawIcon = NativeWin32.GetClassLongPtr(hwnd, NativeWin32.GCLP_HICON);

        // 3. WM_GETICON (ICON_SMALL2)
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
                _ownedIconCache[hwnd] = copy;
                return copy;
            }
        }

        // 4. Fallback: Shell file icon from executable path
        if (!string.IsNullOrEmpty(exePath))
        {
            var shfi = new NativeWin32.SHFILEINFOW();
            nint res = NativeWin32.SHGetFileInfoW(
                exePath, 0, ref shfi, (uint)Marshal.SizeOf<NativeWin32.SHFILEINFOW>(),
                NativeWin32.SHGFI_ICON | NativeWin32.SHGFI_LARGEICON);
            if (res != 0 && shfi.hIcon != 0)
            {
                _ownedIconCache[hwnd] = shfi.hIcon;
                return shfi.hIcon;
            }
        }

        return 0;
    }

    public static void ActivateOrToggleMinimize(nint hwnd)
    {
        if (!NativeWin32.IsWindow(hwnd))
            return;

        nint foreground = NativeWin32.GetForegroundWindow();
        if (hwnd == foreground && !NativeWin32.IsIconic(hwnd))
        {
            NativeWin32.ShowWindow(hwnd, NativeWin32.SW_MINIMIZE);
        }
        else
        {
            if (NativeWin32.IsIconic(hwnd))
                NativeWin32.ShowWindow(hwnd, NativeWin32.SW_RESTORE);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (nint hook in _hooks)
            NativeWin32.UnhookWinEvent(hook);
        _hooks.Clear();

        foreach (nint icon in _ownedIconCache.Values)
        {
            if (icon != 0) NativeWin32.DestroyIcon(icon);
        }
        _ownedIconCache.Clear();
    }
}
