//! 每主机连接数 / 带宽 / 身份覆盖（AB Download Manager `PerHostSettingsManager`）。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/PerHostSettings.swift`。
//! 让用户只调某一个主机而不动全局策略：给不稳定的 CDN 限 2 条连接、给快镜像
//! 放宽上限、或固定某个站点要求的 User-Agent。
//!
//! 与 Swift 版的差异：
//! - 不读写 `UserDefaults`；规则列表由调用方进出（形状不变）。
//! - `id` 由调用方生成（Swift 用 `UUID()`），本模块不引入随机数依赖。
//! - **修正了 Swift 版的通配符匹配缺陷**：`rule(for:)` 用
//!   `h.hasSuffix(domain)`，因此 `*.example.com` 会误命中 `notexample.com`。
//!   这里按 `SiteRuleStore` 的正确写法判定（等于域名本身，或以 `.域名` 结尾）。

use serde::{Deserialize, Serialize};

/// 一条每主机规则。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PerHostRule {
    pub id: String,
    /// `example.com` 或 `*.example.com`。
    pub host: String,
    #[serde(rename = "maxConnections")]
    pub max_connections: i32,
    /// 字节/秒；0 = 不限速。
    #[serde(rename = "speedLimitBytesPerSec")]
    pub speed_limit_bytes_per_sec: i64,
    #[serde(rename = "userAgent")]
    pub user_agent: String,
}

impl PerHostRule {
    pub fn new(id: impl Into<String>, host: impl Into<String>) -> Self {
        Self {
            id: id.into(),
            host: host.into(),
            max_connections: 8,
            speed_limit_bytes_per_sec: 0,
            user_agent: String::new(),
        }
    }
}

/// 规则集合。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct PerHostSettings {
    rules: Vec<PerHostRule>,
}

impl PerHostSettings {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn from_rules(rules: Vec<PerHostRule>) -> Self {
        Self { rules }
    }

    pub fn rules(&self) -> &[PerHostRule] {
        &self.rules
    }

    /// 最匹配的规则：先精确匹配，再 `*.domain` 通配后缀。
    pub fn rule_for(&self, host: &str) -> Option<&PerHostRule> {
        let h = host.to_ascii_lowercase();
        if let Some(exact) = self
            .rules
            .iter()
            .find(|r| r.host.to_ascii_lowercase() == h)
        {
            return Some(exact);
        }
        self.rules.iter().find(|r| {
            let pattern = r.host.to_ascii_lowercase();
            match pattern.strip_prefix("*.") {
                // 必须落在标签边界上：`notexample.com` 不是 `*.example.com`。
                Some(domain) => h == domain || h.ends_with(&format!(".{domain}")),
                None => false,
            }
        })
    }

    /// 插入或更新：先按 `id`，再按主机名（大小写不敏感），否则追加。
    pub fn upsert(&mut self, rule: PerHostRule) {
        if let Some(i) = self.rules.iter().position(|r| r.id == rule.id) {
            self.rules[i] = rule;
        } else if let Some(i) = self
            .rules
            .iter()
            .position(|r| r.host.to_ascii_lowercase() == rule.host.to_ascii_lowercase())
        {
            self.rules[i] = rule;
        } else {
            self.rules.push(rule);
        }
    }

    pub fn remove(&mut self, id: &str) {
        self.rules.retain(|r| r.id != id);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn settings() -> PerHostSettings {
        PerHostSettings::from_rules(vec![
            PerHostRule::new("1", "example.com"),
            PerHostRule::new("2", "*.cdn.net"),
        ])
    }

    #[test]
    fn exact_match_wins_over_wildcard() {
        let s = settings();
        assert_eq!(s.rule_for("example.com").unwrap().id, "1");
        assert_eq!(s.rule_for("EXAMPLE.COM").unwrap().id, "1");
    }

    #[test]
    fn wildcard_matches_apex_and_subdomains_only() {
        let s = settings();
        assert_eq!(s.rule_for("cdn.net").unwrap().id, "2");
        assert_eq!(s.rule_for("a.cdn.net").unwrap().id, "2");
        assert_eq!(s.rule_for("a.b.cdn.net").unwrap().id, "2");
        // Swift 版会误命中这一条（缺标签边界）。
        assert!(s.rule_for("notcdn.net").is_none());
        assert!(s.rule_for("unknown.example.org").is_none());
    }

    #[test]
    fn upsert_by_id_then_host() {
        let mut s = settings();
        let mut updated = PerHostRule::new("1", "example.com");
        updated.max_connections = 2;
        s.upsert(updated.clone());
        assert_eq!(s.rules().len(), 2);
        assert_eq!(s.rule_for("example.com").unwrap().max_connections, 2);

        // 新 id 但同主机 → 替换而不是追加。
        let mut same_host = PerHostRule::new("9", "Example.com");
        same_host.max_connections = 4;
        s.upsert(same_host);
        assert_eq!(s.rules().len(), 2);
        assert_eq!(s.rule_for("example.com").unwrap().max_connections, 4);

        // 全新主机 → 追加。
        s.upsert(PerHostRule::new("3", "other.test"));
        assert_eq!(s.rules().len(), 3);
    }

    #[test]
    fn remove_by_id() {
        let mut s = settings();
        s.remove("1");
        assert_eq!(s.rules().len(), 1);
        assert!(s.rule_for("example.com").is_none());
        s.remove("missing");
        assert_eq!(s.rules().len(), 1);
    }

    #[test]
    fn round_trips_through_json() {
        let s = settings();
        let json = serde_json::to_string(&s).unwrap();
        assert!(json.contains("\"maxConnections\""));
        assert!(json.contains("\"speedLimitBytesPerSec\""));
        assert_eq!(serde_json::from_str::<PerHostSettings>(&json).unwrap(), s);
    }
}
