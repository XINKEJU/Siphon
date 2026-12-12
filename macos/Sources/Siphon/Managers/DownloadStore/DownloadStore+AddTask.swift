import Foundation
import AppKit

// MARK: - 新建任务

extension DownloadStore {
    /// 拖入窗口的条目：远程链接直接入队；本地文件只接受种子 / Metalink / 播放列表。
    public func addDropped(_ urls: [URL]) {
        let allowed: Set<String> = ["torrent", "metalink", "meta4",
                                    "m3u", "m3u8", "pls", "asx", "wpl"]
        for url in urls {
            if url.isFileURL, !allowed.contains(url.pathExtension.lowercased()) {
                lastError = "不支持拖入的文件类型：\(url.lastPathComponent)"
                continue
            }
            add(urlString: url.absoluteString)
        }
    }

    /// 拖入纯文本（可能包含多行链接，交给 `URINormalizer` 展开）。
    public func addDroppedText(_ text: String) {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        add(urlString: trimmed)
    }

    public func add(urlString: String, name: String? = nil, queueName: String = "Default",
                    options: [String: String] = [:], checksum: String? = nil,
                    mirrors: [String] = [], priority: Int = 0,
                    exactDirectory: URL? = nil,
                    ytdlpQuality: YtDlpResolver.Quality = .auto) {
        DiagnosticLog.shared.log("submit \(urlString)")
        Task {
            await addNormalized(urlString: urlString, name: name,
                                queueName: queueName, options: options, checksum: checksum,
                                mirrors: mirrors, priority: priority,
                                exactDirectory: exactDirectory,
                                ytdlpQuality: ytdlpQuality)
        }
    }

