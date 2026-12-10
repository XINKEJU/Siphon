//! BitTorrent adapter：会话式引擎接进统一抽象层。
//!
//! 与 [`crate::blocking`] 的四个引擎不同，BT 没有「一次调用跑到底」——
//! `add_*` 立刻返回种子句柄，传输在 librqbit 的 runtime 里推进。因此这里的
//! 形状是：**提交 → 拿句柄 → 后台轮询快照发进度**。
//!
//! # 轮询而不是回调
//!
//! librqbit 没有「进度事件」入口，只能查快照。用一个 250 ms 的轮询线程把
//! 快照翻译成 [`EngineEvent`]；代价是每秒 4 次快照查询（每次都很轻），
//! 换来的是与其它引擎完全一致的上报时序。
//!
//! # 暂停/恢复直接映射
//!
//! `pause` → `BtEngine::pause`，`resume` → `unpause`。不需要取消再重提，
//! 这正是会话式引擎的优势：进度状态由引擎自己守着。

use std::collections::BTreeMap;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use siphon_core::engine::{
    Capabilities, Capability, DownloadEngine, EngineError, EngineHandle, EngineOutcome,
    EngineProgress, EngineSink, EngineTask,
};
use siphon_core::model::DownloadProtocol;
use siphon_engine_bt::{AddOptions, BtConfig, BtEngine, BtError, TorrentHandle, TorrentState};

/// 轮询间隔：每秒 4 次足以让进度条流畅，又不至于把 librqbit 的锁打热。
const POLL_INTERVAL: Duration = Duration::from_millis(250);

struct Slot {
    handle: TorrentHandle,
    task: EngineTask,
    stop: Arc<AtomicBool>,
    poll: Option<JoinHandle<()>>,
}

pub struct BtDriver {
    engine: Arc<BtEngine>,
    slots: Mutex<BTreeMap<u64, Slot>>,
    next_token: AtomicU64,
}

impl BtDriver {
    pub fn new(config: BtConfig) -> Result<Self, BtError> {
        Ok(Self {
            engine: Arc::new(BtEngine::new(config)?),
            slots: Mutex::new(BTreeMap::new()),
            next_token: AtomicU64::new(1),
        })
    }

