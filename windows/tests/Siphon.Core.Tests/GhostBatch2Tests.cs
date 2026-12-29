using System.Text;

namespace Siphon.Core.Tests;

/// <summary>
/// G7–G13 纯逻辑测试：B 站弹幕/分 P、名称冲突队列、站点解析包、bootstrap 清单。
/// </summary>
public static class GhostBatch2Tests
{
    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80)
        {
            bytes.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }

    private static byte[] FieldVarint(int field, ulong value)
        => Varint((ulong)(field << 3)).Concat(Varint(value)).ToArray();

    private static byte[] FieldBytes(int field, byte[] payload)
        => Varint((ulong)(field << 3 | 2)).Concat(Varint((ulong)payload.Length)).Concat(payload).ToArray();

    [Fact]
    public static void Bili_UrlAndBvidHelpers()
    {
        Assert.Equal("BV1xx411c7mD", BilibiliDeepPack.TryParseBvid("https://www.bilibili.com/video/BV1xx411c7mD?p=2"));
        Assert.Equal("", BilibiliDeepPack.TryParseBvid("https://example.com/a.zip") ?? "");
        Assert.True(BilibiliDeepPack.IsBilibili("https://m.bilibili.com/video/BV1xx411c7mD"));
        Assert.False(BilibiliDeepPack.IsBilibili("https://bilibili.com.evil.example.com/x"));
        Assert.Equal("https://www.bilibili.com/video/BV1xx411c7mD?p=3",
            BilibiliDeepPack.BuildPageUrl("BV1xx411c7mD", 3));
        Assert.Equal("https://api.bilibili.com/x/v1/dm/list.so?oid=12345",
            BilibiliDeepPack.BuildDanmakuUrl(12345));
    }

    [Fact]
    public static void Bili_ParseViewPages()
    {
        const string json = """
            {"code":0,"data":{"title":"测试合集","pages":[
              {"page":1,"cid":111,"part":"第一话","duration":120},
              {"page":2,"cid":222,"part":"第二话","duration":180}]}}
            """;
        var (title, pages) = BilibiliDeepPack.ParseView(json);
        Assert.Equal("测试合集", title);
        Assert.Equal(2, pages.Count);
        Assert.Equal(222L, pages[1].Cid);
        Assert.Equal("https://www.bilibili.com/video/BV1xx411c7mD?p=2", pages[1].Url("BV1xx411c7mD"));
    }

    [Fact]
    public static void Bili_ParseDanmakuProtobufAndAss()
    {
        var elem = FieldVarint(1, 12345)
            .Concat(FieldVarint(2, 1500))
            .Concat(FieldVarint(3, 1))
            .Concat(FieldVarint(4, 25))
            .Concat(FieldVarint(5, 0xFFFFFF))
            .Concat(FieldBytes(7, Encoding.UTF8.GetBytes("测试弹幕")))
            .ToArray();
        var reply = FieldBytes(1, elem);
        var items = BilibiliDeepPack.ParseDanmakuProtobuf(reply);
        Assert.Equal(1, items.Count);
        Assert.Equal(12345L, items[0].Id);
        Assert.Equal(1500, items[0].ProgressMs);
        Assert.Equal("测试弹幕", items[0].Content);

        var ass = BilibiliDeepPack.ToAss(items, 600);
        Assert.True(ass.Contains("[Events]", StringComparison.Ordinal));
        Assert.True(ass.Contains("测试弹幕", StringComparison.Ordinal));
        Assert.True(ass.Contains("\\move(1920,", StringComparison.Ordinal));
        var xml = BilibiliDeepPack.ToXml(items);
        Assert.True(xml.Contains("<d p=", StringComparison.Ordinal));
        Assert.Equal(1, BilibiliDeepPack.ParseDanmakuXml(xml).Count);
    }

    [Fact]
    public static void Conflict_InspectsDiskAndResolvesQueue()
    {
        var dir = Path.Combine(Path.GetTempPath(), "siphon-conflict-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "a.bin");
            File.WriteAllText(file, "existing");
            var queue = new ConflictQueue();
            Assert.Equal("", ConflictQueue.Inspect(dir, "b.bin")?.ExistingPath ?? "");
            var hit = queue.Enqueue(dir, "a.bin", "ask");
            Assert.True(hit is not null);
            Assert.Equal(file, hit!.ExistingPath);
            Assert.Equal(8L, hit.Size);
            Assert.Equal("overwrite", hit.ConflictPolicyFor(ConflictResolution.Overwrite));
            Assert.Equal("skip", hit.ConflictPolicyFor(ConflictResolution.Skip));
            Assert.Equal("rename", hit.ConflictPolicyFor(ConflictResolution.Rename));
            Assert.Equal("", queue.Enqueue(dir, "a.bin", "rename")?.ExistingPath ?? "");

            // 残留分片也算冲突（disk is the truth）
            var part = Path.Combine(dir, "c.bin" + NativeHttpEngine.PartSuffix);
            File.WriteAllText(part, "partial");
            Assert.True(ConflictQueue.Inspect(dir, "c.bin") is not null);

            queue.Decide(ConflictResolution.Skip, applyToAll: true);
            Assert.Equal(0, queue.Pending.Count);
            // 全选策略对后续入队的冲突直接生效，不再弹窗。
            queue.Enqueue(dir, "a.bin", "ask");
            Assert.Equal(ConflictResolution.Skip, queue.NextDecision());
            Assert.Equal(0, queue.Pending.Count);
            queue.Clear();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public static void SitePack_ParseMatchAndApply()
    {
        const string json = """
            {"name":"bilibili","version":"1.0","domains":["bilibili.com","b23.tv"],
             "engine":"ytdlp","category":"视频","ytDlpOptions":{"embedSubs":true}}
            """;
        var pack = SitePackRegistry.Parse(json, "/tmp/bilibili")!;
        Assert.True(pack is not null);
        Assert.True(pack.Matches("https://www.bilibili.com/video/BV1xx411c7mD?p=1"));
        Assert.True(pack.Matches("https://b23.tv/abc123"));
        Assert.False(pack.Matches("https://bilibili.com.evil.example.com/x"));

        var task = new DownloadTask { Source = "https://www.bilibili.com/video/BV1xx411c7mD" };
        Assert.True(SitePackRegistry.Apply(task, pack));
        Assert.Equal("ytdlp", task.PreferredEngine);
        Assert.Equal("视频", task.Category);
        Assert.True(task.YtDlpOptions!.Contains("embedSubs", StringComparison.Ordinal));

        var explicitTask = new DownloadTask { Source = task.Source, PreferredEngine = "native" };
        SitePackRegistry.Apply(explicitTask, pack);
        Assert.Equal("native", explicitTask.PreferredEngine);
    }

    [Fact]
    public static void Bootstrap_ParseAndValidate()
    {
        Assert.True(BootstrapLists.TryParseEntry("public-trackers=https://raw.githubusercontent.com/a/b.txt", out var name, out var url));
        Assert.Equal("public-trackers", name);
        Assert.True(url.StartsWith("https://", StringComparison.Ordinal));
        Assert.False(BootstrapLists.TryParseEntry("bad=http://insecure.example/a.txt", out _, out _));
        Assert.False(BootstrapLists.TryParseEntry("bad name=https://example.com/a.txt", out _, out _));
        Assert.True(BootstrapLists.IsValid(BootstrapLists.PublicTrackersName, "udp://tracker.a:1337/announce\nhttp://t.b/announce"));
        Assert.False(BootstrapLists.IsValid(BootstrapLists.PublicTrackersName, "not-a-tracker-list"));
        Assert.False(BootstrapLists.IsValid(BootstrapLists.PublicTrackersName, ""));
    }
}
