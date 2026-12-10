//! Native Messaging 宿主清单安装器。
//!
//! 三端行为对齐既有实现：
//! - macOS：每个浏览器一个 `~/Library/Application Support/<厂商>/NativeMessagingHosts/
//!   com.xinkeju.siphon.json`（`NativeMessagingHostInstaller+Manifest.swift`）。
//! - Linux：Chromium 系读 `$XDG_CONFIG_HOME/<厂商>/NativeMessagingHosts`，
//!   Gecko 系读 `~/.mozilla/native-messaging-hosts` 一类目录。
//! - Windows：浏览器不读目录，而是读
//!   `HKCU\Software\<厂商>\NativeMessagingHosts\com.xinkeju.siphon` 的默认值；
//!   清单本体落在支持目录，`path` 必须是绝对路径（Firefox 拒绝相对路径）。
//!
//! # 为什么清单要分两族
//!
//! Chromium 只认 `allowed_origins`（`chrome-extension://<32 位 a-p>/`），Firefox 只认
//! `allowed_extensions`（附加组件 ID），且**拒绝**只有 origins 的清单。同一台机器上
//! 两族必须拿到内容不同的文件，因此 Windows 侧写两份（`.json` 与 `.firefox.json`），
//! macOS/Linux 侧因为目录本身就按厂商分开，可以同名不同内容。
//!
//! # 与既有安装器共存
//!
//! 宿主名被扩展硬编码为 `com.xinkeju.siphon`，Rust 网关无法换名（换了扩展就拨不通）。
//! 因此在同一台机器上同时安装 Swift/Windows 版与 Rust 版时，两边写的是**同一批清单
//! 文件与同一批注册表键**，后写者覆盖 `path`。这是预期行为：一个宿主名只能指向一个
//! 网关可执行文件。`status` 会打印清单当前指向的网关，便于判断归属。
//!
//! # 幂等
//!
//! 浏览器会缓存清单，无谓改写会让扩展连接闪断。`install` 在内容（`path` 与允许列表）
//! 与目标一致时**不落盘**，只报告 `changed = false`。
//!
//! # 模块划分
//!
//! - `vendors.rs`：12 个浏览器的静态表（族、三平台落点、安装标记）与允许列表规则。
//!   加浏览器只改这里。
//! - `platform.rs`：`Flavor`（目标布局）、`Registry`（注册表写入，内存 + `reg.exe`）、
//!   `Detect`（安装检测上下文）。三者可注入，三套布局都能在任意宿主上测。
//! - 本文件：`Installer` 的安装 / 卸载 / 状态流程、清单 JSON、网关路径解析。

use std::collections::BTreeSet;
use std::env;
use std::fmt;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use serde_json::{Map, Value, json};

/// 扩展硬编码的宿主名，三端必须一致。
pub const HOST_NAME: &str = "com.xinkeju.siphon";
/// 由扩展 `manifest.json` 的 `key` 钉死的 Chromium 扩展 ID。
pub const CHROMIUM_EXTENSION_ID: &str = "miekohmodiedgbojhghdcjpoejfgjonl";
/// Firefox 系 `browser_specific_settings.gecko.id`。
pub const FIREFOX_EXTENSION_ID: &str = "siphon-connector@inkeju.com";
/// 清单里的描述，与 Swift / C# 版保持一致。
pub const MANIFEST_DESCRIPTION: &str = "Siphon native messaging gateway";
/// 覆盖网关路径（测试与手工安装用）。
pub const GATEWAY_ENV: &str = "SIPHON_NM_GATEWAY";
/// 覆盖 home 目录（与 Swift 版 `SIPHON_HOME` 同名，便于共用测试脚本）。
pub const HOME_ENV: &str = "SIPHON_HOME";

mod platform;
mod vendors;

pub use platform::{Detect, Flavor, InMemoryRegistry, RegExeRegistry, Registry};
pub use vendors::{BrowserFilter, Family, VENDORS, Vendor, allowed_list, expected_allowed};

