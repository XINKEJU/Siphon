//! 宿主清单安装器测试：三端布局、族区分清单、幂等、注册表去重与卸载。
//!
//! 全部在临时目录里跑，绝不写真实 `~/Library` 或注册表。

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::Arc;

use serde_json::Value;
use siphon_nm::install::{
    BrowserFilter, CHROMIUM_EXTENSION_ID, Detect, FIREFOX_EXTENSION_ID, Family, Flavor, HOST_NAME,
    InMemoryRegistry, Installer, VENDORS, expected_allowed, is_valid_chromium_id, manifest_value,
};
use tempfile::tempdir;

const GATEWAY: &str = "/opt/siphon/siphon-nm";

fn installer(
    detect: Detect,
    gateway: &str,
    support: impl Into<PathBuf>,
    flavor: Flavor,
    registry: Arc<InMemoryRegistry>,
) -> Installer {
    Installer::new(detect, gateway, support, flavor, Box::new(registry))
}

fn read_json(path: &Path) -> Value {
    let data = fs::read(path).unwrap_or_else(|e| panic!("读不到 {}: {e}", path.display()));
    serde_json::from_slice(&data).expect("清单必须是 JSON")
}

#[test]
fn chromium_and_firefox_manifests_carry_different_allow_lists() {
    let gateway = Path::new(GATEWAY);
    let chromium = manifest_value(Family::Chromium, gateway, CHROMIUM_EXTENSION_ID);
    let firefox = manifest_value(Family::Firefox, gateway, CHROMIUM_EXTENSION_ID);

    assert_eq!(chromium["name"], HOST_NAME);
    assert_eq!(chromium["type"], "stdio");
    assert_eq!(chromium["path"], GATEWAY);
    assert_eq!(
        chromium["allowed_origins"][0],
        format!("chrome-extension://{CHROMIUM_EXTENSION_ID}/")
    );
    assert!(chromium.get("allowed_extensions").is_none());

    // Firefox 拒绝只有 origins 的清单，因此绝不能带 allowed_origins。
    assert_eq!(firefox["allowed_extensions"][0], FIREFOX_EXTENSION_ID);
    assert!(firefox.get("allowed_origins").is_none());

    assert_eq!(
        expected_allowed(Family::Chromium, CHROMIUM_EXTENSION_ID),
        vec![format!("chrome-extension://{CHROMIUM_EXTENSION_ID}/")]
    );
    assert_eq!(
        expected_allowed(Family::Firefox, CHROMIUM_EXTENSION_ID),
        vec![FIREFOX_EXTENSION_ID.to_owned()]
    );
}

#[test]
fn macos_layout_matches_swift_installer() {
    let dir = tempdir().unwrap();
    let support = dir.path().join("support");
    let registry = Arc::new(InMemoryRegistry::default());
    let inst = installer(
        Detect::synthetic(dir.path()),
        GATEWAY,
        &support,
        Flavor::MacOs,
        Arc::clone(&registry),
    );

    let written = inst
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert_eq!(written.len(), VENDORS.len());

    for (vendor, row) in VENDORS.iter().zip(&written) {
        let expected = dir
            .path()
            .join(vendor.mac_folder)
            .join(format!("{HOST_NAME}.json"));
        assert_eq!(
            row.manifest, expected,
            "{} 目录不合 macOS 约定",
            vendor.name
        );
        let json = read_json(&expected);
        assert_eq!(json["path"], GATEWAY);
        match vendor.family {
            Family::Chromium => assert!(json["allowed_origins"].is_array()),
            Family::Firefox => assert!(json["allowed_extensions"].is_array()),
        }
    }
    // macOS 不写注册表。
    assert!(registry.keys().is_empty());
    // 原子写不留下临时文件。
    assert!(!support.exists() || fs::read_dir(&support).unwrap().next().is_none());
}

#[test]
fn second_install_is_a_no_op() {
    let dir = tempdir().unwrap();
    let registry = Arc::new(InMemoryRegistry::default());
    let inst = installer(
        Detect::synthetic(dir.path()),
        GATEWAY,
        dir.path().join("support"),
        Flavor::MacOs,
        registry,
    );
    let first = inst
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert!(first.iter().all(|r| r.changed));

    let second = inst
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert!(
        second.iter().all(|r| !r.changed),
        "内容一致时不应改写清单（浏览器会缓存，改写会让连接闪断）"
    );
}

