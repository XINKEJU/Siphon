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
use crate::idempotency::{self, Idempotency, Lookup};

/// 控制面服务配置。
#[derive(Debug, Clone)]
pub struct ControlConfig {
    pub port: u16,
    /// Bearer token 明文（由上层从 0600 文件读入）。
    pub token: String,
    pub max_body: usize,
    /// 跨连接共享的幂等缓存。默认内存态；宿主可注入带持久化的实例。
    pub idempotency: Arc<Idempotency>,
}

impl ControlConfig {
    pub fn new(port: u16, token: impl Into<String>) -> Self {
        Self {
            port,
            token: token.into(),
            max_body: 8 * 1024 * 1024,
            idempotency: Arc::new(Idempotency::new()),
        }
    }

    /// 注入自定义幂等缓存（通常是绑定了数据目录持久化路径的实例）。
    pub fn with_idempotency(mut self, cache: Arc<Idempotency>) -> Self {
        self.idempotency = cache;
        self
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

    // Idempotency-Key：仅 POST 且 key 非空时启用。命中回放上次成功应答，
    // 同 key 异指纹回 409 —— 与 Swift NativeMessagingServer 两条 HTTP 路径同语义。
    let idem_key = request
        .header("Idempotency-Key")
        .map(str::trim)
        .filter(|key| !key.is_empty())
        .map(str::to_string);
    let idem_hash = idem_key
        .as_ref()
        .map(|_| idempotency::request_hash(&request.method, path, &request.body));
    if let (Some(key), Some(hash)) = (idem_key.as_deref(), idem_hash.as_deref()) {
        match config.idempotency.lookup("loopback", key, hash) {
            Lookup::Hit(cached) => {
                return write_response(&mut stream, 200, "OK", "application/json", &cached);
            }
            Lookup::Conflict => {
                let body = br#"{"ok":false,"code":"idempotency_conflict","error":"Idempotency key already used with a different request"}"#;
                return write_response(&mut stream, 409, "Conflict", "application/json", body);
            }
            Lookup::Miss => {}
        }
    }

    let (status, body): (u16, Vec<u8>);
    if request.method.eq_ignore_ascii_case("POST")
        && path == "/jsonrpc"
        && let Some(rpc_body) = backend.aria2(&request.body)
    {
        status = 200;
        body = rpc_body;
    } else {
        let reply: Reply = dispatch(&request.method, &request.path, &request.body, backend);
        status = reply.status;
        body = reply.encode();
    }

    // 只缓存成功应答（body 里 "ok":true），让客户端修正错误后能重试成功。
    // JSON-RPC 的应答没有 ok 字段，不走幂等录制（它的幂等由 RPC id 保证）。
    let ok_marker = br#""ok":true"#;
    if let (Some(key), Some(hash)) = (idem_key.as_deref(), idem_hash.as_deref())
        && body
            .windows(ok_marker.len())
            .any(|window| window == ok_marker)
    {
        config.idempotency.record("loopback", key, hash, &body);
    }
    let (reason, content_type) = match status {
        200 => ("OK", "application/json"),
        404 => ("Not Found", "application/json"),
        401 => ("Unauthorized", "text/plain"),
        _ => ("Error", "application/json"),
    };
    write_response(&mut stream, status, reason, content_type, &body)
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::control::{ActOutcome, AddRequest, TaskView};
    use siphon_core::mdm_contract::{AddAnswer, DownloadInfo};
    use std::io::{Read, Write};
    use std::sync::atomic::{AtomicUsize, Ordering};

    struct Counting {
        acts: AtomicUsize,
    }

    impl ControlBackend for Counting {
        fn app_label(&self) -> String {
            "Siphon".into()
        }
        fn recent(&self, _limit: usize) -> Vec<DownloadInfo> {
            Vec::new()
        }
        fn tasks(&self) -> Vec<TaskView> {
            Vec::new()
        }
        fn act(&self, _act: &str, _ids: &[String]) -> ActOutcome {
            self.acts.fetch_add(1, Ordering::SeqCst);
            ActOutcome::done()
        }
        fn add(&self, _request: &AddRequest) -> AddAnswer {
            AddAnswer::ok("new-id")
        }
    }

    /// 发一个带可选 Idempotency-Key 的 POST /act，返回 (状态行, body)。
    fn act(addr: SocketAddr, key: &str, body: &str) -> (String, String) {
        let mut stream = TcpStream::connect(addr).unwrap();
        let request = format!(
            "POST /act HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer test-token\r\n\
             Content-Type: application/json\r\nIdempotency-Key: {key}\r\nContent-Length: {}\r\n\
             Connection: close\r\n\r\n{body}",
            body.len()
        );
        stream.write_all(request.as_bytes()).unwrap();
        let mut response = String::new();
        stream.read_to_string(&mut response).unwrap();
        let status = response.lines().next().unwrap_or("").to_string();
        let text = response
            .split_once("\r\n\r\n")
            .map(|(_, body)| body.to_string())
            .unwrap_or_default();
        (status, text)
    }

    #[test]
    fn idempotency_replays_success_and_rejects_key_reuse() {
        let backend = Arc::new(Counting {
            acts: AtomicUsize::new(0),
        });
        let server =
            ControlServer::bind(ControlConfig::new(0, "test-token"), backend.clone()).unwrap();
        let addr = server.local_addr().unwrap();
        std::thread::spawn(move || {
            let _ = server.serve();
        });

        let body = r#"{"act":"pause"}"#;
        let (s1, b1) = act(addr, "key-1", body);
        assert!(s1.contains("200"), "{s1}");
        assert!(b1.contains("\"ok\":true"), "{b1}");
        assert_eq!(backend.acts.load(Ordering::SeqCst), 1);

        // 同 key 同 body：回放，后端不再执行。
        let (s2, b2) = act(addr, "key-1", body);
        assert!(s2.contains("200"), "{s2}");
        assert_eq!(b1, b2);
        assert_eq!(backend.acts.load(Ordering::SeqCst), 1);

        // 同 key 不同 body：409，后端也不执行。
        let (s3, b3) = act(addr, "key-1", r#"{"act":"resume"}"#);
        assert!(s3.contains("409"), "{s3}");
        assert!(b3.contains("idempotency_conflict"), "{b3}");
        assert_eq!(backend.acts.load(Ordering::SeqCst), 1);

        // 不同 key：正常执行。
        let (s4, _) = act(addr, "key-2", body);
        assert!(s4.contains("200"), "{s4}");
        assert_eq!(backend.acts.load(Ordering::SeqCst), 2);
    }

    #[test]
    fn missing_or_blank_idempotency_key_is_a_no_op() {
        let backend = Arc::new(Counting {
            acts: AtomicUsize::new(0),
        });
        let server =
            ControlServer::bind(ControlConfig::new(0, "test-token"), backend.clone()).unwrap();
        let addr = server.local_addr().unwrap();
        std::thread::spawn(move || {
            let _ = server.serve();
        });
        let (status, _) = act(addr, "", r#"{"act":"pause"}"#);
        assert!(status.contains("200"), "{status}");
        assert_eq!(backend.acts.load(Ordering::SeqCst), 1);
    }
}
