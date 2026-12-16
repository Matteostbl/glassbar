using System.Drawing;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using GlassBar.Core.DesignSystem;
using GlassBar.Core.Models;
using GlassBar.Rendering;
using GlassBar.Shell;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Windows.Graphics.DirectX;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinSize = Windows.Foundation.Size;

namespace GlassBar.Host;

/// <summary>
/// Authentic macOS Sequoia Liquid Glass Notification Banner (top-right of primary monitor).
/// Features:
/// - Slide-in from right edge + spring settle & smooth slide-out dismissal
/// - Signature macOS floating top-left circular '×' close button revealed on hover
/// - macOS Calendar / App squircle icon, crisp 3-line hierarchy, relative timestamp ("maintenant")
/// - Accent-colored action pill ("Rejoindre" / "Ouvrir") & custom procedural macOS sound
/// - WS_EX_NOACTIVATE so it never steals keyboard focus or interrupts games/typing
/// </summary>
internal sealed class GlassNotificationToast : IDisposable
{
    private const float PadLeftDip = 36f;
    private const float PadRightDip = 36f;
    private const float PadTopDip = 14f;
    private const float PadBottomDip = 48f; // Generous bottom room so DropShadow (offset 10 + blur 30) NEVER clips!
    private const float CardW = 362f;
    private const float CardH = 86f;
    private const float CornerRadius = 16f;
    private const float StackGapDip = 10f;
    private const float CloseBtnSizeDip = 22f;
    private const int AutoDismissSeconds = 9;

    private const nuint AutoCloseTimerId = 4001;
    private const nuint ExitDisposeTimerId = 4002;

    private readonly MonitorDescriptor _monitor;
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;
    private GlassTheme _theme;
    private readonly float _dpiScale;
    private GlassNotificationItem _item;
    private readonly Action<GlassNotificationToast> _onClosed;
    private readonly Action<GlassNotificationItem>? _onActivated;

    private readonly DesktopWindowTarget _target;
    private readonly ContainerVisual _rootVisual;
    private readonly LiquidGlassCapsule _card;

    // Floating macOS top-left close badge (overlaps top-left corner of the banner on hover)
    private readonly SpriteVisual _closeBadgeVisual;
    private readonly CompositionDrawingSurface _closeBadgeSurface;
    private readonly CompositionSurfaceBrush _closeBadgeBrush;

    private readonly RectangleF _closeHitRect; // in window-local DIP
    private readonly RectangleF _actionRect;   // in card-local DIP
    private bool _hasPersistentAction;
    private bool _hasHoverAction;

    private int _stackIndex;
    private bool _isHovered;
    private bool _closeHovered;
    private bool _actionHovered;
    private bool _trackingLeave;
    private int _secondsElapsed;
    private bool _isClosing;
    private bool _disposed;

    private readonly IDWriteTextFormat _badgeMonthFont;
    private readonly IDWriteTextFormat _badgeDayFont;
    private readonly IDWriteTextFormat _titleFont;
    private readonly IDWriteTextFormat _subFont;
    private readonly IDWriteTextFormat _bodyFont;
    private readonly IDWriteTextFormat _timeFont;
    private readonly IDWriteTextFormat _btnFont;

    public nint Hwnd { get; }
    public GlassNotificationItem Item => _item;

