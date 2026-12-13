//! 管理器端到端：任务表 → 调度 → 引擎回调 → 落盘 → 重启恢复。
//!
//! 用可编排的假引擎而不是真网络：这些测的是**编排正确性**（谁被提交、
//! 状态怎么写、什么时候落盘），真传输由各引擎自己的集成测试覆盖。

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use siphon_core::engine::{
    Capabilities, DownloadEngine, EngineError, EngineHandle, EngineOutcome, EngineProgress,
    EngineRegistry, EngineSink, EngineTask,
};
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_core::scheduler::{QueueSpec, QueueTable};
use siphon_runtime::{DownloadManager, ManagerConfig};

// ---------------------------------------------------------------- 假引擎

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Act {
    /// 立刻报完成。
    Finish,
    /// 立刻报失败。
    Fail,
    /// 报一次进度后什么都不做（模拟「还在下载」）。
    Hang,
}

struct Fake {
    name: &'static str,
    protocols: Vec<DownloadProtocol>,
    act: Act,
    submitted: Mutex<Vec<String>>,
    paused: Mutex<Vec<u64>>,
    resumed: Mutex<Vec<u64>>,
    removed: Mutex<Vec<(u64, bool)>>,
    /// 热改单任务限速的调用记录：(句柄 token, 新值)。
    limits: Mutex<Vec<(u64, Option<i64>)>>,
    next_token: AtomicU64,
}

impl Fake {
    fn new(name: &'static str, protocols: Vec<DownloadProtocol>, act: Act) -> Arc<Self> {
        Arc::new(Self {
            name,
            protocols,
            act,
            submitted: Mutex::new(Vec::new()),
            paused: Mutex::new(Vec::new()),
            resumed: Mutex::new(Vec::new()),
            removed: Mutex::new(Vec::new()),
            limits: Mutex::new(Vec::new()),
            next_token: AtomicU64::new(1),
        })
    }

    fn as_engine(fake: &Arc<Self>) -> Arc<dyn DownloadEngine> {
        Arc::clone(fake) as Arc<dyn DownloadEngine>
    }

    fn submitted(&self) -> Vec<String> {
        self.submitted.lock().unwrap().clone()
    }
}

impl DownloadEngine for Fake {
    fn name(&self) -> &'static str {
        self.name
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        self.protocols.contains(&protocol)
    }

    fn capabilities(&self) -> Capabilities {
        Capabilities::none()
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        self.submitted.lock().unwrap().push(task.id.clone());
        let token = self.next_token.fetch_add(1, Ordering::Relaxed);
        let id = task.id.clone();
        let act = self.act;
        // 在独立线程里回调：模拟真实引擎「submit 返回后才推进」，
        // 顺带验证管理器没有持锁调用 submit。
        thread::spawn(move || {
            sink.progress(
                &id,
                EngineProgress {
                    downloaded: 50,
                    total: 100,
                    uploaded: 0,
                    speed: 10,
                },
            );
            match act {
                Act::Finish => sink.finished(
                    &id,
                    EngineOutcome {
                        total: 100,
                        downloaded: 100,
                        resumed: false,
                        peak_connections: 1,
                    },
                ),
                Act::Fail => sink.failed(&id, EngineError::Failed("模拟失败".into())),
                Act::Hang => {}
            }
        });
        Ok(EngineHandle::new(self.name, token))
    }

    fn pause(&self, handle: &EngineHandle) -> Result<(), EngineError> {
        self.paused.lock().unwrap().push(handle.token);
        Ok(())
    }

    fn resume(&self, handle: &EngineHandle, _sink: Arc<dyn EngineSink>) -> Result<(), EngineError> {
        self.resumed.lock().unwrap().push(handle.token);
        Ok(())
    }

    fn remove(&self, handle: &EngineHandle, delete_partial: bool) -> Result<(), EngineError> {
        self.removed
            .lock()
            .unwrap()
            .push((handle.token, delete_partial));
        Ok(())
    }

    fn set_task_speed_limit(
        &self,
        handle: &EngineHandle,
        limit: Option<i64>,
    ) -> Result<(), EngineError> {
        self.limits.lock().unwrap().push((handle.token, limit));
        Ok(())
    }
}

// ---------------------------------------------------------------- 辅助

