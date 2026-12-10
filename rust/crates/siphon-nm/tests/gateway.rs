//! Native Messaging 网关的行为级回归：分发、令牌、启动、失败映射与真实二进制往返。

use std::fs;
use std::io::{Read, Write};
use std::net::TcpListener;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

use serde_json::{Value, json};
use siphon_nm::framing::{encode, read_message};
use siphon_nm::gateway::{AppLauncher, Gateway, GatewayConfig, NoopLauncher};
use siphon_nm::token::{TokenCache, TokenSource};
use siphon_nm::transport::{ControlClient, ControlResponse, TRANSPORT_FAILURE};

#[derive(Clone, Debug)]
struct Call {
    method: String,
    path: String,
    body: Option<Value>,
    token: Option<String>,
    timeout: Duration,
}

#[derive(Clone, Default)]
struct SharedBuffer(Arc<Mutex<Vec<u8>>>);

impl Write for SharedBuffer {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        self.0.lock().unwrap().extend_from_slice(buf);
        Ok(buf.len())
    }

    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

impl SharedBuffer {
    fn replies(&self) -> Vec<Value> {
        let bytes = self.0.lock().unwrap().clone();
        let mut slice: &[u8] = &bytes;
        let mut out = Vec::new();
        while let Some(value) = read_message(&mut slice).unwrap() {
            out.push(value);
        }
        out
    }
}

struct ScriptedClient {
    responses: Mutex<std::collections::VecDeque<ControlResponse>>,
    calls: Mutex<Vec<Call>>,
}

impl ScriptedClient {
    fn new(responses: Vec<ControlResponse>) -> Self {
        Self {
            responses: Mutex::new(responses.into()),
            calls: Mutex::new(Vec::new()),
        }
    }

    fn calls(&self) -> Vec<Call> {
        self.calls.lock().unwrap().clone()
    }
}

impl ControlClient for ScriptedClient {
    fn request(
        &self,
        method: &str,
        path: &str,
        body: Option<&Value>,
        token: Option<&str>,
        timeout: Duration,
    ) -> ControlResponse {
        self.calls.lock().unwrap().push(Call {
            method: method.to_owned(),
            path: path.to_owned(),
            body: body.cloned(),
            token: token.map(str::to_owned),
            timeout,
        });
        self.responses
            .lock()
            .unwrap()
            .pop_front()
            .unwrap_or_else(|| ControlResponse::new(TRANSPORT_FAILURE, Vec::new()))
    }
}

struct FnClient<F> {
    handler: F,
    calls: Mutex<Vec<Call>>,
}

impl<F> FnClient<F>
where
    F: Fn(&Call) -> ControlResponse + Send + Sync,
{
    fn new(handler: F) -> Self {
        Self {
            handler,
            calls: Mutex::new(Vec::new()),
        }
    }

    fn calls(&self) -> Vec<Call> {
        self.calls.lock().unwrap().clone()
    }
}

impl<F> ControlClient for FnClient<F>
where
    F: Fn(&Call) -> ControlResponse + Send + Sync,
{
    fn request(
        &self,
        method: &str,
        path: &str,
        body: Option<&Value>,
        token: Option<&str>,
        timeout: Duration,
    ) -> ControlResponse {
        let call = Call {
            method: method.to_owned(),
            path: path.to_owned(),
            body: body.cloned(),
            token: token.map(str::to_owned),
            timeout,
        };
        let response = (self.handler)(&call);
        self.calls.lock().unwrap().push(call);
        response
    }
}

#[derive(Default)]
struct FlagLauncher(AtomicUsize);

impl AppLauncher for FlagLauncher {
    fn launch(&self) -> bool {
        self.0.fetch_add(1, Ordering::SeqCst) == 0
    }
}

fn write_token(root: &Path, token: &str) {
    fs::create_dir_all(root).unwrap();
    let file = root.join("local-api-token");
    fs::write(&file, token).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(&file, fs::Permissions::from_mode(0o600)).unwrap();
    }
}

