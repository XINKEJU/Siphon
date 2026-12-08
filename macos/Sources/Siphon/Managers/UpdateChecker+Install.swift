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
        // Keep the real extension: a `.dmg` release is mounted, a `.zip` one is
        // expanded with ditto.
        let ext = Self.packageExtension(for: url)
        let package = tmp.appendingPathComponent("update.\(ext)")
        do {
            // URLSession.download streams to a temp file on disk — update
            // packages are tens of MB and must not be buffered in memory.
            let (tmpFile, resp) = try await URLSession.shared.download(from: url)
            if let http = resp as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
                status = "下载更新失败：HTTP \(http.statusCode)"
                return
            }
            try FileManager.default.moveItem(at: tmpFile, to: package)
        } catch {
            status = "下载更新失败：\(error.localizedDescription)"
            return
        }
        guard Self.sha256Hex(of: package) == expectedSHA else {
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
        let extraction = tmp.appendingPathComponent("extracted")
        try? FileManager.default.createDirectory(at: extraction, withIntermediateDirectories: true)
        guard let unpacked = Self.unpack(package, into: extraction) else {
            status = "更新包内未找到 .app（或解压失败），已取消"
            return
        }
        // Stage outside `/tmp`: the installer waits for this process to exit, and
        // the temporary directory is wiped on the way out.
        let staging = Self.stagingDirectory()
        try? FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        let stagedApp = staging.appendingPathComponent("Siphon-\(info.version).app")
        try? FileManager.default.removeItem(at: stagedApp)
        do { try FileManager.default.copyItem(at: unpacked, to: stagedApp) } catch {
            status = "无法暂存更新：\(error.localizedDescription)"
            return
        }
        // Never swap in an arbitrary bundle: it must still be Siphon, signed by
        // the same identity, and pass `codesign --verify`. Without this the
        // feed's hash is the only gate and a rewritten feed installs any app.
        let current = URL(fileURLWithPath: Bundle.main.bundlePath)
        let verdict = Self.verifyStagedBundle(stagedApp, against: current)
        guard verdict.ok else {
            try? FileManager.default.removeItem(at: stagedApp)
            status = "更新包校验失败：\(verdict.reason)，已取消"
            return
        }
        guard await confirmInstall(version: info.version,
                                   host: url.host ?? "未知来源",
                                   digest: expectedSHA,
                                   signed: signatureVerdict == .valid) else {
            try? FileManager.default.removeItem(at: stagedApp)
            status = "已取消更新"
            return
        }
        // The swap must not happen while this process is still executing from
        // the bundle: moving a live bundle leaves the running image pointing at
        // an unlinked path, and re-`open`ing it just re-activates the old
        // process. Hand the replacement to a detached helper that waits for
        // this PID to exit, then ditto/mv/open.
        status = "正在重启并替换应用…"
        guard Self.launchInstaller(staged: stagedApp, target: current) else {
            try? FileManager.default.removeItem(at: stagedApp)
            status = "无法启动安装助手，已取消（当前应用未被修改）"
            return
        }
        NSApp.terminate(nil)
    }

    /// Where a staged `.app` waits for the installer helper.
    nonisolated static func stagingDirectory() -> URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory,
                                            in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        return base.appendingPathComponent("Siphon/Updates")
    }

    /// `.zip` for a bundle archive, `.dmg` for a disk image; the URL's own
    /// extension wins, `zip` is the fallback.
    nonisolated static func packageExtension(for url: URL) -> String {
        let ext = url.pathExtension.lowercased()
        return (ext == "dmg" || ext == "zip") ? ext : "zip"
    }

    /// Expand a downloaded package and return the `.app` inside it.
    ///
    /// A `.dmg` is mounted read-only and copied out before detaching (the mount
    /// point disappears with the image); a `.zip` is expanded in place.
    nonisolated static func unpack(_ package: URL, into dir: URL) -> URL? {
        let fm = FileManager.default
        if package.pathExtension.lowercased() == "dmg" {
            let mount = dir.appendingPathComponent("mnt")
            try? fm.createDirectory(at: mount, withIntermediateDirectories: true)
            guard run("/usr/bin/hdiutil",
                      ["attach", "-nobrowse", "-readonly", "-noverify",
                       "-mountpoint", mount.path, package.path]),
                  let inner = appInside(mount) else {
                _ = run("/usr/bin/hdiutil", ["detach", mount.path, "-quiet", "-force"])
                return nil
            }
            let copy = dir.appendingPathComponent("Siphon.app")
            try? fm.removeItem(at: copy)
            let ok = run("/usr/bin/ditto", [inner.path, copy.path])
            _ = run("/usr/bin/hdiutil", ["detach", mount.path, "-quiet", "-force"])
            return ok ? copy : nil
        }
        guard run("/usr/bin/ditto", ["-x", "-k", package.path, dir.path]) else { return nil }
        return appInside(dir)
    }

    /// First `.app` directly inside `dir` (the zip may nest it one level down,
    /// which ditto flattens; a dmg usually holds it at the root).
    nonisolated static func appInside(_ dir: URL) -> URL? {
        let items = (try? FileManager.default.contentsOfDirectory(
            at: dir, includingPropertiesForKeys: nil)) ?? []
        return items.first { $0.pathExtension == "app" }
    }

    @discardableResult
    nonisolated static func run(_ tool: String, _ arguments: [String]) -> Bool {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: tool)
        proc.arguments = arguments
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = FileHandle.nullDevice
        do { try proc.run() } catch { return false }
        proc.waitUntilExit()
        return proc.terminationStatus == 0
    }

    /// Write and detach the installer helper.
    ///
    /// The helper runs outside this process (so it survives `terminate`), waits
    /// for the app to exit, stages the new bundle next to the old one, swaps,
    /// rolls back if the swap fails halfway, drops the staged copy and relaunches.
    /// `ditto` + `mv` keep the bundle's metadata intact where `cp -R` would not.
    nonisolated static func launchInstaller(staged: URL, target: URL) -> Bool {
        let script = """
        #!/bin/bash
        set -u
        APP="$1"; STAGED="$2"; PID="$3"
        for _ in $(seq 1 1200); do
            kill -0 "$PID" 2>/dev/null || break
            sleep 0.1
        done
        NEW="$APP.new.$$"
        rm -rf "$NEW"
        if /usr/bin/ditto "$STAGED" "$NEW"; then
            rm -rf "$APP.old"
            if mv "$APP" "$APP.old" 2>/dev/null && mv "$NEW" "$APP" 2>/dev/null; then
                rm -rf "$APP.old"
            else
                [ -e "$APP" ] || mv "$APP.old" "$APP" 2>/dev/null
                rm -rf "$NEW"
            fi
        else
            rm -rf "$NEW"
        fi
        rm -rf "$STAGED"
        /usr/bin/open "$APP"
        """
        let url = FileManager.default.temporaryDirectory
            .appendingPathComponent("siphon-install-\(UUID().uuidString).sh")
        do {
            try script.write(to: url, atomically: true, encoding: .utf8)
            try FileManager.default.setAttributes([.posixPermissions: 0o755],
                                                  ofItemAtPath: url.path)
        } catch {
            updaterLog.error("installer script write failed: \(error.localizedDescription, privacy: .public)")
            return false
        }
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/bin/bash")
        proc.arguments = [url.path, target.path, staged.path,
                          String(ProcessInfo.processInfo.processIdentifier)]
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = FileHandle.nullDevice
        do { try proc.run() } catch {
            updaterLog.error("installer launch failed: \(error.localizedDescription, privacy: .public)")
            return false
        }
        return true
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
        if FileManager.default.fileExists(atPath: backup.path) {
            do {
                try FileManager.default.removeItem(at: backup)
                updaterLog.info("removed stale update backup at \(backup.path, privacy: .public)")
            } catch {
                updaterLog.error("stale update backup cleanup failed: \(error.localizedDescription, privacy: .public)")
            }
        }
        // A failed or interrupted install can also leave the staged copy behind.
        // The helper removes it after a successful swap; anything still here at
        // launch was orphaned.
        let staging = stagingDirectory()
        let leftovers = (try? FileManager.default.contentsOfDirectory(
            at: staging, includingPropertiesForKeys: nil)) ?? []
        for item in leftovers {
            try? FileManager.default.removeItem(at: item)
            updaterLog.info("removed orphaned staged update \(item.lastPathComponent, privacy: .public)")
        }
    }
}

/// Leftovers from a previous self-update: remove `<App>.old` bundles on launch.
public func cleanupUpdateBackups() {
    let current = URL(fileURLWithPath: Bundle.main.bundlePath)
    let backup = current.appendingPathExtension("old")
    try? FileManager.default.removeItem(at: backup)
}
