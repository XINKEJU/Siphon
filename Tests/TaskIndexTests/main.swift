import Foundation

// Standalone checks for the derived SQLite task index. The JSON snapshot stays
// authoritative; these tests pin the index's incremental + state-query rules.

var failures = 0
func check(_ condition: Bool, _ label: String, _ detail: String = "") {
    if condition {
        print("PASS  \(label)")
    } else {
        failures += 1
        print("FAIL  \(label)\(detail.isEmpty ? "" : " — \(detail)")")
    }
}

let dir = URL(fileURLWithPath: NSTemporaryDirectory())
    .appendingPathComponent("siphon-task-index-\(UUID().uuidString)", isDirectory: true)
try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
defer { try? FileManager.default.removeItem(at: dir) }

func record(_ id: UUID, _ state: DownloadState, _ bytes: Int64 = 1) -> TaskRecord {
    var task = DownloadTask(id: id, name: "task-\(id.uuidString.prefix(4))",
                            source: URL(string: "https://example.com/a")!,
                            destination: dir.appendingPathComponent("a.bin"))
    task.state = state
    task.progress.downloadedBytes = bytes
    task.progress.totalBytes = 100
    return TaskRecord(task)
}

let a = UUID(), b = UUID(), c = UUID()
let db = TaskIndexDatabase(directory: dir)
check(db.isOpen, "SQLite index opens")
check(db.loadAll() == nil, "empty index returns nil")
check(db.count(state: "active") == 0, "empty state count is zero")

db.apply([record(a, .active), record(b, .paused), record(c, .completed)])
check(db.count(state: "active") == 1, "counts active rows")
check(db.count(state: "paused") == 1, "counts paused rows")
check(db.count(state: "completed") == 1, "counts completed rows")
check(db.count(state: "error") == 0, "empty state is zero")
check(db.loadAll()?.count == 3, "loadAll returns every row")
let firstWrites = db.upsertCount
check(firstWrites == 3, "first apply upserts all rows", "\(firstWrites)")

// Identical snapshot must not touch the database at all.
db.apply([record(a, .active), record(b, .paused), record(c, .completed)])
check(db.upsertCount == firstWrites, "unchanged snapshot performs no writes")

// Only the changed row is rewritten.
db.apply([record(a, .active, 42), record(b, .paused), record(c, .completed)])
check(db.upsertCount == firstWrites + 1, "only changed row is upserted")
check(db.loadAll()?.first(where: { $0.id == a })?.downloaded == 42, "change is persisted")

// A state transition updates the indexed column, not just the payload.
db.apply([record(a, .completed, 42), record(b, .paused), record(c, .completed)])
check(db.count(state: "active") == 0, "state transition leaves old bucket")
check(db.count(state: "completed") == 2, "state transition fills new bucket")

// Removed ids disappear from the index.
db.apply([record(b, .paused)])
check(db.loadAll()?.count == 1, "deleted rows are removed")
check(db.count(state: "completed") == 0, "deleted rows leave no stale counts")

// A fresh handle sees WAL-committed data and can rebuild from JSON facts.
let reopened = TaskIndexDatabase(directory: dir)
check(reopened.loadAll()?.count == 1, "WAL data survives reopen")
reopened.rebuild(from: [record(a, .active), record(c, .error)])
check(reopened.loadAll()?.count == 2, "rebuild replaces index contents")
check(reopened.count(state: "error") == 1, "rebuild refreshes state index")

print(failures == 0 ? "TASK INDEX TESTS PASSED" : "TASK INDEX TESTS FAILED: \(failures)")
exit(failures == 0 ? 0 : 1)
