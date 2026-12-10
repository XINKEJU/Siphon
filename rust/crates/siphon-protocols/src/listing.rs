//! 目录展开：`webdav(s)://` 与 `ftp://` 的**纯解析**部分。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/WebDAVLister.swift` 与
//! `FTPDirectoryLister.swift` 里与网络无关的那一半。
//!
//! 为什么要展开：aria2 只下单个文件，没有目录递归；而「复制一个目录链接」
//! 是很常见的用法。Swift 版的结论是「一个目录 URL → 每个文件一条任务」，
//! 这里保持一致。
//!
//! # 分三层
//!
//! 1. 本模块：**形状判定**（[`looks_like_directory`]）与**文本解析**
//!    （[`webdav::parse_multistatus`] / [`ftp::parse_listing`]），零 I/O；
//! 2. `siphon-engine-external::lister`：真的发 `PROPFIND` / 跑 `curl --list-only`；
//! 3. `siphon-runtime`：把列出的文件变成多条下载任务。
//!
//! # 两条与 Swift 版一致的安全默认
//!
//! - **不递归**：子目录只记录下来（`is_directory = true`）但不展开 —— 递归一个
//!   公开 FTP 站点会瞬间产出上千条任务，而用户想要的可能只是当前这一层；
//! - **符号链接当文件**：`ls -l` 里的 `l` 行不当作目录，避免链接环导致无限递归。

use crate::percent;
use crate::uri::Uri;

/// 列出目录得到的一条条目。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ListingEntry {
    /// 文件名（已百分号解码，可直接落盘）。
    pub name: String,
    /// 字节数；未知为 0（NLST 拿不到大小）。
    pub size: i64,
    /// 是否目录。只有 MLSD / PROPFIND 的判定可信；NLST 一律当文件。
    pub is_directory: bool,
}

impl ListingEntry {
    pub fn file(name: impl Into<String>, size: i64) -> Self {
        Self {
            name: name.into(),
            size,
            is_directory: false,
        }
    }
}

/// 这些 scheme 支持目录展开。
pub const LISTABLE_SCHEMES: [&str; 4] = ["webdav", "webdavs", "ftp", "ftps"];

/// 是否是「看起来像目录」的链接。
///
/// 判据是**原始路径**以 `/` 结尾（`webdav://host/pub/`、`ftp://host/`）。
/// 与 Swift 版的差别：那边要绕开 `URL.path` 去掉尾斜杠的行为，而
/// [`Uri::path`] 返回的是原文，直接看结尾即可。查询串与片段先剥掉：
/// `ftp://host/pub/?x=1` 也是目录。
pub fn looks_like_directory(url: &str) -> bool {
    let Ok(uri) = Uri::parse(url) else {
        return false;
    };
    if !LISTABLE_SCHEMES.contains(&uri.scheme().to_ascii_lowercase().as_str()) {
        return false;
    }
    let path = uri.path();
    // 没有路径（`ftp://host`）或只有 `/`：都是根目录。
    path.is_empty() || path == "/" || path.ends_with('/')
}

/// 拼出目录下某个文件的 URL。`name` 会被百分号编码。
///
/// 为什么不复用服务端给的 `href`：PROPFIND 的 `href` 可能是绝对路径
/// （`/pub/a%20b.bin`）也可能是完整 URL，还可能带端口差异；而**名字**是稳定的。
/// 用「目录 URL + 编码后的名字」拼装，对两类服务器都对。
pub fn child_url(directory: &str, name: &str) -> String {
    let Ok(uri) = Uri::parse(directory) else {
        return directory.to_string();
    };
    let mut base = String::new();
    base.push_str(uri.scheme());
    base.push_str("://");
    if let Some(info) = uri.userinfo()
        && !info.is_empty()
    {
        base.push_str(info);
        base.push('@');
    }
    base.push_str(uri.host());
    if let Some(port) = uri.port() {
        base.push(':');
        base.push_str(&port.to_string());
    }
    let mut path = uri.path().to_string();
    if path.is_empty() {
        path.push('/');
    }
    if !path.ends_with('/') {
        path.push('/');
    }
    base.push_str(&path);
    base.push_str(&percent::encode_rfc3986(name));
    base
}

