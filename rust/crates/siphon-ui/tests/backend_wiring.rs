//! GUI 后端接线回归：界面与无界面宿主共用 `siphon_app::start`，
//! 这里不开窗口，只验证 GUI 拿到的 Runtime 真能服务 REST / 浏览器桥。

use std::io::{Read, Write};
use std::net::TcpStream;
use std::time::Duration;

use siphon_app::Options;

fn request(addr: std::net::SocketAddr, path: &str, token: Option<&str>) -> String {
    let mut stream = TcpStream::connect_timeout(&addr, Duration::from_secs(3)).unwrap();
    stream
        .set_read_timeout(Some(Duration::from_secs(3)))
        .unwrap();
    let auth = token
        .map(|token| format!("Authorization: Bearer {token}\r\n"))
        .unwrap_or_default();
    let request =
        format!("GET {path} HTTP/1.1\r\nHost: localhost\r\n{auth}Connection: close\r\n\r\n");
    stream.write_all(request.as_bytes()).unwrap();
    let mut reply = String::new();
    stream.read_to_string(&mut reply).unwrap();
    reply
}

#[test]
fn gui_runtime_serves_the_same_loopback_as_headless_host() {
    let dir = tempfile::tempdir().unwrap();
    let options = Options {
        data_dir: dir.path().to_path_buf(),
        download_dir: Some(dir.path().to_path_buf()),
        rest_port: 0,
        mcp_port: 0,
        enable_bt: false,
        enable_mcp: false,
    };

    let runtime = siphon_app::start(options).expect("GUI 应能启动后端 Runtime");
    assert_eq!(runtime.token.len(), 64);
    assert_eq!(
        std::fs::read_to_string(dir.path().join("local-api-token"))
            .unwrap()
            .trim(),
        runtime.token,
        "浏览器网关与 GUI 必须共用同一个令牌"
    );
    assert!(runtime.mcp_addr.is_none());
    assert!(request(runtime.rest_addr, "/ping", None).contains("\"ok\":true"));
    let unauthorized = request(runtime.rest_addr, "/tasks", None);
    assert!(unauthorized.starts_with("HTTP/1.1 401"), "{unauthorized}");
    let tasks = request(runtime.rest_addr, "/tasks", Some(&runtime.token));
    assert!(tasks.contains("\"ok\":true"), "{tasks}");
    // tick 必须可安全反复合用，界面主循环每 500 ms 调一次。
    runtime.tick();
    runtime.tick();
}

/// 设置窗口的草稿 → patch → 真后端 → 回读闭环。
/// 单测里 `build_config_patch` 只验证纯逻辑，这里证明「界面点保存」真能改到后端。
#[test]
fn settings_round_trip_reaches_the_real_backend() {
    let dir = tempfile::tempdir().unwrap();
    let options = Options {
        data_dir: dir.path().to_path_buf(),
        download_dir: Some(dir.path().to_path_buf()),
        rest_port: 0,
        mcp_port: 0,
        enable_bt: false,
        enable_mcp: false,
    };
    let runtime = siphon_app::start(options).unwrap();

    let current = runtime.face.config();
    let mut draft = siphon_ui::model::SettingsDialog::default();
    draft.reload(&current);
    assert_eq!(
        draft.global_concurrent,
        current.global_concurrent.to_string()
    );

    // 用户改并发 + 限速；草稿校验生成的 patch 必须能被真后端接受。
    // 并发取 3（不超过默认队列上限 4），走没有 notes 的干净成功路径。
    draft.global_concurrent = "3".to_string();
    draft.speed_limit = "2048".to_string();
    let patch = siphon_ui::model::build_config_patch(&draft, &current).unwrap();
    let mut raw = serde_json::json!({});
    if let Some(n) = patch.global_concurrent {
        raw["globalConcurrent"] = serde_json::json!(n);
    }
    if let Some(limit) = patch.speed_limit {
        raw["speedLimit"] = serde_json::json!(limit);
    }
    let outcome = runtime.face.set_config(&raw).unwrap();
    assert!(
        outcome.notes.is_empty(),
        "干净写入不该有说明：{:?}",
        outcome.notes
    );
    assert_eq!(outcome.config.global_concurrent, 3);
    assert_eq!(outcome.config.speed_limit, "2048");
    // 再读一次，确认不是只改了内存快照。
    assert_eq!(runtime.face.config().global_concurrent, 3);

    // 只读的冲突策略没被写回，后端也不该报「没照做」。
    assert_eq!(outcome.config.conflict_policy, current.conflict_policy);

    // GUI 偏好与后端配置分流：写偏好不影响后端，也不被后端覆盖。
    let prefs_path = dir.path().join("ui-preferences.json");
    let prefs = siphon_ui::preferences::Preferences {
        dark_mode: true,
        zoom: 1.3,
        accent: siphon_ui::theme::Accent::Aqua,
        language: siphon_ui::i18n::Language::En,
    };
    siphon_ui::preferences::save(&prefs_path, &prefs).unwrap();
    assert_eq!(siphon_ui::preferences::load(&prefs_path), prefs);
    assert_eq!(runtime.face.config().global_concurrent, 3);
}
