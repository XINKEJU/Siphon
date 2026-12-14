//! 调度与限速合并：谁该现在开始，以及下发给引擎多大的上限。
//!
//! 全部是**纯函数 + 纯数据**，不碰线程、不碰 I/O、不看时钟（`startAt` 是否
//! 到点由调用方通过 `startable` 谓词告知）。这样「优先级 + 队列限额 + 定时 +
//! 独占带宽」的组合可以在毫秒内穷举验证，不必真起下载。
//!
//! 语义逐条对齐 Swift `QueueManager.nextToStart` 与 `SpeedPolicy`：
//!
//! - 全局槽位 = `min(本轮可用 slots, global_concurrent − 活跃数)`；
//! - 每队列上限 = `sequential ? 1 : max_concurrent`，已被**活跃 + 本轮已选**
//!   占用，两个计数必须一起算，否则同一轮能把一个队列塞爆；
//! - 排序 = 任务优先级降序 → 队列优先级降序 → 创建顺序（稳定排序天然保证）；
//! - 队列被删/改名时回退到第一个队列，否则任务永远排不上；
//! - 有 boost 任务在跑时，本轮只允许 boost 任务占新槽（独占带宽）。

use std::collections::BTreeMap;

use crate::engine::TaskId;
use crate::model::TaskRecord;
use crate::state::DownloadState;

/// 队列定义。字段是调度的全部输入。
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct QueueSpec {
    pub name: String,
    /// 队列优先级：高的先出队（与任务自身优先级叠加）。
    pub priority: i32,
    pub max_concurrent: usize,
    /// 串行队列：无论 `max_concurrent` 多大都只跑一个。
    pub sequential: bool,
    /// 队列级限速（字节/秒）；`<= 0` 表示不额外限制。
    pub speed_limit: i64,
    /// 队列是否处于启用状态（暂停的队列不启动新任务）。
    pub active: bool,
}

/// 缺字段时的兜底：手改坏的 `config.json` 不该让程序起不来，读成一个默认队列
/// 也比 panic 好。
impl Default for QueueSpec {
    fn default() -> Self {
        Self::new("main", 1)
    }
}

/// 队列参数的局部修改：`None` = 这一项不动。
///
/// 与 `QueueSpec` 分开是因为「改优先级」不该顺手把并发数写回旧值 —— 用户拖动
/// 时界面里的值可能比后端晚一帧。
#[derive(Debug, Clone, Default, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct QueueSpecPatch {
    pub max_concurrent: Option<usize>,
    pub priority: Option<i32>,
    pub sequential: Option<bool>,
    pub speed_limit: Option<i64>,
    pub active: Option<bool>,
}

impl QueueSpecPatch {
    /// 一个字段都没有的 patch：调用方多半解析错了请求体。
    pub fn is_empty(&self) -> bool {
        self.max_concurrent.is_none()
            && self.priority.is_none()
            && self.sequential.is_none()
            && self.speed_limit.is_none()
            && self.active.is_none()
    }

    /// 套到队列定义上。0 并发会抬到 1（`limit()` 也这么算，但别在定义里留 0）。
    pub fn apply_to(&self, spec: &mut QueueSpec) {
        if let Some(value) = self.max_concurrent {
            spec.max_concurrent = value.max(1);
        }
        if let Some(value) = self.priority {
            spec.priority = value;
        }
        if let Some(value) = self.sequential {
            spec.sequential = value;
        }
        if let Some(value) = self.speed_limit {
            spec.speed_limit = value;
        }
        if let Some(value) = self.active {
            spec.active = value;
        }
    }
}

impl QueueSpec {
    pub fn new(name: impl Into<String>, max_concurrent: usize) -> Self {
        Self {
            name: name.into(),
            priority: 0,
            max_concurrent: max_concurrent.max(1),
            sequential: false,
            speed_limit: 0,
            active: true,
        }
    }

    /// 实际生效的并发上限。
    pub fn limit(&self) -> usize {
        if self.sequential {
            1
        } else {
            self.max_concurrent.max(1)
        }
    }
}

/// 队列表。第一个队列是默认队列（缺失队列名的回退目标）。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct QueueTable {
    queues: Vec<QueueSpec>,
}

