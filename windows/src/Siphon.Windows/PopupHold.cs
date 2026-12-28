using Microsoft.UI.Dispatching;
using Siphon.Windows.Interop;

namespace Siphon.Windows;

/// <summary>
/// A18：播放（全屏 D3D）或演示时弹窗先等一等。要弹的窗口记在队列里，每 3 秒复查一次系统状态，
/// 解除后按原顺序补弹；查询失败时直接弹。
/// </summary>
internal sealed class PopupHold : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private readonly DispatcherQueue _queue;
    private readonly List<Action> _held = new();
    private DispatcherQueueTimer? _timer;

    public PopupHold(DispatcherQueue queue)
    {
        _queue = queue;
    }

    public int HeldCount => _held.Count;

    public bool IsHolding => UserNotificationState.ShouldHoldPopups();

    public void ShowOrHold(Action show)
    {
        if (!IsHolding)
        {
            show();
            return;
        }

        _held.Add(show);
        if (_timer is null)
        {
            _timer = _queue.CreateTimer();
            _timer.Interval = PollInterval;
            _timer.Tick += OnTick;
        }

        if (!_timer.IsRunning)
        {
            _timer.Start();
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (IsHolding)
        {
            return;
        }

        sender.Stop();
        var pending = _held.ToArray();
        _held.Clear();
        foreach (var show in pending)
        {
            show();
        }
    }

    public void Dispose()
    {
        _timer?.Stop();
    }
}
