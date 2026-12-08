using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Siphon.Core;

/// <summary>更新源中的一个可下载资产。</summary>
public sealed record UpdateAsset(
    string Name,
    string Url,
    string Sha256,
    long Size,
    string? Signature,
    string? PublicKey);

/// <summary>解析后的更新源（version / publishedAt / notes / assets[]）。</summary>
public sealed record UpdateFeed(
    string Version,
    string PublishedAt,
    string Notes,
    IReadOnlyList<UpdateAsset> Assets,
    string? PublicKey);

public sealed record UpdateCheckResult(
    string Current,
    string Latest,
    string Notes,
    JsonObject? Asset,
    bool Eligible,
    string? PageUrl = null,
    string Origin = "feed");

/// <summary>更新来源：GitHub Releases（默认）/ 自定义 JSON feed / 关闭。</summary>
public enum UpdateSource
{
    GitHub,
    Feed,
    Disabled
}

/// <summary>
/// 一次 GitHub Releases 查询的结果。Atom 兜底路径没有资产列表，所以
/// <see cref="AssetUrl"/> / <see cref="Sha256"/> 为空，只能打开发布页。
/// </summary>
public sealed record GitHubRelease(
    string Version,
    string Notes,
    string PageUrl,
    string? AssetUrl,
    string? Sha256,
    string? AssetName,
    bool FromAtom);

public sealed record UpdateInstallResult(
    string Status,
    string Path,
    string Script,
    string Sha256);

/// <summary>
/// C16/F9：Windows 自更新。
///
/// 安全策略沿用 macOS UpdateChecker：只接受 HTTPS 更新源（显式环境变量可放开本机
/// 回环用于离线自测），SHA-256 必须来自 feed 且长度正确；如果资产带 signature，
/// 必须用 SigningSupport.VerifyDetachedSignature 验证 RSA-SHA256，缺公钥直接失败。
/// 只有所有校验通过后才写 .cmd 自替换脚本，脚本等主进程退出后 move 覆盖并重启。
/// </summary>
public sealed class UpdateChecker
{
    private const string FeedConfigFile = "update-config.json";
    private const string HistoryFile = "updates.json";
    private const string LocalTestEnvironmentVariable = "SIPHON_UPDATE_ALLOW_LOCAL";
    private const string PublicKeyEnvironmentVariable = "SIPHON_UPDATE_PUBLIC_KEY";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly object HistoryGate = new();

    /// <summary>当前程序版本：优先入口程序集，其次本程序集。</summary>
    public static string CurrentVersion
    {
        get
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(UpdateChecker).Assembly;
            var version = assembly.GetName().Version;
            if (version is null)
            {
                return "0.0.0";
            }

            // 0.6.2.0 显示成 0.6.2，与 macOS 的版本字符串一致。
            return version.Revision > 0
                ? version.ToString()
                : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public string HistoryPath => Path.Combine(SiphonPaths.Root, HistoryFile);

    /// <summary>更新源：参数 > 环境变量 SIPHON_UPDATE_FEED > 配置文件。</summary>
    public string ResolveFeedUrl(string? explicitUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            return explicitUrl.Trim();
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("SIPHON_UPDATE_FEED");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment.Trim();
        }

        try
        {
            var path = Path.Combine(SiphonPaths.Root, FeedConfigFile);
            if (File.Exists(path))
            {
                var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                var configured = Value(node, "feedUrl");
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    return configured.Trim();
                }
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Warn($"[update] 读取更新源配置失败：{ex.Message}");
        }

        return "";
    }

    // ------------------------------------------------------------------
    // 更新来源（对齐 macOS UpdateChecker.SourceChoice）
    // ------------------------------------------------------------------

    private const string SourceConfigKey = "source";
    private const string RepoEnvironmentVariable = "SIPHON_UPDATE_REPO";

