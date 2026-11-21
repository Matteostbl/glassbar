using System.Runtime.InteropServices;

namespace GlassBar.Shell;

/// <summary>
/// Clean user-mode Win32 low-level keyboard hook (WH_KEYBOARD_LL, zero DLL injection)
/// that intercepts ONLY a solo tap of the Windows key (VK_LWIN / VK_RWIN) to open GlassBar's
/// Liquid Glass Start Menu, while preserving 100% of Win+<Key> shortcuts (Win+E, Win+D, Win+L, Win+Shift+S, etc.).
/// </summary>
public sealed class WindowsKeyInterceptor : IDisposable
{
    public const nuint MagicExtraInfo = 0x474C4153; // "GLAS"

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const uint VK_LWIN = 0x5B;
    private const uint VK_RWIN = 0x5C;
    private const ushort VK_NONAME = 0xFC;
    private const uint LLKHF_INJECTED = 0x00000010;

    private delegate nint LowLevelKeyboardProc(int nCode, nint wParam, nint lParam);

    private readonly LowLevelKeyboardProc _proc;
    private readonly Action _onSoloWindowsKeyTap;
    private nint _hookHandle;
    private bool _enabled = true;
    private uint _activeWinVk;
    private bool _otherKeyPressed;
    private bool _disposed;

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value)
            {
                _activeWinVk = 0;
                _otherKeyPressed = false;
            }
        }
    }

    public WindowsKeyInterceptor(Action onSoloWindowsKeyTap, bool enabled = true)
    {
        _onSoloWindowsKeyTap = onSoloWindowsKeyTap;
        _enabled = enabled;
        _proc = HookCallback;
        Install();
    }

    private void Install()
    {
        if (_hookHandle != 0) return;
        nint hMod = GetModuleHandleW(null);
        _hookHandle = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, hMod, 0);
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && _enabled && lParam != 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

            // Never interfere with synthetic / injected inputs (including our own MagicExtraInfo & Windows fallback button)
            if (info.dwExtraInfo == MagicExtraInfo || (info.flags & LLKHF_INJECTED) != 0)
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            int msg = (int)wParam;
            bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;

            if (info.vkCode is VK_LWIN or VK_RWIN)
            {
                if (isDown)
                {
                    if (_activeWinVk == 0)
                    {
                        _activeWinVk = info.vkCode;
                        _otherKeyPressed = false;
                    }
                }
                else if (isUp && _activeWinVk == info.vkCode)
                {
                    bool soloTap = !_otherKeyPressed;
                    uint releasedVk = _activeWinVk;
                    _activeWinVk = 0;
                    _otherKeyPressed = false;

                    if (soloTap)
                    {
                        // Cancel Windows's built-in Start trigger cleanly without leaving Win stuck:
                        // Inject VK_NONAME Down+Up followed by the Win key Up, and suppress this raw Win Up.
                        ReleaseWinKeySilently((ushort)releasedVk);
                        _onSoloWindowsKeyTap();
                        return 1;
                    }
                }
            }
            else if (_activeWinVk != 0 && isDown)
            {
                // User pressed a Win+<Key> combo (e.g. Win+E, Win+D, Win+L, Win+Shift+S) -> leave native Windows combo intact!
                _otherKeyPressed = true;
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private static void ReleaseWinKeySilently(ushort winVk)
    {
        var inputs = new NativeWin32.INPUT[3];
        inputs[0] = MakeKey(VK_NONAME, keyUp: false);
        inputs[1] = MakeKey(VK_NONAME, keyUp: true);
        inputs[2] = MakeKey(winVk, keyUp: true);
        NativeWin32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeWin32.INPUT>());
    }

    private static NativeWin32.INPUT MakeKey(ushort vk, bool keyUp) => new()
    {
        type = NativeWin32.INPUT_KEYBOARD,
        u = new NativeWin32.INPUTUNION
        {
            ki = new NativeWin32.KEYBDINPUT
            {
                wVk = vk,
                dwFlags = keyUp ? NativeWin32.KEYEVENTF_KEYUP : 0,
                dwExtraInfo = MagicExtraInfo
            }
        }
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hookHandle != 0)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);
}