    /// Resolve vendor links / gateways / playlists, then enqueue one task per URL.
    /// Kept `async` because a playlist or gateway may require a network read.
    public func addNormalized(urlString: String, name: String? = nil,
                              queueName: String = "Default",
                              options: [String: String] = [:],
                              checksum: String? = nil,
                              mirrors: [String] = [],
                              priority: Int = 0,
                              category: String? = nil,
                              note: String? = nil,
                              directory: URL? = nil,
                              exactDirectory: URL? = nil,
                              ytdlpQuality: YtDlpResolver.Quality = .auto) async {
        let mirrorURLs = mirrors.compactMap { URL(string: $0) }
        // gopeed-style GitHub acceleration: mirror candidates are appended to
        // the task's own list, never substituted for the official source. The
        // existing MirrorSelector / HostHealthStore rank and demote them.
        func effectiveMirrors(for source: URL, explicit: [URL]) -> [URL] {
            guard explicit.isEmpty else { return explicit }
            let github = GitHubMirrorResolver.candidates(for: source,
                                                         enabled: githubMirrorsEnabled)
            return Array(github.dropFirst())
        }
        let trimmed = urlString.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        // Cache the browser-supplied cookie for the submitted host so playlist
        // segments / mirrors / redirect targets can reuse it later.
        if let cookie = options.first(where: { $0.key.lowercased() == "cookie" })?.value,
           let host = URL(string: trimmed)?.host {
            CookieJar.shared.ingest(cookieHeader: cookie, forHost: host)
        }
        // JS plugin rewrite (PluginHost): a matching plugin may turn the URL
        // into a direct download URL and attach headers. 插件现在可以声明
        // network 白名单并使用 fetchSync，所以放到工作线程执行，避免阻塞 UI；
        // PluginHost 内部把 JSContext 执行串行化。
        let pluginResolution = await Task.detached(priority: .userInitiated) {
            PluginHost.shared.resolve(urlString: trimmed, headers: options)
        }.value
        if let resolved = pluginResolution {
            var opts = options
            for (k, v) in resolved.headers { opts[k] = v }
            opts = SiteRuleStore.shared.enrichedOptions(opts, for: resolved.url)
            if !Self.hasHeader(opts, "cookie"),
               let cookie = CookieJar.shared.cookieHeader(for: resolved.url) {
                opts["Cookie"] = cookie
            }
            let baseName = resolved.name ?? name
                ?? URL(string: trimmed)?.lastPathComponent
            ?? "download"
            let fileName = SiteRuleStore.shared.adjustedFileName(baseName, for: resolved.url)
            guard let destination = uniqueDestination(
                for: fileName,
                in: taskDirectory(for: fileName, base: directory,
                                 category: category, exact: exactDirectory)) else {
                lastError = "文件已存在，已按冲突策略跳过：\(fileName)"
                return
            }
            // A plugin may name a queue that does not exist; fall back instead of
            // stranding the task in a queue the scheduler never visits.
            let targetQueue = resolved.queueName.flatMap {
                queues.queue(named: $0) != nil ? $0 : nil
            } ?? queueName
            add(DownloadTask(name: destination.lastPathComponent, source: resolved.url,
                             destination: destination,
                             queueName: targetQueue,
                             options: opts, origin: "plugin",
                             checksum: resolved.checksum ?? checksum,
                             mirrors: effectiveMirrors(
                                for: resolved.url,
                                explicit: resolved.mirrors.isEmpty ? mirrorURLs : resolved.mirrors),
                             priority: priority,
                             category: category,
                             note: note))
            lastError = nil
            return
        }
        // yt-dlp video-site resolution (opt-in; silent fallback when the binary
        // is absent or the site is unknown). Resolved streams go through the
        // native HTTP engine like any other URL.
        if UserDefaults.standard.bool(forKey: PreferenceKey.ytdlp),
           let u = URL(string: trimmed), YtDlpResolver.isSupported(u),
           YtDlpResolver.available() {
            do {
                let medias = try await YtDlpResolver.resolveForDownload(
                    trimmed, quality: ytdlpQuality)
                enqueueMedias(medias, queueName: queueName, options: options,
                              checksum: checksum, customName: name,
                              priority: priority, category: category,
                              note: note, directory: directory,
                              exactDirectory: exactDirectory, quality: ytdlpQuality)
                lastError = nil
                return
            } catch {
                // Resolution is best-effort: fall through to the normal path.
                lastError = error.localizedDescription
            }
        }
        // gallery-dl image/album sites. Placed after yt-dlp so a video tweet
        // stays a video; a failed yt-dlp resolution falls through to here.
        if GalleryDlResolver.enabled, GalleryDlResolver.available(),
           let u = URL(string: trimmed), GalleryDlResolver.isSupported(u) {
            let rawName = (name?.isEmpty == false ? name! : nil)
                ?? (u.lastPathComponent.isEmpty ? (u.host ?? "gallery") : u.lastPathComponent)
            let folder = ContentDisposition.safeName(rawName) ?? "gallery"
            let parent = taskDirectory(for: folder, base: directory,
                             category: category, exact: exactDirectory)
            if let destination = uniqueDestination(for: folder, in: parent) {
                add(DownloadTask(name: destination.lastPathComponent, source: u,
                                 destination: destination, queueName: queueName,
                                 options: options, origin: "gallery-dl",
                                 gallerydl: true, category: category, note: note))
                lastError = nil
                return
            }
        }
        do {
            let reqs = try await URINormalizer.normalize(trimmed, options: options)
            var skipped: String?
            for req in reqs {
                // A custom name only makes sense for a single-file submission.
                let baseName: String
                if reqs.count == 1, let name, !name.isEmpty { baseName = name }
                else if let n = req.suggestedName, !n.isEmpty { baseName = n }
                else if req.proto == .data { baseName = "data.bin" }
                else if reqs.count == 1,
                        let remote = await serverFileName(for: req.url, options: req.options) {
                    // RFC 6266 `Content-Disposition` beats an opaque URL id.
                    baseName = remote
                } else {
                    let probe = DownloadTask(source: req.url,
                                             destination: downloadDirectory,
                                             protoOverride: req.proto)
                    baseName = probe.name
                }
                // Site rules fill missing headers and decorate the file name.
                var reqOptions = SiteRuleStore.shared.enrichedOptions(req.options, for: req.url)
                if !Self.hasHeader(reqOptions, "cookie"),
                   let cookie = CookieJar.shared.cookieHeader(for: req.url) {
                    reqOptions["Cookie"] = cookie
                }
                let fileName = SiteRuleStore.shared.adjustedFileName(baseName, for: req.url)
                guard let destination = uniqueDestination(
                    for: fileName,
                    in: taskDirectory(for: fileName, base: directory,
                                 category: category, exact: exactDirectory)) else {
                    skipped = fileName
                    continue
                }
                var task = DownloadTask(name: destination.lastPathComponent, source: req.url,
                                        destination: destination,
                                        queueName: queueName, options: reqOptions,
                                        origin: req.origin,
                                        checksum: checksum ?? req.checksum,
                                        mirrors: effectiveMirrors(
                                            for: req.url,
                                            explicit: req.mirrors.isEmpty
                                                ? (reqs.count == 1 ? mirrorURLs : [])
                                                : req.mirrors),
                                        pieceHashes: req.pieceHashes,
                                        pieceLength: req.pieceLength,
                                        priority: priority,
                                        category: category,
                                        note: note,
                                        protoOverride: req.proto)
                // Site adapters / playlists may report the size up front.
                if let size = req.expectedSize, size > 0, task.progress.totalBytes == 0 {
                    task.progress.totalBytes = size
                }
                add(task)
            }
            lastError = skipped.map { "文件已存在，已按冲突策略跳过：\($0)" }
        } catch {
            lastError = error.localizedDescription
        }
    }