fn record(id: &str, proto: &str) -> TaskRecord {
    TaskRecord {
        id: id.into(),
        name: format!("{id}.bin"),
        source: format!("https://example.com/{id}.bin"),
        destination: format!("/tmp/{id}.bin"),
        proto: proto.into(),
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
    }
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

fn open(dir: &std::path::Path, engines: Vec<Arc<dyn DownloadEngine>>) -> Arc<DownloadManager> {
    let (manager, _report) =
        DownloadManager::open(ManagerConfig::new(dir), EngineRegistry::new(engines)).unwrap();
    manager
}

// ---------------------------------------------------------------- 用例

#[test]
fn submits_then_completes() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new(
        "http",
        vec![DownloadProtocol::Http, DownloadProtocol::Https],
        Act::Finish,
    );
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    manager.add(record("t1", "https")).unwrap();
    assert!(
        wait_for(|| manager.get("t1").is_some_and(|r| r.state == "completed")),
        "任务应完成，实际 {:?}",
        manager.get("t1")
    );
    let row = manager.get("t1").unwrap();
    assert_eq!(row.downloaded, 100);
    assert_eq!(row.total, 100);
    assert!(row.completed_at.is_some(), "完成时间必须写入");
    assert!(row.error.is_none());
    assert_eq!(fake.submitted(), vec!["t1"]);
}

#[test]
fn failure_is_recorded_as_error() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Fail);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    manager.add(record("t1", "https")).unwrap();
    assert!(wait_for(|| manager
        .get("t1")
        .is_some_and(|r| r.state == "error")));
    assert_eq!(
        manager.get("t1").unwrap().error.as_deref(),
        Some("模拟失败")
    );
}

#[test]
fn unsupported_protocol_is_refused_before_anything_moves() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Finish);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    // sftp 没有引擎（siphon-engine-ssh 尚未实现）—— 必须当场拒绝，
    // 而不是先加进列表再变成一条永远 pending 的死行。
    assert!(manager.add(record("t1", "sftp")).is_err());
    assert!(manager.get("t1").is_none());
    assert!(!manager.can_accept(DownloadProtocol::Sftp));
    assert!(manager.can_accept(DownloadProtocol::Https));
}

#[test]
fn global_concurrency_is_respected() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let mut config = ManagerConfig::new(dir.path());
    config.global_concurrent = 2;
    config.queues = QueueTable::new(vec![QueueSpec::new("main", 2)]);
    let (manager, _) =
        DownloadManager::open(config, EngineRegistry::new(vec![Fake::as_engine(&fake)])).unwrap();

    for id in ["a", "b", "c"] {
        manager.add(record(id, "https")).unwrap();
    }
    let active = manager
        .tasks()
        .iter()
        .filter(|r| r.state == "active")
        .count();
    assert_eq!(active, 2, "并发上限 2，第三个必须排队");
    assert_eq!(manager.get("c").unwrap().state, "pending");
    assert_eq!(fake.submitted(), vec!["a", "b"]);
}

#[test]
fn pause_and_resume_reach_the_engine() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    manager.add(record("t1", "https")).unwrap();
    assert!(wait_for(|| manager.get("t1").unwrap().state == "active"));

    manager.pause("t1").unwrap();
    assert_eq!(manager.get("t1").unwrap().state, "paused");
    assert_eq!(fake.paused.lock().unwrap().len(), 1, "暂停必须下发到引擎");

    manager.resume("t1").unwrap();
    assert_eq!(manager.get("t1").unwrap().state, "active");
    assert_eq!(fake.resumed.lock().unwrap().len(), 1, "恢复必须下发到引擎");
}

#[test]
fn resume_without_handle_reschedules() {
    // 从未提交过（paused 状态直接 resume）→ 走 start_pending 而不是 engine.resume。
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    let mut row = record("t1", "https");
    row.state = "paused".into();
    manager.add(row).unwrap();
    assert_eq!(
        manager.get("t1").unwrap().state,
        "paused",
        "paused 不该被自动启动"
    );
    assert!(fake.submitted().is_empty());

    manager.resume("t1").unwrap();
    assert!(wait_for(|| manager.get("t1").unwrap().state == "active"));
    assert_eq!(fake.submitted(), vec!["t1"]);
}

