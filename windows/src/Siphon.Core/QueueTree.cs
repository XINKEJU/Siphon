namespace Siphon.Core;

/// <summary>
/// G05：队列层级。
///
/// 队列仍然是 <see cref="DownloadTask.Queue"/> 里的一个字符串，父子关系单独存在
/// <see cref="SiphonConfig.QueueParents"/>（子 → 父）。这样：
/// 1. 已有任务、REST 的 <c>queue</c> 字段、CLI 的 <c>--queue</c> 全部不用迁移；
/// 2. 父队列可以只是「分组名」而不必有任务；
/// 3. 环与自指在加载时清洗掉，渲染时再兜一层保护。
/// </summary>
public static class QueueTree
{
    // 数据值而非 UI 文案：队列名会写入 config.json 并参与比较，必须保持字面量。
    public const string DefaultQueue = "默认";

    /// <summary>把空队列名归一到默认队列。</summary>
    public static string Normalize(string? queue)
        => string.IsNullOrWhiteSpace(queue) ? DefaultQueue : queue.Trim();

    /// <summary>父队列名；根队列返回 null。</summary>
    public static string? ParentOf(SiphonConfig config, string queue)
    {
        var name = Normalize(queue);
        if (config.QueueParents.TryGetValue(name, out var parent) &&
            !string.IsNullOrWhiteSpace(parent) &&
            !string.Equals(parent.Trim(), name, StringComparison.OrdinalIgnoreCase))
        {
            return parent.Trim();
        }

        return null;
    }

    /// <summary>直接子队列（按名字排序）。</summary>
    public static IReadOnlyList<string> ChildrenOf(SiphonConfig config, string? parent)
    {
        var target = parent is null ? null : Normalize(parent);
        return config.QueueParents
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Value) &&
                           string.Equals(pair.Value.Trim(), target, StringComparison.OrdinalIgnoreCase) &&
                           !string.Equals(pair.Key, target, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>深度（根为 0）。带环保护，最多走 64 层。</summary>
    public static int DepthOf(SiphonConfig config, string queue)
    {
        var depth = 0;
        var current = Normalize(queue);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
        while (depth < 64)
        {
            var parent = ParentOf(config, current);
            if (parent is null || !seen.Add(parent))
            {
                return depth;
            }

            depth++;
            current = parent;
        }

        return depth;
    }

    /// <summary>
    /// 任务队列 + 父子映射涉及的父队列，合成完整队列集合（父队列即使没有任务也会出现）。
    /// </summary>
    public static IReadOnlyList<string> All(IEnumerable<string> taskQueues, SiphonConfig config)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var queue in taskQueues)
        {
            names.Add(Normalize(queue));
        }

        foreach (var pair in config.QueueParents)
        {
            names.Add(Normalize(pair.Key));
            if (!string.IsNullOrWhiteSpace(pair.Value))
            {
                names.Add(Normalize(pair.Value));
            }
        }

        return names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// 展平成「名字 + 层级深度」，父在子前。用于导航树与 <c>/queues?tree=1</c>。
    /// 环上的节点会被当作根输出，保证每个队列恰好出现一次。
    /// </summary>
    public static IReadOnlyList<(string Name, int Depth)> Flatten(IEnumerable<string> taskQueues, SiphonConfig config)
    {
        var all = All(taskQueues, config);
        var children = all.ToDictionary(
            name => name,
            name => ChildrenOf(config, name),
            StringComparer.OrdinalIgnoreCase);

        var roots = all
            .Where(name => ParentOf(config, name) is null || DepthOf(config, name) == 0)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 环上的节点没有根可达路径，这里补进根列表，避免整段消失。
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Name, int Depth)>();
        var stack = new Stack<(string Name, int Depth)>();
        foreach (var root in roots.AsEnumerable().Reverse())
        {
            stack.Push((root, 0));
        }

        while (stack.Count > 0)
        {
            var (name, depth) = stack.Pop();
            if (!emitted.Add(name))
            {
                continue;
            }

            result.Add((name, depth));
            foreach (var child in children[name].AsEnumerable().Reverse())
            {
                if (!emitted.Contains(child))
                {
                    stack.Push((child, depth + 1));
                }
            }
        }

        foreach (var missing in all.Where(name => !emitted.Contains(name)))
        {
            result.Add((missing, 0));
        }

        return result;
    }

    /// <summary>
    /// queue 自身 + 全部后代（带环保护）。父队列的配额要覆盖整棵子树，
    /// 否则把任务挂到「BT/电影」就能绕开「BT」上的配额。
    /// </summary>
    public static IReadOnlyList<string> Subtree(SiphonConfig config, string queue)
    {
        var root = Normalize(queue);
        var result = new List<string> { root };
        var pending = new Queue<string>();
        pending.Enqueue(root);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };

        while (pending.Count > 0 && result.Count < 512)
        {
            var current = pending.Dequeue();
            foreach (var child in ChildrenOf(config, current))
            {
                if (seen.Add(child))
                {
                    result.Add(child);
                    pending.Enqueue(child);
                }
            }
        }

        return result;
    }

    /// <summary>该队列或其任一祖先是否在给定集合里（用于「父队列配额耗尽拦住子树」）。</summary>
    public static bool IsSelfOrDescendantOf(SiphonConfig config, string queue, string ancestor)
    {
        var target = Normalize(ancestor);
        var current = Normalize(queue);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var hop = 0; hop < 64; hop++)
        {
            if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!seen.Add(current))
            {
                return false;
            }

            var parent = ParentOf(config, current);
            if (parent is null)
            {
                return false;
            }

            current = parent;
        }

        return false;
    }

    /// <summary>移到父队列下的相对路径（用于界面缩进与状态文案）。</summary>
    public static string DisplayPath(SiphonConfig config, string queue)
    {
        var parts = new List<string>();
        var current = Normalize(queue);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
        parts.Add(current);
        while (parts.Count < 64)
        {
            var parent = ParentOf(config, current);
            if (parent is null || !seen.Add(parent))
            {
                break;
            }

            parts.Insert(0, parent);
            current = parent;
        }

        return string.Join(" / ", parts);
    }

    /// <summary>
    /// 清洗父子映射：删掉自指、空值、以及成环的边（保留写入顺序靠前的那条合法路径）。
    /// 返回删除的条目数，供 Load 判断是否需要回写配置。
    /// </summary>
    public static int Normalize(SiphonConfig config)
    {
        if (config.QueueParents.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.QueueParents)
        {
            var child = Normalize(pair.Key);
            var parent = (pair.Value ?? "").Trim();
            if (parent.Length == 0 || string.Equals(child, parent, StringComparison.OrdinalIgnoreCase))
            {
                removed++;
                continue;
            }

            // 走到父再往上，如果撞回自己就是环。
            var cursor = parent;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { child };
            var cyclic = false;
            for (var hop = 0; hop < 64; hop++)
            {
                if (!seen.Add(cursor))
                {
                    cyclic = true;
                    break;
                }

                if (!cleaned.TryGetValue(cursor, out var next) &&
                    !config.QueueParents.TryGetValue(cursor, out next))
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(next))
                {
                    break;
                }

                cursor = next.Trim();
            }

            if (cyclic)
            {
                removed++;
                continue;
            }

            cleaned[child] = parent;
        }

        if (removed > 0)
        {
            config.QueueParents.Clear();
            foreach (var pair in cleaned)
            {
                config.QueueParents[pair.Key] = pair.Value;
            }
        }

        return removed;
    }
}
