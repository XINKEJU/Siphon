//! 阻塞式引擎的驱动：把「调用即占线程直到跑完」的引擎，包成
//! `submit → 句柄 → 回调` 的统一形态。
//!
//! HTTP、HLS/DASH、eD2K、外部工具四个引擎都是这个形态：一次调用阻塞到底，
//! 只能靠取消标志中途停下。BT 不是（会话式），另有专门的 adapter。
//!
//! # 暂停是靠取消实现的
//!
//! `pause` 置取消标志、然后**等线程真正退出**才返回。这一点必须如此：
//! 只置标志就返回，上层会把任务标成 `Paused` 而线程还在写盘，
//! 是数据损坏的经典来源。
//!
//! 代价是 `pause` 会阻塞到下一次读循环检查点（HTTP 的一大块数据读完后）。
//! 引擎侧有读超时，所以最坏情况是几秒而不是无限期。
//!
//! # 续传由引擎自己负责
//!
//! `resume` 不搬运任何字节，只是用同一个 [`EngineTask`] 重新提交；能不能接着下
//! 取决于该引擎自己的 sidecar / `--continue`。因此：
//!
//! - HTTP / HLS-DASH：有 sidecar，续传成立；
//! - curl / yt-dlp：靠 `--continue` 与已存在文件；
//! - **scp 家族不支持续传**（引擎自己会从头再来）。

use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::thread::{self, JoinHandle};

use siphon_core::engine::{
    Capabilities, DownloadEngine, EngineError, EngineHandle, EngineOutcome, EngineProgress,
    EngineSink, EngineTask,
};
use siphon_core::model::DownloadProtocol;

/// 引擎进度回调，形状与 `siphon-engine-http::ProgressFn` 一致。
pub type ProgressFn = Arc<dyn Fn(i64, i64) + Send + Sync>;

/// 一次阻塞下载：拿到任务与取消标志，跑到结束或取消。
type RunFn = dyn Fn(&EngineTask, &Arc<AtomicBool>, &ProgressFn) -> Result<EngineOutcome, EngineError>
    + Send
    + Sync;

/// 删除任务时的额外清理（`.part`、sidecar 等）。默认不删。
type CleanupFn = dyn Fn(&EngineTask) + Send + Sync;

struct Slot {
    cancel: Arc<AtomicBool>,
    task: EngineTask,
    join: Option<JoinHandle<()>>,
}

impl Slot {
    fn is_running(&self) -> bool {
        self.join.is_some()
    }
}

/// 把一个阻塞式引擎包装成 [`DownloadEngine`]。
pub struct BlockingDriver {
    name: &'static str,
    protocols: Vec<DownloadProtocol>,
    capabilities: Capabilities,
    run: Arc<RunFn>,
    cleanup: Option<Arc<CleanupFn>>,
    slots: Mutex<BTreeMap<u64, Slot>>,
    next_token: AtomicU64,
}

impl BlockingDriver {
    pub fn new(
        name: &'static str,
        protocols: Vec<DownloadProtocol>,
        capabilities: Capabilities,
        run: impl Fn(&EngineTask, &Arc<AtomicBool>, &ProgressFn) -> Result<EngineOutcome, EngineError>
        + Send
        + Sync
        + 'static,
    ) -> Self {
        Self {
            name,
            protocols,
            capabilities,
            run: Arc::new(run),
            cleanup: None,
            slots: Mutex::new(BTreeMap::new()),
            next_token: AtomicU64::new(1),
        }
    }

