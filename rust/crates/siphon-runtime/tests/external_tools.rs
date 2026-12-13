//! 外部工具（yt-dlp / gallery-dl）在管理器里的路由与完成语义。
//!
//! 这两个引擎 `supports()` 恒为 false —— 同一段 https 地址可能是网页、视频页
//! 或相册页，协议路由分辨不出来。因此这里验证的是**任务 → 引擎**那条路：
//! `TaskRecord.ytdlp` / `.gallerydl` 标记必须压过协议路由。
//!
//! 用 `/bin/sh` 脚本冒充工具，脚本从 `-o` / `-d` / `-D` 参数推出落点，
//! 因此不需要给子进程注入环境变量。

#![cfg(unix)]

use std::fs;
use std::sync::Arc;
use std::time::{Duration, Instant};

use siphon_core::engine::EngineRegistry;
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_runtime::{
    DownloadManager, ManagerConfig, gallerydl_driver_with, http_driver, ytdlp_driver_with,
};
use tempfile::TempDir;

fn fake_binary(dir: &TempDir, name: &str, body: &str) -> String {
    use std::os::unix::fs::PermissionsExt;
    let path = dir.path().join(name);
    fs::write(&path, format!("#!/bin/sh\n{body}\n")).unwrap();
    fs::set_permissions(&path, fs::Permissions::from_mode(0o755)).unwrap();
    path.to_string_lossy().into_owned()
}

fn manager_with(registry: EngineRegistry) -> (Arc<DownloadManager>, TempDir) {
    let store = TempDir::new().unwrap();
    let mut config = ManagerConfig::new(store.path());
    config.download_dir = store.path().join("downloads");
    fs::create_dir_all(&config.download_dir).unwrap();
    let (manager, _report) =
        DownloadManager::open_with(config, registry, Arc::new(siphon_protocols::NoFetcher))
            .unwrap();
    (manager, store)
}

fn wait_state(manager: &Arc<DownloadManager>, id: &str) -> String {
    let deadline = Instant::now() + Duration::from_secs(10);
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

/// 从 `-o` 参数取落点并写一个文件；同时打一行结构化进度。
const YTDLP_SCRIPT: &str = r#"
prev=''
dest=''
for a in "$@"; do
  if [ "$prev" = "-o" ]; then dest="$a"; fi
  prev="$a"
done
printf 'SIPHONPROG:10|10|10|0\n'
printf 'hello video' > "$dest"
"#;

/// 从 `-d` / `-D` 推出目录并写一张图。
const GALLERYDL_SCRIPT: &str = r#"
prev=''
parent=''
name=''
for a in "$@"; do
  case "$prev" in
    -d) parent="$a" ;;
    -D) name="$a" ;;
  esac
  prev="$a"
done
mkdir -p "$parent/$name"
printf 'image-bytes' > "$parent/$name/1.jpg"
printf '# 1/1\n'
"#;

#[test]
fn ytdlp_marker_beats_protocol_routing() {
    let tools = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![
        Arc::new(http_driver()),
        Arc::new(ytdlp_driver_with(
            Some(fake_binary(&tools, "yt-dlp", YTDLP_SCRIPT)),
            None,
        )),
    ]);
    let (manager, store) = manager_with(registry);
    let dest = store.path().join("downloads").join("video.mp4");
    let mut record = TaskRecord::new(
        "t-ytdlp",
        "video.mp4",
        "https://example.com/watch?v=1",
        dest.to_string_lossy(),
        DownloadProtocol::Https,
    );
    record.ytdlp = Some(true);

    manager.add(record).unwrap();
    assert_eq!(wait_state(&manager, "t-ytdlp"), "completed");
    assert_eq!(fs::read(&dest).unwrap(), b"hello video");
}

#[test]
fn gallerydl_marker_lands_a_directory_of_files() {
    let tools = TempDir::new().unwrap();
    let registry = EngineRegistry::new(vec![
        Arc::new(http_driver()),
        Arc::new(gallerydl_driver_with(Some(fake_binary(
            &tools,
            "gallery-dl",
            GALLERYDL_SCRIPT,
        )))),
    ]);
    let (manager, store) = manager_with(registry);
    let folder = store.path().join("downloads").join("album");
    let mut record = TaskRecord::new(
        "t-gallery",
        "album",
        "https://example.com/post/9",
        folder.to_string_lossy(),
        DownloadProtocol::Https,
    );
    record.gallerydl = Some(true);

    manager.add(record).unwrap();
    assert_eq!(wait_state(&manager, "t-gallery"), "completed");
    assert_eq!(fs::read(folder.join("1.jpg")).unwrap(), b"image-bytes");
}

#[test]
fn a_missing_tool_fails_the_task_with_a_useful_message() {
    let registry = EngineRegistry::new(vec![
        Arc::new(http_driver()),
        Arc::new(ytdlp_driver_with(None::<String>, None)),
    ]);
    let (manager, store) = manager_with(registry);
    let mut record = TaskRecord::new(
        "t-missing",
        "video.mp4",
        "https://example.com/watch?v=1",
        store.path().join("v.mp4").to_string_lossy(),
        DownloadProtocol::Https,
    );
    record.ytdlp = Some(true);

    manager.add(record).unwrap();
    assert_eq!(wait_state(&manager, "t-missing"), "error");
    let record = manager.get("t-missing").unwrap();
    let message = record.error.unwrap_or_default();
    assert!(message.contains("yt-dlp"), "{message}");
}

#[test]
fn tasks_without_a_marker_still_use_protocol_routing() {
    let registry = EngineRegistry::new(vec![Arc::new(http_driver())]);
    let (manager, _store) = manager_with(registry);
    // `file:` 没有注册引擎：整批拒绝，不会悄悄交给 yt-dlp。
    let error = manager
        .add_url("file:///tmp/whatever.bin", &Default::default())
        .unwrap_err();
    assert!(
        matches!(error, siphon_runtime::ManagerError::NoEngine(_)),
        "{error:?}"
    );
}