#[test]
fn remove_forgets_the_task_and_tells_the_engine() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    manager.add(record("t1", "https")).unwrap();
    assert!(wait_for(|| manager.get("t1").unwrap().state == "active"));

    manager.remove("t1", true).unwrap();
    assert!(manager.get("t1").is_none());
    let removed = fake.removed.lock().unwrap().clone();
    assert_eq!(removed.len(), 1);
    assert!(removed[0].1, "delete_partial 必须透传");
}

#[test]
fn interrupted_active_task_restores_as_paused() {
    let dir = tempfile::tempdir().unwrap();
    {
        let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
        let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);
        manager.add(record("t1", "https")).unwrap();
        assert!(wait_for(|| manager.get("t1").unwrap().state == "active"));
        // 落盘时 state=active、wasActive=true —— 这正是「被退出打断」的现场。
        manager.flush().unwrap();
    }

    // 模拟重启：新的管理器读同一目录。
    let fake2 = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake2)]);
    assert_eq!(
        manager.get("t1").unwrap().state,
        "paused",
        "被打断的任务必须降为 paused（引擎句柄不过夜）"
    );
    assert!(fake2.submitted().is_empty(), "重启不得自动重开任务");
}

#[test]
fn completed_task_survives_restart() {
    let dir = tempfile::tempdir().unwrap();
    {
        let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Finish);
        let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);
        manager.add(record("t1", "https")).unwrap();
        assert!(wait_for(|| manager.get("t1").unwrap().state == "completed"));
        manager.flush().unwrap();
    }
    let fake2 = Fake::new("http", vec![DownloadProtocol::Https], Act::Finish);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake2)]);
    assert_eq!(manager.get("t1").unwrap().state, "completed");
    assert_eq!(manager.get("t1").unwrap().downloaded, 100);
}

#[test]
fn completion_callback_does_not_override_error() {
    // 契约 §1.3 第 3 条：校验和已失败的任务不得被迟到回调改成 completed。
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Fail);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);
    manager.add(record("t1", "https")).unwrap();
    assert!(wait_for(|| manager.get("t1").unwrap().state == "error"));

    let sink: Arc<dyn EngineSink> = manager.clone();
    sink.finished(
        &"t1".to_string(),
        EngineOutcome {
            total: 100,
            downloaded: 100,
            resumed: false,
            peak_connections: 1,
        },
    );
    assert_eq!(
        manager.get("t1").unwrap().state,
        "error",
        "已判错的任务不得被完成回调覆盖"
    );
}

#[test]
fn cancelled_failure_is_treated_as_pause() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);
    manager.add(record("t1", "https")).unwrap();
    assert!(wait_for(|| manager.get("t1").unwrap().state == "active"));

    let sink: Arc<dyn EngineSink> = manager.clone();
    sink.failed(&"t1".to_string(), EngineError::Cancelled);
    assert_eq!(
        manager.get("t1").unwrap().state,
        "paused",
        "取消是暂停，不是错误"
    );
    assert!(manager.get("t1").unwrap().error.is_none());
}

#[test]
fn tick_coalesces_writes() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);
    manager.add(record("t1", "https")).unwrap();
    assert!(wait_for(|| manager.get("t1").unwrap().state == "active"));

    manager.flush().unwrap();
    let after_first = manager.writes();
    // 没有变化时反复 tick 不应产生写盘。
    for _ in 0..5 {
        manager.tick().unwrap();
    }
    assert_eq!(manager.writes(), after_first, "无变化时不得重复写盘");
}

#[test]
fn speed_limit_folds_global_and_queue_share() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let mut config = ManagerConfig::new(dir.path());
    config.global_limit = Some(1000);
    config.queues = QueueTable::new(vec![QueueSpec::new("main", 4)]);
    let (manager, _) =
        DownloadManager::open(config, EngineRegistry::new(vec![Fake::as_engine(&fake)])).unwrap();
    assert_eq!(manager.effective_global_limit(), Some(1000));

    manager.set_turtle_limit(Some(300));
    assert_eq!(
        manager.effective_global_limit(),
        Some(300),
        "乌龟模式取更小的那个"
    );

    // 「只在用电脑时限速」生效且用户离开：完全放开。
    manager.set_user_active(false);
    assert_eq!(
        manager.effective_global_limit(),
        Some(300),
        "未开启该选项时不受影响"
    );
}

