import Foundation

/// OpenAPI 3.1 description of the loopback automation API (`GET /openapi.json`).
///
/// The REST surface already existed, but only as `/schema` — a bespoke shape that
/// no generator understands. FluxDown ships `openapi.json` and AB Download
/// Manager ships `REST-API.yml`; the practical payoff is that a client (or an AI
/// agent) can discover the API without reading Swift, and SDKs can be generated.
///
/// This is a description, not a second implementation: every path below is one
/// `RESTRouter` actually answers. Keep the two in sync — `verify.sh` checks that
/// each declared path appears in the router.
enum OpenAPIDocument {
    struct Route {
        let method: String
        let path: String
        let summary: String
        let tag: String
        /// Name of a `components.schemas` entry, or nil for no request body.
        let body: String?
        let isAsync: Bool
    }

    static let routes: [Route] = [
        .init(method: "get", path: "/tasks", summary: "List every task with live progress",
              tag: "tasks", body: nil, isAsync: false),
        .init(method: "get", path: "/tasks/{id}", summary: "One task by id",
              tag: "tasks", body: nil, isAsync: false),
        .init(method: "get", path: "/recent", summary: "Last 60 rows in the MDM Recent shape",
              tag: "tasks", body: nil, isAsync: false),
        .init(method: "post", path: "/pause", summary: "Pause a task",
              tag: "tasks", body: "TaskID", isAsync: false),
        .init(method: "post", path: "/resume", summary: "Resume a task",
              tag: "tasks", body: "TaskID", isAsync: false),
        .init(method: "post", path: "/remove", summary: "Remove a task from the list",
              tag: "tasks", body: "TaskID", isAsync: false),
        .init(method: "post", path: "/priority", summary: "Set task scheduling priority",
              tag: "tasks", body: "PriorityRequest", isAsync: false),
        .init(method: "post", path: "/pause-all", summary: "Pause every running task",
              tag: "batch", body: nil, isAsync: false),
        .init(method: "post", path: "/resume-all", summary: "Resume every paused task",
              tag: "batch", body: nil, isAsync: false),
        .init(method: "post", path: "/remove-completed", summary: "Drop completed rows",
              tag: "batch", body: nil, isAsync: false),
        .init(method: "get", path: "/queues", summary: "Queue definitions and concurrency",
              tag: "queues", body: nil, isAsync: false),
        .init(method: "post", path: "/queue", summary: "Start or stop a named queue",
              tag: "queues", body: "QueueAction", isAsync: false),
        .init(method: "get", path: "/config", summary: "Current global configuration",
              tag: "config", body: nil, isAsync: false),
        .init(method: "post", path: "/config", summary: "Update global configuration",
              tag: "config", body: "ConfigPatch", isAsync: false),
        .init(method: "get", path: "/schema", summary: "Bespoke command contract (legacy clients)",
              tag: "meta", body: nil, isAsync: false),
        .init(method: "get", path: "/openapi.json", summary: "This document",
              tag: "meta", body: nil, isAsync: true),
        .init(method: "post", path: "/rules", summary: "Browser-capture rules and capability bits",
              tag: "browser", body: "BrowserHello", isAsync: false),
        .init(method: "post", path: "/browser/add", summary: "Hand a browser download to Siphon",
              tag: "browser", body: "BrowserAdd", isAsync: true),
        .init(method: "post", path: "/browser/video", summary: "Resolve a page through yt-dlp",
              tag: "browser", body: "BrowserVideo", isAsync: true),
        .init(method: "post", path: "/video/info", summary: "List media variants for a page",
              tag: "browser", body: "VideoInfo", isAsync: true),
        .init(method: "get", path: "/torrents", summary: "BitTorrent tasks with peer counts",
              tag: "torrent", body: nil, isAsync: true),
        .init(method: "get", path: "/torrents/{id}", summary: "Torrent detail incl. file selection",
              tag: "torrent", body: nil, isAsync: true),
        .init(method: "post", path: "/torrent/select", summary: "Choose which files to download",
              tag: "torrent", body: "TorrentSelect", isAsync: true),
        .init(method: "post", path: "/torrent/rename", summary: "Rename a file inside a torrent",
              tag: "torrent", body: "TorrentRename", isAsync: true),
        .init(method: "post", path: "/torrent/recheck", summary: "Re-verify torrent data",
              tag: "torrent", body: "TaskID", isAsync: true),
        .init(method: "post", path: "/jsonrpc", summary: "aria2-compatible JSON-RPC 2.0",
              tag: "compat", body: nil, isAsync: true),
    ]

