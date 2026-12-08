import Foundation
import Observation

/// A named queue with a concurrency limit, an optional active time window,
/// a scheduling priority and an aggregate speed cap.
/// Inspired by AB Download Manager's queues/schedulers and HyperDM's schedule window.
public struct DownloadQueue: Identifiable, Codable, Sendable, Equatable {
    public var id: UUID
    public var name: String
    public var maxConcurrent: Int
    public var isSequential: Bool
    /// Optional schedule, e.g. 00:00–07:00. `nil` means always active.
    public var startHour: Int?
    public var endHour: Int?
    /// 生效星期（`Calendar` weekday：1=周日 … 7=周六）。空集 = 每天。
    public var daysOfWeek: Set<Int>
    /// Higher-priority queues win pending slots before lower ones.
    public var priority: Int
    /// Aggregate cap for this queue in bytes/s; `0` means unlimited. The
    /// store divides it among the queue's active tasks.
    public var speedLimit: Int64

    public init(id: UUID = UUID(), name: String, maxConcurrent: Int = 3,
                isSequential: Bool = false, startHour: Int? = nil, endHour: Int? = nil,
                daysOfWeek: Set<Int> = [], priority: Int = 0, speedLimit: Int64 = 0) {
        self.id = id; self.name = name; self.maxConcurrent = maxConcurrent
        self.isSequential = isSequential; self.startHour = startHour; self.endHour = endHour
        self.daysOfWeek = daysOfWeek.filter { (1...7).contains($0) }
        self.priority = priority
        self.speedLimit = speedLimit
    }

    private enum CodingKeys: String, CodingKey {
        case id, name, maxConcurrent, isSequential, startHour, endHour, daysOfWeek,
             priority, speedLimit
    }

    /// Custom decode so queues persisted before priority/speed existed still
    /// load with sane defaults.
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(UUID.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        maxConcurrent = (try? c.decode(Int.self, forKey: .maxConcurrent)) ?? 3
        isSequential = (try? c.decode(Bool.self, forKey: .isSequential)) ?? false
        startHour = try? c.decodeIfPresent(Int.self, forKey: .startHour)
        endHour = try? c.decodeIfPresent(Int.self, forKey: .endHour)
        daysOfWeek = Set(((try? c.decodeIfPresent([Int].self, forKey: .daysOfWeek)) ?? [])
            .filter { (1...7).contains($0) })
        priority = (try? c.decode(Int.self, forKey: .priority)) ?? 0
        speedLimit = (try? c.decode(Int64.self, forKey: .speedLimit)) ?? 0
    }

    /// Clamp every user-editable field to its valid domain. A malformed
    /// persisted queue (startHour 25 from a text field, a negative speed cap)
    /// would otherwise make `isActive()` permanently false and strand every
    /// pending task in that queue.
    public func normalized() -> DownloadQueue {
        var q = self
        q.maxConcurrent = min(20, max(1, maxConcurrent))
        q.speedLimit = max(0, speedLimit)
        if let s = startHour { q.startHour = min(23, max(0, s)) }
        if let e = endHour { q.endHour = min(23, max(0, e)) }
        q.daysOfWeek = daysOfWeek.filter { (1...7).contains($0) }
        return q
    }

    public func isActive(at date: Date = Date()) -> Bool {
        guard let rawStart = startHour, let rawEnd = endHour else { return true }
        // Defend at the point of use too: values can arrive from an old JSON
        // snapshot or a hand-edited defaults file, bypassing the UI.
        let s = min(23, max(0, rawStart))
        let e = min(23, max(0, rawEnd))
        // Equal endpoints are not a zero-length window; treating them as
        // "always active" stops a typo from freezing every pending task.
        if s == e { return true }
        let comp = Calendar.current.dateComponents([.hour, .weekday], from: date)
        let hour = comp.hour ?? 0
        let weekday = comp.weekday ?? 1
        let days = daysOfWeek.isEmpty ? Set(1...7) : daysOfWeek
        if s <= e { return days.contains(weekday) && hour >= s && hour < e }
        // 跨零点：hour >= s 属于当天；hour < e 属于前一天。
        if hour >= s { return days.contains(weekday) }
        if hour < e {
            let previous = weekday == 1 ? 7 : weekday - 1
            return days.contains(previous)
        }
        return false
    }
}

/// Owns queue definitions and decides which pending task may start next.
@MainActor
@Observable
public final class QueueManager {
    public var queues: [DownloadQueue] = [DownloadQueue(name: "Default", maxConcurrent: 3)]
    public var globalConcurrent: Int = 5

