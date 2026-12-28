using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

public sealed class RemoteZipEntry
{
    public string Path { get; init; } = "";
    public long CompressedSize { get; init; }
    public long UncompressedSize { get; init; }
    public uint Crc32 { get; init; }
    public ushort Method { get; init; }
    public ushort Flags { get; init; }
    public long LocalHeaderOffset { get; init; }

    public bool IsDirectory => Path.EndsWith('/');
    public bool IsSupported => Method is 0 or 8;
}

public sealed class RemoteZipArchive
{
    public string Url { get; init; } = "";
    public long Size { get; init; }
    public string? Etag { get; init; }
    public string? LastModified { get; init; }
    public IReadOnlyList<RemoteZipEntry> Entries { get; init; } = Array.Empty<RemoteZipEntry>();
}

/// <summary>
/// 远端 ZIP 读取器：只用 HTTP Range 读取 EOCD（含 ZIP64 定位）与中央目录，
/// 然后按条目范围读取并解压（store / deflate），逐项校验 CRC32 并防御 zip slip。
/// </summary>
public sealed class RemoteZipReader
{
    private const uint EocdSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EocdSignature = 0x06064b50;
    private const uint CentralSignature = 0x02014b50;
    private const uint LocalSignature = 0x04034b50;
    private const int TailProbe = 65_557; // 22 字节 EOCD + 65,535 字节注释
    private const int DirectoryChunk = 256 * 1024;

    private readonly string _url;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public RemoteZipReader(string url, IReadOnlyDictionary<string, string>? headers = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            throw new ArgumentException(L10n.T("url 必须是绝对地址"), nameof(url));
        }

