using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
namespace Siphon.Core;


/// <summary>ed2k:// 文件链接。</summary>
public sealed record Ed2kLink(string Name, long Size, string Hash);

/// <summary>一个 eD2K 源（peer 或服务器）。</summary>


/// <summary>一个 eD2K 源（peer 或服务器）。</summary>
public sealed record Ed2kPeer(string Host, int Port);

/// <summary>解析结果，包含链接内嵌的 |sources,host:port| 条目。</summary>


/// <summary>解析结果，包含链接内嵌的 |sources,host:port| 条目。</summary>
public sealed record Ed2kParsedLink(Ed2kLink Link, IReadOnlyList<Ed2kPeer> Sources);


public static class Ed2kUri
{
    /// <summary>解析 ed2k://|file|name|size|hash|/ 。</summary>
    public static bool TryParse(string uri, out Ed2kLink link)
    {
        link = null!;
        if (!TryParseDetailed(uri, out var parsed))
        {
            return false;
        }

        link = parsed.Link;
        return true;
    }

    /// <summary>
    /// 解析文件链接以及可选的 |sources,host:port,...| 段。
    /// hash 接受 32 字符十六进制（可带 0x / 分隔符）或百分号编码的 16 原始字节。
    /// </summary>
    public static bool TryParseDetailed(string uri, out Ed2kParsedLink parsed)
    {
        parsed = null!;
        if (string.IsNullOrWhiteSpace(uri) || !uri.StartsWith("ed2k://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 先按原始字符串分字段，再逐字段解码：文件名中的 %7C 不能被误当成分隔符。
        var body = uri["ed2k://".Length..];
        var parts = body.Split('|');
        // ed2k://|file|name|size|hash|/  -> ["", "file", name, size, hash, "/"]
        if (parts.Length < 5 || parts[0].Length != 0 ||
            !parts[1].Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string name;
        try
        {
            name = Uri.UnescapeDataString(parts[2]);
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (string.IsNullOrEmpty(name) || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 0)
        {
            return false;
        }

        if (!TryNormalizeHash(parts[4], out var hash))
        {
            return false;
        }

        var sources = new List<Ed2kPeer>();
        for (var i = 5; i < parts.Length; i++)
        {
            var field = parts[i];
            if (!field.StartsWith("sources,", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var entry in field["sources,".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = entry.LastIndexOf(':');
                if (separator <= 0 || separator == entry.Length - 1)
                {
                    continue;
                }

                var host = entry[..separator].Trim();
                if (int.TryParse(entry[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                    && host.Length > 0 && port is > 0 and <= 65535)
                {
                    sources.Add(new Ed2kPeer(host, port));
                }
            }
        }

        parsed = new Ed2kParsedLink(new Ed2kLink(name, size, hash), sources);
        return true;
    }

    /// <summary>生成规范链接 ed2k://|file|name|size|HASH|/ 。</summary>
    public static string Build(Ed2kLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.Size < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(link), L10n.T("文件大小不能为负"));
        }

        if (!TryNormalizeHash(link.Hash, out var hash))
        {
            throw new ArgumentException(L10n.T("eD2K 哈希必须是 16 字节（32 位十六进制）"), nameof(link));
        }

        return $"ed2k://|file|{EscapeName(link.Name)}|{link.Size.ToString(CultureInfo.InvariantCulture)}|{hash}|/";
    }

    private static bool TryNormalizeHash(string raw, out string hash)
    {
        hash = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var text = raw.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        text = text.Replace("-", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal);
        if (text.Length == 32)
        {
            foreach (var c in text)
            {
                if (!Uri.IsHexDigit(c))
                {
                    return false;
                }
            }

            hash = text.ToUpperInvariant();
            return true;
        }

        // 某些客户端把 16 字节哈希按 %XX 形式放在链接里。
        string unescaped;
        try
        {
            unescaped = Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (unescaped.Length == 16)
        {
            hash = Convert.ToHexString(Encoding.Latin1.GetBytes(unescaped));
            return true;
        }

        return false;
    }

    private static string EscapeName(string name)
    {
        var builder = new StringBuilder();
        foreach (var value in Encoding.UTF8.GetBytes(name))
        {
            var c = (char)value;
            if (value >= 0x20 && value < 0x7F && c is not ('|' or '/' or '%'))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }
}

/// <summary>eD2K 9500 KiB 分块 MD4 哈希（最后一块按实际长度）。</summary>


/// <summary>eD2K 9500 KiB 分块 MD4 哈希（最后一块按实际长度）。</summary>
public sealed class Ed2kChunkHasher
{
    public const int ChunkSize = 9_728_000; // 9500 KiB

    private readonly Stream _stream;
    private readonly long _size;

    public Ed2kChunkHasher(Stream stream, long size)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (size < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        _size = size;
    }

    /// <summary>返回每块的小写十六进制 MD4；空文件返回空块的 MD4。</summary>
    public async Task<List<string>> ComputeAsync(CancellationToken ct)
    {
        var hashes = new List<string>();
        if (_stream.CanSeek)
        {
            _stream.Position = 0;
        }

        var buffer = new byte[ChunkSize];
        var remaining = _size;
        var readAny = false;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var wanted = (int)Math.Min(buffer.Length, remaining);
            var read = await ReadExactlyAsync(_stream, buffer.AsMemory(0, wanted), ct).ConfigureAwait(false);
            hashes.Add(Md4.Hex(buffer.AsSpan(0, read)));
            remaining -= read;
            readAny = true;
            if (read < wanted)
            {
                break;
            }
        }

        if (!readAny)
        {
            hashes.Add(Md4.Hex(ReadOnlySpan<byte>.Empty));
        }

        return hashes;
    }

    internal static async ValueTask<int> ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>把分块摘要合成最终的 16 字节 eD2K 文件哈希。</summary>
    public static byte[] Combine(IReadOnlyList<string> chunkHashes)
    {
        if (chunkHashes.Count == 0)
        {
            return Md4.Compute(ReadOnlySpan<byte>.Empty);
        }

        if (chunkHashes.Count == 1)
        {
            return Convert.FromHexString(chunkHashes[0]);
        }

        var concatenated = new byte[chunkHashes.Count * 16];
        for (var i = 0; i < chunkHashes.Count; i++)
        {
            var digest = Convert.FromHexString(chunkHashes[i]);
            if (digest.Length != 16)
            {
                throw new FormatException(L10n.T("分块哈希 {0} 不是 16 字节", i));
            }

            digest.CopyTo(concatenated, i * 16);
        }

        return Md4.Compute(concatenated);
    }
}

/// <summary>审计清单中的逻辑 opcode，以及标准 eDonkey/eMule 线上 opcode。</summary>


/// <summary>审计清单中的逻辑 opcode，以及标准 eDonkey/eMule 线上 opcode。</summary>
public static class Ed2kOpcode
{
    // 清单定义的操作码（Simple 协议档位使用）。
    public const byte Hello = 0x01;
    public const byte Login = 0x02;
    public const byte FileSearch = 0x10;
    public const byte FileRequest = 0x13;
    public const byte FileStatus = 0x14;
    public const byte FileData = 0x16;
    public const byte EndOfDownload = 0x15;
    public const byte ServerStatus = 0x04;
    public const byte CancelTransfer = 0x0C;

    // 真实 eDonkey/eMule 线上操作码（Emule 档位，与公开网络及 fixture 互通）。
    public const byte WireHello = 0x01;
    public const byte WireHelloAnswer = 0x4C;
    public const byte WireLogin = 0x01;
    public const byte WireIdChange = 0x40;
    public const byte WireServerIdent = 0x41;
    public const byte WireServerStatus = 0x34;
    public const byte WireGetSources = 0x19;
    public const byte WireFoundSources = 0x42;
    public const byte WireStartUpload = 0x54;
    public const byte WireAcceptUpload = 0x55;
    public const byte WireRequestParts = 0x47;
    public const byte WireSendingPart = 0x46;
    public const byte WireEndOfDownload = 0x49;
    public const byte WireCancelTransfer = 0x56;
    public const byte WireNoSuchFile = 0x48;
    public const byte WireOutOfParts = 0x57;
    public const byte WireRequestParts64 = 0xA3;
    public const byte WireSendingPart64 = 0xA2;
}

/// <summary>Emule = 标准 eDonkey 线上协议；Simple = 审计清单列出的 0x01/0x02/…操作码。</summary>


/// <summary>Emule = 标准 eDonkey 线上协议；Simple = 审计清单列出的 0x01/0x02/…操作码。</summary>
public enum Ed2kProfile
{
    Emule,
    Simple
}

/// <summary>一帧 eDonkey 报文。</summary>


/// <summary>一帧 eDonkey 报文。</summary>
public readonly record struct Ed2kFrame(byte Marker, byte Opcode, byte[] Payload);

/// <summary>eDonkey TCP 封包：[marker][u32 LE size = 1 + payload][opcode][payload]。</summary>


/// <summary>eDonkey TCP 封包：[marker][u32 LE size = 1 + payload][opcode][payload]。</summary>
public static class Ed2kProtocol
{
    public const byte MarkerEdonkey = 0xE3;
    public const byte MarkerEmule = 0xC5;
    public const int BlockSize = 180 * 1024;
    public const int MaxFrameSize = 4 * 1024 * 1024;

    public static byte[] Encode(byte marker, byte opcode, ReadOnlySpan<byte> payload = default)
    {
        var frame = new byte[5 + 1 + payload.Length];
        frame[0] = marker;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1, 4), (uint)(1 + payload.Length));
        frame[5] = opcode;
        payload.CopyTo(frame.AsSpan(6));
        return frame;
    }

    public static async Task<Ed2kFrame> ReadFrameAsync(NetworkStream stream, CancellationToken ct, int timeoutMs)
    {
        var header = new byte[5];
        await ReadExactAsync(stream, header, ct, timeoutMs).ConfigureAwait(false);
        var marker = header[0];
        if (marker is not (MarkerEdonkey or MarkerEmule))
        {
            throw new IOException(L10n.T("eD2K 未知协议标记 0x{0:X2}", marker));
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
        if (size < 1 || size > MaxFrameSize)
        {
            throw new IOException(L10n.T("eD2K 报文长度非法：{0}", size));
        }

        var body = new byte[size];
        await ReadExactAsync(stream, body, ct, timeoutMs).ConfigureAwait(false);
        return new Ed2kFrame(marker, body[0], body.AsSpan(1).ToArray());
    }

    public static async ValueTask ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct, int timeoutMs)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs <= 0 ? 8000 : timeoutMs);
        var total = 0;
        while (total < buffer.Length)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer[total..], timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException(L10n.T("eD2K 读取超时"));
            }

            if (read == 0)
            {
                throw new IOException(L10n.T("eD2K 连接被对端关闭"));
            }

            total += read;
        }
    }
}

/// <summary>eD2K 服务器列表：可持久化到 ed2k-servers.txt，也可由 HttpClient 拉取列表 URL。</summary>


/// <summary>eD2K 服务器列表：可持久化到 ed2k-servers.txt，也可由 HttpClient 拉取列表 URL。</summary>
public static class Ed2kServerList
{
    private static readonly object Gate = new();
    private static readonly List<string> Items = new();
    private static bool _loaded;

