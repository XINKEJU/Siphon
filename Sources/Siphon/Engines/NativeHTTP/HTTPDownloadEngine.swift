import Foundation
import CryptoKit
import os
import OSLog

import Foundation
import CryptoKit
import os
import OSLog

let httpEngineLog = Logger(subsystem: "com.xinkeju.siphon.macos", category: "native-http")

/// Native, dependency-free download engine for HTTP/HTTPS/FTP and every URI
/// front-end (`thunder`, `webdav`, `s3`, `ipfs`, …) that `URINormalizer` rewrites
/// onto a plain HTTP(S) request.
///
/// Engine features (borrowed from aria2 / ABD / FluxDown / gopeed / HyperDM):
///  * **Dynamic segmentation with work stealing** — a coordinator hands out byte
///    ranges; finished connections split the largest in-flight range and steal its
///    tail, so slow tails never idle the pool. Written ranges are approved by the
///    coordinator, making mid-flight splits safe.
///  * **Slow start** — connections ramp 2 → 4 → … up to the effective cap instead
///    of opening all at once (gopeed's slowStart model).
///  * **Domain connection policy cache** — servers that reject multi-connection
///    requests (403/429) get a negative cap; healthy servers get a positive hint.
///    Persisted with a 24 h TTL (FluxDown's domain_conn_caps).
///  * **Resumability with pinning** — an atomic sidecar stores ETag /
///    Last-Modified / total size / part cursors; a resume is refused (and restarted
///    cleanly) if the remote file changed (gopeed If-Range pinning + HyperDM
///    sidecar). Every 206 response's Content-Range start is verified; a server
///    that answers 200 to a Range request downgrades to a single stream.
///  * **Typed failures & smart retries** — errors map to `NetFailure` (never
///    string matching); retries use exponential backoff with jitter, reset on
///    progress, wait only on 503/timeouts, and a repeated resume failure restarts
///    from scratch (aria2's resume-failure circuit breaker).
///  * **Checksum verification** — when the task carries a checksum (MD5/SHA-1/
///    SHA-256) the finished file is verified; a mismatch triggers one clean
///    re-download before failing.
public final class HTTPDownloadEngine: DownloadEngine {
    public let name = "native-http"
    public let supportedProtocols: Set<DownloadProtocol> =
        Set(DownloadProtocol.allCases.filter { $0.transport == .native })
    public weak var delegate: (any EngineDelegate)?

    /// 仅用于测试轮询的诊断字段。worker 会写、测试线程会读，所以统一放进
    /// 一个锁里，避免无保护的跨线程读写。
    struct DiagnosticState {
        var segmentCount = 0
        var state: DownloadState = .pending
    }
    let diagnostics = OSAllocatedUnfairLock(initialState: DiagnosticState())

    /// Peak concurrent connections used by the last `submit`.
    public var lastSegmentCount: Int { diagnostics.withLock { $0.segmentCount } }
    /// Last state reported (or about to be reported) to the delegate.
    public var lastState: DownloadState { diagnostics.withLock { $0.state } }

    /// 当前传输的分段快照（包含尚未开始与正在写的位置）。
    public func segmentSnapshot(for id: UUID) -> [SegmentSnapshot] {
        coordinators.withLock { $0[id] }?.snapshot() ?? []
    }

    // Tuning constants (FluxDown segment_advisor.rs, ABD DEFAULT_MIN_PART_SIZE).
    static let minSplit: Int64 = 1_048_576        // a split is only worth ≥ 1 MiB
    static let stealThreshold: Int64 = 2_097_152  // stolen tail must be ≥ 2 MiB
    static let flushThreshold = 1 << 16           // 64 KiB
    // Per-part retry budget is not a constant: it comes from Options → 连接
    // (`DownloadDefaults.maxTries`) and is injected into SegmentCoordinator.
    static let maxResumeAttempts = 3              // circuit breaker (aria2)
    static let maxPieceRepairRounds = 2           // ChunkChecksum re-fetch budget
    static let rampInterval: UInt64 = 2_000_000_000 // slow start doubles every 2 s
    /// Mirrors are only worth probing (HEAD) for multi-source distribution above
    /// this size; below it the sequential failover chain is cheaper.
    static let mirrorProbeMinSize: Int64 = 16 << 20
    /// Multi-NIC aggregation kicks in only for large range-capable downloads.
    static let multiNicMinSize: Int64 = 256 << 20
    static let multiNicKey = "Siphon.multiNic"

