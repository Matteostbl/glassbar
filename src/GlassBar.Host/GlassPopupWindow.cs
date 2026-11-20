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

internal sealed record GlassMenuEntry(
    string Label,
    bool IsChecked = false,
    bool IsSeparator = false,
    bool IsDanger = false,
    string? Shortcut = null,
    Action? OnClick = null);

/// <summary>
/// 100% native Liquid Glass floating popup window used for both:
/// 1) The themed GlassBar context menu (replacing the ugly white Win32 menu)
/// 2) The Background / Tray Apps flyout above the '^' tile
/// Auto-dismisses cleanly on click outside, Escape key, or item selection.
/// </summary>
internal sealed class GlassPopupWindow : IDisposable
{
    private const float PadDip = 22f; // Shadow headroom around the glass card

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private readonly bool _isAppsMode;
    private readonly IReadOnlyList<GlassMenuEntry> _menuItems;
    private readonly IReadOnlyList<BackgroundAppItem> _bgApps;
    private readonly Action? _onOpenSettingsMenu;

    private readonly List<(RectangleF Rect, int Index)> _hitRects = [];
    private RectangleF _footerBtnRect;
    private int _hoveredIndex = -1;
    private bool _footerHovered;
    private bool _trackingLeave;
    private bool _disposed;

    private readonly IDWriteTextFormat _itemFont;
    private readonly IDWriteTextFormat _subFont;
    private readonly IDWriteTextFormat _headerFont;

    public nint Hwnd { get; }