    static var document: [String: Any] {
        var paths: [String: Any] = [:]
        for route in routes {
            var operation: [String: Any] = [
                "summary": route.summary,
                "tags": [route.tag],
                "responses": [
                    "200": ["description": "JSON result",
                            "content": ["application/json": ["schema": ["type": "object"]]]],
                    "401": ["description": "Missing or invalid bearer token",
                            "content": ["application/json": ["schema": ["$ref": "#/components/schemas/Error"]]]],
                    "404": ["description": "Unknown path",
                            "content": ["application/json": ["schema": ["$ref": "#/components/schemas/Error"]]]],
                ],
            ]
            var parameters: [[String: Any]] = []
            for name in pathParameters(route.path) {
                parameters.append(["name": name, "in": "path", "required": true,
                                   "schema": ["type": "string"]])
            }
            if !parameters.isEmpty { operation["parameters"] = parameters }
            if let body = route.body {
                operation["requestBody"] = [
                    "required": true,
                    "content": ["application/json": [
                        "schema": ["$ref": "#/components/schemas/\(body)"]]],
                ]
            }
            var existing = paths[route.path] as? [String: Any] ?? [:]
            existing[route.method] = operation
            paths[route.path] = existing
        }

        return [
            "openapi": "3.1.0",
            "info": [
                "title": "Siphon automation API",
                "version": AutomationSchema.version,
                "description": """
                Loopback-only API for the Siphon download manager. Every request must \
                carry `Authorization: Bearer <token>`; the token is shown in Settings → \
                Integration. The same port also serves an aria2-compatible JSON-RPC \
                endpoint at `/jsonrpc`.
                """,
            ],
            "servers": [["url": "http://127.0.0.1:17801", "description": "Local app"]],
            "tags": [
                ["name": "tasks", "description": "Task lifecycle"],
                ["name": "batch", "description": "Bulk operations"],
                ["name": "queues", "description": "Named queues and scheduling"],
                ["name": "config", "description": "Global settings"],
                ["name": "browser", "description": "Browser-extension integration"],
                ["name": "torrent", "description": "BitTorrent specifics"],
                ["name": "compat", "description": "Third-party protocol compatibility"],
                ["name": "meta", "description": "Discovery"],
            ],
            "components": [
                "securitySchemes": [
                    "bearerAuth": ["type": "http", "scheme": "bearer"],
                ],
                "schemas": schemas,
            ],
            "security": [["bearerAuth": []]],
            "paths": paths,
        ]
    }

    private static func pathParameters(_ path: String) -> [String] {
        var names: [String] = []
        var rest = path[...]
        while let open = rest.firstIndex(of: "{"), let close = rest[open...].firstIndex(of: "}") {
            names.append(String(rest[rest.index(after: open)..<close]))
            rest = rest[rest.index(after: close)...]
        }
        return names
    }

    private static let schemas: [String: Any] = [
        "Error": [
            "type": "object",
            "properties": [
                "ok": ["type": "boolean"],
                "code": ["type": "string"],
                "error": ["type": "string"],
            ],
            "required": ["ok"],
        ],
        "TaskID": [
            "type": "object",
            "properties": ["id": ["type": "string", "format": "uuid"]],
            "required": ["id"],
        ],
        "PriorityRequest": [
            "type": "object",
            "properties": [
                "id": ["type": "string", "format": "uuid"],
                "priority": ["type": "integer", "description": "-1 low, 0 normal, 1 high"],
            ],
            "required": ["id", "priority"],
        ],
        "QueueAction": [
            "type": "object",
            "properties": [
                "name": ["type": "string"],
                "action": ["type": "string", "enum": ["start_queue", "stop_queue"]],
            ],
            "required": ["action"],
        ],
        "ConfigPatch": [
            "type": "object",
            "properties": [
                "globalConcurrent": ["type": "integer", "minimum": 1],
                "speedLimit": ["type": "string", "description": "bytes/s, empty clears"],
                "conflictPolicy": ["type": "string"],
                "downloadDirectory": ["type": "string"],
            ],
        ],
        "BrowserHello": [
            "type": "object",
            "properties": [
                "hello": ["type": "boolean"],
                "rules": ["type": "boolean"],
                "v": ["type": "string"],
                "userAgent": ["type": "string"],
                "brands": ["type": "array", "items": ["type": "string"]],
            ],
        ],
        "BrowserAdd": [
            "type": "object",
            "properties": [
                "url": ["type": "string", "format": "uri"],
                "name": ["type": "string"],
                "referrer": ["type": "string"],
                "cookie": ["type": "string"],
                "userAgent": ["type": "string"],
                "finalUrl": ["type": "string"],
            ],
            "required": ["url"],
        ],
        "BrowserVideo": [
            "type": "object",
            "properties": [
                "url": ["type": "string", "format": "uri"],
                "src": ["type": "string"],
                "title": ["type": "string"],
                "referrer": ["type": "string"],
                "cookieJar": ["type": "string"],
            ],
            "required": ["url"],
        ],
        "VideoInfo": [
            "type": "object",
            "properties": [
                "url": ["type": "string", "format": "uri"],
                "quality": ["type": "string"],
            ],
            "required": ["url"],
        ],
        "TorrentSelect": [
            "type": "object",
            "properties": [
                "id": ["type": "string", "format": "uuid"],
                "indexes": ["type": "array", "items": ["type": "integer"]],
            ],
            "required": ["id", "indexes"],
        ],
        "TorrentRename": [
            "type": "object",
            "properties": [
                "id": ["type": "string", "format": "uuid"],
                "index": ["type": "integer"],
                "newPath": ["type": "string"],
            ],
            "required": ["id", "index", "newPath"],
        ],
    ]
}
