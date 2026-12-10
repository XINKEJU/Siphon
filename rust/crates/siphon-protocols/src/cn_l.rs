//! Click'n'Load 2 接收端：解密、payload 解析与 HTTP 路由。
//!
//! 移植自 `macos/Sources/Siphon/Protocols/CnLPayload.swift`（加解密与 payload 解析）
//! 与 `CnLService.swift`（HTTP 路由）。
//!
//! # 边界：本模块是纯逻辑
//!
//! Swift 版把监听 socket 与解析写在同一个 `@MainActor` 类里；这里只保留**不需要
//! socket 就能确定**的部分：请求是否收齐、路由到哪个处理器、表单取值、解密、
//! 解析。监听与状态（`pending` 队列、自动加入）由服务层（`siphon-services`）
//! 持有，它只需要把收到的字节交给 [`route`] 并按结果调用 [`handle_encrypted`] /
//! [`handle_plain`]。
//!
//! # 安全前提
//!
//! 监听只绑 127.0.0.1，密钥是公开的 CnL2 密钥，因此**解密结果不构成信任**：
//! 任何网页都能构造一个 payload。Swift 版的做法是「不自动加入时先挂起给用户确认」，
//! 本模块保持同一前提 —— 只产出 [`CnLRequest`]，是否下载由上层决定。

use crate::aes::{self, BLOCK, CryptoError, KEY_LEN};
use crate::base64;
use crate::percent;
use crate::uri::Uri;

/// 公开的 Click'n'Load 2 共享密钥。
pub const DEFAULT_KEY: &str = "cb99b5cbc24db398";
/// CnL 的约定端口。
pub const DEFAULT_PORT: u16 = 9666;
/// 单个请求体上限（4 MiB）。超过即视为收齐，避免被超大 Content-Length 拖住。
pub const MAX_BODY: usize = 4 << 20;

