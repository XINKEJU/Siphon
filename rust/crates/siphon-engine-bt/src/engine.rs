//! librqbit 会话封装：同步 API，内部自带 tokio 运行时。
//!
//! 与 `macos/Sources/Siphon/Engines/Torrent/TorrentBackend.swift` 的
//! `TorrentBackend` 协议对应：添加（磁力 / 种子文件）、暂停 / 继续、快照、
//! 文件选择、删除。Swift 侧由 aria2 的 JSON-RPC 承接，Rust 侧改由 librqbit
//! 直接在进程内承接，不再依赖外部进程。
//!
//! # 阻塞语义
//!
//! 所有方法都是同步的：内部把 librqbit 的 future 交给私有运行时执行。
//! [`BtEngine::add_magnet`] 会等到元数据解析完成才返回（与 librqbit
//! `add_torrent` 的行为一致）；没有可用对端时会一直等待，调用方应放在工作线程。

use std::collections::HashSet;
use std::net::{Ipv6Addr, SocketAddr};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;

use librqbit::api::TorrentIdOrHash;
use librqbit::{
    AddTorrent, AddTorrentOptions, Api, DhtSessionConfig, ListenerOptions, Magnet, ManagedTorrent,
    Session, SessionOptions, SessionPersistenceConfig, TorrentStatsState,
};

/// 9.1 起 `torrent_state` 模块私有，`ManagedTorrentHandle` 不再从根导出。
/// 它本身只是 `Arc<ManagedTorrent>` 的别名，这里用公开类型重建等价别名。
type ManagedTorrentHandle = Arc<ManagedTorrent>;

use crate::error::BtError;
use crate::model::{TorrentFile, TorrentPeer, TorrentSnapshot, TorrentState, TorrentTracker};

/// 引擎配置。
#[derive(Debug, Clone)]
pub struct BtConfig {
    /// 默认落盘目录，不存在时会创建。
    pub download_dir: PathBuf,
    /// 是否启用 DHT。测试与内网场景可关闭。
    pub dht: bool,
    /// 是否与 tracker 通信。
    pub trackers: bool,
    /// 是否启用局域网 LSD 发现。默认关闭，避免测试环境的多播噪声。
    pub local_discovery: bool,
    /// 监听地址；`None` 表示不监听入站连接。端口填 0 由系统分配。
    pub listen: Option<SocketAddr>,
    /// 只使用 IPv4。
    pub ipv4_only: bool,
    /// 会话持久化目录；`None` 表示不落盘恢复列表。
    pub persistence: Option<PathBuf>,
    /// tokio 工作线程数；`None` 使用库默认值。
    pub worker_threads: Option<usize>,
}

impl BtConfig {
    /// 以落盘目录创建默认配置：启用 DHT 与 tracker，随机端口监听。
    pub fn new(download_dir: impl Into<PathBuf>) -> Self {
        Self {
            download_dir: download_dir.into(),
            dht: true,
            trackers: true,
            local_discovery: false,
            listen: Some((Ipv6Addr::UNSPECIFIED, 0).into()),
            ipv4_only: false,
            persistence: None,
            worker_threads: Some(2),
        }
    }
}

/// 添加种子时的选项。
#[derive(Debug, Clone, Default)]
pub struct AddOptions {
    /// 添加后保持暂停（仍会校验已有数据 / 解析元数据）。
    pub paused: bool,
    /// 允许覆盖已存在的文件；做种已有数据时必须为 `true`。
    pub overwrite: bool,
    /// 只下载指定下标的文件；`None` 表示全部。
    pub only_files: Option<Vec<usize>>,
    /// 初始对端，常用于内网或测试直连。
    pub initial_peers: Vec<SocketAddr>,
}

/// 会话内某个种子的句柄。
#[derive(Clone)]
pub struct TorrentHandle {
    handle: ManagedTorrentHandle,
}

impl TorrentHandle {
    fn new(handle: ManagedTorrentHandle) -> Self {
        Self { handle }
    }

    /// 会话内自增 id。
    pub fn id(&self) -> usize {
        self.handle.id()
    }

    /// 40 位十六进制 info hash。
    pub fn info_hash(&self) -> String {
        self.handle.info_hash().as_string()
    }

    /// 种子名；元数据未就绪时为 `None`。
    pub fn name(&self) -> Option<String> {
        self.handle.name()
    }
}

impl std::fmt::Debug for TorrentHandle {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("TorrentHandle")
            .field("id", &self.id())
            .field("info_hash", &self.info_hash())
            .finish()
    }
}

/// BitTorrent 引擎。
pub struct BtEngine {
    // 字段顺序即析构顺序：先停会话，再关运行时。
    session: Arc<Session>,
    runtime: tokio::runtime::Runtime,
    download_dir: PathBuf,
}

impl std::fmt::Debug for BtEngine {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("BtEngine")
            .field("download_dir", &self.download_dir)
            .field("listen_addr", &self.listen_addr())
            .finish()
    }
}

