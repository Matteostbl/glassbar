using System.Numerics;
using GlassBar.Core.DesignSystem;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Windows.Graphics.DirectX;
using Windows.UI.Composition;
using WinSize = Windows.Foundation.Size;
using Rect = System.Drawing.RectangleF;

namespace GlassBar.Rendering;

/// <summary>
/// A single floating Liquid Glass capsule with:
/// - True rounded-pill DropShadow (unclipped, via alpha mask)
/// - Live GPU HostBackdropBrush -> GaussianBlur -> Saturation clipped to rounded rect
/// - Translucent tint layer
/// - Per-Monitor DPI Direct2D overlay: specular glass sheen, luminous directional rim, and custom content
/// - Native GPU Spring animations
/// </summary>
public sealed class LiquidGlassCapsule : IDisposable
{
    private readonly Compositor _compositor;
    private readonly Direct2DContext _d2d;

    public ContainerVisual RootVisual { get; }
    private readonly SpriteVisual _shadowVisual;
    private readonly DropShadow _dropShadow;
    private readonly SpriteVisual _backdropVisual;
    private readonly SpriteVisual _tintVisual;
    private readonly SpriteVisual _overlayVisual;

    private readonly CompositionRoundedRectangleGeometry _clipGeometry;
    private readonly CompositionGeometricClip _geometricClip;
    private readonly CompositionColorBrush _tintBrush;

    private CompositionDrawingSurface? _overlaySurface;
    private CompositionSurfaceBrush? _overlayBrush;
    private CompositionDrawingSurface? _shadowMaskSurface;
    private CompositionSurfaceBrush? _shadowMaskBrush;

    private float _widthDip;
    private float _heightDip;
    private float _cornerRadiusDip;
    private float _dpiScale = 1f;
    private int _overlayCapW;
    private int _overlayCapH;
    private int _shadowMaskW;
    private int _shadowMaskH;
    private float _shadowMaskR;
    private GlassTheme _theme;
    private bool _disposed;

    public float X { get; private set; }
    public float Y { get; private set; }
    public float WidthDip => _widthDip;
    public float HeightDip => _heightDip;
    public float TintOpacityMultiplier { get; set; } = 1.0f;
    public bool UseFrostedStyle { get; set; } = false;

    public LiquidGlassCapsule(
        Compositor compositor,
        Direct2DContext d2d,
        CompositionBrush sharedGlassBrush,
        GlassTheme theme)
    {
        _compositor = compositor;
        _d2d = d2d;
        _theme = theme;

        RootVisual = compositor.CreateContainerVisual();

        _clipGeometry = compositor.CreateRoundedRectangleGeometry();
        _geometricClip = compositor.CreateGeometricClip(_clipGeometry);

        // 1. Soft rounded pill DropShadow
        _dropShadow = compositor.CreateDropShadow();
        _shadowVisual = compositor.CreateSpriteVisual();
        _shadowVisual.Shadow = _dropShadow;
        RootVisual.Children.InsertAtTop(_shadowVisual);

        // 2. Live GPU Liquid Glass backdrop (HostBackdrop -> Blur -> Saturation)
        _backdropVisual = compositor.CreateSpriteVisual();
        _backdropVisual.Brush = sharedGlassBrush;
        _backdropVisual.Clip = _geometricClip;
        RootVisual.Children.InsertAtTop(_backdropVisual);

        // 3. Translucent tint layer
        _tintBrush = compositor.CreateColorBrush();
        _tintVisual = compositor.CreateSpriteVisual();
        _tintVisual.Brush = _tintBrush;
        _tintVisual.Clip = _geometricClip;
        RootVisual.Children.InsertAtTop(_tintVisual);

        // 4. Crisp Direct2D glass sheen, specular rim & foreground content
        _overlayVisual = compositor.CreateSpriteVisual();
        _overlayVisual.Clip = _geometricClip;
        RootVisual.Children.InsertAtTop(_overlayVisual);

        ApplyTheme(theme);
    }

