//! GUI 后端接线回归：界面与无界面宿主共用 `siphon_app::start`，
//! 这里不开窗口，只验证 GUI 拿到的 Runtime 真能服务 REST / 浏览器桥。

use std::io::{Read, Write};
use std::net::TcpStream;
use std::time::Duration;

use siphon_app::Options;

fn request(addr: std::net::SocketAddr, path: &str, token: Option<&str>) -> String {
    let mut stream = TcpStream::connect_timeout(&addr, Duration::from_secs(3)).unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(3)))
        .unwrap();
    let auth = token
        .map(|token| format!("Authorization: Bearer {token}\r\n"))
        .unwrap_or_default();
    let request =
        format!("GET {path} HTTP/1.1\r\nHost: localhost\r\n{auth}Connection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).unwrap();
    let mut reply = String::new();
    stream.read_to_string(&mut reply).unwrap();
    reply
}

#[test]
fn gui_runtime_serves_the_same_loopback_as_headless_host() {
    let dir = tempfile::tempdir().unwrap();
    let options = Options {
        data_dir: dir.path().to_path_buf(),
        download_dir: Some(dir.path().to_path_buf()),
        rest_port: 0,
        mcp_port: 0,
        enable_bt: false,
        enable_mcp: false,
    };

    let runtime = siphon_app::start(options).expect("GUI 应能启动后端 Runtime");
    assert_eq!(runtime.token.len(), 64);
    assert_eq!(
        std::fs::read_to_string(dir.path().join("local-api-token"))
            .unwrap()
            .trim(),
        runtime.token,
        "浏览器网关与 GUI 必须共用同一个令牌"
    );
    assert!(runtime.mcp_addr.is_none());
    assert!(request(runtime.rest_addr, "/ping", None).contains("\"ok\":true"));
    let unauthorized = request(runtime.rest_addr, "/tasks", None);
    assert!(unauthorized.starts_with("HTTP/1.1 401"), "{unauthorized}");
    let tasks = request(runtime.rest_addr, "/tasks", Some(&runtime.token));
    assert!(tasks.contains("\"ok\":true"), "{tasks}");
    // tick 必须可安全反复合用，界面主循环每 500 ms 调一次。
    runtime.tick();
    runtime.tick();
}
