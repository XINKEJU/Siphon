import Foundation

/// A bounded, in-memory event stream for the progress window.
///
/// `DiagnosticLog` is a file sink for bug reports; it is asynchronous and has
/// no task filter, so it cannot back a live "what just happened" view. This log
/// keeps the last 200 lifecycle events, is synchronous (state callbacks are
/// already on the main actor), and is deliberately process-local: restarting
/// the app clears it rather than replaying yesterday's events.
public struct TaskEvent: Sendable, Identifiable, Equatable {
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

    private init() {}

    public func record(_ text: String, taskID: UUID? = nil, at: Date = Date()) {
        let event = TaskEvent(at: at, taskID: taskID, text: text)
        lock.lock(); defer { lock.unlock() }
        events.append(event)
        if events.count > Self.capacity {
            events.removeFirst(events.count - Self.capacity)
        }
    }

    /// Newest first, limited to `limit` events for one task (or all tasks when
    /// `taskID` is nil). A bounded ring keeps long-running sessions cheap.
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
    }
}
