using System.Diagnostics;
using System.Runtime.InteropServices;
using GlassBar.Core.Config;
using GlassBar.Core.DesignSystem;
using GlassBar.Core.Models;
using GlassBar.Rendering;
using GlassBar.Shell;
using GlassBar.Widgets;
using Windows.UI.Composition;

namespace GlassBar.Host;

internal static class Program
{
    private const string WindowClassName = "GlassBarLiquidGlassHostWindow";
    private const nuint WidgetTimerId = 2001;
    private const nuint CalendarTimerId = 2002;
    private const nuint WeatherTimerId = 2003;
    private const nuint StartGifTimerId = 2004;
    private const int ExitHotKeyId = 9001;
    private const int RestoreHotKeyId = 9002;

    private static readonly Dictionary<nint, GlassBarWindow> WindowsByHwnd = [];
    private static readonly Dictionary<string, int> OpenAppFirstSeenOrder = new(StringComparer.OrdinalIgnoreCase);
    private static int _openAppOrderCounter;
    private static readonly MonitorManager MonitorManager = new();
    private static GlassBarSettings Settings = new();

    private static HostWin32.WndProcDelegate? _wndProcDelegate;
    private static nint _dispatcherController;
    private static Compositor? _compositor;
    private static Direct2DContext? _d2d;
    private static CompositionBrush? _sharedGlassBrush;
    private static WindowTracker? _windowTracker;
    private static WindowsKeyInterceptor? _winKeyInterceptor;
    private static NativeTaskbarController? _taskbarController;
    private static PinnedAppsStore? _pinnedStore;
    private static StartFavoritesStore? _startFavoritesStore;
    private static StartCategoriesStore? _startCategoriesStore;
    private static PinnedAppIconService? _pinnedIcons;
    private static BackgroundAppsScanner? _bgAppsScanner;
    private static MediaSessionProvider? _mediaProvider;
    private static GoogleCalendarProvider? _calendarProvider;
    private static CoreAudioProvider? _audioProvider;
    private static MonitorBrightnessProvider? _brightnessProvider;
    private static NetworkStatusProvider? _networkProvider;
    private static WeatherProvider? _weatherProvider;
    private static GlassPopupWindow? _activePopup;
    private static GlassStartMenuWindow? _startMenu;
    private static GlassAgendaWindow? _agendaWindow;
    private static GlassAudioWindow? _audioWindow;
    private static GlassBrightnessWindow? _brightnessWindow;
    private static GlassNetworkWindow? _networkWindow;
    private static GlassControlCenterWindow? _controlCenter;
    private static GlassBackgroundAppsWindow? _bgAppsWindow;
    private static GlassCalendarWindow? _clockCalendarWindow;
    private static GlassWindowPickerWindow? _windowPicker;
    private static GlassNotificationCenterWindow? _notificationCenter;
    private static readonly List<GlassNotificationToast> ActiveToasts = [];
    private static readonly List<GlassNotificationItem> NotificationHistory = [];
    private static readonly Dictionary<string, int> LastAppUnreadCounts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DateTime> LastAppBannerTimes = new(StringComparer.OrdinalIgnoreCase);
    private static bool _hasBaselineAppUnread;
    private static GlassSettingsWindow? _settingsWindow;
    private static readonly HashSet<string> NotifiedEventKeys = new(StringComparer.OrdinalIgnoreCase);
    private static uint _taskbarCreatedMsg;
    private static uint _shellHookMsg;

    private static GlassTheme _darkTheme = GlassTheme.CreateDarkDefault();
    private static GlassTheme _lightTheme = GlassTheme.CreateLightDefault();
    private static GlassTheme _activeTheme = _darkTheme;
    private static nint _messageHwnd;
    private static HighResFramePacer? _framePacer;
    private static GenieEffectCoordinator? _genieCoordinator;
    private static bool _startGifTimerRunning;
    private static int _lastStartGifFrame = -1;

    [STAThread]
    private static void Main()
    {
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, name: @"Local\GlassBar_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
            return;

        string logPath = Path.Combine(AppContext.BaseDirectory, "glassbar.log");
        try
        {
            MonitorManager.EnablePerMonitorDpiV2();
            Settings = GlassBarSettings.Load();
            LoadThemes();

            _dispatcherController = CompositionInterop.EnsureDispatcherQueueController();
            _compositor = new Compositor();
            _d2d = new Direct2DContext(_compositor);
            _sharedGlassBrush = CreateGlassBrush(_compositor, _activeTheme, logPath);

            RegisterWindowClass();
            _taskbarCreatedMsg = NativeTaskbarController.RegisterWindowMessageW("TaskbarCreated");
            _shellHookMsg = NativeTaskbarController.RegisterWindowMessageW("SHELLHOOK");

            _messageHwnd = HostWin32.CreateWindowExW(
                0, WindowClassName, "GlassBarCoordinator", 0,
                0, 0, 0, 0, 0, 0, HostWin32.GetModuleHandleW(null), 0);

            HostWin32.RegisterShellHookWindow(_messageHwnd);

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

            _pinnedStore = new PinnedAppsStore();
            _startFavoritesStore = new StartFavoritesStore();
            _startCategoriesStore = new StartCategoriesStore();
            _pinnedIcons = new PinnedAppIconService();
            _bgAppsScanner = new BackgroundAppsScanner();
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

            _calendarProvider = new GoogleCalendarProvider();
            _calendarProvider.CalendarChanged += () =>
            {
                if (_messageHwnd != 0)
                    HostWin32.PostMessageW(_messageHwnd, HostWin32.WM_APP_CALENDAR_CHANGED, 0, 0);
            };
            _ = _calendarProvider.RefreshAsync();

            _weatherProvider = new WeatherProvider();
            _weatherProvider.WeatherChanged += () =>
            {
                if (_messageHwnd != 0)
                    HostWin32.PostMessageW(_messageHwnd, HostWin32.WM_APP_CALENDAR_CHANGED, 0, 0);
            };
            _ = _weatherProvider.RefreshAsync();

            HostWin32.SetTimer(_messageHwnd, WidgetTimerId, 1000, 0);
            HostWin32.SetTimer(_messageHwnd, CalendarTimerId, 90_000, 0); // Sync Google Calendars live every 90s
            HostWin32.SetTimer(_messageHwnd, WeatherTimerId, 900_000, 0); // Refresh live weather every 15 min

            _windowTracker = new WindowTracker();
            _windowTracker.WindowsChanged += OnWindowsChanged;
            _genieCoordinator = new GenieEffectCoordinator(
                WindowClassName,
                _compositor,
                _d2d,
                () => Settings,
                onAnimationStarted: () => _framePacer?.Start());
            _windowTracker.WindowMinimizeStarting += hwnd => _genieCoordinator?.OnExternalMinimizeStart(hwnd);
            _windowTracker.WindowMinimizeEnded += hwnd => _genieCoordinator?.OnExternalMinimizeEnd(hwnd);
            _windowTracker.WindowDestroyed += hwnd => _genieCoordinator?.OnWindowDestroyed(hwnd);
            _windowTracker.Start();

            _winKeyInterceptor = new WindowsKeyInterceptor(
                onSoloWindowsKeyTap: () =>
                {
                    if (_messageHwnd != 0)
                        HostWin32.PostMessageW(_messageHwnd, HostWin32.WM_APP_TOGGLE_START_MENU, 0, 0);
                },
                enabled: Settings.UseGlassStartMenu);

            // Seed fixed pinned apps once on first run from Explorateur + currently open apps
            if (_pinnedStore.IsFirstRunEmpty)
            {
                var seeds = PinnedAppIconService.DiscoverInitialPins(_windowTracker.CurrentWindows);
                _pinnedStore.SeedDefaultsIfNeeded(seeds);
            }

            RebuildMonitorBars();
            PushWidgetSnapshots();

            Log(logPath, $"GlassBar macOS/iOS Glassmorphism started on {WindowsByHwnd.Count} monitor(s) with {_pinnedStore.Items.Count} fixed pinned apps.");

            _ = AppUpdates.MonitorAsync(_messageHwnd);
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
        _activeTheme = BuildEffectiveTheme();
    }

    private static GlassTheme BuildEffectiveTheme()
    {
        GlassTheme baseTheme = Settings.ActiveThemeId == _lightTheme.Id ? _lightTheme : _darkTheme;
        byte tintAlpha = (byte)Math.Clamp(MathF.Round((Settings.TintOpacityPercent / 100f) * 255f), 0, 255);
        string tintRgb = baseTheme.IsDark ? "090B10" : "F2F6FC";

        return new GlassTheme
        {
            Name = baseTheme.Name,
            Id = baseTheme.Id,
            IsDark = baseTheme.IsDark,
            Glass = new GlassMaterialTokens
            {
                BlurRadius = Settings.BlurRadius,
                FrostIntensity = Settings.FrostIntensityPercent / 100f,
                MenuBackgroundOpacity = Settings.MenuBackgroundOpacityPercent / 100f,
                Saturation = Settings.Saturation,
                TintColor = $"#{tintAlpha:X2}{tintRgb}",
                InnerSheenTopColor = baseTheme.Glass.InnerSheenTopColor,
                InnerSheenBottomColor = baseTheme.Glass.InnerSheenBottomColor,
                RimHighlightTopColor = baseTheme.Glass.RimHighlightTopColor,
                RimHighlightBottomColor = baseTheme.Glass.RimHighlightBottomColor,
                RimThickness = baseTheme.Glass.RimThickness,
                ShadowOpacity = baseTheme.Glass.ShadowOpacity,
                ShadowBlurRadius = baseTheme.Glass.ShadowBlurRadius,
                ShadowOffsetY = baseTheme.Glass.ShadowOffsetY
            },
            Typography = new TypographyTokens
            {
                FontFamily = string.IsNullOrWhiteSpace(Settings.FontFamily) ? "Outfit" : Settings.FontFamily,
                PrimaryTextColor = baseTheme.Typography.PrimaryTextColor,
                SecondaryTextColor = baseTheme.Typography.SecondaryTextColor,
                AccentColor = string.IsNullOrWhiteSpace(Settings.AccentColorHex) ? baseTheme.Typography.AccentColor : Settings.AccentColorHex
            },
            Layout = new LayoutTokens
            {
                CapsuleHeight = Settings.CapsuleHeight,
                CompactCapsuleHeight = Math.Max(40f, Settings.CapsuleHeight - 10f),
                CornerRadius = Settings.CornerRadius,
                BottomMargin = baseTheme.Layout.BottomMargin,
                SideMargin = baseTheme.Layout.SideMargin,
                CapsuleGap = baseTheme.Layout.CapsuleGap,
                HorizontalPadding = baseTheme.Layout.HorizontalPadding,
                IconSize = Settings.IconSize,
                IconSlotWidth = Math.Max(36f, Settings.IconSize + 14f),
                IconSlotGap = baseTheme.Layout.IconSlotGap
            },
            Motion = new MotionTokens
            {
                HoverScale = Settings.HoverScale,
                SpringDampingRatio = baseTheme.Motion.SpringDampingRatio,
                SpringPeriodMs = baseTheme.Motion.SpringPeriodMs
            }
        };
    }

    private static void ApplyLiveAppearanceChange()
    {
        if (_compositor is null) return;
        _activeTheme = BuildEffectiveTheme();

        string logPath = Path.Combine(AppContext.BaseDirectory, "glassbar.log");
        var oldBrush = _sharedGlassBrush;
        _sharedGlassBrush = CreateGlassBrush(_compositor, _activeTheme, logPath);

        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateTheme(_activeTheme, _sharedGlassBrush);

        if (_winKeyInterceptor is not null)
            _winKeyInterceptor.IsEnabled = Settings.UseGlassStartMenu;

        _settingsWindow?.UpdateTheme(_activeTheme, _sharedGlassBrush);
        _controlCenter?.UpdateTheme(_activeTheme, _sharedGlassBrush);
        _startMenu?.UpdateTheme(_activeTheme, _sharedGlassBrush);
        _notificationCenter?.UpdateTheme(_activeTheme, _sharedGlassBrush);
        foreach (var toast in ActiveToasts)
            toast.UpdateTheme(_activeTheme, _sharedGlassBrush);
        oldBrush?.Dispose();
    }

    private static void OpenSettingsWindow(GlassBarWindow sourceBar)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null ||
            _pinnedStore is null || _pinnedIcons is null || _calendarProvider is null)
            return;

        CloseActivePopup();

        if (_settingsWindow is not null)
        {
            HostWin32.SetForegroundWindow(_settingsWindow.Hwnd);
            return;
        }

