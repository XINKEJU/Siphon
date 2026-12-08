using System.Collections.Concurrent;

namespace Siphon.Core;

/// <summary>
/// 单个分段的实时切片：<c>Start/End</c> 是该段当前归属的字节区间（含端点），
/// <c>Cursor</c> 是已经成功落盘到的位置。work-stealing 会把一段拆成两段，
/// 因此切片数会随下载过程增长，界面画出来的格子也会跟着变。
/// </summary>
public readonly record struct SegmentSlice(long Start, long End, long Cursor);

/// <summary>一次分段传输的可读快照，供界面绘制分段图。</summary>
public sealed record SegmentSnapshot(
    string Source,
    string Destination,
    long Total,
    int PlannedSegments,
    bool Adaptive,
    string Reason,
    IReadOnlyList<SegmentSlice> Slices,
    DateTimeOffset UpdatedAt,
    bool Completed);

/// <summary>
/// 进程内分段遥测（借鉴 AB Download Manager 的分块进度视图与 aria2 的分段状态展示）。
///
/// 引擎只负责写，界面只负责读，双方不互相引用：这样分段图既能显示真实下载中的
/// 段数、自适应依据与每段完成度，也不会把 UI 类型泄漏进 Core。快照按 URL 与
/// 目标路径各存一份，界面用 <see cref="Find"/> 任一命中即可；超过 30 分钟自动过期，
/// 避免暂停很久后仍展示上一次传输的旧段图。
/// </summary>
public static class SegmentTelemetry
{
    private static readonly ConcurrentDictionary<string, SegmentSnapshot> Snapshots =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    /// <summary>开始一次传输：先落一条空切片快照，界面立刻能显示"计划段数 + 决策依据"。</summary>
    public static void Start(string source, string destination, long total, int planned,
        bool adaptive, string reason)
        => Publish(source, destination, total, planned, adaptive, reason,
            Array.Empty<SegmentSlice>(), completed: false);

    /// <summary>下载中上报各段进度。</summary>
    public static void Report(string source, string destination, long total, int planned,
        bool adaptive, string reason, IEnumerable<SegmentSlice> slices)
        => Publish(source, destination, total, planned, adaptive, reason, slices, completed: false);

    /// <summary>传输结束：把每段标记为完成，段数写成实际使用的段数。</summary>
    public static void Complete(string source, string destination, long total, int usedSegments,
        bool adaptive, string reason)
    {
        var snapshot = new SegmentSnapshot(source, destination, total, usedSegments, adaptive, reason,
            CompletedSlices(total, usedSegments), DateTimeOffset.UtcNow, Completed: true);
        foreach (var key in Keys(source, destination))
        {
            Snapshots[key] = snapshot;
        }
    }

    /// <summary>完成后给出均匀满格切片，界面无需再依赖下载中的瞬时边界。</summary>
    private static IReadOnlyList<SegmentSlice> CompletedSlices(long total, int count)
    {
        if (total <= 0 || count <= 0)
        {
            return Array.Empty<SegmentSlice>();
        }

        var n = Math.Clamp(count, 1, 64);
        var chunk = total / n;
        var slices = new List<SegmentSlice>(n);
        long cursor = 0;
        for (var i = 0; i < n; i++)
        {
            var end = i == n - 1 ? total - 1 : Math.Min(cursor + chunk - 1, total - 1);
            if (end < cursor)
            {
                break;
            }

            slices.Add(new SegmentSlice(cursor, end, end + 1));
            cursor = end + 1;
        }

        return slices;
    }

    /// <summary>
    /// 进程重启后运行时快照会丢失：对已完成的分段任务按当前分段策略估算一份满格视图。
    /// 界面必须标注「估算」，避免把策略推断伪装成实测数据。
    /// </summary>
    public static SegmentSnapshot Estimate(string source, string destination, long total)
    {
        var advice = SegmentAdvisor.Advise(total, true);
        return new SegmentSnapshot(source, destination, total, advice.Segments, true,
            advice.Reason, CompletedSlices(total, advice.Segments),
            DateTimeOffset.UtcNow, Completed: true);
    }

    /// <summary>失败或取消时清掉，避免界面继续显示一次已经作废的传输。</summary>
    public static void Clear(string source, string destination)
    {
        foreach (var key in Keys(source, destination))
        {
            Snapshots.TryRemove(key, out _);
        }
    }

    /// <summary>按任一标识查找；过期快照会被丢弃。</summary>
    public static SegmentSnapshot? Find(string source, string destination)
    {
        foreach (var key in Keys(source, destination))
        {
            if (!Snapshots.TryGetValue(key, out var snapshot))
            {
                continue;
            }

            if (DateTimeOffset.UtcNow - snapshot.UpdatedAt > StaleAfter)
            {
                Snapshots.TryRemove(key, out _);
                continue;
            }

            return snapshot;
        }

        return null;
    }

    private static void Publish(string source, string destination, long total, int planned,
        bool adaptive, string reason, IEnumerable<SegmentSlice> slices, bool completed)
    {
        var snapshot = new SegmentSnapshot(source, destination, total, planned, adaptive, reason,
            slices as IReadOnlyList<SegmentSlice> ?? slices.ToArray(),
            DateTimeOffset.UtcNow, completed);
        foreach (var key in Keys(source, destination))
        {
            Snapshots[key] = snapshot;
        }
    }

    private static IEnumerable<string> Keys(string source, string destination)
    {
        if (!string.IsNullOrWhiteSpace(source))
        {
            yield return "url:" + source;
        }

        if (!string.IsNullOrWhiteSpace(destination))
        {
            yield return "path:" + destination;
        }
    }
}
