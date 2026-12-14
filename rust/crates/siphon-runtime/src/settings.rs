//! 设置落盘：`/config` 写下的值重启后仍然生效。
//!
//! # 为什么需要
//!
//! 下载目录、全局并发、限速、乌龟开关原本只活在 [`DownloadManager`] 的内存里，
//! 进程一退就退回默认值 —— 用户在设置页改完，重启后发现「设置没保存」。
//! `tasks.json` 只存任务行，不存设置，所以这里单独一个 `config.json`，与
//! `tasks.json` / `automation-idempotency.json` 同级。
//!
//! # 两条纪律
//!
//! 1. **读要容错**：文件不存在、被手改坏、JSON 损坏都当作「没有设置」。
//!    一份坏配置不该阻止程序启动 —— 设置丢了只是回到默认值，程序起不来是事故。
//! 2. **写要原子**：临时文件 + rename。进程被强杀时最多留下一个 `.tmp`，
//!    下次启动仍读得到上一份完整 JSON，不会把设置读成半截。
//!
//! # 谁写、谁读
//!
//! 写：控制面（[`crate::control_backend::ControlFace::set_config`]）在每次改完
//! 配置后落一份当前快照。读：启动方（`siphon-app` 的 `open_manager`）在打开
//! 管理器之后套回去 —— 命令行显式给的落点优先于落盘值，所以 `apply` 留了
//! `keep_download_dir` 这个开关。

use std::path::{Path, PathBuf};
use std::sync::Arc;

use serde::{Deserialize, Serialize};

use crate::manager::DownloadManager;

/// 落盘的一份设置。
///
/// 限速用数字（字节/秒）而不是 `ConfigView` 里的文本：文件是给机器读的，
/// `"1M"` 这类写法留给用户输入框，落到磁盘上再解析一次只会多一个出错面。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct PersistedSettings {
    pub download_directory: String,
    pub global_concurrent: usize,
    /// 手动全局限速；`null` = 不限速。
    pub speed_limit: Option<i64>,
    /// 乌龟模式限速；`null` = 没开。
    pub turtle_limit: Option<i64>,
    /// 「只在用电脑时限速」：用户离开时不限速。
    pub only_when_active: bool,
    /// 「保存与分类」：新任务按分类落到子目录。
    #[serde(default)]
    pub auto_categorize: bool,
    /// 分类 key → 子目录名（空串 = 根目录）。空表 = 用内置目录名。
    #[serde(default)]
    pub category_folders: std::collections::BTreeMap<String, String>,
    /// 队列定义（并发/优先级/串行/限速/启用）。空数组 = 没存过，沿用默认队列。
    #[serde(default)]
    pub queues: Vec<siphon_core::scheduler::QueueSpec>,
}

/// 设置文件在任务库目录里的位置。
pub fn path_in(directory: &Path) -> PathBuf {
    directory.join("config.json")
}

/// 读设置。文件不存在、读失败、JSON 损坏都回 `None`（= 用默认值）。
pub fn load(path: &Path) -> Option<PersistedSettings> {
    let bytes = std::fs::read(path).ok()?;
    serde_json::from_slice::<PersistedSettings>(&bytes).ok()
}

/// 写设置。临时文件与目标同目录，rename 在同一文件系统内是原子的。
pub fn save(path: &Path, settings: &PersistedSettings) -> std::io::Result<()> {
    let bytes = serde_json::to_vec_pretty(settings).map_err(std::io::Error::other)?;
    let tmp = path.with_extension("json.tmp");
    std::fs::write(&tmp, bytes)?;
    std::fs::rename(&tmp, path)
}

impl PersistedSettings {
    /// 管理器当前的设置快照（落盘用）。
    pub fn snapshot(manager: &DownloadManager) -> Self {
        Self {
            download_directory: manager.download_dir().to_string_lossy().into_owned(),
            global_concurrent: manager.global_concurrent(),
            speed_limit: manager.global_limit(),
            turtle_limit: manager.turtle_limit(),
            only_when_active: manager.only_when_active(),
            auto_categorize: manager.auto_categorize(),
            category_folders: manager.category_folders(),
            queues: manager.queues().1,
        }
    }

