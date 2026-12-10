//! 代理在管理器里的落点：**任务 → 引擎**这一步必须带上按 URL 解析的代理。
//!
//! 这里用一个「只记录不下载」的假引擎，因此不联网、也不需要真实代理服务器。
//! 它验证的是决策链的最后一环：`ProxySettings` → `EngineTask.proxy` → 引擎请求。
//! 「代理真的被用上」由 `fetch::tests::fetch_goes_through_the_configured_proxy`
//! 和 `proxy::tests` 的 `ureq` Agent 缓存覆盖。

use std::fs;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use siphon_core::engine::{Capabilities, EngineOutcome, EngineRegistry, EngineTask};
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_protocols::proxy::{ManualProxy, ProxyKind, ProxySettings};
use siphon_runtime::{BlockingDriver, DownloadManager, ManagerConfig, ProxyRouter};
use tempfile::TempDir;

/// 记录每个任务拿到的代理串。
type Seen = Arc<Mutex<Vec<(String, Option<String>)>>>;

fn capture_driver(seen: Seen) -> BlockingDriver {
    BlockingDriver::new(
        "capture",
        vec![DownloadProtocol::Https],
        Capabilities::none(),
        move |task: &EngineTask, _cancel, progress: &siphon_runtime::ProgressFn, _limiter| {
            seen.lock()
                .unwrap()
                .push((task.source.clone(), task.proxy.clone()));
            // 写一个非空文件当作「下完了」。
            fs::write(&task.destination, b"ok")
                .map_err(|e| siphon_core::engine::EngineError::Failed(e.to_string()))?;
            progress(2, 2);
            Ok(EngineOutcome {
                total: 2,
                downloaded: 2,
                resumed: false,
                peak_connections: 1,
            })
        },
    )
}

fn harness(settings: ProxySettings) -> (Arc<DownloadManager>, TempDir, Seen) {
    let seen: Seen = Arc::new(Mutex::new(Vec::new()));
    let registry = EngineRegistry::new(vec![Arc::new(capture_driver(Arc::clone(&seen)))]);
    let store = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = store.path().join("downloads");
    fs::create_dir_all(&config.download_dir).unwrap();
    config.proxy = Some(Arc::new(ProxyRouter::new(settings)));
    let (manager, _report) =
        DownloadManager::open_with(config, registry, Arc::new(siphon_protocols::NoFetcher))
            .unwrap();
    (manager, store, seen)
}

fn run(manager: &Arc<DownloadManager>, id: &str, url: &str, dir: &TempDir) -> String {
    let record = TaskRecord::new(
        id,
        format!("{id}.bin"),
        url,
        dir.path()
            .join("downloads")
            .join(format!("{id}.bin"))
            .to_string_lossy(),
        DownloadProtocol::Https,
    );
    manager.add(record).unwrap();
    let deadline = Instant::now() + Duration::from_secs(10);
    loop {
        let state = manager.get(id).map(|r| r.state).unwrap_or_default();
        if state == "completed" || state == "error" {
            return state;
        }
        assert!(Instant::now() < deadline, "任务停在 {state}（超时）");
        std::thread::sleep(Duration::from_millis(10));
    }
}

#[test]
fn a_remote_task_carries_the_manual_proxy() {
    let settings = ProxySettings::with_manual(ManualProxy::new(ProxyKind::Http, "10.1.2.3", 8080));
    let (manager, store, seen) = harness(settings);

    assert_eq!(
        run(&manager, "t-far", "https://remote.example/a.bin", &store),
        "completed"
    );
    assert_eq!(
        seen.lock().unwrap()[0].1.as_deref(),
        Some("http://10.1.2.3:8080")
    );
}

#[test]
fn a_loopback_task_never_gets_a_proxy() {
    let settings = ProxySettings::with_manual(ManualProxy::new(ProxyKind::Http, "10.1.2.3", 8080));
    let (manager, store, seen) = harness(settings);

    assert_eq!(
        run(&manager, "t-local", "http://127.0.0.1:8081/a.bin", &store),
        "completed"
    );
    assert_eq!(seen.lock().unwrap()[0].1, None);
}

#[test]
fn proxy_credentials_reach_the_engine() {
    let settings = ProxySettings::with_manual(
        ManualProxy::new(ProxyKind::Http, "proxy.corp", 3128).with_auth("u", "p@ss"),
    );
    let (manager, store, seen) = harness(settings);

    run(&manager, "t-auth", "https://remote.example/a.bin", &store);
    assert_eq!(
        seen.lock().unwrap()[0].1.as_deref(),
        Some("http://u:p%40ss@proxy.corp:3128")
    );
}

#[test]
fn no_proxy_entries_win_and_a_disabled_router_is_direct() {
    let mut settings =
        ProxySettings::with_manual(ManualProxy::new(ProxyKind::Http, "proxy.corp", 3128));
    settings.no_proxy = "internal.example".into();
    let (manager, store, seen) = harness(settings);
    run(
        &manager,
        "t-bypass",
        "https://a.internal.example/a.bin",
        &store,
    );
    assert_eq!(seen.lock().unwrap()[0].1, None);

    // 完全关掉代理：远端任务也不该带代理串。
    let (manager, store, seen) = harness(ProxySettings::disabled());
    run(&manager, "t-off", "https://remote.example/a.bin", &store);
    assert_eq!(seen.lock().unwrap()[0].1, None);
}
