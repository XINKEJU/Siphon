using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>多段并发下载结果。</summary>
public sealed record SegmentHttpResult(long Bytes, int Segments, string Sha256, bool RangeSupported,
    string? FinalPath = null);

/// <summary>
/// B2：多段并发原生 HTTP 下载引擎（work-stealing + 慢段抢占）。
///
/// - HEAD/Range 探测（GET Range 0-0，206 即支持）取得总长与 Accept-Ranges 支持性；
/// - 服务器不支持 Range 时回退单流下载，明确报告 RangeSupported=false；
/// - 分段调度采用 work-stealing：先取未开始的分段；没有未开始分段时，
///   抢占当前剩余字节最多的在途分段（慢段的代理指标）的尾半段继续下载；
/// - 慢段抢占：分段耗时超过 slowSegmentSeconds，或过宽限期后速率低于
///   SlowRateBytesPerSecond（64 KB/s），该分段剩余区间被重新放回队列分派；
///   一个分段被抢占超过 MaxPreemptions 次后判定整任务失败，不做静默死循环；
/// - 所有分段字节经 RandomAccess 预分配随机写入 .siphon-seg-part，
///   每次写入完成后才发布推进偏移，抢占/窃取按“已发布偏移”切分，重叠区间重写相同字节，结果一致；
/// - 进度经 IProgress&lt;TransferProgress&gt; 按 200ms 节流上报；完成后计算 SHA-256 并原子改名落盘。
/// </summary>
public sealed class SegmentHttpEngine : IDownloadEngine
{
    public const string PartSuffix = ".siphon-seg-part";
    private const int MaxSegments = 64;
    // E11：连接数上限从 32 解锁至 128（MDM 契约 E11）。段数切分上限仍是
    // SegmentAdvisor.MaxSegments=64，两者语义不同：这里限制的是「同时有多少条
    // 连接在拉」，由 work-stealing 把 64 个初始段分给任意数量的连接。
    private const int MaxConnections = 128;
    private const int MaxRetries = 3;
    private const int MaxPreemptions = 8;
    private const long MinStealBytes = 4 * 1024 * 1024;
    private const long SlowRateBytesPerSecond = 64 * 1024;
    private const double SlowGraceSeconds = 3;
    private const double ReportIntervalMs = 200;
    // G3（对标 Ghost-Downloader-3 STALL_TAKEOVER_SECONDS=5）：曾有进展的分段
    // 停滞超过该秒数（最后写入后一个字节都没来）即被看门狗取消连接，剩余区间
    // 释放回队列由任意连接重新领取。兜底的 CancelAfter（≥600s）只留给从未
    // 出进展的连接（握手/首字节阶段），不再让死连接占住区间几分钟。
    private const int StalledTakeoverSeconds = 5;
    private const int WatchdogIntervalMs = 1000;

    private static readonly HttpClient Client = CreateClient();

    private readonly HttpClient _http;
    private readonly Func<int> _concurrencyProvider;

    public string Name => "segment-http";

    public bool CanHandle(DownloadTask task) => task.Protocol is "http" or "https";

    /// <summary>
    /// 与 NativeHttpEngine 一致的默认构造；可注入 HttpClient 便于测试。
    /// concurrencyProvider 由路由层注入（读 config.SegmentConcurrency），
    /// 为空时回退 4 保持旧行为。旧实现的 RunAsync 不传 concurrency，永远用默认 4，
    /// 多核机器上并行度被锁死，是大文件「开了分段也不见快」的直接原因。
    /// </summary>
    public SegmentHttpEngine(HttpClient? httpClient = null, Func<int>? concurrencyProvider = null)
    {
        _http = httpClient ?? Client;
        _concurrencyProvider = concurrencyProvider ?? (() => 4);
    }