    pub fn engine(&self) -> &Arc<BtEngine> {
        &self.engine
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, BTreeMap<u64, Slot>> {
        self.slots.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// 起轮询线程：把快照翻译成 progress / finished / failed。
    fn spawn_poll(
        engine: Arc<BtEngine>,
        handle: TorrentHandle,
        task: EngineTask,
        stop: Arc<AtomicBool>,
        sink: Arc<dyn EngineSink>,
    ) -> Option<JoinHandle<()>> {
        let id = task.id.clone();
        thread::Builder::new()
            .name("siphon-bt-poll".into())
            .spawn(move || {
                loop {
                    if stop.load(Ordering::Relaxed) {
                        return;
                    }
                    let snapshot = engine.snapshot(&handle);
                    if snapshot.state == TorrentState::Error {
                        let message = snapshot
                            .error
                            .clone()
                            .unwrap_or_else(|| "BT 引擎报告错误".to_owned());
                        sink.failed(&id, EngineError::Failed(message));
                        return;
                    }
                    if snapshot.finished {
                        sink.finished(
                            &id,
                            EngineOutcome {
                                total: snapshot.total_size as i64,
                                downloaded: snapshot.downloaded as i64,
                                // 种子在会话内续接：有已下载字节就算续传。
                                resumed: snapshot.downloaded > 0,
                                peak_connections: 0,
                            },
                        );
                        return;
                    }
                    sink.progress(
                        &id,
                        EngineProgress {
                            downloaded: snapshot.downloaded as i64,
                            total: snapshot.total_size as i64,
                            uploaded: snapshot.uploaded as i64,
                            speed: snapshot.download_speed as i64,
                        },
                    );
                    thread::sleep(POLL_INTERVAL);
                }
            })
            .ok()
    }

    /// 任务来源 → 引擎入口。只有两种合法形态，其余明确拒绝。
    fn add(&self, task: &EngineTask) -> Result<TorrentHandle, EngineError> {
        let options = AddOptions {
            paused: false,
            overwrite: true,
            only_files: None,
            initial_peers: Vec::new(),
        };
        let snapshot = if task.source.starts_with("magnet:") {
            self.engine
                .add_magnet(&task.source, options)
                .map_err(map_bt_error)?
        } else {
            // 本地 .torrent 文件。HTTP 上的 .torrent 需要先下载，属于上层编排，
            // 不在这里偷偷发一次网络请求。
            let bytes = std::fs::read(&task.source).map_err(|error| {
                EngineError::Failed(format!(
                    "BT 只接受 magnet 链接或本地 .torrent 文件；读取 {} 失败：{error}",
                    task.source
                ))
            })?;
            self.engine
                .add_torrent_file(bytes, options)
                .map_err(map_bt_error)?
        };
        self.engine.get(snapshot.id).ok_or_else(|| {
            EngineError::Failed(format!("BT 引擎未能交出句柄（id={}）", snapshot.id))
        })
    }
}

impl DownloadEngine for BtDriver {
    fn name(&self) -> &'static str {
        "bt"
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        matches!(
            protocol,
            DownloadProtocol::Bittorrent | DownloadProtocol::Magnet | DownloadProtocol::Metalink
        )
    }

    fn capabilities(&self) -> Capabilities {
        Capabilities::none().with(Capability::BtInboundPort)
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        let handle = self.add(&task)?;
        let token = self.next_token.fetch_add(1, Ordering::Relaxed);
        let stop = Arc::new(AtomicBool::new(false));
        let poll = Self::spawn_poll(
            Arc::clone(&self.engine),
            handle.clone(),
            task.clone(),
            Arc::clone(&stop),
            sink,
        );
        self.lock().insert(
            token,
            Slot {
                handle,
                task,
                stop,
                poll,
            },
        );
        Ok(EngineHandle::new("bt", token))
    }

    fn pause(&self, handle: &EngineHandle) -> Result<(), EngineError> {
        let (torrent, stop, poll) = {
            let mut slots = self.lock();
            let slot = slots
                .get_mut(&handle.token)
                .ok_or(EngineError::UnknownHandle(handle.token))?;
            slot.stop.store(true, Ordering::SeqCst);
            (
                slot.handle.clone(),
                Arc::clone(&slot.stop),
                slot.poll.take(),
            )
        };
        let _ = stop;
        // 先停轮询再暂停引擎：反过来的话，最后一帧快照可能把 Paused 报成失败。
        if let Some(poll) = poll {
            let _ = poll.join();
        }
        self.engine.pause(&torrent).map_err(map_bt_error)
    }

    fn resume(&self, handle: &EngineHandle, sink: Arc<dyn EngineSink>) -> Result<(), EngineError> {
        let (torrent, task) = {
            let slots = self.lock();
            let slot = slots
                .get(&handle.token)
                .ok_or(EngineError::UnknownHandle(handle.token))?;
            (slot.handle.clone(), slot.task.clone())
        };
        self.engine.unpause(&torrent).map_err(map_bt_error)?;
        let stop = Arc::new(AtomicBool::new(false));
        let poll = Self::spawn_poll(
            Arc::clone(&self.engine),
            torrent,
            task,
            Arc::clone(&stop),
            sink,
        );
        let mut slots = self.lock();
        if let Some(slot) = slots.get_mut(&handle.token) {
            slot.stop = stop;
            slot.poll = poll;
        }
        Ok(())
    }

    fn remove(&self, handle: &EngineHandle, delete_partial: bool) -> Result<(), EngineError> {
        let _ = self.pause(handle);
        let slot = self.lock().remove(&handle.token);
        if let Some(slot) = slot {
            self.engine
                .remove(&slot.handle, delete_partial)
                .map_err(map_bt_error)?;
        }
        Ok(())
    }

    fn segments(&self, _handle: &EngineHandle) -> Vec<siphon_core::engine::SegmentView> {
        // BT 的「分段」是 piece，与 HTTP 的字节区间语义不同，不做假映射。
        Vec::new()
    }
}

fn map_bt_error(error: BtError) -> EngineError {
    EngineError::Failed(error.to_string())
}
