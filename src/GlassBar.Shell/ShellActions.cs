using System.Runtime.InteropServices;

namespace GlassBar.Shell;

public static class ShellActions
{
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

    private static NativeWin32.INPUT CreateKeyInput(ushort vk, bool keyUp) => new()
    {
        type = NativeWin32.INPUT_KEYBOARD,
        u = new NativeWin32.INPUTUNION
        {
            ki = new NativeWin32.KEYBDINPUT
            {
                wVk = vk,
                dwFlags = keyUp ? NativeWin32.KEYEVENTF_KEYUP : 0
            }
        }
    };
}
