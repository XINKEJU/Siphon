//! 目录展开的端到端行为：一个目录链接 → 每个文件一条任务。
//!
//! 用 `/bin/sh` 脚本冒充 `curl`，因此不联网、也不需要真的 FTP / WebDAV 服务器。
//! 这里验证的是编排：**目录判定 → 列表 → 拼子链接 → 建任务**，以及两条反面
//! 语义（子目录不递归、列表失败要如实报错而不是假装下了目录）。

#![cfg(unix)]

use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use siphon_core::engine::{Capabilities, EngineError, EngineOutcome, EngineRegistry, EngineTask};
use siphon_core::model::DownloadProtocol;
use siphon_engine_external::DirLister;
use siphon_runtime::{BlockingDriver, DownloadManager, ManagerConfig};
use tempfile::TempDir;

fn fake_curl(dir: &TempDir, body: &str) -> String {
    let path = dir.path().join("curl");
    fs::write(&path, format!("#!/bin/sh\n{body}\n")).unwrap();
    fs::set_permissions(&path, fs::Permissions::from_mode(0o755)).unwrap();
    path.to_string_lossy().into_owned()
}

/// 记录每个任务的 URL 并写一个非空文件。
fn capture_driver(seen: Arc<Mutex<Vec<String>>>) -> BlockingDriver {
    BlockingDriver::new(
        "capture",
        vec![DownloadProtocol::Ftp, DownloadProtocol::Webdav],
        Capabilities::none(),
        move |task: &EngineTask, _cancel, progress: &siphon_runtime::ProgressFn, _limiter| {
            seen.lock().unwrap().push(task.source.clone());
            fs::write(&task.destination, b"x").map_err(|e| EngineError::Failed(e.to_string()))?;
            progress(1, 1);
            Ok(EngineOutcome {
                total: 1,
                downloaded: 1,
                resumed: false,
                peak_connections: 1,
            })
        },
    )
}

fn harness(curl: Option<String>) -> (Arc<DownloadManager>, TempDir, Arc<Mutex<Vec<String>>>) {
    let seen: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
    let registry = EngineRegistry::new(vec![Arc::new(capture_driver(Arc::clone(&seen)))]);
    let store = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = store.path().join("downloads");
    fs::create_dir_all(&config.download_dir).unwrap();
    config.lister = curl.map(|c| Arc::new(DirLister::with_curl(Some(c))));
    let (manager, _report) =
        DownloadManager::open_with(config, registry, Arc::new(siphon_protocols::NoFetcher))
            .unwrap();
    (manager, store, seen)
}

fn wait_all(manager: &Arc<DownloadManager>, ids: &[String]) {
    let deadline = Instant::now() + Duration::from_secs(10);
    loop {
        let pending = ids.iter().any(|id| {
            !matches!(
                manager
                    .get(id)
                    .map(|r| r.state)
                    .unwrap_or_default()
                    .as_str(),
                "completed" | "error"
            )
        });
        if !pending {
            return;
        }
        assert!(Instant::now() < deadline, "任务未结束（超时）");
        std::thread::sleep(Duration::from_millis(10));
    }
}

#[test]
fn an_ftp_directory_expands_into_one_task_per_file() {
    let tool = TempDir::new().unwrap();
    // MLSD 列表：两个文件 + 一个子目录（子目录不该生成任务）。
    let curl = fake_curl(
        &tool,
        "printf 'type=file;size=10; a.bin\\ntype=file;size=20; b c.bin\\ntype=dir; sub\\n'",
    );
    let (manager, _store, seen) = harness(Some(curl));

    let ids = manager
        .add_url("ftp://host/pub/", &Default::default())
        .expect("目录应展开成任务");
    assert_eq!(ids.len(), 2, "子目录不递归：{ids:?}");
    wait_all(&manager, &ids);

    let mut urls = seen.lock().unwrap().clone();
    urls.sort();
    assert_eq!(urls, ["ftp://host/pub/a.bin", "ftp://host/pub/b%20c.bin"]);
    // 落盘名字来自 URL 末段（`b%20c.bin` 会被解码成 `b c.bin`）。
    let names: Vec<String> = manager.tasks().into_iter().map(|r| r.name).collect();
    assert!(names.contains(&"a.bin".to_string()), "{names:?}");
    assert!(names.contains(&"b c.bin".to_string()), "{names:?}");
}

#[test]
fn a_webdav_directory_expands_too() {
    let tool = TempDir::new().unwrap();
    let curl = fake_curl(
        &tool,
        r#"cat <<'XML'
<?xml version="1.0"?>
<D:multistatus xmlns:D="DAV:">
<D:response><D:href>/d/</D:href></D:response>
<D:response><D:href>/d/one.bin</D:href><D:propstat><D:prop><D:resourcetype/><D:getcontentlength>1</D:getcontentlength></D:prop></D:propstat></D:response>
</D:multistatus>
XML"#,
    );
    let (manager, _store, seen) = harness(Some(curl));

    let ids = manager
        .add_url("webdav://host/d/", &Default::default())
        .expect("PROPFIND 应展开");
    assert_eq!(ids.len(), 1);
    wait_all(&manager, &ids);
    // `normalize` 会把 `webdav://` 改写成等价的 `http://`（curl 只认 http 语义），
    // 协议标记仍是 `webdav`。
    assert_eq!(seen.lock().unwrap()[0], "http://host/d/one.bin");
}

#[test]
fn an_empty_listing_is_an_error_not_a_silent_success() {
    let tool = TempDir::new().unwrap();
    // 列出成功但只有一个子目录：没有可下的文件。
    let curl = fake_curl(&tool, "printf 'type=dir; sub\\n'");
    let (manager, _store, _seen) = harness(Some(curl));

    let error = manager
        .add_url("ftp://host/empty/", &Default::default())
        .unwrap_err();
    let message = error.to_string();
    assert!(message.contains("目录展开不可用"), "{message}");
    assert!(manager.tasks().is_empty(), "不该留下半条任务");
}

#[test]
fn a_failing_listing_reports_the_servers_reason() {
    let tool = TempDir::new().unwrap();
    let curl = fake_curl(&tool, "echo '550 Permission denied' >&2; exit 21");
    let (manager, _store, _seen) = harness(Some(curl));

    let error = manager
        .add_url("ftp://host/secret/", &Default::default())
        .unwrap_err();
    let message = error.to_string();
    assert!(message.contains("550 Permission denied"), "{message}");
}

#[test]
fn without_a_lister_the_directory_url_is_passed_through() {
    // 没有列表器：`normalize` 照旧报「需要目录展开」，不假装下了一个目录。
    let (manager, _store, _seen) = harness(None);
    let error = manager
        .add_url("ftp://host/pub/", &Default::default())
        .unwrap_err();
    assert!(error.to_string().contains("目录展开不可用"), "{error}");
}

#[test]
fn a_plain_file_url_is_not_expanded() {
    let tool = TempDir::new().unwrap();
    let curl = fake_curl(&tool, "echo should-not-run >&2; exit 1");
    let (manager, _store, seen) = harness(Some(curl));

    // 没有尾斜杠 → 不是目录，列表器一次都不该被调用（否则下面的 exit 1 会报错）。
    let ids = manager
        .add_url("ftp://host/pub/a.bin", &Default::default())
        .expect("文件链接应直接建任务");
    assert_eq!(ids.len(), 1);
    wait_all(&manager, &ids);
    assert_eq!(seen.lock().unwrap()[0], "ftp://host/pub/a.bin");
}
