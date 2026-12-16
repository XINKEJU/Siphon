//! 组合根：把五个引擎接到 [`siphon_core`] 的统一抽象层上。
//!
//! # 这一层为什么存在
//!
//! 引擎 crate 之间互不认识，`siphon-core` 也不依赖任何引擎（否则核心会被
//! 五个协议实现绑死）。真正把「任务 → 引擎」连起来的地方**只有这里**：
//!
//! ```text
//!   siphon-core（任务模型 / 状态机 / 存储 / 调度 / 引擎 trait）
//!        ^                                   ^
//!        | 实现 trait                        | 使用 trait 对象
//!   siphon-runtime  ─────────────────────────┘
//!        |
//!        +── siphon-engine-http / stream / ed2k / external / bt
//! ```
//!
//! # 两种形态
//!
//! - [`BlockingDriver`]：HTTP、HLS/DASH、eD2K、curl —— 一次调用跑到底，
//!   暂停靠取消标志；
//! - [`BtDriver`]：会话式，提交拿到句柄，后台轮询快照发进度。
//!
//! 两者实现同一个 [`siphon_core::engine::DownloadEngine`]，因此在调度器眼里
//! 没有区别 —— 这正是抽象层要买到的东西。
//!
//! # 能力边界的诚实做法
//!
//! [`adapters::default_registry`] 不注册 SFTP / SCP / rsync / SMB / NFS / AFP
//! 的引擎（`siphon-engine-ssh` 尚未实现），也不注册本地文件与播放列表引擎。
//! 因此 `EngineRegistry::can_accept` 对这些协议返回 `false` —— 浏览器接管前
//! 能拿到诚实的「不接受」，而不是先答应再失败。
//!
//! # 预解析：`siphon_protocols::normalize` + [`HttpFetcher`]
//!
//! 用户粘贴的是「链接」，不一定是「文件」。站点适配器（Google Drive、MediaFire…）、
//! 播放列表、Metalink 都在 `normalize` 里降解成朴素 URL + 头部 + 元数据，
//! 网络访问由 [`HttpFetcher`] 提供（协议层自身零 I/O，因此可离线测试）。
//!
//! ```
//! use siphon_protocols::{NoFetcher, Settings, normalize};
//! use std::collections::BTreeMap;
//!
//! // 未认领的 host 原样透传，不需要网络。
//! let reqs = normalize(
//!     "https://example.com/a.zip",
//!     &BTreeMap::new(),
//!     &Settings::default(),
//!     &NoFetcher,
//! )
//! .unwrap();
//! assert_eq!(reqs.len(), 1);
//! assert_eq!(reqs[0].url.to_string(), "https://example.com/a.zip");
//! ```
//!
//! 真实路径把 `NoFetcher` 换成 `HttpFetcher::new()`；认领的 host 会额外发一次
//! 页面请求（上限 16 MiB），失败**报告**而不是排个死任务。
//!
//! 这条链路已经接进 [`DownloadManager::add_url`]：一个输入可以产出多条任务
//! （播放列表 / Metalink / Gofile 多文件），命名与落点由 [`naming`] 负责
//! （净化远端名字、同名不覆盖、大小写不敏感）。

pub mod adapters;
pub mod blocking;
pub mod bt;
pub mod control_backend;
pub mod cookie_jar;
pub mod credentials;
pub mod debrid_service;
pub mod fetch;
pub mod manager;
pub mod naming;
pub mod probe;
pub mod proxy;
pub mod settings;
pub mod system_proxy;
pub mod task_events;
pub mod task_store;

pub use adapters::{
    curl_driver, default_registry, ed2k_driver, gallerydl_driver, gallerydl_driver_with,
    http_driver, local_driver, stream_driver, system_driver, system_driver_with,
    system_driver_with_tools, ytdlp_driver, ytdlp_driver_with,
};
pub use blocking::{BlockingDriver, ProgressFn, remove_sidecars};
pub use bt::BtDriver;
pub use control_backend::ControlFace;
pub use cookie_jar::CookieJar;
pub use fetch::HttpFetcher;
pub use manager::{DownloadManager, LimitChange, ManagerConfig, ManagerError};
pub use naming::{sanitize_file_name, unique_destination};
pub use probe::HttpProbe;
pub use proxy::{ProxyRouter, SharedProxy};
pub use settings::PersistedSettings;
pub use system_proxy::Discovered;
pub use task_store::ManagerStore;
// 预解析入口的再导出：调用方（CLI / REST / UI）不必直接依赖 siphon-protocols。
pub use siphon_protocols::{
    FetchError, Fetcher, NoFetcher, NormalizeError, NormalizedRequest, Settings, normalize,
};
