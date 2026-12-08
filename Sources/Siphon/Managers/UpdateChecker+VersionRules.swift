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

    /// Parse a GitHub `GET /releases/latest` payload.
    ///
    /// Version comes from `tag_name` with a leading `v` stripped. The install
    /// package is the first asset whose name ends in `.zip` (preferring one that
    /// mentions Siphon), and its integrity comes from GitHub's per-asset
    /// `digest` field when the API provides one. A release without any
    /// downloadable app still announces its version and links to the page, so a
    /// notes-only release is not silently ignored.
    nonisolated public static func parseGitHubRelease(_ data: Data) -> UpdateInfo? {
        guard let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              (obj["draft"] as? Bool) != true,
              (obj["prerelease"] as? Bool) != true,
              let tag = obj["tag_name"] as? String, !tag.isEmpty
        else { return nil }
        let version = tag.hasPrefix("v") || tag.hasPrefix("V") ? String(tag.dropFirst()) : tag
        guard !version.isEmpty else { return nil }
        let page = (obj["html_url"] as? String) ?? ""
        let notes = obj["body"] as? String
        let assets = (obj["assets"] as? [[String: Any]]) ?? []
        let zips = assets.filter { (($0["name"] as? String) ?? "").lowercased().hasSuffix(".zip") }
        let asset = zips.first { (($0["name"] as? String) ?? "").lowercased().contains("siphon") }
            ?? zips.first
        guard let asset, let url = asset["browser_download_url"] as? String, !url.isEmpty else {
            guard !page.isEmpty else { return nil }
            return UpdateInfo(version: version, url: page, notes: notes,
                              pageURL: page, origin: .github)
        }
        return UpdateInfo(version: version, url: url,
                          sha256: sha256Digest(asset["digest"] as? String),
                          notes: notes, pageURL: page, origin: .github)
    }

    /// Parse the `releases.atom` feed, used when the REST API is rate-limited.
    ///
    /// Unauthenticated API calls are capped per IP (60/hour), and a download
    /// manager often shares an IP with a lot of other traffic — a 403 must not
    /// mean "updates are broken". The Atom feed has the same tag, no quota, and
    /// no asset list, so the result only carries the version and the page (the
    /// install step then opens that page instead of replacing the app).
    nonisolated public static func parseGitHubAtom(_ data: Data, repo: String) -> UpdateInfo? {
        let text = String(decoding: data, as: UTF8.self)
        let marker = "/releases/tag/"
        guard let tagStart = text.range(of: marker) else { return nil }
        let rest = text[tagStart.upperBound...]
        let tag = String(rest.prefix { !"\"'<>".contains($0) })
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !tag.isEmpty else { return nil }
        let version = tag.hasPrefix("v") || tag.hasPrefix("V") ? String(tag.dropFirst()) : tag
        guard !version.isEmpty else { return nil }
        let page = "https://github.com/\(repo)/releases/tag/\(tag)"
        return UpdateInfo(version: version, url: page, notes: nil,
                          pageURL: page, origin: .github)
    }

    /// `"sha256:abc…"` → `"abc…"`; anything else (sha512, garbage, nil) → nil,
    /// because an unusable digest must fall back to "open the release page"
    /// rather than to an unchecked install.
    nonisolated static func sha256Digest(_ digest: String?) -> String? {
        guard let digest else { return nil }
        let parts = digest.split(separator: ":", maxSplits: 1).map(String.init)
        guard parts.count == 2, parts[0].lowercased() == "sha256" else { return nil }
        let hex = parts[1].trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return isValidSHA256(hex) ? hex : nil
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
