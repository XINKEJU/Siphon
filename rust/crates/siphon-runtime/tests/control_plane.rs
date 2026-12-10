//! 回环控制面（真 socket）端到端：`/ping` 免鉴权、其余要 Bearer token、
//! `/add` 走真实的预解析与入队、`/act` 真的改状态。
//!
//! 用 `port = 0` 拿系统分配的端口，避免与机器上正在运行的实例撞端口。

use std::fs;
use std::io::{Read, Write};
use std::net::TcpStream;
use std::sync::Arc;
use std::time::{Duration, Instant};

use serde_json::json;
use siphon_api::ControlConfig;
use siphon_api::control_server::ControlServer;
use siphon_core::engine::EngineRegistry;
use siphon_runtime::{
    ControlFace, DownloadManager, ManagerConfig, http_driver, local_driver, ytdlp_driver_with,
};
use tempfile::TempDir;

const TOKEN: &str = "test-token-123";

struct Harness {
    manager: Arc<DownloadManager>,
    #[allow(dead_code)]
    store: TempDir,
    downloads: TempDir,
    /// 假工具的目录，必须活到测试结束（否则脚本被删，引擎就「找不到」）。
    #[allow(dead_code)]
    tool: Option<TempDir>,
    addr: std::net::SocketAddr,
}

fn harness(with_ytdlp: bool) -> Harness {
    let store = TempDir::new().unwrap();
    let downloads = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = downloads.path().to_path_buf();
    let mut engines: Vec<Arc<dyn siphon_core::engine::DownloadEngine>> =
        vec![Arc::new(http_driver()), Arc::new(local_driver())];
    let mut tool_dir = None;
    if with_ytdlp {
        // 假的 yt-dlp：从 `-o` 取落点写文件。
        let tool = TempDir::new().unwrap();
        let path = tool.path().join("yt-dlp");
        fs::write(
            &path,
            "#!/bin/sh\nprev=''\ndest=''\nfor a in \"$@\"; do\n  if [ \"$prev\" = \"-o\" ]; then dest=\"$a\"; fi\n  prev=\"$a\"\ndone\nprintf 'SIPHONPROG:1|1|1|0\\n'\nprintf 'v' > \"$dest\"\n",
        )
        .unwrap();
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(&path, fs::Permissions::from_mode(0o755)).unwrap();
        engines.push(Arc::new(ytdlp_driver_with(
            Some(path.to_string_lossy().into_owned()),
            None,
        )));
        tool_dir = Some(tool);
    }
    let registry = EngineRegistry::new(engines);
    let (manager, _report) =
        DownloadManager::open_with(config, registry, Arc::new(siphon_protocols::NoFetcher))
            .unwrap();

    let server = ControlServer::bind(
        ControlConfig::new(0, TOKEN),
        ControlFace::new(Arc::clone(&manager)) as Arc<dyn siphon_api::ControlBackend>,
    )
    .unwrap();
    let addr = server.local_addr().unwrap();
    std::thread::spawn(move || {
        let _ = server.serve();
    });
    Harness {
        manager,
        store,
        downloads,
        tool: tool_dir,
        addr,
    }
}

/// 发一个请求，返回 (状态行, body)。
fn call(
    addr: std::net::SocketAddr,
    method: &str,
    path: &str,
    body: &str,
    token: Option<&str>,
) -> (String, String) {
    let mut stream = TcpStream::connect(addr).unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(5)))
        .unwrap();
    let mut request = format!("{method} {path} HTTP/1.1\r\nHost: localhost\r\n");
    if let Some(token) = token {
        request.push_str(&format!("Authorization: Bearer {token}\r\n"));
    }
    if !body.is_empty() || method == "POST" {
        request.push_str(&format!("Content-Length: {}\r\n", body.len()));
    }
    request.push_str("Connection: close\r\n\r\n");
    request.push_str(body);
    stream.write_all(request.as_bytes()).unwrap();
    let mut raw = String::new();
    stream.read_to_string(&mut raw).unwrap();
    let (head, body) = raw.split_once("\r\n\r\n").unwrap_or((&raw, ""));
    let status = head.lines().next().unwrap_or("").to_string();
    (status, body.to_string())
}

fn parse(body: &str) -> serde_json::Value {
    serde_json::from_str(body).unwrap_or_else(|error| panic!("{error}: {body}"))
}

#[test]
fn ping_is_open_and_reports_the_app_name() {
    let h = harness(false);
    let (status, body) = call(h.addr, "GET", "/ping", "", None);
    assert!(status.contains("200"), "{status}");
    let body = parse(&body);
    assert_eq!(body["ok"], json!(true));
    assert_eq!(body["app"], json!("Siphon"));
}

#[test]
fn everything_else_needs_the_bearer_token() {
    let h = harness(false);
    let (status, _) = call(h.addr, "GET", "/recent", "", None);
    assert!(status.contains("401"), "{status}");
    let (status, _) = call(h.addr, "GET", "/recent", "", Some("wrong-token"));
    assert!(status.contains("401"), "{status}");
    let (status, body) = call(h.addr, "GET", "/recent", "", Some(TOKEN));
    assert!(status.contains("200"), "{status}");
    assert_eq!(parse(&body)["ok"], json!(true));
}

