import Foundation

/// A bounded event stream for the progress window, persisted as JSONL under
/// `~/Library/Application Support/Siphon/task-events.jsonl`.
///
/// `DiagnosticLog` is a file sink for bug reports; it is asynchronous and has
/// no task filter, so it cannot back a live "what just happened" view. This log
/// keeps the last 200 lifecycle events and survives an app restart so a failed
/// task can still be inspected after relaunch.
///
/// `record` is called from `DownloadStore`, which is `@MainActor`: the in-memory
/// ring stays synchronous (the progress window reads it on the same actor), but
/// the JSONL append + `fsync` runs on a serial utility queue. Writing every
/// event synchronously on the main thread made a burst of completions — the
/// common case, since a queue finishing produces one event per task — stall the
/// UI. `flush()` drains the queue for tests and for `applicationWillTerminate`.
public struct TaskEvent: Codable, Sendable, Identifiable, Equatable {
    public let id: UUID
    public let at: Date
    public let taskID: UUID?
    public let text: String

    public init(id: UUID = UUID(), at: Date = Date(), taskID: UUID? = nil,
                text: String) {
        self.id = id; self.at = at; self.taskID = taskID; self.text = text
    }
}

public final class TaskEventLog: @unchecked Sendable {
    public static let shared = TaskEventLog()

    private let lock = NSLock()
    private var events: [TaskEvent] = []
    public static let capacity = 200

    /// Each event is appended as one JSON line; after this many appends the
    /// file is rewritten from the in-memory ring so it stays bounded.
    private var appendsSinceCompaction = 0
    private let fileURL: URL?
    private let encoder = JSONEncoder()
    private let decoder = JSONDecoder()
    /// Serial: keeps line order identical to the call order and confines the
    /// blocking writes (`synchronize`) off the main thread.
    private let ioQueue = DispatchQueue(label: "siphon.task-event-log", qos: .utility)

    private convenience init() {
        let fm = FileManager.default
        let base = fm.urls(for: .applicationSupportDirectory,
                           in: .userDomainMask).first
        self.init(directory: base?.appendingPathComponent("Siphon", isDirectory: true))
    }

    /// Testing hook: pass a temporary directory to exercise persistence
    /// without touching the user's application support folder.
    public init(directory: URL?) {
        guard let directory else { fileURL = nil; return }
        let fm = FileManager.default
        try? fm.createDirectory(at: directory, withIntermediateDirectories: true)
        let url = directory.appendingPathComponent("task-events.jsonl")
        fileURL = url

        guard let data = try? Data(contentsOf: url) else { return }
        events = Self.decodeEvents(from: data, decoder: decoder, capacity: Self.capacity)
        if events.count >= Self.capacity { rewriteLocked() }
    }

    /// Pure JSONL parser: keeps the newest `capacity` events, skips corrupt
    /// lines so one truncated write cannot lose the whole history.
    public static func decodeEvents(from data: Data, decoder: JSONDecoder = JSONDecoder(),
                                    capacity: Int) -> [TaskEvent] {
        let lines = data.split(separator: 0x0A, omittingEmptySubsequences: true)
        var ordered: [TaskEvent] = []
        for line in lines {
            if let event = try? decoder.decode(TaskEvent.self, from: Data(line)) {
                ordered.append(event)
            }
        }
        return Array(ordered.suffix(max(0, capacity)))
    }

    public func record(_ text: String, taskID: UUID? = nil, at: Date = Date()) {
        let event = TaskEvent(at: at, taskID: taskID, text: text)
        lock.lock()
        events.append(event)
        if events.count > Self.capacity {
            events.removeFirst(events.count - Self.capacity)
        }
        guard let fileURL else { lock.unlock(); return }
        appendsSinceCompaction += 1
        // The in-memory ring is capped, but the file would otherwise grow
        // without bound. Rewrite it from the ring every `capacity` appends; the
        // snapshot is taken under the lock so the file never lags the ring.
        let compacting = appendsSinceCompaction >= Self.capacity
        if compacting { appendsSinceCompaction = 0 }
        let snapshot = compacting ? events : []
        lock.unlock()

        ioQueue.async { [self] in
            if compacting {
                write(snapshot, to: fileURL)
            } else if let line = try? encoder.encode(event) {
                append(line, to: fileURL)
            }
        }
    }

    /// Block until every queued append has hit the file. Used by the tests and
    /// by `applicationWillTerminate`, so a crash right after "已暂停" cannot
    /// drop the last lines.
    public func flush() {
        ioQueue.sync {}
    }

    /// Newest first, limited to `limit` events for one task (or all tasks when
    /// `taskID` is nil).
    public func recent(for taskID: UUID? = nil, limit: Int = 30) -> [TaskEvent] {
        lock.lock(); defer { lock.unlock() }
        let matched: [TaskEvent]
        if let taskID {
            matched = events.filter { $0.taskID == taskID }
        } else {
            matched = events
        }
        return Array(matched.suffix(max(0, limit)).reversed())
    }

    public func clear() {
        lock.lock()
        events.removeAll()
        appendsSinceCompaction = 0
        let url = fileURL
        lock.unlock()
        guard let url else { return }
        ioQueue.async {
            try? Data().write(to: url, options: .atomic)
        }
    }

    // MARK: - file helpers (serial `ioQueue`, or init before the queue is used)

    private func append(_ line: Data, to url: URL) {
        let fm = FileManager.default
        if !fm.fileExists(atPath: url.path) {
            var single = line
            single.append(0x0A)
            try? single.write(to: url, options: .atomic)
            return
        }
        guard let handle = try? FileHandle(forWritingTo: url) else { return }
        defer { _ = try? handle.close() }
        _ = try? handle.seekToEnd()
        var payload = line
        payload.append(0x0A)
        try? handle.write(contentsOf: payload)
        try? handle.synchronize()
    }

    /// Rewrite the whole file from a snapshot of the ring. Runs on `ioQueue`
    /// (from `record`) or during init, before any other thread can see the log.
    private func write(_ snapshot: [TaskEvent], to url: URL) {
        var data = Data()
        for event in snapshot {
            guard let line = try? encoder.encode(event) else { continue }
            data.append(line)
            data.append(0x0A)
        }
        try? data.write(to: url, options: .atomic)
    }

    private func rewriteLocked() {
        guard let fileURL else { return }
        write(events, to: fileURL)
        appendsSinceCompaction = 0
    }
}