fn make_gateway(
    client: Arc<dyn ControlClient>,
    launcher: Arc<dyn AppLauncher>,
    root: &Path,
    config: GatewayConfig,
) -> (Gateway<SharedBuffer>, SharedBuffer) {
    let buffer = SharedBuffer::default();
    let gateway = Gateway::new(
        buffer.clone(),
        client,
        Arc::new(TokenCache::new(TokenSource::new(root))),
        launcher,
        config,
    );
    (gateway, buffer)
}

fn quiet_config() -> GatewayConfig {
    GatewayConfig {
        autostart: false,
        ready_attempts: 1,
        ready_interval: Duration::ZERO,
        ..GatewayConfig::default()
    }
}

fn client_ref(client: &Arc<ScriptedClient>) -> Arc<dyn ControlClient> {
    client.clone()
}

#[test]
fn ping_uses_unauthenticated_probe_but_requires_a_token() {
    let dir = tempfile::tempdir().unwrap();
    write_token(dir.path(), "tok");
    let client = Arc::new(ScriptedClient::new(vec![ControlResponse::new(
        200,
        r#"{"ok":true,"app":"Siphon"}"#,
    )]));
    let (gateway, buffer) = make_gateway(
        client_ref(&client),
        Arc::new(NoopLauncher),
        dir.path(),
        quiet_config(),
    );

    gateway.handle(&json!({"type":"ping"}));

    let replies = buffer.replies();
    assert_eq!(replies[0]["ok"], true);
    assert_eq!(replies[0]["app"], "Siphon");
    let calls = client.calls();
    assert_eq!(calls[0].method, "GET");
    assert_eq!(calls[0].path, "/ping");
    assert!(calls[0].token.is_none(), "ping must not disclose the token");

    let empty = tempfile::tempdir().unwrap();
    let client = Arc::new(ScriptedClient::new(vec![ControlResponse::new(
        200,
        r#"{"ok":true}"#,
    )]));
    let (gateway, buffer) = make_gateway(
        client_ref(&client),
        Arc::new(NoopLauncher),
        empty.path(),
        quiet_config(),
    );
    gateway.handle(&json!({"type":"ping"}));
    let replies = buffer.replies();
    assert_eq!(replies[0]["why"], "not-running");
    assert_eq!(
        replies[0]["error"].as_str(),
        Some("未找到本地令牌文件，请在 Siphon 设置 → 集成 中开启本地控制接口并重新生成令牌")
    );
}

