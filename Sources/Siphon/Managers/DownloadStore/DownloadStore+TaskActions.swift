import Foundation
import AppKit

// MARK: - 任务操作（暂停 / 继续 / 删除 / 批量 / 选择）

extension DownloadStore {
    public func pause(_ id: UUID) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        let engine = engine(for: tasks[i])
        tasks[i].state = .paused
        tasks[i].progress.speedBytesPerSec = 0
        tasks[i].progress.uploadSpeedBytesPerSec = nil
        save()
        broadcastTask(tasks[i])
        SystemPresence.shared.refresh(tasks: tasks)
        // Capture the engine by value: `tasks[i]` may shift before this Task runs.
        Task { await engine?.pause(id) }
        // The queue's cap now has one fewer consumer; redistribute it.
        Task { await reapplyTaskCaps() }
    }

    public func resume(_ id: UUID) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        // Manual resume re-arms a deferred integrity check (and lets the engine
        // report "completed" again instead of being pinned to the old failure).
        checksumFailed.remove(id)
        checksumUnverified.remove(id)
        checksumVerifying.remove(id)
        tasks[i].state = .pending
        save()
        broadcastTask(tasks[i])
        SystemPresence.shared.refresh(tasks: tasks)
        Task { await schedule() }
    }

    public func pauseAll() {
        suppressingIntermediateSaves {
            for t in tasks where t.state == .active || t.state == .pending {
                pause(t.id)
            }
        }
    }

    public func resumeAll() {
        suppressingIntermediateSaves {
            for t in tasks where t.state == .paused || t.state == .error {
                resume(t.id)
            }
        }
    }

    /// MDM's "Start queue": resume every stopped / failed task in a queue.
    /// Passing nil targets every queue.
    public func startQueue(_ name: String?) {
        var changed = false
        suppressingIntermediateSaves {
            for t in tasks where t.state == .paused || t.state == .error {
                if let name, t.queueName != name { continue }
                resume(t.id)
                changed = true
            }
        }
        if changed { SoundEvent.queueStarted.play() }
    }

    /// MDM's "Stop queue": pause everything still waiting or running in a queue.
    public func stopQueue(_ name: String?) {
        var changed = false
        suppressingIntermediateSaves {
            for t in tasks where t.state == .active || t.state == .pending {
                if let name, t.queueName != name { continue }
                pause(t.id)
                changed = true
            }
        }
        if changed { SoundEvent.queueStopped.play() }
    }

    public func remove(_ id: UUID) {
        if let t = tasks.first(where: { $0.id == id }) {
            broadcastTask(t, stateOverride: "removed")
            Task { await engine(for: t)?.remove(id) }
        }
        removeFromList(id)
    }

    /// Drop every in-memory reference to a task without touching its engine.
    /// Callers that already own the engine teardown use this directly so the
    /// engine's `remove` is not invoked twice for the same task.
    func removeFromList(_ id: UUID) {
        submitted.remove(id)
        taskSpeedLimits.removeValue(forKey: id)
        checksumVerifying.remove(id)
        checksumFailed.remove(id)
        checksumUnverified.remove(id)
        PreviewRegistry.shared.unregister(taskID: id)
        boostPausedIDs.remove(id)
        statsLastBytes.removeValue(forKey: id)
        lastSavedProgress.removeValue(forKey: id)
        tasks.removeAll { $0.id == id }
        // 选中的任务被删掉后必须从选择集合里剔除，否则批量操作会拿着幽灵 id
        // 到处跑（数量对不上、按钮状态也不对）。
        selectedTaskIDs.remove(id)
        pendingDeleteIDs.remove(id)
        save()
        SystemPresence.shared.refresh(tasks: tasks)
        enforceBoost()
    }

    /// 删除任务的统一入口：Options → General 的「删除前确认」开启时先挂起
    /// 等待确认，关闭时直接删除。所有菜单 / 工具栏 / 右键入口共用这里。
    public func requestDelete(_ ids: Set<UUID>) {
        guard !ids.isEmpty else { return }
        if DownloadDefaults.confirmBeforeDeleting {
            pendingDeleteIDs = ids
        } else {
            deleteTasks(ids)
        }
    }

    /// 移除任务并删除磁盘上的文件（成品、未完成的 .part、续传 sidecar）。
    /// 普通 `remove` 只把任务移出列表，绝不删除已完成的成品文件。
    public func removeAndDelete(_ id: UUID) {
        guard let t = tasks.first(where: { $0.id == id }) else { return }
        let destination = t.destination
        let part = destination.appendingPathExtension("part")
        let controlFiles = [
            destination.appendingPathExtension("aria2"),
            URL(fileURLWithPath: destination.path + ".siphon-resume.json")
        ]
        // Capture the engine before the list is cleared: the files must not be
        // trashed while a worker still has an open handle on the .part. This is
        // the single engine teardown for the task — removeFromList does not
        // touch the engine, so it is not called twice.
        let engine = engine(for: t)
        broadcastTask(t, stateOverride: "removed")
        removeFromList(id)
        Task {
            await engine?.remove(id)
            // macOS 的删除约定是「进废纸篓」：用户误删一个 20 GB 的镜像时，
            // 直接 unlink 没有第二次机会，废纸篓有。
            for url in [destination, part] {
                Self.moveToTrash(url)
            }
            // 引擎的断点控制文件不是用户数据，直接删掉。
            for url in controlFiles {
                try? FileManager.default.removeItem(at: url)
            }
            Sidecar.clear(for: destination)
            Sidecar.clear(for: part)
        }
    }

    /// 能进废纸篓就进；跨卷/无权限等情况下才退回直接删除（否则删除按钮会静默失效）。
    static func moveToTrash(_ url: URL) {
        guard FileManager.default.fileExists(atPath: url.path) else { return }
        do {
            var resulting: NSURL?
            try FileManager.default.trashItem(at: url, resultingItemURL: &resulting)
        } catch {
            try? FileManager.default.removeItem(at: url)
        }
    }

    public func removeCompleted() {
        suppressingIntermediateSaves {
            for t in tasks where t.state == .completed { remove(t.id) }
        }
    }

    // MARK: - 批量操作（列表多选 / 右键菜单 / 「任务」菜单共用）

    /// 当前选中的任务，按列表顺序返回（顺序稳定，批量结果才可预期）。
    public var selectedTasks: [DownloadTask] {
        guard !selectedTaskIDs.isEmpty else { return [] }
        return tasks.filter { selectedTaskIDs.contains($0.id) }
    }

    public func clearSelection() {
        guard !selectedTaskIDs.isEmpty else { return }
        selectedTaskIDs = []
        pendingDeleteIDs = []
    }

    public func selectAll(_ ids: [UUID]) {
        selectedTaskIDs = Set(ids)
    }

    public func pauseTasks(_ ids: Set<UUID>) {
        suppressingIntermediateSaves {
            for t in tasks where ids.contains(t.id) && (t.state == .active || t.state == .pending) {
                pause(t.id)
            }
        }
    }

    public func resumeTasks(_ ids: Set<UUID>) {
        suppressingIntermediateSaves {
            for t in tasks where ids.contains(t.id) && (t.state == .paused || t.state == .error) {
                resume(t.id)
            }
        }
    }

    /// 只移出列表，保留磁盘文件。
    public func removeTasks(_ ids: Set<UUID>) {
        guard !ids.isEmpty else { return }
        suppressingIntermediateSaves {
            for id in tasks.map(\.id) where ids.contains(id) { remove(id) }
        }
    }

    /// 移出列表并删除磁盘文件（成品 / .part / 续传 sidecar）。
    public func deleteTasks(_ ids: Set<UUID>) {
        guard !ids.isEmpty else { return }
        suppressingIntermediateSaves {
            for id in tasks.map(\.id) where ids.contains(id) { removeAndDelete(id) }
        }
        pendingDeleteIDs = []
    }

    public func setSpeedLimit(_ ids: Set<UUID>, bytesPerSec: Int64?) {
        guard !ids.isEmpty else { return }
        for id in tasks.map(\.id) where ids.contains(id) {
            setTaskSpeedLimit(id, bytesPerSec)
        }
    }

    public func setPriority(_ ids: Set<UUID>, _ priority: Int) {
        guard !ids.isEmpty else { return }
        for id in tasks.map(\.id) where ids.contains(id) {
            setTaskPriority(id, priority)
        }
    }

    /// 多选时拷出的链接按列表顺序每行一条，粘回「新建下载」可直接批量添加。
    @discardableResult
    public func copyLinks(_ ids: Set<UUID>) -> Int {
        let links = tasks.filter { ids.contains($0.id) }.map(\.source.absoluteString)
        guard !links.isEmpty else { return 0 }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(links.joined(separator: "\n"), forType: .string)
        return links.count
    }
}
