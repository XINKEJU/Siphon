using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// 对外 aria2 JSON-RPC 2.0 兼容面（shared/contracts/aria2-rpc.v1.md），
/// 挂载在本机 REST 端口 POST /jsonrpc（与 REST 共用 Bearer token）。
/// gid 为任务 UUID 去连字符后前 16 位大写十六进制，映射无状态、双向可逆。
/// </summary>
public static class Aria2Compat
{
    public const string Version = "1.37.0";

    public static readonly string[] Methods =
    {
        "aria2.getVersion", "aria2.getSessionInfo", "aria2.getGlobalStat",
        "aria2.getGlobalOption", "aria2.changeGlobalOption", "aria2.addUri",
        "aria2.tellStatus", "aria2.tellActive", "aria2.tellWaiting", "aria2.tellStopped",
        "aria2.getFiles", "aria2.pause", "aria2.forcePause", "aria2.unpause",
        "aria2.forceUnpause", "aria2.remove", "aria2.forceRemove", "aria2.pauseAll",
        "aria2.unpauseAll", "aria2.purgeDownloadResult", "aria2.removeDownloadResult",
        "aria2.saveSession", "system.listMethods", "system.multicall"
    };

    public static string Gid(Guid id) => id.ToString("N")[..16].ToUpperInvariant();

