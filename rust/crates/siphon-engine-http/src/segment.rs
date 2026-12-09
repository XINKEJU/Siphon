//! 动态分段 + work-stealing 调度器。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift`（290 行）。
//!
//! # 与 Swift 版的差异
//!
//! - **时间由调用方传入**（`claim(now)` / `approve_write(.., now)`），
//!   使慢启动与 EWMA 窗口可确定性测试。
//! - **`record_failure` 不再直接写 `DomainConnPolicy`**：Swift 版在 403/429 时
//!   既调 `DomainConnPolicy.shared.recordRejection(host:)` 又下调 `effectiveCap`。
//!   这里只保留后者（[`SegmentCoordinator::record_http_rejection`]），
//!   主机级策略由传输层单独维护，避免调度器依赖全局单例。
//! - **平局取第一个**（[`first_max_by`]）。Rust 的 `Iterator::max_by` 在相等时返回
//!   **最后**一个，Swift 的 `max(by:)` 返回**第一个**。为保持调度行为一致，
//!   这里显式实现「取第一个最大值」。
//!
//! # 必须保留的陷阱（逐条对应 Swift 源码注释）
//!
//! 1. [`UNKNOWN_END`] 哨兵分段**绝不可切分**：它的「剩余」是虚构的 2^62，
//!    切分会产生天文数字偏移的写入（EFBIG）。未知大小始终单流直到 EOF。
//! 2. `requeue_remainder` **必须保留原始 `start`**：sidecar 的字节记账
//!    （`alreadyWritten = Σ cursor − start`）依赖 start 标记覆盖区域的起点。
//!    把 start 重置为 cursor 会让每次暂停都看起来像前缀零进度。
//! 3. `convert_to_single_stream` 遇到 `end < cursor` 属于**非法收缩**，
//!    必须保持原值 —— 否则分段被压成「0 剩余」，又会走到空文件完成路径。
//! 4. worker 必须在 `claim()` **之前**检查 [`SegmentCoordinator::is_stopped`]，
//!    不能只在拿到 `None` 之后检查，否则一个 fatal worker 会让其余 worker 空转。

use std::cmp::Ordering;
use std::collections::HashMap;
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};

/// 未知总大小的哨兵 `end`。见模块文档陷阱 1。
pub const UNKNOWN_END: i64 = 1 << 62;

/// 慢启动间隔：每 2 秒把 `ramp_target` 翻倍。
const RAMP_INTERVAL: Duration = Duration::from_secs(2);

/// 单分段速度测量窗口（EWMA）。
const SPEED_WINDOW: Duration = Duration::from_secs(2);

/// 无速度样本时的速率下限，避免 `time_left` 除零变成无穷大。
const MIN_SPEED_FLOOR: f64 = 65_536.0;

/// 一个分段：`[start, end]` 闭区间，`cursor` 是下一个待取字节。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Part {
    /// 覆盖区域的起点。**重排时不得重置为 cursor**，见模块文档陷阱 2。
    pub start: i64,
    /// 下一个待取 + 待写的字节偏移。
    pub cursor: i64,
    /// 闭区间终点。
    pub end: i64,
}

impl Part {
    /// 该分段尚未取到的字节数。
    pub fn remaining(&self) -> i64 {
        self.end + 1 - self.cursor
    }

    /// 是否为未知总大小的哨兵分段。
    pub fn is_unknown_size(&self) -> bool {
        self.end == UNKNOWN_END
    }
}

/// 调度器级的致命错误。设置后整个下载失败。
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SegmentFailure {
    /// 同一分段连续 `limit` 次**无进展**重试。
    NoProgressRetries { limit: u32 },
    /// 传输层主动上报的致命错误。
    Other(String),
}

/// 一致性快照条目。未知总大小用 `end = -1` 表示。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct SegmentSnapshot {
    pub start: i64,
    pub cursor: i64,
    pub end: i64,
}

#[derive(Clone, Copy, Debug)]
struct SpeedSample {
    /// 指数加权移动平均（字节/秒）。
    ewma: f64,
    window_bytes: i64,
    window_start: Instant,
}

