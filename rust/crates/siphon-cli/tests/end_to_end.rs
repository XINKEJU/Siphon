//! 端到端：真的 CLI 打真的回环控制面。
//!
//! 这里验证的是**契约**，不是语法：CLI 发的路径名、线上键名（camelCase）、
//! 以及它对 `ok:false` 的处理，都必须和 `siphon-api::control::dispatch` 和
//! `ControlFace` 对得上。两侧各自单测都绿、拼起来不通的 bug（`out` 被静默
//! 忽略、`mirror` 写成单数那种）只有这种测试能抓到。

use std::sync::Arc;
use std::time::Duration;

use siphon_api::ControlConfig;
use siphon_api::control_server::ControlServer;
use siphon_cli::client::{CliError, HttpTransport, Transport};
use siphon_cli::run;
use siphon_core::engine::{DownloadEngine, EngineRegistry};
use siphon_runtime::{ControlFace, DownloadManager, ManagerConfig, http_driver, local_driver};
use tempfile::TempDir;

const TOKEN: &str = "e2e-token";

struct Harness {
    manager: Arc<DownloadManager>,
    endpoint: String,
    #[allow(dead_code)]
    store: TempDir,
    #[allow(dead_code)]
    downloads: TempDir,
}

fn harness() -> Harness {
    let store = TempDir::new().unwrap();
    let downloads = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = downloads.path().to_path_buf();
    let engines: Vec<Arc<dyn DownloadEngine>> =
        vec![Arc::new(http_driver()), Arc::new(local_driver())];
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
        endpoint: format!("http://{addr}"),
        store,
        downloads,
    }
}

fn cli(h: &Harness, line: &str) -> (i32, String, String) {
    let argv: Vec<String> = line.split_whitespace().map(str::to_string).collect();
    let transport = HttpTransport::new(&h.endpoint, TOKEN);
    let mut out = Vec::new();
    let mut err = Vec::new();
    let code = run(&argv, &transport, &mut out, &mut err);
    (
        code,
        String::from_utf8(out).unwrap(),
        String::from_utf8(err).unwrap(),
    )
}

#[test]
fn the_cli_walks_the_whole_documented_surface() {
    let h = harness();

    // 空库：status 与 list 都要有话说。
    let (code, out, _) = cli(&h, "status");
    assert_eq!(code, 0);
    assert!(out.contains("tasks: 0"), "{out}");
    let (code, out, _) = cli(&h, "list");
    assert_eq!(code, 0);
    assert_eq!(out.trim(), "no tasks");

    // 加一条任务：真的进了管理器。
    let (code, out, err) = cli(&h, "add https://example.invalid/x.zip --name x.zip");
    assert_eq!(code, 0, "{err}");
    assert!(out.starts_with("ok: added "), "{out}");
    let id = out.trim().rsplit(' ').next().unwrap().to_string();
    let record = h.manager.get(&id).expect("任务应当存在");
    assert_eq!(record.name, "x.zip");

    // list 的行格式与服务端字段对得上（不是「刚好没崩」）。
    let (_, out, _) = cli(&h, "list --query X.ZIP");
    assert!(
        out.contains("[error]") || out.contains("[active]") || out.contains("[pending]"),
        "{out}"
    );
    assert!(out.contains("x.zip"), "{out}");

    // 优先级真的写进记录。
    let (code, _, _) = cli(&h, &format!("priority {id} 5"));
    assert_eq!(code, 0);
    assert_eq!(h.manager.get(&id).unwrap().priority, Some(5));

    // 配置：读回、写入、再读回。
    let (_, out, _) = cli(&h, "config");
    assert!(out.contains("\"conflictPolicy\": \"rename\""), "{out}");
    let (code, out, _) = cli(&h, "config-set --global-concurrent 6");
    assert_eq!(code, 0);
    assert_eq!(h.manager.global_concurrent(), 6);
    assert!(out.contains("\"globalConcurrent\": 6"), "{out}");

    // 队列：列表能读，动作能执行。
    let (_, out, _) = cli(&h, "queues");
    assert!(out.contains("\"name\": \"main\""), "{out}");
    let (code, out, _) = cli(&h, "stop-queue main");
    assert_eq!(code, 0);
    assert_eq!(out.trim(), "ok");

    // 单条查询与 /ping。
    let (code, out, _) = cli(&h, &format!("get {id}"));
    assert_eq!(code, 0);
    assert!(out.contains("\"task\""), "{out}");
    let (_, out, _) = cli(&h, "api-status");
    assert!(out.contains("\"app\": \"Siphon\""), "{out}");

    // 批量动作。
    let (code, _, _) = cli(&h, "pause-all");
    assert_eq!(code, 0);
    let (code, _, _) = cli(&h, "remove-completed");
    assert_eq!(code, 0);
}

#[test]
fn unsupported_commands_fail_loudly_with_exit_code_three() {
    let h = harness();
    let (code, out, _) = cli(&h, "add https://example.invalid/y.zip");
    assert_eq!(code, 0);
    let id = out.trim().rsplit(' ').next().unwrap().to_string();

    // librqbit 没有改名入口：必须非零退出并说明原因，而不是打印 ok。
    let (code, out, err) = cli(&h, &format!("torrent-rename {id} 1 x"));
    assert_eq!(code, 3, "out={out} err={err}");
    assert!(out.is_empty(), "{out}");
    assert!(err.contains("unsupported"), "{err}");
    assert!(err.contains("librqbit"), "{err}");
}

#[test]
fn a_wrong_token_is_exit_code_four() {
    let h = harness();
    let transport = HttpTransport::new(&h.endpoint, "not-the-token");
    let mut out = Vec::new();
    let mut err = Vec::new();
    let argv = vec!["status".to_string()];
    let code = run(&argv, &transport, &mut out, &mut err);
    assert_eq!(code, 4);
    assert!(String::from_utf8_lossy(&err).contains("unauthorized"));
    // 顺带钉住直接调传输层的形状：401 → Auth，而不是 Connection。
    assert_eq!(transport.get("/tasks"), Err(CliError::Auth));
}

#[test]
fn a_missing_name_flag_is_a_usage_error_not_a_hang() {
    let h = harness();
    let (code, out, err) = cli(&h, "add https://example.invalid/z.zip --name");
    assert_eq!(code, 1);
    assert!(out.is_empty(), "{out}");
    assert!(err.contains("--name"), "{err}");
    // 用法错误不该往服务端发任何东西。
    assert!(h.manager.tasks().is_empty());
}

/// 查询串形状的老脚本兼容：`--json` 原样输出信封。
#[test]
fn list_json_is_the_raw_envelope() {
    let h = harness();
    cli(&h, "add https://example.invalid/j.zip");
    let (code, out, _) = cli(&h, "list --json");
    assert_eq!(code, 0);
    let value: serde_json::Value = serde_json::from_str(&out).unwrap();
    assert_eq!(value["ok"], serde_json::json!(true));
    assert!(value["tasks"].as_array().is_some());
}

/// 假引擎可能把任务迅速推进到终态；给「加任务」一点缓冲，避免断言与
/// 后台线程抢时序。
#[test]
fn adding_is_not_affected_by_background_progress() {
    let h = harness();
    let (code, _, _) = cli(&h, "add https://example.invalid/k.zip");
    assert_eq!(code, 0);
    std::thread::sleep(Duration::from_millis(50));
    assert_eq!(h.manager.tasks().len(), 1);
}
