import Foundation

/// aria2-compatible JSON-RPC front end (`POST /jsonrpc`).
///
/// Why: a large share of the download-manager ecosystem speaks aria2's RPC —
/// AriaNg, Motrix's web extension, browser add-ons, CI scripts, dozens of CLIs.
/// Siphon already has a REST surface, MCP and MDXP; this adapter maps the aria2
/// method names onto the same `DownloadStore` so those clients work without the
/// user installing aria2 or switching tools.
///
/// Deliberate limits, so callers are not misled:
/// - `gid` is derived from the task UUID (first 16 hex digits, upper-cased),
///   not from aria2's own allocator. It is stable for the life of the task.
/// - Bit-torrent-only methods (`aria2.addTorrent`, peer listings) are not
///   implemented; they answer `-32601` rather than pretending.
/// - `split` / `max-connection-per-server` are accepted but ignored: the native
///   engine sizes its own connection pool (`SegmentAdvisor`). Reporting a
///   different number back would be a lie, so they simply do not appear in
///   `tellStatus`.
@MainActor
enum Aria2CompatRouter {
    // MARK: - gid mapping

    static func gid(for id: UUID) -> String { Aria2CompatMapping.gid(for: id) }

    static func taskID(forGID gid: String, in store: DownloadStore) -> UUID? {
        let wanted = gid.uppercased()
        return store.tasks.first { Self.gid(for: $0.id) == wanted }?.id
    }

    // MARK: - entry point

    static func handle(body: Data, store: DownloadStore) async -> Data {
        guard let request = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any],
              let method = request["method"] as? String else {
            return encode(error(id: nil, code: -32600, message: "invalid request"))
        }
        let id = request["id"]
        var params = request["params"] as? [Any] ?? []
        // AriaNg and friends put the RPC secret in the first param even when the
        // HTTP layer already authenticated us. Accept and drop it.
        if let first = params.first as? String, first.hasPrefix("token:") {
            params.removeFirst()
        }

        if method == "system.multicall" {
            // Each entry is its own {methodName, params}. Answered as an array of
            // single-value arrays, which is what aria2 returns.
            let calls = params.first as? [[String: Any]] ?? []
            var results: [Any] = []
            for call in calls {
                guard let name = call["methodName"] as? String else {
                    results.append([["code": -32600, "message": "invalid request"]])
                    continue
                }
                let sub = call["params"] as? [Any] ?? []
                let data = await dispatch(method: name, params: sub, store: store)
                results.append(extractResult(data))
            }
            return encode(["jsonrpc": "2.0", "id": id ?? NSNull(), "result": results])
        }

