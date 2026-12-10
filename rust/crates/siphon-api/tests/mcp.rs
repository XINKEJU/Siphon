//! MCP 的 socket 端到端：真 TCP 连接 → 鉴权 / Host 校验 / JSON-RPC。
//!
//! 分发逻辑已在 `mcp` 模块单测过，这里只验证**网络边界**是否守得住：
//! 没令牌的请求进不来、非回环 Host 的请求进不来、通知不回体。

use std::io::{Read, Write};
use std::net::TcpStream;
use std::sync::Arc;

use serde_json::Value;
use siphon_api::control::{ActOutcome, AddRequest, ControlBackend, TaskView};
use siphon_api::mcp_server::{McpConfig, McpServer};
use siphon_core::mdm_contract::{AddAnswer, DownloadInfo};

const TOKEN: &str = "test-token-1234";

struct Fake;

impl ControlBackend for Fake {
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
        ActOutcome::done()
    }
    fn add(&self, _request: &AddRequest) -> AddAnswer {
        AddAnswer::ok("task-1")
    }
    fn video(&self, request: &AddRequest) -> AddAnswer {
        self.add(request)
    }
    fn rules(&self) -> Value {
        serde_json::json!({"videoIntent": false})
    }
}

/// 起一个真服务，返回端口。
fn serve() -> u16 {
    // 端口 0：由系统分配，多个测试并行时不会抢同一个端口。
    let config = McpConfig {
        port: 0,
        ..McpConfig::new(TOKEN)
    };
    let server = McpServer::bind(config, Arc::new(Fake)).expect("测试端口应当能绑定");
    let port = server.local_addr().unwrap().port();
    std::thread::spawn(move || {
        let _ = server.serve();
    });
    port
}

/// 原始请求 → (状态码, 体)。连接是 `Connection: close`，读到 EOF 即可。
fn send(port: u16, request: &str) -> (u16, String) {
    let mut stream = TcpStream::connect(("127.0.0.1", port)).expect("连接测试服务");
    stream.write_all(request.as_bytes()).expect("写请求");
    stream.flush().unwrap();
    let mut raw = Vec::new();
    stream.read_to_end(&mut raw).expect("读应答");
    let text = String::from_utf8_lossy(&raw).into_owned();
    let status = text
        .split_whitespace()
        .nth(1)
        .and_then(|code| code.parse().ok())
        .unwrap_or(0);
    let body = text
        .split_once("\r\n\r\n")
        .map(|(_, body)| body.to_string())
        .unwrap_or_default();
    (status, body)
}

fn post(port: u16, host: &str, auth: Option<&str>, path: &str, body: &str) -> (u16, String) {
    let mut head =
        format!("POST {path} HTTP/1.1\r\nHost: {host}\r\nContent-Type: application/json\r\n");
    if let Some(auth) = auth {
        head.push_str(&format!("Authorization: Bearer {auth}\r\n"));
    }
    head.push_str(&format!(
        "Content-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    ));
    send(port, &format!("{head}{body}"))
}

fn get(port: u16, host: &str, path: &str) -> (u16, String) {
    send(
        port,
        &format!("GET {path} HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"),
    )
}

#[test]
fn the_server_card_is_reachable_without_a_token() {
    let port = serve();
    let (status, body) = get(port, "127.0.0.1", "/.well-known/mcp/server-card.json");
    assert_eq!(status, 200);
    let card: Value = serde_json::from_str(&body).expect("卡片是 JSON");
    assert_eq!(card["protocolVersion"], "2024-11-05");
    assert_eq!(card["tools"].as_array().map(|a| a.len()), Some(7));
    // 不鉴权的端点绝不能泄露令牌或本地路径。
    assert!(!body.contains(TOKEN), "{body}");
    assert!(!body.contains("/Users"), "{body}");
}

#[test]
fn requests_without_authorization_are_refused() {
    let port = serve();
    let body = r#"{"jsonrpc":"2.0","id":1,"method":"tools/list"}"#;

    let (status, payload) = post(port, "127.0.0.1", None, "/mcp", body);
    assert_eq!(status, 401);
    assert!(payload.contains("Unauthorized"), "{payload}");

    let (status, _) = post(port, "127.0.0.1", Some("wrong-token"), "/mcp", body);
    assert_eq!(status, 401, "错的令牌也必须拒");
}

#[test]
fn non_loopback_hosts_cannot_reach_the_tool_surface() {
    let port = serve();
    let body = r#"{"jsonrpc":"2.0","id":1,"method":"tools/list"}"#;
    // 带正确令牌也不放行：DNS rebinding 的前提就是 Host 不是回环名。
    let (status, _) = post(port, "evil.example", Some(TOKEN), "/mcp", body);
    assert_eq!(status, 403);
}

#[test]
fn tools_list_round_trips_over_the_wire() {
    let port = serve();
    let body = r#"{"jsonrpc":"2.0","id":7,"method":"tools/list"}"#;
    let (status, payload) = post(port, "127.0.0.1:18802", Some(TOKEN), "/mcp", body);
    assert_eq!(status, 200);
    let reply: Value = serde_json::from_str(&payload).expect("应答是 JSON");
    assert_eq!(reply["id"], 7);
    let tools = reply["result"]["tools"].as_array().expect("tools");
    assert_eq!(tools.len(), 7);
    assert_eq!(tools[0]["name"], "add_download");
}

#[test]
fn notifications_get_204_with_no_body() {
    let port = serve();
    let body = r#"{"jsonrpc":"2.0","method":"notifications/initialized"}"#;
    let (status, payload) = post(port, "localhost", Some(TOKEN), "/mcp", body);
    assert_eq!(status, 204);
    assert!(payload.is_empty(), "通知不该有应答体，实得：{payload}");
}

#[test]
fn unknown_paths_are_404() {
    let port = serve();
    let (status, payload) = post(port, "127.0.0.1", Some(TOKEN), "/tasks", "{}");
    assert_eq!(status, 404);
    assert!(payload.contains("-32001"), "{payload}");
}

#[test]
fn tools_call_reaches_the_backend() {
    let port = serve();
    let body = r#"{"jsonrpc":"2.0","id":2,"method":"tools/call",
                  "params":{"name":"add_download","arguments":{"url":"https://example.com/a.bin"}}}"#
        .replace('\n', "");
    let (status, payload) = post(port, "127.0.0.1", Some(TOKEN), "/mcp", &body);
    assert_eq!(status, 200);
    let reply: Value = serde_json::from_str(&payload).expect("应答是 JSON");
    assert_eq!(reply["result"]["isError"], false);
    assert!(
        reply["result"]["content"][0]["text"]
            .as_str()
            .unwrap()
            .contains("https://example.com/a.bin")
    );
}
