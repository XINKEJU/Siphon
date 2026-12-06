import Foundation
#if canImport(AppKit)
import AppKit
#endif

/// Installs the Siphon Native Messaging host manifest and prepares a stable
/// folder the user can load as an unpacked extension.
///
/// Why not a silent install? Chrome 44 removed the ability to install a local
/// CRX through `External Extensions` on macOS (the store signature is required),
/// and Firefox refuses unsigned add-ons on release builds. Every "one-click"
/// path that writes `external_crx` therefore ends in an extension that never
/// appears. What still works on every free browser is the developer route:
/// load the unpacked folder once. This type makes that route as short as
/// possible — native host written, folder copied somewhere stable, path on the
/// clipboard, extension page opened.
public enum NativeMessagingHostInstaller {
    public static let hostName = "com.xinkeju.siphon"
    public static let extensionIDKey = "Siphon.extensionID"
    public static let firefoxExtensionID = "siphon-connector@inkeju.com"

    /// Chromium ID pinned by the `key` in `manifest.json`. A fixed ID lets the
    /// gateway whitelist it up front.
    public static let chromiumExtensionID = "miekohmodiedgbojhghdcjpoejfgjonl"

    /// Version to advertise when the bundled manifest cannot be read.
    public static let extensionVersionFallback = "0.5.0"

    public enum Family: String, Sendable {
        case chromium
        case firefox
    }

    /// One browser Siphon can hand downloads to.
    public struct Browser: Identifiable, Sendable {
        public let id: String
        /// Also the key used by `BrowserCaptureRules.seen()`.
        public let name: String
        public let family: Family
        public let appNames: [String]
        public let bundleID: String?
        public let hostFolder: String
        /// Page the user has to open to load the extension.
        public let extensionsPage: String
        public let installed: Bool

        /// The app records a connection under the name derived from the UA,
        /// which folds Chrome variants together and all Firefox forks into
        /// "Firefox". Status rows must look up that key, not the vendor name.
        public var seenKey: String {
            switch id {
            case "chrome", "chrome-beta", "chrome-canary", "chromium":
                return "Google Chrome"
            case "firefox", "zen", "librewolf", "waterfox":
                return "Firefox"
            default:
                return name
            }
        }

