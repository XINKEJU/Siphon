//! 最小 URI 实现（RFC 3986 的实用子集）。
//!
//! **为什么不用 `url` crate**：`url` 会拖进 `idna` + ICU 数据（体积以 MB 计），
//! 与本项目的最小体积目标直接冲突。本模块只实现 Siphon 实际用到的面：
//! 解析、相对解析、scheme 改写、末段文件名、查询对拆分。
//!
//! **保留原始字节**：所有组件按原文保存，不做百分号归一化。
//! 专用链往返测试要求 `decode(encode(url)) == url`，任何「顺手规范化」
//! 都会破坏它（见 `special_links::tests::round_trips_percent_encoded_path`）。
//!
//! 与 `Foundation.URL` 的已知差异：
//! - 不做 IDN/punycode 转换（非 ASCII 主机按原文保留）；
//! - 不拒绝裸 `|`（真实 eD2K 链接就是 `ed2k://|file|a|1|H|`）。

use crate::percent;
use std::fmt;

/// 解析失败的原因。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum UriError {
    #[error("URI 为空")]
    Empty,
    #[error("URI 含非法字符：{0:?}")]
    IllegalChar(char),
    #[error("缺少 scheme：{0}")]
    MissingScheme(String),
    #[error("端口非法：{0}")]
    BadPort(String),
}

/// 已解析的 URI。组件均保留原始文本。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Uri {
    scheme: String,
    has_authority: bool,
    userinfo: Option<String>,
    host: String,
    port: Option<u16>,
    path: String,
    query: Option<String>,
    fragment: Option<String>,
}

impl Uri {
    /// 解析绝对 URI。必须带 scheme。
    pub fn parse(input: &str) -> Result<Self, UriError> {
        let r = RawRef::parse(input)?;
        let Some(scheme) = r.scheme.clone() else {
            return Err(UriError::MissingScheme(input.to_string()));
        };
        Ok(r.into_uri(scheme))
    }

    /// 解析绝对 URI，失败时返回 `None`（供「能解析就用」的宽松路径使用）。
    pub fn parse_opt(input: &str) -> Option<Self> {
        Self::parse(input).ok()
    }

    /// 以 `base` 为基准解析 `reference`（RFC 3986 §5.2）。
    ///
    /// `reference` 可以是绝对 URI、`//host/path`、绝对路径或相对路径。
    pub fn join(base: &Uri, reference: &str) -> Result<Self, UriError> {
        let r = RawRef::parse(reference)?;
        if r.scheme.is_some() {
            let scheme = r.scheme.clone().unwrap_or_default();
            return Ok(r.into_uri(scheme));
        }
        if reference.starts_with("//") {
            return Ok(r.into_uri(base.scheme.clone()));
        }

        let mut out = base.clone();
        out.fragment = r.fragment;
        if r.path.is_empty() {
            // 只有查询/片段变化：沿用 base 的路径，查询按 RFC 取 reference 的（若有）。
            out.query = match r.query {
                Some(q) => Some(q),
                None => base.query.clone(),
            };
            return Ok(out);
        }
        out.query = r.query;
        out.path = if r.path.starts_with('/') {
            remove_dot_segments(&r.path)
        } else {
            let dir = match base.path.rfind('/') {
                Some(i) => &base.path[..=i],
                None => "/",
            };
            remove_dot_segments(&format!("{dir}{}", r.path))
        };
        Ok(out)
    }

    pub fn scheme(&self) -> &str {
        &self.scheme
    }

    /// 主机（原文，未做 IDN 转换）。无 authority 时为空串。
    pub fn host(&self) -> &str {
        &self.host
    }

    pub fn port(&self) -> Option<u16> {
        self.port
    }

    /// `user:password` 原文；无则 `None`。
    pub fn userinfo(&self) -> Option<&str> {
        self.userinfo.as_deref()
    }

    pub fn path(&self) -> &str {
        &self.path
    }

    pub fn query(&self) -> Option<&str> {
        self.query.as_deref()
    }

    pub fn fragment(&self) -> Option<&str> {
        self.fragment.as_deref()
    }

    /// `host[:port]`，无 authority 时为空串。
    pub fn authority(&self) -> String {
        if !self.has_authority {
            return String::new();
        }
        match self.port {
            Some(p) => format!("{}:{}", self.host, p),
            None => self.host.clone(),
        }
    }

