//! 状态机：六态持久化 + 五态显示投影。
//!
//! 严格遵循 [`state-machine.v1.md`](../../../shared/contracts/state-machine.v1.md)。
//! 其中 §2.2 的守卫规则是**硬约束**：它们的存在是为了防止引擎的迟到回调
//! 用陈旧索引覆盖用户已经做出的暂停/移除操作。

use serde::{Deserialize, Serialize};
use std::fmt;

/// 持久化 / 引擎层状态。写入 `tasks.json` 的 `state` 字段。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum DownloadState {
    Pending,
    Active,
    Paused,
    Completed,
    Error,
    Removed,
}

impl DownloadState {
    /// 引擎层的终态判定。注意与 [`MdmStatus::is_terminal`] 语义**不同**。
    pub const fn is_terminal(self) -> bool {
        matches!(self, Self::Completed | Self::Removed)
    }

    /// 全部取值，用于校验与枚举遍历。
    pub const ALL: [Self; 6] = [
        Self::Pending,
        Self::Active,
        Self::Paused,
        Self::Completed,
        Self::Error,
        Self::Removed,
    ];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Pending => "pending",
            Self::Active => "active",
            Self::Paused => "paused",
            Self::Completed => "completed",
            Self::Error => "error",
            Self::Removed => "removed",
        }
    }

    /// 解析持久化字符串。未知取值返回 `None` —— 调用方必须拒绝，而不是回退到某个默认值，
    /// 否则一个被手改坏或由更新版本写入的文件会被静默降级解读。
    pub fn parse(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|st| st.as_str() == s)
    }

    /// 用户可见的五态投影（契约 §1.1）。
    pub const fn to_mdm(self) -> MdmStatus {
        match self {
            Self::Pending => MdmStatus::Queued,
            Self::Active => MdmStatus::Downloading,
            Self::Paused | Self::Removed => MdmStatus::Stopped,
            Self::Completed => MdmStatus::Complete,
            Self::Error => MdmStatus::Error,
        }
    }

    /// aria2 兼容面的 `status` 字符串（契约 `aria2-rpc.v1.md` §3.3）。
    ///
    /// 与 [`Self::to_mdm`] 的投影**不同**，不要混用。
    pub const fn to_aria2(self) -> &'static str {
        match self {
            Self::Active => "active",
            Self::Pending => "waiting",
            Self::Paused => "paused",
            Self::Completed => "complete",
            Self::Error => "error",
            Self::Removed => "removed",
        }
    }

    /// 转移是否允许（契约 §2.1）。
    ///
    /// `Removed` 是吸收态：一旦进入不得被任何后续回调改回。
    pub const fn can_transition_to(self, next: Self) -> bool {
        if matches!(self, Self::Removed) {
            return false;
        }
        if matches!(next, Self::Removed) {
            return true;
        }
        matches!(
            (self, next),
            (Self::Pending, Self::Active)
                | (Self::Pending, Self::Error)
                | (Self::Pending, Self::Paused)
                | (Self::Active, Self::Paused)
                | (Self::Active, Self::Completed)
                | (Self::Active, Self::Error)
                | (Self::Active, Self::Pending)
                | (Self::Paused, Self::Pending)
                | (Self::Error, Self::Pending)
                | (Self::Completed, Self::Pending)
        )
    }
}

impl fmt::Display for DownloadState {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

/// 用户可见的五态。列表与进度窗口只显示这五个。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum MdmStatus {
    Queued,
    Downloading,
    Stopped,
    Complete,
    Error,
}

impl MdmStatus {
    /// 界面层终态：**仅** `Complete`。与 [`DownloadState::is_terminal`] 不同。
    pub const fn is_terminal(self) -> bool {
        matches!(self, Self::Complete)
    }

    /// 全部取值，用于校验与枚举遍历。
    pub const ALL: [Self; 5] = [
        Self::Queued,
        Self::Downloading,
        Self::Stopped,
        Self::Complete,
        Self::Error,
    ];

    /// 对外协议（MDM 契约 / aria2 兼容层）使用的字符串。
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Queued => "queued",
            Self::Downloading => "downloading",
            Self::Stopped => "stopped",
            Self::Complete => "complete",
            Self::Error => "error",
        }
    }

    pub fn parse(s: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|st| st.as_str() == s)
    }

    /// 反向映射，**有损**：`Stopped` 只能还原为 `Paused`，无法还原 `Removed`。
    ///
    /// 因此禁止用五态反推持久化状态 —— 五态只用于显示。
    pub const fn to_state(self) -> DownloadState {
        match self {
            Self::Queued => DownloadState::Pending,
            Self::Downloading => DownloadState::Active,
            Self::Stopped => DownloadState::Paused,
            Self::Complete => DownloadState::Completed,
            Self::Error => DownloadState::Error,
        }
    }
}