#[derive(Debug)]
struct Inner {
    pending: Vec<Part>,
    active: Vec<Part>,
    /// 慢启动目标连接数：2 → 4 → …，上限 `effective_cap`。
    ramp_target: usize,
    last_ramp: Instant,
    peak_connections: usize,
    server_ignored_ranges: bool,
    fatal: Option<SegmentFailure>,
    /// 按 `Part.start` 记的无进展重试次数。
    retries: HashMap<i64, u32>,
    /// 按 `Part.start` 记的吞吐历史，驱动 steal 策略（工作从慢连接迁到快连接）。
    speeds: HashMap<i64, SpeedSample>,
    effective_cap: usize,
}

/// 分段调度器。线程安全；所有方法内部加锁。
#[derive(Debug)]
pub struct SegmentCoordinator {
    inner: Mutex<Inner>,
    min_split: i64,
    steal_threshold: i64,
    max_retries_per_part: u32,
}

impl SegmentCoordinator {
    /// - `parts`：初始分段；`cursor > end` 的（已取完）会被丢弃。
    /// - `max_connections`：用户请求的连接数上限。
    /// - `min_split`：切分后两侧各自至少这么多字节，否则不切。
    /// - `steal_threshold`：剩余量至少为 `2 × steal_threshold` 才可被偷。
    /// - `max_retries_per_part`：单分段无进展重试上限（来自「选项 → 连接」的 maxTries）。
    pub fn new(
        parts: Vec<Part>,
        max_connections: usize,
        min_split: i64,
        steal_threshold: i64,
        max_retries_per_part: u32,
        now: Instant,
    ) -> Self {
        let cap = max_connections.max(1);
        Self {
            inner: Mutex::new(Inner {
                pending: parts.into_iter().filter(|p| p.cursor <= p.end).collect(),
                active: Vec::new(),
                ramp_target: 2.min(cap),
                last_ramp: now,
                peak_connections: 0,
                server_ignored_ranges: false,
                fatal: None,
                retries: HashMap::new(),
                speeds: HashMap::new(),
                effective_cap: cap,
            }),
            min_split,
            steal_threshold,
            max_retries_per_part: max_retries_per_part.max(1),
        }
    }

