//! 最小 HTTP/1.1 读写：够回环控制面用，不引 axum/hyper。
//!
//! 只支持「一个请求、一个应答、`Connection: close`」这一种形态 —— 回环上的
//! 客户端（浏览器扩展的 Native Messaging 网关、AriaNg、脚本）都是这么用的。
//!
//! 三条硬约束：
//!
//! 1. **body 上限**：超过 [`RequestLimits::max_body`] 直接 413，别把内存吃光；
//! 2. **先头后体**：先读到 `\r\n\r\n`，再按 `Content-Length` 补 body，避免把
//!    头当 body 解析；
//! 3. **不做 chunked**：回环客户端不会发 chunked，真发了就当没有 body。

use std::io::{Read, Write};
use std::net::TcpStream;

/// 请求上限。
#[derive(Debug, Clone, Copy)]
pub struct RequestLimits {
    pub max_body: usize,
}

impl Default for RequestLimits {
    fn default() -> Self {
        Self {
            max_body: 8 * 1024 * 1024,
        }
    }
}

/// 解析出来的请求。
#[derive(Debug, Clone, Default)]
pub struct Request {
    pub method: String,
    pub path: String,
    /// 头名保持原样，比较时由调用方做大小写不敏感处理。
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

impl Request {
    /// 取头（大小写不敏感）。
    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(name))
            .map(|(_, value)| value.as_str())
    }
}

/// 读一个请求。连接直接关闭（没读到任何字节）返回 `Ok(None)`。
pub fn read_request(
    stream: &mut TcpStream,
    limits: RequestLimits,
) -> std::io::Result<Option<Request>> {
    let mut buf = Vec::new();
    let mut chunk = [0u8; 8192];
    let header_end = loop {
        if let Some(pos) = find_subsequence(&buf, b"\r\n\r\n") {
            break pos + 4;
        }
        if buf.len() >= limits.max_body {
            return Err(std::io::Error::new(
                std::io::ErrorKind::InvalidData,
                "请求头超过上限",
            ));
        }
        let read = stream.read(&mut chunk)?;
        if read == 0 {
            return Ok(None);
        }
        buf.extend_from_slice(&chunk[..read]);
    };

    let head = String::from_utf8_lossy(&buf[..header_end]).into_owned();
    let mut lines = head.split("\r\n");
    let request_line = lines.next().unwrap_or("");
    let mut parts = request_line.split_whitespace();
    let method = parts.next().unwrap_or("").to_string();
    let path = parts.next().unwrap_or("").to_string();
    let mut headers = Vec::new();
    let mut content_length = 0usize;
    for line in lines {
        if line.is_empty() {
            continue;
        }
        if let Some((name, value)) = line.split_once(':') {
            let value = value.trim().to_string();
            if name.eq_ignore_ascii_case("content-length") {
                content_length = value.parse().unwrap_or(0);
            }
            headers.push((name.to_string(), value));
        }
    }
    if content_length > limits.max_body {
        return Err(std::io::Error::new(
            std::io::ErrorKind::InvalidData,
            "请求体超过上限",
        ));
    }
    while buf.len() < header_end + content_length {
        let read = stream.read(&mut chunk)?;
        if read == 0 {
            break;
        }
        buf.extend_from_slice(&chunk[..read]);
    }
    let end = (header_end + content_length).min(buf.len());
    Ok(Some(Request {
        method,
        path,
        headers,
        body: buf[header_end..end].to_vec(),
    }))
}

/// 写一个应答并关闭（不 flush 之外的额外处理）。
pub fn write_response(
    stream: &mut TcpStream,
    status: u16,
    reason: &str,
    content_type: &str,
    body: &[u8],
) -> std::io::Result<()> {
    let head = format!(
        "HTTP/1.1 {status} {reason}\r\nContent-Type: {content_type}\r\n\
         Content-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    stream.write_all(head.as_bytes())?;
    stream.write_all(body)?;
    stream.flush()
}

/// 在字节流中定位子序列（避免引入额外依赖）。
pub fn find_subsequence(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    if needle.is_empty() || haystack.len() < needle.len() {
        return None;
    }
    haystack.windows(needle.len()).position(|w| w == needle)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn find_subsequence_basic() {
        assert_eq!(find_subsequence(b"abc\r\n\r\nbody", b"\r\n\r\n"), Some(3));
        assert_eq!(find_subsequence(b"abc", b"\r\n\r\n"), None);
        assert_eq!(find_subsequence(b"abc", b""), None);
    }
}
