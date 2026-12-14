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
    let mut rule = siphon_api::control::SiteRule::new("1", "example.com");
    rule.referer = "https://example.com/".to_string();
    first.replace_site_rules(vec![rule.clone()]);

    let path = siphon_runtime::settings::path_in(dir.path());
    siphon_runtime::settings::save(&path, &PersistedSettings::snapshot(&first)).unwrap();

    // 「重启」：同一个数据目录，换一个全新的管理器。
    let second = manager(&dir);
    assert_eq!(second.global_limit(), None, "新管理器默认不限速");
    assert!(!second.only_when_active());

    let notices = siphon_runtime::settings::load(&path)
        .expect("应能读回落盘设置")
        .apply(&second, false, &Default::default());
    assert!(notices.is_empty(), "{notices:?}");

    assert_eq!(second.global_limit(), Some(4096));
    assert_eq!(second.turtle_limit(), Some(512));
    assert!(second.only_when_active());
    assert!(second.auto_categorize());
    assert_eq!(
        second.category_folders().get("video").map(String::as_str),
        Some("Movies")
    );
    assert_eq!(second.site_rules(), vec![rule], "站点规则应随重启恢复");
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

    let notices = saved.apply(&manager, false, &Default::default());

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
    saved.apply(&manager, true, &Default::default());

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

// ---------------------------------------------------------------- 协议网关

fn config_text(dir: &TempDir) -> String {
    std::fs::read_to_string(siphon_runtime::settings::path_in(dir.path()))
        .expect("config.json 应已落盘")
}

#[test]
fn gateway_settings_survive_a_restart_and_the_secret_never_lands_in_config() {
    let dir = TempDir::new().unwrap();
    let first = manager(&dir);
    let face = ControlFace::new(Arc::clone(&first));

    let outcome = face
        .set_config(&serde_json::json!({
            "ipfsGateway": "https://gw.example/",
            "s3": {
                "endpoint": "https://minio.example:9000/",
                "region": "cn-east-1",
                "accessKey": "AKIA-TEST",
                "secretKey": "TOP-SECRET",
                "useHttps": false,
            },
        }))
        .expect("应接受一份完整网关配置");

    // 尾斜杠与 scheme 都被收敛成签名器认识的形状。
    assert_eq!(outcome.config.ipfs_gateway, "https://gw.example");
    assert_eq!(outcome.config.s3.endpoint, "minio.example:9000");
    assert_eq!(outcome.config.s3.region, "cn-east-1");
    assert_eq!(outcome.config.s3.access_key, "AKIA-TEST");
    assert!(!outcome.config.s3.use_https);
    assert!(outcome.config.s3.secret_set);

    // 应答里不回显密钥。
    let answer = serde_json::to_string(&outcome.config).unwrap();
    assert!(!answer.contains("TOP-SECRET"), "应答不得回显 Secret Key");

    // 磁盘上也不在 config.json 里。
    let plain = config_text(&dir);
    assert!(plain.contains("AKIA-TEST"), "非秘密字段照常落盘");
    assert!(
        !plain.contains("TOP-SECRET"),
        "Secret Key 不得进 config.json"
    );
    let credentials =
        siphon_runtime::credentials::load(&siphon_runtime::credentials::path_in(dir.path()));
    assert_eq!(credentials.s3_secret_key, "TOP-SECRET");

    // 重启：新管理器 + 落盘设置 + 凭据。
    let second = manager(&dir);
    let saved = siphon_runtime::settings::load(&siphon_runtime::settings::path_in(dir.path()))
        .expect("应能读回设置");
    saved.apply(&second, true, &credentials);

    let protocol = second.protocol_settings();
    assert_eq!(protocol.ipfs_gateway, "https://gw.example");
    assert_eq!(protocol.s3.endpoint, "minio.example:9000");
    assert_eq!(protocol.s3.access_key, "AKIA-TEST");
    assert_eq!(protocol.s3.secret_key, "TOP-SECRET");
    assert!(!protocol.s3.use_https);
}

