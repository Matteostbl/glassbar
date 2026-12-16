using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.WIC;
using Windows.UI.Composition;
using D2D1 = Vortice.Direct2D1.D2D1;
using DWrite = Vortice.DirectWrite.DWrite;
using D3D11 = Vortice.Direct3D11.D3D11;

namespace GlassBar.Rendering;

public sealed record IconTileAnalysis(
    bool IsAlreadySquareTile,
    float AverageLuminance,
    Color4 BorderColor,
    bool HasBorderColor,
    float CropLeft,
    float CropTop,
    float CropRight,
    float CropBottom);

public sealed record CapturedWindowFrame(
    ID2D1Bitmap1 Bitmap,
    int ScreenLeft,
    int ScreenTop,
    int WidthPx,
    int HeightPx) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

public readonly record struct AnimatedMediaFrame(ID2D1Bitmap1 Bitmap, int DelayMs);

/// <summary>
/// GPU-resident static image or multi-frame animated GIF decoded once via WIC and
/// pre-composited into ID2D1Bitmap1 frames for zero-allocation multi-monitor playback.
/// </summary>
public sealed class LoadedMediaAsset : IDisposable
{
    public string CacheKey { get; }
    public IReadOnlyList<AnimatedMediaFrame> Frames { get; }
    public int Width { get; }
    public int Height { get; }
    public int TotalDurationMs { get; }
    public bool IsAnimated => Frames.Count > 1;

    private readonly long _createdTicks;
    private bool _disposed;

    public LoadedMediaAsset(string cacheKey, List<AnimatedMediaFrame> frames, int width, int height)
    {
        CacheKey = cacheKey;
        Frames = frames;
        Width = width;
        Height = height;
        int total = 0;
        for (int i = 0; i < frames.Count; i++)
            total += Math.Max(20, frames[i].DelayMs);
        TotalDurationMs = Math.Max(20, total);
        _createdTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    public int GetFrameIndexAt(long nowTicks)
    {
        if (Frames.Count <= 1) return 0;
        double elapsedMs = (nowTicks - _createdTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (elapsedMs < 0) elapsedMs = 0;
        int pos = (int)(elapsedMs % TotalDurationMs);
        int acc = 0;
        for (int i = 0; i < Frames.Count; i++)
        {
            acc += Math.Max(20, Frames[i].DelayMs);
            if (pos < acc)
                return i;
        }
        return Frames.Count - 1;
    }

    public ID2D1Bitmap1 GetFrameBitmapAt(long nowTicks) => Frames[GetFrameIndexAt(nowTicks)].Bitmap;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < Frames.Count; i++)
            Frames[i].Bitmap.Dispose();
    }
}

public sealed class Direct2DContext : IDisposable
{
    public ID3D11Device D3DDevice { get; }
    public ID2D1Factory1 D2DFactory { get; }
    public ID2D1Device D2DDevice { get; }
    public IDWriteFactory DWriteFactory { get; }
    public IWICImagingFactory WicFactory { get; }
    public CompositionGraphicsDevice GraphicsDevice { get; }

    private readonly ID2D1DeviceContext _offscreenDc;
    private readonly IDWriteFontCollection1? _customFontCollection;
    private readonly Dictionary<nint, IconTileAnalysis> _iconAnalysisCache = [];
    private readonly Dictionary<string, ID2D1Bitmap1> _bakedTileCache = new(StringComparer.OrdinalIgnoreCase);
    private LoadedMediaAsset? _cachedStartMedia;
    private LoadedMediaAsset? _cachedProfileMedia;
    private bool _disposed;

    public Direct2DContext(Compositor compositor)
    {
        Vortice.Direct3D.FeatureLevel[] featureLevels =
        [
            Vortice.Direct3D.FeatureLevel.Level_11_1,
            Vortice.Direct3D.FeatureLevel.Level_11_0,
            Vortice.Direct3D.FeatureLevel.Level_10_1,
            Vortice.Direct3D.FeatureLevel.Level_10_0
        ];

        D3DDevice = D3D11.D3D11CreateDevice(
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            featureLevels);

        using IDXGIDevice dxgiDevice = D3DDevice.QueryInterface<IDXGIDevice>();
        D2DFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        D2DDevice = D2DFactory.CreateDevice(dxgiDevice);
        DWriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory5>();
        WicFactory = new IWICImagingFactory();
        GraphicsDevice = CompositionInterop.CreateGraphicsDevice(compositor, D2DDevice.NativePointer);
        _offscreenDc = D2DDevice.CreateDeviceContext(DeviceContextOptions.None);
        _customFontCollection = LoadBundledFontCollection();
    }

