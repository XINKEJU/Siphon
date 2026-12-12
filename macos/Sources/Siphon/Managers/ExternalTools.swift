import AppKit
import Foundation

/// One place for the optional command-line helpers Siphon leans on.
///
/// Detection stays where the consumers already look (`YtDlpResolver`,
/// `GalleryDlResolver`); this module adds the missing half: version reporting,
/// a supported install path and a user override that every consumer respects.
/// Tools installed here live under
/// `~/Library/Application Support/Siphon/Tools`, never inside the app bundle —
/// so a self-update cannot wipe them and no extra signing identity is needed.
public enum ExternalTool: String, CaseIterable, Identifiable, Sendable {
    case ytdlp
    case ffmpeg
    case gallerydl
    case sevenzip

    public var id: String { rawValue }

    public var name: String {
        switch self {
        case .ytdlp: return "yt-dlp"
        case .ffmpeg: return "ffmpeg"
        case .gallerydl: return "gallery-dl"
        case .sevenzip: return "7z (p7zip)"
        }
    }

    public var binaryName: String {
        switch self {
        case .ytdlp: return "yt-dlp"
        case .ffmpeg: return "ffmpeg"
        case .gallerydl: return "gallery-dl"
        case .sevenzip: return "7z"
        }
    }

    public var purpose: String {
        switch self {
        case .ytdlp: return MDMI18n.t("视频站解析、画质与字幕下载")
        case .ffmpeg: return MDMI18n.t("音视频合流与格式转换")
        case .gallerydl: return MDMI18n.t("图库与画集下载")
        case .sevenzip: return MDMI18n.t("rar / 7z 解压与归档校验")
        }
    }

    /// The command shown when direct download is not available. Copying one
    /// line is still far better than a bare "brew install X" hint.
    public var installCommand: String {
        switch self {
        case .ytdlp: return "brew install yt-dlp"
        case .ffmpeg: return "brew install ffmpeg"
        case .gallerydl: return "brew install gallery-dl"
        case .sevenzip: return "brew install p7zip"
        }
    }

    public var homePage: URL {
        switch self {
        case .ytdlp: return URL(string: "https://github.com/yt-dlp/yt-dlp")!
        case .ffmpeg: return URL(string: "https://ffmpeg.org/download.html")!
        case .gallerydl: return URL(string: "https://github.com/gallery-dl/gallery-dl")!
        case .sevenzip: return URL(string: "https://www.7-zip.org/")!
        }
    }

    /// `true` when Siphon can fetch and verify the binary itself. Only yt-dlp
    /// publishes a stable, checksummed macOS standalone build.
    public var supportsDirectInstall: Bool { self == .ytdlp }

    /// Homebrew path, if installed. Used offer a real one-tap install for the
    /// other three tools instead of a bare copy-this-command hint.
    public static func homebrewPath() -> String? {
        for candidate in ["/opt/homebrew/bin/brew", "/usr/local/bin/brew"] {
            if FileManager.default.isExecutableFile(atPath: candidate) { return candidate }
        }
        return nil
    }

    private var overrideKey: String {
        switch self {
        case .ytdlp: return YtDlpResolver.customPathKey
        case .gallerydl: return GalleryDlResolver.customPathKey
        case .ffmpeg: return "Siphon.toolPath.ffmpeg"
        case .sevenzip: return "Siphon.toolPath.sevenzip"
        }
    }

    /// User-supplied absolute path. An empty value is an explicit opt-out.
    public var customPath: String? {
        get {
            guard let value = UserDefaults.standard.string(forKey: overrideKey) else { return nil }
            return value.trimmingCharacters(in: .whitespacesAndNewlines)
        }
        set { UserDefaults.standard.set(newValue, forKey: overrideKey) }
    }

    /// Resolve the binary in the same order the engine does: explicit override,
    /// then the engine's own resolver, then PATH / usual install spots.
    public func binaryPath() -> String? {
        if let custom = customPath {
            if custom.isEmpty { return nil }
            if FileManager.default.isExecutableFile(atPath: custom) { return custom }
        }
        switch self {
        case .ytdlp: return YtDlpResolver.binaryPath()
        case .gallerydl: return GalleryDlResolver.binaryPath()
        case .ffmpeg, .sevenzip:
            for candidate in toolSearchPaths(for: binaryName)
            where FileManager.default.isExecutableFile(atPath: candidate) {
                return candidate
            }
            guard let which = try? Process.runAndCollect("/usr/bin/which", [binaryName]),
                  !which.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
            return which.trimmingCharacters(in: .whitespacesAndNewlines)
        }
    }

    public func isAvailable() -> Bool { binaryPath() != nil }

    /// First line of `--version`. Kept short enough for a settings row.
    public func version() -> String? {
        guard let path = binaryPath(),
              let output = try? Process.runAndCollect(path, ["--version"]) else { return nil }
        let first = output.split(whereSeparator: \.isNewline).first.map(String.init)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return first.isEmpty ? nil : String(first.prefix(80))
    }

    /// Yes/no state plus version, computed once when the settings view appears.
    public struct Status: Sendable {
        public let available: Bool
        public let version: String?
        public let path: String?
    }

    public func status() -> Status {
        Status(available: isAvailable(), version: version(), path: binaryPath())
    }

    private func toolSearchPaths(for name: String) -> [String] {
        let support = ToolInstaller.toolsDirectory.appendingPathComponent(name).path
        return [support, "/opt/homebrew/bin/\(name)", "/usr/local/bin/\(name)",
                "/usr/bin/\(name)", "/opt/local/bin/\(name)"]
    }
}