    fn lock(&self) -> MutexGuard<'_, Inner> {
        self.inner.lock().unwrap_or_else(PoisonError::into_inner)
    }

    // ---- 只读视图 ----

    pub fn active_connections(&self) -> usize {
        self.lock().active.len()
    }

    pub fn peak_connections(&self) -> usize {
        self.lock().peak_connections
    }

    pub fn effective_cap(&self) -> usize {
        self.lock().effective_cap
    }

    pub fn is_drained(&self) -> bool {
        let g = self.lock();
        g.pending.is_empty() && g.active.is_empty()
    }

    /// 池级停止标志。**worker 必须在 `claim()` 之前检查**，见模块文档陷阱 4。
    pub fn is_stopped(&self) -> bool {
        let g = self.lock();
        g.fatal.is_some() || g.server_ignored_ranges
    }

    pub fn has_server_ignored_ranges(&self) -> bool {
        self.lock().server_ignored_ranges
    }

    pub fn fatal(&self) -> Option<SegmentFailure> {
        self.lock().fatal.clone()
    }

    pub fn remaining_bytes(&self) -> i64 {
        let g = self.lock();
        g.pending
            .iter()
            .chain(g.active.iter())
            .map(Part::remaining)
            .sum()
    }

    /// 是否存在未知总大小的分段。为 `true` 时**不得**持久化 sidecar
    /// （`end` 会写成 2^62，违反契约的 `end < total` 约束）。
    pub fn has_unknown_size_part(&self) -> bool {
        let g = self.lock();
        g.pending
            .iter()
            .chain(g.active.iter())
            .any(Part::is_unknown_size)
    }

    pub fn is_only_active_connection(&self) -> bool {
        let g = self.lock();
        g.active.len() == 1 && g.pending.is_empty()
    }

    /// 一致性快照：按起始字节排序，未知总大小用 `end = -1`。
    pub fn snapshot_segments(&self) -> Vec<SegmentSnapshot> {
        let g = self.lock();
        let mut all: Vec<Part> = g.pending.iter().chain(g.active.iter()).copied().collect();
        all.sort_by_key(|p| p.start);
        all.into_iter()
            .map(|p| SegmentSnapshot {
                start: p.start,
                cursor: p.cursor,
                end: if p.is_unknown_size() { -1 } else { p.end },
            })
            .collect()
    }

    /// sidecar 持久化用：`[start, cursor, end]`，丢弃已取完的行。
    ///
    /// **注意**：含未知大小分段时结果不可用于 sidecar，先查
    /// [`SegmentCoordinator::has_unknown_size_part`]。
    pub fn snapshot_rows(&self) -> Vec<[i64; 3]> {
        let g = self.lock();
        g.pending
            .iter()
            .chain(g.active.iter())
            .map(|p| [p.start, p.cursor, p.end])
            .filter(|r| r[1] <= r[2])
            .collect()
    }

    // ---- 调度 ----

    /// 慢启动 tick：每隔 [`RAMP_INTERVAL`] 把 `ramp_target` 翻倍，直到 `effective_cap`。
    fn tick_ramp(g: &mut Inner, now: Instant) {
        if now.saturating_duration_since(g.last_ramp) >= RAMP_INTERVAL
            && g.ramp_target < g.effective_cap
        {
            g.last_ramp = now;
            g.ramp_target = (g.ramp_target * 2).min(g.effective_cap);
        }
    }

    /// worker 申请工作。可能切下某个活跃分段的尾部。
    ///
    /// 被偷的受害者是**预计完成时间最长**的分段（`remaining / 观测速度`），
    /// 这样停滞的源会把工作让给更快的连接；还没有任何速度样本时，
    /// 退化为「剩余量最大」。
    pub fn claim(&self, now: Instant) -> Option<Part> {
        let mut g = self.lock();
        Self::tick_ramp(&mut g, now);
        if g.fatal.is_some() || g.server_ignored_ranges {
            return None;
        }
        if !g.pending.is_empty() {
            let p = g.pending.remove(0);
            g.active.push(p);
            g.peak_connections = g.peak_connections.max(g.active.len());
            return Some(p);
        }
        // 首连接之后的慢启动：从最慢的分段偷工作。
        if g.active.len() >= g.ramp_target || g.active.len() >= g.effective_cap {
            return None;
        }
        // 哨兵分段绝不可切分，见模块文档陷阱 1。
        let splittable: Vec<usize> = (0..g.active.len())
            .filter(|&i| {
                !g.active[i].is_unknown_size()
                    && g.active[i].remaining() >= self.steal_threshold * 2
            })
            .collect();
        let idx = Self::pick_victim(&g, &splittable)?;
        let mut victim = g.active[idx];
        let rem = victim.remaining();
        let cut = victim.cursor + rem / 2;
        if cut - victim.cursor < self.min_split || victim.end + 1 - cut < self.min_split {
            return None;
        }
        let stolen = Part {
            start: cut,
            cursor: cut,
            end: victim.end,
        };
        victim.end = cut - 1;
        g.active[idx] = victim;
        g.active.push(stolen);
        g.peak_connections = g.peak_connections.max(g.active.len());
        Some(stolen)
    }

    /// 选出被偷的分段下标；无合格者返回 `None`。
    fn pick_victim(g: &Inner, indices: &[usize]) -> Option<usize> {
        if indices.is_empty() {
            return None;
        }
        if g.speeds.is_empty() {
            return first_max_by(indices.iter().copied(), |&a, &b| {
                g.active[a].remaining().cmp(&g.active[b].remaining())
            });
        }
        let mut known: Vec<f64> = g
            .speeds
            .values()
            .map(|s| s.ewma)
            .filter(|v| *v > 0.0)
            .collect();
        known.sort_by(|a, b| a.partial_cmp(b).unwrap_or(Ordering::Equal));
        let fallback = if known.is_empty() {
            0.0
        } else {
            known[known.len() / 2]
        };
        let time_left = |i: usize| -> f64 {
            let s = g
                .speeds
                .get(&g.active[i].start)
                .map_or(fallback, |x| x.ewma);
            g.active[i].remaining() as f64 / s.max(MIN_SPEED_FLOOR)
        };
        first_max_by(indices.iter().copied(), |&a, &b| {
            time_left(a)
                .partial_cmp(&time_left(b))
                .unwrap_or(Ordering::Equal)
        })
    }

    /// 批准 `owner_start` 这个分段在 `offset` 处写 `requested` 字节，返回批准量。
    ///
    /// `owner_start` 是**归属键**：只在本分段内批准，绝不匹配别的分段。
    /// 否则一个 worker 的分段被切走（work-stealing）后，它已经流过的偏移会落在
    /// 别人新偷走的区间里，两个 worker 会同时写同一区域 —— 数据损坏 + 重复计数。
    ///
    /// 分段被中途切走时批准量可能小于请求量；不属于本分段时返回 0。
    /// 同时喂入该分段的速度历史。
    pub fn approve_write(
        &self,
        owner_start: i64,
        offset: i64,
        requested: i64,
        now: Instant,
    ) -> i64 {
        let mut g = self.lock();
        let Some(idx) = g
            .active
            .iter()
            .position(|p| p.start == owner_start && offset >= p.cursor && offset <= p.end)
        else {
            return 0;
        };
        let approved = requested.min(g.active[idx].end + 1 - offset);
        if approved > 0 {
            g.active[idx].cursor = offset + approved;
            let key = g.active[idx].start;
            Self::note_speed(&mut g, key, approved, now);
        }
        if g.active[idx].remaining() <= 0 {
            let key = g.active[idx].start;
            g.speeds.remove(&key);
            g.active.remove(idx);
        }
        approved
    }

    /// 单分段观测吞吐的 EWMA 更新（2 秒测量窗口）。
    fn note_speed(g: &mut Inner, key: i64, bytes: i64, now: Instant) {
        let entry = g.speeds.entry(key).or_insert(SpeedSample {
            ewma: 0.0,
            window_bytes: 0,
            window_start: now,
        });
        entry.window_bytes += bytes;
        let dt = now
            .saturating_duration_since(entry.window_start)
            .as_secs_f64();
        if dt >= SPEED_WINDOW.as_secs_f64() && entry.window_bytes > 0 {
            let inst = entry.window_bytes as f64 / dt;
            entry.ewma = if entry.ewma == 0.0 {
                inst
            } else {
                entry.ewma * 0.7 + inst * 0.3
            };
            entry.window_bytes = 0;
            entry.window_start = now;
        }
    }

    /// worker 无错误地流到了 `offset`。
    pub fn complete_part(&self, through: i64) {
        let mut g = self.lock();
        if let Some(idx) = g
            .active
            .iter()
            .position(|p| p.cursor <= through && through <= p.end + 1)
            && g.active[idx].remaining() <= 0
        {
            let key = g.active[idx].start;
            g.speeds.remove(&key);
            g.active.remove(idx);
        }
    }

    /// 未知大小单流遇到 EOF：直接退役其哨兵分段。
    pub fn complete_unknown_part(&self) {
        let mut g = self.lock();
        let mut i = g.active.len();
        while i > 0 {
            i -= 1;
            if g.active[i].is_unknown_size() {
                let key = g.active[i].start;
                g.speeds.remove(&key);
                g.active.remove(i);
            }
        }
        g.pending.retain(|p| !p.is_unknown_size());
    }

    /// 网络错误：把未取到的剩余部分放回 pending 队列。
    ///
    /// **无进展**的重试（`rem.cursor == part.cursor`）递增失败计数；
    /// 超过 `max_retries_per_part` 是整个下载的硬停止。
    /// 有进展则计数清零。
    ///
    /// 必须保留原始 `start`，见模块文档陷阱 2。
    pub fn requeue_remainder(&self, part: Part) {
        let mut g = self.lock();
        g.speeds.remove(&part.start);
        let found = g
            .active
            .iter()
            .position(|p| p.start == part.start && p.cursor >= part.cursor);
        let remainder = if let Some(idx) = found {
            let p = g.active.remove(idx);
            (p.end + 1 > p.cursor).then_some(Part {
                start: p.start,
                cursor: p.cursor,
                end: p.end,
            })
        } else if part.end + 1 > part.cursor {
            Some(part)
        } else {
            None
        };
        let Some(rem) = remainder else { return };

        let progressed = rem.cursor > part.cursor;
        if progressed {
            g.retries.insert(rem.start, 0);
        } else {
            let n = g.retries.entry(rem.start).or_insert(0);
            *n += 1;
            if *n > self.max_retries_per_part && g.fatal.is_none() {
                g.fatal = Some(SegmentFailure::NoProgressRetries {
                    limit: self.max_retries_per_part,
                });
            }
        }
        g.pending.push(rem);
    }

    /// 服务器以 403/429 拒绝了我们的连接数：把有效上限下调到 `attempted - 1`。
    ///
    /// 主机级的负向学习（跨任务、跨重启）由传输层写入 `DomainConnPolicy`，
    /// 调度器只管本次下载的 cap。
    pub fn record_http_rejection(&self, attempted: usize) {
        let mut g = self.lock();
        g.effective_cap = attempted.saturating_sub(1).max(1);
        g.ramp_target = g.ramp_target.min(g.effective_cap);
    }

    /// 服务器忽略了 Range（返回 200 整文件）：停止整个池。
    pub fn flag_server_ignored_ranges(&self) {
        self.lock().server_ignored_ranges = true;
    }

    /// 追加新的尾部分段 `[from, to]`（闭区间）为 pending。
    ///
    /// 用于原地扩容（服务器中途报告更大的 total）。若已存在覆盖 `from` 或 `to`
    /// 的分段则返回 `false` —— 重叠会损坏文件。
    pub fn append_tail(&self, from: i64, to: i64) -> bool {
        let mut g = self.lock();
        if from > to {
            return false;
        }
        let overlaps = g
            .pending
            .iter()
            .chain(g.active.iter())
            .any(|p| (p.start <= from && from <= p.end) || (p.start <= to && to <= p.end));
        if overlaps {
            return false;
        }
        g.pending.push(Part {
            start: from,
            cursor: from,
            end: to,
        });
        true
    }

    pub fn flag_fatal(&self, failure: SegmentFailure) {
        let mut g = self.lock();
        if g.fatal.is_none() {
            g.fatal = Some(failure);
        }
    }

    /// 首个（唯一活跃）连接上发生 200-to-Range 降级：整个 body 归该流。
    ///
    /// `end < cursor` 是非法收缩，保持原值，见模块文档陷阱 3。
    pub fn convert_to_single_stream(&self, end: i64) {
        let mut g = self.lock();
        g.pending.clear();
        if g.active.is_empty() {
            return;
        }
        if end == UNKNOWN_END || g.active[0].is_unknown_size() {
            g.active[0].end = UNKNOWN_END;
        } else if end >= g.active[0].cursor {
            g.active[0].end = end;
        }
    }
}

