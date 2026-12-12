import Foundation

var failures = 0
func check(_ condition: Bool, _ label: String) {
    if condition { print("PASS  \(label)") }
    else { failures += 1; print("FAIL  \(label)") }
}

let fm = FileManager.default
let dir = URL(fileURLWithPath: NSTemporaryDirectory())
    .appendingPathComponent("siphon-eventlog-\(UUID().uuidString)", isDirectory: true)
defer { try? fm.removeItem(at: dir) }

let taskID = UUID()
do {
    let log = TaskEventLog(directory: dir)
    log.record("开始下载", taskID: taskID, at: Date(timeIntervalSince1970: 1000))
    log.record("下载完成", taskID: taskID, at: Date(timeIntervalSince1970: 1001))
    log.record("其它任务", at: Date(timeIntervalSince1970: 1002))
    check(log.recent(for: taskID).count == 2, "per-task filter")
    check(log.recent(for: taskID).first?.text == "下载完成", "newest first")
    check(log.recent().count == 3, "all events")
}

// Reopen with the same directory: events must survive a "restart".
do {
    let reopened = TaskEventLog(directory: dir)
    check(reopened.recent().count == 3, "persisted across reopen")
    check(reopened.recent(for: taskID).first?.text == "下载完成", "task filter after reopen")
    reopened.clear()
    check(reopened.recent().isEmpty, "clear empties memory")
}

do {
    let afterClear = TaskEventLog(directory: dir)
    check(afterClear.recent().isEmpty, "clear persists")
}

// A corrupt line must not lose the valid events around it.
do {
    let url = dir.appendingPathComponent("task-events.jsonl")
    let good = TaskEvent(at: Date(timeIntervalSince1970: 2000), text: "有效")
    let encoded = try JSONEncoder().encode(good)
    var data = Data("not json\n".utf8)
    data.append(encoded); data.append(0x0A)
    data.append(Data("{" .utf8)); data.append(0x0A)
    try data.write(to: url)
    let parsed = TaskEventLog.decodeEvents(from: data, capacity: 200)
    check(parsed.count == 1 && parsed.first?.text == "有效", "corrupt lines skipped")
    check(TaskEventLog.decodeEvents(from: data, capacity: 0).isEmpty, "zero capacity")
}

print(failures == 0 ? "TASK EVENT LOG TESTS PASSED" : "TASK EVENT LOG TESTS FAILED: \(failures)")
exit(failures == 0 ? 0 : 1)
