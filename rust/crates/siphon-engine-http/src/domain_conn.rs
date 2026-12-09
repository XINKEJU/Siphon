//! 域名连接数策略缓存（FluxDown `domain_conn_caps` 模型）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift`。
//!
//! 两类学习：
//! - **负向**（`cap`）：服务器拒绝了我们的连接数（403/429）→ 记住更低的上限；
//! - **正向**（`hint`）：某个连接数干净地跑完了一次下载 → 记住它。
//!
//! 与 Swift 版的差异：不读写 `UserDefaults`；快照由调用方进出（形状不变）。
//! 另：Swift 源码里有**两个同名重载** `learnedCaps()`（一个返回 `connections`，
//! 一个返回 `cap`），这里拆成两个明确的方法，避免调用点靠标签猜语义。

use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// TTL：24 小时。
pub const TTL_SECS: i64 = 86_400;

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Entry {
    /// 负向学习：拒绝多连接的服务器。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cap: Option<i32>,
    /// 正向学习：曾经跑通的连接数。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hint: Option<i32>,
    /// Unix 秒。
    #[serde(default)]
    pub updated: i64,
}

/// 设置页「连接 → 例外」里展示的一条自动学习结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LearnedCap {
    pub host: String,
    pub connections: i32,
}

/// 域名连接数策略。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct DomainConnPolicy {
    table: BTreeMap<String, Entry>,
}

impl DomainConnPolicy {
    pub fn new() -> Self {
        Self::default()
    }

    fn is_fresh(e: &Entry, now: i64) -> bool {
        now - e.updated < TTL_SECS
    }

    /// 实际允许的连接数上限。
    pub fn effective_max(&self, host: &str, requested: i32, now: i64) -> i32 {
        if host.is_empty() {
            return requested;
        }
        let Some(e) = self.table.get(host) else {
            return requested;
        };
        if !Self::is_fresh(e, now) {
            return requested;
        }
        let mut v = requested;
        if let Some(cap) = e.cap {
            v = v.min(cap.max(1));
        }
        v.max(1)
    }

    /// 服务器拒绝了我们的连接数（403/429）：记住更低的上限。
    ///
    /// 上限只降不升：`min(attempted - 1, 已有 cap)`。
    pub fn record_rejection(&mut self, host: &str, attempted: i32, now: i64) {
        if host.is_empty() {
            return;
        }
        let e = self.table.entry(host.to_string()).or_default();
        let candidate = (attempted - 1).max(1);
        e.cap = Some(match e.cap {
            Some(existing) => candidate.min(existing),
            None => candidate,
        });
        e.updated = now;
    }

    /// 一次下载用 N 条连接干净跑完：记住这个提示。
    pub fn record_success(&mut self, host: &str, connections: i32, now: i64) {
        if host.is_empty() {
            return;
        }
        let e = self.table.entry(host.to_string()).or_default();
        e.hint = Some(e.hint.unwrap_or(0).max(connections));
        e.updated = now;
    }

    /// 引擎自己学到的**上限**（设置页的「(auto)」行）。只返回新鲜且负向学到的项。
    pub fn learned_caps(&self, now: i64) -> Vec<LearnedCap> {
        self.table
            .iter()
            .filter(|(_, e)| Self::is_fresh(e, now))
            .filter_map(|(host, e)| {
                e.cap.map(|cap| LearnedCap {
                    host: host.clone(),
                    connections: cap.max(1),
                })
            })
            .collect()
    }

    /// 引擎学到的**连接数**（上限优先，否则用提示）。对应 Swift 的另一个重载。
    pub fn learned_connections(&self, now: i64) -> Vec<LearnedCap> {
        self.table
            .iter()
            .filter(|(_, e)| Self::is_fresh(e, now))
            .filter_map(|(host, e)| {
                let connections = match (e.cap, e.hint) {
                    (Some(cap), _) => cap.max(1),
                    (None, Some(hint)) if hint > 0 => hint,
                    _ => return None,
                };
                Some(LearnedCap {
                    host: host.clone(),
                    connections,
                })
            })
            .collect()
    }