/// 取最大值，**平局时保留第一个**（对齐 Swift `max(by:)` 的语义）。
fn first_max_by<T, F>(items: impl IntoIterator<Item = T>, cmp: F) -> Option<T>
where
    F: Fn(&T, &T) -> Ordering,
{
    let mut best: Option<T> = None;
    for item in items {
        let better = match &best {
            None => true,
            Some(b) => cmp(b, &item) == Ordering::Less,
        };
        if better {
            best = Some(item);
        }
    }
    best
}

#[cfg(test)]
mod tests {
    use super::*;

    const MIN_SPLIT: i64 = 1 << 20;
    const STEAL: i64 = 1 << 20;

    fn coord(parts: Vec<Part>, max_conn: usize) -> (SegmentCoordinator, Instant) {
        let now = Instant::now();
        (
            SegmentCoordinator::new(parts, max_conn, MIN_SPLIT, STEAL, 3, now),
            now,
        )
    }

    fn single(start: i64, end: i64) -> Vec<Part> {
        vec![Part {
            start,
            cursor: start,
            end,
        }]
    }

    #[test]
    fn constructor_drops_exhausted_parts() {
        let (c, _) = coord(
            vec![
                Part {
                    start: 0,
                    cursor: 100,
                    end: 99,
                }, // 已取完
                Part {
                    start: 200,
                    cursor: 200,
                    end: 299,
                },
            ],
            4,
        );
        assert_eq!(c.remaining_bytes(), 100);
    }

