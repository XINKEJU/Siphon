import Foundation
#if canImport(AppKit)
import AppKit
#endif

extension NativeMessagingHostInstaller {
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

    static func removeLegacyExternalEntries() {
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

    /// One registered native-messaging manifest, already parsed.
    ///
    /// A stale Chrome whitelist is the most common reason `connectNative`
    /// fails, so Settings surfaces these instead of leaving users to guess —
    /// but it shows them as rows, not as a block of raw paths.
    public struct ManifestEntry: Identifiable, Sendable {
        /// Absolute path of the manifest file; unique per browser.
        public let id: String
        /// Vendor folder the file lives in (`Chrome`, `Chrome Beta`, `Mozilla`).
        public let browser: String
        /// `allowed_origins` / `allowed_extensions`, joined for display.
        public let origin: String
        /// The gateway binary the manifest points at.
        public let gatewayPath: String
    }

    /// Parsed view of every installed manifest. Order follows
    /// `installedManifestURLs()` so the display stays stable between calls.
    public static func installedManifestEntries() -> [ManifestEntry] {
        installedManifestURLs().map { url -> ManifestEntry in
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
            return ManifestEntry(id: url.path, browser: vendor,
                                 origin: origin, gatewayPath: path)
        }
    }

    /// Plain-text view used by "复制诊断信息" and by older call sites.
    public static func installedManifestSummary() -> String {
        let entries = installedManifestEntries()
        guard !entries.isEmpty else { return "未检测到已安装的原生网关清单" }
        return entries.map {
            "\($0.browser)：\($0.origin)\n  → \($0.gatewayPath)"
        }.joined(separator: "\n")
    }

}
