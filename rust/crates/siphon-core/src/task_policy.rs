//! 任务生命周期策略：自动分类、计划窗口、完成动作、乌龟（turtle）限速。
//!
//! 移植自 `macos/Sources/Siphon/Managers/TaskPolicy.swift`。只保留**与平台无关**
//! 的判定部分；执行动作（`osascript` 睡眠/关机、`NSApp.terminate`、播放系统
//! 声音、阻止系统休眠、打 quarantine 扩展属性）属于平台层，不进本模块。

use serde::{Deserialize, Deserializer, Serialize};
use std::collections::BTreeSet;

/// 内置自动分类：`(子目录名, 扩展名)`，顺序即优先级。
///
/// 与 Swift 版逐项一致，包含复合扩展名 `tar.gz`（按尾部比较）。
pub const CATEGORIES: [(&str, &[&str]); 7] = [
    (
        "视频",
        &[
            "mp4", "mkv", "mov", "avi", "webm", "flv", "wmv", "m4v", "ts", "m2ts",
        ],
    ),
    (
        "音乐",
        &["mp3", "flac", "aac", "ogg", "wav", "m4a", "opus", "wma"],
    ),
    (
        "图片",
        &[
            "jpg", "jpeg", "png", "gif", "webp", "heic", "bmp", "tiff", "svg",
        ],
    ),
    (
        "文档",
        &[
            "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "epub",
        ],
    ),
    (
        "压缩包",
        &[
            "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "zst", "tar.gz",
        ],
    ),
    (
        "软件",
        &[
            "dmg", "pkg", "app", "ipa", "exe", "msi", "deb", "rpm", "apk",
        ],
    ),
    ("种子", &["torrent", "metalink", "meta4"]),
];

/// 文件名对应的分类子目录；无匹配返回 `None`。
pub fn auto_category(file_name: &str) -> Option<&'static str> {
    let lower = file_name.to_lowercase();
    for (name, exts) in CATEGORIES {
        for ext in exts {
            if lower.ends_with(&format!(".{ext}")) {
                return Some(name);
            }
        }
    }
    None
}

/// 本地时刻。`weekday` 用 `Calendar` 语义：1 = 周日 … 7 = 周六。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LocalTime {
    pub hour: u32,
    pub minute: u32,
    pub weekday: u8,
}

impl LocalTime {
    pub fn minutes_of_day(&self) -> u32 {
        self.hour * 60 + self.minute
    }
}

fn parse_minutes(s: &str) -> Option<u32> {
    let (h, m) = s.split_once(':')?;
    if h.contains(':') || m.contains(':') {
        return None;
    }
    let h: u32 = h.parse().ok()?;
    let m: u32 = m.parse().ok()?;
    if h > 23 || m > 59 {
        return None;
    }
    Some(h * 60 + m)
}

fn de_days<'de, D: Deserializer<'de>>(d: D) -> Result<BTreeSet<u8>, D::Error> {
    let raw = Vec::<i64>::deserialize(d)?;
    Ok(raw
        .into_iter()
        .filter(|v| (1..=7).contains(v))
        .map(|v| v as u8)
        .collect())
}

/// 计划窗口（支持跨零点）。空 `days_of_week` = 每天。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ScheduleWindow {
    pub enabled: bool,
    /// `"HH:mm"` 24 小时制；空串表示无边界。
    pub start: String,
    pub end: String,
    /// 生效星期（1 = 周日 … 7 = 周六）。空集 = 每天。
    #[serde(default, rename = "daysOfWeek", deserialize_with = "de_days")]
    pub days_of_week: BTreeSet<u8>,
}

impl Default for ScheduleWindow {
    fn default() -> Self {
        Self::new(false, String::new(), String::new(), BTreeSet::new())
    }
}

impl ScheduleWindow {
    pub fn new(
        enabled: bool,
        start: impl Into<String>,
        end: impl Into<String>,
        days_of_week: impl IntoIterator<Item = u8>,
    ) -> Self {
        Self {
            enabled,
            start: start.into(),
            end: end.into(),
            days_of_week: days_of_week
                .into_iter()
                .filter(|d| (1..=7).contains(d))
                .collect(),
        }
    }

    /// 空集解释为每天；UI 用同一语义显示「不勾选 = 全部」。
    pub fn effective_days(&self) -> BTreeSet<u8> {
        if self.days_of_week.is_empty() {
            (1..=7).collect()
        } else {
            self.days_of_week.clone()
        }
    }

    pub fn is_valid(&self) -> bool {
        match (parse_minutes(&self.start), parse_minutes(&self.end)) {
            (Some(s), Some(e)) => self.enabled && s != e,
            _ => false,
        }
    }

