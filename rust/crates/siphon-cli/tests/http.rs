//! 真 socket 的传输层测试。
//!
//! 单元测试用的是假 `Transport`，它证明不了 ureq 那一层：401 会不会被当成
//! 「传输失败」、`ok:false` 会不会被忽略、请求体与头有没有真发出去。这里起
//! 一个只答一次的假服务端，把这些判定逐条钉住。

use std::io::{Read, Write};
use std::net::TcpListener;

use serde_json::json;
use siphon_cli::client::{CliError, HttpTransport, Transport};

/// 起一个只处理一次请求的假服务端。回 (端点, 线程句柄)，句柄的产出是**收到
/// 的原始请求文本**，好断言头与体。
///
/// 必须先**读完请求体**再应答：如果带着未读数据关 socket，内核会发 RST，
/// 已经写出去的应答会被丢掉 —— 客户端于是看到「响应被截断」。这类竞态在
/// 单独跑一个测试时看不出来，一并行就必现。
fn serve_once(status: u16, body: &'static str) -> (String, std::thread::JoinHandle<String>) {
    let listener = TcpListener::bind("127.0.0.1:0").expect("绑端口");
    let addr = listener.local_addr().unwrap();
    let handle = std::thread::spawn(move || {
        let (mut stream, _) = listener.accept().expect("接受连接");
        stream
            .set_read_timeout(Some(std::time::Duration::from_secs(5)))
            .unwrap();
        let request = read_request(&mut stream);
        let head = format!(
            "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
            body.len()
        );
        let _ = stream.write_all(head.as_bytes());
        let _ = stream.write_all(body.as_bytes());
        let _ = stream.flush();
        // 写端先关，读端已经读完 —— 干净的四次挥手，不会变 RST。
        let _ = stream.shutdown(std::net::Shutdown::Write);
        request
    });
    (format!("http://{addr}"), handle)
}

/// 读到「头结束 + Content-Length 声明的体」为止。
fn read_request(stream: &mut std::net::TcpStream) -> String {
    let mut raw = Vec::new();
    let mut chunk = [0u8; 4096];
    loop {
        let read = match stream.read(&mut chunk) {
            Ok(0) | Err(_) => break,
            Ok(read) => read,
        };
        raw.extend_from_slice(&chunk[..read]);
        let text = String::from_utf8_lossy(&raw).to_string();
        let Some((head, body)) = text.split_once("\r\n\r\n") else {
            continue;
        };
        let declared = head
            .lines()
            .find_map(|line| {
                let (name, value) = line.split_once(':')?;
                name.eq_ignore_ascii_case("content-length")
                    .then(|| value.trim().parse::<usize>().ok())?
            })
            .unwrap_or(0);
        if body.len() >= declared {
            break;
        }
    }
    String::from_utf8_lossy(&raw).to_string()
}

#[test]
fn a_401_is_an_auth_failure_not_a_connection_problem() {
    let (endpoint, server) = serve_once(401, r#"{"ok":false,"code":"unauthorized"}"#);
    let client = HttpTransport::new(endpoint, "wrong");
    // 401 的退出码是 4，不是 2：脚本靠它决定「去设置里拿令牌」。
    assert_eq!(client.get("/tasks"), Err(CliError::Auth));
    let request = server.join().unwrap();
    // 令牌确实发出去了（否则这个测试只证明了服务端很严格）。
    assert!(request.contains("Authorization: Bearer wrong"), "{request}");
}

#[test]
fn ok_false_with_http_200_is_still_a_failure() {
    let (endpoint, server) = serve_once(
        200,
        r#"{"ok":false,"code":"unsupported","error":"librqbit 没有入口"}"#,
    );
    let client = HttpTransport::new(endpoint, "");
    let error = client
        .post("/torrent/rename", &json!({"id": "a"}))
        .unwrap_err();
    assert_eq!(error.exit_code(), 3);
    assert!(error.message().contains("librqbit"), "{error:?}");
    let _ = server.join().unwrap();
}

#[test]
fn post_sends_json_with_the_right_content_type() {
    let (endpoint, server) = serve_once(200, r#"{"ok":true}"#);
    let client = HttpTransport::new(endpoint, "");
    let reply = client
        .post("/priority", &json!({"id": "a", "priority": 7}))
        .unwrap();
    assert_eq!(reply["ok"], json!(true));
    let request = server.join().unwrap();
    assert!(request.starts_with("POST /priority "), "{request}");
    assert!(
        request
            .to_lowercase()
            .contains("content-type: application/json"),
        "{request}"
    );
    assert!(request.contains(r#"{"id":"a","priority":7}"#), "{request}");
}

#[test]
fn an_http_error_carries_the_server_message() {
    let (endpoint, server) = serve_once(
        404,
        r#"{"ok":false,"code":"not_found","error":"task not found"}"#,
    );
    let client = HttpTransport::new(endpoint, "");
    let error = client.get("/tasks/zzz").unwrap_err();
    assert_eq!(error.message(), "not_found: task not found");
    let _ = server.join().unwrap();
}

#[test]
fn a_dead_port_is_a_connection_failure() {
    // 绑一下再关：拿到的端口几乎不可能被别人抢走，但它已经没人监听了。
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let addr = listener.local_addr().unwrap();
    drop(listener);
    let client = HttpTransport::new(format!("http://{addr}"), "");
    assert_eq!(client.get("/ping"), Err(CliError::Connection));
}

#[test]
fn a_non_json_answer_is_reported_not_swallowed() {
    // 前端代理或错误的端口会回 HTML；把它当成 JSON 解析失败就会
    // 静默变成 `{}`，用户看到的是「什么都没发生」。
    let (endpoint, server) = serve_once(200, "<html>not siphon</html>");
    let client = HttpTransport::new(endpoint, "");
    let error = client.get("/tasks").unwrap_err();
    assert_eq!(error.exit_code(), 3);
    let _ = server.join().unwrap();
}
