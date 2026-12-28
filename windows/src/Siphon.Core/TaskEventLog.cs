using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// B4：任务事件流——对齐 macOS TaskEventLog。每个任务一个 JSONL 文件
/// （%LOCALAPPDATA%\Siphon\events\&lt;taskId&gt;.jsonl），记录创建 / 状态跃迁 /
/// 解锁 / 重试 / 自动解压等关键事件；进度窗口「事件」页与重启后回看共用。
/// 失败绝不抛出（事件记录不能反过来影响下载）。
/// </summary>
public static class TaskEventLog
{
    private static readonly object Gate = new();

    private static string EventsDir => Path.Combine(SiphonPaths.Root, "events");

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static void Append(Guid taskId, string kind, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(EventsDir);
                var line = Json.ToJson(new JsonObject
                {
                    ["ts"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["kind"] = kind,
                    ["message"] = message
                });
                File.AppendAllText(Path.Combine(EventsDir, taskId.ToString("N") + ".jsonl"),
                    line + "\n", new UTF8Encoding(false));
            }
        }
        catch
        {
            // 事件落盘失败不影响下载流程。
        }
    }

    /// <summary>读取某任务最近 max 条事件，倒序（最新在前）；文件不存在返回空列表。</summary>
    public static IReadOnlyList<(string Timestamp, string Kind, string Message)> ReadRecent(Guid taskId, int max = 30)
    {
        var result = new List<(string, string, string)>();
        try
        {
            lock (Gate)
            {
                var path = Path.Combine(EventsDir, taskId.ToString("N") + ".jsonl");
                if (!File.Exists(path))
                {
                    return result;
                }

                foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    try
                    {
                        var node = JsonNode.Parse(raw);
                        var message = node?["message"]?.GetValue<string>() ?? "";
                        var kind = node?["kind"]?.GetValue<string>() ?? "info";
                        var ts = node?["ts"]?.GetValue<string>() ?? "";
                        result.Add((ts, kind, message));
                        if (result.Count > max)
                        {
                            result.RemoveAt(0);
                        }
                    }
                    catch (JsonException)
                    {
                        // 半行写入容忍：跳过坏行。
                    }
                }
            }
        }
        catch
        {
            // 读取失败按无事件处理。
        }

        result.Reverse();
        return result;
    }
}
