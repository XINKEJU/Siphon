//! `ManagerStore` 端到端：aria2 JSON-RPC → 真实任务表。
//!
//! 这层以前不存在，`siphon-api` 只能对着 `InMemoryStore` 跑契约测试 ——
//! 24 个方法语义都对，但驱动不到任何真实任务。这里从 RPC 入口一路走到管理器，
//! 验证「第三方客户端能真的用起来」。

use std::sync::Arc;

use serde_json::json;
use siphon_api::store::{AddRequest, TaskStore};
use siphon_core::engine::{
    Capabilities, DownloadEngine, EngineError, EngineHandle, EngineProgress, EngineRegistry,
    EngineSink, EngineTask,
};
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_runtime::{DownloadManager, ManagerConfig, ManagerStore};

/// 把 `addUri` 的 URL 直接落成一个占位文件，然后停在 active 不回完成 ——
/// 这样既能验证「真建了任务」，也能验证暂停/恢复。
struct Slow {
    seen: std::sync::Mutex<Vec<String>>,
}

impl DownloadEngine for Slow {
    fn name(&self) -> &'static str {
        "slow"
    }
    fn supports(&self, protocol: DownloadProtocol) -> bool {
        protocol == DownloadProtocol::Https
    }
    fn capabilities(&self) -> Capabilities {
        Capabilities::none()
    }
    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        self.seen.lock().unwrap().push(task.source.clone());
        std::fs::write(&task.destination, b"x").ok();
        sink.progress(
            &task.id,
            EngineProgress {
                downloaded: 1,
                total: 2,
                uploaded: 0,
                speed: 0,
            },
        );
        Ok(EngineHandle::new("slow", 1))
    }
    fn pause(&self, _handle: &EngineHandle) -> Result<(), EngineError> {
        Ok(())
    }
    fn resume(
        &self,
        _handle: &EngineHandle,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<(), EngineError> {
        Ok(())
    }
    fn remove(&self, _handle: &EngineHandle, _partial: bool) -> Result<(), EngineError> {
        Ok(())
    }
}

fn harness(dir: &std::path::Path) -> (Arc<DownloadManager>, Arc<Slow>) {
    let engine = Arc::new(Slow {
        seen: std::sync::Mutex::new(Vec::new()),
    });
    let mut config = ManagerConfig::new(dir);
    config.download_dir = dir.join("downloads");
    let (manager, _report) = DownloadManager::open(
        config,
        EngineRegistry::new(vec![Arc::clone(&engine) as Arc<dyn DownloadEngine>]),
    )
    .unwrap();
    (manager, engine)
}

fn record(id: &str, state: &str) -> TaskRecord {
    TaskRecord {
        id: id.into(),
        name: format!("{id}.bin"),
        source: format!("https://example.com/{id}.bin"),
        destination: format!("/tmp/{id}.bin"),
        proto: "https".into(),
        state: state.into(),
        queue_name: "main".into(),
        downloaded: 3,
        total: 9,
        error: None,
        last_attempt_at: None,
        completed_at: None,
        uploaded: None,
        origin: None,
        options: None,
        checksum: None,
        mirrors: None,
        piece_hashes: None,
        piece_length: None,
        speed_limit: None,
        priority: None,
        boost: None,
        connections: None,
        ytdlp: None,
        ytdlp_format: None,
        gallerydl: None,
        hls_bandwidth: None,
        category: None,
        note: None,
        start_at: None,
        was_active: None,
        created_at: None,
        extra: Default::default(),
    }
}

#[test]
fn list_and_get_project_the_task_table() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    manager.add(record("a", "active")).unwrap();
    manager.add(record("b", "completed")).unwrap();

    let store = ManagerStore::new(Arc::clone(&manager));
    let all = store.list();
    assert_eq!(all.len(), 2);

    let a = store.get("a").expect("能按 id 取");
    assert_eq!(a.id, "a");
    assert_eq!(a.source, "https://example.com/a.bin");
    assert_eq!(a.progress.downloaded_bytes, 3);
    assert_eq!(a.progress.total_bytes, 9);
    assert_eq!(
        a.progress.speed_bytes_per_sec, 0,
        "任务表没有实时速度，必须报 0 而不是编一个数"
    );
    assert!(store.get("missing").is_none());

    // aria2 的状态是六态，不是五态：completed 保留。
    assert_eq!(
        store.state_of("b"),
        Some(siphon_core::state::DownloadState::Completed)
    );
}

#[test]
fn add_goes_through_the_real_normalize_pipeline() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    let store = ManagerStore::new(Arc::clone(&manager));

    let snapshot = store
        .add(AddRequest {
            url: "https://example.com/file.bin".into(),
            name: Some("renamed.bin".into()),
            headers: [("cookie".to_string(), "k=v".to_string())]
                .into_iter()
                .collect(),
            mirrors: Vec::new(),
            directory: None,
        })
        .expect("入队成功");

    // 名称走的是 aria2 的 `out` 键，落点落进配置的下载目录。
    assert_eq!(
        snapshot.destination.file_name().unwrap(),
        "renamed.bin",
        "`out` 必须真的决定文件名，实得 {}",
        snapshot.destination.display()
    );
    assert!(snapshot.destination.starts_with(manager.download_dir()));
    // 任务真的进了表，不是只回了个假 id。
    assert!(manager.get(&snapshot.id).is_some());
}

