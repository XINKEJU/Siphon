//! 按速度驱动的镜像 / 源选择（aria2 `AdaptiveURISelector` 模型）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/MirrorSelector.swift`。
//!
//! 记录每个源 URL 的分段吞吐 EWMA 与失败次数。HTTP 引擎用它做两件事：
//! (a) 排好故障转移链的顺序；(b) 把分段 worker 分配到各镜像，让最快的源拿最多
//! 的活。知识只在内存里、带 TTL：会话内跨任务存活（与 [`crate::domain_conn`] 一样），
//! 但绝不跨进程。
//!
//! 与 Swift 版的差异：Swift 版通过 `HostHealthStore.shared` 单例取主机先验；
//! 这里把 `&HostHealthStore` 作为参数传入，避免隐式全局状态。

use crate::host_health::HostHealthStore;
use std::collections::BTreeMap;

/// 主机级失败先验的权重：让「连续失败过的源」压过任何吞吐差异。
pub const HOST_PENALTY_WEIGHT: f64 = 1_000_000_000.0;
/// 内存知识的 TTL：1 小时。
pub const TTL_SECS: i64 = 3_600;
/// 采样最短耗时（秒）。
pub const MIN_SAMPLE_SECS: f64 = 0.05;

#[derive(Debug, Clone, PartialEq)]
struct Entry {
    /// 字节/秒。
    ewma: f64,
    failures: u32,
    samples: u32,
    /// Unix 秒。
    updated: i64,
}

/// 镜像选择器。
#[derive(Debug, Clone, Default)]
pub struct MirrorSelector {
    table: BTreeMap<String, Entry>,
}

impl MirrorSelector {
    pub fn new() -> Self {
        Self::default()
    }

    /// 候选按最优在前排序。**稳定**：同分保持输入顺序（Metalink 或镜像列表的
    /// 文档/优先级顺序）。
    ///
    /// 镜像是用户提供的，排序前**不去重**；重复 URL 以第一次出现的分数为准。
    pub fn ranked(&self, candidates: &[String], health: &HostHealthStore, now: i64) -> Vec<String> {
        let mut scores: BTreeMap<&str, f64> = BTreeMap::new();
        for url in candidates {
            scores
                .entry(url.as_str())
                .or_insert_with(|| self.score(url, health, now));
        }
        let mut indexed: Vec<(usize, &String)> = candidates.iter().enumerate().collect();
        indexed.sort_by(|a, b| {
            let (sa, sb) = (scores[a.1.as_str()], scores[b.1.as_str()]);
            if sa == sb {
                a.0.cmp(&b.0)
            } else {
                sb.partial_cmp(&sa).unwrap_or(std::cmp::Ordering::Equal)
            }
        });
        indexed.into_iter().map(|(_, url)| url.clone()).collect()
    }

    /// 原始分数，供外部多准则选择使用（越高越好）。负值 = 观察到失败；0 = 未测试。
    pub fn score(&self, url: &str, health: &HostHealthStore, now: i64) -> f64 {
        // 主机级失败先验（跨任务、跨重启）参与排序。
        let host_penalty = health.penalty(host_of(url), now) * HOST_PENALTY_WEIGHT;
        let Some(e) = self.table.get(url) else {
            return host_penalty;
        };
        if now - e.updated >= TTL_SECS {
            return host_penalty;
        }
        if e.failures > 0 {
            return host_penalty - f64::from(e.failures);
        }
        host_penalty + e.ewma
    }

    /// 记录一次成功样本。样本太短或字节数为 0 时忽略。
    pub fn record(&mut self, url: &str, bytes: i64, duration_secs: f64, now: i64) {
        if bytes <= 0 || duration_secs <= MIN_SAMPLE_SECS {
            return;
        }
        let speed = bytes as f64 / duration_secs;
        let e = self.table.entry(url.to_string()).or_insert(Entry {
            ewma: 0.0,
            failures: 0,
            samples: 0,
            updated: now,
        });
        e.ewma = if e.samples == 0 {
            speed
        } else {
            e.ewma * 0.7 + speed * 0.3
        };
        e.samples += 1;
        e.failures = 0;
        e.updated = now;
    }

    pub fn record_failure(&mut self, url: &str, now: i64) {
        let e = self.table.entry(url.to_string()).or_insert(Entry {
            ewma: 0.0,
            failures: 0,
            samples: 0,
            updated: now,
        });
        e.failures += 1;
        e.updated = now;
    }

    pub fn len(&self) -> usize {
        self.table.len()
    }

    pub fn is_empty(&self) -> bool {
        self.table.is_empty()
    }
}

/// 一个可供分段下载的源：URL + 已按该源 origin 重定界过的请求头。
///
/// 移植自 Swift `MirrorEndpoint`（`HTTPDownloadEngine.swift`）。primary 与每个
/// 通过探测的镜像各占一个端点；镜像的 `headers` 已经过 [`credential_scope::headers`]
/// 过滤，绝不会把 primary 的 `Authorization` / `Cookie` 发给第三方主机。
///
/// [`credential_scope::headers`]: siphon_protocols::credential_scope::headers
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct MirrorEndpoint {
    pub url: String,
    pub headers: Vec<(String, String)>,
}

