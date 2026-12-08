using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>线程安全令牌桶：按字节限速，支持突发容量。</summary>
public sealed class TokenBucket
{
    private readonly object _gate = new();
    private readonly double _rate;
    private readonly long _capacity;
    private double _tokens;
    private long _lastTimestamp = Stopwatch.GetTimestamp();

    public TokenBucket(double rateBytesPerSecond, long? burstBytes = null)
    {
        if (rateBytesPerSecond <= 0 || double.IsNaN(rateBytesPerSecond) || double.IsInfinity(rateBytesPerSecond))
        {
            throw new ArgumentOutOfRangeException(nameof(rateBytesPerSecond), rateBytesPerSecond, "速率必须为正数");
        }

        _rate = rateBytesPerSecond;
        _capacity = burstBytes is > 0 ? burstBytes.Value : Math.Max(1L, (long)rateBytesPerSecond);
        _tokens = _capacity;
    }

    public double RateBytesPerSecond => _rate;
    public long BurstBytes => _capacity;

    /// <summary>若当前可用令牌足够则立即扣除并返回 true，否则一个字节都不消耗。</summary>
    public bool TryConsume(long bytes)
    {
        if (bytes <= 0)
        {
            return true;
        }

        lock (_gate)
        {
            Refill();
            if (_tokens < bytes)
            {
                return false;
            }

            _tokens -= bytes;
            return true;
        }
    }

    /// <summary>当前余额不足以取走 bytes 时需要等待的时间。</summary>
    public TimeSpan TimeUntilAvailable(long bytes)
    {
        lock (_gate)
        {
            Refill();
            var deficit = Math.Max(0d, bytes - _tokens);
            return deficit <= 0
                ? TimeSpan.Zero
                : TimeSpan.FromSeconds(Math.Min(deficit / _rate, 3600d));
        }
    }

    /// <summary>阻塞到足够令牌可用；大于突发容量的请求会自动分块。</summary>
    public async Task ConsumeAsync(long bytes, CancellationToken cancellationToken = default)
    {
        var remaining = bytes;
        while (remaining > 0)
        {
            var chunk = Math.Min(remaining, _capacity);
            while (!TryConsume(chunk))
            {
                var delay = TimeUntilAvailable(chunk);
                await Task.Delay(delay <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : delay, cancellationToken)
                    .ConfigureAwait(false);
            }

            remaining -= chunk;
        }
    }

    private void Refill()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
        _lastTimestamp = now;
        if (elapsed <= 0)
        {
            return;
        }

        _tokens = Math.Min(_capacity, _tokens + elapsed * _rate);
    }
}

public sealed record SegmentDownloadResult(long Bytes, int Segments, string Sha256, string? Md5 = null);

/// <summary>
/// HTTP Range 分段装配器：有界并发抓取、预分配文件 + 随机写、段级续传（.siphon-parts）、
/// 失败重试、限速、MD5/SHA256 校验与字节进度上报。可被本地 HttpListener 服务直接测试。
/// </summary>
public sealed class SegmentAssembler
{
    private const int MaxRetries = 3;
    private const int MaxSegments = 64;

    private readonly int _concurrency;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public SegmentAssembler(int concurrency = 6, HttpClient? httpClient = null)
    {
        _concurrency = Math.Max(1, concurrency);
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _ownsClient = httpClient is null;
    }

