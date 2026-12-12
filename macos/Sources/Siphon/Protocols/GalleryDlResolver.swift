import Foundation

/// gallery-dl is MDM's gallery backend. Siphon treats it the same way it treats
/// yt-dlp: an optional external binary used only for hosts where an image/album
/// downloader is the right tool. When it is missing, gallery URLs fall through
/// to the normal download path.
public enum GalleryDlResolver {
    /// Settings → External tools can pin a binary outside PATH.
    public static let customPathKey = "Siphon.toolPath.gallerydl"

    public enum ResolverError: Error, LocalizedError {
        case unavailable
        case failed(String)

        public var errorDescription: String? {
            switch self {
            case .unavailable:
                return "未找到 gallery-dl（brew install gallery-dl 或在设置中指定路径）"
            case .failed(let message):
                return "图库下载失败：\(message)"
            }
        }
    }

    /// Popular hosts from gallery-dl's supported-site list. Unknown hosts still
    /// work when the user submits them explicitly; this set is for auto-detection.
    private static let knownHosts: [String] = [
        "pixiv.net", "deviantart.com", "artstation.com", "twitter.com", "x.com",
        "instagram.com", "reddit.com", "tumblr.com", "flickr.com", "imgur.com",
        "danbooru.donmai.us", "gelbooru.com", "safebooru.org", "e-hentai.org",
        "exhentai.org", "nhentai.net", "hitomi.la", "sankakucomplex.com",
        "booru.org", "yande.re", "konachan.com", "rule34.xxx", "paheal.net",
        "weibo.com", "lofter.com", "bcy.net", "huaban.com", "duitang.com",
        "behance.net", "dribbble.com", "500px.com", "photobucket.com",
        "newgrounds.com", "webtoons.com", "mangadex.org", "mangareader.net",
    ]

    public static func isSupported(_ url: URL) -> Bool {
        guard let host = url.host?.lowercased() else { return false }
        return knownHosts.contains { host == $0 || host.hasSuffix("." + $0) }
    }

    /// Env override first so tests and non-standard installs work; an empty
    /// override disables gallery handling even if a binary is installed.
    public static func binaryPath() -> String? {
        // Settings → Integration → External tools may pin a binary outside PATH.
        if let raw = UserDefaults.standard.string(forKey: Self.customPathKey) {
            let custom = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if custom.isEmpty { return nil }
            if FileManager.default.isExecutableFile(atPath: custom) { return custom }
        }
        if let p = ProcessInfo.processInfo.environment["SIPHON_GALLERY_DL_PATH"] {
            if p.isEmpty { return nil }
            if FileManager.default.isExecutableFile(atPath: p) { return p }
        }
        let home = NSHomeDirectory()
        let candidates = [
            "/opt/homebrew/bin/gallery-dl",
            "/usr/local/bin/gallery-dl",
            "/usr/bin/gallery-dl",
            "/opt/local/bin/gallery-dl",
            home + "/.local/bin/gallery-dl",
            home + "/Library/Python/3.12/bin/gallery-dl",
            home + "/Library/Python/3.13/bin/gallery-dl",
        ]
        for candidate in candidates where FileManager.default.isExecutableFile(atPath: candidate) {
            return candidate
        }
        guard let which = try? Process.runAndCollect("/usr/bin/which", ["gallery-dl"]),
              !which.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return which.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    public static func available() -> Bool { binaryPath() != nil }

    public static var enabled: Bool {
        get {
            if UserDefaults.standard.object(forKey: "Siphon.gallerydl") == nil {
                return available()
            }
            return UserDefaults.standard.bool(forKey: "Siphon.gallerydl")
        }
        set { UserDefaults.standard.set(newValue, forKey: "Siphon.gallerydl") }
    }
}