    #[test]
    fn claim_takes_pending_first() {
        let (c, now) = coord(
            vec![
                Part {
                    start: 0,
                    cursor: 0,
                    end: 99,
                },
                Part {
                    start: 100,
                    cursor: 100,
                    end: 199,
                },
            ],
            4,
        );
        let a = c.claim(now).unwrap();
        let b = c.claim(now).unwrap();
        assert_eq!((a.start, a.end), (0, 99));
        assert_eq!((b.start, b.end), (100, 199));
        assert_eq!(c.active_connections(), 2);
        assert_eq!(c.peak_connections(), 2);
        // pending 已空且 ramp_target == 2，不得再切。
        assert!(c.claim(now).is_none());
    }

    #[test]
    fn slow_start_doubles_ramp_target_every_two_seconds() {
        let (c, t0) = coord(single(0, 100 << 20), 8);
        // t=0：ramp_target = 2 → 只能有 1 个活跃（无 pending 可偷时先拿 1 个）。
        let first = c.claim(t0).unwrap();
        assert_eq!(first.start, 0);
        // 还没到 2s，ramp_target 仍是 2：可以偷到第 2 个。
        let second = c.claim(t0 + Duration::from_millis(500)).unwrap();
        assert!(second.start > 0, "second claim must be a stolen tail");
        // 第 3 个必须等慢启动推进。
        assert!(c.claim(t0 + Duration::from_millis(600)).is_none());
        // 2s 后 ramp_target = 4 → 可以偷第 3 个。
        assert!(c.claim(t0 + Duration::from_secs(2)).is_some());
    }