impl MirrorEndpoint {
    pub fn new(url: impl Into<String>, headers: Vec<(String, String)>) -> Self {
        Self {
            url: url.into(),
            headers,
        }
    }

    /// 该端点的主机名（供 `HostHealthStore` 记账）。
    pub fn host(&self) -> &str {
        host_of(&self.url)
    }
}

/// 加权最小连接选源（aria2 `AdaptiveURISelector` / Swift `pickEndpoint`）。
///
/// 选 `score(url) / (1 + usage[url])` 最大的端点：观测速度越高越优先，但活跃
/// 连接堆积后分母变大，自动把后续分段分散到其他源。未测试源 `score = 0`，
/// 同分时保持输入顺序（primary 在前），与 Swift `endpoints[0]` 兜底一致。
///
/// `usage` 由调用方（worker 池）维护：认领分段时 +1，传输结束（成功或失败）时 -1。
/// 选择本身是纯函数，便于离线验证权重与分散行为。
pub fn pick_endpoint(
    endpoints: &[MirrorEndpoint],
    usage: &BTreeMap<String, usize>,
    selector: &MirrorSelector,
    health: &HostHealthStore,
    now: i64,
) -> usize {
    debug_assert!(!endpoints.is_empty(), "至少要有 primary 一个端点");
    let mut best = 0usize;
    let mut best_score = f64::NEG_INFINITY;
    for (i, ep) in endpoints.iter().enumerate() {
        let active = usage.get(&ep.url).copied().unwrap_or(0) as f64;
        let s = selector.score(&ep.url, health, now) / (1.0 + active);
        if s > best_score {
            best_score = s;
            best = i;
        }
    }
    best
}