    public static string DefaultFile => Path.Combine(SiphonPaths.Root, "ed2k-servers.txt");

    /// <summary>当前服务器/列表 URL。本地文件在首次访问时自动加载。</summary>
    public static IReadOnlyList<string> List()
    {
        lock (Gate)
        {
            LoadLocked();
            return Items.ToArray();
        }
    }

    public static bool Add(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var value = url.Trim();
        lock (Gate)
        {
            LoadLocked();
            if (Items.Any(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            Items.Add(value);
            SaveLocked();
            return true;
        }
    }

    public static bool Remove(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var value = url.Trim();
        lock (Gate)
        {
            LoadLocked();
            var removed = Items.RemoveAll(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                SaveLocked();
            }

            return removed;
        }
    }

    /// <summary>把 "host:port" 解析为端点；裸主机名使用默认 4661 端口。</summary>
    public static bool TryParseEndpoint(string text, out Ed2kPeer endpoint)
    {
        endpoint = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        var separator = value.LastIndexOf(':');
        if (separator > 0 && separator < value.Length - 1 &&
            int.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port is > 0 and <= 65535)
        {
            endpoint = new Ed2kPeer(value[..separator].Trim(), port);
            return endpoint.Host.Length > 0;
        }

        if (!value.Contains(':'))
        {
            endpoint = new Ed2kPeer(value, 4661);
            return true;
        }

        return false;
    }

    private static void LoadLocked()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        var path = DefaultFile;
        if (!File.Exists(path))
        {
            path = "ed2k-servers.txt";
        }

        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                var value = line.Trim();
                if (value.Length > 0 && !value.StartsWith('#'))
                {
                    Items.Add(value);
                }
            }
        }
        catch (IOException)
        {
            // 读取失败时保留空列表；下载路径会明确报错，绝不静默成功。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void SaveLocked()
    {
        try
        {
            SiphonPaths.EnsureCreated();
            File.WriteAllLines(DefaultFile, Items);
        }
        catch (IOException)
        {
            throw new InvalidOperationException(L10n.T("无法写入服务器列表文件：{0}", DefaultFile));
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException(L10n.T("无权写入服务器列表文件：{0}", DefaultFile));
        }
    }
}

/// <summary>
/// eD2K 下载引擎。使用真实 eDonkey/eMule TCP 帧、随机 user hash/peer id、
/// 服务器寻源、多源 180 KiB 分块请求、断点续传与取消保留。
/// 构造函数可注入 HttpClient（拉取服务器列表 URL）或服务器列表，便于本地 mock 测试。
/// </summary>


public sealed class Ed2kParseService : IFeatureService
{
    public string Name => "ed2k-parse";
    public string Description => L10n.T("解析 ed2k:// 文件链接为名称、大小与哈希");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var uri = FeatureResult.String(args, "uri");
        if (!Ed2kUri.TryParse(uri, out var link))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("无效的 ed2k:// 链接")));
        }

        return Task.FromResult(FeatureResult.Ok(result =>
        {
            result["name"] = link.Name;
            result["size"] = link.Size;
            result["hash"] = link.Hash;
            result["link"] = Ed2kUri.Build(link);
        }));
    }
}


