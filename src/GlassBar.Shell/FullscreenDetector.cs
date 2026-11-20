using System.Runtime.InteropServices;
using System.Text;
using GlassBar.Core.Models;

namespace GlassBar.Shell;

/// <summary>
/// Per-monitor TRUE fullscreen detector (PC games, YouTube fullscreen, F11 fullscreen).
/// Strictly distinguishes true frameless fullscreen from normal maximized desktop apps (which stop above GlassBar).
/// Zero DLL injection, zero hooks -> 100% compatible with Vanguard, EAC, BattlEye.
/// </summary>
public static class FullscreenDetector
{
    private const uint WS_CAPTION = 0x00C00000;
    private const uint WS_THICKFRAME = 0x00040000;

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out NativeWin32.RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint hWnd);

    public static bool IsMonitorCoveredByTrueFullscreen(MonitorDescriptor monitor)
    {
        nint fg = NativeWin32.GetForegroundWindow();
        if (fg == 0 || !NativeWin32.IsWindowVisible(fg))
            return false;

        NativeWin32.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId)
            return false;

        if (NativeWin32.MonitorFromWindow(fg, NativeWin32.MONITOR_DEFAULTTONEAREST) != monitor.Handle)
            return false;

        // Ignore desktop shell windows
        var sb = new StringBuilder(64);
        NativeWin32.GetClassNameW(fg, sb, sb.Capacity);
        string cls = sb.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;

        if (!GetWindowRect(fg, out var rect))
            return false;

        bool coversEntireMonitor =
            rect.Left <= monitor.Bounds.Left &&
            rect.Top <= monitor.Bounds.Top &&
            rect.Right >= monitor.Bounds.Right &&
            rect.Bottom >= monitor.Bounds.Bottom;

        if (!coversEntireMonitor)
            return false;

        // Normal maximized windows have WS_CAPTION/WS_THICKFRAME and IsZoomed=true -> NOT true fullscreen!
        nint style = NativeWin32.GetWindowLongPtr(fg, NativeWin32.GWL_STYLE);
        bool hasCaption = (style & (nint)WS_CAPTION) == (nint)WS_CAPTION;
        bool hasThickFrame = (style & (nint)WS_THICKFRAME) != 0;

        if (IsZoomed(fg) && (hasCaption || hasThickFrame))
            return false;

        return true;
    }
}
