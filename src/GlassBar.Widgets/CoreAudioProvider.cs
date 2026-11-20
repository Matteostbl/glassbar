using System.Runtime.InteropServices;

namespace GlassBar.Widgets;

public readonly record struct AudioSnapshot(int VolumePercent, bool IsMuted, bool IsAvailable);

/// <summary>
/// Direct Windows Core Audio COM integration (IMMDeviceEnumerator -> IAudioEndpointVolume).
/// Controls real Windows Master Volume & Mute with zero third-party audio dependencies.
/// </summary>
public sealed unsafe class CoreAudioProvider : IDisposable
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private const uint CLSCTX_ALL = 23;

    private nint _endpointVolume;
    private bool _disposed;

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    public AudioSnapshot Current { get; private set; } = new(50, false, false);

    public CoreAudioProvider()
    {
        TryConnect();
        Sample();
    }

    private void TryConnect()
    {
        ReleaseEndpoint();
        try
        {
            Guid clsid = CLSID_MMDeviceEnumerator;
            Guid iidEnum = IID_IMMDeviceEnumerator;
            int hr = CoCreateInstance(in clsid, 0, CLSCTX_ALL, in iidEnum, out nint enumerator);
            if (hr < 0 || enumerator == 0) return;

            try
            {
                nint* enumVt = *(nint**)enumerator;
                var getDefault = (delegate* unmanaged[Stdcall]<nint, int, int, out nint, int>)enumVt[4];
                hr = getDefault(enumerator, 0 /* eRender */, 1 /* eMultimedia */, out nint device);
                if (hr < 0 || device == 0) return;

                try
                {
                    nint* devVt = *(nint**)device;
                    var activate = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, out nint, int>)devVt[3];
                    Guid iidVol = IID_IAudioEndpointVolume;
                    hr = activate(device, &iidVol, CLSCTX_ALL, 0, out nint vol);
                    if (hr >= 0 && vol != 0)
                    {
                        _endpointVolume = vol;
                    }
                }
                finally
                {
                    Marshal.Release(device);
                }
            }
            finally
            {
                Marshal.Release(enumerator);
            }
        }
        catch
        {
            ReleaseEndpoint();
        }
    }

    public AudioSnapshot Sample()
    {
        if (_endpointVolume == 0)
            TryConnect();

        if (_endpointVolume == 0)
        {
            Current = new AudioSnapshot(0, true, false);
            return Current;
        }

        try
        {
            nint* vt = *(nint**)_endpointVolume;
            var getScalar = (delegate* unmanaged[Stdcall]<nint, out float, int>)vt[9];
            var getMute = (delegate* unmanaged[Stdcall]<nint, out int, int>)vt[15];

            int hr1 = getScalar(_endpointVolume, out float level);
            int hr2 = getMute(_endpointVolume, out int muted);

            if (hr1 < 0 || hr2 < 0)
            {
                TryConnect();
                return Current;
            }

            int pct = Math.Clamp((int)MathF.Round(level * 100f), 0, 100);
            Current = new AudioSnapshot(pct, muted != 0, true);
        }
        catch
        {
            ReleaseEndpoint();
        }

        return Current;
    }

    public void AdjustVolume(int deltaPercent)
    {
        var snap = Sample();
        if (!snap.IsAvailable || _endpointVolume == 0) return;

        int next = Math.Clamp(snap.VolumePercent + deltaPercent, 0, 100);
        SetVolume(next);
    }

    public void SetVolume(int percent)
    {
        if (_endpointVolume == 0) TryConnect();
        if (_endpointVolume == 0) return;

        float scalar = Math.Clamp(percent / 100f, 0f, 1f);
        Guid ctx = Guid.Empty;
        nint* vt = *(nint**)_endpointVolume;
        var setScalar = (delegate* unmanaged[Stdcall]<nint, float, Guid*, int>)vt[7];
        setScalar(_endpointVolume, scalar, &ctx);

        if (percent > 0 && Current.IsMuted)
            SetMute(false);

        Sample();
    }

    public void ToggleMute()
    {
        var snap = Sample();
        if (!snap.IsAvailable) return;
        SetMute(!snap.IsMuted);
        Sample();
    }

    private void SetMute(bool muted)
    {
        if (_endpointVolume == 0) return;
        Guid ctx = Guid.Empty;
        nint* vt = *(nint**)_endpointVolume;
        var setMute = (delegate* unmanaged[Stdcall]<nint, int, Guid*, int>)vt[14];
        setMute(_endpointVolume, muted ? 1 : 0, &ctx);
    }

    private void ReleaseEndpoint()
    {
        if (_endpointVolume != 0)
        {
            Marshal.Release(_endpointVolume);
            _endpointVolume = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseEndpoint();
    }
}
