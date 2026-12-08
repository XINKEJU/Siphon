import Foundation

/// Bridges MDXP JSON-RPC calls back to the main-actor store. The server handler
/// runs on its own queue, so every access hops to the main thread. Use the
/// bounded `runOnMainActor` bridge rather than `DispatchQueue.main.sync`, which
/// can deadlock when the main thread is already waiting on the server queue.
final class StoreMDXPBackend: MDXPBackend {
    private weak var store: DownloadStore?

    init(store: DownloadStore) {
        self.store = store
    }

    func onMain<T>(_ body: @escaping @Sendable @MainActor (DownloadStore) -> T) -> T? {
        guard let store else { return nil }
        return runOnMainActor { body(store) }
    }

    static func payload(_ t: DownloadTask) -> [String: Any] {
        ["id": t.id.uuidString, "name": t.name, "url": t.source.absoluteString,
         "state": t.state.rawValue, "queue": t.queueName,
         "priority": t.priority, "destination": t.destination.path,
         "downloaded": t.progress.downloadedBytes, "total": t.progress.totalBytes,
         "speed": t.progress.speedBytesPerSec, "peers": t.progress.connectedPeers,
         "error": t.errorDescription ?? ""]
    }

    func mdxpTasks() -> [[String: Any]] {
        onMain { store in store.tasks.map(Self.payload) } ?? []
    }

    func mdxpTask(id: String) -> [String: Any]? {
        onMain { store in
            guard let uuid = UUID(uuidString: id),
                  let task = store.tasks.first(where: { $0.id == uuid }) else { return nil }
            return Self.payload(task)
        } ?? nil
    }

    func mdxpAdd(url: String, name: String?, queue: String?, priority: Int?,
                 headers: [String: String]?) -> Bool {
        onMain { store in
            let targetQueue = queue.flatMap {
                store.queues.queue(named: $0) != nil ? $0 : nil
            } ?? "Default"
            store.add(urlString: url, name: name, queueName: targetQueue,
                      options: headers ?? [:], priority: priority ?? 0)
            return true
        } ?? false
    }

    func mdxpPause(id: String) -> Bool {
        onMain { store in
            guard let uuid = UUID(uuidString: id),
                  store.tasks.contains(where: { $0.id == uuid }) else { return false }
            store.pause(uuid)
            return true
        } ?? false
    }

    func mdxpResume(id: String) -> Bool {
        onMain { store in
            guard let uuid = UUID(uuidString: id),
                  store.tasks.contains(where: { $0.id == uuid }) else { return false }
            store.resume(uuid)
            return true
        } ?? false
    }

    func mdxpRemove(id: String) -> Bool {
        onMain { store in
            guard let uuid = UUID(uuidString: id),
                  store.tasks.contains(where: { $0.id == uuid }) else { return false }
            store.remove(uuid)
            return true
        } ?? false
    }

    func mdxpSetPriority(id: String, priority: Int) -> Bool {
        onMain { store in
            guard let uuid = UUID(uuidString: id),
                  store.tasks.contains(where: { $0.id == uuid }) else { return false }
            store.setTaskPriority(uuid, priority)
            return true
        } ?? false
    }

    func mdxpConfig() -> [String: Any] {
        onMain { store in
            ["downloadDirectory": store.downloadDirectory.path,
             "globalConcurrent": store.queues.globalConcurrent,
             "speedLimit": store.speedLimitText,
             "conflictPolicy": ConflictPolicy.current.rawValue,
             "mdxpEnabled": store.mdxpEnabled]
        } ?? [:]
    }
}