#[test]
fn changed_gateway_rewrites_every_manifest() {
    let dir = tempdir().unwrap();
    let registry = Arc::new(InMemoryRegistry::default());
    let first = installer(
        Detect::synthetic(dir.path()),
        "/opt/a/siphon-nm",
        dir.path().join("support"),
        Flavor::MacOs,
        Arc::clone(&registry),
    );
    first
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();

    let second = installer(
        Detect::synthetic(dir.path()),
        "/Applications/Siphon.app/Contents/Resources/siphon-nm",
        dir.path().join("support"),
        Flavor::MacOs,
        registry,
    );
    let rows = second
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert!(rows.iter().all(|r| r.changed));
    let chrome = dir
        .path()
        .join("Library/Application Support/Google/Chrome/NativeMessagingHosts")
        .join(format!("{HOST_NAME}.json"));
    assert_eq!(
        read_json(&chrome)["path"],
        "/Applications/Siphon.app/Contents/Resources/siphon-nm"
    );
}

#[test]
fn linux_layout_follows_xdg_config_and_home() {
    let dir = tempdir().unwrap();
    let detect = Detect::synthetic(dir.path());
    let inst = installer(
        detect,
        GATEWAY,
        dir.path().join("support"),
        Flavor::Linux,
        Arc::new(InMemoryRegistry::default()),
    );

    let chrome = VENDORS.iter().find(|v| v.id == "chrome").unwrap();
    assert_eq!(
        inst.manifest_path(chrome),
        dir.path()
            .join(".config/google-chrome/NativeMessagingHosts")
            .join(format!("{HOST_NAME}.json"))
    );

    // Gecko 系落在 home 下，不走 XDG 配置根。
    let firefox = VENDORS.iter().find(|v| v.id == "firefox").unwrap();
    assert_eq!(
        inst.manifest_path(firefox),
        dir.path()
            .join(".mozilla/native-messaging-hosts")
            .join(format!("{HOST_NAME}.json"))
    );
}

#[test]
fn linux_installed_filter_uses_path_binaries() {
    let dir = tempdir().unwrap();
    let bin_dir = dir.path().join("bin");
    fs::create_dir_all(&bin_dir).unwrap();
    fs::write(bin_dir.join("firefox"), "#!/bin/sh\n").unwrap();

    let detect = Detect::synthetic(dir.path()).with_path_dirs(&[&bin_dir]);
    let inst = installer(
        detect,
        GATEWAY,
        dir.path().join("support"),
        Flavor::Linux,
        Arc::new(InMemoryRegistry::default()),
    );
    let rows = inst
        .install(BrowserFilter::Installed, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert_eq!(rows.len(), 1, "只应给 PATH 里存在的 firefox 写清单");
    assert_eq!(rows[0].browser, "Firefox");
}

#[test]
fn windows_layout_writes_two_manifests_and_dedupes_registry_keys() {
    let dir = tempdir().unwrap();
    let support = dir.path().join("support");
    let registry = Arc::new(InMemoryRegistry::default());
    let detect = Detect::synthetic(dir.path()).with_env(&[
        ("LOCALAPPDATA", dir.path().to_str().unwrap()),
        ("APPDATA", dir.path().to_str().unwrap()),
    ]);
    let inst = installer(
        detect,
        GATEWAY,
        &support,
        Flavor::Windows,
        Arc::clone(&registry),
    );

    let rows = inst
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert_eq!(rows.len(), VENDORS.len());

    let chromium_manifest = support
        .join("NativeMessagingHosts")
        .join(format!("{HOST_NAME}.json"));
    let firefox_manifest = support
        .join("NativeMessagingHosts")
        .join(format!("{HOST_NAME}.firefox.json"));
    assert!(read_json(&chromium_manifest)["allowed_origins"].is_array());
    assert!(read_json(&firefox_manifest)["allowed_extensions"].is_array());

    // Firefox / Zen / LibreWolf / Waterfox 共写 Mozilla 键，只能出现一次。
    let keys = registry.keys();
    let unique = keys.iter().collect::<BTreeSet<_>>();
    assert_eq!(keys.len(), unique.len(), "注册表键不得重复写入");
    let mozilla = r"Software\Mozilla\NativeMessagingHosts";
    assert_eq!(keys.iter().filter(|k| *k == mozilla).count(), 1);
    assert_eq!(
        registry.get(mozilla).unwrap(),
        firefox_manifest,
        "Mozilla 键必须指向 Gecko 清单"
    );
    assert_eq!(
        registry
            .get(r"Software\Google\Chrome\NativeMessagingHosts")
            .unwrap(),
        chromium_manifest
    );

    // 注册表已就位后，重复安装不产生改动。
    let again = inst
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert!(again.iter().all(|r| !r.changed));
}

#[test]
fn windows_installed_filter_honours_env_markers() {
    let dir = tempdir().unwrap();
    let local = dir.path().join("local");
    fs::create_dir_all(local.join("Google/Chrome/User Data")).unwrap();

    let detect =
        Detect::synthetic(dir.path()).with_env(&[("LOCALAPPDATA", local.to_str().unwrap())]);
    let inst = installer(
        detect,
        GATEWAY,
        dir.path().join("support"),
        Flavor::Windows,
        Arc::new(InMemoryRegistry::default()),
    );
    let rows = inst
        .install(BrowserFilter::Installed, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0].browser, "Google Chrome");
}

