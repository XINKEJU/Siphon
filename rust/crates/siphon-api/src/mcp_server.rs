//! MCP 的 socket 层：鉴权 + Host 校验 + 路由到 [`crate::mcp`]。
//!
//! 与 [`crate::control_server`] 分开两个监听端口（Swift 也是这样：REST 17801、
//! MCP 17802），因为开关独立 —— 关掉浏览器接管不该把 AI 接口一起关掉。
//!
//! 三件与业务无关的事必须在这里做完：
//!
//! 1. **只绑 `127.0.0.1`**：MCP 工具能增删任务，绝不能出现在局域网上。
//! 2. **Host 只能是回环名**：防 DNS rebinding —— 恶意页面的域名解析到
//!    127.0.0.1 之后，它发出的请求 `Host: evil.example` 会被这里拒掉。
//!    缺 `Host` 也拒（与 Swift 一致：少一道校验就等于没有）。
//! 3. **Bearer 鉴权**，唯一例外是服务卡片 `GET /.well-known/mcp/server-card.json`
//!    —— 客户端要靠它发现服务，所以它只能含静态元数据。

use std::net::{SocketAddr, TcpListener, TcpStream};
use std::sync::Arc;

use siphon_core::local_auth;

use crate::control::ControlBackend;
use crate::http_io::{Request, RequestLimits, read_request, write_response};
use crate::mcp::{MCP_PORT, Reply, handle_request, server_card};

/// 服务卡片路径。**不鉴权**，只给静态元数据。
pub const SERVER_CARD_PATH: &str = "/.well-known/mcp/server-card.json";

/// JSON-RPC 入口路径。
pub const MCP_PATH: &str = "/mcp";

/// Host 校验允许的回环名（与 Swift 的 `loopbackHosts` 同一张表）。
const LOOPBACK_HOSTS: [&str; 3] = ["127.0.0.1", "localhost", "::1"];

/// MCP 服务配置。
#[derive(Debug, Clone)]
pub struct McpConfig {
    pub port: u16,
    /// Bearer token 明文（由上层从 0600 文件读入）。空串 = 一律拒绝。
    pub token: String,
    pub max_body: usize,
}

impl McpConfig {
    pub fn new(token: impl Into<String>) -> Self {
        Self {
            port: MCP_PORT,
            token: token.into(),
            max_body: 4 * 1024 * 1024,
        }
    }
}

/// 已绑定端口的 MCP 服务。测试用 `port = 0` 拿真实端口。
pub struct McpServer {
    listener: TcpListener,
    config: Arc<McpConfig>,
    backend: Arc<dyn ControlBackend>,
}

impl McpServer {
    pub fn bind(config: McpConfig, backend: Arc<dyn ControlBackend>) -> std::io::Result<Self> {
        let listener = TcpListener::bind(("127.0.0.1", config.port))?;
        Ok(Self {
            listener,
            config: Arc::new(config),
            backend,
        })
    }

    pub fn local_addr(&self) -> std::io::Result<SocketAddr> {
        self.listener.local_addr()
    }

    /// 阻塞式服务循环。
    pub fn serve(self) -> std::io::Result<()> {
        let backend = self.backend;
        let config = self.config;
        for stream in self.listener.incoming() {
            let Ok(stream) = stream else { continue };
            let backend = Arc::clone(&backend);
            let config = Arc::clone(&config);
            std::thread::spawn(move || {
                let _ = handle_connection(stream, &config, backend.as_ref());
            });
        }
        Ok(())
    }
}

/// 处理一个连接（测试直接调它，不必起线程）。
pub fn handle_connection(
    mut stream: TcpStream,
    config: &McpConfig,
    backend: &dyn ControlBackend,
) -> std::io::Result<()> {
    let request = match read_request(
        &mut stream,
        RequestLimits {
            max_body: config.max_body,
        },
    ) {
        Ok(Some(request)) => request,
        Ok(None) => return Ok(()),
        Err(_) => {
            return write_response(
                &mut stream,
                413,
                "Payload Too Large",
                "text/plain",
                b"too large",
            );
        }
    };

    if !loopback_host(&request) {
        // 370 行也拒绝：DNS rebinding 的前提就是 Host 不是回环名。
        return write_response(
            &mut stream,
            403,
            "Forbidden",
            "application/json",
            br#"{"jsonrpc":"2.0","error":{"code":-32000,"message":"Forbidden"},"id":null}"#,
        );
    }

    let path = request.path.split('?').next().unwrap_or(&request.path);
    if path == SERVER_CARD_PATH {
        // 只有 GET 有意义；别的动词同样回卡片（无副作用，不必细究）。
        let card = server_card(
            siphon_core::product::identity::NAME,
            siphon_core::product::identity::VERSION,
        );
        let body = serde_json::to_vec(&card).unwrap_or_else(|_| b"{}".to_vec());
        return write_response(&mut stream, 200, "OK", "application/json", &body);
    }
    if path != MCP_PATH {
        return write_response(
            &mut stream,
            404,
            "Not Found",
            "application/json",
            br#"{"jsonrpc":"2.0","error":{"code":-32001,"message":"Not Found"},"id":null}"#,
        );
    }
    if !authorized(&request, config) {
        return write_response(
            &mut stream,
            401,
            "Unauthorized",
            "application/json",
            br#"{"jsonrpc":"2.0","error":{"code":-32000,"message":"Unauthorized"},"id":null}"#,
        );
    }

    match handle_request(&request.body, backend) {
        Reply::NoContent => write_response(&mut stream, 204, "No Content", "application/json", b""),
        Reply::Json(value) => {
            let body = serde_json::to_vec(&value).unwrap_or_else(|_| b"{}".to_vec());
            write_response(&mut stream, 200, "OK", "application/json", &body)
        }
    }
}

