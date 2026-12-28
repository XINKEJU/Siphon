using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 自动化契约的 Idempotency-Key 缓存（shared/contracts/automation-contract.v1.md §2）：
/// 覆盖所有返回 ok 的 REST POST，指纹 SHA256("&lt;METHOD&gt; &lt;path&gt;\n&lt;body&gt;")，
/// 上限 256 条按写入顺序淘汰，持久化到数据目录 automation-idempotency.json。
/// </summary>
public sealed class IdempotencyStore
{
    public const int MaxEntries = 256;
    public const string FileName = "automation-idempotency.json";

    public sealed record Entry(string Fingerprint, string Status, string Body);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly string _filePath;

    public IdempotencyStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(SiphonPaths.Root, FileName);
        Load();
    }

    public static string Fingerprint(string method, string path, byte[] body)
    {
        var prefix = Encoding.UTF8.GetBytes($"{method} {path}\n");
        var buffer = new byte[prefix.Length + body.Length];
        Buffer.BlockCopy(prefix, 0, buffer, 0, prefix.Length);
        Buffer.BlockCopy(body, 0, buffer, prefix.Length, body.Length);
        return Convert.ToHexString(SHA256.HashData(buffer)).ToLowerInvariant();
    }

    /// <summary>返回 Hit / Conflict / Miss。</summary>
    public (string Kind, string? Status, string? Body) Lookup(string key, string fingerprint)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                return ("Miss", null, null);
            }

            return string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal)
                ? ("Hit", entry.Status, entry.Body)
                : ("Conflict", null, null);
        }
    }

    public void Record(string key, string fingerprint, string status, string body)
    {
        lock (_gate)
        {
            if (_entries.ContainsKey(key))
            {
                _entries[key] = new Entry(fingerprint, status, body);
                _order.Remove(key);
                _order.AddLast(key);
            }
            else
            {
                _entries[key] = new Entry(fingerprint, status, body);
                _order.AddLast(key);
            }

            while (_order.Count > MaxEntries)
            {
                var oldest = _order.First!.Value;
                _order.RemoveFirst();
                _entries.Remove(oldest);
            }

            Persist();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return;
            }

            var node = JsonNode.Parse(File.ReadAllText(_filePath, Encoding.UTF8)) as JsonObject;
            if (node?["entries"] is not JsonArray array)
            {
                return;
            }

            foreach (var item in array)
            {
                if (item is not JsonObject row ||
                    row["key"]?.GetValue<string>() is not { Length: > 0 } key ||
                    row["fingerprint"]?.GetValue<string>() is not { Length: > 0 } fingerprint ||
                    row["status"]?.GetValue<string>() is not { Length: > 0 } status ||
                    row["body"]?.GetValue<string>() is not { Length: > 0 } body)
                {
                    continue;
                }

                _entries[key] = new Entry(fingerprint, status, body);
                _order.AddLast(key);
            }

            while (_order.Count > MaxEntries)
            {
                var oldest = _order.First!.Value;
                _order.RemoveFirst();
                _entries.Remove(oldest);
            }
        }
        catch
        {
            // 坏文件一律忽略：幂等只是重试优化，绝不能阻断启动。
        }
    }

    private void Persist()
    {
        try
        {
            SiphonPaths.EnsureCreated();
            var array = new JsonArray();
            foreach (var key in _order)
            {
                if (!_entries.TryGetValue(key, out var entry))
                {
                    continue;
                }

                array.Add(new JsonObject
                {
                    ["key"] = key,
                    ["fingerprint"] = entry.Fingerprint,
                    ["status"] = entry.Status,
                    ["body"] = entry.Body
                });
            }

            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, new JsonObject { ["entries"] = array }.ToJsonString(), new UTF8Encoding(false));
            File.Move(tmp, _filePath, overwrite: true);
            LocalAuthToken.RestrictToCurrentUser(_filePath);
        }
        catch
        {
            // 持久化失败不影响内存幂等。
        }
    }
}