    /// A curl worker bound to a secondary network interface, fetching a fixed
    /// byte range into a temp file (FluxDown multi_nic model). The native engine
    /// downloads the head half concurrently on the default route; on failure the
    /// tail falls back to a native pass, so a dead second path costs nothing.
    final class SecondaryPath: @unchecked Sendable {
        let range: Range<Int64>
        let tmp: URL
        let interface: String
        let runner: ExternalRunner
        let task: Task<Bool, Never>

        init?(url: URL, headers: [String: String], range: Range<Int64>,
              directory: URL, interface: String) {
            guard range.lowerBound < range.upperBound else { return nil }
            let curl = Self.curlPath
            guard FileManager.default.isExecutableFile(atPath: curl) else { return nil }
            self.range = range
            self.interface = interface
            let tmp = directory.appendingPathComponent(".siphon-mnic-\(UUID().uuidString).part")
            self.tmp = tmp
            var args = ["--globoff", "--silent", "--show-error", "--fail", "--location",
                        "--connect-timeout", "20",
                        "--interface", interface,
                        "--range", "\(range.lowerBound)-\(range.upperBound - 1)"]
            for (k, v) in headers where !["dir", "out"].contains(k.lowercased()) {
                args += ["--header", "\(k): \(v)"]
            }
            args.append(url.absoluteString)
            let runner = ExternalRunner(executable: URL(fileURLWithPath: curl),
                                        arguments: args, destination: tmp)
            self.runner = runner
            do { try runner.start() } catch {
                httpEngineLog.error("curl mirror probe failed to launch: \(error.localizedDescription, privacy: .public)")
                return nil
            }
            let expected = range.upperBound - range.lowerBound
            self.task = Task { [weak runner] in
                guard let runner else { return false }
                let outcome = await runner.wait()
                let got = ((try? FileManager.default.attributesOfItem(
                    atPath: tmp.path))?[.size] as? NSNumber)?.int64Value ?? 0
                return outcome.exitCode == 0 && got == expected
            }
        }

        func awaitCompletion() async -> Bool { await task.value }
        func cancel() { runner.cancel() }

        static var curlPath: String {
            let configured = ProtocolSettings.load().curlPath.trimmingCharacters(in: .whitespaces)
            if !configured.isEmpty, FileManager.default.isExecutableFile(atPath: configured) {
                return configured
            }
            return "/usr/bin/curl"
        }
    }

    /// One usable source for multi-source segment distribution, with headers
    /// already credential-scoped for that origin (CredentialScope).
    struct MirrorEndpoint {
        let url: URL
        let headers: [String: String]
    }

    final class Job {
        let task: DownloadTask
        /// Per-task speed limit (bytes/s); `nil` = unlimited. Hot-updatable.
        var throttle: TaskThrottler = TaskThrottler()
        /// Active source URL for this attempt (primary or a mirror). Defaults to
        /// `task.source`; overridden by the multi-CDN failover loop.
        var sourceOverride: URL?
        /// Position of this source in the [primary] + mirrors list (diagnostics).
        var mirrorIndex: Int = 0
        /// Headers actually sent, after per-host overrides (User-Agent, …) are merged.
        /// Only written before workers start, so no lock is needed.
        var effectiveHeaders: [String: String]
        var source: URL { sourceOverride ?? task.source }

        /// A form download the browser posted again (MDM's hand-off). Sent as a
        /// single POST stream: ranges are not meaningful for a form response.
        var postBody: String? {
            task.options.first { $0.key.lowercased() == "postdata" }?.value
        }
        var postContentType: String? {
            task.options.first { $0.key.lowercased() == "postcontenttype" }?.value
        }

        /// Terminal outcome of the last transfer, so the failover loop can decide
        /// whether to continue to the next mirror or stop.
        enum Outcome { case completed, failed, paused }

        /// 控制字段会被主线程（pause/resume/remove）与各下载 worker 同时读写，
        /// 必须加锁：否则取消标志可能读到旧值、lastOutcome 可能在判空时撕裂。
        let stateLock = NSLock()
        var _handle: Task<Void, Never>?
        var _cancelled = false
        var _lastOutcome: Outcome?
        var _lowSpeedSince: Date?