impl BtEngine {
    /// 创建会话并启动内部运行时。
    pub fn new(config: BtConfig) -> Result<Self, BtError> {
        std::fs::create_dir_all(&config.download_dir)?;

        let mut builder = tokio::runtime::Builder::new_multi_thread();
        builder.enable_all();
        if let Some(workers) = config.worker_threads {
            builder.worker_threads(workers.max(1));
        }
        let runtime = builder
            .build()
            .map_err(|e| BtError::Runtime(e.to_string()))?;

        let options = SessionOptions {
            dht: config.dht.then_some(DhtSessionConfig {
                bootstrap_addrs: None,
                port: None,
                // 默认不写系统配置目录；需要恢复列表时用 `persistence`。
                persistence: None,
            }),
            disable_trackers: !config.trackers,
            disable_local_service_discovery: !config.local_discovery,
            persistence: config
                .persistence
                .as_ref()
                .map(|folder| SessionPersistenceConfig::Json {
                    folder: Some(folder.clone()),
                }),
            listen: config.listen.map(|addr| ListenerOptions {
                listen_addr: addr,
                ipv4_only: addr.is_ipv4(),
                ..Default::default()
            }),
            ipv4_only: config.ipv4_only,
            runtime_worker_threads: config.worker_threads,
            ..Default::default()
        };

        let session = runtime
            .block_on(Session::new_with_opts(config.download_dir.clone(), options))
            .map_err(|e| BtError::Session(format!("{e:#}")))?;

        Ok(Self {
            session,
            runtime,
            download_dir: config.download_dir,
        })
    }

    /// 默认落盘目录。
    pub fn download_dir(&self) -> &Path {
        &self.download_dir
    }

    /// 实际监听地址；未启用监听时为 `None`。
    pub fn listen_addr(&self) -> Option<SocketAddr> {
        self.session.listen_addr()
    }

    /// 当前会话中的所有种子句柄，按 id 升序。
    pub fn handles(&self) -> Vec<TorrentHandle> {
        let mut handles = self.session.with_torrents(|torrents| {
            torrents
                .map(|(_, handle)| TorrentHandle::new(handle.clone()))
                .collect::<Vec<_>>()
        });
        handles.sort_by_key(|h| h.id());
        handles
    }

    /// 按会话 id 查找句柄。
    pub fn get(&self, id: usize) -> Option<TorrentHandle> {
        self.session
            .get(TorrentIdOrHash::Id(id))
            .map(TorrentHandle::new)
    }

    /// 添加磁力链接。元数据解析完成前会阻塞。
    pub fn add_magnet(&self, url: &str, options: AddOptions) -> Result<TorrentSnapshot, BtError> {
        let url = url.trim();
        if !url.starts_with("magnet:") || Magnet::parse(url).is_err() {
            return Err(BtError::InvalidMagnet(url.to_owned()));
        }
        self.add(AddTorrent::from_url(url), options)
    }

    /// 添加 `.torrent` 文件内容。
    pub fn add_torrent_file(
        &self,
        bytes: Vec<u8>,
        options: AddOptions,
    ) -> Result<TorrentSnapshot, BtError> {
        if bytes.is_empty() {
            return Err(BtError::Torrent("种子文件为空".into()));
        }
        self.add(AddTorrent::from_bytes(bytes), options)
    }

    fn add(&self, add: AddTorrent<'_>, options: AddOptions) -> Result<TorrentSnapshot, BtError> {
        let add_options = AddTorrentOptions {
            paused: options.paused,
            overwrite: options.overwrite,
            only_files: options.only_files,
            initial_peers: (!options.initial_peers.is_empty()).then_some(options.initial_peers),
            ..Default::default()
        };

        let response = self
            .runtime
            .block_on(self.session.add_torrent(add, Some(add_options)))
            .map_err(|e| BtError::Torrent(format!("{e:#}")))?;

        let handle = response
            .into_handle()
            .ok_or_else(|| BtError::Torrent("种子只被列出，未加入会话".into()))?;
        Ok(self.snapshot_of(&TorrentHandle::new(handle)))
    }

    /// 单个种子的快照。
    pub fn snapshot(&self, handle: &TorrentHandle) -> TorrentSnapshot {
        self.snapshot_of(handle)
    }

    /// 所有种子的快照，按 id 升序。
    pub fn list(&self) -> Vec<TorrentSnapshot> {
        self.handles()
            .iter()
            .map(|handle| self.snapshot_of(handle))
            .collect()
    }

    /// 暂停下载 / 做种。
    pub fn pause(&self, handle: &TorrentHandle) -> Result<(), BtError> {
        self.runtime
            .block_on(self.session.pause(&handle.handle))
            .map_err(|e| BtError::Torrent(format!("{e:#}")))
    }

    /// 继续下载 / 做种。
    pub fn unpause(&self, handle: &TorrentHandle) -> Result<(), BtError> {
        self.runtime
            .block_on(self.session.unpause(&handle.handle))
            .map_err(|e| BtError::Torrent(format!("{e:#}")))
    }

