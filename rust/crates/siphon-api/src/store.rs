//! aria2 兼容层与任务存储之间的抽象。
//!
//! 兼容层只依赖 [`TaskStore`]，不依赖 `siphon-core::TaskRecord` 的持久化形状 ——
//! 后者含大量 aria2 不关心的字段，且真正的调度/持久化 store 尚未落地。
//! 本模块提供 [`InMemoryStore`] 供测试与后续真实实现参考。

use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

use siphon_core::{DownloadProgress, DownloadState};

/// aria2 兼容层看到的任务快照。
#[derive(Debug, Clone, PartialEq)]
pub struct TaskSnapshot {
    /// 任务 UUID（带连字符）。gid 由此无状态派生。
    pub id: String,
    pub state: DownloadState,
    /// 主源 URL（已归一化）。
    pub source: String,
    /// 落盘目标绝对路径。
    pub destination: PathBuf,
    pub progress: DownloadProgress,
    pub error: Option<String>,
    /// 原始来源（用于 addUri 后回填查找，对齐 Swift `origin`）。
    pub origin: Option<String>,
}

impl TaskSnapshot {
    /// 目标文件的父目录。
    pub fn parent_dir(&self) -> PathBuf {
        self.destination
            .parent()
            .unwrap_or(self.destination.as_path())
            .to_path_buf()
    }
}

/// `aria2.addUri` 解析后的入队请求。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct AddRequest {
    pub url: String,
    /// 安全文件名（`out` 的最后一段），`None` 表示由存储层按 URL 推导。
    pub name: Option<String>,
    pub headers: BTreeMap<String, String>,
    pub mirrors: Vec<String>,
    pub directory: Option<PathBuf>,
}

/// 全局选项（`aria2.getGlobalOption` / `changeGlobalOption`）。
#[derive(Debug, Clone, PartialEq)]
pub struct GlobalOptions {
    pub max_overall_download_limit: String,
    pub dir: PathBuf,
    pub max_concurrent_downloads: usize,
}

impl Default for GlobalOptions {
    fn default() -> Self {
        Self {
            max_overall_download_limit: "0".into(),
            dir: PathBuf::from("."),
            max_concurrent_downloads: 5,
        }
    }
}

/// 存储层错误。兼容层统一映射为 JSON-RPC error，`message` 原样透出。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct StoreError(pub String);

impl std::fmt::Display for StoreError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

/// aria2 兼容层所需的最小存储契约。
pub trait TaskStore: Send + Sync {
    fn list(&self) -> Vec<TaskSnapshot>;
    fn get(&self, id: &str) -> Option<TaskSnapshot>;
    fn add(&self, req: AddRequest) -> Result<TaskSnapshot, StoreError>;
    fn pause(&self, id: &str) -> Result<(), StoreError>;
    fn resume(&self, id: &str) -> Result<(), StoreError>;
    fn remove(&self, id: &str) -> Result<(), StoreError>;
    fn pause_all(&self) -> Result<(), StoreError>;
    fn resume_all(&self) -> Result<(), StoreError>;
    fn remove_completed(&self) -> Result<(), StoreError>;
    fn save(&self) -> Result<(), StoreError>;
    fn global_options(&self) -> GlobalOptions;
    fn set_speed_limit(&self, text: &str) -> Result<(), StoreError>;
}

/// 线程安全的内存实现，供测试使用。
#[derive(Debug, Clone, Default)]
pub struct InMemoryStore {
    inner: Arc<Mutex<Inner>>,
}

#[derive(Debug, Default)]
struct Inner {
    tasks: Vec<TaskSnapshot>,
    options: GlobalOptions,
}

impl InMemoryStore {
    pub fn new() -> Self {
        Self::default()
    }

    /// 测试辅助：直接注入一个任务。
    pub fn insert(&self, task: TaskSnapshot) {
        self.inner.lock().unwrap().tasks.push(task);
    }
}

impl TaskStore for InMemoryStore {
    fn list(&self) -> Vec<TaskSnapshot> {
        self.inner.lock().unwrap().tasks.clone()
    }

    fn get(&self, id: &str) -> Option<TaskSnapshot> {
        self.inner
            .lock()
            .unwrap()
            .tasks
            .iter()
            .find(|t| t.id == id)
            .cloned()
    }

