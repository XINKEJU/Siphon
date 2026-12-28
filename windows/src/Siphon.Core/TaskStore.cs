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
                System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] tasks.json 损坏，已回滚到 tasks.json.bak"));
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
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 回滚 .bak 失败：{0}", ex.Message));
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

            var records = Json.FromJson<List<TaskRecord>>(text) ?? new List<TaskRecord>();
            var tasks = new List<DownloadTask>();
            foreach (var record in records)
            {
                // removed 是吸收态：界面层不展示已移除任务，重启也不得把它们复活为 stopped。
                if (TaskStateContract.FromPersisted(record.State) == DownloadState.Removed)
                {
                    continue;
                }

                var task = record.ToTask();
                task.Headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(task.Name))
                {
                    task.Name = TaskNaming.InferName(task.Source);
                }

                // 崩溃恢复：wasActive=true（应用退出打断）恢复入队；false（用户主动暂停）保持停止。
                // 见 shared/contracts/state-machine.v1.md §3。
                if (task.State == DownloadState.Downloading)
                {
                    task.State = task.WasActive ? DownloadState.Queued : DownloadState.Stopped;
                    task.Speed = 0;
                    task.WasActive = false;
                }
                else
                {
                    task.WasActive = false;
                }

                tasks.Add(task);
            }

            return tasks;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 读取 {0} 失败：{1}", path, ex.Message));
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
                var snapshot = tasks.Select(TaskRecord.FromTask).ToList();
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
                System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] tasks.json 写入失败：{0}", ex.Message));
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