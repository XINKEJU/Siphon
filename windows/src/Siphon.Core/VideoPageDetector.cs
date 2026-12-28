namespace Siphon.Core;

/// <summary>
/// E25：视频 / 图片 / 游戏页地址识别（MDM pages.rs 行为口径）。这些地址是「页面」，
/// 当作文件下载只会拿到一段 HTML；应当交给 yt-dlp 解析出真正的媒体
/// （TikTok 短链 `t/&lt;code&gt;`、`vm.`/`vt.tiktok.com`、Facebook 的 `share/r|v`、fb.watch、
/// Tumblr 博客页等，#3269 / #3277）。命中的地址在添加任务时自动路由到 yt-dlp 引擎，
/// 用户显式指定引擎时不受影响。
/// </summary>
public static class VideoPageDetector
{
    /// <summary>地址是否为视频/媒体页面（应交给 yt-dlp），而不是可直接下载的文件。</summary>
    public static bool IsPage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        var path = uri.AbsolutePath.TrimEnd('/');
        var segments = path.Length == 0 ? [] : path.Split('/').Skip(1).ToArray();
        var query = uri.Query;

        // 站点匹配含子域（www. / m. / vm. 等都算同一站点）。
        bool IsSite(string domain) =>
            host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);

        return host switch
        {
            var h when IsSite("youtube.com") || IsSite("youtube-nocookie.com") =>
                (path == "/watch" && query.Contains("v=")) ||
                path == "/playlist" ||
                segments.Length >= 2 && segments[0] is "shorts" or "live" or "embed" or "v",
            "youtu.be" => segments.Length == 1,
            var h when IsSite("vimeo.com") =>
                segments.Any(s => s.All(char.IsAsciiDigit)),
            "geo.dailymotion.com" => segments.FirstOrDefault() == "player" && query.Contains("video"),
            var h when IsSite("dailymotion.com") =>
                segments.Length >= 2 && segments[0] == "video",
            "dai.ly" => segments.Length == 1,
            "clips.twitch.tv" => segments.Length == 1,
            var h when IsSite("twitch.tv") =>
                segments.Length == 2 && segments[0] == "videos" ||
                segments.Length == 3 && segments[1] == "clip",
            // TikTok 视频页与分享短链（tiktok.com/t/<code>、vm./vt.tiktok.com/<code>）。
            "vm.tiktok.com" or "vt.tiktok.com" => segments.Length == 1,
            var h when IsSite("tiktok.com") =>
                segments.Length == 3 && segments[1] == "video" ||
                segments.Length == 2 && segments[0] == "t",
            var h when h == "x.com" || IsSite("twitter.com") =>
                segments.Length >= 3 && segments[1] == "status",
            var h when IsSite("instagram.com") =>
                segments.Length >= 2 && segments[0] is "reel" or "reels" or "p" or "tv",
            // Facebook 的 watch / reel / share 短链（分享按钮复制的 share/r、share/v）。
            var h when IsSite("facebook.com") =>
                path == "/watch" && query.Contains("v=") ||
                segments.Length >= 2 && segments[0] is "videos" or "reel" ||
                segments.Length >= 3 && segments[0] == "share" && segments[1] is "r" or "v",
            "fb.watch" => segments.Length == 1,
            var h when IsSite("reddit.com") =>
                segments.Length >= 4 && segments[0] == "r" && segments[2] == "comments",
            "v.redd.it" => segments.Length == 1,
            var h when IsSite("soundcloud.com") => segments.Length == 2,
            var h when IsSite("bilibili.com") =>
                segments.Length >= 2 && segments[0] == "video",
            var h when IsSite("rumble.com") =>
                segments.FirstOrDefault() is { } first && first.StartsWith('v') && first.Contains('-'),
            var h when IsSite("imgur.com") =>
                segments.Length == 2 && segments[0] is "a" or "gallery",
            var h when IsSite("pixiv.net") =>
                segments.Length >= 2 && (segments[0] is "users" or "artworks" ||
                                         segments[0] is "en" or "zh" && segments.Skip(1).Any(s => s is "users" or "artworks")),
            var h when IsSite("pinterest.com") => segments.Length == 2,
            "danbooru.donmai.us" or "safebooru.donmai.us" => path == "/posts" && query.Contains("tags="),
            "gelbooru.com" => query.Contains("tags="),
            // Tumblr 博客页（媒体文件服务器 va.media.tumblr.com 本身不是页面）。
            var h when h.EndsWith(".tumblr.com", StringComparison.Ordinal) &&
                       !h.EndsWith(".media.tumblr.com", StringComparison.Ordinal) => true,
            "bsky.app" => segments.Length >= 2 && segments[0] == "profile",
            // itch.io 游戏页：页面上没有直链，由 yt-dlp / 站点适配器解析；
            // 签名直链（itchio-mirror…r2.cloudflarestorage.com）仍按文件下载。
            var h when h.EndsWith(".itch.io", StringComparison.Ordinal) &&
                       h != "www.itch.io" => true,
            _ => false
        };
    }
}