    /// 改写 scheme，其余原样保留。
    pub fn with_scheme(&self, scheme: &str) -> Self {
        let mut out = self.clone();
        out.scheme = scheme.to_ascii_lowercase();
        out
    }

    /// 路径末段，百分号解码后返回。路径为空或为 `/` 时返回空串。
    ///
    /// 与 `Foundation.URL.lastPathComponent` 的差异：不回退到 host，
    /// 因此 `ipfs://CID` 得到 `""` 而不是 `CID`。
    pub fn last_path_component(&self) -> String {
        let trimmed = self.path.trim_end_matches('/');
        let seg = match trimmed.rfind('/') {
            Some(i) => &trimmed[i + 1..],
            None => trimmed,
        };
        percent::decode_lossy(seg)
    }

    /// 末段扩展名（小写，不含点）。无扩展名时为空串。
    pub fn path_extension(&self) -> String {
        let last = self.last_path_component();
        match last.rfind('.') {
            Some(i) if i + 1 < last.len() => last[i + 1..].to_ascii_lowercase(),
            _ => String::new(),
        }
    }

    /// 路径是否指向目录：无路径、`/`、或以 `/` 结尾。
    pub fn looks_like_directory(&self) -> bool {
        self.path.is_empty() || self.path.ends_with('/')
    }

    /// 查询串拆成 `(name, value)`，两者均百分号解码（`+` 不视为空格）。
    ///
    /// 无 `=` 的项 value 为空串，与 `URLComponents.queryItems` 一致。
    pub fn query_pairs(&self) -> Vec<(String, String)> {
        let Some(q) = self.query.as_deref() else {
            return Vec::new();
        };
        q.split('&')
            .filter(|s| !s.is_empty())
            .map(|pair| match pair.find('=') {
                Some(i) => (
                    percent::decode_lossy(&pair[..i]),
                    percent::decode_lossy(&pair[i + 1..]),
                ),
                None => (percent::decode_lossy(pair), String::new()),
            })
            .collect()
    }
}

impl fmt::Display for Uri {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}:", self.scheme)?;
        if self.has_authority {
            write!(f, "//")?;
            if let Some(u) = &self.userinfo {
                write!(f, "{u}@")?;
            }
            write!(f, "{}", self.host)?;
            if let Some(p) = self.port {
                write!(f, ":{p}")?;
            }
        }
        write!(f, "{}", self.path)?;
        if let Some(q) = &self.query {
            write!(f, "?{q}")?;
        }
        if let Some(fr) = &self.fragment {
            write!(f, "#{fr}")?;
        }
        Ok(())
    }
}

/// 解析中间态：scheme 可缺省（相对引用）。
struct RawRef {
    scheme: Option<String>,
    has_authority: bool,
    userinfo: Option<String>,
    host: String,
    port: Option<u16>,
    path: String,
    query: Option<String>,
    fragment: Option<String>,
}

impl RawRef {
    fn parse(input: &str) -> Result<Self, UriError> {
        if input.is_empty() {
            return Err(UriError::Empty);
        }
        if let Some(c) = input.chars().find(|&c| is_illegal(c)) {
            return Err(UriError::IllegalChar(c));
        }

        // scheme：`ALPHA *( ALPHA / DIGIT / "+" / "-" / "." ) ":"`
        let (scheme, rest) = match scheme_prefix(input) {
            Some((s, rest)) => (Some(s.to_ascii_lowercase()), rest),
            None => (None, input),
        };

        let (rest, fragment) = match rest.find('#') {
            Some(i) => (&rest[..i], Some(rest[i + 1..].to_string())),
            None => (rest, None),
        };
        let (rest, query) = match rest.find('?') {
            Some(i) => (&rest[..i], Some(rest[i + 1..].to_string())),
            None => (rest, None),
        };

        let (has_authority, authority, path) = match rest.strip_prefix("//") {
            Some(after) => {
                let end = after.find(['/', '?', '#']).unwrap_or(after.len());
                (true, &after[..end], after[end..].to_string())
            }
            None => (false, "", rest.to_string()),
        };

        let (userinfo, host, port) = if has_authority {
            split_authority(authority)?
        } else {
            (None, String::new(), None)
        };

        Ok(Self {
            scheme,
            has_authority,
            userinfo,
            host,
            port,
            path,
            query,
            fragment,
        })
    }

