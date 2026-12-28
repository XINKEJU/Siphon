using System.Diagnostics;

namespace Siphon.Core;

/// <summary>
/// G12：JS 运行时探测（MDM jsruntime.rs / deno.rs 口径）。yt-dlp 解析 YouTube 的
/// 签名挑战需要外部 JS 运行时（node / deno / bun 任意其一，在 PATH 即可）。
/// 这里探测可用性与版本，供设置页状态展示与 <c>gallery-check</c> 输出；
/// yt-dlp 自身也会按同样的顺序自动发现它们。
/// </summary>
public static class JsRuntimeProbe
{
    public sealed record Result(string Name, string Path, string Version);

    /// <summary>按 node → deno → bun 顺序探测；都没有时返回 null。</summary>
    public static Result? Detect()
    {
        foreach (var name in new[] { "node", "deno", "bun" })
        {
            var path = FindOnPath(name);
            if (path is null)
            {
                continue;
            }

            var version = TryVersion(path, name);
            return new Result(name, path, version);
        }

        return null;
    }

    /// <summary>人类可读的一行状态（含"缺 JS 运行时"的后果提示）。</summary>
    public static string Describe()
    {
        var found = Detect();
        return found is { } result
            ? L10n.T("JS 运行时：{0} {1}（{2}）", result.Name, result.Version, result.Path)
            : L10n.T("JS 运行时：未找到 node / deno / bun（YouTube 部分视频的签名解析需要，建议安装 Node.js）");
    }

    private static string? FindOnPath(string fileName)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        var extensions = Path.GetExtension(fileName).Length == 0
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };
        foreach (var directory in pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                foreach (var extension in extensions)
                {
                    var candidate = Path.Combine(directory, fileName + extension);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // PATH 里的无效目录直接跳过。
            }
        }

        return null;
    }

    private static string TryVersion(string path, string name)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = path,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(start);
            if (process is null)
            {
                return "";
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(3000);
            // node 输出 v20.11.0；deno/bun 直接是版本号。
            return output.Length > 0 && output.Length <= 40 ? output.Split('\n')[0].Trim() : "";
        }
        catch
        {
            return "";
        }
    }
}
