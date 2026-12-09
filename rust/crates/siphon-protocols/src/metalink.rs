//! Metalink 文档解析（RFC 5854 v4 与旧的 v3 方言）。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/MetalinkParser.swift`。
//!
//! 每个 `<file>` 取出：按优先级排序的镜像 URL、声明的总大小、整文件哈希、
//! 以及 `<pieces>` 的逐块 SHA-1。`normalizer` 用它把 `.metalink` / `.meta4`
//! 展开成原生 HTTP 任务 —— 多 CDN 故障转移与完整性校验因此在
//! `siphon-engine-http` 内完成，而不是委托给 aria2。
//!
//! # 为什么手写 XML 扫描
//!
//! Swift 版用 `XMLParser`（SAX）。Rust 侧引入 `quick-xml` 会给二进制加体积，
//! 而 Metalink 文档结构固定、只需要「元素名 + 属性 + 文本 + CDATA + 实体解码」
//! 这五件事 —— 一个 150 行的扫描器足够，且失败模式可控。
//!
//! **不追求通用 XML 正确性**：命名空间前缀被剥离后按本地名匹配（v3 与 v4
//! 用不同命名空间），注释 / 处理指令 / DOCTYPE 被跳过，未闭合标签按文本处理。

use crate::uri::Uri;

/// 一个 `<file>` 条目。
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct MetalinkFile {
    /// `name` 属性。`/` 被替换成空格并去首尾空白（防路径穿越）。
    pub name: String,
    /// 优先级升序（v4 `priority`），文档顺序作平局决胜。已去重。
    pub urls: Vec<Uri>,
    /// 声明的 `<size>`；缺失时为 0。
    pub size: i64,
    /// `"algorithm:hex"`，算法取 `siphon-engine-http` 支持的最强项。
    /// 文档未声明受支持的哈希时为 `None`。
    pub checksum: Option<String>,
    /// `<pieces type="sha-1">` 的逐块哈希（40 位十六进制）。
    /// 类型不是 sha-1、长度为 0、或任一哈希长度不对时整体丢弃。
    pub pieces: Vec<String>,
    /// 单块字节数（`pieces` 非空时 > 0）。
    pub piece_length: i64,
}

/// 解析 Metalink 文档。无法解析时返回空 Vec（调用方回退到直链透传）。
pub fn parse(text: &str) -> Vec<MetalinkFile> {
    let mut b = Builder::default();
    for ev in scan(text) {
        match ev {
            Event::Start { name, attrs, .. } => b.start(&name, &attrs),
            Event::End(name) => b.end(&name),
            Event::Text(t) => b.text(&t),
        }
    }
    b.finish()
}

