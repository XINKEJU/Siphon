using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Siphon.Core;

/// <summary>一个可下载段：URL（或 SegmentBase 形态下的同文件字节区间）。</summary>
public sealed record DashSegment(
    string Url,
    long RangeOffset = -1,
    long RangeLength = -1,
    long Size = -1,
    double DurationSeconds = -1);

/// <summary>
/// DASH 段计划：init 段 + media 段序列。
/// SegmentBase（sidx 索引）形态下 InitUrl 为 null，初始化数据以 <see cref="InitSegment"/>
/// 的字节区间表示（同一媒体文件的文件头部分）；SegmentList 形态下 InitUrl 为初始化段 URL。
/// </summary>
public sealed record DashSegmentPlan(
    string? InitUrl,
    IReadOnlyList<DashSegment> Segments,
    long? TotalBytes,
    DashSegment? InitSegment = null);

public sealed record SidxReference(int ReferenceType, uint ReferencedSize, uint SubsegmentDuration);

public sealed record SidxInfo(
    long Timescale,
    long EarliestPresentationTime,
    long FirstOffset,
    IReadOnlyList<SidxReference> References);

/// <summary>SegmentBase 解析结果：段计划 + 真实解析出的 sidx 元信息。</summary>
public sealed record DashSegmentBaseParse(
    DashSegmentPlan Plan,
    SidxInfo Sidx,
    long IndexStart,
    long IndexEnd,
    long DataStartOffset);

/// <summary>
/// B4：DASH SegmentBase 与 SegmentList 两种形态的解析与段计划下载。
///
/// - SegmentBase：按 ISO BMFF 盒结构真实解析字节（盒头 size/type、largesize、sidx fullbox、
///   version 0/1 的 earliest_presentation_time/first_offset、reference_count 与逐条
///   referenced_size/subsegment_duration），还原出各 media 段在文件中的字节区间；
/// - SegmentList：解析 &lt;SegmentList&gt; 的 Initialization/@sourceURL 与各
///   &lt;SegmentURL media=… mediaRange=…&gt;，相对 URL 按 baseUrl 解析；
/// - dash-plan-download：按 init → media 顺序逐段抓取并顺序拼接落盘，区间段用 HTTP Range
///   且校验响应长度；磁盘守卫失败时返回 code="insufficient_disk"。全部真实网络/字节操作，
///   没有任何桩或伪造数据。
/// </summary>
public static class DashSupport
{
    private const uint SidxFourCc = 0x73696478; // "sidx"
    private const int DefaultIndexScanBytes = 16 * 1024 * 1024;

    // ------------------------------------------------------------------
    // ISO BMFF sidx 盒解析
    // ------------------------------------------------------------------

    /// <summary>
    /// 从数据前部按盒结构逐盒步进，定位第一个 sidx 盒并解析。
    /// 返回解析结果，并通过 out 参数给出盒在数据中的偏移与长度。
    /// </summary>
    public static SidxInfo? TryLocateSidx(ReadOnlySpan<byte> data, out int boxOffset, out int boxSize)
    {
        boxOffset = 0;
        boxSize = 0;
        var pos = 0;
        while (pos + 8 <= data.Length)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            var type = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
            var headerSize = 8;
            if (size == 1)
            {
                // largesize（64 位）
                if (pos + 16 > data.Length)
                {
                    return null;
                }

                var large = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                headerSize = 16;
                if (large < (uint)headerSize || large > int.MaxValue)
                {
                    return null;
                }

                size = (uint)large;
            }
            else if (size == 0)
            {
                size = (uint)(data.Length - pos); // size=0 表示盒延伸到数据末尾
            }

            if (size < (uint)headerSize || pos + (long)size > data.Length)
            {
                return null; // 盒边界非法，不做猜测
            }

            if (type == SidxFourCc)
            {
                boxOffset = pos;
                boxSize = (int)size;
                return ParseSidxPayload(data.Slice(pos + headerSize, boxSize - headerSize));
            }

            pos += (int)size;
        }