    public void UpdateGlassBrush(CompositionBrush sharedGlassBrush)
    {
        _backdropVisual.Brush = sharedGlassBrush;
    }

    public void ApplyTheme(GlassTheme theme)
    {
        _theme = theme;
        var tint = RgbaColor.ParseHex(theme.Glass.TintColor);
        byte scaledAlpha = (byte)Math.Clamp(MathF.Round(tint.A * TintOpacityMultiplier), 0f, 255f);
        _tintBrush.Color = Windows.UI.Color.FromArgb(scaledAlpha, tint.R, tint.G, tint.B);

        byte shadowAlpha = (byte)Math.Clamp(theme.Glass.ShadowOpacity * 255f, 0f, 255f);
        _dropShadow.Color = Windows.UI.Color.FromArgb(shadowAlpha, 4, 8, 18);
        _dropShadow.BlurRadius = theme.Glass.ShadowBlurRadius;
        _dropShadow.Offset = new Vector3(0f, theme.Glass.ShadowOffsetY, 0f);
    }

    public void SetBounds(
        float xDip,
        float yDip,
        float widthDip,
        float heightDip,
        float cornerRadiusDip,
        float dpiScale,
        bool animatePosition = false,
        bool isLiveLayoutFrame = false)
    {
        widthDip = MathF.Max(16f, widthDip);
        heightDip = MathF.Max(16f, heightDip);
        cornerRadiusDip = MathF.Min(cornerRadiusDip, heightDip * 0.5f);

        bool sizeChanged =
            MathF.Abs(widthDip - _widthDip) > 0.1f ||
            MathF.Abs(heightDip - _heightDip) > 0.1f ||
            MathF.Abs(cornerRadiusDip - _cornerRadiusDip) > 0.1f ||
            MathF.Abs(dpiScale - _dpiScale) > 0.01f;

        X = xDip;
        Y = yDip;
        _widthDip = widthDip;
        _heightDip = heightDip;
        _cornerRadiusDip = cornerRadiusDip;
        _dpiScale = dpiScale;

        // Composition visuals use physical pixels in a PerMonitorV2 Win32 DesktopWindowTarget.
        // During live 144Hz resize frames, keep exact sub-pixel coordinates so left & right edges
        // glide symmetrically with zero 1-pixel rounding vibration!
        float xPx = isLiveLayoutFrame ? xDip * dpiScale : MathF.Round(xDip * dpiScale);
        float yPx = MathF.Round(yDip * dpiScale);
        float wPx = isLiveLayoutFrame ? widthDip * dpiScale : MathF.Round(widthDip * dpiScale);
        float hPx = MathF.Round(heightDip * dpiScale);
        float rPx = cornerRadiusDip * dpiScale;
        int wPxInt = Math.Max(1, (int)MathF.Ceiling(wPx));
        int hPxInt = Math.Max(1, (int)hPx);

        var targetOffset = new Vector3(xPx, yPx, 0f);
        if (!isLiveLayoutFrame && animatePosition && _theme.Motion.SpringPeriodMs > 0)
        {
            var spring = _compositor.CreateSpringVector3Animation();
            spring.FinalValue = targetOffset;
            spring.DampingRatio = 0.78f;
            spring.Period = TimeSpan.FromMilliseconds(45);
            RootVisual.StartAnimation(nameof(Visual.Offset), spring);
        }
        else
        {
            RootVisual.StopAnimation(nameof(Visual.Offset));
            RootVisual.Offset = targetOffset;
        }

        bool needsShadowSync = !isLiveLayoutFrame &&
            (_shadowMaskSurface is null || _shadowMaskW != wPxInt || _shadowMaskH != hPxInt || MathF.Abs(_shadowMaskR - rPx) > 0.5f);

        if (!sizeChanged && !needsShadowSync && _overlaySurface is not null)
            return;

        var sizePx = new Vector2(wPx, hPx);
        RootVisual.Size = sizePx;
        RootVisual.CenterPoint = new Vector3(wPx * 0.5f, hPx * 0.5f, 0f);

        _shadowVisual.Size = sizePx;
        _backdropVisual.Size = sizePx;
        _tintVisual.Size = sizePx;
        _overlayVisual.Size = sizePx;

        _clipGeometry.Size = sizePx;
        _clipGeometry.CornerRadius = new Vector2(rPx, rPx);

        _dropShadow.BlurRadius = _theme.Glass.ShadowBlurRadius * dpiScale;
        _dropShadow.Offset = new Vector3(0f, _theme.Glass.ShadowOffsetY * dpiScale, 0f);

        RecreateSurfaces(wPxInt, hPxInt, rPx, isLiveLayoutFrame);
    }

