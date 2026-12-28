using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Siphon.Core;

/// <summary>
/// G2/G4：视频下载的扩展选项——画质档位、字幕、章节/片段、直播录制。
/// 序列化为 JSON 存在 <see cref="DownloadTask.YtDlpOptions"/> 上，由
/// ExternalToolEngine 在启动 yt-dlp 时展开成命令行参数；与 rust 端
/// YtDlpRequest（format / concurrent_fragments）语义对齐。
/// </summary>
public sealed record YtDlpTaskOptions
{
    /// <summary>画质档位：null=最佳；"1080p" 等档位；或直接的 -f 选择器。</summary>
    public string? Quality { get; set; }

    /// <summary>字幕语言：null=不下载；"all"=全部；逗号分隔语言码。</summary>
    public string? SubsLang { get; set; }

    /// <summary>字幕下载后嵌入视频容器（需要 ffmpeg）。</summary>
    public bool EmbedSubs { get; set; }

    /// <summary>片段起始时间（HH:MM:SS 或秒），空=从头。</summary>
    public string? SectionStart { get; set; }

    /// <summary>片段结束时间，空=到末尾。</summary>
    public string? SectionEnd { get; set; }

    /// <summary>章节关键字（逗号分隔，yt-dlp --download-sections 按章节标题匹配）。</summary>
    public string? Chapters { get; set; }

    /// <summary>G4：直播录制（--hls-use-mpegts --live-from-start）。</summary>
    public bool Live { get; set; }

    public string ToJson() => JsonSerializer.Serialize(this, YtDlpJsonOptions);

    public static YtDlpTaskOptions? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<YtDlpTaskOptions>(json, YtDlpJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions YtDlpJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public static class YtDlpOptionsBuilder
{
    /// <summary>画质档位 → -f 选择器；与 macOS 的档位语义一致（bestvideo[height<=H]+bestaudio 兜底 best）。</summary>
    public static string? FormatSelector(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality) || quality.Trim() is "best" or "" or "auto")
        {
            return null;
        }

        var q = quality.Trim();
        // 档位（1080p / 1080）转高度选择器；其余视为用户手写的 -f 表达式原样透传。
        if (q.EndsWith("p", StringComparison.OrdinalIgnoreCase) && int.TryParse(q[..^1], out var h)
            || int.TryParse(q, out h))
        {
            return $"bestvideo[height<={h}]+bestaudio/best[height<={h}]";
        }

        return q;
    }

    /// <summary>
    /// 把选项展开为 yt-dlp 命令行参数（不含 -o / 代理 / source-address）。
    /// 空选项返回空列表——不为不存在的需求添加噪音参数。
    /// </summary>
    public static List<string> BuildArguments(YtDlpTaskOptions? options)
    {
        var args = new List<string>();
        if (options is null)
        {
            return args;
        }

        // 与 rust 端 DEFAULT_FRAGMENTS=8 对齐：HLS/DASH 分片下载并发。
        args.Add("--concurrent-fragments");
        args.Add("8");

        if (FormatSelector(options.Quality) is { } format)
        {
            args.Add("-f");
            args.Add(format);
        }

        if (!string.IsNullOrWhiteSpace(options.SubsLang))
        {
            args.Add("--write-subs");
            args.Add("--sub-langs");
            args.Add(options.SubsLang.Trim());
            if (options.EmbedSubs)
            {
                args.Add("--embed-subs");
            }
        }

        var sections = new List<string>();
        var start = NormalizeTime(options.SectionStart);
        var end = NormalizeTime(options.SectionEnd);
        if (start is not null && end is not null)
        {
            sections.Add($"*{start}-{end}");
        }
        else if (start is not null)
        {
            sections.Add($"*{start}-inf");
        }
        else if (end is not null)
        {
            sections.Add($"*- {end}".Replace(" ", ""));
        }

        if (!string.IsNullOrWhiteSpace(options.Chapters))
        {
            foreach (var chapter in options.Chapters.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                sections.Add($"*{chapter}*");
            }
        }

        foreach (var section in sections)
        {
            args.Add("--download-sections");
            args.Add(section);
        }

        if (options.Live)
        {
            // G4：直播录制走 mpegts（断流不丢已录内容），live-from-start 允许从直播起点录制。
            args.Add("--hls-use-mpegts");
            args.Add("--live-from-start");
        }

        return args;
    }

    /// <summary>时间容忍 "90"（秒）与 "00:01:30" / "1:30" 两种写法；非法输入返回 null（不猜）。</summary>
    private static string? NormalizeTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (text.Contains(':'))
        {
            var parts = text.Split(':');
            if (parts.Length is < 2 or > 3 || parts.Any(p => !int.TryParse(p, out _)))
            {
                return null;
            }

            return string.Join(':', parts.Select(p => int.Parse(p).ToString(p.Length >= 2 ? "00" : "0")));
        }

        if (!long.TryParse(text, out var seconds) || seconds < 0)
        {
            return null;
        }

        return TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");
    }
}

/// <summary>feature ytdlp-options：构建/预览参数（不启动下载），供 CLI 与 UI 联调。</summary>
public sealed class YtDlpOptionsService : IFeatureService
{
    public string Name => "ytdlp-options";

    public string Description => L10n.T("G2/G4：按画质/字幕/章节片段/直播选项生成 yt-dlp 参数");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        // CLI 会把 "90" 这类输入解析成数字节点，String() 直接取会抛——
        // 统一用 ToJsonString 转文本，同时兼容字符串与数值两种形态。
        static string? Text(JsonObject args, string key)
        {
            if (!args.TryGetPropertyValue(key, out var node) || node is null)
            {
                return null;
            }

            // ToJsonString 对 null 返回 "null"，对字符串自动去引号——统一成纯文本。
            var text = node.ToJsonString().Trim('"');
            return text is { Length: > 0 } && text != "null" ? text : null;
        }

        var options = new YtDlpTaskOptions
        {
            Quality = Text(args, "quality"),
            SubsLang = Text(args, "subs"),
            EmbedSubs = FeatureResult.Bool(args, "embed-subs"),
            SectionStart = Text(args, "start"),
            SectionEnd = Text(args, "end"),
            Chapters = Text(args, "chapters"),
            Live = FeatureResult.Bool(args, "live")
        };

        var argv = YtDlpOptionsBuilder.BuildArguments(options);
        var node = new JsonObject
        {
            ["options"] = JsonNode.Parse(options.ToJson()),
            ["args"] = new JsonArray(argv.Select(a => JsonValue.Create(a)).ToArray()),
            ["format"] = YtDlpOptionsBuilder.FormatSelector(options.Quality)
        };
        return Task.FromResult(FeatureResult.Ok(fill => Merge(node, fill)));
    }

    private static void Merge(JsonObject source, JsonObject target)
    {
        foreach (var (key, value) in source)
        {
            target[key] = value?.DeepClone();
        }
    }
}
