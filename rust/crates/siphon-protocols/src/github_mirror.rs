//! gopeed 风格的 GitHub 镜像解析 —— 纯 URL 改写。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/GitHubMirrorResolver.swift`。
//!
//! Siphon **绝不静默替换用户的源**：官方 URL 永远排第一，镜像候选只是追加到
//! 任务的镜像列表里，由 `MirrorSelector` 按实测吞吐排序、`HostHealthStore` 把
//! 失败的主机降权。只有 release / raw **文件**链接才有资格 —— API 调用、Git
//! 操作与带凭据的 URL 一律不动。

use crate::uri::Uri;

/// 镜像种类。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MirrorKind {
    /// 前置代理：`base/<原 URL>`。
    Proxy,
    /// jsDelivr：`base/owner/repo@ref/path`（仅 raw 主机）。
    Jsdelivr,
}

/// 一个镜像。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Mirror {
    pub kind: MirrorKind,
    pub base: String,
    /// 用户在设置里标记为已删除的镜像不参与候选。
    pub is_deleted: bool,
}

impl Mirror {
    pub fn new(kind: MirrorKind, base: &str) -> Self {
        Self {
            kind,
            base: base.to_string(),
            is_deleted: false,
        }
    }

    pub fn deleted(kind: MirrorKind, base: &str) -> Self {
        Self {
            kind,
            base: base.to_string(),
            is_deleted: true,
        }
    }
}

/// 默认镜像（对齐 gopeed 出厂集合）。用户可覆盖；`None` 表示用这一份。
pub fn defaults() -> Vec<Mirror> {
    vec![
        Mirror::new(MirrorKind::Jsdelivr, "https://fastly.jsdelivr.net/gh"),
        Mirror::new(MirrorKind::Proxy, "https://fastgit.cc"),
        Mirror::new(MirrorKind::Proxy, "https://gh-proxy.com"),
        Mirror::new(MirrorKind::Proxy, "https://ghfast.top"),
    ]
}

/// 最多采纳的镜像数。
pub const MAX_MIRRORS: usize = 32;

/// 官方 URL 在前，镜像候选按配置顺序在后；重复项（含与官方源相同的镜像）被去掉。
///
/// `mirrors` 为空切片表示不追加任何镜像 —— 与 Swift 版显式传 `nil` 的语义一致
/// （Swift 的 `mirrors: [Mirror]? = defaults` 只让**省略参数**时用默认值）。
/// 要用出厂集合请调 [`candidates_with_defaults`]。
pub fn candidates(url: &str, mirrors: &[Mirror], enabled: bool) -> Vec<String> {
    let mut result = vec![url.to_string()];
    if !enabled || mirrors.is_empty() {
        return result;
    }
    let Some(parsed) = Uri::parse_opt(url) else {
        return result;
    };
    let scheme = parsed.scheme().to_ascii_lowercase();
    if scheme != "https" && scheme != "http" {
        return result;
    }
    // 带凭据的 URL 绝不镜像：把 `user:pass@` 拼进代理前缀等于把凭据交给第三方。
    if parsed.userinfo().is_some() {
        return result;
    }
    let host = parsed.host().to_ascii_lowercase();
    if host != "github.com" && host != "raw.githubusercontent.com" {
        return result;
    }

    let path = parsed.path();
    let is_release = host == "github.com" && is_release_path(path);
    let is_raw = host == "raw.githubusercontent.com" && is_raw_path(path);
    if !is_release && !is_raw {
        return result;
    }

    let parts: Vec<&str> = path.split('/').filter(|s| !s.is_empty()).collect();
    let mut seen: Vec<String> = vec![url.to_string()];
    for mirror in mirrors.iter().take(MAX_MIRRORS) {
        if mirror.is_deleted {
            continue;
        }
        let Some(candidate) = rewrite(&parsed, &host, &parts, mirror) else {
            continue;
        };
        if seen.contains(&candidate) {
            continue;
        }
        seen.push(candidate.clone());
        result.push(candidate);
    }
    result
}

