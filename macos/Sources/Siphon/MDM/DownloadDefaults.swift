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
    static let maxTriesKey = "Siphon.maxTries"
    static let retryWaitKey = "Siphon.retryWait"
    static let addPausedKey = "Siphon.addToQueueOnly"
    static let confirmDeleteKey = "Siphon.confirmDelete"
    static let setServerDateKey = "Siphon.setServerCreationDate"
    static let trayPanelKey = "Siphon.trayPanel"
    static let btSequentialDefaultKey = "Siphon.btSequentialDefault"
    static let btCheckIntegrityDefaultKey = "Siphon.btCheckIntegrityDefault"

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

    // MARK: - BitTorrent defaults for new tasks

    /// aria2's `stream-piece-selector`: `inorder` arrives front-first, `geom`
    /// keeps the preview server playable early. Applied at submit time only.
    public static var btSequentialByDefault: Bool {
        get { defaults.object(forKey: btSequentialDefaultKey) as? Bool ?? false }
        set { defaults.set(newValue, forKey: btSequentialDefaultKey) }
    }

    /// aria2 re-verifies already written pieces on resume when this is on.
    /// Costs one extra read pass, prevents corrupted pieces from being kept.
    public static var btCheckIntegrityByDefault: Bool {
        get { defaults.object(forKey: btCheckIntegrityDefaultKey) as? Bool ?? false }
        set { defaults.set(newValue, forKey: btCheckIntegrityDefaultKey) }
    }

    // MARK: - Retry policy

    /// Attempts per segment/part before the transfer is declared failed.
    ///
    /// 5 was the engine's previous hard-coded value. aria2 gets this as
    /// `--max-tries`, the native engine as its per-part no-progress budget.
    public static var maxTries: Int {
        let n = defaults.integer(forKey: maxTriesKey)
        return min(max(1, n == 0 ? 5 : n), 100)
    }

    public static func setMaxTries(_ n: Int) {
        defaults.set(min(max(1, n), 100), forKey: maxTriesKey)
    }

    /// Seconds to wait between attempts (aria2 `--retry-wait`).
    ///
    /// This is the *floor*: the native engine keeps its per-failure backoff
    /// (0.5 s timeout, 1 s 503, 2 s 429) plus jitter and only uses this value
    /// when the backoff is shorter, so a retry storm cannot be configured by
    /// accident.
    public static var retryWait: Int {
        let n = defaults.integer(forKey: retryWaitKey)
        return min(max(0, n == 0 ? 5 : n), 600)
    }

    public static func setRetryWait(_ seconds: Int) {
        defaults.set(min(max(0, seconds), 600), forKey: retryWaitKey)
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