    /// 从会话移除；`delete_files` 为 `true` 时同时删除已落盘文件。
    pub fn remove(&self, handle: &TorrentHandle, delete_files: bool) -> Result<(), BtError> {
        self.runtime
            .block_on(
                self.session
                    .delete(TorrentIdOrHash::Id(handle.id()), delete_files),
            )
            .map_err(|e| BtError::Torrent(format!("{e:#}")))
    }

    /// 重新选择要下载的文件。至少传一个下标；传全部下标等价于全选。
    pub fn select_files(&self, handle: &TorrentHandle, indexes: &[usize]) -> Result<(), BtError> {
        if indexes.is_empty() {
            return Err(BtError::EmptySelection);
        }
        let set: HashSet<usize> = indexes.iter().copied().collect();
        self.runtime
            .block_on(self.session.update_only_files(&handle.handle, &set))
            .map_err(|e| BtError::Torrent(format!("{e:#}")))
    }

    /// 阻塞等待任务完成（所有选中文件就绪），超时返回 [`BtError::Timeout`]。
    pub fn wait_until_completed(
        &self,
        handle: &TorrentHandle,
        timeout: Duration,
    ) -> Result<(), BtError> {
        let waited = tokio::time::timeout(timeout, handle.handle.wait_until_completed());
        match self.runtime.block_on(waited) {
            Ok(Ok(())) => Ok(()),
            Ok(Err(e)) => Err(BtError::Torrent(format!("{e:#}"))),
            Err(_) => Err(BtError::Timeout(timeout)),
        }
    }

    fn snapshot_of(&self, handle: &TorrentHandle) -> TorrentSnapshot {
        let inner = &handle.handle;
        let stats = inner.stats();
        let only_files = inner.only_files();
        let metadata = inner.with_metadata(|meta| meta.clone()).ok();

        let mut files = Vec::new();
        if let Some(metadata) = &metadata {
            for (index, info) in metadata.file_infos.iter().enumerate() {
                let length = info.len;
                let completed = stats
                    .file_progress
                    .get(index)
                    .copied()
                    .unwrap_or(0)
                    .min(length);
                let selected = only_files
                    .as_ref()
                    .map(|indexes| indexes.contains(&index))
                    .unwrap_or(true);
                files.push(TorrentFile {
                    index,
                    path: info.relative_filename.to_string_lossy().replace('\\', "/"),
                    length,
                    completed,
                    selected,
                });
            }
        }

        let mut trackers: Vec<TorrentTracker> = inner
            .shared()
            .trackers
            .iter()
            .map(|url| TorrentTracker {
                url: url.to_string(),
                status: "unknown".into(),
            })
            .collect();
        trackers.sort_by(|a, b| a.url.cmp(&b.url));

        let state = match stats.state {
            TorrentStatsState::Initializing { .. } => TorrentState::Initializing,
            TorrentStatsState::Live => TorrentState::Live,
            TorrentStatsState::Paused => TorrentState::Paused,
            TorrentStatsState::Error => TorrentState::Error,
        };

        let downloaded = stats.progress_bytes;
        let total_size = if stats.total_bytes > 0 {
            stats.total_bytes
        } else {
            files.iter().map(|file| file.length).sum()
        };
        let live = stats.live.as_ref();

        TorrentSnapshot {
            id: inner.id(),
            info_hash: inner.info_hash().as_string(),
            name: inner.name().unwrap_or_default(),
            output_folder: inner.output_folder().to_path_buf(),
            state,
            error: stats.error,
            finished: stats.finished,
            total_size,
            downloaded,
            uploaded: stats.uploaded_bytes,
            download_speed: live.map(|l| l.download_speed.as_bytes()).unwrap_or(0),
            upload_speed: live.map(|l| l.upload_speed.as_bytes()).unwrap_or(0),
            progress: TorrentSnapshot::progress_of(downloaded, total_size),
            files,
            peers: self.peers_of(inner),
            trackers,
        }
    }

    /// 对端列表来自 `Api::api_peer_stats`；非 live 状态（暂停 / 初始化）返回空。
    fn peers_of(&self, handle: &ManagedTorrentHandle) -> Vec<TorrentPeer> {
        let api = Api::new(self.session.clone(), None);
        let Ok(snapshot) = api.api_peer_stats(TorrentIdOrHash::Id(handle.id()), Default::default())
        else {
            return Vec::new();
        };

        let mut peers: Vec<TorrentPeer> = snapshot
            .peers
            .into_iter()
            .map(|(address, stats)| TorrentPeer {
                id: address.clone(),
                address,
                client: stats.client_name.unwrap_or_default(),
                downloaded: stats.counters.fetched_bytes,
                uploaded: stats.counters.uploaded_bytes,
                state: stats.state.to_string(),
            })
            .collect();
        peers.sort_by(|a, b| a.address.cmp(&b.address));
        peers
    }
}
