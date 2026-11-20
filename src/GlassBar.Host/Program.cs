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
    private static BackgroundAppsScanner? _bgAppsScanner;
    private static GeminiUsageProvider? _geminiProvider;
    private static MediaSessionProvider? _mediaProvider;
    private static CoreAudioProvider? _audioProvider;
    private static MonitorBrightnessProvider? _brightnessProvider;
    private static NetworkStatusProvider? _networkProvider;
    private static GlassPopupWindow? _activePopup;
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

            _bgAppsScanner = new BackgroundAppsScanner();
            _geminiProvider = new GeminiUsageProvider();
            _audioProvider = new CoreAudioProvider();
            _brightnessProvider = new MonitorBrightnessProvider();
            _networkProvider = new NetworkStatusProvider();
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

            Log(logPath, $"GlassBar active on {WindowsByHwnd.Count} monitor(s) with per-monitor work-area protection.");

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
        CloseActivePopup();
        _taskbarController?.ClearAllReservedWorkAreas();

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
                onShowThemedMenu: ShowThemedContextMenu,
                onShowAppContextMenu: ShowAppContextMenu,
                onShowBackgroundApps: ShowBackgroundAppsFlyout,
                onShowAudioFlyout: ShowAudioFlyout,
                onShowBrightnessFlyout: ShowBrightnessFlyout,
                onToggleTheme: ToggleTheme,
                onOpenGeminiDashboard: () => _geminiProvider?.OpenDashboard(),
                onAdjustGeminiPercent: delta =>
                {
                    _geminiProvider?.AdjustSessionPercent(delta);
                    PushWidgetSnapshots();
                },
                onMediaPlayPause: () => _mediaProvider?.TogglePlayPause(),
                onMediaSkip: next =>
                {
                    if (next) _mediaProvider?.NextTrack();
                    else _mediaProvider?.PreviousTrack();
                },
                onVolumeScroll: delta =>
                {
                    _audioProvider?.AdjustVolume(delta);
                    PushWidgetSnapshots();
                },
                onVolumeMuteToggle: () =>
                {
                    _audioProvider?.ToggleMute();
                    PushWidgetSnapshots();
                },
                onBrightnessScroll: (hMon, delta) => _brightnessProvider?.AdjustBrightness(hMon, delta));

            WindowsByHwnd[bar.Hwnd] = bar;

            // Reserve bottom work area on EVERY monitor (Primary, Secondary, AND Vertical monitor!)
            if (Settings.HideNativeTaskbar)
            {
                _taskbarController?.RegisterMonitorReservation(monitor, bar.Hwnd, bar.ReservedBottomHeightPx, HostWin32.WM_APP_APPBAR_CALLBACK);
            }
        }

        _brightnessProvider?.PrimeMonitorsAsync(monitors.Select(m => m.Handle));

        if (_windowTracker is not null)
            OnWindowsChanged();

        PushWidgetSnapshots();
    }

    private static void CloseActivePopup()
    {
        if (_activePopup is not null)
        {
            var popup = _activePopup;
            _activePopup = null;
            popup.Dispose();
        }
    }

    private static void ShowAppContextMenu(GlassBarWindow sourceBar, GlassBar.Core.Models.TrackedWindow app, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        CloseActivePopup();

        string header = string.IsNullOrWhiteSpace(app.ProcessName) ? app.Title : app.ProcessName;
        if (header.Length > 28) header = header[..27] + "…";

        var items = new List<GlassMenuEntry>
        {
            new(app.IsMinimized ? "Restaurer la fenêtre" : (app.IsActive ? "Réduire la fenêtre" : "Afficher au premier plan"),
                OnClick: () => WindowTracker.ActivateOrToggleMinimize(app.Hwnd)),
            new("Fermer la fenêtre", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => WindowTracker.CloseWindow(app.Hwnd)),
            new(string.Empty, IsSeparator: true),
            new("⚙  Options GlassBar",
                OnClick: () => ShowThemedContextMenu(sourceBar, anchorX, anchorY))
        };

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName,
            sourceBar.Monitor,
            anchorX,
            anchorY,
            _compositor,
            _d2d,
            _sharedGlassBrush,
            _activeTheme,
            items,
            onClosed: () => _activePopup = null,
            headerTitle: header);
    }

    private static void ShowAudioFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _audioProvider is null)
            return;

        CloseActivePopup();

        var snap = _audioProvider.Sample();
        _activePopup = GlassPopupWindow.ShowAudioControl(
            WindowClassName,
            sourceBar.Monitor,
            anchorX,
            anchorY,
            _compositor,
            _d2d,
            _sharedGlassBrush,
            _activeTheme,
            snap,
            onSetVolume: pct =>
            {
                _audioProvider.SetVolume(pct);
                PushWidgetSnapshots();
            },
            onToggleMute: () =>
            {
                _audioProvider.ToggleMute();
                PushWidgetSnapshots();
            },
            onClosed: () => _activePopup = null);
    }

    private static void ShowBrightnessFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _brightnessProvider is null)
            return;

        CloseActivePopup();

        nint hMon = sourceBar.Monitor.Handle;
        int current = _brightnessProvider.GetBrightness(hMon);

        _activePopup = GlassPopupWindow.ShowBrightnessControl(
            WindowClassName,
            sourceBar.Monitor,
            anchorX,
            anchorY,
            _compositor,
            _d2d,
            _sharedGlassBrush,
            _activeTheme,
            current,
            onSetBrightness: pct => _brightnessProvider.SetBrightness(hMon, pct),
            onClosed: () => _activePopup = null);
    }

    private static void ShowBackgroundAppsFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _bgAppsScanner is null)
            return;

        CloseActivePopup();

        var visiblePids = (_windowTracker?.CurrentWindows ?? []).Select(w => w.ProcessId).ToHashSet();
        var bgApps = _bgAppsScanner.ScanBackgroundApps(visiblePids);

        _activePopup = GlassPopupWindow.ShowBackgroundApps(
            WindowClassName,
            sourceBar.Monitor,
            anchorX,
            anchorY,
            _compositor,
            _d2d,
            _sharedGlassBrush,
            _activeTheme,
            bgApps,
            onOpenSettingsMenu: () => ShowThemedContextMenu(sourceBar, anchorX, anchorY),
            onClosed: () => _activePopup = null);
    }

    private static void ShowThemedContextMenu(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        CloseActivePopup();

        var items = new List<GlassMenuEntry>
        {
            new(_activeTheme.IsDark ? "Passer au verre Crystal Clair" : "Passer au verre Crystal Sombre",
                OnClick: ToggleTheme),
            new("Mode Compact", IsChecked: Settings.IsCompactMode, OnClick: ToggleCompact),
            new("Filtrer les apps par écran", IsChecked: Settings.FilterWindowsByMonitor, OnClick: ToggleFilterByMonitor),
            new("Remplacer la barre Windows native", IsChecked: Settings.HideNativeTaskbar, OnClick: ToggleNativeTaskbar),
            new(string.Empty, IsSeparator: true),
            new("Widget : Usage Gemini", IsChecked: Settings.ShowGeminiWidget, OnClick: () => ToggleWidget("gemini")),
            new("Widget : Lecteur Média / Calendrier", IsChecked: Settings.ShowMediaCardWidget, OnClick: () => ToggleWidget("media")),
            new("Widget : Réseau & Son", IsChecked: Settings.ShowSystemClusterWidget, OnClick: () => ToggleWidget("system")),
            new("Widget : Date & Heure", IsChecked: Settings.ShowClockWidget, OnClick: () => ToggleWidget("clock")),
            new(string.Empty, IsSeparator: true),
            new("Ouvrir le tableau de bord Gemini", OnClick: () => _geminiProvider?.OpenDashboard()),
            new("Réinitialiser la session Gemini (0%)", OnClick: () => { _geminiProvider?.ResetSession(); PushWidgetSnapshots(); }),
            new($"Recharger les écrans ({sourceBar.Monitor.FriendlyName})", OnClick: RebuildMonitorBars),
            new(string.Empty, IsSeparator: true),
            new("Quitter & restaurer Windows", IsDanger: true, Shortcut: "Ctrl+Alt+Shift+Q", OnClick: () => HostWin32.PostQuitMessage(0))
        };

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName,
            sourceBar.Monitor,
            anchorX,
            anchorY,
            _compositor,
            _d2d,
            _sharedGlassBrush,
            _activeTheme,
            items,
            onClosed: () => _activePopup = null);
    }

    private static void UpdateFullscreenVisibility()
    {
        foreach (var bar in WindowsByHwnd.Values)
        {
            bool isFs = FullscreenDetector.IsMonitorCoveredByTrueFullscreen(bar.Monitor);
            bar.SetHiddenForFullscreen(isFs);
        }
    }

    private static void OnWindowsChanged()
    {
        if (_windowTracker is null) return;
        UpdateFullscreenVisibility();
        var windows = _windowTracker.CurrentWindows;
        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateWindows(windows);
    }

    private static void PushWidgetSnapshots()
    {
        var allWindows = _windowTracker?.CurrentWindows ?? [];
        nint fgHwnd = NativeWin32.GetForegroundWindow();
        var activeWin = allWindows.FirstOrDefault(w => w.Hwnd == fgHwnd) ?? allWindows.FirstOrDefault(w => w.IsActive);
        bool anyGeminiOpen = allWindows.Any(w => GeminiUsageProvider.IsGeminiWindow(w.Title, w.ProcessName));

        var gemini = _geminiProvider?.Tick(activeWin?.Title, activeWin?.ProcessName, anyGeminiOpen)
                     ?? new GeminiUsageSnapshot(0, 0, "0m", "Lun", false);
        var media = _mediaProvider?.Current
                    ?? new MediaSnapshot(false, string.Empty, string.Empty, false, null, 0);
        var audio = _audioProvider?.Sample()
                    ?? new AudioSnapshot(0, true, false);
        var network = _networkProvider?.Sample()
                    ?? new NetworkSnapshot(NetworkKind.Offline, "Hors ligne", false);

        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateWidgets(gemini, media, audio, network);

        _activePopup?.UpdateAudioSnapshot(audio);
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
            case "system": Settings.ShowSystemClusterWidget = !Settings.ShowSystemClusterWidget; break;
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

        if (_activePopup is not null && hwnd == _activePopup.Hwnd)
            return _activePopup.HandleMessage(msg, wParam, lParam);

        if (hwnd == _messageHwnd)
        {
            switch (msg)
            {
                case HostWin32.WM_TIMER when (nuint)wParam == WidgetTimerId:
                    _taskbarController?.EnsureHidden();
                    _taskbarController?.EnforceWorkAreas();
                    UpdateFullscreenVisibility();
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
        CloseActivePopup();
        _geminiProvider?.Save();
        _windowTracker?.Dispose();
        _mediaProvider?.Dispose();
        _audioProvider?.Dispose();
        _brightnessProvider?.Dispose();
        _bgAppsScanner?.Dispose();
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
