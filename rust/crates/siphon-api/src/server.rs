//! 最小回环 HTTP 服务：只处理 `POST /jsonrpc`。
//!
//! 刻意用标准库 `TcpListener` 而不引入 axum/hyper —— 兼容面只需一个端点，
//! 符合「最小体积」立项约束（见 DEVELOPMENT.md §4）。仅绑定 `127.0.0.1`，
//! Bearer token 复用 `siphon_core::local_auth` 的常量时间比较。
//!
//! 鉴权失败返回 401（与 Swift `RESTRouter` 传输层一致）；**业务错误一律
//! 走 JSON-RPC error 对象、HTTP 200**（契约 §7.1）—— aria2 客户端把 HTTP
//! 错误视为连接失败。

use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::Arc;

use siphon_core::local_auth;

use crate::aria2;
use crate::store::TaskStore;

/// 服务配置。
#[derive(Debug, Clone)]
pub struct ServerConfig {
    pub port: u16,
    /// Bearer token（明文，由上层从 0600 文件读入）。
    pub token: String,
    /// 单次请求 body 上限，防内存耗尽。默认 8 MiB。
    pub max_body: usize,
}

impl ServerConfig {
    pub fn new(port: u16, token: impl Into<String>) -> Self {
        Self {
            port,
            token: token.into(),
            max_body: 8 * 1024 * 1024,
        }
    }
}

/// 启动阻塞式回环服务。`spawn` 一个工作线程处理每个连接。
///
/// 返回前会绑定端口；绑定失败（端口占用）立即返回错误，便于上层报告。
pub fn serve<S: TaskStore + 'static>(config: ServerConfig, store: Arc<S>) -> std::io::Result<()> {
    let listener = TcpListener::bind(("127.0.0.1", config.port))?;
    let config = Arc::new(config);
    for stream in listener.incoming() {
        match stream {
            Ok(stream) => {
                let config = Arc::clone(&config);
                let store = Arc::clone(&store);
                std::thread::spawn(move || {
                    let _ = handle_connection(stream, &config, store.as_ref());
                });
            }
            Err(_) => continue, // 单个连接失败不影响服务。
        }
    }
    Ok(())
}

fn handle_connection<S: TaskStore>(
    mut stream: TcpStream,
    config: &ServerConfig,
    store: &S,
) -> std::io::Result<()> {
    let mut buf = Vec::new();
    let mut chunk = [0u8; 8192];
    // 读到 HTTP 头结束，再按 Content-Length 补全 body。
    let header_end = loop {
        if let Some(pos) = find_subsequence(&buf, b"\r\n\r\n") {
            break pos + 4;
        }
        if buf.len() >= config.max_body {
            stream.write_all(
                b"HTTP/1.1 413 Payload Too Large\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            )?;
            return Ok(());
        }
        let n = stream.read(&mut chunk)?;
        if n == 0 {
            return Ok(());
        }
        buf.extend_from_slice(&chunk[..n]);
    };

    let head = String::from_utf8_lossy(&buf[..header_end]);
    let mut lines = head.split("\r\n");
    let request_line = lines.next().unwrap_or("");
    let mut parts = request_line.split_whitespace();
    let method = parts.next().unwrap_or("");
    let path = parts.next().unwrap_or("");
    let mut auth: Option<&str> = None;
    let mut content_length = 0usize;
    for line in lines {
        if let Some((name, value)) = line.split_once(':') {
            let value = value.trim();
            if name.eq_ignore_ascii_case("authorization") {
                auth = Some(value);
            } else if name.eq_ignore_ascii_case("content-length") {
                content_length = value.parse().unwrap_or(0);
            }
        }
    }

    let authorized = auth
        .map(|a| local_auth::verify(Some(local_auth::presented_token(a)), &config.token))
        .unwrap_or(false);
    if !authorized {
        let body = b"Unauthorized";
        write_response(&mut stream, "401 Unauthorized", "text/plain", body)?;
        return Ok(());
    }

    if method != "POST" || path != "/jsonrpc" {
        let body = b"Not Found";
        write_response(&mut stream, "404 Not Found", "text/plain", body)?;
        return Ok(());
    }
    if content_length == 0 || content_length > config.max_body {
        let body = b"Payload Too Large";
        write_response(&mut stream, "413 Payload Too Large", "text/plain", body)?;
        return Ok(());
    }
    while buf.len() < header_end + content_length {
        let n = stream.read(&mut chunk)?;
        if n == 0 {
            break;
        }
        buf.extend_from_slice(&chunk[..n]);
    }
    let body_bytes = &buf[header_end..(header_end + content_length).min(buf.len())];
    let response = aria2::handle_request(body_bytes, store);
    let encoded = aria2::encode_response(&response);
    write_response(&mut stream, "200 OK", "application/json", &encoded)
}

fn write_response(
    stream: &mut TcpStream,
    status: &str,
    content_type: &str,
    body: &[u8],
) -> std::io::Result<()> {
    let head = format!(
        "HTTP/1.1 {status}\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    stream.write_all(head.as_bytes())?;
    stream.write_all(body)?;
    stream.flush()
}

/// 在字节流中定位子序列（避免引入额外依赖）。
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
    fn find_subsequence_basic() {
        assert_eq!(find_subsequence(b"abc\r\n\r\nbody", b"\r\n\r\n"), Some(3));
        assert_eq!(find_subsequence(b"abc", b"\r\n\r\n"), None);
        assert_eq!(find_subsequence(b"abc", b""), None);
    }
}
