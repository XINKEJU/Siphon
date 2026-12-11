//! 浏览器接管规则与扩展连接记录。
//!
//! 移植自 `macos/Sources/Siphon/BrowserExtension/BrowserCaptureRules.swift`。
//! 扩展通过 `hello` / `rules` 取这份应答后在本地决定是否接管；应用侧仍会对
//! 每次交接再校验一遍。默认值只保留这一份，设置界面、REST 应答与扩展才不会
//! 各说各话。
//!
//! 与 Swift 版的差异：设置存放在数据目录的 `capture-rules.json`，而不是
//! `UserDefaults` —— Rust 版与 Swift 版共存时必须隔离偏好域。

use std::collections::BTreeMap;
use std::path::Path;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use crate::civil::civil_from_days;

/// 接管规则文件（位于数据目录）。
pub const RULES_FILE: &str = "capture-rules.json";
/// 扩展连接记录文件（位于数据目录）。
pub const SEEN_FILE: &str = "extension-seen.json";

/// 常见文件类型，与 macOS 版发货列表一致；大写、空格分隔是扩展解析的线上格式。
pub const DEFAULT_TYPES: &str = "ZIP RAR 7Z TAR GZ BZ2 XZ TGZ TBZ2 LZ LZMA PDF DOC DOCX XLS XLSX PPT PPTX ODT ODS ODP RTF EPUB MOBI AZW AZW3 DJVU EXE MSI DMG PKG DEB RPM APK IPA APPIMAGE ISO IMG VMDK VDI VHD MP3 M4A AAC FLAC OGG WAV WMA OPUS AIFF APE MP4 M4V MKV WEBM AVI MOV FLV WMV MPG MPEG 3GP 3G2 TS M2TS VOB OGV TORRENT GGUF SAFETENSORS ONNX GLB STL OBJ FBX";

/// 扩展上报的浏览器名。
pub const BROWSER_NAMES: [&str; 8] = [
    "Google Chrome",
    "Microsoft Edge",
    "Brave",
    "Opera",
    "Vivaldi",
    "Chromium",
    "Firefox",
    "Safari",
];

/// 浏览器接管设置。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CaptureRules {
    /// 大写、空格分隔的扩展名列表。
    #[serde(default = "default_types")]
    pub types: String,
    /// 不接管的站点（换行/逗号分隔，扩展自己解析）。
    #[serde(default)]
    pub excluded_sites: String,
    /// 不接管的地址。
    #[serde(default)]
    pub excluded_addresses: Vec<String>,
    /// 是否接管浏览器本来就能打开的类型（PDF、MP3）。
    #[serde(default = "default_true")]
    pub opened: bool,
    /// 小于该体积（KB）的文件留给浏览器；0 表示不限。
    #[serde(default)]
    pub min_kb: i64,
    /// 是否接管种子。
    #[serde(default = "default_true")]
    pub torrents: bool,
    /// 允许接管的浏览器；缺省表示全部。
    #[serde(default = "default_browsers")]
    pub browsers: Vec<String>,
    /// 视频浮钮缩放（0.7–1.6）。
    #[serde(default = "default_panel_size")]
    pub panel_size: f64,
    /// 是否在视频上注入浮钮。
    #[serde(default = "default_true")]
    pub video_lookup: bool,
    /// 总开关（对应设置里的「浏览器接管」）。
    #[serde(default = "default_true")]
    pub enabled: bool,
}

fn default_types() -> String {
    DEFAULT_TYPES.to_string()
}

fn default_true() -> bool {
    true
}

fn default_browsers() -> Vec<String> {
    BROWSER_NAMES.iter().map(|name| name.to_string()).collect()
}

fn default_panel_size() -> f64 {
    1.0
}

impl Default for CaptureRules {
    fn default() -> Self {
        Self {
            types: default_types(),
            excluded_sites: String::new(),
            excluded_addresses: Vec::new(),
            opened: true,
            min_kb: 0,
            torrents: true,
            browsers: default_browsers(),
            panel_size: 1.0,
            video_lookup: true,
            enabled: true,
        }
    }
}

impl CaptureRules {
    /// 从数据目录读取；文件缺失或损坏时回默认值。
    pub fn load(dir: &Path) -> Self {
        std::fs::read_to_string(dir.join(RULES_FILE))
            .ok()
            .and_then(|raw| serde_json::from_str(&raw).ok())
            .unwrap_or_default()
    }

