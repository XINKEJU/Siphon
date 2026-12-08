import Foundation
import OSLog

let aria2Log = Logger(subsystem: "com.xinkeju.siphon.macos", category: "aria2")

/// Drives aria2 for HTTP/HTTPS/FTP/SFTP/BitTorrent/Metalink/magnet and for every
/// URI front-end that `URINormalizer` rewrites onto those protocols (thunder,
/// WebDAV, IPFS, S3…). Tasks are mapped to aria2 GIDs; progress and state are
/// polled every second and forwarded to the main-actor delegate.
///
/// This file owns the engine's identity, bindings and `DownloadEngine` entry
/// points. Event delivery is split out: the WebSocket listener lives in
/// `Aria2Engine+WebSocket.swift`, the poll loop in `Aria2Engine+Polling.swift`,
/// option translation in `Aria2Engine+Options.swift` and the BitTorrent facade
/// in `Aria2Engine+Torrent.swift`.
public final class Aria2Engine: DownloadEngine {
    public let name = "aria2"
    public let supportedProtocols: Set<DownloadProtocol> =
        Set(DownloadProtocol.allCases.filter { $0.transport == .aria2 })
    public weak var delegate: (any EngineDelegate)?

    let rpc: Aria2RPC
    /// BitTorrent facade used by the five-tab progress window and automation.
    public lazy var torrentBackend: Aria2TorrentBackend = Aria2TorrentBackend(engine: self, rpc: rpc)
    /// GID ↔ task bindings. Touched from submit/adopt (caller context), the
    /// WebSocket notification handler and the poll loop — all different
    /// concurrency domains — so access is serialized by a lock instead of
    /// racing bare dictionaries across actors.
    final class GidMap: @unchecked Sendable {
        private let lock = NSLock()
        private var byTask: [UUID: String] = [:]
        private var byGid: [String: UUID] = [:]

        func bind(task: UUID, gid: String) {
            lock.lock(); defer { lock.unlock() }
            if let old = byTask[task] { byGid.removeValue(forKey: old) }
            byTask[task] = gid
            byGid[gid] = task
        }
        func gid(forTask id: UUID) -> String? {
            lock.lock(); defer { lock.unlock() }
            return byTask[id]
        }
        func task(forGid gid: String) -> UUID? {
            lock.lock(); defer { lock.unlock() }
            return byGid[gid]
        }
        func unbind(task: UUID) {
            lock.lock(); defer { lock.unlock() }
            if let gid = byTask.removeValue(forKey: task) { byGid.removeValue(forKey: gid) }
        }
        func snapshot() -> [String: UUID] {
            lock.lock(); defer { lock.unlock() }
            return byGid
        }
        func allTasks() -> Set<UUID> {
            lock.lock(); defer { lock.unlock() }
            return Set(byTask.keys)
        }
        func clear() {
            lock.lock(); byTask.removeAll(); byGid.removeAll(); lock.unlock()
        }
    }

    let gidMap = GidMap()
    private var pollTask: Task<Void, Never>?
    /// WebSocket event listener (aria2.onDownloadComplete / …). Best-effort: the
    /// 1s poll remains the source of truth, this just shortens the latency between a
    /// real event and the UI reflecting it.
    var wsTask: URLSessionWebSocketTask?
    var wsLoop: Task<Void, Never>?

    public init(endpoint: URL, secret: String = "") {
        self.rpc = Aria2RPC(endpoint: endpoint, secret: secret)
    }

    public func canHandle(_ p: DownloadProtocol) -> Bool { supportedProtocols.contains(p) }

    /// GID currently bound to a task, if any. Used by the torrent backend.
    public func gid(for taskID: UUID) -> String? { gidMap.gid(forTask: taskID) }

    /// Whether this engine instance still has a live GID for the task. After a
    /// restart the new instance only knows the GIDs it adopted from aria2's
    /// session file; calling `resume` without one would silently do nothing.
    public func hasSession(for taskID: UUID) -> Bool { gidMap.gid(forTask: taskID) != nil }

    /// Begin the polling loop and the WebSocket event listener. Call once after
    /// aria2 is bootstrapped. Polling is adaptive: 1s while any tracked download is
    /// active (progress needs polling — aria2 pushes no progress notifications),
    /// 3s idle backoff otherwise; real state changes still arrive instantly via WS.
    public func startPolling() {
        pollTask?.cancel()
        pollTask = Task { [weak self] in
            while !Task.isCancelled {
                let active = await self?.poll() ?? false
                try? await Task.sleep(nanoseconds: active ? 1_000_000_000 : 3_000_000_000)
            }
        }
        startWebSocket()
    }

    public func suspendPolling() {
        pollTask?.cancel()
        pollTask = nil
        stopWebSocket()
    }

