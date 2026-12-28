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
        var policy = NormalizeConflictPolicy(Config.ConflictPolicy);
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
                .ToList()
        };

        // E16 / D7：新建任务补默认浏览器 UA 与站点登录预认证头。
        ApplyDefaultUserAgent(task);
        ApplySiteLogin(task);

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
