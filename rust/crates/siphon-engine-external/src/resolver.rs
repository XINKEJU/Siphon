//! 用 `yt-dlp -J` 把视频页面解析成媒体变体。
//!
//! 对齐 Swift `YtDlpResolver.resolveForDownload`：yt-dlp 只负责**解析**，
//! 真正的传输仍交给 yt-dlp 引擎（音视频合并需要它和 ffmpeg）。本模块产出的
//! `pageUrl` + `selector` 就是 `/video/info` 交给浮钮/CLI 的下载配方。
//!
//! 与 Swift 版的两处刻意差别：
//!
//! 1. 用 `Command::output()` 同步跑一次 JSON dump，不做伪装重试。Rust 侧
//!    yt-dlp 引擎已有 `--impersonate` 探测（`tools::resolve` + 引擎参数），
//!    解析阶段再复制一份探测逻辑只会制造两套缓存；解析失败就如实报错。
//! 2. 输出上限 32 MiB：播放列表前 50 条的 `-J` 不会更大，超了就是异常，
//!    读进内存只会把控制面拖垮。

use std::process::Command;

use serde_json::Value;

use crate::tools;

/// `--impersonate` 之外的常见安装位置，顺序与 Swift 一致。
const CANDIDATES: [&str; 4] = [
    "/opt/homebrew/bin/yt-dlp",
    "/usr/local/bin/yt-dlp",
    "/usr/bin/yt-dlp",
    "/opt/local/bin/yt-dlp",
];

const MAX_DUMP: usize = 32 * 1024 * 1024;
const PLAYLIST_LIMIT: &str = "1:50";

/// 用户可选的画质档位。字符串取值与 `/schema` 的 `videoInfo.quality` 一致。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum VideoQuality {
    #[default]
    Auto,
    P1080,
    P720,
    P480,
    AudioOnly,
}

impl VideoQuality {
    /// 未知取值按 `auto` 处理（Swift 的 `Quality(rawValue:) ?? .auto`）。
    pub fn parse(raw: Option<&str>) -> Self {
        match raw.unwrap_or("").trim() {
            "1080p" => Self::P1080,
            "720p" => Self::P720,
            "480p" => Self::P480,
            "audio" => Self::AudioOnly,
            _ => Self::Auto,
        }
    }

    /// yt-dlp `-f` 表达式：优先分离音视频再合并，回退单文件。
    pub fn selector(self) -> &'static str {
        match self {
            Self::Auto => "bv*+ba/b",
            Self::AudioOnly => "ba/b",
            Self::P1080 => "bv*[height<=1080]+ba/b[height<=1080]",
            Self::P720 => "bv*[height<=720]+ba/b[height<=720]",
            Self::P480 => "bv*[height<=480]+ba/b[height<=480]",
        }
    }

    fn max_height(self) -> Option<f64> {
        match self {
            Self::P1080 => Some(1080.0),
            Self::P720 => Some(720.0),
            Self::P480 => Some(480.0),
            Self::Auto | Self::AudioOnly => None,
        }
    }
}

/// 一条可交给 yt-dlp 引擎的媒体配方。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MediaVariant {
    /// 直链；合并音视频时是页面地址对应的最佳单流，不能保证可直接下载。
    pub url: String,
    pub title: String,
    /// 预估的最终容器扩展名。
    pub ext: String,
    /// 页面地址（yt-dlp 引擎真正下载的目标）。
    pub page_url: String,
    /// 画质选择表达式。
    pub selector: String,
}

/// 已定位到可执行文件的解析器。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct YtDlpResolver {
    binary: String,
}

impl YtDlpResolver {
    /// 显式路径（`SIPHON_YTDLP_PATH`）/ PATH / 常见安装位置。
    ///
    /// 环境变量指向不存在的文件时不算「用户关掉了解析」—— `tools::resolve`
    /// 会退回 PATH，与 Swift 版把空串当 opt-out 的语义略有差别；这样拼错
    /// 路径时还能用系统里的 yt-dlp，而不是静默失去视频能力。
    pub fn available() -> Option<Self> {
        tools::resolve("SIPHON_YTDLP_PATH", "yt-dlp", &CANDIDATES).map(|binary| Self { binary })
    }

