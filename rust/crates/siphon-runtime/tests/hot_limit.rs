//! 运行中改单任务限速的接线验证。
//!
//! 这里测的不是「令牌桶算得对不对」（那是 `siphon-core::throttle` 的事），
//! 而是**同一个桶终于是同一个对象**：驱动建桶、引擎拿引用、`set_task_speed_limit`
//! 改它。三者只要有一个环节复制了一份，热改就会静默失效 —— 而且从外部
//! 完全看不出来（任务照跑，只是速率没变）。

use std::sync::atomic::AtomicBool;
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use siphon_core::engine::{
    Capabilities, Capability, DownloadEngine, EngineOutcome, EngineRegistry, EngineTask,
};
use siphon_core::model::DownloadProtocol;
use siphon_runtime::{BlockingDriver, ProgressFn};

/// 记下每次循环看到的限速值，然后假装跑完。
type Seen = Arc<Mutex<Vec<Option<i64>>>>;

fn polling_driver(seen: Seen, live: bool) -> BlockingDriver {
    let driver = BlockingDriver::new(
        "polling",
        vec![DownloadProtocol::Https],
        Capabilities::none().with(Capability::PerTaskLimit),
        move |_task: &EngineTask, _cancel: &Arc<AtomicBool>, progress: &ProgressFn, limiter| {
            // 引擎侧只能看到桶；它每轮读一次 limit，正好像真实引擎每块读一次。
            for _ in 0..50 {
                seen.lock().unwrap().push(limiter.limit());
                progress(1, 100);
                thread::sleep(Duration::from_millis(5));
            }
            Ok(EngineOutcome {
                total: 100,
                downloaded: 100,
                resumed: false,
                peak_connections: 1,
            })
        },
    );
    if live {
        driver.with_live_limit()
    } else {
        driver
    }
}

fn task(id: &str, limit: Option<i64>) -> EngineTask {
    let mut task = EngineTask::from_record(&siphon_core::model::TaskRecord {
        id: id.into(),
        name: format!("{id}.bin"),
        source: format!("https://example.com/{id}.bin"),
        destination: format!("/tmp/{id}.bin"),
        proto: "https".into(),
        state: "pending".into(),
        queue_name: "main".into(),
        downloaded: 0,
        total: 0,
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
        speed_limit: limit,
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
    });
    task.speed_limit = limit;
    task
}

fn wait_for(mut condition: impl FnMut() -> bool) -> bool {
    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline {
        if condition() {
            return true;
        }
        thread::sleep(Duration::from_millis(5));
    }
    false
}

#[test]
fn the_bucket_the_engine_reads_is_the_one_the_driver_mutates() {
    let seen: Seen = Arc::new(Mutex::new(Vec::new()));
    let driver = polling_driver(Arc::clone(&seen), true);
    let registry = EngineRegistry::new(vec![Arc::new(driver) as Arc<dyn DownloadEngine>]);
    let engine = registry.by_name("polling").expect("注册过");

    let handle = engine
        .submit(task("a", Some(1024)), Arc::new(NullSink))
        .expect("提交成功");

    // 开跑时的值必须是任务上的那个。
    assert!(wait_for(|| !seen.lock().unwrap().is_empty()));
    assert_eq!(seen.lock().unwrap()[0], Some(1024));

    engine
        .set_task_speed_limit(&handle, Some(8192))
        .expect("声明了 with_live_limit 就必须真的能改");
    assert!(
        wait_for(|| seen.lock().unwrap().contains(&Some(8192))),
        "引擎侧必须看到新值；实得：{:?}",
        seen.lock().unwrap()
    );

    // 解除限速也要透传过去（`None` 与 0 在桶里等价，但这里要看到 None）。
    engine.set_task_speed_limit(&handle, None).expect("解除");
    assert!(wait_for(|| seen.lock().unwrap().contains(&None)));
}

#[test]
fn without_the_declaration_hot_change_is_refused() {
    let seen: Seen = Arc::new(Mutex::new(Vec::new()));
    // 同一个闭包、同样用到了桶，但没有 `with_live_limit()`：
    // 这条分支对应「子进程引擎」——限速是启动参数，改不了运行中的进程。
    let driver = polling_driver(Arc::clone(&seen), false);
    let registry = EngineRegistry::new(vec![Arc::new(driver) as Arc<dyn DownloadEngine>]);
    let engine = registry.by_name("polling").expect("注册过");

    let handle = engine
        .submit(task("a", Some(1024)), Arc::new(NullSink))
        .expect("提交成功");
    let error = engine
        .set_task_speed_limit(&handle, Some(8192))
        .expect_err("没声明就不许假装改成功");
    assert!(
        error.to_string().contains("启动参数") || error.to_string().contains("运行中"),
        "错误文案要说清为什么：{error}"
    );
    // 引擎侧的观测值从头到尾只有 1024，证明拒绝是真的拒绝。
    assert!(wait_for(|| seen.lock().unwrap().len() > 5));
    assert!(
        seen.lock().unwrap().iter().all(|l| *l == Some(1024)),
        "被拒绝的修改不得漏进桶里"
    );
}

#[test]
fn unknown_handle_is_an_error_not_a_silent_noop() {
    let seen: Seen = Arc::new(Mutex::new(Vec::new()));
    let driver = polling_driver(seen, true);
    let registry = EngineRegistry::new(vec![Arc::new(driver) as Arc<dyn DownloadEngine>]);
    let engine = registry.by_name("polling").expect("注册过");
    let error = engine
        .set_task_speed_limit(
            &siphon_core::engine::EngineHandle::new("polling", 999),
            Some(1),
        )
        .expect_err("不存在的句柄要报错");
    assert!(error.to_string().contains("999"), "{error}");
}

/// 只关心热改接线，回调全部忽略。
struct NullSink;

impl siphon_core::engine::EngineSink for NullSink {
    fn progress(
        &self,
        _id: &siphon_core::engine::TaskId,
        _progress: siphon_core::engine::EngineProgress,
    ) {
    }
    fn finished(
        &self,
        _id: &siphon_core::engine::TaskId,
        _outcome: siphon_core::engine::EngineOutcome,
    ) {
    }
    fn failed(&self, _id: &siphon_core::engine::TaskId, _error: siphon_core::engine::EngineError) {}
    fn stopped(&self, _id: &siphon_core::engine::TaskId) {}
}