    public GlassNotificationToast(
        string windowClassName,
        MonitorDescriptor monitor,
        int stackIndex,
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush glassBrush,
        GlassTheme theme,
        GlassNotificationItem item,
        string soundId,
        float soundVolume,
        bool playSound,
        Action<GlassNotificationToast> onClosed,
        Action<GlassNotificationItem>? onActivated = null)
    {
        _monitor = monitor;
        _stackIndex = Math.Max(0, stackIndex);
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;
        _dpiScale = monitor.ScaleFactor;
        _item = item;
        _onClosed = onClosed;
        _onActivated = onActivated;

        UpdateActionFlags(item);

        string font = theme.Typography.FontFamily;
        _badgeMonthFont = MakeFmt(d2d, font, FontWeight.Bold, 8.6f, trim: false);
        _badgeDayFont = MakeFmt(d2d, font, FontWeight.Bold, 17.5f, trim: false);
        _titleFont = MakeFmt(d2d, font, FontWeight.SemiBold, 13.4f, trim: true);
        _subFont = MakeFmt(d2d, font, FontWeight.Medium, 11.6f, trim: true);
        _bodyFont = MakeFmt(d2d, font, FontWeight.Normal, 11.1f, trim: true);
        _timeFont = MakeFmt(d2d, font, FontWeight.Normal, 10.6f, trim: false);
        _btnFont = MakeFmt(d2d, font, FontWeight.SemiBold, 11.0f, trim: false);

        // macOS floating '×' circle overlaps the top-left corner of the banner by 6 DIP
        _closeHitRect = new RectangleF(PadLeftDip - 7f, PadTopDip - 7f, CloseBtnSizeDip, CloseBtnSizeDip);
        _actionRect = new RectangleF(CardW - 86f, (CardH - 26f) * 0.5f, 74f, 26f);

        var (winX, winY, winW, winH) = ComputeWindowRectPx(_stackIndex);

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
            TintOpacityMultiplier = 0.22f,
            UseFrostedStyle = true
        };
        _card.ApplyTheme(theme);
        _rootVisual.Children.InsertAtTop(_card.RootVisual);
        _card.SetBounds(PadLeftDip, PadTopDip, CardW, CardH, CornerRadius, _dpiScale, animatePosition: false);

        // Create floating top-left '×' badge visual above the glass card
        int closePx = Math.Max(1, (int)MathF.Ceiling(CloseBtnSizeDip * _dpiScale));
        _closeBadgeSurface = _d2d.GraphicsDevice.CreateDrawingSurface(
            new WinSize(closePx, closePx),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);
        _closeBadgeBrush = _compositor.CreateSurfaceBrush(_closeBadgeSurface);
        _closeBadgeBrush.Stretch = CompositionStretch.Fill;

        _closeBadgeVisual = _compositor.CreateSpriteVisual();
        _closeBadgeVisual.Brush = _closeBadgeBrush;
        _closeBadgeVisual.Size = new Vector2(closePx, closePx);
        _closeBadgeVisual.CenterPoint = new Vector3(closePx * 0.5f, closePx * 0.5f, 0f);
        _closeBadgeVisual.Offset = new Vector3(
            MathF.Round(_closeHitRect.X * _dpiScale),
            MathF.Round(_closeHitRect.Y * _dpiScale), 0f);
        _closeBadgeVisual.Opacity = 0f;
        _closeBadgeVisual.Scale = new Vector3(0.76f, 0.76f, 1f);
        _rootVisual.Children.InsertAtTop(_closeBadgeVisual);

        Redraw();
        RedrawCloseBadge();
        _card.PlaySlideFromRightEntranceAnimation(48f);

        if (playSound)
            MacNotificationSound.Play(soundId, soundVolume);

