using System.Numerics;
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

public sealed class Direct2DContext : IDisposable
{
    public ID3D11Device D3DDevice { get; }
    public ID2D1Factory1 D2DFactory { get; }
    public ID2D1Device D2DDevice { get; }
    public IDWriteFactory DWriteFactory { get; }
    public IWICImagingFactory WicFactory { get; }
    public CompositionGraphicsDevice GraphicsDevice { get; }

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
        DWriteFactory = DWrite.DWriteCreateFactory<IDWriteFactory>();
        WicFactory = new IWICImagingFactory();
        GraphicsDevice = CompositionInterop.CreateGraphicsDevice(compositor, D2DDevice.NativePointer);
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

    public static Windows.UI.Color ToWinColor(GlassBar.Core.DesignSystem.RgbaColor c) =>
        Windows.UI.Color.FromArgb(c.A, c.R, c.G, c.B);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        GraphicsDevice.Dispose();
        WicFactory.Dispose();
        DWriteFactory.Dispose();
        D2DDevice.Dispose();
        D2DFactory.Dispose();
        D3DDevice.Dispose();
    }
}
