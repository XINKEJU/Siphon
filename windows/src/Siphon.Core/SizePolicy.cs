using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace Siphon.Core;


public sealed record SizeVerdict(string Policy, string Verdict, bool Ok, string Message);

/// <summary>
/// B15：完成尺寸策略。按 SizeMismatchPolicy（ignore / warn / fail）对
/// 预期尺寸与实际尺寸的差异给出决策；未知策略按 warn 处理并在消息中注明。
/// </summary>


/// <summary>
/// B15：完成尺寸策略。按 SizeMismatchPolicy（ignore / warn / fail）对
/// 预期尺寸与实际尺寸的差异给出决策；未知策略按 warn 处理并在消息中注明。
/// </summary>
public static class SizePolicy
{
    public static SizeVerdict Evaluate(long? expectedBytes, long actualBytes, SiphonConfig config)
        => Evaluate(expectedBytes, actualBytes, config.SizeMismatchPolicy);

    public static SizeVerdict Evaluate(long? expectedBytes, long actualBytes, string? policy)
    {
        var raw = policy?.Trim().ToLowerInvariant();
        var normalized = raw switch
        {
            "ignore" => "ignore",
            "warn" or "" or null => "warn",
            "fail" => "fail",
            _ => "warn"
        };
        var note = raw is not (null or "" or "ignore" or "warn" or "fail")
            ? L10n.T("（未知策略 '{0}'，按 warn 处理）", policy)
            : "";

        if (expectedBytes is null)
        {
            return new SizeVerdict(normalized, "unknown", true, L10n.T("未提供预期尺寸，跳过尺寸校验") + note);
        }

        if (expectedBytes.Value == actualBytes)
        {
            return new SizeVerdict(normalized, "match", true,
                L10n.T("尺寸一致：{0} 字节", actualBytes) + note);
        }

        var detail = L10n.T("预期 {0} 字节，实际 {1} 字节", expectedBytes.Value, actualBytes);
        return normalized switch
        {
            "ignore" => new SizeVerdict("ignore", "mismatch-ignored", true,
                L10n.T("{0}；策略 ignore，忽略差异", detail) + note),
            "fail" => new SizeVerdict("fail", "mismatch-failed", false,
                L10n.T("{0}；策略 fail，判定失败", detail) + note),
            _ => new SizeVerdict("warn", "mismatch-warned", true,
                L10n.T("{0}；策略 warn，仅告警", detail) + note)
        };
    }
}

// MARK: - IFeatureService 服务


public sealed class IntegritySizeService : IFeatureService
{
    public string Name => "integrity-size";
    public string Description => L10n.T("按 SizeMismatchPolicy（ignore/warn/fail）评估预期尺寸与实际尺寸差异");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var actualBytes = GetLong(args, "actualBytes", -1);
        if (actualBytes < 0)
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("actualBytes 不能为空")));
        }

        long? expectedBytes = null;
        if (args.TryGetPropertyValue("expectedBytes", out var expectedNode) && expectedNode is not null &&
            long.TryParse(expectedNode.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var expected))
        {
            expectedBytes = expected;
        }

        var policy = FeatureResult.String(args, "policy", "");
        if (string.IsNullOrWhiteSpace(policy))
        {
            policy = SiphonConfig.Load().SizeMismatchPolicy;
        }

        var verdict = SizePolicy.Evaluate(expectedBytes, actualBytes, policy);
        var node = new JsonObject
        {
            ["ok"] = verdict.Ok,
            ["policy"] = verdict.Policy,
            ["verdict"] = verdict.Verdict,
            ["message"] = verdict.Message
        };
        if (verdict.Ok)
        {
            return Task.FromResult(node);
        }

        node["error"] = verdict.Message;
        node["code"] = verdict.Verdict;
        return Task.FromResult(node);
    }

    private static long GetLong(JsonObject args, string key, long fallback)
    {
        if (args.TryGetPropertyValue(key, out var node) && node is not null &&
            long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        return fallback;
    }
}

/// <summary>
/// 对齐 macOS ChecksumVerifier.verify：按 "algorithm:hex" 或裸 hex 校验整份文件，
/// 支持 crc32 / md5 / sha1 / sha256 / sha384 / sha512。
/// </summary>

