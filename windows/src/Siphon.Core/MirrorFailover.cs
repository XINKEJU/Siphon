using System.Diagnostics;

namespace Siphon.Core;

/// <summary>
/// B14：多 CDN 故障转移。
///
/// 同一文件有多个镜像时，按主机健康度 + 历史吞吐 + 冷却状态排序，逐个尝试；
/// 单个镜像超时即切下一个（aria2 的 <c>mayRetryWithIncreasedTimeout</c> 语义），
/// 全部失败才把最后一次的真实错误抛给调度器。健康度由内层
/// <see cref="MirrorHttpEngine"/> 在一次真实传输结束后记录，本类不重复计数。
///
/// 没有镜像的任务（Mirrors 为空）不会进入本类，行为与旧版本完全一致。
/// </summary>
public sealed class MirrorFailoverEngine : IDownloadEngine
{
    private readonly IDownloadEngine _inner;
    private readonly Func<bool> _enabled;
    private readonly Func<int> _attemptTimeoutSeconds;
    private static readonly MirrorSelector Selector = new();

    public MirrorFailoverEngine(
        IDownloadEngine inner,
        Func<bool>? enabled = null,
        Func<int>? attemptTimeoutSeconds = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _enabled = enabled ?? (() => true);
        _attemptTimeoutSeconds = attemptTimeoutSeconds ?? (() => 30);
    }

    public string Name => _inner.Name;

    public bool CanHandle(DownloadTask task) => _inner.CanHandle(task);

    /// <summary>主地址 + 镜像，去重后按健康度排序。</summary>
    public static IReadOnlyList<string> RankCandidates(DownloadTask task)
    {
        var urls = new List<string> { task.Source };
        foreach (var mirror in task.Mirrors)
        {
            if (!string.IsNullOrWhiteSpace(mirror))
            {
                urls.Add(mirror.Trim());
            }
        }

        return Selector.Ranked(urls.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public IReadOnlyList<string> Candidates(DownloadTask task) => RankCandidates(task);

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var candidates = Candidates(task);
        if (candidates.Count <= 1 || !_enabled())
        {
            await _inner.RunAsync(task, progress, cancellationToken).ConfigureAwait(false);
            return;
        }

        var timeoutSeconds = Math.Clamp(_attemptTimeoutSeconds(), 5, 600);
        var failures = new List<string>(candidates.Count);
        Exception? last = null;
        var originalSource = task.Source;

        try
        {
            for (var index = 0; index < candidates.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = candidates[index];

                // 直接改真实任务的 Source（而不是副本），否则引擎写回的进度/字节数会丢在副本里。
                task.Source = url;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                var watch = Stopwatch.StartNew();
                try
                {
                    await _inner.RunAsync(task, progress, cts.Token).ConfigureAwait(false);
                    watch.Stop();
                    SiphonLog.Info(L10n.T("镜像下载成功：{0}（第 {1}/{2} 个候选，{3:0.0}s）", url, index + 1, candidates.Count, watch.Elapsed.TotalSeconds));
                    return;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    watch.Stop();
                    failures.Add(L10n.T("超时 {0}s：{1}", timeoutSeconds, url));
                    last = new TimeoutException(L10n.T("镜像 {0} 在 {1}s 内未完成", url, timeoutSeconds));
                }
                catch (Exception ex)
                {
                    watch.Stop();
                    failures.Add($"{ex.Message}：{url}");
                    last = ex;
                }

                // 换镜像前把这一轮的部分进度交回去，界面不会停在旧数字上。
                progress.Report(new TransferProgress(task.Downloaded, task.Total, 0, 0));
            }
        }
        finally
        {
            // 任务始终记录用户输入的主地址，成功与否都不把镜像写回任务。
            task.Source = originalSource;
        }

        throw new InvalidOperationException(
            L10n.T("全部 {0} 个镜像均失败。{1}", candidates.Count, string.Join("；", failures)), last);
    }
}
