//! 做种目标（seed goal）：下载完成之后还要不要继续上传、上传到什么时候。
//!
//! 对应 `macos/Sources/Siphon/Engines/Aria2/Aria2TorrentBackend.swift` 的
//! `setSeedRatio` / `setSeedTime`。Swift 侧把这两项原样交给 aria2 的
//! `--seed-ratio` / `--seed-time`，Rust 侧没有 aria2，所以判定要自己写。
//!
//! # 为什么用三态枚举而不是两个数字
//!
//! aria2 的两个数字里有**三处方向相反的 `0`**，直接从 Swift 搬过来只会重演同一批困惑：
//!
//! | 选项 | `0` 的含义 |
//! |---|---|
//! | `--seed-ratio` | **不限**比率（下完照样做种） |
//! | `--seed-time` | **不做种**（下完立刻停） |
//!
//! 同一个 `0`，一个是「永远」，一个是「立刻结束」。Swift 在
//! `DownloadStore+SpeedControl.swift` 的注释写「`ratio`/`time` of 0 mean unlimited」，
//! 对 `seed-time` 是**错的** —— 实际生效的永远是 aria2 的语义（下完即停）。
//! 所以这里把它拆成 [`SeedGoal`] 的三个变体，只在 [`SeedGoal::from_targets`]
//! 一处保留 aria2 的数字兼容层，并逐条注明推导。
//!
//! # 默认值必须与 Swift 一致
//!
//! Swift 的 aria2 启动参数带 `--bt-detach-seed-only=true`
//! （`Aria2Bootstrap.swift`），`seed-time` 默认 0，所以**默认行为是「下载完成即
//! 停止，不做种」**。librqbit 的默认恰好相反：完成后会一直做种下去。若不显式
//! 对齐，Rust 版会静默变成一个永远在上传的客户端 —— 既是流量与隐私问题，也会
//! 让任务永远停在「活动中」而不进 `completed`。因此
//! [`SeedGoal::default_goal`] 是 [`SeedGoal::StopWhenComplete`]，要长期做种必须
//! **显式**选 [`SeedGoal::Forever`] 或给出目标。

use std::time::Duration;

/// 做种目标。
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum SeedGoal {
    /// 下载完成即停止上传。等价于 aria2 的 `--seed-time=0` + `--bt-detach-seed-only`。
    StopWhenComplete,
    /// 做到比率或时长任一达标为止；`None` 的那一项不设限。
    Until {
        /// 分享率目标（已上传 / 已下载）。`None` 表示不因比率停。
        ratio: Option<f64>,
        /// 做种时长目标（分钟）。`None` 表示不因时长停。
        minutes: Option<u64>,
    },
    /// 一直做种，直到用户手动暂停或删除。等价于 aria2 的 `--seed-ratio=0`。
    Forever,
}

/// 停止做种的原因，进 `EngineOutcome` / 界面文案用。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SeedStop {
    /// 只是下载完了，本来就打算做完就停。
    Complete,
    /// 分享率达标。
    Ratio,
    /// 做种时长达标。
    Time,
}

impl SeedStop {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Complete => "complete",
            Self::Ratio => "ratio",
            Self::Time => "time",
        }
    }
}

impl Default for SeedGoal {
    fn default() -> Self {
        Self::default_goal()
    }
}

impl SeedGoal {
    /// 与 Swift 版默认行为一致的取值：下载完成即停。
    pub const fn default_goal() -> Self {
        Self::StopWhenComplete
    }

