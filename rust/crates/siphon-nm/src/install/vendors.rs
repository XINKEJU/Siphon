//! 12 个浏览器的静态表：族、三平台落点、安装检测标记。
//!
//! 加一个浏览器只改这里；安装器本体（`../mod.rs`）不出现任何厂商名。
//! 顺序与 macOS `NativeMessagingHostInstaller` / Windows `NativeMessagingRegistrar`
//! 一致，便于三端对照。

use serde_json::Value;

use super::FIREFOX_EXTENSION_ID;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Family {
    Chromium,
    Firefox,
}

/// 一个 Siphon 可以接管的浏览器。字段刻意做成静态表，避免运行时读配置漂移。
#[derive(Debug)]
pub struct Vendor {
    pub id: &'static str,
    pub name: &'static str,
    pub family: Family,
    /// macOS 清单目录，相对 home。
    pub mac_folder: &'static str,
    /// Linux 清单目录；`$CONFIG` 前缀表示相对 XDG 配置根，`$HOME` 表示相对 home。
    pub linux_folder: &'static str,
    /// Windows HKCU 下的 `NativeMessagingHosts` 键（不含宿主名）。
    pub windows_keys: &'static [&'static str],
    pub mac_apps: &'static [&'static str],
    pub linux_binaries: &'static [&'static str],
    /// Windows 安装标记，支持 `%VAR%` 展开。
    pub windows_markers: &'static [&'static str],
}

// 表格构造器：9 个参数就是 9 列，拆成结构体字面量只会把一张 12 行的表
// 摊成上百行字段噪音，反而看不清厂商之间的差异。
#[allow(clippy::too_many_arguments)]
const fn vendor(
    id: &'static str,
    name: &'static str,
    family: Family,
    mac_folder: &'static str,
    linux_folder: &'static str,
    windows_keys: &'static [&'static str],
    mac_apps: &'static [&'static str],
    linux_binaries: &'static [&'static str],
    windows_markers: &'static [&'static str],
) -> Vendor {
    Vendor {
        id,
        name,
        family,
        mac_folder,
        linux_folder,
        windows_keys,
        mac_apps,
        linux_binaries,
        windows_markers,
    }
}

