//! 会话级簿记的行为测试：做种目标表与移除时的清理。
//!
//! 不碰真机 swarm —— 这些判定与 librqbit 的状态无关，纯粹是本 crate 的表。
//! 会话本身用「不监听、不开 DHT、不连 tracker」的最省配置，离线可跑。

use siphon_core::seed::SeedGoal;
use siphon_engine_bt::{BtConfig, BtEngine};

fn offline_engine() -> BtEngine {
    let dir = tempfile::tempdir().expect("临时目录");
    // 把目录交给会话；临时目录要活到引擎析构之后才有意义，但这里只关心簿记，
    // 所以直接泄漏一个路径即可（librqbit 只在启动时用它创建落盘子目录）。
    let path = dir.keep();
    let mut config = BtConfig::new(path);
    config.dht = false;
    config.trackers = false;
    config.local_discovery = false;
    config.listen = None;
    BtEngine::new(config).expect("离线会话应当能建起来")
}

#[test]
fn seed_goal_defaults_to_the_session_value() {
    let engine = offline_engine();
    // 默认与会话一致：下载完成即停（对齐 Swift 的 aria2 行为）。
    assert_eq!(engine.default_seed_goal(), SeedGoal::StopWhenComplete);
    assert_eq!(engine.seed_goal(42), SeedGoal::StopWhenComplete);
}

#[test]
fn seed_goals_are_per_torrent() {
    let engine = offline_engine();
    let forever = SeedGoal::Forever;
    let until_ratio = SeedGoal::Until {
        ratio: Some(1.2),
        minutes: None,
    };

    engine.set_seed_goal(7, forever);
    engine.set_seed_goal(8, until_ratio);

    assert_eq!(engine.seed_goal(7), forever);
    assert_eq!(engine.seed_goal(8), until_ratio);
    // 没设置过的 id 仍走会话默认值，不会互相串。
    assert_eq!(engine.seed_goal(9), SeedGoal::StopWhenComplete);
}

#[test]
fn session_default_is_taken_from_config() {
    let dir = tempfile::tempdir().expect("临时目录");
    let mut config = BtConfig::new(dir.keep());
    config.dht = false;
    config.trackers = false;
    config.listen = None;
    config.seed_goal = SeedGoal::Until {
        ratio: None,
        minutes: Some(45),
    };

    let engine = BtEngine::new(config).expect("离线会话");
    assert_eq!(
        engine.default_seed_goal(),
        SeedGoal::Until {
            ratio: None,
            minutes: Some(45)
        }
    );
    assert_eq!(
        engine.seed_goal(1),
        SeedGoal::Until {
            ratio: None,
            minutes: Some(45)
        }
    );
}

#[test]
fn forgetting_a_torrent_drops_its_bookkeeping() {
    let engine = offline_engine();
    engine.set_seed_goal(3, SeedGoal::Forever);
    assert_eq!(engine.seed_goal(3), SeedGoal::Forever);

    // `remove` 的内部动作。这里单独测它：`remove` 需要一个真的
    // `TorrentHandle`（librqbit 的 `Arc<ManagedTorrent>`），离线造不出来。
    engine.forget_seed_goal(3);
    assert_eq!(engine.seed_goal(3), SeedGoal::StopWhenComplete);
    assert_eq!(engine.default_seed_goal(), SeedGoal::StopWhenComplete);
}
