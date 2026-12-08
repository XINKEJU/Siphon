using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

// ---------------------------------------------------------------------------
// B5 — eD2K：MD4 / 链接 / 分块哈希 / 真实 eDonkey TCP 传输 / 服务器列表
// ---------------------------------------------------------------------------

/// <summary>RFC 1320 MD4。eD2K 文件哈希以 MD4 为基础，BCL 没有 MD4，必须自带实现。</summary>
public static class Md4
{
    private static readonly int[] Round2Index = { 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15 };
    private static readonly int[] Round3Index = { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };
    private static readonly int[] Shift1 = { 3, 7, 11, 19 };
    private static readonly int[] Shift2 = { 3, 5, 9, 13 };
    private static readonly int[] Shift3 = { 3, 9, 11, 15 };

    /// <summary>计算 16 字节 MD4 摘要。</summary>
    public static byte[] Compute(ReadOnlySpan<byte> data)
    {
        // 0x80 + 最多 8 字节长度，按 64 字节分块对齐。
        var paddedLength = checked(((data.Length + 8) / 64 + 1) * 64);
        var message = new byte[paddedLength];
        data.CopyTo(message);
        message[data.Length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(
            message.AsSpan(paddedLength - 8, 8), (ulong)data.Length * 8UL);

        uint h0 = 0x67452301, h1 = 0xEFCDAB89, h2 = 0x98BADCFE, h3 = 0x10325476;

        Span<uint> x = stackalloc uint[16];
        for (var block = 0; block < paddedLength; block += 64)
        {
            for (var i = 0; i < 16; i++)
            {
                x[i] = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(block + i * 4, 4));
            }

            uint a = h0, b = h1, c = h2, d = h3;

            // F(X,Y,Z) = (X & Y) | (~X & Z)
            for (var k = 0; k < 16; k++)
            {
                var f = (b & c) | (~b & d);
                a = RotateLeft(unchecked(a + f + x[k]), Shift1[k % 4]);
                (a, b, c, d) = (d, a, b, c);
            }

            // G(X,Y,Z) = (X&Y)|(X&Z)|(Y&Z), + 0x5A827999
            for (var k = 0; k < 16; k++)
            {
                var g = (b & c) | (b & d) | (c & d);
                a = RotateLeft(unchecked(a + g + x[Round2Index[k]] + 0x5A827999u), Shift2[k % 4]);
                (a, b, c, d) = (d, a, b, c);
            }

            // H(X,Y,Z) = X ^ Y ^ Z, + 0x6ED9EBA1
            for (var k = 0; k < 16; k++)
            {
                var h = b ^ c ^ d;
                a = RotateLeft(unchecked(a + h + x[Round3Index[k]] + 0x6ED9EBA1u), Shift3[k % 4]);
                (a, b, c, d) = (d, a, b, c);
            }

            h0 = unchecked(h0 + a);
            h1 = unchecked(h1 + b);
            h2 = unchecked(h2 + c);
            h3 = unchecked(h3 + d);
        }

        var result = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), h0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), h1);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), h2);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12, 4), h3);
        return result;
    }

    /// <summary>RFC 1320 标准向量自校验（"" 与 "abc"）。</summary>
    public static bool SelfTest()
    {
        var empty = Convert.ToHexString(Compute(ReadOnlySpan<byte>.Empty)).ToLowerInvariant();
        var abc = Convert.ToHexString(Compute("abc"u8)).ToLowerInvariant();
        return empty == "31d6cfe0d16ae931b73c59d7e0c089c0"
            && abc == "a448017aaf21d8525fc10ae87aa6729d";
    }

    public static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(Md4.Compute(data)).ToLowerInvariant();

    private static uint RotateLeft(uint value, int count) => (value << count) | (value >> (32 - count));
}

/// <summary>ed2k:// 文件链接。</summary>
public sealed record Ed2kLink(string Name, long Size, string Hash);

