//! `options` 里的「控制键」与 HTTP 请求头的判定。
//!
//! `options` 同时装着两类东西：HTTP 请求头（`Referer`、`X-Token`……）与
//! 工具/调度参数（`out`、`dir`、`category`……）。谁属于哪一类必须有**一处**
//! 判定 —— 否则「参数」会被当成头发到服务器上，或「头」被当成参数丢掉。
//!
//! 这条判定此前散在四处（协议层的 `http_headers`、HTTP 引擎的
//! `is_internal_option`、aria2/ytdlp/lister 的参数过滤），各自维护一份
//! 硬编码名单，边界各不相同：协议层只挡 4 个键，引擎只挡 2 个，于是
//! `category` / `queue` / `paused` 会被当作 HTTP 头发出去。
//!
//! 这里把名单收成一份，四处都改为引用它。

use std::collections::{BTreeMap, BTreeSet};

/// 隐私窗口标记键（来自浏览器扩展的 `private` 字段，与 macOS `Siphon.Private` 同键名）。
///
/// 值是 `"1"` 时这条任务来自隐私窗口：它带的 Cookie 永远不进持久 Cookie 罐
/// （见 `DownloadManager::add_url`），实现 macOS「私密任务的 Cookie 不落盘」的语义。
/// 这是**控制键**，不会被当作 HTTP 头发出去。
pub const PRIVATE_OPTION_KEY: &str = "siphon.private";

/// `options` 里属于「工具/调度参数」而非请求头的键。
///
/// - `dir` / `out`：落点与文件名（aria2 兼容层）。
/// - `mirrors` / `checksum`：额外镜像源与校验和。
/// - `category` / `queue` / `paused`：调度参数，来自控制面 `/add` 的请求体。
/// - `siphon.private`：隐私窗口标记（见 [`PRIVATE_OPTION_KEY`]）。
///
/// 判定大小写不敏感：`Out` 与 `out` 都是控制键。
pub const CONTROL_OPTION_KEYS: [&str; 8] = [
    "dir",
    "out",
    "mirrors",
    "checksum",
    "category",
    "queue",
    "paused",
    PRIVATE_OPTION_KEY,
];

/// 这条任务的 options 是否标记为「隐私窗口」。大小写不敏感（键可能来自
/// macOS 契约的 `Siphon.Private` 或 Rust 侧写入的小写形式）。
pub fn is_private(options: &BTreeMap<String, String>) -> bool {
    options
        .iter()
        .any(|(key, value)| key.eq_ignore_ascii_case(PRIVATE_OPTION_KEY) && value == "1")
}

/// 六个有规范大小写的常见请求头（键为小写，值为对外发送时用的名字）。
///
/// 顺序即发送顺序：先出这六个，再出其余自定义头。`User-Agent` 排在
/// `Referer` 前面是既有行为，改动会让依赖头顺序的调用方看到变化。
pub const KNOWN_HEADER_NAMES: [(&str, &str); 6] = [
    ("user-agent", "User-Agent"),
    ("referer", "Referer"),
    ("cookie", "Cookie"),
    ("authorization", "Authorization"),
    ("origin", "Origin"),
    ("accept", "Accept"),
];

/// 这个 option 键是控制键（工具/调度参数）而不是 HTTP 请求头吗？
pub fn is_control_option(key: &str) -> bool {
    let lower = key.to_ascii_lowercase();
    CONTROL_OPTION_KEYS.iter().any(|known| *known == lower)
}

/// 这个 option 键对应的规范头名（若有）。
///
/// 只认 [`KNOWN_HEADER_NAMES`] 里的六个；其余键（`X-Token` 等自定义头）
/// 返回 `None`，由调用方原样保留 —— 自定义头的名字由用户自己定，不该被改写。
pub fn canonical_header_name(key: &str) -> Option<&'static str> {
    let lower = key.to_ascii_lowercase();
    KNOWN_HEADER_NAMES
        .iter()
        .find(|(known, _)| *known == lower)
        .map(|(_, name)| *name)
}

