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

/// <summary>
/// 按协议选择引擎：HTTP(S) 默认走多段并发引擎（对齐 macOS HTTPDownloadEngine 的
/// work-stealing / 慢段抢占），显式 engine=native 时回退单流；BT/Magnet/Metalink 走 aria2。
/// </summary>
public sealed class EngineRouter
{
    private readonly NativeHttpEngine _native;
    private readonly SegmentHttpEngine _segment;
    private readonly Aria2Engine _aria2;
    private readonly StreamingEngine _streaming;
    private readonly ExternalToolEngine _external;
    private readonly Ed2kEngine _ed2k;
    private readonly LocalFileEngine _local;
    private readonly ScpRsyncEngine _system;
    private readonly SystemCurlEngine _curl = new();
    private readonly Func<bool> _segmentEnabled;
    private readonly Func<string> _ytDlpPath;

    // B14：HTTP 引擎统一套一层健康度记录；有镜像时再套故障转移。
    private readonly IDownloadEngine _nativeWithHealth;
    private readonly IDownloadEngine _segmentWithHealth;
    private readonly IDownloadEngine _nativeFailover;
    private readonly IDownloadEngine _segmentFailover;

    public EngineRouter(NativeHttpEngine native, Aria2Engine aria2, StreamingEngine streaming,
        ExternalToolEngine external, Ed2kEngine? ed2k = null, LocalFileEngine? local = null,
        ScpRsyncEngine? system = null, SegmentHttpEngine? segment = null,
        Func<bool>? segmentEnabled = null,
        Func<int>? segmentConcurrency = null,
        Func<bool>? mirrorFailoverEnabled = null,
        Func<int>? mirrorTimeoutSeconds = null,
        Func<string>? ytDlpPath = null,
        Func<bool>? githubAccelerateEnabled = null,
        Func<IReadOnlyList<string>>? githubMirrorsProvider = null)
    {
        _native = native;
        // 未显式注入引擎时按配置建默认分段引擎，并把段并发接进来：
        // 旧写法 new SegmentHttpEngine() 会永久用 4 条连接，大文件吃不满带宽。
        _segment = segment ?? new SegmentHttpEngine(null, segmentConcurrency);
        _segmentEnabled = segmentEnabled ?? (() => false);
        _ytDlpPath = ytDlpPath ?? (() => "");
        _aria2 = aria2;
        _streaming = streaming;
        _external = external;
        _ed2k = ed2k ?? new Ed2kEngine();
        _local = local ?? new LocalFileEngine();
        _system = system ?? new ScpRsyncEngine();

        // G4：GitHub / HF 加速竞速内嵌在健康度记录的内层——镜像胜出改写
        // task.Source 后，MirrorHttpEngine 记账的是真实使用的地址。
        var githubEnabled = githubAccelerateEnabled ?? (() => false);
        var githubMirrors = githubMirrorsProvider ?? (() => Array.Empty<string>());
        _nativeWithHealth = new MirrorHttpEngine(
            new GitHubAcceleratorEngine(_native, githubEnabled, githubMirrors));
        _segmentWithHealth = new MirrorHttpEngine(
            new GitHubAcceleratorEngine(_segment, githubEnabled, githubMirrors));
        _nativeFailover = new MirrorFailoverEngine(_nativeWithHealth, mirrorFailoverEnabled, mirrorTimeoutSeconds);
        _segmentFailover = new MirrorFailoverEngine(_segmentWithHealth, mirrorFailoverEnabled, mirrorTimeoutSeconds);
    }

    public IDownloadEngine Resolve(DownloadTask task, string? forcedEngine = null)
    {
        if (task.Protocol == "ed2k" || task.Source.StartsWith("ed2k://", StringComparison.OrdinalIgnoreCase))
        {
            return _ed2k;
        }

        // file: 与 data: 由本地引擎分块复制，不走 aria2。
        if (task.Protocol is "file" or "data" ||
            task.Source.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            task.Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return _local;
        }

        if (task.Protocol is "scp" or "rsync" or "nfs" or "afp" ||
            (!task.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase) && _system.CanHandle(task)))
        {
            return _system;
        }

        // B6：curl 协议族（ftp/sftp/smb/tftp/rtsp/…）由系统 curl.exe 接管。
        if (_curl.CanHandle(task))
        {
            return _curl;
        }

        // HLS / DASH 必须由分片引擎处理，否则会把播放列表当成普通文件下载。
        if (task.Protocol is "hls" or "dash")
        {
            return _streaming;
        }

        if (forcedEngine is "ytdlp" or "yt-dlp" or "gallery-dl" or "gallerydl" or "external")
        {
            return _external;
        }

        if (string.Equals(forcedEngine, "aria2", StringComparison.OrdinalIgnoreCase))
        {
            return _aria2;
        }

        if (string.Equals(forcedEngine, "native", StringComparison.OrdinalIgnoreCase))
        {
            return PickHttp(_nativeWithHealth, _nativeFailover, task);
        }

        if (string.Equals(forcedEngine, "segment", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(forcedEngine, "segment-http", StringComparison.OrdinalIgnoreCase))
        {
            return PickHttp(_segmentWithHealth, _segmentFailover, task);
        }

        if (string.Equals(forcedEngine, "curl", StringComparison.OrdinalIgnoreCase))
        {
            return _curl;
        }

        // K11：带表单体（POST 重放）的任务只有原生引擎支持，其他引擎不重放表单。
        if (!string.IsNullOrEmpty(task.PostData))
        {
            return PickHttp(_nativeWithHealth, _nativeFailover, task);
        }

        // G6：站点级 TLS 指纹——指纹表命中且本机桥接可用的站点，
        // 从一开始就走 yt-dlp 浏览器指纹通道，不等 403 后重试。
        if (task.Protocol is "http" or "https" &&
            SiteFingerprintPolicy.Lookup(task.Source) is not null &&
            TlsFingerprintSupport.ImpersonationTarget(_ytDlpPath()) is not null)
        {
            return _external;
        }

        if (TaskNaming.RequiresAria2(task.Protocol, task.Source))
        {
            return _aria2;
        }

        // B2：开关开启时 HTTP(S) 走多段并发；否则保留 native 单流（完整续传/限速/代理）。
        // 显式 native / segment 已在上文处理。已开始的任务（有 EngineGid 或已下载过）保持 native。
        if (_segmentEnabled() && _segment.CanHandle(task))
        {
            return PickHttp(_segmentWithHealth, _segmentFailover, task);
        }

        return _native.CanHandle(task)
            ? PickHttp(_nativeWithHealth, _nativeFailover, task)
            : _aria2;
    }

    /// <summary>
    /// B14：有镜像的任务走故障转移装饰器，其余走「只记录健康度」的装饰器。
    /// 两者都保持内层引擎名不变，界面显示的引擎仍是 segment / native。
    /// </summary>
    private static IDownloadEngine PickHttp(IDownloadEngine withHealth, IDownloadEngine failover, DownloadTask task)
        => task.Mirrors is { Count: > 0 } mirrors && mirrors.Any(m => !string.IsNullOrWhiteSpace(m))
            ? failover
            : withHealth;
}