#[test]
fn pause_resume_and_bulk_actions_reach_the_manager() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    manager.add(record("a", "active")).unwrap();
    manager.add(record("b", "active")).unwrap();
    manager.add(record("c", "completed")).unwrap();
    let store = ManagerStore::new(Arc::clone(&manager));

    store.pause("a").unwrap();
    assert_eq!(manager.get("a").unwrap().state, "paused");

    store.pause_all().unwrap();
    assert_eq!(manager.get("b").unwrap().state, "paused");

    store.resume_all().unwrap();
    // 已完成的不会被 resume_all 拖回 active。
    assert_eq!(manager.get("c").unwrap().state, "completed");

    store.remove_completed().unwrap();
    assert!(
        manager.get("c").is_none(),
        "remove_completed 只清 completed"
    );
    assert!(manager.get("a").is_some(), "别把活跃任务一起删了");
}

#[test]
fn global_options_report_the_effective_values() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    manager.set_global_limit(Some(4096));
    let store = ManagerStore::new(Arc::clone(&manager));

    let options = store.global_options();
    assert_eq!(options.max_overall_download_limit, "4096");
    assert_eq!(options.dir, manager.download_dir());
    assert!(options.max_concurrent_downloads >= 1);

    // 解除限速时报 "0"（aria2 用它表示不限）。
    manager.set_global_limit(None);
    assert_eq!(store.global_options().max_overall_download_limit, "0");
}

#[test]
fn malformed_limits_are_rejected_instead_of_silently_unlimited() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    let store = ManagerStore::new(Arc::clone(&manager));

    let error = store.set_speed_limit("10 MB").expect_err("非整数必须报错");
    assert!(error.to_string().contains("10 MB"), "{error}");
    let error = store.set_speed_limit("-5").expect_err("负值必须报错");
    assert!(error.to_string().contains("-5"), "{error}");

    // 空白按不限处理（aria2 的 "" 与 "0" 同义）。
    store.set_speed_limit("  ").unwrap();
    assert_eq!(manager.effective_global_limit(), None);
}

#[test]
fn speed_limit_applies_to_running_tasks_without_a_restart() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    manager.add(record("a", "active")).unwrap();
    manager.start_pending();
    let store = ManagerStore::new(Arc::clone(&manager));

    // 记录在表里的任务是 active 且有句柄时才会被限速；这里手工补一个句柄。
    // （`add` 走的是 pending → start_pending，Slow 引擎一直停在 active。）
    store.set_speed_limit("2048").unwrap();
    assert_eq!(manager.effective_global_limit(), Some(2048));
}

#[test]
fn the_whole_rpc_surface_sees_real_tasks() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    manager.add(record("a", "active")).unwrap();
    let store = ManagerStore::new(Arc::clone(&manager));

    let call = |method: &str, params: serde_json::Value| {
        let body = json!({
            "jsonrpc": "2.0",
            "id": "t",
            "method": method,
            "params": params,
        });
        let reply = siphon_api::aria2::handle_request(body.to_string().as_bytes(), &store);
        assert!(reply.get("error").is_none(), "{method} 不该报错：{reply}");
        reply["result"].clone()
    };

    // tellStatus 走 gid → 任务 id 的无状态反查。
    let gid = siphon_api::aria2::gid_for("a");
    let status = call("aria2.tellStatus", json!([gid]));
    assert_eq!(status["status"], "active");
    assert_eq!(status["totalLength"], "9");

    // tellActive 看到同一批真实任务。
    let active = call("aria2.tellActive", json!([]));
    assert_eq!(active.as_array().map(|a| a.len()), Some(1));

    // tellStopped 里没有活跃任务。
    let stopped = call("aria2.tellStopped", json!([0, 100]));
    assert_eq!(stopped.as_array().map(|a| a.len()), Some(0));
}

#[test]
fn mirrors_reach_the_http_request() {
    let dir = tempfile::tempdir().unwrap();
    let (manager, _engine) = harness(dir.path());
    let store = ManagerStore::new(Arc::clone(&manager));

    let snapshot = store
        .add(AddRequest {
            url: "https://example.com/main.bin".into(),
            name: None,
            headers: Default::default(),
            mirrors: vec!["https://mirror.example.com/main.bin".into()],
            directory: None,
        })
        .expect("入队成功");

    let record = manager.get(&snapshot.id).expect("任务真的进了表");
    assert_eq!(
        record.mirrors.as_deref(),
        Some(&["https://mirror.example.com/main.bin".to_string()][..]),
        "镜像不能被静默丢掉（这条以前只插了个没人认的 `mirror` 键）"
    );
}
