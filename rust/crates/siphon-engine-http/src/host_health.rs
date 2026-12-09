//! 主机级健康度（借鉴 FluxDown `cdn/health.rs` 的节点先验模型）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/HostHealthStore.swift`。
//!
//! URLSession 无法直接指定 CDN 节点 IP，所以按主机（host）记录：
//! - 吞吐 **EWMA**：跨任务、跨重启保留，新样本权重 0.3；
//! - **24h TTL**：过期条目自动淘汰；
//! - **熔断**：连续失败达到阈值时把并发连接数降到 1~2，成功后自动恢复；
//! - **上限裁剪**：最多保留 200 条，按更新时间保留最新。
//!
//! 与 Swift 版的差异：本模块**不碰文件系统**。时间由调用方以 Unix 秒传入，
//! 快照由 [`HostHealthStore::snapshot`] / [`HostHealthStore::from_snapshot`]
//! 进出（`host_health.json` 的形状不变），落盘与节流由 store 层负责。

use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// TTL：24 小时。
pub const TTL_SECS: i64 = 24 * 3600;
/// 最多保留的条目数。
pub const MAX_ENTRIES: usize = 200;
/// 低于该速度（字节/秒）视为明显退化：64 KiB/s。
pub const DEGRADE_SPEED: f64 = 64.0 * 1024.0;
/// 采样最短耗时（秒）：低于它不足以算出可信速度。
pub const MIN_SAMPLE_SECS: f64 = 0.05;

/// 一条主机记录。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Entry {
    #[serde(default)]
    pub ewma: f64,
    #[serde(default)]
    pub samples: u32,
    #[serde(default, rename = "failureStreak")]
    pub failure_streak: u32,
    /// Unix 秒。
    #[serde(default)]
    pub updated: i64,
}

impl Default for Entry {
    fn default() -> Self {
        Self {
            ewma: 0.0,
            samples: 0,
            failure_streak: 0,
            updated: 0,
        }
    }
}

/// 主机健康度表。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct HostHealthStore {
    entries: BTreeMap<String, Entry>,
}

impl HostHealthStore {
    pub fn new() -> Self {
        Self::default()
    }

    /// 本机回环地址不参与健康度：测试与本地服务不该被熔断。
    pub fn is_local(host: &str) -> bool {
        let h = host.to_ascii_lowercase();
        h == "localhost" || h == "::1" || h.starts_with("127.")
    }

    /// 记录一次成功的传输样本（字节数 / 耗时）。
    pub fn record(&mut self, host: &str, bytes: i64, duration_secs: f64, now: i64) {
        if host.is_empty() || Self::is_local(host) || bytes <= 0 || duration_secs <= MIN_SAMPLE_SECS
        {
            return;
        }
        let speed = bytes as f64 / duration_secs;
        let e = self.entries.entry(host.to_string()).or_default();
        e.ewma = if e.samples == 0 {
            speed
        } else {
            e.ewma * 0.7 + speed * 0.3
        };
        e.samples += 1;
        e.failure_streak = 0;
        e.updated = now;
    }

    /// 记录一次失败，用于熔断。
    pub fn record_failure(&mut self, host: &str, now: i64) {
        if host.is_empty() || Self::is_local(host) {
            return;
        }
        let e = self.entries.entry(host.to_string()).or_default();
        e.failure_streak += 1;
        e.updated = now;
    }

    /// 成功完成后清除失败连击，让熔断尽快恢复。
    pub fn mark_healthy(&mut self, host: &str, now: i64) {
        if host.is_empty() || Self::is_local(host) {
            return;
        }
        if let Some(e) = self.entries.get_mut(host) {
            e.failure_streak = 0;
            e.updated = now;
        }
    }

    /// 根据健康度收紧并发连接数（熔断）。未知主机原样返回。
    pub fn suggested_connections(&mut self, host: &str, requested: usize, now: i64) -> usize {
        if host.is_empty() || Self::is_local(host) {
            return requested;
        }
        self.prune(now);
        let Some(e) = self.entries.get(host) else {
            return requested;
        };
        if now - e.updated >= TTL_SECS {
            return requested;
        }
        if e.failure_streak >= 3 {
            return 1;
        }
        if e.failure_streak == 2 {
            return requested.min(2);
        }
        if e.samples >= 2 && e.ewma < DEGRADE_SPEED {
            return requested.min(2);
        }
        requested
    }

    /// 镜像排序用的健康度惩罚（负值 = 越差），0 表示没有先验。
    pub fn penalty(&self, host: &str, now: i64) -> f64 {
        if host.is_empty() || Self::is_local(host) {
            return 0.0;
        }
        match self.entries.get(host) {
            Some(e) if now - e.updated < TTL_SECS && e.failure_streak >= 2 => {
                -(f64::from(e.failure_streak))
            }
            _ => 0.0,
        }
    }

