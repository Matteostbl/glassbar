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

    private static readonly Dictionary<nint, GlassBarWindow> WindowsByHwnd = [];
    private static readonly MonitorManager MonitorManager = new();
    private static readonly GlassBarSettings Settings = new();

    private static HostWin32.WndProcDelegate? _wndProcDelegate;
    private static nint _dispatcherController;
    private static Compositor? _compositor;
    private static Direct2DContext? _d2d;
    private static CompositionBrush? _sharedGlassBrush;
    private static WindowTracker? _windowTracker;
    private static SystemStatsProvider? _statsProvider;
    private static CoreAudioProvider? _audioProvider;
    private static MediaSessionProvider? _mediaProvider;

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

            _messageHwnd = HostWin32.CreateWindowExW(
                0, WindowClassName, "GlassBarCoordinator", 0,
                0, 0, 0, 0, 0, 0, HostWin32.GetModuleHandleW(null), 0);

            HostWin32.RegisterHotKey(
                _messageHwnd,
                ExitHotKeyId,
                HostWin32.MOD_CONTROL | HostWin32.MOD_ALT | HostWin32.MOD_SHIFT,
                HostWin32.VK_Q);

            _statsProvider = new SystemStatsProvider();
            _statsProvider.Sample(); // Prime baseline
            _audioProvider = new CoreAudioProvider();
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
            PushWidgetSnapshots(advanceWave: false);

            Log(logPath, $"GlassBar Unified Crystal Dock started on {WindowsByHwnd.Count} monitor(s).");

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
                onToggleWidget: ToggleWidget,
                onReloadMonitors: RebuildMonitorBars,
                onQuit: () => HostWin32.PostQuitMessage(0),
                onVolumeScroll: delta =>
                {
                    _audioProvider?.AdjustVolume(delta);
                    PushWidgetSnapshots(advanceWave: true);
                },
                onVolumeMuteToggle: () =>
                {
                    _audioProvider?.ToggleMute();
                    PushWidgetSnapshots(advanceWave: false);
                },
                onMediaPlayPause: () => _mediaProvider?.TogglePlayPause(),
                onMediaSkip: next =>
                {
                    if (next) _mediaProvider?.NextTrack();
                    else _mediaProvider?.PreviousTrack();
                });

            WindowsByHwnd[bar.Hwnd] = bar;
        }

        if (_windowTracker is not null)
            OnWindowsChanged();

        PushWidgetSnapshots(advanceWave: false);
    }

    private static void OnWindowsChanged()
    {
        if (_windowTracker is null) return;
        var windows = _windowTracker.CurrentWindows;
        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateWindows(windows);
    }

    private static void PushWidgetSnapshots(bool advanceWave)
    {
        var stats = _statsProvider?.Sample() ?? new SystemStatsSnapshot(0, 0, 0, 0);
        var audio = _audioProvider?.Sample() ?? new AudioSnapshot(0, true, false);
        var media = _mediaProvider?.Current ?? new MediaSnapshot(false, string.Empty, string.Empty, false, null, 0);

        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateWidgets(stats, audio, media, advanceWave);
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
        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateTheme(_activeTheme, _sharedGlassBrush);
    }

    private static void ToggleFilterByMonitor()
    {
        Settings.FilterWindowsByMonitor = !Settings.FilterWindowsByMonitor;
        OnWindowsChanged();
    }

    private static void ToggleWidget(string widgetKey)
    {
        switch (widgetKey)
        {
            case "stats": Settings.ShowSystemStatsWidget = !Settings.ShowSystemStatsWidget; break;
            case "media": Settings.ShowMediaCardWidget = !Settings.ShowMediaCardWidget; break;
            case "volume": Settings.ShowLiquidVolumeWidget = !Settings.ShowLiquidVolumeWidget; break;
        }

        foreach (var bar in WindowsByHwnd.Values)
            bar.LayoutAndRender(animateDock: Settings.EnableAnimations);
    }

    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (hwnd == _messageHwnd)
        {
            switch (msg)
            {
                case HostWin32.WM_TIMER when (nuint)wParam == WidgetTimerId:
                    PushWidgetSnapshots(advanceWave: true);
                    return 0;

                case HostWin32.WM_APP_MEDIA_CHANGED:
                    PushWidgetSnapshots(advanceWave: false);
                    return 0;

                case HostWin32.WM_DISPLAYCHANGE:
                    RebuildMonitorBars();
                    return 0;

                case HostWin32.WM_HOTKEY when (int)wParam == ExitHotKeyId:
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
        _windowTracker?.Dispose();
        _mediaProvider?.Dispose();
        _audioProvider?.Dispose();

        foreach (var bar in WindowsByHwnd.Values.ToList())
            bar.Dispose();
        WindowsByHwnd.Clear();

        if (_messageHwnd != 0)
        {
            HostWin32.KillTimer(_messageHwnd, WidgetTimerId);
            HostWin32.UnregisterHotKey(_messageHwnd, ExitHotKeyId);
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