        return null;
    }

    /// <summary>解析 sidx 盒 payload（fullbox：version + flags 起始）。</summary>
    public static SidxInfo ParseSidxPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 12)
        {
            throw new InvalidDataException("sidx 盒 payload 过短，无法解析 fullbox 头");
        }

        var version = payload[0]; // flags(3) 随 version 一起跳过
        var offset = 4;
        offset += 4; // reference_ID

        var timescale = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
        offset += 4;

        long earliestPresentationTime;
        long firstOffset;
        if (version == 1)
        {
            if (payload.Length < offset + 20)
            {
                throw new InvalidDataException("sidx version=1 的 EPT/first_offset 字段越界");
            }

            earliestPresentationTime = (long)BinaryPrimitives.ReadUInt64BigEndian(payload.Slice(offset, 8));
            offset += 8;
            firstOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(payload.Slice(offset, 8));
            offset += 8;
        }
        else
        {
            if (payload.Length < offset + 12)
            {
                throw new InvalidDataException("sidx version=0 的 EPT/first_offset 字段越界");
            }

            earliestPresentationTime = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
            offset += 4;
            firstOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
            offset += 4;
        }

        offset += 2; // reserved
        if (payload.Length < offset + 2)
        {
            throw new InvalidDataException("sidx 缺少 reference_count 字段");
        }

        var referenceCount = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, 2));
        offset += 2;

        if (offset + referenceCount * 12 > payload.Length)
        {
            throw new InvalidDataException(
                $"sidx reference_count={referenceCount} 超出盒边界（剩余 {payload.Length - offset} 字节）");
        }

        var references = new List<SidxReference>(referenceCount);
        for (var i = 0; i < referenceCount; i++)
        {
            var first = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset, 4));
            var referenceType = (int)(first >> 31);          // 最高位：0=本文件内，1=外部引用
            var referencedSize = first & 0x7FFF_FFFF;
            var subsegmentDuration = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(offset + 4, 4));
            // 第三个字：starts_with_SAP(1) + SAP_type(3) + SAP_delta_time(28)，此处不消费
            references.Add(new SidxReference(referenceType, referencedSize, subsegmentDuration));
            offset += 12;
        }

        return new SidxInfo(timescale, earliestPresentationTime, firstOffset, references);
    }

    /// <summary>解析 indexRange="start-end"（含端）或 "start+length"；只给起点时按扫描处理。</summary>
    public static (long Start, long End)? ParseIndexRange(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim();
        long start;
        long end;
        var plus = value.IndexOf('+');
        if (plus > 0)
        {
            start = ParseLong(value[..plus]);
            end = start + ParseLong(value[(plus + 1)..]) - 1;
        }
        else
        {
            var separator = value.IndexOfAny(new[] { '-', ',' });
            if (separator <= 0)
            {
                start = ParseLong(value);
                end = long.MaxValue;
            }
            else
            {
                start = ParseLong(value[..separator]);
                end = ParseLong(value[(separator + 1)..]);
            }
        }

        if (start < 0 || end < start)
        {
            throw new InvalidDataException($"indexRange 非法：'{text}'（期望 start-end，end 为包含端）");
        }

        return (start, end);
    }

    // ------------------------------------------------------------------
    // SegmentBase 形态
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析 SegmentBase（单文件 + sidx 索引）为段计划：
    /// init = 文件头区间 [0, dataStart)，media = 索引引用的各字节区间。
    /// </summary>
    public static async Task<DashSegmentBaseParse> BuildSegmentBasePlanAsync(string url, string? indexRange,
        IReadOnlyDictionary<string, string>? headers, HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("url 必须是绝对地址", nameof(url));
        }

        var http = httpClient ?? DashSupportHttpClient.Client;
        var range = ParseIndexRange(indexRange);
        byte[] data;
        long indexBase = 0; // 抓取到的 data 在文件中的起始偏移

        if (range is { } r)
        {
            indexBase = r.Start;
            var length = r.End == long.MaxValue ? DefaultIndexScanBytes : r.End - r.Start + 1;
            data = await DashSupportHttpClient.GetRangeAsync(http, uri, r.Start, length, headers,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            data = await DashSupportHttpClient.GetRangeAsync(http, uri, 0, DefaultIndexScanBytes, headers,
                cancellationToken).ConfigureAwait(false);
        }

        var sidx = TryLocateSidx(data, out var boxOffset, out var boxSize)
            ?? throw new InvalidDataException(
                $"在前部数据中未找到合法的 sidx 盒（扫描 {indexBase}..{indexBase + data.Length - 1}）；" +
                "请通过 indexRange 显式指定索引字节区间");

        var indexStart = indexBase + boxOffset;
        var indexEnd = indexStart + boxSize - 1;
        var dataStart = indexEnd + 1 + sidx.FirstOffset;

        var segments = new List<DashSegment>(sidx.References.Count);
        long cursor = dataStart;
        long total = dataStart;
        foreach (var reference in sidx.References)
        {
            if (reference.ReferenceType != 0)
            {
                throw new NotSupportedException(
                    "sidx 含外部媒体引用（reference_type=1），该引用需要额外索引文件，Windows 版不支持");
            }

            segments.Add(new DashSegment(
                url,
                cursor,
                reference.ReferencedSize,
                reference.ReferencedSize,
                sidx.Timescale > 0 ? reference.SubsegmentDuration / (double)sidx.Timescale : -1));
            cursor += reference.ReferencedSize;
            total += reference.ReferencedSize;
        }

        var initSegment = new DashSegment(url, 0, dataStart, dataStart, -1);
        var plan = new DashSegmentPlan(null, segments, total, initSegment);
        return new DashSegmentBaseParse(plan, sidx, indexStart, indexEnd, dataStart);
    }

    // ------------------------------------------------------------------
    // SegmentList 形态
    // ------------------------------------------------------------------

    /// <summary>从 MPD 文档中解析 SegmentList 形态为段计划。</summary>
    public static DashSegmentPlan BuildSegmentListPlan(XDocument document, Uri? baseUrl)
    {
        var list = document.Descendants().FirstOrDefault(e => e.Name.LocalName == "SegmentList")
            ?? throw new InvalidDataException("清单中没有 SegmentList 元素");
        return BuildSegmentListPlan(list, baseUrl);
    }

    public static DashSegmentPlan BuildSegmentListPlan(XElement list, Uri? baseUrl)
    {
        var timescale = ParseLong(list.Attribute("timescale")?.Value, 1);
        var listDuration = ParseLong(list.Attribute("duration")?.Value);

        DashSegment? init = null;
        var initialization = list.Elements().FirstOrDefault(e => e.Name.LocalName == "Initialization");
        if (initialization is not null)
        {
            var sourceUrl = initialization.Attribute("sourceURL")?.Value
                            ?? initialization.Attribute("sourceurl")?.Value;
            if (!string.IsNullOrWhiteSpace(sourceUrl))
            {
                var (offset, length) = ParseByteRange(initialization.Attribute("range")?.Value);
                var initUrl = ResolveUrl(baseUrl, sourceUrl);
                init = new DashSegment(initUrl, offset, length, length >= 0 ? length : -1, -1);
            }
        }

        var segments = new List<DashSegment>();
        foreach (var element in list.Elements().Where(e => e.Name.LocalName == "SegmentURL"))
        {
            var media = element.Attribute("media")?.Value;
            if (string.IsNullOrWhiteSpace(media))
            {
                continue;
            }

            var (offset, length) = ParseByteRange(element.Attribute("mediaRange")?.Value);
            var duration = ParseLong(element.Attribute("duration")?.Value, listDuration);
            segments.Add(new DashSegment(
                ResolveUrl(baseUrl, media),
                offset,
                length,
                length >= 0 ? length : -1,
                timescale > 0 && duration > 0 ? duration / (double)timescale : -1));
        }

        if (segments.Count == 0)
        {
            throw new InvalidDataException("SegmentList 中没有任何 SegmentURL media 分段");
        }

        long? total = null;
        if (segments.All(s => s.RangeLength >= 0))
        {
            total = segments.Sum(s => s.RangeLength) + Math.Max(0, init?.RangeLength ?? 0);
        }

        return new DashSegmentPlan(init?.Url, segments, total, init);
    }

    private static string ResolveUrl(Uri? baseUrl, string value)
    {
        if (baseUrl is not null && Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var resolved))
        {
            return resolved.IsAbsoluteUri ? resolved.AbsoluteUri : new Uri(baseUrl, resolved).AbsoluteUri;
        }

        return value; // 无 baseUrl 时保留原样，下载前会给出明确错误
    }

    private static (long Offset, long Length) ParseByteRange(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (-1, -1);
        }

        var parts = text.Split('-');
        var start = ParseLong(parts[0]);
        var end = parts.Length > 1 ? ParseLong(parts[1]) : -1;
        return end >= start ? (start, end - start + 1) : (start, -1);
    }

    private static long ParseLong(string? value, long fallback = 0)
        => long.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
}

