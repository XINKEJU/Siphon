using System.Text;

namespace Siphon.Core;

/// <summary>
/// tasks.json 的原子读写。进程可能在任意时刻退出，所以先写 .tmp 再整体替换，
/// 并在文件损坏时保留一份 .bad 备份后从空列表开始。
/// </summary>
public sealed class TaskStore
{
    private readonly object _gate = new();

    public string FilePath { get; }

    public TaskStore(string? filePath = null)
    {
        FilePath = filePath ?? SiphonPaths.TasksFile;
    }

    public List<DownloadTask> Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new List<DownloadTask>();
                }

                var text = File.ReadAllText(FilePath, Encoding.UTF8);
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
                TryBackupBrokenFile();
                System.Diagnostics.Debug.WriteLine($"[Siphon] tasks.json 读取失败：{ex.Message}");
                return new List<DownloadTask>();
            }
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
                        File.Replace(temp, FilePath, null);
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