using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using GlassBar.Core.DesignSystem;
using GlassBar.Core.Models;
using GlassBar.Rendering;
using GlassBar.Shell;
using GlassBar.Widgets;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace GlassBar.Host;

internal enum ControlCenterView
{
    Main,
    Sound,
    Display,
    Wifi
}

/// <summary>
/// Unified harmonized Orchard-style Control Center flyout with 4 seamless views:
/// - Main Overview (Wi-Fi, Bluetooth, DND, mini Now Playing, Display &amp; Sound sliders, Dark Mode toggle)
/// - Sound Sub-view (&lt; Contrôles -> Master slider, Audio Output picker, Per-App Core Audio Volume Mixer)
/// - Display Sub-view (&lt; Contrôles -> Per-monitor DDC/CI sliders + Night Light / Dark Mode / HDR circular toggles)
/// - Wi-Fi Sub-view (&lt; Contrôles -> Live network status &amp; clickable Wi-Fi profiles)
/// </summary>
internal sealed class GlassControlCenterWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float CardW = 416f;
    private const float OuterRadius = 22f;

    private readonly MonitorDescriptor _anchorMonitor;
    private readonly IReadOnlyList<MonitorDescriptor> _allMonitors;
    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private GlassTheme _theme;
    private readonly float _dpiScale;

    private readonly CoreAudioProvider _audioProvider;
    private readonly MonitorBrightnessProvider _brightnessProvider;
    private readonly NetworkStatusProvider _networkProvider;
    private readonly MediaSessionProvider? _mediaProvider;
    private readonly PinnedAppIconService _iconService;
    private readonly Action _onVolumeOrBrightnessChanged;
    private readonly Action _onToggleDarkMode;
    private readonly Func<bool> _getDoNotDisturb;
    private readonly Action _onToggleDoNotDisturb;
    private readonly Action _onOpenGlassBarSettings;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private ControlCenterView _view;
    private float _cardH;

    private AudioSnapshot _masterAudio;
    private List<AudioOutputDeviceItem> _outputDevices = [];
    private List<AppAudioSessionItem> _appSessions = [];
    private readonly Dictionary<nint, int> _brightnessByMon = [];
    private NetworkDetailedStatus _netStatus = null!;
    private List<WifiNetworkEntry> _wifiNetworks = [];
    private bool _isScanningWifi;

    private readonly List<(string Id, RectangleF Rect, Action OnClick)> _hits = [];
    private readonly List<(string Id, RectangleF TrackRect, Action<int> OnDrag)> _sliders = [];

    private string? _hoveredId;
    private string? _draggingSliderId;
    private bool _trackingLeave;
    private bool _disposed;

    // 144Hz micro-animation engine (directional view slide/fade, smooth hover glow, toggle knob glide)
    private readonly HighResFramePacer _framePacer;
    private volatile bool _animActive;
    private long _lastAnimTicks;
    private float _viewTransT = 1f;
    private int _viewSlideDir = 1;
    private float _muteKnobT;
    private readonly Dictionary<string, float> _hoverAnim = new(StringComparer.Ordinal);

    private readonly IDWriteTextFormat _backFont;
    private readonly IDWriteTextFormat _sectionFont;
    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _rowFont;
    private readonly IDWriteTextFormat _subFont;
    private readonly IDWriteTextFormat _microFont;

    public nint Hwnd { get; }
    public ControlCenterView CurrentView => _view;

    public GlassControlCenterWindow(
        string windowClassName,
        MonitorDescriptor anchorMonitor,
        IReadOnlyList<MonitorDescriptor> allMonitors,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        CoreAudioProvider audioProvider,
        MonitorBrightnessProvider brightnessProvider,
        NetworkStatusProvider networkProvider,
        MediaSessionProvider? mediaProvider,
        PinnedAppIconService iconService,
        Action onVolumeOrBrightnessChanged,
        Action onToggleDarkMode,
        Func<bool> getDoNotDisturb,
        Action onToggleDoNotDisturb,
        Action onOpenGlassBarSettings,
        Action onClosed,
        ControlCenterView initialView = ControlCenterView.Main)
    {
        _anchorMonitor = anchorMonitor;
        _allMonitors = allMonitors;
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = anchorMonitor.ScaleFactor;
        _audioProvider = audioProvider;
        _brightnessProvider = brightnessProvider;
        _networkProvider = networkProvider;
        _mediaProvider = mediaProvider;
        _iconService = iconService;
        _onVolumeOrBrightnessChanged = onVolumeOrBrightnessChanged;
        _onToggleDarkMode = onToggleDarkMode;
        _getDoNotDisturb = getDoNotDisturb;
        _onToggleDoNotDisturb = onToggleDoNotDisturb;
        _onOpenGlassBarSettings = onOpenGlassBarSettings;
        _onClosed = onClosed;
        _view = initialView;

        RefreshDataForView();

        string font = theme.Typography.FontFamily;
        _backFont = MakeFmt(_d2d, font, FontWeight.Medium, 14.0f);
        _sectionFont = MakeFmt(_d2d, font, FontWeight.SemiBold, 15.6f);
        _titleFont = MakeFmt(_d2d, font, FontWeight.SemiBold, 14.2f);
        _rowFont = MakeFmt(_d2d, font, FontWeight.Medium, 13.8f);
        _subFont = MakeFmt(_d2d, font, FontWeight.Normal, 12.0f);
        _microFont = MakeFmt(_d2d, font, FontWeight.Medium, 11.4f);

        _cardH = ComputeCardHeight();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarControlCenter", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassControlCenterWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.14f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        ApplyCardBounds(animate: false);

        _muteKnobT = _masterAudio.IsMuted ? 0f : 1f;
        _framePacer = new HighResFramePacer(Hwnd, HostWin32.WM_APP_VSYNC_TICK, anchorMonitor.RefreshRateHz, $"GlassCC-{anchorMonitor.RefreshRateHz}Hz");

        Redraw();
        _card.PlayEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);

        if (_view == ControlCenterView.Wifi)
            StartWifiScanAsync();
    }

    private static IDWriteTextFormat MakeFmt(Direct2DContext d2d, string font, FontWeight w, float size)
    {
        var f = d2d.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush glassBrush)
    {
        if (_disposed) return;
        _theme = theme;
        _card.UpdateGlassBrush(glassBrush);
        _card.ApplyTheme(theme);
        Redraw();
    }

    public void UpdateAudioSnapshot(AudioSnapshot audio)
    {
        if (_disposed || _draggingSliderId == "master_vol") return;
        _masterAudio = audio;
        Redraw();
    }

    private void RefreshDataForView()
    {
        _masterAudio = _audioProvider.Sample();
        _netStatus = _networkProvider.GetDetailedStatus();
        foreach (var m in _allMonitors)
            _brightnessByMon[m.Handle] = _brightnessProvider.GetBrightness(m.Handle);

        if (_view == ControlCenterView.Sound)
        {
            _outputDevices = _audioProvider.GetOutputDevices();
            _appSessions = _audioProvider.GetActiveAppSessions();
        }
    }

    public void NavigateTo(ControlCenterView next)
    {
        if (_disposed) return;
        HostWin32.SetForegroundWindow(Hwnd);
        if (_view == next) return;
        SwitchView(next);
    }

    private void SwitchView(ControlCenterView next)
    {
        if (_disposed) return;
        _viewSlideDir = next == ControlCenterView.Main ? -1 : 1;
        _viewTransT = 0f;
        _view = next;
        _hoveredId = null;
        _hoverAnim.Clear();
        _draggingSliderId = null;
        RefreshDataForView();
        if (_view == ControlCenterView.Wifi && _wifiNetworks.Count == 0 && !_isScanningWifi)
            StartWifiScanAsync();

        _cardH = ComputeCardHeight();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_cardH);
        HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH, HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);
        ApplyCardBounds(animate: false);
        _card.PlaySoftMorphPulse();
        EnsureAnimRunning();
        Redraw();
    }

    private void EnsureAnimRunning()
    {
        if (_disposed || _animActive) return;
        _lastAnimTicks = Stopwatch.GetTimestamp();
        _animActive = true;
        _framePacer.Start();
    }

    private void StepAnimations()
    {
        if (_disposed) return;

        long now = Stopwatch.GetTimestamp();
        float dt = (float)((now - _lastAnimTicks) / (double)Stopwatch.Frequency);
        _lastAnimTicks = now;
        dt = Math.Clamp(dt, 0.001f, 0.04f);

        bool stillMoving = false;

        if (_viewTransT < 1f)
        {
            _viewTransT = MathF.Min(1f, _viewTransT + dt / 0.22f);
            if (_viewTransT < 1f) stillMoving = true;
        }

        float targetMute = _masterAudio.IsMuted ? 0f : 1f;
        float muteDelta = targetMute - _muteKnobT;
        if (MathF.Abs(muteDelta) > 0.004f)
        {
            _muteKnobT += muteDelta * (1f - MathF.Exp(-24f * dt));
            stillMoving = true;
        }
        else _muteKnobT = targetMute;

        float hoverK = 1f - MathF.Exp(-22f * dt);
        if (_hoveredId is not null && !_hoverAnim.ContainsKey(_hoveredId))
            _hoverAnim[_hoveredId] = 0f;

        if (_hoverAnim.Count > 0)
        {
            List<string>? toRemove = null;
            foreach (string key in _hoverAnim.Keys.ToList())
            {
                float target = key == _hoveredId ? 1f : 0f;
                float val = _hoverAnim[key];
                val += (target - val) * hoverK;
                if (MathF.Abs(target - val) > 0.005f)
                {
                    _hoverAnim[key] = val;
                    stillMoving = true;
                }
                else if (target == 0f) (toRemove ??= []).Add(key);
                else _hoverAnim[key] = 1f;
            }
            if (toRemove is not null)
                foreach (string k in toRemove) _hoverAnim.Remove(k);
        }

        if (!stillMoving)
        {
            _animActive = false;
            _framePacer.Stop();
        }

        Redraw();
    }

    private float GetHover(string id) => _hoverAnim.TryGetValue(id, out float v) ? v : (id == _hoveredId ? 1f : 0f);

    private void StartWifiScanAsync()
    {
        _isScanningWifi = true;
        Redraw();
        _ = Task.Run(() =>
        {
            var found = _networkProvider.ScanWifiNetworks();
            _wifiNetworks = found;
            _isScanningWifi = false;
        });
    }

    private float ComputeCardHeight()
    {
        return _view switch
        {
            ControlCenterView.Main => 502f,
            ControlCenterView.Display => 50f + 36f + Math.Max(1, _allMonitors.Count) * 44f + 16f + 98f + 14f + 32f + 46f,
            ControlCenterView.Sound =>
                50f + 78f + 14f +
                (28f + Math.Max(1, Math.Min(_outputDevices.Count, 4)) * 40f + 14f) +
                (28f + Math.Max(1, Math.Min(_appSessions.Count, 6)) * 40f + 12f) +
                32f + 46f,
            ControlCenterView.Wifi =>
                50f + 74f + 14f + Math.Max(1, Math.Min(_wifiNetworks.Count, 5)) * 40f + 36f + 46f,
            _ => 480f
        };
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx(float cardH)
    {
        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((cardH + PadDip * 2f) * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int idealX = _anchorX - winW / 2;
        int idealY = _anchorY - winH + padPx;
        int winX = Math.Clamp(idealX, _anchorMonitor.Bounds.Left - padPx, _anchorMonitor.Bounds.Right - winW + padPx);
        int winY = Math.Clamp(idealY, _anchorMonitor.Bounds.Top - padPx, _anchorMonitor.Bounds.Bottom - winH + padPx);
        return (winX, winY, winW, winH);
    }

    private void ApplyCardBounds(bool animate) =>
        _card.SetBounds(PadDip, PadDip, CardW, _cardH, OuterRadius, _dpiScale, animatePosition: animate);

    private void Redraw()
    {
        if (_disposed) return;
        _hits.Clear();
        _sliders.Clear();

        bool dark = _theme.IsDark;
        Color4 primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.98f) : new Color4(0.08f, 0.09f, 0.12f, 0.96f);
        Color4 secondary = dark ? new Color4(0.72f, 0.75f, 0.82f, 0.72f) : new Color4(0.28f, 0.31f, 0.37f, 0.72f);
        Color4 accentBlue = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        Color4 softBlue = new(
            accentBlue.R + (1f - accentBlue.R) * 0.28f,
            accentBlue.G + (1f - accentBlue.G) * 0.28f,
            accentBlue.B + (1f - accentBlue.B) * 0.28f,
            1.0f);
        Color4 macRed = new(1.00f, 0.36f, 0.34f, 1.0f);

        _card.Redraw((dc, w, h) =>
        {
            float t = Math.Clamp(_viewTransT, 0f, 1f);
            float ease = 1f - MathF.Pow(1f - t, 3f);
            float slideX = (1f - ease) * 28f * _viewSlideDir;
            bool animatingView = t < 0.998f;

            Matrix3x2 saved = dc.Transform;
            if (animatingView)
            {
                dc.PushLayer(new LayerParameters1
                {
                    ContentBounds = new Vortice.RawRectF(0f, 0f, w, h),
                    MaskAntialiasMode = AntialiasMode.PerPrimitive,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = Math.Clamp(0.15f + 0.85f * ease, 0f, 1f)
                }, null!);
                dc.Transform = Matrix3x2.CreateTranslation(slideX, 0f) * saved;
            }

            try
            {
                switch (_view)
                {
                    case ControlCenterView.Main:
                        DrawMainView(dc, w, h, dark, primary, secondary, accentBlue, softBlue, macRed);
                        break;
                    case ControlCenterView.Sound:
                        DrawSoundView(dc, w, h, dark, primary, secondary, accentBlue, softBlue, macRed);
                        break;
                    case ControlCenterView.Display:
                        DrawDisplayView(dc, w, h, dark, primary, secondary, accentBlue, softBlue);
                        break;
                    case ControlCenterView.Wifi:
                        DrawWifiView(dc, w, h, dark, primary, secondary, accentBlue, softBlue);
                        break;
                }
            }
            finally
            {
                if (animatingView)
                {
                    dc.Transform = saved;
                    dc.PopLayer();
                }
            }
        });
    }

    private void DrawMainView(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 accentBlue, Color4 softBlue, Color4 macRed)
    {
        const float pad = 16f;
        const float gap = 12f;
        float colW = (w - pad * 2f - gap) * 0.5f; // 186
        float y = pad;

        // Top-Left stack: Wi-Fi, Bluetooth, Ne pas déranger (3 compact pills, exact Image 4 layout!)
        float pillH = 54f;
        float pillGap = 9f;

        bool wifiOn = _netStatus.Kind != NetworkKind.Offline;
        string wifiSub = !wifiOn ? "Déconnecté" : Truncate(_netStatus.DisplayName, 17);
        DrawTogglePill(dc, new RectangleF(pad, y, colW, pillH), "cc_wifi",
            "Wi-Fi", wifiSub, iconKind: 0, active: wifiOn, dark, primary, secondary, accentBlue,
            () => SwitchView(ControlCenterView.Wifi));

        DrawTogglePill(dc, new RectangleF(pad, y + (pillH + pillGap), colW, pillH), "cc_bt",
            "Bluetooth", "Appareils", iconKind: 1, active: false, dark, primary, secondary, accentBlue,
            () => { Close(); ShellActions.OpenSettingsUri("ms-settings:bluetooth"); });

        bool dndOn = _getDoNotDisturb();
        DrawTogglePill(dc, new RectangleF(pad, y + (pillH + pillGap) * 2f, colW, pillH), "cc_dnd",
            "Ne pas déranger", dndOn ? "Activé" : "Désactivé", iconKind: 2, active: dndOn, dark, primary, secondary, accentBlue,
            () => { _onToggleDoNotDisturb(); Redraw(); });

        // Top-Right stack: Mini Now Playing card + 2 quick action tiles underneath (exact Image 4 layout!)
        float rightX = pad + colW + gap;
        float mediaH = pillH * 2f + pillGap; // 117
        DrawMiniMediaCard(dc, new RectangleF(rightX, y, colW, mediaH), dark, primary, secondary, accentBlue);

        float miniTileW = (colW - 10f) * 0.5f;
        float miniTileY = y + mediaH + pillGap;
        DrawIconActionTile(dc, new RectangleF(rightX, miniTileY, miniTileW, pillH), "cc_snip",
            iconKind: 3, dark, primary, () => { Close(); ShellActions.OpenScreenSnip(); });
        DrawIconActionTile(dc, new RectangleF(rightX + miniTileW + 10f, miniTileY, miniTileW, pillH), "cc_winset",
            iconKind: 4, dark, primary, () => { Close(); ShellActions.OpenSettingsUri("ms-settings:"); });

        y += pillH * 3f + pillGap * 2f + 12f; // 192

        // Middle Card 1: Affichage (Display brightness slider — click header to open Display sub-view!)
        float sliderCardH = 78f;
        var dispCard = new RectangleF(pad, y, w - pad * 2f, sliderCardH);
        DrawInsetCard(dc, dispCard, 16f, dark);
        int curBri = _brightnessByMon.TryGetValue(_anchorMonitor.Handle, out int bv) ? bv : 80;
        var dispHeaderRect = new RectangleF(dispCard.X + 8f, dispCard.Y + 6f, dispCard.Width - 16f, 26f);
        _hits.Add(("cc_open_display", dispHeaderRect, () => SwitchView(ControlCenterView.Display)));

        using (var pb = dc.CreateSolidColorBrush(primary))
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _titleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Affichage", _titleFont, new Vortice.Mathematics.Rect(dispCard.X + 14f, dispCard.Y + 8f, 140f, 22f), pb);
            _subFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText($"{Truncate(_anchorMonitor.FriendlyName, 20)}  ›", _subFont,
                new Vortice.Mathematics.Rect(dispCard.Right - 200f, dispCard.Y + 8f, 186f, 22f),
                _hoveredId == "cc_open_display" ? pb : sb);
        }

        DrawSleekSlider(dc, "main_bri", new RectangleF(dispCard.X + 38f, dispCard.Y + 40f, dispCard.Width - 76f, 28f),
            curBri, dark, primary, secondary, softBlue, isBrightness: true,
            onDrag: pct =>
            {
                _brightnessByMon[_anchorMonitor.Handle] = pct;
                _brightnessProvider.SetBrightness(_anchorMonitor.Handle, pct);
                _onVolumeOrBrightnessChanged();
                Redraw();
            });

        y += sliderCardH + 12f;

        // Middle Card 2: Son (Master volume slider — click header to open Sound sub-view!)
        var soundCard = new RectangleF(pad, y, w - pad * 2f, sliderCardH);
        DrawInsetCard(dc, soundCard, 16f, dark);
        var soundHeaderRect = new RectangleF(soundCard.X + 8f, soundCard.Y + 6f, soundCard.Width - 16f, 26f);
        _hits.Add(("cc_open_sound", soundHeaderRect, () => SwitchView(ControlCenterView.Sound)));

        using (var pb = dc.CreateSolidColorBrush(primary))
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _titleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Son", _titleFont, new Vortice.Mathematics.Rect(soundCard.X + 14f, soundCard.Y + 8f, 120f, 22f), pb);
            _subFont.TextAlignment = TextAlignment.Trailing;
            string volLbl = _masterAudio.IsMuted ? "Muet  ›" : $"{_masterAudio.VolumePercent} %  ›";
            dc.DrawText(volLbl, _subFont,
                new Vortice.Mathematics.Rect(soundCard.Right - 160f, soundCard.Y + 8f, 146f, 22f),
                _hoveredId == "cc_open_sound" ? pb : sb);
        }

        DrawSleekSlider(dc, "master_vol", new RectangleF(soundCard.X + 38f, soundCard.Y + 40f, soundCard.Width - 76f, 28f),
            _masterAudio.IsMuted ? 0 : _masterAudio.VolumePercent, dark, primary, secondary, _masterAudio.IsMuted ? macRed : softBlue, isBrightness: false,
            onDrag: pct =>
            {
                _masterAudio = new AudioSnapshot(pct, false, true);
                _audioProvider.SetVolume(pct);
                _onVolumeOrBrightnessChanged();
                Redraw();
            });

        y += sliderCardH + 12f;

        // Bottom Quick Row: Mode Sombre pill + Éclairage nocturne pill
        float botPillH = 54f;
        DrawTogglePill(dc, new RectangleF(pad, y, colW, botPillH), "cc_darkmode",
            "Mode Sombre", dark ? "Activé" : "Désactivé", iconKind: 5, active: dark, dark, primary, secondary, accentBlue,
            () => _onToggleDarkMode());

        DrawTogglePill(dc, new RectangleF(rightX, y, colW, botPillH), "cc_nightlight",
            "Éclairage noct.", "Affichage", iconKind: 2, active: false, dark, primary, secondary, accentBlue,
            () => { Close(); ShellActions.OpenSettingsUri("ms-settings:nightlight"); });

        DrawBottomFooter(dc, w, h, dark, primary, secondary);
    }

    private void DrawSoundView(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 accentBlue, Color4 softBlue, Color4 macRed)
    {
        const float pad = 16f;
        DrawBackHeader(dc, w, dark, primary, secondary, showMuteToggle: true, accentBlue, macRed);

        float y = 50f;

        // Master Sound Slider Card (Image 2 top!)
        var masterCard = new RectangleF(pad, y, w - pad * 2f, 78f);
        DrawInsetCard(dc, masterCard, 16f, dark);
        using (var pb = dc.CreateSolidColorBrush(primary))
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Son", _sectionFont, new Vortice.Mathematics.Rect(masterCard.X + 14f, masterCard.Y + 8f, 140f, 24f), pb);
            _subFont.TextAlignment = TextAlignment.Trailing;
            dc.DrawText(_masterAudio.IsMuted ? "Muet" : $"{_masterAudio.VolumePercent} %", _subFont,
                new Vortice.Mathematics.Rect(masterCard.Right - 94f, masterCard.Y + 8f, 80f, 24f), sb);
        }
        DrawSleekSlider(dc, "master_vol", new RectangleF(masterCard.X + 38f, masterCard.Y + 40f, masterCard.Width - 76f, 28f),
            _masterAudio.IsMuted ? 0 : _masterAudio.VolumePercent, dark, primary, secondary, _masterAudio.IsMuted ? macRed : softBlue, isBrightness: false,
            onDrag: pct =>
            {
                _masterAudio = new AudioSnapshot(pct, false, true);
                _audioProvider.SetVolume(pct);
                _onVolumeOrBrightnessChanged();
                Redraw();
            });

        y += 78f + 14f;

        // Sortie (Output devices — exact Image 2 style with sky-blue circular active icon!)
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _subFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Sortie", _subFont, new Vortice.Mathematics.Rect(pad + 6f, y, 180f, 22f), sb);
        }
        y += 26f;

        int devCount = Math.Min(_outputDevices.Count, 4);
        if (devCount == 0)
        {
            using var sb = dc.CreateSolidColorBrush(secondary);
            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Aucun périphérique détecté", _rowFont, new Vortice.Mathematics.Rect(pad + 10f, y, w - pad * 2f, 34f), sb);
            y += 40f;
        }
        else
        {
            for (int i = 0; i < devCount; i++)
            {
                var dev = _outputDevices[i];
                var rowRect = new RectangleF(pad, y, w - pad * 2f, 38f);
                string id = $"out_dev_{i}";
                _hits.Add((id, rowRect, () =>
                {
                    if (_audioProvider.SetDefaultOutputDevice(dev.Id))
                    {
                        _outputDevices = _audioProvider.GetOutputDevices();
                        _masterAudio = _audioProvider.Sample();
                        _onVolumeOrBrightnessChanged();
                        Redraw();
                    }
                }));

                bool hov = _hoveredId == id;
                if (hov)
                {
                    using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
                    dc.FillRoundedRectangle(new RoundedRectangle(rowRect, 10f, 10f), hb);
                }

                float cx = rowRect.X + 19f;
                float cy = rowRect.Y + rowRect.Height * 0.5f;
                Color4 circleCol = dev.IsDefault ? softBlue : (dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.08f));
                using (var cb = dc.CreateSolidColorBrush(circleCol))
                    dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 14.5f, 14.5f), cb);

                using (var ib = dc.CreateSolidColorBrush(dev.IsDefault ? new Color4(0.06f, 0.08f, 0.14f, 0.95f) : primary))
                    DrawSmallGlyph(dc, 6, cx, cy, ib);

                using (var tb = dc.CreateSolidColorBrush(dev.IsDefault ? primary : new Color4(primary.R, primary.G, primary.B, 0.80f)))
                {
                    _rowFont.TextAlignment = TextAlignment.Leading;
                    dc.DrawText(Truncate(dev.FriendlyName, 36), _rowFont,
                        new Vortice.Mathematics.Rect(rowRect.X + 42f, rowRect.Y, rowRect.Width - 50f, rowRect.Height), tb);
                }
                y += 40f;
            }
        }

        y += 10f;

        // Applications (Per-App Core Audio Volume Mixer — exact Image 2 style!)
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _subFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Applications", _subFont, new Vortice.Mathematics.Rect(pad + 6f, y, 180f, 22f), sb);
        }
        y += 26f;

        int appCount = Math.Min(_appSessions.Count, 6);
        if (appCount == 0)
        {
            using var sb = dc.CreateSolidColorBrush(secondary);
            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Aucune application audio active", _rowFont, new Vortice.Mathematics.Rect(pad + 10f, y, w - pad * 2f, 34f), sb);
            y += 40f;
        }
        else
        {
            for (int i = 0; i < appCount; i++)
            {
                var sess = _appSessions[i];
                var rowRect = new RectangleF(pad, y, w - pad * 2f, 38f);
                float cx = rowRect.X + 19f;
                float cy = rowRect.Y + rowRect.Height * 0.5f;

                // Clickable sky-blue circular app mute icon on left (exact Image 2 look!)
                string muteId = $"app_mute_{i}";
                _hits.Add((muteId, new RectangleF(rowRect.X + 2f, rowRect.Y + 2f, 34f, 34f), () =>
                {
                    _audioProvider.ToggleAppSessionMute(sess.SessionKey);
                    _appSessions = _audioProvider.GetActiveAppSessions();
                    Redraw();
                }));

                using (var cb = dc.CreateSolidColorBrush(sess.IsMuted ? new Color4(macRed.R, macRed.G, macRed.B, 0.35f) : softBlue))
                    dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 14.5f, 14.5f), cb);

                nint hIcon = !string.IsNullOrWhiteSpace(sess.ExecutablePath) ? _iconService.GetIconForPath(sess.ExecutablePath) : 0;
                if (hIcon != 0)
                {
                    using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, hIcon);
                    if (bmp is not null)
                        dc.DrawBitmap(bmp, new Vortice.RawRectF(cx - 9f, cy - 9f, cx + 9f, cy + 9f),
                            sess.IsMuted ? 0.45f : 1f, InterpolationMode.HighQualityCubic, null, null);
                }
                else
                {
                    using var ib = dc.CreateSolidColorBrush(new Color4(0.06f, 0.08f, 0.14f, 0.95f));
                    DrawSmallGlyph(dc, 6, cx, cy, ib);
                }

                // App name
                using (var tb = dc.CreateSolidColorBrush(primary))
                {
                    _rowFont.TextAlignment = TextAlignment.Leading;
                    dc.DrawText(Truncate(sess.DisplayName, 18), _rowFont,
                        new Vortice.Mathematics.Rect(rowRect.X + 42f, rowRect.Y, 160f, rowRect.Height), tb);
                }

                // Thin sleek horizontal white slider bar on the right (exact Image 2 look!)
                var sliderRect = new RectangleF(rowRect.Right - 166f, rowRect.Y + 6f, 158f, 26f);
                int idxCopy = i;
                DrawCompactInlineSlider(dc, $"app_vol_{i}", sliderRect, sess.IsMuted ? 0 : sess.VolumePercent, dark,
                    sess.IsMuted ? macRed : new Color4(0.95f, 0.96f, 0.99f, 0.92f),
                    pct =>
                    {
                        _audioProvider.SetAppSessionVolume(sess.SessionKey, pct);
                        _appSessions[idxCopy] = sess with { VolumePercent = pct, IsMuted = false };
                        Redraw();
                    });

                y += 40f;
            }
        }

        // Bottom link: "Paramètres audio…"
        DrawFooterActionLink(dc, pad, y + 4f, "sound_settings", "Paramètres audio…", primary, secondary,
            () => { Close(); ShellActions.OpenSettingsUri("ms-settings:sound"); });

        DrawBottomFooter(dc, w, h, dark, primary, secondary);
    }

    private void DrawDisplayView(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 accentBlue, Color4 softBlue)
    {
        const float pad = 16f;
        DrawBackHeader(dc, w, dark, primary, secondary, showMuteToggle: false, accentBlue, default);

        float y = 50f;
        using (var pb = dc.CreateSolidColorBrush(primary))
        {
            _sectionFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Affichage", _sectionFont, new Vortice.Mathematics.Rect(pad + 6f, y, 220f, 26f), pb);
        }
        y += 34f;

        // Per-Monitor DDC/CI Brightness rows (exact Image 3 layout: circle icon + monitor name + thin slider!)
        for (int i = 0; i < _allMonitors.Count; i++)
        {
            var mon = _allMonitors[i];
            int pct = _brightnessByMon.TryGetValue(mon.Handle, out int v) ? v : 80;
            var rowRect = new RectangleF(pad, y, w - pad * 2f, 40f);

            float cx = rowRect.X + 19f;
            float cy = rowRect.Y + rowRect.Height * 0.5f;
            using (var cb = dc.CreateSolidColorBrush(softBlue))
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 14.5f, 14.5f), cb);
            using (var ib = dc.CreateSolidColorBrush(new Color4(0.06f, 0.08f, 0.14f, 0.95f)))
                DrawSmallGlyph(dc, 7, cx, cy, ib);

            using (var tb = dc.CreateSolidColorBrush(primary))
            {
                _rowFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(Truncate(mon.FriendlyName, 17), _rowFont,
                    new Vortice.Mathematics.Rect(rowRect.X + 42f, rowRect.Y, 152f, rowRect.Height), tb);
            }

            var sliderRect = new RectangleF(rowRect.Right - 172f, rowRect.Y + 7f, 164f, 26f);
            nint monHandle = mon.Handle;
            DrawCompactInlineSlider(dc, $"mon_bri_{i}", sliderRect, pct, dark, softBlue, nextPct =>
            {
                _brightnessByMon[monHandle] = nextPct;
                _brightnessProvider.SetBrightness(monHandle, nextPct);
                _onVolumeOrBrightnessChanged();
                Redraw();
            }, showThumb: true);

            y += 44f;
        }

        y += 16f;

        // 3 Centered Circular Quick Toggles (Night Light | Dark Mode | HDR — exact Image 3 layout!)
        float colW = (w - pad * 2f) / 3f;
        DrawCircularFeatureToggle(dc, new RectangleF(pad, y, colW, 94f), "disp_night",
            "Éclairage noct.", "Réglages", iconKind: 2, active: false, dark, primary, secondary, accentBlue,
            () => { Close(); ShellActions.OpenSettingsUri("ms-settings:nightlight"); });

        DrawCircularFeatureToggle(dc, new RectangleF(pad + colW, y, colW, 94f), "disp_dark",
            "Mode Sombre", dark ? "Activé" : "Désactivé", iconKind: 5, active: dark, dark, primary, secondary, accentBlue,
            () => _onToggleDarkMode());

        DrawCircularFeatureToggle(dc, new RectangleF(pad + colW * 2f, y, colW, 94f), "disp_hdr",
            "HDR", "Réglages", iconKind: 7, active: false, dark, primary, secondary, accentBlue,
            () => { Close(); ShellActions.OpenSettingsUri("ms-settings:display-advanced"); });

        y += 102f;

        DrawFooterActionLink(dc, pad, y, "display_settings", "Paramètres d’affichage…", primary, secondary,
            () => { Close(); ShellActions.OpenSettingsUri("ms-settings:display"); });

        DrawBottomFooter(dc, w, h, dark, primary, secondary);
    }

    private void DrawWifiView(
        ID2D1DeviceContext dc, float w, float h, bool dark,
        Color4 primary, Color4 secondary, Color4 accentBlue, Color4 softBlue)
    {
        const float pad = 16f;
        DrawBackHeader(dc, w, dark, primary, secondary, showMuteToggle: false, accentBlue, default);

        float y = 50f;

        // Current connection summary card
        var statusCard = new RectangleF(pad, y, w - pad * 2f, 74f);
        DrawInsetCard(dc, statusCard, 16f, dark);
        float cx = statusCard.X + 28f;
        float cy = statusCard.Y + statusCard.Height * 0.5f;
        bool online = _netStatus.Kind != NetworkKind.Offline;
        using (var cb = dc.CreateSolidColorBrush(online ? accentBlue : (dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.08f))))
            dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 17.5f, 17.5f), cb);
        using (var ib = dc.CreateSolidColorBrush(online ? new Color4(1f, 1f, 1f, 0.98f) : primary))
            DrawSmallGlyph(dc, 0, cx, cy, ib);

        using (var pb = dc.CreateSolidColorBrush(primary))
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _titleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(_netStatus.DisplayName, 28), _titleFont, new Vortice.Mathematics.Rect(statusCard.X + 56f, statusCard.Y + 14f, statusCard.Width - 68f, 22f), pb);
            _subFont.TextAlignment = TextAlignment.Leading;
            string sub = online ? $"{_netStatus.SpeedOrSignalLabel} · {_netStatus.LocalIp}" : "Aucune connexion réseau";
            dc.DrawText(Truncate(sub, 38), _subFont, new Vortice.Mathematics.Rect(statusCard.X + 56f, statusCard.Y + 38f, statusCard.Width - 68f, 20f), sb);
        }

        y += 74f + 14f;

        if (_isScanningWifi)
        {
            using var sb = dc.CreateSolidColorBrush(secondary);
            _rowFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Recherche des réseaux Wi-Fi…", _rowFont, new Vortice.Mathematics.Rect(pad, y, w - pad * 2f, 34f), sb);
            y += 40f;
        }
        else if (_wifiNetworks.Count == 0)
        {
            using var sb = dc.CreateSolidColorBrush(secondary);
            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("Connexion filaire ou aucun réseau Wi-Fi", _rowFont, new Vortice.Mathematics.Rect(pad + 6f, y, w - pad * 2f, 34f), sb);
            y += 40f;
        }
        else
        {
            int count = Math.Min(_wifiNetworks.Count, 5);
            for (int i = 0; i < count; i++)
            {
                var net = _wifiNetworks[i];
                var rowRect = new RectangleF(pad, y, w - pad * 2f, 38f);
                string id = $"wifi_{i}";
                _hits.Add((id, rowRect, () =>
                {
                    _networkProvider.TryConnectWifiProfile(net.Ssid);
                    _netStatus = _networkProvider.GetDetailedStatus();
                    Redraw();
                }));

                if (_hoveredId == id)
                {
                    using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
                    dc.FillRoundedRectangle(new RoundedRectangle(rowRect, 10f, 10f), hb);
                }

                using (var pb = dc.CreateSolidColorBrush(net.IsConnected ? accentBlue : primary))
                using (var sb = dc.CreateSolidColorBrush(secondary))
                {
                    _rowFont.TextAlignment = TextAlignment.Leading;
                    dc.DrawText(Truncate(net.Ssid, 28), _rowFont, new Vortice.Mathematics.Rect(rowRect.X + 12f, rowRect.Y, rowRect.Width - 88f, rowRect.Height), pb);
                    _subFont.TextAlignment = TextAlignment.Trailing;
                    dc.DrawText(net.IsConnected ? "Connecté" : $"{net.SignalPercent} %", _subFont, new Vortice.Mathematics.Rect(rowRect.Right - 84f, rowRect.Y, 74f, rowRect.Height), sb);
                }
                y += 40f;
            }
        }

        DrawFooterActionLink(dc, pad, y + 4f, "net_settings", "Paramètres réseau…", primary, secondary,
            () => { Close(); ShellActions.OpenSettingsUri("ms-settings:network-wifi"); });

        DrawBottomFooter(dc, w, h, dark, primary, secondary);
    }

    private void DrawBackHeader(
        ID2D1DeviceContext dc, float w, bool dark, Color4 primary, Color4 secondary,
        bool showMuteToggle, Color4 accentBlue, Color4 macRed)
    {
        var backRect = new RectangleF(12f, 11f, 134f, 30f);
        _hits.Add(("cc_back", backRect, () => SwitchView(ControlCenterView.Main)));

        if (_hoveredId == "cc_back")
        {
            using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.06f));
            dc.FillRoundedRectangle(new RoundedRectangle(backRect, 9f, 9f), hb);
        }

        using (var pb = dc.CreateSolidColorBrush(_hoveredId == "cc_back" ? primary : secondary))
        {
            _backFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("‹  Contrôles", _backFont, new Vortice.Mathematics.Rect(backRect.X + 8f, backRect.Y, backRect.Width - 8f, backRect.Height), pb);
        }

        if (showMuteToggle)
        {
            var muteRect = new RectangleF(w - 52f, 14f, 36f, 22f);
            _hits.Add(("cc_mute_pill", muteRect, () =>
            {
                _audioProvider.ToggleMute();
                _masterAudio = _audioProvider.Sample();
                _onVolumeOrBrightnessChanged();
                EnsureAnimRunning();
                Redraw();
            }));

            Color4 pillCol = new(
                macRed.R + (accentBlue.R - macRed.R) * _muteKnobT,
                macRed.G + (accentBlue.G - macRed.G) * _muteKnobT,
                macRed.B + (accentBlue.B - macRed.B) * _muteKnobT,
                0.85f);
            using (var pb = dc.CreateSolidColorBrush(pillCol))
                dc.FillRoundedRectangle(new RoundedRectangle(muteRect, 11f, 11f), pb);

            float kx = (muteRect.X + 11f) + ((muteRect.Right - 11f) - (muteRect.X + 11f)) * _muteKnobT;
            using var kb = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.96f));
            dc.FillEllipse(new Ellipse(new Vector2(kx, muteRect.Y + muteRect.Height * 0.5f), 8f, 8f), kb);
        }
    }

    private void DrawTogglePill(
        ID2D1DeviceContext dc, RectangleF r, string id, string title, string subtitle,
        int iconKind, bool active, bool dark, Color4 primary, Color4 secondary, Color4 accentBlue, Action onClick)
    {
        _hits.Add((id, r, onClick));
        float hov = GetHover(id);
        DrawInsetCard(dc, r, 15f, dark, hoverAmount: hov);

        float cx = r.X + 24f;
        float cy = r.Y + r.Height * 0.5f;
        Color4 circleCol = active
            ? accentBlue
            : (dark ? new Color4(1f, 1f, 1f, 0.11f + 0.06f * hov) : new Color4(0f, 0f, 0f, 0.08f + 0.05f * hov));
        using (var cb = dc.CreateSolidColorBrush(circleCol))
            dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 16f + 0.7f * hov, 16f + 0.7f * hov), cb);

        using (var ib = dc.CreateSolidColorBrush(active ? new Color4(1f, 1f, 1f, 0.98f) : primary))
            DrawSmallGlyph(dc, iconKind, cx, cy, ib);

        float tx = r.X + 48f;
        float tw = r.Right - tx - 10f;
        using (var pb = dc.CreateSolidColorBrush(primary))
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _rowFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(title, 17), _rowFont, new Vortice.Mathematics.Rect(tx, r.Y + 8f, tw, 19f), pb);
            _subFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(subtitle, 19), _subFont, new Vortice.Mathematics.Rect(tx, r.Y + 28f, tw, 17f), sb);
        }
    }

    private void DrawMiniMediaCard(ID2D1DeviceContext dc, RectangleF r, bool dark, Color4 primary, Color4 secondary, Color4 accentBlue)
    {
        DrawInsetCard(dc, r, 16f, dark);
        var media = _mediaProvider?.Current ?? new MediaSnapshot(false, string.Empty, string.Empty, false, null, 0);

        float artSize = 44f;
        var artRect = new RectangleF(r.X + (r.Width - artSize) * 0.5f, r.Y + 10f, artSize, artSize);
        ID2D1Bitmap1? cover = media.HasSession && media.ThumbnailBytes is { Length: > 0 }
            ? _d2d.GetOrBakeTileBitmap($"cc_media_{media.ThumbnailVersion}", 112, (bdc, sz) =>
            {
                using ID2D1Bitmap? raw = _d2d.CreateBitmapFromBytes(bdc, media.ThumbnailBytes);
                if (raw is not null)
                    bdc.DrawBitmap(raw, new Vortice.RawRectF(0f, 0f, sz, sz), 1f, InterpolationMode.HighQualityCubic, null, null);
            })
            : null;

        if (cover is not null)
        {
            using var clip = _d2d.D2DFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(artRect, 9f, 9f));
            dc.PushLayer(new LayerParameters1
            {
                ContentBounds = new Vortice.RawRectF(artRect.X, artRect.Y, artRect.Right, artRect.Bottom),
                GeometricMask = clip,
                MaskAntialiasMode = AntialiasMode.PerPrimitive,
                MaskTransform = Matrix3x2.Identity,
                Opacity = 1f
            }, null!);
            dc.DrawBitmap(cover, new Vortice.RawRectF(artRect.X, artRect.Y, artRect.Right, artRect.Bottom), 1f, InterpolationMode.HighQualityCubic, null, null);
            dc.PopLayer();
        }
        else
        {
            using var bg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.08f));
            dc.FillRoundedRectangle(new RoundedRectangle(artRect, 9f, 9f), bg);
            using var mb = dc.CreateSolidColorBrush(secondary);
            DrawSmallGlyph(dc, 6, artRect.X + artSize * 0.5f, artRect.Y + artSize * 0.5f, mb);
        }

        string title = media.HasSession ? Truncate(media.Title, 19) : "Aucune lecture";
        using (var pb = dc.CreateSolidColorBrush(primary))
        {
            _microFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(title, _microFont, new Vortice.Mathematics.Rect(r.X + 8f, artRect.Bottom + 6f, r.Width - 16f, 17f), pb);
        }

        // Compact ⏮ ⏸/▶ ⏭ row
        float btnY = r.Bottom - 30f;
        float midX = r.X + r.Width * 0.5f;
        var prevR = new RectangleF(midX - 44f, btnY, 26f, 26f);
        var playR = new RectangleF(midX - 13f, btnY, 26f, 26f);
        var nextR = new RectangleF(midX + 18f, btnY, 26f, 26f);

        _hits.Add(("cc_prev", prevR, () => _mediaProvider?.PreviousTrack()));
        _hits.Add(("cc_play", playR, () => _mediaProvider?.TogglePlayPause()));
        _hits.Add(("cc_next", nextR, () => _mediaProvider?.NextTrack()));

        using var pb2 = dc.CreateSolidColorBrush(primary);
        float cy = btnY + 13f;
        // Prev
        dc.DrawLine(new Vector2(prevR.X + 8f, cy - 4.2f), new Vector2(prevR.X + 8f, cy + 4.2f), pb2, 1.55f);
        dc.DrawLine(new Vector2(prevR.X + 16f, cy - 4.2f), new Vector2(prevR.X + 10.5f, cy), pb2, 1.55f);
        dc.DrawLine(new Vector2(prevR.X + 10.5f, cy), new Vector2(prevR.X + 16f, cy + 4.2f), pb2, 1.55f);
        // Play/Pause
        if (media.HasSession && media.IsPlaying)
        {
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(midX - 3.8f, cy - 4.8f, 2.6f, 9.6f), 1.0f, 1.0f), pb2);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(midX + 1.2f, cy - 4.8f, 2.6f, 9.6f), 1.0f, 1.0f), pb2);
        }
        else
        {
            using var tri = _d2d.D2DFactory.CreatePathGeometry();
            using (var s = tri.Open())
            {
                s.BeginFigure(new Vector2(midX - 3.0f, cy - 5.0f), FigureBegin.Filled);
                s.AddLine(new Vector2(midX + 5.0f, cy));
                s.AddLine(new Vector2(midX - 3.0f, cy + 5.0f));
                s.EndFigure(FigureEnd.Closed);
                s.Close();
            }
            dc.FillGeometry(tri, pb2);
        }
        // Next
        dc.DrawLine(new Vector2(nextR.X + 9.5f, cy - 4.2f), new Vector2(nextR.X + 15.0f, cy), pb2, 1.55f);
        dc.DrawLine(new Vector2(nextR.X + 15.0f, cy), new Vector2(nextR.X + 9.5f, cy + 4.2f), pb2, 1.55f);
        dc.DrawLine(new Vector2(nextR.X + 17.5f, cy - 4.2f), new Vector2(nextR.X + 17.5f, cy + 4.2f), pb2, 1.55f);
    }

    private void DrawIconActionTile(ID2D1DeviceContext dc, RectangleF r, string id, int iconKind, bool dark, Color4 primary, Action onClick)
    {
        _hits.Add((id, r, onClick));
        DrawInsetCard(dc, r, 15f, dark, hoverAmount: GetHover(id));
        using var ib = dc.CreateSolidColorBrush(primary);
        DrawSmallGlyph(dc, iconKind, r.X + r.Width * 0.5f, r.Y + r.Height * 0.5f, ib);
    }

    private void DrawCircularFeatureToggle(
        ID2D1DeviceContext dc, RectangleF r, string id, string title, string sub,
        int iconKind, bool active, bool dark, Color4 primary, Color4 secondary, Color4 accentBlue, Action onClick)
    {
        _hits.Add((id, r, onClick));
        float hov = GetHover(id);
        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + 28f;

        Color4 bg = active
            ? accentBlue
            : (dark ? new Color4(1f, 1f, 1f, 0.10f + 0.08f * hov) : new Color4(0f, 0f, 0f, 0.07f + 0.06f * hov));
        using (var cb = dc.CreateSolidColorBrush(bg))
            dc.FillEllipse(new Ellipse(new Vector2(cx, cy), 23f + 1.2f * hov, 23f + 1.2f * hov), cb);

        using (var ib = dc.CreateSolidColorBrush(active ? new Color4(1f, 1f, 1f, 0.98f) : primary))
            DrawSmallGlyph(dc, iconKind, cx, cy, ib);

        using (var pb = dc.CreateSolidColorBrush(primary))
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _microFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(title, _microFont, new Vortice.Mathematics.Rect(r.X + 2f, r.Y + 56f, r.Width - 4f, 18f), pb);
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(sub, _subFont, new Vortice.Mathematics.Rect(r.X + 2f, r.Y + 74f, r.Width - 4f, 16f), sb);
        }
    }

    private void DrawSleekSlider(
        ID2D1DeviceContext dc, string id, RectangleF trackArea, int pct,
        bool dark, Color4 primary, Color4 secondary, Color4 fillCol, bool isBrightness, Action<int> onDrag)
    {
        _sliders.Add((id, trackArea, onDrag));
        float cy = trackArea.Y + trackArea.Height * 0.5f;

        // Left & right muted icons (matching Image 2 & 4!)
        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            DrawSmallGlyph(dc, isBrightness ? 8 : 6, trackArea.X - 17f, cy, sb);
            DrawSmallGlyph(dc, isBrightness ? 8 : 6, trackArea.Right + 17f, cy, sb);
        }

        DrawCompactInlineSlider(dc, id, trackArea, pct, dark, fillCol, onDrag, showThumb: true, registerHit: false);
    }

    private void DrawCompactInlineSlider(
        ID2D1DeviceContext dc, string id, RectangleF area, int pct, bool dark, Color4 fillCol,
        Action<int> onDrag, bool showThumb = false, bool registerHit = true)
    {
        if (registerHit)
            _sliders.Add((id, area, onDrag));

        float cy = area.Y + area.Height * 0.5f;
        float trackH = showThumb ? 5.2f : 4.4f;
        float frac = Math.Clamp(pct / 100f, 0f, 1f);

        using (var tb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.14f)))
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(area.X, cy - trackH * 0.5f, area.Width, trackH), trackH * 0.5f, trackH * 0.5f), tb);

        float fillW = MathF.Max(trackH, area.Width * frac);
        if (frac > 0.005f)
        {
            using var fb = dc.CreateSolidColorBrush(fillCol);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(area.X, cy - trackH * 0.5f, fillW, trackH), trackH * 0.5f, trackH * 0.5f), fb);
        }

        if (showThumb || _draggingSliderId == id)
        {
            float thumbW = 16.5f;
            float thumbH = 11.5f;
            float tx = Math.Clamp(area.X + area.Width * frac - thumbW * 0.5f, area.X, area.Right - thumbW);
            using var th = dc.CreateSolidColorBrush(fillCol);
            dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(tx, cy - thumbH * 0.5f, thumbW, thumbH), thumbH * 0.5f, thumbH * 0.5f), th);
        }
    }

    private void DrawFooterActionLink(ID2D1DeviceContext dc, float pad, float y, string id, string label, Color4 primary, Color4 secondary, Action onClick)
    {
        var linkRect = new RectangleF(pad + 2f, y, 240f, 28f);
        _hits.Add((id, linkRect, onClick));
        using var b = dc.CreateSolidColorBrush(_hoveredId == id ? primary : secondary);
        _subFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText(label, _subFont, new Vortice.Mathematics.Rect(linkRect.X + 4f, linkRect.Y, linkRect.Width, linkRect.Height), b);
    }

    private void DrawBottomFooter(ID2D1DeviceContext dc, float w, float h, bool dark, Color4 primary, Color4 secondary)
    {
        float footY = h - 44f;
        using (var div = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.08f) : new Color4(0f, 0f, 0f, 0.08f)))
            dc.DrawLine(new Vector2(16f, footY), new Vector2(w - 16f, footY), div, 0.9f);

        using (var sb = dc.CreateSolidColorBrush(secondary))
        {
            _subFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText("GlassBar · Contrôles", _subFont, new Vortice.Mathematics.Rect(18f, footY + 9f, 220f, 24f), sb);
        }

        var editRect = new RectangleF(w - 46f, footY + 7f, 30f, 30f);
        _hits.Add(("cc_glass_settings", editRect, () => { Close(); _onOpenGlassBarSettings(); }));
        if (_hoveredId == "cc_glass_settings")
        {
            using var hb = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.10f) : new Color4(0f, 0f, 0f, 0.07f));
            dc.FillRoundedRectangle(new RoundedRectangle(editRect, 8f, 8f), hb);
        }
        using var ib = dc.CreateSolidColorBrush(_hoveredId == "cc_glass_settings" ? primary : secondary);
        DrawSmallGlyph(dc, 4, editRect.X + 15f, editRect.Y + 15f, ib);
    }

    private static void DrawInsetCard(ID2D1DeviceContext dc, RectangleF r, float radius, bool dark, bool hovered = false, float hoverAmount = -1f)
    {
        float h = hoverAmount >= 0f ? Math.Clamp(hoverAmount, 0f, 1f) : (hovered ? 1f : 0f);
        Color4 fill = dark
            ? new Color4(1f, 1f, 1f, 0.055f + 0.055f * h)
            : new Color4(0f, 0f, 0f, 0.045f + 0.045f * h);
        Color4 rim = dark
            ? new Color4(1f, 1f, 1f, 0.08f + 0.10f * h)
            : new Color4(0f, 0f, 0f, 0.06f + 0.08f * h);
        var rr = new RoundedRectangle(r, radius, radius);
        using var fb = dc.CreateSolidColorBrush(fill);
        using var rb = dc.CreateSolidColorBrush(rim);
        dc.FillRoundedRectangle(rr, fb);
        dc.DrawRoundedRectangle(rr, rb, 0.8f);
    }

    private static void DrawSmallGlyph(ID2D1DeviceContext dc, int kind, float cx, float cy, ID2D1Brush b)
    {
        switch (kind)
        {
            case 0: // Wi-Fi
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 4.0f), 1.4f, 1.4f), b);
                dc.DrawLine(new Vector2(cx - 2.8f, cy + 1.2f), new Vector2(cx, cy - 0.3f), b, 1.4f);
                dc.DrawLine(new Vector2(cx, cy - 0.3f), new Vector2(cx + 2.8f, cy + 1.2f), b, 1.4f);
                dc.DrawLine(new Vector2(cx - 5.2f, cy - 1.6f), new Vector2(cx, cy - 4.0f), b, 1.45f);
                dc.DrawLine(new Vector2(cx, cy - 4.0f), new Vector2(cx + 5.2f, cy - 1.6f), b, 1.45f);
                break;

            case 1: // Bluetooth
                dc.DrawLine(new Vector2(cx, cy - 5.5f), new Vector2(cx, cy + 5.5f), b, 1.35f);
                dc.DrawLine(new Vector2(cx, cy - 5.5f), new Vector2(cx + 3.4f, cy - 2.4f), b, 1.35f);
                dc.DrawLine(new Vector2(cx + 3.4f, cy - 2.4f), new Vector2(cx - 3.0f, cy + 2.5f), b, 1.35f);
                dc.DrawLine(new Vector2(cx, cy + 5.5f), new Vector2(cx + 3.4f, cy + 2.4f), b, 1.35f);
                dc.DrawLine(new Vector2(cx + 3.4f, cy + 2.4f), new Vector2(cx - 3.0f, cy - 2.5f), b, 1.35f);
                break;

            case 2: // Crescent moon (DND / Night Light)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 4.8f, 4.8f), b, 1.4f);
                dc.DrawLine(new Vector2(cx + 1.2f, cy - 3.8f), new Vector2(cx + 1.2f, cy + 3.8f), b, 1.2f);
                break;

            case 3: // Camera / Snip
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 6.0f, cy - 4.0f, 12.0f, 8.2f), 2f, 2f), b, 1.35f);
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy + 0.3f), 2.3f, 2.3f), b, 1.35f);
                break;

            case 4: // Gear / Settings
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.7f, 2.7f), b, 1.35f);
                for (int i = 0; i < 6; i++)
                {
                    float a = i * MathF.PI / 3f;
                    dc.DrawLine(new Vector2(cx + MathF.Cos(a) * 3.8f, cy + MathF.Sin(a) * 3.8f),
                                new Vector2(cx + MathF.Cos(a) * 5.6f, cy + MathF.Sin(a) * 5.6f), b, 1.4f);
                }
                break;

            case 5: // Half-filled contrast circle (Dark Mode — exact Image 3 & 4!)
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 5.6f, 5.6f), b, 1.45f);
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx, cy - 5.2f, 5.2f, 10.4f), 2.6f, 2.6f), b);
                break;

            case 6: // Speaker
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.0f, cy - 2.0f, 2.8f, 4.0f), 0.7f, 0.7f), b);
                dc.DrawLine(new Vector2(cx - 2.2f, cy - 2.0f), new Vector2(cx + 1.2f, cy - 4.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx + 1.2f, cy - 4.6f), new Vector2(cx + 1.2f, cy + 4.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx - 2.2f, cy + 2.0f), new Vector2(cx + 1.2f, cy + 4.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx + 3.4f, cy - 2.0f), new Vector2(cx + 4.6f, cy), b, 1.25f);
                dc.DrawLine(new Vector2(cx + 4.6f, cy), new Vector2(cx + 3.4f, cy + 2.0f), b, 1.25f);
                break;

            case 7: // Monitor
                dc.DrawRoundedRectangle(new RoundedRectangle(new RectangleF(cx - 5.8f, cy - 4.4f, 11.6f, 7.6f), 1.6f, 1.6f), b, 1.35f);
                dc.DrawLine(new Vector2(cx, cy + 3.2f), new Vector2(cx, cy + 5.2f), b, 1.35f);
                dc.DrawLine(new Vector2(cx - 2.8f, cy + 5.2f), new Vector2(cx + 2.8f, cy + 5.2f), b, 1.35f);
                break;

            case 8: // Sun
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), 2.6f, 2.6f), b, 1.35f);
                for (int i = 0; i < 8; i++)
                {
                    float a = i * MathF.PI / 4f;
                    dc.DrawLine(new Vector2(cx + MathF.Cos(a) * 4.2f, cy + MathF.Sin(a) * 4.2f),
                                new Vector2(cx + MathF.Cos(a) * 5.6f, cy + MathF.Sin(a) * 5.6f), b, 1.2f);
                }
                break;
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_APP_VSYNC_TICK:
                _framePacer.AcknowledgeTick();
                StepAnimations();
                return 0;

            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                    Close();
                return 0;

            case HostWin32.WM_KEYDOWN:
                if ((int)wParam == HostWin32.VK_ESCAPE)
                {
                    if (_view != ControlCenterView.Main) SwitchView(ControlCenterView.Main);
                    else Close();
                }
                return 0;

            case HostWin32.WM_MOUSEMOVE:
                if (!_trackingLeave)
                {
                    var tme = new HostWin32.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<HostWin32.TRACKMOUSEEVENT>(),
                        dwFlags = HostWin32.TME_LEAVE,
                        hwndTrack = Hwnd
                    };
                    HostWin32.TrackMouseEvent(ref tme);
                    _trackingLeave = true;
                }
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (_draggingSliderId is not null)
                    UpdateDraggedSlider(mx);
                else
                    UpdateHover(mx, my);
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_draggingSliderId is null && _hoveredId is not null)
                {
                    _hoveredId = null;
                    EnsureAnimRunning();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
                int dx = (short)(lParam & 0xFFFF);
                int dy = (short)((lParam >> 16) & 0xFFFF);
                float lx = dx / _dpiScale - PadDip;
                float ly = dy / _dpiScale - PadDip;
                foreach (var (id, rect, _) in _sliders)
                {
                    var hit = new RectangleF(rect.X - 6f, rect.Y - 4f, rect.Width + 12f, rect.Height + 8f);
                    if (hit.Contains(lx, ly))
                    {
                        _draggingSliderId = id;
                        HostWin32.SetCapture(Hwnd);
                        UpdateDraggedSlider(dx);
                        return 0;
                    }
                }
                return 0;

            case 0x0215: // WM_CAPTURECHANGED
                _draggingSliderId = null;
                return 0;

            case HostWin32.WM_LBUTTONUP:
                int ux = (short)(lParam & 0xFFFF);
                int uy = (short)((lParam >> 16) & 0xFFFF);
                if (_draggingSliderId is not null)
                {
                    UpdateDraggedSlider(ux);
                    _draggingSliderId = null;
                    HostWin32.ReleaseCapture();
                    Redraw();
                    return 0;
                }
                HandleClick(ux, uy);
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateDraggedSlider(int clientX)
    {
        float lx = clientX / _dpiScale - PadDip;
        foreach (var (id, rect, onDrag) in _sliders)
        {
            if (id == _draggingSliderId)
            {
                float frac = Math.Clamp((lx - rect.X) / MathF.Max(1f, rect.Width), 0f, 1f);
                onDrag((int)MathF.Round(frac * 100f));
                return;
            }
        }
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;
        string? next = null;
        foreach (var (id, rect, _) in _hits)
        {
            if (rect.Contains(lx, ly)) { next = id; break; }
        }
        if (next != _hoveredId)
        {
            _hoveredId = next;
            EnsureAnimRunning();
            Redraw();
        }
    }

    private void HandleClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredId is null) return;
        foreach (var (id, _, action) in _hits)
        {
            if (id == _hoveredId)
            {
                action();
                return;
            }
        }
    }

    public void Close()
    {
        if (_disposed) return;
        Dispose();
        _onClosed();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_draggingSliderId is not null)
            HostWin32.ReleaseCapture();

        _animActive = false;
        _framePacer.Dispose();
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _backFont.Dispose();
        _sectionFont.Dispose();
        _titleFont.Dispose();
        _rowFont.Dispose();
        _subFont.Dispose();
        _microFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
