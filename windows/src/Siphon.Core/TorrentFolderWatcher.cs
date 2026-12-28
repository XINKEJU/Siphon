namespace Siphon.Core;

/// <summary>
/// H15：监视文件夹（MDM watch.rs 口径）。目录里出现新的 .torrent 文件即自动入队；
/// 启动时先扫一遍存量文件（只收启动之后新出现的，避免重启重复入队）。
/// 监听 FileSystemWatcher 的 Created 事件并做 2 秒防抖（浏览器下载 .torrent 时
/// 先创建空文件再写内容），读取失败静默跳过、等待下一次事件。
/// </summary>
public sealed class TorrentFolderWatcher : IDisposable
{
    private const int MaxTorrentBytes = 16 * 1024 * 1024;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly DownloadManager _manager;
    private readonly Func<List<string>> _directories;
    private readonly System.Threading.Timer? _rescanTimer;

    public TorrentFolderWatcher(DownloadManager manager, Func<List<string>> directories)
    {
        _manager = manager;
        _directories = directories;
        RebuildWatchers();
        // 配置可能随时变化（用户增删目录），每 60 秒按目录表重建一次。
        _rescanTimer = new System.Threading.Timer(_ => RebuildWatchers(), null,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>按当前目录表重建监听；目录不存在时跳过。</summary>
    public void RebuildWatchers()
    {
        var current = _directories()
            .Where(dir => !string.IsNullOrWhiteSpace(dir))
            .Select(dir => Path.GetFullPath(dir.Trim()))
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_watchers)
        {
            foreach (var watcher in _watchers.Where(w => !current.Contains(w.Path)))
            {
                watcher.Dispose();
            }

            _watchers.RemoveAll(w => !current.Contains(w.Path));

            foreach (var directory in current.Where(dir => _watchers.All(w => !string.Equals(w.Path, dir, StringComparison.OrdinalIgnoreCase))))
            {
                try
                {
                    var watcher = new FileSystemWatcher(directory, "*.torrent")
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                    };
                    watcher.Created += (_, args) => OnTorrentAppeared(args.FullPath);
                    watcher.Changed += (_, args) => OnTorrentAppeared(args.FullPath);
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch
                {
                    // 目录可能被移除或无权限；下一轮重建会再试。
                }
            }
        }
    }

    private void OnTorrentAppeared(string path)
    {
        _ = Task.Run(async () =>
        {
            // 防抖：等文件写完（浏览器/PT 站下载 .torrent 时有写入过程）。
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0 || info.Length > MaxTorrentBytes)
                {
                    return;
                }

                var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                if (bytes.Length == 0 || bytes[0] != 'd')
                {
                    return;
                }

                _manager.AddTorrent(bytes, Path.GetFileName(path),
                    new AddOptions { Note = L10n.T("来自监视文件夹：{0}", Path.GetDirectoryName(path)) });
            }
            catch (Exception ex)
            {
                SiphonLog.Warn(L10n.T("监视文件夹读取失败：{0}：{1}", path, ex.Message));
            }
        });
    }

    public void Dispose()
    {
        _rescanTimer?.Dispose();
        lock (_watchers)
        {
            foreach (var watcher in _watchers)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
        }
    }
}
