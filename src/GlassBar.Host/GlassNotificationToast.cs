using System.Drawing;
using System.Globalization;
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

/// <summary>
/// Authentic macOS Liquid Glass Notification Banner (top-right of primary monitor).
/// Uses WS_EX_NOACTIVATE so it NEVER steals keyboard focus or interrupts games/typing.
/// Displays 15 minutes before a calendar event with a subtle chime, 1-click Join (Meet/Zoom/Teams),
/// and auto-dismisses cleanly after 14 seconds (paused while hovered).
/// </summary>
internal sealed class GlassNotificationToast : IDisposable
{
    private const float PadDip = 20f;
    private const float CardW = 356f;
    private const float CardH = 92f;
    private const nuint AutoCloseTimerId = 4001;

    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private readonly GlassTheme _theme;
    private readonly float _dpiScale;
    private readonly CalendarEventItem _ev;
    private readonly Action _onClosed;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    private RectangleF _closeRect;
    private RectangleF _joinRect;
    private bool _hasJoin;
    private bool _isHovered;
    private bool _closeHovered;
    private bool _joinHovered;
    private bool _trackingLeave;
    private int _secondsElapsed;
    private bool _disposed;

    private readonly IDWriteTextFormat _badgeMonthFont;
    private readonly IDWriteTextFormat _badgeDayFont;
    private readonly IDWriteTextFormat _eyebrowFont;
    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _subFont;
    private readonly IDWriteTextFormat _btnFont;

    public nint Hwnd { get; }

    public GlassNotificationToast(
        string windowClassName,
        MonitorDescriptor monitor,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        CalendarEventItem calendarEvent,
        Action onClosed)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _ev = calendarEvent;
        _onClosed = onClosed;
        _hasJoin = !string.IsNullOrWhiteSpace(calendarEvent.MeetingUrl);

        string font = theme.Typography.FontFamily;
        var dw = _d2d.DWriteFactory;
        _badgeMonthFont = MakeFmt(dw, font, FontWeight.Bold, 8.8f);
        _badgeDayFont = MakeFmt(dw, font, FontWeight.Bold, 16.5f);
        _eyebrowFont = MakeFmt(dw, font, FontWeight.SemiBold, 10.2f);
        _titleFont = MakeFmt(dw, font, FontWeight.SemiBold, 13.0f);
        _subFont = MakeFmt(dw, font, FontWeight.Normal, 10.8f);
        _btnFont = MakeFmt(dw, font, FontWeight.SemiBold, 11.0f);

        _closeRect = new RectangleF(CardW - 28f, 8f, 20f, 20f);
        _joinRect = new RectangleF(CardW - 88f, CardH - 36f, 74f, 24f);