#[test]
fn scheduled_task_waits_for_its_time() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    let mut row = record("later", "https");
    // 2030 年才到点。
    row.start_at = Some("2030-01-01T00:00:00Z".into());
    manager.add(row).unwrap();
    assert_eq!(manager.get("later").unwrap().state, "pending");
    assert!(fake.submitted().is_empty(), "定时未到点不得提交");

    // 过去时间点的任务照常启动。
    let mut now = record("now", "https");
    now.start_at = Some("2020-01-01T00:00:00Z".into());
    manager.add(now).unwrap();
    assert!(wait_for(|| manager.get("now").unwrap().state == "active"));
}

// ---------------------------------------------------------------- 热改限速

/// 不支持热改的引擎：如实报 `NotSupported`，管理器要把它列进 `deferred`。
struct Frozen {
    inner: Arc<Fake>,
}

impl DownloadEngine for Frozen {
    fn name(&self) -> &'static str {
        self.inner.name
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        self.inner.protocols.contains(&protocol)
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        self.inner.submit(task, sink)
    }

    fn pause(&self, handle: &EngineHandle) -> Result<(), EngineError> {
        self.inner.pause(handle)
    }

    fn resume(&self, handle: &EngineHandle, sink: Arc<dyn EngineSink>) -> Result<(), EngineError> {
        self.inner.resume(handle, sink)
    }

    fn remove(&self, handle: &EngineHandle, delete_partial: bool) -> Result<(), EngineError> {
        self.inner.remove(handle, delete_partial)
    }
    // 不覆盖 `set_task_speed_limit`：用 trait 默认实现，也就是 NotSupported。
}

#[test]
fn hot_changing_a_limit_reaches_the_running_task() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Hang);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    manager.add(record("a", "https")).unwrap();
    manager.start_pending();
    assert!(wait_for(|| manager.get("a").unwrap().state == "active"));

    // 任务自己的限速。
    let change = manager.set_task_limit("a", Some(2048)).unwrap();
    assert_eq!(change.applied, vec!["a".to_string()]);
    assert!(change.deferred.is_empty());
    assert_eq!(manager.applied_limit("a"), Some(Some(2048)));
    assert_eq!(
        fake.limits.lock().unwrap().last().copied().map(|(_, l)| l),
        Some(Some(2048)),
        "引擎必须真的收到新值"
    );

    // 同样的值再来一次不该再打扰引擎：UI 拖一次滑块会连发十几个设置。
    let before = fake.limits.lock().unwrap().len();
    let again = manager.set_task_limit("a", Some(2048)).unwrap();
    assert!(again.applied.is_empty(), "值没变就不该再推一次");
    assert_eq!(fake.limits.lock().unwrap().len(), before);

    // 全局限速比单任务更小 → 实际生效值取更小的那个。
    let change = manager.set_global_limit(Some(1000));
    assert_eq!(change.applied, vec!["a".to_string()]);
    assert_eq!(
        manager.applied_limit("a"),
        Some(Some(1000)),
        "全局 1000 应该压过单任务 2048"
    );

    // 解除全局限速：回到任务自己的 2048。
    let change = manager.set_global_limit(None);
    assert_eq!(change.applied, vec!["a".to_string()]);
    assert_eq!(manager.applied_limit("a"), Some(Some(2048)));
}

#[test]
fn engines_that_cannot_hot_change_are_reported_not_silently_ignored() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("frozen", vec![DownloadProtocol::Https], Act::Hang);
    let frozen = Arc::new(Frozen {
        inner: Arc::clone(&fake),
    });
    let manager = open(dir.path(), vec![frozen as Arc<dyn DownloadEngine>]);

    manager.add(record("a", "https")).unwrap();
    manager.start_pending();
    assert!(wait_for(|| manager.get("a").unwrap().state == "active"));

    let change = manager.set_global_limit(Some(5000));
    assert!(change.applied.is_empty());
    assert!(change.has_deferred());
    assert_eq!(change.deferred.len(), 1);
    assert!(
        change.deferred[0].1.contains("运行中"),
        "原因要能看懂，实得：{}",
        change.deferred[0].1
    );
    // 没生效就不该记进 applied —— 否则下次真改到这里会被当成「没变化」。
    assert_eq!(manager.applied_limit("a"), None);
}