/// 一条解密后的 CnL 请求。
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct CnLRequest {
    /// 去重后的来源链接（保持出现顺序）。
    pub sources: Vec<String>,
    pub comment: Option<String>,
    pub password: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub enum CnLError {
    #[error("payload 不是有效的 Base64")]
    BadBase64,
    #[error("CnL 密钥长度不正确")]
    BadKey,
    #[error("CnL payload 解密失败")]
    DecryptFailed,
    #[error("解密结果不是文本")]
    NotUtf8,
}

impl From<CryptoError> for CnLError {
    fn from(e: CryptoError) -> Self {
        match e {
            CryptoError::BadKey => CnLError::BadKey,
            CryptoError::BadLength | CryptoError::BadPadding => CnLError::DecryptFailed,
        }
    }
}

// ---------------------------------------------------------------- 加解密

/// 解密一个 base64 payload。
///
/// 沿用 Swift 版的三处宽容处理（野外 payload 常见）：`-`/`_` 当作 `+`/`/`、
/// 空格当作 `+`、补齐 `=` 填充。`cipher` 至少要有一个完整分组（即总长 > 16）。
pub fn decrypt(base64_payload: &str, key: &str) -> Result<String, CnLError> {
    let cleaned: String = base64_payload
        .trim()
        .chars()
        .map(|c| match c {
            '-' => '+',
            '_' => '/',
            ' ' => '+',
            other => other,
        })
        .collect();
    let padded = match cleaned.len() % 4 {
        0 => cleaned.clone(),
        r => {
            let mut s = cleaned.clone();
            s.extend(std::iter::repeat_n('=', 4 - r));
            s
        }
    };
    let cipher = base64::decode(&padded).ok_or(CnLError::BadBase64)?;
    if cipher.len() <= BLOCK {
        return Err(CnLError::BadBase64);
    }
    let plaintext = decrypt_cbc(&cipher, key.as_bytes())?;
    String::from_utf8(plaintext).map_err(|_| CnLError::NotUtf8)
}

/// AES-128-CBC 解密：前 16 字节是 IV，其余是 PKCS#7 填充的密文。
pub fn decrypt_cbc(cipher: &[u8], key: &[u8]) -> Result<Vec<u8>, CnLError> {
    let key = key_array(key)?;
    let (iv, body) = cipher.split_at(BLOCK);
    let mut iv16 = [0u8; BLOCK];
    iv16.copy_from_slice(iv);
    aes::cbc_decrypt(&key, &iv16, body).map_err(Into::into)
}

/// AES-128-CBC 加密：输出为 `IV || 密文`，与 [`decrypt`] 的布局互逆。
pub fn encrypt_cbc(plaintext: &[u8], key: &[u8], iv: &[u8; BLOCK]) -> Result<Vec<u8>, CnLError> {
    let key = key_array(key)?;
    let mut out = Vec::with_capacity(BLOCK + plaintext.len() + BLOCK);
    out.extend_from_slice(iv);
    out.extend_from_slice(&aes::cbc_encrypt(&key, iv, plaintext));
    Ok(out)
}

/// 加密成 base64（测试与回环验证用）。
pub fn encrypt(plaintext: &str, key: &str, iv: &[u8; BLOCK]) -> Result<String, CnLError> {
    let cipher = encrypt_cbc(plaintext.as_bytes(), key.as_bytes(), iv)?;
    Ok(base64::encode(&cipher))
}

fn key_array(key: &[u8]) -> Result<[u8; KEY_LEN], CnLError> {
    if key.len() != KEY_LEN {
        return Err(CnLError::BadKey);
    }
    let mut out = [0u8; KEY_LEN];
    out.copy_from_slice(key);
    Ok(out)
}

// ---------------------------------------------------------------- payload

/// 解析解密后的文本：`key=value` 行与裸链接。
///
/// 规则与 Swift 版逐条对应：
/// - `source=` 追加链接；`comment=` / `password=` 覆盖赋值；
/// - 其他含 `=` 的行忽略（未知字段）；
/// - 不含 `=` 的行当作裸链接；
/// - 链接须带 scheme；否则再试一次百分号解码；
/// - 最后按字面串去重，保留首次出现顺序。
pub fn parse_payload(text: &str) -> CnLRequest {
    let mut out = CnLRequest::default();
    for line in text.lines() {
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        if let Some(v) = trimmed.strip_prefix("source=") {
            append_source(&mut out.sources, v);
        } else if let Some(v) = trimmed.strip_prefix("comment=") {
            out.comment = Some(v.to_string());
        } else if let Some(v) = trimmed.strip_prefix("password=") {
            out.password = Some(v.to_string());
        } else if trimmed.contains('=') {
            continue;
        } else {
            append_source(&mut out.sources, trimmed);
        }
    }
    let mut seen = std::collections::BTreeSet::new();
    out.sources.retain(|s| seen.insert(s.clone()));
    out
}

fn append_source(out: &mut Vec<String>, raw: &str) {
    let value = raw.trim();
    if value.is_empty() {
        return;
    }
    if has_scheme(value) {
        out.push(value.to_string());
        return;
    }
    // 浏览器有时把链接整体再编码一次。
    if let Some(bytes) = percent::decode(value)
        && let Ok(decoded) = String::from_utf8(bytes)
        && has_scheme(&decoded)
    {
        out.push(decoded);
    }
}

fn has_scheme(value: &str) -> bool {
    Uri::parse_opt(value).is_some_and(|u| !u.scheme().is_empty())
}

// ---------------------------------------------------------------- HTTP 路由

/// 交叉域策略（Flash 时代遗留，扩展仍会先取它）。
pub const CROSS_DOMAIN_POLICY: &str = "<?xml version=\"1.0\"?>\n\
<!DOCTYPE cross-domain-policy SYSTEM \"http://www.adobe.com/xml/dtds/cross-domain-policy.dtd\">\n\
<cross-domain-policy>\n  <allow-access-from domain=\"*\" to-ports=\"9666\"/>\n</cross-domain-policy>";

/// 请求是否已经收齐（可以交给 [`route`] 了）。
///
/// 非 POST 请求、或拿不到 `Content-Length` 时一律视为收齐 —— 宁可让处理器回 400，
/// 也不要为了等一个不存在的长度把连接挂死。
pub fn has_complete_request(data: &[u8]) -> bool {
    let Some(header_end) = find(data, b"\r\n\r\n") else {
        return false;
    };
    let header = String::from_utf8_lossy(&data[..header_end]).into_owned();
    if !header.starts_with("POST") {
        return true;
    }
    let mut length: Option<usize> = None;
    for line in header.lines().skip(1) {
        let Some(colon) = line.find(':') else {
            continue;
        };
        if line[..colon].trim().eq_ignore_ascii_case("content-length") {
            length = line[colon + 1..].trim().parse::<usize>().ok();
            break;
        }
    }
    let Some(length) = length else {
        return true;
    };
    if length > MAX_BODY {
        return true;
    }
    data.len() - (header_end + 4) >= length
}

/// 路由结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Route {
    /// `GET /crossdomain.xml`
    CrossDomain,
    /// `POST /flash/addcrypted2`，携带原始表单体。
    Encrypted(String),
    /// `POST /flash/add`，携带原始表单体。
    Plain(String),
    /// `GET /`
    Root,
    NotFound,
    BadRequest,
}

