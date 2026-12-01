using System.Runtime.InteropServices;
using GlassBar.Core.Models;

namespace GlassBar.Shell;

public sealed class MonitorManager
{
    public static void EnablePerMonitorDpiV2()
    {
        NativeWin32.SetProcessDpiAwarenessContext(NativeWin32.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }

    public IReadOnlyList<MonitorDescriptor> GetMonitors()
    {
        var results = new List<MonitorDescriptor>();
        int index = 1;

        NativeWin32.EnumDisplayMonitors(0, 0, (nint hMonitor, nint _, ref NativeWin32.RECT _, nint _) =>
        {
            var info = new NativeWin32.MONITORINFOEXW
            {
                cbSize = (uint)Marshal.SizeOf<NativeWin32.MONITORINFOEXW>()
            };

            if (NativeWin32.GetMonitorInfoW(hMonitor, ref info))
            {
                uint dpiX = 96;
                uint dpiY = 96;
                if (NativeWin32.GetDpiForMonitor(hMonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint x, out uint y) == 0)
                {
                    dpiX = x;
                    dpiY = y;
                }

                bool isPrimary = (info.dwFlags & NativeWin32.MONITORINFOF_PRIMARY) != 0;
                var bounds = new PixelRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
                var workArea = new PixelRect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
                bool portrait = bounds.Height > bounds.Width;

                string label = isPrimary
                    ? "Écran principal"
                    : portrait ? $"Écran vertical #{index}" : $"Écran #{index}";

                string deviceName = info.szDevice ?? $"DISPLAY{index}";
                int refreshHz = QueryMonitorRefreshRateHz(deviceName);

                results.Add(new MonitorDescriptor
                {
                    Handle = hMonitor,
                    DeviceName = deviceName,
                    FriendlyName = label,
                    Bounds = bounds,
                    WorkArea = workArea,
                    DpiX = dpiX,
                    DpiY = dpiY,
                    IsPrimary = isPrimary,
                    RefreshRateHz = refreshHz
                });
                index++;
            }

            return true;
        }, 0);

        // Sort: primary first, then left-to-right
        results.Sort((a, b) =>
        {
            if (a.IsPrimary != b.IsPrimary) return a.IsPrimary ? -1 : 1;
            return a.Bounds.Left.CompareTo(b.Bounds.Left);
        });

        return results;
    }

    private static int QueryMonitorRefreshRateHz(string deviceName)
    {
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(deviceName, -1 /* ENUM_CURRENT_SETTINGS */, ref dm) && dm.dmDisplayFrequency > 1)
                return Math.Clamp((int)dm.dmDisplayFrequency, 60, 240);
        }
        catch { }
        return 144;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);
}