/// 从 URL 里取主机名（不含端口与用户信息）。
///
/// 刻意手写而不引入 `url` crate：这里只需要「scheme://[userinfo@]host[:port]」
/// 这一种形状，解析失败时返回空串（调用方按「无主机」处理）。
pub fn host_of(url: &str) -> &str {
    let rest = match url.find("://") {
        Some(i) => &url[i + 3..],
        None => return "",
    };
    let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
    let host_port = authority.rsplit('@').next().unwrap_or(authority);
    // IPv6 字面量：`[::1]:8080`。
    if let Some(stripped) = host_port.strip_prefix('[') {
        return stripped.split(']').next().unwrap_or("");
    }
    host_port.split(':').next().unwrap_or("")
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: i64 = 1_700_000_000;

    fn urls(v: &[&str]) -> Vec<String> {
        v.iter().map(|s| s.to_string()).collect()
    }

    #[test]
    fn host_extraction() {
        assert_eq!(host_of("https://cdn.example.com/a"), "cdn.example.com");
        assert_eq!(host_of("https://cdn.example.com:8443/a"), "cdn.example.com");
        assert_eq!(host_of("https://u:p@cdn.example.com/a"), "cdn.example.com");
        assert_eq!(host_of("http://[::1]:8080/a"), "::1");
        assert_eq!(host_of("https://cdn.example.com"), "cdn.example.com");
        assert_eq!(host_of("not-a-url"), "");
        assert_eq!(host_of(""), "");
    }

    #[test]
    fn untested_candidates_keep_input_order() {
        let sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        let c = urls(&["https://a/x", "https://b/x", "https://c/x"]);
        assert_eq!(sel.ranked(&c, &health, NOW), c);
    }

    #[test]
    fn faster_mirror_ranks_first() {
        let mut sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        sel.record("https://slow/x", 100_000, 1.0, NOW);
        sel.record("https://fast/x", 5_000_000, 1.0, NOW);
        let c = urls(&["https://slow/x", "https://fast/x"]);
        assert_eq!(
            sel.ranked(&c, &health, NOW),
            urls(&["https://fast/x", "https://slow/x"])
        );
    }

    #[test]
    fn equal_scores_are_stable() {
        let mut sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        sel.record("https://a/x", 1_000_000, 1.0, NOW);
        sel.record("https://b/x", 1_000_000, 1.0, NOW);
        let c = urls(&["https://a/x", "https://b/x"]);
        assert_eq!(sel.ranked(&c, &health, NOW), c);
    }

    #[test]
    fn failures_demote_but_do_not_erase_speed_knowledge() {
        let mut sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        sel.record("https://a/x", 5_000_000, 1.0, NOW);
        sel.record("https://b/x", 1_000_000, 1.0, NOW);
        sel.record_failure("https://a/x", NOW);
        // a 失败一次后分数 = -1，b 保持 1e6。
        assert_eq!(sel.score("https://a/x", &health, NOW), -1.0);
        let c = urls(&["https://a/x", "https://b/x"]);
        assert_eq!(
            sel.ranked(&c, &health, NOW),
            urls(&["https://b/x", "https://a/x"])
        );
        // 再次成功后恢复。
        sel.record("https://a/x", 5_000_000, 1.0, NOW);
        assert!(sel.score("https://a/x", &health, NOW) > 0.0);
    }

    #[test]
    fn host_penalty_dominates_throughput() {
        let mut sel = MirrorSelector::new();
        let mut health = HostHealthStore::new();
        sel.record("https://bad-host/x", 100_000_000, 1.0, NOW);
        sel.record("https://good-host/x", 1_000, 1.0, NOW);
        health.record_failure("bad-host", NOW);
        health.record_failure("bad-host", NOW);
        let c = urls(&["https://bad-host/x", "https://good-host/x"]);
        assert_eq!(
            sel.ranked(&c, &health, NOW),
            urls(&["https://good-host/x", "https://bad-host/x"])
        );
        assert!(sel.score("https://bad-host/x", &health, NOW) < -1e9);
    }

    #[test]
    fn stale_knowledge_falls_back_to_host_prior() {
        let mut sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        sel.record("https://a/x", 5_000_000, 1.0, NOW);
        assert_eq!(sel.score("https://a/x", &health, NOW + TTL_SECS), 0.0);
    }

    #[test]
    fn duplicate_candidates_use_first_score_and_keep_order() {
        let mut sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        sel.record("https://a/x", 1_000, 1.0, NOW);
        let c = urls(&["https://a/x", "https://a/x", "https://b/x"]);
        // 重复项不去重，两次都排在未测试的 b 之后，且彼此保持输入顺序。
        assert_eq!(
            sel.ranked(&c, &health, NOW),
            urls(&["https://a/x", "https://a/x", "https://b/x"])
        );
    }

    #[test]
    fn degenerate_samples_are_ignored() {
        let mut sel = MirrorSelector::new();
        sel.record("https://a/x", 0, 1.0, NOW);
        sel.record("https://a/x", 100, 0.01, NOW);
        assert!(sel.is_empty());
    }

    fn endpoints(v: &[&str]) -> Vec<MirrorEndpoint> {
        v.iter()
            .map(|u| MirrorEndpoint::new(*u, Vec::new()))
            .collect()
    }

    #[test]
    fn endpoint_host_uses_host_of() {
        let ep = MirrorEndpoint::new("https://u:p@cdn.example.com:8443/a", Vec::new());
        assert_eq!(ep.host(), "cdn.example.com");
    }

    #[test]
    fn single_endpoint_is_picked_without_selector() {
        let eps = endpoints(&["https://a/x"]);
        let usage = BTreeMap::new();
        let sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        assert_eq!(pick_endpoint(&eps, &usage, &sel, &health, NOW), 0);
    }

    #[test]
    fn untested_endpoints_pick_primary_first() {
        // 全部 score=0 → 同分保持输入顺序（primary 在前），对齐 Swift。
        let eps = endpoints(&["https://primary/x", "https://m1/x", "https://m2/x"]);
        let usage = BTreeMap::new();
        let sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        assert_eq!(pick_endpoint(&eps, &usage, &sel, &health, NOW), 0);
    }

    #[test]
    fn fastest_endpoint_wins_when_idle() {
        let eps = endpoints(&["https://slow/x", "https://fast/x"]);
        let mut sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        sel.record("https://slow/x", 100_000, 1.0, NOW);
        sel.record("https://fast/x", 5_000_000, 1.0, NOW);
        let usage = BTreeMap::new();
        assert_eq!(pick_endpoint(&eps, &usage, &sel, &health, NOW), 1);
    }

    #[test]
    fn active_connections_spread_load_to_slower_mirror() {
        // 快源已有 20 个活跃连接：score/(1+20) 会跌到慢源之下。
        let eps = endpoints(&["https://fast/x", "https://slow/x"]);
        let mut sel = MirrorSelector::new();
        let health = HostHealthStore::new();
        sel.record("https://fast/x", 5_000_000, 1.0, NOW);
        sel.record("https://slow/x", 500_000, 1.0, NOW);
        let mut usage = BTreeMap::new();
        usage.insert("https://fast/x".to_string(), 20);
        assert_eq!(
            pick_endpoint(&eps, &usage, &sel, &health, NOW),
            1,
            "快源连接堆积后应把新分段分给慢源"
        );
        // 连接释放后重新回到快源。
        usage.remove("https://fast/x");
        assert_eq!(pick_endpoint(&eps, &usage, &sel, &health, NOW), 0);
    }

    #[test]
    fn failed_host_is_not_picked() {
        let eps = endpoints(&["https://good/x", "https://bad/x"]);
        let mut sel = MirrorSelector::new();
        let mut health = HostHealthStore::new();
        sel.record("https://bad/x", 5_000_000, 1.0, NOW);
        sel.record("https://good/x", 100_000, 1.0, NOW);
        health.record_failure("bad", NOW);
        health.record_failure("bad", NOW);
        let usage = BTreeMap::new();
        assert_eq!(pick_endpoint(&eps, &usage, &sel, &health, NOW), 0);
    }
}
