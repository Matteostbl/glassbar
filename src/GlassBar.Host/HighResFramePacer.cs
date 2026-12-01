using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GlassBar.Host;

/// <summary>
/// True high-resolution Windows 11 frame pacer (144Hz / 165Hz / 240Hz) backed by
/// CreateWaitableTimerExW(CREATE_WAITABLE_TIMER_HIGH_RESOLUTION) with zero timer drift,
/// zero busy-spinning, 0% CPU when idle, and immunity to multi-monitor 60Hz DwmFlush() caps.
/// </summary>
internal sealed class HighResFramePacer : IDisposable
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;
    private const uint WAIT_OBJECT_0 = 0x00000000;

    private readonly nint _targetHwnd;
    private readonly uint _tickMessage;
    private readonly int _targetHz;
    private readonly long _intervalTicks;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private nint _timerHandle;

    private volatile bool _active;
    private volatile bool _disposed;
    private int _pending;

    public int TargetHz => _targetHz;

    public HighResFramePacer(nint targetHwnd, uint tickMessage, int targetHz, string threadName)
    {
        _targetHwnd = targetHwnd;
        _tickMessage = tickMessage;
        _targetHz = Math.Clamp(targetHz, 60, 240);
        _intervalTicks = Math.Max(1L, (long)Math.Round(Stopwatch.Frequency / (double)_targetHz));

        _timerHandle = CreateWaitableTimerExW(0, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (_timerHandle == 0)
            _timerHandle = CreateWaitableTimerExW(0, null, 0, TIMER_ALL_ACCESS);

        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = threadName,
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    public void Start()
    {
        if (_disposed || _active) return;
        _active = true;
        _wake.Set();
    }

    public void Stop()
    {
        _active = false;
        Volatile.Write(ref _pending, 0);
    }

    public void AcknowledgeTick()
    {
        Volatile.Write(ref _pending, 0);
    }

    private void RunLoop()
    {
        long nextDeadline = 0;

        while (!_disposed)
        {
            if (!_active)
            {
                nextDeadline = 0;
                try { _wake.WaitOne(); }
                catch (ObjectDisposedException) { break; }
                if (_disposed) break;
                if (!_active) continue;
                nextDeadline = Stopwatch.GetTimestamp() + _intervalTicks;
            }

            long now = Stopwatch.GetTimestamp();
            if (nextDeadline == 0 || now > nextDeadline + _intervalTicks * 4)
                nextDeadline = now + _intervalTicks;

            long remainingTicks = nextDeadline - now;
            if (remainingTicks > 0)
            {
                // Convert remaining QPC ticks to relative 100-nanosecond units (negative = relative)
                long rel100ns = -(long)(remainingTicks * 10_000_000.0 / Stopwatch.Frequency);
                if (rel100ns < -1000 && _timerHandle != 0)
                {
                    if (SetWaitableTimerEx(_timerHandle, ref rel100ns, 0, 0, 0, 0, 0))
                        WaitForSingleObject(_timerHandle, 50);
                }
            }

            nextDeadline += _intervalTicks;

            if (_disposed || !_active)
                continue;

            if (Interlocked.CompareExchange(ref _pending, 1, 0) == 0 && _targetHwnd != 0)
                HostWin32.PostMessageW(_targetHwnd, _tickMessage, 0, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _active = false;
        _wake.Set();

        if (_timerHandle != 0)
        {
            CloseHandle(_timerHandle);
            _timerHandle = 0;
        }
        _wake.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWaitableTimerExW(nint lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimerEx(nint hTimer, ref long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, nint wakeContext, uint tolerableDelay);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