    private GlassPopupWindow(
        string windowClassName,
        MonitorDescriptor monitor,
        int anchorScreenX,
        int anchorScreenY,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        bool isAppsMode,
        IReadOnlyList<GlassMenuEntry> menuItems,
        IReadOnlyList<BackgroundAppItem> bgApps,
        Action? onOpenSettingsMenu,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _isAppsMode = isAppsMode;
        _menuItems = menuItems;
        _bgApps = bgApps;
        _onOpenSettingsMenu = onOpenSettingsMenu;
        _onClosed = onClosed;

        string font = theme.Typography.FontFamily;
        _itemFont = _d2d.DWriteFactory.CreateTextFormat(font, FontWeight.Medium, FontStyle.Normal, FontStretch.Normal, 12.2f);
        _itemFont.ParagraphAlignment = ParagraphAlignment.Center;
        _itemFont.WordWrapping = WordWrapping.NoWrap;

        _subFont = _d2d.DWriteFactory.CreateTextFormat(font, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, 10.2f);
        _subFont.ParagraphAlignment = ParagraphAlignment.Center;
        _subFont.WordWrapping = WordWrapping.NoWrap;

        _headerFont = _d2d.DWriteFactory.CreateTextFormat(font, FontWeight.SemiBold, FontStyle.Normal, FontStretch.Normal, 11.5f);
        _headerFont.ParagraphAlignment = ParagraphAlignment.Center;
        _headerFont.WordWrapping = WordWrapping.NoWrap;

        var (cardW, cardH) = ComputeLayout();
        float winWDip = cardW + PadDip * 2f;
        float winHDip = cardH + PadDip * 2f;
        int winWPx = (int)MathF.Ceiling(winWDip * _dpiScale);
        int winHPx = (int)MathF.Ceiling(winHDip * _dpiScale);

        // Position centered horizontally on anchorX, floating neatly above anchorY, clamped inside monitor bounds
        int idealX = anchorScreenX - winWPx / 2;
        int idealY = anchorScreenY - winHPx + (int)MathF.Round((PadDip - 8f) * _dpiScale);

        int padPx = (int)MathF.Round((PadDip - 8f) * _dpiScale);
        int winX = Math.Clamp(idealX, monitor.Bounds.Left - padPx, monitor.Bounds.Right - winWPx + padPx);
        int winY = Math.Clamp(idealY, monitor.Bounds.Top - padPx, monitor.Bounds.Bottom - winHPx + padPx);

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;

        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarPopup", style,
            winX, winY, winWPx, winHPx,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassPopupWindow.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winWPx, winHPx);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, cardW, cardH, 16f, _dpiScale, animatePosition: false);
        Redraw();
        _card.PlayEntranceAnimation();

        HostWin32.SetForegroundWindow(Hwnd);
    }

    public static GlassPopupWindow ShowMenu(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        IReadOnlyList<GlassMenuEntry> items, Action onClosed) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            isAppsMode: false, items, [], null, onClosed);

    public static GlassPopupWindow ShowBackgroundApps(
        string windowClassName, MonitorDescriptor monitor, int anchorX, int anchorY,
        Compositor compositor, Direct2DContext d2d, CompositionBrush glassBrush, GlassTheme theme,
        IReadOnlyList<BackgroundAppItem> apps, Action onOpenSettingsMenu, Action onClosed) =>
        new(windowClassName, monitor, anchorX, anchorY, compositor, d2d, glassBrush, theme,
            isAppsMode: true, [], apps, onOpenSettingsMenu, onClosed);

    private (float cardW, float cardH) ComputeLayout()
    {
        _hitRects.Clear();

        if (!_isAppsMode)
        {
            const float cardW = 296f;
            float y = 8f;
            for (int i = 0; i < _menuItems.Count; i++)
            {
                if (_menuItems[i].IsSeparator)
                {
                    y += 9f;
                }
                else
                {
                    _hitRects.Add((new RectangleF(7f, y, cardW - 14f, 30f), i));
                    y += 32f;
                }
            }
            return (cardW, y + 6f);
        }
        else
        {
            const int cols = 4;
            const float cellW = 60f;
            const float cellH = 56f;
            const float gap = 6f;
            const float pad = 10f;
            float cardW = pad * 2f + cols * cellW + (cols - 1) * gap;

            float y = 34f; // Header height
            int rows = Math.Max(1, (int)Math.Ceiling(_bgApps.Count / (float)cols));

            for (int i = 0; i < _bgApps.Count; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float cx = pad + c * (cellW + gap);
                float cy = y + r * (cellH + gap);
                _hitRects.Add((new RectangleF(cx, cy, cellW, cellH), i));
            }

            float gridBottom = _bgApps.Count > 0 ? y + rows * cellH + (rows - 1) * gap : y + 36f;
            float footerY = gridBottom + 10f;
            _footerBtnRect = new RectangleF(pad, footerY, cardW - pad * 2f, 30f);
            return (cardW, footerY + 30f + pad);
        }
    }

    private void Redraw()
    {
        if (_disposed) return;

        bool dark = _theme.IsDark;
        var primary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.PrimaryTextColor));
        var secondary = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.SecondaryTextColor));
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var danger = new Color4(0.98f, 0.38f, 0.36f, 1f);
        var hoverBg = dark ? new Color4(1f, 1f, 1f, 0.13f) : new Color4(1f, 1f, 1f, 0.52f);
        var sepColor = dark ? new Color4(1f, 1f, 1f, 0.12f) : new Color4(0f, 0f, 0f, 0.10f);

        _card.Redraw((dc, w, h) =>
        {
            // Slightly deeper translucent backing for crisp menu readability over bright windows
            using (var backing = dc.CreateSolidColorBrush(dark ? new Color4(0.04f, 0.06f, 0.10f, 0.56f) : new Color4(0.95f, 0.97f, 1f, 0.55f)))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(1f, 1f, w - 2f, h - 2f), 15.5f, 15.5f), backing);

            if (!_isAppsMode)
            {
                DrawMenuContent(dc, w, primary, secondary, accent, danger, hoverBg, sepColor);
            }
            else
            {
                DrawBackgroundAppsContent(dc, w, dark, primary, secondary, accent, hoverBg, sepColor);
            }
        });
    }

    private void DrawMenuContent(
        ID2D1DeviceContext dc, float w,
        Color4 primary, Color4 secondary, Color4 accent, Color4 danger, Color4 hoverBg, Color4 sepColor)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var accentBrush = dc.CreateSolidColorBrush(accent);
        using var dangerBrush = dc.CreateSolidColorBrush(danger);
        using var hoverBrush = dc.CreateSolidColorBrush(hoverBg);
        using var sepBrush = dc.CreateSolidColorBrush(sepColor);

        float y = 8f;
        int hitCursor = 0;

        for (int i = 0; i < _menuItems.Count; i++)
        {
            GlassMenuEntry item = _menuItems[i];
            if (item.IsSeparator)
            {
                dc.DrawLine(new Vector2(14f, y + 4.5f), new Vector2(w - 14f, y + 4.5f), sepBrush, 0.9f);
                y += 9f;
                continue;
            }

            var rect = _hitRects[hitCursor++].Rect;
            bool hovered = _hoveredIndex == i;

            if (hovered)
                dc.FillRoundedRectangle(new RoundedRectangle(rect, 9f, 9f), hoverBrush);

            // Checkmark indicator
            if (item.IsChecked)
            {
                float cx = rect.X + 12f;
                float cy = rect.Y + rect.Height * 0.5f;
                dc.DrawLine(new Vector2(cx - 3.5f, cy), new Vector2(cx - 0.8f, cy + 3.0f), accentBrush, 1.8f);
                dc.DrawLine(new Vector2(cx - 0.8f, cy + 3.0f), new Vector2(cx + 4.5f, cy - 3.2f), accentBrush, 1.8f);
            }

            _itemFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(
                item.Label,
                _itemFont,
                new Vortice.Mathematics.Rect(rect.X + 26f, rect.Y, rect.Width - (item.Shortcut is null ? 34f : 96f), rect.Height),
                item.IsDanger ? dangerBrush : primaryBrush);

            if (!string.IsNullOrEmpty(item.Shortcut))
            {
                _subFont.TextAlignment = TextAlignment.Trailing;
                dc.DrawText(
                    item.Shortcut,
                    _subFont,
                    new Vortice.Mathematics.Rect(rect.Right - 88f, rect.Y, 78f, rect.Height),
                    secondaryBrush);
            }

            y += 32f;
        }
    }

    private void DrawBackgroundAppsContent(
        ID2D1DeviceContext dc, float w, bool dark,
        Color4 primary, Color4 secondary, Color4 accent, Color4 hoverBg, Color4 sepColor)
    {
        using var primaryBrush = dc.CreateSolidColorBrush(primary);
        using var secondaryBrush = dc.CreateSolidColorBrush(secondary);
        using var accentBrush = dc.CreateSolidColorBrush(accent);
        using var hoverBrush = dc.CreateSolidColorBrush(hoverBg);
        using var tileBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.06f) : new Color4(1f, 1f, 1f, 0.35f));
        using var tileRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.16f) : new Color4(0f, 0f, 0f, 0.10f));
        using var sepBrush = dc.CreateSolidColorBrush(sepColor);

        // Header
        _headerFont.TextAlignment = TextAlignment.Leading;
        dc.DrawText("Applications en arrière-plan", _headerFont, new Vortice.Mathematics.Rect(12f, 8f, w - 50f, 20f), primaryBrush);
        _subFont.TextAlignment = TextAlignment.Trailing;
        dc.DrawText($"{_bgApps.Count}", _subFont, new Vortice.Mathematics.Rect(w - 44f, 8f, 32f, 20f), accentBrush);

        if (_bgApps.Count == 0)
        {
            _subFont.TextAlignment = TextAlignment.Center;
            dc.DrawText("Aucune app en arrière-plan détectée", _subFont, new Vortice.Mathematics.Rect(10f, 38f, w - 20f, 26f), secondaryBrush);
        }
        else
        {
            for (int i = 0; i < _hitRects.Count; i++)
            {
                var (rect, appIdx) = _hitRects[i];
                var app = _bgApps[appIdx];
                bool hovered = _hoveredIndex == appIdx;

                var rr = new RoundedRectangle(rect, 11f, 11f);
                dc.FillRoundedRectangle(rr, hovered ? hoverBrush : tileBg);
                dc.DrawRoundedRectangle(rr, tileRim, 0.8f);

                float iconSize = 24f;
                float ix = rect.X + (rect.Width - iconSize) * 0.5f;
                float iy = rect.Y + 8f;
                using ID2D1Bitmap? bmp = _d2d.CreateBitmapFromHIcon(dc, app.IconHandle);
                if (bmp is not null)
                {
                    dc.DrawBitmap(bmp, new Vortice.RawRectF(ix, iy, ix + iconSize, iy + iconSize), 1f, InterpolationMode.HighQualityCubic, null, null);
                }

                string shortName = app.Name.Length <= 8 ? app.Name : app.Name[..7] + "…";
                _subFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(shortName, _subFont, new Vortice.Mathematics.Rect(rect.X + 2f, rect.Bottom - 18f, rect.Width - 4f, 15f), hovered ? primaryBrush : secondaryBrush);
            }
        }

        // Footer button to open GlassBar Liquid Glass Settings Menu
        dc.DrawLine(new Vector2(12f, _footerBtnRect.Y - 5f), new Vector2(w - 12f, _footerBtnRect.Y - 5f), sepBrush, 0.85f);
        var fRr = new RoundedRectangle(_footerBtnRect, 9f, 9f);
        dc.FillRoundedRectangle(fRr, _footerHovered ? hoverBrush : tileBg);
        dc.DrawRoundedRectangle(fRr, tileRim, 0.8f);

        _itemFont.TextAlignment = TextAlignment.Center;
        dc.DrawText("⚙  Options GlassBar", _itemFont, new Vortice.Mathematics.Rect(_footerBtnRect.X, _footerBtnRect.Y, _footerBtnRect.Width, _footerBtnRect.Height), primaryBrush);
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
                if (_hoveredIndex != -1 || _footerHovered)
                {
                    _hoveredIndex = -1;
                    _footerHovered = false;
                    Redraw();
                }
                return 0;

            case HostWin32.WM_LBUTTONUP:
                HandleClick((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float localX = clientX / _dpiScale - PadDip;
        float localY = clientY / _dpiScale - PadDip;

        int nextHover = -1;
        foreach (var (rect, idx) in _hitRects)
        {
            if (localX >= rect.X && localX <= rect.Right && localY >= rect.Y && localY <= rect.Bottom)
            {
                nextHover = idx;
                break;
            }
        }

        bool nextFooter = _isAppsMode &&
            localX >= _footerBtnRect.X && localX <= _footerBtnRect.Right &&
            localY >= _footerBtnRect.Y && localY <= _footerBtnRect.Bottom;

        if (nextHover != _hoveredIndex || nextFooter != _footerHovered)
        {
            _hoveredIndex = nextHover;
            _footerHovered = nextFooter;
            Redraw();
        }
    }

    private void HandleClick(int clientX, int clientY)
    {
        UpdateHover(clientX, clientY);

        if (!_isAppsMode)
        {
            Action? action = _hoveredIndex >= 0 && _hoveredIndex < _menuItems.Count
                ? _menuItems[_hoveredIndex].OnClick
                : null;
            Close();
            action?.Invoke();
        }
        else
        {
            if (_footerHovered)
            {
                Action? openMenu = _onOpenSettingsMenu;
                Close();
                openMenu?.Invoke();
                return;
            }

            if (_hoveredIndex >= 0 && _hoveredIndex < _bgApps.Count)
            {
                var app = _bgApps[_hoveredIndex];
                Close();
                BackgroundAppsScanner.LaunchOrFocus(app);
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

        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _itemFont.Dispose();
        _subFont.Dispose();
        _headerFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
