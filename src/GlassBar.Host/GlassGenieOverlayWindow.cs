using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using GlassBar.Core.Config;
using GlassBar.Core.Models;
using GlassBar.Rendering;
using GlassBar.Shell;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Windows.Graphics.DirectX;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinSize = Windows.Foundation.Size;

namespace GlassBar.Host;

/// <summary>
/// Per-monitor 144Hz GPU-accelerated click-through DirectComposition overlay that renders
/// authentic macOS Genie S-curve minimize &amp; restore animations with zero flicker and
/// 0% CPU / 0 MB VRAM when idle.
/// </summary>
internal sealed class GlassGenieOverlayWindow : IDisposable
{
    private const int SliceCount = 80;
    private const float MinimizeDurationSec = 0.33f;
    private const float RestoreDurationSec = 0.30f;
    private const float RestoreHandoffHoldSec = 0.024f;

    public sealed class ActiveGenieAnim
    {
        public required nint TargetHwnd { get; init; }
        public required CapturedWindowFrame Frame { get; init; }
        public required bool OwnsFrame { get; init; }
        public required bool IsRestore { get; init; }
        public required bool FocusOnRestore { get; init; }
        public required float WinLeft { get; init; }
        public required float WinTop { get; init; }
        public required float WinRight { get; init; }
        public required float WinBottom { get; init; }
        public required float TargetCenterX { get; init; }
        public required float TargetY { get; init; }
        public required float TargetWidth { get; init; }
        public required long StartTicks { get; init; }
        public required float DurationSec { get; init; }
        public bool RealActionCommitted { get; set; }
        public long HandoffCompleteTicks { get; set; }
        public Action? OnCommitRealAction { get; init; }
    }

    private readonly MonitorDescriptor _monitor;
    private readonly nint _dockHwnd;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly SpriteVisual _surfaceVisual;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceBrush? _surfaceBrush;

    private readonly List<ActiveGenieAnim> _anims = [];
    private bool _isVisible;
    private bool _disposed;

    public nint Hwnd { get; }
    public MonitorDescriptor Monitor => _monitor;
    public bool HasActiveAnimations => _anims.Count > 0;

