//! 单个下载应该开多少连接。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/SegmentAdvisor.swift`。
//!
//! 旧规则只有两档尺寸（`<10 MiB → 2`、`<50 MiB → 4`），忽略了两件要紧的事：
//! 小于 1 MB 的分段大半辈子花在握手上；以及机器无法有效调度比核数更多的并发流。
//!
//! 结果是**上限**而非起点：[`SegmentCoordinator`](crate::segment::SegmentCoordinator)
//! 仍从 2 个连接起步并从慢连接偷工作，所以 cap = 8 不代表 t=0 就有 8 条连接。

/// 每个分段至少携带这么多字节，才能摊平 HTTP/TLS 建连开销。
/// 1 MiB 在典型 4G/办公链路上把开销压在 ~1%。
pub const MIN_BYTES_PER_SEGMENT: i64 = 1 << 20;

/// 不超过这个尺寸的文件走单流：切分省不下什么，每个额外连接还要多一次往返。
pub const SINGLE_SEGMENT_THRESHOLD: i64 = 2 << 20;

/// 与引擎其余部分共享的硬上限（`min(32, connections)`）。
pub const MAX_SEGMENTS: usize = 32;

/// 建议结果。
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Advice {
    pub connections: usize,
    /// 为什么与请求值不同 —— 展示在日志与分段检查器里，而不是变成一个沉默的谜。
    pub reason: &'static str,
}

/// 纯函数建议器。
pub struct SegmentAdvisor;

impl SegmentAdvisor {
    /// - `total_bytes`：`Content-Length` / 解析出的总量；`0` 表示未知。
    /// - `server_supports_range`：`Accept-Ranges` 或一次成功的 206 探测。
    /// - `requested`：用户单任务设置（调用方已 clamp）。
    /// - `cores`：注入以便脱离真机测试。
    pub fn recommend(
        total_bytes: i64,
        server_supports_range: bool,
        requested: usize,
        cores: usize,
    ) -> Advice {
        let requested = requested.clamp(1, MAX_SEGMENTS);
        if !server_supports_range {
            return Advice {
                connections: 1,
                reason: "server has no byte-range support",
            };
        }
        if total_bytes <= 0 {
            return Advice {
                connections: 1,
                reason: "total size unknown",
            };
        }
        if total_bytes <= SINGLE_SEGMENT_THRESHOLD {
            return Advice {
                connections: 1,
                reason: "file smaller than 2 MiB",
            };
        }
        let size_cap = ((total_bytes / MIN_BYTES_PER_SEGMENT) as usize).max(1);
        // 比核数多两个槽位，覆盖「部分流在等网络而空闲」的事实；
        // 再多就只是增加上下文切换。
        let core_cap = (cores + 2).max(2);
        let decided = requested.min(size_cap).min(core_cap).min(MAX_SEGMENTS);
        let reason = if decided == requested {
            "user preference"
        } else if decided == size_cap {
            "1 MiB per segment"
        } else if decided == core_cap {
            "CPU core limit"
        } else {
            "cap 32"
        };
        Advice {
            connections: decided,
            reason,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const MIB: i64 = 1 << 20;

    #[test]
    fn no_range_support_forces_single_stream() {
        let a = SegmentAdvisor::recommend(100 * MIB, false, 8, 8);
        assert_eq!(a.connections, 1);
        assert_eq!(a.reason, "server has no byte-range support");
    }

    #[test]
    fn unknown_size_forces_single_stream() {
        for total in [0, -1] {
            let a = SegmentAdvisor::recommend(total, true, 8, 8);
            assert_eq!(a.connections, 1);
            assert_eq!(a.reason, "total size unknown");
        }
    }

    #[test]
    fn small_file_is_single_stream() {
        // 恰好等于阈值 → 单流（`<=` 而非 `<`）。
        let a = SegmentAdvisor::recommend(2 * MIB, true, 8, 8);
        assert_eq!(a.connections, 1);
        assert_eq!(a.reason, "file smaller than 2 MiB");
    }

    #[test]
    fn user_preference_wins_when_it_is_the_minimum() {
        // 1 GiB / 1 MiB = 1024 段，核数 8 → core_cap 10，用户要 4。
        let a = SegmentAdvisor::recommend(1024 * MIB, true, 4, 8);
        assert_eq!(a.connections, 4);
        assert_eq!(a.reason, "user preference");
    }

    #[test]
    fn size_cap_limits_tiny_segments() {
        // 3 MiB → 只能切 3 段；核数 8 → core_cap 10；用户要 8。
        let a = SegmentAdvisor::recommend(3 * MIB, true, 8, 8);
        assert_eq!(a.connections, 3);
        assert_eq!(a.reason, "1 MiB per segment");
    }

    #[test]
    fn core_cap_limits_huge_files() {
        // 4 核 → core_cap 6；用户要 16。
        let a = SegmentAdvisor::recommend(1024 * MIB, true, 16, 4);
        assert_eq!(a.connections, 6);
        assert_eq!(a.reason, "CPU core limit");
    }

    #[test]
    fn hard_cap_is_thirty_two() {
        // 64 核 → core_cap 66，被 MAX_SEGMENTS 压到 32；用户要 64（先被 clamp 到 32）。
        let a = SegmentAdvisor::recommend(1024 * MIB, true, 64, 64);
        assert_eq!(a.connections, 32);
        // requested 被 clamp 到 32，decided 也 == 32 → 报 user preference。
        assert_eq!(a.reason, "user preference");

        // 用户要 32 之外的值时，cap 生效。
        let b = SegmentAdvisor::recommend(1024 * MIB, true, 32, 64);
        assert_eq!(b.connections, 32);
    }

    #[test]
    fn requested_is_clamped_to_one_and_thirty_two() {
        assert_eq!(
            SegmentAdvisor::recommend(1024 * MIB, true, 0, 64).connections,
            1
        );
        assert_eq!(
            SegmentAdvisor::recommend(1024 * MIB, true, 1_000, 64).connections,
            32
        );
    }

    #[test]
    fn core_cap_has_a_floor_of_two() {
        // 单核机器：core_cap = max(2, 1+2) = 3。
        let a = SegmentAdvisor::recommend(1024 * MIB, true, 8, 1);
        assert_eq!(a.connections, 3);
    }

    #[test]
    fn one_mib_per_segment_boundary() {
        // 恰好 1 MiB → total_bytes <= 2 MiB 阈值 → 单流。
        assert_eq!(SegmentAdvisor::recommend(MIB, true, 8, 8).connections, 1);
        // 2 MiB + 1 字节 → size_cap = 2。
        let a = SegmentAdvisor::recommend(2 * MIB + 1, true, 8, 8);
        assert_eq!(a.connections, 2);
        assert_eq!(a.reason, "1 MiB per segment");
    }
}
