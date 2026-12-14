//! 设置落盘与重启恢复（`config.json`）。
//!
//! 这条路径只有真跑一遍「写 → 换一个新管理器 → 读回」才算数：单测里对着
//! 同一个管理器改完再读，永远证明不了重启后还在。

use std::sync::Arc;

use siphon_api::control::ControlBackend;
use siphon_core::engine::EngineRegistry;
use siphon_runtime::{ControlFace, DownloadManager, ManagerConfig, NoFetcher, PersistedSettings};
use tempfile::TempDir;

/// 离线管理器：不装探测器、不装代理、不注册任何引擎。
///
/// 落点**显式钉到临时目录里真实存在的子目录**：默认落点是 `$HOME/Downloads`，
/// 而 CI 机器上这个目录经常不存在 —— `apply` 会因此多出一条「已不可用」的
/// notice，把「重启后应当没有 notice」那条断言打乱（Linux runner 上就是这么挂的）。
fn manager(dir: &TempDir) -> Arc<DownloadManager> {
    let downloads = dir.path().join("dl");
    std::fs::create_dir_all(&downloads).expect("应能建出下载目录");
    let mut config = ManagerConfig::new(dir.path());
    config.download_dir = downloads;
    let (manager, _report) =
        DownloadManager::open_with(config, EngineRegistry::new(Vec::new()), Arc::new(NoFetcher))
            .expect("应能打开任务库");
    manager
}

#[test]
fn settings_survive_a_restart() {
    let dir = TempDir::new().unwrap();
    let first = manager(&dir);
    first.set_global_limit(Some(4096));
    first.set_turtle_limit(Some(512));
    first.set_only_when_active(true);
    first.set_auto_categorize(true);
    first.set_category_folders(
        [("video".to_string(), "Movies".to_string())]
            .into_iter()
            .collect(),
    );

    let path = siphon_runtime::settings::path_in(dir.path());
    siphon_runtime::settings::save(&path, &PersistedSettings::snapshot(&first)).unwrap();

    // 「重启」：同一个数据目录，换一个全新的管理器。
    let second = manager(&dir);
    assert_eq!(second.global_limit(), None, "新管理器默认不限速");
    assert!(!second.only_when_active());

    let notices = siphon_runtime::settings::load(&path)
        .expect("应能读回落盘设置")
        .apply(&second, false);
    assert!(notices.is_empty(), "{notices:?}");

    assert_eq!(second.global_limit(), Some(4096));
    assert_eq!(second.turtle_limit(), Some(512));
    assert!(second.only_when_active());
    assert!(second.auto_categorize());
    assert_eq!(
        second.category_folders().get("video").map(String::as_str),
        Some("Movies")
    );
    // `userActive` 刻意不落盘：它是「此刻人在不在电脑前」的运行时输入，
    // 重启后由空闲检测重新给，写死一个值等于替用户伪造状态。
    assert!(second.user_active());
}

#[test]
fn a_vanished_download_directory_falls_back_with_a_notice() {
    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    let before = manager.download_dir();
    let saved = PersistedSettings {
        download_directory: dir.path().join("gone").to_string_lossy().into_owned(),
        global_concurrent: 2,
        ..Default::default()
    };

    let notices = saved.apply(&manager, false);

    assert_eq!(notices.len(), 1, "{notices:?}");
    assert!(notices[0].contains("已不可用"), "{notices:?}");
    assert_eq!(
        manager.download_dir(),
        before,
        "目录失效时不得把落点改成不存在的路径"
    );
}

#[test]
fn keep_download_dir_leaves_the_command_line_choice_alone() {
    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    let chosen = dir.path().join("chosen");
    std::fs::create_dir(&chosen).unwrap();
    manager.set_download_dir(chosen.clone()).unwrap();

    let saved = PersistedSettings {
        download_directory: dir.path().join("other").to_string_lossy().into_owned(),
        ..Default::default()
    };
    saved.apply(&manager, true);

    assert_eq!(manager.download_dir(), chosen);
}

