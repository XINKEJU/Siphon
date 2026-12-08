import Foundation
import AppKit
import Observation
import OSLog

let updaterLog = Logger(subsystem: "com.xinkeju.siphon.macos", category: "updater")

/// Self-update framework (ab-download-manager shared/updater model), adapted to
/// Siphon's zero-dependency + unsigned-adoption reality:
///  1. `check()` fetches a user-configured **HTTPS** JSON feed and compares versions.
///  2. `downloadAndInstall()` fetches the .app zip over **HTTPS**, requires a
///     valid SHA-256 from the feed, verifies the staged bundle's identity and
///     code signature, asks the user to confirm, then swaps and relaunches.
///
/// Threat model: the feed URL lives in UserDefaults (any local process can
/// rewrite it) and the feed used to allow `http://` / `file://` URLs with an
/// optional hash from that same feed. That was a full supply-chain RCE: a MITM
/// or a local process could point the updater at any `.app` and have it run.
/// Now the transport is TLS, the hash is mandatory, and the replacement bundle
/// must have the same bundle ID and the same signing identity as the running
/// app before anything is moved. The release must also carry an Ed25519
/// signature that verifies against the public key baked into this app
/// (`SiphonUpdatePublicKey`), so a compromised feed cannot authorise its own
/// package. The private key is kept offline and used by
/// `scripts/update-sign.swift`.
///
/// The feed is empty by default — the updater stays inert until the user points
/// it at e.g. a GitHub Releases `latest.json`. A build that ships a signed feed
/// sets `SiphonDefaultUpdateFeed` in Info.plist (or `SIPHON_UPDATE_FEED` at
/// build time); that value is used only until the user configures their own.
///
/// Responsibilities are split by trust boundary: pure version/URL policy in
/// `UpdateChecker+VersionRules.swift`, the download → verify → swap pipeline in
/// `UpdateChecker+Install.swift`, and release-signature / bundle identity checks
/// in `UpdateChecker+BundleTrust.swift`.
@MainActor
@Observable
public final class UpdateChecker {
    public static let shared = UpdateChecker()
    static let feedKey = "Siphon.updateFeed"
    /// Opt-in launch check. Defaults to on so a build with a default feed
    /// actually notifies users; inert when no feed is configured.
    static let autoCheckKey = "Siphon.updateAutoCheck"
    /// Last successful launch check, used to rate-limit the startup probe so a
    /// relaunch loop (crash, quick restart) does not hammer the feed.
    static let lastAutoCheckKey = "Siphon.updateLastAutoCheck"
    /// Minimum gap between launch checks. A relaunch within this window skips.
    static let autoCheckInterval: TimeInterval = 6 * 3600

    public struct UpdateInfo: Codable, Equatable {
        public var version: String
        public var url: String
        public var sha256: String?
        public var notes: String?
        /// Base64 Ed25519 signature over `"<version>\n<sha256>\n<url>"`.
        /// Verified against the public key baked into the running app, so the
        /// feed alone cannot authorise a package.
        public var signature: String?
    }

    /// Outcome of `verifyUpdateSignature`. `unavailable` means this build has no
    /// baked public key — distinct from `missing` (feed shipped no signature),
    /// because the two demand different user-facing messages.
    nonisolated enum SignatureVerdict: Equatable {
        case valid, invalid, missing, unavailable
    }

    public var status: String = ""
    public var available: UpdateInfo?
    public var checking = false
    public var installing = false

    /// The user's configured feed, falling back to the build's default.
    ///
    /// An explicitly saved empty string means "I turned this off" and is
    /// honoured as such — only a never-configured install falls back, which is
    /// what `object(forKey:)` (not `string(forKey:)`) distinguishes.
    public var feedURL: String {
        get {
            if let stored = UserDefaults.standard.object(forKey: Self.feedKey) as? String {
                return stored
            }
            return Self.defaultFeedURL
        }
        set { UserDefaults.standard.set(newValue, forKey: Self.feedKey) }
    }

    /// Feed baked in at build time. Empty when the build ships without one.
    nonisolated public static var defaultFeedURL: String {
        (Bundle.main.object(forInfoDictionaryKey: "SiphonDefaultUpdateFeed") as? String)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
    }

    /// Whether a launch check runs. On unless the user turned it off.
    public var autoCheckEnabled: Bool {
        get {
            guard UserDefaults.standard.object(forKey: Self.autoCheckKey) != nil else { return true }
            return UserDefaults.standard.bool(forKey: Self.autoCheckKey)
        }
        set { UserDefaults.standard.set(newValue, forKey: Self.autoCheckKey) }
    }

    public init() {}

    /// One launch-time check, rate-limited and silent on failure.
    ///
    /// Never surfaces an error: a missing feed, an offline machine or a rejected
    /// signature must not interrupt startup with a message. A real update lands
    /// in `available`, which the About tab and the update banner already show.
    @discardableResult
    public func checkOnLaunch() async -> Bool {
        guard autoCheckEnabled else { return false }
        let feed = feedURL.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !feed.isEmpty else { return false }
        let now = Date()
        let last = UserDefaults.standard.object(forKey: Self.lastAutoCheckKey) as? Date
        if let last, now.timeIntervalSince(last) < Self.autoCheckInterval { return false }
        // Stamp before the request: a feed that hangs or errors must not be
        // retried on every relaunch, only after the interval elapses.
        UserDefaults.standard.set(now, forKey: Self.lastAutoCheckKey)
        let previous = status
        await check()
        // Keep a manual check's message; replace a launch-check one with
        // nothing when there is no update to announce.
        if available == nil { status = previous }
        return available != nil
    }

    /// Current marketing version from the bundle ("1.2.3"); "0" when unbundled.
    public static var currentVersion: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0"
    }

    // MARK: - check

    public func check() async {
        checking = true
        available = nil
        defer { checking = false }
        let feed = feedURL.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !feed.isEmpty, let url = Self.trustedURL(feed) else {
            status = feed.isEmpty ? "未配置更新源" : "更新源必须是 HTTPS 地址（不接受本地/内网地址）"
            available = nil
            return
        }
        do {
            let (data, _) = try await URLSession.shared.data(from: url)
            guard let info = Self.parseFeed(data) else {
                status = "更新源返回了无法识别的内容"
                return
            }
            guard Self.isValidSHA256(info.sha256) else {
                status = "更新源缺少有效的 SHA-256 校验值，已拒绝更新"
                return
            }
            // With a key baked into this build, an unsigned feed is unusable:
            // refuse it during the check instead of downloading and failing.
            if Self.updatePublicKey != nil,
               (info.signature ?? "").trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                status = "更新源缺少签名，已拒绝更新"
                return
            }
            guard Self.trustedURL(info.url) != nil else {
                status = "更新包地址必须是 HTTPS 地址（不接受本地/内网地址）"
                return
            }
            if Self.isNewer(info.version, than: Self.currentVersion) {
                available = info
                status = "发现新版本 \(info.version)"
            } else {
                status = "已是最新版本（\(Self.currentVersion)）"
            }
        } catch {
            status = "检查更新失败：\(error.localizedDescription)"
        }
    }
}
