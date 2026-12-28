using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
namespace Siphon.Core;


public sealed class UpdateCheckService : IFeatureService
{
    public string Name => "update-check";
    public string Description => L10n.T("按当前来源（GitHub Releases / 自定义 feed / 关闭）检查更新");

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


/// <summary>读取/写入更新来源，对应 macOS 关于页的「更新来源」选择器。</summary>
public sealed class UpdateSourceService : IFeatureService
{
    public string Name => "update-source";
    public string Description => L10n.T("读取或设置更新来源（github / feed / disabled）与自定义 feed URL");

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
                    return Task.FromResult(FeatureResult.Fail(L10n.T("未知的更新来源：{0}（支持 github / feed / disabled）", requested)));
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


/// <summary>
/// 离线自测：解析 GitHub <c>releases/latest</c> JSON 或 <c>releases.atom</c>，
/// 用来核对字段提取（draft/prerelease 跳过、digest 前缀、Atom 兜底）而不必打网络。
/// </summary>
public sealed class UpdateParseReleaseService : IFeatureService
{
    public string Name => "update-parse-release";
    public string Description => L10n.T("解析 GitHub release JSON 或 releases.atom（离线自测）");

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
            return Task.FromResult(FeatureResult.Fail(L10n.T("请传 json 或 atom")));
        }

        if (release is null)
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("无法解析（draft/prerelease、缺 tag 或格式不符）")));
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
    public string Description => L10n.T("下载并校验更新资产，生成 Windows 自替换脚本（dryRun 只生成不执行）");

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
    public string Description => L10n.T("列出更新记录（action=list）或从 .bak 回滚最近一次更新（action=rollback）");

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
                return Task.FromResult(FeatureResult.Fail(L10n.T("action 必须是 list 或 rollback")));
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


/// <summary>0.6.0：对 feed 的 version/sha256/url 三元组做 Ed25519 验签自测。</summary>
public sealed class UpdateVerifySignatureService : IFeatureService
{
    public string Name => "update-verify-signature";
    public string Description => L10n.T("验证更新源 Ed25519 签名（version\\nsha256\\nurl）");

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

