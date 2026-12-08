import Foundation

/// Runs the shared fixture at `shared/specs/speed_limit_recent_cases.tsv`.
/// The same cases are used by FluxDown and by the reserved Rust port, so a
/// change to the rule has to satisfy every platform's interpretation of the spec.
private func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data(("FAIL  \(message)\n").utf8))
    exit(1)
}

private func parseTokens(_ raw: String) -> [Any] {
    raw.split(separator: ";", omittingEmptySubsequences: false).map { token in
        let text = String(token)
        if text == "NULL" { return NSNull() }
        if text.hasPrefix("I:") { return Int(text.dropFirst(2)) as Any }
        if text.hasPrefix("S:") { return String(text.dropFirst(2)) as Any }
        if text.hasPrefix("F:") { return Double(text.dropFirst(2)) as Any }
        return text as Any
    }
}

private func parseExpected(_ raw: String) -> [Int] {
    guard !raw.isEmpty else { return [] }
    return raw.split(separator: ";").compactMap { Int($0) }
}

private func parsePushInput(_ raw: String) -> ([Int], Int) {
    var recent: [Int] = []
    var kbps = 0
    for part in raw.split(separator: ";") {
        let text = String(part)
        if text.hasPrefix("recent=") {
            let list = String(text.dropFirst("recent=".count))
            recent = list.isEmpty ? [] : list.split(separator: ",").compactMap { Int($0) }
        } else if text.hasPrefix("kbps=") {
            kbps = Int(text.dropFirst("kbps=".count)) ?? 0
        }
    }
    return (recent, kbps)
}

guard CommandLine.arguments.count > 1 else { fail("usage: speedrecent <fixture.tsv>") }
let path = CommandLine.arguments[1]
guard let text = try? String(contentsOfFile: path, encoding: .utf8) else {
    fail("cannot read \(path)")
}

var passed = 0
for line in text.split(separator: "\n") {
    let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
    if trimmed.isEmpty || trimmed.hasPrefix("#") || trimmed.hasPrefix("op\t") { continue }
    let fields = trimmed.split(separator: "\t", maxSplits: 3, omittingEmptySubsequences: false).map(String.init)
    guard fields.count >= 3 else { fail("malformed fixture line: \(trimmed)") }
    let op = fields[0]
    let name = fields[1]
    let input = fields[2]
    let expectedRaw = fields.count > 3 ? fields[3] : ""

    if op == "read" {
        let value: Any? = input == "NULL" ? nil
            : input.hasPrefix("SCALAR:") ? String(input.dropFirst("SCALAR:".count)) as Any
            : parseTokens(input)
        let actual = SpeedLimitRecent.read(value)
        let expected = parseExpected(expectedRaw)
        guard actual == expected else {
            fail("read/\(name): got \(actual), expected \(expected)")
        }
    } else if op == "push" {
        let (recent, kbps) = parsePushInput(input)
        let actual = SpeedLimitRecent.push(recent, kbps)
        let expected = expectedRaw.isEmpty ? nil : parseExpected(expectedRaw)
        guard actual == expected else {
            fail("push/\(name): got \(String(describing: actual)), expected \(String(describing: expected))")
        }
    } else {
        fail("unknown op \(op) in \(name)")
    }
    passed += 1
}
print("SpeedLimitRecentTests: \(passed) shared cases passed")