        int winW = (int)MathF.Ceiling((CardW + PadDip * 2f) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadDip * 2f) * _dpiScale);
        int marginPx = (int)MathF.Round(16f * _dpiScale);
        int padPx = (int)MathF.Round(PadDip * _dpiScale);

        // Top-right corner of the monitor (exact macOS Notification Center banner position)
        int winX = monitor.WorkArea.Right - winW + padPx - marginPx;
        int winY = monitor.WorkArea.Top - padPx + marginPx;

        uint exStyle =
            NativeWin32.WS_EX_TOPMOST |
            NativeWin32.WS_EX_TOOLWINDOW |
            NativeWin32.WS_EX_NOACTIVATE |
            NativeWin32.WS_EX_NOREDIRECTIONBITMAP;
        uint style = NativeWin32.WS_POPUP | NativeWin32.WS_VISIBLE;

        Hwnd = HostWin32.CreateWindowExW(
            exStyle, windowClassName, "GlassBarNotification", style,
            winX, winY, winW, winH,
            0, 0, HostWin32.GetModuleHandleW(null), 0);

        if (Hwnd == 0)
            throw new InvalidOperationException("Failed to create GlassNotificationToast.");

        _target = CompositionInterop.CreateDesktopWindowTarget(_compositor, Hwnd, isTopmost: true);
        _rootVisual = _compositor.CreateContainerVisual();
        _rootVisual.Size = new Vector2(winW, winH);
        _target.Root = _rootVisual;

        _card = new LiquidGlassCapsule(_compositor, _d2d, glassBrush, theme)
        {
            TintOpacityMultiplier = 0.26f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadDip, PadDip, CardW, CardH, 18f, _dpiScale, animatePosition: false);

        Redraw();
        _card.PlayEntranceAnimation();

        // Gentle native Windows notification chime
        MessageBeep(0x00000040); // MB_ICONASTERISK

        HostWin32.SetTimer(Hwnd, AutoCloseTimerId, 1000, 0);
    }

    private static IDWriteTextFormat MakeFmt(IDWriteFactory dw, string font, FontWeight w, float size)
    {
        var f = dw.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        return f;
    }

    private void Redraw()
    {
        if (_disposed) return;

        DateTime now = DateTime.Now;
        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.96f, 0.97f, 0.99f, 0.96f) : new Color4(0.08f, 0.09f, 0.12f, 0.92f);
        var secondary = dark ? new Color4(0.76f, 0.80f, 0.88f, 0.66f) : new Color4(0.22f, 0.25f, 0.30f, 0.62f);
        var macBlue = new Color4(0.04f, 0.52f, 1.00f, 1f);
        var amber = new Color4(0.98f, 0.68f, 0.16f, 1f);
        var evAccent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_ev.AccentColorHex));

        _card.Redraw((dc, w, h) =>
        {
            // Crystal-clear Liquid Glass wash with whisper-warm amber top tint for attention
            Color4 frostWash = dark
                ? new Color4(0.08f, 0.10f, 0.16f, 0.08f)
                : new Color4(0.98f, 0.99f, 1.00f, 0.22f);
            using (var bg = dc.CreateSolidColorBrush(frostWash))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 17.5f, 17.5f), bg);

            // 1. Left macOS Calendar Icon Badge (44x44)
            var badgeRect = new RectangleF(14f, (h - 46f) * 0.5f, 46f, 46f);
            using (var bBg = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.09f) : new Color4(1f, 1f, 1f, 0.64f)))
            using (var bRim = dc.CreateSolidColorBrush(dark ? new Color4(1f, 1f, 1f, 0.15f) : new Color4(0f, 0f, 0f, 0.08f)))
            {
                var brr = new RoundedRectangle(badgeRect, 11f, 11f);
                dc.FillRoundedRectangle(brr, bBg);
                dc.DrawRoundedRectangle(brr, bRim, 0.8f);
            }

            // Colored top header bar on mini calendar badge
            using (var topBar = dc.CreateSolidColorBrush(new Color4(evAccent.R, evAccent.G, evAccent.B, 0.92f)))
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(badgeRect.X + 4f, badgeRect.Y + 4f, badgeRect.Width - 8f, 13f), 5f, 5f), topBar);

            var fr = CultureInfo.GetCultureInfo("fr-FR");
            string shortDay = _ev.StartLocal.ToString("ddd", fr).TrimEnd('.').ToUpperInvariant();
            string dayNum = _ev.StartLocal.ToString("dd", fr);

            using var whiteBrush = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.98f));
            using var pBrush = dc.CreateSolidColorBrush(primary);
            using var sBrush = dc.CreateSolidColorBrush(secondary);

            _badgeMonthFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(shortDay, _badgeMonthFont, new Vortice.Mathematics.Rect(badgeRect.X, badgeRect.Y + 4f, badgeRect.Width, 13f), whiteBrush);

            _badgeDayFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(dayNum, _badgeDayFont, new Vortice.Mathematics.Rect(badgeRect.X, badgeRect.Y + 18f, badgeRect.Width, 24f), pBrush);

            // 2. Notification Eyebrow ("DANS 15 MIN · AGENDA"), Event Title, Time Range
            float tx = badgeRect.Right + 12f;
            float tw = w - tx - (_hasJoin ? 94f : 34f);

            int minsLeft = Math.Max(0, (int)Math.Ceiling((_ev.StartLocal - now).TotalMinutes));
            string eyebrow = minsLeft <= 0
                ? $"MAINTENANT · {_ev.CalendarName.ToUpperInvariant()}"
                : $"DANS {minsLeft} MIN · {_ev.CalendarName.ToUpperInvariant()}";

            using (var dotB = dc.CreateSolidColorBrush(amber))
                dc.FillEllipse(new Ellipse(new Vector2(tx + 3.5f, 22f), 3.2f, 3.2f), dotB);

            using (var eyeBrush = dc.CreateSolidColorBrush(amber))
            {
                _eyebrowFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(Truncate(eyebrow, 30), _eyebrowFont, new Vortice.Mathematics.Rect(tx + 11f, 14f, w - tx - 46f, 16f), eyeBrush);
            }

            _titleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(Truncate(_ev.Title, _hasJoin ? 22 : 30), _titleFont, new Vortice.Mathematics.Rect(tx, 34f, tw, 20f), pBrush);

            _subFont.TextAlignment = TextAlignment.Leading;
            string sub = $"{_ev.FormatTimeRange()}{(!string.IsNullOrWhiteSpace(_ev.Location) ? $" · {_ev.Location}" : "")}";
            dc.DrawText(Truncate(sub, _hasJoin ? 26 : 36), _subFont, new Vortice.Mathematics.Rect(tx, 56f, tw, 17f), sBrush);

            // 3. Optional 1-click "Rejoindre" button for Google Meet / Zoom / Teams links
            if (_hasJoin)
            {
                using var jBg = dc.CreateSolidColorBrush(new Color4(macBlue.R, macBlue.G, macBlue.B, _joinHovered ? 0.96f : 0.84f));
                dc.FillRoundedRectangle(new RoundedRectangle(_joinRect, 7.5f, 7.5f), jBg);
                _btnFont.TextAlignment = TextAlignment.Center;
                dc.DrawText("Rejoindre", _btnFont,
                    new Vortice.Mathematics.Rect(_joinRect.X, _joinRect.Y, _joinRect.Width, _joinRect.Height), whiteBrush);
            }

            // 4. Subtle top-right close '×' button
            if (_isHovered || _closeHovered)
            {
                using var cBg = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, _closeHovered ? 0.22f : 0.11f)
                    : new Color4(0f, 0f, 0f, _closeHovered ? 0.16f : 0.08f));
                dc.FillEllipse(new Ellipse(new Vector2(_closeRect.X + 10f, _closeRect.Y + 10f), 9.5f, 9.5f), cBg);

                var xBrush = _closeHovered ? pBrush : sBrush;
                dc.DrawLine(new Vector2(_closeRect.X + 6.8f, _closeRect.Y + 6.8f), new Vector2(_closeRect.X + 13.2f, _closeRect.Y + 13.2f), xBrush, 1.4f);
                dc.DrawLine(new Vector2(_closeRect.X + 13.2f, _closeRect.Y + 6.8f), new Vector2(_closeRect.X + 6.8f, _closeRect.Y + 13.2f), xBrush, 1.4f);
            }
        });
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_MOUSEACTIVATE:
                return HostWin32.MA_NOACTIVATE;

            case HostWin32.WM_TIMER when (nuint)wParam == AutoCloseTimerId:
                if (!_isHovered)
                {
                    _secondsElapsed++;
                    if (_secondsElapsed >= 14)
                    {
                        Close();
                        return 0;
                    }
                }
                Redraw();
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
                _isHovered = false;
                _closeHovered = false;
                _joinHovered = false;
                Redraw();
                return 0;

            case HostWin32.WM_LBUTTONUP:
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                if (_closeHovered)
                {
                    Close();
                    return 0;
                }
                string url = !string.IsNullOrWhiteSpace(_ev.MeetingUrl) ? _ev.MeetingUrl : "https://calendar.google.com";
                Close();
                ShellActions.OpenSettingsUri(url);
                return 0;

            case HostWin32.WM_RBUTTONUP:
                Close();
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float lx = clientX / _dpiScale - PadDip;
        float ly = clientY / _dpiScale - PadDip;

        bool inside = lx >= 0 && lx <= CardW && ly >= 0 && ly <= CardH;
        bool closeH = _closeRect.Contains(lx, ly);
        bool joinH = _hasJoin && _joinRect.Contains(lx, ly);

        if (inside != _isHovered || closeH != _closeHovered || joinH != _joinHovered)
        {
            _isHovered = inside;
            _closeHovered = closeH;
            _joinHovered = joinH;
            Redraw();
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
        HostWin32.KillTimer(Hwnd, AutoCloseTimerId);
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _badgeMonthFont.Dispose();
        _badgeDayFont.Dispose();
        _eyebrowFont.Dispose();
        _titleFont.Dispose();
        _subFont.Dispose();
        _btnFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint uType);
}