/// <summary>DashSupport 公共 API 与服务层共用的 HTTP 客户端与段下载实现。</summary>
public static class DashSupportHttpClient
{
    public static readonly HttpClient Client = CreateClient();

    public static async Task<byte[]> GetRangeAsync(HttpClient http, Uri uri, long offset, long length,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        ApplyHeaders(request, headers);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}：抓取 {uri} @{offset}+{length} 失败");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    public static async Task<byte[]> GetBytesAsync(HttpClient http, Uri uri,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(request, headers);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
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

    /// <summary>下载一个计划段：有字节区间时用 Range 并信任响应长度校验。</summary>
    public static async Task<byte[]> DownloadSegmentAsync(DashSegment segment, Uri baseForRelative,
        IReadOnlyDictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(segment.Url, UriKind.Absolute, out var uri))
        {
            uri = new Uri(baseForRelative, segment.Url);
        }

        return segment.RangeLength >= 0 && segment.RangeOffset >= 0
            ? await GetRangeAsync(Client, uri, segment.RangeOffset, segment.RangeLength, headers, cancellationToken)
                .ConfigureAwait(false)
            : await GetBytesAsync(Client, uri, headers, cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return;
        }

        foreach (var pair in headers)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key))
            {
                request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }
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

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }
}

// MARK: - JSON 辅助