    #[test]
    fn split_is_rejected_when_halves_are_below_min_split() {
        // 总长 3 MiB，切点两侧各 1.5 MiB ≥ MIN_SPLIT(1 MiB) → 可切。
        let (c, t0) = coord(single(0, (3 << 20) - 1), 8);
        c.claim(t0).unwrap();
        assert!(c.claim(t0).is_some());

        // 总长 1.5 MiB：两侧 0.75 MiB < MIN_SPLIT → 拒绝。
        let (c2, t2) = coord(single(0, (3 << 19) - 1), 8);
        c2.claim(t2).unwrap();
        assert!(c2.claim(t2).is_none());
    }

    #[test]
    fn unknown_size_part_is_never_split() {
        let (c, t0) = coord(
            vec![Part {
                start: 0,
                cursor: 0,
                end: UNKNOWN_END,
            }],
            8,
        );
        let p = c.claim(t0).unwrap();
        assert!(p.is_unknown_size());
        // 即使 ramp 允许更多连接，哨兵分段也绝不可切（EFBIG）。
        assert!(c.claim(t0 + Duration::from_secs(10)).is_none());
        assert!(c.has_unknown_size_part());
        // 快照把未知 end 映射为 -1。
        assert_eq!(c.snapshot_segments()[0].end, -1);
    }

    #[test]
    fn steal_picks_the_part_with_longest_projected_time() {
        // 两个活跃分段：快的剩余少，慢的剩余多。
        let (c, t0) = coord(
            vec![
                Part {
                    start: 0,
                    cursor: 0,
                    end: (40 << 20) - 1,
                },
                Part {
                    start: 40 << 20,
                    cursor: 40 << 20,
                    end: (80 << 20) - 1,
                },
            ],
            8,
        );
        let a = c.claim(t0).unwrap();
        let b = c.claim(t0).unwrap();
        assert_eq!(a.start, 0);
        assert_eq!(b.start, 40 << 20);

        // 给 part A 喂一个高速度样本（2s 内 40 MB = 20 MB/s）。
        let t1 = t0 + Duration::from_millis(100);
        c.approve_write(0, 0, 40 << 20, t1);
        // 给 part B 喂一个低速度样本（2s 内 2 MB = 1 MB/s）。
        c.approve_write(40 << 20, 40 << 20, 2 << 20, t1);
        let t2 = t1 + Duration::from_secs(2);
        // 触发 EWMA 结算，再各写一点让样本留在表里。
        c.approve_write(0, 0, 1, t2);
        c.approve_write(40 << 20, 40 << 20, 1, t2);

        // 让 A 剩余很少、B 剩余很多，但 A 快 B 慢。
        // 偷到的尾段起点应落在 B 的区间内。
        let t3 = t2 + Duration::from_secs(2);
        c.approve_write(0, 0, 30 << 20, t3);
        let stolen = c
            .claim(t3 + Duration::from_secs(3))
            .expect("must steal from the slow part");
        assert!(
            stolen.start >= 40 << 20,
            "expected steal from slow part B (start >= 40MiB), got {}",
            stolen.start
        );
    }

    #[test]
    fn approve_write_clamps_to_part_end_and_retires_it() {
        let (c, t0) = coord(single(0, 999), 1);
        let p = c.claim(t0).unwrap();
        // 请求超出会被截断到分段末尾。
        let approved = c.approve_write(0, 0, 5_000, t0);
        assert_eq!(approved, 1000);
        assert_eq!(c.active_connections(), 0, "exhausted part must retire");
        assert!(c.is_drained());
        assert_eq!(c.remaining_bytes(), 0);

        // 不属于任何活跃分段的偏移 → 0。
        assert_eq!(c.approve_write(0, 5_000, 10, t0), 0);
        let _ = p;
    }

