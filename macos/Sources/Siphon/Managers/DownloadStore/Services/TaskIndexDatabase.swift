import Foundation
import OSLog
import SQLite3

private let indexLog = Logger(subsystem: "com.xinkeju.siphon.macos", category: "task-index")

/// Incremental per-row index of the task list, backed by SQLite in WAL mode.
///
/// `tasks.json` remains the authoritative snapshot: it carries the backup
/// rotation and "never overwrite an unreadable file" rules users depend on.
/// This database exists for two things: writing only the rows that actually
/// changed instead of re-encoding the whole list, and handing the list back
/// when the snapshot *and* its three backups are unreadable (the only
/// production reader is `loadAll`, used by the corruption-recovery path).
///
/// The database is a *derived* index: `load()` calls `rebuild(from:)` on every
/// launch so it exactly mirrors the snapshot, and a missing or corrupt database
/// never costs the user a task.
final class TaskIndexDatabase {
    private var handle: OpaquePointer?
    private let path: String
    /// Payload bytes last written per id; used to skip unchanged rows.
    private var cached: [UUID: Data] = [:]
    private let lock = NSLock()

    /// Same directory as `TaskRepository`, spelled here to keep this file
    /// independently testable (it must not pull the JSON repository's logger).
    static var defaultDirectory: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory,
                                            in: .userDomainMask)[0]
        let dir = base.appendingPathComponent("Siphon", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    init(directory: URL = TaskIndexDatabase.defaultDirectory) {
        path = directory.appendingPathComponent("tasks-index.sqlite3").path
        open()
    }

    deinit {
        if let handle { sqlite3_close(handle) }
    }

    var isOpen: Bool { handle != nil }

    /// Number of upserts actually executed — surfaced for tests/diagnostics.
    private(set) var upsertCount = 0

    private func open() {
        let flags = SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX
        guard sqlite3_open_v2(path, &handle, flags, nil) == SQLITE_OK, let handle else {
            indexLog.error("cannot open task index at \(self.path, privacy: .public)")
            handle = nil
            return
        }
        func exec(_ sql: String) {
            if sqlite3_exec(handle, sql, nil, nil, nil) != SQLITE_OK {
                indexLog.error("task index statement failed: \(sql, privacy: .public)")
            }
        }
        exec("PRAGMA journal_mode=WAL")
        exec("PRAGMA synchronous=NORMAL")
        exec("CREATE TABLE IF NOT EXISTS tasks (id TEXT PRIMARY KEY, state TEXT NOT NULL, payload BLOB NOT NULL)")
        exec("CREATE INDEX IF NOT EXISTS tasks_by_state ON tasks(state)")
    }

    // MARK: - 读

    /// All rows as records. Returns nil when the database is unusable or empty.
    func loadAll() -> [TaskRecord]? {
        lock.lock(); defer { lock.unlock() }
        guard let handle else { return nil }
        var statement: OpaquePointer?
        guard sqlite3_prepare_v2(handle, "SELECT payload FROM tasks", -1, &statement, nil) == SQLITE_OK else {
            return nil
        }
        defer { sqlite3_finalize(statement) }
        var result: [TaskRecord] = []
        while sqlite3_step(statement) == SQLITE_ROW {
            guard let pointer = sqlite3_column_blob(statement, 0) else { continue }
            let count = Int(sqlite3_column_bytes(statement, 0))
            let data = Data(bytes: pointer, count: count)
            if let record = try? JSONDecoder().decode(TaskRecord.self, from: data) {
                result.append(record)
            }
        }
        return result.isEmpty ? nil : result
    }

    /// Row count for a state, answered by SQLite without decoding payloads.
    ///
    /// Only the index tests call this: it is the one way to prove the `state`
    /// column really follows transitions instead of going stale, so it stays as
    /// test support (same rule as `CnLCrypto.encryptCBC`). The UI counts rows
    /// from the in-memory task list, which is exact and cheap at this scale.
    func count(state: String) -> Int {
        lock.lock(); defer { lock.unlock() }
        guard let handle else { return 0 }
        var statement: OpaquePointer?
        guard sqlite3_prepare_v2(handle, "SELECT count(*) FROM tasks WHERE state = ?", -1, &statement, nil) == SQLITE_OK else {
            return 0
        }
        defer { sqlite3_finalize(statement) }
        sqlite3_bind_text(statement, 1, state, -1, SQLITE_TRANSIENT)
        return sqlite3_step(statement) == SQLITE_ROW ? Int(sqlite3_column_int(statement, 0)) : 0
    }

    // MARK: - 写

    /// `JSONEncoder`'s key order is not guaranteed to be stable between calls,
    /// so raw bytes cannot be compared to detect changes. Re-encode through
    /// `JSONSerialization` with sorted keys to get a canonical form.
    private static func canonicalData(for record: TaskRecord) -> Data? {
        guard let encoded = try? JSONEncoder().encode(record),
              let object = try? JSONSerialization.jsonObject(with: encoded),
              let canonical = try? JSONSerialization.data(withJSONObject: object,
                                                          options: [.sortedKeys]) else { return nil }
        return canonical
    }

    /// Apply a snapshot, touching only inserted or modified rows and deleting
    /// the ids that disappeared. Runs in one transaction so a crash leaves the
    /// previous index intact. The JSON snapshot is written separately by the
    /// persistence writer; a failed index write never blocks task progress.
    func apply(_ records: [TaskRecord]) {
        lock.lock(); defer { lock.unlock() }
        guard let handle else { return }
        var blobs: [(UUID, String, Data)] = []
        for record in records {
            guard let data = Self.canonicalData(for: record) else { continue }
            blobs.append((record.id, record.state, data))
        }
        let incoming = Set(blobs.map(\.0))
        let changed = blobs.filter { cached[$0.0] != $0.2 }
        let removed = Set(cached.keys).subtracting(incoming)
        guard !changed.isEmpty || !removed.isEmpty else { return }

        guard sqlite3_exec(handle, "BEGIN IMMEDIATE", nil, nil, nil) == SQLITE_OK else { return }
        var upsert: OpaquePointer?
        let okUpsert = sqlite3_prepare_v2(
            handle,
            "INSERT INTO tasks(id, state, payload) VALUES(?, ?, ?) "
                + "ON CONFLICT(id) DO UPDATE SET state = excluded.state, payload = excluded.payload",
            -1, &upsert, nil) == SQLITE_OK
        var delete: OpaquePointer?
        let okDelete = sqlite3_prepare_v2(handle, "DELETE FROM tasks WHERE id = ?", -1, &delete, nil) == SQLITE_OK

        var failed = !okUpsert || !okDelete
        if !failed {
            for (id, state, data) in changed {
                sqlite3_bind_text(upsert, 1, id.uuidString, -1, SQLITE_TRANSIENT)
                sqlite3_bind_text(upsert, 2, state, -1, SQLITE_TRANSIENT)
                _ = data.withUnsafeBytes { raw in
                    sqlite3_bind_blob(upsert, 3, raw.baseAddress, Int32(raw.count), SQLITE_TRANSIENT)
                }
                if sqlite3_step(upsert) != SQLITE_DONE { failed = true; break }
                sqlite3_reset(upsert)
            }
        }
        if !failed {
            for id in removed {
                sqlite3_bind_text(delete, 1, id.uuidString, -1, SQLITE_TRANSIENT)
                if sqlite3_step(delete) != SQLITE_DONE { failed = true; break }
                sqlite3_reset(delete)
            }
        }
        sqlite3_finalize(upsert)
        sqlite3_finalize(delete)
        sqlite3_exec(handle, failed ? "ROLLBACK" : "COMMIT", nil, nil, nil)
        guard !failed else { return }

        cached = Dictionary(blobs.map { ($0.0, $0.2) }, uniquingKeysWith: { first, _ in first })
        upsertCount += changed.count
    }

    /// Rebuild the index from the authoritative snapshot. Safe to call when the
    /// database is empty, stale, or was deleted while the app was closed.
    func rebuild(from records: [TaskRecord]) {
        lock.lock()
        cached = [:]
        lock.unlock()
        guard let handle else { return }
        sqlite3_exec(handle, "DELETE FROM tasks", nil, nil, nil)
        apply(records)
    }
}

private let SQLITE_TRANSIENT: sqlite3_destructor_type =
    unsafeBitCast(-1, to: sqlite3_destructor_type.self)
