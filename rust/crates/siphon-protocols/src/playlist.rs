//! 批量导入：M3U / PLS / ASX / WPL / XSPF / 纯 URL 列表 / JSON 数组。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/PlaylistImporter.swift`。
//!
//! 下载管理器必须能接受「一批链接」而不只是单个链接。本解析器**刻意不**把
//! `.m3u8` 媒体播放列表当批量处理 —— 那是 HLS 流，属于 `siphon-engine-stream`。
//! 这里只展开经典播放列表格式与换行分隔的 URL 列表。
//!
//! # 与 Swift 版的差异
//!
//! XML 分支（ASX `<ref href>` / WPL `<media src>` / XSPF `<location>`）在 Swift 版
//! 用三条 `NSRegularExpression`；这里改为手写属性扫描，避免引入 `regex` crate。

use crate::uri::Uri;

/// 一条待下载项。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Entry {
    pub url: Uri,
    pub name: Option<String>,
}

impl Entry {
    pub fn new(url: Uri, name: Option<String>) -> Self {
        Self { url, name }
    }
}

/// 解析播放列表文本。`base` 用于解析相对项。
pub fn parse(text: &str, base: Option<&Uri>) -> Vec<Entry> {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return Vec::new();
    }
    // **比 Swift 版多一条 `{` 分支**：Swift 版只在 `hasPrefix("[")` 时尝试 JSON，
    // 因此 `{"urls":[…]}` 这个它自己写了的 object 分支永远走不到（死代码）。
    // 补上 `{` 后两种 JSON 形状都可达；解析失败仍会落到下面的 M3U 分支。
    if (trimmed.starts_with('[') || trimmed.starts_with('{'))
        && let Some(json) = parse_json(trimmed, base)
    {
        return json;
    }
    if trimmed.starts_with('<')
        && let Some(xml) = parse_xml(trimmed, base)
    {
        return xml;
    }
    if trimmed.to_ascii_lowercase().starts_with("[playlist]") {
        return parse_pls(text, base);
    }
    parse_m3u(text, base)
}

/// 从任意多行文本里抽出明文 URL（用于「从网页粘贴」）。
pub fn extract_urls(text: &str, limit: usize) -> Vec<Entry> {
    let mut seen = std::collections::BTreeSet::new();
    let mut out = Vec::new();
    for line in text.lines() {
        let s = line.trim();
        if s.is_empty() {
            continue;
        }
        let Some(u) = make_url(s, None) else { continue };
        if seen.insert(u.to_string()) {
            out.push(Entry::new(u, None));
            if out.len() >= limit {
                break;
            }
        }
    }
    out
}

/// M3U / 纯文本：每行一个 URL，`#EXTINF` 携带显示名。
fn parse_m3u(text: &str, base: Option<&Uri>) -> Vec<Entry> {
    let mut result = Vec::new();
    let mut pending_name: Option<String> = None;
    for raw_line in text.lines() {
        let line = raw_line.trim();
        if line.is_empty() {
            continue;
        }
        if let Some(rest) = line.strip_prefix("#EXTINF") {
            // #EXTINF:123,Artist - Title
            if let Some(comma) = rest.find(',') {
                let n = rest[comma + 1..].trim();
                pending_name = if n.is_empty() {
                    None
                } else {
                    Some(n.to_string())
                };
            }
            continue;
        }
        if line.starts_with('#') {
            continue;
        }
        if let Some(url) = make_url(line, base) {
            result.push(Entry::new(url, pending_name.take()));
        } else {
            pending_name = None;
        }
    }
    result
}

fn parse_pls(text: &str, base: Option<&Uri>) -> Vec<Entry> {
    let mut files: std::collections::BTreeMap<i64, String> = Default::default();
    let mut titles: std::collections::BTreeMap<i64, String> = Default::default();
    for raw in text.lines() {
        let line = raw.trim();
        let Some(eq) = line.find('=') else { continue };
        let key = line[..eq].to_ascii_lowercase();
        let value = &line[eq + 1..];
        if let Some(n) = key.strip_prefix("file").and_then(|s| s.parse::<i64>().ok()) {
            files.insert(n, value.to_string());
        }
        if let Some(n) = key
            .strip_prefix("title")
            .and_then(|s| s.parse::<i64>().ok())
        {
            titles.insert(n, value.to_string());
        }
    }
    files
        .into_iter()
        .filter_map(|(n, s)| {
            let url = make_url(&s, base)?;
            Some(Entry::new(url, titles.get(&n).cloned()))
        })
        .collect()
}

