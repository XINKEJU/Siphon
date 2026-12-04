using System.Text;

namespace Siphon.Core;

/// <summary>
/// tasks.json 的原子读写。先写 .tmp 再整体替换，并保留上一版 .bak；
/// 主文件损坏或缺失时自动回滚到 .bak，损坏文件另存 .bad 以便排查。
/// </summary>
public sealed class TaskStore
{
    private readonly object _gate = new();

    public string FilePath { get; }

    public string BackupPath => FilePath + ".bak";

    public TaskStore(string? filePath = null)
    {
        FilePath = filePath ?? SiphonPaths.TasksFile;
    }

    public List<DownloadTask> Load()
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath))
            {
                var fromBackup = TryLoadFile(BackupPath);
                if (fromBackup is not null)
                {
                    TryRestoreBackupToMain();
                    return fromBackup;
                }

                return new List<DownloadTask>();
            }

            var loaded = TryLoadFile(FilePath);
            if (loaded is not null)
            {
                return loaded;
            }

            TryBackupBrokenFile();

            var fallback = TryLoadFile(BackupPath);
            if (fallback is not null)
            {
                TryRestoreBackupToMain();
                System.Diagnostics.Debug.WriteLine("[Siphon] tasks.json 损坏，已回滚到 tasks.json.bak");
                return fallback;
            }

            return new List<DownloadTask>();
        }
    }

    private void TryRestoreBackupToMain()
    {
        try
        {
            // 让主文件立即恢复为 .bak 的内容，避免下次 Save 时把损坏文件写进 .bak。
            File.Copy(BackupPath, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Siphon] 回滚 .bak 失败：{ex.Message}");
        }
    }

    private static List<DownloadTask>? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
            {
                return new List<DownloadTask>();
            }

            var tasks = Json.FromJson<List<DownloadTask>>(text) ?? new List<DownloadTask>();
            foreach (var task in tasks)
            {
                task.Headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(task.Name))
                {
                    task.Name = TaskNaming.InferName(task.Source);
                }

                if (string.IsNullOrWhiteSpace(task.ConflictPolicy))
                {
                    task.ConflictPolicy = "rename";
                }

                // 上次退出时仍在下载的任务不可能还活着，统一落到“已停止”。
                if (task.State == DownloadState.Downloading)
                {
                    task.State = DownloadState.Stopped;
                    task.Speed = 0;
                }
            }

            return tasks;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Siphon] 读取 {path} 失败：{ex.Message}");
            return null;
        }
    }

    public void Save(IEnumerable<DownloadTask> tasks)
    {
        lock (_gate)
        {
            try
            {
                SiphonPaths.EnsureCreated();
                var snapshot = tasks.Select(t => t.Clone()).ToList();
                var payload = Json.ToJson(snapshot, indented: true);
                var temp = FilePath + ".tmp";
                File.WriteAllText(temp, payload, new UTF8Encoding(false));

                if (File.Exists(FilePath))
                {
                    try
                    {
                        // 第三参数让旧版本自动落到 .bak。
                        File.Replace(temp, FilePath, BackupPath);
                        return;
                    }
                    catch (PlatformNotSupportedException)
                    {
                        // 某些网络盘不支持 File.Replace，回退到 Move。
                    }
                    catch (IOException)
                    {
                        // 目标被短暂占用时回退到 Move。
                    }

                    try
                    {
                        File.Copy(FilePath, BackupPath, overwrite: true);
                    }
                    catch
                    {
                        // 备份失败不影响本次写入。
                    }
                }

                File.Move(temp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Siphon] tasks.json 写入失败：{ex.Message}");
            }
        }
    }

    private void TryBackupBrokenFile()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var backup = FilePath + $".bad-{DateTime.Now:yyyyMMdd-HHmmss}";
                File.Copy(FilePath, backup, overwrite: true);
            }
        }
        catch
        {
            // 备份失败不影响恢复流程。
        }
    }
}