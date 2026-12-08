import Foundation

var failures = 0
func check(_ condition: Bool, _ label: String, _ detail: String = "") {
    if condition { print("PASS  \(label)") }
    else { failures += 1; print("FAIL  \(label)\(detail.isEmpty ? "" : " — \(detail)")") }
}

check(CommandRegistry.matches("").count == CommandRegistry.actions.count, "empty query lists everything")
check(CommandRegistry.matches("setting").first?.id == "settings", "English prefix matches settings")
let zh: (String) -> String = { [
    "command.settings": "打开设置", "command.find": "查找任务", "command.add": "添加下载任务"
][$0] ?? $0 }
check(CommandRegistry.matches("设置", translated: zh).first?.id == "settings", "translated title matches settings")
check(CommandRegistry.matches("pause").first?.id == "pauseAll", "keyword matches pause-all")
check(CommandRegistry.matches("play").first?.id == "startAll", "keyword matches start-all")
check(CommandRegistry.matches("zzzz").isEmpty, "no match returns empty")
check(CommandRegistry.matches("查找", translated: zh).first?.id == "find", "translated title matches find")
check(CommandRegistry.matches("add").first?.id == "add", "exact id wins")
check(CommandRegistry.matches("  add  ").first?.id == "add", "query is trimmed")
let stable = CommandRegistry.matches("all").map(\.id)
check(stable == CommandRegistry.matches("all").map(\.id), "ranking is deterministic")
check(Set(CommandRegistry.actions.map(\.id)).count == CommandRegistry.actions.count, "ids are unique")

print(failures == 0 ? "COMMAND REGISTRY TESTS PASSED" : "COMMAND REGISTRY TESTS FAILED: \(failures)")
exit(failures == 0 ? 0 : 1)
