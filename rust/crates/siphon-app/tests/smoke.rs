//! 真进程端到端：启动无界面宿主 → REST / MCP / CLI 全部打一遍。
//!
//! 各 crate 的单测已经证明「路由对」「命令对」，但只有把二进制真的跑起来，
//! 才能证明「组合起来能用」：数据目录权限、令牌带外传递、端口绑定、
//! 管理器注入、CLI 的 Bearer 头，任何一处漏了都会在这里失败。

use std::io::{BufRead, BufReader, Read, Write};
use std::net::{SocketAddr, TcpStream};
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

struct HostGuard(Child);

impl Drop for HostGuard {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

fn spawn_host(dir: &Path) -> (HostGuard, Arc<Mutex<String>>) {
    let mut child = Command::new(env!("CARGO_BIN_EXE_siphon-rust"))
        .args([
            "--data-dir",
            dir.to_str().unwrap(),
            "--download-dir",
            dir.to_str().unwrap(),
            "--port",
            "0",
            "--mcp-port",
            "0",
            "--no-bt",
        ])
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    let stderr = child.stderr.take().unwrap();
    let log = Arc::new(Mutex::new(String::new()));
    let writer = Arc::clone(&log);
    thread::spawn(move || {
        let mut reader = BufReader::new(stderr);
        let mut line = String::new();
        loop {
            line.clear();
            match reader.read_line(&mut line) {
                Ok(0) | Err(_) => break,
                Ok(_) => writer.lock().unwrap().push_str(&line),
            }
        }
    });
    (HostGuard(child), log)
}

fn wait_for_line(log: &Arc<Mutex<String>>, prefix: &str) -> String {
    let deadline = Instant::now() + Duration::from_secs(15);
    while Instant::now() < deadline {
        let text = log.lock().unwrap().clone();
        if let Some(line) = text.lines().find(|line| line.starts_with(prefix)) {
            return line[prefix.len()..].trim().to_string();
        }
        thread::sleep(Duration::from_millis(50));
    }
    panic!("等待 {prefix} 超时；日志：{}", log.lock().unwrap());
}

fn request(addr: SocketAddr, method: &str, path: &str, token: Option<&str>, body: &str) -> String {
    let mut stream = TcpStream::connect_timeout(&addr, Duration::from_secs(3)).unwrap();
    let auth = token
        .map(|token| format!("Authorization: Bearer {token}\r\n"))
        .unwrap_or_default();
    let request = format!(
        "{method} {path} HTTP/1.1\r\nHost: localhost\r\n{auth}Content-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    );
    stream.write_all(request.as_bytes()).unwrap();
    let mut reply = String::new();
    stream.read_to_string(&mut reply).unwrap();
    reply
}

#[test]
fn host_serves_rest_mcp_and_the_cli_with_one_bootstrap_token() {
    let dir = tempfile::tempdir().unwrap();
    let (_host, log) = spawn_host(dir.path());
    let rest = wait_for_line(&log, "REST:");
    let token = wait_for_line(&log, "TOKEN:");
    let mcp = wait_for_line(&log, "MCP:");
    assert_eq!(token.len(), 64, "{token}");
    assert_eq!(
        std::fs::read_to_string(dir.path().join("local-api-token"))
            .unwrap()
            .trim(),
        token
    );

    let rest_addr: SocketAddr = rest.trim_start_matches("http://").parse().unwrap();
    let mcp_addr: SocketAddr = mcp
        .trim_start_matches("http://")
        .trim_end_matches("/mcp")
        .parse()
        .unwrap();

    // 探针免鉴权；其余一律要 Bearer。
    assert!(request(rest_addr, "GET", "/ping", None, "").contains("\"ok\":true"));
    let unauthorized = request(rest_addr, "GET", "/tasks", None, "");
    assert!(unauthorized.starts_with("HTTP/1.1 401"), "{unauthorized}");
    let tasks = request(rest_addr, "GET", "/tasks", Some(&token), "");
    assert!(tasks.contains("\"ok\":true"), "{tasks}");
    assert!(tasks.contains("\"tasks\":[]"), "{tasks}");

    // 配置写入真的改了管理器的值，而不是回一份固定 JSON。
    let config = request(
        rest_addr,
        "POST",
        "/config",
        Some(&token),
        r#"{"globalConcurrent":6}"#,
    );
    assert!(config.contains("\"globalConcurrent\":6"), "{config}");

    // MCP 的服务卡片可发现，工具调用要令牌，与 Swift 同一条安全线。
    let card = request(
        mcp_addr,
        "GET",
        "/.well-known/mcp/server-card.json",
        None,
        "",
    );
    assert!(card.starts_with("HTTP/1.1 200"), "{card}");
    let denied = request(
        mcp_addr,
        "POST",
        "/mcp",
        None,
        r#"{"jsonrpc":"2.0","id":1,"method":"tools/list"}"#,
    );
    assert!(denied.starts_with("HTTP/1.1 401"), "{denied}");

    // CLI 用同一个令牌打同一个端口，输出可直接被脚本消费。
    let transport = siphon_cli::client::HttpTransport::new(format!("http://{rest_addr}"), &token);
    let argv: Vec<String> = vec!["status".into()];
    let mut out = Vec::new();
    let mut err = Vec::new();
    let code = siphon_cli::run(&argv, &transport, &mut out, &mut err);
    assert_eq!(code, 0, "{}", String::from_utf8_lossy(&err));
    assert!(String::from_utf8_lossy(&out).contains("tasks: 0"));
}
