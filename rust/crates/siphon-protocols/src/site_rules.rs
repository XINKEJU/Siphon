//! 每站点的请求头与文件名规则。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/SiteRuleStore.swift`。
//!
//! [`crate::per_host`] 已经管连接数 / 限速 / User-Agent；这里管请求的**来源侧**：
//! 必需的 `Referer`、额外的防盗链头、文件名前缀/后缀。
//!
//! 规则只**填空**：调用方（浏览器扩展、添加任务表单、插件）显式给的头永不被覆盖。

use crate::uri::Uri;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// 一条站点规则。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct SiteRule {
    #[serde(default)]
    pub id: String,
    /// `example.com` 或 `*.example.com`（通配符同时匹配裸域）。
    #[serde(default)]
    pub host: String,
    #[serde(default)]
    pub referer: String,
    #[serde(default, rename = "userAgent")]
    pub user_agent: String,
    #[serde(default, rename = "filenamePrefix")]
    pub filename_prefix: String,
    /// 插在扩展名之前，例如 `clip` → `clip [siphon].mp4`。
    #[serde(default, rename = "filenameSuffix")]
    pub filename_suffix: String,
    #[serde(default, rename = "extraHeaders")]
    pub extra_headers: BTreeMap<String, String>,
}

impl SiteRule {
    pub fn new(id: impl Into<String>, host: impl Into<String>) -> Self {
        Self {
            id: id.into(),
            host: host.into(),
            ..Self::default()
        }
    }
}

/// 规则集合。字段全部 `#[serde(default)]`，因此缺键的旧/新文件都能读。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct SiteRuleStore {
    rules: Vec<SiteRule>,
}

impl SiteRuleStore {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn from_rules(rules: Vec<SiteRule>) -> Self {
        Self { rules }
    }

    pub fn rules(&self) -> &[SiteRule] {
        &self.rules
    }

    /// 最匹配：精确主机，其次**最长**的 `*.domain` 模式。
    pub fn rule_for_host(&self, host: &str) -> Option<&SiteRule> {
        let h = host.trim().to_ascii_lowercase();
        if h.is_empty() {
            return None;
        }
        if let Some(exact) = self.rules.iter().find(|r| r.host.to_ascii_lowercase() == h) {
            return Some(exact);
        }
        let mut wildcards: Vec<&SiteRule> = self
            .rules
            .iter()
            .filter(|r| r.host.starts_with("*."))
            .collect();
        // 长的在前：`*.a.example.com` 优先于 `*.example.com`。
        wildcards.sort_by_key(|r| std::cmp::Reverse(r.host.chars().count()));
        wildcards.into_iter().find(|r| {
            let domain = r.host[2..].to_ascii_lowercase();
            h == domain || h.ends_with(&format!(".{domain}"))
        })
    }

    pub fn rule_for(&self, url: &Uri) -> Option<&SiteRule> {
        self.rule_for_host(url.host())
    }

    /// 插入或更新：先按 `id`，再按非空主机名（大小写不敏感），否则追加。
    pub fn upsert(&mut self, rule: SiteRule) {
        if let Some(i) = self.rules.iter().position(|r| r.id == rule.id) {
            self.rules[i] = rule;
        } else if !rule.host.is_empty()
            && let Some(i) = self
                .rules
                .iter()
                .position(|r| r.host.eq_ignore_ascii_case(&rule.host))
        {
            self.rules[i] = rule;
        } else {
            self.rules.push(rule);
        }
    }

    pub fn remove(&mut self, id: &str) {
        self.rules.retain(|r| r.id != id);
    }

    pub fn replace_all(&mut self, rules: Vec<SiteRule>) {
        self.rules = rules;
    }

    /// 补上调用方没给的头。键的比较大小写不敏感。
    pub fn enriched_options(
        &self,
        options: &[(String, String)],
        url: &Uri,
    ) -> Vec<(String, String)> {
        let Some(rule) = self.rule_for(url) else {
            return options.to_vec();
        };
        let mut out = options.to_vec();
        let present: Vec<String> = options
            .iter()
            .map(|(k, _)| k.to_ascii_lowercase())
            .collect();
        let has = |name: &str| present.iter().any(|k| k == name);

        if !rule.referer.is_empty() && !has("referer") {
            out.push(("Referer".to_string(), rule.referer.clone()));
        }
        if !rule.user_agent.is_empty() && !has("user-agent") {
            out.push(("User-Agent".to_string(), rule.user_agent.clone()));
        }
        for (key, value) in &rule.extra_headers {
            let k = key.trim();
            if k.is_empty() || value.is_empty() {
                continue;
            }
            if !has(&k.to_ascii_lowercase()) {
                out.push((k.to_string(), value.clone()));
            }
        }
        out
    }

    /// 在扩展名之前套上文件名前缀/后缀。
    pub fn adjusted_file_name(&self, name: &str, url: &Uri) -> String {
        let Some(rule) = self.rule_for(url) else {
            return name.to_string();
        };
        if rule.filename_prefix.is_empty() && rule.filename_suffix.is_empty() {
            return name.to_string();
        }
        let (base, ext) = split_extension(name);
        let adjusted = format!("{}{}{}", rule.filename_prefix, base, rule.filename_suffix);
        if ext.is_empty() {
            adjusted
        } else {
            format!("{adjusted}.{ext}")
        }
    }
}

