//! 回环控制面的 socket 层：鉴权 + 路由调用 + 应答编码。
//!
//! 路由本身在 [`crate::control::dispatch`]，这里只负责三件网络相关的事：
//!
//! 1. **只绑 `127.0.0.1`**（与 aria2 兼容面相同）；
//! 2. **Bearer 鉴权**，唯一例外是 `/ping`（契约 §3：它是无鉴权探针，
//!    任何本地进程都能请求，因此它**不得**返回任何敏感信息）；
//! 3. **业务错误走 HTTP 200**（与 Swift 一致）：浏览器扩展读 JSON 的 `ok`，
//!    不读状态码；只有鉴权失败是 401、未知路径是 404。

use std::net::{SocketAddr, TcpListener, TcpStream};
use std::sync::Arc;

use siphon_core::local_auth;

use crate::control::{ControlBackend, Reply, dispatch};
use crate::http_io::{Request, RequestLimits, read_request, write_response};

/// 控制面服务配置。
#[derive(Debug, Clone)]
pub struct ControlConfig {
    pub port: u16,
    /// Bearer token 明文（由上层从 0600 文件读入）。
    pub token: String,
    pub max_body: usize,
}

impl ControlConfig {
    pub fn new(port: u16, token: impl Into<String>) -> Self {
        Self {
            port,
            token: token.into(),
            max_body: 8 * 1024 * 1024,
        }
    }
}

/// 已绑定端口的控制面服务。测试用 `port = 0` 拿真实端口。
pub struct ControlServer {
    listener: TcpListener,
    config: Arc<ControlConfig>,
    backend: Arc<dyn ControlBackend>,
}

impl ControlServer {
    pub fn bind(config: ControlConfig, backend: Arc<dyn ControlBackend>) -> std::io::Result<Self> {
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
    config: &ControlConfig,
    backend: &dyn ControlBackend,
) -> std::io::Result<()> {
    let limits = RequestLimits {
        max_body: config.max_body,
    };
    let request = match read_request(&mut stream, limits) {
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
    match authorize(&request, config) {
        Auth::Allowed => {}
        Auth::MissingToken => {
            return write_response(
                &mut stream,
                401,
                "Unauthorized",
                "text/plain",
                b"Unauthorized",
            );
        }
        Auth::Denied => {
            return write_response(
                &mut stream,
                401,
                "Unauthorized",
                "text/plain",
                b"Unauthorized",
            );
        }
    }
    // aria2 JSON-RPC 与 REST 共用同一个端口：第三方客户端（AriaNg/Motrix）
    // 只会填一个地址，分成两个监听器会让「REST 能用、RPC 连不上」变成默认状态。
    let path = request.path.split('?').next().unwrap_or(&request.path);
    if request.method.eq_ignore_ascii_case("POST")
        && path == "/jsonrpc"
        && let Some(body) = backend.aria2(&request.body)
    {
        return write_response(&mut stream, 200, "OK", "application/json", &body);
    }
    let reply: Reply = dispatch(&request.method, &request.path, &request.body, backend);
    let body = reply.encode();
    let (reason, content_type) = match reply.status {
        200 => ("OK", "application/json"),
        404 => ("Not Found", "application/json"),
        401 => ("Unauthorized", "text/plain"),
        _ => ("Error", "application/json"),
    };
    write_response(&mut stream, reply.status, reason, content_type, &body)
}

enum Auth {
    Allowed,
    MissingToken,
    Denied,
}

/// `/ping` 例外：它是浏览器扩展的「服务在不在」探针，不加鉴权。
fn is_open_path(path: &str) -> bool {
    path.split('?').next().unwrap_or(path) == "/ping"
}

fn authorize(request: &Request, config: &ControlConfig) -> Auth {
    if config.token.is_empty() {
        // 没有配置令牌时只放行 `/ping`：让扩展能显示「未开启」，其余一律拒绝。
        return if is_open_path(&request.path) {
            Auth::Allowed
        } else {
            Auth::MissingToken
        };
    }
    if is_open_path(&request.path) {
        return Auth::Allowed;
    }
    match request.header("authorization") {
        Some(header) => {
            if local_auth::verify(Some(local_auth::presented_token(header)), &config.token) {
                Auth::Allowed
            } else {
                Auth::Denied
            }
        }
        None => Auth::MissingToken,
    }
}
