using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// MDM F1：从 HTML 页面里抓取可下载链接（href / src / srcset / meta refresh），
/// 解析相对地址并去重。只做静态解析，不执行脚本；script 内的字符串不会当作链接。
/// </summary>
public static class HtmlLinkExtractor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly Regex AttributeRegex = new(
        @"(?<attr>\b(?:href|src|action|poster|data-src|data-original|data-url|data-href))\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex SrcSetRegex = new(
        @"\bsrcset\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex MetaRefreshRegex = new(
        @"<meta\b[^>]*http-equiv\s*=\s*[""']?refresh[""']?[^>]*content\s*=\s*[""'][^""']*?url\s*=\s*(?<v>[^""';]+|'[^']*')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);

    private static readonly Regex MetaRefreshReverseRegex = new(
        @"<meta\b[^>]*content\s*=\s*[""'][^""']*?url\s*=\s*(?<v>[^""';]+|'[^']*')[^>]*http-equiv\s*=\s*[""']?refresh[""']?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);

    private static readonly Regex CommentRegex = new(
        @"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);

    private static readonly Regex ScriptStyleRegex = new(
        @"<(script|style)\b[^>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline, RegexTimeout);

    // <base href="..."> 是相对地址的基准元数据，不是可下载链接，属性扫描前整段剥离。
    private static readonly Regex BaseTagRemoveRegex = new(
        @"<base\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    public static IReadOnlyList<string> Extract(string html, string baseUrl)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(html))
        {
            return result;
        }

        Uri? baseUri = null;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out baseUri);
        }

        // 注释、脚本与样式里的 URL 不是可点击链接，先剥离避免噪音。
        var cleaned = ScriptStyleRegex.Replace(CommentRegex.Replace(html, " "), " ");
        // <base href="..."> 优先决定相对地址基准；随后整段剥离，避免 base 自身的
        // href 被属性扫描当成下载链接混入候选。
        var baseTag = Regex.Match(cleaned,
            @"<base\b[^>]*href\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')",
            RegexOptions.IgnoreCase, RegexTimeout);
        if (baseTag.Success)
        {
            var declared = WebUtility.HtmlDecode(baseTag.Groups["v"].Value).Trim();
            if (Uri.TryCreate(declared, UriKind.Absolute, out var declaredUri))
            {
                baseUri = declaredUri;
            }
            else if (baseUri is not null && Uri.TryCreate(baseUri, declared, out var combined))
            {
                baseUri = combined;
            }
        }

        cleaned = BaseTagRemoveRegex.Replace(cleaned, " ");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            var value = WebUtility.HtmlDecode(raw).Trim().Trim('\'', '"');
            if (value.Length == 0 || value.StartsWith('#') ||
                value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (value.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            {
                if (seen.Add(value))
                {
                    result.Add(value);
                }

                return;
            }

            Uri? resolved;
            if (Uri.TryCreate(value, UriKind.Absolute, out var absolute) &&
                (absolute.Scheme is "http" or "https" or "ftp" or "sftp"))
            {
                resolved = absolute;
            }
            else if (baseUri is not null && Uri.TryCreate(baseUri, value, out var combined))
            {
                resolved = combined;
            }
            else
            {
                return;
            }

            if (resolved.Scheme is not ("http" or "https" or "ftp" or "sftp"))
            {
                return;
            }

            // 去掉 fragment，锚点不产生新的下载地址。
            var normalized = resolved.GetLeftPart(UriPartial.Query);
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        foreach (Match match in AttributeRegex.Matches(cleaned))
        {
            Add(match.Groups["v"].Value);
        }

        foreach (Match match in SrcSetRegex.Matches(cleaned))
        {
            foreach (var candidate in match.Groups["v"].Value.Split(',',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // srcset 每项是 "url 1x/480w" 形式，只取第一段。
                Add(candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);
            }
        }

        foreach (Match match in MetaRefreshRegex.Matches(cleaned))
        {
            Add(match.Groups["v"].Value);
        }

        foreach (Match match in MetaRefreshReverseRegex.Matches(cleaned))
        {
            Add(match.Groups["v"].Value);
        }

        return result;
    }
}

/// <summary>MDM F1 的 CLI / REST 入口（feature html-links）：抓取 URL 或解析给定 HTML。</summary>
public sealed class HtmlLinksService : IFeatureService
{
    private const int MaxHtmlBytes = 2 * 1024 * 1024;

    public string Name => "html-links";
    public string Description => L10n.T("从网页 HTML 抓取链接（href/src/meta refresh，解析相对地址）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var html = FeatureResult.String(args, "html");
            var baseUrl = FeatureResult.String(args, "base") ?? "";
            var url = FeatureResult.String(args, "url");
            if (string.IsNullOrWhiteSpace(html))
            {
                if (string.IsNullOrWhiteSpace(url) ||
                    !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    return FeatureResult.Fail(L10n.T("需要 html，或 http(s) 的 url"), "invalid_argument");
                }

                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Siphon/" +
                    typeof(HtmlLinksService).Assembly.GetName().Version);
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
                var buffer = new byte[MaxHtmlBytes];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                var charset = response.Content.Headers.ContentType?.CharSet;
                Encoding encoding;
                try
                {
                    encoding = string.IsNullOrWhiteSpace(charset)
                        ? Encoding.UTF8
                        : Encoding.GetEncoding(charset.Trim('"'));
                }
                catch
                {
                    encoding = Encoding.UTF8;
                }

                html = encoding.GetString(buffer, 0, total);
                baseUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
            }

            var links = HtmlLinkExtractor.Extract(html, baseUrl);
            var array = new JsonArray();
            foreach (var link in links)
            {
                array.Add(link);
            }

            return FeatureResult.Ok(node =>
            {
                node["count"] = links.Count;
                node["links"] = array;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