        let payload = await dispatch(method: method, params: params, store: store)
        guard var reply = (try? JSONSerialization.jsonObject(with: payload)) as? [String: Any] else {
            return encode(error(id: id, code: -32603, message: "internal error"))
        }
        reply["jsonrpc"] = "2.0"
        reply["id"] = id ?? NSNull()
        return encode(reply)
    }

    /// `system.multicall` wraps each result as `[value]` or a raw error object.
    private static func extractResult(_ data: Data) -> Any {
        guard let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            return NSNull()
        }
        if let result = object["result"] { return [result] }
        if let error = object["error"] { return error }
        return NSNull()
    }

    private static func dispatch(method: String, params: [Any], store: DownloadStore) async -> Data {
        func ok(_ result: Any) -> Data { encode(["result": result]) }
        func fail(_ code: Int, _ message: String) -> Data {
            encode(["error": ["code": code, "message": message]])
        }

        switch method {
        case "aria2.getVersion":
            return ok(["version": Aria2CompatMapping.reportedVersion,
                       "enabledFeatures": ["Async DNS", "BitTorrent", "Firefox3 Cookie",
                                           "GZip", "HTTPS", "Message Digest", "Metalink",
                                           "XML-RPC", "SFTP"]])

        case "aria2.getSessionInfo":
            return ok(["sessionId": UUID().uuidString])

        case "system.listMethods":
            return ok(Self.methods)

        case "aria2.getGlobalStat":
            return ok(globalStat(store))

        case "aria2.getGlobalOption":
            return ok(["max-overall-download-limit": store.speedLimitText,
                       "dir": store.downloadDirectory.path,
                       "max-concurrent-downloads": String(store.queues.globalConcurrent)])

        case "aria2.changeGlobalOption":
            guard let options = params.first as? [String: Any] else {
                return fail(-32602, "params must be an object")
            }
            if let limit = options["max-overall-download-limit"] as? String {
                store.applySpeedLimit(limit)
            }
            return ok("OK")

        case "aria2.addUri":
            guard let urls = params.first as? [String], let first = urls.first else {
                return fail(-32602, "first param must be a non-empty array of URIs")
            }
            let options = params.count > 1 ? (params[1] as? [String: Any] ?? [:]) : [:]
            let headerOptions = Aria2CompatMapping.headerOptions(from: options)
            var directory: URL?
            if let dir = options["dir"] as? String, !dir.isEmpty {
                directory = URL(fileURLWithPath: (dir as NSString).expandingTildeInPath,
                                isDirectory: true)
            }
            // `out` may contain a path; only the last component is honoured so a
            // remote caller cannot walk out of the download directory.
            let name = Aria2CompatMapping.safeFileName(fromOut: options["out"] as? String)
            await store.addNormalized(urlString: first,
                                      name: name,
                                      options: headerOptions,
                                      mirrors: Array(urls.dropFirst()),
                                      directory: directory)
            // `addNormalized` returns Void; the task that matches this source and
            // was created most recently is the one we just added.
            guard let added = store.tasks.last(where: {
                $0.source.absoluteString == first || $0.origin == first
            }) else {
                return fail(-1, "could not enqueue \(first)")
            }
            return ok(gid(for: added.id))

        case "aria2.tellStatus":
            guard let gid = params.first as? String, let id = taskID(forGID: gid, in: store),
                  let task = store.tasks.first(where: { $0.id == id }) else {
                return fail(-1, "GID \(params.first ?? "") is not found")
            }
            return ok(statusPayload(task))

        case "aria2.tellActive":
            let keys = params.first as? [String] ?? []
            return ok(store.tasks.filter { $0.state == .active }
                .map { reduce(statusPayload($0), to: keys) })

        case "aria2.tellWaiting":
            let offset = max(0, (params.first as? Int) ?? 0)
            let count = max(0, (params.count > 1 ? params[1] as? Int : nil) ?? 1_000)
            let waiting = store.tasks.filter { $0.state == .pending || $0.state == .paused }
            let keys = params.count > 2 ? (params[2] as? [String] ?? []) : []
            let page = waiting.dropFirst(offset).prefix(count)
            return ok(page.map { reduce(statusPayload($0), to: keys) })

        case "aria2.tellStopped":
            let offset = max(0, (params.first as? Int) ?? 0)
            let count = max(0, (params.count > 1 ? params[1] as? Int : nil) ?? 1_000)
            let stopped = store.tasks.filter { $0.state == .completed || $0.state == .error }
            let keys = params.count > 2 ? (params[2] as? [String] ?? []) : []
            return ok(stopped.dropFirst(offset).prefix(count).map { reduce(statusPayload($0), to: keys) })

        case "aria2.getFiles":
            guard let gid = params.first as? String, let id = taskID(forGID: gid, in: store),
                  let task = store.tasks.first(where: { $0.id == id }) else {
                return fail(-1, "GID \(params.first ?? "") is not found")
            }
            return ok(filesPayload(task))

        case "aria2.pause":
            guard let gid = params.first as? String, let id = taskID(forGID: gid, in: store) else {
                return fail(-1, "GID \(params.first ?? "") is not found")
            }
            store.pause(id)
            return ok(gid)

        case "aria2.forcePause", "aria2.unpause", "aria2.forceUnpause":
            guard let gid = params.first as? String, let id = taskID(forGID: gid, in: store) else {
                return fail(-1, "GID \(params.first ?? "") is not found")
            }
            if method.contains("npause") { store.resume(id) } else { store.pause(id) }
            return ok(gid)

        case "aria2.remove", "aria2.forceRemove":
            guard let gid = params.first as? String, let id = taskID(forGID: gid, in: store) else {
                return fail(-1, "GID \(params.first ?? "") is not found")
            }
            store.remove(id)
            return ok(gid)

        case "aria2.pauseAll":
            for t in store.tasks where t.state == .active || t.state == .pending {
                store.pause(t.id)
            }
            return ok("OK")

        case "aria2.unpauseAll":
            for t in store.tasks where t.state == .paused { store.resume(t.id) }
            return ok("OK")

        case "aria2.purgeDownloadResult":
            store.removeCompleted()
            return ok("OK")

        case "aria2.removeDownloadResult":
            guard let gid = params.first as? String, let id = taskID(forGID: gid, in: store) else {
                return fail(-1, "GID \(params.first ?? "") is not found")
            }
            store.remove(id)
            return ok("OK")

        case "aria2.saveSession":
            store.save()
            return ok("OK")

        default:
            return fail(-32601, "method \(method) is not supported by Siphon")
        }
    }

    static let methods: [String] = [
        "aria2.addUri", "aria2.tellStatus", "aria2.tellActive", "aria2.tellWaiting",
        "aria2.tellStopped", "aria2.getFiles", "aria2.getGlobalStat", "aria2.getGlobalOption",
        "aria2.changeGlobalOption", "aria2.pause", "aria2.forcePause", "aria2.unpause",
        "aria2.forceUnpause", "aria2.remove", "aria2.forceRemove", "aria2.pauseAll",
        "aria2.unpauseAll", "aria2.purgeDownloadResult", "aria2.removeDownloadResult",
        "aria2.getVersion", "aria2.getSessionInfo", "aria2.saveSession",
        "system.listMethods", "system.multicall"
    ]

    // MARK: - payloads

    static func aria2Status(_ state: DownloadState) -> String {
        switch state {
        case .active: return "active"
        case .pending: return "waiting"
        case .paused: return "paused"
        case .completed: return "complete"
        case .error: return "error"
        case .removed: return "removed"
        }
    }

    private static func statusPayload(_ task: DownloadTask) -> [String: Any] {
        var payload: [String: Any] = [
            "gid": gid(for: task.id),
            "status": aria2Status(task.state),
            "totalLength": String(task.progress.totalBytes),
            "completedLength": String(task.progress.downloadedBytes),
            "downloadSpeed": String(task.progress.speedBytesPerSec),
            "uploadLength": String(task.progress.uploadedBytes ?? 0),
            "uploadSpeed": String(task.progress.uploadSpeedBytesPerSec ?? 0),
            "connections": String(task.progress.connectedPeers),
            "numSeeders": String(task.progress.connectedPeers),
            "seeder": task.progress.uploadSpeedBytesPerSec != nil ? "true" : "false",
            "dir": task.destination.deletingLastPathComponent().path,
            "files": filesPayload(task),
        ]
        if let error = task.errorDescription {
            payload["errorCode"] = "1"
            payload["errorMessage"] = error
        }
        return payload
    }

    private static func filesPayload(_ task: DownloadTask) -> [[String: Any]] {
        [["index": "1",
          "path": task.destination.path,
          "length": String(task.progress.totalBytes),
          "completedLength": String(task.progress.downloadedBytes),
          "selected": "true"]]
    }

    /// aria2 lets callers ask for a subset of keys; an empty list means "all".
    private static func reduce(_ payload: [String: Any], to keys: [String]) -> [String: Any] {
        guard !keys.isEmpty else { return payload }
        return payload.filter { keys.contains($0.key) }
    }

    private static func globalStat(_ store: DownloadStore) -> [String: Any] {
        let active = store.tasks.filter { $0.state == .active }
        let waiting = store.tasks.filter { $0.state == .pending || $0.state == .paused }
        let stopped = store.tasks.filter { $0.state == .completed || $0.state == .error }
        return [
            "downloadSpeed": String(active.reduce(Int64(0)) { $0 + $1.progress.speedBytesPerSec }),
            "uploadSpeed": String(active.reduce(Int64(0)) { $0 + ($1.progress.uploadSpeedBytesPerSec ?? 0) }),
            "numActive": String(active.count),
            "numWaiting": String(waiting.count),
            "numStopped": String(stopped.count),
            "numStoppedTotal": String(stopped.count),
        ]
    }


    private static func encode(_ object: [String: Any]) -> Data {
        (try? JSONSerialization.data(withJSONObject: object))
            ?? Data(#"{"jsonrpc":"2.0","error":{"code":-32603,"message":"encode failed"}}"#.utf8)
    }

    private static func error(id: Any?, code: Int, message: String) -> [String: Any] {
        ["jsonrpc": "2.0",
         "id": id ?? NSNull(),
         "error": ["code": code, "message": message]]
    }
}