/// 解析一个完整请求并路由。
pub fn route(data: &[u8]) -> Route {
    let raw = String::from_utf8_lossy(data).into_owned();
    let Some(header_end) = raw.find("\r\n\r\n") else {
        return Route::BadRequest;
    };
    let body = raw[header_end + 4..].to_string();
    let request_line = raw[..header_end].lines().next().unwrap_or("");
    let mut parts = request_line.split(' ');
    let (Some(method), Some(path)) = (parts.next(), parts.next()) else {
        return Route::BadRequest;
    };
    match (method, path) {
        ("GET", "/crossdomain.xml") => Route::CrossDomain,
        ("POST", "/flash/addcrypted2") => Route::Encrypted(body),
        ("POST", "/flash/add") => Route::Plain(body),
        ("GET", "/") => Route::Root,
        _ => Route::NotFound,
    }
}

/// 表单里某个字段的原始（未解码）值。
pub fn form_value<'a>(name: &str, form: &'a str) -> Option<&'a str> {
    for pair in form.split('&') {
        let Some(eq) = pair.find('=') else {
            continue;
        };
        if &pair[..eq] == name {
            return Some(&pair[eq + 1..]);
        }
    }
    None
}

/// 处理结果：HTTP 响应字节、解析出的请求（可能为空）、以及要呈现给用户的错误。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Outcome {
    pub response: Vec<u8>,
    pub request: Option<CnLRequest>,
    pub error: Option<String>,
}

impl Outcome {
    fn plain(status: &str, body: &str) -> Self {
        Self {
            response: http_response(status, body, "text/plain; charset=utf-8"),
            request: None,
            error: None,
        }
    }
}

/// `POST /flash/addcrypted2`：`data=<base64>`。
pub fn handle_encrypted(form: &str, key: &str) -> Outcome {
    let Some(encoded) = form_value("data", form) else {
        return Outcome::plain("400 Bad Request", "missing data");
    };
    if encoded.is_empty() {
        return Outcome::plain("400 Bad Request", "missing data");
    }
    match decrypt(encoded, key) {
        Ok(plaintext) => {
            let request = parse_payload(&plaintext);
            if request.sources.is_empty() {
                return Outcome::plain("200 OK", "OK");
            }
            let mut out = Outcome::plain("200 OK", "OK");
            out.request = Some(request);
            out
        }
        Err(e) => {
            let mut out = Outcome::plain("400 Bad Request", "decrypt failed");
            out.error = Some(e.to_string());
            out
        }
    }
}

/// `POST /flash/add`：`urls=` 或 `url=`，换行或 `%0A` 分隔。
pub fn handle_plain(form: &str) -> Outcome {
    let raw = form_value("urls", form)
        .or_else(|| form_value("url", form))
        .unwrap_or("");
    let decoded = percent::decode(raw)
        .and_then(|b| String::from_utf8(b).ok())
        .unwrap_or_else(|| raw.to_string());
    let sources: Vec<String> = decoded
        .lines()
        .map(str::trim)
        .filter(|l| !l.is_empty() && has_scheme(l))
        .map(str::to_string)
        .collect();
    if sources.is_empty() {
        return Outcome::plain("200 OK", "OK");
    }
    let mut out = Outcome::plain("200 OK", "OK");
    out.request = Some(CnLRequest {
        sources,
        comment: None,
        password: None,
    });
    out
}

