//! 纯显示格式化：无 egui 依赖，可脱离窗口单测。
//!
//! 单位统一按二进制（1 KiB = 1024 B），与 macOS 版一致；速度按每秒字节。
//! 未知大小用 `-1` 表示（后端 `total` 的约定），不能显示成 "0 B"。

/// 字节数 → 人类可读。负数与 -1 统一回 `?`（未知大小）。
pub fn bytes(value: i64) -> String {
    if value < 0 {
        return "?".to_string();
    }
    const UNITS: [&str; 5] = ["B", "KiB", "MiB", "GiB", "TiB"];
    let mut size = value as f64;
    let mut unit = 0;
    while size >= 1024.0 && unit + 1 < UNITS.len() {
        size /= 1024.0;
        unit += 1;
    }
    if unit == 0 {
        format!("{value} B")
    } else if size >= 100.0 {
        format!("{size:.0} {}", UNITS[unit])
    } else if size >= 10.0 {
        format!("{size:.1} {}", UNITS[unit])
    } else {
        format!("{size:.2} {}", UNITS[unit])
    }
}

/// 速度（字节/秒）→ `x.x MiB/s`。0 显示 `0 B/s`，不用 `?`。
pub fn speed(value: i64) -> String {
    if value == 0 {
        return "0 B/s".to_string();
    }
    if value < 0 {
        return "?".to_string();
    }
    format!("{}/s", bytes(value))
}

/// 秒 → `1 小时 2 分 3 秒` 的紧凑中文形式。未知（负数）显示 `--`。
pub fn duration(seconds: i64) -> String {
    if seconds < 0 {
        return "--".to_string();
    }
    if seconds < 60 {
        return format!("{seconds} 秒");
    }
    let minutes = seconds / 60;
    let rest = seconds % 60;
    if minutes < 60 {
        return format!("{minutes} 分 {rest} 秒");
    }
    let hours = minutes / 60;
    let minutes = minutes % 60;
    if hours < 24 {
        return format!("{hours} 小时 {minutes} 分");
    }
    format!("{} 天 {} 小时", hours / 24, hours % 24)
}

/// 剩余时间估算：`(total - downloaded) / speed`，速度为 0 或大小未知返回 `--`。
pub fn eta(downloaded: i64, total: i64, bytes_per_second: i64) -> String {
    // 先判「是否已经下完」：完成的任务速度必然是 0，若先判速度就会显示成
    // `--`，让人以为「剩余时间算不出来」而不是「已经完成」。
    if total > 0 && downloaded >= total {
        return "已完成".to_string();
    }
    if bytes_per_second <= 0 || total <= 0 || downloaded < 0 {
        return "--".to_string();
    }
    let remaining = total - downloaded;
    if remaining <= 0 {
        return "已完成".to_string();
    }
    duration(remaining / bytes_per_second)
}

/// 进度比例 0.0–1.0。未知大小返回 0，不返回 NaN。
pub fn progress(downloaded: i64, total: i64) -> f32 {
    if total <= 0 || downloaded < 0 {
        return 0.0;
    }
    (downloaded as f64 / total as f64).clamp(0.0, 1.0) as f32
}

/// 后端六态 → 界面中文。未知取值原样显示，便于发现契约漂移而不是静默吞掉。
pub fn state_label(state: &str) -> &'static str {
    match state {
        // 内部七态（任务表、`/tasks`）。
        "pending" => "等待中",
        "active" => "下载中",
        "paused" => "已暂停",
        "completed" => "已完成",
        "removed" => "已移除",
        // MDM 五态（`/recent` 的 `DownloadInfo.status`）。两套词汇必须都认：
        // 早先只认 `complete`，于是最近下载里除完成项外全显示「未知状态」。
        "queued" => "等待中",
        "downloading" => "下载中",
        "stopped" => "已暂停",
        "complete" => "已完成",
        "error" => "出错",
        _ => "未知状态",
    }
}

/// 分类 key → 中文显示名。内置 key 对齐 `siphon-core::product::Category::as_str()`：
/// `general` / `compressed` / `documents` / `music` / `programs` / `video` / `torrents`。
/// 自定义分类的 key 原样显示（它自带显示名，见 `UserCategory::name`）。
pub fn category_label(key: &str) -> &str {
    match key {
        "all" => "全部",
        "unfinished" => "未完成",
        "finished" => "已完成",
        "queues" => "队列",
        "general" => "通用",
        "compressed" => "压缩包",
        "documents" => "文档",
        "music" => "音乐",
        "programs" => "程序",
        "video" => "视频",
        "torrents" => "种子",
        "" => "全部",
        other => other,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn state_label_accepts_both_control_plane_spellings() {
        // /tasks 用 "completed"，/recent 的 MDM 契约用 "complete"，
        // 两套来源都要显示成「已完成」，否则最近下载里全是「未知状态」。
        assert_eq!(state_label("completed"), "已完成");
        assert_eq!(state_label("complete"), "已完成");
        assert_eq!(state_label("active"), "下载中");
        // `/recent` 的五态（queued/downloading/stopped/complete/error）必须
        // 全都有中文标签 —— 早先只认 `complete`，其余四项全是「未知状态」。
        for (raw, label) in [
            ("queued", "等待中"),
            ("downloading", "下载中"),
            ("stopped", "已暂停"),
            ("error", "出错"),
        ] {
            assert_eq!(state_label(raw), label, "{raw} 没有中文标签");
        }
    }

    #[test]
    fn bytes_handles_units_and_unknown() {
        assert_eq!(bytes(-1), "?");
        assert_eq!(bytes(0), "0 B");
        assert_eq!(bytes(1023), "1023 B");
        assert_eq!(bytes(1024), "1.00 KiB");
        assert_eq!(bytes(1536), "1.50 KiB");
        assert_eq!(bytes(1024 * 1024), "1.00 MiB");
        assert_eq!(bytes(2 * 1024 * 1024 * 1024), "2.00 GiB");
        assert_eq!(bytes(100 * 1024), "100 KiB");
    }

    #[test]
    fn speed_and_eta() {
        assert_eq!(speed(0), "0 B/s");
        assert_eq!(speed(1024), "1.00 KiB/s");
        assert_eq!(eta(0, 1000, 0), "--");
        assert_eq!(eta(0, -1, 100), "--");
        assert_eq!(eta(1000, 1000, 100), "已完成");
        // 完成的任务速度是 0，也必须判成「已完成」而不是 `--`。
        assert_eq!(eta(1000, 1000, 0), "已完成");
        assert_eq!(eta(0, 3600, 10), "6 分 0 秒");
    }

    #[test]
    fn progress_is_finite_and_clamped() {
        assert_eq!(progress(5, 10), 0.5);
        assert_eq!(progress(15, 10), 1.0);
        assert_eq!(progress(-1, 10), 0.0);
        assert_eq!(progress(5, -1), 0.0);
        assert_eq!(progress(5, 0), 0.0);
    }

    #[test]
    fn duration_and_labels() {
        assert_eq!(duration(-1), "--");
        assert_eq!(duration(59), "59 秒");
        assert_eq!(duration(60), "1 分 0 秒");
        assert_eq!(duration(3661), "1 小时 1 分");
        assert_eq!(state_label("active"), "下载中");
        assert_eq!(state_label("weird"), "未知状态");
        assert_eq!(category_label("video"), "视频");
        assert_eq!(category_label("compressed"), "压缩包");
    }
}