/// 把 `options` 投影成要发给服务器的 HTTP 头。
///
/// 规则：
/// - 控制键（`out` / `dir` / `category`……）不是头，不进结果；
/// - 空值不进结果（空头没有意义）；
/// - 六个常见头用规范大小写，并按 [`KNOWN_HEADER_NAMES`] 的顺序排在最前；
/// - 其余键原样保留（站点规则的自定义头，如 `X-Token`）；
/// - 大小写不敏感去重：同名头以 `options` 里的**第一个**为准。
///
/// 「第一个为准」与旧实现一致：旧实现只投影六个白名单头，每个也是取
/// `options` 里的第一个大小写不敏感命中。`BTreeMap` 的序是字节序，
/// 大写字母排在小写前，所以站点规则写的 `Referer` 会排在适配器写的
/// `referer` 之前 —— 这是既有语义，本轮不改。
pub fn project_headers(options: &BTreeMap<String, String>) -> Vec<(String, String)> {
    let mut out: Vec<(String, String)> = Vec::with_capacity(options.len());
    let mut seen: BTreeSet<String> = BTreeSet::new();

    for (key, name) in KNOWN_HEADER_NAMES {
        if let Some(value) = find_ignore_case(options, key).filter(|value| !value.is_empty()) {
            out.push((name.to_string(), value));
            seen.insert(name.to_ascii_lowercase());
        }
    }

    for (key, value) in options {
        if value.is_empty() || is_control_option(key) {
            continue;
        }
        let name: String = match canonical_header_name(key) {
            Some(canonical) => canonical.to_string(),
            None => key.clone(),
        };
        if !seen.insert(name.to_ascii_lowercase()) {
            continue;
        }
        out.push((name, value.clone()));
    }

    out
}

/// `options` 里第一个大小写不敏感命中 `key` 的值。
fn find_ignore_case(options: &BTreeMap<String, String>, key: &str) -> Option<String> {
    options
        .iter()
        .find(|(option_key, _)| option_key.eq_ignore_ascii_case(key))
        .map(|(_, value)| value.clone())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn opts(pairs: &[(&str, &str)]) -> BTreeMap<String, String> {
        pairs
            .iter()
            .map(|(k, v)| (k.to_string(), v.to_string()))
            .collect()
    }

    #[test]
    fn control_keys_are_not_headers() {
        assert!(is_control_option("out"));
        assert!(is_control_option("OUT"));
        assert!(is_control_option("dir"));
        assert!(is_control_option("category"));
        assert!(is_control_option("queue"));
        assert!(is_control_option("paused"));
        assert!(is_control_option("mirrors"));
        assert!(is_control_option("checksum"));
        assert!(!is_control_option("referer"));
        assert!(!is_control_option("X-Token"));
    }

    #[test]
    fn projection_keeps_known_headers_in_canonical_order() {
        let headers = project_headers(&opts(&[
            ("user-agent", "Siphon/1.0"),
            ("referer", "https://example.com/"),
            ("out", "ignored.bin"),
        ]));
        assert_eq!(
            headers,
            vec![
                ("User-Agent".to_string(), "Siphon/1.0".to_string()),
                ("Referer".to_string(), "https://example.com/".to_string()),
            ]
        );
    }

    #[test]
    fn projection_keeps_custom_headers_verbatim() {
        // 站点规则的自定义头（防盗链 token 之类）必须原样到达引擎。
        let headers = project_headers(&opts(&[("X-Token", "abc"), ("X-Empty", "")]));
        assert_eq!(headers, vec![("X-Token".to_string(), "abc".to_string())]);
    }

    #[test]
    fn projection_dedupes_case_insensitively_first_wins() {
        // `Referer`（站点规则，规范大小写）与 `referer`（适配器，小写）：
        // 字节序里大写在前，取第一个 —— 与旧实现一致。
        let headers = project_headers(&opts(&[
            ("Referer", "https://a/"),
            ("referer", "https://b/"),
        ]));
        assert_eq!(
            headers,
            vec![("Referer".to_string(), "https://a/".to_string())]
        );
    }

    #[test]
    fn canonical_names_are_applied_to_mixed_case_keys() {
        let headers = project_headers(&opts(&[("AUTHORIZATION", "Basic x"), ("user-agent", "UA")]));
        let map: BTreeMap<_, _> = headers.into_iter().collect();
        assert_eq!(
            map.get("Authorization").map(String::as_str),
            Some("Basic x")
        );
        assert_eq!(map.get("User-Agent").map(String::as_str), Some("UA"));
    }

    #[test]
    fn control_keys_never_reach_the_projection() {
        let headers = project_headers(&opts(&[
            ("out", "a.bin"),
            ("dir", "/tmp"),
            ("category", "video"),
            ("queue", "main"),
            ("paused", "1"),
            ("mirrors", "https://m/"),
            ("checksum", "sha-256=abc"),
        ]));
        assert!(headers.is_empty(), "控制键不该变成头：{headers:?}");
    }
}