#[derive(Debug)]
pub struct InstallError(pub String);

impl fmt::Display for InstallError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for InstallError {}

impl From<io::Error> for InstallError {
    fn from(error: io::Error) -> Self {
        Self(error.to_string())
    }
}

impl From<serde_json::Error> for InstallError {
    fn from(error: serde_json::Error) -> Self {
        Self(error.to_string())
    }
}

pub struct Registration {
    pub browser: &'static str,
    pub manifest: PathBuf,
    pub registry_keys: Vec<String>,
    /// 本次是否真的改写了清单或注册表。
    pub changed: bool,
}

/// 清单当前状态，用于 `status` 与诊断输出。
#[derive(Clone, Debug)]
pub struct StatusEntry {
    pub browser: &'static str,
    pub manifest: PathBuf,
    /// 清单里的允许列表（origins 或 extensions），已合并成一行。
    pub allowed: String,
    /// 清单当前指向的网关；读不到为 `None`。
    pub gateway: Option<String>,
    /// 指向本安装器的网关且允许列表正确。
    pub current: bool,
}

pub struct Installer {
    detect: Detect,
    gateway: PathBuf,
    support_dir: PathBuf,
    flavor: Flavor,
    registry: Box<dyn Registry>,
}

impl Installer {
    pub fn new(
        detect: Detect,
        gateway: impl Into<PathBuf>,
        support_dir: impl Into<PathBuf>,
        flavor: Flavor,
        registry: Box<dyn Registry>,
    ) -> Self {
        Self {
            detect,
            gateway: gateway.into(),
            support_dir: support_dir.into(),
            flavor,
            registry,
        }
    }

    /// 生产环境构造：网关取 `resolve_gateway`，支持目录复用令牌目录的约定。
    pub fn from_env(explicit_gateway: Option<PathBuf>) -> Result<Self, InstallError> {
        Ok(Self::build(resolve_gateway(explicit_gateway)?))
    }

    /// 只读场景（`status`）：网关不存在也允许，路径仅用于和清单里的 `path` 比较。
    pub fn from_env_without_check(explicit_gateway: Option<PathBuf>) -> Result<Self, InstallError> {
        let gateway = match explicit_gateway {
            Some(path) => path,
            None => match env::var_os(GATEWAY_ENV).filter(|s| !s.is_empty()) {
                Some(path) => PathBuf::from(path),
                None => default_gateway_path()?,
            },
        };
        Ok(Self::build(gateway))
    }

    fn build(gateway: PathBuf) -> Self {
        let flavor = Flavor::current();
        let registry: Box<dyn Registry> = if flavor == Flavor::Windows {
            Box::new(RegExeRegistry)
        } else {
            Box::new(InMemoryRegistry::default())
        };
        Self::new(
            Detect::from_env(),
            gateway,
            crate::token::default_support_dir(),
            flavor,
            registry,
        )
    }

    pub fn gateway(&self) -> &Path {
        &self.gateway
    }

    pub fn flavor(&self) -> Flavor {
        self.flavor
    }

    /// 清单路径：Windows 两族共用支持目录但文件名不同，其余平台按厂商目录分开。
    pub fn manifest_path(&self, vendor: &Vendor) -> PathBuf {
        match self.flavor {
            Flavor::Windows => {
                let name = match vendor.family {
                    Family::Chromium => format!("{HOST_NAME}.json"),
                    Family::Firefox => format!("{HOST_NAME}.firefox.json"),
                };
                self.support_dir.join("NativeMessagingHosts").join(name)
            }
            Flavor::MacOs => self.detect.home.join(vendor.mac_folder).join(host_file()),
            Flavor::Linux => {
                let folder = if let Some(rest) = vendor.linux_folder.strip_prefix("$CONFIG/") {
                    self.detect.config_root.join(rest)
                } else if let Some(rest) = vendor.linux_folder.strip_prefix("$HOME/") {
                    self.detect.home.join(rest)
                } else {
                    self.detect.home.join(vendor.linux_folder)
                };
                folder.join(host_file())
            }
        }
    }