    fn into_uri(self, scheme: String) -> Uri {
        Uri {
            scheme,
            has_authority: self.has_authority,
            userinfo: self.userinfo,
            host: self.host,
            port: self.port,
            path: self.path,
            query: self.query,
            fragment: self.fragment,
        }
    }
}

fn scheme_prefix(input: &str) -> Option<(&str, &str)> {
    let i = input.find(':')?;
    let head = &input[..i];
    let mut chars = head.chars();
    if !chars.next()?.is_ascii_alphabetic() {
        return None;
    }
    if !chars.all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '-' | '.')) {
        return None;
    }
    Some((head, &input[i + 1..]))
}

/// 拆分 authority：`[userinfo@]host[:port]`，host 可为 `[IPv6]`。
fn split_authority(auth: &str) -> Result<(Option<String>, String, Option<u16>), UriError> {
    let (userinfo, hostport) = match auth.rfind('@') {
        Some(i) => (Some(auth[..i].to_string()), &auth[i + 1..]),
        None => (None, auth),
    };
    if let Some(stripped) = hostport.strip_prefix('[') {
        // IPv6 字面量：端口只能在 `]` 之后。
        let Some(end) = stripped.find(']') else {
            return Ok((userinfo, hostport.to_string(), None));
        };
        let host = format!("[{}]", &stripped[..end]);
        let tail = &stripped[end + 1..];
        let port = match tail.strip_prefix(':') {
            Some(p) => Some(parse_port(p)?),
            None => None,
        };
        return Ok((userinfo, host, port));
    }
    match hostport.rfind(':') {
        Some(i) => {
            let p = &hostport[i + 1..];
            if p.is_empty() {
                Ok((userinfo, hostport[..i].to_string(), None))
            } else {
                Ok((userinfo, hostport[..i].to_string(), Some(parse_port(p)?)))
            }
        }
        None => Ok((userinfo, hostport.to_string(), None)),
    }
}

fn parse_port(s: &str) -> Result<u16, UriError> {
    s.parse::<u16>()
        .map_err(|_| UriError::BadPort(s.to_string()))
}

/// RFC 3986 §5.2.4 的 `remove_dot_segments`。
fn remove_dot_segments(path: &str) -> String {
    let mut out: Vec<&str> = Vec::new();
    let trailing = path.ends_with('/') || path.ends_with("/.") || path.ends_with("/..");
    for seg in path.split('/') {
        match seg {
            "" | "." => {}
            ".." => {
                out.pop();
            }
            s => out.push(s),
        }
    }
    let mut joined = out.join("/");
    if path.starts_with('/') {
        joined.insert(0, '/');
    }
    if trailing && !joined.ends_with('/') {
        joined.push('/');
    }
    joined
}

