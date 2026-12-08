import Foundation

/// Pure, offline-testable policy: version comparison, feed parsing and update
/// source validation. Every member is `nonisolated` and side-effect free so the
/// unit suite can exercise it without an app bundle or a main actor.
extension UpdateChecker {

    /// Compare dotted numeric versions; non-numeric segments compare as strings.
    /// Returns true when `candidate` is strictly newer than `current`.
    nonisolated public static func isNewer(_ candidate: String, than current: String) -> Bool {
        let c = candidate.split(separator: ".").map(String.init)
        let k = current.split(separator: ".").map(String.init)
        for i in 0..<max(c.count, k.count) {
            let a = i < c.count ? c[i] : "0"
            let b = i < k.count ? k[i] : "0"
            if let na = Int(a), let nb = Int(b) {
                if na != nb { return na > nb }
            } else if a != b {
                return a > b
            }
        }
        return false
    }

    /// Parse a feed body: either the update object directly or wrapped as
    /// `{"update": {...}}`. Returns nil when unusable.
    nonisolated public static func parseFeed(_ data: Data) -> UpdateInfo? {
        let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] ?? [:]
        let payload = (obj["update"] as? [String: Any]) ?? obj
        guard let version = payload["version"] as? String, !version.isEmpty,
              let url = payload["url"] as? String, !url.isEmpty else { return nil }
        return UpdateInfo(version: version, url: url,
                          sha256: payload["sha256"] as? String,
                          notes: payload["notes"] as? String,
                          signature: (payload["signature"] as? String)
                              ?? (payload["sig"] as? String))
    }

    /// A digest is only usable if it is exactly 64 hex characters. Feeds that
    /// omit it (or ship a placeholder) must never reach the install path.
    nonisolated public static func isValidSHA256(_ value: String?) -> Bool {
        guard let value else { return false }
        let s = value.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let hex = Set("0123456789abcdef")
        return s.count == 64 && s.allSatisfy { hex.contains($0) }
    }

    /// Update source policy: HTTPS only, no embedded credentials, no loopback
    /// or private/link-literal hosts. `http://` + `file://` were accepted before,
    /// which let a local process or a network MITM choose the executable.
    nonisolated public static func trustedURL(_ raw: String) -> URL? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let url = URL(string: trimmed),
              url.scheme?.lowercased() == "https",
              let host = url.host?.lowercased(), !host.isEmpty,
              url.user == nil, url.port == nil || url.port == 443 else { return nil }
        if host == "localhost" || host.hasSuffix(".localhost")
            || host.hasSuffix(".local") || host == "::1"
            || host.hasPrefix("fd") || host.hasPrefix("fe80") { return nil }
        let octets = host.split(separator: ".").compactMap { Int($0) }
        if octets.count == 4, octets.allSatisfy({ (0...255).contains($0) }) {
            if [0, 10, 127].contains(octets[0]) { return nil }
            if octets[0] == 169 && octets[1] == 254 { return nil }
            if octets[0] == 172 && (16...31).contains(octets[1]) { return nil }
            if octets[0] == 192 && octets[1] == 168 { return nil }
            if octets[0] == 100 && (64...127).contains(octets[1]) { return nil }
        }
        return url
    }
}