    /// 写入数据目录。设置界面/以后的 CLI 用它落盘。
    pub fn save(&self, dir: &Path) -> std::io::Result<()> {
        let raw = serde_json::to_vec_pretty(self)
            .map_err(|error| std::io::Error::new(std::io::ErrorKind::InvalidData, error))?;
        std::fs::write(dir.join(RULES_FILE), raw)
    }

    /// 该浏览器是否被允许接管。空名或空列表都按「允许」处理。
    pub fn browser_enabled(&self, name: &str) -> bool {
        if name.is_empty() || self.browsers.is_empty() {
            return true;
        }
        self.browsers.iter().any(|item| item == name)
    }

    /// `/rules` 的应答体。
    ///
    /// `video_intent` 是能力位而不是设置：没有 yt-dlp 时不能在浮钮上假装能下视频。
    pub fn answer(&self, browser: &str, app_version: &str, video_intent: bool) -> Value {
        let capture = self.enabled && self.browser_enabled(browser);
        let mut reply = json!({
            "ok": true,
            "version": app_version,
            "types": self.types,
            "capture": capture,
            "excludedSites": self.excluded_sites,
            "excludedAddresses": self.excluded_addresses,
            "opened": self.opened,
            "minKb": self.min_kb,
            "torrents": self.torrents,
            "videoLookup": self.video_lookup,
            "panelSize": self.panel_size,
            "videoIntent": video_intent,
        });
        if !capture {
            reply["captureOff"] = json!(if self.enabled {
                "browser"
            } else {
                "integration-off"
            });
        }
        reply
    }
}

/// 一次扩展连接记录。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SeenEntry {
    /// 扩展版本；拿不到时为 `?`。
    pub version: String,
    /// 最近连接时间（ISO 8601 UTC）。
    pub at: String,
}

/// `browser -> 最近一次 hello` 的记录。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct SeenStore {
    #[serde(default)]
    seen: BTreeMap<String, SeenEntry>,
}

impl SeenStore {
    /// 从数据目录读取；文件缺失或损坏时回空表。
    pub fn load(dir: &Path) -> Self {
        std::fs::read_to_string(dir.join(SEEN_FILE))
            .ok()
            .and_then(|raw| serde_json::from_str(&raw).ok())
            .unwrap_or_default()
    }

    /// 写入数据目录。
    pub fn save(&self, dir: &Path) -> std::io::Result<()> {
        let raw = serde_json::to_vec_pretty(self)
            .map_err(|error| std::io::Error::new(std::io::ErrorKind::InvalidData, error))?;
        std::fs::write(dir.join(SEEN_FILE), raw)
    }

    /// 记下一次连接。浏览器名为空时忽略（没法归类）。
    pub fn note(&mut self, browser: &str, version: &str, now_ms: i64) {
        if browser.is_empty() {
            return;
        }
        self.seen.insert(
            browser.to_string(),
            SeenEntry {
                version: if version.is_empty() {
                    "?".to_string()
                } else {
                    version.to_string()
                },
                at: iso8601_utc(now_ms),
            },
        );
    }

    /// 设置界面显示的摘要。空表时给出安装提示。
    pub fn summary(&self) -> String {
        if self.seen.is_empty() {
            return "还没有扩展连接过（安装扩展后重新打开浏览器）".to_string();
        }
        self.seen
            .iter()
            .map(|(name, info)| {
                if info.at.is_empty() {
                    format!("{name}：扩展 v{}", info.version)
                } else {
                    format!("{name}：扩展 v{}，最近 {}", info.version, info.at)
                }
            })
            .collect::<Vec<_>>()
            .join("\n")
    }

    /// 已记录的浏览器（测试与设置界面用）。
    pub fn entries(&self) -> &BTreeMap<String, SeenEntry> {
        &self.seen
    }
}

/// 从 UA 与 `userAgentData.brands` 推断浏览器名。
///
/// Brave 与 Opera 只把名字放在 brands 里，单看 UA 会认错。
pub fn browser_name(user_agent: Option<&str>, brands: &[String]) -> String {
    let ua = user_agent.unwrap_or("").to_ascii_lowercase();
    let marks: Vec<String> = brands.iter().map(|b| b.to_ascii_lowercase()).collect();
    if marks.iter().any(|b| b.contains("brave")) || ua.contains("brave") {
        return "Brave".to_string();
    }
    if ua.contains("edg/") || ua.contains("edga/") || ua.contains("edgios/") {
        return "Microsoft Edge".to_string();
    }
    if ua.contains("opr/") || ua.contains("opera") {
        return "Opera".to_string();
    }
    if ua.contains("vivaldi") {
        return "Vivaldi".to_string();
    }
    if ua.contains("firefox/") || ua.contains("zen/") || ua.contains("librewolf/") {
        return "Firefox".to_string();
    }
    if ua.contains("safari/") && !ua.contains("chrome/") {
        return "Safari".to_string();
    }
    if ua.contains("chrome/") {
        return "Google Chrome".to_string();
    }
    if ua.contains("chromium/") {
        return "Chromium".to_string();
    }
    String::new()
}