    /// Enqueue yt-dlp–resolved media entries. The title (sanitized) becomes the
    /// file name, with the container extension when known.
    func enqueueMedias(_ medias: [YtDlpResolver.Media], queueName: String,
                               options: [String: String], checksum: String?,
                               customName: String?, priority: Int = 0,
                               category: String? = nil, note: String? = nil,
                               directory: URL? = nil, exactDirectory: URL? = nil,
                               quality: YtDlpResolver.Quality = .auto) {
        for (index, media) in medias.enumerated() {
            let sanitizedTitle = media.title
                .replacingOccurrences(of: "/", with: " ")
                .trimmingCharacters(in: .whitespacesAndNewlines)
            var fileName = sanitizedTitle.isEmpty ? "video-\(index + 1)" : sanitizedTitle
            if let ext = media.ext, !ext.isEmpty, !fileName.hasSuffix(".\(ext)") {
                fileName += ".\(ext)"
            }
            if medias.count == 1, let customName, !customName.isEmpty {
                fileName = customName
                // 固定输出名必须带扩展名：yt-dlp 合并时依赖它选择容器。
                if let ext = media.ext, !ext.isEmpty,
                   (fileName as NSString).pathExtension.isEmpty {
                    fileName += ".\(ext)"
                }
            }
            // yt-dlp 必须拿到页面地址，而不是解析出来的直链。
            guard let src = URL(string: media.pageURL ?? media.url) else { continue }
            var opts = SiteRuleStore.shared.enrichedOptions(options, for: src)
            // A missing key means the caller made no choice (browser video
            // button, CLI, REST); an explicit empty string means "no subtitles"
            // from the Add Task dialog and must be preserved. Injecting here
            // covers every yt-dlp entry point without touching each caller.
            if opts["Siphon.Subtitles"] == nil,
               let languages = YtDlpResolver.SubtitleChoice.savedDefault.languages {
                opts["Siphon.Subtitles"] = languages
            }
            if !Self.hasHeader(opts, "cookie"),
               let cookie = CookieJar.shared.cookieHeader(for: src) {
                opts["Cookie"] = cookie
            }
            fileName = SiteRuleStore.shared.adjustedFileName(fileName, for: src)
            guard let destination = uniqueDestination(
                for: fileName,
                in: taskDirectory(for: fileName, base: directory,
                                 category: category, exact: exactDirectory)) else { continue }
            let task = DownloadTask(name: destination.lastPathComponent,
                                    source: src,
                                    destination: destination,
                                    queueName: queueName, options: opts,
                                    origin: "yt-dlp", checksum: checksum,
                                    priority: priority,
                                    ytdlp: true,
                                    ytdlpFormat: media.selector ?? quality.selector,
                                    category: category,
                                    note: note,
                                    protoOverride: .https)
            add(task)
        }
    }

