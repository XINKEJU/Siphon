using System.Runtime.InteropServices;

namespace Siphon.Core;

/// <summary>
/// C10：Windows 可唤醒等待定时器（RTC）。
///
/// 用 CreateWaitableTimerEx + SetWaitableTimer(fResume=true) 让系统在睡眠中按调度
/// 时间恢复；定时器到期后由后台线程触发回调。是否需要电源策略允许唤醒取决于系统
/// 设置与硬件，失败时会把 Win32 错误原样返回，不假装已设置。
/// </summary>
public sealed class RtcWakeTimer : IDisposable
{
    private const uint CreateWaitableTimerManualReset = 0x00000001;
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;
    private const uint Infinite = 0xFFFFFFFF;
    private const uint WaitObject0 = 0;

    private readonly object _gate = new();
    private IntPtr _timer;
    private IntPtr _cancelEvent;
    private Thread? _thread;
    private bool _disposed;

    public event Action? Elapsed;

    public bool IsArmed
    {
        get
        {
            lock (_gate)
            {
                return _timer != IntPtr.Zero;
            }
        }
    }

    /// <summary>设置一次性唤醒时间；已有定时器会先取消。</summary>
    public bool Arm(DateTimeOffset due, out string? error)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                error = L10n.T("RTC 定时器已释放");
                return false;
            }

            DisarmLocked();

            var timer = CreateWaitableTimerExW(IntPtr.Zero, null,
                CreateWaitableTimerManualReset | CreateWaitableTimerHighResolution, TimerAllAccess);
            if (timer == IntPtr.Zero)
            {
                error = L10n.T("CreateWaitableTimerEx 失败：{0}", Marshal.GetLastWin32Error());
                return false;
            }

            var cancel = CreateEventW(IntPtr.Zero, true, false, null);
            if (cancel == IntPtr.Zero)
            {
                CloseHandle(timer);
                error = L10n.T("CreateEvent 失败：{0}", Marshal.GetLastWin32Error());
                return false;
            }

            var seconds = (due.ToUniversalTime() - DateTimeOffset.UtcNow).TotalSeconds;
            var dueIn100Ns = -(long)(Math.Max(0.2, seconds) * 10_000_000d);
            if (!SetWaitableTimer(timer, ref dueIn100Ns, 0, IntPtr.Zero, IntPtr.Zero, true))
            {
                var code = Marshal.GetLastWin32Error();
                CloseHandle(timer);
                CloseHandle(cancel);
                error = code switch
                {
                    5 => L10n.T("SetWaitableTimer 被拒绝（权限不足或系统禁止唤醒定时器）"),
                    87 => L10n.T("SetWaitableTimer 参数无效"),
                    _ => L10n.T("SetWaitableTimer 失败：{0}", code)
                };
                return false;
            }

            _timer = timer;
            _cancelEvent = cancel;
            _thread = new Thread(() => WaitLoop(timer, cancel))
            {
                IsBackground = true,
                Name = "Siphon RTC wake"
            };
            _thread.Start();
            error = null;
            return true;
        }
    }

    private void WaitLoop(IntPtr timer, IntPtr cancel)
    {
        var handles = new[] { timer, cancel };
        var result = WaitForMultipleObjects(2, handles, false, Infinite);
        if (result == WaitObject0)
        {
            try
            {
                Elapsed?.Invoke();
            }
            catch (Exception ex)
            {
                SiphonLog.Exception(L10n.T("RTC 定时器回调失败"), ex);
            }
        }
    }

    public void Disarm()
    {
        lock (_gate)
        {
            DisarmLocked();
        }
    }

    private void DisarmLocked()
    {
        if (_timer != IntPtr.Zero)
        {
            CancelWaitableTimer(_timer);
        }

        if (_cancelEvent != IntPtr.Zero)
        {
            SetEvent(_cancelEvent);
        }

        var thread = _thread;
        _thread = null;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            try
            {
                thread.Join(1000);
            }
            catch
            {
                // 线程已结束。
            }
        }

        if (_timer != IntPtr.Zero)
        {
            CloseHandle(_timer);
            _timer = IntPtr.Zero;
        }

        if (_cancelEvent != IntPtr.Zero)
        {
            CloseHandle(_cancelEvent);
            _cancelEvent = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisarmLocked();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name,
        uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period,
        IntPtr completionRoutine, IntPtr completionArg, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelWaitableTimer(IntPtr timer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset,
        bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetEvent(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles,
        bool waitAll, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