    private let defaultsKey = "Siphon.queues"
    private let globalKey = "Siphon.globalConcurrent"

    public init() {
        let saved = UserDefaults.standard.integer(forKey: globalKey)
        globalConcurrent = saved > 0 ? saved : 5
        load()
    }

    public func setGlobalConcurrent(_ n: Int) {
        globalConcurrent = max(1, n)
        UserDefaults.standard.set(globalConcurrent, forKey: globalKey)
    }

    public func add(name: String, maxConcurrent: Int = 3, isSequential: Bool = false,
                    startHour: Int? = nil, endHour: Int? = nil,
                    priority: Int = 0, speedLimit: Int64 = 0) {
        queues.append(DownloadQueue(name: name, maxConcurrent: maxConcurrent,
                                    isSequential: isSequential,
                                    startHour: startHour, endHour: endHour,
                                    priority: priority, speedLimit: speedLimit).normalized())
        save()
    }

    public func update(_ queue: DownloadQueue) {
        if let i = queues.firstIndex(where: { $0.id == queue.id }) {
            queues[i] = queue.normalized(); save()
        }
    }

    /// Replace the whole set (Settings edits a local draft, then commits).
    /// The Default queue is the reassignment anchor — always keep one.
    public func replaceAll(_ newQueues: [DownloadQueue]) {
        guard !newQueues.isEmpty else { return }
        var q = newQueues
        if !q.contains(where: { $0.name == "Default" }) {
            q.append(DownloadQueue(name: "Default", maxConcurrent: 3))
        }
        queues = q.map { $0.normalized() }
        save()
    }

    public func remove(_ id: UUID) {
        queues.removeAll { $0.id == id }
        save()
    }

    public func queue(named name: String) -> DownloadQueue? {
        queues.first { $0.name == name }
    }

    /// Select up to `slots` pending tasks that are allowed to start, respecting each
    /// queue's concurrency, sequential mode, schedule window, and the global cap.
    /// Order: task priority desc → queue priority desc → creation time.
    public func nextToStart(from tasks: [DownloadTask], slots: Int) -> [UUID] {
        // Group by the queue that will actually schedule the task: a task whose
        // queue was deleted falls back to the first queue below, so it must be
        // counted against that queue too. Otherwise the fallback queue's running
        // count is under-reported and it can exceed maxConcurrent.
        let fallbackName = queues.first?.name
        let activeByQueue = Dictionary(grouping: tasks.filter { $0.state == .active }) {
            queue(named: $0.queueName)?.name ?? fallbackName ?? $0.queueName
        }.mapValues(\.count)
        let globalActive = tasks.filter { $0.state == .active }.count
        var remaining = max(0, min(slots, globalConcurrent - globalActive))
        guard remaining > 0 else { return [] }

        var result: [UUID] = []
        var queuedByQueue: [String: Int] = [:]
        let pending = tasks.filter { $0.state == .pending }.sorted { a, b in
            if a.priority != b.priority { return a.priority > b.priority }
            let pa = queue(named: a.queueName)?.priority ?? 0
            let pb = queue(named: b.queueName)?.priority ?? 0
            if pa != pb { return pa > pb }
            return a.createdAt < b.createdAt
        }
        for task in pending {
            guard remaining > 0 else { break }
            // A task can carry a queue name that no longer exists (queue deleted,
            // list imported from an older build). Falling back to the default
            // queue keeps it schedulable instead of stranding it forever.
            let q = queue(named: task.queueName) ?? queues.first
            guard let q, q.isActive() else { continue }
            let queueKey = q.name
            let limit = q.isSequential ? 1 : q.maxConcurrent
            let running = activeByQueue[queueKey, default: 0]
                + (queuedByQueue[queueKey] ?? 0)
            if running < limit {
                result.append(task.id)
                queuedByQueue[queueKey, default: 0] += 1
                remaining -= 1
            }
        }
        return result
    }

    private func save() {
        guard let d = try? JSONEncoder().encode(queues) else { return }
        UserDefaults.standard.set(d, forKey: defaultsKey)
    }

    private func load() {
        guard let d = UserDefaults.standard.data(forKey: defaultsKey),
              let decoded = try? JSONDecoder().decode([DownloadQueue].self, from: d),
              !decoded.isEmpty else { return }
        queues = decoded.map { $0.normalized() }
    }
}
