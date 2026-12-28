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


/// <summary>
/// C16/F9：Windows 自更新。
///
/// 安全策略沿用 macOS UpdateChecker：只接受 HTTPS 更新源（显式环境变量可放开本机
/// 回环用于离线自测），SHA-256 必须来自 feed 且长度正确；如果资产带 signature，
/// 必须用 SigningSupport.VerifyDetachedSignature 验证 RSA-SHA256，缺公钥直接失败。
/// 只有所有校验通过后才写 .cmd 自替换脚本，脚本等主进程退出后 move 覆盖并重启。
/// </summary>
public sealed partial class UpdateChecker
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
}
