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
    /// 编码与写盘交给 `TaskPersistenceWriter` 在后台串行执行并合并连续变更，
    /// 备份轮转与「坏文件不被覆盖」由 `TaskRepository` 保证。
    ///
    /// 这个函数必须保持“廉价”：它会在每次任务状态变化时被调用（包括批量操作
    /// 循环里），而任务上千时整表编码在主线程上要几十毫秒。
    func save(rotateHistory: Bool = true) {
        if saveSuppressionDepth > 0 { return }
        // 还没成功读过盘、列表又是空的：此时写盘只会把磁盘上的真实数据抹成 []。
        if !hasLoadedSnapshot && tasks.isEmpty { return }
        // MDM keeps private-window downloads in the list by default and forgets
        // them at quit when the user turns that off; the file itself still stays.
        let defaults = UserDefaults.standard
        let keepPrivate = defaults.object(forKey: PreferenceKey.keepPrivate) == nil
            ? true : defaults.bool(forKey: PreferenceKey.keepPrivate)
        let records = tasks
            .filter { keepPrivate || !$0.isPrivate }
            .map { TaskRecord($0, limit: taskSpeedLimits[$0.id]) }
        hasLoadedSnapshot = true
        persistence.enqueue(.init(
            records: records,
            rotateHistory: rotateHistory,
            onResult: { [weak self] issue in
                guard let issue else { return }
                self?.startupError = issue
            }))
    }

    /// 同步等待已排队的写盘落地。仅用于进程退出前的最后一步与测试。
    func flushPersistence() {
        persistence.flush()
    }

    /// 启动时装载任务列表，并把磁盘语义翻译成 Store 状态：
    /// 选中项、限速、待恢复任务、完成动作闩锁都是内存视图，不写进文件。
    func load() {
        let result = taskRepository.load()
        if let notice = result.notices.last { startupError = notice }
        var records = result.records
        // Last resort when the snapshot and all three backups are unreadable:
        // the SQLite index is written from the same records on every save, so it
        // can hand back the newest known list. This is the only production
        // reader of the index — without it the index was pure write cost.
        if records == nil, let recovered = taskIndex.loadAll(), !recovered.isEmpty {
            records = recovered
            startupError = "任务列表与三代备份都无法读取，已从本地索引恢复 \(recovered.count) 条任务"
        }
        guard let records else { return }
        hasLoadedSnapshot = true
        // The snapshot is authoritative, so resync the derived index from it
        // once per launch. Incremental `apply` only knows about ids it has seen
        // this session, so rows left behind by a crash (or by a save whose
        // index write failed) would otherwise survive and later be handed back
        // by the corruption-recovery path as phantom tasks.
        taskIndex.rebuild(from: records)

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