/// ASX `<ref href>` / WPL `<media src>` / XSPF `<location>`。
fn parse_xml(text: &str, base: Option<&Uri>) -> Option<Vec<Entry>> {
    let mut out = Vec::new();
    for (tag, attr) in [("ref", "href"), ("media", "src")] {
        for value in scan_attr_values(text, tag, attr) {
            if let Some(u) = make_url(&value, base) {
                out.push(Entry::new(u, None));
            }
        }
    }
    for value in scan_element_text(text, "location") {
        if let Some(u) = make_url(&value, base) {
            out.push(Entry::new(u, None));
        }
    }
    if out.is_empty() {
        None
    } else {
        Some(dedupe(out))
    }
}

fn parse_json(text: &str, base: Option<&Uri>) -> Option<Vec<Entry>> {
    let value: serde_json::Value = serde_json::from_str(text).ok()?;
    let mut strings: Vec<String> = Vec::new();
    match &value {
        serde_json::Value::Array(items) => {
            for item in items {
                match item {
                    serde_json::Value::String(s) => strings.push(s.clone()),
                    serde_json::Value::Object(map) => {
                        if let Some(serde_json::Value::String(s)) = map.get("url") {
                            strings.push(s.clone());
                        }
                    }
                    _ => {}
                }
            }
        }
        serde_json::Value::Object(map) => {
            if let Some(serde_json::Value::Array(arr)) = map.get("urls") {
                for item in arr {
                    if let serde_json::Value::String(s) = item {
                        strings.push(s.clone());
                    }
                }
            }
        }
        _ => {}
    }
    let out: Vec<Entry> = strings
        .iter()
        .filter_map(|s| make_url(s, base).map(|u| Entry::new(u, None)))
        .collect();
    if out.is_empty() {
        None
    } else {
        Some(dedupe(out))
    }
}

fn dedupe(entries: Vec<Entry>) -> Vec<Entry> {
    let mut seen = std::collections::BTreeSet::new();
    entries
        .into_iter()
        .filter(|e| seen.insert(e.url.to_string()))
        .collect()
}

/// 构造 URL：相对项按 `base` 解析，绝对项直接解析；必须带 scheme。
fn make_url(raw: &str, base: Option<&Uri>) -> Option<Uri> {
    let value = raw.trim();
    if value.is_empty() || value.starts_with('#') {
        return None;
    }
    let resolved = match base {
        Some(b) => Uri::join(b, value).ok(),
        None => None,
    };
    let u = resolved.or_else(|| Uri::parse_opt(value))?;
    if u.scheme().is_empty() {
        return None;
    }
    Some(u)
}

/// 扫描 `<tag ... attr="value" ...>` 形式的属性值（大小写不敏感）。
fn scan_attr_values(text: &str, tag: &str, attr: &str) -> Vec<String> {
    let mut out = Vec::new();
    let lower = text.to_ascii_lowercase();
    let needle = format!("<{tag}");
    let attr_needle = attr.to_ascii_lowercase();
    let mut from = 0usize;
    while let Some(rel) = lower[from..].find(&needle) {
        let start = from + rel;
        let after_tag = start + needle.len();
        // 标签名边界：`<ref` 不应匹配 `<reference`。
        let boundary = lower[after_tag..]
            .chars()
            .next()
            .is_none_or(|c| c.is_ascii_whitespace() || c == '>' || c == '/');
        let tag_end = lower[after_tag..].find('>').map(|i| after_tag + i);
        if boundary && let Some(end) = tag_end {
            let body = &text[after_tag..end];
            let body_lower = body.to_ascii_lowercase();
            let mut pos = 0usize;
            while let Some(a) = body_lower[pos..].find(&attr_needle) {
                let name_at = pos + a;
                let before_ok =
                    name_at == 0 || body_lower.as_bytes()[name_at - 1].is_ascii_whitespace();
                let rest = &body[name_at + attr_needle.len()..];
                let rest_trimmed = rest.trim_start();
                if before_ok && let Some(after_eq) = rest_trimmed.strip_prefix('=') {
                    let v = after_eq.trim_start();
                    let quote = v.chars().next().filter(|c| *c == '"' || *c == '\'');
                    if let Some(q) = quote
                        && let Some(close) = v[1..].find(q)
                    {
                        out.push(v[1..1 + close].to_string());
                    }
                }
                pos = name_at + attr_needle.len();
            }
        }
        from = after_tag;
    }
    out
}

