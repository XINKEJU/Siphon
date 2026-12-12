import Foundation
import os

extension HTTPDownloadEngine {
    final class ProgressTracker {
        var written: Int64 = 0
        var lastReport = Date()
        var lastBytes: Int64 = 0
    }
}
