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
        return crate::i18n::ts("已完成").to_string();
    }
    if bytes_per_second <= 0 || total <= 0 || downloaded < 0 {
        return "--".to_string();
    }
    let remaining = total - downloaded;
    if remaining <= 0 {
        return crate::i18n::ts("已完成").to_string();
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
        "paused" => crate::i18n::ts("已暂停"),
        "completed" => crate::i18n::ts("已完成"),
        "removed" => crate::i18n::ts("已移除"),
        // MDM 五态（`/recent` 的 `DownloadInfo.status`）。两套词汇必须都认：
        // 早先只认 `complete`，于是最近下载里除完成项外全显示「未知状态」。
        "queued" => "等待中",
        "downloading" => "下载中",
        "stopped" => crate::i18n::ts("已暂停"),
        "complete" => crate::i18n::ts("已完成"),
        "error" => "出错",
        _ => "未知状态",
    }
}

/// ISO 8601（后端 `TaskRecord.createdAt` / `completedAt` 的形态，
/// 如 `2026-12-13T08:00:00Z`）→ Unix 秒。
///
/// 只认 `YYYY-MM-DDTHH:MM:SS[.fff][Z|±HH:MM]`，与 runtime 落盘时的写法同口径；
/// 解析不出来返回 `None`（旧记录没有时间，不能编一个 0 当「1970 年添加」）。
pub fn iso_epoch(text: &str) -> Option<i64> {
    let text = text.trim();
    let (date, rest) = text.split_once('T')?;
    let mut parts = date.split('-');
    let year: i64 = parts.next()?.parse().ok()?;
    let month: u32 = parts.next()?.parse().ok()?;
    let day: u32 = parts.next()?.parse().ok()?;
    if parts.next().is_some() || !siphon_core::civil::is_valid_ymd(year, month, day) {
        return None;
    }

    let (clock, offset) = split_offset(rest)?;
    let mut time = clock.split(':');
    let hour: i64 = time.next()?.parse().ok()?;
    let minute: i64 = time.next()?.parse().ok()?;
    let second: i64 = time.next()?.split('.').next()?.parse().ok()?;
    if hour > 23 || minute > 59 || second > 60 {
        return None;
    }
    Some(
        siphon_core::civil::days_from_civil(year, month, day) * 86_400
            + hour * 3_600
            + minute * 60
            + second
            - offset,
    )
}

/// 拆出「时间部分」与「时区偏移秒数」。没有时区标记按 UTC 处理。
fn split_offset(rest: &str) -> Option<(&str, i64)> {
    if let Some(stripped) = rest.strip_suffix('Z') {
        return Some((stripped, 0));
    }
    // 负偏移要跳过日期部分的分隔符，只在时间之后找符号。
    for (index, ch) in rest.char_indices() {
        if index > 0 && (ch == '+' || ch == '-') {
            let (clock, zone) = rest.split_at(index);
            let sign = if ch == '+' { 1 } else { -1 };
            let mut z = zone[1..].split(':');
            let hours: i64 = z.next()?.parse().ok()?;
            let minutes: i64 = z.next().and_then(|value| value.parse().ok()).unwrap_or(0);
            return Some((clock, sign * (hours * 3_600 + minutes * 60)));
        }
    }
    Some((rest, 0))
}

/// ISO 8601 → `YYYY-MM-DD HH:MM`（**UTC**）。
///
/// 不转本地时区：GUI 没有时区数据，硬转要么引入 `chrono`（体积预算不允许），
/// 要么自己解析 TZif。这里如实显示 UTC，表头提示里写明，不做「看起来像本地
/// 时间其实差 8 小时」的假象。
pub fn iso_datetime(text: &str) -> String {
    let Some(epoch) = iso_epoch(text) else {
        return "—".to_string();
    };
    let days = epoch.div_euclid(86_400);
    let secs = epoch.rem_euclid(86_400);
    let (year, month, day) = siphon_core::civil::civil_from_days(days);
    format!(
        "{year:04}-{month:02}-{day:02} {:02}:{:02}",
        secs / 3_600,
        (secs % 3_600) / 60
    )
}

/// 分类 key → 中文显示名。内置 key 对齐 `siphon-core::product::Category::as_str()`：
/// `general` / `compressed` / `documents` / `music` / `programs` / `video` / `torrents`。
/// 自定义分类的 key 原样显示（它自带显示名，见 `UserCategory::name`）。
pub fn category_label(key: &str) -> &str {
    match key {
        "all" => "全部",
        "unfinished" => "未完成",
        "finished" => crate::i18n::ts("已完成"),
        "queues" => crate::i18n::ts("队列"),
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
    fn iso_epoch_parses_the_shapes_the_backend_writes() {
        // runtime 的 `iso_now()` 写法：秒级 UTC。
        assert_eq!(iso_epoch("2026-12-13T08:00:00Z"), Some(1_797_148_800));
        // 带毫秒、带正负偏移都要认（外部导入的记录可能是这形态）。
        assert_eq!(iso_epoch("2026-12-13T08:00:00.500Z"), Some(1_797_148_800));
        assert_eq!(iso_epoch("2026-12-13T16:00:00+08:00"), Some(1_797_148_800));
        assert_eq!(iso_epoch("2026-12-13T03:00:00-05:00"), Some(1_797_148_800));
        // 非法输入返回 None，不猜时间。
        for bad in [
            "",
            "2026-12-13",
            "2026-13-01T00:00:00Z",
            "2026-02-30T00:00:00Z",
            "2026-12-13T24:00:00Z",
            "not a date",
        ] {
            assert_eq!(iso_epoch(bad), None, "{bad:?} 不该被解析成功");
        }
    }

    #[test]
    fn iso_datetime_is_utc_and_dashes_the_unknown() {
        assert_eq!(iso_datetime("2026-12-13T08:05:00Z"), "2026-12-13 08:05");
        assert_eq!(iso_datetime("2026-01-02T00:00:00Z"), "2026-01-02 00:00");
        // 旧记录没有时间：显示 `—`，不显示 1970。
        assert_eq!(iso_datetime(""), "—");
        assert_eq!(iso_datetime("garbage"), "—");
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