    /// 测试与「设置里指定路径」用；不做存在性检查，调用方负责。
    pub fn with_binary(binary: impl Into<String>) -> Self {
        Self {
            binary: binary.into(),
        }
    }

    /// 解析页面，返回最多 50 条媒体配方。
    pub fn resolve_for_download(
        &self,
        url: &str,
        quality: VideoQuality,
    ) -> Result<Vec<MediaVariant>, String> {
        let dump = self.dump_json(url)?;
        let top: Value = serde_json::from_slice(&dump)
            .map_err(|error| format!("视频解析失败：yt-dlp 输出不是合法 JSON：{error}"))?;
        let mut infos: Vec<&Value> = Vec::new();
        if top.get("_type").and_then(Value::as_str) == Some("playlist") {
            if let Some(entries) = top.get("entries").and_then(Value::as_array) {
                infos.extend(entries.iter().take(50).filter(|entry| entry.is_object()));
            }
        } else if top.is_object() {
            infos.push(&top);
        }
        let medias: Vec<MediaVariant> = infos
            .into_iter()
            .filter_map(|info| download_media(info, url, quality))
            .collect();
        if medias.is_empty() {
            return Err("yt-dlp 解析失败：播放列表为空或没有可用格式".to_string());
        }
        Ok(medias)
    }

    fn dump_json(&self, url: &str) -> Result<Vec<u8>, String> {
        let outcome = Command::new(&self.binary)
            .args([
                "-J",
                "--no-warnings",
                "--playlist-items",
                PLAYLIST_LIMIT,
                url,
            ])
            .output()
            .map_err(|error| format!("视频解析失败：无法启动 yt-dlp：{error}"))?;
        if outcome.status.success() && !outcome.stdout.is_empty() {
            if outcome.stdout.len() > MAX_DUMP {
                return Err("视频解析失败：yt-dlp 输出过大（>32 MiB）".to_string());
            }
            return Ok(outcome.stdout);
        }
        let stderr = String::from_utf8_lossy(&outcome.stderr);
        let tail = stderr
            .trim()
            .lines()
            .rev()
            .take(4)
            .collect::<Vec<_>>()
            .join(" / ");
        if tail.is_empty() {
            Err(format!("视频解析失败：yt-dlp 退出码 {}", outcome.status))
        } else {
            Err(format!("yt-dlp 解析失败：{tail}"))
        }
    }
}

fn download_media(
    info: &Value,
    fallback_page: &str,
    quality: VideoQuality,
) -> Option<MediaVariant> {
    let page = info
        .get("webpage_url")
        .and_then(Value::as_str)
        .or_else(|| info.get("url").and_then(Value::as_str))
        .unwrap_or(fallback_page);
    // 没有 scheme 的「页面地址」多半是相对路径或空串，交给引擎只会 404。
    if !page.contains("://") {
        return None;
    }
    let title = info
        .get("title")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
    let direct = info
        .get("url")
        .and_then(Value::as_str)
        .filter(|url| !url.is_empty())
        .unwrap_or(page);
    Some(MediaVariant {
        url: direct.to_string(),
        title,
        ext: download_extension(info, quality),
        page_url: page.to_string(),
        selector: quality.selector().to_string(),
    })
}

