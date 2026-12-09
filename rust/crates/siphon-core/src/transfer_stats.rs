//! 持久化的传输统计：按天累计下载字节数、完成/失败任务数。
//!
//! 移植自 `macos/Sources/Siphon/Managers/TransferStats.swift`（借鉴 Motrix 仪表盘）。
//! Swift 版把「日键」「节流写盘」「Application Support 路径」都揉在一个
//! `@MainActor` 单例里；这里只保留**纯记账逻辑**：日键由调用方传入，
//! 落盘与节流由 store 层负责（`flush` 语义不变）。
//!
//! 最多保留 [`KEEP_DAYS`] 天。

use crate::civil;
use serde::{Deserialize, Serialize};

/// 保留天数。
pub const KEEP_DAYS: usize = 90;

/// 一天的记录。`day` 是 `yyyy-MM-dd` 本地日键。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct DayRecord {
    pub day: String,
    #[serde(default)]
    pub bytes: i64,
    #[serde(default)]
    pub completed: i64,
    #[serde(default)]
    pub failed: i64,
}

impl DayRecord {
    pub fn new(day: impl Into<String>) -> Self {
        Self {
            day: day.into(),
            bytes: 0,
            completed: 0,
            failed: 0,
        }
    }
}

/// 统计账本。始终按 `day` 升序，且不超过 [`KEEP_DAYS`] 条。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct TransferStats {
    days: Vec<DayRecord>,
}

impl TransferStats {
    pub fn new() -> Self {
        Self::default()
    }

    /// 从磁盘内容重建：排序 + 截断到 [`KEEP_DAYS`]。
    pub fn from_days(mut days: Vec<DayRecord>) -> Self {
        days.sort_by(|a, b| a.day.cmp(&b.day));
        if days.len() > KEEP_DAYS {
            let excess = days.len() - KEEP_DAYS;
            days.drain(..excess);
        }
        Self { days }
    }

    pub fn days(&self) -> &[DayRecord] {
        &self.days
    }

    fn mutate(&mut self, day_key: &str, body: impl FnOnce(&mut DayRecord)) {
        match self.days.iter().position(|d| d.day == day_key) {
            Some(i) => body(&mut self.days[i]),
            None => {
                let mut rec = DayRecord::new(day_key);
                body(&mut rec);
                self.days.push(rec);
            }
        }
        self.days.sort_by(|a, b| a.day.cmp(&b.day));
        if self.days.len() > KEEP_DAYS {
            let excess = self.days.len() - KEEP_DAYS;
            self.days.drain(..excess);
        }
    }

    /// 记一笔下载字节数。非正数被忽略（与 Swift 版一致）。
    pub fn add_downloaded(&mut self, day_key: &str, bytes: i64) {
        if bytes <= 0 {
            return;
        }
        self.mutate(day_key, |rec| rec.bytes += bytes);
    }

    pub fn record_completion(&mut self, day_key: &str, success: bool) {
        self.mutate(day_key, |rec| {
            if success {
                rec.completed += 1;
            } else {
                rec.failed += 1;
            }
        });
    }

    pub fn day(&self, day_key: &str) -> Option<&DayRecord> {
        self.days.iter().rev().find(|d| d.day == day_key)
    }

    pub fn today_bytes(&self, day_key: &str) -> i64 {
        self.day(day_key).map_or(0, |d| d.bytes)
    }

    pub fn today_completed(&self, day_key: &str) -> i64 {
        self.day(day_key).map_or(0, |d| d.completed)
    }

    /// 含今天在内的最近 7 天字节数。`day_key` 无法解析时退化为「全部」。
    pub fn last_7_days_bytes(&self, day_key: &str) -> i64 {
        let Some(today) = civil::parse_day_key(day_key) else {
            return self.total_bytes();
        };
        let cutoff = civil::format_day_key(today - 6);
        self.days
            .iter()
            .filter(|d| d.day >= cutoff)
            .map(|d| d.bytes)
            .sum()
    }

    pub fn total_bytes(&self) -> i64 {
        self.days.iter().map(|d| d.bytes).sum()
    }

    pub fn total_completed(&self) -> i64 {
        self.days.iter().map(|d| d.completed).sum()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn accumulates_per_day() {
        let mut s = TransferStats::new();
        s.add_downloaded("2026-12-09", 100);
        s.add_downloaded("2026-12-09", 50);
        s.add_downloaded("2026-12-09", 0); // 忽略
        s.add_downloaded("2026-12-09", -5); // 忽略
        s.record_completion("2026-12-09", true);
        s.record_completion("2026-12-09", false);

        assert_eq!(s.today_bytes("2026-12-09"), 150);
        assert_eq!(s.today_completed("2026-12-09"), 1);
        assert_eq!(s.days()[0].failed, 1);
        assert_eq!(s.today_bytes("2026-12-10"), 0);
    }

    #[test]
    fn keeps_days_sorted_and_capped() {
        let mut s = TransferStats::new();
        for i in 0..120 {
            s.add_downloaded(&civil::format_day_key(20_000 + i), 1);
        }
        assert_eq!(s.days().len(), KEEP_DAYS);
        // 保留的是最近的 90 天，且升序。
        assert_eq!(s.days()[0].day, civil::format_day_key(20_000 + 30));
        assert_eq!(s.days()[KEEP_DAYS - 1].day, civil::format_day_key(20_119));
        assert!(s.days().windows(2).all(|w| w[0].day < w[1].day));
    }

    #[test]
    fn last_seven_days_window() {
        let mut s = TransferStats::new();
        for (offset, bytes) in [(0, 1), (5, 10), (6, 100), (7, 1000)] {
            let key = civil::format_day_key(civil::parse_day_key("2026-12-09").unwrap() - offset);
            s.add_downloaded(&key, bytes);
        }
        // 今天是 12-09，窗口是 12-03..=12-09 → 排除 12-02（offset 7）。
        assert_eq!(s.last_7_days_bytes("2026-12-09"), 111);
        assert_eq!(s.total_bytes(), 1111);
    }

    #[test]
    fn round_trips_through_json() {
        let mut s = TransferStats::new();
        s.add_downloaded("2026-12-09", 4096);
        s.record_completion("2026-12-09", true);
        let json = serde_json::to_string(&s).unwrap();
        // 磁盘形状是裸数组（与 Swift 版 stats.json 一致）。
        assert!(json.starts_with('['));
        assert_eq!(serde_json::from_str::<TransferStats>(&json).unwrap(), s);
    }

    #[test]
    fn from_days_normalizes_unordered_input() {
        let s = TransferStats::from_days(vec![
            DayRecord {
                day: "2026-12-09".into(),
                bytes: 1,
                completed: 0,
                failed: 0,
            },
            DayRecord::new("2026-12-01"),
        ]);
        assert_eq!(s.days()[0].day, "2026-12-01");
        assert_eq!(s.days()[1].day, "2026-12-09");
    }
}
