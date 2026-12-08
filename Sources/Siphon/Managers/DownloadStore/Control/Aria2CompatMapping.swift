import Foundation

/// The pure half of the aria2-compatible surface: how a Siphon task is named and
/// shaped when an aria2 client asks. Kept separate from `Aria2CompatRouter` so the
/// mapping rules can be unit-tested without a live `DownloadStore`.
enum Aria2CompatMapping {
    /// What `aria2.getVersion` claims. Clients gate features on this string.
    static let reportedVersion = "1.37.0"

    /// aria2 gids are 16 upper-case hex digits. A UUID's first 8 bytes are plenty
    /// (collision odds ~1 in 2^64) and make the mapping stateless: the same task
    /// always reports the same gid, and a gid can be resolved back without a
    /// session table.
    static func gid(for id: UUID) -> String {
        let hex = id.uuidString.replacingOccurrences(of: "-", with: "")
        return String(hex.prefix(16)).uppercased()
    }

    /// aria2 takes `header` as `["Name: value", …]`; `referer` and `user-agent` are
    /// separate options. Translate to the header dictionary the engines read.
    static func headerOptions(from options: [String: Any]) -> [String: String] {
        var result: [String: String] = [:]
        if let headers = options["header"] as? [String] {
            for line in headers {
                guard let colon = line.firstIndex(of: ":") else { continue }
                let name = String(line[line.startIndex..<colon])
                    .trimmingCharacters(in: .whitespaces)
                let value = String(line[line.index(after: colon)...])
                    .trimmingCharacters(in: .whitespaces)
                guard !name.isEmpty else { continue }
                result[name] = value
            }
        }
        if let referer = options["referer"] as? String, !referer.isEmpty {
            result["Referer"] = referer
        }
        if let agent = options["user-agent"] as? String, !agent.isEmpty {
            result["User-Agent"] = agent
        }
        return result
    }

    /// aria2's `out` option is a path relative to `dir`. Only the last component
    /// survives: a remote caller must not be able to walk out of the download
    /// directory with `../../etc/whatever`.
    static func safeFileName(fromOut out: String?) -> String? {
        guard let out, !out.hasSuffix("/") else { return nil }
        let name = (out as NSString).lastPathComponent
        return name.isEmpty || name == "." || name == ".." ? nil : name
    }
}
