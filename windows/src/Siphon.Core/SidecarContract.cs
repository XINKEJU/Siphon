using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 共享续传 sidecar 契约（shared/contracts/sidecar.v1.json）：
/// &lt;destination&gt;.siphon-meta，UTF-8 JSON，原子写；parts 为 [start, cursor, end]，
/// end INCLUSIVE，reader 必须丢弃畸形行并校验 cursor &lt;= end &lt; total。
/// </summary>
public static class SidecarContract
{
    public const string Suffix = ".siphon-meta";

    public sealed record Sidecar(
        long Total,
        IReadOnlyList<(long Start, long Cursor, long End)> Parts,
        string? ETag,
        string? LastModified,
        int ResumeAttempts,
        bool? Completed)
    {
        /// <summary>
        /// 从第一段推导已落盘字节数（cursor 为「下一个待写字节」，与 macOS
        /// SegmentCoordinator 一致；已写 = cursor − start）。供原生单流引擎消费。
        /// </summary>
        public long ContiguousLength()
        {
            if (Parts.Count == 0 || Parts[0].Start != 0)
            {
                return 0;
            }

            return Math.Clamp(Parts[0].Cursor - Parts[0].Start, 0, Total);
        }
    }

    public static string PathFor(string destination) => destination + Suffix;

    /// <summary>读取并严格校验；任何畸形/未知版本/数值越界都返回 null（视为无续传状态）。</summary>
    public static Sidecar? Read(string destination)
    {
        try
        {
            var path = PathFor(destination);
            if (!File.Exists(path))
            {
                return null;
            }

            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            if (node is null || node["version"] is not JsonValue version ||
                version.GetValue<long>() != 1 ||
                node["total"] is not JsonValue totalValue ||
                node["parts"] is not JsonArray rawParts)
            {
                return null;
            }

            var total = totalValue.GetValue<long>();
            if (total < 0)
            {
                return null;
            }

            var parts = new List<(long Start, long Cursor, long End)>();
            foreach (var element in rawParts)
            {
                if (element is not JsonArray row || row.Count != 3)
                {
                    // 契约 x-siphon-rules.untrusted-input：丢弃畸形行，不越界索引。
                    continue;
                }

                if (row[0] is not JsonValue s || row[1] is not JsonValue c || row[2] is not JsonValue e)
                {
                    continue;
                }

                if (!TryInt64(s, out var start) || !TryInt64(c, out var cursor) || !TryInt64(e, out var end))
                {
                    continue;
                }

                if (start < 0 || cursor < 0 || end < 0 || start > cursor || cursor > end || end >= total)
                {
                    return null;
                }

                parts.Add((start, cursor, end));
            }

            if (parts.Count == 0)
            {
                return null;
            }

            return new Sidecar(
                total,
                parts,
                node["etag"] is JsonValue etag && etag.TryGetValue<string>(out var eTag) ? eTag : null,
                node["lastModified"] is JsonValue lm && lm.TryGetValue<string>(out var lastModified) ? lastModified : null,
                node["resumeAttempts"] is JsonValue ra && TryInt64(ra, out var attempts) ? (int)Math.Clamp(attempts, 0, int.MaxValue) : 0,
                node["completed"] is JsonValue done && done.TryGetValue<bool>(out var completed) ? completed : null);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>原子写出 sidecar；total &lt; 0（未知大小）不写，避免伪造进度。</summary>
    public static void Write(string destination, long total,
        IReadOnlyList<(long Start, long Cursor, long End)> parts,
        string? etag = null, string? lastModified = null, int resumeAttempts = 0, bool? completed = null)
    {
        if (total < 0 || parts.Count == 0)
        {
            return;
        }

        try
        {
            var array = new JsonArray();
            foreach (var (start, cursor, end) in parts)
            {
                if (start < 0 || cursor < start || end < cursor || end >= total)
                {
                    return;
                }

                array.Add(new JsonArray(start, cursor, end));
            }

            var meta = new JsonObject
            {
                ["version"] = 1,
                ["total"] = total,
                ["etag"] = etag,
                ["lastModified"] = lastModified,
                ["resumeAttempts"] = resumeAttempts,
                ["parts"] = array,
                ["completed"] = completed
            };
            var path = PathFor(destination);
            var temp = path + ".tmp";
            File.WriteAllText(temp, meta.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // 兼容 sidecar 失败不影响主续传记录。
        }
    }

    /// <summary>发布顺序：.part 原子 rename 到最终文件之后才清理 sidecar。</summary>
    public static void Delete(string destination)
    {
        try
        {
            var path = PathFor(destination);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不阻塞下载完成。
        }
    }

    private static bool TryInt64(JsonValue value, out long result)
    {
        try
        {
            result = value.GetValue<long>();
            return true;
        }
        catch
        {
            result = 0;
            return false;
        }
    }
}
