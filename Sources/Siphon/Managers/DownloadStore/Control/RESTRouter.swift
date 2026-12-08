import Foundation

/// 回环 REST API 的路由表：只做「路径 → Store 动作」的翻译，不含业务规则。
///
/// 与 `NativeMessagingServer` 的分工：同步路径走 `handle`，需要 await 的
/// （torrent 快照、yt-dlp 解析）走 `handleAsync`；未识别的路径返回 404 语义。
/// 持有 `unowned` 的 store：服务器生命周期不会长于 App。
@MainActor
final class RESTRouter {
    unowned let store: DownloadStore

    init(store: DownloadStore) {
        self.store = store
    }

    /// GET  /tasks                 — task list snapshot
    /// GET  /recent                — MDM contract: last 60 rows, no local paths
    /// POST /pause /resume /remove {"id":"uuid"}
    /// POST /add                   — handled above via onURL
    func handle(method: String, path: String, body: Data) -> Data {
        func reply(_ dict: [String: Any]) -> Data {
            (try? JSONSerialization.data(withJSONObject: dict)) ?? Data(#"{"ok":false}"#.utf8)
        }
        // Machine-readable code next to the legacy human string: existing
        // clients keep reading `error`, new ones branch on `code`.
        func fail(_ code: String, _ message: String) -> Data {
            reply(["ok": false, "code": code, "error": message])
        }
        switch (method, path) {
        case ("GET", "/schema"):
            // The versioned contract the CLI, REST, MCP and remote clients share.
            return reply(["ok": true, "schema": AutomationSchema.document,
                          "version": AutomationSchema.version])
        case ("POST", "/rules"), ("GET", "/rules"):
            // `hello` and `rules` ask the same question; `hello` additionally
            // proves the extension reached us (recorded for Settings).
            let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:]
            let browser = BrowserCaptureRules.browserName(
                userAgent: json["userAgent"] as? String,
                brands: json["brands"] as? [String] ?? [])
            if json["hello"] as? Bool == true || json["rules"] as? Bool == true {
                BrowserCaptureRules.noteSeen(browser: browser,
                                             version: json["v"] as? String ?? "")
            }
            return reply(BrowserCaptureRules.answer(
                browser: browser,
                appVersion: MDMProduct.version,
                integrationOn: store.browserCaptureEnabled))
        case ("POST", "/browser/add"):
            guard let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] else {
                return fail("invalid_params", "malformed json")
            }
            return reply(store.mdmBrowserAdd(json))
        case ("POST", "/extension-seen"):
            let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:]
            let browser = (json["browser"] as? String) ?? BrowserCaptureRules.browserName(
                userAgent: json["userAgent"] as? String,
                brands: json["brands"] as? [String] ?? [])
            BrowserCaptureRules.noteSeen(browser: browser,
                                         version: json["version"] as? String ?? "")
            return reply(["ok": true, "seen": BrowserCaptureRules.seenSummary()])
        case ("POST", "/act"):
            let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:]
            let act = json["act"] as? String ?? ""
            let known: Set<String> = ["pause", "resume", "start", "remove", "delete",
                                      "start_queue", "stop_queue"]
            guard known.contains(act) else {
                return reply(["ok": true, "act": ["done": false, "why": "unsupported"]])
            }
            let ids = (json["id"] as? String).map { [$0] }
            store.performMDMAction(act, ids: ids)
            return reply(["ok": true, "act": ["done": true]])
        case ("GET", "/recent"):
            let encoder = JSONEncoder()
            encoder.dateEncodingStrategy = .iso8601
            let data = (try? encoder.encode(store.mdmRecentAnswer())) ?? Data(#"{"ok":false}"#.utf8)
            return data
        case ("GET", "/tasks"):
            let list = store.tasks.map { t -> [String: Any] in
                ["id": t.id.uuidString, "name": t.name, "url": t.source.absoluteString,
                 "state": t.state.rawValue, "priority": t.priority,
                 "downloaded": t.progress.downloadedBytes, "total": t.progress.totalBytes]
            }
            return reply(["ok": true, "tasks": list])
        case ("GET", let p) where p.hasPrefix("/tasks/"):
            guard let id = UUID(uuidString: String(p.dropFirst("/tasks/".count))),
                  let t = store.tasks.first(where: { $0.id == id }) else {
                return fail("not_found", "task not found")
            }
            return reply(["ok": true, "task": [
                "id": t.id.uuidString, "name": t.name, "url": t.source.absoluteString,
                "state": t.state.rawValue, "queue": t.queueName,
                "priority": t.priority,
                "destination": t.destination.path,
                "downloaded": t.progress.downloadedBytes, "total": t.progress.totalBytes,
                "speed": t.progress.speedBytesPerSec, "peers": t.progress.connectedPeers,
                "error": t.errorDescription ?? ""
            ]])
        case ("POST", "/pause-all"):
            for t in store.tasks where t.state == .active || t.state == .pending { store.pause(t.id) }
            return reply(["ok": true])
        case ("POST", "/resume-all"):
            for t in store.tasks where t.state == .paused { store.resume(t.id) }
            return reply(["ok": true])
        case ("POST", "/remove-completed"):
            store.removeCompleted()
            return reply(["ok": true])
        case ("GET", "/queues"):
            return reply(["ok": true, "globalConcurrent": store.queues.globalConcurrent,
                          "queues": store.queues.queues.map { q -> [String: Any] in
                              ["name": q.name, "maxConcurrent": q.maxConcurrent,
                               "sequential": q.isSequential,
                               "priority": q.priority, "speedLimit": q.speedLimit,
                               "startHour": q.startHour ?? -1, "endHour": q.endHour ?? -1]
                          }])
        case ("POST", "/queue"):
            let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:]
            let name = (json["name"] as? String).flatMap { $0.isEmpty ? nil : $0 }
            switch json["action"] as? String {
            case "start_queue": store.startQueue(name)
            case "stop_queue": store.stopQueue(name)
            default: return fail("invalid_params", "unknown queue action")
            }
            return reply(["ok": true])
        case ("GET", "/config"):
            return reply(configPayload())
        case ("POST", "/config"):
            guard let json = try? JSONSerialization.jsonObject(with: body) as? [String: Any] else {
                return fail("invalid_params", "malformed json")
            }
            if let n = json["globalConcurrent"] as? Int { store.queues.setGlobalConcurrent(n) }
            if let limit = json["speedLimit"] as? String { store.applySpeedLimit(limit) }
            if let raw = json["conflictPolicy"] as? String,
               let policy = ConflictPolicy(rawValue: raw) {
                UserDefaults.standard.set(policy.rawValue, forKey: ConflictPolicy.defaultsKey)
            }
            if let dir = json["downloadDirectory"] as? String, !dir.isEmpty {
                store.downloadDirectory = URL(fileURLWithPath: (dir as NSString).expandingTildeInPath,
                                        isDirectory: true)
            }
            return reply(configPayload())
        case ("POST", "/pause"), ("POST", "/resume"), ("POST", "/remove"):
            guard let json = try? JSONSerialization.jsonObject(with: body) as? [String: Any],
                  let idString = json["id"] as? String, let id = UUID(uuidString: idString) else {
                return fail("invalid_params", "missing id")
            }
            switch path {
            case "/pause": store.pause(id)
            case "/resume": store.resume(id)
            case "/remove": store.remove(id)
            default: break
            }
            return reply(["ok": true])
        case ("POST", "/priority"):
            guard let json = try? JSONSerialization.jsonObject(with: body) as? [String: Any],
                  let idString = json["id"] as? String, let id = UUID(uuidString: idString),
                  let priority = json["priority"] as? Int,
                  store.tasks.contains(where: { $0.id == id }) else {
                return fail("invalid_params", "missing id or priority")
            }
            store.setTaskPriority(id, priority)
            return reply(["ok": true])
        default:
            return fail("not_found", "not found")
        }
    }

    /// Async REST surface. Torrent snapshots and yt-dlp resolution cannot run
    /// inside the synchronous `handleRESTAPI` hop without blocking the main
    /// actor, so `NativeMessagingServer` routes these paths here instead.
    /// Returns nil for any path it does not own (server answers 404).
    @MainActor
    func handleAsync(method: String, path: String, body: Data) async -> Data? {
        func reply(_ dict: [String: Any]) -> Data {
            (try? JSONSerialization.data(withJSONObject: dict)) ?? Data(#"{"ok":false}"#.utf8)
        }
        func fail(_ code: String, _ message: String) -> Data {
            reply(["ok": false, "code": code, "error": message])
        }
        func isTorrent(_ t: DownloadTask) -> Bool {
            t.protocol == .bittorrent || t.protocol == .magnet
        }

        switch (method, path) {
        case ("POST", "/jsonrpc"):
            // aria2-compatible JSON-RPC. AriaNg, Motrix's web extension and a
            // long tail of scripts speak this instead of our REST shape; the
            // adapter maps method names onto the same store. The bearer token is
            // already enforced by the transport before we get here.
            return await Aria2CompatRouter.handle(body: body, store: store)
        case ("GET", "/openapi.json"):
            return (try? JSONSerialization.data(withJSONObject: OpenAPIDocument.document))
                ?? Data(#"{"ok":false}"#.utf8)
        case ("POST", "/browser/add"):
            // Wait for the real enqueue result: the browser only cancels its
            // own copy after seeing ok, so a failure here must be reported as
            // ok:false rather than promised before normalisation runs.
            guard let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] else {
                return fail("invalid_params", "malformed json")
            }
            return reply(await store.mdmBrowserAddAsync(json))
        case ("POST", "/browser/video"):
            // The floating button over a video: resolve the page with yt-dlp,
            // then enqueue. Waits for the real result so the button reports what
            // happened (`no-ytdlp` / `unresolved` / `drm`), not a generic ok.
            guard let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] else {
                return fail("invalid_params", "malformed json")
            }
            return reply(await store.mdmBrowserVideoAsync(json))
        case ("POST", "/video/info"):
            guard let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any],
                  let urlString = json["url"] as? String, !urlString.isEmpty else {
                return fail("invalid_params", "missing url")
            }
            let quality = (json["quality"] as? String)
                .flatMap(YtDlpResolver.Quality.init(rawValue:)) ?? .auto
            do {
                let medias = try await YtDlpResolver.resolveForDownload(urlString,
                                                                       quality: quality)
                return reply(["ok": true, "media": medias.map { m -> [String: Any] in
                    ["url": m.url, "title": m.title, "ext": m.ext ?? "",
                     "pageUrl": m.pageURL ?? "", "selector": m.selector ?? ""]
                }])
            } catch {
                return fail("upstream_failure", error.localizedDescription)
            }
        case ("GET", "/torrents"):
            let list = store.tasks.filter(isTorrent).map { t -> [String: Any] in
                ["id": t.id.uuidString, "name": t.name, "state": t.state.rawValue,
                 "downloaded": t.progress.downloadedBytes, "total": t.progress.totalBytes,
                 "speed": t.progress.speedBytesPerSec, "peers": t.progress.connectedPeers]
            }
            return reply(["ok": true, "torrents": list])
        case ("GET", let p) where p.hasPrefix("/torrents/"):
            guard let id = UUID(uuidString: String(p.dropFirst("/torrents/".count))),
                  let task = store.tasks.first(where: { $0.id == id }), isTorrent(task) else {
                return fail("not_found", "torrent not found")
            }
            let snap = await store.torrentSnapshot(for: id)
            return reply(["ok": true, "torrent": [
                "id": id.uuidString, "name": snap.name, "infoHash": snap.infoHash ?? "",
                "totalSize": snap.totalSize, "downloaded": snap.downloaded,
                "uploaded": snap.uploaded, "downloadSpeed": snap.downloadSpeed,
                "uploadSpeed": snap.uploadSpeed, "seeders": snap.seeders,
                "leechers": snap.leechers, "shareRatio": snap.shareRatio,
                "isSequential": snap.isSequential,
                "files": snap.files.map { f -> [String: Any] in
                    ["index": f.index, "path": f.path, "length": f.length,
                     "completed": f.completed, "selected": f.selected,
                     "priority": f.priority]
                },
            ]])
        case ("POST", "/torrent/select"):
            guard let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any],
                  let idString = json["id"] as? String, let id = UUID(uuidString: idString),
                  let indexes = json["indexes"] as? [Int], !indexes.isEmpty else {
                return fail("invalid_params", "missing id or indexes")
            }
            let applied = await store.applyBTFileSelection(id, indexes: indexes)
            return applied ? reply(["ok": true]) : fail("conflict", "selection rejected")
        case ("POST", "/torrent/rename"):
            guard let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any],
                  let idString = json["id"] as? String, let id = UUID(uuidString: idString),
                  let index = json["index"] as? Int,
                  let newPath = json["newPath"] as? String, !newPath.isEmpty else {
                return fail("invalid_params", "missing id, index or newPath")
            }
            guard let backend = store.torrentBackend else { return fail("upstream_failure", "torrent backend unavailable") }
            do {
                try await backend.renameFile(taskID: id, index: index, newPath: newPath)
                return reply(["ok": true])
            } catch {
                return fail("upstream_failure", error.localizedDescription)
            }
        case ("POST", "/torrent/recheck"):
            guard let json = (try? JSONSerialization.jsonObject(with: body)) as? [String: Any],
                  let idString = json["id"] as? String, let id = UUID(uuidString: idString) else {
                return fail("invalid_params", "missing id")
            }
            do {
                try await store.recheckTorrent(id)
                return reply(["ok": true])
            } catch {
                return fail("upstream_failure", error.localizedDescription)
            }
        default:
            return nil
        }
    }

    private func configPayload() -> [String: Any] {
        ["ok": true, "config": [
            "downloadDirectory": store.downloadDirectory.path,
            "globalConcurrent": store.queues.globalConcurrent,
            "speedLimit": store.speedLimitText,
            "conflictPolicy": ConflictPolicy.current.rawValue
        ]]
    }
}