pub const VENDORS: [Vendor; 12] = [
    vendor(
        "chrome",
        "Google Chrome",
        Family::Chromium,
        "Library/Application Support/Google/Chrome/NativeMessagingHosts",
        "$CONFIG/google-chrome/NativeMessagingHosts",
        &[r"Software\Google\Chrome\NativeMessagingHosts"],
        &["Google Chrome"],
        &["google-chrome", "google-chrome-stable"],
        &[
            r"%LOCALAPPDATA%\Google\Chrome\User Data",
            r"%PROGRAMFILES%\Google\Chrome\Application\chrome.exe",
        ],
    ),
    vendor(
        "chrome-beta",
        "Google Chrome Beta",
        Family::Chromium,
        "Library/Application Support/Google/Chrome Beta/NativeMessagingHosts",
        "$CONFIG/google-chrome-beta/NativeMessagingHosts",
        &[r"Software\Google\Chrome Beta\NativeMessagingHosts"],
        &["Google Chrome Beta"],
        &["google-chrome-beta"],
        &[
            r"%LOCALAPPDATA%\Google\Chrome Beta\User Data",
            r"%PROGRAMFILES%\Google\Chrome Beta\Application\chrome.exe",
        ],
    ),
    vendor(
        "chrome-canary",
        "Google Chrome Canary",
        Family::Chromium,
        "Library/Application Support/Google/Chrome Canary/NativeMessagingHosts",
        "$CONFIG/google-chrome-unstable/NativeMessagingHosts",
        &[r"Software\Google\Chrome Canary\NativeMessagingHosts"],
        &["Google Chrome Canary"],
        &["google-chrome-unstable"],
        &[r"%LOCALAPPDATA%\Google\Chrome SxS\Application\chrome.exe"],
    ),
    vendor(
        "chromium",
        "Chromium",
        Family::Chromium,
        "Library/Application Support/Chromium/NativeMessagingHosts",
        "$CONFIG/chromium/NativeMessagingHosts",
        &[r"Software\Chromium\NativeMessagingHosts"],
        &["Chromium"],
        &["chromium", "chromium-browser"],
        &[r"%LOCALAPPDATA%\Chromium\User Data"],
    ),
    vendor(
        "edge",
        "Microsoft Edge",
        Family::Chromium,
        "Library/Application Support/Microsoft Edge/NativeMessagingHosts",
        "$CONFIG/microsoft-edge/NativeMessagingHosts",
        &[r"Software\Microsoft\Edge\NativeMessagingHosts"],
        &["Microsoft Edge"],
        &["microsoft-edge", "microsoft-edge-stable"],
        &[r"%LOCALAPPDATA%\Microsoft\Edge\User Data"],
    ),
    vendor(
        "brave",
        "Brave",
        Family::Chromium,
        "Library/Application Support/BraveSoftware/Brave-Browser/NativeMessagingHosts",
        "$CONFIG/BraveSoftware/Brave-Browser/NativeMessagingHosts",
        // Brave 历史上先查自有键，再回落到 Chrome 的键。
        &[
            r"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts",
            r"Software\Google\Chrome\NativeMessagingHosts",
        ],
        &["Brave Browser"],
        &["brave-browser", "brave"],
        &[r"%LOCALAPPDATA%\BraveSoftware\Brave-Browser\User Data"],
    ),
    vendor(
        "opera",
        "Opera",
        Family::Chromium,
        "Library/Application Support/com.operasoftware.Opera/NativeMessagingHosts",
        "$CONFIG/opera/NativeMessagingHosts",
        &[r"Software\Opera Software\NativeMessagingHosts"],
        &["Opera"],
        &["opera"],
        &[r"%APPDATA%\Opera Software\Opera Stable"],
    ),
    vendor(
        "vivaldi",
        "Vivaldi",
        Family::Chromium,
        "Library/Application Support/Vivaldi/NativeMessagingHosts",
        "$CONFIG/vivaldi/NativeMessagingHosts",
        &[r"Software\Vivaldi\NativeMessagingHosts"],
        &["Vivaldi"],
        &["vivaldi"],
        &[r"%LOCALAPPDATA%\Vivaldi\User Data"],
    ),
    vendor(
        "firefox",
        "Firefox",
        Family::Firefox,
        "Library/Application Support/Mozilla/NativeMessagingHosts",
        "$HOME/.mozilla/native-messaging-hosts",
        &[r"Software\Mozilla\NativeMessagingHosts"],
        &["Firefox"],
        &["firefox"],
        &[
            r"%APPDATA%\Mozilla\Firefox\Profiles",
            r"%PROGRAMFILES%\Mozilla Firefox\firefox.exe",
        ],
    ),
    vendor(
        "zen",
        "Zen",
        Family::Firefox,
        "Library/Application Support/zen/NativeMessagingHosts",
        "$HOME/.zen/native-messaging-hosts",
        // 分叉先查自有键，再回落到 Mozilla 的键。
        &[
            r"Software\Zen\NativeMessagingHosts",
            r"Software\Mozilla\NativeMessagingHosts",
        ],
        &["Zen"],
        &["zen-browser", "zen"],
        &[r"%APPDATA%\zen", r"%LOCALAPPDATA%\Zen"],
    ),
    vendor(
        "librewolf",
        "LibreWolf",
        Family::Firefox,
        "Library/Application Support/LibreWolf/NativeMessagingHosts",
        "$HOME/.librewolf/native-messaging-hosts",
        &[
            r"Software\LibreWolf\NativeMessagingHosts",
            r"Software\Mozilla\NativeMessagingHosts",
        ],
        &["LibreWolf"],
        &["librewolf"],
        &[r"%APPDATA%\librewolf"],
    ),
    vendor(
        "waterfox",
        "Waterfox",
        Family::Firefox,
        "Library/Application Support/Waterfox/NativeMessagingHosts",
        "$HOME/.waterfox/native-messaging-hosts",
        &[
            r"Software\Waterfox\NativeMessagingHosts",
            r"Software\Mozilla\NativeMessagingHosts",
        ],
        &["Waterfox"],
        &["waterfox"],
        &[r"%APPDATA%\Waterfox", r"%LOCALAPPDATA%\Waterfox"],
    ),
];
/// 选择要处理的浏览器。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum BrowserFilter {
    /// 全部受支持的浏览器，不论是否安装。
    All,
    /// 仅本机检测到安装的浏览器（启动自愈用）。
    Installed,
}

/// 清单里该族应有的允许列表：Chromium 要 origin，Gecko 要附加组件 ID。
pub fn expected_allowed(family: Family, chromium_id: &str) -> Vec<String> {
    match family {
        Family::Chromium => vec![format!("chrome-extension://{chromium_id}/")],
        Family::Firefox => vec![FIREFOX_EXTENSION_ID.to_owned()],
    }
}

/// 从清单 JSON 里取允许列表（origins 或 extensions），用于状态判定。
pub fn allowed_list(json: &Value) -> Vec<String> {
    for key in ["allowed_origins", "allowed_extensions"] {
        if let Some(list) = json.get(key).and_then(Value::as_array) {
            return list
                .iter()
                .filter_map(Value::as_str)
                .map(str::to_owned)
                .collect();
        }
    }
    Vec::new()
}
