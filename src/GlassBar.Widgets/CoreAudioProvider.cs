using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GlassBar.Widgets;

public readonly record struct AudioSnapshot(int VolumePercent, bool IsMuted, bool IsAvailable);

public sealed record AudioOutputDeviceItem(string Id, string FriendlyName, bool IsDefault);

public sealed record AppAudioSessionItem(
    string SessionKey,
    uint ProcessId,
    string DisplayName,
    string ExecutablePath,
    int VolumePercent,
    bool IsMuted,
    bool IsSystemSounds,
    bool IsActive);

/// <summary>
/// Direct Windows Core Audio COM integration (zero third-party dependencies):
/// - Master Volume &amp; Mute (IAudioEndpointVolume)
/// - Playback Device Enumeration &amp; Live Switching (IMMDeviceEnumerator + IPolicyConfig)
/// - Per-App Volume Mixer (IAudioSessionManager2 + IAudioSessionControl2 + ISimpleAudioVolume)
/// </summary>
public sealed unsafe class CoreAudioProvider : IDisposable
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IID_IAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid IID_ISimpleAudioVolume = new("87CE5498-68D6-44E5-9215-6DA47EF883D8");

    private static readonly Guid CLSID_CPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IID_IPolicyConfig = new("F8679F50-850A-41CF-9C72-430F290290C8");

    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private const uint CLSCTX_ALL = 23;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;

    private nint _endpointVolume;
    private string _currentDeviceId = string.Empty;
    private string _currentDeviceName = "Haut-parleurs";
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PROPERTYKEY(Guid fmtid, uint pid)
    {
        public readonly Guid Fmtid = fmtid;
        public readonly uint Pid = pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public nint ptrVal;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    public AudioSnapshot Current { get; private set; } = new(50, false, false);
    public string CurrentDeviceName => _currentDeviceName;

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
            nint enumerator = CreateEnumerator();
            if (enumerator == 0) return;

            try
            {
                nint device = GetDefaultRenderDevice(enumerator);
                if (device == 0) return;

                try
                {
                    _currentDeviceId = ReadDeviceId(device);
                    _currentDeviceName = ReadDeviceFriendlyName(device);

                    nint* devVt = *(nint**)device;
                    var activate = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, out nint, int>)devVt[3];
                    Guid iidVol = IID_IAudioEndpointVolume;
                    int hr = activate(device, &iidVol, CLSCTX_ALL, 0, out nint vol);
                    if (hr >= 0 && vol != 0)
                        _endpointVolume = vol;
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
            // Check if Windows default device changed externally
            nint enumerator = CreateEnumerator();
            if (enumerator != 0)
            {
                try
                {
                    nint dev = GetDefaultRenderDevice(enumerator);
                    if (dev != 0)
                    {
                        try
                        {
                            string id = ReadDeviceId(dev);
                            if (!string.IsNullOrEmpty(id) && !string.Equals(id, _currentDeviceId, StringComparison.OrdinalIgnoreCase))
                            {
                                TryConnect();
                            }
                        }
                        finally { Marshal.Release(dev); }
                    }
                }
                finally { Marshal.Release(enumerator); }
            }

            if (_endpointVolume == 0) return Current;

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

    public List<AudioOutputDeviceItem> GetOutputDevices()
    {
        var result = new List<AudioOutputDeviceItem>();
        nint enumerator = CreateEnumerator();
        if (enumerator == 0) return result;

        try
        {
            string defaultId = string.Empty;
            nint defDev = GetDefaultRenderDevice(enumerator);
            if (defDev != 0)
            {
                try
                {
                    defaultId = ReadDeviceId(defDev);
                    _currentDeviceId = defaultId;
                    _currentDeviceName = ReadDeviceFriendlyName(defDev);
                }
                finally { Marshal.Release(defDev); }
            }

            nint* enumVt = *(nint**)enumerator;
            var enumEndpoints = (delegate* unmanaged[Stdcall]<nint, int, uint, out nint, int>)enumVt[3];
            int hr = enumEndpoints(enumerator, 0 /* eRender */, DEVICE_STATE_ACTIVE, out nint collection);
            if (hr < 0 || collection == 0) return result;

            try
            {
                nint* colVt = *(nint**)collection;
                var getCount = (delegate* unmanaged[Stdcall]<nint, out uint, int>)colVt[3];
                var getItem = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)colVt[4];

                if (getCount(collection, out uint count) < 0) return result;

                for (uint i = 0; i < count; i++)
                {
                    if (getItem(collection, i, out nint dev) < 0 || dev == 0) continue;
                    try
                    {
                        string id = ReadDeviceId(dev);
                        string name = ReadDeviceFriendlyName(dev);
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            result.Add(new AudioOutputDeviceItem(
                                id,
                                name,
                                string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)));
                        }
                    }
                    finally { Marshal.Release(dev); }
                }
            }
            finally { Marshal.Release(collection); }
        }
        catch { }
        finally { Marshal.Release(enumerator); }

        return result;
    }

    public bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;

        try
        {
            Guid clsid = CLSID_CPolicyConfigClient;
            Guid iid = IID_IPolicyConfig;
            int hr = CoCreateInstance(in clsid, 0, CLSCTX_ALL, in iid, out nint policyConfig);
            if (hr < 0 || policyConfig == 0) return false;

            try
            {
                nint* vt = *(nint**)policyConfig;
                var setDefault = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)vt[13];
                fixed (char* pId = deviceId)
                {
                    setDefault(policyConfig, pId, 0); // eConsole
                    setDefault(policyConfig, pId, 1); // eMultimedia
                    setDefault(policyConfig, pId, 2); // eCommunications
                }
            }
            finally { Marshal.Release(policyConfig); }

            TryConnect();
            Sample();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public List<AppAudioSessionItem> GetActiveAppSessions()
    {
        var list = new List<AppAudioSessionItem>();
        ForEachAudioSession((ctrl2, simpleVol, state) =>
        {
            // Skip expired sessions (state == 2)
            if (state == 2) return;

            nint* vt2 = *(nint**)ctrl2;
            var getPid = (delegate* unmanaged[Stdcall]<nint, out uint, int>)vt2[14];
            var isSysSounds = (delegate* unmanaged[Stdcall]<nint, int>)vt2[15];
            var getInstId = (delegate* unmanaged[Stdcall]<nint, out nint, int>)vt2[13];

            bool isSys = isSysSounds(ctrl2) == 0;
            uint pid = 0;
            getPid(ctrl2, out pid);

            string instKey = string.Empty;
            if (getInstId(ctrl2, out nint idPtr) >= 0 && idPtr != 0)
            {
                instKey = Marshal.PtrToStringUni(idPtr) ?? string.Empty;
                Marshal.FreeCoTaskMem(idPtr);
            }

            if (string.IsNullOrEmpty(instKey))
                instKey = isSys ? "system-sounds" : $"pid:{pid}";

            nint* svVt = *(nint**)simpleVol;
            var getMaster = (delegate* unmanaged[Stdcall]<nint, out float, int>)svVt[4];
            var getMute = (delegate* unmanaged[Stdcall]<nint, out int, int>)svVt[6];
            getMaster(simpleVol, out float vol);
            getMute(simpleVol, out int muted);

            string name;
            string exePath = string.Empty;
            if (isSys)
            {
                name = "Sons système";
            }
            else
            {
                (name, exePath) = ResolveProcessDisplayInfo(pid);
                if (string.IsNullOrWhiteSpace(name))
                    return;
            }

            // Group duplicate sessions for the same app/PID cleanly
            string groupKey = isSys ? "system-sounds" : $"pid:{pid}";
            if (list.Any(x => x.SessionKey == groupKey))
                return;

            list.Add(new AppAudioSessionItem(
                SessionKey: groupKey,
                ProcessId: pid,
                DisplayName: name,
                ExecutablePath: exePath,
                VolumePercent: Math.Clamp((int)MathF.Round(vol * 100f), 0, 100),
                IsMuted: muted != 0,
                IsSystemSounds: isSys,
                IsActive: state == 1));
        });

        return list
            .OrderBy(s => s.IsSystemSounds ? 1 : 0)
            .ThenByDescending(s => s.IsActive)
            .ThenBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public void SetAppSessionVolume(string sessionKey, int percent)
    {
        float scalar = Math.Clamp(percent / 100f, 0f, 1f);
        ForEachAudioSession((ctrl2, simpleVol, state) =>
        {
            if (state == 2) return;
            if (!MatchesSessionKey(ctrl2, sessionKey)) return;

            Guid ctx = Guid.Empty;
            nint* svVt = *(nint**)simpleVol;
            var setMaster = (delegate* unmanaged[Stdcall]<nint, float, Guid*, int>)svVt[3];
            var setMute = (delegate* unmanaged[Stdcall]<nint, int, Guid*, int>)svVt[5];
            setMaster(simpleVol, scalar, &ctx);
            if (percent > 0) setMute(simpleVol, 0, &ctx);
        });
    }

    public void ToggleAppSessionMute(string sessionKey)
    {
        bool? targetMute = null;
        ForEachAudioSession((ctrl2, simpleVol, state) =>
        {
            if (state == 2) return;
            if (!MatchesSessionKey(ctrl2, sessionKey)) return;

            Guid ctx = Guid.Empty;
            nint* svVt = *(nint**)simpleVol;
            var getMute = (delegate* unmanaged[Stdcall]<nint, out int, int>)svVt[6];
            var setMute = (delegate* unmanaged[Stdcall]<nint, int, Guid*, int>)svVt[5];
            if (!targetMute.HasValue)
            {
                getMute(simpleVol, out int cur);
                targetMute = cur == 0;
            }
            setMute(simpleVol, targetMute.Value ? 1 : 0, &ctx);
        });
    }

    private static bool MatchesSessionKey(nint ctrl2, string sessionKey)
    {
        nint* vt2 = *(nint**)ctrl2;
        var getPid = (delegate* unmanaged[Stdcall]<nint, out uint, int>)vt2[14];
        var isSysSounds = (delegate* unmanaged[Stdcall]<nint, int>)vt2[15];
        bool isSys = isSysSounds(ctrl2) == 0;
        if (isSys) return sessionKey == "system-sounds";
        getPid(ctrl2, out uint pid);
        return sessionKey == $"pid:{pid}";
    }

    private void ForEachAudioSession(Action<nint, nint, int> callback)
    {
        nint enumerator = CreateEnumerator();
        if (enumerator == 0) return;

        try
        {
            nint device = GetDefaultRenderDevice(enumerator);
            if (device == 0) return;

            try
            {
                nint* devVt = *(nint**)device;
                var activate = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, out nint, int>)devVt[3];
                Guid iidMgr = IID_IAudioSessionManager2;
                if (activate(device, &iidMgr, CLSCTX_ALL, 0, out nint mgr) < 0 || mgr == 0)
                    return;

                try
                {
                    nint* mgrVt = *(nint**)mgr;
                    var getSessEnum = (delegate* unmanaged[Stdcall]<nint, out nint, int>)mgrVt[5];
                    if (getSessEnum(mgr, out nint sessEnum) < 0 || sessEnum == 0)
                        return;

                    try
                    {
                        nint* seVt = *(nint**)sessEnum;
                        var getCount = (delegate* unmanaged[Stdcall]<nint, out int, int>)seVt[3];
                        var getSession = (delegate* unmanaged[Stdcall]<nint, int, out nint, int>)seVt[4];
                        if (getCount(sessEnum, out int count) < 0) return;

                        Guid iidCtrl2 = IID_IAudioSessionControl2;
                        Guid iidSimple = IID_ISimpleAudioVolume;

                        for (int i = 0; i < count; i++)
                        {
                            if (getSession(sessEnum, i, out nint ctrl) < 0 || ctrl == 0) continue;
                            try
                            {
                                nint* ctrlVt = *(nint**)ctrl;
                                var getState = (delegate* unmanaged[Stdcall]<nint, out int, int>)ctrlVt[3];
                                getState(ctrl, out int state);

                                if (Marshal.QueryInterface(ctrl, in iidCtrl2, out nint ctrl2) >= 0 && ctrl2 != 0)
                                {
                                    try
                                    {
                                        if (Marshal.QueryInterface(ctrl, in iidSimple, out nint simpleVol) >= 0 && simpleVol != 0)
                                        {
                                            try { callback(ctrl2, simpleVol, state); }
                                            finally { Marshal.Release(simpleVol); }
                                        }
                                    }
                                    finally { Marshal.Release(ctrl2); }
                                }
                            }
                            finally { Marshal.Release(ctrl); }
                        }
                    }
                    finally { Marshal.Release(sessEnum); }
                }
                finally { Marshal.Release(mgr); }
            }
            finally { Marshal.Release(device); }
        }
        catch { }
        finally { Marshal.Release(enumerator); }
    }

    private static (string name, string exePath) ResolveProcessDisplayInfo(uint pid)
    {
        if (pid == 0) return (string.Empty, string.Empty);
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string exe = string.Empty;
            try { exe = proc.MainModule?.FileName ?? string.Empty; } catch { }

            string name = proc.ProcessName;
            if (!string.IsNullOrEmpty(exe))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(exe);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription))
                        name = vi.FileDescription.Trim();
                }
                catch { }
            }

            if (name.Equals("brave", StringComparison.OrdinalIgnoreCase)) name = "Brave";
            else if (name.Equals("chrome", StringComparison.OrdinalIgnoreCase)) name = "Chrome";
            else if (name.Equals("discord", StringComparison.OrdinalIgnoreCase)) name = "Discord";
            else if (name.Equals("spotify", StringComparison.OrdinalIgnoreCase)) name = "Spotify";

            return (name, exe);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    private static nint CreateEnumerator()
    {
        Guid clsid = CLSID_MMDeviceEnumerator;
        Guid iid = IID_IMMDeviceEnumerator;
        return CoCreateInstance(in clsid, 0, CLSCTX_ALL, in iid, out nint enumerator) >= 0 ? enumerator : 0;
    }

    private static nint GetDefaultRenderDevice(nint enumerator)
    {
        nint* enumVt = *(nint**)enumerator;
        var getDefault = (delegate* unmanaged[Stdcall]<nint, int, int, out nint, int>)enumVt[4];
        return getDefault(enumerator, 0 /* eRender */, 1 /* eMultimedia */, out nint device) >= 0 ? device : 0;
    }

    private static string ReadDeviceId(nint device)
    {
        nint* devVt = *(nint**)device;
        var getId = (delegate* unmanaged[Stdcall]<nint, out nint, int>)devVt[5];
        if (getId(device, out nint ptr) >= 0 && ptr != 0)
        {
            try { return Marshal.PtrToStringUni(ptr) ?? string.Empty; }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }
        return string.Empty;
    }

    private static string ReadDeviceFriendlyName(nint device)
    {
        nint* devVt = *(nint**)device;
        var openStore = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)devVt[4];
        if (openStore(device, 0 /* STGM_READ */, out nint store) < 0 || store == 0)
            return "Périphérique audio";

        try
        {
            nint* stVt = *(nint**)store;
            var getValue = (delegate* unmanaged[Stdcall]<nint, PROPERTYKEY*, out PROPVARIANT, int>)stVt[5];
            var key = PKEY_Device_FriendlyName;
            if (getValue(store, &key, out PROPVARIANT pv) >= 0)
            {
                try
                {
                    if (pv.vt == 31 /* VT_LPWSTR */ && pv.ptrVal != 0)
                    {
                        string? name = Marshal.PtrToStringUni(pv.ptrVal);
                        if (!string.IsNullOrWhiteSpace(name))
                            return name.Trim();
                    }
                }
                finally { PropVariantClear(ref pv); }
            }
        }
        finally { Marshal.Release(store); }

        return "Périphérique audio";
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
