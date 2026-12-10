//! Siphon 原生分段 HTTP 引擎。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/`（19 个文件 / 2,711 行）。
//! 本 crate 分两层：
//!
//! - **纯算法层**（与平台无关、可离线测试）：
//!   [`segment`] 动态分段 + work-stealing、[`throttle`] 令牌桶限速（已下沉到
//!   `siphon-core`，本地导入引擎也要用）、
//!   [`advisor`] 连接数建议、[`size_plan`] 原地扩容、[`sidecar`] 续传状态。
//! - **传输层**（见 [`engine`]）：Range 探测、多 worker 并发、pwrite 落盘、
//!   校验和、原子改名。
//!
//! 跨端一致性由 `../../shared/contracts/sidecar.v1.json` 保证：
//! Swift / C# / Rust 三端必须能互相迁移未完成的下载。

pub mod advisor;
pub mod checksum;
pub mod completion;
pub mod disk_guard;
pub mod domain_conn;
pub mod engine;
pub mod host_health;
pub mod mirror;
pub mod net_failure;
pub mod piece_repair;
pub mod segment;
pub mod sidecar;
pub mod size_plan;

// 令牌桶是跨引擎的通用原语，实现放在 `siphon-core`，这里只做路径再导出。
pub use siphon_core::throttle;

pub use advisor::{Advice, SegmentAdvisor};
pub use checksum::{Algorithm, ChecksumError, ChecksumSpec};
pub use completion::{Evidence, failure as completion_failure};
pub use disk_guard::{ensure_capacity, required_bytes};
pub use domain_conn::DomainConnPolicy;
pub use engine::{
    DownloadEngine, DownloadOutcome, DownloadRequest, EngineError, ProbeInfo, ProgressFn,
};
pub use host_health::HostHealthStore;
pub use mirror::{MirrorEndpoint, MirrorSelector, pick_endpoint};
pub use net_failure::NetFailure;
pub use piece_repair::{MAX_REPAIR_ROUNDS, bad_piece_ranges};
pub use segment::{Part, SegmentCoordinator, SegmentFailure, SegmentSnapshot, UNKNOWN_END};
pub use sidecar::{Sidecar, SidecarError, SidecarSaver};
pub use size_plan::SizePlan;
pub use throttle::TokenBucket;

/// sidecar 契约版本。读取到不匹配的版本必须拒绝，而不是猜测。
pub const SIDECAR_CONTRACT: &str = "sidecar.v1";
