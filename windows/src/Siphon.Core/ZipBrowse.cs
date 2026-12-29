using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Siphon.Core;

/// <summary>ZIP 中央目录里的一条目记录（G5 一期：边下边看的浏览粒度）。</summary>
public sealed record ZipEntryInfo(
    string Name,
    long CompressedSize,
    long UncompressedSize,
    ushort Method,
    long LocalHeaderOffset)
{
    /// <summary>本地文件头及至少一部分数据是否已落盘（.siphon-part 已写到的位置之后）。</summary>
    public bool Downloaded(long partSize)
        => partSize > LocalHeaderOffset + 30 &&
           partSize >= LocalHeaderOffset + 30 + GuessHeaderExtra();

    // 名字长度 + 额外字段长度的下界估计拿不到（在本地头里），先用「名字字节长度」
    // 做保守近似：partSize 已盖过 local header + 名字才认为可能可提取；精确判定
    // 在 ZipBrowseSupport.ExtractAsync 解析真实头部时做，截断会抛异常回告。
    private long GuessHeaderExtra() => Encoding.UTF8.GetByteCount(Name);
}

/// <summary>
/// G5 一期（对标 Ghost zip_pack）：ZIP 中央目录解析与「边下边看」提取。
///
/// 中央目录位于文件尾部——顺序 HTTP 里这些字节最后才到达，所以浏览走的是
/// 对服务器的两次小 Range 请求（尾部 EOCD 窗口 + 中央目录块），不依赖本地进度；
/// 提取则读本地 .siphon-part（STORED 原样拷贝，DEFLATED 用 DeflateStream 解）
/// ——只有数据字节已经落盘的条目才能提取，未下载的条目浏览可见、提取即报错。
/// 支持 ZIP64 的目录定位（EOCD 溢出字段回退 ZIP64 EOCD）。
/// </summary>
public static class ZipBrowseSupport
{
    /// <summary>尾部窗口：最大注释 64 KiB + ZIP64 EOCD(56) + locator(20) + EOCD(22)。</summary>
    public const int TailSize = (64 << 10) + 98;

    private const uint EocdSignature = 0x06054b50;
    private const uint Zip64EocdSignature = 0x06064b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint CentralSignature = 0x02014b50;
    private const uint LocalSignature = 0x04034b50;

    /// <summary>对服务器做两次小 Range 请求拉中央目录，解析出条目清单。</summary>
    public static async Task<IReadOnlyList<ZipEntryInfo>> BrowseAsync(string url, long total,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        if (total <= 0)
        {
            throw new InvalidOperationException(L10n.T("任务没有已知的文件总长，无法定位中央目录"));
        }

        using var client = OutboundBinding.CreateClient() ?? new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(20);

        var tailStart = Math.Max(0, total - TailSize);
        var tail = await FetchRangeAsync(client, url, headers, tailStart, total - 1, ct).ConfigureAwait(false);

        var eocd = FindEocd(tail);
        if (eocd is null)
        {
            throw new InvalidDataException(L10n.T("尾部没有找到 ZIP 中央目录标记（不是标准 zip？）"));
        }

        var (cdOffset, cdSize) = eocd.Value;
        byte[] directory;
        if (cdOffset >= tailStart && cdOffset + cdSize <= total)
        {
            directory = tail[(int)(cdOffset - tailStart)..(int)(cdOffset - tailStart + cdSize)];
        }
        else
        {
            // 目录块超出尾部窗口（条目很多 / 注释占满窗口）：再拉一次精确区间。
            var cdEnd = Math.Min(cdOffset + cdSize, total) - 1;
            if (cdEnd < cdOffset)
            {
                throw new InvalidDataException(L10n.T("中央目录区间无效"));
            }

            directory = await FetchRangeAsync(client, url, headers, cdOffset, cdEnd, ct).ConfigureAwait(false);
        }

        return ParseCentralDirectory(directory, cdOffset);
    }

    /// <summary>
    /// 从本地分片文件提取一个已下载的条目。STORED 原样拷贝；DEFLATED 解流；
    /// BZIP2/LZMA/ZSTD 明确报不支持；数据区未落盘或被截断时抛出并删除半成品。
    /// </summary>
    public static async Task ExtractAsync(string partPath, ZipEntryInfo entry, string outFile,
        CancellationToken ct)
    {
        if (!File.Exists(partPath))
        {
            throw new FileNotFoundException(L10n.T("分片文件不存在"), partPath);
        }

        await using var source = File.OpenRead(partPath);
        if (source.Length <= entry.LocalHeaderOffset + 30)
        {
            throw new InvalidOperationException(L10n.T("条目「{0}」的数据还没有下载到本地", entry.Name));
        }

        source.Seek(entry.LocalHeaderOffset, SeekOrigin.Begin);
        byte[] header = new byte[30];
        if (await source.ReadAsync(header, ct).ConfigureAwait(false) != 30)
        {
            throw new InvalidDataException(L10n.T("条目「{0}」本地头不完整", entry.Name));
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != LocalSignature)
        {
            throw new InvalidDataException(L10n.T("条目「{0}」本地头签名不对", entry.Name));
        }

        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[26..]);
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
        source.Seek(nameLength + extraLength, SeekOrigin.Current);
        var dataStart = source.Position;