/// WebDAV `PROPFIND` 的请求体（`Depth: 1`）。与 Swift 版逐字节一致。
pub const PROPFIND_BODY: &str = r#"<?xml version="1.0" encoding="utf-8"?>
<propfind xmlns="DAV:"><prop><resourcetype/><getcontentlength/><displayname/></prop></propfind>"#;

pub mod webdav {
    use super::ListingEntry;
    use crate::percent;

    /// 解析 `207 Multi-Status` 响应体。
    ///
    /// 手写扫描而不是引 XML 库（与 [`crate::metalink`] 同一个理由：体积）。
    /// 只认四个元素：`response` / `href` / `displayname` / `getcontentlength` /
    /// `collection`，其余一律跳过 —— PROPFIND 的响应正是这四个字段加上噪声。
    ///
    /// 命名空间前缀（`D:href`、`d:href`）按「最后一个冒号之后」取本地名。
    pub fn parse_multistatus(xml: &str) -> Vec<ListingEntry> {
        let mut entries = Vec::new();
        let mut current: Option<Row> = None;
        let mut capture: Option<Field> = None;
        let mut buffer = String::new();
        let mut i = 0usize;

        while let Some(offset) = xml[i..].find('<') {
            let start = i + offset;
            if capture.is_some() {
                buffer.push_str(&xml[i..start]);
            }
            if xml[start..].starts_with("<!--") {
                i = skip_until(xml, start, "-->");
                continue;
            }
            if xml[start..].starts_with("<![CDATA[") {
                let from = start + "<![CDATA[".len();
                let end = xml[from..]
                    .find("]]>")
                    .map(|p| from + p)
                    .unwrap_or(xml.len());
                if capture.is_some() {
                    buffer.push_str(&xml[from..end]);
                }
                i = skip_until(xml, start, "]]>");
                continue;
            }
            if xml[start..].starts_with("<?") || xml[start..].starts_with("<!") {
                i = skip_until(xml, start, ">");
                continue;
            }
            let Some(close) = xml[start..].find('>').map(|p| start + p) else {
                break;
            };
            let raw = &xml[start + 1..close];
            i = close + 1;

            let is_end = raw.starts_with('/');
            let is_self_closing = raw.ends_with('/');
            let body = raw.trim_start_matches('/').trim_end_matches('/').trim();
            // 属性（`xmlns="DAV:"` 之类）不属于名字。
            let name = body.split_whitespace().next().unwrap_or("");
            let local = name.rsplit(':').next().unwrap_or(name);

            if is_self_closing {
                if local == "collection"
                    && let Some(row) = current.as_mut()
                {
                    row.is_directory = true;
                }
                continue;
            }

            match (is_end, local) {
                (false, "response") => {
                    current = Some(Row::default());
                    capture = None;
                    buffer.clear();
                }
                (true, "response") => {
                    if let Some(row) = current.take() {
                        let fallback = row
                            .href
                            .trim_end_matches('/')
                            .rsplit('/')
                            .next()
                            .map(percent::decode_lossy)
                            .unwrap_or_default();
                        let name = if row.display_name.trim().is_empty() {
                            fallback
                        } else {
                            row.display_name.trim().to_string()
                        };
                        if !name.is_empty() && name != "." && name != ".." {
                            // `href` 以 `/` 结尾就是集合（RFC 4918 的惯例）。这条不能省：
                            // 服务器回显的**目录自身**经常没有 `<collection/>`，靠它才
                            // 不会把目录当成文件去下载。
                            let is_directory =
                                row.is_directory || row.href.trim_end().ends_with('/');
                            entries.push(ListingEntry {
                                name,
                                size: row.size,
                                is_directory,
                            });
                        }
                    }
                    capture = None;
                    buffer.clear();
                }
                (false, "href") => {
                    capture = Some(Field::Href);
                    buffer.clear();
                }
                (false, "displayname") => {
                    capture = Some(Field::DisplayName);
                    buffer.clear();
                }
                (false, "getcontentlength") => {
                    capture = Some(Field::Size);
                    buffer.clear();
                }
                (false, "collection") => {
                    if let Some(row) = current.as_mut() {
                        row.is_directory = true;
                    }
                }
                (true, "href") => {
                    if let Some(row) = current.as_mut() {
                        row.href = buffer.trim().to_string();
                    }
                    capture = None;
                    buffer.clear();
                }
                (true, "displayname") => {
                    if let Some(row) = current.as_mut() {
                        row.display_name = buffer.clone();
                    }
                    capture = None;
                    buffer.clear();
                }
                (true, "getcontentlength") => {
                    if let Some(row) = current.as_mut() {
                        row.size = buffer.trim().parse().unwrap_or(0);
                    }
                    capture = None;
                    buffer.clear();
                }
                _ => {}
            }
        }
        entries
    }