/// `Host` 必须是回环名。缺 `Host` 也拒。
fn loopback_host(request: &Request) -> bool {
    let Some(host) = request.header("host") else {
        return false;
    };
    match host_name(host) {
        Some(name) => LOOPBACK_HOSTS.contains(&name.as_str()),
        None => false,
    }
}

/// 去掉可选的端口与 IPv6 方括号：`[::1]:18802` → `::1`。
///
/// 裸 IPv6 有多个冒号，不能被当 `host:port` 拆 —— 拆了就把 `::1` 变成空串。
fn host_name(host: &str) -> Option<String> {
    let value = host.trim();
    if value.is_empty() {
        return None;
    }
    if let Some(rest) = value.strip_prefix('[') {
        let close = rest.find(']')?;
        let inner = &rest[..close];
        return (!inner.is_empty()).then(|| inner.to_ascii_lowercase());
    }
    if value.matches(':').count() > 1 {
        return Some(value.to_ascii_lowercase());
    }
    let name = value.split(':').next().unwrap_or("");
    (!name.is_empty()).then(|| name.to_ascii_lowercase())
}

fn authorized(request: &Request, config: &McpConfig) -> bool {
    if config.token.is_empty() {
        // 没配令牌时一律拒绝：MCP 能增删任务，不能像 `/ping` 那样敞开。
        return false;
    }
    match request.header("authorization") {
        Some(header) => {
            local_auth::verify(Some(local_auth::presented_token(header)), &config.token)
        }
        None => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn request(host: Option<&str>, auth: Option<&str>, path: &str, body: &str) -> Request {
        let mut headers = Vec::new();
        if let Some(host) = host {
            headers.push(("Host".to_string(), host.to_string()));
        }
        if let Some(auth) = auth {
            headers.push(("Authorization".to_string(), auth.to_string()));
        }
        Request {
            method: "POST".into(),
            path: path.into(),
            headers,
            body: body.as_bytes().to_vec(),
        }
    }

    #[test]
    fn host_names_are_normalised() {
        assert_eq!(host_name("127.0.0.1:18802").as_deref(), Some("127.0.0.1"));
        assert_eq!(host_name("LOCALHOST").as_deref(), Some("localhost"));
        // 裸 IPv6 不能被当 host:port 拆。
        assert_eq!(host_name("::1").as_deref(), Some("::1"));
        assert_eq!(host_name("[::1]:18802").as_deref(), Some("::1"));
        assert_eq!(host_name(""), None);
        assert_eq!(host_name("[]"), None);
    }

    #[test]
    fn only_loopback_hosts_pass_the_rebinding_guard() {
        assert!(loopback_host(&request(
            Some("127.0.0.1:18802"),
            None,
            "/mcp",
            ""
        )));
        assert!(loopback_host(&request(Some("localhost"), None, "/mcp", "")));
        assert!(!loopback_host(&request(
            Some("evil.example"),
            None,
            "/mcp",
            ""
        )));
        // 缺 Host 不得静默放行 —— 少一道校验等于没有。
        assert!(!loopback_host(&request(None, None, "/mcp", "")));
    }

    #[test]
    fn authorization_requires_a_non_empty_configured_token() {
        let with_token = McpConfig::new("secret");
        assert!(authorized(
            &request(Some("127.0.0.1"), Some("Bearer secret"), "/mcp", ""),
            &with_token
        ));
        assert!(!authorized(
            &request(Some("127.0.0.1"), Some("Bearer wrong"), "/mcp", ""),
            &with_token
        ));
        assert!(!authorized(
            &request(Some("127.0.0.1"), None, "/mcp", ""),
            &with_token
        ));

        // 令牌为空时一律拒绝（不像 `/ping` 那样敞开）。
        let no_token = McpConfig::new("");
        assert!(!authorized(
            &request(Some("127.0.0.1"), Some("Bearer "), "/mcp", ""),
            &no_token
        ));
    }

    #[test]
    fn config_defaults_to_the_offset_port() {
        assert_eq!(McpConfig::new("t").port, MCP_PORT);
        assert_eq!(MCP_PORT, 18802);
    }
}
