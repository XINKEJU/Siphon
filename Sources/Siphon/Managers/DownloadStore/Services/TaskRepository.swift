import Foundation
import OSLog

/// `tasks.json` 的唯一读写方。
///
/// 只负责四件事：定位文件、编解码、三代备份轮转，以及「读不出来的现场绝不被覆盖」
/// 的写入闸门。它不认识 `DownloadTask`、引擎或 UI：输入是 `Data` / `TaskRecord`，
/// 输出是 `TaskRecord` 与面向用户的提示文本，因此可以注入临时目录单独测试。
///
/// 之所以把这条规则放在这里而不是 Store：磁盘完整性是基础设施职责，
/// Store 只该决定“什么时候要保存”，不该决定“保存失败时如何保护旧文件”。
final class TaskRepository {
    /// 一次加载的完整结果。`records == nil` 表示磁盘上没有可用数据。
    struct LoadResult {
        var records: [TaskRecord]?
        /// 需要展示给用户的提示，按发生顺序排列；调用方取最后一条作为 `startupError`。
        var notices: [String]
        var restoredFromBackup: Bool
        var migratedFromDefaults: Bool
    }

    /// `~/Library/Application Support/Siphon`
    static var defaultDirectory: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory,
                                            in: .userDomainMask)[0]
        let dir = base.appendingPathComponent("Siphon", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    private let directory: URL
    private let defaults: UserDefaults
    private let fileManager: FileManager

    /// 是否已经成功读过或写过。为 false 时禁止用空列表覆盖磁盘（见 `save`）。
    private(set) var hasLoaded = false
    /// 读不出来的主文件是否已另存现场。
    private var archivedUnreadable = false
    /// 归档失败后置位：宁可本次会话不落盘，也不覆盖唯一的现场文件。
    private var writeBlocked = false
    /// 磁盘上当前主文件是否为 `[]`：决定下一次保存是否轮转备份。
    private var lastPersistedWasEmpty = false

    init(directory: URL = TaskRepository.defaultDirectory,
         defaults: UserDefaults = .standard,
         fileManager: FileManager = .default) {
        self.directory = directory
        self.defaults = defaults
        self.fileManager = fileManager
        try? fileManager.createDirectory(at: directory, withIntermediateDirectories: true)
    }

    var primaryURL: URL { directory.appendingPathComponent("tasks.json") }
    var backupURL: URL { directory.appendingPathComponent("tasks.json.bak") }
    /// 第二代备份：任何一次坏保存都不该同时毁掉两份历史数据。
    var secondBackupURL: URL { directory.appendingPathComponent("tasks.json.bak2") }
    /// 第三代备份：主文件 + 两代备份全部被写坏时仍有回滚点。
    var thirdBackupURL: URL { directory.appendingPathComponent("tasks.json.bak3") }

    // MARK: - 读

    func load() -> LoadResult {
        let primary = decode(primaryURL)
        lastPersistedWasEmpty = primary?.isEmpty ?? false
        let backup = decode(backupURL)
        let secondBackup = decode(secondBackupURL)
        let thirdBackup = decode(thirdBackupURL)

        var records: [TaskRecord]?
        var notices: [String] = []
        var restoredFromBackup = false

        if let primary {
            // 主文件是合法空数组、备份里却有任务：旧版本曾把 tasks.json 写成 []。
            // 用「上次成功保存的条数」作基线：只有基线 > 0 才说明空文件是异常写空，
            // 从备份恢复；基线为 0（或首次升级还没建立基线）说明用户自己删空了。
            let expectedCount = defaults.integer(forKey: PreferenceKey.persistedTaskCount)
            if primary.isEmpty, expectedCount > 0 {
                if let backup, !backup.isEmpty {
                    records = backup
                    restoredFromBackup = true
                    notices.append("任务列表主文件为空，已从备份恢复 \(backup.count) 条任务")
                } else if let secondBackup, !secondBackup.isEmpty {
                    records = secondBackup
                    restoredFromBackup = true
                    notices.append("任务列表主文件为空，已从第二代备份恢复 \(secondBackup.count) 条任务")
                } else if let thirdBackup, !thirdBackup.isEmpty {
                    records = thirdBackup
                    restoredFromBackup = true
                    notices.append("任务列表主文件为空，已从第三代备份恢复 \(thirdBackup.count) 条任务")
                } else {
                    records = primary
                }
            } else {
                records = primary
            }
        } else {
            // 主文件读不出来：先留现场，再从备份里按「非空优先」恢复。
            if fileManager.fileExists(atPath: primaryURL.path), !archiveUnreadableFile() {
                // 现场没存成也不影响先从备份恢复；save() 会在归档成功前拒绝覆盖。
                writeBlocked = true
                notices.append("任务列表读取失败，且无法另存现场；已暂停保存以避免覆盖")
            }
            if let backup, !backup.isEmpty {
                records = backup
                restoredFromBackup = true
            } else if let secondBackup, !secondBackup.isEmpty {
                records = secondBackup
                restoredFromBackup = true
            } else if let thirdBackup, !thirdBackup.isEmpty {
                records = thirdBackup
                restoredFromBackup = true
            } else if let backup {
                records = backup
                restoredFromBackup = true
            }
        }

        var migratedFromDefaults = false
        if records == nil,
           let blob = defaults.data(forKey: PreferenceKey.tasksBlob),
           let decoded = try? JSONDecoder().decode([TaskRecord].self, from: blob) {
            // 旧版本把任务列表存在 UserDefaults 里，一次性迁移到文件。
            records = decoded
            migratedFromDefaults = true
        }

        guard let loaded = records else {
            // 读不出来时保留现场：不要静默清空列表，并提示用户。
            if fileManager.fileExists(atPath: primaryURL.path) {
                notices.append("任务列表读取失败，原文件已保留以便排查")
            }
            return LoadResult(records: nil, notices: notices,
                              restoredFromBackup: false, migratedFromDefaults: false)
        }

        hasLoaded = true
        // 手改过 / 损坏的 tasks.json 可能重复 id。保留第一条：后续 id→index
        // 记账会以唯一 id 为前提，重复项会让进度更新写到错误的任务上。
        var seenIDs = Set<UUID>()
        let unique = loaded.filter { seenIDs.insert($0.id).inserted }
        if unique.count != loaded.count {
            notices.append("任务列表中有重复的任务 id，已忽略 \(loaded.count - unique.count) 条重复记录")
        }
        // 建立「上次成功加载条数」基线：首次运行新版本时也写入，之后若文件被
        // 异常写成 []，下一次启动就能凭这条基线识别并从备份恢复。
        defaults.set(unique.count, forKey: PreferenceKey.persistedTaskCount)
        return LoadResult(records: unique, notices: notices,
                          restoredFromBackup: restoredFromBackup,
                          migratedFromDefaults: migratedFromDefaults)
    }

    // MARK: - 写

    /// 写入任务列表。`data` 由调用方编码——编码失败属于状态问题，不属于 IO。
    /// 返回需要展示给用户的错误；`nil` 表示已写入或被有意跳过。
    ///
    /// `rotateHistory == false` 用于「刚从备份恢复」或「从旧版迁移」：此时主文件
    /// 可能正是要丢弃的坏数据，不能让它覆盖掉唯一的好备份。
    func save(_ data: Data, recordCount: Int, rotateHistory: Bool) -> String? {
        // 启动时读不出文件：必须先把原文件另存一份现场，才允许覆盖。
        // 否则一次「加载失败 + 新建任务」就会把完整列表换成只剩这一条。
        let firstWriteAfterUnreadableLoad = !hasLoaded
        if writeBlocked || (!hasLoaded && !archivedUnreadable) {
            guard archiveUnreadableFile() else {
                writeBlocked = true
                return "任务列表无法读取，已暂停保存以避免覆盖原文件：\(primaryURL.path)"
            }
            writeBlocked = false
        }
        // 覆盖前先留备份。上一份若是空数组而新列表非空（典型：从备份恢复后），
        // 不要拿它覆盖掉可能仍完好的旧备份；加载失败后的第一次写入也不轮转。
        if rotateHistory, !firstWriteAfterUnreadableLoad,
           !(lastPersistedWasEmpty && recordCount > 0) {
            rotateBackups()
        }
        do {
            try data.write(to: primaryURL, options: .atomic)
            // 记录「上一份成功落盘的条数」，下次启动区分「用户删空」和「被写空」。
            defaults.set(recordCount, forKey: PreferenceKey.persistedTaskCount)
            // 当前内存列表已成为磁盘上的事实来源：后续保存恢复正常轮转。
            hasLoaded = true
            lastPersistedWasEmpty = recordCount == 0
            return nil
        } catch {
            return "任务列表保存失败：\(error.localizedDescription)"
        }
    }

    // MARK: - 内部

    /// 读取并解码一份任务列表。文件不存在、不可读、JSON 损坏都返回 nil，
    /// 调用方据此区分「合法的空列表」和「读不出来」。
    private func decode(_ url: URL) -> [TaskRecord]? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder().decode([TaskRecord].self, from: data)
    }

    /// 把读不出来的主文件另存一份现场，之后才允许覆盖。
    /// 用 copy 而不是 move：归档失败或进程在保存前退出时，原文件仍在原处。
    private func archiveUnreadableFile() -> Bool {
        guard fileManager.fileExists(atPath: primaryURL.path) else {
            archivedUnreadable = true
            return true
        }
        let stamp = ISO8601DateFormatter().string(from: Date())
            .replacingOccurrences(of: ":", with: "-")
        let archive = directory
            .appendingPathComponent("tasks.json.corrupt-\(stamp)-\(UUID().uuidString.prefix(8))")
        do {
            try fileManager.copyItem(at: primaryURL, to: archive)
            archivedUnreadable = true
            storeLog.error("unreadable tasks.json archived at \(archive.path, privacy: .public)")
            return true
        } catch {
            storeLog.error("archiving unreadable tasks.json failed: \(error.localizedDescription, privacy: .public)")
            return false
        }
    }

    /// 保留三代备份：当前 bak 降级为 bak2，bak2 降级为 bak3，旧主文件成为新 bak。
    /// 用文件移动/复制代替「读出全部字节再重写」，避免每次保存产生多次整文件 IO。
    private func rotateBackups() {
        func attempt(_ step: String, _ body: () throws -> Void) {
            do { try body() } catch {
                storeLog.error("task list backup rotation (\(step)) failed: \(error.localizedDescription, privacy: .public)")
            }
        }
        attempt("bak3") {
            if fileManager.fileExists(atPath: thirdBackupURL.path) {
                try fileManager.removeItem(at: thirdBackupURL)
            }
        }
        attempt("bak2→bak3") {
            if fileManager.fileExists(atPath: secondBackupURL.path) {
                try fileManager.moveItem(at: secondBackupURL, to: thirdBackupURL)
            }
        }
        attempt("bak→bak2") {
            if fileManager.fileExists(atPath: backupURL.path) {
                try fileManager.moveItem(at: backupURL, to: secondBackupURL)
            }
        }
        attempt("primary→bak") {
            guard fileManager.fileExists(atPath: primaryURL.path) else { return }
            if fileManager.fileExists(atPath: backupURL.path) {
                try fileManager.removeItem(at: backupURL)
            }
            try fileManager.copyItem(at: primaryURL, to: backupURL)
        }
    }
}