/// 预估合并后的容器：H.264 + AAC 才能无损进 mp4，其余用 mkv。
fn download_extension(info: &Value, quality: VideoQuality) -> String {
    let formats: Vec<&Value> = info
        .get("formats")
        .and_then(Value::as_array)
        .map(|rows| rows.iter().filter(|row| row.is_object()).collect())
        .unwrap_or_default();
    let text = |row: &Value, key: &str| -> String {
        row.get(key)
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string()
    };
    let present = |row: &Value, key: &str| -> bool {
        let value = text(row, key);
        !value.is_empty() && value != "none"
    };
    let number =
        |row: &Value, key: &str| -> f64 { row.get(key).and_then(Value::as_f64).unwrap_or(0.0) };
    let info_ext = info
        .get("ext")
        .and_then(Value::as_str)
        .filter(|ext| !ext.is_empty())
        .unwrap_or("");

    if quality == VideoQuality::AudioOnly {
        let audios: Vec<&Value> = formats
            .iter()
            .copied()
            .filter(|row| present(row, "acodec") && !present(row, "vcodec"))
            .collect();
        if let Some(best) = audios
            .into_iter()
            .max_by(|a, b| number(a, "abr").total_cmp(&number(b, "abr")))
        {
            let ext = text(best, "ext");
            if !ext.is_empty() {
                return ext;
            }
        }
        return if info_ext.is_empty() {
            "m4a".to_string()
        } else {
            info_ext.to_string()
        };
    }

    let limit = quality.max_height();
    let within = |row: &&Value| -> bool { limit.is_none_or(|max| number(row, "height") <= max) };
    let videos: Vec<&Value> = formats
        .iter()
        .copied()
        .filter(|row| present(row, "vcodec") && !present(row, "acodec") && within(row))
        .collect();
    let audios: Vec<&Value> = formats
        .iter()
        .copied()
        .filter(|row| present(row, "acodec") && !present(row, "vcodec"))
        .collect();
    let progressive: Vec<&Value> = formats
        .iter()
        .copied()
        .filter(|row| present(row, "vcodec") && present(row, "acodec") && within(row))
        .collect();
    let best_video = videos
        .into_iter()
        .max_by(|a, b| number(a, "height").total_cmp(&number(b, "height")));
    let best_audio = audios
        .into_iter()
        .max_by(|a, b| number(a, "abr").total_cmp(&number(b, "abr")));
    if let (Some(video), Some(audio)) = (best_video, best_audio) {
        return if text(video, "ext") == "mp4" && text(audio, "ext") == "m4a" {
            "mp4".to_string()
        } else {
            "mkv".to_string()
        };
    }
    if let Some(p) = progressive
        .into_iter()
        .max_by(|a, b| number(a, "height").total_cmp(&number(b, "height")))
    {
        let ext = text(p, "ext");
        return if ext.is_empty() {
            "mp4".to_string()
        } else {
            ext
        };
    }
    if info_ext.is_empty() {
        "mp4".to_string()
    } else {
        info_ext.to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn quality_strings_match_the_schema_enum() {
        assert_eq!(VideoQuality::parse(None), VideoQuality::Auto);
        assert_eq!(VideoQuality::parse(Some("auto")), VideoQuality::Auto);
        assert_eq!(VideoQuality::parse(Some("1080p")), VideoQuality::P1080);
        assert_eq!(VideoQuality::parse(Some("720p")), VideoQuality::P720);
        assert_eq!(VideoQuality::parse(Some("480p")), VideoQuality::P480);
        assert_eq!(VideoQuality::parse(Some("audio")), VideoQuality::AudioOnly);
        assert_eq!(VideoQuality::parse(Some("四度空间")), VideoQuality::Auto);
        assert_eq!(VideoQuality::Auto.selector(), "bv*+ba/b");
        assert_eq!(VideoQuality::AudioOnly.selector(), "ba/b");
        assert!(VideoQuality::P720.selector().contains("height<=720"));
    }

    #[test]
    fn extension_prefers_mp4_for_h264_aac_and_mkv_for_others() {
        let info = serde_json::json!({
            "ext": "webm",
            "formats": [
                {"ext": "mp4", "vcodec": "h264", "acodec": "none", "height": 720},
                {"ext": "m4a", "vcodec": "none", "acodec": "aac", "abr": 128},
                {"ext": "mp4", "vcodec": "h264", "acodec": "aac", "height": 480}
            ]
        });
        assert_eq!(download_extension(&info, VideoQuality::Auto), "mp4");
        assert_eq!(download_extension(&info, VideoQuality::P480), "mp4");
        assert_eq!(download_extension(&info, VideoQuality::AudioOnly), "m4a");
        let vp9 = serde_json::json!({
            "formats": [
                {"ext": "webm", "vcodec": "vp9", "acodec": "none", "height": 1080},
                {"ext": "opus", "vcodec": "none", "acodec": "opus", "abr": 192}
            ]
        });
        assert_eq!(download_extension(&vp9, VideoQuality::Auto), "mkv");
    }

    /// 写一个 `#!/bin/sh` 桩并 chmod +x —— 只有 unix 能这么干。
    #[cfg(unix)]
    fn stub(bin: &std::path::Path, body: &str) {
        let script = format!("#!/bin/sh\ncat <<'JSON'\n{body}\nJSON\n");
        std::fs::write(bin, script).unwrap();
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(bin, std::fs::Permissions::from_mode(0o755)).unwrap();
    }

    #[test]
    #[cfg(unix)]
    fn resolves_a_single_page_with_the_quality_recipe() {
        let dir = tempfile::tempdir().unwrap();
        let bin = dir.path().join("yt-dlp");
        stub(
            &bin,
            r#"{"title":"演示","webpage_url":"https://v.example/watch","url":"https://cdn.example/a.mp4","ext":"mp4","formats":[]}"#,
        );
        let resolver = YtDlpResolver::with_binary(bin.to_string_lossy().into_owned());
        let media = resolver
            .resolve_for_download("https://v.example/watch", VideoQuality::P720)
            .unwrap();
        assert_eq!(media.len(), 1);
        assert_eq!(media[0].title, "演示");
        assert_eq!(media[0].ext, "mp4");
        assert_eq!(media[0].page_url, "https://v.example/watch");
        assert_eq!(media[0].url, "https://cdn.example/a.mp4");
        assert_eq!(media[0].selector, VideoQuality::P720.selector());
    }

    #[test]
    #[cfg(unix)]
    fn playlist_is_capped_at_50_and_empty_is_an_error() {
        let dir = tempfile::tempdir().unwrap();
        let bin = dir.path().join("yt-dlp");
        let entries: Vec<String> = (0..60)
            .map(|i| {
                format!(r#"{{"title":"t{i}","url":"https://cdn.example/{i}.mp4","ext":"mp4"}}"#)
            })
            .collect();
        stub(
            &bin,
            &format!(
                r#"{{"_type":"playlist","entries":[{}]}}"#,
                entries.join(",")
            ),
        );
        let resolver = YtDlpResolver::with_binary(bin.to_string_lossy().into_owned());
        assert_eq!(
            resolver
                .resolve_for_download("https://v.example/list", VideoQuality::Auto)
                .unwrap()
                .len(),
            50
        );

        stub(&bin, r#"{"_type":"playlist","entries":[]}"#);
        assert!(
            resolver
                .resolve_for_download("https://v.example/list", VideoQuality::Auto)
                .is_err()
        );
    }

    #[test]
    #[cfg(unix)]
    fn a_failing_binary_reports_yt_dlp_in_the_error() {
        let dir = tempfile::tempdir().unwrap();
        let bin = dir.path().join("yt-dlp");
        std::fs::write(&bin, "#!/bin/sh\necho ' DRM protected ' >&2\nexit 1\n").unwrap();
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&bin, std::fs::Permissions::from_mode(0o755)).unwrap();
        let resolver = YtDlpResolver::with_binary(bin.to_string_lossy().into_owned());
        let error = resolver
            .resolve_for_download("https://v.example/x", VideoQuality::Auto)
            .unwrap_err();
        assert!(error.contains("yt-dlp"), "{error}");
        assert!(error.contains("DRM"), "{error}");
    }
}