#[test]
fn configured_gateway_actually_rewrites_ipfs_and_presigns_s3() {
    use std::collections::BTreeMap;

    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    let face = ControlFace::new(Arc::clone(&manager));

    // 没配凭据时如实报「未配置」，而不是签出一个必然 403 的 URL。
    let error = siphon_protocols::normalize(
        "s3://bucket/a.bin",
        &BTreeMap::new(),
        &manager.protocol_settings(),
        &siphon_runtime::NoFetcher,
    )
    .expect_err("缺凭据必须失败");
    assert!(format!("{error}").contains("凭据未配置"), "{error}");

    face.set_config(&serde_json::json!({
        "ipfsGateway": "http://127.0.0.1:8080",
        "s3": {
            "endpoint": "minio.example:9000",
            "region": "us-east-1",
            "accessKey": "AKIA-TEST",
            "secretKey": "TOP-SECRET",
            "useHttps": false,
        },
    }))
    .expect("应接受");

    let settings = manager.protocol_settings();
    let ipfs = siphon_protocols::normalize(
        "ipfs://bafyCID/video/a.mkv",
        &BTreeMap::new(),
        &settings,
        &siphon_runtime::NoFetcher,
    )
    .expect("ipfs 应能改写成网关 URL");
    assert_eq!(
        ipfs[0].url.to_string(),
        "http://127.0.0.1:8080/ipfs/bafyCID/video/a.mkv"
    );

    let s3 = siphon_protocols::normalize(
        "s3://bucket/a.bin",
        &BTreeMap::new(),
        &settings,
        &siphon_runtime::NoFetcher,
    )
    .expect("配好凭据后应能预签名");
    let url = s3[0].url.to_string();
    assert!(
        url.starts_with("http://minio.example:9000/bucket/a.bin?"),
        "{url}"
    );
    assert!(url.contains("X-Amz-Signature="), "{url}");
}

#[test]
fn gateway_shapes_are_validated_instead_of_silently_accepted() {
    let dir = TempDir::new().unwrap();
    let face = ControlFace::new(manager(&dir));

    let error = face
        .set_config(&serde_json::json!({"ipfsGateway": "ipfs://bafyCID"}))
        .unwrap_err();
    assert!(error.contains("http(s)"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"ipfsGateway": 3}))
        .unwrap_err();
    assert!(error.contains("ipfsGateway"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"s3": {"endpoint": ""}}))
        .unwrap_err();
    assert!(error.contains("s3.endpoint"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"s3": {"region": "  "}}))
        .unwrap_err();
    assert!(error.contains("s3.region"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"s3": {"useHttps": "yes"}}))
        .unwrap_err();
    assert!(error.contains("useHttps"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"s3": {"secretKey": 1}}))
        .unwrap_err();
    assert!(error.contains("secretKey"), "{error}");
}

#[test]
fn an_empty_gateway_goes_back_to_the_builtin_default() {
    let dir = TempDir::new().unwrap();
    let face = ControlFace::new(manager(&dir));

    face.set_config(&serde_json::json!({"ipfsGateway": "https://gw.example"}))
        .expect("先设一个自定义网关");
    let outcome = face
        .set_config(&serde_json::json!({"ipfsGateway": "  "}))
        .expect("空串应回到默认");
    assert_eq!(outcome.config.ipfs_gateway, "https://ipfs.io");
}

// ---------------------------------------------------------------- 代理

#[test]
fn manual_proxy_is_applied_and_the_password_stays_out_of_config() {
    let dir = TempDir::new().unwrap();
    let first = manager(&dir);
    let face = ControlFace::new(Arc::clone(&first));

    let outcome = face
        .set_config(&serde_json::json!({
            "proxy": {
                "mode": "manual",
                "type": "socks5",
                "host": "127.0.0.1",
                "port": 7890,
                "username": "alice",
                "password": "p@ss word",
                "noProxy": "corp.example.com",
            },
        }))
        .expect("应接受手动代理");

    assert_eq!(outcome.config.proxy.mode, "manual");
    assert_eq!(outcome.config.proxy.kind, "socks5");
    assert_eq!(outcome.config.proxy.host, "127.0.0.1");
    assert_eq!(outcome.config.proxy.port, 7890);
    assert_eq!(outcome.config.proxy.username, "alice");
    assert!(outcome.config.proxy.secret_set);
    let answer = serde_json::to_string(&outcome.config).unwrap();
    assert!(!answer.contains("p@ss word"), "应答不得回显代理密码");

    // 真路由：密码进代理串，旁路里的主机直连。
    let settings = first.proxy_settings().expect("应已装上代理路由器");
    let manual = settings.manual.as_ref().expect("手动代理应生效");
    assert_eq!(
        manual.url().as_deref(),
        Some("socks5://alice:p%40ss%20word@127.0.0.1:7890")
    );
    assert!(matches!(
        settings.route("corp.example.com", 443),
        siphon_protocols::proxy::ProxyRoute::Direct
    ));
    assert!(matches!(
        settings.route("cdn.example.net", 443),
        siphon_protocols::proxy::ProxyRoute::Proxy { .. }
    ));

    let plain = config_text(&dir);
    assert!(plain.contains("127.0.0.1"), "代理地址照常落盘");
    assert!(!plain.contains("p@ss word"), "代理密码不得进 config.json");

    // 重启后代理仍在，密码从凭据文件里来。
    let second = manager(&dir);
    let saved = siphon_runtime::settings::load(&siphon_runtime::settings::path_in(dir.path()))
        .expect("应能读回设置");
    let credentials =
        siphon_runtime::credentials::load(&siphon_runtime::credentials::path_in(dir.path()));
    saved.apply(&second, true, &credentials);
    let restored = second.proxy_settings().expect("重启后应有代理");
    assert_eq!(
        restored.manual.as_ref().and_then(|p| p.url()).as_deref(),
        Some("socks5://alice:p%40ss%20word@127.0.0.1:7890")
    );

    // 切回直连：manual 被清掉，旁路保留。
    let outcome = face
        .set_config(&serde_json::json!({"proxy": {"mode": "off"}}))
        .expect("应接受直连");
    assert_eq!(outcome.config.proxy.mode, "off");
    let settings = first.proxy_settings().expect("路由器仍在");
    assert!(settings.manual.is_none());
    assert!(!settings.use_system);
    assert_eq!(settings.no_proxy, "corp.example.com");
}