/// `Foundation.URL(string:)` 会拒绝的字符。
///
/// 刻意**不**包含 `|`：真实 eD2K 链接是 `ed2k://|file|name|size|hash|/`,
/// 拒绝它等于砍掉一个已支持的协议。
fn is_illegal(c: char) -> bool {
    c <= '\u{20}' || c == '\u{7f}' || matches!(c, '<' | '>' | '"')
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_components() {
        let u = Uri::parse("https://alice:secret@dav.example:8443/remote/a.zip?x=1#frag").unwrap();
        assert_eq!(u.scheme(), "https");
        assert_eq!(u.userinfo(), Some("alice:secret"));
        assert_eq!(u.host(), "dav.example");
        assert_eq!(u.port(), Some(8443));
        assert_eq!(u.path(), "/remote/a.zip");
        assert_eq!(u.query(), Some("x=1"));
        assert_eq!(u.fragment(), Some("frag"));
    }

    #[test]
    fn scheme_is_lowercased() {
        assert_eq!(Uri::parse("HTTPS://a/b").unwrap().scheme(), "https");
    }

    #[test]
    fn preserves_percent_encoding_verbatim() {
        let raw = "https://example.com/%E6%96%87%E4%BB%B6.zip";
        assert_eq!(Uri::parse(raw).unwrap().to_string(), raw);
    }

    #[test]
    fn rejects_missing_scheme_and_illegal_chars() {
        assert!(matches!(
            Uri::parse("example.com/a"),
            Err(UriError::MissingScheme(_))
        ));
        assert!(matches!(
            Uri::parse("http://<invalid>"),
            Err(UriError::IllegalChar('<'))
        ));
        assert!(matches!(Uri::parse(""), Err(UriError::Empty)));
        assert!(matches!(
            Uri::parse("http://h:99999/"),
            Err(UriError::BadPort(_))
        ));
    }

    #[test]
    fn handles_opaque_uris() {
        let m = Uri::parse("magnet:?xt=urn:btih:ABCD").unwrap();
        assert_eq!(m.scheme(), "magnet");
        assert!(m.host().is_empty());
        assert_eq!(m.query(), Some("xt=urn:btih:ABCD"));
        assert_eq!(m.to_string(), "magnet:?xt=urn:btih:ABCD");

        let d = Uri::parse("data:text/plain,hello").unwrap();
        assert_eq!(d.path(), "text/plain,hello");
    }

    #[test]
    fn accepts_bare_pipe_for_ed2k() {
        let u = Uri::parse("ed2k://|file|a.zip|1|ABC|/").unwrap();
        assert_eq!(u.scheme(), "ed2k");
        assert_eq!(u.to_string(), "ed2k://|file|a.zip|1|ABC|/");
    }

    #[test]
    fn ipv6_authority() {
        let u = Uri::parse("http://[::1]:8080/a").unwrap();
        assert_eq!(u.host(), "[::1]");
        assert_eq!(u.port(), Some(8080));
        assert_eq!(u.to_string(), "http://[::1]:8080/a");
    }

    #[test]
    fn with_scheme_keeps_everything_else() {
        let u = Uri::parse("webdavs://alice:secret@dav.example/remote/a.zip").unwrap();
        let t = u.with_scheme("https");
        assert_eq!(
            t.to_string(),
            "https://alice:secret@dav.example/remote/a.zip"
        );
        assert_eq!(u.scheme(), "webdavs", "原对象不变");
    }

    #[test]
    fn last_path_component_is_decoded() {
        let u = Uri::parse("https://h/a/%E6%96%87.zip").unwrap();
        assert_eq!(u.last_path_component(), "文.zip");
        assert_eq!(u.path_extension(), "zip");
        assert_eq!(Uri::parse("https://h/").unwrap().last_path_component(), "");
        assert_eq!(Uri::parse("ipfs://CID").unwrap().last_path_component(), "");
    }

    #[test]
    fn directory_detection() {
        assert!(Uri::parse("https://h").unwrap().looks_like_directory());
        assert!(Uri::parse("https://h/").unwrap().looks_like_directory());
        assert!(Uri::parse("https://h/dir/").unwrap().looks_like_directory());
        assert!(
            !Uri::parse("https://h/a.zip")
                .unwrap()
                .looks_like_directory()
        );
    }

    #[test]
    fn query_pairs_are_decoded() {
        let u = Uri::parse("https://h/?a=1&b=hello%20world&flag").unwrap();
        assert_eq!(
            u.query_pairs(),
            vec![
                ("a".to_string(), "1".to_string()),
                ("b".to_string(), "hello world".to_string()),
                ("flag".to_string(), String::new()),
            ]
        );
    }

    #[test]
    fn join_resolves_relative_references() {
        let base = Uri::parse("https://a.example/dir/list.m3u").unwrap();
        let cases = [
            ("a.bin", "https://a.example/dir/a.bin"),
            ("../b.bin", "https://a.example/b.bin"),
            ("./c.bin", "https://a.example/dir/c.bin"),
            ("/abs.bin", "https://a.example/abs.bin"),
            ("//other.example/x", "https://other.example/x"),
            ("https://z.example/y", "https://z.example/y"),
            ("?q=1", "https://a.example/dir/list.m3u?q=1"),
        ];
        for (r, want) in cases {
            assert_eq!(Uri::join(&base, r).unwrap().to_string(), want, "ref {r}");
        }
    }

    #[test]
    fn join_keeps_base_query_when_only_fragment_changes() {
        let base = Uri::parse("https://h/p?x=1").unwrap();
        assert_eq!(
            Uri::join(&base, "#f").unwrap().to_string(),
            "https://h/p?x=1#f"
        );
    }

    #[test]
    fn rejects_illegal_chars_in_reference() {
        let base = Uri::parse("https://h/d/").unwrap();
        assert!(Uri::join(&base, "a b.bin").is_err());
    }
}
