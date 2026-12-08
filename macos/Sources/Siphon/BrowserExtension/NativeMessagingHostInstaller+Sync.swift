import Foundation
#if canImport(AppKit)
import AppKit
#endif

extension NativeMessagingHostInstaller {
    // MARK: - directory sync

    /// Copy `source` into `destination`, touching only files whose bytes changed
    /// and deleting files that no longer exist in the source. Returns true when
    /// anything was written or removed.
    @discardableResult
    static func syncTree(from source: URL, to destination: URL,
                                 skipping names: Set<String>,
                                 extraFiles: [String: Data] = [:]) throws -> Bool {
        let fm = FileManager.default
        try fm.createDirectory(at: destination, withIntermediateDirectories: true)

        var wanted: Set<String> = []
        var changed = false

        if let walker = fm.enumerator(at: source, includingPropertiesForKeys: [.isRegularFileKey]) {
            for case let fileURL as URL in walker {
                guard let relative = relativePath(of: fileURL, under: source),
                      !names.contains(relative) else { continue }
                let values = try? fileURL.resourceValues(forKeys: [.isRegularFileKey])
                guard values?.isRegularFile == true else { continue }
                wanted.insert(relative)
                let data = try Data(contentsOf: fileURL)
                let target = destination.appendingPathComponent(relative)
                try fm.createDirectory(at: target.deletingLastPathComponent(),
                                       withIntermediateDirectories: true)
                if (try? Data(contentsOf: target)) != data {
                    try data.write(to: target, options: .atomic)
                    changed = true
                }
            }
        }

        for (relative, data) in extraFiles {
            wanted.insert(relative)
            let target = destination.appendingPathComponent(relative)
            try fm.createDirectory(at: target.deletingLastPathComponent(),
                                   withIntermediateDirectories: true)
            if (try? Data(contentsOf: target)) != data {
                try data.write(to: target, options: .atomic)
                changed = true
            }
        }

        if let walker = fm.enumerator(at: destination, includingPropertiesForKeys: [.isRegularFileKey]) {
            var stale: [URL] = []
            for case let fileURL as URL in walker {
                guard let relative = relativePath(of: fileURL, under: destination) else { continue }
                let values = try? fileURL.resourceValues(forKeys: [.isRegularFileKey])
                guard values?.isRegularFile == true else { continue }
                if !wanted.contains(relative) { stale.append(fileURL) }
            }
            for file in stale {
                try? fm.removeItem(at: file)
                changed = true
            }
        }
        return changed
    }

    /// Path of `url` relative to `root`, resolving `/tmp` → `/private/tmp` and
    /// other symlinks so the two enumerators agree on the same keys.
    static func relativePath(of url: URL, under root: URL) -> String? {
        let rootComponents = root.resolvingSymlinksInPath().standardizedFileURL.pathComponents
        let components = url.resolvingSymlinksInPath().standardizedFileURL.pathComponents
        guard components.count > rootComponents.count,
              Array(components.prefix(rootComponents.count)) == rootComponents else {
            return nil
        }
        return components.dropFirst(rootComponents.count).joined(separator: "/")
    }
}