#[test]
fn limit_change_ignores_finished_tasks() {
    let dir = tempfile::tempdir().unwrap();
    let fake = Fake::new("http", vec![DownloadProtocol::Https], Act::Finish);
    let manager = open(dir.path(), vec![Fake::as_engine(&fake)]);

    manager.add(record("done", "https")).unwrap();
    manager.start_pending();
    assert!(wait_for(
        || manager.get("done").unwrap().state == "completed"
    ));

    let change = manager.set_global_limit(Some(123));
    assert!(change.applied.is_empty(), "已完成的任务没有传输可限速");
}

// ---------------------------------------------------------------- 死锁与重复提交

/// `submit` 期间就把任务判错，逼 `start_pending` 走「归还句柄」那条路；
/// `remove` 里再回调一次管理器 —— 真机上 BT 就是在这里 `join` 轮询线程，
/// 而那个线程正堵在 `sink.progress` 上等管理器锁。
///
/// 持锁归还 = 自己等自己。这条用例是那次真机死锁（主线程永久卡在
/// `pthread_join`、`/tasks` 全部超时）的回归门。
struct GiveBack {
    sink: Mutex<Option<Arc<dyn EngineSink>>>,
    id: Mutex<String>,
    removed: AtomicU64,
}

impl DownloadEngine for GiveBack {
    fn name(&self) -> &'static str {
        "give-back"
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        protocol == DownloadProtocol::Https
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        // submit 在锁外，此刻回调是合法的：任务因此变成 error，
        // 回到第三段时它已不是 pending，必然要归还句柄。
        sink.failed(&task.id, EngineError::Failed("抢跑".into()));
        *self.sink.lock().unwrap() = Some(sink);
        *self.id.lock().unwrap() = task.id.clone();
        Ok(EngineHandle::new("give-back", 1))
    }

    fn pause(&self, _handle: &EngineHandle) -> Result<(), EngineError> {
        Ok(())
    }

    fn resume(
        &self,
        _handle: &EngineHandle,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<(), EngineError> {
        Ok(())
    }

    fn remove(&self, _handle: &EngineHandle, _delete_partial: bool) -> Result<(), EngineError> {
        let sink = self
            .sink
            .lock()
            .unwrap()
            .clone()
            .expect("submit 已经存下 sink");
        let id = self.id.lock().unwrap().clone();
        sink.progress(
            &id,
            EngineProgress {
                downloaded: 1,
                total: 2,
                uploaded: 0,
                speed: 0,
            },
        );
        self.removed.fetch_add(1, Ordering::SeqCst);
        Ok(())
    }
}

#[test]
fn giving_the_handle_back_must_not_hold_the_manager_lock() {
    let dir = tempfile::tempdir().unwrap();
    let engine = Arc::new(GiveBack {
        sink: Mutex::new(None),
        id: Mutex::new(String::new()),
        removed: AtomicU64::new(0),
    });
    let manager = open(
        dir.path(),
        vec![Arc::clone(&engine) as Arc<dyn DownloadEngine>],
    );

    let (tx, rx) = std::sync::mpsc::channel();
    let worker = Arc::clone(&manager);
    thread::spawn(move || {
        let _ = worker.add(record("t1", "https"));
        let _ = tx.send(());
    });

    rx.recv_timeout(Duration::from_secs(5))
        .expect("归还句柄时不得持有管理器锁（否则引擎回调会自死锁）");
    assert_eq!(engine.removed.load(Ordering::SeqCst), 1, "句柄必须还回去");
}

/// `submit` 里睡一觉，把「锁内决策 → 锁外提交 → 锁内回写」的窗口撑开，
/// 让并发的调度轮有机会看到同一个 pending 任务。
struct SlowSubmit {
    submitted: Mutex<Vec<String>>,
    delay: Duration,
    next_token: AtomicU64,
}

impl DownloadEngine for SlowSubmit {
    fn name(&self) -> &'static str {
        "slow"
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        protocol == DownloadProtocol::Https
    }

    fn submit(
        &self,
        task: EngineTask,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        self.submitted.lock().unwrap().push(task.id.clone());
        thread::sleep(self.delay);
        let token = self.next_token.fetch_add(1, Ordering::Relaxed);
        Ok(EngineHandle::new("slow", token))
    }

    fn pause(&self, _handle: &EngineHandle) -> Result<(), EngineError> {
        Ok(())
    }

    fn resume(
        &self,
        _handle: &EngineHandle,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<(), EngineError> {
        Ok(())
    }

    fn remove(&self, _handle: &EngineHandle, _delete_partial: bool) -> Result<(), EngineError> {
        Ok(())
    }
}