impl QueueTable {
    pub fn new(queues: Vec<QueueSpec>) -> Self {
        Self { queues }
    }

    /// 默认队列（列表里的第一个）。
    pub fn default_queue(&self) -> Option<&QueueSpec> {
        self.queues.first()
    }

    /// 精确查找，不回退。用于区分「队列存在但被停用」与「队列已不存在」。
    pub fn get(&self, name: &str) -> Option<&QueueSpec> {
        self.queues.iter().find(|q| q.name == name)
    }

    /// 按名字改一个队列，返回改完的定义；队列不存在返回 `None`。
    ///
    /// 名字不存在时**不**回退到默认队列：那会把「队列拼错了」静默变成
    /// 「改了 main 的并发」。
    pub fn apply_patch(&mut self, name: &str, patch: &QueueSpecPatch) -> Option<QueueSpec> {
        let spec = self.queues.iter_mut().find(|q| q.name == name)?;
        patch.apply_to(spec);
        Some(spec.clone())
    }

    /// 整表替换（从 `config.json` 恢复用）。空名与重复名直接跳过。
    ///
    /// 返回被丢弃的名字，调用方可以据此提示「有队列没能恢复」。
    pub fn replace(&mut self, specs: Vec<QueueSpec>) -> Vec<String> {
        let mut kept: Vec<QueueSpec> = Vec::new();
        let mut dropped: Vec<String> = Vec::new();
        for mut spec in specs {
            let name = spec.name.trim().to_string();
            if name.is_empty() || kept.iter().any(|q| q.name == name) {
                dropped.push(spec.name);
                continue;
            }
            spec.name = name;
            spec.max_concurrent = spec.max_concurrent.max(1);
            kept.push(spec);
        }
        if !kept.is_empty() {
            self.queues = kept;
        }
        dropped
    }

    /// 调度用的解析：找不到就回退到默认队列。
    ///
    /// 任务可能带着一个已删除的队列名（旧版本导入、队列被删），回退保证它
    /// 仍能被调度，而不是永远停在 pending。
    pub fn resolve(&self, name: &str) -> Option<&QueueSpec> {
        self.get(name).or_else(|| self.default_queue())
    }

    pub fn is_empty(&self) -> bool {
        self.queues.is_empty()
    }

    pub fn len(&self) -> usize {
        self.queues.len()
    }

    pub fn iter(&self) -> impl Iterator<Item = &QueueSpec> {
        self.queues.iter()
    }
}

/// 调度器：只决定「本轮启动哪些任务」，不执行。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Scheduler {
    global_concurrent: usize,
    queues: QueueTable,
}

impl Scheduler {
    pub fn new(global_concurrent: usize, queues: QueueTable) -> Self {
        Self {
            global_concurrent,
            queues,
        }
    }

    pub fn global_concurrent(&self) -> usize {
        self.global_concurrent
    }

    pub fn queues(&self) -> &QueueTable {
        &self.queues
    }

    pub fn set_queues(&mut self, queues: QueueTable) {
        self.queues = queues;
    }

    pub fn set_global_concurrent(&mut self, value: usize) {
        self.global_concurrent = value;
    }

