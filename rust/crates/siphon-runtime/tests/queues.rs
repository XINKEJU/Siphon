//! 队列启停（`/act` 的 `start_queue` / `stop_queue`）。
//!
//! 语义与 Swift `DownloadStore+TaskActions.swift` 的 `startQueue` / `stopQueue`
//! 一致：**不是**调度器上的持久开关，而是「把这一队任务批量放回/停下」的
//! 一次性动作。`stop` 只碰 `active` / `pending`，`start` 只碰 `paused` / `error`
//! —— 已完成的任务不该被重新拉起来。

use std::sync::Arc;

use siphon_core::engine::{
    Capabilities, DownloadEngine, EngineError, EngineHandle, EngineRegistry, EngineSink, EngineTask,
};
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_runtime::{DownloadManager, ManagerConfig};
use tempfile::TempDir;

/// 提交后**永不回调**的引擎：任务会停在 `active`，正好用来测「停止队列」。
struct Hanging;

impl DownloadEngine for Hanging {
    fn name(&self) -> &'static str {
        "hanging"
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        matches!(protocol, DownloadProtocol::Http | DownloadProtocol::Https)
    }

    fn capabilities(&self) -> Capabilities {
        Capabilities::none()
    }

    fn submit(
        &self,
        _task: EngineTask,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        Ok(EngineHandle::new("hanging", 7))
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

    fn remove(&self, _handle: &EngineHandle, _delete_partial: bool) -> Result<(), EngineError> {
        Ok(())
    }
}

fn manager(directory: &TempDir) -> Arc<DownloadManager> {
    let mut config = ManagerConfig::new(directory.path());
    config.download_dir = directory.path().join("downloads");
    std::fs::create_dir_all(&config.download_dir).unwrap();
    let registry = EngineRegistry::new(vec![Arc::new(Hanging) as Arc<_>]);
    let (manager, _report) =
        DownloadManager::open_with(config, registry, Arc::new(siphon_protocols::NoFetcher))
            .unwrap();
    manager
}

fn record(id: &str, queue: &str, state: &str) -> TaskRecord {
    let mut record = TaskRecord::new(
        id,
        format!("{id}.bin"),
        format!("https://example.com/{id}.bin"),
        format!("/tmp/{id}.bin"),
        DownloadProtocol::Https,
    );
    record.queue_name = queue.to_string();
    record.state = state.to_string();
    record
}

#[test]
fn stop_queue_pauses_only_waiting_and_running_tasks() {
    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    manager.add(record("a", "main", "pending")).unwrap();
    manager.add(record("b", "other", "pending")).unwrap();
    manager.add(record("c", "main", "completed")).unwrap();
    // `add` 会尝试调度；Hanging 引擎立刻返回句柄，所以 a/b 会变 active。
    manager.start_pending();

    let stopped = manager.stop_queue(Some("main"));
    assert_eq!(stopped, 1, "只有 a 属于 main 且还在等/跑");

    assert_eq!(manager.get("a").unwrap().state, "paused");
    assert_eq!(
        manager.get("b").unwrap().state,
        "active",
        "别的队列不受影响"
    );
    assert_eq!(
        manager.get("c").unwrap().state,
        "completed",
        "完成的不该被暂停"
    );
}

#[test]
fn start_queue_resumes_paused_and_error_but_not_completed() {
    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    manager.add(record("p", "main", "paused")).unwrap();
    manager.add(record("e", "main", "error")).unwrap();
    manager.add(record("d", "main", "completed")).unwrap();
    manager.add(record("o", "other", "paused")).unwrap();

    let started = manager.start_queue(Some("main"));
    assert_eq!(started, 2);
    assert_eq!(manager.get("d").unwrap().state, "completed");
    assert_eq!(manager.get("o").unwrap().state, "paused");
}

#[test]
fn stop_queue_without_a_name_covers_every_queue() {
    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    manager.add(record("a", "main", "pending")).unwrap();
    manager.add(record("b", "other", "pending")).unwrap();
    manager.start_pending();

    assert_eq!(manager.stop_queue(None), 2);
    assert_eq!(manager.get("a").unwrap().state, "paused");
    assert_eq!(manager.get("b").unwrap().state, "paused");
}

#[test]
fn queue_actions_are_reachable_through_the_control_face() {
    use siphon_api::control::ControlBackend;
    use siphon_runtime::ControlFace;

    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    manager.add(record("a", "main", "paused")).unwrap();
    let face = ControlFace::new(Arc::clone(&manager));

    let outcome = face.act("start_queue", &[]);
    assert!(outcome.done, "{outcome:?}");
    let outcome = face.act("stop_queue", &[]);
    assert!(outcome.done, "{outcome:?}");
}
