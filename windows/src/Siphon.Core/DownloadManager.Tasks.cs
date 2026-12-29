using System.Collections.Concurrent;
using System.Text.Json.Nodes;
namespace Siphon.Core;
public sealed partial class DownloadManager : IAsyncDisposable{
    public DownloadTask Add(string url, AddOptions? options = null)
    {
        options ??= new AddOptions();
        var source = (url ?? "").Trim();
        if (source.Length == 0)
        {
            throw new ArgumentException(L10n.T("缺少 URL"), nameof(url));
        }

        // 迅雷 / 快车 / QQ 旋风等专用链先还原成真实 URL，避免把包装壳当普通文件下载。
        if (SpecialLinkResolver.TryResolve(source, out var resolved, out var suggestedName))
        {
            source = resolved;
            if (string.IsNullOrWhiteSpace(options.Name) && !string.IsNullOrWhiteSpace(suggestedName))
            {
                options.Name = suggestedName;
            }
        }

        // ipfs:// 与 ipns:// 重写为网关 URL 后交给原生 HTTP 引擎拉取（对齐 macOS URINormalizer）。
        if (source.StartsWith("ipfs://", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("ipns://", StringComparison.OrdinalIgnoreCase))
        {
            source = IpfsResolver.Resolve(source, string.IsNullOrWhiteSpace(Config.IpfsGateway) ? null : Config.IpfsGateway);
        }

        // webdav:// / webdavs:// 单文件改写为 http(s)，由原生 HTTP / curl 引擎接管；
        // 目录列举走 webdav-list feature（本地 REST / CLI 可用）。
        if (source.StartsWith("webdav://", StringComparison.OrdinalIgnoreCase))
        {
            source = "http://" + source["webdav://".Length..];
        }
        else if (source.StartsWith("webdavs://", StringComparison.OrdinalIgnoreCase))
        {
            source = "https://" + source["webdavs://".Length..];
        }

        var protocol = TaskNaming.DetectProtocol(source);
        // F12：默认 .torrent 链接交给 aria2 取元数据后下载内容；用户打开「存为普通文件」后，
        // 没有显式指定引擎的 http(s) 链接按普通下载处理，落盘的就是 .torrent 文件本身。
        if (Config.SaveTorrentLinksAsFiles && protocol == "torrent" && options.Engine is null
            && Uri.TryCreate(source, UriKind.Absolute, out var torrentUri)
            && torrentUri.Scheme is "http" or "https")
        {
            protocol = torrentUri.Scheme.ToLowerInvariant();
        }
        // C2：没有显式指定目录时，优先使用分类独立保存目录。
        var categoryDir = string.IsNullOrWhiteSpace(options.Category) ? null
            : Config.CategoryDirectories.TryGetValue(options.Category.Trim(), out var configured) ? configured : null;
        var directory = ExpandDirectory(options.Directory) ?? ExpandDirectory(categoryDir)
            ?? SiphonPaths.NormalizePath(Config.DownloadDirectory, SiphonPaths.DefaultDownloadDirectory);
        var name = TaskNaming.SanitizeFileName(
            string.IsNullOrWhiteSpace(options.Name) ? InferTaskName(source, protocol) : options.Name.Trim());
        var policy = NormalizeConflictPolicy(options.ConflictPolicy ?? Config.ConflictPolicy);
        var destination = ResolveDestination(directory, name, policy);

        var task = new DownloadTask
        {
            Name = name,
            Source = SanitizeText(source),
            Destination = destination,
            Protocol = protocol,
            Queue = string.IsNullOrWhiteSpace(options.Queue) ? "Default" : options.Queue.Trim(),
            Priority = options.Priority,
            Category = options.Category,
            Checksum = string.IsNullOrWhiteSpace(options.Checksum) ? null : options.Checksum.Trim(),
            Note = options.Note,
            PreferredEngine = options.Engine,
            YtDlpOptions = options.YtDlpOptions,
            ConflictPolicy = policy,
            SpeedLimitBytes = _effectiveLimitBytes,
            Headers = SanitizeHeaders(options.Headers),
            Proxy = NormalizeProxy(options.Proxy),
            Mirrors = (options.Mirrors ?? new List<string>())
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            PostData = options.PostData
        };

        // E16 / D7：新建任务补默认浏览器 UA 与站点登录预认证头。
        ApplyDefaultUserAgent(task);
        ApplySiteLogin(task);
        // E23：站点规则补 UA / 请求头 / 代理（任务自己的值优先，只补空缺）。
        SiteRuleSet.Apply(task, SiteRuleSet.Match(Config.SiteRules, task.Source));
        // E25：视频 / 图库 / 游戏页面交给 yt-dlp 解析（用户显式指定引擎时不干预）。
        if (options.Engine is null &&
            task.Protocol is "http" or "https" &&
            VideoPageDetector.IsPage(task.Source))
        {
            task.PreferredEngine = "ytdlp";
        }
        // G10：站点解析包目录约定（补引擎/yt-dlp 选项/分类，不覆盖用户显式值）。
        SitePackRegistry.Apply(task, SitePackRegistry.Shared.Match(task.Source));

        AddTaskInternal(task, options.Later);
        return task.Clone();
    }
    /// <summary>添加 .torrent 文件：内容落到任务目录，aria2 通过 addTorrent 接管。</summary>
    public DownloadTask AddTorrent(byte[] torrent, string fileName, AddOptions? options = null)
    {
        if (torrent.Length == 0)
        {
            throw new ArgumentException(L10n.T("种子文件为空"), nameof(torrent));
        }

        options ??= new AddOptions();
        SiphonPaths.EnsureCreated();

        var taskId = Guid.NewGuid();
        var torrentPath = Path.Combine(SiphonPaths.TorrentDir, $"{taskId:N}.torrent");
        File.WriteAllBytes(torrentPath, torrent);

        var directory = ExpandDirectory(options.Directory) ?? SiphonPaths.NormalizePath(Config.DownloadDirectory, SiphonPaths.DefaultDownloadDirectory);
        var rawName = string.IsNullOrWhiteSpace(options.Name)
            ? Path.GetFileNameWithoutExtension(fileName)
            : options.Name.Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = "torrent-download";
        }

        var name = TaskNaming.SanitizeFileName(rawName);
        var policy = NormalizeConflictPolicy(Config.ConflictPolicy);
        var destination = ResolveDestination(directory, name, policy);

        var task = new DownloadTask
        {
            Id = taskId,
            Name = name,
            Source = $"torrent:{TaskNaming.SanitizeFileName(fileName)}",
            Destination = destination,
            Protocol = "torrent",
            Queue = string.IsNullOrWhiteSpace(options.Queue) ? "Default" : options.Queue.Trim(),
            Priority = options.Priority,
            Category = options.Category,
            Note = options.Note,
            PreferredEngine = "aria2",
            ConflictPolicy = policy,
            SpeedLimitBytes = _effectiveLimitBytes,
            TorrentFile = torrentPath,
            Headers = SanitizeHeaders(options.Headers),
            Proxy = NormalizeProxy(options.Proxy)
        };

        AddTaskInternal(task, options.Later);
        return task.Clone();
    }
    /// <summary>添加 .metalink 文件：落盘后由 aria2.addMetalink 接管（不会误走 addTorrent）。</summary>
    public DownloadTask AddMetalink(byte[] metalink, string fileName, AddOptions? options = null)
    {
        if (metalink.Length == 0)
        {
            throw new ArgumentException(L10n.T("Metallink 文件为空"), nameof(metalink));
        }

        options ??= new AddOptions();
        SiphonPaths.EnsureCreated();

        var taskId = Guid.NewGuid();
        var metalinkPath = Path.Combine(SiphonPaths.TorrentDir, $"{taskId:N}.metalink");
        File.WriteAllBytes(metalinkPath, metalink);

        var directory = ExpandDirectory(options.Directory) ?? SiphonPaths.NormalizePath(Config.DownloadDirectory, SiphonPaths.DefaultDownloadDirectory);
        var rawName = string.IsNullOrWhiteSpace(options.Name)
            ? Path.GetFileNameWithoutExtension(fileName)
            : options.Name.Trim();
        if (string.IsNullOrWhiteSpace(rawName))
        {
            rawName = "metalink-download";
        }

        var name = TaskNaming.SanitizeFileName(rawName);
        var policy = NormalizeConflictPolicy(Config.ConflictPolicy);
        var destination = ResolveDestination(directory, name, policy);

        var task = new DownloadTask
        {
            Id = taskId,
            Name = name,
            Source = $"metalink:{TaskNaming.SanitizeFileName(fileName)}",
            Destination = destination,
            Protocol = "metalink",
            Queue = string.IsNullOrWhiteSpace(options.Queue) ? "Default" : options.Queue.Trim(),
            Priority = options.Priority,
            Category = options.Category,
            Note = options.Note,
            PreferredEngine = "aria2",
            ConflictPolicy = policy,
            SpeedLimitBytes = _effectiveLimitBytes,
            MetalinkFile = metalinkPath,
            Headers = SanitizeHeaders(options.Headers),
            Proxy = NormalizeProxy(options.Proxy)
        };

        AddTaskInternal(task, options.Later);
        return task.Clone();
    }
    private void AddTaskInternal(DownloadTask task, bool later)
    {
        lock (_gate)
        {
            _tasks[task.Id] = task;
            _lastBytes[task.Id] = task.Downloaded;
            // C6：新任务从当前字节数起算，后续增量计入当前小时配额。
            _quotaBytes[task.Id] = task.Downloaded;
            _dirty = true;
        }

        TaskEventLog.Append(task.Id, "created",
            L10n.T("任务已创建：{0}（{1}，{2}）", task.Name, task.Protocol, later ? L10n.T("已排队") : L10n.T("已加入队列")));
        SaveNow();
        RaiseChanged();

        if (!later && Config.QueueRunning)
        {
            Schedule();
        }
    }
    public void Pause(Guid id)
    {
        CancellationTokenSource? cts = null;
        CancellationTokenSource? retry = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task))
            {
                return;
            }

            if (_retryTokens.Remove(id, out retry))
            {
                task.State = DownloadState.Stopped;
                task.WasActive = false;
                task.Speed = 0;
                _dirty = true;
            }
            else if (_running.TryGetValue(id, out cts))
            {
                task.State = DownloadState.Stopped;
                task.WasActive = false;
                task.Speed = 0;
                _dirty = true;
            }
            else if (task.State is DownloadState.Queued or DownloadState.Downloading)
            {
                task.State = DownloadState.Stopped;
                task.WasActive = false;
                task.Speed = 0;
                _dirty = true;
            }
        }

        cts?.Cancel();
        retry?.Cancel();
        RaiseChanged();
        SaveSoon();
    }
    /// <summary>
    /// 继续下载。L13：<paramref name="checksum"/> 非 null 时同时换上新的校验和（空串 = 清除）——
    /// 链接失效后重新拿到文件时，用新的 alg:hex 约束续传结果。
    /// </summary>
    public void Resume(Guid id, string? checksum = null)
    {
        CancellationTokenSource? retry = null;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task) || task.State is DownloadState.Removed or DownloadState.Downloading)
            {
                return;
            }

            // state-machine.v1.md §2.1：completed → pending 允许用户重新开始，必须清空 completedAt。
            if (task.State == DownloadState.Complete)
            {
                task.CompletedAt = null;
            }

            if (checksum is not null)
            {
                task.Checksum = string.IsNullOrWhiteSpace(checksum) ? null : checksum.Trim();
            }

            _checksumFailed.Remove(id);
            _retryTokens.Remove(id, out retry);
            task.State = DownloadState.Queued;
            task.WasActive = false;
            task.Error = null;
            task.RetryCount = 0;
            _dirty = true;
        }

        retry?.Cancel();
        RaiseChanged();
        Schedule();
    }
    public void Remove(Guid id)
    {
        CancellationTokenSource? cts = null;
        CancellationTokenSource? retry = null;
        string? gid = null;
        lock (_gate)
        {
            if (!_tasks.Remove(id, out var task))
            {
                return;
            }

            // removed 为吸收态：此后任何引擎回调都不得改写该任务。
            task.State = DownloadState.Removed;
            task.WasActive = false;
            _checksumFailed.Remove(id);
            _removed.Add(id);
            _lastBytes.Remove(id);
            _retryTokens.Remove(id, out retry);
            if (_running.Remove(id, out cts))
            {
                cts.Cancel();
            }

            gid = task.EngineGid;
            task.EngineGid = null;
            _dirty = true;
        }

        cts?.Cancel();
        retry?.Cancel();
        if (!string.IsNullOrWhiteSpace(gid))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_aria2Bootstrap.Client is { } client)
                    {
                        await client.RemoveAsync(gid).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // aria2 已停止。
                }
            });
        }

        SaveNow();
        RaiseChanged();
        Schedule();
    }
    public void PauseAll()
    {
        List<CancellationTokenSource> toCancel = new();
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                if (task.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Error)
                {
                    task.State = DownloadState.Stopped;
                    task.WasActive = false;
                    task.Speed = 0;
                    _dirty = true;
                }

                if (_running.TryGetValue(task.Id, out var cts))
                {
                    toCancel.Add(cts);
                }

                if (_retryTokens.Remove(task.Id, out var retry))
                {
                    toCancel.Add(retry);
                }
            }
        }

        foreach (var cts in toCancel)
        {
            cts.Cancel();
        }

        RaiseChanged();
        SaveSoon();
    }
    public void ResumeAll()
    {
        List<CancellationTokenSource> retries = new();
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                if (task.State is DownloadState.Stopped or DownloadState.Error)
                {
                    task.State = DownloadState.Queued;
                    task.WasActive = false;
                    task.Error = null;
                    task.RetryCount = 0;
                    _checksumFailed.Remove(task.Id);
                    _dirty = true;
                    if (_retryTokens.Remove(task.Id, out var retry))
                    {
                        retries.Add(retry);
                    }
                }
            }
        }

        foreach (var retry in retries)
        {
            retry.Cancel();
        }

        RaiseChanged();
        Schedule();
    }
    public int RemoveCompleted()
    {
        List<Guid> completed;
        lock (_gate)
        {
            completed = _tasks.Values
                .Where(t => t.State == DownloadState.Complete)
                .Select(t => t.Id)
                .ToList();
        }

        foreach (var id in completed)
        {
            Remove(id);
        }

        return completed.Count;
    }
    public void SetPriority(Guid id, int priority)
    {
        lock (_gate)
        {
            if (_tasks.TryGetValue(id, out var task))
            {
                task.Priority = priority;
                _dirty = true;
            }
        }

        RaiseChanged();
        SaveSoon();
        Schedule();
    }

    // ------------------------------------------------------------------
    // A16：移动/重命名（MDM Ctrl+M 口径）。下载中的任务拒绝；
    // 文件/目录已落盘时连 sidecar（.siphon-meta / .siphon-resume.json）一起迁移。
    // 返回 null 表示成功，否则为可直接展示的错误文案。
    // ------------------------------------------------------------------

    /// <summary>A16：把任务移动到新目录；未开始（无文件）的任务只改 Destination。</summary>
    public string? MoveTask(Guid id, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return L10n.T("目标目录为空");
        }

        string source;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task))
            {
                return L10n.T("任务不存在");
            }

            if (task.State is DownloadState.Downloading or DownloadState.Queued)
            {
                return L10n.T("任务正在下载，先停止再移动");
            }

            source = task.Destination;
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            return L10n.T("任务还没有目标路径");
        }

        var name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (name.Length == 0)
        {
            return L10n.T("任务目标路径无效：{0}", source);
        }

        string target;
        try
        {
            directory = Path.GetFullPath(directory);
            Directory.CreateDirectory(directory);
            target = File.Exists(source)
                ? TaskNaming.UniquePath(directory, name)
                : UniqueDirectoryPath(directory, name);
        }
        catch (Exception ex)
        {
            return L10n.T("目标目录无效：{0}", ex.Message);
        }

        if (string.Equals(Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            if (File.Exists(source))
            {
                File.Move(source, target);
            }
            else if (Directory.Exists(source))
            {
                Directory.Move(source, target);
            }

            MoveSidecars(source, target);

            lock (_gate)
            {
                if (_tasks.TryGetValue(id, out var task))
                {
                    task.Destination = target;
                    _dirty = true;
                }
            }

            RaiseChanged();
            SaveSoon();
            SiphonLog.Info(L10n.T("已移动：{0} → {1}", name, directory));
            return null;
        }
        catch (Exception ex)
        {
            return L10n.T("移动失败：{0}", ex.Message);
        }
    }

    /// <summary>A16：重命名任务文件（同名已存在时拒绝，不做自动编号）。</summary>
    public string? RenameTask(Guid id, string newName)
    {
        newName = (newName ?? "").Trim();
        if (newName.Length == 0)
        {
            return L10n.T("文件名不能为空");
        }

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return L10n.T("文件名包含非法字符");
        }

        string source;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var task))
            {
                return L10n.T("任务不存在");
            }

            if (task.State is DownloadState.Downloading or DownloadState.Queued)
            {
                return L10n.T("任务正在下载，先停止再重命名");
            }

            source = task.Destination;
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            return L10n.T("任务还没有目标路径");
        }

        var directory = Path.GetDirectoryName(source);
        if (string.IsNullOrEmpty(directory))
        {
            return L10n.T("任务目标路径无效：{0}", source);
        }

        var target = Path.Combine(directory, newName);
        if (string.Equals(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate)
            {
                if (_tasks.TryGetValue(id, out var task))
                {
                    task.Name = newName;
                    _dirty = true;
                }
            }

            RaiseChanged();
            SaveSoon();
            return null;
        }

        if (File.Exists(target) || Directory.Exists(target))
        {
            return L10n.T("同名文件已存在：{0}", newName);
        }

        try
        {
            if (File.Exists(source))
            {
                File.Move(source, target);
            }
            else if (Directory.Exists(source))
            {
                Directory.Move(source, target);
            }

            MoveSidecars(source, target);

            lock (_gate)
            {
                if (_tasks.TryGetValue(id, out var task))
                {
                    task.Name = newName;
                    task.Destination = target;
                    _dirty = true;
                }
            }

            RaiseChanged();
            SaveSoon();
            SiphonLog.Info(L10n.T("已重命名：{0} → {1}", Path.GetFileName(source), newName));
            return null;
        }
        catch (Exception ex)
        {
            return L10n.T("重命名失败：{0}", ex.Message);
        }
    }

    /// <summary>A16：sidecar（F3 元数据 + 续传状态）跟着目标文件一起改名/移动。</summary>
    private static void MoveSidecars(string from, string to)
    {
        foreach (var suffix in (ReadOnlySpan<string>)[SidecarContract.Suffix, ResumeStateStore.Suffix])
        {
            var fromPath = from + suffix;
            if (!File.Exists(fromPath))
            {
                continue;
            }

            try
            {
                File.Move(fromPath, to + suffix, overwrite: false);
            }
            catch
            {
                // sidecar 迁移失败不影响主文件移动。
            }
        }
    }

    // ------------------------------------------------------------------
    // E21：刷新下载地址（MDM download.rs refresh_target 口径：签名 CDN 链接过期后
    // 重新问原始地址，拿到同一文件的新链接再继续）。
    // ------------------------------------------------------------------

    /// <summary>
    /// E21：任务地址失效后重新解析。优先用站点适配器重解析 Origin；
    /// 否则抓取 Origin 页面按任务名找新直链。成功后更新 Source/Mirrors，
    /// 任务若处于停止/出错状态则按新地址自动恢复。返回 null 表示成功。
    /// </summary>
    public async Task<string?> RefreshDownloadAddressAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DownloadTask? task;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out task))
            {
                return L10n.T("任务不存在");
            }
        }

        var origin = task.Origin;
        if (string.IsNullOrWhiteSpace(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
        {
            return L10n.T("任务没有原始页面地址，无法刷新");
        }

        string? refreshed = null;
        IReadOnlyList<string> mirrors = Array.Empty<string>();
        try
        {
            if (SiteLinkResolver.TryGetSite(originUri, out _))
            {
                (refreshed, mirrors, _) = await SiteLinkResolver
                    .ResolveAsync(origin, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var html = await FetchPageTextAsync(origin, cancellationToken).ConfigureAwait(false);
                var links = HtmlLinkExtractor.Extract(html, origin);
                var stem = Path.GetFileNameWithoutExtension(task.Name);
                refreshed = links.FirstOrDefault(link =>
                    TaskNaming.DetectProtocol(link) is "http" or "https" &&
                    (link.Contains(stem, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Path.GetFileName(new Uri(link).AbsolutePath), task.Name,
                         StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return L10n.T("刷新失败：{0}", ex.Message);
        }

        if (string.IsNullOrWhiteSpace(refreshed) ||
            string.Equals(refreshed, task.Source, StringComparison.Ordinal))
        {
            return L10n.T("原始地址上没有找到与「{0}」匹配的新链接", task.Name);
        }

        // G2 运行中 relink：正在排队/下载的任务换源前必须先验证新地址——
        // 探测 Range 与总长，总长不一致直接拒绝，防止把错字节续进半成品。
        if (task.State is DownloadState.Downloading or DownloadState.Queued)
        {
            try
            {
                var (_, total) = await new SegmentHttpEngine()
                    .ProbeAsync(refreshed, task.Headers, cancellationToken).ConfigureAwait(false);
                if (task.Total > 0 && total > 0 && total != task.Total)
                {
                    return L10n.T("新地址文件大小与任务不一致（{0} ≠ {1}），已拒绝热切换", total, task.Total);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return L10n.T("新地址探测失败：{0}", ex.Message);
            }
        }

        lock (_gate)
        {
            task.Source = refreshed;
            foreach (var mirror in mirrors)
            {
                if (!task.Mirrors.Contains(mirror, StringComparer.OrdinalIgnoreCase))
                {
                    task.Mirrors.Add(mirror);
                }
            }

            _dirty = true;
        }

        RaiseChanged();
        SaveSoon();
        SiphonLog.Info(L10n.T("已刷新下载地址：{0}", task.Name));

        if (task.State is DownloadState.Downloading)
        {
            // G2：分段引擎在下一次分段边界自动换新地址（引擎每次请求重新取址），
            // 进度无损；单流引擎持有旧连接，暂停→恢复一次立即生效（.siphon-part 续传）。
            var engineName = _router.Resolve(task, task.PreferredEngine).Name;
            if (!string.Equals(engineName, "segment-http", StringComparison.Ordinal))
            {
                Pause(id);
                Resume(id);
            }
        }

        if (task.State is DownloadState.Stopped or DownloadState.Error)
        {
            try
            {
                Resume(id);
            }
            catch
            {
                // 恢复失败不掩盖刷新成功；用户可手动继续。
            }
        }

        return null;
    }

    private static async Task<string> FetchPageTextAsync(string url, CancellationToken cancellationToken)
    {
        using var client = OutboundBinding.CreateClient() ?? new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Siphon/");
        return await client.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
    }
    private void TryAutoCategorize(DownloadTask task)
    {
        try
        {
            var category = TaskNaming.CategoryKey(task.Name, task.Category);
            var folder = category switch
            {
                "compressed" => "Compressed",
                "documents" => "Documents",
                "music" => "Music",
                "programs" => "Programs",
                "video" => "Video",
                "torrents" => "Torrents",
                _ => "General"
            };

            var targetDirectory = Path.Combine(Config.DownloadDirectory, folder);
            if (task.Destination.StartsWith(
                    targetDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.CreateDirectory(targetDirectory);

            if (File.Exists(task.Destination))
            {
                var target = TaskNaming.UniquePath(targetDirectory, Path.GetFileName(task.Destination));
                File.Move(task.Destination, target);
                lock (_gate)
                {
                    task.Destination = target;
                    task.Category = category;
                    _dirty = true;
                }

                SiphonLog.Info(L10n.T("自动归档：{0} → {1}", Path.GetFileName(target), folder));
            }
            else if (Directory.Exists(task.Destination))
            {
                var name = Path.GetFileName(task.Destination.TrimEnd(Path.DirectorySeparatorChar));
                var target = UniqueDirectoryPath(targetDirectory, name);
                Directory.Move(task.Destination, target);
                lock (_gate)
                {
                    task.Destination = target;
                    task.Category = category;
                    _dirty = true;
                }

                SiphonLog.Info(L10n.T("自动归档目录：{0} → {1}", name, folder));
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("自动归档失败"), ex);
        }
    }
    private static string UniqueDirectoryPath(string parent, string name)
    {
        var candidate = Path.Combine(parent, name);
        if (!Directory.Exists(candidate))
        {
            return candidate;
        }

        for (var index = 1; index < 10000; index++)
        {
            var next = Path.Combine(parent, $"{name} ({index})");
            if (!Directory.Exists(next))
            {
                return next;
            }
        }

        return Path.Combine(parent, $"{name}-{Guid.NewGuid():N}");
    }
    /// <summary>G09：按站点适配器解析直链；结果写回任务，其余候选进 Mirrors。</summary>
    /// <summary>E16：开启后新建任务默认带系统默认浏览器的 User-Agent（任务已显式带 UA 时不覆盖）。</summary>
    private void ApplyDefaultUserAgent(DownloadTask task)
    {
        if (!Config.DefaultBrowserUserAgent ||
            task.Headers.Keys.Any(key => string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var ua = OperatingSystem.IsWindows() ? BrowserUserAgent.Detect().Ua : "";
        if (!string.IsNullOrWhiteSpace(ua))
        {
            task.Headers["User-Agent"] = ua;
        }
    }
    /// <summary>D7：为任务来源主机附加站点登录的 HTTP Basic 预认证头（已有 Authorization 时不覆盖）。</summary>
    private static void ApplySiteLogin(DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(task.Source) ||
            !Uri.TryCreate(task.Source, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return;
        }

        if (task.Headers.Keys.Any(key => string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (SiteLogins.TryGetAuthorization(uri.Host, out var authorization) &&
            !string.IsNullOrWhiteSpace(authorization))
        {
            task.Headers["Authorization"] = authorization;
        }
    }
    /// <summary>HLS/DASH 的默认输出扩展名不是播放列表本身，而是拼接后的媒体文件。</summary>
    private static string InferTaskName(string source, string protocol)
    {
        var inferred = TaskNaming.InferName(source);
        if (protocol == "ed2k" && Ed2kUri.TryParse(source, out var link) &&
            !string.IsNullOrWhiteSpace(link.Name))
        {
            inferred = link.Name;
        }

        return protocol switch
        {
            "hls" when inferred.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                => Path.ChangeExtension(inferred, ".ts"),
            "dash" when inferred.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)
                => Path.ChangeExtension(inferred, ".mp4"),
            _ => inferred
        };
    }
    /// <summary>把 alts 等未知策略收敛到 P0 支持的 rename / overwrite / skip。</summary>
    private static string NormalizeConflictPolicy(string? policy) => policy?.Trim().ToLowerInvariant() switch
    {
        "overwrite" => "overwrite",
        "skip" => "skip",
        "ask" => "ask",
        _ => "rename"
    };
    private static string ResolveDestination(string directory, string name, string policy)
    {
        Directory.CreateDirectory(directory);
        var candidate = Path.Combine(directory, name);

        // ask 没有交互 UI，按 rename 处理，但不会静默覆盖用户文件。
        if (policy == "overwrite")
        {
            return candidate;
        }

        if (policy == "skip")
        {
            if (File.Exists(candidate) ||
                File.Exists(candidate + NativeHttpEngine.PartSuffix) ||
                Directory.Exists(candidate))
            {
                throw new InvalidOperationException(L10n.T("目标已存在，已按冲突策略跳过：{0}", candidate));
            }

            return candidate;
        }

        return TaskNaming.UniquePath(directory, name);
    }
    private string? ExpandDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var expanded = Environment.ExpandEnvironmentVariables(directory.Trim());
        try
        {
            return SiphonPaths.NormalizePath(expanded, Config.DownloadDirectory);
        }
        catch
        {
            return Config.DownloadDirectory;
        }
    }
    /// <summary>C1：删除自定义分类时把归属该分类的任务迁回通用分类（磁盘文件不动）。</summary>
    public int MigrateCategory(string oldCategory, string? newCategory = null)
    {
        var target = string.IsNullOrWhiteSpace(newCategory) ? null : newCategory.Trim();
        var migrated = 0;
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                if (string.Equals(task.Category, oldCategory, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(task.Category, "custom:" + oldCategory, StringComparison.OrdinalIgnoreCase))
                {
                    task.Category = target;
                    migrated++;
                }
            }

            if (migrated > 0)
            {
                _dirty = true;
            }
        }

        if (migrated > 0)
        {
            SaveNow();
            RaiseChanged();
        }

        return migrated;
    }

    /// <summary>C2：设置或清除分类独立保存目录（仅影响之后新建的任务）。</summary>
    public void SetCategoryDirectory(string category, string? directory)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(directory))
        {
            Config.CategoryDirectories.Remove(category.Trim());
        }
        else
        {
            Config.CategoryDirectories[category.Trim()] = directory.Trim();
        }

        Config.Save();
    }

    private static string SanitizeText(string value)
        => new(value.Where(ch => ch >= 0x20 || ch == '\t').ToArray());
}