    /// `now` 是否落在窗口内。
    ///
    /// 跨零点时，星期按「窗口开始的那一天」计算：周一 22:00–07:00 的周二 02:00
    /// 仍算周一这一档。
    pub fn contains(&self, now: LocalTime) -> bool {
        if !self.is_valid() {
            return false;
        }
        let (Some(s), Some(e)) = (parse_minutes(&self.start), parse_minutes(&self.end)) else {
            return false;
        };
        let minutes = now.minutes_of_day();
        let days = self.effective_days();
        if s < e {
            return days.contains(&now.weekday) && minutes >= s && minutes < e;
        }
        if minutes >= s {
            return days.contains(&now.weekday);
        }
        if minutes < e {
            // 周日的前一天是周六。
            let previous = if now.weekday == 1 { 7 } else { now.weekday - 1 };
            return days.contains(&previous);
        }
        false
    }
}

/// 三档限速模式（借鉴 Motrix 的 speed-limit-controller）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum TurtleMode {
    #[serde(rename = "关闭")]
    Off,
    #[serde(rename = "开启")]
    On,
    #[serde(rename = "自动")]
    Auto,
}

impl TurtleMode {
    pub const ALL: [Self; 3] = [Self::Off, Self::On, Self::Auto];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Off => "关闭",
            Self::On => "开启",
            Self::Auto => "自动",
        }
    }
}

/// 乌龟配置：模式 + 上限 + （`Auto` 用的）安静时段窗口。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct TurtleConfig {
    pub mode: TurtleMode,
    /// 限速期间的字节/秒。
    #[serde(rename = "limitBytesPerSec")]
    pub limit_bytes_per_sec: i64,
    /// `Auto` 的安静时段起点（自零点起的分钟数），可跨零点。
    #[serde(rename = "autoStartMinutes")]
    pub auto_start_minutes: i32,
    #[serde(rename = "autoEndMinutes")]
    pub auto_end_minutes: i32,
}

impl Default for TurtleConfig {
    fn default() -> Self {
        Self {
            mode: TurtleMode::Off,
            limit_bytes_per_sec: 1024 * 1024,
            auto_start_minutes: 22 * 60,
            auto_end_minutes: 7 * 60,
        }
    }
}

impl TurtleConfig {
    /// `now_minutes` 时刻生效的全局上限；`None` = 不限速。
    pub fn effective_limit(&self, now_minutes: u32) -> Option<i64> {
        match self.mode {
            TurtleMode::Off => None,
            TurtleMode::On => Some(self.limit_bytes_per_sec),
            TurtleMode::Auto => {
                let now = now_minutes as i32;
                let inside = if self.auto_start_minutes < self.auto_end_minutes {
                    now >= self.auto_start_minutes && now < self.auto_end_minutes
                } else {
                    now >= self.auto_start_minutes || now < self.auto_end_minutes
                };
                inside.then_some(self.limit_bytes_per_sec)
            }
        }
    }
}

/// 全部完成后的动作。**只描述语义，执行由平台层负责。**
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum CompletionAction {
    #[serde(rename = "无")]
    None,
    #[serde(rename = "睡眠")]
    Sleep,
    #[serde(rename = "关机")]
    Shutdown,
    #[serde(rename = "退出 Siphon")]
    QuitApp,
}

