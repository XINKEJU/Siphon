//! 创建时间落盘：重启后 `/recent` 与 `addedAt` 仍然可信。
//!
//! 这条路径只有真跑一遍「入表 → 落盘 → 换一个新管理器 → 读回」才算数。
//! 此前创建时间只存在管理器的内存映射里，重启后 Recent 的 `added` 一律退化成 0，
//! 客户端再也排不出「最近下载」。

use std::sync::Arc;

use siphon_api::control::ControlBackend;
use siphon_core::engine::{
    Capabilities, DownloadEngine, EngineError, EngineHandle, EngineRegistry, EngineSink, EngineTask,
};
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_runtime::{ControlFace, DownloadManager, ManagerConfig};
use tempfile::TempDir;

/// 提交后永不回调的引擎：任务停在 `active`，不会去碰网络。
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

fn record(id: &str) -> TaskRecord {
    TaskRecord::new(
        id,
        format!("{id}.bin"),
        format!("https://example.com/{id}.bin"),
        format!("/tmp/{id}.bin"),
        DownloadProtocol::Https,
    )
}

#[test]
fn created_at_is_persisted_and_survives_a_restart() {
    let dir = TempDir::new().unwrap();
    let first = manager(&dir);
    let id = first.add(record("a")).unwrap();
    let stamped = first
        .get(&id)
        .unwrap()
        .created_at
        .clone()
        .expect("入表即应有创建时间");
    first.flush().unwrap();

    // 「重启」：同一个数据目录，换一个全新的管理器（内存里的创建时间映射已空）。
    let second = manager(&dir);
    assert_eq!(
        second.get(&id).unwrap().created_at.as_deref(),
        Some(stamped.as_str()),
        "创建时间必须跟着记录落盘"
    );

    let face = ControlFace::new(Arc::clone(&second));
    let tasks = face.tasks();
    assert_eq!(tasks.len(), 1);
    assert_eq!(tasks[0].added_at.as_deref(), Some(stamped.as_str()));

    let recent = face.recent(10);
    assert_eq!(recent.len(), 1);
    assert!(recent[0].added > 0, "重启后 Recent 不得退化成 0");
}

#[test]
fn an_imported_creation_time_is_not_overwritten() {
    let dir = TempDir::new().unwrap();
    let first = manager(&dir);
    let mut imported = record("b");
    imported.created_at = Some("2020-01-01T00:00:00Z".to_string());

    let id = first.add(imported).unwrap();

    assert_eq!(
        first.get(&id).unwrap().created_at.as_deref(),
        Some("2020-01-01T00:00:00Z"),
        "迁移导入的任务不该被改成本次入表时间"
    );
}

#[test]
fn records_without_a_creation_time_report_it_as_unknown() {
    let dir = TempDir::new().unwrap();
    let first = manager(&dir);
    let id = first.add(record("c")).unwrap();
    first.flush().unwrap();

    // 模拟旧版本写下的记录：落盘文件里没有 createdAt。
    let path = dir.path().join("tasks.json");
    let mut rows: Vec<serde_json::Value> =
        serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
    for row in rows.iter_mut() {
        row.as_object_mut().unwrap().remove("createdAt");
    }
    std::fs::write(&path, serde_json::to_vec(&rows).unwrap()).unwrap();

    let restarted = manager(&dir);
    assert_eq!(restarted.get(&id).unwrap().created_at, None);

    let face = ControlFace::new(Arc::clone(&restarted));
    assert_eq!(face.tasks()[0].added_at, None, "没有就报没有，不编时间");
    assert_eq!(
        face.recent(10)[0].added,
        0,
        "Recent 排序退化成 0 而不是假时间"
    );
}