    public func add(_ task: DownloadTask) {
        // MDM compatibility default: plain transfers identify as the system's
        // default browser unless the caller (extension / API / per-host rule)
        // supplied an explicit User-Agent.
        var task = task
        // A queue may have been deleted while a task still references its name
        // (old import, automation input). Normalize at enqueue time so the UI,
        // filters and the scheduler all agree on one queue.
        if queues.queue(named: task.queueName) == nil,
           let fallback = queues.queues.first?.name {
            task.queueName = fallback
        }
        if !task.options.keys.contains(where: { $0.lowercased() == "user-agent" }) {
            task.options["User-Agent"] = DownloadDefaults.userAgent
        }
        // New downloads inherit Options → Connection's default. The engine's
        // historical default (8) is the sentinel, so an explicit 8 keeps 8.
        if task.connections == 8 { task.connections = DownloadDefaults.connections }
        // MDM's "only add files to the queue": the row starts paused and the
        // progress panel does not pop for a download that is not starting.
        let queueOnly = DownloadDefaults.addToQueueOnly
        if queueOnly { task.state = .paused }
        // The same URL already in flight (pending/active/paused) in the same
        // folder: focus it instead of starting a duplicate connection set.
        let inFlight: Set<DownloadState> = [.pending, .active, .paused]
        if let existing = tasks.first(where: {
            inFlight.contains($0.state)
                && $0.source.absoluteString == task.source.absoluteString
                && $0.destination.deletingLastPathComponent().path
                    == task.destination.deletingLastPathComponent().path
        }) {
            selectedTaskID = existing.id
            // 重复提交也把弹窗叫出来，指向已有任务：用户刚点了一个链接，
            // 需要看到「已经在下了」，否则会以为没生效。
            DownloadPopupController.shared.present(taskID: existing.id, store: self)
            return
        }
        // 同一链接已完成（同目录）：按重复策略跳过或重新下载。
        // 跳过时聚焦已有任务；重新下载仍走冲突策略生成新的目标文件名。
        if let completed = tasks.first(where: {
            $0.state == .completed
                && $0.source.absoluteString == task.source.absoluteString
                && $0.destination.deletingLastPathComponent().path
                    == task.destination.deletingLastPathComponent().path
        }) {
            switch DuplicatePolicy.current {
            case .skip:
                selectedTaskID = completed.id
                return
            case .redownload:
                break
            case .ask:
                // 后台/接口调用（MCP、浏览器扩展）不弹模态框，按“跳过”处理，
                // 避免主线程被对话框阻塞。
                if !NSApp.isActive || !askRedownload(duplicate: completed) {
                    selectedTaskID = completed.id
                    return
                }
            }
        }
        // Overwrite policy: drop the stale file first so the native engine does
        // not mistake it for an already-finished download. Directories
        // (multi-file torrents) are never touched.
        if ConflictPolicy.current == .overwrite {
            var isDirectory: ObjCBool = false
            if FileManager.default.fileExists(atPath: task.destination.path,
                                              isDirectory: &isDirectory),
               !isDirectory.boolValue {
                try? FileManager.default.removeItem(at: task.destination)
            }
        }
        tasks.append(task)
        save()
        resetCompletionLatch() // a fresh task re-arms the completion action
        broadcastTask(task)
        SystemPresence.shared.refresh(tasks: tasks)
        Task { await schedule() }
        // NDM 式反馈：新任务先弹紧凑浮窗（速度 / 总进度 / 分段），
        // 而不是把整个主窗口翻到最前。仅加入队列时不弹。
        if !queueOnly {
            DownloadPopupController.shared.present(taskID: task.id, store: self)
        }
    }

    /// Edit task metadata in place. The properties dialog used to do
    /// `remove(id) + add(updated)`: `remove` deletes the engine's `.part` and
    /// control files while `add` restores the stale `.active` state, so an
    /// active task ended up stuck at "downloading" with no engine behind it,
    /// and a paused task lost all of its progress. Only the four fields the
    /// dialog actually edits are copied; state, progress and engine job stay put.
    public func updateTask(id: UUID, name: String, queueName: String,
                           priority: Int, connections: Int) {
        guard let i = tasks.firstIndex(where: { $0.id == id }) else { return }
        let oldQueue = tasks[i].queueName
        let oldPriority = tasks[i].priority
        tasks[i].name = name
        tasks[i].queueName = queueName
        tasks[i].priority = priority
        // Connection count is read by the engine when it starts/resumes; do not
        // tear down a live transfer just to change the next run's setting.
        tasks[i].connections = min(128, max(1, connections))
        save()
        broadcastTask(tasks[i])
        SystemPresence.shared.refresh(tasks: tasks)
        if oldQueue != queueName {
            Task { await self.reapplyTaskCaps(); await self.schedule() }
        } else if oldPriority != priority {
            Task { await self.schedule() }
        }
    }
}