#[test]
fn config_face_exposes_the_folded_limit_and_persists() {
    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    let face = ControlFace::new(Arc::clone(&manager));

    let outcome = face
        .set_config(&serde_json::json!({
            "speedLimit": "4096",
            "turtleLimit": "512",
            "onlyWhenActive": true,
            "userActive": false,
        }))
        .expect("应能写入");

    assert!(outcome.notes.is_empty(), "{:?}", outcome.notes);
    assert_eq!(outcome.config.speed_limit, "4096");
    assert_eq!(outcome.config.turtle_limit, "512");
    assert!(outcome.config.only_when_active);
    assert!(!outcome.config.user_active);
    // 「只在用电脑时限速」+ 人不在 → 此刻完全放开，合成值是空串（不限速）。
    // 这正是 `effectiveSpeedLimit` 必须与 `speedLimit` 分开给的原因。
    assert_eq!(outcome.config.effective_speed_limit, "");

    // 用户回到电脑前：折叠回来，手动 4096 与乌龟 512 取小 → 512。
    let back = face
        .set_config(&serde_json::json!({"userActive": true}))
        .expect("应能写入");
    assert_eq!(back.config.effective_speed_limit, "512");

    let on_disk = siphon_runtime::settings::load(&siphon_runtime::settings::path_in(dir.path()))
        .expect("set_config 之后必须落盘");
    assert_eq!(on_disk.speed_limit, Some(4096));
    assert_eq!(on_disk.turtle_limit, Some(512));
    assert!(on_disk.only_when_active);
}

#[test]
fn config_exposes_the_effective_category_folders() {
    let dir = TempDir::new().unwrap();
    let face = ControlFace::new(manager(&dir));

    let outcome = face
        .set_config(&serde_json::json!({
            "autoCategorize": true,
            "categoryFolders": {"video": "Movies", "documents": ""},
        }))
        .expect("应能写入");

    assert!(outcome.notes.is_empty(), "{:?}", outcome.notes);
    assert!(outcome.config.auto_categorize);
    assert_eq!(
        outcome
            .config
            .category_folders
            .get("video")
            .map(String::as_str),
        Some("Movies")
    );
    // 空串是「存到根目录」的合法意图，不能被当成「没设置」。
    assert_eq!(
        outcome
            .config
            .category_folders
            .get("documents")
            .map(String::as_str),
        Some("")
    );
    // 没覆盖的分类回内置目录名：客户端拿到的就是真实落点。
    assert_eq!(
        outcome
            .config
            .category_folders
            .get("compressed")
            .map(String::as_str),
        Some("压缩包")
    );

    let on_disk = siphon_runtime::settings::load(&siphon_runtime::settings::path_in(dir.path()))
        .expect("set_config 之后必须落盘");
    assert!(on_disk.auto_categorize);
    assert_eq!(
        on_disk.category_folders.get("video").map(String::as_str),
        Some("Movies")
    );
}

#[test]
fn category_folders_reject_wrong_shapes() {
    let dir = TempDir::new().unwrap();
    let face = ControlFace::new(manager(&dir));

    let error = face
        .set_config(&serde_json::json!({"autoCategorize": "yes"}))
        .unwrap_err();
    assert!(error.contains("autoCategorize"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"categoryFolders": ["视频"]}))
        .unwrap_err();
    assert!(error.contains("categoryFolders"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"categoryFolders": {"video": 1}}))
        .unwrap_err();
    assert!(error.contains("categoryFolders.video"), "{error}");
}

#[test]
fn non_boolean_switches_are_rejected_instead_of_ignored() {
    let dir = TempDir::new().unwrap();
    let face = ControlFace::new(manager(&dir));

    let error = face
        .set_config(&serde_json::json!({"onlyWhenActive": "yes"}))
        .unwrap_err();
    assert!(error.contains("onlyWhenActive"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"userActive": 1}))
        .unwrap_err();
    assert!(error.contains("userActive"), "{error}");
}
