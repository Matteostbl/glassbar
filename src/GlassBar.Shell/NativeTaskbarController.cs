using System.Runtime.InteropServices;
using GlassBar.Core.Models;

namespace GlassBar.Shell;

/// <summary>
/// Safely hides and restores the native Windows 11 taskbar (Shell_TrayWnd & all Shell_SecondaryTrayWnd)
/// without patching explorer.exe or writing undocumented registry keys.
/// Reserves the bottom work area on EVERY connected monitor (including vertical / secondary monitors)
/// via official SPI_SETWORKAREA so maximized windows never slide behind GlassBar.
/// </summary>
public sealed class NativeTaskbarController : IDisposable
{
    private const uint ABM_NEW = 0x00000000;
    private const uint ABM_REMOVE = 0x00000001;
    private const uint ABM_QUERYPOS = 0x00000002;
    private const uint ABM_SETPOS = 0x00000003;
    private const uint ABM_GETSTATE = 0x00000004;
    private const uint ABM_SETSTATE = 0x0000000A;

    private const uint ABE_BOTTOM = 3;
    private const uint ABS_AUTOHIDE = 0x0000001;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    private const uint SPI_SETWORKAREA = 0x002F;
    private const uint SPIF_SENDCHANGE = 0x0002;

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

    private readonly HashSet<nint> _registeredAppBars = [];
    private readonly List<PixelRect> _reservedMonitorBounds = [];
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
        // Reset work area on every connected monitor before showing Explorer's native taskbars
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

        if (restoreAutoHideState)
            SetNativeAutoHideState(originallyAutoHide);

        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
            NativeWin32.ShowWindow(hwnd, SW_SHOW);
    }

    public void HideNativeTaskbar()
    {
        if (!_capturedInitialState)
        {
            _wasOriginallyAutoHide = QueryNativeAutoHideState();
            _capturedInitialState = true;
        }

        SetNativeAutoHideState(true);

        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
            NativeWin32.ShowWindow(hwnd, SW_HIDE);

        _isHidden = true;
    }

    public void EnsureHidden()
    {
        if (!_isHidden) return;
        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
        {
            if (NativeWin32.IsWindowVisible(hwnd))
                NativeWin32.ShowWindow(hwnd, SW_HIDE);
        }
    }

    /// <summary>
    /// Reserves the exact bottom bar zone on EVERY monitor (Primary, Secondary, and Vertical!)
    /// using official SPI_SETWORKAREA so maximized windows stop cleanly right above GlassBar.
    /// </summary>
    public void ReserveMonitorBottomWorkArea(MonitorDescriptor monitor, int reservedHeightPx)
    {
        var workRect = new NativeWin32.RECT
        {
            Left = monitor.Bounds.Left,
            Top = monitor.Bounds.Top,
            Right = monitor.Bounds.Right,
            Bottom = Math.Max(monitor.Bounds.Top + 200, monitor.Bounds.Bottom - reservedHeightPx)
        };

        SystemParametersInfoW(SPI_SETWORKAREA, 0, ref workRect, SPIF_SENDCHANGE);
        _reservedMonitorBounds.Add(monitor.Bounds);
    }

    public void ClearAllReservedWorkAreas()
    {
        UnregisterAllAppBars();

        foreach (var bounds in _reservedMonitorBounds)
        {
            var full = new NativeWin32.RECT
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Right = bounds.Right,
                Bottom = bounds.Bottom
            };
            SystemParametersInfoW(SPI_SETWORKAREA, 0, ref full, SPIF_SENDCHANGE);
        }
        _reservedMonitorBounds.Clear();
    }

    public void RestoreNativeTaskbar()
    {
        ClearAllReservedWorkAreas();

        if (_capturedInitialState)
            SetNativeAutoHideState(_wasOriginallyAutoHide);

        foreach (nint hwnd in EnumerateNativeTaskbarWindows())
            NativeWin32.ShowWindow(hwnd, SW_SHOW);

        _isHidden = false;
    }

    public void RegisterBottomAppBar(nint hwnd, int monitorLeft, int monitorRight, int monitorBottom, int reservedHeightPx, uint callbackMsg)
    {
        if (hwnd == 0) return;

        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = hwnd,
            uCallbackMessage = callbackMsg,
            uEdge = ABE_BOTTOM,
            rc = new NativeWin32.RECT
            {
                Left = monitorLeft,
                Top = monitorBottom - reservedHeightPx,
                Right = monitorRight,
                Bottom = monitorBottom
            }
        };

        if (_registeredAppBars.Add(hwnd))
            SHAppBarMessage(ABM_NEW, ref abd);

        SHAppBarMessage(ABM_QUERYPOS, ref abd);
        abd.rc.Top = abd.rc.Bottom - reservedHeightPx;
        SHAppBarMessage(ABM_SETPOS, ref abd);
    }

    public void UnregisterAppBar(nint hwnd)
    {
        if (!_registeredAppBars.Remove(hwnd))
            return;

        var abd = new APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<APPBARDATA>(),
            hWnd = hwnd
        };
        SHAppBarMessage(ABM_REMOVE, ref abd);
    }

    public void UnregisterAllAppBars()
    {
        foreach (nint hwnd in _registeredAppBars.ToList())
            UnregisterAppBar(hwnd);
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
        if (_isHidden || _registeredAppBars.Count > 0 || _reservedMonitorBounds.Count > 0)
            RestoreNativeTaskbar();
    }
}