impl CompletionAction {
    pub const ALL: [Self; 4] = [Self::None, Self::Sleep, Self::Shutdown, Self::QuitApp];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::None => "无",
            Self::Sleep => "睡眠",
            Self::Shutdown => "关机",
            Self::QuitApp => "退出 Siphon",
        }
    }

    pub const fn is_none(self) -> bool {
        matches!(self, Self::None)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn t(hour: u32, minute: u32, weekday: u8) -> LocalTime {
        LocalTime {
            hour,
            minute,
            weekday,
        }
    }

    #[test]
    fn auto_category_matches_swift_vectors() {
        assert_eq!(auto_category("movie.MP4"), Some("视频"));
        assert_eq!(auto_category("song.flac"), Some("音乐"));
        assert_eq!(auto_category("photo.JPEG"), Some("图片"));
        assert_eq!(auto_category("paper.pdf"), Some("文档"));
        assert_eq!(auto_category("bundle.tar.gz"), Some("压缩包"));
        assert_eq!(auto_category("setup.dmg"), Some("软件"));
        assert_eq!(auto_category("x.torrent"), Some("种子"));
        assert_eq!(auto_category("archive.meta4"), Some("种子"));
        assert_eq!(auto_category("README"), None);
        assert_eq!(auto_category("weird.qqq"), None);
        // 「.app」是后缀而非目录名，仍然命中软件。
        assert_eq!(auto_category("Foo.app"), Some("软件"));
    }

    #[test]
    fn schedule_window_same_day() {
        let w = ScheduleWindow::new(true, "09:00", "17:00", []);
        assert!(w.is_valid());
        assert!(w.contains(t(9, 0, 2)));
        assert!(w.contains(t(16, 59, 2)));
        assert!(!w.contains(t(17, 0, 2)));
        assert!(!w.contains(t(8, 59, 2)));
    }

    #[test]
    fn schedule_window_crosses_midnight_and_uses_start_day() {
        // 周一 22:00–07:00：周一 23:00 与周二 02:00 都算周一这一档。
        let w = ScheduleWindow::new(true, "22:00", "07:00", [2]);
        assert!(w.contains(t(23, 0, 2)));
        assert!(w.contains(t(2, 0, 3)));
        assert!(!w.contains(t(8, 0, 3)));
        // 周日的前一天是周六：周日 02:00 属于周六这一档。
        let sat = ScheduleWindow::new(true, "22:00", "07:00", [7]);
        assert!(sat.contains(t(2, 0, 1)));
        assert!(!sat.contains(t(23, 0, 1)));
    }

    #[test]
    fn schedule_window_rejects_invalid_input() {
        assert!(!ScheduleWindow::new(false, "09:00", "17:00", []).is_valid());
        assert!(!ScheduleWindow::new(true, "09:00", "09:00", []).is_valid());
        assert!(!ScheduleWindow::new(true, "24:00", "17:00", []).is_valid());
        assert!(!ScheduleWindow::new(true, "9", "17:00", []).is_valid());
        assert!(!ScheduleWindow::new(true, "", "17:00", []).is_valid());
        assert!(!ScheduleWindow::default().contains(t(12, 0, 3)));
    }

    #[test]
    fn schedule_window_days_are_filtered_on_decode() {
        // 旧版本只存 enabled/start/end；缺失 daysOfWeek 视为每天。
        let legacy: ScheduleWindow =
            serde_json::from_str(r#"{"enabled":true,"start":"22:00","end":"07:00"}"#).unwrap();
        assert!(legacy.days_of_week.is_empty());
        assert_eq!(legacy.effective_days().len(), 7);

        let filtered: ScheduleWindow = serde_json::from_str(
            r#"{"enabled":true,"start":"22:00","end":"07:00","daysOfWeek":[0,2,8,3]}"#,
        )
        .unwrap();
        assert_eq!(
            filtered.days_of_week.into_iter().collect::<Vec<_>>(),
            vec![2, 3]
        );
    }

    #[test]
    fn turtle_modes() {
        let mut cfg = TurtleConfig::default();
        assert_eq!(cfg.effective_limit(12 * 60), None);

        cfg.mode = TurtleMode::On;
        assert_eq!(cfg.effective_limit(12 * 60), Some(1024 * 1024));

        cfg.mode = TurtleMode::Auto; // 22:00–07:00
        assert_eq!(cfg.effective_limit(22 * 60), Some(1024 * 1024));
        assert_eq!(cfg.effective_limit(6 * 60 + 59), Some(1024 * 1024));
        assert_eq!(cfg.effective_limit(7 * 60), None);
        assert_eq!(cfg.effective_limit(12 * 60), None);

        // 同日窗口（不跨零点）。
        cfg.auto_start_minutes = 9 * 60;
        cfg.auto_end_minutes = 17 * 60;
        assert_eq!(cfg.effective_limit(9 * 60), Some(1024 * 1024));
        assert_eq!(cfg.effective_limit(16 * 60 + 59), Some(1024 * 1024));
        assert_eq!(cfg.effective_limit(17 * 60), None);
        assert_eq!(cfg.effective_limit(8 * 60), None);
    }

    #[test]
    fn turtle_and_completion_round_trip_through_swift_raw_values() {
        let cfg = TurtleConfig::default();
        let json = serde_json::to_string(&cfg).unwrap();
        assert!(json.contains("\"关闭\""));
        assert!(json.contains("\"limitBytesPerSec\""));
        assert_eq!(serde_json::from_str::<TurtleConfig>(&json).unwrap(), cfg);

        assert_eq!(
            serde_json::to_string(&CompletionAction::QuitApp).unwrap(),
            "\"退出 Siphon\""
        );
        assert_eq!(
            serde_json::from_str::<CompletionAction>("\"关机\"").unwrap(),
            CompletionAction::Shutdown
        );
    }
}