    public func submit(_ task: DownloadTask) async throws {
        let opts = Self.makeOptions(task)
        let uri = Self.sanitize(task.source.absoluteString)
        let gid: String
        if task.source.isFileURL {
            // Local .torrent / .metalink documents must go through their dedicated
            // RPC methods; aria2.addUri does not accept a file:// pointer to them.
            switch task.source.pathExtension.lowercased() {
            case "torrent":
                let data = try Data(contentsOf: task.source)
                // 种子元数据能给出精确体积：在交给 aria2 之前先挡住放不下的任务。
                // 已存在的同名文件会从需求中扣除，续传不会被误报。
                if let pending = TorrentProbe.pendingBytes(for: data, destination: task.destination) {
                    try DiskSpaceGuard.ensureCapacity(
                        total: pending, alreadyWritten: 0,
                        directory: task.destination.deletingLastPathComponent())
                }
                gid = try await rpc.addTorrent(data, options: opts)
            case "metalink", "meta4":
                gid = try await rpc.addMetalink(Data(contentsOf: task.source), options: opts)
            default:
                gid = try await rpc.addUri(uri, options: opts)
            }
        } else {
            gid = try await rpc.addUri(uri, options: opts)
        }
        gidMap.bind(task: task.id, gid: gid)
    }

    /// After a relaunch, aria2 reloaded its session file (`--input-file`): the
    /// GIDs of previously incomplete downloads are live again. Bind them back to
    /// Siphon tasks by source URI and force-pause everything — restored tasks are
    /// `.paused`, so nothing may download until the user explicitly resumes.
    ///
    /// Returns the adopted task IDs; the caller marks them as submitted so
    /// `schedule()` resumes the bound GID instead of re-adding the download.
    /// Session GIDs with no matching task (e.g. the task was removed while the
    /// app was closed) stay paused in aria2 — invisible but harmless, and they
    /// keep their place in the session file.
    @discardableResult
    public func adoptPersistedSessions(_ sourcesByTask: [UUID: String]) async -> Set<UUID> {
        try? await rpc.forcePauseAll()
        // forcePauseAll can race a lazily-loaded (--deferred-input) session entry:
        // it starts after the sweep ran. Keep sweeping until aria2 reports nothing
        // active (bounded, so a legitimately active download can't spin forever).
        for _ in 0..<10 {
            guard let active = try? await rpc.tellActive(), !active.isEmpty else { break }
            try? await rpc.forcePauseAll()
            try? await Task.sleep(nanoseconds: 100_000_000)
        }
        var statuses: [[String: Any]] = []
        statuses += (try? await rpc.tellActive()) ?? []
        statuses += (try? await rpc.tellWaiting()) ?? []
        statuses += (try? await rpc.tellStopped()) ?? []
        var adopted: Set<UUID> = []
        for s in statuses {
            guard let gid = s["gid"] as? String else { continue }
            // HTTP-style entries carry the submitted URI on the first file; BT
            // entries expose only their infohash, so magnets match through that.
            let uri = ((s["files"] as? [[String: Any]])?.first?["uris"]
                as? [[String: Any]])?.first?["uri"] as? String ?? ""
            let hash = (s["infoHash"] as? String)?.lowercased()
            guard let taskID = sourcesByTask.first(where: {
                $0.value == uri || (hash != nil && hash == Self.btih(of: $0.value))
            })?.key else { continue }
            gidMap.bind(task: taskID, gid: gid)
            adopted.insert(taskID)
        }
        return adopted
    }

    /// Lowercase hex infohash of a magnet link (`urn:btih:<40 hex>`), nil otherwise.
    static func btih(of uri: String) -> String? {
        guard let range = uri.range(of: "urn:btih:") else { return nil }
        let hex = uri[range.upperBound...].prefix(while: \.isHexDigit).lowercased()
        return hex.count == 40 ? hex : nil
    }

    public func pause(_ id: UUID) async {
        guard let gid = gidMap.gid(forTask: id) else { return }
        try? await rpc.pause(gid)
    }

    public func resume(_ id: UUID) async {
        guard let gid = gidMap.gid(forTask: id) else { return }
        try? await rpc.unpause(gid)
    }

    public func remove(_ id: UUID) async {
        guard let gid = gidMap.gid(forTask: id) else { return }
        try? await rpc.forceRemove(gid)
        gidMap.unbind(task: id)
    }

    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {
        // aria2 uses 0 to mean "unlimited".
        try? await rpc.setMaxOverallDownloadLimit(bytesPerSec ?? 0)
    }

    /// The settings page allows a global concurrency up to 20, but aria2 used
    /// to stay at its bootstrap value of 8. Push the live value over RPC.
    public func setGlobalConcurrent(_ n: Int) async {
        try? await rpc.changeGlobalOption(
            ["max-concurrent-downloads": String(max(1, n))])
    }

    /// Per-task cap via `aria2.changeOption` (`max-download-limit`), keyed off the
    /// task's GID. Folds under the global limit on the aria2 side.
    public func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {
        guard let gid = gidMap.gid(forTask: id) else { return }
        try? await rpc.setPerDownloadLimit(gid, bytesPerSec ?? 0)
    }

    // MARK: - BT file selection

    /// One entry of a multi-file torrent (`aria2.getFiles`).
    public struct BTFile: Sendable, Identifiable, Equatable {
        /// aria2's 1-based file index (the `select-file` key).
        public var index: Int
        public var path: String
        public var length: Int64
        public var selected: Bool
        public var id: Int { index }
        /// Torrent-relative name (last path component of aria2's full path).
        public var displayName: String {
            path.split(separator: "/").last.map(String.init) ?? path
        }
    }
}