#[test]
fn add_creates_a_real_task_without_leaking_the_path_in_recent() {
    let h = harness(false);
    let body = r#"{"url":"https://example.com/files/a.zip","name":"a.zip"}"#;
    let (status, reply) = call(h.addr, "POST", "/browser/add", body, Some(TOKEN));
    assert!(status.contains("200"), "{status}");
    let reply = parse(&reply);
    assert_eq!(reply["ok"], json!(true), "{reply}");
    let id = reply["id"].as_str().unwrap().to_string();
    assert!(h.manager.get(&id).is_some());

    let (_, recent) = call(h.addr, "GET", "/recent", "", Some(TOKEN));
    let recent = parse(&recent);
    let rows = recent["recent"].as_array().unwrap();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0]["id"], json!(id));
    // 远程列表不得含本地落点。
    let text = rows[0].to_string();
    assert!(
        !text.contains(&h.downloads.path().to_string_lossy().into_owned()),
        "{text}"
    );

    // 单条查询才给落点。
    let (_, detail) = call(h.addr, "GET", &format!("/tasks/{id}"), "", Some(TOKEN));
    let detail = parse(&detail);
    assert_eq!(
        detail["task"]["destination"],
        json!(h.downloads.path().join("a.zip").to_string_lossy())
    );
}

#[test]
fn act_pauses_and_removes_for_real() {
    let h = harness(false);
    let (_, reply) = call(
        h.addr,
        "POST",
        "/add",
        r#"{"url":"https://example.com/files/a.zip"}"#,
        Some(TOKEN),
    );
    let id = parse(&reply)["id"].as_str().unwrap().to_string();

    let (_, reply) = call(
        h.addr,
        "POST",
        "/act",
        &format!(r#"{{"act":"pause","id":"{id}"}}"#),
        Some(TOKEN),
    );
    assert_eq!(parse(&reply)["act"]["done"], json!(true));
    // 假引擎可能已经跑完，但状态必须不是 active。
    let state = h.manager.get(&id).unwrap().state;
    assert_ne!(state, "active", "{state}");

    let (_, reply) = call(
        h.addr,
        "POST",
        "/act",
        &format!(r#"{{"act":"remove","id":"{id}"}}"#),
        Some(TOKEN),
    );
    assert_eq!(parse(&reply)["act"]["done"], json!(true));
    assert!(h.manager.get(&id).is_none());
}

#[test]
fn unsupported_act_is_a_normal_answer_not_an_error() {
    let h = harness(false);
    let (status, reply) = call(
        h.addr,
        "POST",
        "/act",
        r#"{"act":"teleport","id":"x"}"#,
        Some(TOKEN),
    );
    assert!(status.contains("200"), "{status}");
    let reply = parse(&reply);
    assert_eq!(reply["ok"], json!(true));
    assert_eq!(reply["act"]["done"], json!(false));
    assert_eq!(reply["act"]["why"], json!("unsupported"));
}

#[test]
fn rules_reports_video_intent_only_when_yt_dlp_is_registered() {
    let without = harness(false);
    let (_, reply) = call(
        without.addr,
        "POST",
        "/rules",
        r#"{"hello":true}"#,
        Some(TOKEN),
    );
    let reply = parse(&reply);
    assert_eq!(reply["ok"], json!(true));
    assert_eq!(reply["videoIntent"], json!(false));

    let with = harness(true);
    let (_, reply) = call(
        with.addr,
        "POST",
        "/rules",
        r#"{"hello":true}"#,
        Some(TOKEN),
    );
    assert_eq!(parse(&reply)["videoIntent"], json!(true));
}

#[test]
fn browser_video_enqueues_a_ytdlp_task() {
    let h = harness(true);
    let (_, reply) = call(
        h.addr,
        "POST",
        "/browser/video",
        r#"{"url":"https://example.com/watch?v=7","video":true}"#,
        Some(TOKEN),
    );
    let reply = parse(&reply);
    assert_eq!(reply["ok"], json!(true), "{reply}");
    let id = reply["id"].as_str().unwrap().to_string();
    let record = h.manager.get(&id).unwrap();
    assert_eq!(record.ytdlp, Some(true));
    assert!(record.name.ends_with(".mkv"), "{}", record.name);

    // 假 yt-dlp 立刻写完文件：等它完成。
    let deadline = Instant::now() + Duration::from_secs(10);
    while Instant::now() < deadline {
        let state = h.manager.get(&id).unwrap().state;
        if state == "completed" || state == "error" {
            let record = h.manager.get(&id).unwrap();
            assert_eq!(state, "completed", "error={:?}", record.error);
            break;
        }
        std::thread::sleep(Duration::from_millis(20));
    }
}

#[test]
fn browser_video_without_yt_dlp_reports_no_ytdlp() {
    let h = harness(false);
    let (status, reply) = call(
        h.addr,
        "POST",
        "/browser/video",
        r#"{"url":"https://example.com/watch?v=7","video":true}"#,
        Some(TOKEN),
    );
    assert!(status.contains("200"), "{status}");
    let reply = parse(&reply);
    assert_eq!(reply["ok"], json!(false));
    assert_eq!(reply["note"], json!("缺少可选工具：yt-dlp"));
}

#[test]
fn malformed_json_is_ok_false_and_unknown_paths_are_404() {
    let h = harness(false);
    let (status, reply) = call(h.addr, "POST", "/add", "{nope", Some(TOKEN));
    assert!(status.contains("200"), "{status}");
    assert_eq!(parse(&reply)["code"], json!("invalid_params"));

    let (status, reply) = call(h.addr, "GET", "/wat", "", Some(TOKEN));
    assert!(status.contains("404"), "{status}");
    assert_eq!(parse(&reply)["code"], json!("not_found"));
}