    /// 本机是否检测到该浏览器。
    pub fn is_installed(&self, vendor: &Vendor) -> bool {
        match self.flavor {
            Flavor::MacOs => vendor.mac_apps.iter().any(|app| {
                self.detect
                    .home
                    .join("Applications")
                    .join(format!("{app}.app"))
                    .exists()
                    || Path::new("/Applications")
                        .join(format!("{app}.app"))
                        .exists()
            }),
            Flavor::Linux => {
                vendor.linux_binaries.iter().any(|bin| {
                    self.detect
                        .path_dirs
                        .iter()
                        .any(|dir| dir.join(bin).is_file())
                }) || self
                    .manifest_path(vendor)
                    .parent()
                    .is_some_and(Path::exists)
            }
            Flavor::Windows => vendor
                .windows_markers
                .iter()
                .any(|marker| self.detect.marker_exists(marker)),
        }
    }

    /// 写入清单（幂等）。`filter = Installed` 即启动自愈路径。
    pub fn install(
        &self,
        filter: BrowserFilter,
        chromium_id: &str,
    ) -> Result<Vec<Registration>, InstallError> {
        if !is_valid_chromium_id(chromium_id) {
            return Err(InstallError(format!(
                "扩展 ID 格式无效：Chromium 应为 32 位 a-p 字母，收到 {chromium_id}"
            )));
        }
        let mut written = Vec::new();
        let mut registry_keys: BTreeSet<String> = BTreeSet::new();
        for vendor in &VENDORS {
            if filter == BrowserFilter::Installed && !self.is_installed(vendor) {
                continue;
            }
            let path = self.manifest_path(vendor);
            let payload = manifest_value(vendor.family, &self.gateway, chromium_id);
            let mut changed = false;
            if !manifest_is_current(&path, &payload) {
                let data = serde_json::to_vec_pretty(&payload)?;
                write_atomic(&path, &data)?;
                changed = true;
            }
            let mut keys = Vec::new();
            if self.flavor == Flavor::Windows {
                for key in vendor.windows_keys {
                    let key = (*key).to_owned();
                    // Firefox 与它的分叉共写 Mozilla 键，只写一次。
                    if registry_keys.insert(key.clone()) {
                        // 注册表已经是这条路径时不算改动，否则每次启动都重写。
                        if self.registry.get(&key)?.as_deref() != Some(path.as_path()) {
                            self.registry.set(&key, &path)?;
                            changed = true;
                        }
                    }
                    keys.push(key);
                }
            }
            written.push(Registration {
                browser: vendor.name,
                manifest: path,
                registry_keys: keys,
                changed,
            });
        }
        Ok(written)
    }

    /// 删除所有受支持浏览器的清单与注册表键。
    pub fn uninstall(&self) -> Result<Vec<PathBuf>, InstallError> {
        let mut removed = Vec::new();
        let mut seen: BTreeSet<PathBuf> = BTreeSet::new();
        for vendor in &VENDORS {
            let path = self.manifest_path(vendor);
            if seen.insert(path.clone()) && path.is_file() {
                fs::remove_file(&path)?;
                removed.push(path);
            }
            if self.flavor == Flavor::Windows {
                for key in vendor.windows_keys {
                    self.registry.clear(key)?;
                }
            }
        }
        Ok(removed)
    }

    /// 读取所有存在的清单，并标注是否指向本网关。
    pub fn status(&self, chromium_id: &str) -> Vec<StatusEntry> {
        let expected: Vec<String> = VENDORS
            .iter()
            .map(|v| expected_allowed(v.family, chromium_id).join(", "))
            .collect();
        VENDORS
            .iter()
            .zip(expected)
            .filter_map(|(vendor, expected)| {
                let path = self.manifest_path(vendor);
                let data = fs::read(&path).ok()?;
                let json: Value = serde_json::from_slice(&data).ok()?;
                let allowed = allowed_list(&json).join(", ");
                let gateway = json.get("path").and_then(Value::as_str).map(str::to_owned);
                let current = gateway.as_deref() == Some(&*self.gateway.to_string_lossy())
                    && allowed == expected;
                Some(StatusEntry {
                    browser: vendor.name,
                    manifest: path,
                    allowed,
                    gateway,
                    current,
                })
            })
            .collect()
    }
}

