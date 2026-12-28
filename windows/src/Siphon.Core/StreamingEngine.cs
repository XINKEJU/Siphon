using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Siphon.Core;

/// <summary>
/// B3/B4：HLS（m3u8）与 DASH（mpd）下载引擎。
///
/// 支持的范围（未覆盖的能力会明确抛错，而不是静默产出坏文件）：
/// - HLS：master playlist 选最高码率、media playlist、EXT-X-BYTERANGE、
///   EXT-X-MAP 初始化段、AES-128（显式 IV 或媒体序列号）、
///   直播跟播（无 ENDLIST 时每 4 秒轮询追加新分片，直到 ENDLIST 或取消）。
/// - DASH：SegmentTemplate（含 $Number$ / $Time$ / $RepresentationID$ / $Bandwidth$、
///   格式化占位符、SegmentTimeline）、初始化段、单层/多层 BaseURL。
/// - 不支持：DRM（ContentProtection，需 CDM 解密，Windows 与 macOS 同样不具备）。
/// </summary>
public sealed class StreamingEngine : IDownloadEngine
{
    private static readonly HttpClient DefaultClient = CreateClient();

    /// <summary>G02：优先使用作用域内解析过代理/绑定的客户端，否则用默认连接池。</summary>
    private static HttpClient Client => ProxyHttpScope.Active ?? DefaultClient;

    /// <summary>直播跟播的播放列表轮询间隔，与 macOS HLSEngine 的 4 秒一致。</summary>
    private static readonly TimeSpan LivePollInterval = TimeSpan.FromSeconds(4);

    public string Name => "streaming";

    public bool CanHandle(DownloadTask task) => task.Protocol is "hls" or "dash";

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        // G02：HLS/DASH 的静态辅助方法拿不到 task，用 AsyncLocal 作用域把代理注入进去。
        // 解析可以异步，写 AsyncLocal 必须留在本方法上下文里（见 ProxyHttpScope 注释）。
        var decision = await ProxyHttpScope.ResolveAsync(task.Source, cancellationToken).ConfigureAwait(false);
        using var lease = ProxyHttpScope.Enter(decision);