/// 五态投影（与 [`DownloadState::to_mdm`] 等价，语法糖）。
impl From<DownloadState> for MdmStatus {
    fn from(state: DownloadState) -> Self {
        state.to_mdm()
    }
}

impl fmt::Display for MdmStatus {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

/// 状态转移被拒绝的原因。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum StateError {
    #[error("illegal transition {from} -> {to}")]
    Illegal {
        from: DownloadState,
        to: DownloadState,
    },
    #[error("cannot leave the absorbing state `removed` (attempted -> {to})")]
    FromRemoved { to: DownloadState },
}

/// 带守卫的状态转移（契约 §2.2）。
///
/// 这些守卫对应现有 Swift 实现里防止「陈旧索引写入」的三处检查：
/// 1. 提交成功写 `Active` 前，必须确认仍是 `Pending`；
/// 2. 写 `Error` 前，必须确认当前是 `Pending` 或 `Active`；
/// 3. 校验和已失败的任务，不得被回调改成 `Completed` 等非 error/removed 状态。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Transition {
    from: DownloadState,
    to: DownloadState,
}

impl Transition {
    /// 调度器提交成功后置为 `Active`。
    ///
    /// **守卫**：仅当当前仍为 `Pending` 时生效。任务可能在引擎启动期间被暂停或移除。
    pub fn submit_succeeded(current: DownloadState) -> Option<Self> {
        (current == DownloadState::Pending).then_some(Self {
            from: current,
            to: DownloadState::Active,
        })
    }

    /// 记录调度/引擎失败。
    ///
    /// **守卫**：仅当当前为 `Pending` 或 `Active` 时生效。已暂停/已移除的任务
    /// 不得被一次迟到的调度失败改成 `Error`。
    pub fn mark_error(current: DownloadState) -> Option<Self> {
        matches!(current, DownloadState::Pending | DownloadState::Active).then_some(Self {
            from: current,
            to: DownloadState::Error,
        })
    }

    /// 引擎回调报告新状态。
    ///
    /// **守卫**：校验和已失败时，只允许 `Error` 与 `Removed`。
    pub fn engine_callback(
        current: DownloadState,
        reported: DownloadState,
        checksum_failed: bool,
    ) -> Option<Self> {
        if checksum_failed && !matches!(reported, DownloadState::Error | DownloadState::Removed) {
            return None;
        }
        Self::new(current, reported).ok()
    }

    /// 通用转移，校验 §2.1 的允许表。
    pub fn new(from: DownloadState, to: DownloadState) -> Result<Self, StateError> {
        if matches!(from, DownloadState::Removed) {
            return Err(StateError::FromRemoved { to });
        }
        if from.can_transition_to(to) {
            Ok(Self { from, to })
        } else {
            Err(StateError::Illegal { from, to })
        }
    }

    pub const fn from(self) -> DownloadState {
        self.from
    }

    pub const fn to(self) -> DownloadState {
        self.to
    }

    /// 转移后必须清空 `completedAt` 吗（契约 §2.3）。
    ///
    /// 重启的任务必须退出「最近完成」，否则用户会看到它既在下载又在完成列表里。
    pub const fn clears_completed_at(self) -> bool {
        matches!(self.to, DownloadState::Pending | DownloadState::Active)
    }

    /// 转移后是否必须立即落盘（契约 §2.3）。
    ///
    /// `Error` 也必须保存 —— 否则磁盘上仍是 `active`，自动恢复会重试一个已失败的任务。
    pub const fn requires_save(self) -> bool {
        self.to.is_terminal() || matches!(self.to, DownloadState::Error)
    }

