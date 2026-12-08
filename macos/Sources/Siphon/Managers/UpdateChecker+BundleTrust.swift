import Foundation
import CryptoKit

/// Feed-independent trust for the update artefact: the release must carry an
/// Ed25519 signature over `version\nsha256\nurl` that verifies against the key
/// baked into the running app, and the staged `.app` must be the same bundle
/// identifier, same executable and same signing identity as the installed one.
///
/// A rewritten feed can change the hash and the payload together; it cannot
/// produce a signature valid under a key it does not hold.
extension UpdateChecker {

    /// Base64 Ed25519 public key (32 raw bytes) from the app's Info.plist.
    /// `nil` means this build was produced without a release key, so signature
    /// verification is unavailable (not silently "passed").
    nonisolated static var updatePublicKey: Data? {
        guard let raw = Bundle.main.object(forInfoDictionaryKey: "SiphonUpdatePublicKey")
                as? String else { return nil }
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, let data = Data(base64Encoded: trimmed),
              data.count == 32 else { return nil }
        return data
    }

    nonisolated static func verifyUpdateSignature(_ signature: String?,
                                                  payload: Data) -> SignatureVerdict {
        guard let keyData = updatePublicKey else { return .unavailable }
        guard let raw = signature?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty else { return .missing }
        guard let sig = Data(base64Encoded: raw),
              let key = try? Curve25519.Signing.PublicKey(rawRepresentation: keyData) else {
            return .invalid
        }
        return key.isValidSignature(sig, for: payload) ? .valid : .invalid
    }

    nonisolated static func sha256Hex(of url: URL) -> String {
        guard let handle = try? FileHandle(forReadingFrom: url) else { return "" }
        defer { try? handle.close() }
        var hasher = SHA256()
        while true {
            let chunk = (try? handle.read(upToCount: 1 << 20)) ?? Data()
            if chunk.isEmpty { break }
            hasher.update(data: chunk)
        }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }

    // MARK: - staged bundle verification

    /// Developer ID team when present, otherwise the literal `adhoc`.
    /// `nil` means unsigned, unreadable, or `codesign` could not run.
    nonisolated static func signingIdentity(of app: URL) -> String? {
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: "/usr/bin/codesign")
        proc.arguments = ["-dv", "--verbose=4", app.path]
        let pipe = Pipe()
        proc.standardOutput = pipe
        proc.standardError = pipe
        do { try proc.run() } catch {
            updaterLog.error("codesign -dv failed to launch: \(error.localizedDescription, privacy: .public)")
            return nil
        }
        let output = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(),
                            as: UTF8.self)
        proc.waitUntilExit()
        guard proc.terminationStatus == 0 else { return nil }
        for line in output.split(separator: "\n") {
            guard let r = line.range(of: "TeamIdentifier=") else { continue }
            let team = String(line[r.upperBound...]).trimmingCharacters(in: .whitespaces)
            if !team.isEmpty, team != "not set" { return "team:" + team }
        }
        return output.contains("Signature=adhoc") ? "adhoc" : nil
    }

    /// A feed-controlled zip must not be able to substitute a different app.
    nonisolated static func verifyStagedBundle(_ app: URL, against current: URL)
        -> (ok: Bool, reason: String) {
        let fm = FileManager.default
        // `attributesOfItem` describes the link itself, so a symlink planted in
        // the archive cannot point the swap outside the staging directory.
        guard let attrs = try? fm.attributesOfItem(atPath: app.standardizedFileURL.path),
              let type = attrs[.type] as? FileAttributeType,
              type == .typeDirectory else {
            return (false, "更新包内的 .app 不是普通目录")
        }
        guard let plist = NSDictionary(contentsOf:
                app.appendingPathComponent("Contents/Info.plist")) as? [String: Any],
              let incomingID = plist["CFBundleIdentifier"] as? String,
              let installedID = Bundle.main.bundleIdentifier,
              incomingID == installedID else {
            return (false, "应用标识与当前应用不一致")
        }
        guard let incomingExe = plist["CFBundleExecutable"] as? String,
              let installedExe = Bundle.main.infoDictionary?["CFBundleExecutable"] as? String,
              incomingExe == installedExe,
              fm.isExecutableFile(atPath:
                app.appendingPathComponent("Contents/MacOS/\(incomingExe)").path) else {
            return (false, "可执行文件缺失或与当前应用不一致")
        }
        let verify = Process()
        verify.executableURL = URL(fileURLWithPath: "/usr/bin/codesign")
        verify.arguments = ["--verify", "--deep", "--strict", "--verbose=1", app.path]
        let err = Pipe()
        verify.standardError = err
        verify.standardOutput = err
        do { try verify.run() } catch {
            updaterLog.error("staged bundle codesign verification failed to launch: \(error.localizedDescription, privacy: .public)")
            return (false, "无法执行签名校验")
        }
        let log = String(decoding: err.fileHandleForReading.readDataToEndOfFile(),
                         as: UTF8.self)
        verify.waitUntilExit()
        guard verify.terminationStatus == 0 else {
            return (false, "代码签名无效（\(log.trimmingCharacters(in: .whitespacesAndNewlines).prefix(120))）")
        }
        guard let incoming = signingIdentity(of: app),
              let installed = signingIdentity(of: current),
              incoming == installed else {
            return (false, "签名身份与当前应用不一致")
        }
        return (true, "")
    }
}
