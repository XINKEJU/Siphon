//! 下载前的磁盘空间预检。
//!
//! 移植自 `macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift`。
//!
//! 稀疏文件（`truncate`）只改变逻辑长度、不占真实空间，因此磁盘只剩 2 GB 时
//! 4 GB 的任务照样能启动，写到一半才报 ENOSPC，已下字节全部作废。预检在传输
//! 开始前挡住这种必然失败的任务。
//!
//! 与 Swift 版的差异：
//! - **不直接调用 `statvfs` / `F_PREALLOCATE`** —— 可用空间由调用方传入
//!   （平台层用 `statvfs` / `GetDiskFreeSpaceEx` 取），预分配由平台层做。
//!   这样本模块保持零依赖、纯函数、可完全离线测试。
//! - 取不到卷信息时**放行**（`available == None`），避免在特殊文件系统上误伤下载。

use crate::net_failure::NetFailure;

/// 预留 10% 余量，避免刚好写满影响系统与其他应用。
pub const HEADROOM: f64 = 0.1;

/// 固定余量：覆盖容器开销，以及「预检通过」到「真正写入」之间并发下载吃掉的
/// 空间。**只在两遍式（转封装 / 合流）路径生效** —— 给每个单文件预检都加
/// 64 MiB 会在快满的卷上拒掉本来完全没问题的小下载。
pub const FIXED_MARGIN: i64 = 64 * 1024 * 1024;

/// 转封装 / 合流时的体积峰值倍数：源文件在被删除前与新产物同时存在，峰值约为
/// 源体积的 2 倍。按 1 倍预检会在最后一步撞上 ENOSPC，而那时源文件已经下完，
/// 白费整次下载。
pub const INTERMEDIATE_PEAK: i64 = 2;

/// 需要的字节数（含余量与固定裕度）。
///
/// `total <= 0`（大小未知）或所需量为 0 时返回 `0` —— 未知大小的流式下载无法
/// 预检，只能在每段落盘前用实际字节数检查。
pub fn required_bytes(total: i64, already_written: i64, peak_multiplier: i64) -> i64 {
    if total <= 0 {
        return 0;
    }
    let needed = (total - already_written.max(0)) * peak_multiplier.max(1);
    if needed <= 0 {
        return 0;
    }
    let margin = if peak_multiplier > 1 { FIXED_MARGIN } else { 0 };
    needed + (needed as f64 * HEADROOM) as i64 + margin
}

/// 校验剩余空间是否够写 `total - already_written` 字节。
///
/// `available` 为 `None` 表示取不到卷信息 → 放行。
pub fn ensure_capacity(
    total: i64,
    already_written: i64,
    available: Option<i64>,
    peak_multiplier: i64,
) -> Result<(), NetFailure> {
    let required = required_bytes(total, already_written, peak_multiplier);
    if required <= 0 {
        return Ok(());
    }
    let Some(available) = available else {
        return Ok(());
    };
    if available >= required {
        return Ok(());
    }
    Err(NetFailure::InsufficientDisk(format!(
        "还需要 {}，该卷仅剩 {}",
        human(required),
        human(available)
    )))
}

/// 人类可读的字节数（对齐 `ByteCountFormatter` 的 `.file` 风格）。
pub fn human(bytes: i64) -> String {
    const UNITS: [&str; 6] = ["B", "KB", "MB", "GB", "TB", "PB"];
    if bytes < 1024 {
        return format!("{bytes} B");
    }
    let mut value = bytes as f64;
    let mut unit = 0;
    while value >= 1024.0 && unit + 1 < UNITS.len() {
        value /= 1024.0;
        unit += 1;
    }
    if value >= 100.0 {
        format!("{value:.0} {}", UNITS[unit])
    } else if value >= 10.0 {
        format!("{value:.1} {}", UNITS[unit])
    } else {
        format!("{value:.2} {}", UNITS[unit])
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn single_file_precheck_has_no_fixed_margin() {
        // 1 GiB 需求 + 10% 余量 = 1.1 GiB，没有 64 MiB 固定裕度。
        let need = 1024 * 1024 * 1024;
        assert_eq!(required_bytes(need, 0, 1), need + need / 10);
    }

    #[test]
    fn remux_path_doubles_and_adds_fixed_margin() {
        let need = 1024 * 1024 * 1024;
        let expected = need * 2 + (need * 2) / 10 + FIXED_MARGIN;
        assert_eq!(required_bytes(need, 0, INTERMEDIATE_PEAK), expected);
    }

    #[test]
    fn already_written_reduces_requirement() {
        let total = 1000;
        assert_eq!(required_bytes(total, 400, 1), 660);
        // 已写超过总量 → 需求为 0。
        assert_eq!(required_bytes(total, 5000, 1), 0);
        // 负的已写量按 0 处理。
        assert_eq!(required_bytes(total, -100, 1), 1100);
    }

    #[test]
    fn unknown_size_is_not_prechecked() {
        assert_eq!(required_bytes(0, 0, 1), 0);
        assert_eq!(required_bytes(-1, 0, 1), 0);
        assert!(ensure_capacity(0, 0, Some(1), 1).is_ok());
    }

    #[test]
    fn missing_volume_info_is_allowed() {
        // 取不到卷信息时放行，避免在特殊文件系统上误伤下载。
        assert!(ensure_capacity(10 * 1024 * 1024 * 1024, 0, None, 1).is_ok());
    }

    #[test]
    fn insufficient_space_is_reported_with_numbers() {
        let total = 1024 * 1024 * 1024;
        let err = ensure_capacity(total, 0, Some(1024), 1).unwrap_err();
        match err {
            NetFailure::InsufficientDisk(msg) => {
                assert!(msg.contains("还需要"));
                assert!(msg.contains("该卷仅剩"));
            }
            other => panic!("意外的错误类型：{other:?}"),
        }
        // 刚好够用时通过。
        let required = required_bytes(total, 0, 1);
        assert!(ensure_capacity(total, 0, Some(required), 1).is_ok());
        assert!(ensure_capacity(total, 0, Some(required - 1), 1).is_err());
    }

    #[test]
    fn human_readable_sizes() {
        assert_eq!(human(0), "0 B");
        assert_eq!(human(512), "512 B");
        assert_eq!(human(1024), "1.00 KB");
        assert_eq!(human(1536), "1.50 KB");
        assert_eq!(human(10 * 1024), "10.0 KB");
        assert_eq!(human(100 * 1024), "100 KB");
        assert_eq!(human(1024 * 1024), "1.00 MB");
        assert_eq!(human(64 * 1024 * 1024), "64.0 MB");
        assert_eq!(human(3 * 1024 * 1024 * 1024), "3.00 GB");
    }
}
