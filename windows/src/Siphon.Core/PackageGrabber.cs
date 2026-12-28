using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// F2/F3/F4 — 包式抓取：把一个「远程目录」折叠成扁平文件清单，供批量勾选入队。
/// 覆盖三种来源：Hugging Face 仓库树（含 SHA-256）、GitHub release 资产、
/// HTTP「Index of」目录页与 FTP 目录（经系统 curl 列目录）。
/// 上限与 macOS 对齐：默认 10000 条；超过即截断并在标题注明。
/// </summary>
public sealed record PackageEntry(string Url, string Path, long Size, string? Sha256);

public sealed record PackageListing(string Kind, string Title, IReadOnlyList<PackageEntry> Entries, bool Truncated);

public static class PackageGrabber
{
    public const int MaxEntries = 10_000;

    private static readonly Lazy<HttpClient> Http = new(() =>
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        });
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(SiteFetch.UserAgent);
        return client;
    });

    // ------------------------------------------------------------------
    // F3 — Hugging Face
    // ------------------------------------------------------------------

    /// <summary>
    /// 列出 HF 仓库（或数据集）的文件树。repo 支持两种写法：
    /// <c>org/name</c> 与 <c>models/org/name</c> / <c>datasets/org/name</c>。
    /// include 为可选通配（如 <c>*.safetensors</c>），分号分隔多个。
    /// </summary>
    public static async Task<PackageListing> ListHuggingFaceAsync(string repo, string? revision = null,
        string? include = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repo))
        {
            throw new ArgumentException(L10n.T("repo 不能为空"), nameof(repo));
        }

        var repoType = "models";
        var trimmed = repo.Trim().Trim('/');
        if (trimmed.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed["models/".Length..];
        }
        else if (trimmed.StartsWith("datasets/", StringComparison.OrdinalIgnoreCase))
        {
            repoType = "datasets";
            trimmed = trimmed["datasets/".Length..];
        }

        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new ArgumentException(L10n.T("Hugging Face 仓库需要 org/name 两段"), nameof(repo));
        }

        var clean = string.Join('/', parts.Take(2));
        var rev = string.IsNullOrWhiteSpace(revision) ? "main" : revision.Trim();

        // LFS 请求会 302，元数据 API 无此问题；recursive 一次给全树。
        // org 与 name 分段转义——整段转义会把斜杠变 %2F，API 直接 400。
        var escaped = string.Join('/', clean.Split('/').Select(segment => Uri.EscapeDataString(segment)));
        var apiUrl = $"https://huggingface.co/api/{repoType}/{escaped}" +
                     $"/tree/{Uri.EscapeDataString(rev)}?recursive=true";
        using var response = await Http.Value.GetAsync(apiUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var detail = body.Length > 200 ? body[..200] + "…" : body.Trim();
            throw new InvalidOperationException(
                L10n.T("Hugging Face API 返回 HTTP {0}：{1}", (int)response.StatusCode, detail));
        }

        var array = JsonNode.Parse(body) as JsonArray
            ?? throw new InvalidOperationException(L10n.T("Hugging Face：响应不是文件数组"));

        var patterns = SplitPatterns(include);
        var entries = new List<PackageEntry>();
        var truncated = false;
        foreach (var node in array)
        {
            if (node is not JsonObject item || !string.Equals(item["type"]?.ToString(), "file", StringComparison.Ordinal))
            {
                continue;
            }

            var path = item["path"]?.ToString();
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (!MatchPatterns(path, patterns))
            {
                continue;
            }

            var size = long.TryParse(item["size"]?.ToString(), out var s) ? s : 0;
            var sha = item["lfs"] is JsonObject lfs ? NormalizeSha(lfs["oid"]?.ToString()) : null;
            var url = $"https://huggingface.co/{repoType}/{clean}/resolve/{Uri.EscapeDataString(rev)}/" +
                      string.Join("/", path.Split('/').Select(segment => Uri.EscapeDataString(segment)));
            entries.Add(new PackageEntry(url, path, size, sha));
            if (entries.Count >= MaxEntries)
            {
                truncated = true;
                break;
            }
        }

        if (entries.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("Hugging Face：仓库内没有匹配的文件"));
        }

        return new PackageListing("huggingface", $"HF {clean}@{rev}", entries, truncated);
    }

    // ------------------------------------------------------------------
    // F4 — GitHub release
    // ------------------------------------------------------------------

    /// <summary>
    /// 列出 GitHub release 资产。tag 缺省取 latest；令牌从环境变量
    /// SIPHON_GITHUB_TOKEN 或 GITHUB_TOKEN 读取（匿名 60 次/小时）。
    /// </summary>
    public static async Task<PackageListing> ListGitHubReleaseAsync(string repo, string? tag = null,
        string? include = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repo))
        {
            throw new ArgumentException(L10n.T("repo 不能为空"), nameof(repo));
        }

        var parts = repo.Trim().Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new ArgumentException(L10n.T("GitHub 仓库需要 owner/name 两段"), nameof(repo));
        }

        var clean = string.Join('/', parts.Take(2));
        var endpoint = string.IsNullOrWhiteSpace(tag)
            ? $"https://api.github.com/repos/{clean}/releases/latest"
            : $"https://api.github.com/repos/{clean}/releases/tags/{Uri.EscapeDataString(tag.Trim())}";

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        var token = Environment.GetEnvironmentVariable("SIPHON_GITHUB_TOKEN")
                    ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token.Trim()}");
        }

        using var response = await Http.Value.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var hint = (int)response.StatusCode == 403
                ? L10n.T("（匿名配额可能已用完，可设置 SIPHON_GITHUB_TOKEN）")
                : "";
            throw new InvalidOperationException(
                L10n.T("GitHub API 返回 HTTP {0}{1}", (int)response.StatusCode, hint));
        }

        var release = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))
            as JsonObject ?? throw new InvalidOperationException(L10n.T("GitHub：响应不是 JSON 对象"));
        var releaseName = release["name"]?.ToString()
            ?? release["tag_name"]?.ToString()
            ?? clean;
        var assets = release["assets"] as JsonArray;
        if (assets is null || assets.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("GitHub：release「{0}」没有附件资产", releaseName));
        }

        var patterns = SplitPatterns(include);
        var entries = new List<PackageEntry>();
        var truncated = false;
        foreach (var asset in assets)
        {
            if (asset is not JsonObject obj)
            {
                continue;
            }

            var name = obj["name"]?.ToString();
            var url = obj["browser_download_url"]?.ToString();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url) || !MatchPatterns(name, patterns))
            {
                continue;
            }

            // digest 形如 "sha256:abc..."（2024+ API）。
            var digest = obj["digest"]?.ToString();
            var sha = digest?.Contains(':') == true ? digest[(digest.IndexOf(':') + 1)..] : null;
            entries.Add(new PackageEntry(url, name,
                long.TryParse(obj["size"]?.ToString(), out var s) ? s : 0, NormalizeSha(sha)));
            if (entries.Count >= MaxEntries)
            {
                truncated = true;
                break;
            }
        }

        if (entries.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("GitHub：release「{0}」没有匹配的资产", releaseName));
        }

        return new PackageListing("github-release", $"GitHub {clean} {releaseName}", entries, truncated);
    }

    // ------------------------------------------------------------------
    // F2 — HTTP「Index of」目录 / FTP 目录
    // ------------------------------------------------------------------

    /// <summary>
    /// 递归列出 HTTP 目录页（自动生成目录或 nginx autoindex）：BFS，深度 ≤ 3。
    /// 只跟同主机下的相对/同源子目录，防跑偏到整个互联网。
    /// </summary>
    public static async Task<PackageListing> ListIndexAsync(string url, string? include = null,
        int maxDepth = 3, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var root)
            || root.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException(L10n.T("需要 http/https 目录地址"), nameof(url));
        }

        var patterns = SplitPatterns(include);
        var entries = new List<PackageEntry>();
        var truncated = false;
        var queue = new Queue<(Uri Uri, string Prefix, int Depth)>();
        queue.Enqueue((root, "", 0));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.AbsoluteUri };

        while (queue.Count > 0 && entries.Count < MaxEntries)
        {
            var (current, prefix, depth) = queue.Dequeue();
            var html = await Http.Value.GetStringAsync(current, cancellationToken).ConfigureAwait(false);
            foreach (var link in HtmlLinkExtractor.Extract(html, current.AbsoluteUri))
            {
                if (!Uri.TryCreate(link, UriKind.Absolute, out var resolved)
                    || !resolved.Host.Equals(root.Host, StringComparison.OrdinalIgnoreCase)
                    || resolved.Scheme is not ("http" or "https"))
                {
                    continue;
                }

                // 相对「当前目录」的直接子项（../ 与跨层链接跳过，跨层交给递归队列）。
                var currentPath = current.AbsolutePath.TrimEnd('/');
                if (resolved.AbsolutePath.Length <= currentPath.Length
                    || !resolved.AbsolutePath.StartsWith(currentPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = Uri.UnescapeDataString(resolved.AbsolutePath[(currentPath.Length + 1)..]).TrimEnd('/');
                if (string.IsNullOrEmpty(name) || name.Contains('/', StringComparison.Ordinal))
                {
                    continue;
                }

                var isDirectory = link.EndsWith('/') || string.IsNullOrEmpty(Path.GetExtension(name));
                if (isDirectory)
                {
                    if (depth < maxDepth - 1 && seen.Add(resolved.AbsoluteUri))
                    {
                        queue.Enqueue((resolved, prefix.Length == 0 ? name + "/" : prefix + name + "/", depth + 1));
                    }

                    continue;
                }

                if (!MatchPatterns(name, patterns))
                {
                    continue;
                }

                entries.Add(new PackageEntry(resolved.AbsoluteUri, prefix + name, 0, null));
                if (entries.Count >= MaxEntries)
                {
                    truncated = true;
                    break;
                }
            }
        }

        if (entries.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("目录页没有匹配的文件链接"));
        }

        return new PackageListing("index", root.Host + root.AbsolutePath, entries, truncated);
    }

    /// <summary>FTP/FTPS 目录：经系统 curl 发 LIST；子目录按深度 ≤ 2 递归。</summary>
    public static async Task<PackageListing> ListFtpAsync(string url, string? include = null,
        int maxDepth = 2, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var root)
            || root.Scheme is not ("ftp" or "ftps"))
        {
            throw new ArgumentException(L10n.T("需要 ftp/ftps 目录地址"), nameof(url));
        }

        var curl = SystemCurlEngine.ResolveCurlPath();
        var patterns = SplitPatterns(include);
        var entries = new List<PackageEntry>();
        var truncated = false;
        var queue = new Queue<(Uri Uri, string Prefix, int Depth)>();
        queue.Enqueue((root, "", 0));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CleanDirUri(root) };

        while (queue.Count > 0 && entries.Count < MaxEntries)
        {
            var (current, prefix, depth) = queue.Dequeue();
            var listing = await CurlListAsync(curl, CleanDirUri(current), cancellationToken).ConfigureAwait(false);
            foreach (var line in listing.Split('\n'))
            {
                var (name, isDirectory, size) = ParseFtpListLine(line);
                if (string.IsNullOrEmpty(name) || name is "." or "..")
                {
                    continue;
                }

                if (isDirectory)
                {
                    if (depth < maxDepth - 1)
                    {
                        var child = new Uri(CleanDirUri(current) + Uri.EscapeDataString(name) + "/");
                        if (seen.Add(CleanDirUri(child)))
                        {
                            queue.Enqueue((child, prefix + name + "/", depth + 1));
                        }
                    }

                    continue;
                }

                if (!MatchPatterns(name, patterns))
                {
                    continue;
                }

                var fileUrl = CleanDirUri(current) + Uri.EscapeDataString(name);
                entries.Add(new PackageEntry(fileUrl, prefix + name, size, null));
                if (entries.Count >= MaxEntries)
                {
                    truncated = true;
                    break;
                }
            }
        }

        if (entries.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("FTP 目录为空或 LIST 失败"));
        }

        return new PackageListing("ftp", root.Host + root.AbsolutePath, entries, truncated);
    }

    // ------------------------------------------------------------------
    // 内部工具
    // ------------------------------------------------------------------

    private static async Task<string> CurlListAsync(string curl, string directoryUri, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = curl,
            Arguments = $"-s --connect-timeout 10 \"{directoryUri}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(L10n.T("无法启动 curl.exe"));
        var stdout = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException(L10n.T("curl LIST 退出码 {0}：{1}", process.ExitCode, stderr.Trim()));
        }

        return stdout;
    }

    private static string CleanDirUri(Uri uri) => uri.AbsoluteUri.EndsWith('/')
        ? uri.AbsoluteUri
        : uri.AbsoluteUri + "/";

    /// <summary>解析 UNIX 风格 LIST 行与常见变体（含 Windows FTP 的 DOS 风格）。</summary>
    private static (string Name, bool IsDirectory, long Size) ParseFtpListLine(string line)
    {
        var trimmed = line.TrimEnd('\r');
        if (trimmed.Length == 0)
        {
            return ("", false, 0);
        }

        // DOS 风格：12-25-03  12:00AM       <DIR>          name 或 12-25-03  12:00AM       12345 name
        var dos = Regex.Match(trimmed, @"^(?<date>[\d-]+\s+[\d:]+[AP]M)\s+(?<dir><DIR>|[\d]+)\s+(?<name>.+)$",
            RegexOptions.IgnoreCase);
        if (dos.Success)
        {
            var isDir = dos.Groups["dir"].Value.Equals("<DIR>", StringComparison.OrdinalIgnoreCase);
            return (dos.Groups["name"].Value.Trim(), isDir,
                long.TryParse(dos.Groups["dir"].Value, out var ds) ? ds : 0);
        }

        // UNIX 风格：-rw-r--r-- 1 user group 12345 Dec 25 12:00 name
        var unix = Regex.Match(trimmed,
            @"^(?<perm>[\-dlbcps][rwxstST\-]{9})\s+\d+\s+\S+\s+\S+\s+(?<size>\d+)\s+\S+\s+\d+\s+[\d:]+\s+(?<name>.+)$");
        if (unix.Success)
        {
            return (unix.Groups["name"].Value.Trim(),
                unix.Groups["perm"].Value.StartsWith('d'),
                long.TryParse(unix.Groups["size"].Value, out var us) ? us : 0);
        }

        return ("", false, 0);
    }

    private static string[] SplitPatterns(string? include)
        => string.IsNullOrWhiteSpace(include)
            ? []
            : include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool MatchPatterns(string name, string[] patterns)
    {
        if (patterns.Length == 0)
        {
            return true;
        }

        foreach (var pattern in patterns)
        {
            if (Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", "?") + "$",
                    RegexOptions.IgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeSha(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? null : hash.Trim().ToLowerInvariant();
}

/// <summary>包抓取 feature（CLI / REST）：package-grab action=hf-list|gh-release|index-list|ftp-list。</summary>
public sealed class PackageGrabService : IFeatureService
{
    public string Name => "package-grab";
    public string Description => L10n.T("包式抓取清单：Hugging Face 仓库 / GitHub release / Index-of 目录 / FTP 目录 → 文件清单（含大小与 SHA-256）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "hf-list");
        var include = args.TryGetPropertyValue("include", out var incNode) ? incNode?.ToString() : null;
        try
        {
            PackageListing listing = action switch
            {
                "hf-list" => await PackageGrabber.ListHuggingFaceAsync(
                    FeatureResult.String(args, "repo"),
                    args.TryGetPropertyValue("revision", out var revNode) ? revNode?.ToString() : null,
                    include, cancellationToken).ConfigureAwait(false),
                "gh-release" => await PackageGrabber.ListGitHubReleaseAsync(
                    FeatureResult.String(args, "repo"),
                    args.TryGetPropertyValue("tag", out var tagNode) ? tagNode?.ToString() : null,
                    include, cancellationToken).ConfigureAwait(false),
                "index-list" => await PackageGrabber.ListIndexAsync(
                    FeatureResult.String(args, "url"), include,
                    FeatureResult.Int(args, "maxDepth", 3), cancellationToken).ConfigureAwait(false),
                "ftp-list" => await PackageGrabber.ListFtpAsync(
                    FeatureResult.String(args, "url"), include,
                    FeatureResult.Int(args, "maxDepth", 2), cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentException(L10n.T("未知 action：{0}（hf-list / gh-release / index-list / ftp-list）", action))
            };

            var array = new JsonArray();
            foreach (var entry in listing.Entries)
            {
                array.Add(new JsonObject
                {
                    ["path"] = entry.Path,
                    ["url"] = entry.Url,
                    ["size"] = entry.Size,
                    ["sha256"] = entry.Sha256
                });
            }

            return FeatureResult.Ok(node =>
            {
                node["kind"] = listing.Kind;
                node["title"] = listing.Title;
                node["count"] = listing.Entries.Count;
                node["truncated"] = listing.Truncated;
                node["entries"] = array;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