    /// 设置 `remove(delete_partial = true)` 时执行的清理。
    #[must_use]
    pub fn with_cleanup(mut self, cleanup: impl Fn(&EngineTask) + Send + Sync + 'static) -> Self {
        self.cleanup = Some(Arc::new(cleanup));
        self
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, BTreeMap<u64, Slot>> {
        self.slots.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn spawn(
        &self,
        cancel: &Arc<AtomicBool>,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<JoinHandle<()>, EngineError> {
        let run = Arc::clone(&self.run);
        let cancel = Arc::clone(cancel);
        let id = task.id.clone();
        let progress: ProgressFn = {
            let id = id.clone();
            let sink = Arc::clone(&sink);
            Arc::new(move |downloaded: i64, total: i64| {
                sink.progress(
                    &id,
                    EngineProgress {
                        downloaded,
                        total,
                        uploaded: 0,
                        // 引擎只报 (已下, 总量)；速度由上层按时间差算，
                        // 这里填 0 而不是编一个数。
                        speed: 0,
                    },
                );
            })
        };
        thread::Builder::new()
            .name(format!("siphon-{}", self.name))
            .spawn(move || match run(&task, &cancel, &progress) {
                Ok(outcome) => {
                    // 引擎可能因为取消而提前返回 Ok（curl 就是这样）：统一按
                    // 「停」上报，避免把暂停当成完成。
                    if cancel.load(Ordering::Relaxed) {
                        sink.stopped(&id);
                    } else {
                        sink.finished(&id, outcome);
                    }
                }
                Err(error) if error.is_cancelled() || cancel.load(Ordering::Relaxed) => {
                    sink.stopped(&id);
                }
                Err(error) => sink.failed(&id, error),
            })
            .map_err(|error| EngineError::Unavailable {
                engine: self.name.to_owned(),
                reason: error.to_string(),
            })
    }
}

impl DownloadEngine for BlockingDriver {
    fn name(&self) -> &'static str {
        self.name
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        self.protocols.contains(&protocol)
    }

    fn capabilities(&self) -> Capabilities {
        self.capabilities
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        let token = self.next_token.fetch_add(1, Ordering::Relaxed);
        let cancel = Arc::new(AtomicBool::new(false));
        let join = self.spawn(&cancel, task.clone(), sink)?;
        self.lock().insert(
            token,
            Slot {
                cancel,
                task,
                join: Some(join),
            },
        );
        Ok(EngineHandle::new(self.name, token))
    }

    fn pause(&self, handle: &EngineHandle) -> Result<(), EngineError> {
        let (cancel, join) = {
            let mut slots = self.lock();
            let slot = slots
                .get_mut(&handle.token)
                .ok_or(EngineError::UnknownHandle(handle.token))?;
            cancel_flag(&slot.cancel);
            (Arc::clone(&slot.cancel), slot.join.take())
        };
        let _ = cancel;
        // 必须等线程收尾：否则上层标了 Paused，线程还在写盘。
        if let Some(join) = join {
            let _ = join.join();
        }
        Ok(())
    }

    fn resume(&self, handle: &EngineHandle, sink: Arc<dyn EngineSink>) -> Result<(), EngineError> {
        let task = {
            let slots = self.lock();
            slots
                .get(&handle.token)
                .map(|slot| slot.task.clone())
                .ok_or(EngineError::UnknownHandle(handle.token))?
        };
        let cancel = Arc::new(AtomicBool::new(false));
        let join = self.spawn(&cancel, task, sink)?;
        let mut slots = self.lock();
        let slot = slots
            .get_mut(&handle.token)
            .ok_or(EngineError::UnknownHandle(handle.token))?;
        slot.cancel = cancel;
        slot.join = Some(join);
        Ok(())
    }

    fn remove(&self, handle: &EngineHandle, delete_partial: bool) -> Result<(), EngineError> {
        // 先停；已结束的句柄忽略失败（remove 要幂等）。
        let _ = self.pause(handle);
        let slot = self.lock().remove(&handle.token);
        if let Some(slot) = slot
            && delete_partial
            && let Some(cleanup) = &self.cleanup
        {
            cleanup(&slot.task);
        }
        Ok(())
    }

    fn set_task_speed_limit(
        &self,
        _handle: &EngineHandle,
        _limit: Option<i64>,
    ) -> Result<(), EngineError> {
        // 阻塞引擎的令牌桶在开跑时按 `task.speed_limit` 建好，运行中无法改。
        // 上层在 submit 之前把队列份额写进任务即可（见 manager）。
        Err(EngineError::NotSupported("运行中修改单任务限速"))
    }
}

fn cancel_flag(flag: &Arc<AtomicBool>) {
    flag.store(true, Ordering::SeqCst);
}

/// 运行中句柄的只读视图，供诊断与测试断言。
impl BlockingDriver {
    pub fn running_count(&self) -> usize {
        self.lock().values().filter(|s| s.is_running()).count()
    }

    pub fn tracked_count(&self) -> usize {
        self.lock().len()
    }
}

/// 删除 `path` 以及它的 `.part` 与 sidecar 兄弟文件。
///
/// 只碰与目标同前缀的三个路径，不做通配 —— 误删用户文件比留下垃圾严重得多。
pub fn remove_sidecars(path: &PathBuf) {
    let _ = std::fs::remove_file(path);
    for suffix in [".part", ".siphon-resume.json"] {
        let mut name = path.as_os_str().to_os_string();
        name.push(suffix);
        let _ = std::fs::remove_file(PathBuf::from(name));
    }
}
