import Foundation

/// Configured eD2K servers, used for source discovery when an `ed2k://` link
/// carries no embedded `|sources,host:port|`. The native backend already speaks
/// the eDonkey/eMule TCP transfer protocol (`NativeED2KBackend`); this list is
/// what lets it find peers for source-less links.
///
/// Kad bootstrap nodes are kept as a *stored preference only*: Kad/UDP DHT
/// bootstrapping is not implemented, so they never reach a backend. Editing
/// them must not rebuild a live transfer backend — see `ED2KEngine`.
public final class ED2KServerList: @unchecked Sendable {
    public static let shared = ED2KServerList()

    /// Posted (on the posting thread) when the **server** list changes so the
    /// engine can pick up the new sources. Deliberately not posted for Kad
    /// edits, which cannot affect the wire protocol.
    public static let didChange = Notification.Name("ED2KServerListDidChange")

    private let lock = NSLock()
    private var _servers: [String]
    private var _kad: [String]

    private static let serversKey = "Siphon.ed2kServers"
    private static let kadKey = "Siphon.ed2kKad"

    private init() {
        _servers = UserDefaults.standard.stringArray(forKey: Self.serversKey) ?? []
        _kad = UserDefaults.standard.stringArray(forKey: Self.kadKey) ?? []
    }

    /// Parsed `host:port` servers ready for the transfer backend.
    public var servers: [(host: String, port: Int)] {
        lock.lock(); defer { lock.unlock() }
        return _servers.compactMap { Self.parse($0) }
    }

    /// Raw Kad bootstrap node strings (e.g. `bootstrap.kad:6881`).
    /// Retained for a future DHT implementation and shown read-only in
    /// Settings; no engine consumes this value today.
    public var kadBootstrap: [String] {
        lock.lock(); defer { lock.unlock() }
        return _kad
    }

    public func setServers(_ list: [String]) {
        let cleaned = clean(list)
        lock.lock(); _servers = cleaned; lock.unlock()
        UserDefaults.standard.set(cleaned, forKey: Self.serversKey)
        NotificationCenter.default.post(name: Self.didChange, object: nil)
    }

    /// Kad nodes are stored but are *not* a backend input. No notification is
    /// posted: the old notification made `ED2KEngine.reloadServers()` swap the
    /// backend mid-transfer, orphaning the live socket so pause/cancel hit a
    /// different instance than the one writing the file.
    public func setKadBootstrap(_ list: [String]) {
        let cleaned = clean(list)
        lock.lock(); _kad = cleaned; lock.unlock()
        UserDefaults.standard.set(cleaned, forKey: Self.kadKey)
    }

    private func clean(_ list: [String]) -> [String] {
        list.map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
    }

    /// Accept `host:port`; tolerate a bare host (default eD2K port 4661).
    private static func parse(_ s: String) -> (host: String, port: Int)? {
        let trimmed = s.trimmingCharacters(in: .whitespaces)
        if trimmed.contains(":") {
            let parts = trimmed.split(separator: ":", omittingEmptySubsequences: false)
            guard parts.count == 2, let port = Int(parts[1]), !parts[0].isEmpty else { return nil }
            return (String(parts[0]), port)
        }
        guard !trimmed.isEmpty else { return nil }
        return (trimmed, 4661)
    }
}