#[test]
fn concurrent_scheduling_submits_a_pending_task_only_once() {
    let dir = tempfile::tempdir().unwrap();
    let engine = Arc::new(SlowSubmit {
        submitted: Mutex::new(Vec::new()),
        delay: Duration::from_millis(300),
        next_token: AtomicU64::new(1),
    });
    let manager = open(
        dir.path(),
        vec![Arc::clone(&engine) as Arc<dyn DownloadEngine>],
    );

    // 主调度轮（`add` 内部）先卡在 submit 的睡眠里；此时任务仍是 pending，
    // 并发的调度轮若没有认领就会再提交一次。
    let adder = {
        let worker = Arc::clone(&manager);
        thread::spawn(move || worker.add(record("t1", "https")).unwrap())
    };
    thread::sleep(Duration::from_millis(50));
    let racers: Vec<_> = (0..4)
        .map(|_| {
            let worker = Arc::clone(&manager);
            thread::spawn(move || {
                worker.start_pending();
            })
        })
        .collect();

    adder.join().unwrap();
    for racer in racers {
        racer.join().unwrap();
    }

    let submitted = engine.submitted.lock().unwrap().clone();
    assert_eq!(
        submitted,
        vec!["t1".to_string()],
        "同一个 pending 任务只能提交一次（BT 真机曾因此起两个轮询线程）"
    );
    assert!(wait_for(|| manager
        .get("t1")
        .is_some_and(|r| r.state == "active")));
}

// ---------------------------------------------------------------- 元数据回填

/// 模拟元数据晚到的引擎（BT 磁力链接）：submit 之后才知道真名与落点。
struct Resolves {
    name: String,
    destination: String,
}

impl DownloadEngine for Resolves {
    fn name(&self) -> &'static str {
        "resolves"
    }

    fn supports(&self, protocol: DownloadProtocol) -> bool {
        protocol == DownloadProtocol::Https
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError> {
        sink.resolved(&task.id, &self.name, &self.destination);
        Ok(EngineHandle::new("resolves", 1))
    }

    fn pause(&self, _handle: &EngineHandle) -> Result<(), EngineError> {
        Ok(())
    }

    fn resume(
        &self,
        _handle: &EngineHandle,
        _sink: Arc<dyn EngineSink>,
    ) -> Result<(), EngineError> {
        Ok(())
    }

    fn remove(&self, _handle: &EngineHandle, _delete_partial: bool) -> Result<(), EngineError> {
        Ok(())
    }
}

#[test]
fn engine_resolved_name_and_destination_replace_the_placeholder() {
    let dir = tempfile::tempdir().unwrap();
    let engine = Arc::new(Resolves {
        name: "debian-13.8.0-amd64-netinst.iso".into(),
        destination: "/tmp/dl/debian-13.8.0-amd64-netinst.iso".into(),
    });
    let manager = open(
        dir.path(),
        vec![Arc::clone(&engine) as Arc<dyn DownloadEngine>],
    );

    manager.add(record("t1", "https")).unwrap();

    let row = manager.get("t1").unwrap();
    assert_eq!(row.name, "debian-13.8.0-amd64-netinst.iso");
    assert_eq!(
        row.destination, "/tmp/dl/debian-13.8.0-amd64-netinst.iso",
        "落点必须跟着引擎的真实落盘路径走，否则「删除并清理」会指向不存在的文件"
    );
}

#[test]
fn empty_resolved_values_never_clear_what_is_already_known() {
    let dir = tempfile::tempdir().unwrap();
    let engine = Arc::new(Resolves {
        name: String::new(),
        destination: String::new(),
    });
    let manager = open(
        dir.path(),
        vec![Arc::clone(&engine) as Arc<dyn DownloadEngine>],
    );

    manager.add(record("t1", "https")).unwrap();

    let row = manager.get("t1").unwrap();
    assert_eq!(row.name, "t1.bin", "空名字不得把已有名字清掉");
    assert_eq!(row.destination, "/tmp/t1.bin", "空落点不得把已有落点清掉");
}
