using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// GET /schema 的版本化命令契约（shared/contracts/automation-contract.v1.md）。
/// 清单由代码引用生成，避免手抄漂移；保留 Windows 历史字段 ok/version/schema 以兼容老客户端。
/// </summary>
public static class AutomationSchema
{
    public const string Version = "1.0.0";

    /// <summary>与 LoopbackApiServer.Routes.cs 的 /act supported 集合同源。</summary>
    public static readonly string[] KnownActs =
    {
        "pause", "resume", "start", "remove", "delete",
        "start_queue", "stop_queue", "pause_all", "resume_all", "remove_completed"
    };

    /// <summary>与 POST /config 接受的键同源。</summary>
    public static readonly string[] KnownConfigKeys =
    {
        "globalConcurrent", "speedLimit", "downloadDirectory", "conflictPolicy",
        "queueRunning", "proxyMode", "proxyUrl", "proxyBypass", "dnsMode", "dnsEndpoint",
        "dnsFallbackToSystem", "outboundInterface", "resolveSiteLinks",
        "mirrorFailoverEnabled", "mirrorAttemptTimeoutSeconds"
    };

    public static readonly string[] ConflictPolicies = { "ask", "rename", "skip", "overwrite" };

    public static readonly string[] UserVisibleStates =
        { "queued", "downloading", "stopped", "complete", "error" };

    public static readonly string[] Endpoints =
    {
        "GET /ping", "GET /schema", "GET /tasks", "GET /tasks/{id}", "POST /add",
        "POST /pause", "POST /resume", "POST /remove",
        "POST /pause-all", "POST /resume-all", "POST /remove-completed",
        "GET /config", "POST /config", "GET /queues", "POST /queue",
        "POST /priority", "GET /recent", "POST /browser/add", "POST /browser/video",
        "POST /act", "GET /automation", "POST /webhook/test", "GET /events",
        "GET /features", "POST /feature/{name}", "GET /torrents", "GET /torrents/{id}",
        "POST /torrent/select", "POST /torrent/recheck", "POST /torrent/seed"
    };

    public static JsonObject Document() => new()
    {
        ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
        ["$id"] = "https://siphon.local/schema/automation-v1.json",
        ["title"] = "Siphon Automation API",
        ["version"] = Version,
        ["type"] = "object",
        ["ok"] = true,
        ["acts"] = new JsonArray(KnownActs.Select(a => (JsonNode)a).ToArray()),
        ["mcpTools"] = new JsonArray(McpServer.ToolNames.Select(t => (JsonNode)t).ToArray()),
        ["configKeys"] = new JsonArray(KnownConfigKeys.Select(k => (JsonNode)k).ToArray()),
        ["conflictPolicies"] = new JsonArray(ConflictPolicies.Select(p => (JsonNode)p).ToArray()),
        ["definitions"] = new JsonObject
        {
            ["add"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["url"] = new JsonObject { ["type"] = "string", ["format"] = "uri", ["minLength"] = 1 },
                    ["dir"] = new JsonObject { ["type"] = "string" },
                    ["name"] = new JsonObject { ["type"] = "string" },
                    ["category"] = new JsonObject { ["type"] = "string" },
                    ["queue"] = new JsonObject { ["type"] = "string" },
                    ["checksum"] = new JsonObject { ["type"] = "string" },
                    ["later"] = new JsonObject { ["type"] = "boolean" },
                    ["priority"] = new JsonObject { ["type"] = "integer", ["minimum"] = -1, ["maximum"] = 1 },
                    ["out"] = new JsonObject { ["type"] = "string" },
                    ["mirrors"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }
                },
                ["required"] = new JsonArray("url"),
                ["additionalProperties"] = true
            },
            ["listQuery"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["state"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray(UserVisibleStates.Select(s => (JsonNode)s).ToArray())
                    },
                    ["queue"] = new JsonObject { ["type"] = "string" },
                    ["category"] = new JsonObject { ["type"] = "string" },
                    ["query"] = new JsonObject { ["type"] = "string" }
                },
                ["additionalProperties"] = true
            },
            ["taskID"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" }
                },
                ["required"] = new JsonArray("id")
            },
            ["priority"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["id"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" },
                    ["priority"] = new JsonObject { ["type"] = "integer", ["minimum"] = -1, ["maximum"] = 1 }
                },
                ["required"] = new JsonArray("id", "priority")
            }
        },
        // 兼容既有 Windows 客户端的 schema 子对象。
        ["schema"] = new JsonObject
        {
            ["name"] = "Siphon local API",
            ["states"] = new JsonArray(UserVisibleStates.Select(s => (JsonNode)s).ToArray()),
            ["endpoints"] = new JsonArray(Endpoints.Select(e => (JsonNode)e).ToArray())
        }
    };
}