public sealed class Ed2kHashService : IFeatureService
{
    public string Name => "ed2k-hash";
    public string Description => L10n.T("按 9500 KiB 分块计算本地文件的 eD2K MD4 哈希列表");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return FeatureResult.Fail(L10n.T("文件不存在"), "fileNotFound");
        }

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var hashes = await new Ed2kChunkHasher(stream, stream.Length).ComputeAsync(cancellationToken).ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var hash in hashes)
            {
                array.Add(hash);
            }

            return FeatureResult.Ok(result =>
            {
                result["hashes"] = array;
                result["chunkCount"] = hashes.Count;
                result["hash"] = Convert.ToHexString(Ed2kChunkHasher.Combine(hashes)).ToLowerInvariant();
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}


public sealed class Ed2kServersService : IFeatureService
{
    public string Name => "ed2k-servers";
    public string Description => L10n.T("列出、添加或移除 eD2K 服务器（host:port 或列表 URL）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "list").ToLowerInvariant();
        var url = FeatureResult.String(args, "url").Trim();

        try
        {
            switch (action)
            {
                case "add":
                    if (url.Length == 0)
                    {
                        return Task.FromResult(FeatureResult.Fail(L10n.T("add 需要提供 url")));
                    }

                    Ed2kServerList.Add(url);
                    break;
                case "remove":
                    if (url.Length == 0)
                    {
                        return Task.FromResult(FeatureResult.Fail(L10n.T("remove 需要提供 url")));
                    }

                    Ed2kServerList.Remove(url);
                    break;
                case "list":
                    break;
                default:
                    return Task.FromResult(FeatureResult.Fail(L10n.T("未知 action：{0}", action)));
            }

            var servers = Ed2kServerList.List();
            var array = new JsonArray();
            foreach (var server in servers)
            {
                array.Add(server);
            }

            return Task.FromResult(FeatureResult.Ok(result => result["servers"] = array));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

/// <summary>
/// B5 诊断入口：验证能否与 eD2K 服务器完成登录握手。
/// 真实文件下载还需要可用的 peer，仓库内无法凭空构造，因此把「服务器协议」与「peer 传输」分开验证。
/// </summary>


/// <summary>
/// B5 诊断入口：验证能否与 eD2K 服务器完成登录握手。
/// 真实文件下载还需要可用的 peer，仓库内无法凭空构造，因此把「服务器协议」与「peer 传输」分开验证。
/// </summary>
public sealed class Ed2kProbeService : IFeatureService
{
    public string Name => "ed2k-probe";

    public string Description => L10n.T("连接 eD2K 服务器并完成登录握手（不下载文件），用于验证服务器协议路径");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var host = FeatureResult.String(args, "host");
        var port = FeatureResult.Int(args, "port", 4661);
        if (string.IsNullOrWhiteSpace(host))
        {
            return FeatureResult.Fail(L10n.T("host 不能为空"));
        }

        if (port is <= 0 or > 65535)
        {
            return FeatureResult.Fail(L10n.T("port 必须在 1-65535 之间"));
        }

        using var engine = new Ed2kEngine();
        try
        {
            var detail = await engine.ProbeAsync(host, port, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["host"] = host;
                node["port"] = port;
                node["handshake"] = true;
                node["detail"] = detail;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

