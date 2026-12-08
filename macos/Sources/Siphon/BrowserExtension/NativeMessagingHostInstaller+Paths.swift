import Foundation
#if canImport(AppKit)
import AppKit
#endif

extension NativeMessagingHostInstaller {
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
    static func writeFirefoxXPI(from folder: URL) throws -> URL {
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
        let local = cwd.appendingPathComponent("macos/Resources/BrowserExtension", isDirectory: true)
        return FileManager.default.fileExists(atPath: local.path) ? local : nil
    }

    static func extensionSourceFolder() -> URL? { extensionFolderURL() }

    // MARK: - paths

    static func homeDirectory() -> URL {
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

    static func vendors() -> [Vendor] {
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
    static func legacyExternalExtensionDirectories() -> [URL] {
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
    static func manifestIsCurrent(_ url: URL, gateway: URL,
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

}
