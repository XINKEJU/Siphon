namespace Siphon.Core;

/// <summary>一次进度采样。</summary>
public readonly record struct TransferProgress(long Downloaded, long Total, double Speed, int Peers);

/// <summary>下载引擎契约。实现只负责搬运字节并报告进度，任务状态由调度器管理。</summary>
public interface IDownloadEngine
{
    string Name { get; }

    bool CanHandle(DownloadTask task);

    /// <summary>
    /// 执行到任务完成。取消时应保留可续传的中间文件后抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken);
}

/// <summary>按协议选择引擎：HTTP(S) 走原生引擎，BT/Magnet/Metalink 走 aria2。</summary>
public sealed class EngineRouter
{
    private readonly NativeHttpEngine _native;
    private readonly Aria2Engine _aria2;

    public EngineRouter(NativeHttpEngine native, Aria2Engine aria2)
    {
        _native = native;
        _aria2 = aria2;
    }

    public IDownloadEngine Resolve(DownloadTask task, string? forcedEngine = null)
    {
        if (task.Protocol == "ed2k")
        {
            throw new NotSupportedException("eD2K 链接尚未在 Windows 版实现（aria2 不支持该协议）。");
        }

        if (string.Equals(forcedEngine, "aria2", StringComparison.OrdinalIgnoreCase))
        {
            return _aria2;
        }

        if (string.Equals(forcedEngine, "native", StringComparison.OrdinalIgnoreCase))
        {
            return _native;
        }

        if (TaskNaming.RequiresAria2(task.Protocol, task.Source))
        {
            return _aria2;
        }

        return _native.CanHandle(task) ? _native : _aria2;
    }
}