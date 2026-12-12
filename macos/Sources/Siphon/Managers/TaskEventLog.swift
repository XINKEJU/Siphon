import Foundation

/// A bounded event stream for the progress window, persisted as JSONL under
/// `~/Library/Application Support/Siphon/task-events.jsonl`.
///
/// `DiagnosticLog` is a file sink for bug reports; it is asynchronous and has
/// no task filter, so it cannot back a live "what just happened" view. This log
/// keeps the last 200 lifecycle events, is synchronous (state callbacks are
/// already on the main actor), and survives an app restart so a failed task can
/// still be inspected after relaunch.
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
        lock.lock(); defer { lock.unlock() }
        events.append(event)
        if events.count > Self.capacity {
            events.removeFirst(events.count - Self.capacity)
        }
        guard let fileURL else { return }
        if let line = try? encoder.encode(event) {
            append(line, to: fileURL)
            appendsSinceCompaction += 1
            // The in-memory ring is capped, but the file would otherwise grow
            // without bound. Rewrite it from the ring every `capacity` appends.
            if appendsSinceCompaction >= Self.capacity { rewriteLocked() }
        }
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
        lock.lock(); defer { lock.unlock() }
        events.removeAll()
        guard let fileURL else { return }
        try? Data().write(to: fileURL, options: .atomic)
    }

    // MARK: - file helpers (caller holds `lock`)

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

    private func rewriteLocked() {
        guard let fileURL else { return }
        var data = Data()
        for event in events {
            guard let line = try? encoder.encode(event) else { continue }
            data.append(line)
            data.append(0x0A)
        }
        try? data.write(to: fileURL, options: .atomic)
        appendsSinceCompaction = 0
    }
}
