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

    /// Marketing version of a release tag, or nil when the tag is not a version
    /// at all.
    ///
    /// GitHub orders `releases.atom` by **ref creation**, and that feed carries
    /// plain tags as well as releases. A tag named after a branch — this repo
    /// has `archive/windows-native`, pushed 2026-12-11 — therefore sat at the
    /// top of the feed, and the About page announced "新版本
    /// archive%2Fwindows-native" on macOS as if a Windows branch archive were a
    /// macOS update, while the real 0.6.4 was never offered. Two defects lined
    /// up: the slash arrives percent-encoded (`%2F`), and `isNewer` compares a
    /// non-numeric first segment as a string, where `"archive…" > "0"` is true.
    /// The shape gate below is the fix: only dotted numeric tags are versions,
    /// everything else in the feed is skipped.
    nonisolated public static func versionFromTag(_ rawTag: String) -> String? {
        let decoded = rawTag.removingPercentEncoding ?? rawTag
        var version = decoded.trimmingCharacters(in: .whitespacesAndNewlines)
        if version.hasPrefix("v") || version.hasPrefix("V") { version.removeFirst() }
        guard !version.isEmpty else { return nil }
        // `0.7.0`, `1.2`, `0.7.0-beta.1`, `1.0.0+build.7`: the numeric core
        // decides whether this is a version; the suffix is kept so two
        // prereleases of the same core still order by `isNewer`.
        guard let core = version.split(maxSplits: 1,
                                       whereSeparator: { $0 == "-" || $0 == "+" }).first
        else { return nil }
        let parts = core.split(separator: ".", omittingEmptySubsequences: false)
        guard (2...4).contains(parts.count),
              parts.allSatisfy({ part in
                  !part.isEmpty && part.allSatisfy { $0.isASCII && $0.isNumber }
              })
        else { return nil }
        return version
    }

    /// Parse a GitHub `GET /releases/latest` payload.
    ///
    /// Version comes from `tag_name` (see `versionFromTag`); a tag that is not a
    /// version returns nil so the caller can narrow further down the feed. The
    /// install package is the first asset whose name ends in `.zip` (preferring
    /// one that mentions Siphon), and its integrity comes from GitHub's
    /// per-asset `digest` field when the API provides one. A release without any
    /// downloadable app still announces its version and links to the page, so a
    /// notes-only release is not silently ignored.
    nonisolated public static func parseGitHubRelease(_ data: Data) -> UpdateInfo? {
        guard let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              (obj["draft"] as? Bool) != true,
              (obj["prerelease"] as? Bool) != true,
              let tag = obj["tag_name"] as? String, !tag.isEmpty,
              let version = versionFromTag(tag) else { return nil }
        let page = (obj["html_url"] as? String) ?? ""
        let notes = obj["body"] as? String
        let assets = (obj["assets"] as? [[String: Any]]) ?? []
        let zips = assets.filter { (($0["name"] as? String) ?? "").lowercased().hasSuffix(".zip") }
        let asset = zips.first { (($0["name"] as? String) ?? "").lowercased().contains("siphon") }
            ?? zips.first
        guard let asset, let url = asset["browser_download_url"] as? String, !url.isEmpty else {
            guard !page.isEmpty else { return nil }
            return UpdateInfo(version: version, url: page, notes: notes,
                              pageURL: page, tag: tag, origin: .github)
        }
        return UpdateInfo(version: version, url: url,
                          sha256: sha256Digest(asset["digest"] as? String),
                          notes: notes, pageURL: page, tag: tag, origin: .github)
    }

    /// Parse the `releases.atom` feed, used when the REST API is rate-limited.
    ///
    /// Unauthenticated API calls are capped per IP (60/hour), and a download
    /// manager often shares an IP with a lot of other traffic — a 403 must not
    /// mean "updates are broken". The Atom feed has the same tag and release
    /// notes, no quota; only the asset list is missing, and that comes from
    /// `parseExpandedAssets` below.
    ///
    /// The feed mixes releases and bare tags and only promises newest-first, so
    /// the first entry is *not* the newest **version**: the whole entry list is
    /// walked and the first one whose tag passes `versionFromTag` wins (see that
    /// function for the Windows-tag incident this skips).
    nonisolated public static func parseGitHubAtom(_ data: Data, repo: String) -> UpdateInfo? {
        let text = String(decoding: data, as: UTF8.self)
        for entry in atomEntries(in: text) {
            guard let rawTag = atomTag(in: entry),
                  let version = versionFromTag(rawTag) else { continue }
            // Keep the tag exactly as published (still percent-encoded, so the
            // page URL matches what GitHub serves); it is only ever appended to
            // a path here and re-encoded again for `expanded_assets`.
            let tag = rawTag
            let page = "https://github.com/\(repo)/releases/tag/\(tag)"
            return UpdateInfo(version: version, url: page, notes: atomNotes(in: entry),
                              pageURL: page, tag: tag, origin: .github)
        }
        return nil
    }

    /// `<entry>` bodies of the feed, or the whole document when it has no
    /// wrapper (fixtures and single-entry feeds).
    nonisolated static func atomEntries(in text: String) -> [Substring] {
        var entries: [Substring] = []
        var search = text.startIndex
        while let open = text.range(of: "<entry>", range: search..<text.endIndex),
              let close = text.range(of: "</entry>", range: open.upperBound..<text.endIndex) {
            entries.append(text[open.upperBound..<close.lowerBound])
            search = close.upperBound
        }
        return entries.isEmpty ? [text[...]] : entries
    }

    /// The release tag an entry points at, from its `/releases/tag/` link.
    ///
    /// Taking the link rather than the first URL-ish substring keeps a release
    /// body that mentions another tag from hijacking the entry's version.
    nonisolated static func atomTag(in entry: Substring) -> String? {
        let marker = "/releases/tag/"
        var search = entry.startIndex
        while let hit = entry.range(of: marker, range: search..<entry.endIndex) {
            let tag = String(entry[hit.upperBound...].prefix { c in
                !"\"'<>/?#&".contains(c)
            }).trimmingCharacters(in: .whitespacesAndNewlines)
            if !tag.isEmpty { return tag }
            search = hit.upperBound
        }
        return nil
    }

    /// Release body from an entry's escaped `<content>` block.
    nonisolated static func atomNotes(in entry: Substring) -> String? {
        guard let open = entry.range(of: "<content"),
              let gt = entry.range(of: ">", range: open.upperBound..<entry.endIndex),
              let close = entry.range(of: "</content>", range: gt.upperBound..<entry.endIndex)
        else { return nil }
        let raw = String(entry[gt.upperBound..<close.lowerBound])
        let body = stripHTML(decodeHTMLEntities(raw))
        return body.isEmpty ? nil : String(body.prefix(4000))
    }

    nonisolated static func decodeHTMLEntities(_ value: String) -> String {
        var out = value
        // `&amp;` last: `&amp;lt;` must stay `&lt;` rather than become `<`.
        for (entity, replacement) in [("&lt;", "<"), ("&gt;", ">"), ("&quot;", "\""),
                                      ("&#39;", "'"), ("&apos;", "'"), ("&nbsp;", " "),
                                      ("&amp;", "&")] {
            out = out.replacingOccurrences(of: entity, with: replacement)
        }
        return out
    }

    /// Tags → newlines, then drop the markup and collapse the blank lines an
    /// `<li>`/`<p>` structure leaves behind.
    nonisolated static func stripHTML(_ html: String) -> String {
        var text = html
        for tag in ["</li>", "</p>", "</h1>", "</h2>", "</h3>", "</ul>", "</ol>",
                    "<br>", "<br/>", "<br />"] {
            text = text.replacingOccurrences(of: tag, with: "\n")
        }
        var out = ""
        var inTag = false
        for ch in text {
            if ch == "<" { inTag = true; continue }
            if ch == ">" { inTag = false; continue }
            if !inTag { out.append(ch) }
        }
        let lines = out.components(separatedBy: .newlines)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
        return lines.joined(separator: "\n")
    }

    // MARK: - release asset discovery (zero quota)

    /// One entry of the release page's asset list.
    public struct ReleaseAsset: Equatable, Sendable {
        public var name: String
        public var url: String
        public var sha256: String?

        public init(name: String, url: String, sha256: String? = nil) {
            self.name = name
            self.url = url
            self.sha256 = sha256
        }
    }

    /// `https://github.com/{repo}/releases/expanded_assets/{tag}` — the fragment
    /// GitHub's own release page loads. No quota, and each row prints the
    /// asset's `sha256:`.
    nonisolated static func expandedAssetsURL(tag: String, repo: String) -> URL? {
        let allowed = CharacterSet(charactersIn:
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
        let escaped = tag.addingPercentEncoding(withAllowedCharacters: allowed) ?? tag
        return trustedURL("https://github.com/\(repo)/releases/expanded_assets/\(escaped)")
    }

    /// Pull `{name, url, sha256}` out of the asset-list HTML.
    ///
    /// The fragment is a flat list: every asset contributes one
    /// `/releases/download/{tag}/{name}` link, and its digest — when GitHub has
    /// one — sits in the same row, i.e. between that link and the next. Parsing
    /// by row boundaries rather than by a DOM keeps this dependency-free and
    /// tolerant of GitHub's markup churn.
    nonisolated static func parseExpandedAssets(_ html: String, tag: String,
                                                repo: String) -> [ReleaseAsset] {
        let marker = "/releases/download/\(tag)/"
        var assets: [ReleaseAsset] = []
        var search = html.startIndex
        while let hit = html.range(of: marker, range: search..<html.endIndex) {
            let nameStart = hit.upperBound
            guard let nameEnd = html[nameStart...].firstIndex(where: {
                $0 == "\"" || $0 == "<" || $0 == "?" || $0 == "#"
            }) else { break }
            let rawName = String(html[nameStart..<nameEnd])
            let nextStart = html.range(of: marker, range: nameEnd..<html.endIndex)?.lowerBound
                ?? html.endIndex
            let row = html[nameEnd..<nextStart]
            if !rawName.isEmpty {
                let name = decodeHTMLEntities(rawName)
                assets.append(ReleaseAsset(
                    name: name,
                    url: "https://github.com/\(repo)\(marker)\(rawName)",
                    sha256: firstSHA256(in: row)))
            }
            search = nextStart
        }
        return assets
    }

    /// First `sha256:<64 hex>` inside a row.
    nonisolated static func firstSHA256(in text: Substring) -> String? {
        var cursor = text.startIndex
        while let hit = text.range(of: "sha256:", options: .caseInsensitive,
                                   range: cursor..<text.endIndex) {
            let hex = text[hit.upperBound...].prefix { $0.isHexDigit }
            if hex.count == 64 { return String(hex).lowercased() }
            cursor = hit.upperBound
        }
        return nil
    }

    /// Install package preference: `.zip` (a bundle zip extracts with `ditto`),
    /// then `.dmg` (mounted and copied), each preferring an asset that names the
    /// app so a stray `checksums.txt` sibling is never picked.
    ///
    /// A release that ships one archive per platform is the dangerous case: the
    /// Windows/Linux package must never be staged on macOS, because the bundle
    /// identity check would only catch it after a download. `isForeignPackage`
    /// drops those names up front.
    nonisolated static func preferredAsset(_ assets: [ReleaseAsset]) -> ReleaseAsset? {
        func rank(_ asset: ReleaseAsset) -> Int? {
            let name = asset.name.lowercased()
            guard !isForeignPackage(name) else { return nil }
            let named = name.contains("siphon")
            if name.hasSuffix(".zip") { return named ? 0 : 1 }
            if name.hasSuffix(".dmg") { return named ? 2 : 3 }
            return nil
        }
        return assets
            .compactMap { asset in rank(asset).map { (asset, $0) } }
            .min { $0.1 < $1.1 }?.0
    }

    /// Asset names that identify a non-macOS package (`.exe`, `.msi`, an
    /// Android `.apk`, a `windows`/`linux` tag in the file name).
    nonisolated static func isForeignPackage(_ name: String) -> Bool {
        let lower = name.lowercased()
        return ["windows", "win32", "win64", ".exe", ".msi", "linux", "android",
                ".apk", ".deb", ".rpm"].contains { lower.contains($0) }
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