#[derive(Default)]
struct Builder {
    files: Vec<MetalinkFile>,
    in_file: bool,
    file_name: String,
    urls: Vec<Candidate>,
    url_order: i64,
    size: i64,
    hashes: std::collections::BTreeMap<String, String>,
    pieces_type: Option<String>,
    pieces_length: i64,
    pieces: Vec<String>,
    in_pieces: bool,
    capture: Option<Capture>,
    hash_type: Option<HashKind>,
    buffer: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Capture {
    Url,
    Size,
    Hash,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum HashKind {
    Piece,
    Whole(&'static str),
}

struct Candidate {
    url: String,
    priority: i64,
    order: i64,
}

impl Builder {
    fn start(&mut self, name: &str, attrs: &[(String, String)]) {
        let attr = |key: &str| -> Option<&str> {
            attrs
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(key))
                .map(|(_, v)| v.as_str())
        };
        match name {
            "file" => {
                self.in_file = true;
                self.file_name = attr("name").unwrap_or("").to_string();
                self.urls.clear();
                self.url_order = 0;
                self.size = 0;
                self.hashes.clear();
                self.pieces_type = None;
                self.pieces_length = 0;
                self.pieces.clear();
                self.in_pieces = false;
            }
            "pieces" if self.in_file => {
                self.in_pieces = true;
                self.pieces_type = Some(
                    attr("type")
                        .unwrap_or("")
                        .to_ascii_lowercase()
                        .replace('-', ""),
                );
                self.pieces_length = attr("length")
                    .and_then(|s| s.trim().parse().ok())
                    .unwrap_or(0);
                self.pieces.clear();
            }
            "url" if self.in_file => {
                self.capture = Some(Capture::Url);
                self.url_order += 1;
                // v4：priority 越小越优先。v3：preference（0–100）越大越优先，
                // 映射到同一标度。两者都缺失时排到所有显式声明之后，
                // 且彼此之间保持文档顺序。
                let p = attr("priority")
                    .and_then(|s| s.trim().parse::<i64>().ok())
                    .or_else(|| {
                        attr("preference")
                            .and_then(|s| s.trim().parse::<i64>().ok())
                            .map(|v| 101 - v.clamp(0, 100))
                    })
                    .unwrap_or(i64::MAX);
                self.urls.push(Candidate {
                    url: String::new(),
                    priority: p.max(1),
                    order: self.url_order,
                });
            }
            "size" if self.in_file => {
                self.capture = Some(Capture::Size);
                self.buffer.clear();
            }
            "hash" if self.in_file => {
                self.capture = Some(Capture::Hash);
                self.buffer.clear();
                // `<pieces>` 内的 hash 是逐块列表；外面的是整文件哈希
                // （v4 在 `<file>` 下，v3 在 `<verification>` 下）。
                self.hash_type = if self.in_pieces {
                    Some(HashKind::Piece)
                } else {
                    normalize_algo(attr("type").unwrap_or("")).map(HashKind::Whole)
                };
            }
            _ => {}
        }
    }

    fn text(&mut self, t: &str) {
        let Some(capture) = self.capture else { return };
        self.buffer.push_str(t);
        if capture == Capture::Url
            && let Some(last) = self.urls.last_mut()
        {
            last.url.push_str(t);
        }
    }

    fn end(&mut self, name: &str) {
        match name {
            "file" => {
                self.flush_file();
                self.in_file = false;
                self.capture = None;
                self.buffer.clear();
                self.hash_type = None;
                self.in_pieces = false;
            }
            "size" if self.in_file => {
                self.size = self.buffer.trim().parse().unwrap_or(0);
                self.capture = None;
                self.buffer.clear();
            }
            "hash" if self.in_file => {
                let value = self.buffer.trim();
                match self.hash_type {
                    Some(HashKind::Piece) => self.pieces.push(value.to_ascii_lowercase()),
                    Some(HashKind::Whole(algo)) => {
                        self.hashes.insert(algo.to_string(), value.to_string());
                    }
                    None => {}
                }
                self.capture = None;
                self.buffer.clear();
                self.hash_type = None;
            }
            "pieces" if self.in_file => self.in_pieces = false,
            "url" if self.in_file => self.capture = None,
            _ => {}
        }
    }

    fn flush_file(&mut self) {
        let mut sorted: Vec<&Candidate> = self.urls.iter().collect();
        sorted.sort_by(|a, b| {
            a.priority
                .cmp(&b.priority)
                .then_with(|| a.order.cmp(&b.order))
        });

        let mut seen = std::collections::BTreeSet::new();
        let mut urls = Vec::new();
        for c in sorted {
            let Some(u) = Uri::parse_opt(c.url.trim()) else {
                continue;
            };
            if seen.insert(u.to_string()) {
                urls.push(u);
            }
        }

        // 只有 SHA-1 逐块列表可执行（每块 40 位十六进制）。
        let pieces_valid = self.pieces_type.as_deref() == Some("sha1")
            && self.pieces_length > 0
            && self.pieces.iter().all(|p| p.len() == 40);
        let (pieces, piece_length) = if pieces_valid {
            (self.pieces.clone(), self.pieces_length)
        } else {
            (Vec::new(), 0)
        };

        self.files.push(MetalinkFile {
            name: self.file_name.replace('/', " ").trim().to_string(),
            urls,
            size: self.size,
            checksum: best_hash(&self.hashes),
            pieces,
            piece_length,
        });
    }

    fn finish(self) -> Vec<MetalinkFile> {
        self.files
    }
}

/// 受支持的整文件哈希算法。
fn normalize_algo(raw: &str) -> Option<&'static str> {
    let a = raw.to_ascii_lowercase().replace('-', "");
    Some(match a.as_str() {
        "md5" => "md5",
        "sha1" => "sha1",
        "sha256" => "sha256",
        "sha384" => "sha384",
        "sha512" => "sha512",
        _ => return None,
    })
}

/// 优先取最强的受支持哈希：sha512 > sha384 > sha256 > sha1 > md5。
fn best_hash(hashes: &std::collections::BTreeMap<String, String>) -> Option<String> {
    for algo in ["sha512", "sha384", "sha256", "sha1", "md5"] {
        if let Some(hex) = hashes.get(algo) {
            let hex = hex.trim().to_ascii_lowercase();
            if !hex.is_empty() {
                return Some(format!("{algo}:{hex}"));
            }
        }
    }
    None
}

// ---------------------------------------------------------------- XML 扫描

enum Event {
    Start {
        name: String,
        attrs: Vec<(String, String)>,
    },
    End(String),
    Text(String),
}

/// 把 XML 文本切成事件流。命名空间前缀被剥离（`m:file` → `file`）。
fn scan(text: &str) -> Vec<Event> {
    let bytes = text.as_bytes();
    let mut events = Vec::new();
    let mut i = 0usize;
    while i < bytes.len() {
        if bytes[i] == b'<' {
            if text[i..].starts_with("<!--") {
                i = text[i..].find("-->").map_or(bytes.len(), |p| i + p + 3);
                continue;
            }
            if text[i..].starts_with("<![CDATA[") {
                let body_start = i + 9;
                match text[body_start..].find("]]>") {
                    Some(p) => {
                        events.push(Event::Text(text[body_start..body_start + p].to_string()));
                        i = body_start + p + 3;
                    }
                    None => {
                        events.push(Event::Text(text[body_start..].to_string()));
                        i = bytes.len();
                    }
                }
                continue;
            }
            if text[i..].starts_with("<?") || text[i..].starts_with("<!") {
                i = text[i..].find('>').map_or(bytes.len(), |p| i + p + 1);
                continue;
            }
            if text[i..].starts_with("</") {
                let Some(close) = text[i..].find('>') else {
                    // 未闭合标签：按文本处理，避免吞掉后续内容。
                    events.push(Event::Text(text[i..].to_string()));
                    break;
                };
                let raw = text[i + 2..i + close].trim();
                events.push(Event::End(local_name(raw).to_string()));
                i += close + 1;
                continue;
            }
            // 开始标签（可能是自闭合）。
            let Some(close) = text[i..].find('>') else {
                events.push(Event::Text(text[i..].to_string()));
                break;
            };
            let inner = &text[i + 1..i + close];
            let self_closing = inner.trim_end().ends_with('/');
            let inner = inner.trim_end().trim_end_matches('/');
            let (name, attrs) = parse_tag(inner);
            let name = local_name(&name).to_string();
            events.push(Event::Start {
                name: name.clone(),
                attrs,
            });
            if self_closing {
                events.push(Event::End(name));
            }
            i += close + 1;
            continue;
        }
        let next = text[i..].find('<').map_or(bytes.len(), |p| i + p);
        let raw = &text[i..next];
        if !raw.is_empty() {
            events.push(Event::Text(decode_entities(raw)));
        }
        i = next;
    }
    events
}

/// 拆标签名与属性列表。属性值支持单/双引号与无引号三种写法。
fn parse_tag(inner: &str) -> (String, Vec<(String, String)>) {
    let mut chars = inner.char_indices().peekable();
    let mut name = String::new();
    while let Some(&(_, c)) = chars.peek() {
        if c.is_whitespace() {
            break;
        }
        name.push(c);
        chars.next();
    }
    let mut attrs = Vec::new();
    let rest: Vec<(usize, char)> = chars.collect();
    let mut i = 0usize;
    while i < rest.len() {
        // 跳过空白。
        while i < rest.len() && rest[i].1.is_whitespace() {
            i += 1;
        }
        if i >= rest.len() {
            break;
        }
        let key_start = i;
        while i < rest.len() && rest[i].1 != '=' && !rest[i].1.is_whitespace() {
            i += 1;
        }
        let key: String = rest[key_start..i].iter().map(|(_, c)| *c).collect();
        // 跳过 `=` 前的空白。
        while i < rest.len() && rest[i].1.is_whitespace() {
            i += 1;
        }
        if i >= rest.len() || rest[i].1 != '=' {
            if !key.is_empty() {
                attrs.push((key, String::new()));
            }
            continue;
        }
        i += 1; // 吃掉 `=`
        while i < rest.len() && rest[i].1.is_whitespace() {
            i += 1;
        }
        if i >= rest.len() {
            attrs.push((key, String::new()));
            break;
        }
        let quote = rest[i].1;
        let value = if quote == '"' || quote == '\'' {
            i += 1;
            let v_start = i;
            while i < rest.len() && rest[i].1 != quote {
                i += 1;
            }
            let v: String = rest[v_start..i].iter().map(|(_, c)| *c).collect();
            i += 1; // 吃掉闭合引号
            v
        } else {
            let v_start = i;
            while i < rest.len() && !rest[i].1.is_whitespace() {
                i += 1;
            }
            rest[v_start..i].iter().map(|(_, c)| *c).collect()
        };
        if !key.is_empty() {
            attrs.push((key, decode_entities(&value)));
        }
    }
    (name, attrs)
}

/// 剥离命名空间前缀（`m:file` → `file`）。
fn local_name(raw: &str) -> &str {
    match raw.rfind(':') {
        Some(i) => &raw[i + 1..],
        None => raw,
    }
}

/// 解码 XML 实体：`&lt; &gt; &amp; &quot; &apos;` 与数字引用。
///
/// `<url>http://&lt;invalid&gt;</url>` 必须解码成 `http://<invalid>`，
/// 随后被 [`Uri::parse`] 拒绝 —— MetalinkTests 的 `mixed: skip invalid` 依赖这一点。
fn decode_entities(s: &str) -> String {
    if !s.contains('&') {
        return s.to_string();
    }
    let mut out = String::with_capacity(s.len());
    let mut rest = s;
    while let Some(amp) = rest.find('&') {
        out.push_str(&rest[..amp]);
        let tail = &rest[amp..];
        let Some(semi) = tail.find(';') else {
            out.push_str(tail);
            return out;
        };
        let entity = &tail[1..semi];
        match entity {
            "lt" => out.push('<'),
            "gt" => out.push('>'),
            "amp" => out.push('&'),
            "quot" => out.push('"'),
            "apos" => out.push('\''),
            _ if entity.starts_with("#x") || entity.starts_with("#X") => {
                match u32::from_str_radix(&entity[2..], 16)
                    .ok()
                    .and_then(char::from_u32)
                {
                    Some(c) => out.push(c),
                    None => out.push_str(&tail[..=semi]),
                }
            }
            _ if entity.starts_with('#') => {
                match entity[1..].parse::<u32>().ok().and_then(char::from_u32) {
                    Some(c) => out.push(c),
                    None => out.push_str(&tail[..=semi]),
                }
            }
            _ => out.push_str(&tail[..=semi]),
        }
        rest = &tail[semi + 1..];
    }
    out.push_str(rest);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn urls(f: &MetalinkFile) -> Vec<String> {
        f.urls.iter().map(|u| u.to_string()).collect()
    }

    const V4: &str = r#"<?xml version="1.0" encoding="utf-8"?>
<metalink xmlns="urn:ietf:params:xml:ns:metalink">
  <file name="debian-12.iso">
    <size>3789457408</size>
    <hash type="md5">aaaabbbbccccdddd1111222233334444</hash>
    <hash type="sha-256">0011223344556677889900aabbccddeeff0011223344556677889900aabbccdd</hash>
    <url priority="3" location="jp">https://jp.example.com/debian-12.iso</url>
    <url priority="1" location="cn">https://cn.example.com/debian-12.iso</url>
    <url priority="2">https://mirror.example.org/debian-12.iso</url>
  </file>
  <file name="debian-12.iso.sig">
    <size>833</size>
    <url>https://cn.example.com/debian-12.iso.sig</url>
  </file>
</metalink>"#;

    #[test]
    fn v4_priority_order_and_strongest_hash() {
        let f = parse(V4);
        assert_eq!(f.len(), 2);
        assert_eq!(f[0].name, "debian-12.iso");
        assert_eq!(f[0].size, 3_789_457_408);
        assert_eq!(f[0].urls.len(), 3);
        assert_eq!(
            f[0].urls[0].to_string(),
            "https://cn.example.com/debian-12.iso"
        );
        assert_eq!(
            f[0].urls[2].to_string(),
            "https://jp.example.com/debian-12.iso"
        );
        assert_eq!(
            f[0].checksum.as_deref(),
            Some("sha256:0011223344556677889900aabbccddeeff0011223344556677889900aabbccdd")
        );
        assert_eq!(f[1].checksum, None);
    }

    const V3: &str = r#"<?xml version="1.0" encoding="utf-8"?>
<metalink version="3.0" xmlns="http://www.metalinker.org/">
  <files>
    <file name="app.dmg">
      <size>1048576</size>
      <verification>
        <hash type="sha1">1234567890abcdef1234567890abcdef12345678</hash>
      </verification>
      <resources>
        <url type="http" preference="90">https://a.example.com/app.dmg</url>
        <url type="http" preference="100">https://b.example.com/app.dmg</url>
      </resources>
    </file>
  </files>
</metalink>"#;

    #[test]
    fn v3_preference_and_nested_verification_hash() {
        let f = parse(V3);
        assert_eq!(f.len(), 1);
        assert_eq!(f[0].urls.len(), 2);
        // preference 100 优先于 90。
        assert_eq!(f[0].urls[0].to_string(), "https://b.example.com/app.dmg");
        assert_eq!(
            f[0].checksum.as_deref(),
            Some("sha1:1234567890abcdef1234567890abcdef12345678")
        );
    }

    #[test]
    fn namespace_prefixes_are_stripped() {
        let doc = r#"<m:metalink xmlns:m="urn:ietf:params:xml:ns:metalink">
            <m:file name="a.bin"><m:url>https://a.example/a.bin</m:url></m:file>
        </m:metalink>"#;
        let f = parse(doc);
        assert_eq!(f.len(), 1);
        assert_eq!(urls(&f[0]), vec!["https://a.example/a.bin"]);
    }

    #[test]
    fn drops_unsupported_hash_and_dedupes_and_skips_invalid_url() {
        let doc = r#"<metalink xmlns="urn:ietf:params:xml:ns:metalink">
  <file name="x.bin">
    <hash type="crc32">ffffffff</hash>
    <url>https://x.example.com/x.bin</url>
    <url>https://x.example.com/x.bin</url>
    <url>http://&lt;invalid&gt;</url>
    <url>https://y.example.com/x.bin</url>
  </file>
</metalink>"#;
        let f = parse(doc);
        assert_eq!(f.len(), 1);
        assert_eq!(f[0].checksum, None, "crc32 不受支持");
        assert_eq!(f[0].urls.len(), 2, "去重 + 跳过非法 URL");
    }

    #[test]
    fn sha512_beats_weaker_hashes() {
        let strong512 = "f".repeat(128);
        let doc = format!(
            r#"<metalink xmlns="urn:ietf:params:xml:ns:metalink">
  <file name="y.bin">
    <hash type="md5">0123456789abcdef0123456789abcdef</hash>
    <hash type="sha-512">{strong512}</hash>
    <url>https://y.example.com/y.bin</url>
  </file>
</metalink>"#
        );
        let f = parse(&doc);
        assert_eq!(f[0].checksum, Some(format!("sha512:{strong512}")));
    }

    #[test]
    fn captures_sha1_piece_lists_and_rejects_others() {
        let doc = r#"<metalink xmlns="urn:ietf:params:xml:ns:metalink">
  <file name="p.bin">
    <size>6</size>
    <pieces length="3" type="sha-1">
      <hash>1111111111111111111111111111111111111111</hash>
      <hash>2222222222222222222222222222222222222222</hash>
    </pieces>
    <hash type="sha-256">aabb00112233445566778899aabbccddeeff00112233445566778899aabbccdd</hash>
    <url>https://x.example.com/p.bin</url>
  </file>
  <file name="q.bin">
    <pieces length="4" type="md5">
      <hash>33333333333333333333333333333333</hash>
    </pieces>
    <url>https://x.example.com/q.bin</url>
  </file>
</metalink>"#;
        let f = parse(doc);
        assert_eq!(f.len(), 2);
        assert_eq!(
            f[0].pieces,
            vec![
                "1111111111111111111111111111111111111111",
                "2222222222222222222222222222222222222222"
            ]
        );
        assert_eq!(f[0].piece_length, 3);
        assert!(f[0].checksum.as_deref().unwrap().starts_with("sha256:"));
        assert!(f[1].pieces.is_empty());
        assert_eq!(f[1].piece_length, 0);
    }

    #[test]
    fn rejects_short_piece_hashes() {
        let doc = r#"<metalink><file name="p.bin">
            <pieces length="3" type="sha-1"><hash>tooshort</hash></pieces>
            <url>https://x.example.com/p.bin</url>
        </file></metalink>"#;
        let f = parse(doc);
        assert!(f[0].pieces.is_empty(), "长度不是 40 的逐块哈希必须整体丢弃");
        assert_eq!(f[0].piece_length, 0);
    }

    #[test]
    fn urls_without_priority_keep_document_order_after_explicit_ones() {
        let doc = r#"<metalink><file name="a.bin">
            <url>https://first.example/a.bin</url>
            <url priority="5">https://explicit.example/a.bin</url>
            <url>https://second.example/a.bin</url>
        </file></metalink>"#;
        let f = parse(doc);
        assert_eq!(
            urls(&f[0]),
            vec![
                "https://explicit.example/a.bin",
                "https://first.example/a.bin",
                "https://second.example/a.bin",
            ]
        );
    }

    #[test]
    fn file_name_cannot_escape_directory() {
        let doc = r#"<metalink><file name="../../etc/passwd">
            <url>https://x.example/p</url></file></metalink>"#;
        let f = parse(doc);
        assert_eq!(f[0].name, ".. .. etc passwd");
    }

    #[test]
    fn garbage_input_yields_no_files() {
        assert!(parse("<html>404</html>").is_empty());
        assert!(parse("").is_empty());
        assert!(parse("not xml at all").is_empty());
    }

    #[test]
    fn handles_cdata_and_comments_and_self_closing_tags() {
        let doc = r#"<metalink>
  <!-- a comment with <file name="ghost"/> inside -->
  <file name="a.bin">
    <url><![CDATA[https://x.example/a.bin]]></url>
    <url/>
  </file>
</metalink>"#;
        let f = parse(doc);
        assert_eq!(f.len(), 1, "注释里的 file 不得被解析");
        assert_eq!(urls(&f[0]), vec!["https://x.example/a.bin"]);
    }

    #[test]
    fn decode_entities_covers_named_and_numeric() {
        assert_eq!(
            decode_entities("a&lt;b&gt;c&amp;d&quot;e&apos;f"),
            "a<b>c&d\"e'f"
        );
        assert_eq!(decode_entities("&#65;&#x42;"), "AB");
        assert_eq!(decode_entities("bare & ampersand"), "bare & ampersand");
        assert_eq!(decode_entities("no entities"), "no entities");
    }
}