#[test]
fn rules_pass_through_and_recent_is_wrapped() {
    let dir = tempfile::tempdir().unwrap();
    write_token(dir.path(), "tok");
    let rules = json!({"ok":true,"types":"ZIP","capture":true,"videoIntent":true});
    let client = Arc::new(ScriptedClient::new(vec![
        ControlResponse::new(200, serde_json::to_vec(&rules).unwrap()),
        ControlResponse::new(200, r#"{"recent":[{"id":"x"}]}"#),
    ]));
    let (gateway, buffer) = make_gateway(
        client_ref(&client),
        Arc::new(NoopLauncher),
        dir.path(),
        quiet_config(),
    );

    let hello = json!({"hello":true,"userAgent":"Mozilla/5.0","brands":["Brave"]});
    gateway.handle(&hello);
    gateway.handle(&json!({"type":"recent"}));

    let replies = buffer.replies();
    assert_eq!(replies[0], rules);
    assert_eq!(replies[1]["ok"], true);
    assert_eq!(replies[1]["recent"][0]["id"], "x");

    let calls = client.calls();
    assert_eq!(calls[0].path, "/rules");
    assert_eq!(calls[0].body.as_ref(), Some(&hello));
    assert_eq!(calls[0].token.as_deref(), Some("tok"));
    assert_eq!(calls[1].path, "/recent");
}

#[test]
fn act_and_flat_handoff_route_to_their_control_paths() {
    let dir = tempfile::tempdir().unwrap();
    write_token(dir.path(), "tok");
    let client = Arc::new(ScriptedClient::new(vec![
        ControlResponse::new(200, r#"{"ok":true,"act":"pause"}"#),
        ControlResponse::new(200, r#"{"ok":true}"#),
    ]));
    let (gateway, buffer) = make_gateway(
        client_ref(&client),
        Arc::new(NoopLauncher),
        dir.path(),
        quiet_config(),
    );

    let act = json!({"act":"pause","id":"1111"});
    gateway.handle(&json!({"downloadAct": act.clone()}));
    let handoff = json!({"url":"https://x.test/a.bin","cookies":"a=b","filename":"a.bin"});
    gateway.handle(&handoff);

    let calls = client.calls();
    assert_eq!(calls[0].path, "/act");
    assert_eq!(calls[0].body.as_ref(), Some(&act));
    assert_eq!(calls[1].path, "/browser/add");
    assert_eq!(calls[1].body.as_ref(), Some(&handoff));
    assert_eq!(buffer.replies()[0]["act"], "pause");
    assert_eq!(buffer.replies()[1], json!({"ok":true}));
}

#[test]
fn legacy_add_whitelists_fields_and_video_reply_passes_through() {
    let dir = tempfile::tempdir().unwrap();
    write_token(dir.path(), "tok");
    let client = Arc::new(ScriptedClient::new(vec![
        ControlResponse::new(200, r#"{"ok":true}"#),
        ControlResponse::new(200, r#"{"ok":false,"why":"unresolved","error":"blob url"}"#),
    ]));
    let (gateway, buffer) = make_gateway(
        client_ref(&client),
        Arc::new(NoopLauncher),
        dir.path(),
        quiet_config(),
    );

    gateway.handle(&json!({
        "type":"add", "url":"u", "name":"n", "checksum":"sha256:x",
        "headers":{"Cookie":"a=b"}, "mirrors":["m1"], "private":"drop"
    }));
    gateway.handle(&json!({"type":"video","url":"https://x.test/watch"}));

    let calls = client.calls();
    let add_body = calls[0].body.as_ref().unwrap();
    assert_eq!(add_body["url"], "u");
    assert_eq!(add_body["headers"]["Cookie"], "a=b");
    assert_eq!(add_body["mirrors"][0], "m1");
    assert!(add_body.get("private").is_none());
    assert_eq!(calls[1].path, "/browser/video");
    assert_eq!(calls[1].timeout, Duration::from_secs(60));

    let replies = buffer.replies();
    assert_eq!(replies[0], json!({"ok":true}));
    assert_eq!(replies[1]["why"], "unresolved");
}

#[test]
fn rotated_token_is_reloaded_after_one_401() {
    let dir = tempfile::tempdir().unwrap();
    write_token(dir.path(), "old");
    let file: PathBuf = dir.path().join("local-api-token");
    let state = Arc::new(AtomicUsize::new(0));
    let client = Arc::new(FnClient::new(move |call| {
        let n = state.fetch_add(1, Ordering::SeqCst);
        if n == 0 {
            assert_eq!(call.token.as_deref(), Some("old"));
            fs::write(&file, "new").unwrap();
            ControlResponse::new(401, r#"{"error":"expired"}"#)
        } else {
            ControlResponse::new(200, r#"{"ok":true,"recent":[]}"#)
        }
    }));
    let (gateway, buffer) = make_gateway(
        client.clone(),
        Arc::new(NoopLauncher),
        dir.path(),
        quiet_config(),
    );

    gateway.handle(&json!({"type":"recent"}));

    let calls = client.calls();
    assert_eq!(calls.len(), 2);
    assert_eq!(calls[1].token.as_deref(), Some("new"));
    assert_eq!(buffer.replies()[0]["ok"], true);
}

#[test]
fn server_errors_are_mapped_to_why_and_error() {
    let dir = tempfile::tempdir().unwrap();
    write_token(dir.path(), "tok");
    let client = Arc::new(ScriptedClient::new(vec![
        ControlResponse::new(400, r#"{"error":"unsupported url"}"#),
        ControlResponse::new(503, r#"{"error":"busy"}"#),
        ControlResponse::new(TRANSPORT_FAILURE, Vec::new()),
    ]));
    let (gateway, buffer) = make_gateway(
        client_ref(&client),
        Arc::new(NoopLauncher),
        dir.path(),
        quiet_config(),
    );

    for _ in 0..3 {
        gateway.handle(&json!({"url":"https://x.test/a.bin"}));
    }

    let replies = buffer.replies();
    assert_eq!(replies[0]["why"], "refused");
    assert_eq!(replies[0]["error"], "unsupported url");
    assert_eq!(replies[1]["why"], "not-running");
    assert_eq!(replies[1]["error"], "busy");
    assert_eq!(replies[2]["why"], "not-running");
    assert_eq!(replies[2]["error"], "Siphon 未运行或本地控制接口未开启");
}

#[test]
fn only_handoffs_may_start_the_app_and_retry() {
    let dir = tempfile::tempdir().unwrap();
    write_token(dir.path(), "tok");
    let client = Arc::new(ScriptedClient::new(vec![
        ControlResponse::new(TRANSPORT_FAILURE, Vec::new()),
        ControlResponse::new(200, r#"{"ok":true,"app":"Siphon"}"#),
        ControlResponse::new(200, r#"{"ok":true}"#),
        ControlResponse::new(TRANSPORT_FAILURE, Vec::new()),
    ]));
    let launcher = Arc::new(FlagLauncher::default());
    let config = GatewayConfig {
        autostart: true,
        ready_attempts: 1,
        ready_interval: Duration::ZERO,
        ..GatewayConfig::default()
    };
    let (gateway, buffer) = make_gateway(client_ref(&client), launcher.clone(), dir.path(), config);

    gateway.handle(&json!({"url":"https://x.test/a.bin"}));
    gateway.handle(&json!({"type":"recent"}));

    let calls = client.calls();
    assert_eq!(
        calls.iter().map(|c| c.path.as_str()).collect::<Vec<_>>(),
        vec!["/browser/add", "/ping", "/browser/add", "/recent"]
    );
    assert_eq!(buffer.replies()[0], json!({"ok":true}));
    assert_eq!(buffer.replies()[1]["why"], "not-running");
    // download 触发一次启动；recent 是控制消息，绝不启动应用。
    assert_eq!(launcher.0.load(Ordering::SeqCst), 1);
}

#[test]
fn binary_speaks_framed_protocol_end_to_end() {
    let listener = TcpListener::bind(("127.0.0.1", 0)).unwrap();
    let port = listener.local_addr().unwrap().port();
    let server = thread::spawn(move || {
        for _ in 0..2 {
            let (mut stream, _) = listener.accept().unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(3)))
                .unwrap();
            let mut buf = Vec::new();
            let mut chunk = [0u8; 1024];
            loop {
                let n = stream.read(&mut chunk).unwrap();
                if n == 0 {
                    break;
                }
                buf.extend_from_slice(&chunk[..n]);
                if buf.windows(4).any(|w| w == b"\r\n\r\n") {
                    break;
                }
            }
            let request = String::from_utf8_lossy(&buf);
            let body = if request.starts_with("GET /ping") {
                r#"{"ok":true,"app":"Siphon"}"#
            } else if request.starts_with("POST /rules") {
                r#"{"ok":true,"types":"ZIP","capture":true,"videoIntent":true}"#
            } else {
                r#"{"ok":false,"error":"unexpected path"}"#
            };
            let response = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            );
            stream.write_all(response.as_bytes()).unwrap();
            stream.flush().unwrap();
        }
    });

    let mut child = Command::new(env!("CARGO_BIN_EXE_siphon-nm"))
        .env("SIPHON_LOCAL_API_PORT", port.to_string())
        .env("SIPHON_LOCAL_API_TOKEN", "tok")
        .env("SIPHON_NM_NO_AUTOSTART", "1")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    {
        let mut stdin = child.stdin.take().unwrap();
        stdin
            .write_all(&encode(&json!({"type":"ping"})).unwrap())
            .unwrap();
        stdin
            .write_all(&encode(&json!({"hello":true})).unwrap())
            .unwrap();
    }
    let output = child.wait_with_output().unwrap();
    server.join().unwrap();

    assert!(output.status.success(), "stderr: {:?}", output.stderr);
    let mut slice: &[u8] = &output.stdout;
    let first = read_message(&mut slice).unwrap().unwrap();
    let second = read_message(&mut slice).unwrap().unwrap();
    assert!(read_message(&mut slice).unwrap().is_none());
    assert_eq!(first, json!({"ok":true,"app":"Siphon"}));
    assert_eq!(second["ok"], true);
    assert_eq!(second["videoIntent"], true);
}