#[test]
fn uninstall_removes_every_written_file_and_key() {
    let dir = tempdir().unwrap();
    let support = dir.path().join("support");
    let registry = Arc::new(InMemoryRegistry::default());
    let inst = installer(
        Detect::synthetic(dir.path()),
        GATEWAY,
        &support,
        Flavor::Windows,
        Arc::clone(&registry),
    );
    let rows = inst
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    for row in &rows {
        assert!(row.manifest.is_file());
    }

    let removed = inst.uninstall().unwrap();
    // 两族共用同一目录下两个文件，去重后各删一次。
    assert_eq!(removed.len(), 2, "应删除 chromium 与 firefox 两份清单");
    for row in &rows {
        assert!(!row.manifest.exists());
    }
    assert!(registry.keys().is_empty(), "卸载必须清掉注册表键");
}

#[test]
fn status_flags_manifests_pointing_at_another_gateway() {
    let dir = tempdir().unwrap();
    let registry = Arc::new(InMemoryRegistry::default());
    let current = installer(
        Detect::synthetic(dir.path()),
        "/opt/new/siphon-nm",
        dir.path().join("support"),
        Flavor::MacOs,
        Arc::clone(&registry),
    );
    let stale = installer(
        Detect::synthetic(dir.path()),
        "/opt/old/siphon-nm",
        dir.path().join("support"),
        Flavor::MacOs,
        registry,
    );
    stale
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();

    let entries = current.status(CHROMIUM_EXTENSION_ID);
    assert_eq!(entries.len(), VENDORS.len());
    assert!(entries.iter().all(|e| !e.current), "旧网关必须被判为过期");
    assert_eq!(entries[0].gateway.as_deref(), Some("/opt/old/siphon-nm"));

    current
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    let entries = current.status(CHROMIUM_EXTENSION_ID);
    assert!(entries.iter().all(|e| e.current));
    assert_eq!(
        entries[0].allowed,
        format!("chrome-extension://{CHROMIUM_EXTENSION_ID}/")
    );
}

#[test]
fn status_ignores_manifests_with_a_tampered_allow_list() {
    let dir = tempdir().unwrap();
    let inst = installer(
        Detect::synthetic(dir.path()),
        GATEWAY,
        dir.path().join("support"),
        Flavor::MacOs,
        Arc::new(InMemoryRegistry::default()),
    );
    inst.install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();

    let chrome = inst.manifest_path(&VENDORS[0]);
    let mut json = read_json(&chrome);
    json["allowed_origins"] =
        serde_json::json!(["chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/"]);
    fs::write(&chrome, serde_json::to_vec_pretty(&json).unwrap()).unwrap();

    let entries = inst.status(CHROMIUM_EXTENSION_ID);
    assert!(!entries[0].current, "白名单被改过的清单不能算当前");

    // 再跑一次安装应当修复它。
    let rows = inst
        .install(BrowserFilter::All, CHROMIUM_EXTENSION_ID)
        .unwrap();
    assert!(rows[0].changed);
    assert_eq!(
        read_json(&chrome)["allowed_origins"][0],
        format!("chrome-extension://{CHROMIUM_EXTENSION_ID}/")
    );
}

