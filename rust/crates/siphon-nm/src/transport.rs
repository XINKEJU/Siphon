//! 到回环控制面的最小 HTTP/1.1 客户端。
//!
//! 刻意不引入 HTTP 框架：网关只调用少数几个固定路径，用标准库
//! `TcpStream` 即可，且与 Swift 版 `URLSession` 的行为一一对应。
//! 所有传输失败统一记作状态 `0`，由网关映射为 `why:"not-running"`。

use std::io::{Read, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::time::Duration;

use serde_json::Value;

/// 传输层失败（连接、超时、写失败）与 Swift 版一致地记作状态 0。
pub const TRANSPORT_FAILURE: u16 = 0;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ControlResponse {
    pub status: u16,
    pub body: Vec<u8>,
}

impl ControlResponse {
    pub fn new(status: u16, body: impl Into<Vec<u8>>) -> Self {
        Self {
            status,
            body: body.into(),
        }
    }

    pub fn json_object(&self) -> Option<Value> {
        serde_json::from_slice::<Value>(&self.body)
            .ok()
            .filter(Value::is_object)
    }
}

/// 控制面客户端抽象。测试注入脚本化实现，二进制使用 [`HttpControlClient`]。
pub trait ControlClient: Send + Sync {
    fn request(
        &self,
        method: &str,
        path: &str,
        body: Option<&Value>,
        token: Option<&str>,
        timeout: Duration,
    ) -> ControlResponse;
}

#[derive(Debug, Clone)]
pub struct HttpControlClient {
    port: u16,
    connect_timeout: Duration,
}

impl HttpControlClient {
    pub fn new(port: u16) -> Self {
        Self {
            port,
            connect_timeout: Duration::from_millis(800),
        }
    }

    pub fn port(&self) -> u16 {
        self.port
    }
}

impl ControlClient for HttpControlClient {
    fn request(
        &self,
        method: &str,
        path: &str,
        body: Option<&Value>,
        token: Option<&str>,
        timeout: Duration,
    ) -> ControlResponse {
        let addr = match ("127.0.0.1", self.port).to_socket_addrs() {
            Ok(mut addrs) => match addrs.next() {
                Some(addr) => addr,
                None => return failed(),
            },
            Err(_) => return failed(),
        };
        let mut stream = match TcpStream::connect_timeout(&addr, self.connect_timeout) {
            Ok(stream) => stream,
            Err(_) => return failed(),
        };
        if stream.set_read_timeout(Some(timeout)).is_err() {
            return failed();
        }
        if stream.set_write_timeout(Some(timeout)).is_err() {
            return failed();
        }

        let payload = body
            .and_then(|v| serde_json::to_vec(v).ok())
            .unwrap_or_default();
        let mut head = format!(
            "{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{}\r\nConnection: close\r\n",
            self.port
        );
        if let Some(token) = token.filter(|t| !t.is_empty()) {
            head.push_str("Authorization: Bearer ");
            head.push_str(token);
            head.push_str("\r\n");
        }
        if body.is_some() {
            head.push_str("Content-Type: application/json\r\n");
            head.push_str(&format!("Content-Length: {}\r\n", payload.len()));
        }
        head.push_str("\r\n");

        let mut request = head.into_bytes();
        request.extend_from_slice(&payload);
        if stream.write_all(&request).is_err() {
            return failed();
        }
        if stream.flush().is_err() {
            return failed();
        }

        let mut raw = Vec::new();
        if stream.read_to_end(&mut raw).is_err() {
            return failed();
        }
        parse_response(&raw)
    }
}

fn failed() -> ControlResponse {
    ControlResponse::new(TRANSPORT_FAILURE, Vec::new())
}

/// 解析最小 HTTP 响应：状态行 + CRLFCRLF + body。
/// 控制面固定 `Connection: close` 且不分块，无需 chunked 解码。
fn parse_response(raw: &[u8]) -> ControlResponse {
    let split = find_subsequence(raw, b"\r\n\r\n")
        .map(|p| p + 4)
        .unwrap_or(0);
    let head = String::from_utf8_lossy(&raw[..split.min(raw.len())]);
    let status = head
        .split_whitespace()
        .nth(1)
        .and_then(|s| s.parse::<u16>().ok())
        .unwrap_or(TRANSPORT_FAILURE);
    ControlResponse::new(status, raw[split.min(raw.len())..].to_vec())
}

fn find_subsequence(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    if needle.is_empty() || haystack.len() < needle.len() {
        return None;
    }
    haystack.windows(needle.len()).position(|w| w == needle)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_status_and_body() {
        let raw = b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 11\r\n\r\n{\"ok\":true}";
        let response = parse_response(raw);
        assert_eq!(response.status, 200);
        assert_eq!(response.json_object().unwrap()["ok"], true);
    }

    #[test]
    fn malformed_response_is_transport_failure() {
        let response = parse_response(b"garbage");
        assert_eq!(response.status, TRANSPORT_FAILURE);
    }

    #[test]
    fn non_object_json_is_not_an_answer() {
        let response = ControlResponse::new(200, b"[1,2]");
        assert!(response.json_object().is_none());
    }
}
