using System.Runtime.InteropServices;
using GlassBar.Core.Models;

namespace GlassBar.Shell;

/// <summary>
/// Safely hides and restores the native Windows 11 taskbar (Shell_TrayWnd & all Shell_SecondaryTrayWnd)
/// without patching explorer.exe or toggling ABS_AUTOHIDE (which causes Explorer to flash the taskbar
/// and bounce maximized windows).
/// Uses SW_HIDE + WS_EX_LAYERED(alpha=0) for zero-flicker hiding, and SPI_SETWORKAREA (silent) per monitor
/// so maximized windows sit rock-solid above GlassBar on all 3 monitors without ever moving or jumping.
/// </summary>
public sealed class NativeTaskbarController : IDisposable
{
    private const uint ABM_GETSTATE = 0x00000004;
    private const uint ABM_SETSTATE = 0x0000000A;
    private const uint ABS_AUTOHIDE = 0x0000001;

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;

    private const uint SPI_SETWORKAREA = 0x002F;
    private const uint SPIF_SENDCHANGE = 0x0002;

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public uint cbSize;
        public nint hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public NativeWin32.RECT rc;
        public nint lParam;
    }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern nuint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref NativeWin32.RECT pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out NativeWin32.RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private readonly record struct MonitorReservation(MonitorDescriptor Monitor, nint BarHwnd, int ReservedHeightPx);

    private readonly List<MonitorReservation> _reservations = [];
    private bool _capturedInitialState;
    private bool _wasOriginallyAutoHide;
    private bool _isHidden;
    private bool _disposed;

    public bool IsNativeTaskbarHidden => _isHidden;
    public bool WasOriginallyAutoHide => _wasOriginallyAutoHide;

    public static bool QueryNativeAutoHideState()
    {
        nint tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) return false;
        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = tray
        };
        nuint state = SHAppBarMessage(ABM_GETSTATE, ref abd);
        return (state & ABS_AUTOHIDE) != 0;
    }

    public static void SetNativeAutoHideState(bool autoHide)
    {
        nint tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) return;
        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = tray,
            lParam = autoHide ? (nint)ABS_AUTOHIDE : 0
        };
        SHAppBarMessage(ABM_SETSTATE, ref abd);
    }

    public static void ShowAllNativeTaskbars(bool restoreAutoHideState, bool originallyAutoHide)
    {
        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
            RestoreSingleTaskbarWindow(hwnd);

        if (restoreAutoHideState)
            SetNativeAutoHideState(originallyAutoHide);

        var monitorMgr = new MonitorManager();
        foreach (var mon in monitorMgr.GetMonitors())
        {
            var full = new NativeWin32.RECT
            {
                Left = mon.Bounds.Left,
                Top = mon.Bounds.Top,
                Right = mon.Bounds.Right,
                Bottom = mon.Bounds.Bottom
            };
            SystemParametersInfoW(SPI_SETWORKAREA, 0, ref full, SPIF_SENDCHANGE);
        }
    }

    public void HideNativeTaskbar()
    {
        if (!_capturedInitialState)
        {
            _wasOriginallyAutoHide = QueryNativeAutoHideState();
            _capturedInitialState = true;
        }

        // IMPORTANT: Keep ABS_AUTOHIDE OFF so Explorer never slides the native taskbar back up on mouse hover
        // and never triggers work-area resets that bounce maximized windows!
        if (_wasOriginallyAutoHide)
            SetNativeAutoHideState(false);

        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
            HideSingleTaskbarWindow(hwnd);

        _isHidden = true;
    }

    public void EnsureHidden()
    {
        if (!_isHidden) return;
        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
        {
            if (NativeWin32.IsWindowVisible(hwnd))
                HideSingleTaskbarWindow(hwnd);
        }
    }

    private static void HideSingleTaskbarWindow(nint hwnd)
    {
        // Zero alpha + SW_HIDE guarantees zero 1-frame flicker even if Windows attempts to show Shell_TrayWnd
        nint ex = NativeWin32.GetWindowLongPtr(hwnd, NativeWin32.GWL_EXSTYLE);
        if ((ex & (nint)WS_EX_LAYERED) == 0)
            NativeWin32.SetWindowLongPtr(hwnd, NativeWin32.GWL_EXSTYLE, ex | (nint)WS_EX_LAYERED);

        SetLayeredWindowAttributes(hwnd, 0, 0, LWA_ALPHA);
        NativeWin32.ShowWindow(hwnd, SW_HIDE);
    }

    private static void RestoreSingleTaskbarWindow(nint hwnd)
    {
        nint ex = NativeWin32.GetWindowLongPtr(hwnd, NativeWin32.GWL_EXSTYLE);
        if ((ex & (nint)WS_EX_LAYERED) != 0)
        {
            SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
            NativeWin32.SetWindowLongPtr(hwnd, NativeWin32.GWL_EXSTYLE, ex & ~(nint)WS_EX_LAYERED);
        }
        NativeWin32.ShowWindow(hwnd, SW_SHOW);
    }

    /// <summary>
    /// Reserves the bottom work area on EVERY connected monitor (Primary, Secondary, AND Vertical monitor!)
    /// and clamps any already-maximized windows ONCE at startup so they sit cleanly above GlassBar.
    /// </summary>
    public void RegisterMonitorReservation(MonitorDescriptor monitor, nint barHwnd, int reservedHeightPx, uint callbackMsg)
    {
        if (barHwnd == 0) return;

        _reservations.Add(new MonitorReservation(monitor, barHwnd, reservedHeightPx));
        ApplyWorkAreaSilent(monitor, reservedHeightPx, clampMaximizedWindowsOnce: true);
    }

    /// <summary>
    /// Silently re-applies rcWork ONLY if Windows reset it (never nudges or bounces open windows).
    /// </summary>
    public void EnforceWorkAreas()
    {
        if (!_isHidden || _reservations.Count == 0)
            return;

        foreach (var res in _reservations)
        {
            ApplyWorkAreaSilent(res.Monitor, res.ReservedHeightPx, clampMaximizedWindowsOnce: false);
        }
    }

    private static void ApplyWorkAreaSilent(MonitorDescriptor monitor, int reservedHeightPx, bool clampMaximizedWindowsOnce)
    {
        var mi = new NativeWin32.MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<NativeWin32.MONITORINFOEXW>() };
        if (!NativeWin32.GetMonitorInfoW(monitor.Handle, ref mi))
            return;

        int desiredBottom = Math.Max(monitor.Bounds.Top + 200, monitor.Bounds.Bottom - reservedHeightPx);

        if (Math.Abs(mi.rcWork.Bottom - desiredBottom) > 2 ||
            mi.rcWork.Left != monitor.Bounds.Left ||
            mi.rcWork.Right != monitor.Bounds.Right)
        {
            var workRect = new NativeWin32.RECT
            {
                Left = monitor.Bounds.Left,
                Top = monitor.Bounds.Top,
                Right = monitor.Bounds.Right,
                Bottom = desiredBottom
            };

            SystemParametersInfoW(SPI_SETWORKAREA, 0, ref workRect, 0);
        }

        if (clampMaximizedWindowsOnce)
            ClampMaximizedWindowsOnMonitor(monitor, desiredBottom);
    }

    private static void ClampMaximizedWindowsOnMonitor(MonitorDescriptor monitor, int workBottom)
    {
        uint ownPid = (uint)Environment.ProcessId;
        int workH = workBottom - monitor.Bounds.Top;
        int workW = monitor.Bounds.Width;

        NativeWin32.EnumWindows((hwnd, _) =>
        {
            if (!NativeWin32.IsWindowVisible(hwnd) || !IsZoomed(hwnd))
                return true;

            NativeWin32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == ownPid) return true;

            if (NativeWin32.MonitorFromWindow(hwnd, NativeWin32.MONITOR_DEFAULTTONEAREST) != monitor.Handle)
                return true;

            if (GetWindowRect(hwnd, out var rect) && rect.Bottom > workBottom + 16)
            {
                int borderX = Math.Clamp(monitor.Bounds.Left - rect.Left, 0, 12);
                int borderTop = Math.Clamp(monitor.Bounds.Top - rect.Top, 0, 12);
                SetWindowPos(
                    hwnd, 0,
                    monitor.Bounds.Left - borderX,
                    monitor.Bounds.Top - borderTop,
                    workW + borderX * 2,
                    workH + borderTop + borderX,
                    SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
            }
            return true;
        }, 0);
    }

    public void ClearAllReservedWorkAreas()
    {
        foreach (var res in _reservations)
        {
            var full = new NativeWin32.RECT
            {
                Left = res.Monitor.Bounds.Left,
                Top = res.Monitor.Bounds.Top,
                Right = res.Monitor.Bounds.Right,
                Bottom = res.Monitor.Bounds.Bottom
            };
            SystemParametersInfoW(SPI_SETWORKAREA, 0, ref full, SPIF_SENDCHANGE);
        }
        _reservations.Clear();
    }

    public void RestoreNativeTaskbar()
    {
        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
            RestoreSingleTaskbarWindow(hwnd);

        if (_capturedInitialState)
            SetNativeAutoHideState(_wasOriginallyAutoHide);

        ClearAllReservedWorkAreas();
        _isHidden = false;
    }

    private static List<nint> EnumerateNativeTaskbarWindows()
    {
        var list = new List<nint>();
        nint primary = FindWindowW("Shell_TrayWnd", null);
        if (primary != 0)
            list.Add(primary);

        nint secondary = 0;
        while (true)
        {
            secondary = FindWindowExW(0, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == 0) break;
            list.Add(secondary);
        }

        return list;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_isHidden || _reservations.Count > 0)
            RestoreNativeTaskbar();
    }
}