/// 拆成 `(无扩展名的部分, 扩展名)`。只有最后一个路径分量里的最后一个点算数，
/// 且以点开头的隐藏文件名不视为扩展名。
fn split_extension(name: &str) -> (&str, &str) {
    let file_start = name.rfind('/').map_or(0, |i| i + 1);
    let file = &name[file_start..];
    match file.rfind('.') {
        Some(i) if i > 0 && file_start + i + 1 < name.len() => {
            (&name[..file_start + i], &name[file_start + i + 1..])
        }
        _ => (name, ""),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn store() -> SiteRuleStore {
        let mut r1 = SiteRule::new("1", "example.com");
        r1.referer = "https://example.com/".into();
        r1.user_agent = "SiteUA/1.0".into();
        r1.filename_prefix = "clip ".into();
        r1.filename_suffix = " [siphon]".into();
        r1.extra_headers.insert("X-Token".into(), "abc".into());
        r1.extra_headers.insert("  ".into(), "ignored".into());
        r1.extra_headers.insert("X-Empty".into(), String::new());

        let mut r2 = SiteRule::new("2", "*.example.com");
        r2.referer = "https://wild.example.com/".into();

        let mut r3 = SiteRule::new("3", "*.a.example.com");
        r3.referer = "https://deep/".into();

        SiteRuleStore::from_rules(vec![r1, r2, r3])
    }

    fn u(s: &str) -> Uri {
        Uri::parse(s).unwrap()
    }

    fn get<'a>(opts: &'a [(String, String)], name: &str) -> Option<&'a str> {
        opts.iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    }

    #[test]
    fn exact_then_longest_wildcard() {
        let s = store();
        assert_eq!(s.rule_for_host("example.com").unwrap().id, "1");
        assert_eq!(s.rule_for_host("EXAMPLE.COM").unwrap().id, "1");
        assert_eq!(s.rule_for_host("b.example.com").unwrap().id, "2");
        // 更长的通配符优先。
        assert_eq!(s.rule_for_host("x.a.example.com").unwrap().id, "3");
        // 通配符也匹配裸域。
        assert_eq!(s.rule_for_host("a.example.com").unwrap().id, "3");
        assert!(s.rule_for_host("notexample.com").is_none());
        assert!(s.rule_for_host("  ").is_none());
    }

    #[test]
    fn rules_only_fill_gaps() {
        let s = store();
        let given = vec![
            ("referer".to_string(), "https://caller/".to_string()),
            ("User-Agent".to_string(), "CallerUA".to_string()),
        ];
        let out = s.enriched_options(&given, &u("https://example.com/a.mp4"));
        assert_eq!(get(&out, "referer"), Some("https://caller/"));
        assert_eq!(get(&out, "user-agent"), Some("CallerUA"));
        // 调用方没给的头被补上。
        assert_eq!(get(&out, "X-Token"), Some("abc"));
        // 空键与空值被跳过。
        assert_eq!(out.len(), 3);
    }

    #[test]
    fn no_rule_means_untouched_options() {
        let s = store();
        let given = vec![("A".to_string(), "1".to_string())];
        assert_eq!(
            s.enriched_options(&given, &u("https://other.test/x")),
            given
        );
    }

    #[test]
    fn filename_prefix_and_suffix_land_before_extension() {
        let s = store();
        assert_eq!(
            s.adjusted_file_name("movie.mp4", &u("https://example.com/a")),
            "clip movie [siphon].mp4"
        );
        assert_eq!(
            s.adjusted_file_name("noext", &u("https://example.com/a")),
            "clip noext [siphon]"
        );
        assert_eq!(
            s.adjusted_file_name("archive.tar.gz", &u("https://example.com/a")),
            "clip archive.tar [siphon].gz"
        );
        // 无规则的主机原样返回。
        assert_eq!(
            s.adjusted_file_name("movie.mp4", &u("https://other.test/a")),
            "movie.mp4"
        );
    }

    #[test]
    fn upsert_remove_and_replace() {
        let mut s = store();
        let mut updated = SiteRule::new("1", "example.com");
        updated.referer = "https://new/".into();
        s.upsert(updated);
        assert_eq!(s.rules().len(), 3);
        assert_eq!(
            s.rule_for_host("example.com").unwrap().referer,
            "https://new/"
        );

        // 新 id + 同主机 → 替换。
        s.upsert(SiteRule::new("9", "Example.com"));
        assert_eq!(s.rules().len(), 3);

        // 空主机不参与按主机去重。
        s.upsert(SiteRule::new("10", ""));
        assert_eq!(s.rules().len(), 4);

        s.remove("10");
        assert_eq!(s.rules().len(), 3);

        s.replace_all(vec![SiteRule::new("x", "only.test")]);
        assert_eq!(s.rules().len(), 1);
    }

    #[test]
    fn missing_keys_decode_to_defaults() {
        let decoded: SiteRule = serde_json::from_str(r#"{"id":"a","host":"h"}"#).unwrap();
        assert_eq!(decoded.referer, "");
        assert!(decoded.extra_headers.is_empty());
        // 完全缺字段也能解（id/host 也缺）。
        let decoded: SiteRule = serde_json::from_str("{}").unwrap();
        assert_eq!(decoded, SiteRule::default());
    }
}
