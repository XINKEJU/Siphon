import Foundation

/// 冲突与重复下载的交互决策。
///
/// Store 只依赖这个协议，不 import AppKit：弹窗实现（`AppKitConflictPrompter`）
/// 在视图层，自动化入口可以不注入实现，直接按调用方给定的策略处理。
protocol ConflictPrompting: AnyObject {
    /// 目标文件已存在：覆盖 / 重命名 / 跳过。`remember` 表示用户勾选了“应用到全部”。
    func askFileConflict(fileName: String) -> (policy: ConflictPolicy, remember: Bool)
    /// 同一链接已完成：是否重新下载。`remember` 表示用户勾选了“记住选择”。
    func askRedownload(name: String) -> (proceed: Bool, remember: Bool)
}

/// 决定一个下载落到哪个目录、哪个文件名。
///
/// 纯决策 + 文件系统查询，不持有 Store：`taken`（任务列表已占用的文件名）
/// 由调用方传入，因此可以在临时目录里单独验证冲突策略。
struct DestinationResolver {
    /// 下载根目录。
    let root: URL
    /// 是否按类型分文件夹（Options 的“自动分类”，且未选“全部放到一个文件夹”）。
    let categorizes: Bool
    /// 显式分类 key → 子目录名；返回值已净化，nil 表示该 key 未定义。
    let folderForCategory: (String?) -> String?
    /// 文件名 → 推断出的分类文件夹名（未净化）。
    let folderForFileName: (String) -> String?
    /// 分类目录名净化（去掉 `..`、斜杠等）；返回 nil 表示不可用。
    let sanitizeFolder: (String) -> String?
    /// 当前冲突策略。
    let policy: ConflictPolicy
    /// 询问用户；nil 表示没人可问，按“跳过”处理。
    let prompter: (any ConflictPrompting)?

    // MARK: - 目录

    /// 按文件名推断分类的目录（RSS、剪贴板等“只知道文件名”的入口用）。
    func categorizedDirectory(for fileName: String) -> URL {
        var dir = root
        if categorizes, let sub = folderForFileName(fileName).flatMap(sanitizeFolder) {
            dir = root.appendingPathComponent(sub, isDirectory: true)
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        }
        return dir
    }

    /// 显式指定 Save-to / 分类时的目录。分类只选子文件夹，永远不会逃出 `base`。
    func directory(for fileName: String, base: URL?, category: String?) -> URL {
        let base = (base ?? root).standardizedFileURL
        var dir = base
        if categorizes {
            var sub = folderForCategory(category)
            if sub == nil, let inferred = folderForFileName(fileName).flatMap(sanitizeFolder) {
                sub = inferred
            }
            if let sub, !sub.isEmpty {
                dir = base.appendingPathComponent(sub, isDirectory: true)
            }
        }
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    // MARK: - 文件名

    /// 按当前冲突策略解析目标文件。
    /// `.rename` 保留编号后缀，`.skip` 返回 nil 让调用方丢弃任务，
    /// `.overwrite` 仅在文件名未被其他任务占用时复用（旧文件在入队时删除）。
    func uniqueDestination(for fileName: String, in dir: URL?, taken: Set<String>) -> URL? {
        // `name` 来自 REST `/add`、MCP、MDXP、插件、yt-dlp 标题和 RSS，
        // 没有一个是可信路径。不净化的话 `../../…/authorized_keys`
        // 配一个 `data:` 源就能写到应用可达的任何位置。
        guard let fileName = ContentDisposition.safeName(fileName) else { return nil }
        let base = (dir ?? root).standardizedFileURL
        let path = base.appendingPathComponent(fileName).standardizedFileURL
        // 双保险：净化器将来即使漏了，落点也必须是目标目录的直接子项。
        guard path.deletingLastPathComponent().path == base.path else { return nil }
        let existsOnDisk = FileManager.default.fileExists(atPath: path.path)
        if !taken.contains(fileName) {
            switch policy {
            case .overwrite:
                return path
            case .skip:
                return existsOnDisk ? nil : path
            case .rename:
                if !existsOnDisk { return path }
            case .ask:
                if !existsOnDisk { return path }
                return askConflict(fileName: fileName, path: path, base: base, taken: taken)
            }
        }
        switch policy {
        case .skip:
            return nil
        case .ask:
            return askConflict(fileName: fileName, path: path, base: base, taken: taken)
        case .rename, .overwrite:
            break
        }
        return numberedDestination(fileName, base: base, taken: taken)
    }

    /// 在文件名后追加 `(n)` 直到磁盘与任务列表都不冲突。
    func numberedDestination(_ fileName: String, base: URL, taken: Set<String>) -> URL {
        var candidate = fileName
        var n = 1
        while taken.contains(candidate)
                || FileManager.default.fileExists(atPath: base.appendingPathComponent(candidate).path) {
            let ext = (candidate as NSString).pathExtension
            let baseName = (candidate as NSString).deletingPathExtension
            candidate = ext.isEmpty ? "\(baseName) (\(n))" : "\(baseName) (\(n)).\(ext)"
            n += 1
        }
        return base.appendingPathComponent(candidate)
    }

    // MARK: - 内部

    /// 逐次询问（FluxDown 三态冲突对话框）：覆盖 / 重命名 / 跳过，可选“应用到全部”。
    private func askConflict(fileName: String, path: URL, base: URL,
                             taken: Set<String>) -> URL? {
        guard let prompter else { return nil }
        let answer = prompter.askFileConflict(fileName: fileName)
        if answer.remember {
            UserDefaults.standard.set(answer.policy.rawValue,
                                      forKey: ConflictPolicy.defaultsKey)
        }
        switch answer.policy {
        case .overwrite:
            var isDirectory: ObjCBool = false
            if FileManager.default.fileExists(atPath: path.path, isDirectory: &isDirectory),
               !isDirectory.boolValue {
                try? FileManager.default.removeItem(at: path)
            }
            return path
        case .rename:
            return numberedDestination(fileName, base: base, taken: taken)
        case .skip, .ask:
            return nil
        }
    }
}