    pub fn snapshot(&self) -> BTreeMap<String, Entry> {
        self.table.clone()
    }

    pub fn from_snapshot(table: BTreeMap<String, Entry>) -> Self {
        Self { table }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: i64 = 1_700_000_000;

    #[test]
    fn unknown_host_returns_requested() {
        let p = DomainConnPolicy::new();
        assert_eq!(p.effective_max("cdn.example", 8, NOW), 8);
        assert_eq!(p.effective_max("", 8, NOW), 8);
    }

    #[test]
    fn rejection_lowers_cap_and_never_raises_it() {
        let mut p = DomainConnPolicy::new();
        p.record_rejection("cdn.example", 8, NOW);
        assert_eq!(p.effective_max("cdn.example", 8, NOW), 7);
        p.record_rejection("cdn.example", 4, NOW);
        assert_eq!(p.effective_max("cdn.example", 8, NOW), 3);
        // 一次更大的尝试不会把上限抬回去。
        p.record_rejection("cdn.example", 16, NOW);
        assert_eq!(p.effective_max("cdn.example", 8, NOW), 3);
        // 下限是 1。
        p.record_rejection("cdn.example", 1, NOW);
        assert_eq!(p.effective_max("cdn.example", 8, NOW), 1);
    }

    #[test]
    fn requested_below_cap_is_respected() {
        let mut p = DomainConnPolicy::new();
        p.record_rejection("cdn.example", 8, NOW);
        assert_eq!(p.effective_max("cdn.example", 2, NOW), 2);
        // 结果永远不小于 1。
        assert_eq!(p.effective_max("cdn.example", 0, NOW), 1);
    }

    #[test]
    fn success_records_hint_without_touching_cap() {
        let mut p = DomainConnPolicy::new();
        p.record_success("cdn.example", 8, NOW);
        p.record_success("cdn.example", 4, NOW);
        assert_eq!(
            p.effective_max("cdn.example", 16, NOW),
            16,
            "提示不限制上限"
        );
        assert_eq!(p.learned_caps(NOW), vec![]);
        assert_eq!(
            p.learned_connections(NOW),
            vec![LearnedCap {
                host: "cdn.example".into(),
                connections: 8
            }]
        );
    }

    #[test]
    fn stale_entries_are_ignored() {
        let mut p = DomainConnPolicy::new();
        p.record_rejection("cdn.example", 8, NOW);
        assert_eq!(p.effective_max("cdn.example", 8, NOW + TTL_SECS), 8);
        assert!(p.learned_caps(NOW + TTL_SECS).is_empty());
    }

    #[test]
    fn learned_lists_are_sorted_by_host() {
        let mut p = DomainConnPolicy::new();
        p.record_rejection("z.example", 8, NOW);
        p.record_rejection("a.example", 4, NOW);
        p.record_success("m.example", 6, NOW);
        let caps = p.learned_caps(NOW);
        assert_eq!(
            caps.iter().map(|c| c.host.as_str()).collect::<Vec<_>>(),
            vec!["a.example", "z.example"]
        );
        let all = p.learned_connections(NOW);
        assert_eq!(
            all.iter().map(|c| c.host.as_str()).collect::<Vec<_>>(),
            vec!["a.example", "m.example", "z.example"]
        );
        assert_eq!(all[1].connections, 6);
    }

    #[test]
    fn snapshot_round_trip() {
        let mut p = DomainConnPolicy::new();
        p.record_rejection("cdn.example", 8, NOW);
        p.record_success("other.example", 4, NOW);
        let json = serde_json::to_string(&p.snapshot()).unwrap();
        let decoded: BTreeMap<String, Entry> = serde_json::from_str(&json).unwrap();
        assert_eq!(DomainConnPolicy::from_snapshot(decoded), p);
    }
}