    /// 淘汰过期条目，并按更新时间保留最新的 [`MAX_ENTRIES`] 条。
    pub fn prune(&mut self, now: i64) {
        self.entries.retain(|_, e| now - e.updated < TTL_SECS);
        if self.entries.len() > MAX_ENTRIES {
            let mut by_updated: Vec<(String, Entry)> = self
                .entries
                .iter()
                .map(|(k, v)| (k.clone(), v.clone()))
                .collect();
            by_updated.sort_by_key(|(_, e)| std::cmp::Reverse(e.updated));
            by_updated.truncate(MAX_ENTRIES);
            self.entries = by_updated.into_iter().collect();
        }
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn get(&self, host: &str) -> Option<&Entry> {
        self.entries.get(host)
    }

    /// 落盘快照（`host_health.json` 的形状：主机 → 记录）。
    pub fn snapshot(&self) -> BTreeMap<String, Entry> {
        self.entries.clone()
    }

    /// 从快照恢复，并立刻淘汰过期条目。
    pub fn from_snapshot(snapshot: BTreeMap<String, Entry>, now: i64) -> Self {
        let mut store = Self { entries: snapshot };
        store.prune(now);
        store
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: i64 = 1_700_000_000;

    #[test]
    fn ewma_uses_first_sample_then_blends() {
        let mut s = HostHealthStore::new();
        s.record("cdn.example", 1_000_000, 1.0, NOW); // 1 MB/s
        assert_eq!(s.get("cdn.example").unwrap().ewma, 1_000_000.0);
        s.record("cdn.example", 100_000, 1.0, NOW); // 100 KB/s
        // 0.7 * 1e6 + 0.3 * 1e5
        assert!((s.get("cdn.example").unwrap().ewma - 730_000.0).abs() < 1e-6);
        assert_eq!(s.get("cdn.example").unwrap().samples, 2);
    }

    #[test]
    fn rejects_local_and_degenerate_samples() {
        let mut s = HostHealthStore::new();
        for host in ["localhost", "127.0.0.1", "127.1.2.3", "::1", "LOCALHOST"] {
            s.record(host, 1000, 1.0, NOW);
            s.record_failure(host, NOW);
            assert!(s.get(host).is_none(), "{host} 不应被记录");
        }
        s.record("cdn.example", 0, 1.0, NOW);
        s.record("cdn.example", 100, 0.01, NOW); // 耗时太短
        s.record("", 100, 1.0, NOW);
        assert!(s.is_empty());
    }

    #[test]
    fn circuit_breaker_tightens_connections() {
        let mut s = HostHealthStore::new();
        // 未知主机原样返回。
        assert_eq!(s.suggested_connections("cdn.example", 8, NOW), 8);

        s.record_failure("cdn.example", NOW);
        assert_eq!(s.suggested_connections("cdn.example", 8, NOW), 8);
        s.record_failure("cdn.example", NOW);
        assert_eq!(s.suggested_connections("cdn.example", 8, NOW), 2);
        s.record_failure("cdn.example", NOW);
        assert_eq!(s.suggested_connections("cdn.example", 8, NOW), 1);

        // 成功后恢复。
        s.mark_healthy("cdn.example", NOW);
        assert_eq!(s.suggested_connections("cdn.example", 8, NOW), 8);
    }

    #[test]
    fn degraded_speed_caps_at_two() {
        let mut s = HostHealthStore::new();
        s.record("slow.example", 10_000, 1.0, NOW); // 10 KB/s
        assert_eq!(
            s.suggested_connections("slow.example", 8, NOW),
            8,
            "单个样本不足以判定"
        );
        s.record("slow.example", 10_000, 1.0, NOW);
        assert_eq!(s.suggested_connections("slow.example", 8, NOW), 2);
        // 已经只有 1 条连接时不会被「放大」。
        assert_eq!(s.suggested_connections("slow.example", 1, NOW), 1);
    }

    #[test]
    fn penalty_needs_two_failures_and_fresh_entry() {
        let mut s = HostHealthStore::new();
        assert_eq!(s.penalty("cdn.example", NOW), 0.0);
        s.record_failure("cdn.example", NOW);
        assert_eq!(s.penalty("cdn.example", NOW), 0.0);
        s.record_failure("cdn.example", NOW);
        assert_eq!(s.penalty("cdn.example", NOW), -2.0);
        s.record_failure("cdn.example", NOW);
        assert_eq!(s.penalty("cdn.example", NOW), -3.0);
        // 过期后惩罚消失。
        assert_eq!(s.penalty("cdn.example", NOW + TTL_SECS), 0.0);
        // 本机不参与。
        assert_eq!(s.penalty("localhost", NOW), 0.0);
    }

    #[test]
    fn prune_drops_expired_and_caps_entries() {
        let mut s = HostHealthStore::new();
        s.record("old.example", 1000, 1.0, NOW - TTL_SECS - 1);
        s.record("new.example", 1000, 1.0, NOW);
        s.prune(NOW);
        assert!(s.get("old.example").is_none());
        assert!(s.get("new.example").is_some());

        let mut s = HostHealthStore::new();
        for i in 0..(MAX_ENTRIES + 50) {
            s.record(&format!("h{i}.example"), 1000, 1.0, NOW + i as i64);
        }
        s.prune(NOW + 1000);
        assert_eq!(s.len(), MAX_ENTRIES);
        // 保留的是最新的那些。
        assert!(s.get(&format!("h{}.example", MAX_ENTRIES + 49)).is_some());
        assert!(s.get("h0.example").is_none());
    }

    #[test]
    fn snapshot_round_trip_keeps_disk_shape() {
        let mut s = HostHealthStore::new();
        s.record("cdn.example", 1_000_000, 1.0, NOW);
        s.record_failure("bad.example", NOW);
        let json = serde_json::to_string(&s.snapshot()).unwrap();
        assert!(json.contains("\"failureStreak\""));
        let decoded: BTreeMap<String, Entry> = serde_json::from_str(&json).unwrap();
        let restored = HostHealthStore::from_snapshot(decoded, NOW);
        assert_eq!(restored, s);

        // 过期快照在恢复时被淘汰。
        let stale = HostHealthStore::from_snapshot(s.snapshot(), NOW + TTL_SECS + 1);
        assert!(stale.is_empty());
    }
}
