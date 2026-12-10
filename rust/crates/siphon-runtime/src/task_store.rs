//! 用真实任务表实现 aria2 兼容层需要的 [`TaskStore`]。
//!
//! `siphon-api` 的兼容层只依赖 `TaskStore` 这一个小契约（12 个方法），因此
//! 「aria2 RPC 能真的驱动下载」不需要它认识 `DownloadManager`：本模块做翻译，
//! `siphon-api` 保持对调度与持久化零依赖。
//!
//! # 为什么这一层以前是空的
//!
//! `siphon-api` 落地时只有 `InMemoryStore` —— 24 个方法语义、gid 派生、状态投影
//! 全都做完并有契约回归，但**驱动不到任何真实任务**。接上本模块之后，
//! AriaNg / Motrix 这类第三方客户端才算真的能用了。
//!
//! # 翻译规则
//!
//! - **id 就是 `TaskRecord.id`**：aria2 的 gid 由它在 `siphon-api` 里无状态派生，
//!   所以这里必须交出稳定的任务 id，不能另编一个。
//! - **`add` 走 `add_url`**：归一化、命名、落点冲突、站点适配器全部复用管理器
//!   那一套，而不是在这里重写一遍（重写必然与主路径产生分歧）。
//! - **`set_speed_limit` 走 `set_global_limit`**：aria2 的
//!   `max-overall-download-limit` 是全局值，正好对应管理器的全局限速，
//!   并且会**立刻**推给运行中的任务（`LimitChange`）。
//! - **`dir` 只读**：管理器的落点由 `ManagerConfig` 决定，运行中改目录会让
//!   同一批任务分散到两个目录，所以 `changeGlobalOption` 里的 `dir` 不生效，
//!   `global_options()` 报的是真实生效值。

use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Arc;

use siphon_api::store::{AddRequest, GlobalOptions, StoreError, TaskSnapshot, TaskStore};
use siphon_core::model::{DownloadProgress, TaskRecord};
use siphon_core::state::DownloadState;

use crate::DownloadManager;

/// 管理器背书的存储适配器。
pub struct ManagerStore {
    manager: Arc<DownloadManager>,
}

impl ManagerStore {
    pub fn new(manager: Arc<DownloadManager>) -> Self {
        Self { manager }
    }

    /// 换成 aria2 兼容层需要的快照形状。
    fn snapshot(record: &TaskRecord) -> TaskSnapshot {
        TaskSnapshot {
            id: record.id.clone(),
            // 解析失败按 paused 处理：与其猜一个会把任务显示成「正在下载」的状态，
            // 不如按「没在跑」显示 —— 错报活跃比错报暂停危险得多。
            state: DownloadState::parse(&record.state).unwrap_or(DownloadState::Paused),
            source: record.source.clone(),
            destination: PathBuf::from(&record.destination),
            progress: DownloadProgress {
                downloaded_bytes: record.downloaded,
                total_bytes: record.total,
                // aria2 的 tellStatus 也报速度，但任务表里只有落盘事实、没有实时值：
                // 这里填 0 而不是凭上次回调编一个数（编出来的值会被当成当前速度）。
                speed_bytes_per_sec: 0,
                connected_peers: 0,
                uploaded_bytes: record.uploaded,
                upload_speed_bytes_per_sec: None,
            },
            error: record.error.clone(),
            origin: record.origin.clone(),
        }
    }
}

fn map_error(error: crate::ManagerError) -> StoreError {
    StoreError(error.to_string())
}

/// aria2 的限速值是「字节/秒」的十进制文本，`0` 表示不限。
///
/// 与 `siphon-core` 里 `SpeedPolicy.parseLimitText` 同一个口径：宁可报错也不
/// 静默当成 0（静默会把「限速 10 MB」变成「不限速」）。
fn parse_limit(text: &str) -> Result<Option<i64>, StoreError> {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return Ok(None);
    }
    let value: i64 = trimmed
        .parse()
        .map_err(|_| StoreError(format!("限速值不是整数：{text}")))?;
    if value < 0 {
        return Err(StoreError(format!("限速值不能为负：{text}")));
    }
    Ok((value > 0).then_some(value))
}

fn format_limit(limit: Option<i64>) -> String {
    limit.filter(|value| *value > 0).unwrap_or(0).to_string()
}

