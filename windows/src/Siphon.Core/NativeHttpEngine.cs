using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace Siphon.Core;

/// <summary>
/// 原生 HTTP 引擎：HttpClient + Range 断点续传。
///
/// P0 采用单流 + Range 续传（不做 macOS 版的多段 work-stealing），
/// 但落盘、暂停保留 .siphon-part、恢复时从已有字节继续、完成后校验并原子改名
/// 都是真实可用的。服务器不支持 Range 时自动从头重下。
/// </summary>
public sealed class NativeHttpEngine : IDownloadEngine
{
    public const string PartSuffix = ".siphon-part";

    private static readonly HttpClient Client = CreateClient();

    public string Name => "native";

    public bool CanHandle(DownloadTask task)
        => task.Protocol is "http" or "https";

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(task.Source, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(L10n.T("无效的 URL：{0}", task.Source));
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

        Directory.CreateDirectory(directory);
        // Content-Disposition 可能改写 task.Destination，续传 sidecar 始终按原始目标路径读写。
        var originalDestination = task.Destination;
        var partPath = originalDestination + PartSuffix;

        long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        // 借鉴 gopeed / HyperDM：续传前必须确认远端资源没有变。sidecar 记录上次响应的
        // 强 ETag（或足够旧的 Last-Modified），part 长度对不上则视为状态失效。
        // 只校验 URL：sidecar 是在收到响应头时写的，那时 part 还没有字节，
        // 若用 Length 比对会把每次暂停后的续传都误判成「状态失效」而丢掉强校验器。
        // 真实偏移由 Range 头给出，最终完整性由 total 检查与校验和兜底。
        var savedValidator = ResumeStateStore.Load(originalDestination, task.Source)?.Validator;
        if (savedValidator is null && SidecarContract.Read(originalDestination) is { } sharedSidecar)
        {
            // 兼容 macOS/Rust 写出的 .siphon-meta：从 ETag/Last-Modified 还原校验器。
            savedValidator = ResumeValidator.From(
                sharedSidecar.ETag,
                sharedSidecar.ETag is not null ? "etag" : "last-modified",
                sharedSidecar.ETag,
                sharedSidecar.LastModified);
        }

        // K11：表单重放——扩展接管表单提交产生的下载时带表单体，按 POST 重放取文件。
        using var request = new HttpRequestMessage(
            string.IsNullOrWhiteSpace(task.PostData) ? HttpMethod.Get : HttpMethod.Post, uri);
        if (!string.IsNullOrWhiteSpace(task.PostData))
        {
            request.Content = new StringContent(task.PostData, System.Text.Encoding.UTF8,
                "application/x-www-form-urlencoded");
        }

        ApplyHeaders(request, task);

        var client = await CreateClientAsync(task, uri, cancellationToken).ConfigureAwait(false);
        HttpResponseMessage response;
        try
        {
            if (existing > 0 && savedValidator is not null &&
                !await ResumeStillValidAsync(client, uri, task, savedValidator, cancellationToken)
                    .ConfigureAwait(false))
            {
                // If-Range 探测返回 200：资源已变，旧的 part 前缀属于另一个版本，必须丢弃。
                existing = 0;
                TryDelete(partPath);
                savedValidator = null;
                ResumeStateStore.Delete(originalDestination);
                SidecarContract.Delete(originalDestination);
            }

            if (existing > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existing, null);
                ResumeValidation.ApplyIfRange(request, savedValidator);
            }

            response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!ReferenceEquals(client, Client))
            {
                client.Dispose();
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        var resumed = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        var currentValidator = ResumeValidation.Extract(response);
        if (resumed && savedValidator is not null && currentValidator is not null &&
            !string.Equals(savedValidator.Value, currentValidator.Value, StringComparison.Ordinal))
        {
            // 服务端忽略了 If-Range，且资源在探测之后又被替换：宁可报错重来，也不拼混合版本。
            response.Dispose();
            TryDelete(partPath);
            ResumeStateStore.Delete(originalDestination);
            SidecarContract.Delete(originalDestination);
            throw new InvalidDataException(L10n.T("远端资源在续传过程中发生变化，已丢弃缓存，请重试任务"));
        }

        if (!resumed)
        {
            existing = 0;
            TryDelete(partPath);
        }

        var total = ResolveTotal(response, existing);
        task.Total = total;
        task.Downloaded = existing;
        ResumeStateStore.Save(originalDestination, task.Source, total, existing, currentValidator);
        SidecarContract.Write(originalDestination, total,
            new[] { (0L, existing, total - 1) },
            currentValidator?.ETag, currentValidator?.LastModified);

        // 下载过程中按 200ms 节流上报，避免进度回调淹没调度器。
        var stopwatch = Stopwatch.StartNew();
        var throttleClock = Stopwatch.StartNew();
        var lastReport = 0L;
        using var hasher = task.Checksum is null ? null : IncrementalHashFactory.TryCreate(task.Checksum);

        // 续传时哈希器必须把已有字节也算进去，否则校验和只覆盖后半段。
        if (hasher is not null && resumed && existing > 0 && File.Exists(partPath))
        {
            await using var existingStream = File.OpenRead(partPath);
            var hashBuffer = new byte[128 * 1024];
            int readExisting;
            while ((readExisting = await existingStream.ReadAsync(hashBuffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(hashBuffer, 0, readExisting);
            }
        }

        await using (var network = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var file = new FileStream(
                         partPath,
                         resumed ? FileMode.Append : FileMode.Create,
                         FileAccess.Write,
                         FileShare.Read,
                         1 << 20,
                         useAsync: true))
        {
            var buffer = new byte[128 * 1024];
            long downloaded = existing;

            while (true)
            {
                var read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hasher?.AppendData(buffer, 0, read);
                downloaded += read;
                task.Downloaded = downloaded;

                // 全局限速：按“已传输字节 / 限速”计算应耗时间，差额用于等待。
                // 每次最多等 200ms，保证暂停/取消能及时响应，也能在运行中调整限速。
                var limit = task.SpeedLimitBytes;
                if (limit > 0)
                {
                    var sessionBytes = downloaded - existing;
                    var targetSeconds = sessionBytes / (double)limit;
                    var lag = targetSeconds - throttleClock.Elapsed.TotalSeconds;
                    if (lag > 0.02)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(lag, 0.2)), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                if (stopwatch.ElapsedMilliseconds >= 200 && downloaded < total)
                {
                    var elapsed = Math.Max(1, stopwatch.ElapsedMilliseconds);
                    var speed = (downloaded - lastReport) * 1000d / elapsed;
                    // cursor = 下一个待写字节（macOS SegmentCoordinator 一致语义）；
                    // 完整落盘后不再写，保证 cursor <= end 的契约校验成立。
                    SidecarContract.Write(originalDestination, total,
                        new[] { (0L, downloaded, total - 1) },
                        currentValidator?.ETag, currentValidator?.LastModified);
                    progress.Report(new TransferProgress(downloaded, total, speed, 0));
                    lastReport = downloaded;
                    stopwatch.Restart();
                }
            }

            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            progress.Report(new TransferProgress(downloaded, total, 0, 0));

            if (total > 0 && downloaded < total)
            {
                throw new IOException(L10n.T("连接提前结束：{0}/{1} 字节", downloaded, total));
            }
        }

        // B15：RFC 3230 Digest 头校验（macOS ChecksumProbe 同口径）。
        // 只校验本次实际接收的字节流；续传时响应体的 Digest 覆盖了 [existing, total)，
        // 因此只对网络流单独哈希，不对已有字节重复计入。
        var digestHeader = response.Content.Headers.TryGetValues("Digest", out var digestValues)
            ? string.Join(", ", digestValues)
            : response.Headers.TryGetValues("Digest", out var digestHeaderValues)
                ? string.Join(", ", digestHeaderValues)
                : null;
        if (!string.IsNullOrWhiteSpace(digestHeader))
        {
            // Digest 覆盖整份响应体；此时文件流已含续传前缀，需从响应段起点重新哈希。
            // 用独立文件流读取 [existing, downloaded) 区间。
            try
            {
                await using var digestStream = new FileStream(partPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite);
                if (existing > 0)
                {
                    digestStream.Seek(existing, SeekOrigin.Begin);
                }

                var digestOk = await IntegritySupport.TryVerifyWantDigestAsync(
                    digestHeader, digestStream, cancellationToken).ConfigureAwait(false);
                if (!digestOk.Ok)
                {
                    throw new InvalidDataException(digestOk.Error ?? L10n.T("Digest 校验失败"));
                }
            }
            catch
            {
                TryDelete(partPath);
                throw;
            }
        }

        if (task.Checksum is not null)
        {
            try
            {
                var actual = hasher!.GetHashAndReset();
                VerifyHash(task.Checksum, actual);
            }
            catch
            {
                TryDelete(partPath);
                throw;
            }
        }

        // 服务器可能用 Content-Disposition 给出更准确的文件名；仅在用户没有显式命名时采用。
        ApplyContentDispositionName(task, response);
        response.Dispose();

        var overwrite = string.Equals(task.ConflictPolicy, "overwrite", StringComparison.OrdinalIgnoreCase);
        var finalPath = overwrite
            ? task.Destination
            : File.Exists(task.Destination)
                ? TaskNaming.UniquePath(directory, Path.GetFileName(task.Destination))
                : task.Destination;
        File.Move(partPath, finalPath, overwrite);
        // 发布顺序：.part 原子 rename 完成后才清续传 sidecar（sidecar.v1.json x-siphon-rules）。
        ResumeStateStore.Delete(originalDestination);
        SidecarContract.Delete(originalDestination);
        task.Destination = finalPath;
        if (task.Total <= 0)
        {
            task.Total = new FileInfo(finalPath).Length;
        }

        task.Downloaded = task.Total;
    }

    private static void ApplyHeaders(HttpRequestMessage request, DownloadTask task)
    {
        // E16：任务头里带了 User-Agent（默认浏览器 UA）就用它，否则补 Siphon 默认值。
        var hasUserAgent = task.Headers.Keys.Any(key =>
            string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase));
        if (!hasUserAgent)
        {
            request.Headers.UserAgent.ParseAdd("Siphon/0.6.4 (Windows)");
        }

        foreach (var header in task.Headers)
        {
            if (string.IsNullOrWhiteSpace(header.Key))
            {
                continue;
            }

            if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                request.Content ??= new ByteArrayContent(Array.Empty<byte>());
                request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
    }

    /// <summary>
    /// 1 字节 If-Range 探测（RFC 7233）：只取响应头，成本约一个 RTT。
    /// 206 表示强校验器仍匹配、可以安全续传；200 表示服务端判定资源已变（或不支持
    /// If-Range 的完整语义），调用方必须丢弃 part 从头下载。
    /// </summary>
    private static async Task<bool> ResumeStillValidAsync(HttpClient client, Uri uri, DownloadTask task,
        ResumeValidator validator, CancellationToken cancellationToken)
    {
        using var probe = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(probe, task);
        probe.Headers.Range = new RangeHeaderValue(0, 0);
        ResumeValidation.ApplyIfRange(probe, validator);
        using var response = await client.SendAsync(probe,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            return true;
        }

        if (response.IsSuccessStatusCode)
        {
            return false;
        }

        // 探测本身失败（5xx/网络）时不武断丢弃进度，交给主请求给出准确错误。
        return true;
    }

    private static HttpClient CreateClient()
    {
        // G07：默认连接池也要挂 ConnectCallback，否则自定义 DNS / 出站绑定对
        // 「无代理」这条最常见路径完全无效。
        var handler = OutboundBinding.Configure(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// 0.6.0：按任务代理优先；空值 / system / auto_detect 交给全局代理（规则 → 手动 / 系统）。
    /// direct 表示显式绕过。没有代理需求时复用静态客户端，保留连接池。
    /// E22：站点在自有证书信任表里时改用带 TLS 回调的 HttpClientHandler
    /// （回调按 host 查表放行自签证书），代价是这些任务没有自定义 DNS / 出站绑定。
    /// </summary>
    private static async Task<HttpClient> CreateClientAsync(DownloadTask task, Uri uri, CancellationToken cancellationToken)
    {
        var raw = task.Proxy?.Trim();

        if (raw is "direct")
        {
            return BuildClient(uri, null);
        }

        ProxyDecision decision;
        if (string.IsNullOrEmpty(raw) || raw is "system" or "auto_detect")
        {
            decision = await GlobalProxy.ResolveAsync(uri.ToString(), uri.Host, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var normalized = SystemProxy.NormalizeProxyUrl(raw);
            decision = normalized is null
                ? ProxyDecision.Direct
                : new ProxyDecision(normalized,
                    normalized.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? "socks" : "http", "task");
        }

        var proxy = decision.ProxyUrl;
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return BuildClient(uri, null);
        }

        if (!Uri.TryCreate(proxy, UriKind.Absolute, out var proxyUri) ||
            proxyUri.Scheme is not ("http" or "https" or "socks" or "socks4" or "socks5"))
        {
            SiphonLog.Warn(L10n.T("任务 {0} 的代理值无法识别：{1}，按直连处理", task.Name, proxy));
            return BuildClient(uri, null);
        }

        // G01：必须带 Credentials，否则填了用户名/口令也只会拿到 407。
        var webProxy = SystemProxy.CreateWebProxy(proxy);
        if (webProxy is null)
        {
            SiphonLog.Warn(L10n.T("任务 {0} 的代理值无法识别：{1}，按直连处理", task.Name, proxy));
            return BuildClient(uri, null);
        }

        if (!string.IsNullOrEmpty(proxyUri.UserInfo))
        {
            SiphonLog.Info(L10n.T("任务 {0} 通过需要认证的代理 {1}://{2}:{3}", task.Name, proxyUri.Scheme, proxyUri.Host, proxyUri.Port));
        }

        return BuildClient(uri, webProxy);
    }

    /// <summary>统一建客户端：站点在信任表里走带 TLS 回调的 HttpClientHandler，否则按原路径。</summary>
    private static HttpClient BuildClient(Uri uri, System.Net.WebProxy? webProxy)
    {
        // E22：信任表命中的站点——HttpClientHandler 提供 host 感知的 TLS 回调。
        if (SiteTrust.HasEntry(uri.Host))
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                AutomaticDecompression = DecompressionMethods.None,
                ServerCertificateCustomValidationCallback =
                    (request, certificate, chain, errors) =>
                        SiteTrust.Check(request?.RequestUri?.Host, certificate, errors)
            };
            if (webProxy is not null)
            {
                handler.Proxy = webProxy;
                handler.UseProxy = true;
            }

            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        // B13：出站绑定与代理同时生效（ConnectCallback 对代理连接同样适用）。
        return webProxy is null
            ? OutboundBinding.CreateClient() ?? Client
            : new HttpClient(OutboundBinding.CreateHandler(webProxy)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static long ResolveTotal(HttpResponseMessage response, long existing)
    {
        if (response.Content.Headers.ContentRange?.Length is { } rangeLength)
        {
            return rangeLength;
        }

        if (response.Content.Headers.ContentLength is { } contentLength)
        {
            return existing + contentLength;
        }

        return 0;
    }

    private static void ApplyContentDispositionName(DownloadTask task, HttpResponseMessage response)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var fileName = disposition?.FileNameStar ?? disposition?.FileName;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return;
        }

        // 只接受文件名部分，防止服务端用 ../ 写到目录外。
        var safe = TaskNaming.SanitizeFileName(Path.GetFileName(fileName.Trim('"')));
        if (string.IsNullOrWhiteSpace(safe) || task.Name == safe)
        {
            return;
        }

        // 用户显式命名过（Name 与 URL 推导不同）时不覆盖。
        if (!string.Equals(task.Name, TaskNaming.InferName(task.Source), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var directory = Path.GetDirectoryName(task.Destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        task.Name = safe;
        task.Destination = string.Equals(task.ConflictPolicy, "overwrite", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(directory, safe)
            : TaskNaming.UniquePath(directory, safe);
    }

    private static void VerifyHash(string spec, byte[] actual)
    {
        var (algorithm, expected) = ParseChecksum(spec);
        var actualHex = Convert.ToHexString(actual).ToLowerInvariant();
        if (!string.Equals(actualHex, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(L10n.T("校验和不匹配（{0}）", algorithm));
        }
    }

    /// <summary>
    /// 与 macOS ChecksumVerifier.normalize 同口径：支持 algorithm:hex 与裸 hex（默认 sha256），
    /// 并归一化 crc32/crc-32、sha-1/sha-256 等别名，非法 hex 直接拒绝。
    /// </summary>
    private static (string Algorithm, string Expected) ParseChecksum(string spec)
    {
        var trimmed = spec.Trim();
        string raw;
        string expected;
        var colon = trimmed.IndexOf(':');
        if (colon > 0)
        {
            raw = trimmed[..colon].Trim().ToLowerInvariant();
            expected = trimmed[(colon + 1)..].Replace(" ", "").Replace("-", "").Trim().ToLowerInvariant();
        }
        else
        {
            raw = "sha256";
            expected = trimmed.Replace(" ", "").Replace("-", "").ToLowerInvariant();
        }

        var algorithm = raw switch
        {
            "crc32" or "crc-32" => "crc32",
            "md5" => "md5",
            "sha1" or "sha-1" => "sha1",
            "sha256" or "sha-256" => "sha256",
            "sha384" or "sha-384" => "sha384",
            "sha512" or "sha-512" => "sha512",
            _ => throw new NotSupportedException(L10n.T("不支持的校验算法：{0}", raw))
        };

        var hexLength = algorithm == "crc32" ? 8 : algorithm switch
        {
            "md5" => 32,
            "sha1" => 40,
            "sha256" => 64,
            "sha384" => 96,
            _ => 128
        };
        if (expected.Length == 0 || expected.Length != hexLength || !expected.All(Uri.IsHexDigit))
        {
            throw new NotSupportedException(L10n.T("非法校验值：{0}（{1} 需要 {2} 位十六进制）", expected, algorithm, hexLength));
        }

        return (algorithm, expected);
    }

    /// <summary>供 ChecksumVerifier 复用的公共归一化入口。</summary>
    internal static (string Algorithm, string Expected) ParseChecksumPublic(string spec)
        => ParseChecksum(spec);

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
            // 清理失败不影响错误上报。
        }
    }

    /// <summary>按校验算法创建增量哈希器；未知算法时直接抛错。CRC32 用 IEEE 802.3。</summary>
    private static class IncrementalHashFactory
    {
        public static HashAccumulator? TryCreate(string checksum)
            => HashAccumulator.Create(ParseChecksum(checksum).Algorithm);
    }
}