import Foundation

/// Global defaults for new downloads, matching MDM's Options → Connection and
/// Downloads pages. The engine, the store and the options UI all read these
/// keys, so a change in Options applies to the next transfer without a relaunch.
public enum DownloadDefaults {
    static let connectionsKey = "Siphon.defaultConnections"
    static let manyConnectionsKey = "Siphon.manyConnections"
    static let userAgentAutoKey = "Siphon.userAgentAutomatic"
    static let userAgentKey = "Siphon.defaultUserAgent"
    static let timeoutKey = "Siphon.connectionTimeout"
    static let addPausedKey = "Siphon.addToQueueOnly"
    static let confirmDeleteKey = "Siphon.confirmDelete"
    static let setServerDateKey = "Siphon.setServerCreationDate"
    static let trayPanelKey = "Siphon.trayPanel"

    /// MDM's shipped ceiling, and the higher one unlocked by "Allow more than 32".
    public static let maxConnections = 32
    public static let unlockedConnections = 128

    private static var defaults: UserDefaults { .standard }

    public static var manyConnections: Bool {
        let d = defaults
        return d.object(forKey: manyConnectionsKey) as? Bool ?? false
    }

    public static var maxAllowedConnections: Int {
        manyConnections ? unlockedConnections : maxConnections
    }

    /// Default per-download connection count. 8 matches the engine's previous
    /// hard-coded default; the stored value is clamped to the current ceiling.
    public static var connections: Int {
        let n = defaults.integer(forKey: connectionsKey)
        return min(max(1, n == 0 ? 8 : n), maxAllowedConnections)
    }

    public static func setConnections(_ n: Int) {
        defaults.set(min(max(1, n), maxAllowedConnections), forKey: connectionsKey)
    }

    /// Locking the ceiling again brings every value that went beyond it back.
    public static func setManyConnections(_ on: Bool) {
        defaults.set(on, forKey: manyConnectionsKey)
        guard !on else { return }
        setConnections(min(connections, maxConnections))
        for rule in PerHostSettings.shared.rules where rule.maxConnections > maxConnections {
            var updated = rule
            updated.maxConnections = maxConnections
            PerHostSettings.shared.upsert(updated)
        }
    }

    // MARK: - User-Agent for new downloads

    /// MDM's "Automatic": the system default browser's agent, detected at launch.
    public static var userAgentAutomatic: Bool {
        let d = defaults
        return d.object(forKey: userAgentAutoKey) == nil ? true : d.bool(forKey: userAgentAutoKey)
    }

    public static var customUserAgent: String {
        get { defaults.string(forKey: userAgentKey) ?? "" }
        set { defaults.set(newValue, forKey: userAgentKey) }
    }

    public static var userAgent: String {
        guard !userAgentAutomatic else { return BrowserUserAgent.current }
        let custom = customUserAgent.trimmingCharacters(in: .whitespacesAndNewlines)
        return custom.isEmpty ? BrowserUserAgent.current : custom
    }

    // MARK: - Connection timeout (seconds)

    public static var connectionTimeout: TimeInterval {
        let n = defaults.integer(forKey: timeoutKey)
        return TimeInterval(n > 0 ? min(max(5, n), 600) : 60)
    }

    public static func setConnectionTimeout(_ seconds: Int) {
        defaults.set(min(max(5, seconds), 600), forKey: timeoutKey)
    }

    // MARK: - Behaviour toggles

    /// "Do not start downloading, only add files to the queue".
    public static var addToQueueOnly: Bool {
        let d = defaults
        return d.object(forKey: addPausedKey) as? Bool ?? false
    }

    public static var confirmBeforeDeleting: Bool {
        let d = defaults
        return d.object(forKey: confirmDeleteKey) as? Bool ?? true
    }

    /// Ask the file system for the server's Last-Modified as the creation date.
    public static var setServerCreationDate: Bool {
        let d = defaults
        return d.object(forKey: setServerDateKey) as? Bool ?? false
    }

    /// A click on the menu-bar icon shows the downloads panel (on) or the
    /// main window (off), exactly like MDM's tray setting.
    public static var trayShowsDownloadsPanel: Bool {
        let d = defaults
        return d.object(forKey: trayPanelKey) == nil ? true : d.bool(forKey: trayPanelKey)
    }
}