impl TaskStore for ManagerStore {
    fn list(&self) -> Vec<TaskSnapshot> {
        self.manager.tasks().iter().map(Self::snapshot).collect()
    }

    fn get(&self, id: &str) -> Option<TaskSnapshot> {
        self.manager.get(id).map(|record| Self::snapshot(&record))
    }

    fn add(&self, req: AddRequest) -> Result<TaskSnapshot, StoreError> {
        // `AddRequest` 的四个字段在管理器那边是 option 键：名称、请求头、
        // 镜像、落点目录。转成同一套键名，避免两处各有一套词表。
        let mut options: BTreeMap<String, String> = req.headers.clone().into_iter().collect();
        if let Some(name) = &req.name {
            options.insert("out".into(), name.clone());
        }
        if !req.mirrors.is_empty() {
            options.insert("mirrors".into(), req.mirrors.join(","));
        }
        if let Some(directory) = &req.directory {
            options.insert("dir".into(), directory.to_string_lossy().into_owned());
        }

        let ids = self
            .manager
            .add_url(&req.url, &options)
            .map_err(map_error)?;
        let id = ids
            .first()
            .ok_or_else(|| StoreError("没有可下载的条目".into()))?;
        self.manager
            .get(id)
            .map(|record| Self::snapshot(&record))
            .ok_or_else(|| StoreError(format!("任务 {id} 建好后立刻消失了")))
    }

    fn pause(&self, id: &str) -> Result<(), StoreError> {
        self.manager.pause(id).map_err(map_error)
    }

    fn resume(&self, id: &str) -> Result<(), StoreError> {
        self.manager.resume(id).map_err(map_error)
    }

    fn remove(&self, id: &str) -> Result<(), StoreError> {
        self.manager.remove(id, false).map_err(map_error)
    }

    fn pause_all(&self) -> Result<(), StoreError> {
        for record in self.manager.tasks() {
            if DownloadState::parse(&record.state) == Some(DownloadState::Active) {
                self.manager.pause(&record.id).map_err(map_error)?;
            }
        }
        Ok(())
    }

    fn resume_all(&self) -> Result<(), StoreError> {
        for record in self.manager.tasks() {
            if DownloadState::parse(&record.state) == Some(DownloadState::Paused) {
                self.manager.resume(&record.id).map_err(map_error)?;
            }
        }
        Ok(())
    }

    fn remove_completed(&self) -> Result<(), StoreError> {
        for record in self.manager.tasks() {
            // 只清 `completed`。`error` 是要留着给用户看的，`removed` 已经不在表里。
            if DownloadState::parse(&record.state) == Some(DownloadState::Completed) {
                self.manager.remove(&record.id, false).map_err(map_error)?;
            }
        }
        Ok(())
    }

    fn save(&self) -> Result<(), StoreError> {
        // 落盘由管理器的 tick 合并写入，这里主动冲一次以兑现 aria2.saveSession 的语义。
        self.manager.flush().map_err(map_error)
    }

    fn global_options(&self) -> GlobalOptions {
        GlobalOptions {
            max_overall_download_limit: format_limit(self.manager.effective_global_limit()),
            dir: self.manager.download_dir(),
            max_concurrent_downloads: self.manager.global_concurrent(),
        }
    }

    fn set_speed_limit(&self, text: &str) -> Result<(), StoreError> {
        let limit = parse_limit(text)?;
        let change = self.manager.set_global_limit(limit);
        // 全局限速对**已完成/暂停**的任务本来就没有传输可限，不算失败。
        // 只有「所有在跑的任务都没能热改」才是真的没生效，这时必须报错 ——
        // 静默返回 OK 会让客户端以为限速已经生效。
        if change.applied.is_empty() && change.has_deferred() {
            let reasons: Vec<&str> = change
                .deferred
                .iter()
                .map(|(_, reason)| reason.as_str())
                .collect();
            let mut unique: Vec<&str> = Vec::new();
            for reason in reasons {
                if !unique.contains(&reason) {
                    unique.push(reason);
                }
            }
            return Err(StoreError(format!(
                "限速没能对运行中的任务生效：{}",
                unique.join("；")
            )));
        }
        Ok(())
    }
}

impl ManagerStore {
    /// 某个任务现在的 aria2 兼容状态。
    pub fn state_of(&self, id: &str) -> Option<DownloadState> {
        self.manager
            .get(id)
            .and_then(|record| DownloadState::parse(&record.state))
    }
}