/// 扫描 `<tag>text</tag>` 的文本内容（大小写不敏感）。
fn scan_element_text(text: &str, tag: &str) -> Vec<String> {
    let mut out = Vec::new();
    let lower = text.to_ascii_lowercase();
    let open = format!("<{tag}>");
    let close = format!("</{tag}>");
    let mut from = 0usize;
    while let Some(rel) = lower[from..].find(&open) {
        let start = from + rel + open.len();
        let Some(end_rel) = lower[start..].find(&close) else {
            break;
        };
        let value = text[start..start + end_rel].trim();
        if !value.is_empty() {
            out.push(value.to_string());
        }
        from = start + end_rel + close.len();
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn urls(entries: &[Entry]) -> Vec<String> {
        entries.iter().map(|e| e.url.to_string()).collect()
    }

    #[test]
    fn parses_m3u_with_extinf_names() {
        let m3u = "#EXTM3U\n#EXTINF:120,First Track\nhttps://a.example/1.mp3\n\
                   #EXTINF:90,Second Track\nhttps://a.example/2.mp3\n";
        let e = parse(m3u, None);
        assert_eq!(e.len(), 2);
        assert_eq!(e[0].name.as_deref(), Some("First Track"));
        assert_eq!(e[0].url.to_string(), "https://a.example/1.mp3");
        assert_eq!(e[1].url.to_string(), "https://a.example/2.mp3");
    }

    #[test]
    fn parses_pls_with_titles() {
        let pls = "[playlist]\nNumberOfEntries=2\nFile1=http://a.example/one.bin\nTitle1=One\n\
                   File2=ftp://a.example/two.bin\nTitle2=Two\n";
        let e = parse(pls, None);
        assert_eq!(e.len(), 2);
        assert_eq!(e[0].name.as_deref(), Some("One"));
        assert_eq!(e[1].url.to_string(), "ftp://a.example/two.bin");
    }

    #[test]
    fn parses_asx_refs() {
        let asx = "<ASX version=\"3.0\"><entry><ref href=\"https://a.example/x.mp4\"/></entry>\
                   <entry><ref href=\"https://a.example/y.mp4\"/></entry></ASX>";
        assert_eq!(urls(&parse(asx, None)).len(), 2);
    }

    #[test]
    fn parses_wpl_media() {
        let wpl = "<?xml version=\"1.0\"?><smil><body><seq>\
                   <media src=\"https://a.example/a.bin\"/><media src=\"https://a.example/b.bin\"/>\
                   </seq></body></smil>";
        assert_eq!(urls(&parse(wpl, None)).len(), 2);
    }

    #[test]
    fn parses_xspf_locations() {
        let xspf = "<playlist><trackList><track><location>https://a.example/1.mp3</location>\
                    </track></trackList></playlist>";
        assert_eq!(urls(&parse(xspf, None)), vec!["https://a.example/1.mp3"]);
    }

    #[test]
    fn parses_json_arrays_and_objects() {
        assert_eq!(
            urls(&parse(
                "[\"https://a.example/1\", \"https://a.example/2\"]",
                None
            ))
            .len(),
            2
        );
        assert_eq!(
            urls(&parse("[{\"url\":\"https://a.example/1\"}]", None)).len(),
            1
        );
        assert_eq!(
            urls(&parse("{\"urls\":[\"https://a.example/1\"]}", None)).len(),
            1
        );
    }

    #[test]
    fn parses_plain_url_list_skipping_comments() {
        let text = "https://a.example/1\n# comment\nhttps://a.example/2\n";
        assert_eq!(urls(&parse(text, None)).len(), 2);
    }

    #[test]
    fn resolves_relative_entries_against_base() {
        let base = Uri::parse("https://a.example/dir/list.m3u").unwrap();
        let e = parse("a.bin\nb.bin", Some(&base));
        assert_eq!(e.len(), 2);
        assert_eq!(e[0].url.to_string(), "https://a.example/dir/a.bin");
    }

    #[test]
    fn drops_entries_without_scheme() {
        // 无 base 时相对项无法解析，必须丢弃而不是产出 `a.bin` 这种半成品。
        assert!(parse("a.bin\nb.bin", None).is_empty());
    }

    #[test]
    fn empty_and_blank_input_yields_nothing() {
        assert!(parse("", None).is_empty());
        assert!(parse("   \n\n  ", None).is_empty());
    }

    #[test]
    fn xml_attr_scan_respects_tag_boundary() {
        // `<reference` 不应被当成 `<ref`。
        let xml = "<reference href=\"https://a.example/should-not-match\"/>";
        assert!(parse(xml, None).is_empty());
    }

    #[test]
    fn xml_results_are_deduped() {
        let xml =
            "<ASX><ref href=\"https://a.example/x\"/><ref href=\"https://a.example/x\"/></ASX>";
        assert_eq!(urls(&parse(xml, None)).len(), 1);
    }

    #[test]
    fn extract_urls_dedupes_and_respects_limit() {
        let text = "https://a.example/1\nhttps://a.example/1\nhttps://a.example/2\n\
                    https://a.example/3";
        assert_eq!(urls(&extract_urls(text, 500)).len(), 3);
        assert_eq!(urls(&extract_urls(text, 2)).len(), 2);
    }

    #[test]
    fn extinf_without_trailing_name_clears_pending() {
        let m3u = "#EXTINF:10,\nhttps://a.example/1.mp3\n";
        let e = parse(m3u, None);
        assert_eq!(e.len(), 1);
        assert_eq!(e[0].name, None);
    }
}
