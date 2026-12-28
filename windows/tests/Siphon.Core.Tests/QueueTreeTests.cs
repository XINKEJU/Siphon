using System.Text;

namespace Siphon.Core.Tests;

/// <summary>
/// P0 第二层·队列层级状态机：QueueTree 的归一化、父子关系、环防护、子树配额覆盖。
/// 全部纯函数、确定性、无 IO。
/// </summary>
public class QueueTreeTests
{
    private static SiphonConfig Config(params (string Child, string Parent)[] edges)
    {
        var config = new SiphonConfig();
        foreach (var (child, parent) in edges)
        {
            config.QueueParents[child] = parent;
        }

        return config;
    }

    [Fact]
    public void Normalize_BlankFallsBackToDefault()
    {
        Assert.Equal(QueueTree.DefaultQueue, QueueTree.Normalize((string?)null));
        Assert.Equal(QueueTree.DefaultQueue, QueueTree.Normalize(""));
        Assert.Equal(QueueTree.DefaultQueue, QueueTree.Normalize("   "));
    }

    [Fact]
    public void Normalize_TrimsWhitespace()
    {
        Assert.Equal("BT", QueueTree.Normalize("  BT  "));
    }

    [Fact]
    public void ParentOf_SelfReferenceReturnsNull()
    {
        var config = Config(("BT", "BT"));
        Assert.Null(QueueTree.ParentOf(config, "BT"));
    }

    [Fact]
    public void ParentOf_BlankParentReturnsNull()
    {
        var config = Config(("BT", " "));
        Assert.Null(QueueTree.ParentOf(config, "BT"));
    }

    [Fact]
    public void ParentOf_ReturnsTrimmedParent()
    {
        var config = Config(("电影", " BT "));
        Assert.Equal("BT", QueueTree.ParentOf(config, "电影"));
    }

