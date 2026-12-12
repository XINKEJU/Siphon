import Foundation

/// MDM-aligned product identity.
///
/// Mister Download Manager keeps a small, stable set of public identifiers:
/// a self-reported user agent and a reserved pair of sidecar suffixes for part
/// data and resume state. Siphon keeps its own bundle id, user-facing name and
/// dock identity in the bundle payload, so those live in `Info.plist` rather
/// than as duplicate Swift constants; what remains here is the shape command
/// lines, IPC clients and on-disk layouts need.
public enum MDMProduct {
    public static let name = "Siphon"

    public static var version: String {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.1.0"
    }

    /// Sent when a site refuses a browser-like request and the app has to
    /// identify itself. Never used to impersonate a browser.
    public static var userAgent: String { "\(name)/\(version)" }

    /// MDM reserves `.mdm.part` / `.mdm.json`. Existing Siphon downloads use
    /// `.part` plus an internal sidecar, so the resolver below accepts both:
    /// new tasks use the MDM spelling, old tasks stay readable. No data is
    /// silently renamed — migration is an explicit operation.
    ///
    /// Only the `.mdm.part` half is implemented: resume state lives in the
    /// engine's own sidecars, so a `.mdm.json` writer never existed and its
    /// unused constant was removed with the accessor that referenced it.
    public static let partSuffix = "mdm.part"
    public static let legacyPartSuffix = "part"

    public static func dataDirectory() -> URL {
        if let override = ProcessInfo.processInfo.environment["SIPHON_DATA_DIR"], !override.isEmpty {
            return URL(fileURLWithPath: override, isDirectory: true)
        }
        return FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Siphon", isDirectory: true)
    }

    public static func partURL(for destination: URL) -> URL {
        destination.deletingPathExtension().appendingPathExtension(partSuffix)
    }

    /// Sidecar candidates for an existing download, MDM spelling first.
    public static func existingPartURLs(for destination: URL) -> [URL] {
        [partURL(for: destination),
         destination.appendingPathExtension(partSuffix),
         destination.appendingPathExtension(legacyPartSuffix)]
    }
}

