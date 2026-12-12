import Foundation
/// Unified automation command contract shared by CLI, REST, MCP, MDXP and the
/// remote HTTPS server. Every entry point converges on this service so there is
/// exactly one place where task state is mutated and errors are mapped.
@MainActor
public final class AutomationService {
    public static let shared = AutomationService()

    public weak var store: DownloadStore?

    /// One file name for both halves: `AutomationIdempotency` writes it, the
    /// loader below reads it. Two literals had to be kept in sync by hand.
    public static let idempotencyFile = "automation-idempotency.json"

    /// Shared with `NativeMessagingServer` so transport retries are idempotent.
    /// The store is pointed at this same directory, so replay survives a restart.
    public let idempotency = AutomationIdempotency(
        persistURL: MDMProduct.dataDirectory()
            .appendingPathComponent(AutomationService.idempotencyFile))

    private init() {}

    // MARK: - Idempotency

    /// Reload replays saved by a previous run. Lookup/record happen in the HTTP
    /// transport (`NativeMessagingServer`) that owns the `Idempotency-Key`
    /// header; this only rehydrates the shared cache at launch.
    public func loadIdempotency() {
        let url = MDMProduct.dataDirectory()
            .appendingPathComponent(AutomationService.idempotencyFile)
        guard let data = try? Data(contentsOf: url) else { return }
        idempotency.load(data)
    }

    // MARK: - Commands

    public struct AddCommand: Codable, Sendable {
        public var url: String
        public var dir: String?
        public var name: String?
        public var category: String?
        public var queue: String?
        public var checksum: String?
        public var later: Bool?

        public init(url: String, dir: String? = nil, name: String? = nil,
                    category: String? = nil, queue: String? = nil,
                    checksum: String? = nil, later: Bool? = nil) {
            self.url = url; self.dir = dir; self.name = name
            self.category = category; self.queue = queue
            self.checksum = checksum; self.later = later
        }
    }

    public struct ListQuery: Codable, Sendable {
        public var state: String?
        public var queue: String?
        public var category: String?
        public var query: String?
        public init(state: String? = nil, queue: String? = nil,
                    category: String? = nil, query: String? = nil) {
            self.state = state; self.queue = queue; self.category = category; self.query = query
        }
    }

    public func add(_ cmd: AddCommand) async throws -> MDMAddAnswer {
        guard let store else { throw AutomationError.internalError("Store not ready") }
        guard URL(string: cmd.url) != nil else {
            throw AutomationError.invalidParams("Invalid URL")
        }
        let mdm = MDMCommand(url: cmd.url, dir: cmd.dir, name: cmd.name,
                             description: nil, checksum: cmd.checksum,
                             later: cmd.later, category: cmd.category, queue: cmd.queue)
        let answer = await store.addMDMCommand(mdm)
        if !answer.ok {
            throw AutomationError.upstreamFailure(answer.note ?? "Add failed")
        }
        return answer
    }

    public func list(_ query: ListQuery = ListQuery()) -> MDMListAnswer {
        guard let store else { return MDMListAnswer(downloads: [], speed: 0, queues: [], categories: [], free: nil) }
        var tasks = store.tasks
        if let state = query.state {
            tasks = tasks.filter { MDMStatus($0.state).rawValue == state }
        }
        if let queue = query.queue {
            tasks = tasks.filter { $0.queueName == queue }
        }
        if let category = query.category {
            tasks = tasks.filter { ($0.category ?? MDMCategory.categorize(fileName: $0.name).rawValue) == category }
        }
        if let q = query.query?.lowercased(), !q.isEmpty {
            tasks = tasks.filter { $0.name.lowercased().contains(q) || $0.source.absoluteString.lowercased().contains(q) }
        }
        let downloads = tasks.map(MDMDownloadInfo.init)
        let speed = tasks.reduce(Int64(0)) { $0 + $1.progress.speedBytesPerSec }
        let queues = Array(Set(tasks.map(\.queueName))).sorted()
        let categories = CategoryStore.shared.categories.map(\.key)
        return MDMListAnswer(downloads: downloads, speed: speed, queues: queues,
                             categories: categories, free: nil)
    }

    public func pause(_ id: String) async throws {
        guard let uuid = UUID(uuidString: id) else { throw AutomationError.invalidParams("Invalid task id") }
        guard let store, store.tasks.contains(where: { $0.id == uuid }) else {
            throw AutomationError.notFound("Task not found")
        }
        store.pause(uuid)
    }

    public func resume(_ id: String) async throws {
        guard let uuid = UUID(uuidString: id) else { throw AutomationError.invalidParams("Invalid task id") }
        guard let store, store.tasks.contains(where: { $0.id == uuid }) else {
            throw AutomationError.notFound("Task not found")
        }
        store.resume(uuid)
    }

    public func remove(_ id: String, deleteFile: Bool = false) async throws {
        guard let uuid = UUID(uuidString: id) else { throw AutomationError.invalidParams("Invalid task id") }
        guard let store, store.tasks.contains(where: { $0.id == uuid }) else {
            throw AutomationError.notFound("Task not found")
        }
        if deleteFile {
            store.deleteTasks([uuid])
        } else {
            store.removeTasks([uuid])
        }
    }

    public func startQueue() async throws {
        guard let store else { throw AutomationError.internalError("Store not ready") }
        store.resumeAll()
    }

    public func stopQueue() async throws {
        guard let store else { throw AutomationError.internalError("Store not ready") }
        store.pauseAll()
    }

    public func schema() -> [String: Any] {
        AutomationSchema.document
    }
}