    /// <summary>out 只取最后路径组件，防止 ../../ 穿越（契约 §4.1）。</summary>
    public static string? SafeOutName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.EndsWith('/') || raw.EndsWith('\\'))
        {
            return null;
        }

        var name = raw.Replace('\\', '/').Split('/')[^1].Trim();
        return string.IsNullOrEmpty(name) || name is "." or ".." ? null : name;
    }

    public static string Dispatch(byte[] body, DownloadManager manager)
    {
        JsonObject request;
        try
        {
            request = JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject
                      ?? throw new ArgumentException("invalid JSON-RPC request");
        }
        catch (Exception ex)
        {
            return Envelope(null, null, -32700, ex.Message);
        }

        var id = request["id"]?.DeepClone();
        var method = request["method"]?.GetValue<string>() ?? "";
        var rawParams = request["params"] as JsonArray ?? new JsonArray();
        var args = new List<JsonNode?>();
        foreach (var item in rawParams)
        {
            args.Add(item);
        }

        // aria2 客户端惯例：params[0] = "token:<secret>"，跳过（鉴权由外层 Bearer 完成）。
        if (args.Count > 0 && args[0] is JsonValue token &&
            token.TryGetValue<string>(out var tokenText) &&
            tokenText.StartsWith("token:", StringComparison.Ordinal))
        {
            args.RemoveAt(0);
        }

        return Invoke(id, method, args, manager);
    }

    private static string Invoke(JsonNode? id, string method, List<JsonNode?> args, DownloadManager manager)
    {
        if (!Methods.Contains(method, StringComparer.Ordinal))
        {
            return Envelope(id, null, -32601, $"Method not found: {method}");
        }

        try
        {
            var result = Execute(method, args, manager);
            return Envelope(id, result, null, null);
        }
        catch (KeyNotFoundException ex)
        {
            return Envelope(id, null, -1, ex.Message);
        }
        catch (Exception ex)
        {
            return Envelope(id, null, -1, ex.Message);
        }
    }

    private static string Envelope(JsonNode? id, JsonNode? result, int? errorCode, string? errorMessage)
    {
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        if (errorCode.HasValue)
        {
            response["error"] = new JsonObject
            {
                ["code"] = errorCode.Value,
                ["message"] = errorMessage ?? ""
            };
        }
        else
        {
            response["result"] = result;
        }

        return response.ToJsonString(Json.Options);
    }

    private static JsonNode Execute(string method, List<JsonNode?> args, DownloadManager manager)
    {
        switch (method)
        {
            case "aria2.getVersion":
                return new JsonObject
                {
                    ["version"] = Version,
                    ["enabledFeatures"] = new JsonArray("BitTorrent", "HTTP", "HTTPS", "FTP", "Metalink")
                };

            case "aria2.getSessionInfo":
                return new JsonObject { ["sessionId"] = Guid.NewGuid().ToString("N")[..16].ToUpperInvariant() };

            case "aria2.getGlobalStat":
            {
                var totals = manager.GetTotals();
                return new JsonObject
                {
                    ["downloadSpeed"] = ((long)Math.Round(totals.TotalSpeed)).ToString(),
                    ["uploadSpeed"] = "0",
                    ["numActive"] = totals.Downloading.ToString(),
                    ["numWaiting"] = totals.Waiting.ToString(),
                    ["numStopped"] = manager.GetSnapshot().Count(t => t.IsComplete).ToString()
                };
            }

            case "aria2.getGlobalOption":
                return new JsonObject
                {
                    ["dir"] = manager.Config.DownloadDirectory,
                    ["max-concurrent-downloads"] = manager.Config.GlobalConcurrent.ToString(),
                    ["max-overall-download-limit"] = manager.Config.SpeedLimit ?? "0"
                };

            case "aria2.changeGlobalOption":
                if (args.Count >= 1 && args[0] is JsonObject options)
                {
                    if (options["max-concurrent-downloads"] is not null &&
                        int.TryParse(options["max-concurrent-downloads"]!.ToString(), out var concurrent))
                    {
                        manager.SetGlobalConcurrent(concurrent);
                    }

                    if (options["max-overall-download-limit"] is not null)
                    {
                        manager.SetSpeedLimit(options["max-overall-download-limit"]!.ToString());
                    }
                }

                return "OK";

            case "aria2.addUri":
            {
                var uris = args.Count >= 1 && args[0] is JsonArray array
                    ? array.Select(n => n?.GetValue<string>() ?? "").Where(u => !string.IsNullOrWhiteSpace(u)).ToList()
                    : new List<string>();
                if (uris.Count == 0)
                {
                    throw new ArgumentException("missing uris");
                }

                var addOptions = args.Count >= 2 ? args[1] as JsonObject : null;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (addOptions?["header"] is JsonArray headerList)
                {
                    foreach (var line in headerList)
                    {
                        var text = line?.ToString() ?? "";
                        var colon = text.IndexOf(':');
                        if (colon <= 0)
                        {
                            continue;
                        }

                        headers[text[..colon].Trim()] = text[(colon + 1)..].Trim();
                    }
                }

                if (addOptions?["referer"] is not null && !string.IsNullOrWhiteSpace(addOptions["referer"]!.ToString()))
                {
                    headers["Referer"] = addOptions["referer"]!.ToString();
                }

                if (addOptions?["user-agent"] is not null && !string.IsNullOrWhiteSpace(addOptions["user-agent"]!.ToString()))
                {
                    headers["User-Agent"] = addOptions["user-agent"]!.ToString();
                }

                var mirrors = uris.Skip(1).ToList();
                var task = manager.Add(uris[0], new AddOptions
                {
                    Directory = addOptions?["dir"]?.GetValue<string>(),
                    Name = SafeOutName(addOptions?["out"]?.GetValue<string>()),
                    Headers = headers.Count > 0 ? headers : null,
                    Mirrors = mirrors.Count > 0 ? mirrors : null
                });
                return Gid(task.Id);
            }

            case "aria2.tellStatus":
            {
                var task = FindByGid(manager, Text(args, 0));
                var keys = args.Count >= 2 ? args[1] as JsonArray : null;
                return Status(task, keys);
            }

            case "aria2.tellActive":
                return new JsonArray(manager.GetSnapshot()
                    .Where(t => t.State == DownloadState.Downloading)
                    .Select(t => Status(t, args.Count >= 1 ? args[0] as JsonArray : null)).ToArray());

            case "aria2.tellWaiting":
            {
                var offset = ArgInt(args, 0, 0);
                var num = ArgInt(args, 1, 1000);
                var keys = args.Count >= 3 ? args[2] as JsonArray : null;
                return new JsonArray(manager.GetSnapshot()
                    .Where(t => t.State is DownloadState.Queued or DownloadState.Stopped)
                    .Skip(offset).Take(num)
                    .Select(t => Status(t, keys)).ToArray());
            }

            case "aria2.tellStopped":
            {
                var offset = ArgInt(args, 0, 0);
                var num = ArgInt(args, 1, 1000);
                var keys = args.Count >= 3 ? args[2] as JsonArray : null;
                return new JsonArray(manager.GetSnapshot()
                    .Where(t => t.State is DownloadState.Complete or DownloadState.Error)
                    .Skip(offset).Take(num)
                    .Select(t => Status(t, keys)).ToArray());
            }

            case "aria2.getFiles":
            {
                var task = FindByGid(manager, Text(args, 0));
                return Files(task);
            }

            case "aria2.pause":
            case "aria2.forcePause":
            {
                var task = FindByGid(manager, Text(args, 0));
                manager.Pause(task.Id);
                return Gid(task.Id);
            }

            case "aria2.unpause":
            case "aria2.forceUnpause":
            {
                var task = FindByGid(manager, Text(args, 0));
                manager.Resume(task.Id);
                return Gid(task.Id);
            }

            case "aria2.remove":
            case "aria2.forceRemove":
            {
                var task = FindByGid(manager, Text(args, 0));
                manager.Remove(task.Id);
                return Gid(task.Id);
            }

            case "aria2.pauseAll":
                manager.PauseAll();
                return "OK";

            case "aria2.unpauseAll":
                manager.ResumeAll();
                return "OK";

            case "aria2.purgeDownloadResult":
            case "aria2.saveSession":
                return "OK";

            case "aria2.removeDownloadResult":
            {
                var task = FindByGid(manager, Text(args, 0));
                manager.Remove(task.Id);
                return "OK";
            }

            case "system.listMethods":
                return new JsonArray(Methods.Select(m => (JsonNode)m).ToArray());

            case "system.multicall":
            {
                var calls = args.Count >= 1 ? args[0] as JsonArray : null;
                var results = new JsonArray();
                if (calls is not null)
                {
                    foreach (var call in calls)
                    {
                        if (call is not JsonArray items || items.Count == 0)
                        {
                            results.Add(new JsonObject { ["error"] = new JsonObject { ["code"] = -32600, ["message"] = "invalid call" } });
                            continue;
                        }

                        var subMethod = items[0]?.GetValue<string>() ?? "";
                        var subArgs = items.Skip(1).ToList();
                        var outcome = Invoke(null, subMethod, subArgs, manager);
                        var node = JsonNode.Parse(outcome) as JsonObject ?? new JsonObject();
                        results.Add(node.ContainsKey("error")
                            ? new JsonObject { ["error"] = node["error"]!.DeepClone() }
                            : new JsonArray(node["result"]?.DeepClone()));
                    }
                }

                return results;
            }

            default:
                throw new InvalidOperationException($"unsupported method: {method}");
        }
    }

    private static DownloadTask FindByGid(DownloadManager manager, string? gid)
    {
        if (string.IsNullOrWhiteSpace(gid))
        {
            throw new KeyNotFoundException("gid is required");
        }

        var normalized = gid.Trim().ToUpperInvariant();
        return manager.GetSnapshot().FirstOrDefault(t => Gid(t.Id) == normalized)
               ?? throw new KeyNotFoundException($"GID#{gid} not found");
    }

    private static JsonObject Files(DownloadTask task) => new()
    {
        ["index"] = "1",
        ["path"] = task.Destination,
        ["length"] = task.Total.ToString(),
        ["completedLength"] = task.Downloaded.ToString(),
        ["selected"] = "true"
    };

    private static JsonObject Status(DownloadTask task, JsonArray? keys)
    {
        var persisted = TaskStateContract.ToPersisted(task.State);
        var ariaState = persisted switch
        {
            "pending" => "waiting",
            "active" => "active",
            "paused" => "paused",
            "completed" => "complete",
            "error" => "error",
            "removed" => "removed",
            _ => "waiting"
        };

        var full = new JsonObject
        {
            ["gid"] = Gid(task.Id),
            ["status"] = ariaState,
            ["totalLength"] = task.Total.ToString(),
            ["completedLength"] = task.Downloaded.ToString(),
            ["downloadSpeed"] = ((long)Math.Round(task.Speed)).ToString(),
            ["uploadLength"] = (task.Uploaded ?? 0).ToString(),
            ["uploadSpeed"] = "0",
            ["connections"] = task.Peers.ToString(),
            ["numSeeders"] = task.Peers.ToString(),
            ["seeder"] = "false",
            ["dir"] = string.IsNullOrWhiteSpace(task.Destination)
                ? ""
                : (Path.GetDirectoryName(task.Destination) ?? ""),
            ["files"] = new JsonArray(Files(task))
        };

        if (task.State == DownloadState.Error)
        {
            full["errorCode"] = "1";
            full["errorMessage"] = task.Error ?? "";
        }

        if (keys is null || keys.Count == 0)
        {
            return full;
        }

        var reduced = new JsonObject();
        foreach (var key in keys)
        {
            var name = key?.ToString();
            if (name is not null && full.TryGetPropertyValue(name, out var value))
            {
                reduced[name] = value?.DeepClone();
            }
        }

        return reduced;
    }

    private static string? Text(List<JsonNode?> args, int index)
        => args.Count > index ? args[index]?.ToString() : null;

    private static int ArgInt(List<JsonNode?> args, int index, int fallback)
        => args.Count > index && int.TryParse(args[index]?.ToString(), out var n) ? n : fallback;
}