#[test]
fn extension_id_validation_matches_macos_rules() {
    assert!(is_valid_chromium_id(CHROMIUM_EXTENSION_ID));
    assert!(!is_valid_chromium_id("miekohmodiedgbojhghdcjpoejfgjon")); // 31 位
    assert!(!is_valid_chromium_id("miekohmodiedgbojhghdcjpoejfgjonlq")); // 33 位
    assert!(!is_valid_chromium_id("miekohmodiedgbojhghdcjpoejfgjonz")); // z 越界
    assert!(!is_valid_chromium_id("MIEKOHMODIEDGBOJHGHHDCJPOEJFGJONL")); // 大写
    let dir = tempdir().unwrap();
    let inst = installer(
        Detect::synthetic(dir.path()),
        GATEWAY,
        dir.path().join("support"),
        Flavor::MacOs,
        Arc::new(InMemoryRegistry::default()),
    );
    assert!(inst.install(BrowserFilter::All, "not-an-id").is_err());
}

/// 真的启动 `siphon-nm-install`：`SIPHON_HOME` 指到临时目录，断言落盘结果。
///
/// **不断言具体路径**：三端布局不同（macOS `~/Library/Application Support/…`、
/// Linux `$XDG_CONFIG_HOME/…`、Windows 支持目录 + 注册表），写死 macOS 路径会让
/// 这条用例在 Linux 上必然失败 —— 它本来测的是「装 → 看 → 卸」这条链路，
/// 不是布局本身（布局由上面几条注入式用例覆盖）。
///
/// Windows 上跳过：安装器会写**真实**的 HKCU 注册表，测试不该有那种副作用。
#[cfg(not(target_os = "windows"))]
#[test]
fn cli_install_and_status_round_trip() {
    let dir = tempdir().unwrap();
    let exe = env!("CARGO_BIN_EXE_siphon-nm-install");
    let gateway = PathBuf::from(env!("CARGO_BIN_EXE_siphon-nm"));

    let out = Command::new(exe)
        .args(["install", "--all", "--gateway", gateway.to_str().unwrap()])
        .env("SIPHON_HOME", dir.path())
        .output()
        .expect("启动安装器失败");
    assert!(
        out.status.success(),
        "install 失败：{}",
        String::from_utf8_lossy(&out.stderr)
    );
    let stdout = String::from_utf8_lossy(&out.stdout);
    assert!(stdout.contains(HOST_NAME), "输出应包含宿主名：{stdout}");

    let manifests = manifests_under(dir.path());
    assert!(!manifests.is_empty(), "安装后应至少写出一份清单");
    let chromium = manifests
        .iter()
        .find(|path| {
            path.file_name()
                .is_some_and(|n| n == std::ffi::OsStr::new(&format!("{HOST_NAME}.json")))
        })
        .unwrap_or_else(|| panic!("应有一份 Chromium 清单，实得 {manifests:?}"));
    let value = read_json(chromium);
    assert_eq!(value["name"], HOST_NAME);
    assert_eq!(value["path"], gateway.to_string_lossy().as_ref());

    let out = Command::new(exe)
        .arg("status")
        .arg("--json")
        .env("SIPHON_HOME", dir.path())
        .output()
        .expect("启动 status 失败");
    assert!(out.status.success());
    let json: Value = serde_json::from_slice(&out.stdout).expect("status --json 必须是 JSON");
    assert_eq!(json["entries"].as_array().unwrap().len(), VENDORS.len());

    let out = Command::new(exe)
        .arg("uninstall")
        .env("SIPHON_HOME", dir.path())
        .output()
        .expect("启动卸载失败");
    assert!(out.status.success());
    assert!(
        manifests_under(dir.path()).is_empty(),
        "卸载后清单必须全部消失"
    );
}

/// 递归找出临时目录下的所有 `.json` 清单（不假设布局）。
#[cfg(not(target_os = "windows"))]
fn manifests_under(root: &Path) -> Vec<PathBuf> {
    let mut found = Vec::new();
    let mut stack = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                stack.push(path);
            } else if path.extension().is_some_and(|ext| ext == "json") {
                found.push(path);
            }
        }
    }
    found.sort();
    found
}