    /// aria2 数字语义的兼容构造。
    ///
    /// 逐条对照 aria2 手册（`--seed-ratio` / `--seed-time`）：
    ///
    /// - `ratio` 为 `0`、负数、`NaN`、无穷 → 视作**未设比率**（aria2 的 `seed-ratio=0`
    ///   是「不论比率都做种」，即不因比率停）。
    /// - `minutes` 为 `Some(0)` → [`SeedGoal::StopWhenComplete`]（aria2 的
    ///   `seed-time=0` 就是「下载完成后不做种」）。
    /// - `minutes` 为 `Some(m)` → 时长目标，`ratio` 若有意义则一并生效，先到先停。
    /// - `minutes` 为 `None` 且 `ratio` 有意义 → 只按比率停。**这一条与 aria2 的
    ///   字面行为不同**：aria2 的 `seed-time` 缺省是 0，会直接盖掉比率目标，导致
    ///   比率设置等于白设（Swift 的 `setSeedRatio` 单独调 `changeOption` 就是这个
    ///   处境）。这里按「调用方特意给了比率」推断其意图，把它当作只按比率停。
    /// - 两者都无效 → [`SeedGoal::StopWhenComplete`]，与 aria2 全局默认一致。
    ///
    /// 所以要「一直做种」不要走这条函数，直接用 [`SeedGoal::Forever`]。
    pub fn from_targets(ratio: Option<f64>, minutes: Option<u64>) -> Self {
        let ratio = ratio.filter(|value| value.is_finite() && *value > 0.0);
        match minutes {
            Some(0) => Self::StopWhenComplete,
            Some(minutes) => Self::Until {
                ratio,
                minutes: Some(minutes),
            },
            None => match ratio {
                Some(ratio) => Self::Until {
                    ratio: Some(ratio),
                    minutes: None,
                },
                None => Self::StopWhenComplete,
            },
        }
    }

    /// 比率目标（`None` 表示不因比率停）。
    pub const fn ratio_target(&self) -> Option<f64> {
        match self {
            Self::Until { ratio, .. } => *ratio,
            Self::StopWhenComplete | Self::Forever => None,
        }
    }

    /// 时长目标（`None` 表示不因时长停）。
    pub const fn time_target(&self) -> Option<Duration> {
        match self {
            Self::Until {
                minutes: Some(minutes),
                ..
            } => Some(Duration::from_secs(*minutes * 60)),
            _ => None,
        }
    }

    /// 完成即停（不做种）。
    pub const fn stops_when_complete(&self) -> bool {
        matches!(self, Self::StopWhenComplete)
    }
}

/// 分享率 = 已上传 / 已下载。
///
/// 不设上限：做种久了比率当然能过 1。已下载为 0 时按对端口径处理 ——
/// 什么都没传过就是 `0.0`，传过但没下过（例如只做种）就是无穷大，
/// 与 qBittorrent 界面显示的 `∞` 一致。
pub fn share_ratio(downloaded: u64, uploaded: u64) -> f64 {
    if downloaded == 0 {
        if uploaded == 0 { 0.0 } else { f64::INFINITY }
    } else {
        uploaded as f64 / downloaded as f64
    }
}