        /// Absolute path of the .app when it exists, so the launcher never has
        /// to guess which copy of Chrome is running.
        public var appPath: String? {
            let fm = FileManager.default
            for name in appNames {
                for root in ["/Applications", NSHomeDirectory() + "/Applications"] {
                    let path = "\(root)/\(name).app"
                    if fm.fileExists(atPath: path) { return path }
                }
            }
            #if canImport(AppKit)
            if let bundleID,
               let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID) {
                return url.path
            }
            #endif
            return nil
        }
    }

    public struct InstallError: LocalizedError {
        let message: String
        public var errorDescription: String? { message }
    }

    private struct Vendor {
        let id: String
        let name: String
        let appNames: [String]
        let bundleID: String?
        let hostFolder: String
        let extensionsPage: String
        let family: Family
    }

    /// The bundled CRX and the gateway whitelist must agree, so the pinned ID is
    /// authoritative. Older builds stored a hand-copied ID here; it is ignored.
    public static var extensionID: String { chromiumExtensionID }

    /// The ID last written into a native-messaging manifest. Diagnostic only:
    /// the pinned ID above always wins for the whitelist, but this is the
    /// read-side consumer of `Siphon.extensionID` (which used to be write-only).
    /// The `/ping` security test also relies on this key never being rebound by
    /// a forged Origin header.
    public static var lastInstalledExtensionID: String? {
        UserDefaults.standard.string(forKey: extensionIDKey)
    }

    // MARK: - browsers

    /// Every supported free browser, installed or not.
    public static func browsers() -> [Browser] {
        let fm = FileManager.default
        let home = fm.homeDirectoryForCurrentUser
        return vendors().map { vendor in
            let appInstalled = vendor.appNames.contains { name in
                ["/Applications/\(name).app",
                 home.appendingPathComponent("Applications/\(name).app").path]
                    .contains { fm.fileExists(atPath: $0) }
            }
            #if canImport(AppKit)
            let registered = vendor.bundleID.flatMap {
                NSWorkspace.shared.urlForApplication(withBundleIdentifier: $0)
            } != nil
            #else
            let registered = false
            #endif
            return Browser(
                id: vendor.id,
                name: vendor.name,
                family: vendor.family,
                appNames: vendor.appNames,
                bundleID: vendor.bundleID,
                hostFolder: vendor.hostFolder,
                extensionsPage: vendor.extensionsPage,
                installed: appInstalled || registered)
        }
    }

    public static func installedBrowsers() -> [Browser] {
        browsers().filter(\.installed)
    }

    // MARK: - native messaging manifest

    /// Write the host manifest into every installed browser. Chromium reads
    /// `allowed_origins` (`chrome-extension://…`); Firefox reads
    /// `allowed_extensions` (the add-on ID) and rejects an origins-only file.
    @discardableResult
    public static func install(extensionID rawID: String,
                               onlyInstalled: Bool = true) throws -> [URL] {
        let id = rawID.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let isChromeID = isValidExtensionID(id)
        let isFirefoxID = id.contains("@") || id.contains("-")
        guard isChromeID || isFirefoxID else {
            throw InstallError(message: "扩展 ID 格式无效：Chrome 应为 32 位 a-p 字母，Firefox 应为 ID 或邮箱格式")
        }
        guard let gateway = gatewayPath() else {
            throw InstallError(message: "未找到 SiphonNM 网关（请先执行 swift build，或使用打包版 Siphon.app）")
        }

        let targets = onlyInstalled ? installedBrowsers() : browsers()
        var written: [URL] = []
        for browser in targets {
            let dir = homeDirectory().appendingPathComponent(browser.hostFolder, isDirectory: true)
            let file = dir.appendingPathComponent(hostName + ".json")
            let payload: [String: Any]
            switch browser.family {
            case .chromium:
                guard isChromeID else { continue }
                payload = [
                    "name": hostName,
                    "description": "Siphon native messaging gateway",
                    "path": gateway.path,
                    "type": "stdio",
                    "allowed_origins": ["chrome-extension://\(id)/"],
                ]
            case .firefox:
                // A Chromium ID is meaningless to Firefox; use the add-on ID
                // declared by browser_specific_settings.gecko.id.
                let addonID = isFirefoxID ? id : firefoxExtensionID
                payload = [
                    "name": hostName,
                    "description": "Siphon native messaging gateway",
                    "path": gateway.path,
                    "type": "stdio",
                    "allowed_extensions": [addonID],
                ]
            }
            let data = try JSONSerialization.data(withJSONObject: payload,
                                                  options: [.prettyPrinted, .sortedKeys])
            if manifestIsCurrent(file, gateway: gateway, payload: payload) { continue }
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            try data.write(to: file, options: .atomic)
            written.append(file)
        }

        UserDefaults.standard.set(id, forKey: extensionIDKey)
        return written
    }

    /// Launch-time self-heal: re-point manifests at this copy of the gateway and
    /// refresh the loadable extension folders for browsers installed now.
    @discardableResult
    public static func repairIfNeeded() -> [URL] {
        let id = extensionID
        guard !id.isEmpty else { return [] }
        // Older builds offered a local CRX through `External Extensions`.
        // Chrome 44+ ignores it and may surface a startup error, so drop the
        // stale entry while we are here.
        removeLegacyExternalEntries()
        var written = (try? install(extensionID: id, onlyInstalled: true)) ?? []
        if let report = try? prepareExtensionFolders() {
            written.append(contentsOf: report)
        }
        return written
    }

    public static func uninstall() {
        for dir in hostDirectories() {
            try? FileManager.default.removeItem(at: dir.appendingPathComponent(hostName + ".json"))
        }
        removeLegacyExternalEntries()
    }

    private static func removeLegacyExternalEntries() {
        for dir in legacyExternalExtensionDirectories() {
            try? FileManager.default.removeItem(
                at: dir.appendingPathComponent(chromiumExtensionID + ".json"))
        }
    }

    public static var isInstalled: Bool {
        !installedManifestURLs().isEmpty
    }

    public static func installedManifestURLs() -> [URL] {
        hostDirectories()
            .map { $0.appendingPathComponent(hostName + ".json") }
            .filter { FileManager.default.fileExists(atPath: $0.path) }
    }

    /// Human-readable view of installed manifests and the origins they whitelist.
    /// A stale Chrome whitelist is the most common reason `connectNative` fails,
    /// so Settings surfaces it instead of leaving users to guess.
    public static func installedManifestSummary() -> String {
        let urls = installedManifestURLs()
        guard !urls.isEmpty else { return "未检测到已安装的原生网关清单" }
        return urls.map { url -> String in
            var origin = "读取失败"
            var path = "读取失败"
            if let data = try? Data(contentsOf: url),
               let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
                if let allowed = json["allowed_origins"] as? [String] {
                    origin = allowed.joined(separator: ", ")
                } else if let allowed = json["allowed_extensions"] as? [String] {
                    origin = allowed.joined(separator: ", ")
                }
                if let p = json["path"] as? String { path = p }
            }
            let vendor = url.deletingLastPathComponent()
                .deletingLastPathComponent().lastPathComponent
            return "\(vendor)：\(origin)\n  → \(path)"
        }.joined(separator: "\n")
    }

    // MARK: - loadable extension folders

    /// Stable copy of the Chromium extension. Chrome pins the path of an
    /// unpacked extension, so it must not live inside Siphon.app (an app update
    /// would move it and Chrome would report "extension not found").
    public static var chromiumExtensionFolder: URL {
        MDMProduct.dataDirectory()
            .appendingPathComponent("BrowserExtensions/Chromium", isDirectory: true)
    }

    /// Firefox variant: same sources, but `manifest.json` carries
    /// `browser_specific_settings` and a background page instead of a worker.
    public static var firefoxExtensionFolder: URL {
        MDMProduct.dataDirectory()
            .appendingPathComponent("BrowserExtensions/Firefox", isDirectory: true)
    }

    /// Refresh both loadable folders from the bundled extension. Returns the
    /// files that changed so the UI can tell the user to reload the extension.
    @discardableResult
    public static func prepareExtensionFolders() throws -> [URL] {
        guard let source = extensionSourceFolder() else {
            throw InstallError(message: "未找到内置扩展目录，请重新打包 App")
        }
        var changed: [URL] = []
        if try syncTree(from: source, to: chromiumExtensionFolder,
                        skipping: ["manifest-firefox.json"]) {
            changed.append(chromiumExtensionFolder)
        }

        let firefoxManifest = source.appendingPathComponent("manifest-firefox.json")
        guard let manifestData = try? Data(contentsOf: firefoxManifest),
              var manifest = (try? JSONSerialization.jsonObject(with: manifestData)) as? [String: Any] else {
            throw InstallError(message: "缺少 manifest-firefox.json，无法生成 Firefox 扩展目录")
        }
        // background.js is a classic script; `type: module` is a Chrome-ism
        // and makes some Firefox builds refuse the background page.
        if var background = manifest["background"] as? [String: Any] {
            background.removeValue(forKey: "type")
            manifest["background"] = background
        }
        let firefoxManifestData = try JSONSerialization.data(
            withJSONObject: manifest, options: [.prettyPrinted, .sortedKeys])
        if try syncTree(from: source, to: firefoxExtensionFolder,
                        skipping: ["manifest.json", "manifest-firefox.json"],
                        extraFiles: ["manifest.json": firefoxManifestData]) {
            changed.append(firefoxExtensionFolder)
        }
        // The .xpi is a convenience for “load temporary add-on”; rebuild it
        // only when the folder actually moved so launch stays cheap.
        if !changed.isEmpty || !FileManager.default.fileExists(atPath: firefoxXPI.path) {
            _ = try? writeFirefoxXPI(from: firefoxExtensionFolder)
        }
        return changed
    }

    /// A temporary add-on can be picked as a folder or as an `.xpi`; both are
    /// offered because `about:debugging` accepts either.
    public static var firefoxXPI: URL {
        MDMProduct.dataDirectory().appendingPathComponent("BrowserExtensions/SiphonExtension.xpi")
    }

    @discardableResult
    private static func writeFirefoxXPI(from folder: URL) throws -> URL {
        let output = firefoxXPI
        let fm = FileManager.default
        try fm.createDirectory(at: output.deletingLastPathComponent(),
                               withIntermediateDirectories: true)
        try? fm.removeItem(at: output)
        let zip = Process()
        zip.executableURL = URL(fileURLWithPath: "/usr/bin/zip")
        zip.currentDirectoryURL = folder
        zip.arguments = ["-q", "-r", "-X", output.path, "."]
        try zip.run()
        zip.waitUntilExit()
        guard zip.terminationStatus == 0 else {
            throw InstallError(message: "打包 Firefox .xpi 失败")
        }
        return output
    }

    /// Version the extension folder carries, used for the status line.
    public static var extensionVersion: String {
        for folder in [extensionSourceFolder(), chromiumExtensionFolder] {
            guard let folder,
                  let data = try? Data(contentsOf: folder.appendingPathComponent("manifest.json")),
                  let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let version = json["version"] as? String, !version.isEmpty else { continue }
            return version
        }
        return extensionVersionFallback
    }

    /// The unpacked extension shipped with the app (or in the checkout).
    public static func extensionFolderURL() -> URL? {
        if let bundled = Bundle.main.url(forResource: "BrowserExtension", withExtension: nil) {
            return bundled
        }
        let cwd = URL(fileURLWithPath: FileManager.default.currentDirectoryPath, isDirectory: true)
        let local = cwd.appendingPathComponent("Resources/BrowserExtension", isDirectory: true)
        return FileManager.default.fileExists(atPath: local.path) ? local : nil
    }

    private static func extensionSourceFolder() -> URL? { extensionFolderURL() }

    // MARK: - paths

    private static func homeDirectory() -> URL {
        // Test/automation seam: a harness can point every vendor folder at a
        // scratch directory instead of the real ~/Library.
        if let override = ProcessInfo.processInfo.environment["SIPHON_HOME"],
           !override.isEmpty {
            return URL(fileURLWithPath: override, isDirectory: true)
        }
        return FileManager.default.homeDirectoryForCurrentUser
    }

    /// All vendor directories (Chromium + Firefox + forks).
    public static func hostDirectories() -> [URL] {
        browsers().map {
            homeDirectory().appendingPathComponent($0.hostFolder, isDirectory: true)
        }
    }

    public static func chromiumHostDirectories() -> [URL] {
        browsers().filter { $0.family == .chromium }.map {
            homeDirectory().appendingPathComponent($0.hostFolder, isDirectory: true)
        }
    }

    public static func firefoxHostDirectories() -> [URL] {
        browsers().filter { $0.family == .firefox }.map {
            homeDirectory().appendingPathComponent($0.hostFolder, isDirectory: true)
        }
    }

    /// Absolute path of the gateway binary. A shipped app carries it in
    /// `Contents/Resources`; a `swift build` checkout uses `.build/release`.
    public static func gatewayPath() -> URL? {
        let fm = FileManager.default
        var candidates: [URL] = []
        if let bundled = Bundle.main.url(forResource: "SiphonNM", withExtension: nil) {
            candidates.append(bundled)
        }
        let bundle = Bundle.main.bundleURL
        candidates.append(bundle.appendingPathComponent("Contents/Resources/SiphonNM"))
        candidates.append(bundle.appendingPathComponent("Contents/MacOS/SiphonNM"))
        if let dir = Bundle.main.executableURL?.deletingLastPathComponent() {
            candidates.append(dir.appendingPathComponent("SiphonNM"))
        }
        let cwd = URL(fileURLWithPath: fm.currentDirectoryPath, isDirectory: true)
        candidates.append(cwd.appendingPathComponent(".build/debug/SiphonNM"))
        candidates.append(cwd.appendingPathComponent(".build/release/SiphonNM"))
        return candidates.first { fm.isExecutableFile(atPath: $0.path) }
    }

    public static func isValidExtensionID(_ id: String) -> Bool {
        let allowed = Set("abcdefghijklmnop")
        return id.count == 32 && id.allSatisfy { allowed.contains($0) }
    }

    // MARK: - vendor folders

    private static func vendors() -> [Vendor] {
        let support = "Library/Application Support"
        return [
            Vendor(id: "chrome", name: "Google Chrome",
                   appNames: ["Google Chrome"], bundleID: "com.google.Chrome",
                   hostFolder: "\(support)/Google/Chrome/NativeMessagingHosts",
                   extensionsPage: "chrome://extensions", family: .chromium),
            Vendor(id: "chrome-beta", name: "Google Chrome Beta",
                   appNames: ["Google Chrome Beta"], bundleID: "com.google.Chrome.beta",
                   hostFolder: "\(support)/Google/Chrome Beta/NativeMessagingHosts",
                   extensionsPage: "chrome://extensions", family: .chromium),
            Vendor(id: "chrome-canary", name: "Google Chrome Canary",
                   appNames: ["Google Chrome Canary"], bundleID: "com.google.Chrome.canary",
                   hostFolder: "\(support)/Google/Chrome Canary/NativeMessagingHosts",
                   extensionsPage: "chrome://extensions", family: .chromium),
            Vendor(id: "chromium", name: "Chromium",
                   appNames: ["Chromium"], bundleID: "org.chromium.Chromium",
                   hostFolder: "\(support)/Chromium/NativeMessagingHosts",
                   extensionsPage: "chrome://extensions", family: .chromium),
            Vendor(id: "edge", name: "Microsoft Edge",
                   appNames: ["Microsoft Edge"], bundleID: "com.microsoft.edgemac",
                   hostFolder: "\(support)/Microsoft Edge/NativeMessagingHosts",
                   extensionsPage: "edge://extensions", family: .chromium),
            Vendor(id: "brave", name: "Brave",
                   appNames: ["Brave Browser"], bundleID: "com.brave.Browser",
                   hostFolder: "\(support)/BraveSoftware/Brave-Browser/NativeMessagingHosts",
                   extensionsPage: "brave://extensions", family: .chromium),
            Vendor(id: "opera", name: "Opera",
                   appNames: ["Opera"], bundleID: "com.operasoftware.Opera",
                   hostFolder: "\(support)/com.operasoftware.Opera/NativeMessagingHosts",
                   extensionsPage: "opera://extensions", family: .chromium),
            Vendor(id: "vivaldi", name: "Vivaldi",
                   appNames: ["Vivaldi"], bundleID: "com.vivaldi.Vivaldi",
                   hostFolder: "\(support)/Vivaldi/NativeMessagingHosts",
                   extensionsPage: "vivaldi://extensions", family: .chromium),
            Vendor(id: "firefox", name: "Firefox",
                   appNames: ["Firefox"], bundleID: "org.mozilla.firefox",
                   hostFolder: "\(support)/Mozilla/NativeMessagingHosts",
                   extensionsPage: "about:debugging#/runtime/this-firefox", family: .firefox),
            Vendor(id: "zen", name: "Zen",
                   appNames: ["Zen"], bundleID: "app.zen-browser.zen",
                   hostFolder: "\(support)/zen/NativeMessagingHosts",
                   extensionsPage: "about:debugging#/runtime/this-firefox", family: .firefox),
            Vendor(id: "librewolf", name: "LibreWolf",
                   appNames: ["LibreWolf"], bundleID: "org.mozilla.librewolf",
                   hostFolder: "\(support)/LibreWolf/NativeMessagingHosts",
                   extensionsPage: "about:debugging#/runtime/this-firefox", family: .firefox),
            Vendor(id: "waterfox", name: "Waterfox",
                   appNames: ["Waterfox"], bundleID: "net.waterfox.waterfox",
                   hostFolder: "\(support)/Waterfox/NativeMessagingHosts",
                   extensionsPage: "about:debugging#/runtime/this-firefox", family: .firefox),
        ]
    }

    /// Legacy `External Extensions` folders (written by older builds); kept so
    /// `uninstall()` can clean them up even though they no longer install.
    private static func legacyExternalExtensionDirectories() -> [URL] {
        browsers()
            .filter { $0.family == .chromium }
            .map {
                homeDirectory().appendingPathComponent($0.hostFolder, isDirectory: true)
                    .deletingLastPathComponent()
                    .appendingPathComponent("External Extensions", isDirectory: true)
            }
    }

    /// A manifest left alone only when it already names this gateway and this
    /// exact allow-list — anything else is a stale copy.
    private static func manifestIsCurrent(_ url: URL, gateway: URL,
                                          payload: [String: Any]) -> Bool {
        guard let data = try? Data(contentsOf: url),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let path = json["path"] as? String, path == gateway.path else { return false }
        if let expected = payload["allowed_origins"] as? [String] {
            return (json["allowed_origins"] as? [String]) == expected
        }
        if let expected = payload["allowed_extensions"] as? [String] {
            return (json["allowed_extensions"] as? [String]) == expected
        }
        return false
    }

    // MARK: - directory sync

    /// Copy `source` into `destination`, touching only files whose bytes changed
    /// and deleting files that no longer exist in the source. Returns true when
    /// anything was written or removed.
    @discardableResult
    private static func syncTree(from source: URL, to destination: URL,
                                 skipping names: Set<String>,
                                 extraFiles: [String: Data] = [:]) throws -> Bool {
        let fm = FileManager.default
        try fm.createDirectory(at: destination, withIntermediateDirectories: true)

        var wanted: Set<String> = []
        var changed = false

        if let walker = fm.enumerator(at: source, includingPropertiesForKeys: [.isRegularFileKey]) {
            for case let fileURL as URL in walker {
                guard let relative = relativePath(of: fileURL, under: source),
                      !names.contains(relative) else { continue }
                let values = try? fileURL.resourceValues(forKeys: [.isRegularFileKey])
                guard values?.isRegularFile == true else { continue }
                wanted.insert(relative)
                let data = try Data(contentsOf: fileURL)
                let target = destination.appendingPathComponent(relative)
                try fm.createDirectory(at: target.deletingLastPathComponent(),
                                       withIntermediateDirectories: true)
                if (try? Data(contentsOf: target)) != data {
                    try data.write(to: target, options: .atomic)
                    changed = true
                }
            }
        }

        for (relative, data) in extraFiles {
            wanted.insert(relative)
            let target = destination.appendingPathComponent(relative)
            try fm.createDirectory(at: target.deletingLastPathComponent(),
                                   withIntermediateDirectories: true)
            if (try? Data(contentsOf: target)) != data {
                try data.write(to: target, options: .atomic)
                changed = true
            }
        }

        if let walker = fm.enumerator(at: destination, includingPropertiesForKeys: [.isRegularFileKey]) {
            var stale: [URL] = []
            for case let fileURL as URL in walker {
                guard let relative = relativePath(of: fileURL, under: destination) else { continue }
                let values = try? fileURL.resourceValues(forKeys: [.isRegularFileKey])
                guard values?.isRegularFile == true else { continue }
                if !wanted.contains(relative) { stale.append(fileURL) }
            }
            for file in stale {
                try? fm.removeItem(at: file)
                changed = true
            }
        }
        return changed
    }

    /// Path of `url` relative to `root`, resolving `/tmp` → `/private/tmp` and
    /// other symlinks so the two enumerators agree on the same keys.
    private static func relativePath(of url: URL, under root: URL) -> String? {
        let rootComponents = root.resolvingSymlinksInPath().standardizedFileURL.pathComponents
        let components = url.resolvingSymlinksInPath().standardizedFileURL.pathComponents
        guard components.count > rootComponents.count,
              Array(components.prefix(rootComponents.count)) == rootComponents else {
            return nil
        }
        return components.dropFirst(rootComponents.count).joined(separator: "/")
    }
}
