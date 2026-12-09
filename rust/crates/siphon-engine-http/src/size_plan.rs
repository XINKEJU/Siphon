//! 原地扩容（FluxDown `MAX_SIZE_EXPANSIONS` 模型）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift`。
//!
//! 多分段下载通常信任前置探测，但服务器可能在传输中途的 `206 Content-Range`
//! 分母里报告**更大**的总量（文件在我们拉取期间上传完成，或病态的增长资源）。
//! 与其因 body 不完整而失败，不如扩展预分配文件并追加一个尾部分段 ——
//! 已下载的字节绝不丢弃。扩容次数有上限（`max_expansions`），
//! 让一个永远膨胀分母的服务器以显式错误终止。

use std::sync::{Mutex, MutexGuard, PoisonError};

/// 默认扩容预算。
pub const DEFAULT_MAX_EXPANSIONS: u32 = 3;

#[derive(Debug)]
struct State {
    planned_total: i64,
    expansions: u32,
    max_expansions: u32,
}

/// 单次传输的**计划总量**的可变共享视图。线程安全。
#[derive(Debug)]
pub struct SizePlan {
    state: Mutex<State>,
}

impl SizePlan {
    pub fn new(total: i64, max_expansions: u32) -> Self {
        Self {
            state: Mutex::new(State {
                planned_total: total,
                expansions: 0,
                max_expansions,
            }),
        }
    }

    pub fn with_default_budget(total: i64) -> Self {
        Self::new(total, DEFAULT_MAX_EXPANSIONS)
    }

    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn planned_total(&self) -> i64 {
        self.lock().planned_total
    }

    pub fn expansions(&self) -> u32 {
        self.lock().expansions
    }

    pub fn max_expansions(&self) -> u32 {
        self.lock().max_expansions
    }

    /// 尝试把计划总量抬到 `new_total`。
    ///
    /// - 成功返回新的总量。
    /// - 扩容预算耗尽时返回 `None`（调用方应让传输失败）。
    /// - `new_total` 不大于当前计划时是 no-op，返回当前计划（**不消耗预算**）。
    pub fn expand_to(&self, new_total: i64) -> Option<i64> {
        let mut s = self.lock();
        if new_total <= s.planned_total {
            return Some(s.planned_total);
        }
        if s.expansions >= s.max_expansions {
            return None;
        }
        s.planned_total = new_total;
        s.expansions += 1;
        Some(new_total)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expand_raises_the_plan_and_counts() {
        let p = SizePlan::with_default_budget(1_000);
        assert_eq!(p.expand_to(2_000), Some(2_000));
        assert_eq!(p.planned_total(), 2_000);
        assert_eq!(p.expansions(), 1);
    }

    #[test]
    fn shrinking_or_equal_is_a_no_op_that_costs_no_budget() {
        let p = SizePlan::with_default_budget(1_000);
        assert_eq!(p.expand_to(1_000), Some(1_000));
        assert_eq!(p.expand_to(500), Some(1_000));
        assert_eq!(p.expansions(), 0, "no-op must not consume the budget");
        assert_eq!(p.planned_total(), 1_000);
    }

    #[test]
    fn budget_exhaustion_returns_none() {
        let p = SizePlan::new(1_000, 2);
        assert_eq!(p.expand_to(2_000), Some(2_000));
        assert_eq!(p.expand_to(3_000), Some(3_000));
        // 第三次：预算耗尽。
        assert_eq!(p.expand_to(4_000), None);
        // 计划值保持最后一次成功的值。
        assert_eq!(p.planned_total(), 3_000);
    }

    #[test]
    fn zero_budget_forbids_all_expansion() {
        let p = SizePlan::new(1_000, 0);
        assert_eq!(p.expand_to(2_000), None);
        // 但 no-op 仍然返回当前值。
        assert_eq!(p.expand_to(1_000), Some(1_000));
    }

    #[test]
    fn default_budget_is_three() {
        let p = SizePlan::with_default_budget(0);
        assert_eq!(p.max_expansions(), 3);
        for i in 1..=3 {
            assert_eq!(p.expand_to(i * 100), Some(i * 100));
        }
        assert_eq!(p.expand_to(400), None);
    }

    #[test]
    fn concurrent_expansion_respects_the_budget() {
        use std::sync::Arc;
        let p = Arc::new(SizePlan::new(0, 10));
        let mut handles = Vec::new();
        for t in 0..8 {
            let p = Arc::clone(&p);
            handles.push(std::thread::spawn(move || {
                // 每个线程尝试 5 次扩容；值故意乱序，同时产生真扩容与 no-op。
                for i in 1..=5 {
                    p.expand_to(((t * 7 + i * 13) % 40 + 1) * 100);
                }
            }));
        }
        for h in handles {
            h.join().unwrap();
        }

        // 并发阶段唯一可确定断言的是「从未超发」。
        // （不能断言恰好用满：乱序值下真扩容次数 = 创纪录次数，本身不确定。）
        assert!(
            p.expansions() <= 10,
            "budget must never be exceeded, got {}",
            p.expansions()
        );

        // 串行把预算耗尽，验证「用满后一律拒绝」这条语义。
        while p.expansions() < 10 {
            let next = p.planned_total() + 1_000;
            assert_eq!(p.expand_to(next), Some(next));
        }
        assert_eq!(p.expansions(), 10);
        assert_eq!(
            p.expand_to(p.planned_total() + 1_000),
            None,
            "exhausted budget must deny"
        );
    }
}
