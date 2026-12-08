import Foundation
import Combine

// MARK: - RSS 订阅

extension DownloadStore {
    /// Refresh feeds now, then poll every 30 min while the app runs.
    func startFeedPolling() {
        guard feedRefreshTimer == nil else { return }
        feedRefreshTimer = Timer.publish(every: 1800, on: .main, in: .common)
            .autoconnect()
            .sink { [weak self] _ in
                guard let self, !self.tasks.contains(where: { $0.state == .active }) else { return }
                Task { await self.feedManager.refreshAll() }
            }
        // Seed refresh shortly after launch (deferred so engine startup wins the race).
        Task { try? await Task.sleep(nanoseconds: 10_000_000_000)
            await self.feedManager.refreshAll() }
    }

    /// New feed entries → one task per item, named from the entry title.
    func enqueueFeedItems(_ feed: FeedManager.Feed, _ items: [FeedItem]) {
        for item in items {
            guard let url = URL(string: item.link), url.scheme != nil else { continue }
            let title = item.title.isEmpty ? url.lastPathComponent : item.title
            let fileName = title.replacingOccurrences(of: "/", with: " ")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            let dir: URL
            if let raw = feed.subdirectory?.trimmingCharacters(in: .whitespaces), !raw.isEmpty {
                // Keep it inside the download root: no absolute paths, no "..".
                let safe = raw.split(separator: "/")
                    .filter { $0 != ".." && !$0.isEmpty }
                    .joined(separator: "/")
                let target = downloadDirectory.appendingPathComponent(safe, isDirectory: true)
                try? FileManager.default.createDirectory(at: target, withIntermediateDirectories: true)
                dir = target
            } else {
                dir = categorizedDirectory(for: fileName)
            }
            guard let destination = uniqueDestination(for: fileName, in: dir) else { continue }
            add(DownloadTask(name: destination.lastPathComponent, source: url, destination: destination,
                             queueName: feed.effectiveQueueName, options: [:],
                             origin: "rss:\(feed.title)", checksum: nil))
        }
    }
}