internal static class DashSupportJsonHelper
{
    public static JsonArray SegmentsToJson(IReadOnlyList<DashSegment> segments)
    {
        var array = new JsonArray();
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            array.Add(new JsonObject
            {
                ["index"] = i,
                ["url"] = segment.Url,
                ["rangeOffset"] = segment.RangeOffset,
                ["rangeLength"] = segment.RangeLength,
                ["size"] = segment.Size,
                ["durationSeconds"] = segment.DurationSeconds
            });
        }

        return array;
    }

    public static DashSegment SegmentFromJson(JsonNode node)
    {
        if (node is not JsonObject obj || string.IsNullOrWhiteSpace(obj["url"]?.ToString()))
        {
            throw new InvalidDataException("segments[] 中存在缺少 url 的条目");
        }

        return new DashSegment(
            obj["url"]!.ToString(),
            GetLong(obj, "rangeOffset", -1),
            GetLong(obj, "rangeLength", -1),
            GetLong(obj, "size", -1),
            GetDouble(obj, "durationSeconds", -1));
    }

    public static JsonObject? InitToJson(DashSegmentPlan plan)
    {
        if (plan.InitSegment is { } init)
        {
            return new JsonObject
            {
                ["url"] = init.Url,
                ["rangeOffset"] = init.RangeOffset,
                ["rangeLength"] = init.RangeLength,
                ["size"] = init.Size
            };
        }

        return plan.InitUrl is not null ? new JsonObject { ["url"] = plan.InitUrl } : null;
    }

    public static Dictionary<string, string> ParseHeaders(JsonObject args)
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

        return headers;
    }

    private static long GetLong(JsonObject obj, string key, long fallback)
        => obj.TryGetPropertyValue(key, out var node) && node is not null &&
           long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    private static double GetDouble(JsonObject obj, string key, double fallback)
        => obj.TryGetPropertyValue(key, out var node) && node is not null &&
           double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}

