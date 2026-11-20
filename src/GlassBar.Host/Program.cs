using System.Diagnostics;
using System.Runtime.InteropServices;
using GlassBar.Core.Config;
using GlassBar.Core.DesignSystem;
using GlassBar.Rendering;
using GlassBar.Shell;
using GlassBar.Widgets;
using Windows.UI.Composition;

namespace GlassBar.Host;

internal static class Program
{
    private const string WindowClassName = "GlassBarLiquidGlassHostWindow";
    private const nuint WidgetTimerId = 2001;
    private const int ExitHotKeyId = 9001;
    private const int RestoreHotKeyId = 9002;

    private static readonly Dictionary<nint, GlassBarWindow> WindowsByHwnd = [];
    private static readonly MonitorManager MonitorManager = new();
    private static readonly GlassBarSettings Settings = new();

    private static HostWin32.WndProcDelegate? _wndProcDelegate;
    private static nint _dispatcherController;
    private static Compositor? _compositor;
    private static Direct2DContext? _d2d;
    private static CompositionBrush? _sharedGlassBrush;
    private static WindowTracker? _windowTracker;
    private static NativeTaskbarController? _taskbarController;
    private static GeminiUsageProvider? _geminiProvider;
    private static MediaSessionProvider? _mediaProvider;
    private static uint _taskbarCreatedMsg;

    private static GlassTheme _darkTheme = GlassTheme.CreateDarkDefault();
    private static GlassTheme _lightTheme = GlassTheme.CreateLightDefault();
    private static GlassTheme _activeTheme = _darkTheme;
    private static nint _messageHwnd;

    [STAThread]
    private static void Main()
    {
        string logPath = Path.Combine(AppContext.BaseDirectory, "glassbar.log");
        try
        {
            MonitorManager.EnablePerMonitorDpiV2();
            LoadThemes();

            _dispatcherController = CompositionInterop.EnsureDispatcherQueueController();
            _compositor = new Compositor();
            _d2d = new Direct2DContext(_compositor);
            _sharedGlassBrush = CreateGlassBrush(_compositor, _activeTheme, logPath);

            RegisterWindowClass();
            _taskbarCreatedMsg = NativeTaskbarController.RegisterWindowMessageW("TaskbarCreated");

            _messageHwnd = HostWin32.CreateWindowExW(
                0, WindowClassName, "GlassBarCoordinator", 0,
                0, 0, 0, 0, 0, 0, HostWin32.GetModuleHandleW(null), 0);

            // Global safety shortcuts: Ctrl+Alt+Shift+Q (quit) & Ctrl+Alt+Shift+R (emergency restore & quit)
            HostWin32.RegisterHotKey(_messageHwnd, ExitHotKeyId,
                HostWin32.MOD_CONTROL | HostWin32.MOD_ALT | HostWin32.MOD_SHIFT, HostWin32.VK_Q);
            HostWin32.RegisterHotKey(_messageHwnd, RestoreHotKeyId,
                HostWin32.MOD_CONTROL | HostWin32.MOD_ALT | HostWin32.MOD_SHIFT, HostWin32.VK_R);

            _taskbarController = new NativeTaskbarController();
            if (Settings.HideNativeTaskbar)
            {
                _taskbarController.HideNativeTaskbar();
                LaunchWatchdog(_taskbarController.WasOriginallyAutoHide, logPath);
            }

            _geminiProvider = new GeminiUsageProvider();
            _mediaProvider = new MediaSessionProvider();
            _mediaProvider.MediaChanged += () =>
            {
                if (_messageHwnd != 0)
                    HostWin32.PostMessageW(_messageHwnd, HostWin32.WM_APP_MEDIA_CHANGED, 0, 0);
            };
            _ = _mediaProvider.InitializeAsync();

            HostWin32.SetTimer(_messageHwnd, WidgetTimerId, 1000, 0);

            _windowTracker = new WindowTracker();
            _windowTracker.WindowsChanged += OnWindowsChanged;

            RebuildMonitorBars();
            _windowTracker.Start();
            PushWidgetSnapshots();

            Log(logPath, $"GlassBar replaced taskbar on {WindowsByHwnd.Count} monitor(s).");

            while (HostWin32.GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                HostWin32.TranslateMessage(ref msg);
                HostWin32.DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            Log(logPath, $"FATAL: {ex}");
            throw;
        }
        finally
        {
            Shutdown();
        }
    }

    private static void LaunchWatchdog(bool wasAutoHide, string logPath)
    {
        try
        {
            string watchdogPath = Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..", "..", "GlassBar.Watchdog", "bin", "Debug",
                "net10.0-windows10.0.22621.0", "win-x64", "GlassBar.Watchdog.exe");
            watchdogPath = Path.GetFullPath(watchdogPath);

            if (!File.Exists(watchdogPath))
                watchdogPath = Path.Combine(AppContext.BaseDirectory, "GlassBar.Watchdog.exe");

            if (File.Exists(watchdogPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = watchdogPath,
                    Arguments = $"{Environment.ProcessId} {(wasAutoHide ? "1" : "0")}",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                Log(logPath, "Watchdog launched for guaranteed native taskbar recovery.");
            }
        }
        catch (Exception ex)
        {
            Log(logPath, $"WARN: Could not launch watchdog: {ex.Message}");
        }
    }

    private static void LoadThemes()
    {
        string themesDir = Path.Combine(AppContext.BaseDirectory, "themes");
        _darkTheme = GlassTheme.LoadFromFileOrDefault(Path.Combine(themesDir, "liquid-glass-dark.json"), fallbackLight: false);
        _lightTheme = GlassTheme.LoadFromFileOrDefault(Path.Combine(themesDir, "liquid-glass-light.json"), fallbackLight: true);
        _activeTheme = Settings.ActiveThemeId == _lightTheme.Id ? _lightTheme : _darkTheme;
    }

    private static CompositionBrush CreateGlassBrush(Compositor compositor, GlassTheme theme, string logPath)
    {
        try
        {
            return D2D1EffectBridge.CreateLiquidGlassBackdropBrush(
                compositor,
                theme.Glass.BlurRadius,
                theme.Glass.Saturation);
        }
        catch (Exception ex)
        {
            Log(logPath, $"WARN: Custom D2D1 effect brush fallback triggered ({ex}). Using HostBackdropBrush.");
            return compositor.CreateHostBackdropBrush();
        }
    }

    private static void RegisterWindowClass()
    {
        _wndProcDelegate = WndProc;
        var wc = new HostWin32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<HostWin32.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = HostWin32.GetModuleHandleW(null),
            hCursor = HostWin32.LoadCursorW(0, HostWin32.IDC_ARROW),
            lpszClassName = WindowClassName
        };

        if (HostWin32.RegisterClassExW(ref wc) == 0)
            throw new InvalidOperationException("RegisterClassExW failed.");
    }