        if (task.Protocol == "dash")
        {
            await RunDashAsync(task, progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await RunHlsAsync(task, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------
    // HLS
    // ------------------------------------------------------------------

    private async Task RunHlsAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var playlistUri = new Uri(task.Source, UriKind.Absolute);
        var playlist = await GetStringAsync(playlistUri, cancellationToken).ConfigureAwait(false);

        if (playlist.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
        {
            var variant = ParseMaster(playlist, playlistUri);
            if (variant is null)
            {
                throw new InvalidDataException(L10n.T("HLS master playlist 中没有可用码率"));
            }

            playlistUri = variant;
            playlist = await GetStringAsync(playlistUri, cancellationToken).ConfigureAwait(false);
        }

        var (segments, init) = ParseMediaPlaylist(playlist, playlistUri);
        if (segments.Count == 0)
        {
            throw new InvalidDataException(L10n.T("HLS media playlist 中没有分片"));
        }

        if (!playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
        {
            SiphonLog.Info(L10n.T("HLS 播放列表没有 ENDLIST，判定为直播：先下当前窗口，再持续跟播新分片"));
        }

        var destination = PrepareDestination(task);
        var partPath = destination + NativeHttpEngine.PartSuffix;
        TryDelete(partPath);

        long downloaded = 0;
        long estimate = 0;
        var clock = Stopwatch.StartNew();
        var segmentsDone = 0;
        var isLive = !playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal);

        await using (var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                         1 << 20, useAsync: true))
        {
            if (init is not null)
            {
                var bytes = await DownloadSegmentAsync(init, task, cancellationToken).ConfigureAwait(false);
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                downloaded += bytes.Length;
            }

            foreach (var segment in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = await DownloadSegmentAsync(segment, task, cancellationToken).ConfigureAwait(false);
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                downloaded += bytes.Length;
                segmentsDone++;
                estimate = isLive ? downloaded : EstimateTotal(downloaded, segmentsDone, segments.Count);
                progress.Report(new TransferProgress(downloaded, estimate, 0, 0));
                await ThrottleAsync(task, downloaded, clock, cancellationToken).ConfigureAwait(false);
            }

            if (isLive)
            {
                downloaded = await FollowLiveAsync(task, playlistUri, file, segments, downloaded, segmentsDone,
                    progress, cancellationToken).ConfigureAwait(false);
            }

            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        Finish(task, partPath, destination, downloaded);
        progress.Report(new TransferProgress(downloaded, downloaded, 0, 0));
    }

    /// <summary>
    /// HLS 直播跟播：对齐 macOS <c>HLSEngine.startLivePoll</c> 的「轮询录制」模型。
    /// 首屏分片已写入后，每 4 秒重读 media playlist，把没见过的分片按顺序追加到文件尾，
    /// 直到播放列表出现 <c>#EXT-X-ENDLIST</c>（直播结束）或任务被暂停/取消。
    /// 单次 playlist 拉取失败只记日志并继续，避免弱网把跟播打断。
    /// </summary>
    private async Task<long> FollowLiveAsync(DownloadTask task, Uri playlistUri, FileStream file,
        List<MediaSegment> initialSegments, long downloaded, int segmentsDone,
        IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var segment in initialSegments)
        {
            known.Add(segment.Uri.AbsoluteUri);
        }

        SiphonLog.Info(L10n.T("直播跟播开始：首屏 {0} 个分片，每 {1:0} 秒轮询播放列表", known.Count, LivePollInterval.TotalSeconds));
        var appended = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(LivePollInterval, cancellationToken).ConfigureAwait(false);

            string text;
            try
            {
                text = await GetStringAsync(playlistUri, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SiphonLog.Warn(L10n.T("直播播放列表拉取失败，继续跟播：{0}", ex.Message));
                continue;
            }

            var (fresh, _) = ParseMediaPlaylist(text, playlistUri);
            var added = 0;
            foreach (var segment in fresh)
            {
                if (!known.Add(segment.Uri.AbsoluteUri))
                {
                    continue;
                }

                var bytes = await DownloadSegmentAsync(segment, task, cancellationToken).ConfigureAwait(false);
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                downloaded += bytes.Length;
                segmentsDone++;
                added++;
                appended++;
                // 直播没有总长，用已下载量作为总量让进度条保持「进行中」。
                progress.Report(new TransferProgress(downloaded, downloaded, 0, 0));
            }

            if (added > 0)
            {
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                SiphonLog.Info(L10n.T("直播跟播追加 {0} 个分片，累计 {1} 段 / {2} 字节", added, segmentsDone, downloaded));
            }

            if (text.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                SiphonLog.Info(L10n.T("直播结束（ENDLIST），本次共追加 {0} 个分片", appended));
                break;
            }
        }

        return downloaded;
    }

    private static Uri? ParseMaster(string playlist, Uri baseUri)
    {
        string? best = null;
        long bestBandwidth = -1;

        var lines = playlist.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                continue;
            }

            var attributes = ParseAttributes(line);
            var bandwidth = attributes.TryGetValue("BANDWIDTH", out var raw) &&
                            long.TryParse(raw, out var parsed)
                ? parsed
                : 0;

            for (var j = i + 1; j < lines.Length; j++)
            {
                var candidate = lines[j].Trim();
                if (candidate.Length == 0 || candidate.StartsWith('#'))
                {
                    continue;
                }

                if (bandwidth > bestBandwidth)
                {
                    bestBandwidth = bandwidth;
                    best = candidate;
                }

                break;
            }
        }

        return best is null ? null : new Uri(baseUri, best);
    }