    [Fact]
    public void ChildrenOf_SortedCaseInsensitiveAndExcludesSelf()
    {
        // BT→BT 是自指（ParentOf 会返回 null），但 ChildrenOf 仍按键值过滤：
        // 键 BT 值 BT 命中 target 且 key==target，必须被排除。
        var config = Config(("电影", "BT"), ("剧", "bt"), ("BT", "BT"));
        var children = QueueTree.ChildrenOf(config, "BT");
        Assert.Equal(2, children.Count);
        Assert.Contains("电影", children);
        Assert.Contains("剧", children);
        Assert.False(children.Contains("BT", StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void DepthOf_ChainIncrements()
    {
        var config = Config(("a3", "a2"), ("a2", "a1"));
        Assert.Equal(0, QueueTree.DepthOf(config, "a1"));
        Assert.Equal(1, QueueTree.DepthOf(config, "a2"));
        Assert.Equal(2, QueueTree.DepthOf(config, "a3"));
    }

    [Fact]
    public void DepthOf_CycleIsProtected()
    {
        var config = Config(("a", "b"), ("b", "a"));
        // a→b→a 环：走一步撞回自己即停，返回 1 而不是死循环。
        Assert.Equal(1, QueueTree.DepthOf(config, "a"));
        Assert.Equal(1, QueueTree.DepthOf(config, "b"));
    }

    [Fact]
    public void All_IncludesParentQueuesWithoutTasks()
    {
        var config = Config(("work", "life"));
        var all = QueueTree.All(new[] { "默认", "Work" }, config);
        // 父队列 life 没有任何任务也要出现；大小写不敏感去重（保留首个写法）。
        Assert.Equal(3, all.Count);
        Assert.True(all.Any(n => string.Equals(n, "work", StringComparison.OrdinalIgnoreCase)),
            $"期望包含 work（大小写不敏感），实际 [{string.Join(", ", all)}]");
        Assert.True(all.Any(n => string.Equals(n, "life", StringComparison.OrdinalIgnoreCase)),
            $"期望包含 life，实际 [{string.Join(", ", all)}]");
        Assert.True(all.Any(n => string.Equals(n, QueueTree.DefaultQueue, StringComparison.OrdinalIgnoreCase)),
            $"期望包含默认队列，实际 [{string.Join(", ", all)}]");
        // 按名字排序（数组断言用拼接比较，避免引用相等）。
        Assert.Equal(string.Join("|", all.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)),
            string.Join("|", all));
    }

    [Fact]
    public void Flatten_ParentBeforeChildWithDepths()
    {
        var config = Config(("电影", "BT"));
        var flat = QueueTree.Flatten(Array.Empty<string>(), config);
        Assert.Equal(2, flat.Count);
        Assert.Equal(("BT", 0), flat[0]);
        Assert.Equal(("电影", 1), flat[1]);
    }

    [Fact]
    public void Flatten_CycleEmitsEachQueueExactlyOnce()
    {
        var config = Config(("a", "b"), ("b", "a"));
        var flat = QueueTree.Flatten(Array.Empty<string>(), config);
        Assert.Equal("a,b", string.Join(",", flat.Select(x => x.Name).OrderBy(n => n, StringComparer.Ordinal)));
        Assert.Equal(2, flat.Count);
        // 环上节点按根输出，深度 0。
        Assert.All(flat, x => Assert.Equal(0, x.Depth));
    }

    [Fact]
    public void Subtree_CoversAllDescendantsForQuota()
    {
        var config = Config(("电影", "BT"), ("剧", "电影"));
        var subtree = QueueTree.Subtree(config, "BT");
        Assert.Equal(3, subtree.Count);
        Assert.Contains("BT", subtree);
        Assert.Contains("电影", subtree);
        Assert.Contains("剧", subtree);
    }

    [Fact]
    public void Subtree_CycleProtected()
    {
        var config = Config(("a", "b"), ("b", "a"));
        var subtree = QueueTree.Subtree(config, "a");
        Assert.Equal(2, subtree.Count);
    }

    [Fact]
    public void IsSelfOrDescendantOf_AncestorBlocksSubtree()
    {
        var config = Config(("电影", "BT"), ("剧", "电影"));
        // 父队列配额耗尽必须拦住整棵子树。
        Assert.True(QueueTree.IsSelfOrDescendantOf(config, "BT", "BT"));
        Assert.True(QueueTree.IsSelfOrDescendantOf(config, "电影", "BT"));
        Assert.True(QueueTree.IsSelfOrDescendantOf(config, "剧", "BT"));
        // 兄弟分支不受影响。
        Assert.False(QueueTree.IsSelfOrDescendantOf(config, "其他", "BT"));
    }

    [Fact]
    public void IsSelfOrDescendantOf_CaseInsensitive()
    {
        var config = Config(("电影", "BT"));
        Assert.True(QueueTree.IsSelfOrDescendantOf(config, "电影", "bt"));
        Assert.True(QueueTree.IsSelfOrDescendantOf(config, "电影", "BT"));
    }

    [Fact]
    public void DisplayPath_JoinsAncestorsRootFirst()
    {
        var config = Config(("电影", "BT"));
        Assert.Equal("BT / 电影", QueueTree.DisplayPath(config, "电影"));
        Assert.Equal("BT", QueueTree.DisplayPath(config, "BT"));
    }

    [Fact]
    public void NormalizeConfig_RemovesSelfReferenceAndBlankAndCycle()
    {
        var config = Config(("a", "a"), ("b", "  "), ("c", "d"), ("d", "c"));
        var removed = QueueTree.Normalize(config);
        Assert.Equal(4, removed);
        Assert.Empty(config.QueueParents);
    }

    [Fact]
    public void NormalizeConfig_KeepsGoodEdgesAndReportsCount()
    {
        var config = Config(("电影", "BT"));
        var removed = QueueTree.Normalize(config);
        Assert.Equal(0, removed);
        Assert.Equal("BT", config.QueueParents["电影"]);
    }

    [Fact]
    public void NormalizeConfig_PartialCycleOnlyDropsCyclicEdges()
    {
        var config = Config(("电影", "BT"), ("x", "y"), ("y", "x"));
        var removed = QueueTree.Normalize(config);
        Assert.Equal(2, removed);
        Assert.Single(config.QueueParents);
        Assert.Equal("BT", config.QueueParents["电影"]);
    }
}

/// <summary>P0 第二层·配额解析：SiphonConfig.ParseSpeedLimit 支配全局配额与队列配额。</summary>
public class QuotaParsingTests
{
    [Fact]
    public void BlankOrInvalidReturnsZero()
    {
        Assert.Equal(0, SiphonConfig.ParseSpeedLimit(null));
        Assert.Equal(0, SiphonConfig.ParseSpeedLimit(""));
        Assert.Equal(0, SiphonConfig.ParseSpeedLimit("   "));
        Assert.Equal(0, SiphonConfig.ParseSpeedLimit("abc"));
        Assert.Equal(0, SiphonConfig.ParseSpeedLimit("-5"));
        Assert.Equal(0, SiphonConfig.ParseSpeedLimit("0"));
        Assert.Equal(0, SiphonConfig.ParseSpeedLimit("0mb"));
    }

    [Fact]
    public void PlainBytesPassthrough()
    {
        Assert.Equal(800, SiphonConfig.ParseSpeedLimit("800"));
        Assert.Equal(800, SiphonConfig.ParseSpeedLimit(" 800 "));
    }

    [Fact]
    public void UnitSuffixesMultiplyBy1024()
    {
        Assert.Equal(1024, SiphonConfig.ParseSpeedLimit("1kb"));
        Assert.Equal(2048, SiphonConfig.ParseSpeedLimit("2K"));
        Assert.Equal(2L * 1024 * 1024, SiphonConfig.ParseSpeedLimit("2mb"));
        Assert.Equal(3L * 1024 * 1024, SiphonConfig.ParseSpeedLimit("3M"));
        Assert.Equal(1024L * 1024 * 1024, SiphonConfig.ParseSpeedLimit("1gb"));
        Assert.Equal(2L * 1024 * 1024 * 1024, SiphonConfig.ParseSpeedLimit("2G"));
    }
}
