using System.Diagnostics;
using GlassBar.Shell;

namespace GlassBar.Watchdog;

/// <summary>
/// Lightweight crash-recovery sentinel (0% CPU while sleeping on host PID).
/// Guarantees the native Windows 11 taskbar is ALWAYS restored immediately if GlassBar.Host crashes or is force-killed.
/// </summary>
internal static class Program
{
    private static void Main(string[] args)
    {
        if (args.Length < 1 || !int.TryParse(args[0], out int hostPid))
            return;

        bool wasAutoHide = args.Length >= 2 && args[1] == "1";

        try
        {
            using Process host = Process.GetProcessById(hostPid);
            host.WaitForExit();
        }
        catch
        {
            // Host already exited
        }

        // Always ensure native Windows 11 taskbar is visible and restored to its original state
        NativeTaskbarController.ShowAllNativeTaskbars(restoreAutoHideState: true, originallyAutoHide: wasAutoHide);
    }
}
