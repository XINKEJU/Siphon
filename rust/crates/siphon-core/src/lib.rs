//! Siphon 跨平台下载内核。
//!
//! 本 crate 只放**与平台无关**的纯逻辑：任务模型、状态机、持久化契约、
//! 策略判定。平台专有能力（quarantine、whereFroms、钥匙串、挂载）不进这里，
//! 由上层按 `#[cfg(target_os)]` 隔离。
//!
//! 跨端一致性由 `../../shared/contracts/` 的契约文件保证：
//! - `task-record.v1.json`  —— `tasks.json` 的行形状（**与内存模型不同**，见 `model::TaskRecord`）
//! - `sidecar.v1.json`      —— 续传 sidecar 形状
//! - `state-machine.v1.md`  —— 六态持久化 / 五态显示的投影与转移守卫
//! - `aria2-rpc.v1.md`      —— 对外 24 个 aria2 兼容方法的语义
//!
//! 另有 `../../shared/specs/speed_limit_recent_cases.tsv` —— 三端共享的
//! 「最近自定义限速」规则夹具，由 [`speed_limit_recent`] 的测试逐条跑通。

pub mod browser_capture;
pub mod checksum_policy;
pub mod civil;
pub mod command_registry;
pub mod engine;
pub mod local_auth;
pub mod mdm_contract;
pub mod model;
pub mod options;
pub mod preference_keys;
pub mod product;
pub mod scheduler;
pub mod seed;
pub mod speed_limit_recent;
pub mod speed_policy;
pub mod state;
pub mod store;
pub mod task_policy;
pub mod throttle;
pub mod trackers;
pub mod transfer_stats;

pub use engine::{
    Capabilities, Capability, DownloadEngine, EngineError, EngineHandle, EngineOutcome,
    EngineProgress, EngineRegistry, EngineSink, EngineTask, SegmentView,
};
pub use model::{DownloadProgress, DownloadProtocol, TaskRecord, TransportKind};
pub use scheduler::{QueueSpec, QueueTable, Scheduler};
pub use seed::{SeedGoal, SeedStop};
pub use speed_policy::{
    LimitText, LimitTextError, check_limit_text, format_limit_text, parse_limit_text,
};
pub use state::{DownloadState, MdmStatus, StateError, Transition};
pub use store::{LoadReport, SaveReport, StoreError, TaskStore};

/// 契约版本。读取到不匹配的版本时必须拒绝，而不是猜测。
pub const TASK_RECORD_CONTRACT: &str = "task-record.v1";
pub const SIDECAR_CONTRACT: &str = "sidecar.v1";