    /// 把落盘的设置套回管理器，返回必须告诉用户的注意事项。
    ///
    /// `keep_download_dir` 为真时不动下载目录：命令行显式给了 `--download-dir`
    /// 就该压过落盘值，否则用户「这次临时换个目录」会顺手把默认目录改掉。
    ///
    /// 落盘目录已不存在时**不**报错退出，而是沿用默认目录并说明 —— 用户删掉
    /// 了一个旧目录，不该导致下载器起不来。
    pub fn apply(&self, manager: &Arc<DownloadManager>, keep_download_dir: bool) -> Vec<String> {
        let mut notices = Vec::new();
        if !keep_download_dir
            && !self.download_directory.trim().is_empty()
            && let Err(error) = manager.set_download_dir(PathBuf::from(&self.download_directory))
        {
            notices.push(format!(
                "上次的下载目录 {} 已不可用（{error}），沿用 {}",
                self.download_directory,
                manager.download_dir().display()
            ));
        }
        // 0 不是合法并发（`set_global_concurrent` 会抬到 1），多半是手改坏的，
        // 直接跳过而不是悄悄把并发改成 1。
        if self.global_concurrent > 0 {
            manager.set_global_concurrent(self.global_concurrent);
        }
        manager.set_global_limit(self.speed_limit);
        manager.set_turtle_limit(self.turtle_limit);
        manager.set_only_when_active(self.only_when_active);
        manager.set_auto_categorize(self.auto_categorize);
        manager.set_category_folders(self.category_folders.clone());
        // 队列在启动时先建了一个默认 `main`；有落盘值时整表替换。
        let dropped = manager.restore_queues(self.queues.clone());
        if !dropped.is_empty() {
            notices.push(format!(
                "{} 个队列名无效或重复（{}），已跳过",
                dropped.len(),
                dropped.join("、")
            ));
        }
        notices
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_path(name: &str) -> PathBuf {
        std::env::temp_dir().join(format!(
            "siphon-settings-{}-{name}.json",
            std::process::id()
        ))
    }

    #[test]
    fn round_trips_through_disk() {
        let path = test_path("round-trip");
        let settings = PersistedSettings {
            download_directory: "/tmp/dl".into(),
            global_concurrent: 7,
            speed_limit: Some(2048),
            turtle_limit: None,
            only_when_active: true,
            auto_categorize: true,
            category_folders: [("video".to_string(), "Movies".to_string())]
                .into_iter()
                .collect(),
            queues: vec![siphon_core::scheduler::QueueSpec {
                name: "bt".into(),
                priority: 1,
                max_concurrent: 3,
                sequential: true,
                speed_limit: 0,
                active: false,
            }],
        };
        save(&path, &settings).expect("应能落盘");
        assert_eq!(load(&path), Some(settings));
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn missing_or_corrupt_file_means_no_settings() {
        let path = test_path("corrupt");
        let _ = std::fs::remove_file(&path);
        assert!(load(&path).is_none(), "文件不存在应当是「没有设置」");

        std::fs::write(&path, b"{ not json").unwrap();
        assert!(load(&path).is_none(), "损坏的 JSON 不得让启动失败");
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn unknown_and_missing_fields_fall_back_to_defaults() {
        let path = test_path("partial");
        // 旧版本写下的文件可能缺字段；新版本写下的可能带旧版本不认识的字段。
        std::fs::write(&path, br#"{"globalConcurrent": 5, "somethingNew": true}"#).unwrap();
        let settings = load(&path).expect("部分字段也该能读");
        assert_eq!(settings.global_concurrent, 5);
        assert_eq!(settings.speed_limit, None);
        assert!(!settings.only_when_active);
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn old_files_without_queues_still_load() {
        // 旧版本写下的 `config.json` 没有 queues 字段：读成空表，启动沿用默认队列，
        // 不能因为缺字段就丢掉用户其它设置。
        let path = test_path("no-queues");
        std::fs::write(&path, br#"{"globalConcurrent": 6}"#).unwrap();
        let settings = load(&path).expect("缺 queues 也要能读");
        assert_eq!(settings.global_concurrent, 6);
        assert!(settings.queues.is_empty());
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn save_leaves_no_temp_file_behind() {
        let path = test_path("atomic");
        save(&path, &PersistedSettings::default()).unwrap();
        assert!(path.exists());
        assert!(
            !path.with_extension("json.tmp").exists(),
            "临时文件必须已 rename 掉"
        );
        let _ = std::fs::remove_file(&path);
    }
}