    /// <summary>默认仓库；可用 SIPHON_UPDATE_REPO 覆盖（对应 macOS Info.plist 的 SiphonUpdateRepo）。</summary>
    public static string GitHubRepo
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable(RepoEnvironmentVariable)?.Trim();
            return string.IsNullOrWhiteSpace(configured) ? "XINKEJU/Siphon" : configured;
        }
    }

    public static string GitHubReleaseApiUrl => $"https://api.github.com/repos/{GitHubRepo}/releases/latest";

    /// <summary>无配额的兜底源：REST 接口按 IP 限流 60 次/小时，403/429 时仍要能提示更新。</summary>
    public static string GitHubAtomUrl => $"https://github.com/{GitHubRepo}/releases.atom";

    /// <summary>
    /// 已配置的 feed 优先于默认 GitHub 源，这样老的更新源设置在默认源落地后仍然生效。
    /// 配置文件里显式的 <c>source</c> 优先级最高。
    /// </summary>
    public UpdateSource ResolveSource()
    {
        var configured = ReadConfigValue(SourceConfigKey);
        if (!string.IsNullOrWhiteSpace(configured) &&
            Enum.TryParse<UpdateSource>(configured.Trim(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return string.IsNullOrWhiteSpace(ResolveFeedUrl()) ? UpdateSource.GitHub : UpdateSource.Feed;
    }

    public void SetSource(UpdateSource source) => WriteConfigValue(SourceConfigKey, source.ToString().ToLowerInvariant());

    public void SetFeedUrl(string feedUrl) => WriteConfigValue("feedUrl", feedUrl?.Trim() ?? "");

    private static string? ReadConfigValue(string key)
    {
        try
        {
            var path = Path.Combine(SiphonPaths.Root, FeedConfigFile);
            if (!File.Exists(path))
            {
                return null;
            }

            return (JsonNode.Parse(File.ReadAllText(path)) as JsonObject) is { } node ? Value(node, key) : null;
        }
        catch (Exception ex)
        {
            SiphonLog.Warn($"[update] 读取更新配置失败：{ex.Message}");
            return null;
        }
    }

    private static void WriteConfigValue(string key, string value)
    {
        SiphonPaths.EnsureCreated();
        var path = Path.Combine(SiphonPaths.Root, FeedConfigFile);
        JsonObject node;
        try
        {
            node = (File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null) ?? new JsonObject();
        }
        catch
        {
            node = new JsonObject();
        }

        node[key] = value;
        var temp = path + ".tmp";
        File.WriteAllText(temp, node.ToJsonString(Json.Options), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>按当前来源检查更新；关闭时明确报错而不是静默返回。</summary>
    public async Task<UpdateCheckResult> CheckCurrentAsync(CancellationToken cancellationToken)
    {
        switch (ResolveSource())
        {
            case UpdateSource.Disabled:
                throw new InvalidOperationException("更新检查已关闭");
            case UpdateSource.Feed:
                var feed = ResolveFeedUrl();
                if (string.IsNullOrWhiteSpace(feed))
                {
                    throw new InvalidOperationException("未配置更新源（请在设置里填入 HTTPS 更新源 JSON）");
                }

                return await CheckAsync(feed, cancellationToken).ConfigureAwait(false);
            default:
                return await CheckGitHubAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// GitHub Releases：<c>GET /repos/{owner}/{repo}/releases/latest</c>。
    /// <c>latest</c> 本身已排除 draft/prerelease，资产里取首个 .exe（优先名字含 siphon），
    /// 完整性来自资产的 <c>digest</c> 字段；没有摘要的版本只能打开发布页。
    /// </summary>
    public async Task<UpdateCheckResult> CheckGitHubAsync(CancellationToken cancellationToken)
    {
        var release = await FetchLatestGitHubReleaseAsync(cancellationToken).ConfigureAwait(false);
        var eligible = IsNewer(release.Version, CurrentVersion)
                       && !string.IsNullOrWhiteSpace(release.AssetUrl)
                       && IsValidSha256(release.Sha256);
        var asset = eligible
            ? new JsonObject
            {
                ["name"] = release.AssetName ?? "Siphon.exe",
                ["url"] = release.AssetUrl,
                ["sha256"] = release.Sha256
            }
            : null;
        return new UpdateCheckResult(
            CurrentVersion,
            release.Version,
            release.Notes,
            asset,
            eligible,
            release.PageUrl,
            "github");
    }

    /// <summary>取最新发布：REST 失败（403/429/网络）时回落 Atom。</summary>
    public async Task<GitHubRelease> FetchLatestGitHubReleaseAsync(CancellationToken cancellationToken)
    {
        string? failure = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GitHubReleaseApiUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd($"Siphon/{CurrentVersion}");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is 403 or 429)
            {
                return await FetchGitHubAtomAsync(null, cancellationToken).ConfigureAwait(false);
            }

            if (status == 404)
            {
                throw new InvalidOperationException("GitHub 上还没有发布版本");
            }

            if (status is < 200 or > 299)
            {
                throw new InvalidOperationException($"GitHub 返回 HTTP {status}");
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseGitHubRelease(body)
                ?? throw new InvalidOperationException("GitHub 返回了无法识别的发布内容");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            failure = ex.Message;
        }

        return await FetchGitHubAtomAsync(failure, cancellationToken).ConfigureAwait(false);
    }

    private async Task<GitHubRelease> FetchGitHubAtomAsync(string? reason, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GitHubAtomUrl);
            request.Headers.UserAgent.ParseAdd($"Siphon/{CurrentVersion}");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    reason is null
                        ? $"检查更新失败：GitHub 返回 HTTP {(int)response.StatusCode}"
                        : $"检查更新失败：{reason}");
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseGitHubAtom(body, GitHubRepo)
                ?? throw new InvalidOperationException(reason is null
                    ? "GitHub 返回了无法识别的发布内容"
                    : $"检查更新失败：{reason}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException($"检查更新失败：{reason ?? ex.Message}");
        }
    }

    /// <summary>解析 <c>/releases/latest</c>；draft / prerelease 直接忽略。</summary>
    public static GitHubRelease? ParseGitHubRelease(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject node)
        {
            return null;
        }

        if (node["draft"] is JsonValue draft && draft.TryGetValue<bool>(out var isDraft) && isDraft)
        {
            return null;
        }

        if (node["prerelease"] is JsonValue pre && pre.TryGetValue<bool>(out var isPre) && isPre)
        {
            return null;
        }

        var tag = node["tag_name"]?.ToString()?.Trim() ?? "";
        var version = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        if (version.Length == 0)
        {
            return null;
        }

        var page = node["html_url"]?.ToString() ?? $"https://github.com/{GitHubRepo}/releases/tag/{tag}";
        var notes = node["body"]?.ToString() ?? "";

        string? assetName = null;
        string? assetUrl = null;
        string? sha256 = null;
        if (node["assets"] is JsonArray assets)
        {
            var exes = assets.OfType<JsonObject>()
                .Where(a => (a["name"]?.ToString() ?? "").EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var picked = exes.FirstOrDefault(a =>
                             (a["name"]?.ToString() ?? "").Contains("siphon", StringComparison.OrdinalIgnoreCase))
                         ?? exes.FirstOrDefault();
            if (picked is not null)
            {
                assetName = picked["name"]?.ToString();
                assetUrl = picked["browser_download_url"]?.ToString();
                sha256 = Sha256Digest(picked["digest"]?.ToString());
            }
        }

        return new GitHubRelease(version, notes, page, assetUrl, sha256, assetName, FromAtom: false);
    }

    /// <summary>
    /// 解析 <c>releases.atom</c>：只有 tag 与页面链接，没有资产列表，因此只提示版本、
    /// 安装改为打开发布页。
    /// </summary>
    public static GitHubRelease? ParseGitHubAtom(string xml, string repo)
    {
        const string marker = "/releases/tag/";
        var start = xml.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var rest = xml[(start + marker.Length)..];
        var length = 0;
        while (length < rest.Length && rest[length] is not ('"' or '\'' or '<' or '>'))
        {
            length++;
        }

        var tag = rest[..length].Trim();
        if (tag.Length == 0)
        {
            return null;
        }

        var version = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        if (version.Length == 0)
        {
            return null;
        }

        var page = $"https://github.com/{repo}/releases/tag/{tag}";
        return new GitHubRelease(version, "", page, null, null, null, FromAtom: true);
    }

    /// <summary><c>"sha256:abc…"</c> → <c>"abc…"</c>；其它算法或无效值一律 nil，避免无校验安装。</summary>
    public static string? Sha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var parts = digest.Split(':', 2);
        if (parts.Length != 2 || !string.Equals(parts[0].Trim(), "sha256", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var hex = parts[1].Trim().ToLowerInvariant();
        return IsValidSha256(hex) ? hex : null;
    }

    /// <summary>点分数字版本比较：非数字段按序数比较，缺失段按 0 处理。</summary>
    public static bool IsNewer(string candidate, string current)
    {
        var left = (candidate ?? "").Split('.');
        var right = (current ?? "").Split('.');
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var a = i < left.Length ? left[i] : "0";
            var b = i < right.Length ? right[i] : "0";
            if (int.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out var na) &&
                int.TryParse(b, NumberStyles.Integer, CultureInfo.InvariantCulture, out var nb))
            {
                if (na != nb)
                {
                    return na > nb;
                }
            }
            else if (!string.Equals(a, b, StringComparison.Ordinal))
            {
                return string.CompareOrdinal(a, b) > 0;
            }
        }

        return false;
    }

    public static bool IsValidSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim().ToLowerInvariant();
        return text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    /// <summary>
    /// 0.6.0：启动检查，6 小时内最多一次；任何失败都静默，只有真的发现更新才返回 true。
    /// 时间戳在请求前落盘，避免挂起的 feed 在每次启动时重试。
    /// </summary>
    public async Task<bool> CheckOnLaunchAsync(bool enabled, string? explicitFeed = null,
        CancellationToken cancellationToken = default)
    {
        if (!enabled)
        {
            return false;
        }

        var source = ResolveSource();
        if (source == UpdateSource.Disabled)
        {
            return false;
        }

        // 显式 feed 参数仍然优先（CLI 自测/企业部署）。
        if (string.IsNullOrWhiteSpace(explicitFeed) && source == UpdateSource.Feed &&
            string.IsNullOrWhiteSpace(ResolveFeedUrl()))
        {
            return false;
        }

        var stampPath = Path.Combine(SiphonPaths.Root, "update-last-check.txt");
        var now = DateTimeOffset.UtcNow;
        try
        {
            if (File.Exists(stampPath) &&
                DateTimeOffset.TryParse(File.ReadAllText(stampPath), out var last) &&
                now - last < TimeSpan.FromHours(6))
            {
                return false;
            }

            File.WriteAllText(stampPath, now.ToString("O"));
        }
        catch (Exception ex)
        {
            SiphonLog.Warn($"[update] 写入启动检查时间戳失败：{ex.Message}");
        }

        try
        {
            // 只有调用方显式传入的 feed 才绕过来源选择；配置文件里的 feedUrl 在
            // source=github 时不能被当作检查目标，否则残留设置会劫持默认源。
            var explicitUrl = string.IsNullOrWhiteSpace(explicitFeed) ? null : explicitFeed.Trim();
            var result = explicitUrl is not null
                ? await CheckAsync(explicitUrl, cancellationToken).ConfigureAwait(false)
                : await CheckCurrentAsync(cancellationToken).ConfigureAwait(false);
            return result.Eligible;
        }
        catch (Exception ex)
        {
            SiphonLog.Warn($"[update] 启动检查静默失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 0.6.0：feed 必须携带 Ed25519 签名（version\nsha256\nurl），公钥可由 feed / 资产
    /// 或 SIPHON_UPDATE_PUBLIC_KEY 提供。返回 false 表示拒绝更新，绝不放行。
    /// </summary>
    public static bool VerifyEd25519(string version, string sha256, string url,
        string? signatureBase64, string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64) || string.IsNullOrWhiteSpace(publicKey))
        {
            return false;
        }

        try
        {
            var keyBytes = DecodeKey(publicKey.Trim());
            if (keyBytes.Length != 32)
            {
                return false;
            }

            var message = Encoding.UTF8.GetBytes($"{version}\n{sha256}\n{url}");
            var signature = Convert.FromBase64String(signatureBase64.Trim());
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(keyBytes, 0));
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch (Exception ex)
        {
            SiphonLog.Warn($"[update] Ed25519 验签失败：{ex.Message}");
            return false;
        }
    }

    private static void VerifyFeedSignature(UpdateFeed feed, UpdateAsset asset)
    {
        var key = asset.PublicKey ?? feed.PublicKey ??
                  Environment.GetEnvironmentVariable(PublicKeyEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (!VerifyEd25519(feed.Version, asset.Sha256, asset.Url, asset.Signature, key))
        {
            throw new InvalidOperationException("更新源 Ed25519 签名校验失败，已拒绝更新");
        }
    }

    private static byte[] DecodeKey(string value)
    {
        if (value.Length == 64 && value.All(c => Uri.IsHexDigit(c)))
        {
            return Convert.FromHexString(value);
        }

        return Convert.FromBase64String(value);
    }

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// 更新源策略：HTTPS、无嵌入凭据、无环回/私网/链路本地地址。
    /// SIPHON_UPDATE_ALLOW_LOCAL=1 时只允许 http://127.0.0.1 与 https://localhost，供离线自测。
    /// </summary>
    public static Uri? TrustedUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var allowLocal = Environment.GetEnvironmentVariable(LocalTestEnvironmentVariable) == "1";
        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        if (scheme == "https")
        {
            var localHttpsTest = allowLocal && host == "localhost";
            if (!localHttpsTest && uri.Port != 443)
            {
                return null;
            }
        }
        else if (scheme == "http" && allowLocal && (host is "127.0.0.1" or "localhost"))
        {
            // 离线自测允许任意本机端口；正式更新仍只接受 443 的 HTTPS。
        }
        else
        {
            return null;
        }

        if (host.Length == 0 || host.EndsWith(".local", StringComparison.Ordinal) ||
            host == "localhost" || host == "::1" || host.StartsWith("fd", StringComparison.Ordinal) ||
            host.StartsWith("fe80", StringComparison.Ordinal))
        {
            // https://localhost 仅在离线自测模式放行。
            if (!(allowLocal && scheme == "https" && host == "localhost"))
            {
                return null;
            }
        }

        if (uri.HostNameType == UriHostNameType.IPv4)
        {
            var octets = host.Split('.');
            if (octets.Length == 4 && octets.All(o => int.TryParse(o, out _)))
            {
                var numbers = octets.Select(int.Parse).ToArray();
                if (numbers[0] is 0 or 10 or 127 ||
                    (numbers[0] == 169 && numbers[1] == 254) ||
                    (numbers[0] == 172 && numbers[1] is >= 16 and <= 31) ||
                    (numbers[0] == 192 && numbers[1] == 168) ||
                    (numbers[0] == 100 && numbers[1] is >= 64 and <= 127))
                {
                    if (!(allowLocal && scheme == "http" && host == "127.0.0.1"))
                    {
                        return null;
                    }
                }
            }
        }

        return uri;
    }

    public async Task<UpdateFeed> FetchFeedAsync(string feedUrl, CancellationToken cancellationToken)
    {
        var url = TrustedUrl(feedUrl)
            ?? throw new InvalidOperationException("更新源必须是可信 HTTPS 地址（不接受本地/内网地址与嵌入凭据）");
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"读取更新源失败：HTTP {(int)response.StatusCode}");
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var node = JsonNode.Parse(body) as JsonObject
            ?? throw new InvalidOperationException("更新源返回的不是 JSON 对象");
        return ParseFeed(node);
    }

    /// <summary>解析 feed；直接对象或 {"update":{...}} 包装都支持。</summary>
    public static UpdateFeed ParseFeed(JsonObject node)
    {
        var payload = node["update"] as JsonObject ?? node;
        var version = Value(payload, "version");
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException("更新源缺少 version");
        }

        var feedKey = Value(payload, "publicKey");
        var assets = new List<UpdateAsset>();
        if (payload["assets"] is JsonArray array)
        {
            foreach (var element in array)
            {
                if (element is not JsonObject asset)
                {
                    continue;
                }

                var name = Value(asset, "name");
                var url = Value(asset, "url");
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = TryFileName(url);
                }

                assets.Add(new UpdateAsset(
                    name,
                    url,
                    Value(asset, "sha256"),
                    long.TryParse(Value(asset, "size"), out var size) ? size : 0,
                    NullIfEmpty(Value(asset, "signature")),
                    NullIfEmpty(Value(asset, "publicKey"))));
            }
        }

        if (assets.Count == 0)
        {
            throw new InvalidOperationException("更新源缺少 assets[]");
        }

        return new UpdateFeed(
            version,
            Value(payload, "publishedAt"),
            Value(payload, "notes"),
            assets,
            NullIfEmpty(feedKey));
    }

    public async Task<UpdateCheckResult> CheckAsync(string feedUrl, CancellationToken cancellationToken)
    {
        var feed = await FetchFeedAsync(feedUrl, cancellationToken).ConfigureAwait(false);
        var asset = SelectAsset(feed, assetName: null, requireValidHash: true);
        if (asset is not null)
        {
            VerifyFeedSignature(feed, asset);
        }

        var eligible = IsNewer(feed.Version, CurrentVersion) && asset is not null;
        var assetNode = asset is null ? null : AssetNode(asset);
        return new UpdateCheckResult(CurrentVersion, feed.Version, feed.Notes, assetNode, eligible);
    }

    public async Task<UpdateInstallResult> InstallAsync(
        string feedUrl, string? assetName, bool dryRun, CancellationToken cancellationToken)
    {
        var feed = await FetchFeedAsync(feedUrl, cancellationToken).ConfigureAwait(false);
        var asset = SelectAsset(feed, assetName, requireValidHash: true)
            ?? throw new InvalidOperationException(
                IsNewer(feed.Version, CurrentVersion)
                    ? "更新源中没有可用的 HTTPS .exe 资产（或 SHA-256 无效）"
                    : $"当前版本 {CurrentVersion} 已是最新，如需强制安装请指定 assetName");

        VerifyFeedSignature(feed, asset);
        return await InstallAssetAsync(feed.Version, asset, dryRun, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 按当前来源安装：GitHub 发布由资产摘要授权，不要求 Ed25519 签名；
    /// 没有摘要的版本只给出发布页，绝不无校验替换。
    /// </summary>
    public async Task<UpdateInstallResult> InstallCurrentAsync(bool dryRun, CancellationToken cancellationToken)
    {
        if (ResolveSource() != UpdateSource.GitHub)
        {
            var feed = ResolveFeedUrl();
            if (string.IsNullOrWhiteSpace(feed))
            {
                throw new InvalidOperationException("未配置更新源（请在设置里填入 HTTPS 更新源 JSON）");
            }

            return await InstallAsync(feed, null, dryRun, cancellationToken).ConfigureAwait(false);
        }

        var release = await FetchLatestGitHubReleaseAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(release.AssetUrl) || !IsValidSha256(release.Sha256))
        {
            throw new InvalidOperationException(
                $"GitHub 版本 {release.Version} 未提供可校验的 .exe 资产，请打开 {release.PageUrl} 手动下载");
        }

        var asset = new UpdateAsset(
            release.AssetName ?? "Siphon.exe",
            release.AssetUrl!,
            release.Sha256!,
            0,
            null,
            null);
        return await InstallAssetAsync(release.Version, asset, dryRun, cancellationToken).ConfigureAwait(false);
    }

    private async Task<UpdateInstallResult> InstallAssetAsync(
        string version, UpdateAsset asset, bool dryRun, CancellationToken cancellationToken)
    {
        var assetUrl = TrustedUrl(asset.Url)
            ?? throw new InvalidOperationException("更新资产地址必须是可信 HTTPS 地址");
        if (!string.Equals(Path.GetExtension(asset.Name), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("更新资产必须是 .exe 文件（本实现按单文件自替换，不支持 zip 包）");
        }

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe) ||
            !string.Equals(Path.GetExtension(currentExe), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("无法确定当前可执行文件（Environment.ProcessPath 不可用），拒绝生成替换脚本");
        }

        currentExe = Path.GetFullPath(currentExe);
        SiphonPaths.EnsureCreated();
        var tempDir = Path.Combine(Path.GetTempPath(), "SiphonUpdate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var staged = Path.Combine(tempDir, Path.GetFileName(currentExe));
        string downloadedHash;
        long downloadedBytes;
        try
        {
            using (var response = await Http.GetAsync(assetUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                       .ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"下载更新失败：HTTP {(int)response.StatusCode}");
                }

                if (asset.Size > 0 && response.Content.Headers.ContentLength is { } declared &&
                    declared != asset.Size)
                {
                    throw new InvalidOperationException(
                        $"更新包大小不匹配：feed={asset.Size}，服务器={declared}");
                }

                using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var target = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, true);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 20];
                int read;
                long total = 0;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                           .ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    total += read;
                }

                downloadedHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                downloadedBytes = total;
            }
        }
        catch
        {
            TryDeleteDirectory(tempDir);
            throw;
        }

        if (!IsValidSha256(asset.Sha256) ||
            !string.Equals(downloadedHash, asset.Sha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
        {
            TryDeleteDirectory(tempDir);
            throw new InvalidOperationException("更新包 SHA-256 校验失败，已取消安装");
        }

        if (asset.Size > 0 && downloadedBytes != asset.Size)
        {
            TryDeleteDirectory(tempDir);
            throw new InvalidOperationException($"更新包字节数不匹配：feed={asset.Size}，实际={downloadedBytes}");
        }

        if (!string.IsNullOrWhiteSpace(asset.Signature))
        {
            var publicKey = asset.PublicKey ?? Environment.GetEnvironmentVariable(PublicKeyEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(publicKey))
            {
                TryDeleteDirectory(tempDir);
                throw new InvalidOperationException("更新资产带 signature 但缺少公钥（请在 feed/资产中提供 publicKey 或设置 SIPHON_UPDATE_PUBLIC_KEY）");
            }

            var signature = DecodeSignature(asset.Signature);
            var data = File.ReadAllBytes(staged);
            if (!SigningSupport.VerifyDetachedSignature(data, signature, publicKey))
            {
                TryDeleteDirectory(tempDir);
                throw new InvalidOperationException("更新资产 RSA-SHA256 签名验证失败，已取消安装");
            }
        }

        var backup = currentExe + ".bak";
        var script = Path.Combine(tempDir, "siphon-self-update.cmd");
        EnsureCmdSafe(staged, currentExe, backup, script);
        var scriptBody = BuildReplacementScript(Environment.ProcessId, staged, currentExe, backup);
        File.WriteAllText(script, scriptBody, new UTF8Encoding(false));

        var status = dryRun ? "dry-run" : "scheduled";
        var record = new UpdateRecord(
            Guid.NewGuid().ToString("N"),
            version,
            asset.Name,
            asset.Url,
            downloadedHash,
            downloadedBytes,
            DateTimeOffset.UtcNow.ToString("O"),
            currentExe,
            backup,
            staged,
            script,
            status);
        AppendHistory(record);

        if (!dryRun)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c start \"\" \"{script}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                SiphonLog.Info($"[update] 已启动自替换脚本 {script}（PID {Environment.ProcessId}）");
            }
            catch (Exception ex)
            {
                MarkHistory(record.Id, "script-launch-failed: " + ex.Message);
                throw new InvalidOperationException($"更新包已校验但无法启动替换脚本：{ex.Message}");
            }
        }
        else
        {
            SiphonLog.Info($"[update] dry-run：已生成替换脚本但未执行 {script}");
        }

        return new UpdateInstallResult(status, staged, script, downloadedHash);
    }

    public IReadOnlyList<UpdateRecord> ListHistory()
    {
        lock (HistoryGate)
        {
            if (!File.Exists(HistoryPath))
            {
                return Array.Empty<UpdateRecord>();
            }

            var result = new List<UpdateRecord>();
            try
            {
                if (JsonNode.Parse(File.ReadAllText(HistoryPath)) is JsonArray array)
                {
                    foreach (var element in array)
                    {
                        if (element is JsonObject node)
                        {
                            result.Add(RecordFromNode(node));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"读取更新历史失败：{ex.Message}");
            }

            return result;
        }
    }

    /// <summary>回滚：把最近一次记录的备份恢复到目标路径；备份不存在时明确报错。</summary>
    public UpdateRecord Rollback()
    {
        lock (HistoryGate)
        {
            var records = ListHistory()
                .Where(r => !string.Equals(r.Status, "rolled-back", StringComparison.Ordinal))
                .OrderByDescending(r => r.InstalledAt)
                .ToList();
            var record = records.FirstOrDefault(r => File.Exists(r.Backup))
                ?? throw new InvalidOperationException("没有可回滚的更新备份（.bak 不存在）");

            if (!File.Exists(record.Target))
            {
                throw new FileNotFoundException("当前可执行文件不存在，无法回滚", record.Target);
            }

            try
            {
                var rollbackCopy = record.Target + ".rollback";
                File.Copy(record.Backup, rollbackCopy, overwrite: true);
                File.Move(rollbackCopy, record.Target, overwrite: true);
                MarkHistory(record.Id, "rolled-back");
                SiphonLog.Info($"[update] 已从 {record.Backup} 回滚 {record.Target}");
                return record with { Status = "rolled-back" };
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
            {
                // Windows 上正在运行的 exe 无法被覆盖：生成等待退出的回滚脚本并启动。
                var tempDir = Path.Combine(Path.GetTempPath(), "SiphonRollback-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                var script = Path.Combine(tempDir, "siphon-rollback.cmd");
                EnsureCmdSafe(record.Backup, record.Target, script);
                File.WriteAllText(script,
                    BuildRollbackScript(Environment.ProcessId, record.Backup, record.Target),
                    new UTF8Encoding(false));
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c start \"\" \"{script}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                MarkHistory(record.Id, "rollback-scheduled:" + script);
                SiphonLog.Info($"[update] 直接回滚受阻（{ex.Message}），已启动回滚脚本 {script}");
                return record with { Status = "rollback-scheduled" };
            }
        }
    }

    // MARK: - helpers

    private static UpdateAsset? SelectAsset(UpdateFeed feed, string? assetName, bool requireValidHash)
    {
        var candidates = feed.Assets.Where(a =>
            !string.IsNullOrWhiteSpace(a.Url) &&
            TrustedUrl(a.Url) is not null &&
            (!requireValidHash || IsValidSha256(a.Sha256))).ToList();

        if (!string.IsNullOrWhiteSpace(assetName))
        {
            return candidates.FirstOrDefault(a =>
                string.Equals(a.Name, assetName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(TryFileName(a.Url), assetName, StringComparison.OrdinalIgnoreCase));
        }

        return candidates.FirstOrDefault();
    }

    private static JsonObject AssetNode(UpdateAsset asset) => new()
    {
        ["name"] = asset.Name,
        ["url"] = asset.Url,
        ["sha256"] = asset.Sha256,
        ["size"] = asset.Size,
        ["signature"] = asset.Signature ?? ""
    };

    private static byte[] DecodeSignature(string text)
    {
        var value = text.Trim();
        if (IsValidSha256(value))
        {
            return Convert.FromHexString(value);
        }

        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("更新资产 signature 既不是 Base64 也不是 64 位十六进制", ex);
        }
    }

    private static string BuildReplacementScript(int pid, string staged, string target, string backup)
    {
        return new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("setlocal EnableExtensions")
            .AppendLine($"set \"SPID={pid}\"")
            .AppendLine($"set \"STAGED={staged}\"")
            .AppendLine($"set \"TARGET={target}\"")
            .AppendLine($"set \"BACKUP={backup}\"")
            .AppendLine(":wait")
            .AppendLine("tasklist /FI \"PID eq %SPID%\" /NH 2>NUL | find \"%SPID%\" >NUL")
            .AppendLine("if not errorlevel 1 (")
            .AppendLine("  ping -n 2 127.0.0.1 >NUL")
            .AppendLine("  goto wait")
            .AppendLine(")")
            .AppendLine("if not exist \"%STAGED%\" goto fail")
            .AppendLine("if exist \"%TARGET%\" (")
            .AppendLine("  if not exist \"%BACKUP%\" copy /Y \"%TARGET%\" \"%BACKUP%\" >NUL")
            .AppendLine(")")
            .AppendLine("move /Y \"%STAGED%\" \"%TARGET%\" >NUL")
            .AppendLine("if errorlevel 1 goto fail")
            .AppendLine("start \"\" \"%TARGET%\"")
            .AppendLine("exit /b 0")
            .AppendLine(":fail")
            .AppendLine("if exist \"%BACKUP%\" move /Y \"%BACKUP%\" \"%TARGET%\" >NUL")
            .AppendLine("exit /b 1")
            .ToString();
    }

    private static string BuildRollbackScript(int pid, string backup, string target)
    {
        return new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("setlocal EnableExtensions")
            .AppendLine($"set \"SPID={pid}\"")
            .AppendLine($"set \"BACKUP={backup}\"")
            .AppendLine($"set \"TARGET={target}\"")
            .AppendLine(":wait")
            .AppendLine("tasklist /FI \"PID eq %SPID%\" /NH 2>NUL | find \"%SPID%\" >NUL")
            .AppendLine("if not errorlevel 1 (")
            .AppendLine("  ping -n 2 127.0.0.1 >NUL")
            .AppendLine("  goto wait")
            .AppendLine(")")
            .AppendLine("if not exist \"%BACKUP%\" exit /b 1")
            .AppendLine("move /Y \"%BACKUP%\" \"%TARGET%\" >NUL")
            .AppendLine("if errorlevel 1 exit /b 1")
            .AppendLine("start \"\" \"%TARGET%\"")
            .AppendLine("exit /b 0")
            .ToString();
    }

    /// <summary>cmd 会把 % 与 & 等字符当作语法，含这些字符的路径一律拒绝生成脚本。</summary>
    private static void EnsureCmdSafe(params string[] paths)
    {
        const string forbidden = "\"%&|<>()^!";
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(forbidden.ToCharArray()) >= 0)
            {
                throw new InvalidOperationException($"路径含 cmd 脚本不支持的字符，已拒绝生成自替换脚本：{path}");
            }
        }
    }

    private void AppendHistory(UpdateRecord record)
    {
        lock (HistoryGate)
        {
            SiphonPaths.EnsureCreated();
            var array = new JsonArray();
            if (File.Exists(HistoryPath))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(HistoryPath)) is JsonArray existing)
                    {
                        foreach (var element in existing)
                        {
                            array.Add(element?.DeepClone());
                        }
                    }
                }
                catch
                {
                    // 历史损坏时从空数组重建，不覆盖正在使用的可执行文件。
                }
            }

            array.Add(RecordNode(record));
            var temp = HistoryPath + ".tmp";
            File.WriteAllText(temp, array.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, HistoryPath, overwrite: true);
            LocalAuthToken.RestrictToCurrentUser(HistoryPath);
        }
    }

    private void MarkHistory(string id, string status)
    {
        lock (HistoryGate)
        {
            if (!File.Exists(HistoryPath))
            {
                return;
            }

            var array = new JsonArray();
            if (JsonNode.Parse(File.ReadAllText(HistoryPath)) is JsonArray existing)
            {
                foreach (var element in existing)
                {
                    array.Add(element?.DeepClone());
                }
            }

            foreach (var element in array)
            {
                if (element is JsonObject node && Value(node, "id") == id)
                {
                    node["status"] = status;
                }
            }

            var temp = HistoryPath + ".tmp";
            File.WriteAllText(temp, array.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, HistoryPath, overwrite: true);
            LocalAuthToken.RestrictToCurrentUser(HistoryPath);
        }
    }

    private static JsonObject RecordNode(UpdateRecord record) => new()
    {
        ["id"] = record.Id,
        ["version"] = record.Version,
        ["asset"] = record.Asset,
        ["url"] = record.Url,
        ["sha256"] = record.Sha256,
        ["size"] = record.Size,
        ["installedAt"] = record.InstalledAt,
        ["target"] = record.Target,
        ["backup"] = record.Backup,
        ["staged"] = record.Staged,
        ["script"] = record.Script,
        ["status"] = record.Status
    };

    private static UpdateRecord RecordFromNode(JsonObject node) => new(
        Value(node, "id"),
        Value(node, "version"),
        Value(node, "asset"),
        Value(node, "url"),
        Value(node, "sha256"),
        long.TryParse(Value(node, "size"), out var size) ? size : 0,
        Value(node, "installedAt"),
        Value(node, "target"),
        Value(node, "backup"),
        Value(node, "staged"),
        Value(node, "script"),
        Value(node, "status"));

    private static string Value(JsonObject? node, string key)
    {
        if (node is null || !node.TryGetPropertyValue(key, out var value) || value is null)
        {
            return "";
        }

        return value is JsonValue ? value.ToString() : "";
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string TryFileName(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Path.GetFileName(uri.LocalPath) : "";

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* 清理失败不影响错误传播 */ }
    }
}