    private IDWriteFontCollection1? LoadBundledFontCollection()
    {
        try
        {
            string fontsDir = Path.Combine(AppContext.BaseDirectory, "fonts");
            if (!Directory.Exists(fontsDir))
                return null;

            string[] ttfFiles = Directory.GetFiles(fontsDir, "*.ttf");
            if (ttfFiles.Length == 0)
                return null;

            if (DWriteFactory is not IDWriteFactory5 factory5)
                return null;

            using IDWriteFontSetBuilder1 builder = factory5.CreateFontSetBuilder();
            int added = 0;
            foreach (string path in ttfFiles)
            {
                try
                {
                    using IDWriteFontFile fontFile = factory5.CreateFontFileReference(path);
                    builder.AddFontFile(fontFile);
                    added++;
                }
                catch { }
            }

            if (added == 0)
                return null;

            using IDWriteFontSet fontSet = builder.CreateFontSet();
            return factory5.CreateFontCollectionFromFontSet(fontSet);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Creates a DirectWrite TextFormat that automatically resolves bundled private geometric fonts
    /// (Outfit, Plus Jakarta Sans) from the in-process DirectWrite font collection, falling back
    /// seamlessly to Windows system fonts (Segoe UI Variable, Lato, etc.).
    /// </summary>
    public IDWriteTextFormat CreateTextFormat(
        string fontFamily,
        FontWeight weight,
        FontStyle style,
        FontStretch stretch,
        float fontSize,
        string localeName = "fr-FR")
    {
        if (_customFontCollection is not null && !string.IsNullOrWhiteSpace(fontFamily))
        {
            try
            {
                if (_customFontCollection.FindFamilyName(fontFamily, out _))
                    return DWriteFactory.CreateTextFormat(fontFamily, _customFontCollection, weight, style, stretch, fontSize, localeName);
            }
            catch { }
        }

        return DWriteFactory.CreateTextFormat(fontFamily, null, weight, style, stretch, fontSize, localeName);
    }

    /// <summary>
    /// Pre-bakes a high-DPI macOS app squircle tile ONCE into a GPU-resident ID2D1Bitmap1 on D2DDevice
    /// so 144Hz/240Hz dock magnification renders each icon with a single hardware DrawBitmap call (~0.05ms).
    /// </summary>
    public ID2D1Bitmap1? GetOrBakeTileBitmap(string cacheKey, int sizePx, Action<ID2D1DeviceContext, float> renderDip)
    {
        if (_disposed || string.IsNullOrEmpty(cacheKey))
            return null;

        if (_bakedTileCache.TryGetValue(cacheKey, out var cached))
            return cached;

        try
        {
            if (_bakedTileCache.Count > 384)
                ClearBakedTileCache();

            var props = new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f,
                96f,
                BitmapOptions.Target);

            var targetBmp = _offscreenDc.CreateBitmap(new SizeI(sizePx, sizePx), IntPtr.Zero, 0, props);
            _offscreenDc.Target = targetBmp;
            _offscreenDc.BeginDraw();
            try
            {
                _offscreenDc.AntialiasMode = AntialiasMode.PerPrimitive;
                _offscreenDc.Transform = Matrix3x2.Identity;
                _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
                renderDip(_offscreenDc, sizePx);
            }
            finally
            {
                _offscreenDc.EndDraw();
                _offscreenDc.Target = null;
            }

            _bakedTileCache[cacheKey] = targetBmp;
            return targetBmp;
        }
        catch
        {
            return null;
        }
    }

    public ID2D1Bitmap1? BakeOffscreenBitmap(int widthPx, int heightPx, float dpiScale, Action<ID2D1DeviceContext> renderDip)
    {
        if (_disposed || widthPx <= 0 || heightPx <= 0)
            return null;

        try
        {
            var props = new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f,
                96f,
                BitmapOptions.Target);

            var targetBmp = _offscreenDc.CreateBitmap(new SizeI(widthPx, heightPx), IntPtr.Zero, 0, props);
            _offscreenDc.Target = targetBmp;
            _offscreenDc.BeginDraw();
            try
            {
                _offscreenDc.AntialiasMode = AntialiasMode.PerPrimitive;
                _offscreenDc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
                _offscreenDc.Transform = Matrix3x2.CreateScale(dpiScale, dpiScale);
                _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
                renderDip(_offscreenDc);
            }
            finally
            {
                _offscreenDc.EndDraw();
                _offscreenDc.Target = null;
            }

            return targetBmp;
        }
        catch
        {
            return null;
        }
    }