    /// 本轮该启动的任务，按启动顺序返回。
    ///
    /// `slots` 是本轮还剩多少槽（调用方通常传 `global_concurrent`，让这里
    /// 自己减去活跃数；传入更小的值可以进一步收窄）。
    /// `startable` 由调用方给出，用来过滤「定时未到点」这类非状态原因。
    pub fn next_to_start(
        &self,
        tasks: &[TaskRecord],
        slots: usize,
        startable: &dyn Fn(&TaskRecord) -> bool,
    ) -> Vec<TaskId> {
        let queue_key = |task: &TaskRecord| -> String {
            self.queues
                .resolve(&task.queue_name)
                .map(|q| q.name.clone())
                .unwrap_or_else(|| task.queue_name.clone())
        };

        let mut active_by_queue: BTreeMap<String, usize> = BTreeMap::new();
        let mut global_active = 0usize;
        let mut boost_active: Option<TaskId> = None;
        for task in tasks {
            if DownloadState::parse(&task.state) != Some(DownloadState::Active) {
                continue;
            }
            global_active += 1;
            *active_by_queue.entry(queue_key(task)).or_insert(0) += 1;
            // 第一个 boost 活跃任务即独占者（与 Swift 一致：取第一个）。
            if task.boost == Some(true) && boost_active.is_none() {
                boost_active = Some(task.id.clone());
            }
        }

        let mut remaining = slots.min(self.global_concurrent.saturating_sub(global_active));
        if remaining == 0 {
            return Vec::new();
        }

        let mut pending: Vec<&TaskRecord> = tasks
            .iter()
            .filter(|t| DownloadState::parse(&t.state) == Some(DownloadState::Pending))
            .collect();
        // 稳定排序：任务优先级 → 队列优先级 → 原序（即创建顺序）。
        pending.sort_by(|a, b| {
            let pa = a.priority.unwrap_or(0);
            let pb = b.priority.unwrap_or(0);
            let qa = self
                .queues
                .resolve(&a.queue_name)
                .map(|q| q.priority)
                .unwrap_or(0);
            let qb = self
                .queues
                .resolve(&b.queue_name)
                .map(|q| q.priority)
                .unwrap_or(0);
            pb.cmp(&pa).then_with(|| qb.cmp(&qa))
        });

        let mut result: Vec<TaskId> = Vec::new();
        let mut queued_by_queue: BTreeMap<String, usize> = BTreeMap::new();
        for task in pending {
            if remaining == 0 {
                break;
            }
            // 独占带宽：有 boost 在跑时，只允许 boost 任务占新槽。
            if let Some(owner) = &boost_active
                && owner != &task.id
            {
                continue;
            }
            if !startable(task) {
                continue;
            }
            // 没有任何队列定义时视作单一默认队列、限额取全局并发。
            // 否则空表会让所有任务永远排不上（调度器宁可宽容也不要卡死）。
            let (key, limit, queue_active) = match self.queues.resolve(&task.queue_name) {
                Some(queue) => (queue.name.clone(), queue.limit(), queue.active),
                None => (task.queue_name.clone(), self.global_concurrent, true),
            };
            if !queue_active {
                continue;
            }
            let running = active_by_queue.get(&key).copied().unwrap_or(0)
                + queued_by_queue.get(&key).copied().unwrap_or(0);
            if running < limit {
                result.push(task.id.clone());
                *queued_by_queue.entry(key).or_insert(0) += 1;
                remaining -= 1;
            }
        }
        result
    }