fn host_file() -> String {
    format!("{HOST_NAME}.json")
}

/// 构造清单对象。键按字母序序列化（serde_json 的 Map 是 BTreeMap），输出确定。
pub fn manifest_value(family: Family, gateway: &Path, chromium_id: &str) -> Value {
    let mut map = Map::new();
    map.insert("name".to_owned(), json!(HOST_NAME));
    map.insert("description".to_owned(), json!(MANIFEST_DESCRIPTION));
    map.insert("path".to_owned(), json!(gateway.to_string_lossy()));
    map.insert("type".to_owned(), json!("stdio"));
    match family {
        Family::Chromium => {
            map.insert(
                "allowed_origins".to_owned(),
                json!([format!("chrome-extension://{chromium_id}/")]),
            );
        }
        Family::Firefox => {
            map.insert(
                "allowed_extensions".to_owned(),
                json!([FIREFOX_EXTENSION_ID]),
            );
        }
    }
    Value::Object(map)
}

/// 允许列表与 `path` 都一致才算当前，避免无谓改写。
fn manifest_is_current(path: &Path, payload: &Value) -> bool {
    let Ok(data) = fs::read(path) else {
        return false;
    };
    let Ok(json) = serde_json::from_slice::<Value>(&data) else {
        return false;
    };
    let wanted_path = payload.get("path").and_then(Value::as_str);
    if json.get("path").and_then(Value::as_str) != wanted_path {
        return false;
    }
    let wanted = payload
        .get("allowed_origins")
        .or_else(|| payload.get("allowed_extensions"));
    let actual = json
        .get("allowed_origins")
        .or_else(|| json.get("allowed_extensions"));
    wanted == actual
}

/// 先写临时文件再改名：浏览器读到半截清单会认为宿主损坏。
fn write_atomic(path: &Path, data: &[u8]) -> io::Result<()> {
    if let Some(dir) = path.parent() {
        fs::create_dir_all(dir)?;
    }
    let tmp = path.with_extension("json.tmp");
    fs::write(&tmp, data)?;
    fs::rename(&tmp, path)
}

/// Chromium 扩展 ID：32 位 a-p 字母。
pub fn is_valid_chromium_id(id: &str) -> bool {
    id.len() == 32 && id.bytes().all(|b| (b'a'..=b'p').contains(&b))
}

/// 解析网关可执行文件：显式参数 → 环境变量 → 与安装器同目录的 `siphon-nm`。
pub fn resolve_gateway(explicit: Option<PathBuf>) -> Result<PathBuf, InstallError> {
    if let Some(path) = explicit {
        return ensure_executable(path);
    }
    if let Some(path) = env::var_os(GATEWAY_ENV).filter(|s| !s.is_empty()) {
        return ensure_executable(PathBuf::from(path));
    }
    ensure_executable(default_gateway_path()?)
}

/// 与安装器同目录的 `siphon-nm`（Windows 带 `.exe`），不校验存在性。
fn default_gateway_path() -> Result<PathBuf, InstallError> {
    let exe = env::current_exe().map_err(|e| InstallError(e.to_string()))?;
    Ok(exe.with_file_name(format!("siphon-nm{}", env::consts::EXE_SUFFIX)))
}

fn ensure_executable(path: PathBuf) -> Result<PathBuf, InstallError> {
    if !path.is_file() {
        return Err(InstallError(format!(
            "未找到网关可执行文件：{}（请先 cargo build，或用 --gateway 指定）",
            path.display()
        )));
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mode = fs::metadata(&path)?.permissions().mode();
        if mode & 0o111 == 0 {
            return Err(InstallError(format!("网关不可执行：{}", path.display())));
        }
    }
    Ok(path)
}