    public GlassGenieOverlayWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        nint dockHwnd,
        Compositor compositor,
        Direct2DContext d2d)
    {
        _monitor = monitor;
        _dockHwnd = dockHwnd;
        _compositor = compositor;
        _d2d = d2d;

        int winX = monitor.Bounds.Left;
        int winY = monitor.Bounds.Top;
        int winW = Math.Max(1, monitor.Bounds.Width);
        int winH = Math.Max(1, monitor.Bounds.Height);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOACTIVATE |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP |
            NativeWin32.WS_EX_LAYERED |
            NativeWin32.WS_EX_TRANSPARENT;

        uint style = NativeWin32.WS_POPUP; // Starts hidden (SW_HIDE)

        Hwnd = HostWin32.CreateWindowExW(
            exStyle,
            windowClassName,
            $"GlassBarGenieOverlay - {monitor.FriendlyName}",
            style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException($"Failed to create Genie overlay window for {monitor.DeviceName}.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _surfaceVisual = _compositor.CreateSpriteVisual();
        _surfaceVisual.Size = new Vector2(winW, winH);
        _rootVisual.Children.InsertAtTop(_surfaceVisual);
    }

    public bool IsAnimatingHwnd(nint hwnd)
    {
        for (int i = 0; i < _anims.Count; i++)
        {
            if (_anims[i].TargetHwnd == hwnd)
                return true;
        }
        return false;
    }

    public void CancelHwnd(nint hwnd)
    {
        bool removed = false;
        for (int i = _anims.Count - 1; i >= 0; i--)
        {
            if (_anims[i].TargetHwnd == hwnd)
            {
                if (_anims[i].OwnsFrame)
                    _anims[i].Frame.Dispose();
                _anims.RemoveAt(i);
                removed = true;
            }
        }
        if (removed && _anims.Count == 0)
            HideAndReleaseSurface();
    }

    public void EnqueueAnimation(ActiveGenieAnim anim, bool renderInitialFrameImmediately)
    {
        if (_disposed) return;

        // Replace any existing animation for the same window
        CancelHwnd(anim.TargetHwnd);
        _anims.Add(anim);

        EnsureSurfaceAllocated();

        if (renderInitialFrameImmediately)
        {
            long now = Stopwatch.GetTimestamp();
            RenderFrame(now);
            EnsureVisibleBehindDock();
        }
    }

    public bool Tick(long nowTicks)
    {
        if (_disposed || _anims.Count == 0)
            return false;

        EnsureSurfaceAllocated();
        EnsureVisibleBehindDock();

        // Advance handoffs & prune finished animations
        for (int i = _anims.Count - 1; i >= 0; i--)
        {
            var anim = _anims[i];
            double elapsedSec = (nowTicks - anim.StartTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec < 0)
                continue;

            if (!anim.IsRestore)
            {
                if (!anim.RealActionCommitted)
                {
                    anim.RealActionCommitted = true;
                    anim.OnCommitRealAction?.Invoke();
                }

                if (elapsedSec >= anim.DurationSec)
                {
                    if (anim.OwnsFrame)
                        anim.Frame.Dispose();
                    _anims.RemoveAt(i);
                }
            }
            else
            {
                if (elapsedSec >= anim.DurationSec)
                {
                    if (!anim.RealActionCommitted)
                    {
                        anim.RealActionCommitted = true;
                        anim.OnCommitRealAction?.Invoke();
                        anim.HandoffCompleteTicks = nowTicks + (long)(RestoreHandoffHoldSec * Stopwatch.Frequency);
                    }
                    else if (nowTicks >= anim.HandoffCompleteTicks)
                    {
                        if (anim.OwnsFrame)
                            anim.Frame.Dispose();
                        _anims.RemoveAt(i);
                    }
                }
            }
        }

        if (_anims.Count == 0)
        {
            HideAndReleaseSurface();
            return false;
        }

        RenderFrame(nowTicks);
        return true;
    }

    private void EnsureSurfaceAllocated()
    {
        if (_surface is not null) return;
        int w = Math.Max(1, _monitor.Bounds.Width);
        int h = Math.Max(1, _monitor.Bounds.Height);
        _surface = _d2d.GraphicsDevice.CreateDrawingSurface(
            new WinSize(w, h),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);
        _surfaceBrush = _compositor.CreateSurfaceBrush(_surface);
        _surfaceBrush.Stretch = CompositionStretch.None;
        _surfaceBrush.HorizontalAlignmentRatio = 0f;
        _surfaceBrush.VerticalAlignmentRatio = 0f;
        _surfaceVisual.Brush = _surfaceBrush;
    }

    private void EnsureVisibleBehindDock()
    {
        if (_isVisible) return;
        _isVisible = true;

        // Place right below this monitor's GlassBar dock in the TOPMOST band so the dock stays crisp above the entering Genie tail
        nint insertAfter = _dockHwnd != 0 && NativeWin32.IsWindow(_dockHwnd)
            ? _dockHwnd
            : HostWin32.HWND_TOPMOST;

        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOSIZE = 0x0001;
        HostWin32.SetWindowPos(
            Hwnd,
            insertAfter,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
    }

    private void HideAndReleaseSurface()
    {
        if (_surface is not null)
        {
            // Clear to full transparency before hiding so zero stale pixels can ever flash
            try
            {
                nint dcPtr = CompositionInterop.BeginDraw(_surface, out _);
                try
                {
                    using var dc = new ID2D1DeviceContext(dcPtr);
                    dc.Clear(new Color4(0f, 0f, 0f, 0f));
                }
                finally
                {
                    CompositionInterop.EndDraw(_surface);
                }
            }
            catch { }
        }

        if (_isVisible)
        {
            _isVisible = false;
            NativeWin32.ShowWindow(Hwnd, NativeWin32.SW_HIDE);
        }

        // Release GPU VRAM immediately when idle
        _surfaceVisual.Brush = null;
        _surfaceBrush?.Dispose();
        _surfaceBrush = null;
        _surface?.Dispose();
        _surface = null;
    }

    private void RenderFrame(long nowTicks)
    {
        if (_surface is null || _disposed) return;

        nint dcPtr = CompositionInterop.BeginDraw(_surface, out var offset);
        try
        {
            using var dc = new ID2D1DeviceContext(dcPtr);
            dc.AntialiasMode = AntialiasMode.PerPrimitive;
            dc.Transform = Matrix3x2.CreateTranslation(offset.X, offset.Y);
            dc.Clear(new Color4(0f, 0f, 0f, 0f));

            for (int i = 0; i < _anims.Count; i++)
            {
                var anim = _anims[i];
                double elapsedSec = (nowTicks - anim.StartTicks) / (double)Stopwatch.Frequency;
                float t = elapsedSec <= 0 ? 0f : Math.Clamp((float)(elapsedSec / anim.DurationSec), 0f, 1f);
                float progress = anim.IsRestore ? (1f - t) : t;
                DrawGenieWindow(dc, anim, progress);
            }
        }
        finally
        {
            CompositionInterop.EndDraw(_surface);
        }
    }

    private static void DrawGenieWindow(ID2D1DeviceContext dc, ActiveGenieAnim anim, float p)
    {
        ID2D1Bitmap1 bmp = anim.Frame.Bitmap;
        float bmpW = anim.Frame.WidthPx;
        float bmpH = anim.Frame.HeightPx;
        if (bmpW < 2f || bmpH < 2f) return;

        float winL = anim.WinLeft;
        float winT = anim.WinTop;
        float winR = anim.WinRight;
        float winB = anim.WinBottom;

        float targetY = anim.TargetY;
        float targetHalfW = MathF.Max(14f, anim.TargetWidth * 0.5f);
        float targetL = anim.TargetCenterX - targetHalfW;
        float targetR = anim.TargetCenterX + targetHalfW;

        // If a window is at rest (p == 0), draw crisp 1:1 with zero slicing
        if (p <= 0.0005f)
        {
            dc.DrawBitmap(
                bmp,
                new Vortice.RawRectF(winL, winT, winR, winB),
                1f,
                InterpolationMode.Linear,
                new Vortice.RawRectF(0f, 0f, bmpW, bmpH),
                null);
            return;
        }

        if (p >= 0.9995f || targetY <= winT + 8f)
            return;

        // Authentic 2-phase macOS Genie funnel math:
        // 1) pPinch bends the lower edge smoothly into an organic cosine S-curve aimed straight at the dock icon
        // 2) pSlide glides the window down through the curved funnel, clipping cleanly at the dock top edge (targetY)
        // 3) pTopNarrow pulls the top edge smoothly into the dock icon width as the tail finishes entering
        float pPinch = SmoothStep(0.00f, 0.36f, p);
        float pSlide = EaseInOutQuad(Math.Clamp((p - 0.07f) / 0.93f, 0f, 1f));
        float pTopNarrow = SmoothStep(0.40f, 0.96f, p);
        float reach = EaseOutCubic(Math.Clamp(p / 0.34f, 0f, 1f));

        float virtualTopY = Lerp(winT, targetY, pSlide);
        float baseBottomY = Lerp(winB, MathF.Max(winB, targetY), reach);
        float virtualBottomY = baseBottomY + (virtualTopY - winT) * 0.72f;

        if (virtualTopY >= targetY - 0.5f || virtualBottomY <= virtualTopY + 1f)
            return;

        float funnelSpanLocal = MathF.Max(1f, targetY - virtualTopY);
        float funnelSpanGlobal = MathF.Max(1f, targetY - winT);
        float globalBlend = 0.22f + 0.78f * pTopNarrow;

        // Subtle end fade only in the final 7% as the last sliver disappears into the dock
        float opacity = p > 0.93f ? Math.Clamp(1f - (p - 0.93f) / 0.07f, 0f, 1f) : 1f;
        if (opacity <= 0.01f)
            return;

        float invSlices = 1f / SliceCount;

        for (int i = 0; i < SliceCount; i++)
        {
            float v0 = i * invSlices;
            float v1 = (i + 1) * invSlices;

            float y0 = Lerp(virtualTopY, virtualBottomY, v0);
            if (y0 >= targetY)
                break;

            float y1 = Lerp(virtualTopY, virtualBottomY, v1);
            float y1Clamped = MathF.Min(y1, targetY);
            if (y1Clamped <= y0 + 0.05f)
                continue;

            float frac = (y1Clamped - y0) / MathF.Max(0.001f, y1 - y0);
            float actualV1 = Lerp(v0, v1, frac);

            float yMid = (y0 + y1Clamped) * 0.5f;
            float sLocal = Math.Clamp((yMid - virtualTopY) / funnelSpanLocal, 0f, 1f);
            float sGlobal = Math.Clamp((yMid - winT) / funnelSpanGlobal, 0f, 1f);
            float s = Lerp(sLocal, sGlobal, globalBlend);

            // Cosine S-curve: exact zero horizontal slope at both ends for authentic macOS Genie inflection
            float sCurve = 0.5f - 0.5f * MathF.Cos(MathF.PI * s);
            float bend = sCurve * pPinch;

            float sliceL = Lerp(winL, targetL, bend);
            float sliceR = Lerp(winR, targetR, bend);
            if (sliceR <= sliceL + 0.5f)
                continue;

            // 0.85px vertical overlap prevents any sub-pixel hairline seams between adjacent slices
            float dstBottom = MathF.Min(targetY, y1Clamped + 0.85f);

            dc.DrawBitmap(
                bmp,
                new Vortice.RawRectF(sliceL, y0, sliceR, dstBottom),
                opacity,
                InterpolationMode.Linear,
                new Vortice.RawRectF(0f, v0 * bmpH, bmpW, actualV1 * bmpH),
                null);
        }
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(0.0001f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float EaseOutCubic(float t)
    {
        float u = 1f - t;
        return 1f - u * u * u;
    }

    private static float EaseInOutQuad(float t) =>
        t < 0.5f ? 2f * t * t : 1f - MathF.Pow(-2f * t + 2f, 2f) * 0.5f;

    public static float DefaultMinimizeDurationSec => MinimizeDurationSec;
    public static float DefaultRestoreDurationSec => RestoreDurationSec;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var anim in _anims)
        {
            if (anim.OwnsFrame)
                anim.Frame.Dispose();
        }
        _anims.Clear();

        HideAndReleaseSurface();
        _surfaceVisual.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}

/// <summary>
/// Coordinates 144Hz macOS Genie minimize/restore animations across all monitors,
/// manages the GPU window snapshot cache (so restored windows un-genie with their crisp image),
/// suppresses Windows' default linear minimize flash safely (always resetting DWMWA_TRANSITIONS_FORCEDISABLED),
/// and handles both dock clicks, window picker restores, native '-' minimize buttons, and Reveal Desktop cascades.
/// </summary>
internal sealed class GenieEffectCoordinator : IDisposable
{
    private const uint DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const uint WPF_RESTORETOMAXIMIZED = 0x0002;
    private const int SW_SHOWMAXIMIZED = 3;
    private const int MaxCachedSnapshots = 18;

    private sealed class CachedSnapshot
    {
        public required CapturedWindowFrame Frame { get; init; }
        public required nint MonitorHandle { get; init; }
        public required bool WasMaximized { get; init; }
        public long LastUsedTicks { get; set; }
    }

    private readonly string _windowClassName;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly Func<GlassBarSettings> _getSettings;
    private readonly Action _onAnimationStarted;

    private readonly Dictionary<nint, GlassBarWindow> _barsByMonitor = [];
    private readonly Dictionary<nint, GlassGenieOverlayWindow> _overlaysByMonitor = [];
    private readonly Dictionary<nint, CachedSnapshot> _snapshotCache = [];
    private readonly Dictionary<nint, long> _selfTriggeredUntilTicks = [];
    private bool _disposed;

    public bool IsAnimating
    {
        get
        {
            foreach (var ov in _overlaysByMonitor.Values)
            {
                if (ov.HasActiveAnimations)
                    return true;
            }
            return false;
        }
    }

    public GenieEffectCoordinator(
        string windowClassName,
        Compositor compositor,
        Direct2DContext d2d,
        Func<GlassBarSettings> getSettings,
        Action onAnimationStarted)
    {
        _windowClassName = windowClassName;
        _compositor = compositor;
        _d2d = d2d;
        _getSettings = getSettings;
        _onAnimationStarted = onAnimationStarted;
    }

    public void RebuildMonitors(IEnumerable<GlassBarWindow> bars)
    {
        DisposeOverlays();
        _barsByMonitor.Clear();
        foreach (var bar in bars)
            _barsByMonitor[bar.Monitor.Handle] = bar;
    }

    public bool IsWindowOwnedOverlay(nint hwnd)
    {
        foreach (var ov in _overlaysByMonitor.Values)
        {
            if (ov.Hwnd == hwnd)
                return true;
        }
        return false;
    }

    public void TickAll()
    {
        if (_disposed) return;
        long now = Stopwatch.GetTimestamp();
        foreach (var ov in _overlaysByMonitor.Values)
        {
            if (ov.HasActiveAnimations)
                ov.Tick(now);
        }
    }

    public void ActivateOrToggleMinimize(nint hwnd)
    {
        if (!NativeWin32.IsWindow(hwnd))
            return;

        nint foreground = NativeWin32.GetForegroundWindow();
        if (hwnd == foreground && !NativeWin32.IsIconic(hwnd))
        {
            MinimizeWithGenie(hwnd);
        }
        else if (NativeWin32.IsIconic(hwnd))
        {
            RestoreWithGenie(hwnd, focus: true);
        }
        else
        {
            NativeWin32.SetForegroundWindow(hwnd);
        }
    }

    public void FocusWindow(nint hwnd)
    {
        if (!NativeWin32.IsWindow(hwnd))
            return;

        if (NativeWin32.IsIconic(hwnd))
            RestoreWithGenie(hwnd, focus: true);
        else
            NativeWin32.SetForegroundWindow(hwnd);
    }

    public void MinimizeWithGenie(nint hwnd, int delayMs = 0)
    {
        if (_disposed || !NativeWin32.IsWindow(hwnd) || NativeWin32.IsIconic(hwnd))
            return;

        // Protect Chromium/Electron DirectComposition windows (Discord, Slack, Chrome, VS Code…)
        // from PrintWindow(PW_RENDERFULLCONTENT) & DWMWA_TRANSITIONS_FORCEDISABLED GPU surface stalls.
        if (Direct2DContext.IsChromiumGpuWindow(hwnd))
        {
            NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_MINIMIZE);
            return;
        }

        if (!_getSettings().EnableAnimations)
        {
            NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_MINIMIZE);
            return;
        }

        nint hMon = NativeWin32.MonitorFromWindow(hwnd, NativeWin32.MONITOR_DEFAULTTONEAREST);
        if (!_barsByMonitor.TryGetValue(hMon, out var bar) || FullscreenDetector.IsMonitorCoveredByTrueFullscreen(bar.Monitor))
        {
            NativeWin32.ShowWindow(hwnd, NativeWin32.SW_MINIMIZE);
            return;
        }

        CapturedWindowFrame? captured = _d2d.CaptureWindowFrame(hwnd);
        if (captured is null)
        {
            NativeWin32.ShowWindow(hwnd, NativeWin32.SW_MINIMIZE);
            return;
        }

        bool wasMaximized = IsZoomed(hwnd);
        var overlay = GetOrCreateOverlay(bar);
        overlay.CancelHwnd(hwnd);
        StoreSnapshot(hwnd, captured, hMon, wasMaximized);

        var (anchorScreenX, anchorScreenY, iconWidthPx) = bar.GetAppIconScreenAnchor(hwnd);

        float winL = captured.ScreenLeft - bar.Monitor.Bounds.Left;
        float winT = captured.ScreenTop - bar.Monitor.Bounds.Top;
        float winR = winL + captured.WidthPx;
        float winB = winT + captured.HeightPx;
        float targetX = anchorScreenX - bar.Monitor.Bounds.Left;
        float targetY = anchorScreenY - bar.Monitor.Bounds.Top;

        long now = Stopwatch.GetTimestamp();
        long startTicks = now + (delayMs > 0 ? (long)(delayMs * 0.001 * Stopwatch.Frequency) : 0);

        var anim = new GlassGenieOverlayWindow.ActiveGenieAnim
        {
            TargetHwnd = hwnd,
            Frame = captured,
            OwnsFrame = false, // Owned by _snapshotCache so Restore can reuse it!
            IsRestore = false,
            FocusOnRestore = false,
            WinLeft = winL,
            WinTop = winT,
            WinRight = winR,
            WinBottom = winB,
            TargetCenterX = targetX,
            TargetY = targetY,
            TargetWidth = iconWidthPx,
            StartTicks = startTicks,
            DurationSec = GlassGenieOverlayWindow.DefaultMinimizeDurationSec,
            OnCommitRealAction = () => PerformInstantWindowAction(hwnd, minimize: true, focus: false)
        };

        // Zero-flicker handoff: draw Frame 0 covering exact window bounds BEFORE hiding real window!
        overlay.EnqueueAnimation(anim, renderInitialFrameImmediately: delayMs == 0);
        if (delayMs == 0)
        {
            anim.RealActionCommitted = true;
            anim.OnCommitRealAction?.Invoke();
        }
        _onAnimationStarted();
    }

    public void RestoreWithGenie(nint hwnd, bool focus = true, int delayMs = 0)
    {
        if (_disposed || !NativeWin32.IsWindow(hwnd))
            return;

        if (!NativeWin32.IsIconic(hwnd))
        {
            if (focus) NativeWin32.SetForegroundWindow(hwnd);
            return;
        }

        if (!_getSettings().EnableAnimations || Direct2DContext.IsChromiumGpuWindow(hwnd) || !_snapshotCache.TryGetValue(hwnd, out var cached))
        {
            NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_RESTORE);
            if (focus) NativeWin32.SetForegroundWindow(hwnd);
            return;
        }

        cached.LastUsedTicks = Stopwatch.GetTimestamp();

        if (!_barsByMonitor.TryGetValue(cached.MonitorHandle, out var bar) || FullscreenDetector.IsMonitorCoveredByTrueFullscreen(bar.Monitor))
        {
            NativeWin32.ShowWindow(hwnd, NativeWin32.SW_RESTORE);
            if (focus) NativeWin32.SetForegroundWindow(hwnd);
            return;
        }

        // Compute destination bounds: cached.Frame already holds the exact live DWMWA_EXTENDED_FRAME_BOUNDS
        // from right before minimize (including GlassBar's reserved work area when maximized!).
        int destLeft = cached.Frame.ScreenLeft;
        int destTop = cached.Frame.ScreenTop;
        int destW = cached.Frame.WidthPx;
        int destH = cached.Frame.HeightPx;

        WINDOWPLACEMENT wp = default;
        wp.length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>();
        if (!cached.WasMaximized && GetWindowPlacement(hwnd, ref wp))
        {
            bool willMaximize = (wp.flags & WPF_RESTORETOMAXIMIZED) != 0 || wp.showCmd == SW_SHOWMAXIMIZED;
            if (willMaximize)
            {
                destLeft = bar.Monitor.Bounds.Left;
                destTop = bar.Monitor.Bounds.Top;
                destW = Math.Max(64, bar.Monitor.Bounds.Width);
                destH = Math.Max(64, bar.Monitor.Bounds.Height - bar.ReservedBottomHeightPx);
            }
        }

        var (anchorScreenX, anchorScreenY, iconWidthPx) = bar.GetAppIconScreenAnchor(hwnd);
        var overlay = GetOrCreateOverlay(bar);

        float winL = destLeft - bar.Monitor.Bounds.Left;
        float winT = destTop - bar.Monitor.Bounds.Top;
        float winR = winL + destW;
        float winB = winT + destH;
        float targetX = anchorScreenX - bar.Monitor.Bounds.Left;
        float targetY = anchorScreenY - bar.Monitor.Bounds.Top;

        long now = Stopwatch.GetTimestamp();
        long startTicks = now + (delayMs > 0 ? (long)(delayMs * 0.001 * Stopwatch.Frequency) : 0);

        var anim = new GlassGenieOverlayWindow.ActiveGenieAnim
        {
            TargetHwnd = hwnd,
            Frame = cached.Frame,
            OwnsFrame = false,
            IsRestore = true,
            FocusOnRestore = focus,
            WinLeft = winL,
            WinTop = winT,
            WinRight = winR,
            WinBottom = winB,
            TargetCenterX = targetX,
            TargetY = targetY,
            TargetWidth = iconWidthPx,
            StartTicks = startTicks,
            DurationSec = GlassGenieOverlayWindow.DefaultRestoreDurationSec,
            OnCommitRealAction = () => PerformInstantWindowAction(hwnd, minimize: false, focus: focus)
        };

        overlay.EnqueueAnimation(anim, renderInitialFrameImmediately: false);
        _onAnimationStarted();
    }

    /// <summary>
    /// Called when Windows fires EVENT_SYSTEM_MINIMIZESTART (e.g. clicking the native '-' title-bar button).
    /// Captures the window right before it finishes minimizing and plays the smooth Genie funnel into its dock icon!
    /// </summary>
    public void OnExternalMinimizeStart(nint hwnd)
    {
        if (_disposed || hwnd == 0 || !_getSettings().EnableAnimations || Direct2DContext.IsChromiumGpuWindow(hwnd))
            return;

        if (IsSelfTriggered(hwnd))
            return;

        // Ignore our own process windows or already-animating windows
        NativeWin32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId)
            return;

        foreach (var ov in _overlaysByMonitor.Values)
        {
            if (ov.IsAnimatingHwnd(hwnd))
                return;
        }

        nint hMon = NativeWin32.MonitorFromWindow(hwnd, NativeWin32.MONITOR_DEFAULTTONEAREST);
        if (!_barsByMonitor.TryGetValue(hMon, out var bar) || FullscreenDetector.IsMonitorCoveredByTrueFullscreen(bar.Monitor))
            return;

        // Try live capture (at EVENT_SYSTEM_MINIMIZESTART, window rect & pixels are usually still intact!)
        CapturedWindowFrame? captured = _d2d.CaptureWindowFrame(hwnd, allowIconic: true);
        if (captured is null)
            return;

        // Briefly disable Windows' built-in linear minimize transition so it doesn't double-draw behind Genie
        int disable = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disable, sizeof(int));
        try
        {
            bool wasMaximized = IsZoomed(hwnd);
            var overlay = GetOrCreateOverlay(bar);
            overlay.CancelHwnd(hwnd);
            StoreSnapshot(hwnd, captured, hMon, wasMaximized);

            var (anchorScreenX, anchorScreenY, iconWidthPx) = bar.GetAppIconScreenAnchor(hwnd);

            float winL = captured.ScreenLeft - bar.Monitor.Bounds.Left;
            float winT = captured.ScreenTop - bar.Monitor.Bounds.Top;
            float winR = winL + captured.WidthPx;
            float winB = winT + captured.HeightPx;
            float targetX = anchorScreenX - bar.Monitor.Bounds.Left;
            float targetY = anchorScreenY - bar.Monitor.Bounds.Top;

            var anim = new GlassGenieOverlayWindow.ActiveGenieAnim
            {
                TargetHwnd = hwnd,
                Frame = captured,
                OwnsFrame = false,
                IsRestore = false,
                FocusOnRestore = false,
                WinLeft = winL,
                WinTop = winT,
                WinRight = winR,
                WinBottom = winB,
                TargetCenterX = targetX,
                TargetY = targetY,
                TargetWidth = iconWidthPx,
                StartTicks = Stopwatch.GetTimestamp(),
                DurationSec = GlassGenieOverlayWindow.DefaultMinimizeDurationSec,
                RealActionCommitted = true // Windows is already minimizing it
            };

            overlay.EnqueueAnimation(anim, renderInitialFrameImmediately: true);
            _onAnimationStarted();
        }
        finally
        {
            int enable = 0;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref enable, sizeof(int));
        }
    }

    public void OnExternalMinimizeEnd(nint hwnd)
    {
        if (IsSelfTriggered(hwnd))
            return;

        foreach (var ov in _overlaysByMonitor.Values)
            ov.CancelHwnd(hwnd);
    }

    private bool IsSelfTriggered(nint hwnd)
    {
        if (_selfTriggeredUntilTicks.TryGetValue(hwnd, out long until))
        {
            if (Stopwatch.GetTimestamp() <= until)
                return true;
            _selfTriggeredUntilTicks.Remove(hwnd);
        }
        return false;
    }

    public void OnWindowDestroyed(nint hwnd)
    {
        foreach (var ov in _overlaysByMonitor.Values)
            ov.CancelHwnd(hwnd);

        if (_snapshotCache.Remove(hwnd, out var old))
            old.Frame.Dispose();
    }

    /// <summary>
    /// Plays a smooth staggered Genie cascade for macOS-style per-monitor Reveal Desktop!
    /// </summary>
    public void ToggleRevealDesktop(nint monitorHandle, WindowTracker tracker)
    {
        if (!_getSettings().EnableAnimations)
        {
            tracker.ToggleRevealDesktop(monitorHandle);
            return;
        }

        var plan = tracker.PrepareRevealDesktopAction(monitorHandle);
        if (plan.Action == WindowTracker.RevealDesktopActionKind.None)
            return;

        if (plan.Action == WindowTracker.RevealDesktopActionKind.Minimize)
        {
            int idx = 0;
            foreach (nint h in plan.Hwnds)
            {
                if (idx < 6)
                    MinimizeWithGenie(h, delayMs: idx * 24);
                else
                    NativeWin32.ShowWindowAsync(h, NativeWin32.SW_MINIMIZE);
                idx++;
            }
        }
        else if (plan.Action == WindowTracker.RevealDesktopActionKind.Restore)
        {
            // Restore bottom-to-top so original Z-order is preserved cleanly
            int step = 0;
            for (int i = plan.Hwnds.Count - 1; i >= 0; i--)
            {
                nint h = plan.Hwnds[i];
                bool isFinalActive = h == plan.ActiveHwnd;
                if (step < 6)
                    RestoreWithGenie(h, focus: isFinalActive, delayMs: step * 24);
                else
                {
                    NativeWin32.ShowWindowAsync(h, NativeWin32.SW_RESTORE);
                    if (isFinalActive) NativeWin32.SetForegroundWindow(h);
                }
                step++;
            }
        }
    }

    private void PerformInstantWindowAction(nint hwnd, bool minimize, bool focus)
    {
        if (!NativeWin32.IsWindow(hwnd))
            return;

        if (Direct2DContext.IsChromiumGpuWindow(hwnd))
        {
            if (minimize)
            {
                NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_MINIMIZE);
            }
            else
            {
                NativeWin32.ShowWindowAsync(hwnd, NativeWin32.SW_RESTORE);
                if (focus)
                    NativeWin32.SetForegroundWindow(hwnd);
            }
            return;
        }

        _selfTriggeredUntilTicks[hwnd] = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
        int disable = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disable, sizeof(int));
        try
        {
            if (minimize)
            {
                NativeWin32.ShowWindow(hwnd, NativeWin32.SW_MINIMIZE);
            }
            else
            {
                NativeWin32.ShowWindow(hwnd, NativeWin32.SW_RESTORE);
                if (focus)
                    NativeWin32.SetForegroundWindow(hwnd);
            }
        }
        finally
        {
            int enable = 0;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref enable, sizeof(int));
        }
    }

    private GlassGenieOverlayWindow GetOrCreateOverlay(GlassBarWindow bar)
    {
        if (_overlaysByMonitor.TryGetValue(bar.Monitor.Handle, out var existing))
            return existing;

        var created = new GlassGenieOverlayWindow(
            _windowClassName, bar.Monitor, bar.Hwnd, _compositor, _d2d);
        _overlaysByMonitor[bar.Monitor.Handle] = created;
        return created;
    }

    private void StoreSnapshot(nint hwnd, CapturedWindowFrame frame, nint hMon, bool wasMaximized)
    {
        if (_snapshotCache.TryGetValue(hwnd, out var prev))
        {
            // Don't dispose if an active animation is still borrowing it — wait, CancelHwnd runs before new anim
            prev.Frame.Dispose();
        }

        _snapshotCache[hwnd] = new CachedSnapshot
        {
            Frame = frame,
            MonitorHandle = hMon,
            WasMaximized = wasMaximized,
            LastUsedTicks = Stopwatch.GetTimestamp()
        };

        // Evict oldest unused snapshots above LRU cap
        while (_snapshotCache.Count > MaxCachedSnapshots)
        {
            nint oldestKey = 0;
            long oldestTicks = long.MaxValue;
            foreach (var kv in _snapshotCache)
            {
                if (kv.Key == hwnd) continue;
                bool inUse = false;
                foreach (var ov in _overlaysByMonitor.Values)
                {
                    if (ov.IsAnimatingHwnd(kv.Key)) { inUse = true; break; }
                }
                if (!inUse && kv.Value.LastUsedTicks < oldestTicks)
                {
                    oldestTicks = kv.Value.LastUsedTicks;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey == 0) break;
            if (_snapshotCache.Remove(oldestKey, out var evicted))
                evicted.Frame.Dispose();
        }
    }

    private void DisposeOverlays()
    {
        foreach (var ov in _overlaysByMonitor.Values)
            ov.Dispose();
        _overlaysByMonitor.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DisposeOverlays();
        foreach (var snap in _snapshotCache.Values)
            snap.Frame.Dispose();
        _snapshotCache.Clear();
        _barsByMonitor.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public uint length;
        public uint flags;
        public uint showCmd;
        public NativeWin32.POINT ptMinPosition;
        public NativeWin32.POINT ptMaxPosition;
        public NativeWin32.RECT rcNormalPosition;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT lpwndpl);
}
