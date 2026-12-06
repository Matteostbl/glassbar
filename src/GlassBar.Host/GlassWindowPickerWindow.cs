using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using GlassBar.Core.DesignSystem;
using GlassBar.Core.Models;
using GlassBar.Rendering;
using GlassBar.Shell;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;

namespace GlassBar.Host;

/// <summary>
/// Frosted Glass multi-window chooser popup shown when clicking a dock app that has 2+ open windows:
/// - Side-by-side live window preview cards (real PrintWindow previews with rounded corners + app icon + full title)
/// - Active window highlight badge + per-card close ('×') button and middle-click close
/// - Left-click any card to bring that exact window to the front immediately
/// </summary>
internal sealed class GlassWindowPickerWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float OuterPad = 12f;
    private const float CardW = 256f;
    private const float CardH = 178f;
    private const float CardGap = 12f;
    private const float OuterRadius = 20f;
    private const int MaxCols = 4;

    private readonly MonitorDescriptor _monitor;
    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly Action<nint> _onSelectWindow;
    private readonly Action<nint> _onCloseWindow;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private readonly List<TrackedWindow> _windows;
    private readonly Dictionary<nint, ID2D1Bitmap?> _previewBitmaps = [];
    private readonly List<(RectangleF CardRect, RectangleF CloseRect, int Index)> _hits = [];

    private int _hoveredCardIndex = -1;
    private int _hoveredCloseIndex = -1;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _subFont;

    public nint Hwnd { get; }
    public string OwnerAppKey { get; }

    public GlassWindowPickerWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        string ownerAppKey,
        IReadOnlyList<TrackedWindow> windows,
        Action<nint> onSelectWindow,
        Action<nint> onCloseWindow,
        Action onClosed)
    {
        _monitor = monitor;
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        OwnerAppKey = ownerAppKey;
        _windows = windows.ToList();
        _onSelectWindow = onSelectWindow;
        _onCloseWindow = onCloseWindow;
        _onClosed = onClosed;

        string font = theme.Typography.FontFamily;
        var dw = _d2d;

        _titleFont = dw.CreateTextFormat(font, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, 13.6f);
        _titleFont.ParagraphAlignment = ParagraphAlignment.Center;
        _titleFont.TextAlignment = TextAlignment.Leading;
        _titleFont.WordWrapping = WordWrapping.NoWrap;

        _subFont = dw.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 12.2f);
        _subFont.ParagraphAlignment = ParagraphAlignment.Center;
        _subFont.TextAlignment = TextAlignment.Center;
        _subFont.WordWrapping = WordWrapping.NoWrap;

        var (cardW, cardH) = ComputeLayout();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(cardW, cardH);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarWindowPicker", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassWindowPickerWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.12f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, cardW, cardH, OuterRadius, _dpiScale, animatePosition: false);

        Redraw();
        _card.PlayEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);
    }

    private (float w, float h) ComputeLayout()
    {
        _hits.Clear();
        int count = Math.Max(1, _windows.Count);
        int cols = Math.Clamp(count, 1, MaxCols);
        int rows = (int)Math.Ceiling(count / (float)cols);

        float totalW = OuterPad * 2f + cols * CardW + (cols - 1) * CardGap;
        float totalH = OuterPad * 2f + rows * CardH + (rows - 1) * CardGap;

        for (int i = 0; i < _windows.Count; i++)
        {
            int r = i / cols;
            int c = i % cols;
            float cx = OuterPad + c * (CardW + CardGap);
            float cy = OuterPad + r * (CardH + CardGap);
            var cardRect = new RectangleF(cx, cy, CardW, CardH);
            var closeRect = new RectangleF(cardRect.Right - 26f, cardRect.Y + 4f, 22f, 22f);
            _hits.Add((cardRect, closeRect, i));
        }

        return (totalW, totalH);
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx(float cardW, float cardH)
    {
        int winW = (int)MathF.Ceiling((cardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((cardH + PadDip * 2f) * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int idealX = _anchorX - winW / 2;
        int idealY = _anchorY - winH + padPx;
        int winX = Math.Clamp(idealX, _monitor.Bounds.Left - padPx, _monitor.Bounds.Right - winW + padPx);
        int winY = Math.Clamp(idealY, _monitor.Bounds.Top - padPx, _monitor.Bounds.Bottom - winH + padPx);
        return (winX, winY, winW, winH);
    }

    private void Redraw()
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        Color4 primary = dark ? new Color4(0.98f, 0.99f, 1.00f, 0.98f) : new Color4(0.07f, 0.08f, 0.11f, 0.96f);
        Color4 secondary = dark ? new Color4(0.86f, 0.89f, 0.94f, 0.78f) : new Color4(0.20f, 0.23f, 0.28f, 0.72f);
        Color4 macBlue = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        Color4 macRed = new Color4(1.00f, 0.37f, 0.34f, 1f);

        _card.Redraw((dc, w, h) =>
        {
            using var primaryBrush = dc.CreateSolidColorBrush(primary);
            using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
            using var cardBg = dc.CreateSolidColorBrush(dark ? new Color4(0.04f, 0.05f, 0.08f, 0.26f) : new Color4(1f, 1f, 1f, 0.42f));
            using var cardBgHov = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(1f, 1f, 1f, 0.72f));
            using var cardRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.12f));
            using var cardRimHov = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.40f) : new Color4(0.04f, 0.52f, 1f, 0.55f));
            using var activeRim = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, 0.90f));
            using var previewBg = dc.CreateSolidColorBrush(dark ? new Color4(0.05f, 0.07f, 0.11f, 0.65f) : new Color4(0.90f, 0.92f, 0.96f, 0.72f));
            using var closeHovBg = dc.CreateSolidColorBrush(new Color4(macRed.R, macRed.G, macRed.B, 0.88f));
            using var closeBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.08f));

            for (int i = 0; i < _hits.Count; i++)
            {
                var (cardRect, closeRect, idx) = _hits[i];
                var win = _windows[idx];
                bool hovered = _hoveredCardIndex == idx;
                bool closeHov = _hoveredCloseIndex == idx;

                var cardRr = new RoundedRectangle(cardRect, 12f, 12f);
                dc.FillRoundedRectangle(cardRr, hovered ? cardBgHov : cardBg);
                dc.DrawRoundedRectangle(cardRr, win.IsActive ? activeRim : (hovered ? cardRimHov : cardRim), win.IsActive ? 1.35f : 0.9f);

                // 1. Header row: App Icon + Window Title + Close '×' button
                float hx = cardRect.X + 8f;
                float hy = cardRect.Y + 4f;
                if (win.IconHandle != 0)
                {
                    using ID2D1Bitmap? icoBmp = _d2d.CreateBitmapFromHIcon(dc, win.IconHandle);
                    if (icoBmp is not null)
                    {
                        dc.DrawBitmap(icoBmp, new Vortice.RawRectF(hx, hy + 3f, hx + 16f, hy + 19f),
                            1f, InterpolationMode.HighQualityCubic, null, null);
                    }
                    hx += 21f;
                }

                string title = string.IsNullOrWhiteSpace(win.Title) ? win.ProcessName : win.Title;
                if (title.Length > 24) title = title[..23] + "…";
                dc.DrawText(title, _titleFont,
                    new Vortice.Mathematics.Rect(hx, hy, closeRect.X - hx - 4f, 22f),
                    primaryBrush);

                // Close '×' button (visible on hover or when hovered directly)
                if (hovered || closeHov)
                {
                    float ccx = closeRect.X + closeRect.Width * 0.5f;
                    float ccy = closeRect.Y + closeRect.Height * 0.5f;
                    dc.FillEllipse(new Ellipse(new Vector2(ccx, ccy), 9.5f, 9.5f), closeHov ? closeHovBg : closeBg);
                    var xBrush = closeHov ? whiteBrush : secondaryBrush;
                    dc.DrawLine(new Vector2(ccx - 3.3f, ccy - 3.3f), new Vector2(ccx + 3.3f, ccy + 3.3f), xBrush, 1.45f);
                    dc.DrawLine(new Vector2(ccx + 3.3f, ccy - 3.3f), new Vector2(ccx - 3.3f, ccy + 3.3f), xBrush, 1.45f);
                }

                // 2. Live Window Preview Frame
                var prevRect = new RectangleF(cardRect.X + 8f, cardRect.Y + 30f, cardRect.Width - 16f, cardRect.Height - 38f);
                var prevRr = new RoundedRectangle(prevRect, 8.5f, 8.5f);
                dc.FillRoundedRectangle(prevRr, previewBg);

                if (!_previewBitmaps.TryGetValue(win.Hwnd, out ID2D1Bitmap? preview))
                {
                    preview = _d2d.CaptureWindowPreviewBitmap(dc, win.Hwnd);
                    _previewBitmaps[win.Hwnd] = preview;
                }

                if (preview is not null)
                {
                    using var clipGeo = _d2d.D2DFactory.CreateRoundedRectangleGeometry(prevRr);
                    var lp = new LayerParameters1
                    {
                        ContentBounds = new Vortice.RawRectF(prevRect.X, prevRect.Y, prevRect.Right, prevRect.Bottom),
                        GeometricMask = clipGeo,
                        MaskAntialiasMode = AntialiasMode.PerPrimitive,
                        MaskTransform = Matrix3x2.Identity,
                        Opacity = 1f,
                        LayerOptions = LayerOptions1.None
                    };
                    dc.PushLayer(lp, null!);

                    // Center-crop Fill (object-fit: cover) for clean modern preview cards
                    var psz = preview.Size;
                    float srcAspect = psz.Width / MathF.Max(1f, psz.Height);
                    float dstAspect = prevRect.Width / MathF.Max(1f, prevRect.Height);
                    Vortice.RawRectF srcRect;
                    if (srcAspect > dstAspect)
                    {
                        float usedW = psz.Height * dstAspect;
                        float cropX = (psz.Width - usedW) * 0.5f;
                        srcRect = new Vortice.RawRectF(cropX, 0f, psz.Width - cropX, psz.Height);
                    }
                    else
                    {
                        float usedH = psz.Width / dstAspect;
                        float cropY = MathF.Max(0f, (psz.Height - usedH) * 0.15f); // Top-biased so window header & content show!
                        srcRect = new Vortice.RawRectF(0f, cropY, psz.Width, MathF.Min(psz.Height, cropY + usedH));
                    }

                    dc.DrawBitmap(
                        preview,
                        new Vortice.RawRectF(prevRect.X, prevRect.Y, prevRect.Right, prevRect.Bottom),
                        1f,
                        InterpolationMode.HighQualityCubic,
                        srcRect,
                        null);

                    dc.PopLayer();
                }
                else
                {
                    // Clean frosted placeholder for minimized windows
                    float icSize = 32f;
                    float icx = prevRect.X + (prevRect.Width - icSize) * 0.5f;
                    float icy = prevRect.Y + (prevRect.Height - icSize) * 0.5f - 8f;
                    if (win.IconHandle != 0)
                    {
                        using ID2D1Bitmap? icoBmp = _d2d.CreateBitmapFromHIcon(dc, win.IconHandle);
                        if (icoBmp is not null)
                        {
                            dc.DrawBitmap(icoBmp, new Vortice.RawRectF(icx, icy, icx + icSize, icy + icSize),
                                0.9f, InterpolationMode.HighQualityCubic, null, null);
                        }
                    }
                    dc.DrawText(
                        win.IsMinimized ? "Fenêtre réduite" : "Aperçu indisponible",
                        _subFont,
                        new Vortice.Mathematics.Rect(prevRect.X + 6f, icy + icSize + 6f, prevRect.Width - 12f, 16f),
                        secondaryBrush);
                }

                dc.DrawRoundedRectangle(prevRr, cardRim, 0.75f);
            }
        });
    }

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_ACTIVATE:
                if ((wParam & 0xFFFF) == HostWin32.WA_INACTIVE)
                    Close();
                return 0;

            case HostWin32.WM_KEYDOWN:
                if ((int)wParam == HostWin32.VK_ESCAPE)
                    Close();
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
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_hoveredCardIndex != -1 || _hoveredCloseIndex != -1)
                {
                    _hoveredCardIndex = -1;
                    _hoveredCloseIndex = -1;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONUP:
                HandleLeftClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;

            case HostWin32.WM_MBUTTONUP:
                HandleMiddleClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        int nextCard = -1;
        int nextClose = -1;
        for (int i = 0; i < _hits.Count; i++)
        {
            if (_hits[i].CardRect.Contains(lx, ly))
            {
                nextCard = _hits[i].Index;
                if (_hits[i].CloseRect.Contains(lx, ly))
                    nextClose = _hits[i].Index;
                break;
            }
        }

        if (nextCard != _hoveredCardIndex || nextClose != _hoveredCloseIndex)
        {
            _hoveredCardIndex = nextCard;
            _hoveredCloseIndex = nextClose;
            Redraw();
        }
    }

    private void HandleLeftClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);

        if (_hoveredCloseIndex >= 0 && _hoveredCloseIndex < _windows.Count)
        {
            CloseWindowEntry(_hoveredCloseIndex);
            return;
        }

        if (_hoveredCardIndex >= 0 && _hoveredCardIndex < _windows.Count)
        {
            nint hwnd = _windows[_hoveredCardIndex].Hwnd;
            Close();
            _onSelectWindow(hwnd);
        }
    }

    private void HandleMiddleClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);
        if (_hoveredCardIndex >= 0 && _hoveredCardIndex < _windows.Count)
            CloseWindowEntry(_hoveredCardIndex);
    }

    private void CloseWindowEntry(int index)
    {
        nint hwnd = _windows[index].Hwnd;
        _onCloseWindow(hwnd);

        if (_previewBitmaps.Remove(hwnd, out var bmp))
            bmp?.Dispose();
        _windows.RemoveAt(index);

        if (_windows.Count == 0)
        {
            Close();
            return;
        }

        _hoveredCardIndex = -1;
        _hoveredCloseIndex = -1;
        var (cardW, cardH) = ComputeLayout();
        var (winX, winY, winW, winH) = ComputeWindowRectPx(cardW, cardH);
        HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
            HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);
        _card.SetBounds(PadDip, PadDip, cardW, cardH, OuterRadius, _dpiScale, animatePosition: false);
        Redraw();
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

        foreach (var bmp in _previewBitmaps.Values)
            bmp?.Dispose();
        _previewBitmaps.Clear();

        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _titleFont.Dispose();
        _subFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