#[test]
fn proxy_password_can_be_replaced_and_cleared() {
    let dir = TempDir::new().unwrap();
    let face = ControlFace::new(manager(&dir));

    face.set_config(&serde_json::json!({
        "proxy": {"mode": "manual", "type": "http", "host": "10.0.0.1", "port": 3128,
                  "username": "u", "password": "first"},
    }))
    .expect("首次写入");

    // 不带 password = 保持原值；只改端口不能把密码弄丢。
    let outcome = face
        .set_config(&serde_json::json!({"proxy": {"mode": "manual", "port": 8080}}))
        .expect("只改端口");
    assert!(outcome.config.proxy.secret_set);
    let settings = face.config().proxy;
    assert_eq!(settings.port, 8080);

    // 显式空串 = 清除。
    let outcome = face
        .set_config(&serde_json::json!({"proxy": {"password": ""}}))
        .expect("清除密码");
    assert!(!outcome.config.proxy.secret_set);
}

#[test]
fn proxy_shapes_are_validated() {
    let dir = TempDir::new().unwrap();
    let face = ControlFace::new(manager(&dir));

    let error = face
        .set_config(&serde_json::json!({"proxy": {"mode": "sometimes"}}))
        .unwrap_err();
    assert!(error.contains("proxy.mode"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"proxy": {"type": "ftp"}}))
        .unwrap_err();
    assert!(error.contains("proxy.type"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"proxy": {"mode": "manual", "host": "  ", "port": 8080}}))
        .unwrap_err();
    assert!(error.contains("手动代理"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"proxy": {"mode": "manual", "host": "h", "port": 0}}))
        .unwrap_err();
    assert!(error.contains("proxy.port"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"proxy": {"port": 70000}}))
        .unwrap_err();
    assert!(error.contains("proxy.port"), "{error}");

    let error = face
        .set_config(&serde_json::json!({"proxy": {"noProxy": 3}}))
        .unwrap_err();
    assert!(error.contains("noProxy"), "{error}");
}

#[test]
fn a_bad_proxy_block_does_not_leave_the_gateway_half_applied() {
    let dir = TempDir::new().unwrap();
    let manager = manager(&dir);
    let face = ControlFace::new(Arc::clone(&manager));

    // 网关 + S3 都合法，代理端口非法：整次请求应当什么也不改。
    let error = face
        .set_config(&serde_json::json!({
            "ipfsGateway": "https://gw.example",
            "s3": {"endpoint": "minio.example:9000", "region": "us-east-1",
                   "accessKey": "AK", "secretKey": "SK"},
            "proxy": {"mode": "manual", "host": "127.0.0.1", "port": 0},
        }))
        .unwrap_err();
    assert!(error.contains("proxy.port"), "{error}");

    let protocol = manager.protocol_settings();
    assert_eq!(protocol.ipfs_gateway, "https://ipfs.io", "网关不该先生效");
    assert!(protocol.s3.access_key.is_empty(), "S3 不该先生效");
    assert!(
        !siphon_runtime::settings::path_in(dir.path()).exists(),
        "失败的请求不该落 config.json"
    );
    assert!(
        !siphon_runtime::credentials::path_in(dir.path()).exists(),
        "失败的请求不该落凭据文件"
    );
}
