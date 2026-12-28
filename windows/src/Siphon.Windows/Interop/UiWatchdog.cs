using System.Diagnostics;
using System.Text;
using Microsoft.UI.Dispatching;
using Siphon.Core;

namespace Siphon.Windows.Interop;

/// <summary>
/// C15：UI 冻结看门狗。UI 线程上的 DispatcherQueueTimer 每秒写入心跳，
/// 后台线程独立监控；超过 30 秒没有心跳时写日志与诊断报告（线程快照、工作集、句柄数、IPC 状态），
/// 恢复后记录恢复时间。这里不生成内存转储，也不伪造任何“已恢复”状态。
/// </summary>
public sealed class UiWatchdog : IDisposable
{
    private const int StallSeconds = 30;

    private readonly DispatcherQueueTimer _heartbeat;
    private readonly Timer _monitor;
    private long _lastBeatTicks;
    private int _stalled;
    private int _disposed;
    private volatile string _ipcStatus = L10n.T("未提供");

    public static UiWatchdog? Current { get; private set; }

    public UiWatchdog(DispatcherQueue dispatcher)
    {
        _lastBeatTicks = Environment.TickCount64;

        _heartbeat = dispatcher.CreateTimer();
        _heartbeat.Interval = TimeSpan.FromSeconds(1);
        _heartbeat.IsRepeating = true;
        _heartbeat.Tick += (_, _) => Beat();
        _heartbeat.Start();

        _monitor = new Timer(_ => Check(), null, 3000, 3000);
        Current = this;
        SiphonLog.Info(L10n.T("UI 冻结看门狗已启动（阈值 30 秒）"));
    }

    public DateTimeOffset? LastBeat { get; private set; } = DateTimeOffset.Now;

    public DateTimeOffset? LastStall { get; private set; }

    public string Status { get; private set; } = L10n.T("运行中");

    public void SetIpcStatus(string status) => _ipcStatus = status;

    private void Beat()
    {
        Volatile.Write(ref _lastBeatTicks, Environment.TickCount64);
        LastBeat = DateTimeOffset.Now;

        if (Interlocked.Exchange(ref _stalled, 0) == 1)
        {
            Status = L10n.T("已恢复");
            LastBeat = DateTimeOffset.Now;
            SiphonLog.Info(L10n.T("UI 心跳恢复，界面重新响应"));
        }
        else if (Status == "已恢复")
        {
            Status = L10n.T("运行中");
        }
    }

    private void Check()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        var idleSeconds = (Environment.TickCount64 - Volatile.Read(ref _lastBeatTicks)) / 1000d;
        if (idleSeconds < StallSeconds)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _stalled, 1, 0) != 0)
        {
            return;
        }

        Status = L10n.T("UI 已冻结约 {0:0} 秒", idleSeconds);
        LastStall = DateTimeOffset.Now;

        var report = BuildReport(idleSeconds);
        SiphonLog.Error(report);
        WriteReport(report);
    }

    private string BuildReport(double idleSeconds)
    {
        var builder = new StringBuilder();
        try
        {
            using var process = Process.GetCurrentProcess();
            builder.AppendLine(L10n.T("UI 冻结诊断 {0:O}", DateTimeOffset.Now));
            builder.AppendLine(L10n.T("无心跳时长：{0:0.0} 秒", idleSeconds));
            builder.AppendLine(L10n.T("进程：{0} (PID {1})", process.ProcessName, process.Id));
            builder.AppendLine(L10n.T("工作集：{0} MB", process.WorkingSet64 / 1024 / 1024));
            builder.AppendLine(L10n.T("句柄数：{0}", process.HandleCount));
            builder.AppendLine(L10n.T("线程数：{0}", process.Threads.Count));
            builder.AppendLine(L10n.T("线程池：工作线程 {0}，", ThreadPool.ThreadCount) +
                               L10n.T("待处理 {0}，已完成 {1}", ThreadPool.PendingWorkItemCount, ThreadPool.CompletedWorkItemCount));
            builder.AppendLine(L10n.T("心跳定时器运行中：{0}", _heartbeat.IsRunning));
            builder.AppendLine(L10n.T("IPC 状态：{0}", _ipcStatus));

            foreach (ProcessThread thread in process.Threads)
            {
                try
                {
                    var waitReason = thread.ThreadState == System.Diagnostics.ThreadState.Wait
                        ? thread.WaitReason.ToString()
                        : "—";
                    builder.AppendLine(
                        L10n.T("  线程 {0} 状态={1} 等待原因={2} CPU={3}", thread.Id, thread.ThreadState, waitReason, thread.TotalProcessorTime));
                }
                catch (Exception ex)
                {
                    builder.AppendLine(L10n.T("  线程 {0} 信息读取失败：{1}", thread.Id, ex.Message));
                }
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine(L10n.T("收集诊断信息失败：{0}", ex.Message));
        }

        return builder.ToString();
    }

    private static void WriteReport(string report)
    {
        try
        {
            Directory.CreateDirectory(SiphonPaths.LogsDir);
            var path = Path.Combine(SiphonPaths.LogsDir,
                $"freeze-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, report, new UTF8Encoding(false));
        }
        catch
        {
            // 诊断报告写入失败时，日志中仍保留完整内容。
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _heartbeat.Stop();
        _monitor.Dispose();
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }
    }
}