    public async Task<SegmentDownloadResult> DownloadAsync(
        string url,
        string destination,
        int segments = 0,
        long? rateBytesPerSecond = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string? expectedMd5 = null,
        string? expectedSha256 = null,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            throw new ArgumentException("url 必须是绝对地址", nameof(url));
        }

        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException("destination 不能为空", nameof(destination));
        }

        TokenBucket? bucket = rateBytesPerSecond is > 0 ? new TokenBucket(rateBytesPerSecond.Value) : null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var watch = Stopwatch.StartNew();
        var probe = await ProbeAsync(url, headers, cancellationToken).ConfigureAwait(false);
        var total = probe.Total;
        if (total <= 0)
        {
            throw new InvalidDataException("服务器没有返回有效的文件长度");
        }

        // 0 = 自动分段（FluxDown 口径）；正数仍允许调用方手工指定。
        // 把决策依据一并保留，供界面解释"为什么开这么多段"。
        var advice = segments > 0
            ? new SegmentAdvice(Math.Clamp(segments, 1, MaxSegments), "调用方显式指定段数")
            : SegmentAdvisor.Advise(total, true);
        var count = advice.Segments;
        var adaptive = segments <= 0;
        SegmentTelemetry.Start(url, destination, total, count, adaptive, advice.Reason);
        var ranges = BuildRanges(total, count);
        var sidecarPath = destination + ".siphon-parts";
        var sidecar = LoadSidecar(sidecarPath, url, total, ranges, probe.Validator);
        var completed = new SortedSet<int>(sidecar?.Completed ?? new List<int>());
        var pending = Enumerable.Range(0, ranges.Count).Where(i => !completed.Contains(i)).ToArray();

        using var file = new FileStream(destination, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        // 对齐 macOS F_PREALLOCATE：先标稀疏再扩逻辑长度，避免随机写反复扩展文件。
        SparseFile.Preallocate(file, total);
        var handle = file.SafeFileHandle;
        long downloaded = completed.Sum(i => ranges[i].End - ranges[i].Start + 1);
        var sidecarGate = new object();

        // AB Download Manager 的分块视图：把每段的归属区间与完成情况发布给界面，
        // 续传恢复时已完成的段会立刻显示为整格，不用等它重新下载。
        void PublishSlices()
        {
            List<SegmentSlice> slices;
            lock (sidecarGate)
            {
                slices = ranges.Select((range, index) => new SegmentSlice(
                    range.Start, range.End,
                    completed.Contains(index) ? range.End + 1 : range.Start)).ToList();
            }

            SegmentTelemetry.Report(url, destination, total, ranges.Count,
                adaptive, advice.Reason, slices);
        }

        PublishSlices();

        using var gate = new SemaphoreSlim(_concurrency, _concurrency);
        var workers = pending.Select(index => Task.Run(async () =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await DownloadSegmentAsync(url, ranges[index], handle, bucket, headers,
                        probe.Validator, cancellationToken)
                    .ConfigureAwait(false);
                var length = ranges[index].End - ranges[index].Start + 1;
                Interlocked.Add(ref downloaded, length);
                ReportProgress(progress, Interlocked.Read(ref downloaded), total, watch);
                lock (sidecarGate)
                {
                    completed.Add(index);
                    SaveSidecar(sidecarPath, url, total, ranges, completed, probe.Validator);
                }

                PublishSlices();
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken)).ToArray();

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch
        {
            SegmentTelemetry.Clear(url, destination);
            throw;
        }

        file.Flush();

        var (sha256, md5) = ComputeHashes(destination, expectedMd5 is not null);
        VerifyHex("SHA256", sha256, expectedSha256);
        if (expectedMd5 is not null)
        {
            VerifyHex("MD5", md5 ?? "", expectedMd5);
        }

        // 校验通过才保留续传记录；完成后清理 sidecar，避免下次无用恢复。
        TryDelete(sidecarPath);
        ReportProgress(progress, total, total, watch);
        SegmentTelemetry.Complete(url, destination, total, ranges.Count, adaptive, advice.Reason);
        return new SegmentDownloadResult(total, ranges.Count, sha256, md5);
    }

    private async Task<(long Total, ResumeValidator? Validator)> ProbeAsync(string url,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        ApplyHeaders(request, headers);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            // 服务器不支持 Range：不是伪造成功，而是明确报错，让调用方选择整文件下载。
            throw new InvalidOperationException(
                $"服务器不支持 HTTP Range（探测响应 {(int)response.StatusCode}），无法分段下载");
        }

        // 借鉴 gopeed：探测响应里的强 ETag / Last-Modified 参与续传指纹。
        // URL 不变但服务端换了文件时，指纹变化会让所有分段重下，避免把新旧字节拼在一起。
        var validator = ResumeValidation.Extract(response);
        var contentRange = response.Content.Headers.ContentRange;
        if (contentRange?.Length is > 0)
        {
            return (contentRange.Length.Value, validator);
        }

        // 有些实现只给 Content-Length（探测的是 1 字节）或自定义头，尝试兼容解析。
        var header = response.Content.Headers.TryGetValues("Content-Range", out var values)
            ? values.FirstOrDefault()
            : null;
        if (!string.IsNullOrWhiteSpace(header))
        {
            var slash = header.LastIndexOf('/');
            if (slash >= 0 && long.TryParse(header[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return (parsed, validator);
            }
        }

        throw new InvalidDataException("Range 探测响应缺少 Content-Range 总长度");
    }

    private static List<(long Start, long End)> BuildRanges(long total, int count)
    {
        var ranges = new List<(long, long)>();
        var chunk = total / count;
        for (var i = 0; i < count; i++)
        {
            var start = i * chunk;
            var end = i == count - 1 ? total - 1 : Math.Min(start + chunk - 1, total - 1);
            if (end >= start)
            {
                ranges.Add((start, end));
            }
        }

        return ranges;
    }

    private async Task DownloadSegmentAsync(
        string url,
        (long Start, long End) range,
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        TokenBucket? bucket,
        IReadOnlyDictionary<string, string>? headers,
        ResumeValidator? validator,
        CancellationToken cancellationToken)
    {
        var expected = range.End - range.Start + 1;
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(range.Start, range.End);
                ApplyHeaders(request, headers);
                ResumeValidation.ApplyIfRange(request, validator);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if ((int)response.StatusCode is < 200 or >= 300)
                {
                    throw new HttpRequestException($"分段请求返回 HTTP {(int)response.StatusCode}");
                }

                if (validator is not null && response.StatusCode != HttpStatusCode.PartialContent)
                {
                    // If-Range 未匹配：服务端返回了整份（新版本的）文件，不能按旧偏移写入。
                    throw new InvalidDataException("远端资源已变化（If-Range 未匹配），需清空续传记录后重新分段");
                }

                var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (payload.LongLength != expected)
                {
                    throw new InvalidDataException(
                        $"分段 {range.Start}-{range.End} 长度不符：期望 {expected}，实际 {payload.LongLength}");
                }

                if (bucket is not null)
                {
                    await bucket.ConsumeAsync(payload.LongLength, cancellationToken).ConfigureAwait(false);
                }

                await RandomAccess.WriteAsync(handle, payload, range.Start, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (attempt < MaxRetries)
            {
                await Task.Delay(RetryPolicy.DelayFor(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }

        foreach (var pair in headers)
        {
            if (string.Equals(pair.Key, "Range", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }
    }

    private static void ReportProgress(IProgress<TransferProgress>? progress, long downloaded, long total, Stopwatch watch)
    {
        if (progress is null)
        {
            return;
        }

        var seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.001);
        progress.Report(new TransferProgress(downloaded, total, downloaded / seconds, 0));
    }

    private sealed class PartsFile
    {
        public string Url { get; set; } = "";
        public long Total { get; set; }
        public List<long[]> Ranges { get; set; } = new();
        public List<int> Completed { get; set; } = new();
        public string Fingerprint { get; set; } = "";
    }

    private static string Fingerprint(string url, long total, List<(long Start, long End)> ranges,
        ResumeValidator? validator)
    {
        var sb = new StringBuilder(url).Append('#').Append(total.ToString(CultureInfo.InvariantCulture));
        foreach (var range in ranges)
        {
            sb.Append('|').Append(range.Start.ToString(CultureInfo.InvariantCulture))
              .Append('-').Append(range.End.ToString(CultureInfo.InvariantCulture));
        }

        // 资源版本参与指纹：URL 不变但 ETag/Last-Modified 变化时旧分段记录立即作废。
        if (validator is not null)
        {
            sb.Append("#v=").Append(validator.Kind).Append(':').Append(validator.Value);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static PartsFile? LoadSidecar(string path, string url, long total,
        List<(long Start, long End)> ranges, ResumeValidator? validator)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var saved = JsonSerializer.Deserialize<PartsFile>(File.ReadAllText(path, Encoding.UTF8), Json.Options);
            var fingerprint = Fingerprint(url, total, ranges, validator);
            if (saved is null || !string.Equals(saved.Fingerprint, fingerprint, StringComparison.Ordinal) ||
                saved.Total != total || saved.Ranges.Count != ranges.Count)
            {
                return null;
            }

            for (var i = 0; i < ranges.Count; i++)
            {
                if (saved.Ranges[i].Length != 2 || saved.Ranges[i][0] != ranges[i].Start || saved.Ranges[i][1] != ranges[i].End)
                {
                    return null;
                }
            }

            return saved;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveSidecar(string path, string url, long total, List<(long Start, long End)> ranges,
        SortedSet<int> completed, ResumeValidator? validator)
    {
        try
        {
            var record = new PartsFile
            {
                Url = url,
                Total = total,
                Ranges = ranges.Select(r => new[] { r.Start, r.End }).ToList(),
                Completed = completed.ToList(),
                Fingerprint = Fingerprint(url, total, ranges, validator)
            };
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record, Json.Options), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);

            // F3：同时写出 macOS DownloadSidecar 兼容的 <目标>.siphon-meta，
            // 让两边工具能互相读取续传进度。parts = [start, cursor, end]（cursor 为已落盘偏移）。
            WriteMacCompatSidecar(path, url, total, ranges, completed, validator);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Siphon] 分段续传记录写入失败：{ex.Message}");
        }
    }

    /// <summary>F3： macOS Sidecar.path = destination + ".siphon-meta" 的兼容格式。</summary>
    private static void WriteMacCompatSidecar(string partsPath, string url, long total,
        List<(long Start, long End)> ranges, SortedSet<int> completed, ResumeValidator? validator)
    {
        try
        {
            var destination = partsPath.EndsWith(".siphon-parts", StringComparison.Ordinal)
                ? partsPath[..^".siphon-parts".Length]
                : partsPath;
            var parts = new JsonArray();
            for (var i = 0; i < ranges.Count; i++)
            {
                var cursor = completed.Contains(i) ? ranges[i].End + 1 : ranges[i].Start;
                parts.Add(new JsonArray(ranges[i].Start, cursor, ranges[i].End));
            }

            var meta = new JsonObject
            {
                ["version"] = 1,
                ["total"] = total,
                ["etag"] = validator?.ETag,
                ["lastModified"] = validator?.LastModified,
                ["resumeAttempts"] = 0,
                ["parts"] = parts,
                ["completed"] = completed.Count == ranges.Count ? true : null
            };
            var temp = destination + ".siphon-meta.tmp";
            File.WriteAllText(temp, meta.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, destination + ".siphon-meta", overwrite: true);
        }
        catch
        {
            // 兼容 sidecar 失败不影响主续传记录。
        }
    }

    private static (string Sha256, string? Md5) ComputeHashes(string path, bool includeMd5)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = includeMd5 ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha.AppendData(buffer.AsSpan(0, read));
            md5?.AppendData(buffer.AsSpan(0, read));
        }

        return (Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(),
            md5 is null ? null : Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant());
    }

    private static void VerifyHex(string algorithm, string actual, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return;
        }

        var normalized = expected.Trim().ToLowerInvariant();
        var colon = normalized.IndexOf(':');
        if (colon >= 0 && colon + 1 < normalized.Length)
        {
            normalized = normalized[(colon + 1)..];
        }

        if (!string.Equals(actual, normalized, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{algorithm} 校验失败：期望 {normalized}，实际 {actual}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 清理失败不改变下载结果。
        }
    }
}

// MARK: - IFeatureService 服务

public sealed class SegmentDownloadService : IFeatureService
{
    public string Name => "segment-download";
    public string Description => "HTTP Range 分段下载（限速、续传、校验）并返回字节数与 SHA256";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var dest = FeatureResult.String(args, "dest");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail("url 与 dest 不能为空");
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

            var rateLimit = FeatureResult.Int(args, "rateBytesPerSecond", 0);
            var assembler = new SegmentAssembler(FeatureResult.Int(args, "concurrency", 6));
            var result = await assembler.DownloadAsync(
                url,
                dest,
                FeatureResult.Int(args, "segments", 0),
                rateLimit > 0 ? rateLimit : null,
                headers,
                FeatureResult.String(args, "md5"),
                FeatureResult.String(args, "sha256"),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return FeatureResult.Ok(node =>
            {
                node["bytes"] = result.Bytes;
                node["segments"] = result.Segments;
                node["sha256"] = result.Sha256;
                node["md5"] = result.Md5;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
