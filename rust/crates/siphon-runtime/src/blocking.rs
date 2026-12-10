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
use std::time::Instant;

use siphon_core::engine::{
    Capabilities, DownloadEngine, EngineError, EngineHandle, EngineOutcome, EngineProgress,
    EngineSink, EngineTask,
};
use siphon_core::model::DownloadProtocol;
use siphon_core::throttle::TokenBucket;

/// 引擎进度回调，形状与 `siphon-engine-http::ProgressFn` 一致。
pub type ProgressFn = Arc<dyn Fn(i64, i64) + Send + Sync>;

/// 本次调用独占的令牌桶。驱动建它、引擎用它、`set_task_speed_limit` 改它 ——
/// 三方共享同一个对象是「运行中改限速」能成立的唯一原因：桶的速率是
/// `Mutex` 后面的一个字段，改了下一次 `consume` 就按新值算，不需要重启传输。
pub type Limiter = Arc<TokenBucket>;

/// 一次阻塞下载：拿到任务、取消标志、进度回调与限速桶，跑到结束或取消。
type RunFn = dyn Fn(&EngineTask, &Arc<AtomicBool>, &ProgressFn, &Limiter) -> Result<EngineOutcome, EngineError>
    + Send
    + Sync;

/// 删除任务时的额外清理（`.part`、sidecar 等）。默认不删。
type CleanupFn = dyn Fn(&EngineTask) + Send + Sync;

struct Slot {
    cancel: Arc<AtomicBool>,
    task: EngineTask,
    /// 本任务的令牌桶。引擎用的是同一个对象，所以这里改速率立刻生效。
    limiter: Limiter,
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
    /// 引擎是否真的从传入的 [`Limiter`] 消费令牌。
    ///
    /// 与 `PerTaskLimit` 能力位不是一回事：子进程引擎（curl / yt-dlp /
    /// rsync / scp）的限速是**启动参数**（`--limit-rate` / `--bwlimit` / `-l`），
    /// 它们声明了单任务限速，但没有可就地改的桶，热改必须重启进程。
    live_limit: bool,
    slots: Mutex<BTreeMap<u64, Slot>>,
    next_token: AtomicU64,
}

impl BlockingDriver {
    pub fn new(
        name: &'static str,
        protocols: Vec<DownloadProtocol>,
        capabilities: Capabilities,
        run: impl Fn(
            &EngineTask,
            &Arc<AtomicBool>,
            &ProgressFn,
            &Limiter,
        ) -> Result<EngineOutcome, EngineError>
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
            live_limit: false,
            slots: Mutex::new(BTreeMap::new()),
            next_token: AtomicU64::new(1),
        }
    }

    /// 声明「引擎会从传入的令牌桶取令牌」，从而允许运行中改单任务限速。
    ///
    /// 只有把 `limiter` 真正递进引擎请求的实现才可以调它 —— 否则
    /// `set_task_speed_limit` 会改一个没人读的桶，等于假装限速生效。
    #[must_use]
    pub fn with_live_limit(mut self) -> Self {
        self.live_limit = true;
        self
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
        limiter: Limiter,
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
            .spawn(move || match run(&task, &cancel, &progress, &limiter) {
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
        // 桶在这里建、在这里存：引擎只拿到引用，之后就由本驱动持有，
        // 于是 `set_task_speed_limit` 与传输线程共用同一个对象。
        let limiter = Arc::new(TokenBucket::new(task.speed_limit, Instant::now()));
        let join = self.spawn(&cancel, task.clone(), sink, Arc::clone(&limiter))?;
        self.lock().insert(
            token,
            Slot {
                cancel,
                task,
                limiter,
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
        // 复用原来的桶：暂停期间上层可能改过限速，恢复前先同步一次，
        // 否则「暂停 → 改限速 → 继续」会带着旧速率继续跑。
        let (task, limiter) = {
            let slots = self.lock();
            let slot = slots
                .get(&handle.token)
                .ok_or(EngineError::UnknownHandle(handle.token))?;
            (slot.task.clone(), Arc::clone(&slot.limiter))
        };
        limiter.set_limit(task.speed_limit);
        let cancel = Arc::new(AtomicBool::new(false));
        let join = self.spawn(&cancel, task, sink, limiter)?;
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
        handle: &EngineHandle,
        limit: Option<i64>,
    ) -> Result<(), EngineError> {
        if !self.live_limit {
            // 子进程引擎的限速是命令行参数（`--limit-rate` / `--bwlimit` / `-l`），
            // 改不了运行中的进程；在这里返回成功就等于假装限速生效。
            return Err(EngineError::NotSupported(
                "该引擎的限速是子进程启动参数，运行中不能修改",
            ));
        }
        let mut slots = self.lock();
        let slot = slots
            .get_mut(&handle.token)
            .ok_or(EngineError::UnknownHandle(handle.token))?;
        slot.limiter.set_limit(limit);
        // 同步到任务，恢复或重启时口径一致。
        slot.task.speed_limit = limit;
        Ok(())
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