        var handle: Task<Void, Never>? {
            get { stateLock.lock(); defer { stateLock.unlock() }; return _handle }
            set { stateLock.lock(); defer { stateLock.unlock() }; _handle = newValue }
        }

        var cancelled: Bool {
            get { stateLock.lock(); defer { stateLock.unlock() }; return _cancelled }
            set { stateLock.lock(); defer { stateLock.unlock() }; _cancelled = newValue }
        }

        var lastOutcome: Outcome? {
            get { stateLock.lock(); defer { stateLock.unlock() }; return _lastOutcome }
            set { stateLock.lock(); defer { stateLock.unlock() }; _lastOutcome = newValue }
        }

        /// 低速计时起点；任一 worker 报告恢复速度后清空。
        var lowSpeedSince: Date? {
            get { stateLock.lock(); defer { stateLock.unlock() }; return _lowSpeedSince }
            set { stateLock.lock(); defer { stateLock.unlock() }; _lowSpeedSince = newValue }
        }

        init(_ t: DownloadTask) {
            task = t
            effectiveHeaders = t.options
        }
    }

    /// Async-safe job table (OSAllocatedUnfairLock instead of NSLock because these
    /// methods are called from async contexts).
    let jobsState = OSAllocatedUnfairLock<[UUID: Job]>(initialState: [:])
    /// 正在传输的分段协调器，供检查器读取实时分段快照。
    let coordinators = OSAllocatedUnfairLock<[UUID: SegmentCoordinator]>(initialState: [:])
    let writeQueue = DispatchQueue(label: "siphon.nativehttp.write")
    let session: URLSession = CredentialScope.makeSession { c in
        c.httpMaximumConnectionsPerHost = 8
        c.timeoutIntervalForRequest = 60
    }

    /// Per-proxy sessions (FluxDown PAC / auto-proxy model). When the system PAC
    /// resolves a host to a proxy, that host's requests run on a dedicated session
    /// carrying the proxy dictionary; `DIRECT` hosts use the default session.
    let proxySessions = OSAllocatedUnfairLock<[String: URLSession]>(initialState: [:])

    func session(for url: URL, task: DownloadTask? = nil) -> URLSession {
        // An explicit per-task proxy (the browser's VPN/proxy extension) wins;
        // an empty dictionary means "direct" and must not fall back to the
        // system proxy, exactly as the browser request did.
        let dict = task.flatMap { Self.proxyOverride(for: $0, url: url) }
            ?? ProxyRouter.shared.proxyDictionary(for: url)
        guard let dict, !dict.isEmpty else { return session }
        let key = dict.sorted { $0.key < $1.key }
            .map { "\($0.key)=\($0.value)" }.joined(separator: "&")
        if let existing = proxySessions.withLock({ $0[key] }) { return existing }
        let s = CredentialScope.makeSession { c in
            c.httpMaximumConnectionsPerHost = 8
            c.timeoutIntervalForRequest = 60
            c.connectionProxyDictionary = dict
        }
        proxySessions.withLock { $0[key] = s }
        return s
    }

    /// Remove hand-off control keys before a request is built. Without this a
    /// `PostData`/`Siphon.Proxy` option would go out as an HTTP header.
    static func wireHeaders(_ headers: [String: String]) -> [String: String] {
        headers.filter { key, _ in
            let k = key.lowercased()
            return !["dir", "out", "postdata", "postcontenttype"].contains(k)
                && !k.hasPrefix("siphon.")
        }
    }

    /// Size reported by the browser's own download, when it had one.
    static func expectedSize(_ task: DownloadTask) -> Int64? {
        guard let raw = task.options.first(where: {
            $0.key.lowercased() == "siphon.expectedsize" })?.value,
              let value = Int64(raw), value > 0 else { return nil }
        return value
    }