    #[derive(Default)]
    struct Row {
        href: String,
        display_name: String,
        size: i64,
        is_directory: bool,
    }

    #[derive(Clone, Copy)]
    enum Field {
        Href,
        DisplayName,
        Size,
    }

    fn skip_until(xml: &str, from: usize, needle: &str) -> usize {
        xml[from..]
            .find(needle)
            .map(|p| from + p + needle.len())
            .unwrap_or(xml.len())
    }
}

pub mod ftp {
    use super::ListingEntry;

    /// 解析 `curl --list-only` 的输出。
    ///
    /// curl 的 FTP 后端可能给出三种形状（与 Swift 版同一套判定）：
    ///
    /// 1. **MLSD 机器列表**：`type=file;size=123; name with space.bin`
    ///    —— 事实是 `;` 分隔的 `key=value`，最后一个 `; ` 之后是名字；
    /// 2. **`ls -l` 长列表**（LIST 回退）：`-rw-r--r-- 1 u g 123 Jan 1 x.bin`；
    /// 3. **裸名字**（NLST）：`x.bin` —— 没有大小也没有类型，一律当文件。
    ///
    /// `total N` 这类汇总行、`.` / `..` 一律丢弃。
    pub fn parse_listing(raw: &str) -> Vec<ListingEntry> {
        let mut out = Vec::new();
        for line in raw.lines() {
            let trimmed = line.trim();
            if trimmed.is_empty() {
                continue;
            }
            // MLSD：第一个 `;` 之前必须含 `=`，否则不是事实串。
            if let Some(semi) = trimmed.find(';')
                && trimmed[..semi].contains('=')
                && let Some(entry) = parse_mlsd(trimmed)
            {
                out.push(entry);
                continue;
            }
            // `ls -l`：以 d / - / l 开头。
            if matches!(
                trimmed.as_bytes().first(),
                Some(b'd') | Some(b'-') | Some(b'l')
            ) {
                if let Some(entry) = parse_long_listing(trimmed) {
                    out.push(entry);
                }
                continue;
            }
            if trimmed.starts_with("total ") {
                continue;
            }
            if trimmed == "." || trimmed == ".." {
                continue;
            }
            out.push(ListingEntry::file(trimmed, 0));
        }
        out
    }

    /// `type=file;size=123;modify=20240101; name with space.bin`
    ///
    /// 在**最后一个** `; ` 处切分，名字里的空格才不会被吃掉。
    fn parse_mlsd(line: &str) -> Option<ListingEntry> {
        let sep = line.rfind("; ")?;
        let facts = &line[..sep];
        let name = line[sep + 2..].trim();
        if name.is_empty() || name == "." || name == ".." {
            return None;
        }
        let mut is_directory = false;
        let mut size = 0i64;
        for fact in facts.split(';') {
            let fact = fact.trim();
            if fact == "type=dir" {
                is_directory = true;
            } else if let Some(value) = fact.strip_prefix("size=") {
                size = value.parse().unwrap_or(0);
            } else if let Some(value) = fact.strip_prefix("sizd=") {
                // `sizd` 是目录的大小；只有当 size 缺失时才用。
                if size == 0 {
                    size = value.parse().unwrap_or(0);
                }
            }
        }
        Some(ListingEntry {
            name: name.to_string(),
            size,
            is_directory,
        })
    }

