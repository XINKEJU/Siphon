using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
namespace Siphon.Core;
public sealed partial class UpdateChecker{
    public async Task<UpdateInstallResult> InstallAsync(
        string feedUrl, string? assetName, bool dryRun, CancellationToken cancellationToken)
    {
        var feed = await FetchFeedAsync(feedUrl, cancellationToken).ConfigureAwait(false);
        var asset = SelectAsset(feed, assetName, requireValidHash: true)
            ?? throw new InvalidOperationException(
                IsNewer(feed.Version, CurrentVersion)
                    ? L10n.T("更新源中没有可用的 HTTPS .exe 资产（或 SHA-256 无效）")
                    : L10n.T("当前版本 {0} 已是最新，如需强制安装请指定 assetName", CurrentVersion));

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
                throw new InvalidOperationException(L10n.T("未配置更新源（请在设置里填入 HTTPS 更新源 JSON）"));
            }

            return await InstallAsync(feed, null, dryRun, cancellationToken).ConfigureAwait(false);
        }

        var release = await FetchLatestGitHubReleaseAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(release.AssetUrl) || !IsValidSha256(release.Sha256))
        {
            throw new InvalidOperationException(
                L10n.T("GitHub 版本 {0} 未提供可校验的 .exe 资产，请打开 {1} 手动下载", release.Version, release.PageUrl));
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
        if (!CanSelfUpdate())
        {
            throw new InvalidOperationException(L10n.T("当前安装目录不可写，程序内自更新不可用；请下载 MSI 安装包升级"));
        }

        var assetUrl = TrustedUrl(asset.Url)
            ?? throw new InvalidOperationException(L10n.T("更新资产地址必须是可信 HTTPS 地址"));
        if (!string.Equals(Path.GetExtension(asset.Name), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(L10n.T("更新资产必须是 .exe 文件（本实现按单文件自替换，不支持 zip 包）"));
        }

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe) ||
            !string.Equals(Path.GetExtension(currentExe), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(L10n.T("无法确定当前可执行文件（Environment.ProcessPath 不可用），拒绝生成替换脚本"));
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
                    throw new InvalidOperationException(L10n.T("下载更新失败：HTTP {0}", (int)response.StatusCode));
                }

                if (asset.Size > 0 && response.Content.Headers.ContentLength is { } declared &&
                    declared != asset.Size)
                {
                    throw new InvalidOperationException(
                        L10n.T("更新包大小不匹配：feed={0}，服务器={1}", asset.Size, declared));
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
            throw new InvalidOperationException(L10n.T("更新包 SHA-256 校验失败，已取消安装"));
        }

        if (asset.Size > 0 && downloadedBytes != asset.Size)
        {
            TryDeleteDirectory(tempDir);
            throw new InvalidOperationException(L10n.T("更新包字节数不匹配：feed={0}，实际={1}", asset.Size, downloadedBytes));
        }

        // 资产签名已在 VerifyFeedSignature 里按 macOS 口径校验过：Ed25519 覆盖
        // 「version\nsha256\nurl」。这里不再对同一 signature 字段重复做 RSA 分离验签——
        // 那是另一套算法，复用同一字段会让合法的 Ed25519 feed 反而装不上。
        // 下载后的完整性由上面的 SHA-256 与字节数共同保证。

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
                SiphonLog.Info(L10n.T("[update] 已启动自替换脚本 {0}（PID {1}）", script, Environment.ProcessId));
            }
            catch (Exception ex)
            {
                MarkHistory(record.Id, "script-launch-failed: " + ex.Message);
                throw new InvalidOperationException(L10n.T("更新包已校验但无法启动替换脚本：{0}", ex.Message));
            }
        }
        else
        {
            SiphonLog.Info(L10n.T("[update] dry-run：已生成替换脚本但未执行 {0}", script));
        }

        return new UpdateInstallResult(status, staged, script, downloadedHash);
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
                throw new InvalidOperationException(L10n.T("路径含 cmd 脚本不支持的字符，已拒绝生成自替换脚本：{0}", path));
            }
        }
    }
    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* 清理失败不影响错误传播 */ }
    }

    /// <summary>G13 / ADR 0037：仅当应用目录对当前用户可写时允许程序内自替换；否则回退 MSI 升级。</summary>
    public static bool CanSelfUpdate()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(exe));
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return false;
        }

        var probe = Path.Combine(dir, ".siphon-write-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>一次更新操作的持久化记录，供 update-status list / rollback 使用。</summary>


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