    public void PlayEntranceAnimation()
    {
        float wPx = _widthDip * _dpiScale;
        float hPx = _heightDip * _dpiScale;
        float yPx = MathF.Round(Y * _dpiScale);
        float liftPx = 15f * _dpiScale;

        // Anchor scale toward the bottom dock edge so popups emerge organically from the Dock!
        // Animate ONLY Offset.Y (never Offset.X) so horizontal layout updates can never be desynced.
        RootVisual.CenterPoint = new Vector3(wPx * 0.5f, hPx * 0.86f, 0f);
        RootVisual.Scale = new Vector3(0.945f, 0.945f, 1f);
        RootVisual.Offset = new Vector3(RootVisual.Offset.X, yPx + liftPx, 0f);
        RootVisual.Opacity = 0f;

        var scaleSpring = _compositor.CreateSpringVector3Animation();
        scaleSpring.FinalValue = Vector3.One;
        scaleSpring.DampingRatio = 0.78f;
        scaleSpring.Period = TimeSpan.FromMilliseconds(54);
        RootVisual.StartAnimation(nameof(Visual.Scale), scaleSpring);

        var offsetYSpring = _compositor.CreateSpringScalarAnimation();
        offsetYSpring.FinalValue = yPx;
        offsetYSpring.DampingRatio = 0.82f;
        offsetYSpring.Period = TimeSpan.FromMilliseconds(56);
        RootVisual.StartAnimation("Offset.Y", offsetYSpring);

        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(185);
        RootVisual.StartAnimation(nameof(Visual.Opacity), fade);
    }

    public void PlaySubmenuEntranceAnimation(bool slideFromLeft = true)
    {
        float wPx = _widthDip * _dpiScale;
        float hPx = _heightDip * _dpiScale;
        float xPx = MathF.Round(X * _dpiScale);
        float yPx = MathF.Round(Y * _dpiScale);
        float shiftPx = (slideFromLeft ? -11f : 11f) * _dpiScale;

        RootVisual.CenterPoint = new Vector3(slideFromLeft ? 0f : wPx, hPx * 0.25f, 0f);
        RootVisual.Scale = new Vector3(0.965f, 0.965f, 1f);
        RootVisual.Offset = new Vector3(xPx + shiftPx, yPx, 0f);
        RootVisual.Opacity = 0f;

        var scaleSpring = _compositor.CreateSpringVector3Animation();
        scaleSpring.FinalValue = Vector3.One;
        scaleSpring.DampingRatio = 0.84f;
        scaleSpring.Period = TimeSpan.FromMilliseconds(46);
        RootVisual.StartAnimation(nameof(Visual.Scale), scaleSpring);

        var offsetSpring = _compositor.CreateSpringVector3Animation();
        offsetSpring.FinalValue = new Vector3(xPx, yPx, 0f);
        offsetSpring.DampingRatio = 0.86f;
        offsetSpring.Period = TimeSpan.FromMilliseconds(48);
        RootVisual.StartAnimation(nameof(Visual.Offset), offsetSpring);

        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(145);
        RootVisual.StartAnimation(nameof(Visual.Opacity), fade);
    }

