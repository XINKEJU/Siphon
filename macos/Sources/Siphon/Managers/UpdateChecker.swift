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
    /// `ETag` of the last `releases/latest` response. Revalidating with
    /// `If-None-Match` returns 304, which GitHub does not count against the
    /// 60/hour quota — so polling costs nothing while nothing changed.
    static let releaseETagKey = "Siphon.updateReleaseETag"

    public struct UpdateInfo: Codable, Equatable {
        public var version: String
        public var url: String
        public var sha256: String?
        public var notes: String?
        /// Base64 Ed25519 signature over `"<version>\n<sha256>\n<url>"`.
        /// Verified against the public key baked into the running app, so the
        /// feed alone cannot authorise a package.
        public var signature: String?
        /// Release page (GitHub only), used when a build cannot auto-install.
        public var pageURL: String?
        /// Release tag as published (`v0.6.3`), needed to locate the release's
        /// asset list. The marketing version drops the `v`.
        public var tag: String?
        /// Where this came from. A GitHub release is authorised by its asset
        /// digest plus the staged-bundle checks; a custom feed additionally
        /// needs the Ed25519 signature.
        public var origin: Origin = .feed

        public init(version: String, url: String, sha256: String? = nil,
                    notes: String? = nil, signature: String? = nil,
                    pageURL: String? = nil, tag: String? = nil,
                    origin: Origin = .feed) {
            self.version = version
            self.url = url
            self.sha256 = sha256
            self.notes = notes
            self.signature = signature
            self.pageURL = pageURL
            self.tag = tag
            self.origin = origin
        }
    }

    /// Which publisher an update came from, because the two have different
    /// trust anchors (see `downloadAndInstall`).
    public enum Origin: String, Codable, Sendable {
        case feed, github
    }

    /// Where to look for updates. GitHub is the default: the app ships with no
    /// feed and "check for updates" used to be a dead button until the user
    /// pasted a JSON URL.
    public enum SourceChoice: String, CaseIterable, Sendable {
        case github, feed, disabled

        public var title: String {
            switch self {
            case .github: return "GitHub Releases"
            case .feed: return "自定义 JSON 更新源"
            case .disabled: return "不检查"
            }
        }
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

    // MARK: - source

    static let sourceKey = "Siphon.updateSource"

    /// `owner/repo` for GitHub releases. Overridable from Info.plist so a fork
    /// does not have to edit code to point the updater at itself.
    nonisolated public static var githubRepo: String {
        let configured = (Bundle.main.object(forInfoDictionaryKey: "SiphonUpdateRepo") as? String)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return configured.isEmpty ? "XINKEJU/Siphon" : configured
    }

    nonisolated public static var githubReleaseAPI: URL? {
        trustedURL("https://api.github.com/repos/\(githubRepo)/releases/latest")
    }

    /// No-quota fallback used when the REST API answers 403/429.
    nonisolated public static var githubAtomFeed: URL? {
        trustedURL("https://github.com/\(githubRepo)/releases.atom")
    }

    /// Which publisher to ask. A feed the user configured wins over the default
    /// so an existing setup keeps working after the GitHub default lands.
    public var sourceChoice: SourceChoice {
        get {
            if let raw = UserDefaults.standard.string(forKey: Self.sourceKey),
               let choice = SourceChoice(rawValue: raw) {
                return choice
            }
            let configured = (UserDefaults.standard.object(forKey: Self.feedKey) as? String) ?? ""
            if !configured.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                return .feed
            }
            return .github
        }
        set { UserDefaults.standard.set(newValue.rawValue, forKey: Self.sourceKey) }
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
        guard autoCheckEnabled, sourceChoice != .disabled else { return false }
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
    nonisolated public static var currentVersion: String {
        Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0"
    }

    // MARK: - check

    public func check() async {
        checking = true
        available = nil
        defer { checking = false }
        switch sourceChoice {
        case .disabled:
            status = "更新检查已关闭"
        case .github:
            await checkGitHub()
        case .feed:
            await checkFeed()
        }
    }

    /// GitHub Releases, quota-free path first.
    ///
    /// The REST API allows 60 unauthenticated requests per hour **per IP**, and
    /// a machine can burn that budget without Siphon sending anything (this one
    /// did: `remaining: 0`). A rate-limited API used to mean "version only,
    /// install by opening the browser", which silently disabled the one-click
    /// install that is the whole point of the updater. The public pages carry
    /// the same information and are not quota-limited:
    ///   * `releases.atom` → newest tag + release notes,
    ///   * `releases/expanded_assets/{tag}` → asset names, URLs and sha256.
    private func checkGitHub() async {
        if await loadGitHubAtom() { return }
        await checkGitHubREST()
    }

    /// Atom-first discovery. Returns false when the feed itself is unusable, so
    /// the caller can still try the API.
    @discardableResult
    private func loadGitHubAtom() async -> Bool {
        guard let url = Self.githubAtomFeed else { return false }
        let (data, response) = await Self.fetch(url)
        guard let data,
              response.map({ (200...299).contains($0.statusCode) }) ?? true,
              let info = Self.parseGitHubAtom(data, repo: Self.githubRepo) else { return false }
        guard Self.isNewer(info.version, than: Self.currentVersion) else {
            status = "已是最新版本（\(Self.currentVersion)）"
            return true
        }
        var update = info
        if let tag = info.tag, let asset = await loadGitHubAsset(tag: tag) {
            update.url = asset.url
            update.sha256 = asset.sha256
        }
        available = update
        status = update.sha256 == nil
            ? "发现新版本 \(update.version)（该版本未提供校验值，点安装会打开发布页）"
            : "发现新版本 \(update.version)"
        return true
    }

    /// Read `expanded_assets/{tag}` and pick the install package. No quota, and
    /// GitHub prints each asset's `sha256:` next to its name.
    private func loadGitHubAsset(tag: String) async -> ReleaseAsset? {
        guard let url = Self.expandedAssetsURL(tag: tag, repo: Self.githubRepo) else { return nil }
        let (data, response) = await Self.fetch(url)
        guard let data,
              response.map({ (200...299).contains($0.statusCode) }) ?? true else { return nil }
        let html = String(decoding: data, as: UTF8.self)
        return Self.preferredAsset(Self.parseExpandedAssets(html, tag: tag, repo: Self.githubRepo))
    }

    /// REST path: only reached when the Atom feed is unreachable. It brings
    /// richer notes and a guaranteed digest while the quota lasts.
    private func checkGitHubREST() async {
        guard let url = Self.githubReleaseAPI else {
            status = "更新源地址无效"
            return
        }
        var request = URLRequest(url: url)
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        request.setValue("Siphon/\(Self.currentVersion)", forHTTPHeaderField: "User-Agent")
        request.timeoutInterval = 20
        // Conditional request: a 304 does not count against the hourly quota,
        // so a flapping feed costs nothing while nothing has changed.
        if let etag = UserDefaults.standard.string(forKey: Self.releaseETagKey) {
            request.setValue(etag, forHTTPHeaderField: "If-None-Match")
        }
        do {
            let (data, response) = try await URLSession.shared.data(for: request)
            if let http = response as? HTTPURLResponse {
                switch http.statusCode {
                case 200...299:
                    if let etag = http.value(forHTTPHeaderField: "Etag") {
                        UserDefaults.standard.set(etag, forKey: Self.releaseETagKey)
                    }
                case 304:
                    await checkGitHubAtom()
                    return
                case 404: status = "GitHub 上还没有发布版本"; return
                case 403, 429:
                    await checkGitHubAtom()
                    return
                default: status = "GitHub 返回 HTTP \(http.statusCode)"; return
                }
            }
            guard let info = Self.parseGitHubRelease(data) else {
                // `releases/latest` can answer with a non-version ref; the Atom
                // feed is where the newest *version* tag is found, so defer to
                // it instead of reporting an unreadable release.
                if await loadGitHubAtom() { return }
                status = "GitHub 返回了无法识别的内容"
                return
            }
            if Self.isNewer(info.version, than: Self.currentVersion) {
                available = info
                status = "发现新版本 \(info.version)"
            } else {
                status = "已是最新版本（\(Self.currentVersion)）"
            }
        } catch {
            // Offline, DNS failure, TLS hiccup: the Atom feed is a different
            // host path and often still works, so try it before reporting.
            await checkGitHubAtom(message: error.localizedDescription)
        }
    }

    /// Last-resort announcement path when both the API and the first Atom
    /// attempt failed. The message carries the underlying failure.
    private func checkGitHubAtom(message: String? = nil) async {
        if await loadGitHubAtom() { return }
        status = message.map { "检查更新失败：\($0)" }
            ?? "检查更新失败：GitHub 无响应"
    }

    /// Small GET helper with the identity header GitHub asks for.
    nonisolated static func fetch(_ url: URL) async -> (Data?, HTTPURLResponse?) {
        var request = URLRequest(url: url)
        request.setValue("Siphon/\(currentVersion)", forHTTPHeaderField: "User-Agent")
        request.timeoutInterval = 20
        do {
            let (data, response) = try await URLSession.shared.data(for: request)
            return (data, response as? HTTPURLResponse)
        } catch {
            return (nil, nil)
        }
    }

    private func checkFeed() async {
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