    public void ClearBakedTileCache()
    {
        foreach (var bmp in _bakedTileCache.Values)
            bmp.Dispose();
        _bakedTileCache.Clear();
    }

    public ID2D1Bitmap? CreateBitmapFromHIcon(ID2D1DeviceContext dc, nint hIcon)
    {
        if (hIcon == 0)
            return null;

        try
        {
            using IWICBitmap wicBitmap = WicFactory.CreateBitmapFromHICON(hIcon);
            using IWICFormatConverter converter = WicFactory.CreateFormatConverter();
            converter.Initialize(
                wicBitmap,
                PixelFormat.Format32bppPBGRA,
                BitmapDitherType.None,
                null,
                0.0,
                BitmapPaletteType.Custom);

            return dc.CreateBitmapFromWicBitmap(converter);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Analyzes an HICON's pixel coverage, corner opacity, dominant border color, luminance, and tight bounding box
    /// (cached per HICON) so GlassBar can render authentic opaque macOS squircle tiles:
    /// - Already-square icons (Discord, Photoshop, Figma, etc.) render full-bleed inside the squircle
    /// - Floating icons render crisp inside solid white (or dark obsidian for light glyphs) macOS squircles
    /// </summary>
    public IconTileAnalysis AnalyzeHIcon(nint hIcon)
    {
        if (hIcon == 0)
            return new IconTileAnalysis(false, 0.5f, new Color4(1f, 1f, 1f, 1f), false, 0f, 0f, 1f, 1f);

        if (_iconAnalysisCache.TryGetValue(hIcon, out var cached))
            return cached;

        var fallback = new IconTileAnalysis(false, 0.5f, new Color4(1f, 1f, 1f, 1f), false, 0f, 0f, 1f, 1f);
        try
        {
            using IWICBitmap wicBitmap = WicFactory.CreateBitmapFromHICON(hIcon);
            using IWICFormatConverter converter = WicFactory.CreateFormatConverter();
            converter.Initialize(
                wicBitmap,
                PixelFormat.Format32bppBGRA,
                BitmapDitherType.None,
                null,
                0.0,
                BitmapPaletteType.Custom);

            var sz = converter.Size;
            int w = sz.Width;
            int h = sz.Height;
            if (w <= 0 || h <= 0 || w > 512 || h > 512)
                return fallback;

            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            converter.CopyPixels((uint)stride, pixels);

            int minX = w, minY = h, maxX = -1, maxY = -1;
            int opaqueCount = 0;
            double lumSum = 0;

            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 4;
                    byte a = pixels[idx + 3];
                    if (a > 36)
                    {
                        opaqueCount++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;

                        byte b = pixels[idx];
                        byte g = pixels[idx + 1];
                        byte r = pixels[idx + 2];
                        lumSum += (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                    }
                }
            }

            if (opaqueCount == 0 || maxX <= minX || maxY <= minY)
                return fallback;

            int bw = maxX - minX + 1;
            int bh = maxY - minY + 1;
            float fillInBox = opaqueCount / (float)(bw * bh);
            float aspect = MathF.Min(bw, bh) / MathF.Max(bw, bh);

            // Check 4 inner corner points (~14% inside tight bbox) to distinguish true filled squares/squircles
            // from circles or irregular silhouettes (like Brave lion or Explorer folder)
            int cxOff = Math.Max(1, (int)(bw * 0.14f));
            int cyOff = Math.Max(1, (int)(bh * 0.14f));
            (int px, int py)[] corners =
            [
                (minX + cxOff, minY + cyOff),
                (maxX - cxOff, minY + cyOff),
                (minX + cxOff, maxY - cyOff),
                (maxX - cxOff, maxY - cyOff)
            ];

            int opaqueCorners = 0;
            long rSum = 0, gSum = 0, bSum = 0;
            foreach (var (px, py) in corners)
            {
                int idx = py * stride + px * 4;
                if (pixels[idx + 3] > 180)
                {
                    opaqueCorners++;
                    bSum += pixels[idx];
                    gSum += pixels[idx + 1];
                    rSum += pixels[idx + 2];
                }
            }

            bool isAlreadySquare = aspect >= 0.86f && fillInBox >= 0.84f && opaqueCorners == 4;
            bool hasBorderCol = opaqueCorners >= 3;
            Color4 borderCol = hasBorderCol
                ? new Color4(rSum / (opaqueCorners * 255f), gSum / (opaqueCorners * 255f), bSum / (opaqueCorners * 255f), 1f)
                : new Color4(1f, 1f, 1f, 1f);

            float avgLum = (float)(lumSum / opaqueCount);

            var result = new IconTileAnalysis(
                isAlreadySquare,
                avgLum,
                borderCol,
                hasBorderCol,
                minX / (float)w,
                minY / (float)h,
                (maxX + 1) / (float)w,
                (maxY + 1) / (float)h);

            if (_iconAnalysisCache.Count > 256)
                _iconAnalysisCache.Clear();
            _iconAnalysisCache[hIcon] = result;
            return result;
        }
        catch
        {
            return fallback;
        }
    }

    public ID2D1Bitmap? CreateBitmapFromBytes(ID2D1DeviceContext dc, byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return null;

        try
        {
            using IWICStream wicStream = WicFactory.CreateStream(bytes);
            using IWICBitmapDecoder decoder = WicFactory.CreateDecoderFromStream(wicStream, DecodeOptions.CacheOnLoad);
            using IWICBitmapFrameDecode frame = decoder.GetFrame(0);
            using IWICFormatConverter converter = WicFactory.CreateFormatConverter();
            converter.Initialize(
                frame,
                PixelFormat.Format32bppPBGRA,
                BitmapDitherType.None,
                null,
                0.0,
                BitmapPaletteType.Custom);

            return dc.CreateBitmapFromWicBitmap(converter);
        }
        catch
        {
            return null;
        }
    }

    public static Color4 ToColor4(GlassBar.Core.DesignSystem.RgbaColor c) =>
        new(c.Rf, c.Gf, c.Bf, c.Af);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, [Out] char[] lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint hObj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint hObj);

    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const uint DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    /// <summary>
    /// Detects Chromium/Electron DirectComposition windows (Discord, Slack, Chrome, Edge, VS Code, Spotify, Figma…).
    /// Calling PrintWindow(PW_RENDERFULLCONTENT) or toggling DWMWA_TRANSITIONS_FORCEDISABLED on these windows
    /// can stall Chromium's GPU swapchain on Windows 11 and leave the window stuck as a solid blank grey rectangle.
    /// </summary>
    public static bool IsChromiumGpuWindow(nint hwnd)
    {
        if (hwnd == 0)
            return false;

        char[] buf = new char[128];
        int len = GetClassNameW(hwnd, buf, buf.Length);
        if (len <= 0)
            return false;

        ReadOnlySpan<char> cls = buf.AsSpan(0, Math.Min(len, buf.Length));
        return cls.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("CefBrowserWindow", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Captures a window's exact visible bounds (cropped to DWMWA_EXTENDED_FRAME_BOUNDS to strip
    /// invisible Windows 11 resize shadow borders) into a GPU-resident ID2D1Bitmap1 on D2DDevice,
    /// ready for zero-allocation 144Hz Genie warp rendering across any monitor.
    /// </summary>
    public CapturedWindowFrame? CaptureWindowFrame(nint targetHwnd, bool allowIconic = false)
    {
        if (_disposed || targetHwnd == 0 || (!allowIconic && IsIconic(targetHwnd)) || IsChromiumGpuWindow(targetHwnd))
            return null;

        if (!GetWindowRect(targetHwnd, out RECT winRect))
            return null;

        int winW = winRect.Right - winRect.Left;
        int winH = winRect.Bottom - winRect.Top;
        if (winW < 64 || winH < 64 || winW > 6000 || winH > 6000)
            return null;

        // Guard against already-minimized off-screen coordinates (-32000, -32000)
        if (winRect.Left < -10000 || winRect.Top < -10000)
            return null;

        RECT extRect = winRect;
        if (DwmGetWindowAttribute(targetHwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0 &&
            dwmRect.Right > dwmRect.Left + 32 && dwmRect.Bottom > dwmRect.Top + 32 &&
            dwmRect.Left > -10000 && dwmRect.Top > -10000)
        {
            extRect = dwmRect;
        }

        int cropX = Math.Clamp(extRect.Left - winRect.Left, 0, Math.Max(0, winW - 1));
        int cropY = Math.Clamp(extRect.Top - winRect.Top, 0, Math.Max(0, winH - 1));
        int cropW = Math.Clamp(extRect.Right - extRect.Left, 1, winW - cropX);
        int cropH = Math.Clamp(extRect.Bottom - extRect.Top, 1, winH - cropY);
        if (cropW < 48 || cropH < 48)
            return null;

        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;

        nint memDc = 0;
        nint hBmp = 0;
        nint oldObj = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            hBmp = CreateCompatibleBitmap(screenDc, winW, winH);
            if (memDc == 0 || hBmp == 0) return null;

            oldObj = SelectObject(memDc, hBmp);
            bool ok = PrintWindow(targetHwnd, memDc, PW_RENDERFULLCONTENT);
            SelectObject(memDc, oldObj);
            oldObj = 0;

            if (!ok) return null;

            using IWICBitmap wicBmp = WicFactory.CreateBitmapFromHBITMAP(hBmp, 0, BitmapAlphaChannelOption.IgnoreAlpha);
            using IWICFormatConverter conv = WicFactory.CreateFormatConverter();
            conv.Initialize(
                wicBmp,
                PixelFormat.Format32bppPBGRA,
                BitmapDitherType.None,
                null,
                0.0,
                BitmapPaletteType.Custom);

            using ID2D1Bitmap fullBmp = _offscreenDc.CreateBitmapFromWicBitmap(conv);

            var props = new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f,
                96f,
                BitmapOptions.Target);

            ID2D1Bitmap1 croppedTarget = _offscreenDc.CreateBitmap(new SizeI(cropW, cropH), IntPtr.Zero, 0, props);
            _offscreenDc.Target = croppedTarget;
            _offscreenDc.BeginDraw();
            try
            {
                _offscreenDc.Transform = Matrix3x2.Identity;
                _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
                _offscreenDc.DrawBitmap(
                    fullBmp,
                    new Vortice.RawRectF(0f, 0f, cropW, cropH),
                    1f,
                    Vortice.Direct2D1.InterpolationMode.Linear,
                    new Vortice.RawRectF(cropX, cropY, cropX + cropW, cropY + cropH),
                    null);
            }
            finally
            {
                _offscreenDc.EndDraw();
                _offscreenDc.Target = null;
            }

            return new CapturedWindowFrame(croppedTarget, winRect.Left + cropX, winRect.Top + cropY, cropW, cropH);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldObj != 0 && memDc != 0) SelectObject(memDc, oldObj);
            if (hBmp != 0) DeleteObject(hBmp);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    /// <summary>
    /// Captures a crisp live preview bitmap of a non-minimized window via Win32 PrintWindow(PW_RENDERFULLCONTENT)
    /// into a GPU Direct2D bitmap (returns null if minimized or protected).
    /// </summary>
    public ID2D1Bitmap? CaptureWindowPreviewBitmap(ID2D1DeviceContext dc, nint targetHwnd)
    {
        if (targetHwnd == 0 || IsIconic(targetHwnd) || IsChromiumGpuWindow(targetHwnd))
            return null;

        if (!GetWindowRect(targetHwnd, out RECT r))
            return null;

        int w = r.Right - r.Left;
        int h = r.Bottom - r.Top;
        if (w < 32 || h < 32 || w > 6000 || h > 6000)
            return null;

        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;

        nint memDc = 0;
        nint hBmp = 0;
        nint oldObj = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            hBmp = CreateCompatibleBitmap(screenDc, w, h);
            if (memDc == 0 || hBmp == 0) return null;

            oldObj = SelectObject(memDc, hBmp);
            bool ok = PrintWindow(targetHwnd, memDc, PW_RENDERFULLCONTENT);
            SelectObject(memDc, oldObj);
            oldObj = 0;

            if (!ok) return null;

            using IWICBitmap wicBmp = WicFactory.CreateBitmapFromHBITMAP(hBmp, 0, BitmapAlphaChannelOption.IgnoreAlpha);
            using IWICFormatConverter conv = WicFactory.CreateFormatConverter();
            conv.Initialize(
                wicBmp,
                PixelFormat.Format32bppPBGRA,
                BitmapDitherType.None,
                null,
                0.0,
                BitmapPaletteType.Custom);

            return dc.CreateBitmapFromWicBitmap(conv);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldObj != 0 && memDc != 0) SelectObject(memDc, oldObj);
            if (hBmp != 0) DeleteObject(hBmp);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    /// <summary>
    /// Loads a static image (PNG, JPG, WebP, BMP) or multi-frame animated GIF from disk into
    /// GPU-resident ID2D1Bitmap1 frames with full GIF canvas composition and per-frame timing.
    /// Cached by file path + last write timestamp so all monitors share a single GPU asset.
    /// </summary>
    public LoadedMediaAsset? GetOrLoadStartMedia(string? filePath) =>
        GetOrLoadCachedMedia(ref _cachedStartMedia, filePath);

    public LoadedMediaAsset? GetOrLoadProfileMedia(string? filePath) =>
        GetOrLoadCachedMedia(ref _cachedProfileMedia, filePath);

    private LoadedMediaAsset? GetOrLoadCachedMedia(ref LoadedMediaAsset? slot, string? filePath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            slot?.Dispose();
            slot = null;
            return null;
        }

        string cacheKey;
        try
        {
            var info = new FileInfo(filePath);
            cacheKey = $"{filePath}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        }
        catch
        {
            return null;
        }

        if (slot is not null && string.Equals(slot.CacheKey, cacheKey, StringComparison.OrdinalIgnoreCase))
            return slot;

        slot?.Dispose();
        slot = null;

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            if (bytes.Length == 0) return null;

            using IWICStream wicStream = WicFactory.CreateStream(bytes);
            using IWICBitmapDecoder decoder = WicFactory.CreateDecoderFromStream(wicStream, DecodeOptions.CacheOnLoad);
            int totalFrames = Math.Clamp((int)decoder.FrameCount, 1, 120);

            using IWICBitmapFrameDecode firstFrame = decoder.GetFrame(0);
            int canvasW = (int)firstFrame.Size.Width;
            int canvasH = (int)firstFrame.Size.Height;

            if (totalFrames > 1)
            {
                try
                {
                    using var decMeta = decoder.MetadataQueryReader;
                    if (TryReadMetadataInt(decMeta, "/logscrdesc/Width", out int lw) && lw > 0) canvasW = lw;
                    if (TryReadMetadataInt(decMeta, "/logscrdesc/Height", out int lh) && lh > 0) canvasH = lh;
                }
                catch { }
            }

            if (canvasW <= 0 || canvasH <= 0) return null;

            // Cap GPU texture resolution sensibly for dock button display (Retina-crisp up to 256px tall)
            float scale = 1f;
            if (canvasH > 256 || canvasW > 512)
                scale = MathF.Min(256f / canvasH, 512f / canvasW);
            int outW = Math.Max(1, (int)MathF.Round(canvasW * scale));
            int outH = Math.Max(1, (int)MathF.Round(canvasH * scale));

            var bmpProps = new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96f, 96f, BitmapOptions.Target);

            var frames = new List<AnimatedMediaFrame>(totalFrames);

            if (totalFrames == 1)
            {
                using IWICFormatConverter conv = WicFactory.CreateFormatConverter();
                conv.Initialize(firstFrame, PixelFormat.Format32bppPBGRA, BitmapDitherType.None, null, 0.0, BitmapPaletteType.Custom);
                using ID2D1Bitmap srcBmp = _offscreenDc.CreateBitmapFromWicBitmap(conv);

                ID2D1Bitmap1 target = _offscreenDc.CreateBitmap(new SizeI(outW, outH), IntPtr.Zero, 0, bmpProps);
                _offscreenDc.Target = target;
                _offscreenDc.BeginDraw();
                try
                {
                    _offscreenDc.Transform = Matrix3x2.Identity;
                    _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
                    _offscreenDc.DrawBitmap(srcBmp, new Vortice.RawRectF(0f, 0f, outW, outH), 1f, Vortice.Direct2D1.InterpolationMode.HighQualityCubic, null, null);
                }
                finally
                {
                    _offscreenDc.EndDraw();
                    _offscreenDc.Target = null;
                }

                frames.Add(new AnimatedMediaFrame(target, 1000));
            }
            else
            {
                // Multi-frame GIF composition respecting frame rects & disposal modes (Keep / Clear / RestorePrevious)
                using ID2D1Bitmap1 runningCanvas = _offscreenDc.CreateBitmap(new SizeI(outW, outH), IntPtr.Zero, 0, bmpProps);
                using ID2D1Bitmap1 savedCanvas = _offscreenDc.CreateBitmap(new SizeI(outW, outH), IntPtr.Zero, 0, bmpProps);

                _offscreenDc.Target = runningCanvas;
                _offscreenDc.BeginDraw();
                _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
                _offscreenDc.EndDraw();
                _offscreenDc.Target = null;

                for (int i = 0; i < totalFrames; i++)
                {
                    using IWICBitmapFrameDecode frame = decoder.GetFrame((uint)i);
                    int fLeft = 0, fTop = 0;
                    int fW = (int)frame.Size.Width;
                    int fH = (int)frame.Size.Height;
                    int delayMs = 80;
                    int disposal = 0;

                    try
                    {
                        using var fMeta = frame.MetadataQueryReader;
                        if (TryReadMetadataInt(fMeta, "/imgdesc/Left", out int l)) fLeft = l;
                        if (TryReadMetadataInt(fMeta, "/imgdesc/Top", out int t)) fTop = t;
                        if (TryReadMetadataInt(fMeta, "/imgdesc/Width", out int fw) && fw > 0) fW = fw;
                        if (TryReadMetadataInt(fMeta, "/imgdesc/Height", out int fh) && fh > 0) fH = fh;
                        if (TryReadMetadataInt(fMeta, "/grctlext/Delay", out int d))
                            delayMs = d <= 1 ? 80 : Math.Clamp(d * 10, 20, 2000);
                        if (TryReadMetadataInt(fMeta, "/grctlext/Disposal", out int disp))
                            disposal = disp;
                    }
                    catch { }

                    if (disposal == 3)
                    {
                        // Save canvas before drawing so we can restore afterwards
                        savedCanvas.CopyFromBitmap(runningCanvas);
                    }

                    using IWICFormatConverter conv = WicFactory.CreateFormatConverter();
                    conv.Initialize(frame, PixelFormat.Format32bppPBGRA, BitmapDitherType.None, null, 0.0, BitmapPaletteType.Custom);
                    using ID2D1Bitmap srcBmp = _offscreenDc.CreateBitmapFromWicBitmap(conv);

                    float dl = fLeft * scale;
                    float dt = fTop * scale;
                    float dr = (fLeft + fW) * scale;
                    float db = (fTop + fH) * scale;

                    _offscreenDc.Target = runningCanvas;
                    _offscreenDc.BeginDraw();
                    try
                    {
                        _offscreenDc.Transform = Matrix3x2.Identity;
                        _offscreenDc.DrawBitmap(srcBmp, new Vortice.RawRectF(dl, dt, dr, db), 1f, Vortice.Direct2D1.InterpolationMode.HighQualityCubic, null, null);
                    }
                    finally
                    {
                        _offscreenDc.EndDraw();
                        _offscreenDc.Target = null;
                    }

                    // Snapshot composed frame into its own GPU bitmap
                    ID2D1Bitmap1 composed = _offscreenDc.CreateBitmap(new SizeI(outW, outH), IntPtr.Zero, 0, bmpProps);
                    composed.CopyFromBitmap(runningCanvas);
                    frames.Add(new AnimatedMediaFrame(composed, delayMs));

                    // Apply GIF disposal mode for the next frame
                    if (disposal == 2)
                    {
                        _offscreenDc.Target = runningCanvas;
                        _offscreenDc.BeginDraw();
                        try
                        {
                            _offscreenDc.PushAxisAlignedClip(new Vortice.RawRectF(dl, dt, dr, db), AntialiasMode.Aliased);
                            _offscreenDc.Clear(new Color4(0f, 0f, 0f, 0f));
                            _offscreenDc.PopAxisAlignedClip();
                        }
                        finally
                        {
                            _offscreenDc.EndDraw();
                            _offscreenDc.Target = null;
                        }
                    }
                    else if (disposal == 3)
                    {
                        runningCanvas.CopyFromBitmap(savedCanvas);
                    }
                }
            }

            if (frames.Count == 0) return null;
            slot = new LoadedMediaAsset(cacheKey, frames, outW, outH);
            return slot;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadMetadataInt(IWICMetadataQueryReader reader, string query, out int value)
    {
        value = 0;
        try
        {
            object? obj = reader.GetMetadataByName(query);
            if (obj is null) return false;
            value = Convert.ToInt32(obj);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Draws a crisp Apple SF Symbols / Lucide style flared notification bell icon centered at (cx, cy).
    /// Supports outline, filled, or tinted-fill + outline rendering.
    /// </summary>
    public void DrawBellIcon(
        ID2D1DeviceContext dc,
        float cx,
        float cy,
        float size,
        ID2D1Brush strokeBrush,
        float strokeWidth = 1.5f,
        ID2D1Brush? fillBrush = null)
    {
        float s = size * 0.5f;
        Vector2 P(float nx, float ny) => new(cx + nx * s, cy + ny * s);

        using var bellGeo = D2DFactory.CreatePathGeometry();
        using (var sink = bellGeo.Open())
        {
            // Authentic flared bell silhouette (top crown -> curved shoulders -> flared lip -> flat rounded base)
            sink.BeginFigure(P(0f, -0.78f), FigureBegin.Filled);
            // Right dome & shoulder
            sink.AddBezier(new BezierSegment(P(0.46f, -0.78f), P(0.60f, -0.44f), P(0.60f, -0.04f)));
            // Right flare into lip
            sink.AddBezier(new BezierSegment(P(0.60f, 0.24f), P(0.72f, 0.39f), P(0.84f, 0.46f)));
            // Right rounded base corner
            sink.AddBezier(new BezierSegment(P(0.90f, 0.50f), P(0.87f, 0.60f), P(0.76f, 0.60f)));
            // Bottom edge
            sink.AddLine(P(-0.76f, 0.60f));
            // Left rounded base corner
            sink.AddBezier(new BezierSegment(P(-0.87f, 0.60f), P(-0.90f, 0.50f), P(-0.84f, 0.46f)));
            // Left flare up to shoulder
            sink.AddBezier(new BezierSegment(P(-0.72f, 0.39f), P(-0.60f, 0.24f), P(-0.60f, -0.04f)));
            // Left dome back to top crown
            sink.AddBezier(new BezierSegment(P(-0.60f, -0.44f), P(-0.46f, -0.78f), P(0f, -0.78f)));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        // Top little hanger nub
        dc.FillEllipse(new Ellipse(P(0f, -0.88f), s * 0.11f, s * 0.11f), strokeBrush);

        using var roundStroke = D2DFactory.CreateStrokeStyle(new StrokeStyleProperties
        {
            StartCap = CapStyle.Round,
            EndCap = CapStyle.Round,
            LineJoin = LineJoin.Round
        });

        if (fillBrush is not null)
            dc.FillGeometry(bellGeo, fillBrush);

        if (strokeWidth > 0f)
            dc.DrawGeometry(bellGeo, strokeBrush, strokeWidth, roundStroke);

        // Detached curved clapper arc underneath the base (exact SF Symbols / macOS detail)
        using var clapperGeo = D2DFactory.CreatePathGeometry();
        using (var cs = clapperGeo.Open())
        {
            cs.BeginFigure(P(-0.22f, 0.72f), FigureBegin.Hollow);
            cs.AddBezier(new BezierSegment(P(-0.14f, 0.96f), P(0.14f, 0.96f), P(0.22f, 0.72f)));
            cs.EndFigure(FigureEnd.Open);
            cs.Close();
        }
        dc.DrawGeometry(clapperGeo, strokeBrush, MathF.Max(1.35f, strokeWidth), roundStroke);
    }

    public static Windows.UI.Color ToWinColor(GlassBar.Core.DesignSystem.RgbaColor c) =>
        Windows.UI.Color.FromArgb(c.A, c.R, c.G, c.B);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cachedStartMedia?.Dispose();
        _cachedStartMedia = null;
        _cachedProfileMedia?.Dispose();
        _cachedProfileMedia = null;
        _customFontCollection?.Dispose();
        ClearBakedTileCache();
        _offscreenDc.Dispose();
        GraphicsDevice.Dispose();
        WicFactory.Dispose();
        DWriteFactory.Dispose();
        D2DDevice.Dispose();
        D2DFactory.Dispose();
        D3DDevice.Dispose();
    }
}