    public void PlaySlideFromRightEntranceAnimation(float shiftDip = 44f)
    {
        float wPx = _widthDip * _dpiScale;
        float hPx = _heightDip * _dpiScale;
        float xPx = MathF.Round(X * _dpiScale);
        float yPx = MathF.Round(Y * _dpiScale);
        float shiftPx = shiftDip * _dpiScale;

        RootVisual.CenterPoint = new Vector3(wPx * 0.85f, hPx * 0.5f, 0f);
        RootVisual.Scale = new Vector3(0.965f, 0.965f, 1f);
        RootVisual.Offset = new Vector3(xPx + shiftPx, yPx, 0f);
        RootVisual.Opacity = 0f;

        var scaleSpring = _compositor.CreateSpringVector3Animation();
        scaleSpring.FinalValue = Vector3.One;
        scaleSpring.DampingRatio = 0.84f;
        scaleSpring.Period = TimeSpan.FromMilliseconds(48);
        RootVisual.StartAnimation(nameof(Visual.Scale), scaleSpring);

        var offsetXSpring = _compositor.CreateSpringScalarAnimation();
        offsetXSpring.FinalValue = xPx;
        offsetXSpring.DampingRatio = 0.85f;
        offsetXSpring.Period = TimeSpan.FromMilliseconds(50);
        RootVisual.StartAnimation("Offset.X", offsetXSpring);

        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(170);
        RootVisual.StartAnimation(nameof(Visual.Opacity), fade);
    }