/// 拼一个 `Connection: close` 的最小 HTTP/1.1 响应。
pub fn http_response(status: &str, body: &str, content_type: &str) -> Vec<u8> {
    let head = format!(
        "HTTP/1.1 {status}\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    let mut out = head.into_bytes();
    out.extend_from_slice(body.as_bytes());
    out
}

fn find(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    if needle.is_empty() || haystack.len() < needle.len() {
        return None;
    }
    haystack.windows(needle.len()).position(|w| w == needle)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn iv() -> [u8; BLOCK] {
        let mut iv = [0u8; BLOCK];
        for (i, b) in iv.iter_mut().enumerate() {
            *b = (i as u8).wrapping_mul(7).wrapping_add(3);
        }
        iv
    }

    #[test]
    fn decrypts_a_payload_produced_by_encrypt() {
        let plaintext = "source=https://a.example/1.zip\ncomment=hello\npassword=pw";
        let encoded = encrypt(plaintext, DEFAULT_KEY, &iv()).unwrap();
        assert_eq!(decrypt(&encoded, DEFAULT_KEY).unwrap(), plaintext);
    }

    #[test]
    fn tolerates_url_safe_alphabet_and_missing_padding() {
        let plaintext = "source=https://a.example/1.zip";
        let encoded = encrypt(plaintext, DEFAULT_KEY, &iv()).unwrap();
        // 模拟浏览器把 + / 换掉、吃掉末尾填充、空格替换 +。
        let mangled = encoded
            .trim_end_matches('=')
            .replace('+', "-")
            .replace('/', "_");
        assert_eq!(decrypt(&mangled, DEFAULT_KEY).unwrap(), plaintext);
    }

    #[test]
    fn rejects_short_payloads_and_bad_keys() {
        assert_eq!(decrypt("", DEFAULT_KEY), Err(CnLError::BadBase64));
        assert_eq!(
            decrypt("AAAAAAAAAAAAAAAAAAAAAA", DEFAULT_KEY),
            Err(CnLError::BadBase64)
        );
        let encoded = encrypt("source=https://a.example/1.zip", DEFAULT_KEY, &iv()).unwrap();
        assert_eq!(decrypt(&encoded, "short"), Err(CnLError::BadKey));
        // 篡改密文 → 填充校验失败。
        let mut bytes = base64::decode(&encoded).unwrap();
        let last = bytes.len() - 1;
        bytes[last] ^= 0xff;
        let broken = base64::encode(&bytes);
        assert_eq!(decrypt(&broken, DEFAULT_KEY), Err(CnLError::DecryptFailed));
    }

    #[test]
    fn parses_payload_lines() {
        let text = "source=https://a.example/1.zip\n\
                    comment=my pack\n\
                    password=secret\n\
                    jk=session-token\n\
                    https://b.example/2.zip\n\
                    \n\
                    source=https://a.example/1.zip";
        let req = parse_payload(text);
        assert_eq!(
            req.sources,
            vec![
                "https://a.example/1.zip".to_string(),
                "https://b.example/2.zip".to_string()
            ]
        );
        assert_eq!(req.comment.as_deref(), Some("my pack"));
        assert_eq!(req.password.as_deref(), Some("secret"));
    }

    #[test]
    fn percent_encoded_source_is_decoded_once() {
        let req = parse_payload("source=https%3A%2F%2Fa.example%2F1.zip");
        assert_eq!(req.sources, vec!["https://a.example/1.zip".to_string()]);
        // 没有 scheme 的行既不算链接也不算字段。
        assert!(parse_payload("not a url").sources.is_empty());
    }

    #[test]
    fn last_comment_and_password_win() {
        let req = parse_payload("comment=a\ncomment=b\npassword=1\npassword=2");
        assert_eq!(req.comment.as_deref(), Some("b"));
        assert_eq!(req.password.as_deref(), Some("2"));
    }

    #[test]
    fn completeness_follows_content_length() {
        let head = b"POST /flash/addcrypted2 HTTP/1.1\r\nContent-Length: 10\r\n\r\n";
        let mut partial = head.to_vec();
        partial.extend_from_slice(b"abc");
        assert!(!has_complete_request(&partial));
        partial.extend_from_slice(b"defghij");
        assert!(has_complete_request(&partial));

        // GET 不看长度。
        assert!(has_complete_request(b"GET / HTTP/1.1\r\n\r\n"));
        // 缺 Content-Length 时不等待。
        assert!(has_complete_request(b"POST /flash/add HTTP/1.1\r\n\r\nx"));
        // 头部没收齐。
        assert!(!has_complete_request(b"POST /flash/add HTTP/1.1\r\n"));
        // 超大长度不等待。
        let huge = format!(
            "POST /flash/add HTTP/1.1\r\nContent-Length: {}\r\n\r\n",
            MAX_BODY + 1
        );
        assert!(has_complete_request(huge.as_bytes()));
    }

    #[test]
    fn routes_by_method_and_path() {
        let get = b"GET /crossdomain.xml HTTP/1.1\r\n\r\n";
        assert_eq!(route(get), Route::CrossDomain);
        let post = b"POST /flash/addcrypted2 HTTP/1.1\r\n\r\ndata=AAA";
        assert_eq!(route(post), Route::Encrypted("data=AAA".into()));
        let plain = b"POST /flash/add HTTP/1.1\r\n\r\nurls=x";
        assert_eq!(route(plain), Route::Plain("urls=x".into()));
        assert_eq!(route(b"GET / HTTP/1.1\r\n\r\n"), Route::Root);
        assert_eq!(route(b"GET /nope HTTP/1.1\r\n\r\n"), Route::NotFound);
        assert_eq!(route(b"garbage"), Route::BadRequest);
        assert_eq!(route(b"BROKEN\r\n\r\n"), Route::BadRequest);
    }

    #[test]
    fn form_value_takes_the_first_match() {
        assert_eq!(form_value("data", "a=1&data=xyz&data=2"), Some("xyz"));
        assert_eq!(form_value("data", "a=1"), None);
        assert_eq!(form_value("data", "data"), None);
    }

    #[test]
    fn encrypted_handler_returns_the_request() {
        let plaintext = "source=https://a.example/1.zip\npassword=pw";
        let encoded = encrypt(plaintext, DEFAULT_KEY, &iv()).unwrap();
        let form = format!("data={encoded}");
        let out = handle_encrypted(&form, DEFAULT_KEY);
        assert_eq!(out.error, None);
        let req = out.request.expect("应产出请求");
        assert_eq!(req.sources, vec!["https://a.example/1.zip".to_string()]);
        assert_eq!(req.password.as_deref(), Some("pw"));
        assert!(
            String::from_utf8(out.response)
                .unwrap()
                .starts_with("HTTP/1.1 200 OK\r\n")
        );
    }

    #[test]
    fn encrypted_handler_reports_missing_data_and_bad_ciphertext() {
        let out = handle_encrypted("other=1", DEFAULT_KEY);
        assert!(out.request.is_none());
        assert!(
            String::from_utf8(out.response)
                .unwrap()
                .contains("400 Bad Request")
        );
        assert_eq!(out.error, None);

        let out = handle_encrypted("data=", DEFAULT_KEY);
        assert!(
            String::from_utf8(out.response)
                .unwrap()
                .contains("missing data")
        );

        let out = handle_encrypted("data=!!!!", DEFAULT_KEY);
        assert_eq!(out.error.as_deref(), Some("payload 不是有效的 Base64"));
        assert!(
            String::from_utf8(out.response)
                .unwrap()
                .contains("decrypt failed")
        );
    }

    #[test]
    fn empty_payload_is_accepted_without_a_request() {
        let encoded = encrypt("comment=nothing here", DEFAULT_KEY, &iv()).unwrap();
        let out = handle_encrypted(&format!("data={encoded}"), DEFAULT_KEY);
        assert!(out.request.is_none());
        assert!(
            String::from_utf8(out.response)
                .unwrap()
                .starts_with("HTTP/1.1 200 OK")
        );
    }

    #[test]
    fn plain_handler_splits_newlines_and_percent_0a() {
        let out = handle_plain("urls=https://a.example/1.zip%0Ahttps://b.example/2.zip");
        assert_eq!(
            out.request.unwrap().sources,
            vec![
                "https://a.example/1.zip".to_string(),
                "https://b.example/2.zip".to_string()
            ]
        );
        // `url` 是 `urls` 之外的别名。
        let out = handle_plain("url=https://c.example/3.zip");
        assert_eq!(
            out.request.unwrap().sources,
            vec!["https://c.example/3.zip".to_string()]
        );
        // 没有链接时仍然 200。
        let out = handle_plain("urls=");
        assert!(out.request.is_none());
    }

    #[test]
    fn response_has_content_length_and_closes() {
        let resp = String::from_utf8(http_response("200 OK", "abc", "text/plain")).unwrap();
        assert!(resp.contains("Content-Length: 3"));
        assert!(resp.contains("Connection: close"));
        assert!(resp.ends_with("\r\n\r\nabc"));
    }
}