/// 用出厂镜像集合生成候选。
pub fn candidates_with_defaults(url: &str, enabled: bool) -> Vec<String> {
    candidates(url, &defaults(), enabled)
}

/// `/owner/repo/releases/download/tag/file...`
fn is_release_path(path: &str) -> bool {
    let parts: Vec<&str> = path.split('/').filter(|s| !s.is_empty()).collect();
    // owner / repo / releases / download / tag / file…
    parts.len() >= 6 && parts[2] == "releases" && parts[3] == "download"
}

/// `/owner/repo/ref/path...`
fn is_raw_path(path: &str) -> bool {
    let parts: Vec<&str> = path.split('/').filter(|s| !s.is_empty()).collect();
    parts.len() >= 4
}

/// 镜像 base 在使用前必须校验，畸形的设置值不得把凭据、查询串或片段注入请求。
pub fn is_valid_base(base: &str) -> bool {
    let Some(parsed) = Uri::parse_opt(base) else {
        return false;
    };
    let scheme = parsed.scheme().to_ascii_lowercase();
    (scheme == "https" || scheme == "http")
        && !parsed.host().is_empty()
        && parsed.userinfo().is_none()
        && parsed.query().is_none()
        && parsed.fragment().is_none()
}

fn rewrite(url: &Uri, host: &str, parts: &[&str], mirror: &Mirror) -> Option<String> {
    if !is_valid_base(&mirror.base) {
        return None;
    }
    let base = mirror.base.trim_end_matches('/');
    match mirror.kind {
        MirrorKind::Proxy => Some(format!("{base}/{url}")),
        MirrorKind::Jsdelivr => {
            if host != "raw.githubusercontent.com" || parts.len() < 4 {
                return None;
            }
            // raw 主机：/owner/repo/ref/path → /owner/repo@ref/path
            let repo = format!("{}/{}@{}", parts[0], parts[1], parts[2]);
            let file = parts[3..].join("/");
            Some(format!("{base}/{repo}/{file}"))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ids(v: &[String]) -> Vec<&str> {
        v.iter().map(String::as_str).collect()
    }

    #[test]
    fn release_assets_get_proxy_mirrors() {
        let url = "https://github.com/owner/repo/releases/download/v1.0/app.dmg";
        let out = candidates_with_defaults(url, true);
        assert_eq!(out[0], url, "官方源必须排第一");
        assert_eq!(
            ids(&out),
            vec![
                url,
                "https://fastgit.cc/https://github.com/owner/repo/releases/download/v1.0/app.dmg",
                "https://gh-proxy.com/https://github.com/owner/repo/releases/download/v1.0/app.dmg",
                "https://ghfast.top/https://github.com/owner/repo/releases/download/v1.0/app.dmg",
            ]
        );
        // jsDelivr 只服务 raw 主机，release 链接不产出 jsDelivr 候选。
        assert!(!out.iter().any(|c| c.contains("jsdelivr")));
    }

    #[test]
    fn raw_files_get_jsdelivr_and_proxy() {
        let url = "https://raw.githubusercontent.com/owner/repo/main/src/lib.rs";
        let out = candidates_with_defaults(url, true);
        assert_eq!(
            ids(&out),
            vec![
                url,
                "https://fastly.jsdelivr.net/gh/owner/repo@main/src/lib.rs",
                "https://fastgit.cc/https://raw.githubusercontent.com/owner/repo/main/src/lib.rs",
                "https://gh-proxy.com/https://raw.githubusercontent.com/owner/repo/main/src/lib.rs",
                "https://ghfast.top/https://raw.githubusercontent.com/owner/repo/main/src/lib.rs",
            ]
        );
    }

    #[test]
    fn api_git_and_other_hosts_are_untouched() {
        for url in [
            "https://api.github.com/repos/owner/repo/releases",
            "https://github.com/owner/repo.git",
            "https://github.com/owner/repo",
            "https://github.com/owner/repo/releases",
            "https://raw.githubusercontent.com/owner/repo/main",
            "https://example.com/owner/repo/releases/download/v1/app.dmg",
            "ftp://github.com/owner/repo/releases/download/v1/app.dmg",
        ] {
            assert_eq!(
                candidates_with_defaults(url, true),
                vec![url.to_string()],
                "{url}"
            );
        }
    }

    #[test]
    fn credentials_are_never_mirrored() {
        let url = "https://user:pass@github.com/owner/repo/releases/download/v1/app.dmg";
        assert_eq!(candidates_with_defaults(url, true), vec![url.to_string()]);
    }

    #[test]
    fn disabled_or_no_mirrors_returns_primary_only() {
        let url = "https://github.com/o/r/releases/download/v1/a.dmg";
        assert_eq!(candidates_with_defaults(url, false), vec![url.to_string()]);
        assert_eq!(candidates(url, &[], true), vec![url.to_string()]);
    }

    #[test]
    fn deleted_mirrors_and_duplicates_are_dropped() {
        let url = "https://github.com/o/r/releases/download/v1/a.dmg";
        let mirrors = vec![
            Mirror::deleted(MirrorKind::Proxy, "https://gone.example"),
            Mirror::new(MirrorKind::Proxy, "https://ok.example"),
            // 重复的镜像只产出一次候选。
            Mirror::new(MirrorKind::Proxy, "https://ok.example"),
        ];
        let out = candidates(url, &mirrors, true);
        assert_eq!(
            ids(&out),
            vec![
                url,
                "https://ok.example/https://github.com/o/r/releases/download/v1/a.dmg"
            ]
        );
    }

    #[test]
    fn a_mirror_equal_to_the_primary_is_deduplicated() {
        // 镜像 base 与官方源相同 → 产出的候选不是官方源本身（它多了前缀），
        // 因此仍会作为独立候选出现；只有**字符串完全相同**的候选才被去掉。
        let url = "https://github.com/o/r/releases/download/v1/a.dmg";
        let out = candidates(url, &[Mirror::new(MirrorKind::Proxy, url)], true);
        assert_eq!(out.len(), 2);
        assert_eq!(out[1], format!("{url}/{url}"));
    }

    #[test]
    fn at_most_32_mirrors_are_honoured() {
        let url = "https://github.com/o/r/releases/download/v1/a.dmg";
        let mirrors: Vec<Mirror> = (0..40)
            .map(|i| Mirror::new(MirrorKind::Proxy, &format!("https://m{i}.example")))
            .collect();
        let out = candidates(url, &mirrors, true);
        assert_eq!(out.len(), 1 + MAX_MIRRORS);
    }

    #[test]
    fn malformed_bases_are_rejected() {
        assert!(is_valid_base("https://gh-proxy.com"));
        assert!(is_valid_base("http://gh-proxy.com/path"));
        assert!(!is_valid_base("https://user:pass@gh-proxy.com"));
        assert!(!is_valid_base("https://gh-proxy.com?x=1"));
        assert!(!is_valid_base("https://gh-proxy.com#frag"));
        assert!(!is_valid_base("ftp://gh-proxy.com"));
        assert!(!is_valid_base("not a url"));
        assert!(!is_valid_base("https://"));

        // 畸形的 base 不会产出候选。
        let url = "https://github.com/o/r/releases/download/v1/a.dmg";
        let mirrors = vec![Mirror::new(MirrorKind::Proxy, "https://u:p@bad.example")];
        assert_eq!(candidates(url, &mirrors, true), vec![url.to_string()]);
    }

    #[test]
    fn trailing_slashes_in_base_do_not_double_up() {
        let url = "https://github.com/o/r/releases/download/v1/a.dmg";
        let mirrors = vec![Mirror::new(MirrorKind::Proxy, "https://proxy.example/")];
        let out = candidates(url, &mirrors, true);
        assert_eq!(
            out[1],
            "https://proxy.example/https://github.com/o/r/releases/download/v1/a.dmg"
        );
    }
}