/// <summary>一个 eD2K 源（peer 或服务器）。</summary>
public sealed record Ed2kPeer(string Host, int Port);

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
            throw new ArgumentOutOfRangeException(nameof(link), "文件大小不能为负");
        }

        if (!TryNormalizeHash(link.Hash, out var hash))
        {
            throw new ArgumentException("eD2K 哈希必须是 16 字节（32 位十六进制）", nameof(link));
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
                throw new FormatException($"分块哈希 {i} 不是 16 字节");
            }

            digest.CopyTo(concatenated, i * 16);
        }

        return Md4.Compute(concatenated);
    }
}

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
public enum Ed2kProfile
{
    Emule,
    Simple
}

/// <summary>一帧 eDonkey 报文。</summary>
public readonly record struct Ed2kFrame(byte Marker, byte Opcode, byte[] Payload);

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
            throw new IOException($"eD2K 未知协议标记 0x{marker:X2}");
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1, 4));
        if (size < 1 || size > MaxFrameSize)
        {
            throw new IOException($"eD2K 报文长度非法：{size}");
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
                throw new IOException("eD2K 读取超时");
            }

            if (read == 0)
            {
                throw new IOException("eD2K 连接被对端关闭");
            }

            total += read;
        }
    }
}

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
            throw new InvalidOperationException($"无法写入服务器列表文件：{DefaultFile}");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"无权写入服务器列表文件：{DefaultFile}");
        }
    }
}

