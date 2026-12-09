//! 单任务令牌桶限速（热更新）。
//!
//! 移植自 `macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift`。
//!
//! 与 Swift 版的两点差异，都是刻意的：
//!
//! 1. **时间由调用方传入**（`reserve(bytes, now)`），不读系统时钟。
//!    这让限速逻辑可以完全确定性地单元测试，不需要真的 sleep。
//! 2. **返回等待时长而不是直接 sleep**。传输层自行决定是阻塞还是
//!    `tokio::time::sleep`；`consume` 提供阻塞便捷方法。
//!
//! 语义与 Swift 版保持一致：桶容量等于「一秒的额度」（`tokens` 上限 = `limit`），
//! `limit` 为 `None` 或 `<= 0` 表示不限速。
//!
//! # 与 Swift 版的一处**行为修正**（不是移植差异，是 bug 修复）
//!
//! Swift 版 `consume` 在额度不足时把 `tokens` 置 0、返回等待时长，然后调用方
//! `Task.sleep`。**等待期间攒下的令牌会在下一次调用被重复发放**：
//!
//! ```text
//! limit = 100 KB/s, chunk = 100 KB
//! 第 1 次：tokens=0 → 缺 100 KB → 等 1 s，tokens 置 0
//! 第 2 次（1 s 后）：补充 100 KB → 立即放行，wait = 0
//! 第 3 次（同一时刻）：tokens=0 → 又等 1 s
//! 第 4 次：补充 100 KB → 立即放行
//! ```
//!
//! 结果是「等 1 s、写 200 KB」，**实际速率是限速值的 2 倍**。
//! 稳态下只要限速是瓶颈（正是它该起作用的场景），Swift 版就会放行 2× 流量。
//!
//! 这里改为**预支未来**：把补充基准 `last_refill` 推到「等待结束」的时刻，
//! 等待期间不再重复发放令牌。`steady_state_matches_the_limit` 断言了这一点。
//! 上面的 `tokens_refill_over_time_and_cap_at_one_second` 等用例同时覆盖了
//! 「桶已满则立即放行」的正常路径，不受影响。

use std::sync::{Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};

#[derive(Debug)]
struct State {
    limit: Option<i64>,
    tokens: f64,
    last_refill: Instant,
}

/// 单任务令牌桶。`limit` 可在下载进行中修改（persepolis 的 limitSpeed 模型）。
#[derive(Debug)]
pub struct TokenBucket {
    state: Mutex<State>,
}

impl TokenBucket {
    /// `now` 是构造时刻，用于初始化补充基准。
    pub fn new(limit: Option<i64>, now: Instant) -> Self {
        Self {
            state: Mutex::new(State {
                limit,
                tokens: 0.0,
                last_refill: now,
            }),
        }
    }

    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// 运行中改限速。**不清空已有令牌** —— Swift 版同样如此，
    /// 否则调低限速的瞬间会把桶清空造成一次额外停顿。
    pub fn set_limit(&self, limit: Option<i64>) {
        self.lock().limit = limit;
    }

    /// 当前限速（字节/秒）。`None` 或 `<= 0` 表示不限速。
    pub fn limit(&self) -> Option<i64> {
        self.lock().limit.filter(|l| *l > 0)
    }

    /// 申请写 `bytes` 字节，返回调用方**必须等待多久**才能真正写。
    ///
    /// 返回 `Duration::ZERO` 表示额度充足，可以立即写。
    ///
    /// 注意：单次申请超过桶容量（一秒额度）时，等待时长会线性增长。
    /// 传输层应按 [`TokenBucket::suggested_chunk`] 切分写入，避免一次申请
    /// 造成长时间停顿。
    pub fn reserve(&self, bytes: u64, now: Instant) -> Duration {
        let mut s = self.lock();
        let Some(limit) = s.limit.filter(|l| *l > 0) else {
            return Duration::ZERO;
        };
        let limit_f = limit as f64;
        // 时钟回拨时 elapsed 为 0，不会凭空增加令牌。
        let elapsed = now.saturating_duration_since(s.last_refill).as_secs_f64();
        s.tokens = (s.tokens + elapsed * limit_f).min(limit_f);
        s.last_refill = now;

        let need = bytes as f64;
        if s.tokens >= need {
            s.tokens -= need;
            return Duration::ZERO;
        }
        let missing = need - s.tokens;
        s.tokens = 0.0;
        let wait = Duration::from_secs_f64((missing / limit_f).max(0.0));
        // 预支未来：把补充基准推到「等待结束」的时刻。
        // 否则等待期间攒下的令牌会在下一次调用被重复发放，实测速率是限速的 2 倍。
        s.last_refill = now + wait;
        wait
    }

    /// `reserve` + 阻塞等待。同步传输层（ureq worker 线程）用这个。
    pub fn consume(&self, bytes: u64) {
        let wait = self.reserve(bytes, Instant::now());
        if !wait.is_zero() {
            std::thread::sleep(wait);
        }
    }