    /// The browser's proxy for this task, when it sent one. `nil` means it sent
    /// nothing (use the system's); an empty dictionary means DIRECT.
    static func proxyOverride(for task: DownloadTask, url: URL) -> [String: Any]? {
        func value(_ name: String) -> String? {
            task.options.first { $0.key.lowercased() == name.lowercased() }?.value
        }
        if let pac = value("Siphon.ProxyPac"), !pac.isEmpty {
            for directive in PACResolver(script: pac).resolve(url) {
                switch directive {
                case let .proxy(host, port), let .http(host, port):
                    return ["HTTPProxy": host, "HTTPPort": port,
                            "HTTPSProxy": host, "HTTPSPort": port]
                case let .https(host, port):
                    return ["HTTPSProxy": host, "HTTPSPort": port]
                case let .socks(host, port, _):
                    return ["SOCKSProxy": host, "SOCKSPort": port, "SOCKSEnable": 1]
                case .direct:
                    return [:]
                }
            }
            // A script that errored says nothing; use no proxy rather than
            // silently taking the system's, which the browser did not use.
            return [:]
        }
        guard let raw = value("Siphon.Proxy")?
            .trimmingCharacters(in: .whitespaces), !raw.isEmpty else { return nil }
        if ["direct", "system", "auto_detect"].contains(raw.lowercased()) { return [:] }
        if let parsed = URL(string: raw), let host = parsed.host, let port = parsed.port {
            switch parsed.scheme?.lowercased() {
            case "socks", "socks4", "socks5":
                return ["SOCKSProxy": host, "SOCKSPort": port, "SOCKSEnable": 1]
            case "https":
                return ["HTTPSProxy": host, "HTTPSPort": port]
            default:
                return ["HTTPProxy": host, "HTTPPort": port,
                        "HTTPSProxy": host, "HTTPSPort": port]
            }
        }
        let parts = raw.split(separator: ":")
        if parts.count == 2, let port = Int(parts[1]) {
            let host = String(parts[0])
            return ["HTTPProxy": host, "HTTPPort": port,
                    "HTTPSProxy": host, "HTTPSPort": port]
        }
        return [:]
    }

    public init() {}

    static let debug = ProcessInfo.processInfo.environment["SIPHON_HTTP_DEBUG"] != nil
    func dbg(_ s: String) {
        if Self.debug { print("[http-engine] \(s)") }
    }

    public func canHandle(_ p: DownloadProtocol) -> Bool { supportedProtocols.contains(p) }

    public func setGlobalSpeedLimit(_ bytesPerSec: Int64?) async {
        SpeedLimitController.shared.setLimit(bytesPerSec)
    }

    /// Hot-updatable per-task speed limit (bytes/s), like persepolis' limitSpeed.
    public func setTaskSpeedLimit(_ id: UUID, bytesPerSec: Int64?) async {
        jobsState.withLock { $0[id]?.throttle.setLimit(bytesPerSec) }
    }

    public func submit(_ task: DownloadTask) async throws {
        dbg("submit \(task.source)")
        let job = Job(task)
        jobsState.withLock { $0[task.id] = job }
        job.handle = Task { [weak self] in
            await self?.run(job)
        }
    }

    public func pause(_ id: UUID) async {
        dbg("pause \(id)")
        let job = jobsState.withLock { $0[id] }
        job?.cancelled = true
        let handle = job?.handle
        handle?.cancel()
        // Unwind the old run fully before reporting: the unwind path writes the
        // sidecar checkpoint, and coordinator cursors must not be saved while a
        // writeChunk is still in flight (they run ahead of the disk).
        await handle?.value
        await report(.paused, for: id)
    }

    public func resume(_ id: UUID) async {
        dbg("resume \(id)")
        guard let job = jobsState.withLock({ $0[id] }) else { return }
        job.cancelled = false
        let old = job.handle
        job.handle = Task { [weak self] in
            // The previous run must fully unwind before a new coordinator
            // touches the same .part file — two concurrent writers corrupt the
            // sidecar bookkeeping and each other's bytes.
            await old?.value
            await self?.run(job)
        }
    }

    public func remove(_ id: UUID) async {
        let job = jobsState.withLock { $0.removeValue(forKey: id) }
        if let job {
            job.cancelled = true
            job.handle?.cancel()
            // 从列表移除只清理未完成的中途数据（.part / 续传 sidecar）；
            // 成品 destination 永远不在这里删——删除文件是 removeAndDelete 的职责，
            // 且应走废纸篓，不能因为 lastOutcome 未及时标记就静默 unlink 成品。
            let writing = writingURL(for: job.task.destination)
            try? FileManager.default.removeItem(at: writing)
            Sidecar.clear(for: writing)
            Sidecar.clear(for: job.task.destination)
        }
    }

}
