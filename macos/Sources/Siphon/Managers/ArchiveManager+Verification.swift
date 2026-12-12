import Foundation

/// Structural integrity verification for completed archives. Kept in a separate
/// file so `ArchiveManager.swift` stays under the 500-line rule; it uses the
/// same system extractors as `extract` and never modifies the archive.
extension ArchiveManager {

    public enum VerifyResult: Equatable, Sendable {
        case ok
        case corrupted(String)
        case missingTool(String)
        case unsupported
        case missingFile

        public var isHealthy: Bool { if case .ok = self { return true }; return false }
    }

    /// Integrity command for a kind. `nil` means the format has no system
    /// verifier available and must be checked by its checksum instead.
    /// Pure so the regression suite can assert the mapping offline.
    public static func verifyCommand(for kind: ArchiveKind, sevenZip: String?) -> (String, [String])? {
        switch kind {
        case .zip: return ("/usr/bin/unzip", ["-t", "-qq"])
        case .tar: return ("/usr/bin/tar", ["-tf"])
        case .sevenZip, .rar:
            guard let sevenZip else { return nil }
            return (sevenZip, ["t", "-y"])
        case .gzip, .unknown: return nil
        }
    }

    /// Verify an archive's structural integrity with the system extractor.
    /// gzip has no stream verifier here; its trailing ISIZE plus the download
    /// checksum cover it, so it reports `unsupported`.
    public func verify(_ archive: URL) -> VerifyResult {
        guard FileManager.default.fileExists(atPath: archive.path) else { return .missingFile }
        let kind = self.kind(of: archive)
        guard kind != .unknown else { return .unsupported }
        guard let (exe, args) = Self.verifyCommand(for: kind, sevenZip: resolve7z()?.path)
        else {
            return kind == .sevenZip || kind == .rar
                ? .missingTool("brew install p7zip") : .unsupported
        }
        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: exe)
        proc.arguments = args + [archive.path]
        let pipe = Pipe()
        proc.standardOutput = FileHandle.nullDevice
        proc.standardError = pipe
        do {
            try proc.run()
            let err = String(data: pipe.fileHandleForReading.readDataToEndOfFile(),
                             encoding: .utf8) ?? ""
            proc.waitUntilExit()
            if proc.terminationStatus == 0 { return .ok }
            let detail = err.split(whereSeparator: \.isNewline).last.map(String.init)
                ?? "archive verification failed"
            return .corrupted(String(detail.prefix(200)))
        } catch {
            return .corrupted(error.localizedDescription)
        }
    }
}