/// <summary>
/// eD2K 下载引擎。使用真实 eDonkey/eMule TCP 帧、随机 user hash/peer id、
/// 服务器寻源、多源 180 KiB 分块请求、断点续传与取消保留。
/// 构造函数可注入 HttpClient（拉取服务器列表 URL）或服务器列表，便于本地 mock 测试。
/// </summary>
public sealed class Ed2kEngine : IDownloadEngine, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly IReadOnlyList<string> _servers;
    private readonly int _timeoutMs;
    private readonly Ed2kProfile _profile;
    private readonly byte[] _userHash;
    private readonly byte[] _peerId;
    private const ushort ListenPort = 4662;

    public Ed2kEngine(
        HttpClient? httpClient = null,
        IReadOnlyList<string>? servers = null,
        string? serverListPath = null,
        int connectTimeoutMs = 8000,
        Ed2kProfile profile = Ed2kProfile.Emule)
    {
        _http = httpClient ?? new HttpClient();
        _ownsHttp = httpClient is null;
        _servers = servers?.ToArray() ?? Array.Empty<string>();
        ServerListPath = string.IsNullOrWhiteSpace(serverListPath) ? Ed2kServerList.DefaultFile : serverListPath!;
        _timeoutMs = connectTimeoutMs;
        _profile = profile;

        _userHash = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        _userHash[5] = 0x0E;  // eMule 用来区分 client HELLO 与 server LOGIN 的标记
        _userHash[14] = 0x6F;
        _peerId = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);
    }

    public string ServerListPath { get; }

    public string Name => "ed2k";

    public bool CanHandle(DownloadTask task) =>
        task is not null && (task.Protocol.Equals("ed2k", StringComparison.OrdinalIgnoreCase) ||
            task.Source.StartsWith("ed2k://", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// B5 诊断：连接一个 eD2K 服务器、发登录与状态查询，确认能收到服务器握手。
    /// 只验证「服务器协议路径」，不搜索文件也不下载（那还需要真实 peer）。
    /// </summary>
    public async Task<string> ProbeAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        var stream = client.GetStream();

        await SendAsync(stream, BuildLogin(), cancellationToken).ConfigureAwait(false);
        await SendAsync(stream, BuildServerStatus(), cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < 12; i++)
        {
            var frame = await Ed2kProtocol.ReadFrameAsync(stream, cancellationToken, _timeoutMs)
                .ConfigureAwait(false);
            if (IsServerHandshake(frame))
            {
                return $"握手成功：opcode=0x{frame.Opcode:X2}，载荷 {frame.Payload.Length} 字节";
            }
        }

        throw new InvalidOperationException("已连接但 12 帧内没有收到服务器握手（可能不是 eD2K 服务器或需要更高协议版本）");
    }

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (!Ed2kUri.TryParseDetailed(task.Source, out var parsed))
        {
            throw new FormatException($"无效的 ed2k 链接：{task.Source}");
        }

        var link = parsed.Link;
        if (link.Size <= 0)
        {
            throw new InvalidDataException("eD2K 文件大小为 0，无法传输");
        }

        var fileHash = Convert.FromHexString(link.Hash);
        progress?.Report(new TransferProgress(0, link.Size, 0, 0));

        var peers = new List<Ed2kPeer>(parsed.Sources);
        if (peers.Count == 0)
        {
            peers.AddRange(await DiscoverSourcesAsync(fileHash, link.Size, cancellationToken).ConfigureAwait(false));
        }

        if (peers.Count == 0)
        {
            throw new InvalidOperationException(
                "没有可用的 eD2K 源：链接未携带 |sources,host:port|，且已配置的服务器均不可用；" +
                "Kad DHT 未实现，无法凭哈希自行寻源。");
        }

        await TransferAsync(link, fileHash, peers, task.Destination, progress, cancellationToken).ConfigureAwait(false);
    }

    // MARK: - 服务器寻源

    private async Task<List<Ed2kPeer>> DiscoverSourcesAsync(byte[] fileHash, long size, CancellationToken ct)
    {
        var found = new List<Ed2kPeer>();
        var endpoints = await ResolveServerEndpointsAsync(ct).ConfigureAwait(false);
        foreach (var server in endpoints)
        {
            ct.ThrowIfCancellationRequested();
            TcpClient? client = null;
            try
            {
                client = new TcpClient();
                await client.ConnectAsync(server.Host, server.Port, ct).ConfigureAwait(false);
                var stream = client.GetStream();

                await SendAsync(stream, BuildLogin(), ct).ConfigureAwait(false);
                await SendAsync(stream, BuildServerStatus(), ct).ConfigureAwait(false);
                for (var i = 0; i < 12; i++)
                {
                    var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                    if (IsServerHandshake(frame))
                    {
                        break;
                    }
                }

                await SendAsync(stream, BuildFileSearch(fileHash, size), ct).ConfigureAwait(false);
                for (var i = 0; i < 12; i++)
                {
                    var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                    if (frame.Payload.Length < 17 ||
                        !(_profile == Ed2kProfile.Simple
                            ? frame.Opcode is Ed2kOpcode.FileStatus or Ed2kOpcode.FileData or Ed2kOpcode.ServerStatus
                            : frame.Opcode == Ed2kOpcode.WireFoundSources))
                    {
                        continue;
                    }

                    var sources = ParseSources(frame.Payload);
                    if (sources.Count > 0)
                    {
                        foreach (var peer in sources)
                        {
                            if (!found.Contains(peer))
                            {
                                found.Add(peer);
                            }
                        }

                        return found;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
            {
                // 单个服务器失败就换下一个，找不到源时由调用方明确抛错。
            }
            finally
            {
                client?.Dispose();
            }
        }

        return found;
    }

    private async Task<List<Ed2kPeer>> ResolveServerEndpointsAsync(CancellationToken ct)
    {
        var result = new List<Ed2kPeer>();
        var entries = new List<string>(_servers);
        if (entries.Count == 0)
        {
            entries.AddRange(Ed2kServerList.List());
        }

        if (entries.Count == 0 && File.Exists(ServerListPath))
        {
            entries.AddRange(File.ReadAllLines(ServerListPath)
                .Select(x => x.Trim())
                .Where(x => x.Length > 0 && !x.StartsWith('#')));
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var value = entry.Trim();
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var text = await _http.GetStringAsync(value, ct).ConfigureAwait(false);
                    foreach (var line in text.Split('\n'))
                    {
                        var candidate = line.Trim();
                        if (candidate.Length > 0 && !candidate.StartsWith('#') &&
                            Ed2kServerList.TryParseEndpoint(candidate, out var endpoint) &&
                            !result.Contains(endpoint))
                        {
                            result.Add(endpoint);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
                {
                    // 列表 URL 不可达：记录行为空，最终由调用方抛明确错误。
                }
            }
            else if (Ed2kServerList.TryParseEndpoint(value, out var endpoint) && !result.Contains(endpoint))
            {
                result.Add(endpoint);
            }
        }

        return result;
    }

    /// <summary>OP_FOUND_SOURCES / FILE_STATUS：<hash16><count><ip4 + port u16 LE>*。</summary>
    internal static List<Ed2kPeer> ParseSources(byte[] payload)
    {
        var result = new List<Ed2kPeer>();
        if (payload.Length < 17)
        {
            return result;
        }

        var offset = 16;
        int count;
        if (payload[offset] <= 32 && payload.Length >= 17 + payload[offset] * 6)
        {
            count = payload[offset];
            offset++;
        }
        else if (payload.Length >= 20)
        {
            count = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset, 4));
            offset += 4;
        }
        else
        {
            return result;
        }

        for (var i = 0; i < count && offset + 6 <= payload.Length; i++)
        {
            var host = $"{payload[offset]}.{payload[offset + 1]}.{payload[offset + 2]}.{payload[offset + 3]}";
            var port = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(offset + 4, 2));
            offset += 6;
            if (port > 0)
            {
                result.Add(new Ed2kPeer(host, port));
            }
        }

        return result;
    }

    // MARK: - 消息构造

    private byte[] BuildHello()
    {
        if (_profile == Ed2kProfile.Simple)
        {
            var simple = new byte[20];
            _userHash.CopyTo(simple, 0);
            _peerId.CopyTo(simple, 16);
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.Hello, simple);
        }

        var writer = new Ed2kWriter();
        writer.U8(0x10);
        writer.Bytes(_userHash);
        writer.U32(0);                 // client id（等待服务器分配）
        writer.U16(ListenPort);
        writer.U32(2);
        writer.StringTag("name", "Siphon");
        writer.StringTag("version", "1.0");
        writer.U32(0);                 // server ip
        writer.U16(0);                 // server port
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireHello, writer.Data);
    }

    private byte[] BuildEmuleInfo()
    {
        var writer = new Ed2kWriter();
        writer.U16(0x3C);
        writer.U32(0);
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEmule, Ed2kOpcode.WireHello, writer.Data);
    }

    private byte[] BuildLogin()
    {
        if (_profile == Ed2kProfile.Simple)
        {
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.Login, _userHash);
        }

        var writer = new Ed2kWriter();
        writer.Bytes(_userHash);
        writer.U32(0);
        writer.U16(ListenPort);
        writer.U32(2);
        writer.StringTag("name", "Siphon");
        writer.StringTag("version", "1.0");
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireLogin, writer.Data);
    }

    private byte[] BuildServerStatus()
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.ServerStatus : Ed2kOpcode.WireServerStatus;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode);
    }

    private byte[] BuildFileSearch(byte[] fileHash, long size)
    {
        if (_profile == Ed2kProfile.Simple)
        {
            var payload = new byte[24];
            fileHash.CopyTo(payload, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(16, 8), (ulong)size);
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.FileSearch, payload);
        }

        var writer = new Ed2kWriter();
        writer.Bytes(fileHash);
        if (size <= uint.MaxValue)
        {
            writer.U32((uint)size);
        }
        else
        {
            writer.U32(0);
            writer.U64((ulong)size);
        }

        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireGetSources, writer.Data);
    }

    private byte[] BuildFileStatus(byte[] fileHash)
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.FileStatus : Ed2kOpcode.WireStartUpload;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode, fileHash);
    }

    private byte[] BuildStartUpload(byte[] fileHash) =>
        Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireStartUpload, fileHash);

    private byte[] BuildRequestParts(byte[] fileHash, long start, long end, bool use64)
    {
        if (_profile == Ed2kProfile.Simple)
        {
            var payload = new byte[28];
            fileHash.CopyTo(payload, 0);
            BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(16, 8), (ulong)start);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(24, 4), (uint)(end - start));
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.FileRequest, payload);
        }

        if (use64)
        {
            var writer = new Ed2kWriter();
            writer.Bytes(fileHash);
            writer.U64((ulong)start);
            writer.U64((ulong)end);
            return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEmule, Ed2kOpcode.WireRequestParts64, writer.Data);
        }

        var request = new byte[40];
        fileHash.CopyTo(request, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(16, 4), (uint)start);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(28, 4), (uint)end);
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, Ed2kOpcode.WireRequestParts, request);
    }

    private byte[] BuildEndOfDownload(byte[] fileHash)
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.EndOfDownload : Ed2kOpcode.WireEndOfDownload;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode, fileHash);
    }

    private byte[] BuildCancelTransfer(byte[] fileHash)
    {
        var opcode = _profile == Ed2kProfile.Simple ? Ed2kOpcode.CancelTransfer : Ed2kOpcode.WireCancelTransfer;
        return Ed2kProtocol.Encode(Ed2kProtocol.MarkerEdonkey, opcode, fileHash);
    }

    private static bool IsServerHandshake(Ed2kFrame frame) =>
        frame.Opcode is Ed2kOpcode.WireIdChange or Ed2kOpcode.WireServerIdent or Ed2kOpcode.ServerStatus;

    // MARK: - 传输

    private async Task TransferAsync(
        Ed2kLink link, byte[] fileHash, IReadOnlyList<Ed2kPeer> peers, string destination,
        IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var total = link.Size;
        var use64 = total > uint.MaxValue;
        var blockCount = (int)((total + Ed2kProtocol.BlockSize - 1) / Ed2kProtocol.BlockSize);
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var partPath = destination + ".siphon-part";
        await using var file = new FileStream(destination, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
            Ed2kProtocol.BlockSize, FileOptions.RandomAccess);
        if (file.Length != total)
        {
            SparseFile.Preallocate(file, total); // 稀疏预分配，取消后已写入的块可续传
        }

        var map = BlockMap.Load(partPath, link.Hash, total, Ed2kProtocol.BlockSize, blockCount);
        var known = map.ReceivedCount;
        var started = DateTimeOffset.UtcNow;
        var connectedPeers = 0;
        var cancelSent = false;

        void Report(long downloaded)
        {
            var elapsed = (DateTimeOffset.UtcNow - started).TotalSeconds;
            var speed = elapsed > 0 ? downloaded / elapsed : 0;
            progress?.Report(new TransferProgress(downloaded, total, speed, connectedPeers));
        }

        Report(known * (long)Ed2kProtocol.BlockSize);

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var missing = Enumerable.Range(0, blockCount).Where(i => !map[i]).ToList();
                if (missing.Count == 0)
                {
                    break;
                }

                var progressed = false;
                foreach (var peer in peers)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!missing.Any(i => !map[i]))
                    {
                        break;
                    }

                    try
                    {
                        var got = await DrainPeerAsync(peer, fileHash, total, use64, map, file, blockCount, ct).ConfigureAwait(false);
                        if (got > 0)
                        {
                            progressed = true;
                            connectedPeers++;
                            Report(map.ReceivedCount * (long)Ed2kProtocol.BlockSize);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or InvalidOperationException)
                    {
                        // 单个源失败不影响其他源；全部失败时下面明确报错。
                    }
                }

                if (!progressed)
                {
                    throw new IOException($"eD2K 下载不完整：仍有 {missing.Count}/{blockCount} 个分块未取到（{peers.Count} 个源均不可用）");
                }
            }

            Report(total);
        }
        catch (OperationCanceledException) when (!cancelSent)
        {
            cancelSent = true;
            // 尽力通知对端；无论成功与否都保留部分文件与块位图供续传。
            try
            {
                using var cancelClient = new TcpClient();
                await cancelClient.ConnectAsync(peers[0].Host, peers[0].Port, CancellationToken.None).ConfigureAwait(false);
                var cancelStream = cancelClient.GetStream();
                await SendAsync(cancelStream, BuildCancelTransfer(fileHash), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 取消通知失败不影响保留续传状态。
            }

            throw;
        }
        finally
        {
            map.Save(partPath, link.Hash, total, Ed2kProtocol.BlockSize);
            await file.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // 最终哈希校验：损坏/伪造的块绝不能被报告为成功。
        var hashes = await new Ed2kChunkHasher(file, total).ComputeAsync(ct).ConfigureAwait(false);
        var actual = Convert.ToHexString(Ed2kChunkHasher.Combine(hashes));
        if (!string.Equals(actual, link.Hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"eD2K 校验失败：期望 {link.Hash}，实际 {actual}");
        }

        File.Delete(partPath);
    }

    private async Task<int> DrainPeerAsync(
        Ed2kPeer peer, byte[] fileHash, long total, bool use64, BlockMap map,
        FileStream file, int blockCount, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(peer.Host, peer.Port, ct).ConfigureAwait(false);
        var stream = client.GetStream();

        await SendAsync(stream, BuildHello(), ct).ConfigureAwait(false);
        if (_profile == Ed2kProfile.Emule)
        {
            await SendAsync(stream, BuildEmuleInfo(), ct).ConfigureAwait(false);
        }

        var handshakeOk = false;
        for (var i = 0; i < 12; i++)
        {
            var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
            if (frame.Marker == Ed2kProtocol.MarkerEdonkey && frame.Opcode == Ed2kOpcode.WireNoSuchFile)
            {
                throw new InvalidOperationException("eD2K 节点报告无此文件");
            }

            if (frame.Opcode is Ed2kOpcode.WireHelloAnswer or Ed2kOpcode.WireHello or Ed2kOpcode.FileStatus)
            {
                handshakeOk = true;
                break;
            }
        }

        if (!handshakeOk)
        {
            throw new InvalidOperationException("eD2K 握手未收到 HELLO 应答");
        }

        if (_profile == Ed2kProfile.Simple)
        {
            await SendAsync(stream, BuildLogin(), ct).ConfigureAwait(false);
            await SendAsync(stream, BuildFileStatus(fileHash), ct).ConfigureAwait(false);
        }
        else
        {
            await SendAsync(stream, BuildStartUpload(fileHash), ct).ConfigureAwait(false);
        }

        if (_profile == Ed2kProfile.Emule)
        {
            var accepted = false;
            for (var i = 0; i < 12; i++)
            {
                var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                if (frame.Opcode == Ed2kOpcode.WireAcceptUpload)
                {
                    accepted = true;
                    break;
                }

                if (frame.Opcode == Ed2kOpcode.WireNoSuchFile)
                {
                    throw new InvalidOperationException("eD2K 节点报告无此文件");
                }
            }

            if (!accepted)
            {
                throw new InvalidOperationException("eD2K 节点未允许上传（可能仍在队列中）");
            }
        }

        var received = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = Enumerable.Range(0, blockCount).Where(i => !map[i]).Take(3).ToArray();
            if (batch.Length == 0)
            {
                break;
            }

            foreach (var index in batch)
            {
                var start = (long)index * Ed2kProtocol.BlockSize;
                var end = Math.Min(start + Ed2kProtocol.BlockSize, total);
                await SendAsync(stream, BuildRequestParts(fileHash, start, end, use64), ct).ConfigureAwait(false);
            }

            var gotInBatch = 0;
            for (var i = 0; i < batch.Length; i++)
            {
                var frame = await Ed2kProtocol.ReadFrameAsync(stream, ct, _timeoutMs).ConfigureAwait(false);
                if (frame.Opcode == Ed2kOpcode.WireNoSuchFile ||
                    frame.Opcode == Ed2kOpcode.WireOutOfParts ||
                    frame.Opcode == Ed2kOpcode.EndOfDownload ||
                    frame.Opcode == Ed2kOpcode.WireEndOfDownload ||
                    frame.Opcode == Ed2kOpcode.FileStatus ||
                    frame.Opcode == Ed2kOpcode.ServerStatus)
                {
                    continue;
                }

                if (!TryParsePart(frame, fileHash, total, out var partStart, out var partData))
                {
                    continue;
                }

                var index = (int)(partStart / Ed2kProtocol.BlockSize);
                if (index < 0 || index >= blockCount || map[index])
                {
                    continue;
                }

                var expectedStart = (long)index * Ed2kProtocol.BlockSize;
                var expectedEnd = Math.Min(expectedStart + Ed2kProtocol.BlockSize, total);
                if (partStart != expectedStart || partStart + partData.Length != expectedEnd)
                {
                    throw new InvalidDataException("eD2K 分块偏移越界");
                }

                file.Position = partStart;
                await file.WriteAsync(partData, ct).ConfigureAwait(false);
                map[index] = true;
                received++;
                gotInBatch++;
            }

            if (gotInBatch == 0)
            {
                break;
            }
        }

        try
        {
            await SendAsync(stream, BuildEndOfDownload(fileHash), CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // END_OF_DOWNLOAD 是礼貌性通知，失败不影响已落盘的数据。
        }

        return received;
    }

    private static bool TryParsePart(Ed2kFrame frame, byte[] fileHash, long total, out long start, out byte[] data)
    {
        start = 0;
        data = Array.Empty<byte>();
        var payload = frame.Payload;
        if (payload.Length < 24 ||
            (frame.Opcode == Ed2kOpcode.FileData && payload.Length < 28))
        {
            return false;
        }

        for (var i = 0; i < fileHash.Length; i++)
        {
            if (payload[i] != fileHash[i])
            {
                return false;
            }
        }

        long end;
        int offset;
        if (frame.Marker == Ed2kProtocol.MarkerEmule && frame.Opcode == Ed2kOpcode.WireSendingPart64)
        {
            if (payload.Length < 32)
            {
                return false;
            }

            start = (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(16, 8));
            end = (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(24, 8));
            offset = 32;
        }
        else if (frame.Opcode == Ed2kOpcode.FileData)
        {
            start = (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(16, 8));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(24, 4));
            end = start + length;
            offset = 28;
        }
        else
        {
            start = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(16, 4));
            end = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(20, 4));
            offset = 24;
        }

        if (start < 0 || end < start || end > total || payload.Length - offset != end - start)
        {
            return false;
        }

        data = payload.AsSpan(offset).ToArray();
        return true;
    }

    private static async Task SendAsync(NetworkStream stream, byte[] frame, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(8000);
        try
        {
            await stream.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("eD2K 写入超时");
        }
    }

    // MARK: - 断点续传位图

    private sealed class BlockMap
    {
        private const string Magic = "SIPHON-ED2K-PART1";
        private readonly byte[] _bits;

        private BlockMap(int count) => _bits = new byte[(count + 7) / 8];

        public int ReceivedCount
        {
            get
            {
                var count = 0;
                foreach (var value in _bits)
                {
                    count += BitOperations.PopCount((uint)value);
                }

                return count;
            }
        }

        public bool this[int index]
        {
            get => (_bits[index / 8] & (1 << (index % 8))) != 0;
            set
            {
                var mask = 1 << (index % 8);
                if (value)
                {
                    _bits[index / 8] |= (byte)mask;
                }
                else
                {
                    _bits[index / 8] &= (byte)~mask;
                }
            }
        }

        public static BlockMap Load(string path, string hashHex, long size, int blockSize, int blockCount)
        {
            var map = new BlockMap(blockCount);
            if (!File.Exists(path))
            {
                return map;
            }

            try
            {
                var bytes = File.ReadAllBytes(path);
                var text = Encoding.ASCII.GetString(bytes);
                var lines = text.Split('\n', 5);
                if (lines.Length < 5 || lines[0] != Magic ||
                    !string.Equals(lines[1], hashHex, StringComparison.OrdinalIgnoreCase) ||
                    !long.TryParse(lines[2], out var storedSize) || storedSize != size ||
                    !int.TryParse(lines[3], out var storedBlockSize) || storedBlockSize != blockSize)
                {
                    return map;
                }

                var headerLength = lines.Take(4).Sum(line => line.Length + 1);
                var available = Math.Min(map._bits.Length, bytes.Length - headerLength);
                if (available > 0)
                {
                    bytes.AsSpan(headerLength, available).CopyTo(map._bits);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                // 损坏的续传文件直接丢弃，不伪造进度。
            }

            return map;
        }

        public void Save(string path, string hashHex, long size, int blockSize)
        {
            try
            {
                var header = Encoding.ASCII.GetBytes(
                    $"{Magic}\n{hashHex}\n{size.ToString(CultureInfo.InvariantCulture)}\n{blockSize.ToString(CultureInfo.InvariantCulture)}\n");
                var bytes = new byte[header.Length + _bits.Length];
                header.CopyTo(bytes, 0);
                _bits.CopyTo(bytes, header.Length);
                File.WriteAllBytes(path, bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 位图保存失败不应改变已下载的数据；下次会重新下载全部分块。
            }
        }
    }

    /// <summary>eD2K 小端写入器。</summary>
    private sealed class Ed2kWriter
    {
        private readonly List<byte> _data = new();

        public byte[] Data => _data.ToArray();

        public void U8(byte value) => _data.Add(value);

        public void U16(ushort value)
        {
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
            _data.AddRange(buffer.ToArray());
        }

        public void U32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            _data.AddRange(buffer.ToArray());
        }

        public void U64(ulong value)
        {
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
            _data.AddRange(buffer.ToArray());
        }

        public void Bytes(ReadOnlySpan<byte> value) => _data.AddRange(value.ToArray());

        public void StringTag(string name, string value)
        {
            U8(0x02);
            var nameBytes = Encoding.UTF8.GetBytes(name);
            U16((ushort)nameBytes.Length);
            Bytes(nameBytes);
            var valueBytes = Encoding.UTF8.GetBytes(value);
            U16((ushort)valueBytes.Length);
            Bytes(valueBytes);
        }
    }
}