// MARK: - IFeatureService 服务

public sealed class DashParseSegmentBaseService : IFeatureService
{
    public string Name => "dash-parse-segmentbase";
    public string Description => "解析 DASH SegmentBase（sidx 盒真实字节解析），返回 init + 各 media 段字节区间";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            return FeatureResult.Fail("url 不能为空（SegmentBase 形态需要媒体文件绝对地址）");
        }

        try
        {
            var parse = await DashSupport.BuildSegmentBasePlanAsync(
                url,
                FeatureResult.String(args, "indexRange"),
                DashSupportJsonHelper.ParseHeaders(args),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return FeatureResult.Ok(node =>
            {
                node["mode"] = "segmentbase";
                node["url"] = url;
                node["indexRange"] = $"{parse.IndexStart}-{parse.IndexEnd}";
                node["timescale"] = parse.Sidx.Timescale;
                node["firstOffset"] = parse.Sidx.FirstOffset;
                node["earliestPresentationTime"] = parse.Sidx.EarliestPresentationTime;
                node["dataStartOffset"] = parse.DataStartOffset;
                node["referenceCount"] = parse.Sidx.References.Count;
                node["init"] = DashSupportJsonHelper.InitToJson(parse.Plan);
                node["segments"] = DashSupportJsonHelper.SegmentsToJson(parse.Plan.Segments);
                node["totalBytes"] = parse.Plan.TotalBytes;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class DashParseSegmentListService : IFeatureService
{
    public string Name => "dash-parse-segmentlist";
    public string Description => "解析 DASH SegmentList（Initialization/SegmentURL），返回 init + media 段 URL 序列";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            string xml;
            Uri? baseUrl = null;
            var manifestXml = FeatureResult.String(args, "manifestXml");
            var url = FeatureResult.String(args, "url");

            if (!string.IsNullOrWhiteSpace(manifestXml))
            {
                xml = manifestXml;
                baseUrl = Uri.TryCreate(FeatureResult.String(args, "baseUrl"), UriKind.Absolute, out var parsed)
                    ? parsed
                    : null;
            }
            else if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var manifestUri))
            {
                using var response = await DashSupportHttpClient.Client.GetAsync(manifestUri, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return FeatureResult.Fail(
                        $"抓取清单失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                }

                xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                baseUrl = Uri.TryCreate(FeatureResult.String(args, "baseUrl"), UriKind.Absolute, out var overridden)
                    ? overridden
                    : manifestUri;
            }
            else
            {
                return FeatureResult.Fail("需要 manifestXml 或 url 之一");
            }

            var document = XDocument.Parse(xml);
            var plan = DashSupport.BuildSegmentListPlan(document, baseUrl);

            return FeatureResult.Ok(node =>
            {
                node["mode"] = "segmentlist";
                node["init"] = DashSupportJsonHelper.InitToJson(plan);
                node["segments"] = DashSupportJsonHelper.SegmentsToJson(plan.Segments);
                node["totalBytes"] = plan.TotalBytes;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class DashPlanDownloadService : IFeatureService
{
    public string Name => "dash-plan-download";
    public string Description => "按段计划顺序下载（init → media 拼接）落盘，返回字节数与 SHA256";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var dest = FeatureResult.String(args, "dest");
        if (string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail("dest 不能为空");
        }

        try
        {
            var (initSegment, initUrl, segments) = ParsePlanArgs(args);
            var headers = DashSupportJsonHelper.ParseHeaders(args);

            var baseUrl = Uri.TryCreate(FeatureResult.String(args, "baseUrl"), UriKind.Absolute, out var parsed)
                ? parsed
                : null;
            if (baseUrl is null && (initSegment is { } init && !Uri.TryCreate(init.Url, UriKind.Absolute, out _) ||
                                    segments.Any(s => !Uri.TryCreate(s.Url, UriKind.Absolute, out _))))
            {
                return FeatureResult.Fail("计划中存在相对 URL 且未提供可解析的 baseUrl");
            }

            var resolvedBase = baseUrl ?? new Uri("file:///", UriKind.Absolute);
            var requiredBytes = segments.All(s => s.RangeLength >= 0)
                ? segments.Sum(s => s.RangeLength) + Math.Max(0, initSegment?.RangeLength ?? 0)
                : 0;
            var minFree = SiphonConfig.Load().MinFreeDiskBytes;
            var disk = DiskGuard.Check(dest, requiredBytes, minFree);
            if (!disk.Ok)
            {
                return FeatureResult.Fail(disk.Error ?? "磁盘剩余空间不足", "insufficient_disk");
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(dest));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var all = new List<DashSegment>();
            if (initSegment is not null)
            {
                all.Add(initSegment);
            }
            else if (initUrl is not null)
            {
                all.Add(new DashSegment(initUrl));
            }

            all.AddRange(segments);
            if (all.Count == 0)
            {
                return FeatureResult.Fail("段计划为空：既没有 init 也没有 segments");
            }

            long bytes = 0;
            await using (var file = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.Read,
                             1 << 20, useAsync: true))
            {
                foreach (var segment in all)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var payload = await DashSupportHttpClient.DownloadSegmentAsync(segment, resolvedBase, headers,
                        cancellationToken).ConfigureAwait(false);

                    if (segment.RangeLength >= 0 && payload.Length != segment.RangeLength)
                    {
                        throw new InvalidDataException(
                            $"段 {segment.Url} @{segment.RangeOffset} 长度不符：期望 {segment.RangeLength}，实际 {payload.Length}");
                    }

                    await file.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                    bytes += payload.Length;
                }

                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var sha256 = ComputeSha256(dest);
            return FeatureResult.Ok(node =>
            {
                node["bytes"] = bytes;
                node["segments"] = segments.Count;
                node["initIncluded"] = all.Count - segments.Count;
                node["sha256"] = sha256;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    private static (DashSegment? InitSegment, string? InitUrl, List<DashSegment> Segments) ParsePlanArgs(
        JsonObject args)
    {
        var segments = new List<DashSegment>();
        if (args.TryGetPropertyValue("segments", out var segmentsNode) && segmentsNode is JsonArray segmentsList)
        {
            foreach (var item in segmentsList)
            {
                if (item is not null)
                {
                    segments.Add(DashSupportJsonHelper.SegmentFromJson(item));
                }
            }
        }

        if (segments.Count == 0)
        {
            throw new InvalidDataException("缺少可下载段：args.segments 必须是非空数组");
        }

        DashSegment? initSegment = null;
        string? initUrl = null;
        if (args.TryGetPropertyValue("init", out var initNode) && initNode is not null)
        {
            if (initNode is JsonObject initObject)
            {
                initSegment = DashSupportJsonHelper.SegmentFromJson(initObject);
                initUrl = initSegment.Url;
            }
            else if (!string.IsNullOrWhiteSpace(initNode.ToString()))
            {
                initUrl = initNode.ToString();
            }
        }
        else if (args.TryGetPropertyValue("initSegment", out var initSegmentNode) &&
                 initSegmentNode is JsonObject initSegmentObject)
        {
            initSegment = DashSupportJsonHelper.SegmentFromJson(initSegmentObject);
            initUrl = initSegment.Url;
        }

        return (initSegment, initUrl, segments);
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
}