        _url = url;
        _headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsClient = httpClient is null;
    }

    public static async Task<RemoteZipArchive> OpenAsync(
        string url, IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
    {
        var reader = new RemoteZipReader(url, headers);
        return await reader.ReadArchiveAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>探测总长度，读取尾部 EOCD，再线性读取中央目录（分块 Range）。</summary>
    public async Task<RemoteZipArchive> ReadArchiveAsync(CancellationToken cancellationToken)
    {
        var probe = await FetchRangeAsync(0, 0, cancellationToken).ConfigureAwait(false);
        if (probe.Status != (int)HttpStatusCode.PartialContent)
        {
            throw new InvalidOperationException(L10n.T("服务器不支持 HTTP Range（探测状态 {0}），无法远端读取 ZIP", probe.Status));
        }

        var total = probe.Total ?? probe.ContentLength;
        if (total <= 0)
        {
            throw new InvalidDataException(L10n.T("服务器没有返回 ZIP 文件总长度"));
        }

        var tailLength = (int)Math.Min(total, TailProbe);
        var tailStart = total - tailLength;
        var tail = await FetchRangeAsync(tailStart, total - 1, cancellationToken).ConfigureAwait(false);
        var eocd = FindEocd(tail.Data);
        if (eocd is null)
        {
            throw new InvalidDataException(L10n.T("在文件尾部找不到 ZIP EOCD，可能不是有效的 ZIP 文件"));
        }

        var (entryCount, cdSize, cdOffset, _) = eocd.Value;
        var needsZip64 = entryCount == 0xFFFF || cdSize == 0xFFFF_FFFFL || cdOffset == 0xFFFF_FFFFL;
        if (!needsZip64)
        {
            cdOffset += tailStart;
        }
        else
        {
            var zip64 = await ResolveZip64Async(tail.Data, tailStart, eocd.Value.Offset, total, cancellationToken)
                .ConfigureAwait(false);
            if (zip64 is null)
            {
                throw new InvalidDataException(L10n.T("ZIP64 EOCD 定位失败，无法读取该归档"));
            }

            entryCount = zip64.Value.Count;
            cdSize = zip64.Value.CdSize;
            cdOffset = zip64.Value.CdOffset;
        }

        if (cdSize <= 0 || cdOffset < 0 || cdOffset + cdSize > total)
        {
            throw new InvalidDataException(L10n.T("中央目录范围无效（offset={0}, size={1}, total={2}）", cdOffset, cdSize, total));
        }

        var directory = await ReadDirectoryAsync(cdOffset, cdSize, entryCount, cancellationToken).ConfigureAwait(false);
        var entries = ParseCentralDirectory(directory, entryCount);
        if (entries.Count == 0)
        {
            throw new InvalidDataException(L10n.T("中央目录没有可识别的条目"));
        }

        return new RemoteZipArchive
        {
            Url = _url,
            Size = total,
            Etag = probe.Etag,
            LastModified = probe.LastModified,
            Entries = entries
        };
    }

    private async Task<(long Count, long CdSize, long CdOffset, int Offset)?> ResolveZip64Async(
        byte[] tail, long tailStart, int eocdOffset, long total, CancellationToken cancellationToken)
    {
        // ZIP64 locator 紧邻经典 EOCD 之前。
        var locator = -1;
        var lower = Math.Max(0, eocdOffset - 40);
        for (var i = eocdOffset - 20; i >= lower; i--)
        {
            if (i + 4 <= tail.Length && U32(tail, i) == Zip64LocatorSignature)
            {
                locator = i;
                break;
            }
        }

        if (locator < 0 || locator + 20 > tail.Length)
        {
            return null;
        }

        var absolute = (long)U64(tail, locator + 8);
        if (absolute < 0 || absolute + 56 > total)
        {
            return null;
        }

        byte[] record;
        var inTail = absolute - tailStart;
        if (inTail >= 0 && inTail + 56 <= tail.Length)
        {
            record = tail.AsSpan((int)inTail, 56).ToArray();
        }
        else
        {
            var fetched = await FetchRangeAsync(absolute, absolute + 55, cancellationToken).ConfigureAwait(false);
            record = fetched.Data;
        }

        if (record.Length < 56 || U32(record, 0) != Zip64EocdSignature)
        {
            return null;
        }

        var count = (long)U64(record, 32);
        var cdSize = unchecked((long)U64(record, 40));
        var cdOffset = unchecked((long)U64(record, 48));
        return (count, cdSize, cdOffset, locator);
    }

    private async Task<byte[]> ReadDirectoryAsync(long cdOffset, long cdSize, long entryCount, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        for (var position = 0L; position < cdSize; position += DirectoryChunk)
        {
            var length = (int)Math.Min(DirectoryChunk, cdSize - position);
            var part = await FetchRangeAsync(cdOffset + position, cdOffset + position + length - 1, cancellationToken)
                .ConfigureAwait(false);
            if (part.Data.Length != length)
            {
                throw new InvalidDataException(L10n.T("中央目录分块读取不完整"));
            }

            stream.Write(part.Data, 0, part.Data.Length);
        }

        return stream.ToArray();
    }

    private static (long Count, long CdSize, long CdOffset, int Offset)? FindEocd(byte[] data)
    {
        if (data.Length < 22)
        {
            return null;
        }

        for (var i = data.Length - 22; i >= 0; i--)
        {
            if (U32(data, i) != EocdSignature)
            {
                continue;
            }

            // EOCD 末尾 2 字节是注释长度；注释必须恰好延伸到缓冲区末尾。
            var commentLength = U16(data, i + 20);
            if (i + 22 + commentLength != data.Length)
            {
                continue;
            }

            return (U16(data, i + 10), U32(data, i + 12), U32(data, i + 16), i);
        }

        return null;
    }

    private static List<RemoteZipEntry> ParseCentralDirectory(byte[] data, long limit)
    {
        var entries = new List<RemoteZipEntry>();
        var offset = 0;
        while (offset + 46 <= data.Length && entries.Count < limit)
        {
            if (U32(data, offset) != CentralSignature)
            {
                break;
            }

            var flags = U16(data, offset + 8);
            var method = U16(data, offset + 10);
            var crc = U32(data, offset + 16);
            long compressed = U32(data, offset + 20);
            long uncompressed = U32(data, offset + 24);
            var nameLength = U16(data, offset + 28);
            var extraLength = U16(data, offset + 30);
            var commentLength = U16(data, offset + 32);
            long localOffset = U32(data, offset + 42);
            var nameStart = offset + 46;
            if (nameStart + nameLength + extraLength + commentLength > data.Length)
            {
                break;
            }

            var nameBytes = data.AsSpan(nameStart, nameLength).ToArray();
            var name = (flags & 0x0800) != 0
                ? Encoding.UTF8.GetString(nameBytes)
                : Encoding.UTF8.GetString(nameBytes);
            var extra = data.AsSpan(nameStart + nameLength, extraLength);
            var pos = 0;
            while (pos + 4 <= extra.Length)
            {
                var id = U16(extra, pos);
                var size = U16(extra, pos + 2);
                var body = pos + 4;
                if (id == 0x0001 && body + size <= extra.Length)
                {
                    var cursor = body;
                    if (uncompressed == 0xFFFF_FFFFL && cursor + 8 <= body + size)
                    {
                        uncompressed = unchecked((long)U64(extra, cursor));
                        cursor += 8;
                    }

                    if (compressed == 0xFFFF_FFFFL && cursor + 8 <= body + size)
                    {
                        compressed = unchecked((long)U64(extra, cursor));
                        cursor += 8;
                    }

                    if (localOffset == 0xFFFF_FFFFL && cursor + 8 <= body + size)
                    {
                        localOffset = unchecked((long)U64(extra, cursor));
                    }
                }

                pos = body + size;
            }

            entries.Add(new RemoteZipEntry
            {
                Path = name,
                CompressedSize = compressed,
                UncompressedSize = uncompressed,
                Crc32 = crc,
                Method = method,
                Flags = flags,
                LocalHeaderOffset = localOffset
            });
            offset = nameStart + nameLength + extraLength + commentLength;
        }

        return entries;
    }

    /// <summary>按条目 Range 读取、解压与 CRC 校验后落盘；返回实际写入字节数与路径。</summary>
    public async Task<(long Bytes, string Path)> ExtractAsync(
        RemoteZipEntry entry, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        if (!entry.IsSupported)
        {
            throw new NotSupportedException(L10n.T("不支持的 ZIP 压缩方式：{0}", entry.Method));
        }

        var relative = SafeRelativePath(entry.Path);
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(destinationDirectory) ? "." : destinationDirectory);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(L10n.T("ZIP Slip 防护：条目路径越界（{0}）", entry.Path));
        }

        if (entry.IsDirectory)
        {
            Directory.CreateDirectory(full);
            return (0L, full);
        }

        var payload = await ReadEntryAsync(entry, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(full) ?? root);
        await File.WriteAllBytesAsync(full, payload, cancellationToken).ConfigureAwait(false);
        return (payload.LongLength, full);
    }

    public async Task<byte[]> ReadEntryAsync(RemoteZipEntry entry, CancellationToken cancellationToken)
    {
        if (!entry.IsSupported)
        {
            throw new NotSupportedException(L10n.T("不支持的 ZIP 压缩方式：{0}", entry.Method));
        }

        var header = await FetchRangeAsync(
            entry.LocalHeaderOffset, entry.LocalHeaderOffset + 29, cancellationToken).ConfigureAwait(false);
        if (header.Data.Length < 30 || U32(header.Data, 0) != LocalSignature)
        {
            throw new InvalidDataException(L10n.T("条目 {0} 的本地文件头无效", entry.Path));
        }

        var nameLength = U16(header.Data, 26);
        var extraLength = U16(header.Data, 28);
        var dataOffset = entry.LocalHeaderOffset + 30 + nameLength + extraLength;
        if (entry.UncompressedSize == 0 && entry.CompressedSize == 0)
        {
            VerifyCrc(entry, Array.Empty<byte>());
            return Array.Empty<byte>();
        }

        var compressed = await FetchRangeAsync(
            dataOffset, dataOffset + entry.CompressedSize - 1, cancellationToken).ConfigureAwait(false);
        if (compressed.Data.LongLength != entry.CompressedSize)
        {
            throw new InvalidDataException(L10n.T("条目 {0} 的压缩数据不完整", entry.Path));
        }

        var payload = entry.Method switch
        {
            0 => compressed.Data,
            8 => Inflate(compressed.Data, entry.UncompressedSize),
            _ => throw new NotSupportedException(L10n.T("不支持的 ZIP 压缩方式：{0}", entry.Method))
        };
        VerifyCrc(entry, payload);
        return payload;
    }

    private static byte[] Inflate(byte[] data, long expectedSize)
    {
        if (expectedSize is < 0 or > int.MaxValue)
        {
            throw new InvalidDataException(L10n.T("条目解压后大小超出支持范围"));
        }

        var attempts = data.Length > 2 && data[0] == 0x78
            ? new[] { data, data.AsSpan(2).ToArray() }
            : new[] { data };
        foreach (var attempt in attempts)
        {
            try
            {
                using var input = new MemoryStream(attempt, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream((int)Math.Min(expectedSize, 16 * 1024 * 1024));
                deflate.CopyTo(output);
                var result = output.ToArray();
                if (result.LongLength != expectedSize)
                {
                    continue;
                }

                return result;
            }
            catch (InvalidDataException)
            {
                // 尝试去掉可能的 zlib 头后再解一次。
            }
        }

        throw new InvalidDataException(L10n.T("DEFLATE 数据无法解压到预期大小"));
    }

    private static void VerifyCrc(RemoteZipEntry entry, byte[] payload)
    {
        var actual = Crc32(payload);
        if (actual != entry.Crc32)
        {
            throw new InvalidDataException(
                L10n.T("条目 {0} CRC 校验失败（期望 {1:X8}，实际 {2:X8}）", entry.Path, entry.Crc32, actual));
        }
    }

    private static string SafeRelativePath(string entryName)
    {
        var normalized = (entryName ?? "").Replace('\\', '/');
        if (normalized.Length == 0 || Path.IsPathRooted(normalized) || normalized.Contains(':'))
        {
            throw new InvalidDataException(L10n.T("ZIP Slip 防护：非法的条目路径（{0}）", entryName));
        }

        var parts = new List<string>();
        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                throw new InvalidDataException(L10n.T("ZIP Slip 防护：条目包含上级目录跳转（{0}）", entryName));
            }

            if (segment != ".")
            {
                parts.Add(segment);
            }
        }

        if (parts.Count == 0)
        {
            throw new InvalidDataException(L10n.T("ZIP Slip 防护：条目没有有效文件名（{0}）", entryName));
        }

        return Path.Combine(parts.ToArray());
    }

    private sealed record RangeReply(
        byte[] Data, int Status, long? Total, long ContentLength, string? Etag, string? LastModified);

    private async Task<RangeReply> FetchRangeAsync(long start, long end, CancellationToken cancellationToken)
    {
        if (end < start)
        {
            throw new ArgumentException(L10n.T("Range 区间无效：{0}-{1}", start, end));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        request.Headers.Range = new RangeHeaderValue(start, end);
        foreach (var pair in _headers)
        {
            if (!string.Equals(pair.Key, "Range", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var contentRange = response.Content.Headers.ContentRange;
        long? total = contentRange?.Length;
        if (total is null)
        {
            var raw = response.Content.Headers.TryGetValues("Content-Range", out var values)
                ? values.FirstOrDefault()
                : null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var slash = raw.LastIndexOf('/');
                if (slash >= 0 && long.TryParse(raw[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    total = parsed;
                }
            }
        }

        return new RangeReply(
            data,
            (int)response.StatusCode,
            total,
            response.Content.Headers.ContentLength ?? -1,
            response.Headers.ETag?.Tag,
            response.Content.Headers.LastModified?.ToString("r", CultureInfo.InvariantCulture));
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset)
        => (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint U32(ReadOnlySpan<byte> data, int offset)
        => (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    private static ulong U64(ReadOnlySpan<byte> data, int offset)
        => U32(data, offset) | ((ulong)U32(data, offset + 4) << 32);

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var i = 0; i < table.Length; i++)
        {
            var value = (uint)i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }

    public static uint Crc32(byte[] data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var value in data)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFF_FFFFu;
    }
}

// MARK: - IFeatureService 服务

public sealed class RemoteZipListService : IFeatureService
{
    public string Name => "remote-zip-list";
    public string Description => L10n.T("用 HTTP Range 读取远端 ZIP 的中央目录并列出条目");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            return FeatureResult.Fail(L10n.T("url 不能为空"));
        }

        try
        {
            var archive = await RemoteZipReader.OpenAsync(url, ReadHeaders(args), cancellationToken).ConfigureAwait(false);
            var entries = new JsonArray();
            foreach (var entry in archive.Entries)
            {
                entries.Add(new JsonObject
                {
                    ["path"] = entry.Path,
                    ["size"] = entry.UncompressedSize,
                    ["compressedSize"] = entry.CompressedSize,
                    ["crc32"] = entry.Crc32.ToString("X8", CultureInfo.InvariantCulture),
                    ["method"] = entry.Method,
                    ["isDirectory"] = entry.IsDirectory,
                    ["offset"] = entry.LocalHeaderOffset
                });
            }

            return FeatureResult.Ok(node =>
            {
                node["entries"] = entries;
                node["size"] = archive.Size;
                node["count"] = entries.Count;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    internal static Dictionary<string, string> ReadHeaders(JsonObject args)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args.TryGetPropertyValue("headers", out var node) && node is JsonObject obj)
        {
            foreach (var pair in obj)
            {
                if (pair.Value is not null)
                {
                    headers[pair.Key] = pair.Value.GetValue<string>();
                }
            }
        }

        return headers;
    }
}

public sealed class RemoteZipExtractService : IFeatureService
{
    public string Name => "remote-zip-extract";
    public string Description => L10n.T("按条目读取远端 ZIP 的压缩数据，解压校验后写入目标目录（防 zip slip）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var wanted = FeatureResult.String(args, "entry");
        var dest = FeatureResult.String(args, "dest");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("url、entry 与 dest 不能为空"));
        }

        try
        {
            var archive = await RemoteZipReader.OpenAsync(url, RemoteZipListService.ReadHeaders(args), cancellationToken)
                .ConfigureAwait(false);
            var entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.Path, wanted, StringComparison.Ordinal)) ??
                archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.Path, wanted.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return FeatureResult.Fail(L10n.T("归档中不存在条目：{0}", wanted), "EntryNotFound");
            }

            var reader = new RemoteZipReader(url, RemoteZipListService.ReadHeaders(args));
            var extracted = await reader.ExtractAsync(entry, dest, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["bytes"] = extracted.Bytes;
                node["path"] = extracted.Path;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