// MARK: - IFeatureService 服务

public sealed class Ed2kParseService : IFeatureService
{
    public string Name => "ed2k-parse";
    public string Description => "解析 ed2k:// 文件链接为名称、大小与哈希";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var uri = FeatureResult.String(args, "uri");
        if (!Ed2kUri.TryParse(uri, out var link))
        {
            return Task.FromResult(FeatureResult.Fail("无效的 ed2k:// 链接"));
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
    public string Description => "按 9500 KiB 分块计算本地文件的 eD2K MD4 哈希列表";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return FeatureResult.Fail("文件不存在", "fileNotFound");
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

public sealed class Ed2kMd4SelfTestService : IFeatureService
{
    public string Name => "ed2k-md4-selftest";
    public string Description => "运行 RFC 1320 MD4 标准向量自校验";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken) =>
        Task.FromResult(FeatureResult.Ok(result => result["pass"] = Md4.SelfTest()));
}

public sealed class Ed2kServersService : IFeatureService
{
    public string Name => "ed2k-servers";
    public string Description => "列出、添加或移除 eD2K 服务器（host:port 或列表 URL）";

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
                        return Task.FromResult(FeatureResult.Fail("add 需要提供 url"));
                    }

                    Ed2kServerList.Add(url);
                    break;
                case "remove":
                    if (url.Length == 0)
                    {
                        return Task.FromResult(FeatureResult.Fail("remove 需要提供 url"));
                    }

                    Ed2kServerList.Remove(url);
                    break;
                case "list":
                    break;
                default:
                    return Task.FromResult(FeatureResult.Fail($"未知 action：{action}"));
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
public sealed class Ed2kProbeService : IFeatureService
{
    public string Name => "ed2k-probe";

    public string Description => "连接 eD2K 服务器并完成登录握手（不下载文件），用于验证服务器协议路径";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var host = FeatureResult.String(args, "host");
        var port = FeatureResult.Int(args, "port", 4661);
        if (string.IsNullOrWhiteSpace(host))
        {
            return FeatureResult.Fail("host 不能为空");
        }

        if (port is <= 0 or > 65535)
        {
            return FeatureResult.Fail("port 必须在 1-65535 之间");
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
