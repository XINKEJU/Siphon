using System.Globalization;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 后续补齐的 macOS 对齐功能统一通过这一层暴露给 CLI 与本地 REST API。
/// 每个服务只接收一个 JSON 对象参数，返回一个 JSON 对象结果；
/// 结果必须包含 ok 布尔字段，失败时带 error 字符串。
/// </summary>
public interface IFeatureService
{
    /// <summary>kebab-case 名称，例如 "ed2k-parse"。</summary>
    string Name { get; }

    /// <summary>该服务在 CLI `--help` 中显示的一行说明。</summary>
    string Description { get; }

    Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken);
}

public static class FeatureResult
{
    public static JsonObject Ok(Action<JsonObject>? fill = null)
    {
        var result = new JsonObject { ["ok"] = true };
        fill?.Invoke(result);
        return result;
    }

    public static JsonObject Fail(string error, string? code = null)
    {
        var result = new JsonObject { ["ok"] = false, ["error"] = error };
        if (!string.IsNullOrWhiteSpace(code))
        {
            result["code"] = code;
        }

        return result;
    }

    public static JsonObject FromException(Exception ex)
        => Fail(ex.Message, ex.GetType().Name);

    public static string String(JsonObject args, string key, string fallback = "")
        => args.TryGetPropertyValue(key, out var node) && node is not null
            ? node.GetValue<string>()
            : fallback;

    public static int Int(JsonObject args, string key, int fallback = 0)
        => args.TryGetPropertyValue(key, out var node) && node is not null && int.TryParse(node.ToString(), out var value)
            ? value
            : fallback;

    public static bool Bool(JsonObject args, string key, bool fallback = false)
        => args.TryGetPropertyValue(key, out var node) && node is not null && bool.TryParse(node.ToString(), out var value)
            ? value
            : fallback;

    public static long Long(JsonObject args, string key, long fallback = 0)
        => args.TryGetPropertyValue(key, out var node) && node is not null
            && long.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;
}
