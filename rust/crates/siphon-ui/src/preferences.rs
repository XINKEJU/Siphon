//! GUI 私有偏好：主题与缩放。
//!
//! 与后端 `/config` 的区别：后端配置是跨端共享的下载语义（目录 / 并发 / 限速），
//! 走 REST / MCP / CLI 都能读；这里只存**客户端外观状态**，不进控制面、不进跨端
//! 契约，也不该被浏览器扩展看到。文件放数据目录，与 `tasks.json` /
//! `automation-idempotency.json` 同级，重启后恢复用户上次的选择。
//!
//! 写入用「临时文件 + rename」：进程被强杀时最多留下一个 `.tmp`，下次启动仍读
//! 得到上一份完整 JSON，不会把偏好读成默认主题。

use std::path::Path;

use serde::{Deserialize, Serialize};

use crate::i18n::Language;
use crate::theme::Accent;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Preferences {
    pub dark_mode: bool,
    /// 1.0 = 100%。UI 层已 clamp 到 0.5–2.0，这里再防御一次损坏的手改文件。
    pub zoom: f32,
    /// 强调色方案。旧偏好文件没有这个键，`serde(default)` 回落到默认蓝。
    pub accent: Accent,
    /// 界面语言。旧偏好文件没有这个键，`serde(default)` 回落到简体中文。
    pub language: Language,
}

impl Default for Preferences {
    fn default() -> Self {
        Self {
            dark_mode: false,
            zoom: 1.0,
            accent: Accent::Azure,
            language: Language::ZhHans,
        }
    }
}

impl Preferences {
    /// 把磁盘上可能被手改坏的值拉回合法区间。NaN / inf 一律回退到 100%。
    pub fn sanitized(mut self) -> Self {
        if !self.zoom.is_finite() {
            self.zoom = 1.0;
        }
        self.zoom = self.zoom.clamp(0.5, 2.0);
        self
    }
}

/// 读偏好。文件不存在、读失败、JSON 损坏都当作「没有偏好」用默认值——
/// 外观状态丢了不该阻止程序启动。
pub fn load(path: &Path) -> Preferences {
    std::fs::read(path)
        .ok()
        .and_then(|bytes| serde_json::from_slice::<Preferences>(&bytes).ok())
        .map(Preferences::sanitized)
        .unwrap_or_default()
}

/// 写偏好。临时文件与目标是同一目录，rename 在同一文件系统内是原子的。
pub fn save(path: &Path, prefs: &Preferences) -> std::io::Result<()> {
    let bytes =
        serde_json::to_vec_pretty(&prefs.clone().sanitized()).map_err(std::io::Error::other)?;
    let tmp = path.with_extension("json.tmp");
    std::fs::write(&tmp, bytes)?;
    std::fs::rename(&tmp, path)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_path(name: &str) -> std::path::PathBuf {
        std::env::temp_dir().join(format!(
            "siphon-ui-prefs-{}-{name}.json",
            std::process::id()
        ))
    }

    #[test]
    fn sanitized_clamps_and_rejects_nonfinite() {
        assert_eq!(
            Preferences {
                dark_mode: true,
                zoom: 5.0,
                ..Default::default()
            }
            .sanitized()
            .zoom,
            2.0
        );
        assert_eq!(
            Preferences {
                dark_mode: false,
                zoom: 0.1,
                ..Default::default()
            }
            .sanitized()
            .zoom,
            0.5
        );
        assert_eq!(
            Preferences {
                dark_mode: false,
                zoom: f32::NAN,
                ..Default::default()
            }
            .sanitized()
            .zoom,
            1.0
        );
    }

    #[test]
    fn missing_or_broken_file_falls_back_to_default() {
        let path = test_path("missing");
        let _ = std::fs::remove_file(&path);
        assert_eq!(load(&path), Preferences::default());
        std::fs::write(&path, b"{not json").unwrap();
        assert_eq!(load(&path), Preferences::default());
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn save_then_load_round_trips() {
        let path = test_path("roundtrip");
        let wanted = Preferences {
            dark_mode: true,
            zoom: 1.25,
            accent: crate::theme::Accent::Emerald,
            language: crate::i18n::Language::En,
        };
        save(&path, &wanted).unwrap();
        assert_eq!(load(&path), wanted);
        // 临时文件已被 rename 消费，不该留在目录里。
        assert!(!path.with_extension("json.tmp").exists());
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn missing_zoom_field_uses_default() {
        let path = test_path("partial");
        std::fs::write(&path, br#"{"dark_mode":true}"#).unwrap();
        assert_eq!(
            load(&path),
            Preferences {
                dark_mode: true,
                zoom: 1.0,
                accent: crate::theme::Accent::Azure,
                language: crate::i18n::Language::ZhHans,
            }
        );
        let _ = std::fs::remove_file(&path);
    }

    /// 老偏好文件（无 accent 键）必须回落默认蓝，不能把外观读成别的颜色。
    #[test]
    fn missing_accent_field_uses_default_azure() {
        let path = test_path("legacy-no-accent");
        std::fs::write(&path, br#"{"dark_mode":true,"zoom":1.3}"#).unwrap();
        let loaded = load(&path);
        assert_eq!(loaded.accent, crate::theme::Accent::Azure);
        assert_eq!(loaded.zoom, 1.3);
        let _ = std::fs::remove_file(&path);
    }
}