/// 毫秒时间戳 → `2026-12-11T08:00:00Z`。
pub fn iso8601_utc(ms: i64) -> String {
    let secs = ms.div_euclid(1000);
    let days = secs.div_euclid(86_400);
    let sod = secs.rem_euclid(86_400);
    let (year, month, day) = civil_from_days(days);
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}Z",
        sod / 3600,
        (sod % 3600) / 60,
        sod % 60
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_match_the_extension_contract() {
        let rules = CaptureRules::default();
        assert!(rules.enabled);
        assert!(rules.torrents);
        assert!(rules.opened);
        assert!(rules.video_lookup);
        assert_eq!(rules.min_kb, 0);
        assert_eq!(rules.panel_size, 1.0);
        assert!(rules.types.contains("TORRENT"));
        assert_eq!(rules.browsers.len(), BROWSER_NAMES.len());
    }

    #[test]
    fn answer_marks_the_reason_when_capture_is_off() {
        let mut rules = CaptureRules {
            browsers: vec!["Firefox".to_string()],
            ..Default::default()
        };
        let answer = rules.answer("Safari", "0.1.0", true);
        assert_eq!(answer["capture"], json!(false));
        assert_eq!(answer["captureOff"], json!("browser"));
        assert_eq!(answer["videoIntent"], json!(true));

        rules.enabled = false;
        let answer = rules.answer("Firefox", "0.1.0", false);
        assert_eq!(answer["captureOff"], json!("integration-off"));
        assert_eq!(answer["videoIntent"], json!(false));
    }

    #[test]
    fn empty_browser_name_is_not_filtered_out() {
        let rules = CaptureRules {
            browsers: vec!["Firefox".to_string()],
            ..Default::default()
        };
        assert!(rules.browser_enabled(""));
    }

    #[test]
    fn browser_name_prefers_brands_for_brave_and_opera() {
        assert_eq!(
            browser_name(Some("Mozilla/5.0 Chrome/140"), &["Brave".to_string()]),
            "Brave"
        );
        assert_eq!(browser_name(Some("Mozilla/5.0 OPR/120"), &[]), "Opera");
        assert_eq!(
            browser_name(Some("Mozilla/5.0 Edg/140"), &[]),
            "Microsoft Edge"
        );
        assert_eq!(browser_name(Some("Mozilla/5.0 Safari/605"), &[]), "Safari");
        assert_eq!(
            browser_name(Some("Mozilla/5.0 Chrome/140 Safari/605"), &[]),
            "Google Chrome"
        );
        assert_eq!(browser_name(None, &[]), "");
    }

    #[test]
    fn seen_summary_is_sorted_and_formatted() {
        let mut seen = SeenStore::default();
        assert!(seen.summary().starts_with("还没有扩展连接过"));
        seen.note("Vivaldi", "0.5.0", 0);
        seen.note("Brave", "", 1_000);
        assert_eq!(
            seen.summary(),
            "Brave：扩展 v?，最近 1970-01-01T00:00:01Z\nVivaldi：扩展 v0.5.0，最近 1970-01-01T00:00:00Z"
        );
    }

    #[test]
    fn rules_and_seen_round_trip_through_disk() {
        let dir = tempfile::TempDir::new().unwrap();
        let rules = CaptureRules {
            min_kb: 128,
            ..Default::default()
        };
        rules.save(dir.path()).unwrap();
        assert_eq!(CaptureRules::load(dir.path()).min_kb, 128);

        let mut seen = SeenStore::default();
        seen.note("Firefox", "0.5.0", 1_700_000_000_000);
        seen.save(dir.path()).unwrap();
        assert_eq!(SeenStore::load(dir.path()), seen);
    }

    #[test]
    fn iso8601_matches_known_instants() {
        assert_eq!(iso8601_utc(0), "1970-01-01T00:00:00Z");
        assert_eq!(iso8601_utc(1_700_000_000_000), "2023-11-14T22:13:20Z");
    }
}