/// 判断是否该停止做种。`None` 表示继续。
///
/// `seeding` 是「下载完成之后又过了多久」，不是任务总时长 —— 用户在下载过程中
/// 等了半小时不该算进做种时长，否则设 30 分钟等于没设。
pub fn evaluate(
    goal: SeedGoal,
    downloaded: u64,
    uploaded: u64,
    seeding: Duration,
) -> Option<SeedStop> {
    match goal {
        SeedGoal::StopWhenComplete => Some(SeedStop::Complete),
        SeedGoal::Forever => None,
        SeedGoal::Until { ratio, minutes } => {
            if let Some(target) = ratio {
                // 已下载为 0（空种子、或元数据里的文件全为 0 字节）时无法计比率。
                // 不因比率停，否则 `share_ratio` 的无穷大会让空种子开跑即结束。
                if downloaded > 0 && share_ratio(downloaded, uploaded) >= target {
                    return Some(SeedStop::Ratio);
                }
            }
            if let Some(minutes) = minutes
                && seeding >= Duration::from_secs(minutes.saturating_mul(60))
            {
                return Some(SeedStop::Time);
            }
            None
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const MINUTE: Duration = Duration::from_secs(60);

    #[test]
    fn default_matches_swift_and_stops_at_completion() {
        // Swift 的 aria2 带 --bt-detach-seed-only + seed-time 默认 0，效果就是下完即停。
        assert_eq!(SeedGoal::default(), SeedGoal::StopWhenComplete);
        assert_eq!(
            evaluate(SeedGoal::StopWhenComplete, 100, 0, Duration::ZERO),
            Some(SeedStop::Complete)
        );
        // 即便已经有上传量也照样停：目标本来就是「不留下来做种」。
        assert_eq!(
            evaluate(SeedGoal::StopWhenComplete, 100, 900, 10 * MINUTE),
            Some(SeedStop::Complete)
        );
    }

    #[test]
    fn forever_never_stops() {
        assert_eq!(
            evaluate(SeedGoal::Forever, 100, 10_000, 10_000 * MINUTE),
            None
        );
    }

    #[test]
    fn ratio_target_stops_exactly_at_threshold() {
        let goal = SeedGoal::Until {
            ratio: Some(1.5),
            minutes: None,
        };
        // 1.49 不够。
        assert_eq!(evaluate(goal, 100, 149, MINUTE), None);
        // 正好 1.5 达标（>= 而非 >，与 aria2 一致）。
        assert_eq!(evaluate(goal, 100, 150, MINUTE), Some(SeedStop::Ratio));
        assert_eq!(evaluate(goal, 100, 900, MINUTE), Some(SeedStop::Ratio));
    }

    #[test]
    fn time_target_stops_exactly_at_threshold() {
        let goal = SeedGoal::Until {
            ratio: None,
            minutes: Some(30),
        };
        assert_eq!(evaluate(goal, 100, 0, 29 * MINUTE), None);
        assert_eq!(evaluate(goal, 100, 0, 30 * MINUTE), Some(SeedStop::Time));
    }

    #[test]
    fn whichever_target_comes_first_wins() {
        let goal = SeedGoal::Until {
            ratio: Some(2.0),
            minutes: Some(10),
        };
        // 比率先到（5 分钟时已经 2.0）。
        assert_eq!(evaluate(goal, 100, 200, 5 * MINUTE), Some(SeedStop::Ratio));
        // 时长先到（40 分钟才 1.2）。
        assert_eq!(evaluate(goal, 100, 120, 10 * MINUTE), Some(SeedStop::Time));
    }

    #[test]
    fn empty_torrent_does_not_stop_on_ratio() {
        // 已下载 0、已上传 0：比率 0，没达标 —— 但即便比率因为无穷大而「达标」也不能停。
        let goal = SeedGoal::Until {
            ratio: Some(0.5),
            minutes: None,
        };
        assert_eq!(evaluate(goal, 0, 0, MINUTE), None);
        assert_eq!(evaluate(goal, 0, 500, MINUTE), None);
    }

    #[test]
    fn share_ratio_handles_zero_download() {
        assert_eq!(share_ratio(0, 0), 0.0);
        assert!(share_ratio(0, 500).is_infinite());
        assert_eq!(share_ratio(200, 100), 0.5);
        assert_eq!(share_ratio(100, 300), 3.0);
    }

    #[test]
    fn from_targets_keeps_aria2_number_semantics() {
        // seed-time=0：下完即停，与 aria2 一致。
        assert_eq!(
            SeedGoal::from_targets(Some(1.5), Some(0)),
            SeedGoal::StopWhenComplete
        );
        // seed-ratio=0：不因比率停。时长未给 → aria2 默认 0 → 下完即停。
        assert_eq!(
            SeedGoal::from_targets(Some(0.0), None),
            SeedGoal::StopWhenComplete
        );
        // 两者都缺 → 与 aria2 全局默认一致。
        assert_eq!(
            SeedGoal::from_targets(None, None),
            SeedGoal::StopWhenComplete
        );
        // 只给时长。
        assert_eq!(
            SeedGoal::from_targets(None, Some(30)),
            SeedGoal::Until {
                ratio: None,
                minutes: Some(30)
            }
        );
        // 只给比率（Swift 单独调 setSeedRatio 的处境，这里按调用方意图理解为只按比率停）。
        assert_eq!(
            SeedGoal::from_targets(Some(1.5), None),
            SeedGoal::Until {
                ratio: Some(1.5),
                minutes: None
            }
        );
        // 畸形比率一律当作未设。
        for bad in [-1.0, f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
            assert_eq!(
                SeedGoal::from_targets(Some(bad), None),
                SeedGoal::StopWhenComplete
            );
        }
    }

    #[test]
    fn accessors_and_names() {
        let goal = SeedGoal::Until {
            ratio: Some(1.0),
            minutes: Some(2),
        };
        assert_eq!(goal.ratio_target(), Some(1.0));
        assert_eq!(goal.time_target(), Some(Duration::from_secs(120)));
        assert!(!goal.stops_when_complete());
        assert!(SeedGoal::StopWhenComplete.stops_when_complete());
        assert_eq!(SeedGoal::Forever.ratio_target(), None);
        assert_eq!(SeedGoal::Forever.time_target(), None);
        assert_eq!(SeedStop::Complete.as_str(), "complete");
        assert_eq!(SeedStop::Ratio.as_str(), "ratio");
        assert_eq!(SeedStop::Time.as_str(), "time");
    }
}
