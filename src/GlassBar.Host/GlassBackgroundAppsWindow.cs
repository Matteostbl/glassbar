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
/// Authentic Windows 11 hidden-icons tray overflow ('^') rendered in GlassBar's silky Frosted Glass:
/// - Compact rounded icon-only grid (up to 5 columns, 40x40 DIP tiles, crisp 20x20 real app icons, zero text clutter)
/// - Floating Frosted Glass tooltip pill above the hovered icon showing the full application name
/// - Left-click: open / restore the app
/// - Right-click: Frosted context menu (Ouvrir, Emplacement du fichier, Quitter)
/// - Middle-click: quickly quit the background app &amp; refresh the grid
/// </summary>
internal sealed class GlassBackgroundAppsWindow : IDisposable
{
    private const float PadDip = 22f;
    private const float TopTooltipZoneDip = 36f;
    private const float CardPad = 8f;
    private const float CellSize = 40f;
    private const float CellGap = 4f;
    private const float CardRadius = 16f;
    private const int MaxCols = 5;

    private readonly MonitorDescriptor _monitor;
    private readonly int _anchorX;
    private readonly int _anchorY;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly Func<IReadOnlyList<BackgroundAppItem>> _rescanApps;
    private readonly Action<BackgroundAppItem, int, int> _onShowAppMenu;
    private readonly Action<int, int> _onShowTrayMenu;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;
    private readonly LiquidGlassCapsule _tooltipCard;

    private IReadOnlyList<BackgroundAppItem> _apps;
    private readonly List<(RectangleF Rect, int AppIndex)> _tileRects = [];

    private float _winWDip;
    private float _winHDip;
    private float _cardX;
    private float _cardY;
    private float _cardW;
    private float _cardH;
    private int _winScreenX;
    private int _winScreenY;

    private int _hoveredIndex = -1;
    private int _pressedIndex = -1;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly IDWriteTextFormat _tooltipFont;
    private readonly IDWriteTextFormat _emptyFont;

    public nint Hwnd { get; }

