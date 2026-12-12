import Foundation

// MARK: - 目标路径与冲突策略（决策在 DestinationResolver）

extension DownloadStore {
    /// 冲突 / 重下询问的实现。默认是 AppKit 弹窗；换成别的呈现方式只需替换它。
    /// 自动化入口（REST / MCP）走各自的显式策略，不会走到这里。
    var conflictPrompter: (any ConflictPrompting)? {
        get { _conflictPrompter }
        set { _conflictPrompter = newValue }
    }

    /// 用“配置快照 + 当前任务占用”处理本次落点决策。
    /// 每次新建：分类开关与冲突策略都可能在会话中被改。
    var destinationResolver: DestinationResolver {
        let defaults = UserDefaults.standard
        let categorizes = defaults.bool(forKey: PreferenceKey.autoCategorize)
            && !defaults.bool(forKey: PreferenceKey.oneFolder)
        return DestinationResolver(
            root: downloadDirectory,
            categorizes: categorizes,
            folderForCategory: { CategoryStore.shared.folderName(forKey: $0) },
            folderForFileName: { CategoryStore.shared.category(for: $0)?.folderName },
            sanitizeFolder: CategoryStore.safeFolderName,
            policy: ConflictPolicy.current,
            prompter: _conflictPrompter)
    }

    /// 按文件名推断分类的目录（RSS、剪贴板等“只知道文件名”的入口用）。
    func categorizedDirectory(for fileName: String) -> URL {
        destinationResolver.categorizedDirectory(for: fileName)
    }

    /// Save-to / 显式分类的目录。分类只选子文件夹，永远不会逃出 `base`。
    func destinationDirectory(for fileName: String, base: URL?,
                              category: String?) -> URL {
        destinationResolver.directory(for: fileName, base: base, category: category)
    }

    /// Directory for a task the caller can place exactly.
    ///
    /// `exact` wins over category / file-type inference. Re-submitting a task we
    /// already have (the archive "re-download" action) must land in the folder
    /// the original landed in: that folder already *contains* the category
    /// subfolder, so running it through `destinationDirectory` again would nest
    /// `视频/视频` or fall back to the default download directory.
    func taskDirectory(for fileName: String, base: URL?, category: String?,
                       exact: URL?) -> URL {
        if let exact {
            // The folder may have been removed since the original finished.
            try? FileManager.default.createDirectory(at: exact, withIntermediateDirectories: true)
            return exact
        }
        return destinationDirectory(for: fileName, base: base, category: category)
    }

    /// 按当前冲突策略解析目标文件；nil 表示调用方应丢弃这个任务（跳过）。
    func uniqueDestination(for fileName: String, in dir: URL? = nil) -> URL? {
        destinationResolver.uniqueDestination(
            for: fileName,
            in: dir,
            taken: Set(tasks.map { $0.destination.lastPathComponent }))
    }

    /// 逐次询问：同一链接已完成时是否重新下载。返回 true 表示继续新建任务。
    func askRedownload(duplicate: DownloadTask) -> Bool {
        // 没有可用的询问实现时不阻塞下载，按“继续”处理。
        guard let prompter = _conflictPrompter else { return true }
        let answer = prompter.askRedownload(name: duplicate.name)
        if answer.remember {
            UserDefaults.standard.set(
                (answer.proceed ? DuplicatePolicy.redownload : DuplicatePolicy.skip).rawValue,
                forKey: DuplicatePolicy.defaultsKey)
        }
        return answer.proceed
    }

    // MARK: - 远端文件名

    /// Ask the server for `Content-Disposition` only when the URL path cannot
    /// name the file (`/download?id=123`, `/file/`, `/stream`). Normal URLs are
    /// left untouched, so adding a task does not pay an extra network round-trip.
    func serverFileName(for url: URL, options: [String: String]) async -> String? {
        guard needsServerFilename(url) else { return nil }
        return await RemoteFilenameResolver.suggestedName(for: url, options: options)
    }

    func needsServerFilename(_ url: URL) -> Bool {
        guard let scheme = url.scheme?.lowercased(),
              scheme == "http" || scheme == "https" else { return false }
        let last = url.lastPathComponent
        if last.isEmpty || last == "/" { return true }
        let lower = last.lowercased()
        if !lower.contains(".") { return true }
        let generic: Set<String> = [
            "download", "downloads", "file", "files", "get", "index",
            "redirect", "attachment", "data", "binary", "stream",
            "file.php", "download.php", "downloadfile", "getfile"
        ]
        return generic.contains(lower)
    }

    /// Case-insensitive header presence check (browser/plugin payloads mix
    /// `Cookie` and `cookie` spellings).
    static func hasHeader(_ options: [String: String], _ name: String) -> Bool {
        options.keys.contains { $0.lowercased() == name.lowercased() }
    }
}