    /// <summary>探测 Range 支持性与文件总长。</summary>
    public async Task<(bool RangeSupported, long Total)> ProbeAsync(string url,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException(L10n.T("url 必须是绝对地址"), nameof(url));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        ApplyHeaders(request, headers);
        var http = await ResolveClientAsync(url, cancellationToken).ConfigureAwait(false);
        using var ownedHttp = ReferenceEquals(http, _http) ? null : http;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var total = response.Content.Headers.ContentRange?.Length
                        ?? ParseContentRangeTotal(response.Content.Headers.TryGetValues("Content-Range", out var values)
                            ? values.FirstOrDefault() : null);
            if (total is > 0)
            {
                return (true, total.Value);
            }

            throw new InvalidDataException(L10n.T("Range 探测返回 206 但缺少 Content-Range 总长度"));
        }

        if (response.IsSuccessStatusCode)
        {
            var length = response.Content.Headers.ContentLength;
            if (length is > 0)
            {
                return (false, length.Value);
            }

            return (false, 0); // 总长未知，交由单流下载按实际到达字节处理。
        }

        throw new HttpRequestException(L10n.T("Range 探测返回 HTTP {0} {1}", (int)response.StatusCode, response.ReasonPhrase));
    }

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        if (!CanHandle(task))
        {
            throw new NotSupportedException(L10n.T("segment-http 引擎只支持 http/https：{0}", task.Source));
        }

        if (string.IsNullOrWhiteSpace(task.Destination))
        {
            throw new InvalidOperationException(L10n.T("任务缺少保存路径"));
        }

        var directory = Path.GetDirectoryName(task.Destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException(L10n.T("任务保存路径无效"));
        }

        var result = await DownloadAsync(
            task.Source,
            task.Destination,
            concurrency: _concurrencyProvider(),
            headers: task.Headers,
            overwrite: string.Equals(task.ConflictPolicy, "overwrite", StringComparison.OrdinalIgnoreCase),
            progress: progress,
            cancellationToken: cancellationToken,
            urlProvider: () => task.Source).ConfigureAwait(false);

        if (result.FinalPath is not null)
        {
            task.Destination = result.FinalPath;
        }

        // 与 macOS 全文件校验口径一致：分段/单流回退完成后都跑同一套 ChecksumVerifier。
        if (!string.IsNullOrWhiteSpace(task.Checksum))
        {
            try
            {
                ChecksumVerifier.VerifyAndDescribe(task.Checksum, task.Destination);
            }
            catch (Exception ex)
            {
                TryDelete(result.FinalPath ?? task.Destination);
                throw new InvalidDataException(ex.Message, ex);
            }
        }

        task.Total = result.Bytes;
        task.Downloaded = result.Bytes;
        progress.Report(new TransferProgress(result.Bytes, result.Bytes, 0, 0));
    }

    /// <summary>多段并发下载入口（service 与引擎共用）。</summary>
    /// <remarks>
    /// G2 relink：<paramref name="urlProvider"/> 每条新 Range 请求都重新取址
    /// （引擎持有 <see cref="DownloadTask"/> 引用时传 <c>() =&gt; task.Source</c>），
    /// 运行中换源在下一次分段边界无缝生效，已下进度不丢。校验（新地址总长与
    /// Range 支持）由调用方在换址前完成——这里只按当前地址尽力请求。
    /// </remarks>
    public async Task<SegmentHttpResult> DownloadAsync(string url, string destination,
        int segments = 0,
        int concurrency = 4,
        IReadOnlyDictionary<string, string>? headers = null,
        int slowSegmentSeconds = 0,
        long minFreeBytes = 0,
        bool overwrite = false,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default,
        Func<string>? urlProvider = null)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException(L10n.T("destination 不能为空"), nameof(destination));
        }

        var urlGetter = urlProvider ?? (() => url);
        var (rangeSupported, total) = await ProbeAsync(url, headers, cancellationToken).ConfigureAwait(false);

        // 借鉴 FluxDown segment_advisor：0 表示自动分段，按文件大小、逻辑核数与该主机的
        // 历史 EWMA 吞吐算出一个连接上限；显式传入正数时仍可手工覆盖。
        var host = Uri.TryCreate(url, UriKind.Absolute, out var parsedUrl) ? parsedUrl.Host : "";
        var bandwidth = 0d;
        if (segments <= 0 && host.Length > 0)
        {
            bandwidth = HostHealthStore.Shared.Get(host)?.EwmaBytesPerSecond ?? 0d;
        }

        var advice = segments > 0
            ? new SegmentAdvice(Math.Clamp(segments, 1, MaxSegments), L10n.T("调用方显式指定段数"))
            : SegmentAdvisor.Advise(total, rangeSupported, bandwidth);
        var effectiveSegments = advice.Segments;
        var adaptive = segments <= 0;
        // E9 每主机学习上限：连续 2 次失败后指数退避冷却，期间把并发压到 1–2；
        // 冷却以 10 分钟观察窗为准（失败后 15s→30s→…≤300s，成功即重置）。
        var requestedConcurrency = Math.Clamp(concurrency <= 0 ? 4 : concurrency, 1, MaxConnections);
        var learned = host.Length > 0 && HostHealthStore.Shared.IsInCooldown(host)
            ? HostHealthStore.Shared.SuggestedConnections(host, requestedConcurrency)
            : requestedConcurrency;
        // 界面分段图从这里起就能显示"计划段数 + 决策依据"，不必等第一个字节落盘。
        SegmentTelemetry.Start(url, destination, total, effectiveSegments, adaptive,
            learned != requestedConcurrency
                ? L10n.T("{0}；主机处于限流窗口，并发 {1}→{2}", advice.Reason, requestedConcurrency, learned)
                : advice.Reason);

        var directory = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var disk = DiskGuard.Check(destination, total, minFreeBytes);
        if (!disk.Ok)
        {
            throw new DiskGuardException(disk.Error ?? L10n.T("磁盘剩余空间不足"));
        }

        var partPath = destination + PartSuffix;
        TryDelete(partPath);

        int usedSegments;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!rangeSupported || total <= 0 || total < 2 * MinStealBytes)
            {
                SegmentTelemetry.Report(url, destination, total, 1, adaptive, advice.Reason,
                    new[] { new SegmentSlice(0, Math.Max(total - 1, 0), 0) });
                await CopyWholeAsync(urlGetter, partPath, total, headers, progress, cancellationToken)
                    .ConfigureAwait(false);
                usedSegments = 1;
            }
            else
            {
                usedSegments = await RunSegmentedAsync(urlGetter, partPath, destination, total,
                    Math.Clamp(effectiveSegments, 1, MaxSegments),
                    effectiveSegments, adaptive, advice.Reason,
                    Math.Clamp(learned, 1, MaxConnections),
                    headers, slowSegmentSeconds, progress, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (host.Length > 0 && ex is not OperationCanceledException)
        {
            // E9：失败上报，驱动「连续超时→限流」学习曲线。
            HostHealthStore.Shared.RecordFailure(host, ex.Message);
            SegmentTelemetry.Clear(url, destination);
            TryDelete(partPath);
            throw;
        }
        catch
        {
            SegmentTelemetry.Clear(url, destination);
            TryDelete(partPath);
            throw;
        }

        watch.Stop();
        if (host.Length > 0)
        {
            HostHealthStore.Shared.RecordSuccess(host, total > 0 ? total : 0, watch.Elapsed.TotalSeconds);
        }

        var sha256 = ComputeSha256(partPath);
        var finalPath = overwrite || !File.Exists(destination)
            ? destination
            : TaskNaming.UniquePath(directory!, Path.GetFileName(destination));
        File.Move(partPath, finalPath, overwrite);
        SegmentTelemetry.Complete(url, destination, total, usedSegments, adaptive, advice.Reason);
        return new SegmentHttpResult(
            new FileInfo(finalPath).Length, usedSegments, sha256, rangeSupported, finalPath);
    }

    // ------------------------------------------------------------------
    // 分段调度核心
    // ------------------------------------------------------------------

    private sealed class SegmentState
    {
        public int Id;
        public long Start;       // 归属区间起点；work-stealing 拆分后用于界面还原每段的范围
        public long Cursor;      // 已持久化写入到的偏移（含起点推进），发布于写入成功之后
        public long End;         // 当前归属区间的包含端
        public bool Claimed;
        public int Preemptions;
        public DateTimeOffset? LastProgressUtc; // G3：最后一次成功写入的时刻；null = 尚无进展
        public CancellationTokenSource? Cts;
    }

    private async Task<int> RunSegmentedAsync(Func<string> urlProvider, string partPath, string destination,
        long total, int segments, int plannedSegments, bool adaptive, string reason,
        int concurrency, IReadOnlyDictionary<string, string>? headers, int slowSegmentSeconds,
        IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        // 代理解析与界面标识用首地址；后续每条请求的实际地址由 urlProvider 现取（G2 relink）。
        var url = urlProvider();
        // B13：分段请求必须走同一个代理客户端，否则每个分段都会直连。
        var http = await ResolveClientAsync(url, ct).ConfigureAwait(false);
        using var ownedHttp = ReferenceEquals(http, _http) ? null : http;

        var upperBound = (int)Math.Min(Math.Max(total, 1), int.MaxValue);
        var count = Math.Clamp(segments, 1, Math.Min(MaxSegments, upperBound));
        var chunk = total / count;
        var states = new List<SegmentState>(count);
        long cursor = 0;
        for (var i = 0; i < count; i++)
        {
            var end = i == count - 1 ? total - 1 : Math.Min(cursor + chunk - 1, total - 1);
            if (end < cursor)
            {
                break;
            }

            states.Add(new SegmentState { Id = i, Start = cursor, Cursor = cursor, End = end });
            cursor = end + 1;
        }

        var gate = new object();
        Exception? failure = null;
        long written = 0;
        var fileHandle = File.OpenHandle(partPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        // E5 稀疏 part：先标稀疏再把逻辑长度扩到最终大小，随机写不必反复扩展文件、
        // 也不落物理簇；不支持稀疏的卷（FAT32/exFAT/网络盘）静默回退，绝不中断下载。
        try
        {
            if (total > 0 && SparseFile.TryEnableSparse(fileHandle))
            {
                RandomAccess.SetLength(fileHandle, total);
            }
        }
        catch
        {
            // 预分配失败按普通文件继续。
        }

        var progressWatch = Stopwatch.StartNew();
        long lastReported = 0;
        var progressGate = new object();

        void Report(long current)
        {
            double speed;
            lock (progressGate)
            {
                if (progressWatch.ElapsedMilliseconds < ReportIntervalMs)
                {
                    return;
                }

                speed = (current - lastReported) * 1000.0
                        / Math.Max(progressWatch.ElapsedMilliseconds, 1);
                lastReported = current;
                progressWatch.Restart();
            }

            progress?.Report(new TransferProgress(current, total, speed, 0));
            PublishSegments();
        }

        // 把 work-stealing 之后的真实分段边界发布给界面：段数会随抢占动态增长，
        // 每格宽度按字节区间长度分配，填充比例按已落盘 cursor 计算。
        void PublishSegments()
        {
            List<SegmentSlice> slices;
            lock (gate)
            {
                slices = states.Select(s => new SegmentSlice(
                    s.Start, s.End, Math.Clamp(s.Cursor, s.Start, s.End + 1))).ToList();
            }

            SegmentTelemetry.Report(url, destination, total, plannedSegments, adaptive, reason, slices);
        }

        try
        {
            async Task AttemptAsync(SegmentState state)
            {
                var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // 兜底超时：防止连接完全停滞导致读阻塞永不返回；
                // 到期按“抢占”处理——剩余区间重新入队（受 MaxPreemptions 约束）。
                cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(slowSegmentSeconds * 4, 600)));
                long cursorLocal;
                long endLocal;
                lock (gate)
                {
                    cursorLocal = state.Cursor;
                    endLocal = state.End;
                    state.Cts = cts;
                    state.LastProgressUtc = null; // 新领取：停滞计时从首个字节重新起算
                }

                var attemptWatch = Stopwatch.StartNew();
                try
                {
                for (var attempt = 0; attempt <= MaxRetries; attempt++)
                {
                    try
                    {
                        // G2 relink：每次新请求（重试 / 抢占后重新领取）都重新取址，
                        // 运行中换源在下一条连接无缝生效；校验由换址方负责。
                        var requestUrl = urlProvider();
                        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(requestUrl));
                        request.Headers.Range = new RangeHeaderValue(cursorLocal, endLocal);
                        ApplyHeaders(request, headers);
                        using var response = await http.SendAsync(request,
                            HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                        if ((int)response.StatusCode is < 200 or >= 300)
                        {
                            throw new HttpRequestException(
                                L10n.T("分段 {0} 返回 HTTP {1}", state.Id, (int)response.StatusCode));
                        }

                        var expected = endLocal - cursorLocal + 1;
                        if (response.Content.Headers.ContentLength is { } length && length != expected)
                        {
                            throw new InvalidDataException(
                                L10n.T("分段 {0} 长度不符：期望 {1}，响应 {2}", state.Id, expected, length));
                        }

                        // RFC 9110 §14.4（对标 Ghost matchRange）：206 回包必须与请求的
                        // Range 区间一致，防止代理/镜像偷换内容后把错误字节写进正确偏移。
                        if (response.StatusCode == HttpStatusCode.PartialContent &&
                            response.Content.Headers.ContentRange?.From is { } from && from != cursorLocal)
                        {
                            throw new InvalidDataException(
                                L10n.T("分段 {0} Content-Range 区间不匹配：请求起点 {1}，响应起点 {2}",
                                    state.Id, cursorLocal, from));
                        }

                            await using var network = await response.Content
                                .ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                            var buffer = new byte[256 * 1024];
                            long offset = cursorLocal;
                            long attemptBytes = 0;
                            while (true)
                            {
                                // 慢段抢占：分段超时 / 低于阈值速率 → 放弃剩余区间回队重分派。
                                var elapsed = attemptWatch.Elapsed.TotalSeconds;
                                var slow = slowSegmentSeconds > 0 && elapsed >= slowSegmentSeconds;
                                if (!slow && elapsed >= SlowGraceSeconds)
                                {
                                    slow = attemptBytes / elapsed < SlowRateBytesPerSecond;
                                }

                                if (slow)
                                {
                                    lock (gate)
                                    {
                                        state.Preemptions++;
                                        if (state.Preemptions > MaxPreemptions)
                                        {
                                            failure ??= new InvalidDataException(
                                                L10n.T("分段 {0} 已被抢占 {1} 次", state.Id, state.Preemptions) +
                                                L10n.T("（超时 {0}s 或速率 < {1} B/s），判定链路不可用", slowSegmentSeconds, SlowRateBytesPerSecond));
                                        }
                                    }

                                    return;
                                }

                                var read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token)
                                    .ConfigureAwait(false);
                                if (read == 0)
                                {
                                    break;
                                }

                                await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, read), offset, cts.Token)
                                    .ConfigureAwait(false);
                                offset += read;
                                attemptBytes += read;
                                Interlocked.Add(ref written, read);
                                lock (gate)
                                {
                                    state.Cursor = offset; // 只有写入成功后才发布推进
                                    state.LastProgressUtc = DateTimeOffset.UtcNow; // G3：供看门狗判定停滞
                                }

                                Report(Interlocked.Read(ref written));
                            }

                            if (offset <= endLocal)
                            {
                                throw new IOException(
                                    L10n.T("分段 {0} 连接提前结束：{1}/{2} 字节", state.Id, offset - cursorLocal, expected));
                            }

                            return; // 本区间完成
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // 被 work-stealing 抢占或兜底超时：剩余区间留在 state（Cursor 已发布），回队重分派。
                            lock (gate)
                            {
                                state.Preemptions++;
                                if (state.Preemptions > MaxPreemptions)
                                {
                                    failure ??= new InvalidDataException(
                                        L10n.T("分段 {0} 被抢占 {1} 次，判定链路不可用", state.Id, state.Preemptions));
                                }
                            }

                            return;
                        }
                        catch (OperationCanceledException)
                        {
                            throw; // 全局取消
                        }
                        catch (Exception) when (attempt < MaxRetries)
                        {
                            await Task.Delay(RetryPolicy.DelayFor(attempt), ct).ConfigureAwait(false);
                        }
                    }

                    throw new HttpRequestException(L10n.T("分段 {0} 重试 {1} 次后仍失败", state.Id, MaxRetries));
                }
                finally
                {
                    lock (gate)
                    {
                        state.Cts = null;
                        state.Claimed = false; // 剩余区间（若有）重新可被领取
                    }

                    cts.Dispose();
                }
            }

            async Task WorkerLoopAsync(int workerId)
            {
                while (true)
                {
                    SegmentState? mine = null;
                    CancellationTokenSource? victimCts = null;
                    lock (gate)
                    {
                        if (failure is not null)
                        {
                            throw failure;
                        }

                        // 先取未开始的分段（最慢/最早未完成优先）。
                        mine = states.FirstOrDefault(s => !s.Claimed && s.Cursor <= s.End);
                        if (mine is not null)
                        {
                            mine.Claimed = true;
                        }
                        else
                        {
                            // work-stealing：所有分段都在途时，抢占剩余最多的分段（最慢段的代理指标）的尾半段。
                            var victim = states
                                .Where(s => s.Claimed
                                            && s.Cursor <= s.End
                                            && s.End - s.Cursor + 1 >= 2 * MinStealBytes
                                            && s.Preemptions <= MaxPreemptions)
                                .OrderByDescending(s => s.End - s.Cursor)
                                .FirstOrDefault();
                            if (victim is not null)
                            {
                                var remaining = victim.End - victim.Cursor + 1;
                                var mid = victim.Cursor + remaining / 2 - 1;
                                // 借鉴 MDM planner.rs：切分点 4 KiB 对齐，并保证两半都不小于
                                // min_split，避免切出碎片段导致连接反复重开。
                                var alignedMid = SegmentAdvisor.AlignSplit(
                                    mid, victim.Cursor, victim.End, SegmentAdvisor.MinSplitBytes);
                                if (alignedMid >= 0)
                                {
                                    mid = alignedMid;
                                    var tail = new SegmentState
                                    {
                                        Id = victim.Id,
                                        Start = mid + 1,
                                        Cursor = mid + 1,
                                        End = victim.End,
                                        Claimed = true,
                                        Preemptions = victim.Preemptions + 1
                                    };
                                    victim.End = mid;
                                    victim.Preemptions++;
                                    states.Add(tail);
                                    victimCts = victim.Cts; // 让原 worker 在下一个安全点让出
                                    mine = tail;
                                }
                            }
                        }
                    }

                    // 必须在锁外 Cancel：取消回调可能内联执行并再次竞争同一把锁。
                    victimCts?.Cancel();

                    if (mine is null)
                    {
                        var allDone = false;
                        lock (gate)
                        {
                            allDone = failure is not null || states.All(s => s.Cursor > s.End);
                        }

                        if (allDone)
                        {
                            return;
                        }

                        // 还有分段在途：短暂等待后再试（可能在途段会失败回队）。
                        await Task.Delay(50, ct).ConfigureAwait(false);
                        continue;
                    }

                    await AttemptAsync(mine).ConfigureAwait(false);
                }
            }

            // E3 单连接起步（对齐 MDM「第一条连接持续流式读，其余并行」）：首条连接
            // 立即开跑，其余连接按每批 4 个、间隔 500ms 渐进加入。work-stealing 语义
            // 不变——后加入的连接直接从队列抢单未完成的区间。小文件（<32MB）或
            // 连接数 <4 时不启用：全部并行收益更大，渐进只会白加延迟。
            var ramp = total >= 32L * 1024 * 1024 && Math.Min(concurrency, count) >= 4;
            if (ramp)
            {
                reason += L10n.T("；单连接起步、渐进加连（E3）");
            }

            var workerCount = Math.Min(concurrency, count);
            var workers = new List<Task>(workerCount);
            for (var workerId = 0; workerId < workerCount; workerId++)
            {
                var id = workerId;
                var delay = ramp && workerId > 0
                    ? TimeSpan.FromMilliseconds(500 * (workerId / 4))
                    : TimeSpan.Zero;
                workers.Add(Task.Run(async () =>
                {
                    if (delay > TimeSpan.Zero)
                    {
                        try
                        {
                            await Task.Delay(delay, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                    }

                    await WorkerLoopAsync(id).ConfigureAwait(false);
                }, ct));
            }

            // G3 看门狗：与 worker 并行巡检，发现「曾有进展但停滞超过
            // StalledTakeoverSeconds」的分段即取消其连接——连接内的读操作抛出
            // 取消后走既有的抢占路径释放剩余区间，由任意空闲连接重新领取。
            // 只取消、不记账：Preemptions 由连接自身的 OCE 分支统一维护。
            var watchdogDone = new CancellationTokenSource();
            var watchdog = Task.Run(async () =>
            {
                while (!watchdogDone.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(WatchdogIntervalMs, watchdogDone.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    var victims = new List<SegmentState>();
                    lock (gate)
                    {
                        if (failure is not null)
                        {
                            return;
                        }

                        foreach (var state in states)
                        {
                            if (state.Claimed && state.LastProgressUtc is { } last &&
                                state.Preemptions <= MaxPreemptions &&
                                DateTimeOffset.UtcNow - last > TimeSpan.FromSeconds(StalledTakeoverSeconds))
                            {
                                victims.Add(state);
                            }
                        }
                    }

                    // 锁外取消：取消回调可能内联执行并再次竞争同一把锁。
                    foreach (var victimState in victims)
                    {
                        CancellationTokenSource? victimCts;
                        lock (gate)
                        {
                            victimCts = victimState.Cts;
                        }

                        victimCts?.Cancel();
                    }
                }
            }, watchdogDone.Token);

            await Task.WhenAll(workers).ConfigureAwait(false);
            watchdogDone.Cancel();
            try
            {
                await watchdog.ConfigureAwait(false);
            }
            catch
            {
                // 巡检循环在取消时退出，无异常需要上报。
            }

            lock (gate)
            {
                if (failure is not null)
                {
                    throw failure;
                }

                if (!states.All(s => s.Cursor > s.End))
                {
                    throw new IOException(L10n.T("分段调度提前退出，仍有未完成区间"));
                }
            }

            RandomAccess.FlushToDisk(fileHandle);
            PublishSegments();
        }
        finally
        {
            fileHandle.Dispose();
        }

        return count;
    }

    // ------------------------------------------------------------------
    // 单流回退与公共辅助
    // ------------------------------------------------------------------

    private async Task CopyWholeAsync(Func<string> urlProvider, string partPath, long total,
        IReadOnlyDictionary<string, string>? headers, IProgress<TransferProgress>? progress,
        CancellationToken ct)
    {
        var url = urlProvider();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(urlProvider()));
        ApplyHeaders(request, headers);
        var http = await ResolveClientAsync(url, ct).ConfigureAwait(false);
        using var ownedHttp = ReferenceEquals(http, _http) ? null : http;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        await using var network = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read,
            1 << 20, useAsync: true);
        // E5：单流回退同样做稀疏预分配（total 已由探测得到；未知大小时不预分配）。
        if (total > 0)
        {
            try
            {
                SparseFile.Preallocate(file, total);
            }
            catch
            {
                // 预分配失败按普通文件继续。
            }
        }

        var buffer = new byte[128 * 1024];
        long downloaded = 0;
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            downloaded += read;
            if (progress is not null && watch.ElapsedMilliseconds >= ReportIntervalMs)
            {
                progress.Report(new TransferProgress(downloaded,
                    total > 0 ? total : downloaded, downloaded / Math.Max(watch.Elapsed.TotalSeconds, 0.001), 0));
                watch.Restart();
            }
        }

        await file.FlushAsync(ct).ConfigureAwait(false);
        if (total > 0 && downloaded != total)
        {
            throw new IOException(L10n.T("连接提前结束：{0}/{1} 字节", downloaded, total));
        }
    }

    private static long? ParseContentRangeTotal(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        var slash = header.LastIndexOf('/');
        return slash >= 0
            && long.TryParse(header[(slash + 1)..].Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
            ? parsed
            : null;
    }

    /// <summary>
    /// 所有分段请求的默认 UA。不少镜像站（如清华 TUNA）对空 User-Agent 的 GET/Range
    /// 请求直接返回 403：旧实现只在单流回退里设 UA，探测与分段 Range 请求都是空 UA，
    /// 于是「分段任务一建就 403、日志报 Range 探测失败」，看起来像引擎不能用。
    /// </summary>
    private const string DefaultUserAgent = "Siphon/0.6.4 (Windows)";

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        // 调用方没给 User-Agent 时补默认值，保证探测 / 分段 / 单流三条路径都带 UA。
        var hasUserAgent = headers is not null &&
            headers.Keys.Any(key => string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase));
        if (!hasUserAgent)
        {
            request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
        }

        if (headers is null)
        {
            return;
        }

        foreach (var pair in headers)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) ||
                string.Equals(pair.Key, "Range", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }
    }

    private static string ComputeSha256(string path)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hasher.AppendData(buffer.AsSpan(0, read));
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不掩盖真正的下载错误。
        }
    }

    /// <summary>
    /// B13：按全局代理为本次下载解析客户端。无代理时复用静态客户端（保留连接池）；
    /// 有代理时单独建客户端，调用方用 <c>using</c> 释放。
    /// </summary>
    private async Task<HttpClient> ResolveClientAsync(string url, CancellationToken cancellationToken)
    {
        ProxyDecision decision;
        try
        {
            decision = await GlobalProxy.ResolveAsync(url, null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 代理解析失败不应让下载失败，退化为直连。
            return OutboundBinding.CreateClient() ?? _http;
        }

        var proxy = decision.ProxyUrl;
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return OutboundBinding.CreateClient() ?? _http;
        }

        // G01：带 Credentials 的 WebProxy，否则需要认证的代理只会回 407。
        var webProxy = SystemProxy.CreateWebProxy(proxy);
        if (webProxy is null)
        {
            return OutboundBinding.CreateClient() ?? _http;
        }

        // B13：出站绑定与代理要同时生效；未绑定时 CreateHandler 就等价于原先的 handler。
        return new HttpClient(OutboundBinding.CreateHandler(webProxy))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static HttpClient CreateClient()
    {
        // G07：与 native 引擎一致——默认连接池也挂 ConnectCallback，
        // 自定义 DNS 才能覆盖「无代理」这条主路径。
        var handler = OutboundBinding.Configure(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}

// MARK: - IFeatureService 服务

public sealed class SegmentHttpDownloadService : IFeatureService
{
    public string Name => "segment-http-download";
    public string Description => L10n.T("多段并发原生 HTTP 下载（work-stealing + 慢段抢占），返回字节数、分段数与 SHA256");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var dest = FeatureResult.String(args, "dest");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("url 与 dest 不能为空"));
        }

        try
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (args.TryGetPropertyValue("headers", out var headerNode) && headerNode is JsonObject headerObject)
            {
                foreach (var pair in headerObject)
                {
                    if (pair.Value is not null)
                    {
                        headers[pair.Key] = pair.Value.GetValue<string>();
                    }
                }
            }

            var engine = new SegmentHttpEngine();
            var result = await engine.DownloadAsync(
                url,
                dest,
                FeatureResult.Int(args, "segments", 0),
                FeatureResult.Int(args, "concurrency", 4),
                headers,
                FeatureResult.Int(args, "slowSegmentSeconds", 0),
                SiphonConfig.Load().MinFreeDiskBytes,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return FeatureResult.Ok(node =>
            {
                node["bytes"] = result.Bytes;
                node["segments"] = result.Segments;
                node["sha256"] = result.Sha256;
                node["rangeSupported"] = result.RangeSupported;
            });
        }
        catch (DiskGuardException ex)
        {
            return FeatureResult.Fail(ex.Message, ex.Code);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
