//! 本地导入的端到端：`file://` 与 `data:` 走真引擎（不碰网络）。
//!
//! 这里用 [`default_registry`] 而不注入假引擎，为的是验证**路由**本身：
//! curl 也声明支持 `file://`，但它排在 `local` 之后，不能抢走本地拷贝。

use std::fs;
use std::sync::Arc;
use std::time::{Duration, Instant};

use siphon_core::model::DownloadProtocol;
use siphon_runtime::{DownloadManager, ManagerConfig, default_registry};
use tempfile::TempDir;

fn manager() -> (Arc<DownloadManager>, TempDir, TempDir) {
    let store = TempDir::new().unwrap();
    let downloads = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = downloads.path().to_path_buf();
    // 本地导入不发网络请求；fetcher 用真的也不会被调用（`file:` 不带适配器）。
    let (manager, _report) = DownloadManager::open(config, default_registry(None)).unwrap();
    (manager, store, downloads)
}

/// 等任务走到终态（`completed` 或 `error`），超时则把当时状态打出来。
fn wait_state(manager: &Arc<DownloadManager>, id: &str) -> String {
    let deadline = Instant::now() + Duration::from_secs(5);
    loop {
        let state = manager.get(id).map(|r| r.state).unwrap_or_default();
        if state == "completed" || state == "error" {
            return state;
        }
        if Instant::now() > deadline {
            panic!("任务停在 {state}（超时）");
        }
        std::thread::sleep(Duration::from_millis(10));
    }
}

#[test]
fn local_engine_wins_over_curl_for_file_urls() {
    let manager = default_registry(None);
    let engine = manager
        .engine_for(DownloadProtocol::File)
        .expect("应有引擎");
    assert_eq!(engine.name(), "local");
    let engine = manager
        .engine_for(DownloadProtocol::Data)
        .expect("应有引擎");
    assert_eq!(engine.name(), "local");
}

#[test]
fn file_url_is_copied_into_the_download_directory() {
    let (manager, _store, downloads) = manager();
    let source_dir = TempDir::new().unwrap();
    let source = source_dir.path().join("payload.bin");
    fs::write(&source, vec![9u8; 300 * 1024]).unwrap();

    let ids = manager
        .add_url(
            &format!("file://{}", source.to_string_lossy()),
            &Default::default(),
        )
        .unwrap();
    assert_eq!(ids.len(), 1);
    assert_eq!(wait_state(&manager, &ids[0]), "completed");

    let record = manager.get(&ids[0]).unwrap();
    assert_eq!(record.name, "payload.bin");
    let copied = downloads.path().join("payload.bin");
    assert_eq!(fs::read(&copied).unwrap(), fs::read(&source).unwrap());
    // 源不动。
    assert!(source.exists());
}

#[test]
fn data_uri_is_written_as_a_file() {
    let (manager, _store, downloads) = manager();
    let ids = manager
        .add_url(
            "data:text/plain;base64,aGVsbG8gd29ybGQ=",
            &Default::default(),
        )
        .unwrap();
    assert_eq!(wait_state(&manager, &ids[0]), "completed");
    let record = manager.get(&ids[0]).unwrap();
    // 与 Swift 版一致：`data:` 一律叫 data.bin（载荷不是文件名）。
    assert_eq!(record.name, "data.bin");
    assert_eq!(
        fs::read(downloads.path().join(&record.name)).unwrap(),
        b"hello world"
    );
}

#[test]
fn missing_local_file_ends_in_error_not_completion() {
    let (manager, _store, _downloads) = manager();
    let missing = TempDir::new().unwrap().path().join("gone.bin");
    let ids = manager
        .add_url(
            &format!("file://{}", missing.to_string_lossy()),
            &Default::default(),
        )
        .unwrap();
    assert_eq!(wait_state(&manager, &ids[0]), "error");
    let record = manager.get(&ids[0]).unwrap();
    assert!(record.error.is_some(), "{record:?}");
}