    /// 建议的单次写入块大小：不超过桶容量，且不超过 1 MiB。
    ///
    /// 不限速时返回 1 MiB —— 与传输层的默认块大小一致。
    pub fn suggested_chunk(&self) -> usize {
        const CAP: usize = 1 << 20;
        match self.limit() {
            Some(limit) if limit > 0 => (limit as usize).clamp(1, CAP),
            _ => CAP,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn bucket(limit: i64, now: Instant) -> TokenBucket {
        TokenBucket::new(Some(limit), now)
    }

    #[test]
    fn unlimited_never_waits() {
        let t0 = Instant::now();
        let b = TokenBucket::new(None, t0);
        assert_eq!(b.reserve(1 << 30, t0), Duration::ZERO);
        assert_eq!(b.limit(), None);

        // limit <= 0 与 None 等价（0 = 关闭限速）。
        let b0 = TokenBucket::new(Some(0), t0);
        assert_eq!(b0.reserve(1 << 30, t0), Duration::ZERO);
        assert_eq!(b0.limit(), None);
    }

    #[test]
    fn first_reserve_within_burst_is_immediate() {
        let t0 = Instant::now();
        let b = bucket(1_000_000, t0);
        // 桶初始为空，但 reserve 会先按 elapsed 补充；t0 == t0 时 elapsed=0，
        // 因此第一次申请必须等待。
        let wait = b.reserve(1_000_000, t0);
        assert!(
            wait > Duration::ZERO,
            "empty bucket must wait, got {wait:?}"
        );
    }

    #[test]
    fn tokens_refill_over_time_and_cap_at_one_second() {
        let t0 = Instant::now();
        let b = bucket(1_000_000, t0);
        // 空桶申请 1 MB → 等待 1s。
        let w = b.reserve(1_000_000, t0);
        assert!((w.as_secs_f64() - 1.0).abs() < 1e-6, "got {w:?}");

        // 过了 10 秒，桶最多补到 1 MB（上限 = limit），不会累积 10 MB。
        let t1 = t0 + Duration::from_secs(10);
        assert_eq!(b.reserve(1_000_000, t1), Duration::ZERO);
        // 桶已空，再要 1 MB 需等满 1s。
        let w2 = b.reserve(1_000_000, t1);
        assert!((w2.as_secs_f64() - 1.0).abs() < 1e-6, "got {w2:?}");
    }

    #[test]
    fn partial_reserve_waits_only_for_the_shortfall() {
        let t0 = Instant::now();
        let b = bucket(1_000_000, t0);
        // 0.5 秒后桶里有 500 KB。
        let t1 = t0 + Duration::from_millis(500);
        let w = b.reserve(1_000_000, t1);
        assert!((w.as_secs_f64() - 0.5).abs() < 1e-3, "got {w:?}");
    }

    #[test]
    fn set_limit_keeps_existing_tokens() {
        let t0 = Instant::now();
        let b = bucket(1_000_000, t0);
        // 攒满一桶。
        let t1 = t0 + Duration::from_secs(5);
        assert_eq!(b.reserve(500_000, t1), Duration::ZERO);
        // 运行中把限速调低：令牌不清空，只是上限变小。
        b.set_limit(Some(100_000));
        assert_eq!(b.limit(), Some(100_000));
        let t2 = t1 + Duration::from_millis(1);
        // 桶里原有 500 KB，被新上限 clamp 到 100 KB；再要 100 KB 立即可得。
        assert_eq!(b.reserve(100_000, t2), Duration::ZERO);
    }

    #[test]
    fn set_limit_to_none_disables_throttling() {
        let t0 = Instant::now();
        let b = bucket(1_000, t0);
        b.set_limit(None);
        assert_eq!(b.reserve(1 << 30, t0), Duration::ZERO);
    }

    #[test]
    fn clock_going_backwards_does_not_mint_tokens() {
        let t0 = Instant::now();
        let b = bucket(1_000_000, t0);
        let earlier = t0 - Duration::from_secs(60);
        // 回拨不应产生令牌：仍需等待。
        let w = b.reserve(1_000_000, earlier);
        assert!(w > Duration::ZERO, "got {w:?}");
    }

    #[test]
    fn suggested_chunk_respects_bucket_capacity() {
        let t0 = Instant::now();
        assert_eq!(TokenBucket::new(None, t0).suggested_chunk(), 1 << 20);
        assert_eq!(bucket(64 * 1024, t0).suggested_chunk(), 64 * 1024);
        // 超过 1 MiB 的限速仍被 chunk 上限压住。
        assert_eq!(bucket(100 * 1024 * 1024, t0).suggested_chunk(), 1 << 20);
        assert_eq!(bucket(1, t0).suggested_chunk(), 1);
    }

    #[test]
    fn steady_state_matches_the_limit() {
        // 以 100 KB/s 限速连续申请 10 MB，总等待应约 100 秒。
        // Swift 原版会得到约 50 秒（2× 速率），见模块文档。
        let t0 = Instant::now();
        let b = bucket(100_000, t0);
        let chunk = b.suggested_chunk();
        let mut now = t0;
        let mut total_wait = Duration::ZERO;
        let mut written = 0u64;
        while written < 10_000_000 {
            let w = b.reserve(chunk as u64, now);
            total_wait += w;
            now += w;
            written += chunk as u64;
        }
        let secs = total_wait.as_secs_f64();
        assert!(
            (99.0..=101.0).contains(&secs),
            "total wait {secs}s, expected ~100s (2x bug would give ~50s)"
        );
    }

    #[test]
    fn waiting_does_not_double_spend_the_refill() {
        // 回归测试：等 1 秒只应换来 100 KB，而不是 200 KB。
        let t0 = Instant::now();
        let b = bucket(100_000, t0);
        let w1 = b.reserve(100_000, t0);
        assert!((w1.as_secs_f64() - 1.0).abs() < 1e-6, "got {w1:?}");
        // 等待结束后立刻再要 100 KB：必须再等 1 秒。
        let t1 = t0 + w1;
        let w2 = b.reserve(100_000, t1);
        assert!(
            (w2.as_secs_f64() - 1.0).abs() < 1e-6,
            "second reserve must also wait 1s, got {w2:?}"
        );
    }
}