    private static void RebuildMonitorBars()
    {
        _taskbarController?.UnregisterAllAppBars();

        foreach (var bar in WindowsByHwnd.Values.ToList())
            bar.Dispose();
        WindowsByHwnd.Clear();

        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        var monitors = MonitorManager.GetMonitors();
        foreach (var monitor in monitors)
        {
            if (!Settings.ShowOnAllMonitors && !monitor.IsPrimary)
                continue;

            var bar = new GlassBarWindow(
                WindowClassName,
                monitor,
                _compositor,
                _d2d,
                _sharedGlassBrush,
                _activeTheme,
                Settings,
                onToggleTheme: ToggleTheme,
                onToggleCompact: ToggleCompact,
                onToggleFilterByMonitor: ToggleFilterByMonitor,
                onToggleNativeTaskbar: ToggleNativeTaskbar,
                onToggleWidget: ToggleWidget,
                onOpenGeminiDashboard: () => _geminiProvider?.OpenDashboard(),
                onResetGeminiSession: () =>
                {
                    _geminiProvider?.ResetSession();
                    PushWidgetSnapshots();
                },
                onReloadMonitors: RebuildMonitorBars,
                onQuit: () => HostWin32.PostQuitMessage(0),
                onMediaPlayPause: () => _mediaProvider?.TogglePlayPause(),
                onMediaSkip: next =>
                {
                    if (next) _mediaProvider?.NextTrack();
                    else _mediaProvider?.PreviousTrack();
                });

            WindowsByHwnd[bar.Hwnd] = bar;

            // Reserve bottom work area on primary monitor via official SHAppBarMessage when replacing taskbar
            if (Settings.HideNativeTaskbar && monitor.IsPrimary)
            {
                _taskbarController?.RegisterBottomAppBar(
                    bar.Hwnd,
                    monitor.Bounds.Left,
                    monitor.Bounds.Right,
                    monitor.Bounds.Bottom,
                    bar.ReservedBottomHeightPx,
                    HostWin32.WM_APP_APPBAR_CALLBACK);
            }
        }

        if (_windowTracker is not null)
            OnWindowsChanged();

        PushWidgetSnapshots();
    }

