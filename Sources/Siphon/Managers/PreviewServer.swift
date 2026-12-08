import Foundation
import Network
import Security

/// Loopback HTTP server that lets AVPlayer stream a partially downloaded media
/// file. Requests must come from loopback and carry the per-process preview token:
///
///     GET /preview/<task-uuid>?token=<32 hex>
///
/// `Range` is honoured (206 / 416). Ranges that are not written yet block for up
/// to 30 s (the player behaves like a slow origin), then the connection ends.
///
/// Request parsing lives in `PreviewServer+Request.swift`, the watermark-aware
/// body pump in `PreviewServer+Streaming.swift`; the live byte watermark itself
/// is tracked by `PreviewRegistry`.
public final class PreviewServer {
    public static let defaultPort: UInt16 = 17803

    public let port: UInt16
    public let token: String
    public private(set) var lastError: String?
    public var isRunning: Bool { listener != nil }

    var listener: NWListener?
    let queue = DispatchQueue(label: "Siphon.PreviewServer", attributes: .concurrent)
    let registry: PreviewRegistry

    public init(port: UInt16 = PreviewServer.defaultPort,
                token: String? = nil,
                registry: PreviewRegistry = .shared) {
        self.port = port
        self.token = token ?? PreviewServer.randomToken()
        self.registry = registry
    }

    /// 256 bits from the system CSPRNG. `NSUUID` is documented as random but
    /// not as a cryptographic source; this token guards direct reads of files
    /// on disk, so derive it from `SecRandomCopyBytes` instead.
    public static func randomToken() -> String {
        var bytes = [UInt8](repeating: 0, count: 32)
        let status = bytes.withUnsafeMutableBytes {
            SecRandomCopyBytes(kSecRandomDefault, 32, $0.baseAddress!)
        }
        guard status == errSecSuccess else {
            // CSPRNG failure must never produce an empty (trivially guessable)
            // token; NSUUID is still 122 bits of system randomness.
            return UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
        }
        return bytes.map { String(format: "%02x", $0) }.joined()
    }

    /// Length-independent, branch-free comparison so a guess cannot be refined
    /// byte by byte from response timing.
    public static func constantTimeEqual(_ lhs: String, _ rhs: String) -> Bool {
        let a = Array(lhs.utf8), b = Array(rhs.utf8)
        guard a.count == b.count else { return false }
        var diff: UInt8 = 0
        for i in a.indices { diff |= a[i] ^ b[i] }
        return diff == 0
    }

    public func url(for taskID: UUID) -> URL? {
        URL(string: "http://127.0.0.1:\(port)/preview/\(taskID.uuidString)?token=\(token)")
    }

    /// Synchronous start, kept for tests and non-UI callers.
    ///
    /// **Do not call this from the main thread**: it parks the caller for up to
    /// 1.5 s while the listener reports `.ready`. `DownloadStore` (a `@MainActor`
    /// type) must use `start()`'s async overload instead, or the first
    /// "边下边播" click freezes the UI for that whole window.
    @discardableResult
    public func start() -> Bool {
        let ready = DispatchSemaphore(value: 0)
        var result = false
        // `beginStart` signals exactly once on every terminal path, so the
        // blocking wait below can never hang past its timeout.
        if beginStart(onSettled: { result = $0; ready.signal() }) {
            _ = ready.wait(timeout: .now() + 1.5)
            return result
        }
        return false
    }

    /// Non-blocking start. Awaits the listener's `.ready`/`.failed` transition
    /// without occupying any thread, so it is safe on the main actor.
    @discardableResult
    public func start() async -> Bool {
        await withCheckedContinuation { continuation in
            // The continuation is resumed exactly once by `beginStart`'s settle
            // handler; `beginStart` reports failure synchronously when the
            // listener cannot even be created, in which case it resumes here.
            _ = beginStart(onSettled: { continuation.resume(returning: $0) })
        }
    }

    /// Shared start path. Creates and starts the listener, invoking `onSettled`
    /// exactly once with the outcome — synchronously when creation fails, and
    /// from the listener's state handler otherwise.
    private func beginStart(onSettled: @escaping (Bool) -> Void) -> Bool {
        stop()
        lastError = nil
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = NWEndpoint.hostPort(
            host: .ipv4(.loopback),
            port: NWEndpoint.Port(rawValue: port) ?? .any)
        guard let listener = try? NWListener(using: params) else {
            lastError = "无法创建边下边播监听（端口 \(port) 不可用）"
            onSettled(false)
            return false
        }
        // Guard against a double resume: NWListener can report `.failed` and
        // then be cancelled (which drives more state updates). Only the first
        // terminal transition decides the outcome.
        var settled = false
        let settle: (Bool) -> Void = { [weak self] ok in
            guard !settled else { return }
            settled = true
            if !ok, self?.lastError == nil {
                self?.lastError = "边下边播服务启动超时（端口 \(self?.port ?? 0)）"
            }
            onSettled(ok)
        }
        listener.stateUpdateHandler = { [weak self] state in
            switch state {
            case .ready:
                settle(true)
            case .failed(let error):
                self?.lastError = "边下边播服务启动失败：\(error.localizedDescription)"
                listener.cancel()
                settle(false)
            default:
                break
            }
        }
        listener.newConnectionHandler = { [weak self] conn in
            self?.handle(conn)
        }
        listener.start(queue: queue)
        self.listener = listener
        // Async callers must never hang on a listener that stays `.setup`
        // forever (port held by another process). Give it the same 1.5 s budget
        // the synchronous path had, without blocking a thread.
        DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 1.5) {
            settle(false)
        }
        return true
    }

    public func stop() {
        listener?.cancel()
        listener = nil
    }

    struct ByteRange {
        var start: Int64
        var end: Int64
        var invalid: Bool
    }
}