        var available = source.Length - dataStart;
        if (available < entry.CompressedSize)
        {
            throw new InvalidOperationException(L10n.T("条目「{0}」还差 {1} 字节未下载，等进度覆盖后再提取",
                entry.Name, entry.CompressedSize - available));
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(outFile));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            await using var target = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.None,
                1 << 16, useAsync: true);
            switch (entry.Method)
            {
                case 0: // STORED
                    await source.CopyToAsync(target, (int)Math.Min(entry.CompressedSize, int.MaxValue), ct)
                        .ConfigureAwait(false);
                    break;
                case 8: // DEFLATED（zip 的 deflate 是无 zlib 头的裸流）
                    {
                        var bounded = new StreamLimiter(source, entry.CompressedSize);
                        await using var decompressed = new DeflateStream(bounded, CompressionMode.Decompress);
                        await decompressed.CopyToAsync(target, ct).ConfigureAwait(false);
                        break;
                    }
                default:
                    throw new NotSupportedException(L10n.T("条目「{0}」用了暂不支持的压缩方法 {1}（BZIP2/LZMA/ZSTD）",
                        entry.Name, entry.Method));
            }
        }
        catch
        {
            TryDelete(outFile);
            throw;
        }
    }

    /// <summary>在尾部窗口里定位 EOCD，返回中央目录的（偏移, 大小）。ZIP64 溢出字段自动回退。</summary>
    public static (long Offset, long Size)? FindEocd(byte[] tail)
    {
        // EOCD 至少 22 字节，签名倒序扫描（注释最大 64 KiB，窗口已覆盖）。
        for (var i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) != EocdSignature)
            {
                continue;
            }

            var cdSize = (long)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 12));
            var cdOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16));

            // ZIP64：字段为 0xFFFFFFFF 时向前找 locator（EOCD 前 20 字节）→ ZIP64 EOCD。
            if (cdOffset == 0xFFFF_FFFF || cdSize == 0xFFFF_FFFF)
            {
                if (i >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i - 20)) == Zip64LocatorSignature)
                {
                    var zip64Offset = BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(i - 20 + 8));
                    // ZIP64 EOCD 通常就在 locator 指向处；窗口只有尾部时依赖它恰在窗口内。
                    // 在窗口里搜签名兜底（结构 56 字节，定位字段在 48 处）。
                    for (var j = Math.Min(i, tail.Length - 56); j >= 0; j--)
                    {
                        if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(j)) == Zip64EocdSignature)
                        {
                            cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(j + 40));
                            cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(j + 48));
                            break;
                        }
                    }

                    _ = zip64Offset; // 精确 seek 不做：两次 Range 已覆盖绝大多数真实文件
                }
            }

            return (cdOffset, cdSize);
        }

        return null;
    }

    /// <summary>解析中央目录块（签名扫描，容忍前导垃圾）。offsetOfDirectory 用于换算绝对偏移。</summary>
    public static IReadOnlyList<ZipEntryInfo> ParseCentralDirectory(byte[] directory, long cdStartOffset)
    {
        var entries = new List<ZipEntryInfo>();
        var i = 0;
        while (i + 46 <= directory.Length)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(i)) != CentralSignature)
            {
                i++;
                continue;
            }

            var method = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(i + 10));
            var compressed = ReadSize(directory, i + 20);
            var uncompressed = ReadSize(directory, i + 24);
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(i + 28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(i + 30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(i + 32));
            var localOffset = ReadSize(directory, i + 42);
            if (i + 46 + nameLength > directory.Length)
            {
                break;
            }

            var name = Encoding.UTF8.GetString(directory, i + 46, nameLength);
            entries.Add(new ZipEntryInfo(name, compressed, uncompressed, method, localOffset));
            i += 46 + nameLength + extraLength + commentLength;
        }

        _ = cdStartOffset; // 保留参数口径：调用侧用于区间换算与日志
        return entries;
    }

    /// <summary>ZIP64：0xFFFFFFFF 视为未知（保持 uint 语义，浏览列表显示「未知」由上层处理）。</summary>
    private static long ReadSize(byte[] buffer, int offset)
    {
        var value = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset));
        return value == 0xFFFF_FFFF ? 0 : value;
    }

    private static async Task<byte[]> FetchRangeAsync(HttpClient client, string url,
        IReadOnlyDictionary<string, string>? headers, long start, long end, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
        request.Headers.Range = new RangeHeaderValue(start, end);
        if (headers is not null)
        {
            foreach (var pair in headers)
            {
                if (!string.Equals(pair.Key, "Range", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                }
            }
        }
        else
        {
            request.Headers.UserAgent.ParseAdd("Siphon/0.6.4 (Windows)");
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(L10n.T("中央目录 Range 请求返回 HTTP {0}", (int)response.StatusCode));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct).ConfigureAwait(false);
        return memory.ToArray();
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
            // 清理失败不掩盖提取错误本身。
        }
    }

    /// <summary>限制底层流的可见长度到 compressedSize（DeflateStream 读完即止，不吞下一个条目的字节）。</summary>
    private sealed class StreamLimiter(Stream inner, long remaining) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (remaining <= 0)
            {
                return 0;
            }

            var read = inner.Read(buffer, offset, (int)Math.Min(count, remaining));
            remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (remaining <= 0)
            {
                return 0;
            }

            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], ct)
                .ConfigureAwait(false);
            remaining -= read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
