import Foundation
import Darwin

/// 下载前的磁盘空间预检与文件预分配。
///
/// 稀疏文件（`truncate`）只改变逻辑长度、不占用真实空间，因此磁盘剩余
/// 2 GB 时 4 GB 的任务照样能启动，写到一半才报 ENOSPC，已下字节全部作废。
/// 预检在传输开始前挡住这种必然失败的任务；`preallocate` 则提前向文件系统
/// 申请真实磁盘块（APFS 可能忽略该请求，属正常情况）。
public enum DiskSpaceGuard {
    /// 预留 10% 余量，避免刚好写满影响系统与其他应用。
    public static let headroom: Double = 0.1

    /// 固定余量：覆盖容器开销，以及「预检通过」到「真正写入」之间并发下载
    /// 吃掉的空间。FluxDown 的 `PRECHECK_MARGIN` 取同一量级。
    public static let fixedMargin: Int64 = 64 * 1024 * 1024

    /// 转封装 / 合流时的体积峰值倍数：源文件在被删除前与新产物同时存在，
    /// 峰值约为源体积的 2 倍。按 1 倍预检会在最后一步撞上 ENOSPC，
    /// 而那时源文件已经下完，白费整次下载。
    public static let intermediatePeak: Int64 = 2

    /// 目录所在卷的可用空间（优先 important usage，更贴近实际可写量）。
    public static func availableBytes(for directory: URL) -> Int64? {
        var probe = directory
        if !FileManager.default.fileExists(atPath: probe.path) {
            probe = probe.deletingLastPathComponent()
        }
        let keys: Set<URLResourceKey> = [
            .volumeAvailableCapacityForImportantUsageKey,
            .volumeAvailableCapacityKey
        ]
        guard let values = try? probe.resourceValues(forKeys: keys) else { return nil }
        if let v = values.volumeAvailableCapacityForImportantUsage { return Int64(v) }
        if let v = values.volumeAvailableCapacity { return Int64(v) }
        return nil
    }

    /// 校验剩余空间是否够写 `total - alreadyWritten` 字节（含余量与固定裕度）。
    /// 取不到卷信息时放行，避免在特殊文件系统上误伤下载。
    ///
    /// `peakMultiplier` 供转封装路径使用：产物与源文件会同时存在，
    /// 按 1 倍预检等于把失败推迟到最贵的时刻。
    public static func ensureCapacity(total: Int64, alreadyWritten: Int64,
                                      directory: URL,
                                      peakMultiplier: Int64 = 1) throws {
        guard total > 0 else { return }
        let needed = (total - max(0, alreadyWritten)) * max(1, peakMultiplier)
        guard needed > 0 else { return }
        guard let available = availableBytes(for: directory) else { return }
        // The fixed margin only applies to the two-pass (remux / mux) case: adding
        // 64 MiB to every single-file precheck would reject perfectly fine small
        // downloads on a nearly-full volume.
        let margin = peakMultiplier > 1 ? fixedMargin : 0
        let required = needed + Int64(Double(needed) * headroom) + margin
        guard available >= required else {
            throw NetFailure.insufficientDisk(
                "还需要 \(human(required))，该卷仅剩 \(human(available))")
        }
    }

    private static func human(_ bytes: Int64) -> String {
        ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
    }

    /// 尽力申请真实磁盘块。连续分配失败时退回非连续分配；
    /// 文件系统不支持（ENOTSUP）或 APFS 忽略请求都不算错误。
    public static func preallocate(_ handle: FileHandle, total: Int64) {
        guard total > 0 else { return }
        var store = fstore_t()
        store.fst_flags = UInt32(F_ALLOCATECONTIG)
        store.fst_posmode = F_PEOFPOSMODE
        store.fst_offset = 0
        store.fst_length = total
        store.fst_bytesalloc = 0
        if fcntl(handle.fileDescriptor, F_PREALLOCATE, &store) == -1 {
            store.fst_flags = UInt32(F_ALLOCATEALL)
            _ = fcntl(handle.fileDescriptor, F_PREALLOCATE, &store)
        }
    }
}
