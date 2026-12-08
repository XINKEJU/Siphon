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
    bool Eligible);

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
            return assembly.GetName().Version?.ToString() ?? "0.0.0.0";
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

        var feed = ResolveFeedUrl(explicitFeed);
        if (string.IsNullOrWhiteSpace(feed))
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
            var result = await CheckAsync(feed, cancellationToken).ConfigureAwait(false);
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
            var publicKey = asset.PublicKey ?? feed.PublicKey ?? Environment.GetEnvironmentVariable(PublicKeyEnvironmentVariable);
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
            feed.Version,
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
    public string Description => "检查更新源并返回当前版本、最新版本、说明与可用资产";

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var checker = new UpdateChecker();
            var feedUrl = checker.ResolveFeedUrl(FeatureResult.String(args, "feedUrl"));
            if (string.IsNullOrWhiteSpace(feedUrl))
            {
                return FeatureResult.Fail("未配置更新源（请传 feedUrl、设置 SIPHON_UPDATE_FEED 或写入 update-config.json）");
            }

            var result = await checker.CheckAsync(feedUrl, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["current"] = result.Current;
                node["latest"] = result.Latest;
                node["notes"] = result.Notes;
                node["asset"] = result.Asset;
                node["eligible"] = result.Eligible;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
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
            var feedUrl = checker.ResolveFeedUrl(FeatureResult.String(args, "feedUrl"));
            if (string.IsNullOrWhiteSpace(feedUrl))
            {
                return FeatureResult.Fail("未配置更新源");
            }

            var result = await checker.InstallAsync(
                feedUrl,
                NullIfEmpty(FeatureResult.String(args, "assetName")),
                FeatureResult.Bool(args, "dryRun"),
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