    /// 转移是否触发任务事件 webhook（契约 §2.3）。
    pub const fn fires_webhook(self) -> bool {
        matches!(
            self.to,
            DownloadState::Completed | DownloadState::Error | DownloadState::Removed
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mdm_projection_matches_contract() {
        assert_eq!(DownloadState::Pending.to_mdm(), MdmStatus::Queued);
        assert_eq!(DownloadState::Active.to_mdm(), MdmStatus::Downloading);
        assert_eq!(DownloadState::Paused.to_mdm(), MdmStatus::Stopped);
        assert_eq!(DownloadState::Completed.to_mdm(), MdmStatus::Complete);
        assert_eq!(DownloadState::Error.to_mdm(), MdmStatus::Error);
        // removed 与 paused 同投影 —— 这是契约里唯一的有损点。
        assert_eq!(DownloadState::Removed.to_mdm(), MdmStatus::Stopped);
    }

    #[test]
    fn reverse_mapping_is_lossy_as_documented() {
        assert_eq!(MdmStatus::Stopped.to_state(), DownloadState::Paused);
        // Removed 无法从五态还原，所以禁止反推持久化状态。
        assert_ne!(MdmStatus::Stopped.to_state(), DownloadState::Removed);
    }

    #[test]
    fn terminal_semantics_differ_between_layers() {
        assert!(DownloadState::Removed.is_terminal());
        assert!(!MdmStatus::Stopped.is_terminal());
        assert!(MdmStatus::Complete.is_terminal());
    }

    #[test]
    fn aria2_status_differs_from_mdm_projection() {
        // pending 在 aria2 里是 "waiting"，在 MDM 里是 queued。
        assert_eq!(DownloadState::Pending.to_aria2(), "waiting");
        assert_eq!(DownloadState::Pending.to_mdm(), MdmStatus::Queued);
        assert_eq!(DownloadState::Completed.to_aria2(), "complete");
    }

    #[test]
    fn removed_is_absorbing() {
        for next in DownloadState::ALL {
            assert!(
                !DownloadState::Removed.can_transition_to(next),
                "removed must not transition to {next}"
            );
            assert!(matches!(
                Transition::new(DownloadState::Removed, next),
                Err(StateError::FromRemoved { .. })
            ));
        }
    }

    #[test]
    fn submit_guard_rejects_stale_pending() {
        // 引擎启动期间用户暂停了任务 —— 迟到的成功回调不得覆盖。
        assert!(Transition::submit_succeeded(DownloadState::Paused).is_none());
        assert!(Transition::submit_succeeded(DownloadState::Removed).is_none());
        assert!(Transition::submit_succeeded(DownloadState::Pending).is_some());
    }

    #[test]
    fn error_guard_rejects_paused_and_removed() {
        assert!(Transition::mark_error(DownloadState::Pending).is_some());
        assert!(Transition::mark_error(DownloadState::Active).is_some());
        assert!(Transition::mark_error(DownloadState::Paused).is_none());
        assert!(Transition::mark_error(DownloadState::Removed).is_none());
        assert!(Transition::mark_error(DownloadState::Completed).is_none());
    }

    #[test]
    fn checksum_failure_blocks_completion() {
        // 校验和已失败：引擎回调不得把任务改成 completed。
        assert!(
            Transition::engine_callback(DownloadState::Active, DownloadState::Completed, true)
                .is_none()
        );
        // 但仍允许 error 与 removed。
        assert!(
            Transition::engine_callback(DownloadState::Active, DownloadState::Error, true)
                .is_some()
        );
        assert!(
            Transition::engine_callback(DownloadState::Active, DownloadState::Removed, true)
                .is_some()
        );
        // 未失败时正常放行。
        assert!(
            Transition::engine_callback(DownloadState::Active, DownloadState::Completed, false)
                .is_some()
        );
    }

    #[test]
    fn restart_clears_completed_at() {
        let t = Transition::new(DownloadState::Completed, DownloadState::Pending).unwrap();
        assert!(t.clears_completed_at());
        let t = Transition::new(DownloadState::Active, DownloadState::Completed).unwrap();
        assert!(!t.clears_completed_at());
    }

    #[test]
    fn error_must_be_persisted() {
        let t = Transition::new(DownloadState::Active, DownloadState::Error).unwrap();
        assert!(
            t.requires_save(),
            "error must be saved or auto-resume retries a failed task"
        );
        assert!(t.fires_webhook());
    }

    #[test]
    fn parse_rejects_unknown_state() {
        assert_eq!(DownloadState::parse("active"), Some(DownloadState::Active));
        assert_eq!(
            DownloadState::parse("removed"),
            Some(DownloadState::Removed)
        );
        // 未知取值必须拒绝，不能回退到默认值。
        assert_eq!(DownloadState::parse("downloading"), None);
        assert_eq!(DownloadState::parse("ACTIVE"), None);
        assert_eq!(DownloadState::parse(""), None);
    }

    #[test]
    fn serde_roundtrip_uses_lowercase() {
        for st in DownloadState::ALL {
            let json = serde_json::to_string(&st).unwrap();
            assert_eq!(json, format!("\"{}\"", st.as_str()));
            assert_eq!(serde_json::from_str::<DownloadState>(&json).unwrap(), st);
        }
    }
}
