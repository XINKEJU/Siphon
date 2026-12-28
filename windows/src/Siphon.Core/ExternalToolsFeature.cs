using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// L1：外部工具（yt-dlp / gallery-dl）探测与版本查询。
/// <c>external-tools</c> feature：action=status（默认）列出两个工具的解析路径、
/// 版本与来源（配置 / 应用目录 / PATH）；CLI 的 <c>gallery-check</c> 直接消费。
/// </summary>
public sealed class ExternalToolsFeature : IFeatureService
{
    public string Name => "external-tools";

    public string Description => L10n.T("外部工具（yt-dlp / gallery-dl）探测与版本查询");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "status").ToLowerInvariant();
        if (action is not ("status" or "check"))
        {
            return FeatureResult.Fail(L10n.T("未知 action：{0}（可用：status）", action), "bad_request");
        }

        var config = SiphonConfig.Load();
        var jsRuntime = JsRuntimeProbe.Detect();
        var result = new JsonObject
        {
            ["ok"] = true,
            ["tools"] = new JsonObject
            {
                ["yt-dlp"] = await ProbeToolAsync("yt-dlp", config.YtDlpPath, cancellationToken).ConfigureAwait(false),
                ["gallery-dl"] = await ProbeToolAsync("gallery-dl", config.GalleryDlPath, cancellationToken).ConfigureAwait(false)
            },
            // G12：JS 运行时探测（YouTube 签名挑战需要 node / deno / bun 之一）。
            ["jsRuntime"] = jsRuntime is { } runtime
                ? new JsonObject { ["name"] = runtime.Name, ["path"] = runtime.Path, ["version"] = runtime.Version }
                : null
        };
        return result;
    }

    /// <summary>解析工具路径并跑 --version；找不到 / 超时都不抛异常，如实放进 JSON。</summary>
    private static async Task<JsonObject> ProbeToolAsync(string name, string configuredPath,
        CancellationToken cancellationToken)
    {
        var node = new JsonObject { ["name"] = name };

        string? exe;
        try
        {
            // ResolveTool 配置了不存在路径会抛 FileNotFoundException——探测场景记录原因即可。
            exe = ExternalToolEngine.ResolveTool(name, configuredPath);
        }
        catch (Exception ex)
        {
            node["found"] = false;
            node["error"] = ex.Message;
            return node;
        }

        node["found"] = true;
        node["path"] = exe;
        node["source"] = !string.IsNullOrWhiteSpace(configuredPath) ? "config"
            : exe.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase) ? "app-dir"
            : "path";

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            process.Start();
            var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            var version = stdout.Split('\n', '\r').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
            node["version"] = string.IsNullOrEmpty(version) ? null : version;
            node["exitCode"] = process.ExitCode;
        }
        catch (Exception ex)
        {
            node["version"] = null;
            node["error"] = L10n.T("版本查询失败：{0}", ex.Message);
        }

        return node;
    }
}