    public GlassBackgroundAppsWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        IReadOnlyList<BackgroundAppItem> apps,
        Func<IReadOnlyList<BackgroundAppItem>> rescanApps,
        Action<BackgroundAppItem, int, int> onShowAppMenu,
        Action<int, int> onShowTrayMenu,
        Action onClosed)
    {
        _monitor = monitor;
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _apps = apps;
        _rescanApps = rescanApps;
        _onShowAppMenu = onShowAppMenu;
        _onShowTrayMenu = onShowTrayMenu;
        _onClosed = onClosed;

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;

        _tooltipFont = dw.CreateTextFormat(font, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, 11.6f);
        _tooltipFont.ParagraphAlignment = ParagraphAlignment.Center;
        _tooltipFont.TextAlignment = TextAlignment.Center;
        _tooltipFont.WordWrapping = WordWrapping.NoWrap;

        _emptyFont = dw.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 11.6f);
        _emptyFont.ParagraphAlignment = ParagraphAlignment.Center;
        _emptyFont.TextAlignment = TextAlignment.Center;
        _emptyFont.WordWrapping = WordWrapping.NoWrap;

        ComputeGeometry();
        var (winX, winY, winW, winH) = ComputeWindowRectPx();
        _winScreenX = winX;
        _winScreenY = winY;

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarTrayOverflow", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassBackgroundAppsWindow.");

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
        _card.SetBounds(_cardX, _cardY, _cardW, _cardH, CardRadius, _dpiScale, animatePosition: false);

        _tooltipCard = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.16f,
            UseFrostedStyle = true
        };
        _tooltipCard.ApplyTheme(theme);
        _tooltipCard.RootVisual.IsVisible = false;
        _rootVisual.Children.InsertAtTop(_tooltipCard.RootVisual);

        RedrawCard();
        _card.PlayEntranceAnimation();
        HostWin32.SetForegroundWindow(Hwnd);
    }

    private void ComputeGeometry()
    {
        _tileRects.Clear();

        if (_apps.Count == 0)
        {
            _cardW = 204f;
            _cardH = 44f;
        }
        else
        {
            int cols = Math.Clamp(_apps.Count, 1, MaxCols);
            int rows = (int)Math.Ceiling(_apps.Count / (float)cols);
            _cardW = CardPad * 2f + cols * CellSize + (cols - 1) * CellGap;
            _cardH = CardPad * 2f + rows * CellSize + (rows - 1) * CellGap;

            for (int i = 0; i < _apps.Count; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float cx = CardPad + c * (CellSize + CellGap);
                float cy = CardPad + r * (CellSize + CellGap);
                _tileRects.Add((new RectangleF(cx, cy, CellSize, CellSize), i));
            }
        }

        // Keep window wide enough so floating hover tooltip never clips even when only 1-2 apps are present
        _winWDip = MathF.Max(_cardW + PadDip * 2f, 224f);
        _cardX = (_winWDip - _cardW) * 0.5f;
        _cardY = PadDip + TopTooltipZoneDip;
        _winHDip = _cardY + _cardH + PadDip;
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx()
    {
        int winW = (int)MathF.Ceiling(_winWDip * _dpiScale);
        int winH = (int)MathF.Ceiling(_winHDip * _dpiScale);
        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int idealX = _anchorX - winW / 2;
        int idealY = _anchorY - winH + padPx;

        // Clamp based on the visible card bounds rather than transparent tooltip headroom
        int cardHalfExtraPx = (int)MathF.Round((_cardX - 8f) * _dpiScale);
        int minX = _monitor.Bounds.Left - cardHalfExtraPx;
        int maxX = _monitor.Bounds.Right - winW + cardHalfExtraPx;
        int winX = Math.Clamp(idealX, minX, maxX);
        int winY = Math.Clamp(idealY, _monitor.Bounds.Top - padPx, _monitor.Bounds.Bottom - winH + padPx);
        return (winX, winY, winW, winH);
    }

    public void RefreshApps()
    {
        if (_disposed) return;

        _apps = _rescanApps();
        _hoveredIndex = -1;
        _pressedIndex = -1;
        ComputeGeometry();

        var (winX, winY, winW, winH) = ComputeWindowRectPx();
        _winScreenX = winX;
        _winScreenY = winY;
        HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
            HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
        _rootVisual.Size = new Vector2(winW, winH);
        _card.SetBounds(_cardX, _cardY, _cardW, _cardH, CardRadius, _dpiScale, animatePosition: false);

        _tooltipCard.RootVisual.IsVisible = false;
        RedrawCard();
    }

    private void RedrawCard()
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        Color4 secondary = dark ? new Color4(0.84f, 0.87f, 0.92f, 0.70f) : new Color4(0.22f, 0.25f, 0.30f, 0.65f);
        Color4 hoverFill = dark ? new Color4(1f, 1f, 1f, 0.14f) : new Color4(0f, 0f, 0f, 0.08f);
        Color4 pressFill = dark ? new Color4(1f, 1f, 1f, 0.22f) : new Color4(0f, 0f, 0f, 0.13f);
        Color4 hoverRim = dark ? new Color4(1f, 1f, 1f, 0.24f) : new Color4(0f, 0f, 0f, 0.14f);

        _card.Redraw((dc, w, h) =>
        {
            if (_apps.Count == 0)
            {
                using var secBrush = dc.CreateSolidColorBrush(secondary);
                dc.DrawText("Aucune app en arrière-plan", _emptyFont,
                    new Vortice.Mathematics.Rect(10f, 0f, w - 20f, h), secBrush);
                return;
            }

            using var hovBgBrush = dc.CreateSolidColorBrush(hoverFill);
            using var prsBgBrush = dc.CreateSolidColorBrush(pressFill);
            using var hovRimBrush = dc.CreateSolidColorBrush(hoverRim);

            for (int i = 0; i < _tileRects.Count; i++)
            {
                var (rect, appIdx) = _tileRects[i];
                var app = _apps[appIdx];
                bool hovered = _hoveredIndex == appIdx;
                bool pressed = _pressedIndex == appIdx;

                if (hovered || pressed)
                {
                    var rr = new RoundedRectangle(rect, 9f, 9f);
                    dc.FillRoundedRectangle(rr, pressed ? prsBgBrush : hovBgBrush);
                    dc.DrawRoundedRectangle(rr, hovRimBrush, 0.85f);
                }

                float iconSize = pressed ? 19f : (hovered ? 21.5f : 20f);
                float ix = rect.X + (rect.Width - iconSize) * 0.5f;
                float iy = rect.Y + (rect.Height - iconSize) * 0.5f;

                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, app.IconHandle);
                if (bmp is not null)
                {
                    dc.DrawBitmap(
                        bmp,
                        new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize),
                        1f,
                        InterpolationMode.HighQualityCubic,
                        null,
                        null);
                }
            }
        });
    }

    private void UpdateTooltip()
    {
        if (_disposed) return;

        if (_hoveredIndex < 0 || _hoveredIndex >= _apps.Count)
        {
            _tooltipCard.RootVisual.IsVisible = false;
            return;
        }

        string label = _apps[_hoveredIndex].Name;
        var cell = _tileRects[_hoveredIndex].Rect;

        float textW;
        using (var layout = _d2d.DWriteFactory.CreateTextLayout(label, _tooltipFont, 210f, 24f))
            textW = layout.Metrics.WidthIncludingTrailingWhitespace;

        float tipW = Math.Clamp(MathF.Ceiling(textW) + 22f, 48f, _winWDip - 16f);
        const float tipH = 26f;
        float tileCenterX = _cardX + cell.X + cell.Width * 0.5f;
        float tipX = Math.Clamp(tileCenterX - tipW * 0.5f, 8f, _winWDip - tipW - 8f);
        float tipY = _cardY - tipH - 7f;

        _tooltipCard.SetBounds(tipX, tipY, tipW, tipH, tipH * 0.5f, _dpiScale, animatePosition: false);
        _tooltipCard.RootVisual.IsVisible = true;

        bool dark = _theme.IsDark;
        Color4 textCol = dark ? new Color4(0.97f, 0.98f, 1.00f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.94f);

        _tooltipCard.Redraw((dc, w, h) =>
        {
            using var txtBrush = dc.CreateSolidColorBrush(textCol);
            dc.DrawText(label, _tooltipFont, new Vortice.Mathematics.Rect(8f, 0f, w - 16f, h), txtBrush);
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
                if (_hoveredIndex != -1 || _pressedIndex != -1)
                {
                    _hoveredIndex = -1;
                    _pressedIndex = -1;
                    RedrawCard();
                    UpdateTooltip();
                }
                return 0;

            case HostWin32.WM_LBUTTONDOWN:
            {
                int dx = (short)(lParam & 0xFFFF);
                int dy = (short)((lParam >> 16) & 0xFFFF);
                int hit = HitTestTile(dx, dy);
                if (hit != _pressedIndex)
                {
                    _pressedIndex = hit;
                    RedrawCard();
                }
                return 0;
            }

            case HostWin32.WM_LBUTTONUP:
            {
                int ux = (short)(lParam & 0xFFFF);
                int uy = (short)((lParam >> 16) & 0xFFFF);
                _pressedIndex = -1;

                if (!IsInsideCard(ux, uy))
                {
                    Close();
                    return 0;
                }

                int hit = HitTestTile(ux, uy);
                if (hit >= 0 && hit < _apps.Count)
                {
                    var app = _apps[hit];
                    Close();
                    BackgroundAppsScanner.LaunchOrFocus(app);
                }
                else
                {
                    RedrawCard();
                }
                return 0;
            }

            case HostWin32.WM_RBUTTONUP:
            {
                int rx = (short)(lParam & 0xFFFF);
                int ry = (short)((lParam >> 16) & 0xFFFF);
                int screenX = _winScreenX + rx;
                int screenY = _winScreenY + ry;

                int hit = HitTestTile(rx, ry);
                if (hit >= 0 && hit < _apps.Count)
                {
                    var app = _apps[hit];
                    _onShowAppMenu(app, screenX, screenY);
                }
                else if (IsInsideCard(rx, ry))
                {
                    _onShowTrayMenu(screenX, screenY);
                }
                else
                {
                    Close();
                }
                return 0;
            }

            case HostWin32.WM_MBUTTONUP:
            {
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                int hit = HitTestTile(mx, my);
                if (hit >= 0 && hit < _apps.Count)
                {
                    var app = _apps[hit];
                    BackgroundAppsScanner.QuitApp(app);
                    RefreshApps();
                }
                return 0;
            }
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private bool IsInsideCard(int clientX, int clientY)
    {
        float xDip = clientX / _dpiScale;
        float yDip = clientY / _dpiScale;
        return xDip >= _cardX && xDip <= _cardX + _cardW &&
               yDip >= _cardY && yDip <= _cardY + _cardH;
    }

    private int HitTestTile(int clientX, int clientY)
    {
        float localX = clientX / _dpiScale - _cardX;
        float localY = clientY / _dpiScale - _cardY;

        for (int i = 0; i < _tileRects.Count; i++)
        {
            if (_tileRects[i].Rect.Contains(localX, localY))
                return _tileRects[i].AppIndex;
        }
        return -1;
    }

    private void UpdateHover(int clientX, int clientY)
    {
        int next = HitTestTile(clientX, clientY);
        if (next != _hoveredIndex)
        {
            _hoveredIndex = next;
            RedrawCard();
            UpdateTooltip();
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

        _tooltipCard.Dispose();
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _tooltipFont.Dispose();
        _emptyFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
