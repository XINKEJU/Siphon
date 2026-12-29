using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>G7：一条 B 站弹幕。</summary>
public sealed record BiliDanmakuItem(
    long Id,
    int ProgressMs,
    int Mode = 1,
    int FontSize = 25,
    uint Color = 0xFFFFFF,
    string MidHash = "",
    string Content = "",
    long Ctime = 0,
    int Weight = 0,
    int Pool = 0);

/// <summary>G7：B 站视频的一个分 P / 剧集。</summary>
public sealed record BiliPage(int Page, long Cid, string Part, int Duration = 0)
{
    public string Url(string bvid) => BilibiliDeepPack.BuildPageUrl(bvid, Page);
}

/// <summary>
/// G7：B 站深度包——弹幕（protobuf / XML → ASS / XML）、分 P 批量、
/// 片段截取（复用 yt-dlp --download-sections + ffmpeg --ffmpeg-location）。
/// 参考 Ghost bili_pack/danmaku.py 与 parse.py 的口径。
/// </summary>
public sealed class BilibiliDeepPack
{
    public const string ViewApi = "https://api.bilibili.com/x/web-interface/view?bvid=";
    public const string DanmakuApi = "https://api.bilibili.com/x/v1/dm/list.so?oid=";
    private const int ScrollDurationSec = 12;
    private const int FixedDurationSec = 5;
    private const int BaseFontSize = 38;
    private const int TrackSlotHeight = 44;
    private const int TrackMarginY = 10;
    private static readonly Regex BvidPattern = new(@"BV[0-9A-Za-z]{10}", RegexOptions.Compiled);
    private static readonly Regex DanmakuXmlPattern = new(@"<d\s+p=""([^""]+)""[^>]*>([^<]*)</d>", RegexOptions.Compiled);

    public static BilibiliDeepPack Shared { get; } = new();
    private DownloadManager? _manager;
    public void RegisterManager(DownloadManager manager) => _manager = manager;

    /// <summary>从任意 B 站链接提取 BV 号；支持 b23.tv 短链调用方先解析跳转。</summary>
    public static string? TryParseBvid(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        return BvidPattern.Match(source) is { Success: true } match ? match.Value : null;
    }

    public static bool IsBilibili(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        return host == "bilibili.com" || host.EndsWith(".bilibili.com", StringComparison.Ordinal)
            || host == "b23.tv" || host.EndsWith(".b23.tv", StringComparison.Ordinal);
    }

    public static string BuildPageUrl(string bvid, int page)
        => $"https://www.bilibili.com/video/{bvid}?p={Math.Max(1, page)}";

    public static string BuildDanmakuUrl(long cid) => $"{DanmakuApi}{cid}";
    public static string BuildViewUrl(string bvid) => $"{ViewApi}{bvid}";

    /// <summary>解析 /x/web-interface/view 的 data.pages（分 P 与剧集）。</summary>
    public static (string Title, IReadOnlyList<BiliPage> Pages) ParseView(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject;
        var data = root?["data"] as JsonObject;
        if (data is null)
        {
            return ("", Array.Empty<BiliPage>());
        }

        var title = Text(data, "title") ?? "";
        var pages = new List<BiliPage>();
        if (data["pages"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is not JsonObject item)
                {
                    continue;
                }

                var cid = Number(item, "cid");
                if (cid <= 0)
                {
                    continue;
                }

                pages.Add(new BiliPage(
                    (int)Math.Max(1, Number(item, "page")),
                    cid,
                    Text(item, "part") ?? title,
                    (int)Math.Max(0, Number(item, "duration"))));
            }
        }