    private static void OnWindowsChanged()
    {
        if (_windowTracker is null) return;
        var windows = _windowTracker.CurrentWindows;
        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateWindows(windows);
    }

    private static void PushWidgetSnapshots()
    {
        var activeWin = _windowTracker?.CurrentWindows.FirstOrDefault(w => w.IsActive);
        var gemini = _geminiProvider?.Tick(activeWin?.Title, activeWin?.ProcessName)
                     ?? new GeminiUsageSnapshot(0, 0, "5h 00m", "Lun", false);
        var media = _mediaProvider?.Current
                    ?? new MediaSnapshot(false, string.Empty, string.Empty, false, null, 0);

        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateWidgets(gemini, media);
    }

    private static void ToggleTheme()
    {
        if (_compositor is null) return;
        _activeTheme = _activeTheme.IsDark ? _lightTheme : _darkTheme;
        Settings.ActiveThemeId = _activeTheme.Id;

        string logPath = Path.Combine(AppContext.BaseDirectory, "glassbar.log");
        var oldBrush = _sharedGlassBrush;
        _sharedGlassBrush = CreateGlassBrush(_compositor, _activeTheme, logPath);

        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateTheme(_activeTheme, _sharedGlassBrush);

        oldBrush?.Dispose();
    }

    private static void ToggleCompact()
    {
        if (_sharedGlassBrush is null) return;
        Settings.IsCompactMode = !Settings.IsCompactMode;
        RebuildMonitorBars();
    }

    private static void ToggleFilterByMonitor()
    {
        Settings.FilterWindowsByMonitor = !Settings.FilterWindowsByMonitor;
        OnWindowsChanged();
    }

    private static void ToggleNativeTaskbar()
    {
        Settings.HideNativeTaskbar = !Settings.HideNativeTaskbar;
        if (Settings.HideNativeTaskbar)
            _taskbarController?.HideNativeTaskbar();
        else
            _taskbarController?.RestoreNativeTaskbar();

        RebuildMonitorBars();
    }

    private static void ToggleWidget(string widgetKey)
    {
        switch (widgetKey)
        {
            case "clock": Settings.ShowClockWidget = !Settings.ShowClockWidget; break;
            case "gemini": Settings.ShowGeminiWidget = !Settings.ShowGeminiWidget; break;
            case "media": Settings.ShowMediaCardWidget = !Settings.ShowMediaCardWidget; break;
        }

        foreach (var bar in WindowsByHwnd.Values)
            bar.LayoutAndRender(animateDock: Settings.EnableAnimations);
    }

    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            _taskbarController?.EnsureHidden();
            return 0;
        }

        if (hwnd == _messageHwnd)
        {
            switch (msg)
            {
                case HostWin32.WM_TIMER when (nuint)wParam == WidgetTimerId:
                    _taskbarController?.EnsureHidden();
                    PushWidgetSnapshots();
                    return 0;

                case HostWin32.WM_APP_MEDIA_CHANGED:
                    PushWidgetSnapshots();
                    return 0;

                case HostWin32.WM_DISPLAYCHANGE:
                    RebuildMonitorBars();
                    return 0;

                case HostWin32.WM_HOTKEY when (int)wParam == ExitHotKeyId || (int)wParam == RestoreHotKeyId:
                    HostWin32.PostQuitMessage(0);
                    return 0;
            }
            return HostWin32.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        if (WindowsByHwnd.TryGetValue(hwnd, out var barWindow))
            return barWindow.HandleMessage(msg, wParam, lParam);

        return HostWin32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void Shutdown()
    {
        _geminiProvider?.Save();
        _windowTracker?.Dispose();
        _mediaProvider?.Dispose();

        // Always restore the native Windows 11 taskbar cleanly!
        _taskbarController?.Dispose();

        foreach (var bar in WindowsByHwnd.Values.ToList())
            bar.Dispose();
        WindowsByHwnd.Clear();

        if (_messageHwnd != 0)
        {
            HostWin32.KillTimer(_messageHwnd, WidgetTimerId);
            HostWin32.UnregisterHotKey(_messageHwnd, ExitHotKeyId);
            HostWin32.UnregisterHotKey(_messageHwnd, RestoreHotKeyId);
            HostWin32.DestroyWindow(_messageHwnd);
            _messageHwnd = 0;
        }

        _sharedGlassBrush?.Dispose();
        _d2d?.Dispose();
        _compositor?.Dispose();
        if (_dispatcherController != 0)
        {
            Marshal.Release(_dispatcherController);
            _dispatcherController = 0;
        }
    }

    private static void Log(string path, string message)
    {
        try
        {
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch { }
    }
}
