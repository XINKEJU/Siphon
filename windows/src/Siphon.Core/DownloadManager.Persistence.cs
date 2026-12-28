using System.Collections.Concurrent;
using System.Text.Json.Nodes;
namespace Siphon.Core;
public sealed partial class DownloadManager : IAsyncDisposable{
    /// <summary>C7：完成后把文件/目录移动到下载目录下的分类子目录，并更新任务落盘路径。</summary>
    /// <summary>
    /// F3：为完成任务写入 sidecar 元数据文件 `&lt;目标&gt;.siphon.json`
    /// （URL、原始名称、尺寸、引擎、校验和、时间戳）；失败静默——sidecar 不影响任务状态。
    /// </summary>
    private void WriteSidecar(DownloadTask task)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(task.Destination) || !File.Exists(task.Destination))
            {
                return;
            }

            var sidecar = new JsonObject
            {
                ["url"] = task.Source,
                ["name"] = task.Name,
                ["destination"] = task.Destination,
                ["size"] = task.Downloaded,
                ["engine"] = task.Engine ?? "",
                ["checksum"] = task.Checksum ?? "",
                ["createdAt"] = task.CreatedAt.ToString("O"),
                ["completedAt"] = (task.CompletedAt ?? DateTimeOffset.Now).ToString("O"),
                ["category"] = task.Category ?? ""
            };

            File.WriteAllText(task.Destination + ".siphon.json", sidecar.ToJsonString(), System.Text.Encoding.UTF8);
        }
        catch
        {
            // sidecar 失败不影响任务完成状态。
        }
    }
    /// <summary>按任务代理：去除控制字符；direct/system/auto_detect 保持小写标记。</summary>
    private static string? NormalizeProxy(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return null;
        }

        var value = proxy.Trim();
        if (value is "direct" or "system" or "auto_detect")
        {
            return value;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" or "socks" or "socks4" or "socks5" &&
            !string.IsNullOrEmpty(uri.Host))
        {
            return value;
        }

        var parts = value.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[1], out var port) && port is > 0 and <= 65535 &&
            !string.IsNullOrWhiteSpace(parts[0]))
        {
            return $"http://{value}";
        }

        // 不猜测无法表达的代理值，避免静默落到错误路由。
        return null;
    }
    private static Dictionary<string, string> SanitizeHeaders(Dictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
        {
            return result;
        }

        foreach (var (key, value) in headers)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            result[SanitizeText(key)] = SanitizeText(value ?? "");
        }

        return result;
    }
}