    private static (List<MediaSegment> Segments, MediaSegment? Init) ParseMediaPlaylist(string playlist,
        Uri baseUri)
    {
        var segments = new List<MediaSegment>();
        var mediaSequence = 0L;
        var sequence = 0L;
        var pendingRange = (Length: 0L, Offset: 0L, HasOffset: false);
        MediaSegment? init = null;
        var key = (Method: "", Uri: (Uri?)null, Iv: (byte[]?)null);
        var rangeOffsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in playlist.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], out mediaSequence);
                sequence = mediaSequence;
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var attributes = ParseAttributes(line);
                var method = attributes.TryGetValue("METHOD", out var m) ? m.ToUpperInvariant() : "";
                if (method == "NONE")
                {
                    key = ("", null, null);
                }
                else
                {
                    var uri = attributes.TryGetValue("URI", out var u) ? new Uri(baseUri, u) : null;
                    var iv = ParseHex(attributes.TryGetValue("IV", out var ivText) ? ivText : null);
                    key = (method, uri, iv);
                }

                continue;
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var attributes = ParseAttributes(line);
                if (attributes.TryGetValue("URI", out var mapUri))
                {
                    var uri = new Uri(baseUri, mapUri);
                    init = new MediaSegment
                    {
                        Uri = uri,
                        KeyUri = key.Uri,
                        KeyMethod = key.Method,
                        Iv = key.Iv,
                        Sequence = sequence
                    };
                }

                continue;
            }

            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                var value = line["#EXT-X-BYTERANGE:".Length..];
                var parts = value.Split('@');
                long.TryParse(parts[0], out var length);
                var hasOffset = parts.Length > 1 && long.TryParse(parts[1], out _);
                long offset = 0;
                if (hasOffset)
                {
                    long.TryParse(parts[1], out offset);
                }

                pendingRange = (length, offset, hasOffset);
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            var segmentUri = new Uri(baseUri, line);
            long rangeLength = 0;
            long rangeOffset = 0;
            if (pendingRange.Length > 0)
            {
                rangeLength = pendingRange.Length;
                if (pendingRange.HasOffset)
                {
                    rangeOffset = pendingRange.Offset;
                }
                else
                {
                    rangeOffsets.TryGetValue(segmentUri.AbsoluteUri, out var next);
                    rangeOffset = next;
                }

                rangeOffsets[segmentUri.AbsoluteUri] = rangeOffset + rangeLength;
                pendingRange = (0, 0, false);
            }

            segments.Add(new MediaSegment
            {
                Uri = segmentUri,
                RangeOffset = rangeOffset,
                RangeLength = rangeLength,
                KeyUri = key.Uri,
                KeyMethod = key.Method,
                Iv = key.Iv,
                Sequence = sequence
            });
            sequence++;
        }

        return (segments, init);
    }

    private async Task<byte[]> DownloadSegmentAsync(MediaSegment segment, DownloadTask task,
        CancellationToken cancellationToken)
    {
        var bytes = await GetBytesAsync(segment.Uri, segment.RangeLength > 0 ? segment.RangeOffset : null,
            segment.RangeLength > 0 ? segment.RangeLength : null, task.Headers, cancellationToken)
            .ConfigureAwait(false);

        if (segment.KeyMethod.Length > 0 &&
            !string.Equals(segment.KeyMethod, "AES-128", StringComparison.OrdinalIgnoreCase))
        {
            // SAMPLE-AES / SAMPLE-AES-CTR 是 FairPlay / Widevine 这类 DRM 的信令，
            // 需要 CDM 才能解，直接返回密文会产出坏文件，所以明确拒绝。
            throw new NotSupportedException(
                L10n.T("HLS 分片使用 {0} 加密（DRM，需 CDM 解密），Windows 版不提供该能力", segment.KeyMethod));
        }

        if (!string.Equals(segment.KeyMethod, "AES-128", StringComparison.OrdinalIgnoreCase))
        {
            return bytes;
        }

        if (segment.KeyUri is null)
        {
            throw new InvalidDataException(L10n.T("HLS AES-128 缺少密钥 URI"));
        }

        var key = await GetKeyAsync(segment.KeyUri, cancellationToken).ConfigureAwait(false);
        var iv = segment.Iv ?? SequenceToIv(segment.Sequence);
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(bytes, 0, bytes.Length);
    }

    private static byte[] SequenceToIv(long sequence)
    {
        var iv = new byte[16];
        var span = iv.AsSpan();
        for (var index = 15; index >= 0 && sequence > 0; index--)
        {
            span[index] = (byte)(sequence & 0xFF);
            sequence >>= 8;
        }

        return iv;
    }

    private static byte[]? ParseHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
        }

        try
        {
            return Convert.FromHexString(value);
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // DASH
    // ------------------------------------------------------------------

    /// <summary>
    /// B4：从 MPD 中解析 SegmentList 形态（Representation / AdaptationSet / Period 层级就近查找）。
    /// 没有 SegmentList 时返回 null，由调用方继续尝试 SegmentBase。
    /// </summary>
    private static DashSegmentPlan? TryBuildSegmentListPlan(XElement representation, XElement? adaptation,
        XElement period, XElement root, Uri mpdUri, Uri baseUri)
    {
        var list = FindDescendant(representation, "SegmentList")
                   ?? (adaptation is not null ? FindDescendant(adaptation, "SegmentList") : null)
                   ?? FindDescendant(period, "SegmentList");
        if (list is null)
        {
            return null;
        }

        // BaseURL 就近解析：优先 Representation 层，其次 AdaptationSet / Period。
        var baseURL = FindDescendant(representation, "BaseURL")
                      ?? (adaptation is not null ? FindDescendant(adaptation, "BaseURL") : null)
                      ?? FindDescendant(period, "BaseURL")
                      ?? FindDescendant(root, "BaseURL");
        var listBase = baseURL is not null ? ResolveBase(mpdUri, baseUri, baseURL) : baseUri;
        return DashSupport.BuildSegmentListPlan(list, listBase);
    }

    /// <summary>
    /// B4：按段计划顺序下载（init → media 段序列），复用既有 part 文件与 Finish 收尾。
    /// </summary>
    private async Task RunDashPlanAsync(DownloadTask task, DashSegmentPlan plan,
        IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        var destination = PrepareDestination(task, ".mp4");
        var partPath = destination + NativeHttpEngine.PartSuffix;
        TryDelete(partPath);

        long downloaded = 0;
        var clock = Stopwatch.StartNew();
        await using (var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                         1 << 20, useAsync: true))
        {
            if (plan.InitSegment is { } init)
            {
                var initBytes = await DashSupportHttpClient.DownloadSegmentAsync(init, new Uri(init.Url, UriKind.Absolute),
                    task.Headers, cancellationToken).ConfigureAwait(false);
                await file.WriteAsync(initBytes, cancellationToken).ConfigureAwait(false);
                downloaded += initBytes.Length;
            }
            else if (!string.IsNullOrEmpty(plan.InitUrl))
            {
                var initBytes = await DashSupportHttpClient.GetBytesAsync(DashSupportHttpClient.Client,
                    new Uri(plan.InitUrl, UriKind.Absolute), task.Headers, cancellationToken)
                    .ConfigureAwait(false);
                await file.WriteAsync(initBytes, cancellationToken).ConfigureAwait(false);
                downloaded += initBytes.Length;
            }

            foreach (var segment in plan.Segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = await DashSupportHttpClient.DownloadSegmentAsync(segment,
                    new Uri(segment.Url, UriKind.Absolute), task.Headers, cancellationToken).ConfigureAwait(false);
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                downloaded += bytes.Length;
                progress.Report(new TransferProgress(
                    downloaded, plan.TotalBytes ?? -1,
                    downloaded / Math.Max(1, clock.Elapsed.TotalSeconds), 0));
            }
        }

        Finish(task, partPath, destination, downloaded);
        progress.Report(new TransferProgress(downloaded, downloaded, 0, 0));
    }

    private async Task RunDashAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var mpdUri = new Uri(task.Source, UriKind.Absolute);
        var xml = await GetStringAsync(mpdUri, cancellationToken).ConfigureAwait(false);
        XDocument document = XDocument.Parse(xml);

        var root = document.Root ?? throw new InvalidDataException(L10n.T("MPD 为空"));
        var baseUri = ResolveBase(mpdUri, null, root);

        var mediaPresentationDuration = ParseDuration(root.Attribute("mediaPresentationDuration")?.Value);
        var period = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Period")
                     ?? throw new InvalidDataException(L10n.T("MPD 中没有 Period"));
        var periodDuration = ParseDuration(period.Attribute("duration")?.Value) ?? mediaPresentationDuration;

        var adaptationSets = period.Elements().Where(e => e.Name.LocalName == "AdaptationSet").ToList();
        var adaptation = adaptationSets.FirstOrDefault(set =>
                            (set.Attribute("contentType")?.Value.Contains("video", StringComparison.OrdinalIgnoreCase) == true) ||
                            (set.Attribute("mimeType")?.Value.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true))
                         ?? adaptationSets.FirstOrDefault();

        var representation = adaptation?.Elements()
            .Where(e => e.Name.LocalName == "Representation")
            .OrderByDescending(e => ParseLong(e.Attribute("bandwidth")?.Value))
            .FirstOrDefault();

        if (adaptation is null || representation is null)
        {
            // 单文件 DASH（SegmentBase/BaseURL）没有分片模板，退化为直接下载 BaseURL。
            var single = ResolveBase(mpdUri, null, representation ?? (XElement?)adaptation ?? period);
            var bytes = await GetBytesAsync(single, null, null, task.Headers, cancellationToken)
                .ConfigureAwait(false);
            var singleDestination = PrepareDestination(task, ".mp4");
            var singlePart = singleDestination + NativeHttpEngine.PartSuffix;
            await File.WriteAllBytesAsync(singlePart, bytes, cancellationToken).ConfigureAwait(false);
            Finish(task, singlePart, singleDestination, bytes.Length);
            progress.Report(new TransferProgress(bytes.Length, bytes.Length, 0, 0));
            return;
        }

        if (representation.Elements().Any(e => e.Name.LocalName == "ContentProtection") ||
            adaptation.Elements().Any(e => e.Name.LocalName == "ContentProtection"))
        {
            var schemes = DetectDrmSchemes(representation, adaptation, period);
            var detail = schemes.Count > 0 ? string.Join(" / ", schemes) : L10n.T("未知方案");
            throw new NotSupportedException(
                L10n.T("DASH 内容受 DRM 保护（{0}），需要 CDM 解密；Windows 版与 macOS 版一样不提供 DRM 解密", detail));
        }

        var representationBase = ResolveBase(mpdUri, baseUri, representation);
        var template = FindDescendant(representation, "SegmentTemplate")
                       ?? FindDescendant(adaptation, "SegmentTemplate")
                       ?? FindDescendant(period, "SegmentTemplate")
                       ?? FindDescendant(root, "SegmentTemplate");

        if (template is null)
        {
            // B4：SegmentList / SegmentBase（sidx 索引）两种形态真实支持。
            var listPlan = TryBuildSegmentListPlan(representation, adaptation, period, root, mpdUri, baseUri);
            if (listPlan is not null)
            {
                await RunDashPlanAsync(task, listPlan, progress, cancellationToken).ConfigureAwait(false);
                return;
            }

            var segmentBase = FindDescendant(representation, "SegmentBase")
                              ?? FindDescendant(adaptation, "SegmentBase");
            var baseURL = FindDescendant(representation, "BaseURL")
                          ?? FindDescendant(adaptation, "BaseURL");
            if (segmentBase is not null && baseURL is not null)
            {
                var mediaUrl = ResolveBase(mpdUri, baseUri, baseURL).ToString();
                var indexRange = segmentBase.Attribute("indexRange")?.Value;
                var baseParse = await DashSupport.BuildSegmentBasePlanAsync(mediaUrl, indexRange, task.Headers,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                await RunDashPlanAsync(task, baseParse.Plan, progress, cancellationToken).ConfigureAwait(false);
                return;
            }

            throw new NotSupportedException(L10n.T("DASH 仅支持 SegmentTemplate（含 SegmentTimeline）、SegmentList 或 SegmentBase"));
        }

        var representationId = representation.Attribute("id")?.Value ?? "";
        var bandwidth = ParseLong(representation.Attribute("bandwidth")?.Value);
        var initTemplate = template.Attribute("initialization")?.Value;
        var mediaTemplate = template.Attribute("media")?.Value
                            ?? throw new InvalidDataException(L10n.T("SegmentTemplate 缺少 media 属性"));
        var startNumber = ParseLong(template.Attribute("startNumber")?.Value, 1);
        var timescale = Math.Max(1, ParseLong(template.Attribute("timescale")?.Value, 1));
        var segmentDuration = ParseLong(template.Attribute("duration")?.Value);
        var timeline = template.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTimeline");

        var references = new List<(long Number, long Time)>();
        if (timeline is not null)
        {
            var next = 0L;
            var number = startNumber;
            foreach (var s in timeline.Elements().Where(e => e.Name.LocalName == "S"))
            {
                var t = ParseLong(s.Attribute("t")?.Value, -1);
                if (t >= 0)
                {
                    next = t;
                }

                var d = ParseLong(s.Attribute("d")?.Value);
                var repeat = ParseLong(s.Attribute("r")?.Value, 0);
                for (var i = 0; i <= repeat; i++)
                {
                    references.Add((number++, next));
                    next += d;
                }
            }
        }
        else
        {
            if (segmentDuration <= 0 || periodDuration is null)
            {
                throw new InvalidDataException(L10n.T("DASH SegmentTemplate 缺少 duration 或 Period 时长"));
            }

            var count = (long)Math.Ceiling(periodDuration.Value.TotalSeconds * timescale / segmentDuration);
            for (var i = 0L; i < count; i++)
            {
                references.Add((startNumber + i, i * segmentDuration));
            }
        }

        if (references.Count == 0)
        {
            throw new InvalidDataException(L10n.T("DASH 没有解析出任何分片"));
        }

        var destination = PrepareDestination(task, ".mp4");
        var partPath = destination + NativeHttpEngine.PartSuffix;
        TryDelete(partPath);

        var estimatedTotal = representation.Attribute("bandwidth") is not null &&
                             periodDuration is { } duration
            ? (long)(ParseLong(representation.Attribute("bandwidth")!.Value) * duration.TotalSeconds / 8)
            : 0;

        long downloaded = 0;
        var clock = Stopwatch.StartNew();
        await using (var file = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                         1 << 20, useAsync: true))
        {
            if (!string.IsNullOrWhiteSpace(initTemplate))
            {
                var initUri = ResolveMediaUri(representationBase, initTemplate, representationId, bandwidth,
                    references[0].Number, references[0].Time);
                var initBytes = await GetBytesAsync(initUri, null, null, task.Headers, cancellationToken)
                    .ConfigureAwait(false);
                await file.WriteAsync(initBytes, cancellationToken).ConfigureAwait(false);
                downloaded += initBytes.Length;
            }

            foreach (var (number, time) in references)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var segmentUri = ResolveMediaUri(representationBase, mediaTemplate, representationId, bandwidth,
                    number, time);
                var bytes = await GetBytesAsync(segmentUri, null, null, task.Headers, cancellationToken)
                    .ConfigureAwait(false);
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                downloaded += bytes.Length;
                progress.Report(new TransferProgress(downloaded,
                    estimatedTotal > downloaded ? estimatedTotal : downloaded, 0, 0));
                await ThrottleAsync(task, downloaded, clock, cancellationToken).ConfigureAwait(false);
            }

            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        Finish(task, partPath, destination, downloaded);
        progress.Report(new TransferProgress(downloaded, downloaded, 0, 0));
    }

    private static Uri ResolveBase(Uri root, Uri? parent, XElement element)
    {
        var baseElement = element.Elements().FirstOrDefault(e => e.Name.LocalName == "BaseURL");
        var current = parent ?? root;
        if (baseElement is null || string.IsNullOrWhiteSpace(baseElement.Value))
        {
            return current;
        }

        return new Uri(current, baseElement.Value.Trim());
    }

    private static XElement? FindDescendant(XElement element, string localName)
        => element.Descendants().FirstOrDefault(e => e.Name.LocalName == localName);

    private static Uri ResolveMediaUri(Uri baseUri, string template, string representationId, long bandwidth,
        long number, long time)
    {
        var value = Regex.Replace(template, @"\$(RepresentationID|Bandwidth|Number|Time)(?:%0(\d+)d)?\$",
            match =>
            {
                var token = match.Groups[1].Value;
                var width = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
                var text = token switch
                {
                    "RepresentationID" => representationId,
                    "Bandwidth" => bandwidth.ToString(CultureInfo.InvariantCulture),
                    "Number" => number.ToString(CultureInfo.InvariantCulture),
                    "Time" => time.ToString(CultureInfo.InvariantCulture),
                    _ => ""
                };

                return width > 0 ? int.TryParse(text, out var numeric) ? numeric.ToString($"D{width}") : text : text;
            });

        return new Uri(baseUri, value);
    }

    private static TimeSpan? ParseDuration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return XmlConvert.ToTimeSpan(value);
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // 公共辅助
    // ------------------------------------------------------------------

    private static string PrepareDestination(DownloadTask task, string? defaultExtension = null)
    {
        var destination = task.Destination;
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new InvalidOperationException(L10n.T("任务缺少保存路径"));
        }

        if (!string.IsNullOrWhiteSpace(defaultExtension))
        {
            var extension = Path.GetExtension(destination);
            if (string.Equals(extension, ".m3u8", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".mpd", StringComparison.OrdinalIgnoreCase))
            {
                destination = Path.ChangeExtension(destination, defaultExtension);
            }
        }

        var directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException(L10n.T("任务保存路径无效"));
        }

        Directory.CreateDirectory(directory);
        return destination;
    }

    private static void Finish(DownloadTask task, string partPath, string destination, long downloaded)
    {
        if (task.Checksum is not null)
        {
            TaskNaming.VerifyChecksum(partPath, task.Checksum);
        }

        var overwrite = string.Equals(task.ConflictPolicy, "overwrite", StringComparison.OrdinalIgnoreCase);
        var finalPath = overwrite
            ? destination
            : File.Exists(destination)
                ? TaskNaming.UniquePath(Path.GetDirectoryName(destination)!, Path.GetFileName(destination))
                : destination;

        File.Move(partPath, finalPath, overwrite);
        task.Destination = finalPath;
        task.Total = downloaded;
        task.Downloaded = downloaded;
    }

    /// <summary>识别 DASH 的 ContentProtection 方案，用于给出可诊断的 DRM 报错。</summary>
    private static List<string> DetectDrmSchemes(params XElement?[] scopes)
    {
        var found = new List<string>();
        foreach (var scope in scopes)
        {
            if (scope is null)
            {
                continue;
            }

            foreach (var node in scope.DescendantsAndSelf()
                         .Where(e => e.Name.LocalName == "ContentProtection"))
            {
                var uri = node.Attribute("schemeIdUri")?.Value ?? "";
                var value = node.Attribute("value")?.Value ?? "";
                var name = uri.ToLowerInvariant() switch
                {
                    "urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed" => "Widevine",
                    "urn:uuid:9a04f079-9840-4286-ab92-e65be0885f95" => "PlayReady",
                    "urn:uuid:e2719d58-a985-b3c9-781a-b030af78d30e" => "ClearKey",
                    "urn:uuid:94ce86fb-07ff-4f43-adb8-93d2fa968ca2" => "FairPlay",
                    "urn:mpeg:dash:mp4protection:2011" => value.Length == 0
                        ? "MP4Protection"
                        : $"MP4Protection({value})",
                    _ => uri.Length == 0 ? L10n.T("未标注方案") : uri
                };

                if (!found.Contains(name))
                {
                    found.Add(name);
                }
            }
        }

        return found;
    }

    private static long EstimateTotal(long downloaded, int done, int totalSegments)    {
        if (done <= 0 || totalSegments <= 0)
        {
            return 0;
        }

        return (long)(downloaded / (double)done * totalSegments);
    }

    private static async Task ThrottleAsync(DownloadTask task, long sessionBytes, Stopwatch clock,
        CancellationToken cancellationToken)
    {
        var limit = task.SpeedLimitBytes;
        if (limit <= 0)
        {
            return;
        }

        var targetSeconds = sessionBytes / (double)limit;
        var lag = targetSeconds - clock.Elapsed.TotalSeconds;
        if (lag > 0.02)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(lag, 0.2)), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> GetBytesAsync(Uri uri, long? rangeOffset, long? rangeLength,
        IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Siphon/0.6.4 (Windows)");
        foreach (var (key, value) in headers)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (rangeLength is > 0)
        {
            request.Headers.Range = new RangeHeaderValue(rangeOffset ?? 0, (rangeOffset ?? 0) + rangeLength - 1);
        }

        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}：{uri}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    private static async Task<string> GetStringAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}：{uri}");
        }

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static readonly Dictionary<string, byte[]> KeyCache = new(StringComparer.OrdinalIgnoreCase);

    private static async Task<byte[]> GetKeyAsync(Uri uri, CancellationToken cancellationToken)
    {
        lock (KeyCache)
        {
            if (KeyCache.TryGetValue(uri.AbsoluteUri, out var cached))
            {
                return cached;
            }
        }

        var bytes = await GetBytesAsync(uri, null, null, new Dictionary<string, string>(), cancellationToken)
            .ConfigureAwait(false);
        if (bytes.Length != 16)
        {
            throw new InvalidDataException(L10n.T("HLS AES-128 密钥长度不是 16 字节：{0}", uri));
        }

        lock (KeyCache)
        {
            KeyCache[uri.AbsoluteUri] = bytes;
        }

        return bytes;
    }

    private static Dictionary<string, string> ParseAttributes(string line)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = line.IndexOf(':');
        var text = start >= 0 ? line[(start + 1)..] : line;

        for (var index = 0; index < text.Length;)
        {
            var eq = text.IndexOf('=', index);
            if (eq < 0)
            {
                break;
            }

            var key = text[index..eq].Trim();
            var cursor = eq + 1;
            string value;
            if (cursor < text.Length && text[cursor] == '"')
            {
                var endQuote = text.IndexOf('"', cursor + 1);
                if (endQuote < 0)
                {
                    value = text[(cursor + 1)..];
                    cursor = text.Length;
                }
                else
                {
                    value = text[(cursor + 1)..endQuote];
                    cursor = endQuote + 1;
                }
            }
            else
            {
                var comma = text.IndexOf(',', cursor);
                if (comma < 0)
                {
                    comma = text.Length;
                }

                value = text[cursor..comma].Trim();
                cursor = comma;
            }

            if (key.Length > 0)
            {
                result[key] = value;
            }

            var nextComma = text.IndexOf(',', cursor);
            if (nextComma < 0)
            {
                break;
            }

            index = nextComma + 1;
        }

        return result;
    }

    private static long ParseLong(string? value, long fallback = 0)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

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
            // 清理失败不阻断下载。
        }
    }

    private static HttpClient CreateClient()
    {
        // B13：绑定源地址；未配置时 CreateHandler 就是普通 handler。
        var handler = OutboundBinding.CreateHandler();
        handler.AllowAutoRedirect = true;
        handler.MaxAutomaticRedirections = 10;
        handler.ConnectTimeout = TimeSpan.FromSeconds(30);
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class MediaSegment
    {
        public Uri Uri { get; init; } = null!;
        public long RangeOffset { get; init; }
        public long RangeLength { get; init; }
        public Uri? KeyUri { get; init; }
        public string KeyMethod { get; init; } = "";
        public byte[]? Iv { get; init; }
        public long Sequence { get; init; }
    }
}
