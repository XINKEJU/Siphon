import Foundation
import CryptoKit

/// Thread-safe idempotency cache shared by the automation service and the
/// loopback HTTP transport. Defined beside the transport so the transport tests
/// (which compile this file alone) see the same type. `NSLock` instead of an
/// actor so the server's private queue can consult it synchronously.
public final class AutomationIdempotency: @unchecked Sendable {
    public enum Lookup {
        case miss
        case conflict
        case hit(Data)
    }

    private struct Record: Codable {
        let principal: String
        let key: String
        let requestHash: String
        let response: Data
        let createdAt: Date
    }

    private var cache: [String: Record] = [:]
    private let limit = 256
    private let lock = NSLock()
    /// Where replays are persisted so a restarted app still answers a retried
    /// key instead of re-running the write. `nil` in tests.
    private let persistURL: URL?
    private let saveQueue = DispatchQueue(label: "siphon.idempotency.persist", qos: .utility)

    public init(persistURL: URL? = nil) {
        self.persistURL = persistURL
    }

    /// Stable fingerprint for a request body.
    public static func requestHash(_ text: String) -> String {
        SHA256.hash(data: Data(text.utf8)).map { String(format: "%02x", $0) }.joined()
    }

    /// Same key + same hash → the cached response. Same key + different hash →
    /// conflict. Different/absent key → miss.
    public func lookup(principal: String, key: String, requestHash: String) -> Lookup {
        lock.lock()
        defer { lock.unlock() }
        guard let record = cache["\(principal):\(key)"] else { return .miss }
        return record.requestHash == requestHash ? .hit(record.response) : .conflict
    }

    public func record(principal: String, key: String, requestHash: String, response: Data) {
        lock.lock()
        cache["\(principal):\(key)"] = Record(principal: principal, key: key,
                                              requestHash: requestHash,
                                              response: response, createdAt: Date())
        if cache.count > limit {
            let sorted = cache.sorted { $0.value.createdAt < $1.value.createdAt }
            for item in sorted.prefix(cache.count - limit) {
                cache.removeValue(forKey: item.key)
            }
        }
        lock.unlock()
        schedulePersist()
    }

    /// Snapshot and write off the caller's queue: `record` runs on the transport
    /// queue, and a synchronous write there would stall the HTTP reply.
    private func schedulePersist() {
        guard let persistURL else { return }
        saveQueue.async { [weak self] in
            guard let self, let data = self.encoded() else { return }
            // The writer owns its directory: `dataDirectory()` only resolves the
            // path, and a missing folder used to make this a silent no-op.
            try? FileManager.default.createDirectory(at: persistURL.deletingLastPathComponent(),
                                                    withIntermediateDirectories: true)
            try? data.write(to: persistURL, options: .atomic)
        }
    }

    func load(_ data: Data) {
        guard let records = try? JSONDecoder().decode([Record].self, from: data) else { return }
        lock.lock()
        defer { lock.unlock() }
        for r in records { cache["\(r.principal):\(r.key)"] = r }
    }

    func encoded() -> Data? {
        lock.lock()
        defer { lock.unlock() }
        return try? JSONEncoder().encode(Array(cache.values))
    }
}
