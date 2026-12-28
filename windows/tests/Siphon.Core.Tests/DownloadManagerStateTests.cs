using System.Text;

namespace Siphon.Core.Tests;

/// <summary>
/// P0 第二层·任务状态机：真实 DownloadManager 的五态转换（queued/stopped 等用户可见态），
/// 生命周期动作（Add/Pause/Resume/Remove/PauseAll/ResumeAll/SetPriority）与持久化往返。
/// 队列保持停止（QueueRunning=false）保证确定性：不会有引擎启动、不碰网络。
/// </summary>
public class DownloadManagerStateTests
{
    private static (DownloadManager Manager, SiphonConfig Config, string Root) CreateManager()
    {
        var root = Path.Combine(Path.GetTempPath(), "siphon-state-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new SiphonConfig
        {
            QueueRunning = false,
            GlobalConcurrent = 2,
            NotificationsEnabled = false,
            DownloadDirectory = Path.Combine(root, "downloads")
        };
        var manager = new DownloadManager(config, new TaskStore(Path.Combine(root, "tasks.json")));
        return (manager, config, root);
    }

    private static void WithManager(Action<DownloadManager, SiphonConfig> body)
    {
        var (manager, config, _) = CreateManager();
        try
        {
            body(manager, config);
        }
        finally
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static string TempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "siphon-state-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    // ---- Add：入队 ----

    [Fact]
    public void Add_CreatesQueuedTaskWithInferredName()
    {
        WithManager((manager, config) =>
        {
            var task = manager.Add("https://example.com/files/setup.exe");
            Assert.Equal(DownloadState.Queued, task.State);
            Assert.Equal("https", task.Protocol);
            Assert.Equal("setup.exe", task.Name);
            Assert.StartsWith(config.DownloadDirectory, task.Destination);
            var snapshot = manager.GetSnapshot();
            Assert.Single(snapshot);
            Assert.Equal(task.Id, snapshot[0].Id);
        });
    }

    [Fact]
    public void Add_BlankUrlThrows()
    {
        WithManager((manager, _) =>
        {
            Assert.Throws<ArgumentException>(() => manager.Add(""));
            Assert.Throws<ArgumentException>(() => manager.Add("   "));
        });
    }

    [Fact]
    public void Add_ThunderLinkUnwrapsRealUrlAndName()
    {
        var payload = "AAhttps://example.com/movie.mkvZZ";
        var thunder = "thunder://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        WithManager((manager, _) =>
        {
            var task = manager.Add(thunder);
            Assert.Equal("https://example.com/movie.mkv", task.Source);
            Assert.Equal("https", task.Protocol);
            Assert.Equal("movie.mkv", task.Name);
        });
    }

    [Fact]
    public void Add_QueueNameIsPreserved()
    {
        WithManager((manager, _) =>
        {
            var task = manager.Add("https://example.com/a.zip", new AddOptions { Queue = "BT" });
            Assert.Equal("BT", task.Queue);
        });
    }

    // ---- Pause / Resume：五态里的 stopped ----

    [Fact]
    public void Pause_QueuedBecomesStopped()
    {
        WithManager((manager, _) =>
        {
            var task = manager.Add("https://example.com/a.zip");
            manager.Pause(task.Id);
            Assert.Equal(DownloadState.Stopped, manager.Find(task.Id)!.State);
        });
    }

    [Fact]
    public void Pause_AlreadyStoppedStaysStopped()
    {
        WithManager((manager, _) =>
        {
            var task = manager.Add("https://example.com/a.zip");
            manager.Pause(task.Id);
            manager.Pause(task.Id); // 幂等，不抛错不改态
            Assert.Equal(DownloadState.Stopped, manager.Find(task.Id)!.State);
        });
    }

    [Fact]
    public void Pause_UnknownIdDoesNotThrow()
    {
        WithManager((manager, _) => manager.Pause(Guid.NewGuid()));
    }

    [Fact]
    public void Resume_StoppedReturnsToQueued()
    {
        WithManager((manager, _) =>
        {
            var task = manager.Add("https://example.com/a.zip");
            manager.Pause(task.Id);
            manager.Resume(task.Id);
            // QueueRunning=false：回到 queued 等待调度，不会被拉起成 downloading。
            Assert.Equal(DownloadState.Queued, manager.Find(task.Id)!.State);
            Assert.Null(manager.Find(task.Id)!.Error);
        });
    }

    // ---- PauseAll / ResumeAll：批量转换 ----

    [Fact]
    public void PauseAll_ThenResumeAll_TransitionsAllTasks()
    {
        WithManager((manager, _) =>
        {
            var a = manager.Add("https://example.com/a.zip");
            var b = manager.Add("https://example.com/b.zip");
            manager.PauseAll();
            Assert.Equal(DownloadState.Stopped, manager.Find(a.Id)!.State);
            Assert.Equal(DownloadState.Stopped, manager.Find(b.Id)!.State);
            manager.ResumeAll();
            Assert.Equal(DownloadState.Queued, manager.Find(a.Id)!.State);
            Assert.Equal(DownloadState.Queued, manager.Find(b.Id)!.State);
        });
    }

    // ---- Remove ----

    [Fact]
    public void Remove_DeletesTaskFromSnapshot()
    {
        WithManager((manager, _) =>
        {
            var task = manager.Add("https://example.com/a.zip");
            manager.Remove(task.Id);
            Assert.Null(manager.Find(task.Id));
            Assert.Empty(manager.GetSnapshot());
        });
    }

    [Fact]
    public void Remove_UnknownIdDoesNotThrow()
    {
        WithManager((manager, _) => manager.Remove(Guid.NewGuid()));
    }

    // ---- GetTotals：调度器视角的总量 ----

    [Fact]
    public void GetTotals_CountsWaitingTasks()
    {
        WithManager((manager, _) =>
        {
            manager.Add("https://example.com/a.zip");
            manager.Add("https://example.com/b.zip");
            var totals = manager.GetTotals();
            Assert.Equal(0, totals.Downloading);
            Assert.Equal(0, totals.TotalSpeed);
            // waiting = queued + stopped：paused 之后仍是等待态。
            Assert.Equal(2, totals.Waiting);
            manager.PauseAll();
            Assert.Equal(0, manager.GetTotals().Downloading);
            Assert.Equal(2, manager.GetTotals().Waiting);
        });
    }

    // ---- SetPriority / 快照 ----

    [Fact]
    public void SetPriority_UpdatesTask()
    {
        WithManager((manager, _) =>
        {
            var task = manager.Add("https://example.com/a.zip");
            manager.SetPriority(task.Id, 5);
            Assert.Equal(5, manager.Find(task.Id)!.Priority);
        });
    }

    [Fact]
    public void Snapshot_IsSortedByCreatedAt()
    {
        WithManager((manager, _) =>
        {
            var first = manager.Add("https://example.com/1.zip");
            Thread.Sleep(20);
            var second = manager.Add("https://example.com/2.zip");
            var snapshot = manager.GetSnapshot();
            Assert.Equal(2, snapshot.Count);
            Assert.Equal(first.Id, snapshot[0].Id);
            Assert.Equal(second.Id, snapshot[1].Id);
        });
    }

    [Fact]
    public void Find_ReturnsIndependentClone()
    {
        WithManager((manager, _) =>
        {
            var task = manager.Add("https://example.com/a.zip");
            var found = manager.Find(task.Id)!;
            found.Name = "tampered";
            Assert.Equal("a.zip", manager.Find(task.Id)!.Name);
        });
    }

    // ---- 持久化：TaskStore 往返 ----

    [Fact]
    public void TaskStore_RoundTripPreservesTasksAndStates()
    {
        var root = TempRoot();
        var path = Path.Combine(root, "tasks.json");
        var config = new SiphonConfig
        {
            QueueRunning = false,
            NotificationsEnabled = false,
            DownloadDirectory = Path.Combine(root, "downloads")
        };
        var manager = new DownloadManager(config, new TaskStore(path));
        try
        {
            manager.Add("https://example.com/a.zip");
            var b = manager.Add("https://example.com/b.zip");
            manager.Pause(b.Id);
        }
        finally
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // 另一个 TaskStore 从磁盘读回：状态与字段都保得住。
        var loaded = new TaskStore(path).Load();
        Assert.Equal(2, loaded.Count);
        var restoredA = loaded.Single(t => t.Source.Contains("a.zip"));
        var restoredB = loaded.Single(t => t.Source.Contains("b.zip"));
        Assert.Equal(DownloadState.Queued, restoredA.State);
        Assert.Equal(DownloadState.Stopped, restoredB.State);
    }

    [Fact]
    public void TaskStore_EmptyFileLoadsWithoutThrow()
    {
        var root = TempRoot();
        var path = Path.Combine(root, "tasks.json");
        Assert.Empty(new TaskStore(path).Load());
    }

    // ---- 队列策略（不落真实配置：Config 是测试内新建的实例）----

    [Fact]
    public void SetQueuePolicy_RegistersAndClears()
    {
        WithManager((manager, config) =>
        {
            Assert.True(manager.SetQueuePolicy("BT", new QueuePolicy { Mode = "sequential", HourlyQuota = "512mb" }));
            Assert.True(config.QueuePolicies.ContainsKey("BT"));
            Assert.True(manager.ClearQueuePolicy("BT"));
            Assert.False(config.QueuePolicies.ContainsKey("BT"));
        });
    }

    [Fact]
    public void SetQueueParent_ThenTreeReflectsHierarchy()
    {
        WithManager((manager, config) =>
        {
            manager.Add("https://example.com/a.zip", new AddOptions { Queue = "电影" });
            Assert.True(manager.SetQueueParent("电影", "BT"));
            var tree = manager.GetQueueTree();
            // 父在子前。
            var bt = tree.First(x => x.Name == "BT");
            var movie = tree.First(x => x.Name == "电影");
            Assert.True(bt.Depth == 0 && movie.Depth == 1);
            Assert.True(tree.ToList().FindIndex(x => x.Name == "BT") <
                        tree.ToList().FindIndex(x => x.Name == "电影"));
        });
    }

    [Fact]
    public void SetQueueParent_SelfReferenceBecomesRoot()
    {
        WithManager((manager, config) =>
        {
            manager.SetQueueParent("BT", "BT");
            Assert.Null(QueueTree.ParentOf(config, "BT"));
        });
    }
}