        _settingsWindow = new GlassSettingsWindow(
            WindowClassName,
            sourceBar.Monitor,
            _compositor,
            _d2d,
            _sharedGlassBrush,
            _activeTheme,
            Settings,
            _pinnedStore,
            _pinnedIcons,
            _calendarProvider,
            onAppearanceChanged: ApplyLiveAppearanceChange,
            onLayoutOrMonitorsChanged: RebuildMonitorBars,
            onToggleNativeTaskbar: ToggleNativeTaskbar,
            onPinnedAppsChanged: RefreshDockAppsOnAllBars,
            onPasteCalendarIcs: PasteCalendarFromClipboard,
            onTestCalendarToast: ShowTestCalendarNotification,
            onQuit: () => HostWin32.PostQuitMessage(0),
            onClosed: () =>
            {
                _settingsWindow = null;
                RefreshDockAppsOnAllBars();
            });
        RefreshDockAppsOnAllBars();
    }

    private static void PasteCalendarFromClipboard()
    {
        if (_calendarProvider is null) return;
        string? clip = HostWin32.ReadClipboardText();
        if (!string.IsNullOrWhiteSpace(clip))
        {
            _ = Task.Run(async () =>
            {
                var res = await _calendarProvider.AddCalendarUrlAsync(clip);
                Log(Path.Combine(AppContext.BaseDirectory, "glassbar.log"), $"Calendar sync: {res.Message}");
            });
        }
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

        _framePacer?.Dispose();
        _framePacer = null;
        foreach (var bar in WindowsByHwnd.Values.ToList())
            bar.Dispose();
        WindowsByHwnd.Clear();

        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        var monitors = MonitorManager.GetMonitors();
        int targetHz = monitors.Count > 0 ? monitors.Max(m => m.RefreshRateHz) : 144;
        _framePacer?.Dispose();
        _framePacer = new HighResFramePacer(_messageHwnd, HostWin32.WM_APP_VSYNC_TICK, targetHz, $"GlassBarPacer-{targetHz}Hz");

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
                onShowNetworkFlyout: ShowNetworkFlyout,
                onShowAudioFlyout: ShowAudioFlyout,
                onShowBrightnessFlyout: ShowBrightnessFlyout,
                onShowCalendarFlyout: ShowCalendarFlyout,
                onShowStartMenu: ShowStartMenu,
                onReorderPinnedApp: (fromIdx, toIdx) =>
                {
                    if (_pinnedStore is not null && _pinnedStore.MoveTo(fromIdx, toIdx))
                    {
                        RefreshDockAppsOnAllBars();
                        _settingsWindow?.RefreshUi();
                    }
                },
                onReorderSection: (sourceId, targetId) =>
                {
                    if (Settings.MoveSection(sourceId, targetId))
                    {
                        foreach (var b in WindowsByHwnd.Values)
                            b.LayoutAndRender(animateDock: false);
                    }
                },
                onSectionOrderCommitted: () => Settings.Save(),
                onShowClockCalendar: ShowClockCalendarFlyout,
                onOpenSettings: OpenSettingsWindow,
                onShowWindowPicker: ShowWindowPicker,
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
                onBrightnessScroll: (hMon, delta) =>
                {
                    _brightnessProvider?.AdjustBrightness(hMon, delta);
                    PushWidgetSnapshots();
                },
                onToggleRevealDesktop: bar =>
                {
                    CloseActivePopup();
                    if (_windowTracker is not null)
                    {
                        if (_genieCoordinator is not null)
                            _genieCoordinator.ToggleRevealDesktop(bar.Monitor.Handle, _windowTracker);
                        else
                            _windowTracker.ToggleRevealDesktop(bar.Monitor.Handle);
                    }
                });

            bar.CanAssertTopmost = () => !HasAnyOpenOverlayWindow();
            bar.OnAnimationStarted = () => _framePacer?.Start();
            bar.OnActivateOrToggleWindow = hwnd =>
            {
                if (_genieCoordinator is not null)
                    _genieCoordinator.ActivateOrToggleMinimize(hwnd);
                else
                    WindowTracker.ActivateOrToggleMinimize(hwnd);
            };
            bar.OnShowStartContextMenu = ShowStartButtonContextMenu;
            bar.OnShowControlCenter = (b, ax, ay) => ShowControlCenter(b, ax, ay, ControlCenterView.Main);
            bar.OnShowNotifications = ShowNotificationCenter;
            bar.SetNotificationIndicator(NotificationHistory.Count);
            bar.OnStartButtonWidthChanged = (newWidthDip, committed) =>
            {
                Settings.StartButtonWidth = newWidthDip;
                foreach (var b in WindowsByHwnd.Values)
                    b.LayoutAndRender(animateDock: false, isLiveFrame: !committed);
                if (committed)
                    Settings.Save();
            };
            WindowsByHwnd[bar.Hwnd] = bar;
            int hrHostBackdrop = CompositionInterop.EnableHostBackdropBrush(bar.Hwnd);
            Log(Path.Combine(AppContext.BaseDirectory, "glassbar.log"), $"Monitor {monitor.DeviceName} ({monitor.RefreshRateHz}Hz, pacer {targetHz}Hz): DWMWA_USE_HOSTBACKDROPBRUSH hr=0x{hrHostBackdrop:X8}");

            if (Settings.HideNativeTaskbar)
            {
                _taskbarController?.RegisterMonitorReservation(monitor, bar.Hwnd, bar.ReservedBottomHeightPx, HostWin32.WM_APP_APPBAR_CALLBACK);
            }
        }

        _genieCoordinator?.RebuildMonitors(WindowsByHwnd.Values);
        _brightnessProvider?.PrimeMonitorsAsync(monitors.Select(m => m.Handle));
        _ = Task.Run(() => StartMenuAppsScanner.GetInstalledApps());

        RefreshDockAppsOnAllBars();
        PushWidgetSnapshots();
        SyncStartGifTimer();
    }

    private static void SyncStartGifTimer()
    {
        if (_messageHwnd == 0 || _d2d is null) return;
        var media = _d2d.GetOrLoadStartMedia(Settings.StartButtonImagePath);
        bool needTimer = media is { IsAnimated: true };
        if (needTimer && !_startGifTimerRunning)
        {
            _lastStartGifFrame = -1;
            HostWin32.SetTimer(_messageHwnd, StartGifTimerId, 25, 0);
            _startGifTimerRunning = true;
        }
        else if (!needTimer && _startGifTimerRunning)
        {
            HostWin32.KillTimer(_messageHwnd, StartGifTimerId);
            _startGifTimerRunning = false;
            _lastStartGifFrame = -1;
        }
    }

    private static void ShowStartButtonContextMenu(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        CloseActivePopup();

        bool hasCustomMedia = !string.IsNullOrWhiteSpace(Settings.StartButtonImagePath);

        var items = new List<GlassMenuEntry>
        {
            new("Changer l’image / GIF…", Icon: GlassMenuIcon.Image, OnClick: () =>
            {
                string? picked = HostWin32.BrowseForImageOrGif(0);
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    Settings.StartButtonImagePath = picked;
                    Settings.Save();
                    SyncStartGifTimer();
                    foreach (var b in WindowsByHwnd.Values)
                        b.RedrawForStartMediaChange();
                }
            }),
            new("Remplir", IsChecked: Settings.StartButtonImageFill, OnClick: () =>
            {
                Settings.StartButtonImageFill = true;
                Settings.Save();
                foreach (var b in WindowsByHwnd.Values)
                    b.RedrawForStartMediaChange();
            }),
            new("Image entière", IsChecked: !Settings.StartButtonImageFill, OnClick: () =>
            {
                Settings.StartButtonImageFill = false;
                Settings.Save();
                foreach (var b in WindowsByHwnd.Values)
                    b.RedrawForStartMediaChange();
            })
        };

        if (hasCustomMedia)
        {
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Réinitialiser le logo", IsDanger: true, OnClick: () =>
            {
                Settings.StartButtonImagePath = null;
                Settings.Save();
                SyncStartGifTimer();
                foreach (var b in WindowsByHwnd.Values)
                    b.RedrawForStartMediaChange();
            }));
        }

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items, onClosed: () => _activePopup = null);
    }

    private static string GetWindowIdentityKey(TrackedWindow win)
    {
        if (!string.IsNullOrWhiteSpace(win.AppUserModelId))
            return $"aumid:{win.AppUserModelId.Trim()}";
        if (win.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            return $"uwp:{win.Title}";
        string canonicalExe = ResolveCanonicalLauncherPath(win);
        if (!string.IsNullOrWhiteSpace(canonicalExe))
            return $"exe:{canonicalExe.Trim()}";
        return $"proc:{win.ProcessName}:{win.Hwnd}";
    }

    private static string? ExtractRelaunchArguments(TrackedWindow win)
    {
        if (string.IsNullOrWhiteSpace(win.RelaunchCommand))
            return null;

        string cmd = win.RelaunchCommand.Trim();
        if (cmd.StartsWith('"'))
        {
            int endQuote = cmd.IndexOf('"', 1);
            if (endQuote > 0 && endQuote + 1 < cmd.Length)
            {
                string args = cmd[(endQuote + 1)..].Trim();
                return string.IsNullOrWhiteSpace(args) ? null : args;
            }
            return null;
        }

        int space = cmd.IndexOf(' ');
        if (space > 0 && space + 1 < cmd.Length)
        {
            string args = cmd[(space + 1)..].Trim();
            return string.IsNullOrWhiteSpace(args) ? null : args;
        }
        return null;
    }

    private static string? ExtractRelaunchExecutable(TrackedWindow win)
    {
        if (string.IsNullOrWhiteSpace(win.RelaunchCommand))
            return null;

        string cmd = win.RelaunchCommand.Trim();
        string candidate;
        if (cmd.StartsWith('"'))
        {
            int endQuote = cmd.IndexOf('"', 1);
            candidate = endQuote > 1 ? cmd[1..endQuote].Trim() : string.Empty;
        }
        else
        {
            int space = cmd.IndexOf(' ');
            candidate = space > 0 ? cmd[..space].Trim() : cmd;
        }

        return !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate) ? candidate : null;
    }

    private static string ResolveCanonicalLauncherPath(TrackedWindow win)
    {
        // 1. Prefer Windows Shell RelaunchCommand target when present (e.g. Steam CEF -> steam.exe)
        string? relaunchExe = ExtractRelaunchExecutable(win);
        if (!string.IsNullOrWhiteSpace(relaunchExe))
            return relaunchExe;

        // 2. Steam's UI window is hosted inside ...\Steam\bin\cef\cef.win7x64\steamwebhelper.exe;
        //    resolve back to the parent ...\Steam\steam.exe so pinning & launching always opens Steam!
        if (win.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(win.ExecutablePath))
        {
            string? dir = Path.GetDirectoryName(win.ExecutablePath);
            for (int depth = 0; depth < 5 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, "steam.exe");
                if (File.Exists(candidate))
                    return candidate;
                dir = Path.GetDirectoryName(dir);
            }
        }

        return win.ExecutablePath;
    }

    private static bool IsDefaultBrowserProfile(TrackedWindow win)
    {
        if (string.IsNullOrWhiteSpace(win.RelaunchCommand))
            return string.IsNullOrWhiteSpace(win.AppUserModelId) ||
                   !win.AppUserModelId.Contains("Profile", StringComparison.OrdinalIgnoreCase);

        return win.RelaunchCommand.Contains("--profile-directory=\"Default\"", StringComparison.OrdinalIgnoreCase) ||
               win.RelaunchCommand.Contains("--profile-directory=Default", StringComparison.OrdinalIgnoreCase) ||
               !win.RelaunchCommand.Contains("--profile-directory=", StringComparison.OrdinalIgnoreCase);
    }

    private static bool PinMatchesWindow(PinnedAppEntry pin, TrackedWindow win)
    {
        if (!string.IsNullOrWhiteSpace(pin.AppUserModelId))
        {
            return !string.IsNullOrWhiteSpace(win.AppUserModelId) &&
                   string.Equals(pin.AppUserModelId.Trim(), win.AppUserModelId.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        string pinExeName = Path.GetFileNameWithoutExtension(pin.ExecutablePath);
        string canonicalWinExe = ResolveCanonicalLauncherPath(win);
        string canonicalWinProc = string.IsNullOrWhiteSpace(canonicalWinExe)
            ? win.ProcessName
            : Path.GetFileNameWithoutExtension(canonicalWinExe);

        bool sameExe = PinnedAppsStore.PathEquals(win.ExecutablePath, pin.ExecutablePath) ||
                       PinnedAppsStore.PathEquals(canonicalWinExe, pin.ExecutablePath) ||
                       (!string.IsNullOrWhiteSpace(pinExeName) &&
                        (win.ProcessName.Equals(pinExeName, StringComparison.OrdinalIgnoreCase) ||
                         canonicalWinProc.Equals(pinExeName, StringComparison.OrdinalIgnoreCase))) ||
                       (pinExeName.Equals("steam", StringComparison.OrdinalIgnoreCase) &&
                        win.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase));
        if (!sameExe)
            return false;

        if (!string.IsNullOrWhiteSpace(pin.Arguments) &&
            pin.Arguments.Contains("--profile-directory=", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(win.RelaunchCommand) &&
                   win.RelaunchCommand.Contains(pin.Arguments.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    /// <summary>
    /// Builds the dock items list in classic Windows + macOS order:
    /// 1) Fixed Pinned Applications first (matched by AppUserModelID / profile args so multi-profile browsers like
    ///    Brave Perso &amp; Brave Work never swallow each other!)
    /// 2) Currently Open Unpinned Applications (and distinct open profiles like a 2nd Brave profile!) right after
    ///    in stable first-opened order, auto-removed when closed.
    /// </summary>
    private static List<DockAppItem> BuildDockItems()
    {
        var result = new List<DockAppItem>();
        if (_pinnedStore is null || _pinnedIcons is null) return result;

        var openWindows = (_windowTracker?.CurrentWindows ?? [])
            .Where(w => !w.ProcessName.Equals("GlassBar.Host", StringComparison.OrdinalIgnoreCase) &&
                        !w.ProcessName.Equals("GlassBar.Watchdog", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var consumedIdentityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Fixed Pinned Apps (left) — match specific profile/AUMID pins first, then generic pins
        var pinMatches = new TrackedWindow?[_pinnedStore.Items.Count];
        bool IsSpecificPin(PinnedAppEntry p) =>
            !string.IsNullOrWhiteSpace(p.AppUserModelId) ||
            (!string.IsNullOrWhiteSpace(p.Arguments) && p.Arguments.Contains("--profile-directory=", StringComparison.OrdinalIgnoreCase));

        for (int pass = 0; pass < 2; pass++)
        {
            bool wantSpecific = pass == 0;
            for (int i = 0; i < _pinnedStore.Items.Count; i++)
            {
                var pin = _pinnedStore.Items[i];
                if (IsSpecificPin(pin) != wantSpecific) continue;

                var candidates = openWindows
                    .Where(w => !consumedIdentityKeys.Contains(GetWindowIdentityKey(w)) && PinMatchesWindow(pin, w))
                    .ToList();

                TrackedWindow? match = wantSpecific
                    ? (candidates.FirstOrDefault(w => w.IsActive) ?? candidates.FirstOrDefault())
                    : (candidates.FirstOrDefault(w => IsDefaultBrowserProfile(w) && w.IsActive) ??
                       candidates.FirstOrDefault(IsDefaultBrowserProfile) ??
                       candidates.FirstOrDefault(w => w.IsActive) ??
                       candidates.FirstOrDefault());

                pinMatches[i] = match;
                if (match is not null)
                    consumedIdentityKeys.Add(GetWindowIdentityKey(match));
            }
        }

        for (int i = 0; i < _pinnedStore.Items.Count; i++)
        {
            var pin = _pinnedStore.Items[i];
            if (pin.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
            {
                var winSettingsList = openWindows.Where(w =>
                    w.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                    (w.Title.Equals("Paramètres", StringComparison.OrdinalIgnoreCase) ||
                     w.Title.Equals("Settings", StringComparison.OrdinalIgnoreCase))).ToList();
                var winSettings = winSettingsList.FirstOrDefault(w => w.IsActive) ?? winSettingsList.FirstOrDefault();

                if (winSettings is not null)
                    consumedIdentityKeys.Add(GetWindowIdentityKey(winSettings));

                result.Add(new DockAppItem
                {
                    Name = pin.Name,
                    ExecutablePath = pin.ExecutablePath,
                    Arguments = pin.Arguments,
                    AppUserModelId = pin.AppUserModelId,
                    IconPath = pin.IconPath,
                    IconHandle = 0,
                    IsPinned = true,
                    IsRunning = winSettings is not null,
                    IsActive = winSettings?.IsActive ?? false,
                    IsMinimized = winSettings?.IsMinimized ?? false,
                    RunningHwnd = winSettings?.Hwnd ?? 0,
                    OpenWindows = winSettingsList
                });
                continue;
            }

            var match = pinMatches[i];
            IReadOnlyList<TrackedWindow> groupWins = match is not null
                ? openWindows.Where(w => string.Equals(GetWindowIdentityKey(w), GetWindowIdentityKey(match), StringComparison.OrdinalIgnoreCase)).ToList()
                : [];

            int unreadCount = 0;
            bool hasUnreadBadge = false;
            foreach (var gw in groupWins)
            {
                if (gw.UnreadCount > unreadCount) unreadCount = gw.UnreadCount;
                if (gw.HasUnreadBadge) hasUnreadBadge = true;
            }
            if (!hasUnreadBadge && _windowTracker is not null)
            {
                var bgBadge = _windowTracker.GetBackgroundBadge(pin.ExecutablePath, pin.Name);
                unreadCount = bgBadge.UnreadCount;
                hasUnreadBadge = bgBadge.HasUnreadBadge;
            }

            bool isExplorerPin = Path.GetFileName(pin.ExecutablePath).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);
            nint icon = !isExplorerPin && match is not null && match.IconHandle != 0
                ? match.IconHandle
                : _pinnedIcons.GetIconForPath(pin.ExecutablePath, pin.IconPath);

            result.Add(new DockAppItem
            {
                Name = pin.Name,
                ExecutablePath = pin.ExecutablePath,
                Arguments = pin.Arguments,
                AppUserModelId = pin.AppUserModelId,
                IconPath = pin.IconPath,
                IconHandle = icon,
                IsPinned = true,
                IsRunning = match is not null,
                IsActive = match?.IsActive ?? false,
                IsMinimized = match?.IsMinimized ?? false,
                RunningHwnd = match?.Hwnd ?? 0,
                UnreadCount = unreadCount,
                HasUnreadBadge = hasUnreadBadge,
                OpenWindows = groupWins
            });
        }

        // 2. Currently Open Unpinned Apps & Distinct Profiles (right of pinned apps, stable order!)
        var unpinnedGroups = new Dictionary<string, List<TrackedWindow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var win in openWindows)
        {
            string identityKey = GetWindowIdentityKey(win);
            if (consumedIdentityKeys.Contains(identityKey))
                continue;

            if (!unpinnedGroups.TryGetValue(identityKey, out var list))
            {
                list = [];
                unpinnedGroups[identityKey] = list;
            }
            list.Add(win);
        }

        // Assign stable first-seen order so icons never jump left/right when switching windows
        foreach (string key in unpinnedGroups.Keys)
        {
            if (!OpenAppFirstSeenOrder.ContainsKey(key))
                OpenAppFirstSeenOrder[key] = ++_openAppOrderCounter;
        }
        foreach (string staleKey in OpenAppFirstSeenOrder.Keys.Where(k => !unpinnedGroups.ContainsKey(k)).ToList())
            OpenAppFirstSeenOrder.Remove(staleKey);

        foreach (var kv in unpinnedGroups.OrderBy(k => OpenAppFirstSeenOrder[k.Key]))
        {
            var groupList = kv.Value;
            var win = groupList.FirstOrDefault(w => w.IsActive) ?? groupList[0];
            bool isUwpHost = win.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
            string displayName = !string.IsNullOrWhiteSpace(win.RelaunchDisplayName)
                ? win.RelaunchDisplayName
                : (isUwpHost
                    ? win.Title
                    : PinnedAppIconService.GetFriendlyAppName(win.ExecutablePath, string.IsNullOrWhiteSpace(win.ProcessName) ? win.Title : win.ProcessName));

            nint icon = win.IconHandle != 0
                ? win.IconHandle
                : (!string.IsNullOrWhiteSpace(win.ExecutablePath) ? _pinnedIcons.GetIconForPath(win.ExecutablePath, win.RelaunchIconPath) : 0);

            int openUnreadCount = 0;
            bool openHasUnreadBadge = false;
            foreach (var gw in groupList)
            {
                if (gw.UnreadCount > openUnreadCount) openUnreadCount = gw.UnreadCount;
                if (gw.HasUnreadBadge) openHasUnreadBadge = true;
            }

            string canonicalExe = isUwpHost ? string.Empty : ResolveCanonicalLauncherPath(win);
            result.Add(new DockAppItem
            {
                Name = displayName,
                ExecutablePath = canonicalExe,
                Arguments = ExtractRelaunchArguments(win),
                AppUserModelId = string.IsNullOrWhiteSpace(win.AppUserModelId) ? null : win.AppUserModelId,
                IconPath = string.IsNullOrWhiteSpace(win.RelaunchIconPath) ? null : win.RelaunchIconPath,
                IconHandle = icon,
                IsPinned = false,
                IsRunning = true,
                IsActive = win.IsActive,
                IsMinimized = win.IsMinimized,
                RunningHwnd = win.Hwnd,
                UnreadCount = openUnreadCount,
                HasUnreadBadge = openHasUnreadBadge,
                OpenWindows = groupList
            });
        }

        return result;
    }

    private static void RefreshDockAppsOnAllBars()
    {
        var items = BuildDockItems();
        foreach (var bar in WindowsByHwnd.Values)
            bar.UpdateDockApps(items);
        CheckAppUnreadNotifications(items);
    }

    private static void CloseActivePopup()
    {
        if (_activePopup is not null)
        {
            var popup = _activePopup;
            _activePopup = null;
            popup.Dispose();
        }
        if (_startMenu is not null)
        {
            var sm = _startMenu;
            _startMenu = null;
            sm.Dispose();
        }
        if (_agendaWindow is not null)
        {
            var ag = _agendaWindow;
            _agendaWindow = null;
            ag.Dispose();
        }
        if (_audioWindow is not null)
        {
            var au = _audioWindow;
            _audioWindow = null;
            au.Dispose();
        }
        if (_brightnessWindow is not null)
        {
            var br = _brightnessWindow;
            _brightnessWindow = null;
            br.Dispose();
        }
        if (_networkWindow is not null)
        {
            var nw = _networkWindow;
            _networkWindow = null;
            nw.Dispose();
        }
        if (_controlCenter is not null)
        {
            var cc = _controlCenter;
            _controlCenter = null;
            cc.Dispose();
        }
        if (_bgAppsWindow is not null)
        {
            var bg = _bgAppsWindow;
            _bgAppsWindow = null;
            bg.Dispose();
        }
        if (_clockCalendarWindow is not null)
        {
            var cal = _clockCalendarWindow;
            _clockCalendarWindow = null;
            cal.Dispose();
        }
        if (_windowPicker is not null)
        {
            var wp = _windowPicker;
            _windowPicker = null;
            wp.Dispose();
        }
        if (_notificationCenter is not null)
        {
            var nc = _notificationCenter;
            _notificationCenter = null;
            nc.Dispose();
        }
        foreach (var bar in WindowsByHwnd.Values)
            bar.SetBackgroundAppsOpen(false);
    }

    private static void ToggleStartMenuOnCursorMonitor()
    {
        if (!Settings.UseGlassStartMenu)
        {
            ShellActions.OpenStartMenu();
            return;
        }

        if (_startMenu is not null)
        {
            CloseActivePopup();
            return;
        }

        GlassBarWindow? targetBar = null;
        if (HostWin32.GetCursorPos(out var pt))
        {
            targetBar = WindowsByHwnd.Values.FirstOrDefault(b =>
                pt.X >= b.Monitor.Bounds.Left && pt.X < b.Monitor.Bounds.Right &&
                pt.Y >= b.Monitor.Bounds.Top && pt.Y < b.Monitor.Bounds.Bottom);
        }

        targetBar ??= WindowsByHwnd.Values.FirstOrDefault(b => b.Monitor.IsPrimary)
                      ?? WindowsByHwnd.Values.FirstOrDefault();
        if (targetBar is null) return;

        var (startX, startY) = targetBar.StartButtonScreenAnchor();
        ShowStartMenu(targetBar, startX, startY);
    }

    private static void ShowStartMenu(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (!Settings.UseGlassStartMenu)
        {
            ShellActions.OpenStartMenu();
            return;
        }

        if (_startMenu is not null)
        {
            CloseActivePopup();
            return;
        }

        if (_compositor is null || _d2d is null || _sharedGlassBrush is null ||
            _pinnedStore is null || _startFavoritesStore is null || _startCategoriesStore is null || _pinnedIcons is null)
            return;

        CloseActivePopup();

        var net = _networkProvider?.Sample();
        string netStatus = net is null
            ? "Réseau"
            : (!net.Value.IsConnected
                ? "Hors ligne"
                : (string.IsNullOrWhiteSpace(net.Value.AdapterName)
                    ? (net.Value.Kind == NetworkKind.Wifi ? "Wi-Fi connecté" : "Ethernet")
                    : net.Value.AdapterName));

        var aud = _audioProvider?.Sample();
        string audStatus = aud is null
            ? "Volume"
            : (aud.Value.IsMuted ? "Son coupé" : $"Volume · {aud.Value.VolumePercent} %");

        int bri = _brightnessProvider?.GetBrightness(sourceBar.Monitor.Handle) ?? -1;
        string briStatus = bri >= 0 ? $"Écran · {bri} %" : "Réglage écran";

        var (_, dockTopY, _) = sourceBar.DockAnchorGeometry();
        _startMenu = new GlassStartMenuWindow(
            WindowClassName, sourceBar.Monitor, anchorX, dockTopY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme, Settings,
            _pinnedStore, _startFavoritesStore, _startCategoriesStore, _pinnedIcons,
            networkStatus: netStatus,
            audioStatus: audStatus,
            brightnessStatus: briStatus,
            onOpenSettings: () => OpenSettingsWindow(sourceBar),
            onOpenControls: () =>
            {
                var (cx, cy) = sourceBar.VolumeButtonScreenAnchor();
                ShowControlCenter(sourceBar, cx, cy, ControlCenterView.Main);
            },
            onOpenNetwork: () =>
            {
                var (nx, ny) = sourceBar.NetworkButtonScreenAnchor();
                ShowControlCenter(sourceBar, nx, ny, ControlCenterView.Wifi);
            },
            onOpenBrightness: () =>
            {
                var (bx, by) = sourceBar.BrightnessButtonScreenAnchor();
                ShowControlCenter(sourceBar, bx, by, ControlCenterView.Display);
            },
            onOpenAudio: () =>
            {
                var (vx, vy) = sourceBar.VolumeButtonScreenAnchor();
                ShowControlCenter(sourceBar, vx, vy, ControlCenterView.Sound);
            },
            onShowItemContextMenu: (app, setting, sx, sy) => ShowStartMenuItemContextMenu(sourceBar, app, setting, sx, sy),
            onShowCategoryContextMenu: (catId, catName, sx, sy) => ShowStartCategoryContextMenu(sourceBar, catId, catName, sx, sy),
            onShowProfileMenu: (sx, sy) => ShowStartProfileContextMenu(sourceBar, sx, sy),
            onClosed: () => _startMenu = null);
    }

    private static void ShowStartProfileContextMenu(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _startMenu is null)
            return;

        if (_activePopup is not null)
        {
            var prev = _activePopup;
            _activePopup = null;
            prev.Dispose();
        }

        var items = new List<GlassMenuEntry>
        {
            new("Changer la photo de profil…", Icon: GlassMenuIcon.Image, OnClick: () =>
            {
                if (_startMenu is null) return;
                _startMenu.SuppressAutoClose = true;
                try
                {
                    string? picked = HostWin32.BrowseForImageOrGif(_startMenu.Hwnd);
                    if (!string.IsNullOrWhiteSpace(picked) && File.Exists(picked))
                    {
                        Settings.StartMenuProfileImagePath = picked;
                        Settings.Save();
                    }
                }
                finally
                {
                    if (_startMenu is not null)
                    {
                        _startMenu.SuppressAutoClose = false;
                        _startMenu.RefreshThemeLive();
                        HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                    }
                }
            }),
            new("Modifier le nom…", Icon: GlassMenuIcon.Style, OnClick: () =>
            {
                _startMenu?.BeginEditProfileName();
            })
        };

        bool hasCustomPic = !string.IsNullOrWhiteSpace(Settings.StartMenuProfileImagePath);
        bool hasCustomName = !string.IsNullOrWhiteSpace(Settings.StartMenuProfileName);
        if (hasCustomPic || hasCustomName)
            items.Add(new(string.Empty, IsSeparator: true));

        if (hasCustomPic)
        {
            items.Add(new("Supprimer la photo de profil", Icon: GlassMenuIcon.Power, IsDanger: true, OnClick: () =>
            {
                Settings.StartMenuProfileImagePath = null;
                Settings.Save();
                if (_startMenu is not null)
                {
                    _startMenu.RefreshThemeLive();
                    HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            }));
        }

        if (hasCustomName)
        {
            items.Add(new("Rétablir le nom Windows", Icon: GlassMenuIcon.Settings, OnClick: () =>
            {
                Settings.StartMenuProfileName = null;
                Settings.Save();
                if (_startMenu is not null)
                {
                    _startMenu.RefreshThemeLive();
                    HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            }));
        }

        _startMenu.SuppressAutoClose = true;
        GlassPopupWindow? menuPopup = null;
        menuPopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items,
            onClosed: () =>
            {
                bool byAction = menuPopup?.ClosedByMenuAction == true;
                _activePopup = null;
                if (_startMenu is not null)
                {
                    _startMenu.SuppressAutoClose = false;
                    if (!byAction)
                        HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            },
            headerTitle: "Profil");
        _activePopup = menuPopup;
    }

    private static void ShowStartCategoryContextMenu(
        GlassBarWindow sourceBar,
        string categoryId,
        string categoryName,
        int anchorX,
        int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null ||
            _startCategoriesStore is null || _startMenu is null)
            return;

        if (_activePopup is not null)
        {
            var prev = _activePopup;
            _activePopup = null;
            prev.Dispose();
        }

        var cats = _startCategoriesStore.Categories;
        int curIdx = -1;
        for (int i = 0; i < cats.Count; i++)
        {
            if (string.Equals(cats[i].Id, categoryId, StringComparison.OrdinalIgnoreCase))
            {
                curIdx = i;
                break;
            }
        }

        var items = new List<GlassMenuEntry>
        {
            new("Ouvrir le dossier", Icon: GlassMenuIcon.Widgets, OnClick: () =>
            {
                _startMenu?.OpenCategoryById(categoryId);
                if (_startMenu is not null) HostWin32.SetForegroundWindow(_startMenu.Hwnd);
            }),
            new("Renommer la catégorie…", Icon: GlassMenuIcon.Style, OnClick: () =>
            {
                _startMenu?.BeginRenameCategory(categoryId, categoryName);
            })
        };

        if (curIdx > 0)
        {
            items.Add(new("Déplacer à gauche", Icon: GlassMenuIcon.Position, OnClick: () =>
            {
                _startCategoriesStore.MoveCategory(categoryId, -1);
                if (_startMenu is not null)
                {
                    _startMenu.RefreshAfterContextAction();
                    HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            }));
        }
        if (curIdx >= 0 && curIdx < cats.Count - 1)
        {
            items.Add(new("Déplacer à droite", Icon: GlassMenuIcon.Position, OnClick: () =>
            {
                _startCategoriesStore.MoveCategory(categoryId, +1);
                if (_startMenu is not null)
                {
                    _startMenu.RefreshAfterContextAction();
                    HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            }));
        }

        items.Add(new(string.Empty, IsSeparator: true));
        items.Add(new("Nouvelle catégorie…", Icon: GlassMenuIcon.Pin, OnClick: () =>
        {
            _startMenu?.BeginCreateCategory();
        }));

        if (cats.Count > 1)
        {
            items.Add(new("Supprimer la catégorie", Icon: GlassMenuIcon.Power, IsDanger: true, OnClick: () =>
            {
                _startCategoriesStore.DeleteCategory(categoryId);
                if (_startMenu is not null)
                {
                    _startMenu.RefreshAfterContextAction();
                    HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            }));
        }

        items.Add(new(string.Empty, IsSeparator: true));
        items.Add(new("Réinitialiser les catégories par défaut", Icon: GlassMenuIcon.Settings, OnClick: () =>
        {
            _startCategoriesStore.ResetDefaults();
            if (_startMenu is not null)
            {
                _startMenu.RefreshAfterContextAction();
                HostWin32.SetForegroundWindow(_startMenu.Hwnd);
            }
        }));

        _startMenu.SuppressAutoClose = true;
        GlassPopupWindow? menuPopup = null;
        menuPopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items,
            onClosed: () =>
            {
                bool byAction = menuPopup?.ClosedByMenuAction == true;
                _activePopup = null;
                if (_startMenu is not null)
                {
                    _startMenu.SuppressAutoClose = false;
                    if (!byAction)
                        HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            },
            headerTitle: categoryName);
        _activePopup = menuPopup;
    }

    private static void ShowStartMenuItemContextMenu(
        GlassBarWindow sourceBar,
        StartMenuAppItem? app,
        WindowsSettingSearchItem? setting,
        int anchorX,
        int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null ||
            _pinnedStore is null || _startFavoritesStore is null || _startMenu is null)
            return;

        // Close any previous right-click popup without closing the Start Menu behind it
        if (_activePopup is not null)
        {
            var prev = _activePopup;
            _activePopup = null;
            prev.Dispose();
        }

        var items = new List<GlassMenuEntry>();

        if (app is not null)
        {
            var resolved = StartMenuAppsScanner.ResolveLaunchTarget(app.LaunchPath);
            string pinExe = resolved.ExecutablePath;
            string? pinArgs = resolved.Arguments;
            string? pinIcon = resolved.IconPath;

            // Detect if already pinned on the dock (matches resolved .exe, raw .lnk, or exact friendly name)
            PinnedAppEntry? existingPin = _pinnedStore.Items.FirstOrDefault(p =>
                PinnedAppsStore.PathEquals(p.ExecutablePath, pinExe) &&
                string.Equals(p.Arguments ?? string.Empty, pinArgs ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                ?? _pinnedStore.Items.FirstOrDefault(p => PinnedAppsStore.PathEquals(p.ExecutablePath, app.LaunchPath))
                ?? _pinnedStore.Items.FirstOrDefault(p => string.Equals(p.Name, app.Name, StringComparison.OrdinalIgnoreCase));

            bool isPinned = existingPin is not null;
            bool isFavorite = _startFavoritesStore.IsFavorite(app.LaunchPath);

            items.Add(new("Ouvrir", OnClick: () =>
            {
                _startMenu?.Close();
                StartMenuAppsScanner.Launch(app);
            }));

            items.Add(new("Exécuter en tant qu’administrateur", OnClick: () =>
            {
                _startMenu?.Close();
                StartMenuAppsScanner.LaunchAsAdmin(app);
            }));

            items.Add(new(string.Empty, IsSeparator: true));

            if (isPinned && existingPin is not null)
            {
                var pinToRemove = existingPin;
                items.Add(new("Désépingler de la barre des tâches", OnClick: () =>
                {
                    _pinnedStore.Unpin(pinToRemove.ExecutablePath, pinToRemove.Arguments, pinToRemove.AppUserModelId);
                    RefreshDockAppsOnAllBars();
                    _settingsWindow?.RefreshUi();
                    if (_startMenu is not null)
                    {
                        _startMenu.RefreshAfterContextAction();
                        HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                    }
                }));
            }
            else
            {
                items.Add(new("Épingler à la barre des tâches", OnClick: () =>
                {
                    _pinnedStore.Pin(new PinnedAppEntry(app.Name, pinExe, pinArgs, null, pinIcon));
                    RefreshDockAppsOnAllBars();
                    _settingsWindow?.RefreshUi();
                    if (_startMenu is not null)
                    {
                        _startMenu.RefreshAfterContextAction();
                        HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                    }
                }));
            }

            items.Add(new(isFavorite ? "Retirer des favoris" : "Épingler aux favoris", OnClick: () =>
            {
                _startFavoritesStore.ToggleFavorite(app.Name, app.LaunchPath);
                if (_startMenu is not null)
                {
                    _startMenu.RefreshAfterContextAction();
                    HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                }
            }));

            if (_startCategoriesStore is not null && _startCategoriesStore.Categories.Count > 0)
            {
                string currentCatId = _startCategoriesStore.ResolveCategoryIdForApp(app.Name, app.LaunchPath);
                var catSubItems = _startCategoriesStore.Categories.Select(cat => new GlassMenuEntry(
                    cat.Name,
                    IsChecked: string.Equals(cat.Id, currentCatId, StringComparison.OrdinalIgnoreCase),
                    OnClick: () =>
                    {
                        _startCategoriesStore.AssignAppToCategory(app.Name, cat.Id);
                        if (_startMenu is not null)
                        {
                            _startMenu.RefreshAfterContextAction();
                            HostWin32.SetForegroundWindow(_startMenu.Hwnd);
                        }
                    })).ToList();

                items.Add(new("Déplacer vers la catégorie", Icon: GlassMenuIcon.Widgets, HasSubmenu: true, SubItems: catSubItems));
            }

            items.Add(new(string.Empty, IsSeparator: true));

            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () =>
            {
                _startMenu?.Close();
                StartMenuAppsScanner.OpenFileLocation(app);
            }));

            items.Add(new("Propriétés", OnClick: () =>
            {
                _startMenu?.Close();
                StartMenuAppsScanner.ShowPropertiesDialog(app);
            }));

            items.Add(new(string.Empty, IsSeparator: true));

            items.Add(new("Désinstaller…", IsDanger: true, OnClick: () =>
            {
                _startMenu?.Close();
                ShellActions.OpenSettingsUri("ms-settings:appsfeatures");
            }));
        }
        else if (setting is not null)
        {
            items.Add(new("Ouvrir", OnClick: () =>
            {
                _startMenu?.Close();
                WindowsSettingsCatalog.Launch(setting, () => OpenSettingsWindow(sourceBar));
            }));

            if (!string.Equals(setting.Target, "ms-settings:", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(new(string.Empty, IsSeparator: true));
                items.Add(new("Ouvrir les Paramètres Windows", OnClick: () =>
                {
                    _startMenu?.Close();
                    ShellActions.OpenSettingsUri("ms-settings:");
                }));
            }
        }

        if (items.Count == 0)
            return;

        _startMenu.SuppressAutoClose = true;
        GlassPopupWindow? menuPopup = null;
        menuPopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items,
            onClosed: () =>
            {
                bool byAction = menuPopup?.ClosedByMenuAction == true;
                _activePopup = null;
                if (_startMenu is not null)
                {
                    _startMenu.SuppressAutoClose = false;
                    if (!byAction)
                    {
                        nint fg = HostWin32.GetForegroundWindow();
                        if (fg != 0 && fg != _startMenu.Hwnd)
                            _startMenu.Close();
                    }
                }
            });
        _activePopup = menuPopup;
    }

    private static void ShowWindowPicker(GlassBarWindow sourceBar, DockAppItem app, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || app.OpenWindows.Count == 0)
            return;

        string key = $"{app.ExecutablePath}|{app.AppUserModelId}|{app.Name}";
        if (_windowPicker is not null && string.Equals(_windowPicker.OwnerAppKey, key, StringComparison.OrdinalIgnoreCase))
        {
            CloseActivePopup();
            return;
        }

        CloseActivePopup();

        _windowPicker = new GlassWindowPickerWindow(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            key, app.OpenWindows,
            onSelectWindow: hwnd =>
            {
                if (_genieCoordinator is not null)
                    _genieCoordinator.FocusWindow(hwnd);
                else
                    WindowTracker.FocusWindow(hwnd);
            },
            onCloseWindow: WindowTracker.CloseWindow,
            onClosed: () => _windowPicker = null);
    }

    private static void ShowAppContextMenu(GlassBarWindow sourceBar, DockAppItem app, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _pinnedStore is null)
            return;

        CloseActivePopup();

        string appName = app.Name.Length > 24 ? app.Name[..23] + "…" : app.Name;
        var items = new List<GlassMenuEntry>();

        if (app.ExecutablePath.Equals("glassbar://settings", StringComparison.OrdinalIgnoreCase))
        {
            if (app.IsRunning && app.RunningHwnd != 0)
            {
                items.Add(new(app.IsMinimized ? "Afficher Paramètres" : (app.IsActive ? "Masquer Paramètres" : "Afficher Paramètres"),
                    OnClick: () =>
                    {
                        if (_genieCoordinator is not null) _genieCoordinator.ActivateOrToggleMinimize(app.RunningHwnd);
                        else WindowTracker.ActivateOrToggleMinimize(app.RunningHwnd);
                    }));
            }
            else
            {
                items.Add(new("Ouvrir Paramètres Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:")));
            }
            items.Add(new("Réglages GlassBar…", OnClick: () => OpenSettingsWindow(sourceBar)));
        }
        else if (app.IsRunning && app.RunningHwnd != 0)
        {
            items.Add(new(app.IsMinimized ? $"Afficher {appName}" : (app.IsActive ? $"Masquer {appName}" : $"Afficher {appName}"),
                OnClick: () =>
                {
                    if (_genieCoordinator is not null) _genieCoordinator.ActivateOrToggleMinimize(app.RunningHwnd);
                    else WindowTracker.ActivateOrToggleMinimize(app.RunningHwnd);
                }));
            if (!string.IsNullOrWhiteSpace(app.ExecutablePath))
            {
                items.Add(new("Nouvelle fenêtre",
                    OnClick: () => PinnedAppIconService.Launch(app.ExecutablePath, app.Arguments)));
            }
        }
        else
        {
            items.Add(new($"Ouvrir {appName}",
                OnClick: () => PinnedAppIconService.Launch(app.ExecutablePath, app.Arguments)));
        }

        items.Add(new(string.Empty, IsSeparator: true));
        if (app.IsPinned)
        {
            items.Add(new("Déplacer à gauche",
                OnClick: () => { _pinnedStore.Move(app.ExecutablePath, -1, app.Arguments, app.AppUserModelId); RefreshDockAppsOnAllBars(); }));
            items.Add(new("Déplacer à droite",
                OnClick: () => { _pinnedStore.Move(app.ExecutablePath, +1, app.Arguments, app.AppUserModelId); RefreshDockAppsOnAllBars(); }));
            items.Add(new("Supprimer du Dock",
                OnClick: () => { _pinnedStore.Unpin(app.ExecutablePath, app.Arguments, app.AppUserModelId); RefreshDockAppsOnAllBars(); }));
        }
        else if (!string.IsNullOrWhiteSpace(app.ExecutablePath))
        {
            items.Add(new("Garder dans le Dock",
                OnClick: () =>
                {
                    _pinnedStore.Pin(new PinnedAppEntry(app.Name, app.ExecutablePath, app.Arguments, app.AppUserModelId, app.IconPath));
                    RefreshDockAppsOnAllBars();
                    _settingsWindow?.RefreshUi();
                }));
        }

        items.Add(new(string.Empty, IsSeparator: true));
        items.Add(new("Épingler une application…",
            OnClick: () => ShowPinAppMenu(sourceBar, anchorX, anchorY),
            HasSubmenu: true));
        items.Add(new("Réglages système…",
            OnClick: () => OpenSettingsWindow(sourceBar)));

        if (app.IsRunning && app.RunningHwnd != 0)
        {
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Quitter", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => WindowTracker.CloseWindow(app.RunningHwnd)));
        }

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items, onClosed: () => _activePopup = null);
    }

    private static void ShowPinAppMenu(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _pinnedStore is null)
            return;

        CloseActivePopup();

        var items = new List<GlassMenuEntry>();
        var openWindows = _windowTracker?.CurrentWindows ?? [];
        var candidates = openWindows
            .Where(w => !string.IsNullOrWhiteSpace(w.ExecutablePath) &&
                        !w.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                        !_pinnedStore.IsPinned(ResolveCanonicalLauncherPath(w), ExtractRelaunchArguments(w), w.AppUserModelId))
            .GroupBy(GetWindowIdentityKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(8)
            .ToList();

        foreach (var win in candidates)
        {
            string exe = ResolveCanonicalLauncherPath(win);
            string friendly = !string.IsNullOrWhiteSpace(win.RelaunchDisplayName)
                ? win.RelaunchDisplayName
                : PinnedAppIconService.GetFriendlyAppName(exe, win.ProcessName);
            string? args = ExtractRelaunchArguments(win);
            string? aumid = string.IsNullOrWhiteSpace(win.AppUserModelId) ? null : win.AppUserModelId;
            string? iconPath = string.IsNullOrWhiteSpace(win.RelaunchIconPath) ? null : win.RelaunchIconPath;
            items.Add(new(friendly, Shortcut: "Ouverte", OnClick: () =>
            {
                _pinnedStore.Pin(new PinnedAppEntry(friendly, exe, args, aumid, iconPath));
                RefreshDockAppsOnAllBars();
            }));
        }

        if (candidates.Count > 0)
            items.Add(new(string.Empty, IsSeparator: true));

        items.Add(new("Choisir une application…", OnClick: () =>
        {
            var picked = PinnedAppIconService.BrowseForApplication(sourceBar.Hwnd);
            if (picked is not null)
            {
                _pinnedStore.Pin(picked);
                RefreshDockAppsOnAllBars();
            }
        }));

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items, onClosed: () => _activePopup = null);
    }

    private static void ShowRecentItemsMenu(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        CloseActivePopup();

        var items = new List<GlassMenuEntry>();
        var openWindows = (_windowTracker?.CurrentWindows ?? [])
            .Where(w => !w.ProcessName.Equals("GlassBar.Host", StringComparison.OrdinalIgnoreCase) &&
                        !w.ProcessName.Equals("GlassBar.Watchdog", StringComparison.OrdinalIgnoreCase))
            .GroupBy(w => string.IsNullOrWhiteSpace(w.ExecutablePath) ? w.Title : w.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(5)
            .ToList();

        foreach (var win in openWindows)
        {
            string label = PinnedAppIconService.GetFriendlyAppName(win.ExecutablePath, string.IsNullOrWhiteSpace(win.ProcessName) ? win.Title : win.ProcessName);
            nint hwnd = win.Hwnd;
            items.Add(new(label, OnClick: () => WindowTracker.ActivateOrToggleMinimize(hwnd)));
        }

        if (openWindows.Count > 0)
            items.Add(new(string.Empty, IsSeparator: true));

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        items.Add(new("Téléchargements", OnClick: ShellActions.OpenDownloads));
        items.Add(new("Documents", OnClick: () => ShellActions.OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))));
        items.Add(new("Bureau", OnClick: () => ShellActions.OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))));
        string screenshots = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
        if (Directory.Exists(screenshots))
            items.Add(new("Captures d’écran", OnClick: () => ShellActions.OpenFolder(screenshots)));
        else
            items.Add(new("Images", OnClick: () => ShellActions.OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures))));

        _ = profile;

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items, onClosed: () => _activePopup = null);
    }

    private static void ShowControlCenter(GlassBarWindow sourceBar, int anchorX, int anchorY, ControlCenterView initialView)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null ||
            _audioProvider is null || _brightnessProvider is null || _networkProvider is null || _pinnedIcons is null)
            return;

        if (_controlCenter is not null)
        {
            if (_controlCenter.CurrentView == initialView)
            {
                CloseActivePopup();
                return;
            }
            // Seamlessly morph & slide the already-open Control Center to the new view without closing/flickering!
            _controlCenter.NavigateTo(initialView);
            return;
        }

        CloseActivePopup();

        var allMonitors = WindowsByHwnd.Values
            .Select(b => b.Monitor)
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Bounds.Left)
            .ToList();

        _controlCenter = new GlassControlCenterWindow(
            WindowClassName, sourceBar.Monitor, allMonitors, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            _audioProvider, _brightnessProvider, _networkProvider, _mediaProvider, _pinnedIcons,
            onVolumeOrBrightnessChanged: PushWidgetSnapshots,
            onToggleDarkMode: ToggleTheme,
            getDoNotDisturb: () => Settings.DoNotDisturb,
            onToggleDoNotDisturb: ToggleDoNotDisturb,
            onOpenGlassBarSettings: () => OpenSettingsWindow(sourceBar),
            onClosed: () => _controlCenter = null,
            initialView: initialView);
    }

    private static void ShowAudioFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY, bool openMixer) =>
        ShowControlCenter(sourceBar, anchorX, anchorY, ControlCenterView.Sound);

    private static void ShowCalendarFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _calendarProvider is null)
            return;

        if (_agendaWindow is not null)
        {
            CloseActivePopup();
            return;
        }

        CloseActivePopup();

        _agendaWindow = new GlassAgendaWindow(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            _calendarProvider,
            onClosed: () => _agendaWindow = null);
    }

    private static void ShowClockCalendarFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        if (_clockCalendarWindow is not null)
        {
            CloseActivePopup();
            return;
        }

        CloseActivePopup();

        _clockCalendarWindow = new GlassCalendarWindow(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            _calendarProvider,
            onOpenFullAgenda: () => ShowCalendarFlyout(sourceBar, anchorX, anchorY),
            onClosed: () => _clockCalendarWindow = null);
    }

    private static void ShowBrightnessFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY, bool openAllMonitors) =>
        ShowControlCenter(sourceBar, anchorX, anchorY, ControlCenterView.Display);

    private static void ShowNetworkFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY, bool openDetails) =>
        ShowControlCenter(sourceBar, anchorX, anchorY, ControlCenterView.Wifi);

    private static IReadOnlyList<BackgroundAppItem> ScanCurrentBackgroundApps()
    {
        if (_bgAppsScanner is null) return [];
        var currentWindows = _windowTracker?.CurrentWindows ?? [];
        var visiblePids = currentWindows.Select(w => w.ProcessId).ToHashSet();
        var visibleProcNames = currentWindows
            .Where(w => !string.IsNullOrWhiteSpace(w.ProcessName))
            .Select(w => w.ProcessName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _bgAppsScanner.ScanBackgroundApps(visiblePids, visibleProcNames);
    }

    private static void ShowBackgroundAppsFlyout(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null || _bgAppsScanner is null)
            return;

        if (_bgAppsWindow is not null)
        {
            CloseActivePopup();
            return;
        }

        CloseActivePopup();

        var bgApps = ScanCurrentBackgroundApps();
        sourceBar.SetBackgroundAppsOpen(true);

        _bgAppsWindow = new GlassBackgroundAppsWindow(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            bgApps,
            rescanApps: ScanCurrentBackgroundApps,
            onShowAppMenu: (app, sx, sy) => ShowBackgroundAppContextMenu(sourceBar, app, sx, sy),
            onShowTrayMenu: (sx, sy) => ShowBackgroundTrayContextMenu(sourceBar, anchorX, anchorY, sx, sy),
            onClosed: () =>
            {
                _bgAppsWindow = null;
                foreach (var bar in WindowsByHwnd.Values)
                    bar.SetBackgroundAppsOpen(false);
            });
    }

    private static void ShowBackgroundAppContextMenu(GlassBarWindow sourceBar, BackgroundAppItem app, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        CloseActivePopup();

        string appName = app.Name.Length > 24 ? app.Name[..23] + "…" : app.Name;
        string proc = app.ProcessName;
        var items = new List<GlassMenuEntry>();

        bool isNvidia = proc.Equals("NVDisplay.Container", StringComparison.OrdinalIgnoreCase) ||
                        proc.Equals("nvcontainer", StringComparison.OrdinalIgnoreCase) ||
                        proc.Contains("nvidia", StringComparison.OrdinalIgnoreCase) ||
                        app.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);

        bool isSteam = proc.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                       proc.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase);

        bool isSecurity = proc.Equals("SecurityHealthSystray", StringComparison.OrdinalIgnoreCase);

        bool isDiscord = proc.Equals("Discord", StringComparison.OrdinalIgnoreCase) ||
                         proc.Equals("DiscordPTB", StringComparison.OrdinalIgnoreCase) ||
                         proc.Equals("DiscordCanary", StringComparison.OrdinalIgnoreCase) ||
                         proc.Equals("Vesktop", StringComparison.OrdinalIgnoreCase);

        bool isSlack = proc.Equals("slack", StringComparison.OrdinalIgnoreCase);

        bool isRazer = proc.Equals("RazerAppEngine", StringComparison.OrdinalIgnoreCase) ||
                       proc.Equals("Synapse3", StringComparison.OrdinalIgnoreCase) ||
                       app.Name.Contains("Razer", StringComparison.OrdinalIgnoreCase);

        bool isLogitech = proc.Contains("lghub", StringComparison.OrdinalIgnoreCase) ||
                          app.Name.Contains("Logitech", StringComparison.OrdinalIgnoreCase) ||
                          app.Name.Contains("G HUB", StringComparison.OrdinalIgnoreCase);

        bool isMsi = proc.Equals("DCv2", StringComparison.OrdinalIgnoreCase) ||
                     proc.Contains("MSIAfterburner", StringComparison.OrdinalIgnoreCase) ||
                     app.Name.Contains("MSI", StringComparison.OrdinalIgnoreCase);

        bool isLittleBigMouse = proc.Contains("LittleBigMouse", StringComparison.OrdinalIgnoreCase);
        bool isFlux = proc.Equals("flux", StringComparison.OrdinalIgnoreCase);
        bool isAudioTool = proc.Equals("Peace", StringComparison.OrdinalIgnoreCase) ||
                           proc.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
                           proc.Equals("obs64", StringComparison.OrdinalIgnoreCase);
        bool isOneDrive = proc.Equals("OneDrive", StringComparison.OrdinalIgnoreCase);
        bool isRiot = proc.Equals("vgtray", StringComparison.OrdinalIgnoreCase) ||
                      proc.Equals("RiotClientServices", StringComparison.OrdinalIgnoreCase);

        if (isNvidia)
        {
            items.Add(new("Panneau de configuration NVIDIA", OnClick: BackgroundAppsScanner.OpenNvidiaControlPanel));
            items.Add(new("NVIDIA App", OnClick: BackgroundAppsScanner.OpenNvidiaApp));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Paramètres d’affichage Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:display")));
            items.Add(new("Paramètres graphiques Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:display-advancedgraphics")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new("Propriétés", OnClick: () => BackgroundAppsScanner.ShowProperties(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new($"Quitter {appName}", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isSteam)
        {
            items.Add(new("Ouvrir Steam", OnClick: () => BackgroundAppsScanner.OpenUri("steam://open/main")));
            items.Add(new("Bibliothèque", OnClick: () => BackgroundAppsScanner.OpenUri("steam://open/games")));
            items.Add(new("Magasin", OnClick: () => BackgroundAppsScanner.OpenUri("steam://store")));
            items.Add(new("Téléchargements", OnClick: () => BackgroundAppsScanner.OpenUri("steam://open/downloads")));
            items.Add(new("Amis et chat", OnClick: () => BackgroundAppsScanner.OpenUri("steam://open/friends")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Mode Big Picture", OnClick: () => BackgroundAppsScanner.OpenUri("steam://open/bigpicture")));
            items.Add(new("Paramètres Steam", OnClick: () => BackgroundAppsScanner.OpenUri("steam://open/settings")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new("Quitter Steam", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isSecurity)
        {
            items.Add(new("Ouvrir Sécurité Windows", OnClick: () => BackgroundAppsScanner.OpenUri("windowsdefender:")));
            items.Add(new("Protection virus et menaces", OnClick: () => BackgroundAppsScanner.OpenUri("windowsdefender://threat/")));
            items.Add(new("Pare-feu et protection réseau", OnClick: () => BackgroundAppsScanner.OpenUri("windowsdefender://network/")));
            items.Add(new("Sécurité de l’appareil", OnClick: () => BackgroundAppsScanner.OpenUri("windowsdefender://devicesecurity/")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Windows Update", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:windowsupdate")));
        }
        else if (isDiscord)
        {
            items.Add(new("Ouvrir Discord", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Mixeur de volume", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:apps-volume")));
            items.Add(new("Paramètres audio / Micro", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:sound")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Redémarrer Discord", OnClick: () => BackgroundAppsScanner.RestartApp(app)));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Quitter Discord", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isSlack)
        {
            items.Add(new("Ouvrir Slack", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Notifications Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:notifications")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Redémarrer Slack", OnClick: () => BackgroundAppsScanner.RestartApp(app)));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Quitter Slack", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isRazer || isLogitech)
        {
            items.Add(new($"Ouvrir {appName}", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Paramètres souris Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:mousetouchpad")));
            items.Add(new("Bluetooth et appareils", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:bluetooth")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new("Propriétés", OnClick: () => BackgroundAppsScanner.ShowProperties(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new($"Quitter {appName}", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isMsi)
        {
            items.Add(new($"Ouvrir {appName}", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Gestionnaire des tâches", OnClick: ShellActions.OpenTaskManager));
            items.Add(new("Alimentation et performances", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:powersleep")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new("Propriétés", OnClick: () => BackgroundAppsScanner.ShowProperties(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new($"Quitter {appName}", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isLittleBigMouse)
        {
            items.Add(new("Ouvrir LittleBigMouse", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Paramètres d’affichage Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:display")));
            items.Add(new("Paramètres souris", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:mousetouchpad")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Quitter LittleBigMouse", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isFlux)
        {
            items.Add(new("Ouvrir f.lux", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Éclairage nocturne Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:nightlight")));
            items.Add(new("Paramètres d’affichage", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:display")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Quitter f.lux", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isAudioTool)
        {
            items.Add(new($"Ouvrir {appName}", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Mixeur de volume", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:apps-volume")));
            items.Add(new("Son (classique Windows)", OnClick: () => BackgroundAppsScanner.OpenUri("mmsys.cpl")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new($"Quitter {appName}", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isOneDrive)
        {
            string oneDriveDir = Environment.GetEnvironmentVariable("OneDrive") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive");
            items.Add(new("Ouvrir le dossier OneDrive", OnClick: () => BackgroundAppsScanner.OpenUri(Directory.Exists(oneDriveDir) ? oneDriveDir : "explorer.exe")));
            items.Add(new("Ouvrir OneDrive", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Stockage Windows", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:storagesense")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Quitter OneDrive", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else if (isRiot)
        {
            items.Add(new($"Ouvrir {appName}", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Applications au démarrage", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:startupapps")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new("Propriétés", OnClick: () => BackgroundAppsScanner.ShowProperties(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new($"Quitter {appName}", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }
        else
        {
            items.Add(new($"Ouvrir {appName}", OnClick: () => BackgroundAppsScanner.LaunchOrFocus(app)));
            items.Add(new("Exécuter en tant qu’administrateur", OnClick: () => BackgroundAppsScanner.LaunchAsAdmin(app)));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new("Ouvrir l’emplacement du fichier", OnClick: () => BackgroundAppsScanner.OpenFileLocation(app)));
            items.Add(new("Propriétés", OnClick: () => BackgroundAppsScanner.ShowProperties(app)));
            items.Add(new("Applications au démarrage…", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:startupapps")));
            items.Add(new(string.Empty, IsSeparator: true));
            items.Add(new($"Redémarrer {appName}", OnClick: () => BackgroundAppsScanner.RestartApp(app)));
            items.Add(new($"Quitter {appName}", IsDanger: true, Shortcut: "Clic molette",
                OnClick: () => BackgroundAppsScanner.QuitApp(app)));
        }

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items, onClosed: () => _activePopup = null);
    }

    private static void ShowBackgroundTrayContextMenu(GlassBarWindow sourceBar, int trayAnchorX, int trayAnchorY, int menuX, int menuY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        CloseActivePopup();

        var items = new List<GlassMenuEntry>
        {
            new("Actualiser les icônes", OnClick: () => ShowBackgroundAppsFlyout(sourceBar, trayAnchorX, trayAnchorY)),
            new("Zone de notification…", OnClick: () => ShellActions.OpenSettingsUri("ms-settings:taskbar")),
            new(string.Empty, IsSeparator: true),
            new("Réglages système…", OnClick: () => OpenSettingsWindow(sourceBar))
        };

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, menuX, menuY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items, onClosed: () => _activePopup = null);
    }

    private static void ShowThemedContextMenu(GlassBarWindow sourceBar, int anchorX, int anchorY)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        CloseActivePopup();

        bool dockDark = _activeTheme.IsDark;
        bool startDark = string.Equals(Settings.StartMenuTheme, "dark", StringComparison.OrdinalIgnoreCase);
        bool startupOn = StartupManager.IsEnabled();

        var widgetSubItems = new List<GlassMenuEntry>
        {
            new("Horloge & Météo", IsChecked: Settings.ShowClockWidget, OnClick: () => { ToggleWidget("clock"); Settings.Save(); }),
            new("Musique", IsChecked: Settings.ShowMusicWidget, OnClick: () => { ToggleWidget("music"); Settings.Save(); }),
            new("Calendrier", IsChecked: Settings.ShowCalendarWidget, OnClick: () => { ToggleWidget("calendar"); Settings.Save(); }),
            new("Contrôles système", IsChecked: Settings.ShowSystemClusterWidget, OnClick: () => { ToggleWidget("system"); Settings.Save(); })
        };

        var styleSubItems = new List<GlassMenuEntry>
        {
            new("Dock : Sombre", IsChecked: dockDark, OnClick: () =>
            {
                if (!dockDark) { Settings.ActiveThemeId = _darkTheme.Id; Settings.Save(); ApplyLiveAppearanceChange(); }
            }),
            new("Dock : Clair", IsChecked: !dockDark, OnClick: () =>
            {
                if (dockDark) { Settings.ActiveThemeId = _lightTheme.Id; Settings.Save(); ApplyLiveAppearanceChange(); }
            }),
            new(string.Empty, IsSeparator: true),
            new("Menu Démarrer : Clair mat", IsChecked: !startDark, OnClick: () =>
            {
                Settings.StartMenuTheme = "light"; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new("Menu Démarrer : Sombre mat", IsChecked: startDark, OnClick: () =>
            {
                Settings.StartMenuTheme = "dark"; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new(string.Empty, IsSeparator: true),
            new("Flou léger", IsChecked: Settings.BlurRadius <= 18f, OnClick: () =>
            {
                Settings.BlurRadius = 14f; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new("Flou équilibré", IsChecked: Settings.BlurRadius > 18f && Settings.BlurRadius < 34f, OnClick: () =>
            {
                Settings.BlurRadius = 26f; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new("Flou intense", IsChecked: Settings.BlurRadius >= 34f, OnClick: () =>
            {
                Settings.BlurRadius = 38f; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new(string.Empty, IsSeparator: true),
            new("Typo : Outfit", IsChecked: string.Equals(Settings.FontFamily, "Outfit", StringComparison.OrdinalIgnoreCase), OnClick: () =>
            {
                Settings.FontFamily = "Outfit"; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new("Typo : Plus Jakarta Sans", IsChecked: string.Equals(Settings.FontFamily, "Plus Jakarta Sans", StringComparison.OrdinalIgnoreCase), OnClick: () =>
            {
                Settings.FontFamily = "Plus Jakarta Sans"; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new("Typo : Segoe UI Variable", IsChecked: Settings.FontFamily.StartsWith("Segoe", StringComparison.OrdinalIgnoreCase), OnClick: () =>
            {
                Settings.FontFamily = "Segoe UI Variable Display"; Settings.Save(); ApplyLiveAppearanceChange();
            })
        };

        var sizeSubItems = new List<GlassMenuEntry>
        {
            new("Compacte (52 px)", IsChecked: Settings.CapsuleHeight <= 56f, OnClick: () =>
            {
                Settings.CapsuleHeight = 52f; Settings.IconSize = 26f; Settings.Save(); ApplyLiveAppearanceChange(); RebuildMonitorBars();
            }),
            new("Normale (64 px)", IsChecked: Settings.CapsuleHeight > 56f && Settings.CapsuleHeight <= 68f, OnClick: () =>
            {
                Settings.CapsuleHeight = 64f; Settings.IconSize = 32f; Settings.Save(); ApplyLiveAppearanceChange(); RebuildMonitorBars();
            }),
            new("Grande (72 px)", IsChecked: Settings.CapsuleHeight > 68f, OnClick: () =>
            {
                Settings.CapsuleHeight = 72f; Settings.IconSize = 36f; Settings.Save(); ApplyLiveAppearanceChange(); RebuildMonitorBars();
            }),
            new(string.Empty, IsSeparator: true),
            new("Mode compact", IsChecked: Settings.IsCompactMode, OnClick: ToggleCompact)
        };

        var displaySubItems = new List<GlassMenuEntry>
        {
            new("Tous les écrans", IsChecked: Settings.ShowOnAllMonitors, OnClick: () =>
            {
                if (!Settings.ShowOnAllMonitors) { Settings.ShowOnAllMonitors = true; Settings.Save(); RebuildMonitorBars(); }
            }),
            new("Écran principal uniquement", IsChecked: !Settings.ShowOnAllMonitors, OnClick: () =>
            {
                if (Settings.ShowOnAllMonitors) { Settings.ShowOnAllMonitors = false; Settings.Save(); RebuildMonitorBars(); }
            }),
            new(string.Empty, IsSeparator: true),
            new("Masquer la barre Windows", IsChecked: Settings.HideNativeTaskbar, OnClick: ToggleNativeTaskbar),
            new("Menu Démarrer GlassBar (Win)", IsChecked: Settings.UseGlassStartMenu, OnClick: () =>
            {
                Settings.UseGlassStartMenu = !Settings.UseGlassStartMenu; Settings.Save(); ApplyLiveAppearanceChange();
            })
        };

        var animSubItems = new List<GlassMenuEntry>
        {
            new("Effet Genie & 144 Hz", IsChecked: Settings.EnableAnimations, OnClick: () =>
            {
                Settings.EnableAnimations = !Settings.EnableAnimations; Settings.Save(); ApplyLiveAppearanceChange();
            }),
            new("Lancer avec Windows", IsChecked: startupOn, OnClick: () =>
            {
                bool next = !StartupManager.IsEnabled();
                StartupManager.SetEnabled(next);
                Settings.StartWithWindows = next;
                Settings.Save();
            })
        };

        var items = new List<GlassMenuEntry>
        {
            new("Widgets…", Icon: GlassMenuIcon.Widgets, HasSubmenu: true, SubItems: widgetSubItems),
            new("Style", Icon: GlassMenuIcon.Style, HasSubmenu: true, SubItems: styleSubItems),
            new("Taille", Icon: GlassMenuIcon.Size, HasSubmenu: true, SubItems: sizeSubItems),
            new("Écrans & Barre", Icon: GlassMenuIcon.Position, HasSubmenu: true, SubItems: displaySubItems),
            new("Animations", Icon: GlassMenuIcon.Animations, HasSubmenu: true, SubItems: animSubItems),
            new("Paramètres", Icon: GlassMenuIcon.Settings, OnClick: () => OpenSettingsWindow(sourceBar)),
            new(string.Empty, IsSeparator: true),
            new("Restaurer la barre Windows & Quitter", Icon: GlassMenuIcon.Power, IsDanger: true, OnClick: () => HostWin32.PostQuitMessage(0))
        };

        _activePopup = GlassPopupWindow.ShowMenu(
            WindowClassName, sourceBar.Monitor, anchorX, anchorY,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            items, onClosed: () => _activePopup = null);
    }

    private static bool HasAnyOpenOverlayWindow() =>
        _activePopup is not null ||
        _startMenu is not null ||
        _controlCenter is not null ||
        _notificationCenter is not null ||
        _agendaWindow is not null ||
        _clockCalendarWindow is not null ||
        _bgAppsWindow is not null ||
        _windowPicker is not null ||
        _settingsWindow is not null ||
        _audioWindow is not null ||
        _brightnessWindow is not null ||
        _networkWindow is not null;

    private static void UpdateFullscreenVisibility()
    {
        bool canTopmost = !HasAnyOpenOverlayWindow();
        foreach (var bar in WindowsByHwnd.Values)
        {
            bool isFs = FullscreenDetector.IsMonitorCoveredByTrueFullscreen(bar.Monitor);
            bar.SetHiddenForFullscreen(isFs);
            if (!isFs && canTopmost)
                bar.EnsureTopmost();
        }
    }

    private static void OnWindowsChanged()
    {
        if (_windowTracker is null) return;
        UpdateFullscreenVisibility();
        RefreshDockAppsOnAllBars();
    }

    private static void PushWidgetSnapshots()
    {
        var media = _mediaProvider?.Current
                    ?? new MediaSnapshot(false, string.Empty, string.Empty, false, null, 0);
        var calendar = _calendarProvider?.GetLiveSnapshot(DateTime.Now)
                    ?? new CalendarSnapshot(false, 0, null, [], null);
        var audio = _audioProvider?.Sample()
                    ?? new AudioSnapshot(0, true, false);
        var network = _networkProvider?.Sample()
                    ?? new NetworkSnapshot(NetworkKind.Offline, "Hors ligne", false);
        var weather = _weatherProvider?.Current
                    ?? new WeatherSnapshot(false, 0, WeatherCondition.PartlyCloudy, string.Empty, string.Empty);

        foreach (var bar in WindowsByHwnd.Values)
        {
            int bri = _brightnessProvider?.GetBrightness(bar.Monitor.Handle) ?? -1;
            bar.UpdateWidgets(media, calendar, audio, network, weather, bri);
        }

        _activePopup?.UpdateAudioSnapshot(audio);
        _audioWindow?.UpdateAudioSnapshot(audio);
        _controlCenter?.UpdateAudioSnapshot(audio);
        _networkWindow?.RefreshIfNeeded();
        _agendaWindow?.UpdateSnapshot(calendar);
        _clockCalendarWindow?.UpdateSnapshot(calendar);

        CheckCalendarNotifications(calendar);
    }

    private static void CheckCalendarNotifications(CalendarSnapshot calendar)
    {
        if (!Settings.EnableCalendarNotifications || !calendar.HasConfiguredCalendars)
            return;

        DateTime now = DateTime.Now;
        foreach (var ev in calendar.UpcomingEvents)
        {
            if (ev.IsAllDay) continue;
            double minsUntil = (ev.StartLocal - now).TotalMinutes;
            if (minsUntil > 0 && minsUntil <= 15.0)
            {
                string key = $"{ev.Title}|{ev.StartLocal:yyyyMMddHHmm}";
                if (NotifiedEventKeys.Add(key))
                {
                    ShowCalendarNotification(ev);
                    break;
                }
            }
        }
    }

    private static void ShowTestCalendarNotification()
    {
        DateTime now = DateTime.Now;
        var sample = _calendarProvider?.GetLiveSnapshot(now).NextEvent ?? new CalendarEventItem(
            Title: "Réunion Design · Aperçu",
            CalendarName: "Google Calendar",
            AccentColorHex: "#FFFF453A",
            StartLocal: now.AddMinutes(15),
            EndLocal: now.AddMinutes(60),
            IsAllDay: false,
            MeetingUrl: "https://calendar.google.com",
            Location: "Visio");

        ShowNotification(GlassNotificationItem.FromCalendarEvent(sample, isPreview: true), forceDisplay: true);
    }

    private static void ShowCalendarNotification(CalendarEventItem ev)
    {
        ShowNotification(GlassNotificationItem.FromCalendarEvent(ev), forceDisplay: false);
    }

    private static void ShowNotification(GlassNotificationItem item, bool forceDisplay = false, bool showBanner = true)
    {
        // Deduplicate / coalesce in Notification Center history by GroupKey (zero duplicate entries for same app/event!)
        if (!string.IsNullOrWhiteSpace(item.GroupKey))
            NotificationHistory.RemoveAll(n => string.Equals(n.GroupKey, item.GroupKey, StringComparison.OrdinalIgnoreCase));

        NotificationHistory.Insert(0, item);
        if (NotificationHistory.Count > 25)
            NotificationHistory.RemoveAt(NotificationHistory.Count - 1);

        SyncNotificationIndicators();
        _notificationCenter?.RefreshData();

        if (!showBanner && !forceDisplay)
            return;

        if (Settings.DoNotDisturb && !forceDisplay)
            return;

        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        var primaryMon = WindowsByHwnd.Values.FirstOrDefault(b => b.Monitor.IsPrimary)?.Monitor
                         ?? WindowsByHwnd.Values.FirstOrDefault()?.Monitor;
        if (primaryMon is null) return;

        // Quiet during true fullscreen games/videos (silently stored in Notification Center instead)
        if (!forceDisplay && FullscreenDetector.IsMonitorCoveredByTrueFullscreen(primaryMon))
            return;

        // If a banner for the exact same app/event GroupKey is already visible, update it in place!
        if (!string.IsNullOrWhiteSpace(item.GroupKey))
        {
            var existingToast = ActiveToasts.FirstOrDefault(t =>
                string.Equals(t.Item.GroupKey, item.GroupKey, StringComparison.OrdinalIgnoreCase));
            if (existingToast is not null)
            {
                existingToast.UpdateItem(item);
                return;
            }
        }

        // Keep at most 3 simultaneous banners stacked gracefully at top-right (macOS style)
        while (ActiveToasts.Count >= 3)
        {
            var oldest = ActiveToasts[^1];
            ActiveToasts.RemoveAt(ActiveToasts.Count - 1);
            oldest.Dispose();
        }

        // Shift existing banners down so the newest arrives cleanly at top (index 0)
        for (int i = 0; i < ActiveToasts.Count; i++)
            ActiveToasts[i].UpdateStackIndex(i + 1);

        bool playSound = item.PlayGlassBarSound && (forceDisplay || !Settings.DoNotDisturb);
        var toast = new GlassNotificationToast(
            WindowClassName, primaryMon,
            stackIndex: 0,
            _compositor, _d2d, _sharedGlassBrush, _activeTheme,
            item,
            Settings.NotificationSound,
            Settings.NotificationSoundVolume,
            playSound,
            onClosed: closedToast =>
            {
                ActiveToasts.Remove(closedToast);
                for (int i = 0; i < ActiveToasts.Count; i++)
                    ActiveToasts[i].UpdateStackIndex(i);
            },
            onActivated: activatedItem =>
            {
                DismissNotificationByIdOrGroup(activatedItem.Id, activatedItem.GroupKey);
            });

        ActiveToasts.Insert(0, toast);
    }

    private static void DismissNotificationByIdOrGroup(string id, string? groupKey)
    {
        int removed = NotificationHistory.RemoveAll(n =>
            n.Id == id ||
            (!string.IsNullOrWhiteSpace(groupKey) && string.Equals(n.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase)));
        if (removed > 0)
        {
            SyncNotificationIndicators();
            _notificationCenter?.RefreshData();
        }
    }

    private static void CheckAppUnreadNotifications(IReadOnlyList<DockAppItem> items)
    {
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DateTime now = DateTime.Now;
        bool historyChanged = false;

        foreach (var app in items)
        {
            if (!app.IsRunning) continue;
            string key = !string.IsNullOrWhiteSpace(app.ExecutablePath) ? app.ExecutablePath : app.Name;
            if (!seenKeys.Add(key)) continue;

            string groupKey = $"app:{key}";
            int currentUnread = app.UnreadCount > 0 ? app.UnreadCount : (app.HasUnreadBadge ? 1 : 0);
            int previousUnread = LastAppUnreadCounts.TryGetValue(key, out int prev) ? prev : 0;
            LastAppUnreadCounts[key] = currentUnread;

            // Auto-clear app notification as soon as the user reads messages or focuses the app!
            if (currentUnread == 0 || app.IsActive)
            {
                if (NotificationHistory.RemoveAll(n => string.Equals(n.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase)) > 0)
                    historyChanged = true;

                var openToast = ActiveToasts.FirstOrDefault(t => string.Equals(t.Item.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase));
                openToast?.BeginSmoothClose();
                continue;
            }

            if (!_hasBaselineAppUnread)
                continue;

            if (currentUnread > previousUnread && !app.IsActive)
            {
                bool isSlack = app.Name.Contains("Slack", StringComparison.OrdinalIgnoreCase) ||
                               (!string.IsNullOrWhiteSpace(app.ExecutablePath) &&
                                Path.GetFileNameWithoutExtension(app.ExecutablePath).Equals("slack", StringComparison.OrdinalIgnoreCase));

                string subtitle = isSlack
                    ? "@Mention ou message privé"
                    : (currentUnread == 1 ? "Nouveau message" : "Nouveaux messages");
                string body = isSlack
                    ? (currentUnread == 1 ? "1 mention ou MP non lu" : $"{currentUnread} mentions ou MPs non lus")
                    : (currentUnread == 1 ? "1 message non lu" : $"{currentUnread} messages non lus");

                // Never double up sound for Discord/Steam/Teams/WhatsApp/Slack (or when MuteGlassBarSoundForApps is enabled)
                bool appHasSignatureSound = GlassNotificationItem.AppHasOwnSignatureSound(app.Name, app.ExecutablePath);
                bool playGlassSound = !Settings.MuteGlassBarSoundForApps && !appHasSignatureSound;

                // Never duplicate native Windows banners for Discord, Slack, or other desktop apps:
                // show a GlassBar floating banner ONLY when the user explicitly opts in via EnableAppUnreadBanners.
                bool allowBanner = Settings.EnableAppUnreadBanners;
                if (allowBanner && LastAppBannerTimes.TryGetValue(key, out DateTime lastAt) && (now - lastAt).TotalSeconds < 6.0)
                {
                    // Still coalesce/update an already-visible toast without spamming new popups
                    allowBanner = ActiveToasts.Any(t => string.Equals(t.Item.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase));
                }
                if (allowBanner)
                    LastAppBannerTimes[key] = now;

                ShowNotification(new GlassNotificationItem
                {
                    GroupKey = groupKey,
                    Kind = GlassNotificationKind.AppUnread,
                    AppName = app.Name,
                    Title = app.Name,
                    Subtitle = subtitle,
                    Body = body,
                    AccentColorHex = Settings.AccentColorHex,
                    TimestampLocal = now,
                    AppIconHandle = app.IconHandle,
                    ExecutablePath = app.ExecutablePath,
                    TargetHwnd = app.RunningHwnd,
                    UnreadCount = currentUnread,
                    PlayGlassBarSound = playGlassSound,
                    ActionLabel = "Ouvrir"
                }, forceDisplay: false, showBanner: allowBanner);
            }
        }

        // Remove stale entries for apps that were closed
        foreach (string staleKey in LastAppUnreadCounts.Keys.Where(k => !seenKeys.Contains(k)).ToList())
        {
            LastAppUnreadCounts.Remove(staleKey);
            string groupKey = $"app:{staleKey}";
            if (NotificationHistory.RemoveAll(n => string.Equals(n.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase)) > 0)
                historyChanged = true;
            var openToast = ActiveToasts.FirstOrDefault(t => string.Equals(t.Item.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase));
            openToast?.BeginSmoothClose();
        }

        if (historyChanged)
        {
            SyncNotificationIndicators();
            _notificationCenter?.RefreshData();
        }

        _hasBaselineAppUnread = true;
    }

    private static void ShowNotificationCenter(GlassBarWindow sourceBar)
    {
        if (_compositor is null || _d2d is null || _sharedGlassBrush is null)
            return;

        if (_notificationCenter is not null)
        {
            CloseActivePopup();
            return;
        }

        CloseActivePopup();

        _notificationCenter = new GlassNotificationCenterWindow(
            WindowClassName,
            sourceBar.Monitor,
            _compositor,
            _d2d,
            _sharedGlassBrush,
            _activeTheme,
            Settings,
            getHistory: () => NotificationHistory,
            getCalendar: () => _calendarProvider?.GetLiveSnapshot(DateTime.Now)
                               ?? new CalendarSnapshot(false, 0, null, [], null),
            onDismissOne: id =>
            {
                NotificationHistory.RemoveAll(n => n.Id == id);
                SyncNotificationIndicators();
            },
            onClearAll: () =>
            {
                NotificationHistory.Clear();
                SyncNotificationIndicators();
            },
            onToggleDnd: ToggleDoNotDisturb,
            onTestNotification: ShowTestCalendarNotification,
            onClosed: () => _notificationCenter = null);
    }

    private static void ToggleDoNotDisturb()
    {
        Settings.DoNotDisturb = !Settings.DoNotDisturb;
        Settings.Save();
        foreach (var bar in WindowsByHwnd.Values)
            bar.LayoutAndRender(animateDock: false);
        _notificationCenter?.RefreshData();
        _settingsWindow?.RefreshUi();
    }

    private static void SyncNotificationIndicators()
    {
        int count = NotificationHistory.Count;
        foreach (var bar in WindowsByHwnd.Values)
            bar.SetNotificationIndicator(count);
    }

    private static void ToggleTheme()
    {
        Settings.ActiveThemeId = _activeTheme.IsDark ? _lightTheme.Id : _darkTheme.Id;
        Settings.Save();
        ApplyLiveAppearanceChange();
    }

    private static void ToggleCompact()
    {
        if (_sharedGlassBrush is null) return;
        Settings.IsCompactMode = !Settings.IsCompactMode;
        Settings.Save();
        RebuildMonitorBars();
        _settingsWindow?.RefreshUi();
    }

    private static void ToggleNativeTaskbar()
    {
        Settings.HideNativeTaskbar = !Settings.HideNativeTaskbar;
        Settings.Save();
        if (Settings.HideNativeTaskbar)
            _taskbarController?.HideNativeTaskbar();
        else
            _taskbarController?.RestoreNativeTaskbar();

        RebuildMonitorBars();
        _settingsWindow?.RefreshUi();
    }

    private static void ToggleWidget(string widgetKey)
    {
        switch (widgetKey)
        {
            case "clock": Settings.ShowClockWidget = !Settings.ShowClockWidget; break;
            case "music": Settings.ShowMusicWidget = !Settings.ShowMusicWidget; break;
            case "calendar": Settings.ShowCalendarWidget = !Settings.ShowCalendarWidget; break;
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

        if (_activePopup is not null && _activePopup.TryHandleMessage(hwnd, msg, wParam, lParam, out nint popupResult))
            return popupResult;

        if (_startMenu is not null && hwnd == _startMenu.Hwnd)
            return _startMenu.HandleMessage(msg, wParam, lParam);

        if (_agendaWindow is not null && hwnd == _agendaWindow.Hwnd)
            return _agendaWindow.HandleMessage(msg, wParam, lParam);

        if (_audioWindow is not null && hwnd == _audioWindow.Hwnd)
            return _audioWindow.HandleMessage(msg, wParam, lParam);

        if (_brightnessWindow is not null && hwnd == _brightnessWindow.Hwnd)
            return _brightnessWindow.HandleMessage(msg, wParam, lParam);

        if (_networkWindow is not null && hwnd == _networkWindow.Hwnd)
            return _networkWindow.HandleMessage(msg, wParam, lParam);

        if (_controlCenter is not null && hwnd == _controlCenter.Hwnd)
            return _controlCenter.HandleMessage(msg, wParam, lParam);

        if (_bgAppsWindow is not null && hwnd == _bgAppsWindow.Hwnd)
            return _bgAppsWindow.HandleMessage(msg, wParam, lParam);

        if (_clockCalendarWindow is not null && hwnd == _clockCalendarWindow.Hwnd)
            return _clockCalendarWindow.HandleMessage(msg, wParam, lParam);

        if (_windowPicker is not null && hwnd == _windowPicker.Hwnd)
            return _windowPicker.HandleMessage(msg, wParam, lParam);

        if (_notificationCenter is not null && hwnd == _notificationCenter.Hwnd)
            return _notificationCenter.HandleMessage(msg, wParam, lParam);

        for (int i = 0; i < ActiveToasts.Count; i++)
        {
            if (hwnd == ActiveToasts[i].Hwnd)
                return ActiveToasts[i].HandleMessage(msg, wParam, lParam);
        }

        if (_settingsWindow is not null && hwnd == _settingsWindow.Hwnd)
            return _settingsWindow.HandleMessage(msg, wParam, lParam);

        if (hwnd == _messageHwnd)
        {
            if (_shellHookMsg != 0 && msg == _shellHookMsg)
            {
                if ((int)wParam == HostWin32.HSHELL_FLASH && lParam != 0)
                    _windowTracker?.NotifyWindowFlashed(lParam);
                return 0;
            }

            switch (msg)
            {
                case HostWin32.WM_TIMER when (nuint)wParam == WidgetTimerId:
                    _taskbarController?.EnsureHidden();
                    _taskbarController?.EnforceWorkAreas();
                    UpdateFullscreenVisibility();
                    PushWidgetSnapshots();
                    return 0;

                case HostWin32.WM_TIMER when (nuint)wParam == CalendarTimerId:
                    if (_calendarProvider is not null)
                        _ = _calendarProvider.RefreshAsync();
                    return 0;

                case HostWin32.WM_TIMER when (nuint)wParam == WeatherTimerId:
                    if (_weatherProvider is not null)
                        _ = _weatherProvider.RefreshAsync();
                    return 0;

                case HostWin32.WM_TIMER when (nuint)wParam == StartGifTimerId:
                    var gifMedia = _d2d?.GetOrLoadStartMedia(Settings.StartButtonImagePath);
                    if (gifMedia is { IsAnimated: true })
                    {
                        int frameIdx = gifMedia.GetFrameIndexAt(Stopwatch.GetTimestamp());
                        if (frameIdx != _lastStartGifFrame)
                        {
                            _lastStartGifFrame = frameIdx;
                            foreach (var bar in WindowsByHwnd.Values)
                                bar.RedrawStartGifTick();
                        }
                    }
                    else
                    {
                        SyncStartGifTimer();
                    }
                    return 0;

                case HostWin32.WM_APP_MEDIA_CHANGED:
                case HostWin32.WM_APP_CALENDAR_CHANGED:
                    PushWidgetSnapshots();
                    _settingsWindow?.RefreshUi();
                    return 0;

                case HostWin32.WM_APP_VSYNC_TICK:
                    _framePacer?.AcknowledgeTick();
                    bool anyBarAnimating = false;
                    foreach (var bar in WindowsByHwnd.Values)
                    {
                        if (bar.IsAnimating)
                        {
                            bar.TickAnimationFrame();
                            if (bar.IsAnimating)
                                anyBarAnimating = true;
                        }
                    }
                    if (_genieCoordinator is not null && _genieCoordinator.IsAnimating)
                    {
                        _genieCoordinator.TickAll();
                        if (_genieCoordinator.IsAnimating)
                            anyBarAnimating = true;
                    }
                    if (!anyBarAnimating)
                        _framePacer?.Stop();
                    return 0;

                case HostWin32.WM_APP_TOGGLE_START_MENU:
                    ToggleStartMenuOnCursorMonitor();
                    return 0;

                case HostWin32.WM_DISPLAYCHANGE:
                    RebuildMonitorBars();
                    return 0;

                case AppUpdates.QuitForUpdate:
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
        MacNotificationSound.Stop();
        foreach (var toast in ActiveToasts.ToList())
            toast.Dispose();
        ActiveToasts.Clear();
        _settingsWindow?.Dispose();
        _settingsWindow = null;
        Settings.Save();
        _windowTracker?.Dispose();
        _winKeyInterceptor?.Dispose();
        _winKeyInterceptor = null;
        _mediaProvider?.Dispose();
        _calendarProvider?.Dispose();
        _weatherProvider?.Dispose();
        _audioProvider?.Dispose();
        _brightnessProvider?.Dispose();
        _bgAppsScanner?.Dispose();
        _pinnedIcons?.Dispose();
        _taskbarController?.Dispose();

        _framePacer?.Dispose();
        _framePacer = null;
        _genieCoordinator?.Dispose();
        _genieCoordinator = null;
        foreach (var bar in WindowsByHwnd.Values.ToList())
            bar.Dispose();
        WindowsByHwnd.Clear();

        if (_messageHwnd != 0)
        {
            HostWin32.DeregisterShellHookWindow(_messageHwnd);
            HostWin32.KillTimer(_messageHwnd, WidgetTimerId);
            HostWin32.KillTimer(_messageHwnd, CalendarTimerId);
            HostWin32.KillTimer(_messageHwnd, WeatherTimerId);
            if (_startGifTimerRunning)
            {
                HostWin32.KillTimer(_messageHwnd, StartGifTimerId);
                _startGifTimerRunning = false;
            }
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