    public void PlaySlideToRightExitAnimation(float shiftDip = 36f, int durationMs = 155)
    {
        float xPx = MathF.Round(X * _dpiScale);
        float shiftPx = shiftDip * _dpiScale;
        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.40f, 0f), new Vector2(1f, 1f));

        var slide = _compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(1f, xPx + shiftPx, ease);
        slide.Duration = TimeSpan.FromMilliseconds(durationMs);
        RootVisual.StartAnimation("Offset.X", slide);

        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 0f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(durationMs);
        RootVisual.StartAnimation(nameof(Visual.Opacity), fade);
    }

    public void PlaySoftMorphPulse()
    {
        float wPx = _widthDip * _dpiScale;
        float hPx = _heightDip * _dpiScale;
        RootVisual.CenterPoint = new Vector3(wPx * 0.5f, hPx * 0.88f, 0f);
        RootVisual.Scale = new Vector3(0.986f, 0.976f, 1f);

        var scaleSpring = _compositor.CreateSpringVector3Animation();
        scaleSpring.FinalValue = Vector3.One;
        scaleSpring.DampingRatio = 0.80f;
        scaleSpring.Period = TimeSpan.FromMilliseconds(50);
        RootVisual.StartAnimation(nameof(Visual.Scale), scaleSpring);
    }

    public void AnimateHoverLift(bool hovered)
    {
        var spring = _compositor.CreateSpringVector3Animation();
        spring.FinalValue = hovered ? new Vector3(1.012f, 1.012f, 1f) : Vector3.One;
        spring.DampingRatio = 0.65f;
        spring.Period = TimeSpan.FromMilliseconds(48);
        RootVisual.StartAnimation(nameof(Visual.Scale), spring);
    }

    private void RecreateSurfaces(int widthPx, int heightPx, float radiusPx, bool isLiveLayoutFrame)
    {
        widthPx = Math.Max(1, widthPx);
        heightPx = Math.Max(1, heightPx);

        if (_overlaySurface is null)
        {
            _overlayCapW = isLiveLayoutFrame ? widthPx + 256 : widthPx;
            _overlayCapH = heightPx;
            _overlaySurface = _d2d.GraphicsDevice.CreateDrawingSurface(
                new WinSize(_overlayCapW, _overlayCapH),
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                DirectXAlphaMode.Premultiplied);
            _overlayBrush = _compositor.CreateSurfaceBrush(_overlaySurface);
            _overlayBrush.Stretch = CompositionStretch.None;
            _overlayBrush.HorizontalAlignmentRatio = 0f;
            _overlayBrush.VerticalAlignmentRatio = 0f;
            _overlayVisual.Brush = _overlayBrush;
        }
        else if (widthPx > _overlayCapW || heightPx != _overlayCapH || (!isLiveLayoutFrame && _overlayCapW > widthPx + 512))
        {
            _overlayCapW = isLiveLayoutFrame ? widthPx + 256 : Math.Max(widthPx, _overlayCapW <= widthPx + 512 ? _overlayCapW : widthPx);
            _overlayCapH = heightPx;
            CompositionInterop.ResizeSurface(_overlaySurface, _overlayCapW, _overlayCapH);
        }

        // During 144Hz live width transitions, GPU-stretch the existing blurred shadow mask (0ms, zero stutter)
        // and snap the shadow mask to exact final pixels once the animation settles!
        bool redrawShadow = _shadowMaskSurface is null || heightPx != _shadowMaskH ||
            (!isLiveLayoutFrame && (widthPx != _shadowMaskW || MathF.Abs(radiusPx - _shadowMaskR) > 0.5f));

        if (!redrawShadow)
            return;

        if (_shadowMaskSurface is null)
        {
            _shadowMaskSurface = _d2d.GraphicsDevice.CreateDrawingSurface(
                new WinSize(widthPx, heightPx),
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                DirectXAlphaMode.Premultiplied);
            _shadowMaskBrush = _compositor.CreateSurfaceBrush(_shadowMaskSurface);
            _shadowMaskBrush.Stretch = CompositionStretch.Fill;
            _dropShadow.Mask = _shadowMaskBrush;
        }
        else
        {
            CompositionInterop.ResizeSurface(_shadowMaskSurface, widthPx, heightPx);
        }

        _shadowMaskW = widthPx;
        _shadowMaskH = heightPx;
        _shadowMaskR = radiusPx;

        // Draw solid rounded-pill alpha mask for DropShadow
        nint maskDcPtr = CompositionInterop.BeginDraw(_shadowMaskSurface, out var maskOffset);
        try
        {
            using var dc = new ID2D1DeviceContext(maskDcPtr);
            dc.Transform = Matrix3x2.CreateTranslation(maskOffset.X, maskOffset.Y);
            dc.Clear(new Color4(0, 0, 0, 0));
            using var white = dc.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1f));
            var rr = new RoundedRectangle(new Rect(0, 0, widthPx, heightPx), radiusPx, radiusPx);
            dc.FillRoundedRectangle(rr, white);
        }
        finally
        {
            CompositionInterop.EndDraw(_shadowMaskSurface);
        }
    }

    /// <summary>
    /// Redraws the Liquid Glass sheen, specular rim border, and custom capsule foreground content in DIP coordinates.
    /// </summary>
    public void Redraw(Action<ID2D1DeviceContext, float, float> drawForegroundDip)
    {
        if (_overlaySurface is null || _disposed)
            return;

        nint dcPtr = CompositionInterop.BeginDraw(_overlaySurface, out var offset);
        try
        {
            using var dc = new ID2D1DeviceContext(dcPtr);
            dc.AntialiasMode = AntialiasMode.PerPrimitive;
            dc.TextAntialiasMode = TextAntialiasMode.Grayscale;
            dc.Transform =
                Matrix3x2.CreateScale(_dpiScale, _dpiScale) *
                Matrix3x2.CreateTranslation(offset.X, offset.Y);

            dc.Clear(new Color4(0, 0, 0, 0));

            DrawLiquidGlassSheen(dc, _widthDip, _heightDip, _cornerRadiusDip);
            drawForegroundDip(dc, _widthDip, _heightDip);
            DrawLiquidGlassRimAndBevel(dc, _widthDip, _heightDip, _cornerRadiusDip);
        }
        finally
        {
            CompositionInterop.EndDraw(_overlaySurface);
        }
    }

    private void DrawLiquidGlassSheen(ID2D1DeviceContext dc, float w, float h, float r)
    {
        float frost = Math.Clamp(_theme.Glass.FrostIntensity, 0f, 1f);
        var fullRr = new RoundedRectangle(new Rect(0.5f, 0.5f, w - 1f, h - 1f), r, r);

        if (UseFrostedStyle)
        {
            // User-tunable dark charcoal / satin alabaster menu opacity + luminous frost (givre) veil!
            float bgAlpha = Math.Clamp(_theme.Glass.MenuBackgroundOpacity, 0.10f, 0.98f);
            float topA = Math.Clamp(bgAlpha * 1.02f, 0.08f, 0.98f);
            float midA = Math.Clamp(bgAlpha * 0.97f, 0.08f, 0.98f);
            float botA = Math.Clamp(bgAlpha * 1.04f, 0.08f, 0.99f);

            GradientStop[] baseStops =
            [
                new GradientStop(0.00f, _theme.IsDark ? new Color4(0.068f, 0.074f, 0.096f, topA) : new Color4(0.960f, 0.957f, 0.946f, topA)),
                new GradientStop(0.50f, _theme.IsDark ? new Color4(0.056f, 0.062f, 0.082f, midA) : new Color4(0.948f, 0.945f, 0.934f, midA)),
                new GradientStop(1.00f, _theme.IsDark ? new Color4(0.048f, 0.054f, 0.072f, botA) : new Color4(0.938f, 0.935f, 0.922f, botA))
            ];
            using (var fCol = dc.CreateGradientStopCollection(baseStops))
            using (var fBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(0, 0), new Vector2(w * 0.25f, h)), fCol))
            {
                dc.FillRoundedRectangle(fullRr, fBrush);
            }

            if (frost > 0.005f)
            {
                // Luminous frosted satin glaze (controlled directly by FrostIntensity slider!)
                GradientStop[] frostVeil = _theme.IsDark
                    ?
                    [
                        new GradientStop(0.00f, new Color4(0.86f, 0.91f, 1.00f, 0.20f * frost)),
                        new GradientStop(0.45f, new Color4(0.82f, 0.88f, 0.98f, 0.09f * frost)),
                        new GradientStop(1.00f, new Color4(0.84f, 0.89f, 0.99f, 0.13f * frost))
                    ]
                    :
                    [
                        new GradientStop(0.00f, new Color4(1.00f, 1.00f, 1.00f, 0.36f * frost)),
                        new GradientStop(0.55f, new Color4(0.98f, 0.99f, 1.00f, 0.18f * frost)),
                        new GradientStop(1.00f, new Color4(1.00f, 1.00f, 1.00f, 0.26f * frost))
                    ];
                using var vCol = dc.CreateGradientStopCollection(frostVeil);
                using var vBrush = dc.CreateLinearGradientBrush(
                    new LinearGradientBrushProperties(new Vector2(0, 0), new Vector2(0, h)), vCol);
                dc.FillRoundedRectangle(fullRr, vBrush);
            }
            return;
        }

        // Dock Liquid Glass sheen + user-tunable Frost (givre) milky satin veil
        float sheenScale = frost * 1.45f;
        var baseTop = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Glass.InnerSheenTopColor));
        var baseBot = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Glass.InnerSheenBottomColor));

        var sheenTop = new Color4(baseTop.R, baseTop.G, baseTop.B, Math.Clamp(baseTop.A * sheenScale, 0f, 0.85f));
        var sheenMid = new Color4(baseTop.R, baseTop.G, baseTop.B, Math.Clamp(baseTop.A * 0.22f * sheenScale, 0f, 0.45f));
        var sheenBottom = new Color4(baseBot.R, baseBot.G, baseBot.B, Math.Clamp(baseBot.A * sheenScale, 0f, 0.55f));

        if (frost > 0.005f)
        {
            GradientStop[] sheenStops =
            [
                new GradientStop(0.00f, sheenTop),
                new GradientStop(0.35f, sheenMid),
                new GradientStop(0.75f, new Color4(1f, 1f, 1f, _theme.IsDark ? 0.04f * frost : 0.09f * frost)),
                new GradientStop(1.00f, sheenBottom)
            ];

            using var sheenStopCol = dc.CreateGradientStopCollection(sheenStops);
            using var sheenBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(0, 0), new Vector2(0, h)), sheenStopCol);
            dc.FillRoundedRectangle(fullRr, sheenBrush);

            // Extra frosted milky scatter veil at higher frost percentages
            if (frost > 0.12f)
            {
                float veilAlpha = (_theme.IsDark ? 0.16f : 0.28f) * ((frost - 0.12f) / 0.88f);
                using var milkyBrush = dc.CreateSolidColorBrush(_theme.IsDark
                    ? new Color4(0.88f, 0.92f, 1.00f, veilAlpha)
                    : new Color4(1.00f, 1.00f, 1.00f, veilAlpha));
                dc.FillRoundedRectangle(fullRr, milkyBrush);
            }
        }
    }

    private void DrawLiquidGlassRimAndBevel(ID2D1DeviceContext dc, float w, float h, float r)
    {
        float frost = Math.Clamp(_theme.Glass.FrostIntensity, 0f, 1f);
        float rimBoost = 0.55f + 0.90f * frost;

        if (UseFrostedStyle)
        {
            // Refined hairline border scaling subtly with Frost intensity
            GradientStop[] frostRim =
            [
                new GradientStop(0.00f, _theme.IsDark ? new Color4(1f, 1f, 1f, Math.Clamp(0.17f * rimBoost, 0.08f, 0.34f)) : new Color4(0f, 0f, 0f, 0.10f)),
                new GradientStop(0.40f, _theme.IsDark ? new Color4(1f, 1f, 1f, Math.Clamp(0.10f * rimBoost, 0.05f, 0.22f)) : new Color4(0f, 0f, 0f, 0.08f)),
                new GradientStop(1.00f, _theme.IsDark ? new Color4(1f, 1f, 1f, Math.Clamp(0.08f * rimBoost, 0.04f, 0.18f)) : new Color4(0f, 0f, 0f, 0.11f))
            ];
            float fInset = 0.6f;
            using var frCol = dc.CreateGradientStopCollection(frostRim);
            using var frBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(w * 0.15f, 0f), new Vector2(w * 0.85f, h)), frCol);
            var fRect = new RoundedRectangle(
                new Rect(fInset, fInset, w - fInset * 2f, h - fInset * 2f),
                MathF.Max(1f, r - fInset),
                MathF.Max(1f, r - fInset));
            dc.DrawRoundedRectangle(fRect, frBrush, 1.05f);
            return;
        }

        // 2. Luminous Liquid Glass specular rim border (directional top-left to bottom-right light catch)
        var baseRimTop = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Glass.RimHighlightTopColor));
        var baseRimBottom = Direct2DContext.ToColor4(RgbaColor.ParseHex(_theme.Glass.RimHighlightBottomColor));
        var rimTop = new Color4(baseRimTop.R, baseRimTop.G, baseRimTop.B, Math.Clamp(baseRimTop.A * rimBoost, 0.10f, 0.88f));
        var rimMid = new Color4(rimTop.R, rimTop.G, rimTop.B, rimTop.A * 0.28f);
        var rimBottom = new Color4(baseRimBottom.R, baseRimBottom.G, baseRimBottom.B, Math.Clamp(baseRimBottom.A * rimBoost, 0.06f, 0.55f));

        GradientStop[] rimStops =
        [
            new GradientStop(0.00f, rimTop),
            new GradientStop(0.42f, rimMid),
            new GradientStop(0.72f, rimBottom),
            new GradientStop(1.00f, new Color4(rimTop.R, rimTop.G, rimTop.B, rimTop.A * 0.52f))
        ];

        float inset = _theme.Glass.RimThickness * 0.55f;
        using (var rimStopCol = dc.CreateGradientStopCollection(rimStops))
        using (var rimBrush = dc.CreateLinearGradientBrush(
            new LinearGradientBrushProperties(new Vector2(w * 0.25f, 0f), new Vector2(w * 0.75f, h)), rimStopCol))
        {
            var rimRect = new RoundedRectangle(
                new Rect(inset, inset, w - inset * 2f, h - inset * 2f),
                MathF.Max(1f, r - inset),
                MathF.Max(1f, r - inset));
            dc.DrawRoundedRectangle(rimRect, rimBrush, _theme.Glass.RimThickness);
        }

        // 3. Whisper-subtle inner optical bevel (delicate glass depth without bright white edge)
        float innerInset = inset + 1.2f;
        if (w > innerInset * 2f + 10f && h > innerInset * 2f + 10f)
        {
            GradientStop[] bevelStops =
            [
                new GradientStop(0.00f, new Color4(1f, 1f, 1f, _theme.IsDark ? 0.065f : 0.22f)),
                new GradientStop(0.45f, new Color4(1f, 1f, 1f, 0.01f)),
                new GradientStop(1.00f, new Color4(1f, 1f, 1f, _theme.IsDark ? 0.03f : 0.12f))
            ];
            using var bevelCol = dc.CreateGradientStopCollection(bevelStops);
            using var bevelBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(0, 0), new Vector2(0, h)),
                bevelCol);
            var bevelRect = new RoundedRectangle(
                new Rect(innerInset, innerInset, w - innerInset * 2f, h - innerInset * 2f),
                MathF.Max(1f, r - innerInset),
                MathF.Max(1f, r - innerInset));
            dc.DrawRoundedRectangle(bevelRect, bevelBrush, 0.65f);
        }

        // 4. Ultra-delicate top specular glint
        float glintMargin = MathF.Min(r * 0.9f, w * 0.25f);
        if (w - glintMargin * 2f > 16f)
        {
            GradientStop[] glintStops =
            [
                new GradientStop(0.0f, new Color4(1f, 1f, 1f, 0f)),
                new GradientStop(0.5f, new Color4(1f, 1f, 1f, _theme.IsDark ? 0.10f : 0.30f)),
                new GradientStop(1.0f, new Color4(1f, 1f, 1f, 0f))
            ];

            using var glintStopCol = dc.CreateGradientStopCollection(glintStops);
            using var glintBrush = dc.CreateLinearGradientBrush(
                new LinearGradientBrushProperties(new Vector2(glintMargin, 1.0f), new Vector2(w - glintMargin, 1.0f)),
                glintStopCol);
            dc.DrawLine(new Vector2(glintMargin, 1.0f), new Vector2(w - glintMargin, 1.0f), glintBrush, 0.70f);
        }
    }

    public bool ContainsDip(float xDip, float yDip) =>
        xDip >= X && xDip <= X + _widthDip &&
        yDip >= Y && yDip <= Y + _heightDip;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _overlayBrush?.Dispose();
        _overlaySurface?.Dispose();
        _shadowMaskBrush?.Dispose();
        _shadowMaskSurface?.Dispose();
        _tintBrush.Dispose();
        _geometricClip.Dispose();
        _clipGeometry.Dispose();
        _dropShadow.Dispose();
        _overlayVisual.Dispose();
        _tintVisual.Dispose();
        _backdropVisual.Dispose();
        _shadowVisual.Dispose();
        RootVisual.Dispose();
    }
}
