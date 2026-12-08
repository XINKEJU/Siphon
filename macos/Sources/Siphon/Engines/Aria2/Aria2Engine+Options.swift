import Foundation

/// Translation from Siphon's task model into aria2's documented option names.
/// Kept pure and `static` so the mapping is unit-testable without a running
/// daemon (see `macos/Tests/Aria2RPCTests` and the protocol matrix).
extension Aria2Engine {

    /// Translate UI-style header keys into aria2's documented option names.
    /// Pure function so the mapping is unit-testable without a running daemon.
    public static func makeOptions(_ task: DownloadTask) -> [String: String] {
        var opts = task.options
        for (k, v) in task.options {
            let lower = k.lowercased()
            if ["user-agent", "referer", "cookie"].contains(lower) {
                opts.removeValue(forKey: k)
                opts[lower] = v
            }
        }
        // `Siphon.*` are Siphon's own hand-off control keys, not aria2 options.
        // aria2 1.37 accepts unknown options silently, so leaving them in made
        // the per-task proxy a no-op for every BT / magnet / metalink / FTP
        // task: the native engine honoured it, aria2 quietly dropped it.
        // Translate the proxy into aria2's own option names, then strip them.
        if let proxy = aria2ProxyOverride(for: task) {
            for key in ["all-proxy", "http-proxy", "https-proxy"] {
                opts[key] = proxy
            }
        }
        opts = opts.filter { !$0.key.lowercased().hasPrefix("siphon.") }
        // BitTorrent streaming: `geom` picks the piece closest to the previously
        // completed one, so the beginning of a video arrives first and the
        // preview server can start playback while the swarm is still working.
        if [.bittorrent, .magnet, .metalink].contains(task.protocol),
           opts["stream-piece-selector"] == nil {
            opts["stream-piece-selector"] = "geom"
        }
        // Whole-file integrity: aria2 verifies HTTP/FTP payloads itself as bytes
        // arrive, so a mismatch fails the task before Siphon ever sees a file.
        // Metalink/BT keep their native per-piece verification instead.
        if let spec = task.checksum, !spec.isEmpty,
           let aria2Spec = ChecksumVerifier.aria2Spec(spec) {
            opts["checksum"] = aria2Spec
        }
        // The store already made the name unique; in overwrite mode it also
        // removed the stale file, so tell aria2 not to append " (1)" and to
        // accept the reused path.
        if ConflictPolicy.current == .overwrite {
            opts["auto-file-renaming"] = "false"
            opts["allow-overwrite"] = "true"
        }
        // CRLF injection guard: option values land inside aria2's config surface
        // (and header values are echoed into requests). Control characters must
        // never travel with them (Motrix aria2-config-builder lesson).
        for (k, v) in opts { opts[k] = sanitize(v) }
        opts["dir"] = task.destination.deletingLastPathComponent().path
        if !task.destination.lastPathComponent.isEmpty {
            opts["out"] = sanitize(task.destination.lastPathComponent)
        }
        // Dynamic split: match aria2's connection count to the task's setting.
        let conns = task.connections
        opts["split"] = String(conns)
        opts["max-connection-per-server"] = String(conns)
        return opts
    }

    /// Strip control characters (everything below U+0020 except space).
    public static func sanitize(_ s: String) -> String {
        String(s.unicodeScalars.filter { $0.value > 0x1F || $0 == " " })
    }

    /// Per-task proxy in aria2's URL form, or nil to leave the global proxy alone.
    ///
    /// `nil` = the task sent no proxy (inherit the global one). An explicit
    /// `direct` / `system` / `auto_detect` returns the empty string, which the
    /// caller turns into aria2's `all-proxy=""` so this task bypasses the
    /// global proxy — matching `HTTPDownloadEngine.proxyOverride`, where an
    /// empty dictionary means DIRECT.
    static func aria2ProxyOverride(for task: DownloadTask) -> String? {
        func value(_ name: String) -> String? {
            task.options.first { $0.key.lowercased() == name.lowercased() }?
                .value.trimmingCharacters(in: .whitespaces)
        }
        guard let raw = value("Siphon.Proxy"), !raw.isEmpty else { return nil }
        if ["direct", "system", "auto_detect"].contains(raw.lowercased()) { return "" }
        // Already a URL (http/https/socks/socks5): hand it to aria2 verbatim.
        if let parsed = URL(string: raw), let scheme = parsed.scheme?.lowercased(),
           ["http", "https", "socks", "socks4", "socks5"].contains(scheme),
           parsed.host != nil {
            return sanitize(raw)
        }
        // Bare "host:port" — the native engine reads this form, so accept it too.
        let parts = raw.split(separator: ":")
        if parts.count == 2, Int(parts[1]) != nil {
            return sanitize("http://\(raw)")
        }
        // Anything else is not a proxy we can express; do not guess.
        return nil
    }
}