    /// `drwxr-xr-x 2 u g 4096 Jan 1 sub` / `-rw-r--r-- 1 u g 123 Jan 1 a.bin` /
    /// `lrwxrwxrwx 1 u g 4 Jan 1 link -> target`
    ///
    /// 符号链接（`l`）按**文件**处理：跟着链接递归可能撞上环。
    fn parse_long_listing(line: &str) -> Option<ListingEntry> {
        let fields: Vec<&str> = line.split_whitespace().collect();
        if fields.len() < 2 {
            return None;
        }
        let perms = fields[0];
        let kind = perms.as_bytes().first().copied()?;
        if !matches!(kind, b'd' | b'-' | b'l') {
            return None;
        }
        let name = match fields.iter().position(|f| *f == "->") {
            Some(arrow) if arrow > 0 => fields[arrow - 1],
            _ => fields[fields.len() - 1],
        };
        if name == "." || name == ".." {
            return None;
        }
        // 长列表的第 5 列是大小（`ls -l` 的固定列序）。
        let size = fields.get(4).and_then(|f| f.parse().ok()).unwrap_or(0);
        Some(ListingEntry {
            name: name.to_string(),
            size,
            is_directory: kind == b'd',
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn directory_shape_needs_a_trailing_slash() {
        assert!(looks_like_directory("webdav://host/pub/"));
        assert!(looks_like_directory("ftp://host/"));
        assert!(looks_like_directory("ftp://host"));
        assert!(looks_like_directory("ftps://host/pub/?x=1"));
        // 文件不带尾斜杠。
        assert!(!looks_like_directory("ftp://host/pub/a.bin"));
        assert!(!looks_like_directory("webdavs://host/pub"));
        // 非目录类 scheme 一律不展开（http 的目录页是 HTML，不是列表）。
        assert!(!looks_like_directory("https://host/pub/"));
        assert!(!looks_like_directory("s3://bucket/prefix/"));
        assert!(!looks_like_directory("不是链接"));
    }

    #[test]
    fn child_urls_keep_credentials_and_encode_the_name() {
        assert_eq!(
            child_url("webdav://user:pass@host:8080/pub/", "a b.bin"),
            "webdav://user:pass@host:8080/pub/a%20b.bin"
        );
        // 目录 URL 少了尾斜杠也要补上。
        assert_eq!(child_url("ftp://host/pub", "x.bin"), "ftp://host/pub/x.bin");
        // 根目录。
        assert_eq!(child_url("ftp://host", "x.bin"), "ftp://host/x.bin");
    }

    const MULTISTATUS: &str = r#"<?xml version="1.0" encoding="utf-8"?>
<D:multistatus xmlns:D="DAV:">
  <D:response>
    <D:href>/pub/</D:href>
    <D:propstat><D:prop>
      <D:resourcetype><D:collection/></D:resourcetype>
      <D:displayname>pub</D:displayname>
    </D:prop></D:propstat>
  </D:response>
  <D:response>
    <D:href>/pub/a%20b.bin</D:href>
    <D:propstat><D:prop>
      <D:resourcetype/>
      <D:getcontentlength>2048</D:getcontentlength>
      <D:displayname>a b.bin</D:displayname>
    </D:prop></D:propstat>
  </D:response>
  <D:response>
    <D:href>/pub/sub/</D:href>
    <D:propstat><D:prop>
      <D:resourcetype><D:collection/></D:resourcetype>
    </D:prop></D:propstat>
  </D:response>
  <D:response>
    <D:href>/pub/plain.txt</D:href>
    <D:propstat><D:prop>
      <D:resourcetype/>
      <D:getcontentlength>10</D:getcontentlength>
    </D:prop></D:propstat>
  </D:response>
</D:multistatus>"#;

    #[test]
    fn multistatus_yields_names_sizes_and_directories() {
        let entries = webdav::parse_multistatus(MULTISTATUS);
        assert_eq!(entries.len(), 4, "{entries:?}");
        assert_eq!(entries[0].name, "pub");
        assert!(entries[0].is_directory);
        assert_eq!(entries[1].name, "a b.bin");
        assert_eq!(entries[1].size, 2048);
        assert!(!entries[1].is_directory);
        assert_eq!(entries[2].name, "sub");
        assert!(entries[2].is_directory);
        // 没有 displayname 时用 href 末段（并百分号解码）。
        assert_eq!(entries[3].name, "plain.txt");
        assert_eq!(entries[3].size, 10);
    }

    #[test]
    fn a_trailing_slash_href_marks_a_collection_even_without_resourcetype() {
        // 有些服务器回显目录时既不给 `<collection/>` 也不给尺寸，只有 `href` 末尾的斜杠。
        let xml = "<multistatus><response><href>/d/</href></response>\
                   <response><href>/d/a.bin</href><getcontentlength>1</getcontentlength></response>\
                   </multistatus>";
        let entries = webdav::parse_multistatus(xml);
        assert_eq!(entries.len(), 2);
        assert!(entries[0].is_directory, "{entries:?}");
        assert!(!entries[1].is_directory);
    }

    #[test]
    fn multistatus_without_namespaces_parses_too() {
        let xml = "<multistatus><response><href>/d/x.bin</href>\
                   <propstat><prop><resourcetype/><getcontentlength>7\
                   </getcontentlength></prop></propstat></response></multistatus>";
        let entries = webdav::parse_multistatus(xml);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].name, "x.bin");
        assert_eq!(entries[0].size, 7);
    }

    #[test]
    fn multistatus_rejects_garbage_instead_of_panicking() {
        assert!(webdav::parse_multistatus("").is_empty());
        assert!(webdav::parse_multistatus("<response><href>unterminated").is_empty());
        assert!(webdav::parse_multistatus("<<<>>>").is_empty());
        // CDATA 与注释不参与解析。
        let xml = "<response><!-- <href>/nope</href> -->\
                   <href><![CDATA[/d/ok.bin]]></href></response>";
        let entries = webdav::parse_multistatus(xml);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].name, "ok.bin");
    }

    #[test]
    fn ftp_mlsd_rows_carry_type_and_size() {
        let raw = "type=file;size=4096;modify=20240101120000; a b.bin\n\
                   type=dir;sizd=0;modify=20240101120000; sub\n";
        let entries = ftp::parse_listing(raw);
        assert_eq!(entries.len(), 2);
        assert_eq!(entries[0].name, "a b.bin");
        assert_eq!(entries[0].size, 4096);
        assert!(!entries[0].is_directory);
        assert_eq!(entries[1].name, "sub");
        assert!(entries[1].is_directory);
    }

    #[test]
    fn ftp_long_listing_and_nlst_are_both_understood() {
        let raw = "total 8\n\
                   drwxr-xr-x 2 u g 4096 Jan  1 12:00 sub\n\
                   -rw-r--r-- 1 u g 1234 Jan  1 12:00 a.bin\n\
                   lrwxrwxrwx 1 u g    4 Jan  1 12:00 link -> a.bin\n\
                   plain-name.bin\n";
        let entries = ftp::parse_listing(raw);
        let names: Vec<&str> = entries.iter().map(|e| e.name.as_str()).collect();
        assert_eq!(names, ["sub", "a.bin", "link", "plain-name.bin"]);
        assert!(entries[0].is_directory);
        assert_eq!(entries[1].size, 1234);
        // 符号链接当文件（跟着递归会撞环）。
        assert!(!entries[2].is_directory);
        assert_eq!(entries[2].size, 4);
        // NLST：只知道名字。
        assert_eq!(entries[3].size, 0);
        assert!(!entries[3].is_directory);
    }

    #[test]
    fn ftp_listing_drops_dot_entries_and_blank_lines() {
        let raw = "\n.\n..\n\nreal.bin\n";
        let entries = ftp::parse_listing(raw);
        assert_eq!(entries.len(), 1);
        assert_eq!(entries[0].name, "real.bin");
    }
}
