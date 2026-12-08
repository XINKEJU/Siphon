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
            throw new InvalidOperationException($"无效的 URL：{task.Source}");
        }

        if (string.IsNullOrWhiteSpace(task.Destination))
        {
            throw new InvalidOperationException("任务缺少保存路径");
        }

        var directory = Path.GetDirectoryName(task.Destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("任务保存路径无效");
        }

        Directory.CreateDirectory(directory);
        var partPath = task.Destination + PartSuffix;

        long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Siphon/0.5 (Windows)");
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

        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
        }

        var client = CreateClient(task, uri);
        HttpResponseMessage response;
        try
        {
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
        if (!resumed)
        {
            existing = 0;
            if (File.Exists(partPath))
            {
                File.Delete(partPath);
            }
        }

        var total = ResolveTotal(response, existing);
        task.Total = total;
        task.Downloaded = existing;

        // 下载过程中按 200ms 节流上报，避免进度回调淹没调度器。
        var stopwatch = Stopwatch.StartNew();
        var throttleClock = Stopwatch.StartNew();
        var lastReport = 0L;
        var hasher = task.Checksum is null ? null : IncrementalHashFactory.TryCreate(task.Checksum);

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

                if (stopwatch.ElapsedMilliseconds >= 200)
                {
                    var elapsed = Math.Max(1, stopwatch.ElapsedMilliseconds);
                    var speed = (downloaded - lastReport) * 1000d / elapsed;
                    progress.Report(new TransferProgress(downloaded, total, speed, 0));
                    lastReport = downloaded;
                    stopwatch.Restart();
                }
            }

            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            progress.Report(new TransferProgress(downloaded, total, 0, 0));

            if (total > 0 && downloaded < total)
            {
                throw new IOException($"连接提前结束：{downloaded}/{total} 字节");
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
        task.Destination = finalPath;
        if (task.Total <= 0)
        {
            task.Total = new FileInfo(finalPath).Length;
        }

        task.Downloaded = task.Total;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// 0.6.0：按任务代理优先于全局规则；direct/system/auto_detect 表示显式绕过全局代理。
    /// 没有代理需求时复用静态客户端，保留连接池。
    /// </summary>
    private static HttpClient CreateClient(DownloadTask task, Uri uri)
    {
        var raw = task.Proxy?.Trim();
        var selection = ProxyRouter.Shared.Resolve(uri.ToString(), uri.Host);
        string? proxy;

        if (string.IsNullOrEmpty(raw) || raw is "system" or "auto_detect")
        {
            proxy = selection.Proxy;
        }
        else if (raw is "direct")
        {
            return Client;
        }
        else
        {
            proxy = Uri.TryCreate(raw, UriKind.Absolute, out var parsed) && parsed.Host.Length > 0
                ? raw
                : $"http://{raw}";
        }

        if (string.IsNullOrWhiteSpace(proxy))
        {
            return Client;
        }

        if (!Uri.TryCreate(proxy, UriKind.Absolute, out var proxyUri) ||
            proxyUri.Scheme is not ("http" or "https" or "socks" or "socks4" or "socks5"))
        {
            SiphonLog.Warn($"任务 {task.Name} 的代理值无法识别：{proxy}，按直连处理");
            return Client;
        }

        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy(proxyUri),
            UseProxy = true,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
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
            throw new InvalidDataException($"校验和不匹配（{algorithm}）");
        }
    }

    private static (string Algorithm, string Expected) ParseChecksum(string spec)
    {
        var trimmed = spec.Trim();
        var colon = trimmed.IndexOf(':');
        if (colon > 0)
        {
            return (trimmed[..colon].Trim().ToLowerInvariant(), trimmed[(colon + 1)..].Replace(" ", ""));
        }

        return ("sha256", trimmed);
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
            // 清理失败不影响错误上报。
        }
    }

    /// <summary>按校验算法创建增量哈希器；未知算法时直接抛错。</summary>
    private static class IncrementalHashFactory
    {
        public static System.Security.Cryptography.IncrementalHash? TryCreate(string checksum)
        {
            var (algorithm, _) = ParseChecksum(checksum);
            var name = algorithm switch
            {
                "md5" => System.Security.Cryptography.HashAlgorithmName.MD5,
                "sha1" => System.Security.Cryptography.HashAlgorithmName.SHA1,
                "sha256" => System.Security.Cryptography.HashAlgorithmName.SHA256,
                "sha384" => System.Security.Cryptography.HashAlgorithmName.SHA384,
                "sha512" => System.Security.Cryptography.HashAlgorithmName.SHA512,
                _ => throw new NotSupportedException($"不支持的校验算法：{algorithm}")
            };

            return System.Security.Cryptography.IncrementalHash.CreateHash(name);
        }
    }
}