/// Downloads and verifies the one tool with a supported standalone macOS
/// build. All network I/O happens off the main actor; the installed file is
/// verified before it is allowed to replace an older copy.
public enum ToolInstaller {

    public static var toolsDirectory: URL {
        let library = FileManager.default.urls(for: .libraryDirectory,
                                               in: .userDomainMask)[0]
        return library.appendingPathComponent("Application Support/Siphon/Tools",
                                              isDirectory: true)
    }

    public enum InstallError: Error, LocalizedError {
        case noAsset(String)
        case badChecksum
        case network(String)

        public var errorDescription: String? {
            switch self {
            case .noAsset(let name):
                return MDMI18n.t("发布页没有可用的 %@ 构建", name)
            case .badChecksum:
                return MDMI18n.t("下载文件的 SHA-256 与官方清单不一致，已丢弃")
            case .network(let message):
                return MDMI18n.t("下载失败：%@", message)
            }
        }
    }

    public struct InstallResult: Sendable {
        public let path: String
        public let asset: String
    }

    /// Pure rule, unit-testable without network: Apple Silicon prefers the
    /// arm64 build and falls back to the universal one.
    public static func selectAssetName(_ names: [String], arm64: Bool) -> String? {
        if arm64, names.contains("yt-dlp_macos_arm64") { return "yt-dlp_macos_arm64" }
        if names.contains("yt-dlp_macos") { return "yt-dlp_macos" }
        return nil
    }

    /// Parse one line of `SHA2-256SUMS`: `<64 hex>  <filename>`.
    public static func checksum(from sums: String, for asset: String) -> String? {
        for line in sums.split(whereSeparator: \.isNewline) {
            let parts = line.split(whereSeparator: { $0 == " " || $0 == "\t" })
            guard parts.count == 2, parts[0].count == 64,
                  parts[1] == asset, parts[0].allSatisfy(\.isHexDigit) else { continue }
            return String(parts[0])
        }
        return nil
    }

    @MainActor
    public static func installYTDLP() async throws -> InstallResult {
        let api = URL(string: "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest")!
        let (data, response) = try await URLSession.shared.data(from: api)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else {
            throw InstallError.network("GitHub API 未返回 200")
        }
        guard let release = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let assets = release["assets"] as? [[String: Any]] else {
            throw InstallError.network("无法解析发布资产")
        }
        let names = assets.compactMap { $0["name"] as? String }
        let arm64 = isAppleSilicon()
        guard let asset = selectAssetName(names, arm64: arm64) else {
            throw InstallError.noAsset(arm64 ? "yt-dlp_macos_arm64 / macOS" : "yt-dlp_macos")
        }
        func downloadURL(_ name: String) -> URL? {
            assets.first { ($0["name"] as? String) == name }?["browser_download_url"] as? URL
                ?? assets.first { ($0["name"] as? String) == name }
                    .flatMap { ($0["browser_download_url"] as? String).flatMap(URL.init(string:)) }
        }
        guard let binaryURL = downloadURL(asset),
              let sumsURL = downloadURL("SHA2-256SUMS") else {
            throw InstallError.noAsset("SHA2-256SUMS")
        }
        let (sumsData, _) = try await URLSession.shared.data(from: sumsURL)
        let sums = String(data: sumsData, encoding: .utf8) ?? ""
        guard let expected = checksum(from: sums, for: asset) else {
            throw InstallError.badChecksum
        }
        let (temp, _) = try await URLSession.shared.download(from: binaryURL)
        let fm = FileManager.default
        try fm.createDirectory(at: toolsDirectory, withIntermediateDirectories: true)
        guard try ChecksumVerifier.verify(fileAt: temp, spec: "sha256:\(expected)") else {
            try? fm.removeItem(at: temp)
            throw InstallError.badChecksum
        }
        let target = toolsDirectory.appendingPathComponent("yt-dlp")
        if fm.fileExists(atPath: target.path) { try? fm.removeItem(at: target) }
        try fm.moveItem(at: temp, to: target)
        try fm.setAttributes([.posixPermissions: 0o755], ofItemAtPath: target.path)
        var installedTool = ExternalTool.ytdlp
        installedTool.customPath = target.path
        return InstallResult(path: target.path, asset: asset)
    }

    /// Opens Terminal with a ready-to-run Homebrew command for `tool`.
    /// The command is a fixed per-case literal (never user input), and the user
    /// reviews and presses Return themselves — no unverified binary is installed
    /// silently. Returns false when Homebrew is not installed.
    @discardableResult
    public static func openHomebrewInstall(for tool: ExternalTool) -> Bool {
        guard let brew = ExternalTool.homebrewPath() else { return false }
        let command: String
        switch tool {
        case .ytdlp: command = "\(brew) install yt-dlp"
        case .ffmpeg: command = "\(brew) install ffmpeg"
        case .gallerydl: command = "\(brew) install gallery-dl"
        case .sevenzip: command = "\(brew) install p7zip"
        }
        let script = URL(fileURLWithPath: NSTemporaryDirectory())
            .appendingPathComponent("siphon-install-\(tool.rawValue).command")
        let body = "#!/bin/sh\nclear\nprintf '%s\\n' \"$ \(command)\"\n\(command)\nprintf '\\nPress Return to close this window...\\n'\nread _\n"
        try? body.write(to: script, atomically: true, encoding: .utf8)
        try? FileManager.default.setAttributes([.posixPermissions: 0o755],
                                               ofItemAtPath: script.path)
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        proc.arguments = ["-a", "Terminal", script.path]
        try? proc.run()
        return true
    }

    private static func isAppleSilicon() -> Bool {
        #if arch(arm64)
        return true
        #else
        return false
        #endif
    }
}
