using System.Runtime.InteropServices;

namespace GlassBar.Widgets;

public readonly record struct SystemStatsSnapshot(
    int CpuPercent,
    int RamPercent,
    double RamUsedGb,
    double RamTotalGb);

/// <summary>
/// Ultra-lightweight native Win32 CPU & RAM monitor (GetSystemTimes + GlobalMemoryStatusEx).
/// Zero WMI, zero PerformanceCounters, negligible CPU cost.
/// </summary>
public sealed class SystemStatsProvider
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasBaseline;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public SystemStatsSnapshot Current { get; private set; } = new(0, 0, 0, 0);

    public SystemStatsSnapshot Sample()
    {
        int cpuPct = Current.CpuPercent;

        if (GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            ulong idle = idleFt.ToUInt64();
            ulong kernel = kernelFt.ToUInt64();
            ulong user = userFt.ToUInt64();

            if (_hasBaseline)
            {
                ulong idleDelta = idle - _prevIdle;
                ulong kernelDelta = kernel - _prevKernel;
                ulong userDelta = user - _prevUser;
                ulong total = kernelDelta + userDelta;
                if (total > 0)
                {
                    double busy = Math.Clamp((double)(total - idleDelta) / total, 0.0, 1.0);
                    cpuPct = (int)Math.Round(busy * 100.0);
                }
            }

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasBaseline = true;
        }

        int ramPct = 0;
        double ramUsedGb = 0;
        double ramTotalGb = 0;

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            ramPct = (int)mem.dwMemoryLoad;
            ramTotalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            ramUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
        }

        Current = new SystemStatsSnapshot(cpuPct, ramPct, ramUsedGb, ramTotalGb);
        return Current;
    }
}
