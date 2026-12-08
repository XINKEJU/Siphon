import Foundation
import AppKit

/// The only destructive path in the updater: download → verify → swap → relaunch.
///
/// Every check runs before anything on disk is replaced, and each failure
/// returns with a user-visible `status` while the running app stays untouched.
extension UpdateChecker {

    /// Download the update, verify it, swap the bundle and relaunch. Only the
    /// last step is destructive and only after every earlier one succeeded.
    public func downloadAndInstall() async {
        guard let info = available else { return }
        installing = true
        defer { installing = false }
        status = "正在下载更新…"
        guard let url = Self.trustedURL(info.url) else {
            status = "更新包地址无效（要求 HTTPS）"
            return
        }
        guard let expectedSHA = info.sha256?.trimmingCharacters(in: .whitespacesAndNewlines)
                .lowercased(), Self.isValidSHA256(expectedSHA) else {
            // GitHub does not guarantee a digest on old assets. Refusing to
            // install an unhashed package is right, but saying "已取消" and
            // stopping there leaves the user with a version number and no way
            // to get it — so send them to the release page instead.
            if info.origin == .github, let page = info.pageURL, let pageURL = URL(string: page) {
                status = "此版本未提供校验值，已打开 GitHub 下载页面"
                NSWorkspace.shared.open(pageURL)
            } else {
                status = "更新源缺少有效的 SHA-256 校验值，已取消"
            }
            return
        }
        let tmp = FileManager.default.temporaryDirectory
            .appendingPathComponent("SiphonUpdate-\(UUID().uuidString)")
        try? FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }
        let zip = tmp.appendingPathComponent("update.zip")
        do {
            // URLSession.download streams to a temp file on disk — update
            // packages are tens of MB and must not be buffered in memory.
            let (tmpFile, resp) = try await URLSession.shared.download(from: url)
            if let http = resp as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
                status = "下载更新失败：HTTP \(http.statusCode)"
                return
            }
            try FileManager.default.moveItem(at: tmpFile, to: zip)
        } catch {
            status = "下载更新失败：\(error.localizedDescription)"
            return
        }
        guard Self.sha256Hex(of: zip) == expectedSHA else {
            status = "更新包校验失败（SHA-256 不匹配），已取消"
            return
        }
        // Feed-independent trust: the release signature must verify against the
        // Ed25519 public key baked into this app. A feed that rewrites both the
        // hash and the package cannot produce a valid signature. When the key
        // is missing the updater is disabled rather than falling back to the
        // feed hash alone.
        let signedPayload = Data("\(info.version)\n\(expectedSHA)\n\(info.url)".utf8)
        let signatureVerdict = Self.verifyUpdateSignature(info.signature, payload: signedPayload)
        switch signatureVerdict {
        case .missing:
            // A GitHub release is authorised by its asset digest plus the
            // staged-bundle checks below; the Ed25519 key only signs custom
            // feeds, which the app cannot otherwise tell apart from any other
            // JSON on the internet.
            if info.origin == .github { break }
            status = "更新源缺少签名，已取消"
            return
        case .invalid:
            status = "更新包签名校验失败，已取消"
            return
        case .unavailable:
            status = "此构建未内置更新公钥，已禁用自动更新"
            return
        case .valid:
            break
        }
        status = "正在解压更新…"
        let staging = tmp.appendingPathComponent("staged")
        let ditto = Process()
        ditto.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        ditto.arguments = ["-x", "-k", zip.path, staging.path]
        do { try ditto.run(); ditto.waitUntilExit() } catch {
            status = "解压更新失败：\(error.localizedDescription)"
            return
        }
        guard ditto.terminationStatus == 0 else { status = "解压更新失败（ditto exit=\(ditto.terminationStatus)）"; return }
        // The zip may contain the .app at its root or nested one level down.
        let stagedApp: URL
        let stagedContents = (try? FileManager.default.contentsOfDirectory(
            at: staging, includingPropertiesForKeys: nil)) ?? []
        if let app = stagedContents.first(where: { $0.pathExtension == "app" }) {
            stagedApp = app
        } else {
            status = "更新包内未找到 .app"
            return
        }
        // Never swap in an arbitrary bundle: it must still be Siphon, signed by
        // the same identity, and pass `codesign --verify`. Without this the
        // feed's hash is the only gate and a rewritten feed installs any app.
        let current = URL(fileURLWithPath: Bundle.main.bundlePath)
        let verdict = Self.verifyStagedBundle(stagedApp, against: current)
        guard verdict.ok else {
            status = "更新包校验失败：\(verdict.reason)，已取消"
            return
        }
        guard await confirmInstall(version: info.version,
                                   host: url.host ?? "未知来源",
                                   digest: expectedSHA,
                                   signed: signatureVerdict == .valid) else {
            status = "已取消更新"
            return
        }
        status = "正在替换应用…"
        let backup = current.appendingPathExtension("old")
        do {
            try? FileManager.default.removeItem(at: backup)
            try FileManager.default.moveItem(at: current, to: backup)
            try FileManager.default.moveItem(at: stagedApp, to: current)
        } catch {
            // Restore the running bundle before giving up.
            try? FileManager.default.moveItem(at: backup, to: current)
            status = "替换应用失败：\(error.localizedDescription)"
            return
        }
        status = "正在重启…"
        Process.runOpenAndTerminate(current)
    }

    /// Explicit consent before the one destructive step.
    @MainActor
    private func confirmInstall(version: String, host: String,
                                digest: String, signed: Bool) async -> Bool {
        await withCheckedContinuation { continuation in
            let alert = NSAlert()
            alert.messageText = "安装 Siphon \(version)？"
            alert.informativeText = "来源：\(host)\nSHA-256：\(digest.prefix(16))…\n\n"
                + (signed
                   ? "更新包已通过签名、哈希与代码签名校验。替换当前应用后将自动重启。"
                   : "更新包已通过哈希与代码签名校验。替换当前应用后将自动重启。")
            alert.addButton(withTitle: "安装并重启")
            alert.addButton(withTitle: "取消")
            continuation.resume(returning: alert.runModal() == .alertFirstButtonReturn)
        }
    }
}

/// An update moves the running bundle to `<app>.old` before installing the new
/// one. If the process died between the two moves — or the swap simply
/// succeeded — that sibling is left behind; remove it once the new bundle is
/// actually running.
extension UpdateChecker {

    nonisolated static func cleanupStaleBackup() {
        let backup = URL(fileURLWithPath: Bundle.main.bundlePath)
            .appendingPathExtension("old")
        guard FileManager.default.fileExists(atPath: backup.path) else { return }
        do {
            try FileManager.default.removeItem(at: backup)
            updaterLog.info("removed stale update backup at \(backup.path, privacy: .public)")
        } catch {
            updaterLog.error("stale update backup cleanup failed: \(error.localizedDescription, privacy: .public)")
        }
    }
}

/// Leftovers from a previous self-update: remove `<App>.old` bundles on launch.
public func cleanupUpdateBackups() {
    let current = URL(fileURLWithPath: Bundle.main.bundlePath)
    let backup = current.appendingPathExtension("old")
    try? FileManager.default.removeItem(at: backup)
}

extension Process {
    /// `open` the (replaced) app bundle, then terminate the current process.
    static func runOpenAndTerminate(_ appURL: URL) {
        let open = Process()
        open.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        open.arguments = [appURL.path]
        try? open.run()
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) {
            NSApp.terminate(nil)
        }
    }
}
