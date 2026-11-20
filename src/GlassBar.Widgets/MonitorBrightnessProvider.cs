using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace GlassBar.Widgets;

/// <summary>
/// Real per-monitor hardware backlight brightness controller via Windows DDC/CI (Dxva2.dll).
/// Uses an async coalescing background worker so dragging the brightness bar runs at 120 FPS
/// with zero UI blocking while smoothly updating the monitor's physical backlight.
/// </summary>
public sealed class MonitorBrightnessProvider : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public nint hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(nint hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(nint hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(nint hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    private readonly ConcurrentDictionary<nint, int> _cachedBrightness = new();
    private readonly ConcurrentDictionary<nint, (uint Min, uint Max)> _ranges = new();
    private readonly ConcurrentDictionary<nint, int> _pendingTargets = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _worker;
    private volatile bool _disposed;

    public MonitorBrightnessProvider()
    {
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "GlassBar.DdcCiWorker"
        };
        _worker.Start();
    }

    public void PrimeMonitorsAsync(IEnumerable<nint> monitorHandles)
    {
        var handles = monitorHandles.ToList();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            foreach (nint hMon in handles)
            {
                if (_disposed) return;
                ReadMonitorBrightnessHardware(hMon);
            }
        });
    }

    public int GetBrightness(nint hMonitor)
    {
        if (_cachedBrightness.TryGetValue(hMonitor, out int val))
            return val;

        return ReadMonitorBrightnessHardware(hMonitor);
    }

    public void SetBrightness(nint hMonitor, int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        _cachedBrightness[hMonitor] = clamped;
        _pendingTargets[hMonitor] = clamped;
        _signal.Set();
    }

    public int AdjustBrightness(nint hMonitor, int deltaPercent)
    {
        int current = GetBrightness(hMonitor);
        int next = Math.Clamp(current + deltaPercent, 0, 100);
        SetBrightness(hMonitor, next);
        return next;
    }

    private int ReadMonitorBrightnessHardware(nint hMonitor)
    {
        try
        {
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) && count > 0)
            {
                var arr = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, arr))
                {
                    try
                    {
                        if (GetMonitorBrightness(arr[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                        {
                            _ranges[hMonitor] = (min, max);
                            int pct = (int)Math.Round(((cur - min) / (double)(max - min)) * 100.0);
                            pct = Math.Clamp(pct, 0, 100);
                            _cachedBrightness[hMonitor] = pct;
                            return pct;
                        }
                    }
                    finally
                    {
                        DestroyPhysicalMonitors(count, arr);
                    }
                }
            }
        }
        catch { }

        return _cachedBrightness.GetValueOrDefault(hMonitor, 70);
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            _signal.WaitOne(250);
            if (_disposed) break;

            foreach (nint hMon in _pendingTargets.Keys.ToList())
            {
                if (_pendingTargets.TryRemove(hMon, out int targetPct))
                {
                    WriteMonitorBrightnessHardware(hMon, targetPct);
                }
            }
        }
    }

    private void WriteMonitorBrightnessHardware(nint hMonitor, int percent)
    {
        try
        {
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) && count > 0)
            {
                var arr = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, arr))
                {
                    try
                    {
                        var (min, max) = _ranges.GetValueOrDefault(hMonitor, (0u, 100u));
                        uint hwVal = min + (uint)Math.Round((percent / 100.0) * (max - min));
                        for (int i = 0; i < count; i++)
                            SetMonitorBrightness(arr[i].hPhysicalMonitor, hwVal);
                    }
                    finally
                    {
                        DestroyPhysicalMonitors(count, arr);
                    }
                }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _signal.Set();
        _signal.Dispose();
    }
}
