import Foundation

/// aria2 1.34+ pushes `aria2.onDownloadStart` / `onDownloadComplete` /
/// `onDownloadError` notifications over a WebSocket. They are used only as a
/// low-latency trigger: the 1 s poll stays the source of truth, so a dropped
/// socket degrades to "UI updates a second later" instead of a stuck task.
extension Aria2Engine {

    /// Open a WebSocket to aria2 and stream event notifications. The loop
    /// auto-reconnects (with a 1s backoff) until `suspendPolling()` cancels it.
    func startWebSocket() {
        wsLoop?.cancel()
        wsTask?.cancel(with: .goingAway, reason: nil)
        let url = Aria2Bootstrap.shared.wsURL
        wsLoop = Task { [weak self] in
            while !Task.isCancelled {
                let task = URLSession.shared.webSocketTask(with: url)
                self?.wsTask = task
                task.resume()
                var alive = true
                while !Task.isCancelled, alive {
                    do {
                        let msg = try await task.receive()
                        switch msg {
                        case .string(let s): self?.handleNotification(s)
                        case .data(let d):
                            if let s = String(data: d, encoding: .utf8) { self?.handleNotification(s) }
                        @unknown default: break
                        }
                    } catch {
                        alive = false
                    }
                }
                task.cancel(with: .goingAway, reason: nil)
                if Task.isCancelled { break }
                try? await Task.sleep(nanoseconds: 1_000_000_000)
            }
        }
    }

    func stopWebSocket() {
        wsLoop?.cancel()
        wsLoop = nil
        wsTask?.cancel(with: .goingAway, reason: nil)
        wsTask = nil
    }

    /// aria2 pushes `{"method":"aria2.onDownloadComplete","params":[gid,…]}` style
    /// notifications. We only use them as a trigger to refresh immediately so the
    /// state change is visible without waiting for the next poll.
    private func handleNotification(_ json: String) {
        guard let data = json.data(using: .utf8),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let method = obj["method"] as? String,
              method.hasPrefix("aria2.on"),
              let params = obj["params"] as? [Any],
              let gid = params.first as? String,
              gidMap.task(forGid: gid) != nil else { return }
        Task { _ = await self.poll() }
    }
}
