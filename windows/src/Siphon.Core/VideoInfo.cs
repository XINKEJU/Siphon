using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 0.6.2：视频页解析。浏览器浮钮在没有可直接命名的媒体时，把视频页地址交给 App，
/// 由 yt-dlp --dump-single-json 解析出标题、时长与可下载直链。
/// 工具缺失或解析失败时返回明确的 why，绝不伪造成功。
/// </summary>
public sealed record VideoInfoResult(bool Ok, string? Why, JsonObject? Info)
{
    public static VideoInfoResult Fail(string why) => new(false, why, null);
    public static VideoInfoResult Success(JsonObject info) => new(true, null, info);
}

public static class VideoInfo
{
    public static async Task<VideoInfoResult> ResolveAsync(string url, string? configuredTool,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return VideoInfoResult.Fail("invalid-url");
        }

        var (exe, error) = ExternalToolEngine.LocateTool("yt-dlp", configuredTool ?? "");
        if (string.IsNullOrEmpty(exe))
        {
            return VideoInfoResult.Fail("no-ytdlp:" + (error ?? L10n.T("未找到 yt-dlp")));
        }

        try
        {
            var result = await ProcessRunner.RunAsync(exe, new[]
            {
                "--dump-single-json", "--no-warnings", "--no-playlist", "--skip-download", url.Trim()
            }, TimeSpan.FromMinutes(2), cancellationToken: cancellationToken).ConfigureAwait(false);

            if (result.TimedOut)
            {
                return VideoInfoResult.Fail("timeout");
            }

            if (result.ExitCode != 0)
            {
                var reason = string.IsNullOrWhiteSpace(result.StdErr)
                    ? L10n.T("yt-dlp 退出码 {0}", result.ExitCode)
                    : result.StdErr.Trim().Split('\n')[^1].Trim();
                return VideoInfoResult.Fail("parse-failed:" + reason);
            }

            var node = JsonNode.Parse(result.StdOut) as JsonObject;
            if (node is null)
            {
                return VideoInfoResult.Fail(L10n.T("parse-failed:yt-dlp 未返回 JSON"));
            }

            var duration = node["duration"] is JsonValue durationNode &&
                           double.TryParse(durationNode.ToJsonString(), out var parsedDuration)
                ? parsedDuration
                : 0;

            var info = new JsonObject
            {
                ["title"] = node["title"]?.ToString() ?? "",
                ["webpageUrl"] = node["webpage_url"]?.ToString() ?? url.Trim(),
                ["duration"] = duration,
                ["thumbnail"] = node["thumbnail"]?.ToString() ?? "",
                ["extractor"] = node["extractor"]?.ToString() ?? "",
                ["directUrl"] = node["url"]?.ToString() ?? ""
            };

            var formats = new JsonArray();
            if (node["formats"] is JsonArray source)
            {
                foreach (var element in source.Take(40))
                {
                    if (element is not JsonObject format)
                    {
                        continue;
                    }

                    formats.Add(new JsonObject
                    {
                        ["id"] = format["format_id"]?.ToString() ?? "",
                        ["kind"] = "video",
                        ["label"] = format["format_note"]?.ToString() ?? format["ext"]?.ToString() ?? "",
                        ["url"] = format["url"]?.ToString() ?? "",
                        ["ext"] = format["ext"]?.ToString() ?? ""
                    });
                }
            }

            info["formats"] = formats;
            return VideoInfoResult.Success(info);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return VideoInfoResult.Fail("parse-failed:" + ex.Message);
        }
    }
}
