namespace Siphon.Core;

/// <summary>分段建议结果：段数 + 可读依据（便于写日志与排障）。</summary>
public readonly record struct SegmentAdvice(int Segments, string Reason);

/// <summary>
/// 动态分段顾问（借鉴 FluxDown <c>native/engine/src/segment_advisor.rs</c> 与
/// MisterDownloadManager <c>crates/engine/src/planner.rs</c> / IDM 的切分规则）。
///
/// 旧实现把段数写死为 4：1 MB 的小文件也要开 4 条连接，握手与 TCP 慢启动的开销远大于收益；
/// 而 2 GB 的文件在 16 核机器上又只开 4 条，吃不满带宽。这里按「文件大小 + 逻辑核数 +
/// 实测带宽」算一个连接上限，并给出 4 KiB 对齐的切分点，供 work-stealing 二分时使用。
/// </summary>
public static class SegmentAdvisor
{
    public const int MinSegments = 1;
    public const int MaxSegments = 64;

    /// <summary>每段至少 1 MB，摊薄 HTTP/TLS 握手与 TCP 慢启动成本。</summary>
    public const long MinBytesPerSegment = 1024L * 1024L;

    /// <summary>≤2 MB 一律单段：并行收益不足以抵消开销。</summary>
    public const long SingleSegmentThreshold = 2L * 1024L * 1024L;

    /// <summary>切分点按 4 KiB 向下对齐，与文件系统块 / Range 边界友好。</summary>
    public const long SplitAlignment = 4096L;

    /// <summary>二分后每半至少 256 KiB，避免切出大量碎片段（MDM planner 的 min_split）。</summary>
    public const long MinSplitBytes = 256L * 1024L;

    private const double BandwidthLow = 512d * 1024d;
    private const double BandwidthMedium = 5d * 1024d * 1024d;
    private const double BandwidthHigh = 50d * 1024d * 1024d;

    /// <summary>仅用文件大小与 Range 支持性的快速路径。</summary>
    public static SegmentAdvice Advise(long totalBytes, bool supportsRange, int? cpuCores = null)
        => Advise(totalBytes, supportsRange, 0d, cpuCores);

    /// <summary>
    /// 结合观测带宽（字节/秒）细化段数。慢链路保留约一半并行度（可绕过服务端单连接限速），
    /// 快链路逐步放开到 CPU 上限；带宽未知时等价于 <see cref="Advise(long,bool,int?)"/>。
    /// </summary>
    public static SegmentAdvice Advise(long totalBytes, bool supportsRange, double bandwidthBytesPerSecond,
        int? cpuCores = null)
    {
        if (!supportsRange)
        {
            return new SegmentAdvice(1, L10n.T("服务端不支持 Range，强制单流"));
        }

        if (totalBytes <= 0)
        {
            return new SegmentAdvice(1, L10n.T("文件大小未知，单流避免错误切分"));
        }

        if (totalBytes <= SingleSegmentThreshold)
        {
            return new SegmentAdvice(MinSegments,
                L10n.T("文件 {0} B ≤ {1} B，单段更划算", totalBytes, SingleSegmentThreshold));
        }

        var cores = Math.Max(1, cpuCores ?? Environment.ProcessorCount);
        // 下载是 I/O 密集而非 CPU 密集，允许 4× 逻辑核，但不超过绝对上限。
        var ioCap = Math.Min(cores * 4, MaxSegments);
        var bySize = (int)Math.Clamp(totalBytes / MinBytesPerSegment, 1L, MaxSegments);
        var staticCount = Math.Clamp(Math.Min(bySize, ioCap), MinSegments, MaxSegments);

        if (staticCount <= 1)
        {
            return new SegmentAdvice(1, L10n.T("文件 {0} B，按 1 MB/段与 {1} 核算得 1 段", totalBytes, cores));
        }

        if (bandwidthBytesPerSecond <= 0)
        {
            return new SegmentAdvice(staticCount,
                $"file={totalBytes} B, bySize={bySize}, cores={cores}, ioCap={ioCap} → {staticCount}");
        }

        var factor = BandwidthFactor(bandwidthBytesPerSecond);
        var adjusted = Math.Clamp((int)Math.Ceiling(staticCount * factor), MinSegments, MaxSegments);
        return new SegmentAdvice(adjusted,
            $"static={staticCount}, bw={bandwidthBytesPerSecond / 1024d:0.#} KB/s, factor={factor:0.00} → {adjusted}");
    }

    /// <summary>带宽 → 并行度系数：&lt;512KB/s 取 0.5，512KB–5MB 线性到 0.75，5–50MB 线性到 1.0。</summary>
    public static double BandwidthFactor(double bandwidthBytesPerSecond)
    {
        if (bandwidthBytesPerSecond < BandwidthLow)
        {
            return 0.5d;
        }

        if (bandwidthBytesPerSecond < BandwidthMedium)
        {
            return 0.5d + 0.25d * (bandwidthBytesPerSecond - BandwidthLow) / (BandwidthMedium - BandwidthLow);
        }

        if (bandwidthBytesPerSecond < BandwidthHigh)
        {
            return 0.75d + 0.25d * (bandwidthBytesPerSecond - BandwidthMedium) / (BandwidthHigh - BandwidthMedium);
        }

        return 1d;
    }

    /// <summary>
    /// 把二分中点向下对齐到 4 KiB；若对齐后会把其中一半压到 <see cref="MinSplitBytes"/>
    /// 以下则保持原中点。返回 -1 表示这段不该再切。
    /// </summary>
    public static long AlignSplit(long mid, long segmentStart, long segmentEnd, long minSplit = MinSplitBytes)
    {
        var remaining = segmentEnd - segmentStart + 1;
        if (remaining < 2 * minSplit || mid <= segmentStart || mid >= segmentEnd)
        {
            return -1;
        }

        var aligned = mid - mid % SplitAlignment;
        if (aligned - segmentStart >= minSplit && segmentEnd - aligned >= minSplit)
        {
            return aligned;
        }

        return mid;
    }
}
