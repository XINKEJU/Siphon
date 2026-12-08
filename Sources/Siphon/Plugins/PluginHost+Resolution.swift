import Foundation
import JavaScriptCore
import OSLog

extension PluginHost {

    // MARK: - matching & resolution

    /// Wildcard matcher: patterns match against `host + "/" + path`, e.g.
    /// `"example.com/*"`, `"*.example.com/*"`. `*` and `?` are the only wildcards.
    static func patternMatches(_ pattern: String, url: URL) -> Bool {
        let host = (url.host ?? "").lowercased()
        let path = url.path.isEmpty ? "/" : url.path
        let subject = host + path
        return Self.fnmatch(pattern.lowercased(), subject)
    }

    /// POSIX-style glob → regex translation. Small and side-effect free.
    static func fnmatch(_ pattern: String, _ subject: String) -> Bool {
        var regex = "^"
        for ch in pattern {
            switch ch {
            case "*": regex += "[^/]*"
            case "?": regex += "."
            case ".", "(", ")", "[", "]", "{", "}", "^", "$", "+", "|", "\\":
                regex += "\\" + String(ch)
            default: regex += String(ch)
            }
        }
        regex += "$"
        return subject.range(of: regex, options: .regularExpression) != nil
    }

    /// Run the highest-priority matching, enabled plugin's `resolve`. Returns nil
    /// when no plugin matches or the script returns nothing usable — the caller
    /// then proceeds with the original URL.
    public func resolve(urlString: String, headers: [String: String]) -> Resolved? {
        guard let url = URL(string: urlString), url.scheme != nil else { return nil }
        return runExclusive { resolveNow(urlString: urlString, url: url, headers: headers) }
    }

    func resolveNow(urlString: String, url: URL, headers: [String: String]) -> Resolved? {
        ensureLoaded()
        let current = lock.withLock { plugins }
        guard let plugin = current.first(where: { p in
            Self.isEnabled(p.name) && p.matches.contains { Self.patternMatches($0, url: url) }
        }) else { return nil }

        let resolveFn = plugin.context.objectForKeyedSubscript("resolve")
        let args: [Any] = [urlString, NSDictionary(dictionary: headers)]
        let out = resolveFn?.call(withArguments: args)
        guard let dict = out?.toDictionary() as? [String: Any],
              let newURL = dict["url"] as? String, !newURL.isEmpty,
              URL(string: newURL)?.scheme != nil else { return nil }
        // Sanitize BEFORE parsing: the CRLF guard keeps spaces, and URL(string:)
        // rejects them — checking the raw string then unwrapping the cleaned one
        // could force-unwrap nil and crash on a space-bearing plugin URL.
        let cleanedURLString = Self.sanitize(newURL)
        guard let resolved = URL(string: cleanedURLString), resolved.scheme != nil else { return nil }
        let newHeaders = (dict["headers"] as? [String: String]) ?? headers
        // CRLF injection guard on everything a plugin produced.
        let cleanHeaders = newHeaders.mapValues { Self.sanitize($0) }
        let name = (dict["name"] as? String).map { Self.sanitize($0) }
        let mirrorStrings = (dict["mirrors"] as? [String]) ?? []
        let mirrors = mirrorStrings
            .map { Self.sanitize($0) }
            .filter { URL(string: $0)?.scheme != nil }
            .compactMap { URL(string: $0) }
        let checksum = (dict["checksum"] as? String).map { Self.sanitize($0) }
            .flatMap { $0.isEmpty ? nil : $0 }
        let queueRaw = (dict["queue"] as? String) ?? (dict["queueName"] as? String)
        let queueName = queueRaw.map { Self.sanitize($0) }.flatMap { $0.isEmpty ? nil : $0 }
        return Resolved(url: resolved, headers: cleanHeaders,
                        name: (name?.isEmpty == false) ? name : nil,
                        mirrors: mirrors, checksum: checksum, queueName: queueName)
    }

    static func sanitize(_ s: String) -> String {
        String(s.unicodeScalars.filter { $0.value > 0x1F || $0 == " " })
    }

}