        return (title, pages);
    }

    /// <summary>解析 B 站弹幕 protobuf（DmSegMobileReply.elems / DanmakuElem）。</summary>
    public static IReadOnlyList<BiliDanmakuItem> ParseDanmakuProtobuf(byte[] bytes)
    {
        var result = new List<BiliDanmakuItem>();
        var pos = 0;
        while (ReadField(bytes, ref pos, out var fieldNumber, out var wireType, out var payloadStart, out var payloadEnd))
        {
            if (fieldNumber == 1 && wireType == 2)
            {
                if (ParseElem(bytes, payloadStart, payloadEnd) is { } elem)
                {
                    result.Add(elem);
                }
            }
            else
            {
                pos = SkipField(bytes, wireType, payloadStart, payloadEnd, ref pos);
            }
        }

        return result;
    }

    /// <summary>解析 B 站弹幕 XML（&lt;i&gt;&lt;d p="..."&gt;内容&lt;/d&gt;&lt;/i&gt;）。</summary>
    public static IReadOnlyList<BiliDanmakuItem> ParseDanmakuXml(string xml)
    {
        var result = new List<BiliDanmakuItem>();
        long id = 0;
        foreach (Match match in DanmakuXmlPattern.Matches(xml))
        {
            var attr = match.Groups[1].Value.Split(',');
            var progress = attr.Length > 0 && double.TryParse(attr[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec)
                ? (int)Math.Round(sec * 1000) : 0;
            var mode = attr.Length > 1 && int.TryParse(attr[1], out var m) ? m : 1;
            var fontSize = attr.Length > 2 && int.TryParse(attr[2], out var fs) ? fs : 25;
            var color = attr.Length > 3 && uint.TryParse(attr[3], out var c) ? c : 0xFFFFFF;
            var ctime = attr.Length > 4 && long.TryParse(attr[4], out var ct) ? ct : 0;
            var pool = attr.Length > 7 && int.TryParse(attr[7], out var p) ? p : 0;
            result.Add(new BiliDanmakuItem(++id, progress, mode, fontSize, color,
                attr.Length > 6 ? attr[6] : "", WebUtility.HtmlDecode(match.Groups[2].Value), ctime, 0, pool));
        }

        return result;
    }

    /// <summary>自动判定 XML 或 protobuf 并解析。</summary>
    public static IReadOnlyList<BiliDanmakuItem> ParseDanmaku(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return Array.Empty<BiliDanmakuItem>();
        }

        var prefix = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 64)).TrimStart();
        if (prefix.StartsWith("<", StringComparison.Ordinal))
        {
            return ParseDanmakuXml(Encoding.UTF8.GetString(bytes));
        }

        return ParseDanmakuProtobuf(bytes);
    }

    /// <summary>生成 ASS 弹幕字幕（滚动/顶部/底部三种常用模式），供播放器叠加。</summary>
    public static string ToAss(IEnumerable<BiliDanmakuItem> items, int durationSeconds = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine("Title: Siphon Bilibili Danmaku");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine("PlayResX: 1920");
        sb.AppendLine("PlayResY: 1080");
        sb.AppendLine("WrapStyle: 2");
        sb.AppendLine("ScaledBorderAndShadow: yes");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine("Style: Default,Microsoft YaHei,38,&H00FFFFFF,&H000000FF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,1,2,0,2,10,10,10,1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        var track = new int[3]; // 滚动 / 顶部 / 底部各自轨道游标
        foreach (var item in items.OrderBy(d => d.ProgressMs))
        {
            var start = TimeSpan.FromMilliseconds(Math.Max(0, item.ProgressMs));
            var size = Math.Clamp(item.FontSize > 0 ? item.FontSize * 38 / 25 : BaseFontSize, 12, 96);
            var color = $"&H00{item.Color:X6}";
            var text = item.Content.Replace('\\', '＼').Replace('{', '｛').Replace('}', '｝').Replace('\n', ' ');
            var tag = item.Mode switch
            {
                5 => $"{{\\an8\\pos(960,{TrackMarginY + (track[1]++ % 8) * TrackSlotHeight})\\fs{size}\\c{color}}}",
                4 => $"{{\\an2\\pos(960,{1080 - TrackMarginY - (track[2]++ % 8) * TrackSlotHeight})\\fs{size}\\c{color}}}",
                6 => $"{{\\move(-400,{TrackMarginY + (track[0]++ % 18) * TrackSlotHeight},1920,{TrackMarginY + (track[0] % 18) * TrackSlotHeight},0,{ScrollDurationSec * 1000})\\fs{size}\\c{color}}}",
                _ => $"{{\\move(1920,{TrackMarginY + (track[0]++ % 18) * TrackSlotHeight},-400,{TrackMarginY + (track[0] % 18) * TrackSlotHeight},0,{ScrollDurationSec * 1000})\\fs{size}\\c{color}}}"
            };
            var end = item.Mode is 4 or 5
                ? start.Add(TimeSpan.FromSeconds(FixedDurationSec))
                : start.Add(TimeSpan.FromSeconds(ScrollDurationSec));
            if (durationSeconds > 0 && end.TotalSeconds > durationSeconds)
            {
                end = TimeSpan.FromSeconds(durationSeconds);
            }

            sb.AppendLine($"Dialogue: 0,{Fmt(start)},{Fmt(end)},Default,,0,0,0,,{tag}{text}");
        }

        return sb.ToString();
    }

    /// <summary>生成 B 站原生 XML 弹幕文件（便于导入其它播放器）。</summary>
    public static string ToXml(IEnumerable<BiliDanmakuItem> items)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<i>\n");
        foreach (var item in items)
        {
            var attr = string.Join(',',
                (item.ProgressMs / 1000.0).ToString("0.000", CultureInfo.InvariantCulture),
                item.Mode, item.FontSize, item.Color, item.Ctime, 0, item.MidHash, item.Pool);
            sb.AppendLine($"<d p=\"{attr}\">{WebUtility.HtmlEncode(item.Content)}</d>");
        }

        sb.AppendLine("</i>");
        return sb.ToString();
    }

    /// <summary>拉取页面分 P 信息（使用任务同源 UA/Referer）。</summary>
    public async Task<(string Title, IReadOnlyList<BiliPage> Pages)> FetchViewAsync(
        string bvid, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        using var client = CreateClient(headers);
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildViewUrl(bvid));
        request.Headers.Referrer = new Uri("https://www.bilibili.com/");
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return ParseView(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    /// <summary>拉取弹幕并按指定格式落盘；返回写入路径。</summary>
    public async Task<string> FetchDanmakuAsync(long cid, string destination, string format = "ass",
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        using var client = CreateClient(headers);
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildDanmakuUrl(cid));
        request.Headers.Referrer = new Uri("https://www.bilibili.com/");
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var items = ParseDanmaku(bytes);
        var path = format.Equals("xml", StringComparison.OrdinalIgnoreCase)
            ? Path.ChangeExtension(destination, ".danmaku.xml")
            : Path.ChangeExtension(destination, ".danmaku.ass");
        var text = format.Equals("xml", StringComparison.OrdinalIgnoreCase) ? ToXml(items) : ToAss(items);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return path;
    }

    /// <summary>把分 P 列表批量入队（片段截取通过 YtDlpOptions.SectionStart/SectionEnd 传入）。</summary>
    public IReadOnlyList<DownloadTask> EnqueuePages(string bvid, IEnumerable<BiliPage> pages,
        string? directory = null, string? sectionStart = null, string? sectionEnd = null)
    {
        if (_manager is null)
        {
            throw new InvalidOperationException(L10n.T("B 站批量入队需要先注册下载管理器"));
        }

        var created = new List<DownloadTask>();
        foreach (var page in pages)
        {
            var options = new AddOptions
            {
                Name = TaskNaming.SanitizeFileName($"{bvid} P{page.Page:00} {page.Part}"),
                Directory = directory,
                Engine = "ytdlp",
                Category = L10n.T("视频"),
                Later = false
            };
            if (!string.IsNullOrWhiteSpace(sectionStart) || !string.IsNullOrWhiteSpace(sectionEnd))
            {
                var yt = new YtDlpTaskOptions { SectionStart = sectionStart, SectionEnd = sectionEnd };
                options.YtDlpOptions = yt.ToJson();
            }

            created.Add(_manager.Add(page.Url(bvid), options));
        }

        return created;
    }

    private static HttpClient CreateClient(IReadOnlyDictionary<string, string>? headers)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(headers is not null && headers.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua)
            ? ua : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                try
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation(key, value);
                }
                catch (FormatException)
                {
                    // 非法请求头不阻断弹幕/分 P 解析。
                }
            }
        }

        return client;
    }

    private static string Fmt(TimeSpan time)
        => $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds / 10:00}";

    private static string? Text(JsonObject node, string key)
        => node.TryGetPropertyValue(key, out var value) && value is not null ? value.GetValue<string>() : null;

    private static long Number(JsonObject node, string key)
        => node.TryGetPropertyValue(key, out var value) && value is not null && long.TryParse(value.ToJsonString(), out var n) ? n : 0;

    private static BiliDanmakuItem? ParseElem(byte[] buf, int start, int end)
    {
        long id = 0, ctime = 0;
        int progress = 0, mode = 1, fontSize = 25, weight = 0, pool = 0;
        uint color = 0xFFFFFF;
        string midHash = "", content = "", idStr = "";
        var pos = start;
        while (ReadField(buf, ref pos, out var field, out var wire, out var pStart, out var pEnd))
        {
            switch (field)
            {
                case 1 when wire == 0: id = (long)ReadVarint(buf, ref pos); break;
                case 2 when wire == 0: progress = (int)ReadVarint(buf, ref pos); break;
                case 3 when wire == 0: mode = (int)ReadVarint(buf, ref pos); break;
                case 4 when wire == 0: fontSize = (int)ReadVarint(buf, ref pos); break;
                case 5 when wire == 0: color = (uint)ReadVarint(buf, ref pos); break;
                case 6 when wire == 2: midHash = Encoding.UTF8.GetString(buf, pStart, pEnd - pStart); pos = pEnd; break;
                case 7 when wire == 2: content = Encoding.UTF8.GetString(buf, pStart, pEnd - pStart); pos = pEnd; break;
                case 8 when wire == 0: ctime = (long)ReadVarint(buf, ref pos); break;
                case 9 when wire == 0: weight = (int)ReadVarint(buf, ref pos); break;
                case 10 when wire == 0: pool = (int)ReadVarint(buf, ref pos); break;
                case 11 when wire == 2: idStr = Encoding.UTF8.GetString(buf, pStart, pEnd - pStart); pos = pEnd; break;
                default: pos = SkipField(buf, wire, pStart, pEnd, ref pos); break;
            }
        }

        if (content.Length == 0 && idStr.Length == 0)
        {
            return null;
        }

        return new BiliDanmakuItem(id, progress, mode, fontSize, color, midHash, content, ctime, weight, pool);
    }

    private static bool ReadField(byte[] buf, ref int pos, out int field, out int wire, out int payloadStart, out int payloadEnd)
    {
        field = 0; wire = 0; payloadStart = pos; payloadEnd = pos;
        if (pos >= buf.Length)
        {
            return false;
        }

        var tag = ReadVarint(buf, ref pos);
        field = (int)(tag >> 3);
        wire = (int)(tag & 7);
        if (field <= 0 || field > 536870911)
        {
            return false;
        }

        switch (wire)
        {
            case 0:
                // varint 值由调用方读取（ReadVarint 会推进 pos）。
                payloadStart = payloadEnd = pos;
                return true;
            case 1:
                payloadStart = pos;
                payloadEnd = Math.Min(buf.Length, pos + 8);
                pos = payloadEnd;
                return true;
            case 2:
                var length = (int)Math.Min(ReadVarint(buf, ref pos), (ulong)(buf.Length - pos));
                payloadStart = pos;
                payloadEnd = pos + length;
                pos = payloadEnd;
                return true;
            case 5:
                payloadStart = pos;
                payloadEnd = Math.Min(buf.Length, pos + 4);
                pos = payloadEnd;
                return true;
            default:
                return false;
        }
    }

    private static int SkipField(byte[] buf, int wire, int payloadStart, int payloadEnd, ref int pos)
    {
        switch (wire)
        {
            case 0:
                ReadVarint(buf, ref pos);
                return pos;
            case 1:
            case 2:
            case 5:
                return payloadEnd;
            default:
                return buf.Length;
        }
    }

    private static ulong ReadVarint(byte[] buf, ref int pos)
    {
        ulong value = 0;
        var shift = 0;
        while (pos < buf.Length && shift <= 63)
        {
            var b = buf[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }

            shift += 7;
        }

        return value;
    }
}

