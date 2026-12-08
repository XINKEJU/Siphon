import Foundation
import OSLog

// MARK: - 持久化（只做策略；文件 IO 与备份轮转在 TaskRepository）

extension DownloadStore {
    /// 批量操作期间把逐条 `save()` 合并成一次写盘。
    func suppressingIntermediateSaves<T>(_ body: () -> T) -> T {
        saveSuppressionDepth += 1
        defer {
            saveSuppressionDepth -= 1
            if saveSuppressionDepth == 0 { save() }
        }
        return body()
    }

    /// 把内存列表写回磁盘。这里只决定「写什么」：过滤私有任务、带上单任务限速；
    /// 备份轮转与「坏文件不被覆盖」由 `TaskRepository` 保证。
    func save(rotateHistory: Bool = true) {
        if saveSuppressionDepth > 0 { return }
        if !taskRepository.hasLoaded && tasks.isEmpty { return }
        // MDM keeps private-window downloads in the list by default and forgets
        // them at quit when the user turns that off; the file itself still stays.
        let defaults = UserDefaults.standard
        let keepPrivate = defaults.object(forKey: PreferenceKey.keepPrivate) == nil
            ? true : defaults.bool(forKey: PreferenceKey.keepPrivate)
        let records = tasks
            .filter { keepPrivate || !$0.isPrivate }
            .map { TaskRecord($0, limit: taskSpeedLimits[$0.id]) }
        let data: Data
        do {
            data = try JSONEncoder().encode(records)
        } catch {
            storeLog.error("task list encoding failed: \(error.localizedDescription, privacy: .public)")
            return
        }
        if let issue = taskRepository.save(data, recordCount: records.count,
                                           rotateHistory: rotateHistory) {
            startupError = issue
        }
    }

    /// 启动时装载任务列表，并把磁盘语义翻译成 Store 状态：
    /// 选中项、限速、待恢复任务、完成动作闩锁都是内存视图，不写进文件。
    func load() {
        let result = taskRepository.load()
        if let notice = result.notices.last { startupError = notice }
        guard let records = result.records else { return }

        tasks = records.map { $0.task }
        // A batch that was already complete before this launch must not fire a
        // shutdown/sleep action on the first tick after startup.
        if !tasks.isEmpty, tasks.allSatisfy({ $0.state == .completed }) {
            UserDefaults.standard.set(true, forKey: PreferenceKey.completionActionFired)
        }
        // Selection is per-session view state; a restored list must not inherit
        // ids the user picked before quitting.
        selectedTaskIDs = []
        // Remember which tasks were mid-flight; `start()` resumes them once
        // engines are ready. Records without the marker (older files) stay paused.
        interruptedIDs = Set(records.filter { $0.wasInterrupted }.map(\.id))
        taskSpeedLimits = Dictionary(uniqueKeysWithValues: records.compactMap { r in
            r.speedLimit.map { (r.id, $0) }
        })
        // 从备份恢复 / 旧版迁移后立刻写回主文件，否则下次启动还会再走同一条恢复路径。
        // 不轮转备份：当前主文件正是要丢弃的坏数据，不能让它覆盖唯一的好备份。
        if result.restoredFromBackup || result.migratedFromDefaults {
            save(rotateHistory: false)
        }
    }
}