    /// 全局限速：手动上限与乌龟模式上限取小；「只在用电脑时限速」生效且用户
    /// 已离开时完全放开。
    ///
    /// `0` 与 `None` 都表示不限速（`min` 之后仍为 0，引擎侧同样按不限速处理）。
    pub fn effective_global_limit(
        manual: Option<i64>,
        turtle: Option<i64>,
        only_when_active: bool,
        user_active: bool,
    ) -> Option<i64> {
        if only_when_active && !user_active {
            return None;
        }
        match (manual, turtle) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (Some(a), None) => Some(a),
            (None, Some(b)) => Some(b),
            (None, None) => None,
        }
    }

    /// 单任务上限：已保存的上限折叠进**同队列**份额之下。
    ///
    /// 份额只在同一队列的活跃任务之间均分 —— 不是按全库活跃数均分，否则
    /// 跨队列会互相误伤。`active_in_queue` 不含当前任务，`starting` 是本轮
    /// 即将启动的同类任务数。
    pub fn effective_task_cap(
        saved: Option<i64>,
        queue_limit: i64,
        active_in_queue: usize,
        starting: usize,
    ) -> Option<i64> {
        if queue_limit <= 0 {
            return saved;
        }
        let divisor = (active_in_queue + starting + 1).max(1) as i64;
        let share = (queue_limit / divisor).max(1);
        Some(match saved {
            Some(saved) => saved.min(share),
            None => share,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn task(id: &str, state: &str, queue: &str) -> TaskRecord {
        let mut r = TaskRecord {
            id: id.into(),
            name: format!("{id}.bin"),
            source: "https://example.com/f".into(),
            destination: "/tmp/f".into(),
            proto: "https".into(),
            state: state.into(),
            queue_name: queue.into(),
            downloaded: 0,
            total: 100,
            error: None,
            last_attempt_at: None,
            completed_at: None,
            uploaded: None,
            origin: None,
            options: None,
            checksum: None,
            mirrors: None,
            piece_hashes: None,
            piece_length: None,
            speed_limit: None,
            priority: None,
            boost: None,
            connections: None,
            ytdlp: None,
            ytdlp_format: None,
            gallerydl: None,
            hls_bandwidth: None,
            category: None,
            note: None,
            start_at: None,
            was_active: None,
            created_at: None,
            extra: Default::default(),
        };
        r.state = state.into();
        r.queue_name = queue.into();
        r
    }

    fn always(_: &TaskRecord) -> bool {
        true
    }

    fn scheduler(global: usize, queues: Vec<QueueSpec>) -> Scheduler {
        Scheduler::new(global, QueueTable::new(queues))
    }

    #[test]
    fn fills_global_slots_only() {
        let s = scheduler(2, vec![QueueSpec::new("main", 10)]);
        let tasks = vec![
            task("a", "pending", "main"),
            task("b", "pending", "main"),
            task("c", "pending", "main"),
        ];
        assert_eq!(s.next_to_start(&tasks, 2, &always), vec!["a", "b"]);
    }

    #[test]
    fn subtracts_already_active() {
        let s = scheduler(2, vec![QueueSpec::new("main", 10)]);
        let tasks = vec![
            task("a", "active", "main"),
            task("b", "pending", "main"),
            task("c", "pending", "main"),
        ];
        assert_eq!(s.next_to_start(&tasks, 2, &always), vec!["b"]);
    }

    #[test]
    fn no_slot_when_global_is_saturated() {
        let s = scheduler(1, vec![QueueSpec::new("main", 10)]);
        let tasks = vec![task("a", "active", "main"), task("b", "pending", "main")];
        assert!(s.next_to_start(&tasks, 1, &always).is_empty());
    }

    #[test]
    fn respects_per_queue_limit() {
        let s = scheduler(10, vec![QueueSpec::new("main", 2)]);
        let tasks = vec![
            task("a", "pending", "main"),
            task("b", "pending", "main"),
            task("c", "pending", "main"),
        ];
        assert_eq!(s.next_to_start(&tasks, 10, &always), vec!["a", "b"]);
    }

    #[test]
    fn counts_active_and_newly_picked_in_same_pass() {
        // 队列上限 2、已有 1 个活跃：本轮只能再选 1 个，不能选 2 个把队列塞到 3。
        let s = scheduler(10, vec![QueueSpec::new("main", 2)]);
        let tasks = vec![
            task("a", "active", "main"),
            task("b", "pending", "main"),
            task("c", "pending", "main"),
        ];
        assert_eq!(s.next_to_start(&tasks, 10, &always), vec!["b"]);
    }

    #[test]
    fn sequential_queue_runs_one() {
        let mut q = QueueSpec::new("serial", 8);
        q.sequential = true;
        let s = scheduler(10, vec![q]);
        let tasks = vec![
            task("a", "pending", "serial"),
            task("b", "pending", "serial"),
        ];
        assert_eq!(s.next_to_start(&tasks, 10, &always), vec!["a"]);
    }

    #[test]
    fn inactive_queue_does_not_start() {
        let mut q = QueueSpec::new("paused-queue", 5);
        q.active = false;
        let s = scheduler(10, vec![q]);
        let tasks = vec![task("a", "pending", "paused-queue")];
        assert!(s.next_to_start(&tasks, 10, &always).is_empty());
    }

    #[test]
    fn missing_queue_falls_back_to_first() {
        // 队列被删后任务仍带旧名：必须回退到默认队列，而不是永远排不上。
        let s = scheduler(10, vec![QueueSpec::new("default", 1)]);
        let tasks = vec![
            task("a", "pending", "deleted-queue"),
            task("b", "pending", "deleted-queue"),
        ];
        // 回退后两者都算在 default 队列下，上限 1 → 只启动一个。
        assert_eq!(s.next_to_start(&tasks, 10, &always), vec!["a"]);
    }

    #[test]
    fn task_priority_wins_over_insertion_order() {
        let s = scheduler(10, vec![QueueSpec::new("main", 10)]);
        let mut high = task("high", "pending", "main");
        high.priority = Some(5);
        let tasks = vec![task("first", "pending", "main"), high];
        assert_eq!(s.next_to_start(&tasks, 10, &always), vec!["high", "first"]);
    }

    #[test]
    fn queue_priority_wins_when_task_priority_ties() {
        let mut fast = QueueSpec::new("fast", 10);
        fast.priority = 9;
        let s = scheduler(10, vec![fast, QueueSpec::new("slow", 10)]);
        let tasks = vec![
            task("slow-task", "pending", "slow"),
            task("fast-task", "pending", "fast"),
        ];
        assert_eq!(
            s.next_to_start(&tasks, 10, &always),
            vec!["fast-task", "slow-task"]
        );
    }

    #[test]
    fn stable_order_within_same_priority() {
        let s = scheduler(10, vec![QueueSpec::new("main", 10)]);
        let tasks = vec![
            task("a", "pending", "main"),
            task("b", "pending", "main"),
            task("c", "pending", "main"),
        ];
        assert_eq!(s.next_to_start(&tasks, 10, &always), vec!["a", "b", "c"]);
    }

    #[test]
    fn boost_excludes_others() {
        let s = scheduler(10, vec![QueueSpec::new("main", 10)]);
        let mut boost = task("boost", "active", "main");
        boost.boost = Some(true);
        let tasks = vec![boost, task("other", "pending", "main")];
        assert!(
            s.next_to_start(&tasks, 10, &always).is_empty(),
            "boost 独占时不得启动其它任务"
        );
    }

    #[test]
    fn only_the_first_boost_owner_gets_slots() {
        // Swift 语义：`boostID != id` 一律跳过 —— 独占是**单任务**级别的，
        // 第二个 boost 任务同样要等，否则「独占带宽」就不再是独占。
        let s = scheduler(10, vec![QueueSpec::new("main", 10)]);
        let mut owner = task("owner", "active", "main");
        owner.boost = Some(true);
        let mut next = task("owner2", "pending", "main");
        next.boost = Some(true);
        let tasks = vec![owner, next, task("plain", "pending", "main")];
        assert!(s.next_to_start(&tasks, 10, &always).is_empty());
    }

    #[test]
    fn startable_predicate_filters_scheduled_tasks() {
        let s = scheduler(10, vec![QueueSpec::new("main", 10)]);
        let tasks = vec![
            task("later", "pending", "main"),
            task("now", "pending", "main"),
        ];
        let picked = s.next_to_start(&tasks, 10, &|t: &TaskRecord| t.id != "later");
        assert_eq!(picked, vec!["now"]);
    }

    #[test]
    fn terminal_and_paused_are_never_picked() {
        let s = scheduler(10, vec![QueueSpec::new("main", 10)]);
        let tasks = vec![
            task("done", "completed", "main"),
            task("bad", "error", "main"),
            task("stop", "paused", "main"),
            task("gone", "removed", "main"),
        ];
        assert!(s.next_to_start(&tasks, 10, &always).is_empty());
    }

    // ------------------------------------------------------------ 限速合并

    #[test]
    fn global_limit_folds_manual_and_turtle() {
        assert_eq!(
            Scheduler::effective_global_limit(Some(1000), Some(300), false, true),
            Some(300)
        );
        assert_eq!(
            Scheduler::effective_global_limit(Some(1000), None, false, true),
            Some(1000)
        );
        assert_eq!(
            Scheduler::effective_global_limit(None, Some(300), false, true),
            Some(300)
        );
        assert_eq!(
            Scheduler::effective_global_limit(None, None, false, true),
            None
        );
    }

    #[test]
    fn global_limit_released_when_user_away() {
        // MDM 的 global_only_active：人不在电脑前就完全放开。
        assert_eq!(
            Scheduler::effective_global_limit(Some(1000), None, true, false),
            None
        );
        assert_eq!(
            Scheduler::effective_global_limit(Some(1000), None, true, true),
            Some(1000)
        );
    }

    #[test]
    fn task_cap_without_queue_limit_is_the_saved_value() {
        assert_eq!(
            Scheduler::effective_task_cap(Some(500), 0, 3, 1),
            Some(500),
            "队列不限速时单任务上限就是用户设的值"
        );
        assert_eq!(Scheduler::effective_task_cap(None, 0, 3, 1), None);
    }

    #[test]
    fn task_cap_shares_queue_limit_evenly() {
        // 队列 1000、已有 1 个活跃、本轮再起 1 个 → 3 份 → 每份 333。
        assert_eq!(Scheduler::effective_task_cap(None, 1000, 1, 1), Some(333));
        // 只剩自己：1000 全给它。
        assert_eq!(Scheduler::effective_task_cap(None, 1000, 0, 0), Some(1000));
        // 保存值更小时取更小的那个。
        assert_eq!(
            Scheduler::effective_task_cap(Some(100), 1000, 0, 0),
            Some(100)
        );
    }

    #[test]
    fn task_cap_never_rounds_to_zero() {
        // 份额至少 1 字节/秒：算成 0 会被引擎当"不限速"，等于完全不限。
        assert_eq!(Scheduler::effective_task_cap(None, 10, 100, 0), Some(1));
    }

    // ------------------------------------------------------------ 队列表

    #[test]
    fn queue_table_resolution() {
        let table = QueueTable::new(vec![
            QueueSpec::new("first", 3),
            QueueSpec::new("second", 1),
        ]);
        assert_eq!(table.resolve("second").unwrap().name, "second");
        assert_eq!(
            table.resolve("gone").unwrap().name,
            "first",
            "未知队列回退到第一个"
        );
        assert!(table.get("gone").is_none(), "get 不回退");
        assert_eq!(table.default_queue().unwrap().name, "first");
        assert!(QueueTable::default().resolve("x").is_none());
    }

    #[test]
    fn queue_limit_normalizes_zero() {
        let mut q = QueueSpec::new("x", 0);
        assert_eq!(q.limit(), 1, "0 并发归一为 1，避免队列永远不动");
        q.sequential = true;
        q.max_concurrent = 9;
        assert_eq!(q.limit(), 1);
    }

    #[test]
    fn patch_only_touches_the_fields_it_carries() {
        let mut table = QueueTable::new(vec![QueueSpec::new("main", 3), QueueSpec::new("bt", 5)]);
        let patch = QueueSpecPatch {
            max_concurrent: Some(6),
            active: Some(false),
            ..QueueSpecPatch::default()
        };
        let updated = table.apply_patch("bt", &patch).expect("bt 应存在");
        assert_eq!(updated.max_concurrent, 6);
        assert!(!updated.active);
        // 没带的字段保持不变：优先级仍是 0，串行仍是 false。
        assert_eq!(updated.priority, 0);
        assert!(!updated.sequential);
        assert_eq!(
            table.get("main").unwrap().max_concurrent,
            3,
            "别的队列不该动"
        );
        // 名字不存在时返回 None，不回退到默认队列。
        assert!(table.apply_patch("nope", &patch).is_none());
        assert!(QueueSpecPatch::default().is_empty());
        assert!(!patch.is_empty());
    }

    #[test]
    fn replace_skips_blank_and_duplicate_names() {
        let mut table = QueueTable::default();
        let dropped = table.replace(vec![
            QueueSpec::new("main", 0),
            QueueSpec::new(" ", 2),
            QueueSpec::new("main", 4),
            QueueSpec::new("bt", 2),
        ]);
        assert_eq!(table.len(), 2, "空名与重名都要丢掉");
        assert_eq!(table.get("main").unwrap().max_concurrent, 1, "0 并发抬到 1");
        assert_eq!(dropped.len(), 2);
        // 全空的一次替换不该把现有队列清空。
        let before = table.len();
        table.replace(Vec::new());
        assert_eq!(table.len(), before, "空表恢复不能清掉已有队列");
    }

    #[test]
    fn queue_spec_survives_a_json_round_trip() {
        let spec = QueueSpec {
            name: "bt".into(),
            priority: 2,
            max_concurrent: 4,
            sequential: true,
            speed_limit: 1_048_576,
            active: false,
        };
        let text = serde_json::to_string(&spec).unwrap();
        assert!(text.contains("\"maxConcurrent\":4"), "{text}");
        let back: QueueSpec = serde_json::from_str(&text).unwrap();
        assert_eq!(back, spec);
        // 缺字段的文件读成默认值，而不是解析失败。
        let partial: QueueSpec = serde_json::from_str(r#"{"name":"x"}"#).unwrap();
        assert_eq!(partial.max_concurrent, 1);
        assert!(partial.active);
    }
}