    fn add(&self, req: AddRequest) -> Result<TaskSnapshot, StoreError> {
        if req.url.is_empty() {
            return Err(StoreError("empty source URL".into()));
        }
        let dir = req
            .directory
            .clone()
            .unwrap_or_else(|| self.inner.lock().unwrap().options.dir.clone());
        let file_name = req.name.clone().unwrap_or_else(|| {
            siphon_protocols::uri::Uri::parse_opt(&req.url)
                .map(|u| u.last_path_component())
                .unwrap_or_else(|| "download".into())
        });
        let task = TaskSnapshot {
            id: uuid::Uuid::new_v4().to_string(),
            state: DownloadState::Pending,
            source: req.url.clone(),
            destination: dir.join(file_name),
            progress: DownloadProgress {
                downloaded_bytes: 0,
                total_bytes: 0,
                speed_bytes_per_sec: 0,
                connected_peers: 0,
                uploaded_bytes: None,
                upload_speed_bytes_per_sec: None,
            },
            error: None,
            origin: Some(req.url),
        };
        self.inner.lock().unwrap().tasks.push(task.clone());
        Ok(task)
    }

    fn pause(&self, id: &str) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        let task = inner
            .tasks
            .iter_mut()
            .find(|t| t.id == id)
            .ok_or_else(|| StoreError(format!("task {id} not found")))?;
        if task.state == DownloadState::Active || task.state == DownloadState::Pending {
            task.state = DownloadState::Paused;
        }
        Ok(())
    }

    fn resume(&self, id: &str) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        let task = inner
            .tasks
            .iter_mut()
            .find(|t| t.id == id)
            .ok_or_else(|| StoreError(format!("task {id} not found")))?;
        if task.state == DownloadState::Paused {
            task.state = DownloadState::Pending;
        }
        Ok(())
    }

    fn remove(&self, id: &str) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        let task = inner
            .tasks
            .iter_mut()
            .find(|t| t.id == id)
            .ok_or_else(|| StoreError(format!("task {id} not found")))?;
        task.state = DownloadState::Removed;
        Ok(())
    }

    fn pause_all(&self) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        for t in &mut inner.tasks {
            if t.state == DownloadState::Active || t.state == DownloadState::Pending {
                t.state = DownloadState::Paused;
            }
        }
        Ok(())
    }

    fn resume_all(&self) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        for t in &mut inner.tasks {
            if t.state == DownloadState::Paused {
                t.state = DownloadState::Pending;
            }
        }
        Ok(())
    }

    fn remove_completed(&self) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        inner.tasks.retain(|t| {
            !matches!(
                t.state,
                DownloadState::Completed | DownloadState::Error | DownloadState::Removed
            )
        });
        Ok(())
    }

    fn save(&self) -> Result<(), StoreError> {
        Ok(())
    }

    fn global_options(&self) -> GlobalOptions {
        self.inner.lock().unwrap().options.clone()
    }

    fn set_speed_limit(&self, text: &str) -> Result<(), StoreError> {
        self.inner
            .lock()
            .unwrap()
            .options
            .max_overall_download_limit = text.to_owned();
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn task(id: &str, state: DownloadState) -> TaskSnapshot {
        TaskSnapshot {
            id: id.into(),
            state,
            source: "https://example.com/f.bin".into(),
            destination: PathBuf::from("/downloads/f.bin"),
            progress: DownloadProgress {
                downloaded_bytes: 0,
                total_bytes: 0,
                speed_bytes_per_sec: 0,
                connected_peers: 0,
                uploaded_bytes: None,
                upload_speed_bytes_per_sec: None,
            },
            error: None,
            origin: None,
        }
    }

    #[test]
    fn add_derives_name_from_url_and_assigns_uuid() {
        let store = InMemoryStore::new();
        let added = store
            .add(AddRequest {
                url: "https://example.com/path/f.bin".into(),
                ..Default::default()
            })
            .unwrap();
        assert_eq!(added.destination.file_name().unwrap(), "f.bin");
        assert_eq!(added.id.len(), 36, "UUID 带连字符");
        assert_eq!(added.state, DownloadState::Pending);
    }

    #[test]
    fn state_transitions_follow_store_rules() {
        let store = InMemoryStore::new();
        let t = task("x", DownloadState::Active);
        store.insert(t);
        store.pause("x").unwrap();
        assert_eq!(store.get("x").unwrap().state, DownloadState::Paused);
        store.resume("x").unwrap();
        assert_eq!(store.get("x").unwrap().state, DownloadState::Pending);
        assert!(store.pause("missing").is_err());
    }
}
