import Foundation

/// gopeed-style GitHub mirror resolution, as pure URL rewriting.
///
/// Siphon never silently replaces the user's source: the primary URL always
/// stays first. Candidates are appended to a task's mirror list so the existing
/// `MirrorSelector` ranks them by observed throughput and `HostHealthStore`
/// demotes failing hosts. Only release/raw file links are eligible — API calls,
/// Git operations and URLs carrying credentials are left alone.
enum GitHubMirrorResolver {
    struct Mirror: Sendable {
        enum Kind: Sendable { case proxy, jsdelivr }
        var kind: Kind
        var base: URL
        var isDeleted = false

        init(_ kind: Kind, _ base: String) {
            self.kind = kind
            self.base = URL(string: base)!
        }
    }

    /// Default mirrors mirror gopeed's shipped set. Users can override the list;
    /// `nil` uses these defaults. At most 32 mirrors are honoured.
    static let defaults: [Mirror] = [
        Mirror(.jsdelivr, "https://fastly.jsdelivr.net/gh"),
        Mirror(.proxy, "https://fastgit.cc"),
        Mirror(.proxy, "https://gh-proxy.com"),
        Mirror(.proxy, "https://ghfast.top")
    ]

    /// Official URL first, then mirrored candidates in configured order.
    /// Duplicates (including a mirror that equals the primary) are removed.
    static func candidates(for url: URL,
                           mirrors: [Mirror]? = defaults,
                           enabled: Bool = true) -> [URL] {
        var result = [url]
        guard enabled, let mirrors else { return result }
        guard let scheme = url.scheme?.lowercased(),
              scheme == "https" || scheme == "http",
              url.user == nil, url.password == nil,
              let host = url.host?.lowercased(),
              host == "github.com" || host == "raw.githubusercontent.com" else { return result }

        let path = url.path
        // GitHub API / git operations are never mirrored; only file downloads.
        let isRelease = host == "github.com"
            && path.range(of: #"^/[^/]+/[^/]+/releases/download/[^/]+/.+$"#,
                          options: .regularExpression) != nil
        let isRaw = host == "raw.githubusercontent.com"
            && path.range(of: #"^/[^/]+/[^/]+/[^/]+/.+$"#,
                          options: .regularExpression) != nil
        guard isRelease || isRaw else { return result }

        let parts = path.split(separator: "/", omittingEmptySubsequences: true).map(String.init)
        var seen = Set([url.absoluteString])
        for mirror in mirrors.prefix(32) where !mirror.isDeleted {
            guard let candidate = rewrite(url, host: host, parts: parts, mirror: mirror),
                  seen.insert(candidate.absoluteString).inserted else { continue }
            result.append(candidate)
        }
        return result
    }

    /// Mirror base URLs are validated before use so a malformed setting cannot
    /// inject credentials, a query string or a fragment into the request.
    static func isValidBase(_ url: URL) -> Bool {
        guard let scheme = url.scheme?.lowercased(),
              scheme == "https" || scheme == "http",
              let host = url.host, !host.isEmpty,
              url.user == nil, url.password == nil,
              url.query == nil, url.fragment == nil else { return false }
        return true
    }

    private static func rewrite(_ url: URL, host: String, parts: [String],
                                mirror: Mirror) -> URL? {
        guard isValidBase(mirror.base) else { return nil }
        let base = mirror.base.absoluteString.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        switch mirror.kind {
        case .proxy:
            return URL(string: "\(base)/\(url.absoluteString)")
        case .jsdelivr:
            guard host == "raw.githubusercontent.com", parts.count >= 4 else { return nil }
            // raw host: /owner/repo/ref/path → /owner/repo@ref/path
            let repo = parts[0] + "/" + parts[1] + "@" + parts[2]
            let file = parts.dropFirst(3).joined(separator: "/")
            return URL(string: "\(base)/\(repo)/\(file)")
        }
    }
}