        HostWin32.SetTimer(Hwnd, AutoCloseTimerId, 1000, 0);
    }

    private (int x, int y, int w, int h) ComputeWindowRectPx(int stackIndex)
    {
        int winW = (int)MathF.Ceiling((CardW + PadLeftDip + PadRightDip) * _dpiScale);
        int winH = (int)MathF.Ceiling((CardH + PadTopDip + PadBottomDip) * _dpiScale);
        int marginRightPx = (int)MathF.Round(16f * _dpiScale);
        int marginTopPx = (int)MathF.Round(16f * _dpiScale);
        int padRightPx = (int)MathF.Round(PadRightDip * _dpiScale);
        int padTopPx = (int)MathF.Round(PadTopDip * _dpiScale);
        int stackOffsetPx = (int)MathF.Round(stackIndex * (CardH + StackGapDip) * _dpiScale);

        int winX = _monitor.WorkArea.Right - winW + padRightPx - marginRightPx;
        int winY = _monitor.WorkArea.Top + Math.Max(0, marginTopPx - padTopPx) + stackOffsetPx;
        return (winX, winY, winW, winH);
    }

    public void UpdateStackIndex(int newIndex)
    {
        if (_disposed || _isClosing || newIndex == _stackIndex) return;
        _stackIndex = Math.Max(0, newIndex);
        var (winX, winY, winW, winH) = ComputeWindowRectPx(_stackIndex);
        HostWin32.SetWindowPos(Hwnd, HostWin32.HWND_TOPMOST, winX, winY, winW, winH,
            HostWin32.SWP_NOACTIVATE | HostWin32.SWP_SHOWWINDOW);
    }

    private void UpdateActionFlags(GlassNotificationItem item)
    {
        _hasPersistentAction = item.Kind == GlassNotificationKind.Calendar &&
                               !string.IsNullOrWhiteSpace(item.CalendarEvent?.MeetingUrl);
        _hasHoverAction = !_hasPersistentAction &&
                          (!string.IsNullOrWhiteSpace(item.ActionLabel) &&
                           (!string.IsNullOrWhiteSpace(item.ActionUrl) || item.TargetHwnd != 0 || item.OnActivate is not null));
    }

    /// <summary>
    /// Updates an already-visible banner in place (e.g. Discord 1 -> 2 -> 3 unread messages)
    /// without creating a duplicate toast or playing an extra chime.
    /// </summary>
    public void UpdateItem(GlassNotificationItem updated)
    {
        if (_disposed || _isClosing) return;
        _item = updated;
        UpdateActionFlags(updated);
        _secondsElapsed = 0;
        _card.PlaySoftMorphPulse();
        Redraw();
    }

    public void UpdateTheme(GlassTheme theme, CompositionBrush glassBrush)
    {
        if (_disposed) return;
        _theme = theme;
        _card.UpdateGlassBrush(glassBrush);
        _card.ApplyTheme(theme);
        Redraw();
        RedrawCloseBadge();
    }

    private static IDWriteTextFormat MakeFmt(Direct2DContext dw, string font, FontWeight w, float size, bool trim = false)
    {
        var f = dw.CreateTextFormat(font, w, FontStyle.Normal, FontStretch.Normal, size);
        f.ParagraphAlignment = ParagraphAlignment.Center;
        f.WordWrapping = WordWrapping.NoWrap;
        if (trim)
        {
            using var ellipsis = dw.DWriteFactory.CreateEllipsisTrimmingSign(f);
            f.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, ellipsis);
        }
        return f;
    }

    private void AnimateCloseBadge(bool visible)
    {
        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));

        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, visible ? 1f : 0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(visible ? 135 : 110);
        _closeBadgeVisual.StartAnimation(nameof(Visual.Opacity), fade);

        var scaleSpring = _compositor.CreateSpringVector3Animation();
        scaleSpring.FinalValue = visible ? Vector3.One : new Vector3(0.76f, 0.76f, 1f);
        scaleSpring.DampingRatio = 0.78f;
        scaleSpring.Period = TimeSpan.FromMilliseconds(42);
        _closeBadgeVisual.StartAnimation(nameof(Visual.Scale), scaleSpring);
    }

    private void RedrawCloseBadge()
    {
        if (_disposed) return;
        bool dark = _theme.IsDark;

        nint dcPtr = CompositionInterop.BeginDraw(_closeBadgeSurface, out var offset);
        try
        {
            using var dc = new ID2D1DeviceContext(dcPtr);
            dc.AntialiasMode = AntialiasMode.PerPrimitive;
            dc.Transform =
                Matrix3x2.CreateScale(_dpiScale, _dpiScale) *
                Matrix3x2.CreateTranslation(offset.X, offset.Y);
            dc.Clear(new Color4(0, 0, 0, 0));

            float cx = CloseBtnSizeDip * 0.5f;
            float cy = CloseBtnSizeDip * 0.5f;
            float r = CloseBtnSizeDip * 0.5f - 1.2f;

            // Soft drop ring underneath
            using (var shadow = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.42f : 0.20f)))
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy + 0.8f), r, r), shadow);

            Color4 fill = dark
                ? (_closeHovered ? new Color4(0.32f, 0.34f, 0.40f, 0.96f) : new Color4(0.20f, 0.22f, 0.27f, 0.94f))
                : (_closeHovered ? new Color4(0.88f, 0.90f, 0.94f, 0.98f) : new Color4(0.95f, 0.96f, 0.98f, 0.96f));
            Color4 rim = dark
                ? new Color4(1f, 1f, 1f, _closeHovered ? 0.34f : 0.22f)
                : new Color4(0f, 0f, 0f, _closeHovered ? 0.18f : 0.12f);
            Color4 xCol = dark
                ? new Color4(1f, 1f, 1f, _closeHovered ? 0.98f : 0.78f)
                : new Color4(0.12f, 0.13f, 0.16f, _closeHovered ? 0.95f : 0.70f);

            using (var bg = dc.CreateSolidColorBrush(fill))
                dc.FillEllipse(new Ellipse(new Vector2(cx, cy), r, r), bg);
            using (var border = dc.CreateSolidColorBrush(rim))
                dc.DrawEllipse(new Ellipse(new Vector2(cx, cy), r, r), border, 0.9f);

            using var xb = dc.CreateSolidColorBrush(xCol);
            const float arm = 3.2f;
            dc.DrawLine(new Vector2(cx - arm, cy - arm), new Vector2(cx + arm, cy + arm), xb, 1.45f);
            dc.DrawLine(new Vector2(cx + arm, cy - arm), new Vector2(cx - arm, cy + arm), xb, 1.45f);
        }
        finally
        {
            CompositionInterop.EndDraw(_closeBadgeSurface);
        }
    }

    private void Redraw()
    {
        if (_disposed) return;

        DateTime now = DateTime.Now;
        bool dark = _theme.IsDark;
        var primary = dark ? new Color4(0.97f, 0.98f, 1.00f, 0.97f) : new Color4(0.07f, 0.08f, 0.11f, 0.94f);
        var subtitleCol = dark ? new Color4(0.90f, 0.92f, 0.96f, 0.84f) : new Color4(0.12f, 0.14f, 0.18f, 0.82f);
        var bodyCol = dark ? new Color4(0.76f, 0.80f, 0.88f, 0.68f) : new Color4(0.24f, 0.27f, 0.33f, 0.68f);
        var timeCol = dark ? new Color4(0.72f, 0.76f, 0.84f, 0.58f) : new Color4(0.26f, 0.29f, 0.36f, 0.58f);
        var accent = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Typography.AccentColor));
        var onAccent = (0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B) > 0.62f
            ? new Color4(0.08f, 0.09f, 0.12f, 0.96f)
            : new Color4(1f, 1f, 1f, 0.98f);

        bool showActionBtn = _hasPersistentAction || (_hasHoverAction && _isHovered);

        _card.Redraw((dc, w, h) =>
        {
            // Subtle hover brighten glaze across the card (authentic macOS hover feedback)
            if (_isHovered)
            {
                using var hoverWash = dc.CreateSolidColorBrush(dark
                    ? new Color4(1f, 1f, 1f, 0.045f)
                    : new Color4(1f, 1f, 1f, 0.22f));
                dc.FillRoundedRectangle(new RoundedRectangle(new RectangleF(0f, 0f, w, h), CornerRadius, CornerRadius), hoverWash);
            }

            // 1. Left macOS App / Calendar Squircle Icon (44×44)
            var iconRect = new RectangleF(14f, (h - 44f) * 0.5f, 44f, 44f);
            DrawNotificationIcon(dc, iconRect, dark, accent);

            // 2. Right Text Column
            float tx = iconRect.Right + 12f;
            float rightReserve = showActionBtn ? 96f : 14f;
            float maxTextW = MathF.Max(80f, w - tx - rightReserve);

            using var pBrush = dc.CreateSolidColorBrush(primary);
            using var subBrush = dc.CreateSolidColorBrush(subtitleCol);
            using var bodyBrush = dc.CreateSolidColorBrush(bodyCol);
            using var timeBrush = dc.CreateSolidColorBrush(timeCol);

            bool hasThreeLines = !string.IsNullOrWhiteSpace(_item.Subtitle) && !string.IsNullOrWhiteSpace(_item.Body);

            // Top row: Title + relative timestamp (hidden when action button overlaps on hover)
            string relTime = _item.FormatRelativeTime(now);
            float timeW = showActionBtn ? 0f : 68f;
            float titleW = MathF.Max(70f, w - tx - (showActionBtn ? 96f : timeW + 16f));

            float titleY = hasThreeLines ? 13f : 20f;
            _titleFont.TextAlignment = TextAlignment.Leading;
            dc.DrawText(_item.Title, _titleFont,
                new Vortice.Mathematics.Rect(tx, titleY, titleW, 19f), pBrush, DrawTextOptions.Clip);

            if (!showActionBtn)
            {
                _timeFont.TextAlignment = TextAlignment.Trailing;
                dc.DrawText(relTime, _timeFont,
                    new Vortice.Mathematics.Rect(w - timeW - 14f, titleY + 1f, timeW, 17f), timeBrush);
            }

            if (hasThreeLines)
            {
                _subFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(_item.Subtitle, _subFont,
                    new Vortice.Mathematics.Rect(tx, 34f, maxTextW, 17f), subBrush, DrawTextOptions.Clip);

                _bodyFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(_item.Body, _bodyFont,
                    new Vortice.Mathematics.Rect(tx, 52f, maxTextW, 17f), bodyBrush, DrawTextOptions.Clip);
            }
            else
            {
                string line2 = !string.IsNullOrWhiteSpace(_item.Body) ? _item.Body : _item.Subtitle;
                _bodyFont.TextAlignment = TextAlignment.Leading;
                dc.DrawText(line2, _bodyFont,
                    new Vortice.Mathematics.Rect(tx, 43f, maxTextW, 18f), bodyBrush, DrawTextOptions.Clip);
            }

            // 3. Action Pill ("Rejoindre" or hover "Ouvrir")
            if (showActionBtn && !string.IsNullOrWhiteSpace(_item.ActionLabel))
            {
                Color4 btnBg = _hasPersistentAction
                    ? new Color4(accent.R, accent.G, accent.B, _actionHovered ? 1.0f : 0.88f)
                    : (dark
                        ? new Color4(1f, 1f, 1f, _actionHovered ? 0.22f : 0.13f)
                        : new Color4(0f, 0f, 0f, _actionHovered ? 0.14f : 0.08f));
                Color4 btnFg = _hasPersistentAction ? onAccent : primary;

                using var bBg = dc.CreateSolidColorBrush(btnBg);
                using var bFg = dc.CreateSolidColorBrush(btnFg);
                dc.FillRoundedRectangle(new RoundedRectangle(_actionRect, 9f, 9f), bBg);

                _btnFont.TextAlignment = TextAlignment.Center;
                dc.DrawText(_item.ActionLabel, _btnFont,
                    new Vortice.Mathematics.Rect(_actionRect.X, _actionRect.Y, _actionRect.Width, _actionRect.Height), bFg);
            }
        });
    }

    private void DrawNotificationIcon(ID2D1DeviceContext dc, RectangleF r, bool dark, Color4 themeAccent)
    {
        float rad = 11.5f;

        if (_item.Kind == GlassNotificationKind.Calendar && _item.CalendarEvent is not null)
        {
            // Authentic macOS Calendar app icon: crisp white page + red/accent header band + bold day number
            var headerCol = Direct2DContext.ToColor4(RgbaColor.ParseHex(_item.AccentColorHex));
            if (headerCol.R < 0.15f && headerCol.G < 0.15f && headerCol.B < 0.15f)
                headerCol = new Color4(1.00f, 0.27f, 0.23f, 1f); // macOS Calendar red

            using (var pageBg = dc.CreateSolidColorBrush(new Color4(0.97f, 0.98f, 0.99f, 0.98f)))
            using (var rim = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.22f : 0.10f)))
            {
                var rr = new RoundedRectangle(r, rad, rad);
                dc.FillRoundedRectangle(rr, pageBg);
                dc.DrawRoundedRectangle(rr, rim, 0.8f);
            }

            // Rounded top header band clipped to icon squircle
            using (var hdrBrush = dc.CreateSolidColorBrush(headerCol))
            {
                var topBand = new RectangleF(r.X + 1.5f, r.Y + 1.5f, r.Width - 3f, 14f);
                dc.FillRoundedRectangle(new RoundedRectangle(topBand, 9f, 9f), hdrBrush);
                dc.FillRectangle(new Vortice.RawRectF(topBand.X, topBand.Y + 7f, topBand.Right, topBand.Bottom), hdrBrush);
            }

            var fr = CultureInfo.GetCultureInfo("fr-FR");
            string shortDay = _item.CalendarEvent.StartLocal.ToString("ddd", fr).TrimEnd('.').ToUpperInvariant();
            string dayNum = _item.CalendarEvent.StartLocal.ToString("dd", fr);

            using var white = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.99f));
            using var ink = dc.CreateSolidColorBrush(new Color4(0.10f, 0.11f, 0.14f, 0.96f));

            _badgeMonthFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(shortDay, _badgeMonthFont, new Vortice.Mathematics.Rect(r.X, r.Y + 2f, r.Width, 13f), white);

            _badgeDayFont.TextAlignment = TextAlignment.Center;
            dc.DrawText(dayNum, _badgeDayFont, new Vortice.Mathematics.Rect(r.X, r.Y + 16f, r.Width, 26f), ink);
            return;
        }

        // App notification with real Windows HICON inside clean macOS squircle tile (no double grey box!)
        if (_item.AppIconHandle != 0)
        {
            using var bmp = _d2d.CreateBitmapFromHIcon(dc, _item.AppIconHandle);
            if (bmp is not null)
            {
                var analysis = _d2d.AnalyzeHIcon(_item.AppIconHandle);
                bool isDiscord = _item.AppName.Contains("Discord", StringComparison.OrdinalIgnoreCase);
                bool isSteam = _item.AppName.Contains("Steam", StringComparison.OrdinalIgnoreCase);
                bool isSpotify = _item.AppName.Contains("Spotify", StringComparison.OrdinalIgnoreCase);

                Color4 tileBg;
                if (isDiscord)
                    tileBg = new Color4(88f / 255f, 101f / 255f, 242f / 255f, 1f);
                else if (isSteam)
                    tileBg = new Color4(0.11f, 0.23f, 0.39f, 1f);
                else if (isSpotify)
                    tileBg = new Color4(0.09f, 0.10f, 0.12f, 1f);
                else if (analysis.IsAlreadySquareTile && analysis.HasBorderColor)
                    tileBg = analysis.BorderColor;
                else if (analysis.AverageLuminance >= 0.84f)
                    tileBg = new Color4(0.14f, 0.15f, 0.18f, 1f);
                else
                    tileBg = new Color4(0.98f, 0.98f, 0.99f, 1f); // Clean macOS pure-white squircle (Slack, Brave, etc.)

                using (var bg = dc.CreateSolidColorBrush(tileBg))
                using (var rim = dc.CreateSolidColorBrush(new Color4(0f, 0f, 0f, dark ? 0.22f : 0.08f)))
                {
                    var rr = new RoundedRectangle(r, rad, rad);
                    dc.FillRoundedRectangle(rr, bg);
                    dc.DrawRoundedRectangle(rr, rim, 0.75f);
                }

                float inset = (analysis.IsAlreadySquareTile && !isDiscord) ? 2.0f : 5.5f;
                dc.DrawBitmap(bmp,
                    new Vortice.RawRectF(r.X + inset, r.Y + inset, r.Right - inset, r.Bottom - inset),
                    1f, InterpolationMode.HighQualityCubic, null, null);

                // Subtle macOS red unread counter badge on top-right corner of the app icon
                if (_item.UnreadCount > 0)
                {
                    string badgeTxt = _item.UnreadCount > 99 ? "99+" : _item.UnreadCount.ToString(CultureInfo.InvariantCulture);
                    float bw = badgeTxt.Length > 1 ? 20f : 16f;
                    const float bh = 16f;
                    var badgeR = new RectangleF(r.Right - bw * 0.65f, r.Y - bh * 0.30f, bw, bh);
                    using var redB = dc.CreateSolidColorBrush(new Color4(1.00f, 0.27f, 0.23f, 1f));
                    using var wB = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 0.99f));
                    dc.FillRoundedRectangle(new RoundedRectangle(badgeR, bh * 0.5f, bh * 0.5f), redB);
                    _badgeMonthFont.TextAlignment = TextAlignment.Center;
                    dc.DrawText(badgeTxt, _badgeMonthFont, new Vortice.Mathematics.Rect(badgeR.X, badgeR.Y, badgeR.Width, badgeR.Height), wB);
                }
                return;
            }
        }

        // System / GlassBar notification squircle (tinted with active accent color)
        using (var bg = dc.CreateSolidColorBrush(new Color4(themeAccent.R, themeAccent.G, themeAccent.B, 0.92f)))
            dc.FillRoundedRectangle(new RoundedRectangle(r, rad, rad), bg);

        float cx = r.X + r.Width * 0.5f;
        float cy = r.Y + r.Height * 0.5f;
        var fgCol = (0.299f * themeAccent.R + 0.587f * themeAccent.G + 0.114f * themeAccent.B) > 0.62f
            ? new Color4(0.08f, 0.09f, 0.12f, 0.95f)
            : new Color4(1f, 1f, 1f, 0.98f);
        using var fg = dc.CreateSolidColorBrush(fgCol);
        _d2d.DrawBellIcon(dc, cx, cy, 19f, fg, strokeWidth: 1.6f, fillBrush: fg);
    }

    public nint HandleMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case HostWin32.WM_MOUSEACTIVATE:
                return HostWin32.MA_NOACTIVATE;

            case HostWin32.WM_TIMER when (nuint)wParam == AutoCloseTimerId:
                if (!_isHovered && !_isClosing)
                {
                    _secondsElapsed++;
                    if (_secondsElapsed >= AutoDismissSeconds)
                    {
                        BeginSmoothClose();
                        return 0;
                    }
                }
                if (!_isClosing)
                    Redraw();
                return 0;

            case HostWin32.WM_TIMER when (nuint)wParam == ExitDisposeTimerId:
                CloseImmediate();
                return 0;

            case HostWin32.WM_MOUSEMOVE:
                if (_isClosing) return 0;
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
                if (_isHovered || _closeHovered || _actionHovered)
                {
                    _isHovered = false;
                    _closeHovered = false;
                    _actionHovered = false;
                    AnimateCloseBadge(false);
                    Redraw();
                    RedrawCloseBadge();
                }
                return 0;

            case HostWin32.WM_LBUTTONUP:
                if (_isClosing) return 0;
                UpdateHover((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                if (_closeHovered)
                {
                    BeginSmoothClose();
                    return 0;
                }

                // Activate the notification target (focus app, open meeting/url, or run callback)
                var activatedItem = _item;
                var onActivate = _item.OnActivate;
                nint targetHwnd = _item.TargetHwnd;
                string? url = _item.ActionUrl;
                CloseImmediate();
                _onActivated?.Invoke(activatedItem);

                if (onActivate is not null)
                    onActivate();
                else if (targetHwnd != 0)
                    WindowTracker.ActivateOrToggleMinimize(targetHwnd);
                else if (!string.IsNullOrWhiteSpace(url))
                    ShellActions.OpenSettingsUri(url);
                return 0;

            case HostWin32.WM_RBUTTONUP:
                BeginSmoothClose();
                return 0;
        }

        return HostWin32.DefWindowProcW(Hwnd, msg, wParam, lParam);
    }

    private void UpdateHover(int clientX, int clientY)
    {
        float wx = clientX / _dpiScale;
        float wy = clientY / _dpiScale;
        float lx = wx - PadLeftDip;
        float ly = wy - PadTopDip;

        bool closeH = _closeHitRect.Contains(wx, wy);
        bool inside = closeH || (lx >= 0f && lx <= CardW && ly >= 0f && ly <= CardH);
        bool showAction = _hasPersistentAction || (_hasHoverAction && inside);
        bool actionH = showAction && _actionRect.Contains(lx, ly);

        bool wasHovered = _isHovered;
        bool closeChanged = closeH != _closeHovered;

        if (inside != _isHovered || closeChanged || actionH != _actionHovered)
        {
            _isHovered = inside;
            _closeHovered = closeH;
            _actionHovered = actionH;
            if (inside != wasHovered)
                AnimateCloseBadge(inside);
            if (closeChanged || inside != wasHovered)
                RedrawCloseBadge();
            Redraw();
        }
    }

    public void BeginSmoothClose()
    {
        if (_disposed || _isClosing) return;
        _isClosing = true;
        HostWin32.KillTimer(Hwnd, AutoCloseTimerId);
        AnimateCloseBadge(false);
        _card.PlaySlideToRightExitAnimation(42f, 155);
        HostWin32.SetTimer(Hwnd, ExitDisposeTimerId, 165, 0);
    }

    public void CloseImmediate()
    {
        if (_disposed) return;
        Dispose();
        _onClosed(this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HostWin32.KillTimer(Hwnd, AutoCloseTimerId);
        HostWin32.KillTimer(Hwnd, ExitDisposeTimerId);
        _closeBadgeVisual.Dispose();
        _closeBadgeBrush.Dispose();
        _closeBadgeSurface.Dispose();
        _card.Dispose();
        _rootVisual.Dispose();
        _target.Dispose();
        _badgeMonthFont.Dispose();
        _badgeDayFont.Dispose();
        _titleFont.Dispose();
        _subFont.Dispose();
        _bodyFont.Dispose();
        _timeFont.Dispose();
        _btnFont.Dispose();
        HostWin32.DestroyWindow(Hwnd);
    }
}