/// <summary>一次更新操作的持久化记录，供 update-status list / rollback 使用。</summary>
public sealed record UpdateRecord(
    string Id,
    string Version,
    string Asset,
    string Url,
    string Sha256,
    long Size,
    string InstalledAt,
    string Target,
    string Backup,
    string Staged,
    string Script,
    string Status);

// MARK: - IFeatureService 服务

public sealed class UpdateCheckService : IFeatureService
{
    public string Name => "update-check";
    public string Description => "按当前来源（GitHub Releases / 自定义 feed / 关闭）检查更新";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var checker = new UpdateChecker();
            var explicitUrl = (FeatureResult.String(args, "feedUrl") ?? "").Trim();
            var result = explicitUrl.Length > 0
                ? await checker.CheckAsync(explicitUrl, cancellationToken).ConfigureAwait(false)
                : await checker.CheckCurrentAsync(cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["current"] = result.Current;
                node["latest"] = result.Latest;
                node["notes"] = result.Notes;
                node["asset"] = result.Asset;
                node["eligible"] = result.Eligible;
                node["pageUrl"] = result.PageUrl;
                node["origin"] = result.Origin;
                node["source"] = checker.ResolveSource().ToString().ToLowerInvariant();
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

/// <summary>读取/写入更新来源，对应 macOS 关于页的「更新来源」选择器。</summary>
public sealed class UpdateSourceService : IFeatureService
{
    public string Name => "update-source";
    public string Description => "读取或设置更新来源（github / feed / disabled）与自定义 feed URL";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var checker = new UpdateChecker();
            var requested = FeatureResult.String(args, "source");
            if (!string.IsNullOrWhiteSpace(requested))
            {
                if (!Enum.TryParse<UpdateSource>(requested.Trim(), ignoreCase: true, out var source))
                {
                    return Task.FromResult(FeatureResult.Fail($"未知的更新来源：{requested}（支持 github / feed / disabled）"));
                }

                checker.SetSource(source);
            }

            var feedUrl = FeatureResult.String(args, "feedUrl");
            if (!string.IsNullOrWhiteSpace(feedUrl))
            {
                checker.SetFeedUrl(feedUrl);
            }

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["source"] = checker.ResolveSource().ToString().ToLowerInvariant();
                node["feedUrl"] = checker.ResolveFeedUrl();
                node["repo"] = UpdateChecker.GitHubRepo;
                node["releaseApi"] = UpdateChecker.GitHubReleaseApiUrl;
                node["atomFeed"] = UpdateChecker.GitHubAtomUrl;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

/// <summary>
/// 离线自测：解析 GitHub <c>releases/latest</c> JSON 或 <c>releases.atom</c>，
/// 用来核对字段提取（draft/prerelease 跳过、digest 前缀、Atom 兜底）而不必打网络。
/// </summary>
public sealed class UpdateParseReleaseService : IFeatureService
{
    public string Name => "update-parse-release";
    public string Description => "解析 GitHub release JSON 或 releases.atom（离线自测）";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var json = FeatureResult.String(args, "json");
        var atom = FeatureResult.String(args, "atom");
        GitHubRelease? release;
        if (!string.IsNullOrWhiteSpace(json))
        {
            release = UpdateChecker.ParseGitHubRelease(json);
        }
        else if (!string.IsNullOrWhiteSpace(atom))
        {
            release = UpdateChecker.ParseGitHubAtom(atom, UpdateChecker.GitHubRepo);
        }
        else
        {
            return Task.FromResult(FeatureResult.Fail("请传 json 或 atom"));
        }

        if (release is null)
        {
            return Task.FromResult(FeatureResult.Fail("无法解析（draft/prerelease、缺 tag 或格式不符）"));
        }

        return Task.FromResult(FeatureResult.Ok(node =>
        {
            node["version"] = release.Version;
            node["pageUrl"] = release.PageUrl;
            node["notes"] = release.Notes;
            node["assetName"] = release.AssetName;
            node["assetUrl"] = release.AssetUrl;
            node["sha256"] = release.Sha256;
            node["fromAtom"] = release.FromAtom;
        }));
    }
}

public sealed class UpdateInstallService : IFeatureService
{
    public string Name => "update-install";
    public string Description => "下载并校验更新资产，生成 Windows 自替换脚本（dryRun 只生成不执行）";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var checker = new UpdateChecker();
            var explicitUrl = (FeatureResult.String(args, "feedUrl") ?? "").Trim();
            var assetName = NullIfEmpty(FeatureResult.String(args, "assetName"));
            var dryRun = FeatureResult.Bool(args, "dryRun");
            var result = explicitUrl.Length == 0 && assetName is null
                ? await checker.InstallCurrentAsync(dryRun, cancellationToken).ConfigureAwait(false)
                : await checker.InstallAsync(
                    explicitUrl.Length == 0 ? checker.ResolveFeedUrl() : explicitUrl,
                    assetName,
                    dryRun,
                    cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["status"] = result.Status;
                node["path"] = result.Path;
                node["script"] = result.Script;
                node["sha256"] = result.Sha256;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public sealed class UpdateStatusService : IFeatureService
{
    public string Name => "update-status";
    public string Description => "列出更新记录（action=list）或从 .bak 回滚最近一次更新（action=rollback）";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var action = FeatureResult.String(args, "action", "list").ToLowerInvariant();
            var checker = new UpdateChecker();

            if (action == "rollback")
            {
                var rolled = checker.Rollback();
                return Task.FromResult(FeatureResult.Ok(node =>
                {
                    node["action"] = "rollback";
                    node["rolledBack"] = rolled.Id;
                    node["version"] = rolled.Version;
                    node["status"] = rolled.Status;
                    node["updates"] = BuildUpdates(checker.ListHistory());
                }));
            }

            if (action != "list")
            {
                return Task.FromResult(FeatureResult.Fail("action 必须是 list 或 rollback"));
            }

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["action"] = "list";
                node["updates"] = BuildUpdates(checker.ListHistory());
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }

    private static JsonArray BuildUpdates(IReadOnlyList<UpdateRecord> records)
    {
        var updates = new JsonArray();
        foreach (var record in records)
        {
            updates.Add(new JsonObject
            {
                ["id"] = record.Id,
                ["version"] = record.Version,
                ["asset"] = record.Asset,
                ["sha256"] = record.Sha256,
                ["size"] = record.Size,
                ["installedAt"] = record.InstalledAt,
                ["target"] = record.Target,
                ["backup"] = record.Backup,
                ["script"] = record.Script,
                ["status"] = record.Status
            });
        }

        return updates;
    }
}

/// <summary>0.6.0：对 feed 的 version/sha256/url 三元组做 Ed25519 验签自测。</summary>
public sealed class UpdateVerifySignatureService : IFeatureService
{
    public string Name => "update-verify-signature";
    public string Description => "验证更新源 Ed25519 签名（version\\nsha256\\nurl）";

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken = default)
    {
        var version = FeatureResult.String(args, "version");
        var sha256 = FeatureResult.String(args, "sha256");
        var url = FeatureResult.String(args, "url");
        var signature = FeatureResult.String(args, "signature");
        var publicKey = FeatureResult.String(args, "publicKey");
        var ok = UpdateChecker.VerifyEd25519(version, sha256, url, signature, publicKey);
        return Task.FromResult(FeatureResult.Ok(node => node["verified"] = ok));
    }
}