/// <summary>feature bili-pages：G7 分 P 列表 / 批量入队 / 弹幕导出。</summary>
public sealed class BiliPagesService : IFeatureService
{
    public string Name => "bili-pages";
    public string Description => L10n.T("G7：B 站分 P 列表、批量入队与弹幕下载（ASS/XML）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var url = FeatureResult.String(args, "url") ?? "";
            var bvid = BilibiliDeepPack.TryParseBvid(url);
            if (bvid is null)
            {
                return FeatureResult.Fail(L10n.T("未在链接中找到 BV 号"), "invalid_bvid");
            }

            var pack = BilibiliDeepPack.Shared;
            var action = (FeatureResult.String(args, "action") ?? "list").Trim().ToLowerInvariant();
            var (title, pages) = await pack.FetchViewAsync(bvid, null, cancellationToken).ConfigureAwait(false);
            var array = new JsonArray();
            foreach (var page in pages)
            {
                array.Add(new JsonObject
                {
                    ["page"] = page.Page,
                    ["cid"] = page.Cid,
                    ["part"] = page.Part,
                    ["duration"] = page.Duration,
                    ["url"] = page.Url(bvid)
                });
            }

            if (action == "enqueue")
            {
                var created = pack.EnqueuePages(bvid, pages,
                    FeatureResult.String(args, "directory"),
                    FeatureResult.String(args, "start"),
                    FeatureResult.String(args, "end"));
                return FeatureResult.Ok(node =>
                {
                    node["bvid"] = bvid;
                    node["title"] = title;
                    node["count"] = created.Count;
                });
            }

            if (action == "danmaku")
            {
                var cid = (long)FeatureResult.Int(args, "cid", 0);
                if (cid <= 0 && pages.Count > 0)
                {
                    var wantedPage = FeatureResult.Int(args, "page", 1);
                    cid = pages.FirstOrDefault(p => p.Page == wantedPage)?.Cid ?? pages[0].Cid;
                }

                if (cid <= 0)
                {
                    return FeatureResult.Fail(L10n.T("找不到分 P 的 cid，无法下载弹幕"), "missing_cid");
                }

                var dest = FeatureResult.String(args, "destination")
                    ?? Path.Combine(SiphonPaths.DefaultDownloadDirectory, $"{bvid}.mp4");
                var path = await pack.FetchDanmakuAsync(cid, dest,
                    FeatureResult.String(args, "format") ?? "ass", null, cancellationToken).ConfigureAwait(false);
                return FeatureResult.Ok(node =>
                {
                    node["path"] = path;
                    node["cid"] = cid;
                });
            }

            return FeatureResult.Ok(node =>
            {
                node["bvid"] = bvid;
                node["title"] = title;
                node["pages"] = array;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
