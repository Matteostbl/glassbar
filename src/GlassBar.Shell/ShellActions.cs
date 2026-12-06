using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GlassBar.Shell;

public static class ShellActions
{
    private const ushort VK_A = 0x41;
    private const ushort VK_N = 0x4E;
    private const ushort VK_LSHIFT = 0xA0;

    public static void OpenStartMenu()
    {
        var inputs = new NativeWin32.INPUT[2];
        inputs[0] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: false);
        inputs[1] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: true);
        NativeWin32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeWin32.INPUT>());
    }

    public static void OpenWindowsSearch()
    {
        var inputs = new NativeWin32.INPUT[4];
        inputs[0] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: false);
        inputs[1] = CreateKeyInput(NativeWin32.VK_S, keyUp: false);
        inputs[2] = CreateKeyInput(NativeWin32.VK_S, keyUp: true);
        inputs[3] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: true);
        NativeWin32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeWin32.INPUT>());
    }

    public static void OpenWindowsQuickSettings()
    {
        var inputs = new NativeWin32.INPUT[4];
        inputs[0] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: false);
        inputs[1] = CreateKeyInput(VK_A, keyUp: false);
        inputs[2] = CreateKeyInput(VK_A, keyUp: true);
        inputs[3] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: true);
        NativeWin32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeWin32.INPUT>());
    }

    public static void OpenNotificationCenter()
    {
        var inputs = new NativeWin32.INPUT[4];
        inputs[0] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: false);
        inputs[1] = CreateKeyInput(VK_N, keyUp: false);
        inputs[2] = CreateKeyInput(VK_N, keyUp: true);
        inputs[3] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: true);
        NativeWin32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeWin32.INPUT>());
    }

    public static void OpenScreenSnip()
    {
        var inputs = new NativeWin32.INPUT[6];
        inputs[0] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: false);
        inputs[1] = CreateKeyInput(VK_LSHIFT, keyUp: false);
        inputs[2] = CreateKeyInput(NativeWin32.VK_S, keyUp: false);
        inputs[3] = CreateKeyInput(NativeWin32.VK_S, keyUp: true);
        inputs[4] = CreateKeyInput(VK_LSHIFT, keyUp: true);
        inputs[5] = CreateKeyInput(NativeWin32.VK_LWIN, keyUp: true);
        NativeWin32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeWin32.INPUT>());
    }

    public static void OpenSettingsUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void OpenExplorer()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = true });
        }
        catch { }
    }

    public static void OpenDownloads()
    {
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        OpenFolder(Directory.Exists(downloads) ? downloads : "explorer.exe");
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void OpenTaskManager()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "taskmgr.exe",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void LockSession()
    {
        try { LockWorkStation(); } catch { }
    }

    public static void SleepComputer()
    {
        try { SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false); } catch { }
    }

    public static void RestartComputer()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/r /t 0",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch { }
    }

    public static void ShutdownComputer()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = "/s /t 0",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch { }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    private static NativeWin32.INPUT CreateKeyInput(ushort vk, bool keyUp) => new()
    {
        type = NativeWin32.INPUT_KEYBOARD,
        u = new NativeWin32.INPUTUNION
        {
            ki = new NativeWin32.KEYBDINPUT
            {
                wVk = vk,
                dwFlags = keyUp ? NativeWin32.KEYEVENTF_KEYUP : 0,
                dwExtraInfo = WindowsKeyInterceptor.MagicExtraInfo
            }
        }
    };
}