    #[test]
    fn approve_write_after_split_only_approves_within_own_range() {
        let (c, t0) = coord(single(0, (8 << 20) - 1), 8);
        c.claim(t0).unwrap();
        let stolen = c.claim(t0).unwrap();
        // 原分段被缩到 [0, cut-1]；再按原 end 写会被截断。
        let approved = c.approve_write(0, 0, 100 << 20, t0);
        assert_eq!(approved, stolen.start, "must clamp at the new victim end");
    }

    #[test]
    fn requeue_preserves_original_start() {
        let (c, t0) = coord(single(0, 1_000_000), 1);
        let claimed = c.claim(t0).unwrap();
        c.approve_write(0, 0, 400_000, t0);
        c.requeue_remainder(claimed);

        let rows = c.snapshot_rows();
        assert_eq!(rows.len(), 1);
        // start 必须仍是 0，而不是被重置为 cursor（否则暂停会丢前缀进度）。
        assert_eq!(rows[0], [0, 400_000, 1_000_000]);
        assert_eq!(c.remaining_bytes(), 600_001);
    }

    #[test]
    fn no_progress_retries_trip_the_fatal_flag() {
        let (c, t0) = coord(single(0, 1_000_000), 1);
        // 连续无进展重试：max_retries_per_part = 3。
        // 每轮必须先 claim 再 requeue —— requeue 会把分段放回 pending。
        for _ in 0..3 {
            let cur = c.claim(t0).unwrap();
            c.requeue_remainder(cur);
        }
        assert_eq!(c.fatal(), None, "3 retries is still tolerated");
        let cur = c.claim(t0).unwrap();
        c.requeue_remainder(cur);
        assert_eq!(
            c.fatal(),
            Some(SegmentFailure::NoProgressRetries { limit: 3 })
        );
        assert!(c.is_stopped());
        assert!(c.claim(t0).is_none(), "fatal pool must hand out no work");
    }

    #[test]
    fn progress_resets_the_retry_counter() {
        let (c, t0) = coord(single(0, 10_000_000), 1);
        for _ in 0..3 {
            let cur = c.claim(t0).unwrap();
            c.requeue_remainder(cur);
        }
        // 有进展的一次重试：计数清零。
        let cur = c.claim(t0).unwrap();
        c.approve_write(cur.start, cur.cursor, 1_000, t0);
        c.requeue_remainder(cur);
        // 再连续失败 3 次仍不 fatal。
        for _ in 0..3 {
            let cur = c.claim(t0).unwrap();
            c.requeue_remainder(cur);
        }
        assert_eq!(c.fatal(), None);
    }

    #[test]
    fn complete_part_retires_only_when_fully_drained() {
        let (c, t0) = coord(single(0, 999), 1);
        c.claim(t0).unwrap();
        c.complete_part(500); // 只到一半
        assert_eq!(c.active_connections(), 1);
        c.complete_part(1000); // cursor(0) <= 1000 <= end+1(1000)
        // remaining 仍 > 0（cursor 还是 0），不应退役。
        assert_eq!(c.active_connections(), 1);
        c.approve_write(0, 0, 1000, t0);
        c.complete_part(1000);
        assert_eq!(c.active_connections(), 0);
    }

    #[test]
    fn complete_unknown_part_retires_sentinel_and_clears_pending() {
        let (c, t0) = coord(
            vec![
                Part {
                    start: 0,
                    cursor: 0,
                    end: UNKNOWN_END,
                },
                Part {
                    start: 0,
                    cursor: 0,
                    end: UNKNOWN_END,
                },
            ],
            1,
        );
        c.claim(t0).unwrap();
        c.complete_unknown_part();
        assert!(c.is_drained());
        assert!(!c.has_unknown_size_part());
    }

