import Foundation
import JavaScriptCore
import OSLog

extension URL {
    var isDirectoryFallback: Bool {
        (try? resourceValues(forKeys: [.isDirectoryKey]))?.isDirectory ?? false
    }
    var existsAsFile: URL? {
        FileManager.default.fileExists(atPath: path) ? self : nil
    }
}