    #[test]
    fn append_tail_rejects_overlap() {
        let (c, t0) = coord(single(0, 999), 1);
        c.claim(t0).unwrap();
        // from 落在既有 [0,999] 内 → 重叠，拒绝。
        assert!(!c.append_tail(500, 1_500));
        // 非法区间（from > to）。
        assert!(!c.append_tail(2_000, 1_500));
        // 紧邻但不重叠（from == 1000 > end 999）→ 允许。
        assert!(c.append_tail(1_000, 1_999));
        assert_eq!(c.remaining_bytes(), 1_000 + 1_000);
        // 与刚追加的 [1000,1999] 重叠 → 拒绝。
        assert!(!c.append_tail(1_500, 2_500));
    }

    #[test]
    fn convert_to_single_stream_clears_pending_and_keeps_illegal_shrink() {
        let (c, t0) = coord(
            vec![
                Part {
                    start: 0,
                    cursor: 0,
                    end: 999,
                },
                Part {
                    start: 1_000,
                    cursor: 1_000,
                    end: 1_999,
                },
            ],
            4,
        );
        c.claim(t0).unwrap();
        // 正常降级：end >= cursor → 采纳。
        c.convert_to_single_stream(1_999);
        assert_eq!(c.snapshot_rows().len(), 1, "pending must be cleared");
        assert_eq!(c.snapshot_rows()[0], [0, 0, 1_999]);

        // 非法收缩：end < cursor → 保持原值，绝不压成「0 剩余」。
        let (c2, t2) = coord(single(0, 999), 1);
        c2.claim(t2).unwrap();
        c2.approve_write(0, 0, 500, t2);
        c2.convert_to_single_stream(100);
        assert_eq!(c2.snapshot_rows()[0], [0, 500, 999]);
        assert_eq!(c2.remaining_bytes(), 500);
    }

    #[test]
    fn convert_to_single_stream_marks_unknown_end() {
        let (c, t0) = coord(single(0, 999), 1);
        c.claim(t0).unwrap();
        c.convert_to_single_stream(UNKNOWN_END);
        assert!(c.has_unknown_size_part());
    }

    #[test]
    fn record_http_rejection_lowers_the_cap_and_never_goes_below_one() {
        let (c, t0) = coord(single(0, 100 << 20), 8);
        c.claim(t0).unwrap();
        c.record_http_rejection(4);
        assert_eq!(c.effective_cap(), 3);
        c.record_http_rejection(1);
        assert_eq!(c.effective_cap(), 1, "cap must never drop below 1");
    }

    #[test]
    fn server_ignored_ranges_stops_the_whole_pool() {
        let (c, t0) = coord(single(0, 100 << 20), 8);
        c.flag_server_ignored_ranges();
        assert!(c.is_stopped());
        assert!(c.has_server_ignored_ranges());
        assert!(c.claim(t0 + Duration::from_secs(10)).is_none());
    }

    #[test]
    fn flag_fatal_is_first_write_wins() {
        let (c, _) = coord(single(0, 999), 1);
        c.flag_fatal(SegmentFailure::Other("first".into()));
        c.flag_fatal(SegmentFailure::Other("second".into()));
        assert_eq!(c.fatal(), Some(SegmentFailure::Other("first".into())));
    }

    #[test]
    fn snapshot_rows_drops_exhausted_rows() {
        let (c, t0) = coord(single(0, 999), 1);
        c.claim(t0).unwrap();
        c.approve_write(0, 0, 1_000, t0); // 取完 → 退役
        assert!(c.snapshot_rows().is_empty());
    }

    #[test]
    fn snapshot_segments_are_sorted_by_start() {
        let (c, _) = coord(
            vec![
                Part {
                    start: 5_000,
                    cursor: 5_000,
                    end: 5_999,
                },
                Part {
                    start: 0,
                    cursor: 0,
                    end: 999,
                },
            ],
            4,
        );
        let snap = c.snapshot_segments();
        assert_eq!(snap[0].start, 0);
        assert_eq!(snap[1].start, 5_000);
    }

    #[test]
    fn first_max_by_keeps_the_first_of_equal_maxima() {
        // Rust 的 max_by 会返回最后一个；这里必须返回第一个。
        let v = [1, 3, 3, 2];
        let picked = first_max_by(v.iter().copied(), |a, b| a.cmp(b));
        assert_eq!(picked, Some(3));
        // 用下标验证确实是「第一个」。
        let idx = first_max_by(0..v.len(), |&a, &b| v[a].cmp(&v[b]));
        assert_eq!(idx, Some(1));
    }
}
