//! 下载管理器：把「任务表 + 调度 + 引擎」粘成一个可用整体。
//!
//! 这是 UI / REST / CLI 唯一需要认识的门面。它负责三件事，且**只做这三件**：
//!
//! 1. 决定什么时候把哪个任务交给哪个引擎（调用 [`siphon_core::scheduler`]）；
//! 2. 接收引擎回调，维护任务状态与进度（实现 [`EngineSink`]）；
//! 3. 在合适的时候落盘（脏标记 + 每轮 tick 一次写）。
//!
//! # 锁的三段式：决策 / 提交 / 回写
//!
//! 引擎回调会在**任意线程**上、可能在 `submit` 返回之前就到达。如果持锁调用
//! `submit`，回调再进来抢同一把锁就是死锁。所以每轮调度拆成三段：
//!
//! ```text
//!   锁内：算出本轮要启动谁（不碰引擎）
//!   锁外：逐个 submit（回调可以自由进来）
//!   锁内：按 id 回写状态 —— 只在该任务仍是 pending 时写
//! ```
//!
//! 第三段的「仍是 pending」判断不是防御性代码：任务可能在这几微秒里被用户
//! 暂停或删除，盲写会把它们改回 active（Swift 版的注释里踩过同一个坑）。

use std::collections::{BTreeMap, BTreeSet};
use std::path::PathBuf;
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::{SystemTime, UNIX_EPOCH};

use siphon_core::engine::{
    DownloadEngine, EngineError, EngineHandle, EngineOutcome, EngineProgress, EngineRegistry,
    EngineSink, EngineTask, TaskId,
};
use siphon_core::model::{DownloadProtocol, TaskRecord};
use siphon_core::scheduler::{QueueSpec, QueueTable, Scheduler};
use siphon_core::state::DownloadState;
use siphon_core::store::{StoreError, TaskStore};

use crate::proxy::{ProxyRouter, SharedProxy};
use siphon_engine_external::DirLister;

#[derive(Debug, thiserror::Error)]
pub enum ManagerError {
    #[error("{0}")]
    Store(#[from] StoreError),
    #[error("任务不存在：{0}")]
    UnknownTask(TaskId),
    #[error("没有引擎能处理该协议：{0}")]
    NoEngine(String),
    #[error("{0}")]
    Engine(#[from] EngineError),
    /// 预解析失败（链接写错、站点适配器报「文件已删除」等）。
    #[error("{0}")]
    Normalize(#[from] siphon_protocols::NormalizeError),
    /// 需要的可选工具没装（yt-dlp / gallery-dl）。
    #[error("缺少可选工具：{0}")]
    ToolUnavailable(String),
    /// 目标不是一个可用目录（`/config` 改落点时的预检）。
    #[error("不是一个目录：{0}")]
    NotADirectory(PathBuf),
    /// 队列名不存在（`POST /queues` 是写操作，不回退到默认队列）。
    #[error("没有这个队列：{0}")]
    QueueNotFound(String),
}

/// 探测 `Content-Disposition` 的后端（`&dyn` 塞进 `Arc` 后要能跨线程）。
pub type Prober = Arc<dyn siphon_protocols::remote_filename::RangeProbe + Send + Sync>;

/// 管理器配置。默认值对齐 Swift 版观感：4 并发、单队列。
///
/// 手写 `Debug`：`prober` 是 trait object，实现里打不出内容，只标记有没有。
#[derive(Clone)]
pub struct ManagerConfig {
    /// 任务库目录（`tasks.json` 及其备份）。
    pub directory: PathBuf,
    /// 下载文件落点。默认 `<HOME>/Downloads`，`HOME` 取不到时退回任务库目录。
    pub download_dir: PathBuf,
    pub global_concurrent: usize,
    pub queues: QueueTable,
    /// 手动全局限速（字节/秒）。
    pub global_limit: Option<i64>,
    /// 乌龟模式限速。
    pub turtle_limit: Option<i64>,
    /// 「只在用电脑时限速」：用户离开时不限速。
    pub only_when_active: bool,
    /// 「保存与分类」：新任务按分类落到子目录。
    pub auto_categorize: bool,
    /// 分类 key → 子目录名（覆盖内置目录名；空串 = 根目录）。
    pub category_folders: BTreeMap<String, String>,
    /// 预解析配置（IPFS 网关 / S3 签名）。
    pub normalize_settings: siphon_protocols::Settings,
    /// 文件名探测器（`Content-Disposition`）。`None` 表示不发探测请求。
    pub prober: Option<Prober>,
    /// 目录列表器（`webdav(s)://` / `ftp(s)://` 的目录展开）。`None` 表示不展开。
    pub lister: Option<Arc<DirLister>>,
    /// 代理路由器。`None` 表示**直连**（离线测试用）。
    ///
    /// 与 `prober` 同一个理由：默认值不该让测试去碰系统代理设置。
    pub proxy: Option<SharedProxy>,
}

impl std::fmt::Debug for ManagerConfig {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("ManagerConfig")
            .field("directory", &self.directory)
            .field("download_dir", &self.download_dir)
            .field("global_concurrent", &self.global_concurrent)
            .field("queues", &self.queues)
            .field("global_limit", &self.global_limit)
            .field("turtle_limit", &self.turtle_limit)
            .field("only_when_active", &self.only_when_active)
            .field("auto_categorize", &self.auto_categorize)
            .field("category_folders", &self.category_folders)
            .field("normalize_settings", &self.normalize_settings)
            .field("prober", &self.prober.is_some())
            .field("lister", &self.lister.is_some())
            .field("proxy", &self.proxy.is_some())
            .finish()
    }
}

impl ManagerConfig {
    pub fn new(directory: impl Into<PathBuf>) -> Self {
        let directory = directory.into();
        let global_concurrent = 4;
        Self {
            download_dir: default_download_dir(&directory),
            directory,
            global_concurrent,
            // 必须有一个默认队列：任务行总带 `queueName`，队列表为空时
            // 调度器会退化为「单一默认队列」，但显式给出更利于 UI 与诊断。
            queues: QueueTable::new(vec![QueueSpec::new("main", global_concurrent)]),
            global_limit: None,
            turtle_limit: None,
            only_when_active: false,
            // 默认不按分类分目录：与 Swift 版一致，用户明确打开后才改变落点。
            auto_categorize: false,
            category_folders: BTreeMap::new(),
            normalize_settings: siphon_protocols::Settings::default(),
            // 默认不探测：测试与嵌入式用法不该因为加一个任务就去碰网络。
            // `DownloadManager::open` 会装上真实的 `HttpProbe`。
            prober: None,
            lister: None,
            // 同上：默认直连，`open` 才读环境变量（并可选读系统设置）。
            proxy: None,
        }
    }

    /// 装上文件名探测器。
    pub fn with_prober(mut self, prober: Option<Prober>) -> Self {
        self.prober = prober;
        self
    }

    /// 装上代理路由器。
    pub fn with_proxy(mut self, proxy: Option<SharedProxy>) -> Self {
        self.proxy = proxy;
        self
    }

    /// 装上目录列表器。
    pub fn with_lister(mut self, lister: Option<Arc<DirLister>>) -> Self {
        self.lister = lister;
        self
    }
}

impl Default for ManagerConfig {
    fn default() -> Self {
        Self::new(default_download_dir(std::path::Path::new(".")))
    }
}

/// `<HOME>/Downloads`；取不到 `HOME`（Windows 上常有 `USERPROFILE`）时退回任务库目录。
fn default_download_dir(fallback: &std::path::Path) -> PathBuf {
    std::env::var_os("HOME")
        .or_else(|| std::env::var_os("USERPROFILE"))
        .map(PathBuf::from)
        .map(|home| home.join("Downloads"))
        .unwrap_or_else(|| fallback.to_path_buf())
}

/// 目录链接 → 每个文件一条链接。非目录原样返回。
///
/// 只有 `webdav(s)://` / `ftp(s)://` 的「以 `/` 结尾」的链接会被展开
/// （判据见 [`siphon_protocols::looks_like_directory`]）。**不递归子目录**：
/// 公开 FTP 站点递归下去会瞬间产出上千条任务。
///
/// 没有列表器（未配置 curl）时原样返回，让 `normalize` 照旧报
/// 「需要目录展开」——**不假装**下了一个目录。
fn expand_directory(
    input: &str,
    lister: Option<&DirLister>,
    options: &BTreeMap<String, String>,
    proxy: Option<&Arc<ProxyRouter>>,
) -> Result<Vec<String>, ManagerError> {
    if !siphon_protocols::looks_like_directory(input) {
        return Ok(vec![input.to_string()]);
    }
    let Some(lister) = lister else {
        return Ok(vec![input.to_string()]);
    };
    let headers: Vec<(String, String)> = options
        .iter()
        .map(|(k, v)| (k.clone(), v.clone()))
        .collect();
    let env = match proxy {
        Some(proxy) => proxy.environment(input),
        None => Vec::new(),
    };
    let entries = lister.list_files(input, &headers, &env).map_err(|error| {
        ManagerError::Normalize(siphon_protocols::NormalizeError::DirectoryListingFailed(
            input.to_string(),
            error.to_string(),
        ))
    })?;
    if entries.is_empty() {
        return Err(ManagerError::Normalize(
            siphon_protocols::NormalizeError::DirectoryListingUnavailable(input.to_string()),
        ));
    }
    Ok(entries
        .iter()
        .map(|entry| siphon_protocols::child_url(input, &entry.name))
        .collect())
}

/// 把「这个任务该走哪个代理」写进引擎视图。
///
/// 决策按任务的 **`source`**（直链）算，不是 `origin`（用户粘的页面）：
/// 真正连出去的是直链。代理配置为 `None` 时保持直连，不写字段。
fn apply_proxy(task: &mut EngineTask, record: &TaskRecord, proxy: Option<&SharedProxy>) {
    if let Some(proxy) = proxy {
        task.proxy = proxy.proxy_url_for(&record.source);
    }
}

/// 站点登录凭据在**提交期**注入，而不是躺在任务选项里。
///
/// 理由：任务选项会原样写进 `tasks.json`（0644，本机人人可读）。凭据落在
/// 那里等于把 `credentials.json`（0600）里守着的东西复制一份到可读文件里，
/// 而且 base64 不是加密。
///
/// 提交时按**实际要下载的主机**（`source`）从内存里的凭据表重新推导：
/// - 站点适配器把 URL 改写成 CDN 直链时，原站凭据**不会**跟着发到 CDN ——
///   凭据只发给用户为它配过的那台主机；
/// - `source` 会落盘，重启后续传照样能用；
/// - 用的是**当前**凭据 —— 改过密码不必重建任务。
///
/// 用户显式给的 Authorization 优先（它已经在 `task.headers` 里）。
fn apply_site_credential(
    task: &mut EngineTask,
    record: &TaskRecord,
    logins: &[crate::credentials::SiteLogin],
) {
    if task
        .headers
        .iter()
        .any(|(key, _)| key.eq_ignore_ascii_case("authorization"))
    {
        return;
    }
    let Ok(uri) = siphon_protocols::Uri::parse(&record.source) else {
        return;
    };
    if let Some(basic) = site_basic_authorization(logins, &uri) {
        task.headers.push(("Authorization".to_string(), basic));
    }
}

/// 该 URL 是否命中站点登录凭据，命中则返回 `Authorization: Basic …` 的值。
///
/// 只按 host 匹配（精确优先、次之 `*.domain`），与 curl `--netrc` 的预认证同模型。
fn site_basic_authorization(
    logins: &[crate::credentials::SiteLogin],
    url: &siphon_protocols::Uri,
) -> Option<String> {
    let host = url.host();
    let matched = logins
        .iter()
        .find(|login| !login.host.trim().starts_with("*.") && login.matches(host))
        .or_else(|| logins.iter().find(|login| login.matches(host)))?;
    if matched.username.is_empty() && matched.password.is_empty() {
        return None;
    }
    Some(matched.authorization_header())
}

/// 选项里的显式 `Cookie`（键名大小写不敏感）。
///
/// 调用方（浏览器扩展 / REST `/add`）可能用 `Cookie`、`cookie` 或 `cookies`
/// 交过来，统一在这里收敛成一处判定。
fn explicit_cookie(options: &BTreeMap<String, String>) -> Option<&str> {
    options
        .iter()
        .find(|(key, _)| key.eq_ignore_ascii_case("cookie"))
        .map(|(_, value)| value.trim())
        .filter(|value| !value.is_empty())
}

/// Cookie 罐里的 Cookie 在**提交期**注入，而不是躺在任务选项里。
///
/// 与站点凭据同一条理由：任务选项原样写进 `tasks.json`（0644），而 Cookie 是
/// 凭据。罐子里的值由系统管理（浏览器带来的），不该复制一份到人人可读的文件里。
///
/// 按**实际要下载的主机**（`source`）取：罐子按精确主机存，命中不了就是没有。
/// 任务显式带的 Cookie 优先（它已经在 `task.headers` 里）。
fn apply_cookie_credential(
    task: &mut EngineTask,
    record: &TaskRecord,
    jar: &crate::cookie_jar::CookieJar,
    private_cookie: Option<&str>,
) {
    if task
        .headers
        .iter()
        .any(|(key, _)| key.eq_ignore_ascii_case("cookie"))
    {
        return;
    }
    // 隐私窗口的 Cookie 只在这张**内存表**里，从不进罐子/磁盘。优先用它。
    if let Some(cookie) = private_cookie.filter(|value| !value.is_empty()) {
        task.headers
            .push(("Cookie".to_string(), cookie.to_string()));
        return;
    }
    let Ok(uri) = siphon_protocols::Uri::parse(&record.source) else {
        return;
    };
    if let Some(cookie) = jar.header_for(&uri) {
        task.headers.push(("Cookie".to_string(), cookie));
    }
}

struct Inner {
    store: TaskStore,
    scheduler: Scheduler,
    registry: EngineRegistry,
    handles: BTreeMap<TaskId, EngineHandle>,
    /// 已经 submit 过的任务。区分「首次提交」与「续接已有句柄」。
    submitted: BTreeSet<TaskId>,
    /// 正在被某一轮 [`DownloadManager::start_pending`] 认领、尚未回写的任务。
    ///
    /// `tick` 与 `/add` 会并发调度；没有这层认领，同一个 pending 任务会被
    /// submit 两次（真机 BT 因此起了两个轮询线程，后一轮还会把活着的传输拆掉）。
    /// 认领在锁内建立、在每条出口上释放 —— 漏释放等于任务永久卡在 pending。
    claiming: BTreeSet<TaskId>,
    global_limit: Option<i64>,
    turtle_limit: Option<i64>,
    only_when_active: bool,
    user_active: bool,
    dirty: bool,
    /// 下载文件落点（`add_url` 用）。
    download_dir: PathBuf,
    /// 「保存与分类」：新任务是否按分类落到子目录。
    auto_categorize: bool,
    /// 分类 key → 子目录名。空表 = 用内置目录名（见 `product::default_category_folders`）。
    category_folders: BTreeMap<String, String>,
    /// 站点规则（Referer / UA / 自定义头 / 文件名前后缀）。`add_url` 时按 URL 匹配补头改名。
    site_rules: siphon_protocols::site_rules::SiteRuleStore,
    /// HTTP Basic 站点登录凭据。`add_url` 时按 URL 匹配预置 Authorization 头。
    /// 与 `credentials.json` 同源，改配置时同步刷新。
    site_logins: Vec<crate::credentials::SiteLogin>,
    /// 预解析（站点适配器 / 播放列表 / Metalink）的抓取后端。
    fetcher: Arc<dyn siphon_protocols::Fetcher + Send + Sync>,
    normalize_settings: siphon_protocols::Settings,
    /// 文件名探测器。`None` 时不发探测请求（离线测试）。
    prober: Option<Prober>,
    /// 代理路由器。`None` 时所有任务直连。
    proxy: Option<SharedProxy>,
    /// 代理配置是否由用户显式写过（设置页 / `POST /config`）。
    ///
    /// 与「环境变量发现的代理」分开记：只有用户写过的才落盘，否则一次保存
    /// 就会把当时的环境变量冻进 `config.json`，之后改环境变量再也不生效。
    proxy_configured: bool,
    /// 目录列表器。`None` 时目录链接不展开。
    lister: Option<Arc<DirLister>>,
    /// 已经推给引擎生效的单任务限速。
    ///
    /// 与实际生效值分开记，是为了「只在真变化时才动手」：UI 滑块拖一次会连发
    /// 十几个全局限速设置，每次都去热改一遍运行中的传输等于反复重置令牌桶。
    applied: BTreeMap<TaskId, Option<i64>>,
    /// 隐私窗口任务自带的 Cookie，**仅内存**：不进持久罐子、不落 `tasks.json`、
    /// 不落 `cookies.json`。提交期按任务 id 取出来注入，任务删除即清除。
    /// 对齐 macOS「私密任务的 Cookie 永不落盘」（`DownloadTask.isPrivate`）。
    private_cookies: BTreeMap<TaskId, String>,
}

/// 一次限速热更新的结果。
///
/// 两个方向都报出来，是因为「限速改了但没生效」必须可见：静默成功会让用户
/// 以为已经在按新速率跑，实际还在全速下载。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct LimitChange {
    /// 在运行中直接生效的任务。
    pub applied: Vec<TaskId>,
    /// 引擎做不到热改、要等下次启动才生效的任务，附原因。
    pub deferred: Vec<(TaskId, String)>,
}

impl LimitChange {
    /// 有没有需要调用方决定「要不要重启」的任务。
    pub fn has_deferred(&self) -> bool {
        !self.deferred.is_empty()
    }
}

/// 一次热改的一条计划：(任务, 目标值, 引擎, 句柄)。
type LimitPlan = (TaskId, Option<i64>, Arc<dyn DownloadEngine>, EngineHandle);

/// 下载管理器。所有公开方法都可从任意线程调用。
pub struct DownloadManager {
    inner: Mutex<Inner>,
    /// 写盘计数，供测试与诊断断言「确实合并了写入」。
    writes: AtomicI64,
    /// 本次会话的「创建时间」。`tasks.json` 里没有这个字段（与 Swift
    /// `TaskRecord` 一致），控制面 `/recent` 又需要它，所以在这里记一份。
    created: crate::control_backend::CreationTimes,
    /// 按主机缓存的 Cookie 罐。
    ///
    /// 放在锁**外**：取 Cookie 是读多写少的路径，不该占着管理器的锁；而写罐子
    /// 要落盘，更不该占着。
    cookie_jar: Arc<crate::cookie_jar::CookieJar>,
    /// 任务生命周期事件流（内存环 + JSONL 落盘）。锁外持有：它自己有锁，
    /// 引擎回调与管理器回调都不该嵌套锁（第 4 轮 BT 自死锁的教训）。
    events: Arc<crate::task_events::TaskEventLog>,
}

impl DownloadManager {
    /// 打开（或新建）任务库，并立即读盘。
    ///
    /// 返回的第二个值是加载报告 —— 里面的 `notices` 应当展示给用户
    /// （「从二代备份恢复」「现场已归档」这类），不要静默吞掉。
    pub fn open(
        mut config: ManagerConfig,
        registry: EngineRegistry,
    ) -> Result<(Arc<Self>, siphon_core::store::LoadReport), ManagerError> {
        // 生产路径：真的去问 `Content-Disposition`。`open_with` 不动这一项，
        // 因此测试注入 `None` 就完全不碰网络。
        //
        // 代理也在这里装：默认只读环境变量（`HTTPS_PROXY` 之类），读系统设置
        // （`scutil --proxy` / 注册表）由设置页开关通过 `set_settings` 打开 ——
        // 那是可能起子进程的读操作，不该在启动路径上做。
        let proxy = config
            .proxy
            .clone()
            .unwrap_or_else(|| Arc::new(ProxyRouter::discover(false)));
        if config.prober.is_none() {
            config.prober = Some(Arc::new(crate::probe::HttpProbe::with_proxy(Arc::clone(
                &proxy,
            ))));
        }
        config.proxy = Some(Arc::clone(&proxy));
        Self::open_with(
            config,
            registry,
            Arc::new(crate::fetch::HttpFetcher::with_proxy(proxy)),
        )
    }

    /// 同 [`Self::open`]，但由调用方决定预解析的抓取后端。
    ///
    /// 生产路径用 [`crate::HttpFetcher`]；测试与嵌入式用法注入内存实现，
    /// 这样「按 URL 加任务」的编排可以在完全离线的条件下验证。
    pub fn open_with(
        config: ManagerConfig,
        registry: EngineRegistry,
        fetcher: Arc<dyn siphon_protocols::Fetcher + Send + Sync>,
    ) -> Result<(Arc<Self>, siphon_core::store::LoadReport), ManagerError> {
        let (mut store, report) = TaskStore::open(config.directory.clone());
        // 恢复语义：非终态降为 paused（引擎句柄不过夜），并清掉 `wasActive` 以外的
        // 引擎残留 —— 这里只改内存，下一次保存会写回磁盘。
        let mut restored = store.records().to_vec();
        for record in &mut restored {
            record.state = record.restored_state().as_str().to_owned();
        }
        store.replace(restored);

        let inner = Inner {
            store,
            scheduler: Scheduler::new(config.global_concurrent, config.queues),
            registry,
            handles: BTreeMap::new(),
            submitted: BTreeSet::new(),
            claiming: BTreeSet::new(),
            global_limit: config.global_limit,
            turtle_limit: config.turtle_limit,
            only_when_active: config.only_when_active,
            user_active: true,
            dirty: false,
            download_dir: config.download_dir,
            auto_categorize: config.auto_categorize,
            category_folders: config.category_folders,
            site_rules: siphon_protocols::site_rules::SiteRuleStore::new(),
            site_logins: Vec::new(),
            fetcher,
            normalize_settings: config.normalize_settings,
            prober: config.prober,
            lister: config.lister,
            proxy: config.proxy,
            proxy_configured: false,
            applied: BTreeMap::new(),
            private_cookies: BTreeMap::new(),
        };
        let manager = Arc::new(Self {
            inner: Mutex::new(inner),
            writes: AtomicI64::new(0),
            created: crate::control_backend::CreationTimes::default(),
            cookie_jar: Arc::new(crate::cookie_jar::CookieJar::open(&config.directory)),
            events: Arc::new(crate::task_events::TaskEventLog::open(&config.directory)),
        });
        Ok((manager, report))
    }

    fn lock(&self) -> MutexGuard<'_, Inner> {
        self.inner.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn sink(self: &Arc<Self>) -> Arc<dyn EngineSink> {
        self.clone()
    }

    // ------------------------------------------------------------ 读

    pub fn tasks(&self) -> Vec<TaskRecord> {
        self.lock().store.records().to_vec()
    }

    pub fn get(&self, id: &str) -> Option<TaskRecord> {
        self.lock().store.get(id).cloned()
    }

    pub fn len(&self) -> usize {
        self.lock().store.len()
    }

    pub fn is_empty(&self) -> bool {
        self.lock().store.is_empty()
    }

    pub fn registry(&self) -> EngineRegistry {
        self.lock().registry.clone()
    }

    /// 浏览器接管前的同步可行性判断（回 `ok` 之前必须问过）。
    pub fn can_accept(&self, protocol: DownloadProtocol) -> bool {
        self.lock().registry.can_accept(protocol)
    }

    /// 实际执行过的写盘次数（去抖是否生效的观测点）。
    pub fn writes(&self) -> i64 {
        self.writes.load(Ordering::Relaxed)
    }

    pub fn directory(&self) -> PathBuf {
        self.lock().store.directory().to_path_buf()
    }

    /// 下载文件落点（`add_url` 用的目录）。
    /// 全局并发上限（`aria2.getGlobalOption` 的 `max-concurrent-downloads`）。
    pub fn global_concurrent(&self) -> usize {
        self.lock().scheduler.global_concurrent()
    }

    pub fn download_dir(&self) -> PathBuf {
        self.lock().download_dir.clone()
    }

    /// 新任务是否按分类落到子目录（「保存与分类」）。
    pub fn auto_categorize(&self) -> bool {
        self.lock().auto_categorize
    }

    /// 分类 key → 子目录名（**存的就是用户给的表**，不在这里合并内置默认值）。
    pub fn category_folders(&self) -> BTreeMap<String, String> {
        self.lock().category_folders.clone()
    }

    /// 站点规则整表（Referer / UA / 自定义头 / 文件名前后缀）。
    pub fn site_rules(&self) -> Vec<siphon_protocols::site_rules::SiteRule> {
        self.lock().site_rules.rules().to_vec()
    }

    /// 按主机缓存的 Cookie 罐（设置页显示主机数 / 清空缓存用）。
    pub fn cookie_jar(&self) -> Arc<crate::cookie_jar::CookieJar> {
        Arc::clone(&self.cookie_jar)
    }

    /// 已缓存 Cookie 的主机数。
    pub fn cookie_host_count(&self) -> usize {
        self.cookie_jar.host_count()
    }

    /// 清空 Cookie 缓存。
    pub fn clear_cookies(&self) {
        self.cookie_jar.clear();
    }

    /// 记一条任务事件（状态转换点调用）。文案已本地化，本方法不碰 i18n。
    pub fn record_event(&self, task_id: &str, text: impl Into<String>) {
        self.events.record(text, Some(task_id));
    }

    /// 某任务最近 `limit` 条事件（newest-first），供单条详情返回。
    pub fn task_events(&self, task_id: &str, limit: usize) -> Vec<siphon_api::control::EventView> {
        self.events.recent(Some(task_id), limit)
    }

    /// 按对方给定的 URL 补上站点规则要求的请求头（只填空，不覆盖已给的键）。
    ///
    /// 纯函数式查表，锁内调用即可（不碰网络）。
    pub fn enrich_headers_for(
        &self,
        options: &BTreeMap<String, String>,
        url: &siphon_protocols::Uri,
    ) -> BTreeMap<String, String> {
        let inner = self.lock();
        let pairs: Vec<(String, String)> = options
            .iter()
            .map(|(key, value)| (key.clone(), value.clone()))
            .collect();
        inner
            .site_rules
            .enriched_options(&pairs, url)
            .into_iter()
            .collect()
    }

    /// 按站点规则给文件名套前缀/后缀（在扩展名之前）。
    pub fn adjusted_file_name(&self, name: &str, url: &siphon_protocols::Uri) -> String {
        self.lock().site_rules.adjusted_file_name(name, url)
    }

    /// 代理路由器（`None` = 全部直连）。
    pub fn proxy(&self) -> Option<SharedProxy> {
        self.lock().proxy.clone()
    }

    /// 给 `/rules` 用的代理摘要：**只报事实，不报承诺**。
    ///
    /// `pacUnevaluated` 为真意味着「系统配了 PAC 脚本，但本实现不求值 JS」——
    /// 这条必须能被前端看到，否则用户会以为自己在走 PAC 代理。
    pub fn proxy_summary(&self) -> serde_json::Value {
        let Some(proxy) = self.proxy() else {
            return serde_json::json!({
                "manual": false,
                "system": false,
                "pacUnevaluated": false,
            });
        };
        let settings = proxy.settings();
        serde_json::json!({
            "manual": settings.manual.as_ref().is_some_and(|p| p.is_valid()),
            "system": settings.use_system,
            "pacUnevaluated": settings.pac_unevaluated(),
        })
    }

    // ------------------------------------------------------------ 增删改

    /// 加入任务。已存在的同 id 视为更新（保持原位置）。
    pub fn add(self: &Arc<Self>, record: TaskRecord) -> Result<TaskId, ManagerError> {
        let id = record.id.clone();
        let protocol = DownloadProtocol::parse(&record.proto).unwrap_or(DownloadProtocol::Https);
        let mut record = record;
        // 创建时间跟着记录落盘：只在内存里记的话，重启后 `/recent` 只能给 0。
        // 调用方已填的（迁移导入的任务）不覆盖。
        record.created_at.get_or_insert_with(iso_now);
        {
            let mut inner = self.lock();
            if !inner.registry.can_accept(protocol) {
                return Err(ManagerError::NoEngine(record.proto.clone()));
            }
            inner.store.upsert(record);
            inner.dirty = true;
        }
        self.created.note(&id, now_ms());
        self.start_pending();
        Ok(id)
    }

    /// 按 URL 加任务：预解析 → 命名与落点 → 入表 → 调度。
    ///
    /// 一个输入可能产出多条任务（播放列表、Metalink、Gofile 多文件），返回新建的
    /// id 列表。三段的锁用法继承 [`Self::start_pending`] 的原则：
    ///
    /// ```text
    ///   锁外： normalize（会发网络请求，绝不能持锁）
    ///   锁内： 协议可行性预检 + 命名/落点/建记录（无引擎调用）
    ///   锁外： start_pending（提交引擎、等回调）
    /// ```
    ///
    /// 命名与落点必须在锁内算：两个并发 `add_url` 抢同名文件时，只看磁盘是否
    /// 存在是不够的（文件还没创建），必须连「本轮已分配」一起比较。
    pub fn add_url(
        self: &Arc<Self>,
        input: &str,
        options: &BTreeMap<String, String>,
    ) -> Result<Vec<TaskId>, ManagerError> {
        let (settings, fetcher, download_dir, prober, lister, proxy) = {
            let inner = self.lock();
            (
                inner.normalize_settings.clone(),
                Arc::clone(&inner.fetcher),
                inner.download_dir.clone(),
                inner.prober.clone(),
                inner.lister.clone(),
                inner.proxy.clone(),
            )
        };
        // 锁外：目录链接先展开成多条文件链接（`webdav(s)://` / `ftp(s)://`）。
        // 子进程 + 网络，绝不能持锁。
        let inputs = expand_directory(input, lister.as_deref(), options, proxy.as_ref())?;
        let mut requests = Vec::new();
        // 注入站点凭据时把值记下来：任务选项会原样写进 `tasks.json`（0644），
        // 凭据不该落在那里 —— 提交期会从凭据表重新推导（`apply_site_credential`）。
        let mut injected_auths: Vec<String> = Vec::new();
        for url in &inputs {
            // 浏览器带来的 Cookie 记进罐子：一次提交会扇出成多个请求（播放列表
            // 的分片、镜像、重定向后的落点），那些请求没有浏览器替它们带
            // Cookie。罐子按**精确主机**存 —— host-only 的 Cookie 不漏给兄弟
            // 子域（与 macOS `CookieJar` 同口径）。
            //
            // 隐私窗口例外：`Siphon.Private=1` 的任务自带的 Cookie **不进罐子**，
            // 因此不落 0600 的 cookies.json，也不会被后续同主机的任务复用 ——
            // 对齐 macOS「私密任务的 Cookie 永不落盘」（DownloadTask.isPrivate）。
            // 这条任务自己的 Cookie 仍在 `options["cookie"]` 里，随本次请求的
            // headers 送达，不影响它自己下载。
            if !siphon_core::options::is_private(options)
                && let Some(cookie) = explicit_cookie(options)
                && let Ok(parsed) = siphon_protocols::Uri::parse(url)
            {
                self.cookie_jar.ingest(cookie, parsed.host());
            }
            // 站点规则在 normalize 之前补头：站点适配器 / 播放列表抓取页面时也要带
            // 上 Referer / UA / 自定义头，否则第一步就会被防盗链挡掉。
            let enriched = siphon_protocols::Uri::parse(url)
                .ok()
                .map(|parsed| {
                    let mut headers = self.enrich_headers_for(options, &parsed);
                    // HTTP Basic 预认证：命中站点凭据时预置 Authorization 头（curl
                    // --netrc 同模型）。用户或站点规则显式给的 Authorization 优先。
                    let has_auth = headers
                        .keys()
                        .any(|key| key.eq_ignore_ascii_case("authorization"));
                    if !has_auth && let Some(basic) = self.basic_authorization_for(&parsed) {
                        headers.insert("Authorization".to_string(), basic.clone());
                        injected_auths.push(basic);
                    }
                    headers
                })
                .unwrap_or_else(|| options.clone());
            requests.extend(siphon_protocols::normalize(
                url,
                &enriched,
                &settings,
                fetcher.as_ref(),
            )?);
        }
        // normalize 可能把 URL 改写成直链（站点适配器 / ipfs:// 网关等）。按改写后
        // 的 URL 再补一次头：直链主机不同，规则应跟着最终 URL 走；只填空不覆盖。
        //
        // 站点凭据不落盘：先把「我们注入的那一个」Authorization 从任务选项里摘掉 ——
        // 用户显式给的 Authorization 照旧留着（macOS 也是这么落盘的），只有来自
        // `credentials.json`（0600）的凭据不进 `tasks.json`（0644）。
        //
        // 摘在第二次补头**之前**：这样站点规则自己配的 Authorization 仍能补上
        // （否则会是我们注入的那一个把它挡掉）。摘掉后由提交期按实际下载的主机
        // 重新推导，见 `apply_site_credential`。
        if !injected_auths.is_empty() {
            for req in &mut requests {
                req.options.retain(|key, value| {
                    !(key.eq_ignore_ascii_case("authorization")
                        && injected_auths.iter().any(|injected| injected == value))
                });
            }
        }
        for req in &mut requests {
            req.options = self.enrich_headers_for(&req.options, &req.url);
        }
        // `mirrors` 选项（逗号分隔）当作额外镜像源。aria2 的 `addUri` 把第一个
        // 之后的 URI 当镜像，控制面与 MCP 用同一个键转达。只对 http(s) 生效：
        // 其余协议的「镜像」没有对应实现（BT 的多个源是 tracker / peer 的事）。
        // `checksum` 选项来自浏览器交接（服务器 Digest 之外的显式校验和）。
        // 只在任务自己没有校验和时补上，Metalink 解析出的值优先。
        if let Some(checksum) = options.get("checksum").filter(|text| !text.is_empty()) {
            for request in &mut requests {
                if request.checksum.is_none() {
                    request.checksum = Some(checksum.clone());
                }
            }
        }
        if let Some(list) = options.get("mirrors") {
            let extra: Vec<siphon_protocols::Uri> = list
                .split(',')
                .map(str::trim)
                .filter(|url| !url.is_empty())
                .filter_map(|url| siphon_protocols::Uri::parse(url).ok())
                .collect();
            if !extra.is_empty() {
                for request in &mut requests {
                    if matches!(
                        request.proto,
                        DownloadProtocol::Http | DownloadProtocol::Https
                    ) {
                        request.mirrors.extend(extra.iter().cloned());
                    }
                }
            }
        }
        // 锁外：为「路径点不出文件名」的链接补一次 `Content-Disposition`。
        // 这是网络请求，绝不能持锁（与 normalize 同理）。
        if let Some(prober) = prober {
            let logins = self.lock().site_logins.clone();
            fill_server_names(
                &mut requests,
                prober.as_ref(),
                options,
                &logins,
                &self.cookie_jar,
            );
        }

        let mut created = Vec::with_capacity(requests.len());
        {
            let mut inner = self.lock();
            // 先整体预检：一半任务进表、一半报「没有引擎」是不可接受的状态。
            for req in &requests {
                if !inner.registry.can_accept(req.proto) {
                    return Err(ManagerError::NoEngine(req.proto.as_str().to_string()));
                }
            }
            let queue_name = inner
                .scheduler
                .queues()
                .default_queue()
                .map(|q| q.name.clone())
                .unwrap_or_else(|| "main".to_string());
            let mut taken: BTreeSet<String> = inner
                .store
                .records()
                .iter()
                .map(|r| r.destination.to_lowercase())
                .collect();
            let mut ids: BTreeSet<TaskId> =
                inner.store.records().iter().map(|r| r.id.clone()).collect();

            // aria2 的 `out` 指定输出文件名。只在「一次输入只产出一条」时采用：
            // 播放列表一次产出几十条，共用一个名字会让它们挤成 `a (1)`、`a (2)`……
            // 那既不是用户要的，也掩盖了「名字本来就不该共用」这件事。
            let requested_out = (requests.len() == 1)
                .then(|| {
                    options
                        .get("out")
                        .and_then(|raw| crate::naming::sanitize_file_name(raw))
                })
                .flatten();
            let explicit_category = options
                .get("category")
                .map(|value| value.trim())
                .filter(|value| !value.is_empty());

            for mut req in requests {
                let id = fresh_id(&ids);
                ids.insert(id.clone());
                let base_name = requested_out
                    .clone()
                    .unwrap_or_else(|| task_name(&req, &id));
                // 站点规则的文件名前后缀：与 Swift `adjustedFileName` 一致，插在
                // 扩展名之前。用最终 URL（可能已被规范化改写）匹配规则。
                let name = inner.site_rules.adjusted_file_name(&base_name, &req.url);
                // 「保存与分类」：子目录只由**这一条**任务的分类决定（显式分类优先，
                // 否则按文件名派生）。BT 任务除外 —— librqbit 只认会话级下载目录，
                // 任务级落点被忽略，给它拼前缀只会让界面显示一个不存在的位置。
                let dir = if inner.auto_categorize && honors_category_folders(req.proto) {
                    siphon_core::product::folder_for_task(
                        &name,
                        explicit_category,
                        &inner.category_folders,
                    )
                    .map(|folder| download_dir.join(folder))
                    .unwrap_or_else(|| download_dir.clone())
                } else {
                    download_dir.clone()
                };
                let destination = crate::naming::unique_destination(&dir, &name, &mut taken);
                let mut record = TaskRecord::new(
                    id.clone(),
                    name,
                    req.url.to_string(),
                    destination.to_string_lossy(),
                    req.proto,
                );
                record.queue_name = queue_name.clone();
                // 显式分类 / 队列 / 添加后暂停。分类为空时保持 `None`，让视图
                // 按扩展名推导；写空串反而会让侧栏分类计数全部落空。
                if let Some(category) = options
                    .get("category")
                    .map(|value| value.trim())
                    .filter(|value| !value.is_empty())
                {
                    record.category = Some(category.to_string());
                }
                if let Some(queue) = options
                    .get("queue")
                    .map(|value| value.trim())
                    .filter(|value| !value.is_empty())
                {
                    record.queue_name = queue.to_string();
                }
                if options
                    .get("paused")
                    .is_some_and(|value| value == "1" || value.eq_ignore_ascii_case("true"))
                {
                    // `paused` 不是 pending，因此不会被 `start_pending` 选中。
                    record.state = "paused".to_string();
                }
                // `origin` 是用户粘贴的原文：适配器给的是短命直链，重试要重新解析。
                record.origin = Some(req.origin);
                // 隐私窗口：把 Cookie 从任务选项里摘出来存进**仅内存**的表。
                // 这样它既不落 `tasks.json`（0644），也不进持久 Cookie 罐
                // （罐子在前面 ingest 时已按私密标记跳过）；提交期按 id 注入。
                // 任务删除时一并清除，不留隐私残留。
                if siphon_core::options::is_private(&req.options)
                    && let Some((key, cookie)) = req
                        .options
                        .iter()
                        .find(|(k, _)| k.eq_ignore_ascii_case("cookie"))
                {
                    let cookie = cookie.clone();
                    let key = key.clone();
                    inner.private_cookies.insert(id.clone(), cookie);
                    req.options.remove(&key);
                }
                if !req.options.is_empty() {
                    record.options = Some(req.options);
                }
                record.checksum = req.checksum;
                if !req.mirrors.is_empty() {
                    record.mirrors = Some(req.mirrors.iter().map(|u| u.to_string()).collect());
                }
                if !req.piece_hashes.is_empty() {
                    record.piece_hashes = Some(req.piece_hashes);
                }
                if req.piece_length > 0 {
                    record.piece_length = Some(req.piece_length);
                }
                // 已知大小先填上：任务在排队时就能显示总量，引擎随后会以实测覆盖。
                if let Some(size) = req.expected_size.filter(|n| *n > 0) {
                    record.total = size;
                }
                self.created.note(&id, now_ms());
                record.created_at.get_or_insert_with(iso_now);
                inner.store.upsert(record);
                created.push(id);
            }
            inner.dirty = true;
        }
        // 先记「已加入队列」再调度：start_pending 会紧接着记「开始下载」，
        // 顺序不能反，否则事件流里「开始」会排在「加入」前面。
        for id in &created {
            self.record_event(id, "已加入队列");
        }
        self.start_pending();
        Ok(created)
    }

    /// 按页面加一个视频任务（浏览器浮钮的 `/browser/video`）。
    ///
    /// 不在这里解析真实媒体地址：yt-dlp 引擎自己会解析（`--no-playlist`、
    /// 画质选择器、音视频合并都是它的事）。这里只负责命名、落点与
    /// `ytdlp` 标记，所以入队是同步的、结果真实。
    pub fn add_video(
        self: &Arc<Self>,
        url: &str,
        name: Option<&str>,
        options: &BTreeMap<String, String>,
    ) -> Result<TaskId, ManagerError> {
        let record = {
            let inner = self.lock();
            if inner.registry.by_name("yt-dlp").is_none() {
                return Err(ManagerError::ToolUnavailable("yt-dlp".into()));
            }
            let mut ids: BTreeSet<TaskId> =
                inner.store.records().iter().map(|r| r.id.clone()).collect();
            let id = fresh_id(&ids);
            ids.insert(id.clone());
            let mut taken: BTreeSet<String> = inner
                .store
                .records()
                .iter()
                .map(|r| r.destination.to_lowercase())
                .collect();
            let mut record = crate::control_backend::video_record(
                url,
                name,
                options,
                id,
                &inner.download_dir,
                &mut taken,
            )?;
            // yt-dlp 是子进程引擎，`-o` 直接指到任务落点，所以它同样吃分类子目录
            // （视频任务几乎总会落进「视频」）。
            if inner.auto_categorize
                && let Some(folder) = siphon_core::product::folder_for_task(
                    &record.name,
                    options
                        .get("category")
                        .map(|value| value.trim())
                        .filter(|value| !value.is_empty()),
                    &inner.category_folders,
                )
            {
                record.destination = crate::naming::unique_destination(
                    &inner.download_dir.join(folder),
                    &record.name,
                    &mut taken,
                )
                .to_string_lossy()
                .into_owned();
            }
            record.queue_name = inner
                .scheduler
                .queues()
                .default_queue()
                .map(|q| q.name.clone())
                .unwrap_or_else(|| "main".to_string());
            record
        };
        self.add(record)
    }

    /// 新 id：与表内已有 id 比对（毫秒时间戳 hex + 序号 hex）。
    pub fn fresh_id(&self) -> TaskId {
        let ids: BTreeSet<TaskId> = self
            .lock()
            .store
            .records()
            .iter()
            .map(|r| r.id.clone())
            .collect();
        fresh_id(&ids)
    }

    /// 本次会话记录的创建时间（控制面 `/recent` 用）。
    pub fn creation_times(&self) -> &crate::control_backend::CreationTimes {
        &self.created
    }

    /// 调度一轮：把能启动的 pending 任务交出去。
    pub fn start_pending(self: &Arc<Self>) -> Vec<TaskId> {
        // Cookie 罐在锁外取一份 `Arc`：提交期要用它查 Cookie，而查 Cookie
        // 会拿罐子自己的锁 —— 不该与管理器的锁嵌套。
        let cookie_jar = Arc::clone(&self.cookie_jar);
        // 第一段：锁内决策 + **认领**。
        let plan: Vec<(TaskId, EngineTask, Arc<dyn DownloadEngine>)> = {
            let mut inner = self.lock();
            let records = inner.store.records().to_vec();
            let startable = |record: &TaskRecord| start_reached(record, now_epoch());
            let ids = inner.scheduler.next_to_start(
                &records,
                inner.scheduler.global_concurrent(),
                &startable,
            );
            let plan: Vec<_> = ids
                .into_iter()
                // 已被别的一轮认领的跳过：`tick`（主线程）与 `/add`（REST 线程）
                // 会并发走到这里，两边同时看到同一个 pending 任务就会 submit 两次
                // —— 真机实测 BT 因此起了两个轮询线程，后到的那一轮还会在
                // 「归还句柄」里把正在跑的传输拆掉。
                .filter(|id| !inner.claiming.contains(id))
                .filter_map(|id| {
                    let record = inner.store.get(&id)?;
                    let mut task = EngineTask::from_record(record);
                    // 任务 → 引擎：显式标记（yt-dlp / gallery-dl）优先于协议路由。
                    let engine = inner.registry.engine_for_task(&task)?;
                    task.speed_limit = inner.cap_for(record);
                    apply_proxy(&mut task, record, inner.proxy.as_ref());
                    // 站点登录凭据在这里注入：任务选项里没有它（不落盘），
                    // 每次提交都从内存里的凭据表按原始链接重新推导。
                    apply_site_credential(&mut task, record, &inner.site_logins);
                    // Cookie 罐同理：罐子里的值也不进任务选项（`tasks.json` 是
                    // 0644），提交时按实际下载的主机现查现用。
                    apply_cookie_credential(
                        &mut task,
                        record,
                        &cookie_jar,
                        inner.private_cookies.get(&id).map(String::as_str),
                    );
                    Some((id, task, engine))
                })
                .collect();
            for (id, _, _) in &plan {
                inner.claiming.insert(id.clone());
            }
            plan
        };

        // 第二段：锁外提交 —— 回调可能在此刻进来，必须能拿到锁。
        let sink = self.sink();
        let mut started = Vec::new();
        for (id, task, engine) in plan {
            match engine.submit(task, Arc::clone(&sink)) {
                Ok(handle) => {
                    // 第三段：只在该任务仍是 pending 时回写。
                    let leftover = {
                        let mut inner = self.lock();
                        // 认领必须在**每一**条出口上释放：漏一条，这个任务就再也
                        // 调度不动了（表现为「一直 pending，怎么点都没反应」）。
                        inner.claiming.remove(&id);
                        let still_pending = inner
                            .store
                            .get(&id)
                            .and_then(|r| DownloadState::parse(&r.state))
                            == Some(DownloadState::Pending);
                        if still_pending {
                            inner.handles.insert(id.clone(), handle);
                            inner.submitted.insert(id.clone());
                            let stamp = iso_now();
                            if let Some(record) = inner.store.get_mut(&id) {
                                record.state = DownloadState::Active.as_str().to_owned();
                                record.last_attempt_at = Some(stamp);
                            }
                            inner.dirty = true;
                            started.push(id);
                            None
                        } else {
                            Some(handle)
                        }
                    };
                    if let Some(handle) = leftover {
                        // 被暂停/删除抢先了：把刚建好的引擎句柄还回去。
                        //
                        // **必须在锁外还**：BT 的 `remove` 会 `join` 自己的轮询线程，
                        // 而那个线程此刻正堵在 `sink.progress` 上等这把锁 —— 持锁
                        // 归还等于自己等自己。真机实测：主线程永久卡在
                        // `pthread_join`，`/tasks` 全部超时，下载停在 758 MB。
                        let _ = engine.remove(&handle, false);
                    }
                }
                Err(error) => {
                    let mut inner = self.lock();
                    inner.claiming.remove(&id);
                    let still_pending = inner
                        .store
                        .get(&id)
                        .and_then(|r| DownloadState::parse(&r.state))
                        == Some(DownloadState::Pending);
                    if still_pending {
                        if let Some(record) = inner.store.get_mut(&id) {
                            record.state = DownloadState::Error.as_str().to_owned();
                            record.error = Some(error.to_string());
                        }
                        inner.dirty = true;
                    }
                }
            }
        }
        for id in &started {
            self.record_event(id, "开始下载");
        }
        started
    }

    /// 暂停。句柄不存在（尚未提交）时只改状态。
    pub fn pause(&self, id: &str) -> Result<(), ManagerError> {
        let (handle, engine) = {
            let inner = self.lock();
            let record = inner
                .store
                .get(id)
                .ok_or(ManagerError::UnknownTask(id.into()))?;
            // 按**任务**选引擎：yt-dlp / gallery-dl 的句柄在它们自己的
            // driver 上，用 `engine_for(protocol)` 会拿到 http 引擎并报
            // `UnknownHandle`。
            let task = EngineTask::from_record(record);
            let engine = inner.registry.engine_for_task(&task);
            (inner.handles.get(id).cloned(), engine)
        };
        if let (Some(handle), Some(engine)) = (handle, engine) {
            engine.pause(&handle)?;
        }
        {
            let mut inner = self.lock();
            if let Some(record) = inner.store.get_mut(id) {
                record.state = DownloadState::Paused.as_str().to_owned();
            }
            inner.dirty = true;
        }
        self.record_event(id, "已暂停");
        Ok(())
    }

    /// 恢复：已有句柄就 `resume`，没有就重新调度。
    pub fn resume(self: &Arc<Self>, id: &str) -> Result<(), ManagerError> {
        let (handle, engine) = {
            let inner = self.lock();
            let record = inner
                .store
                .get(id)
                .ok_or(ManagerError::UnknownTask(id.into()))?;
            let task = EngineTask::from_record(record);
            let engine = inner.registry.engine_for_task(&task);
            (inner.handles.get(id).cloned(), engine)
        };
        let sink = self.sink();
        match (handle, engine) {
            (Some(handle), Some(engine)) => {
                engine.resume(&handle, sink)?;
                {
                    let mut inner = self.lock();
                    if let Some(record) = inner.store.get_mut(id) {
                        record.state = DownloadState::Active.as_str().to_owned();
                        record.error = None;
                    }
                    inner.dirty = true;
                }
                self.record_event(id, "继续下载");
            }
            _ => {
                let mut inner = self.lock();
                if let Some(record) = inner.store.get_mut(id) {
                    record.state = DownloadState::Pending.as_str().to_owned();
                    record.error = None;
                }
                inner.dirty = true;
                drop(inner);
                self.start_pending();
            }
        }
        Ok(())
    }

    /// 启动队列：把该队列里 `paused` / `error` 的任务全部恢复。
    ///
    /// `name` 为 `None` 表示所有队列。与 Swift `startQueue` 一致：**不是**调度器
    /// 上的持久开关，而是「把这些任务放回可调度状态」的一次性动作 —— 之后新加
    /// 的任务照常启动。
    pub fn start_queue(self: &Arc<Self>, name: Option<&str>) -> usize {
        let ids: Vec<TaskId> = self
            .tasks()
            .into_iter()
            .filter(|record| {
                name.is_none_or(|n| record.queue_name == n)
                    && matches!(record.state.as_str(), "paused" | "error")
            })
            .map(|record| record.id)
            .collect();
        for id in &ids {
            let _ = self.resume(id);
        }
        ids.len()
    }

    /// 停止队列：把该队列里 `active` / `pending` 的任务全部暂停。
    ///
    /// 暂停是逐任务的（句柄要等线程收尾），因此这里会阻塞到每个任务真的停下。
    pub fn stop_queue(&self, name: Option<&str>) -> usize {
        let ids: Vec<TaskId> = self
            .tasks()
            .into_iter()
            .filter(|record| {
                name.is_none_or(|n| record.queue_name == n)
                    && matches!(record.state.as_str(), "active" | "pending")
            })
            .map(|record| record.id)
            .collect();
        for id in &ids {
            let _ = self.pause(id);
        }
        ids.len()
    }

    /// 删除。`delete_partial` 决定是否连 `.part` 与 sidecar 一起清。
    pub fn remove(&self, id: &str, delete_partial: bool) -> Result<(), ManagerError> {
        let (handle, engine) = {
            let inner = self.lock();
            let record = inner
                .store
                .get(id)
                .ok_or(ManagerError::UnknownTask(id.into()))?;
            let task = EngineTask::from_record(record);
            (
                inner.handles.get(id).cloned(),
                inner.registry.engine_for_task(&task),
            )
        };
        if let (Some(handle), Some(engine)) = (handle, engine) {
            engine.remove(&handle, delete_partial)?;
        }
        let mut inner = self.lock();
        inner.store.remove(id);
        inner.handles.remove(id);
        inner.submitted.remove(id);
        inner.private_cookies.remove(id);
        inner.dirty = true;
        drop(inner);
        self.created.forget(id);
        self.record_event(id, "已移除");
        Ok(())
    }

    // ------------------------------------------------------------ 限速

    /// 改全局限速，并让运行中的任务立即按新上限跑。
    ///
    /// 返回 [`LimitChange`]：能热改的引擎当场生效，做不到的列进 `deferred`
    /// 等下次启动 —— 这里**不**替用户重启任务。子进程引擎（curl / yt-dlp /
    /// rsync / scp）的限速是启动参数，重启是最直接的生效方式，但 scp 不支持
    /// 续传，重启会从头再来；这种代价必须由调用方决定，不能静默发生。
    pub fn set_global_limit(&self, limit: Option<i64>) -> LimitChange {
        {
            let mut inner = self.lock();
            inner.global_limit = limit.filter(|n| *n > 0);
            inner.dirty = true;
        }
        self.apply_effective_limits()
    }

    pub fn set_turtle_limit(&self, limit: Option<i64>) -> LimitChange {
        {
            let mut inner = self.lock();
            inner.turtle_limit = limit.filter(|n| *n > 0);
        }
        self.apply_effective_limits()
    }

    pub fn set_user_active(&self, active: bool) -> LimitChange {
        {
            let mut inner = self.lock();
            inner.user_active = active;
        }
        self.apply_effective_limits()
    }

    /// 开关「只在用电脑时限速」。
    ///
    /// 之前只有构造期能设（`ManagerConfig::only_when_active`），运行中改不了
    /// —— `/config` 因此无法如实暴露它。现在补上写入面，读写才成对。
    pub fn set_only_when_active(&self, only_when_active: bool) -> LimitChange {
        {
            let mut inner = self.lock();
            inner.only_when_active = only_when_active;
        }
        self.apply_effective_limits()
    }

    /// 乌龟模式限速（字节/秒，`None` = 没开）。
    pub fn turtle_limit(&self) -> Option<i64> {
        self.lock().turtle_limit
    }

    /// 「只在用电脑时限速」当前是开还是关。
    pub fn only_when_active(&self) -> bool {
        self.lock().only_when_active
    }

    /// 用户此刻是否在电脑前（空闲检测的输入；默认 `true`）。
    pub fn user_active(&self) -> bool {
        self.lock().user_active
    }

    /// 改单个任务自己的限速（队列份额与全局上限仍在上面折叠）。
    pub fn set_task_limit(
        &self,
        id: &str,
        limit: Option<i64>,
    ) -> Result<LimitChange, ManagerError> {
        {
            let mut inner = self.lock();
            let record = inner
                .store
                .get_mut(id)
                .ok_or_else(|| ManagerError::UnknownTask(id.to_string()))?;
            record.speed_limit = limit.filter(|n| *n > 0);
            inner.dirty = true;
        }
        Ok(self.apply_effective_limits())
    }

    /// 把当前生效的限速推给所有**运行中**任务。
    ///
    /// 三段式纪律照旧：锁内算出「谁该是多少」，**锁外**调引擎（引擎可能自己
    /// 持锁），最后锁内回写 `applied`。只处理与上次生效值不同的任务 ——
    /// UI 拖一次滑块会连发十几个设置，每次都重置令牌桶等于让传输一直重新起步。
    pub fn apply_effective_limits(&self) -> LimitChange {
        let plan: Vec<LimitPlan> = {
            let inner = self.lock();
            inner
                .store
                .records()
                .iter()
                .filter(|record| DownloadState::parse(&record.state) == Some(DownloadState::Active))
                .filter_map(|record| {
                    let handle = inner.handles.get(&record.id)?.clone();
                    let cap = inner.cap_for(record);
                    if inner.applied.get(&record.id).copied() == Some(cap) {
                        return None;
                    }
                    let engine = inner.registry.by_name(handle.engine)?;
                    Some((record.id.clone(), cap, engine, handle))
                })
                .collect()
        };

        let mut change = LimitChange::default();
        for (id, cap, engine, handle) in plan {
            match engine.set_task_speed_limit(&handle, cap) {
                Ok(()) => {
                    let mut inner = self.lock();
                    inner.applied.insert(id.clone(), cap);
                    change.applied.push(id);
                }
                Err(error) => change.deferred.push((id, error.to_string())),
            }
        }
        change
    }

    /// 某个任务当前实际生效的单任务上限（诊断与测试用）。
    pub fn applied_limit(&self, id: &str) -> Option<Option<i64>> {
        self.lock().applied.get(id).copied()
    }

    /// 当前生效的全局限速（手动 + 乌龟 + 只在用电脑时）。
    pub fn effective_global_limit(&self) -> Option<i64> {
        let inner = self.lock();
        Scheduler::effective_global_limit(
            inner.global_limit,
            inner.turtle_limit,
            inner.only_when_active,
            inner.user_active,
        )
    }

    /// 手动设定的全局限速（**不含**乌龟模式与「只在用电脑时」的折叠）。
    ///
    /// `/config` 的 `speedLimit` 要的是用户在输入框里写的那个数，不是此刻
    /// 实际生效的合成值 —— 混在一起的后果是：开乌龟模式后 `/config` 显示的
    /// 是乌龟的速率，用户再去改它就会以为自己在改「原来的手动上限」。
    pub fn global_limit(&self) -> Option<i64> {
        self.lock().global_limit
    }

    // -------------------------------------------------- 配置 / 队列 / 优先级

    /// 改全局并发上限（`/config` 的 `globalConcurrent`）。
    ///
    /// **只动总闸**：各队列自己的 `maxConcurrent` 不受影响。这与 Swift 的
    /// `QueueManager.setGlobalConcurrent` 同语义 —— 那边默认队列固定 `3`，
    /// 把全局抬到 10 也不会让单队列跑超过 3 个。想放宽单队列得改队列定义。
    ///
    /// 抬高之后立即补调度：用户改并发上限就是为了「现在就多跑几个」。
    pub fn set_global_concurrent(self: &Arc<Self>, value: usize) -> usize {
        let applied = {
            let mut inner = self.lock();
            let value = value.max(1);
            inner.scheduler.set_global_concurrent(value);
            inner.dirty = true;
            value
        };
        self.start_pending();
        applied
    }

    /// 改下载落点目录（只影响**之后**新增的任务；已在跑的任务不会被搬动）。
    pub fn set_download_dir(&self, dir: PathBuf) -> Result<PathBuf, ManagerError> {
        {
            let mut inner = self.lock();
            if !dir.is_dir() {
                return Err(ManagerError::NotADirectory(dir));
            }
            inner.download_dir = dir.clone();
            inner.dirty = true;
        }
        Ok(dir)
    }

    /// 开关「按分类落到子目录」。只影响**之后**的新任务（已有任务不搬家）。
    pub fn set_auto_categorize(&self, on: bool) {
        self.lock().auto_categorize = on;
    }

    /// 整表替换分类目录名（设置页保存的是整张表，不做局部合并）。
    ///
    /// 这里只去掉空 key 与首尾空白；把 `..`、`a/b` 折成根目录是
    /// [`siphon_core::product::folder_for_category`] 的事 —— 保存时不该悄悄把
    /// 用户写的值改掉，落盘规则只在真正落点那一刻执行一次。
    pub fn set_category_folders(&self, folders: BTreeMap<String, String>) {
        let mut inner = self.lock();
        inner.category_folders = folders
            .into_iter()
            .map(|(key, value)| (key.trim().to_string(), value.trim().to_string()))
            .filter(|(key, _)| !key.is_empty())
            .collect();
    }

    /// 整表替换站点规则（设置页保存整表；`replace_all` 与 Swift `SiteRuleStore` 同义）。
    pub fn replace_site_rules(&self, rules: Vec<siphon_protocols::site_rules::SiteRule>) {
        self.lock().site_rules.replace_all(rules);
    }

    /// 整表替换站点登录凭据（与 `credentials.json` 同步）。
    pub fn replace_site_logins(&self, logins: Vec<crate::credentials::SiteLogin>) {
        self.lock().site_logins = logins;
    }

    /// 该 URL 是否命中站点登录凭据，命中则返回 `Authorization: Basic …` 的值。
    ///
    /// 只按 host 匹配（精确优先、次之 `*.domain`），与 curl `--netrc` 的预认证同模型。
    /// 预解析抓取（站点适配器）需要它，所以添加任务时会临时带上；**落盘的那份
    /// 任务选项里没有它** —— 凭据在提交期重新推导，见 [`apply_site_credential`]。
    /// 调用方只填空，不会覆盖用户显式给的 Authorization 头。
    pub fn basic_authorization_for(&self, url: &siphon_protocols::Uri) -> Option<String> {
        let inner = self.lock();
        site_basic_authorization(&inner.site_logins, url)
    }

    // ------------------------------------------------------ 协议网关 / 代理

    /// 当前的协议网关设置（IPFS 网关 + S3 连接配置）。
    ///
    /// 它的消费点在 [`Self::add_url`] 的预解析：`ipfs://CID` 会被改写成
    /// `<网关>/ipfs/CID`，`s3://bucket/key` 会被签成预签名 HTTPS URL。
    pub fn protocol_settings(&self) -> siphon_protocols::Settings {
        self.lock().normalize_settings.clone()
    }

    /// 原地修改协议网关设置。
    ///
    /// 用「改一份再写回」而不是逐个字段的 setter：调用方（控制面）本来就要读
    /// 现值再决定改哪几项，一次锁内完成才不会被两个并发 `POST /config` 交叉写。
    pub fn update_protocol_settings(&self, update: impl FnOnce(&mut siphon_protocols::Settings)) {
        let mut inner = self.lock();
        update(&mut inner.normalize_settings);
    }

    /// 当前的代理配置。`None` 表示这台管理器从没建过代理路由器（全部直连）。
    pub fn proxy_settings(&self) -> Option<siphon_protocols::proxy::ProxySettings> {
        self.lock().proxy.as_ref().map(|proxy| proxy.settings())
    }

    /// 整份替换代理配置（设置页保存时调用）。
    ///
    /// 已经建好的 `ureq::Agent` 不重建：它们在下次取用时按新的代理串自然落到
    /// 新的缓存项（与 [`crate::proxy::ProxyRouter::set_settings`] 同一语义）。
    /// 管理器此前没有代理路由器时补建一个 —— 这里的 `Arc` 之后不再被替换，
    /// 所以引擎拿到的 `proxy` 字段与后续热改指向同一份配置。
    pub fn set_proxy_settings(&self, settings: siphon_protocols::proxy::ProxySettings) {
        let mut inner = self.lock();
        match inner.proxy.as_ref() {
            Some(proxy) => proxy.set_settings(settings),
            None => inner.proxy = Some(Arc::new(ProxyRouter::new(settings))),
        }
        inner.proxy_configured = true;
    }

    /// 代理配置是用户显式写的（而不是环境变量 / 系统设置发现的）。
    pub fn proxy_configured(&self) -> bool {
        self.lock().proxy_configured
    }

    /// 标记「代理是用户配过的」：启动时套回落盘值后调用，好让下一次保存
    /// 继续把它写回文件，而不是因为「这次没过设置页」就把它丢掉。
    pub fn mark_proxy_configured(&self) {
        self.lock().proxy_configured = true;
    }

    /// 全局并发与队列表（`/queues`）。
    pub fn queues(&self) -> (usize, Vec<QueueSpec>) {
        let inner = self.lock();
        let global = inner.scheduler.global_concurrent();
        let queues = inner.scheduler.queues().iter().cloned().collect();
        (global, queues)
    }

    /// 改一个队列的参数（`POST /queues`）。
    ///
    /// 队列不存在时**直接报错**，不像调度那样回退到默认队列：`POST /queues`
    /// 是写操作，拼错名字时改掉 main 的并发比失败更糟。
    pub fn update_queue(
        &self,
        name: &str,
        patch: &siphon_core::scheduler::QueueSpecPatch,
    ) -> Result<QueueSpec, ManagerError> {
        let mut inner = self.lock();
        let mut table = inner.scheduler.queues().clone();
        let Some(spec) = table.apply_patch(name, patch) else {
            return Err(ManagerError::QueueNotFound(name.to_string()));
        };
        inner.scheduler.set_queues(table);
        inner.dirty = true;
        Ok(spec)
    }

    /// 用 `config.json` 里的队列恢复调度表，返回被丢弃的队列名。
    pub fn restore_queues(&self, specs: Vec<QueueSpec>) -> Vec<String> {
        let mut inner = self.lock();
        if specs.is_empty() {
            return Vec::new();
        }
        let mut table = inner.scheduler.queues().clone();
        let dropped = table.replace(specs);
        inner.scheduler.set_queues(table);
        dropped
    }

    /// 某个任务活着时的引擎句柄。重启后被恢复成 `paused` 的任务没有句柄。
    pub fn handle(&self, id: &str) -> Option<EngineHandle> {
        self.lock().handles.get(id).cloned()
    }

    /// 改任务优先级（`/priority`）。
    ///
    /// 优先级只在**出队顺序**里起作用（见 `Scheduler::next_to_start`），所以
    /// 改完要补一轮调度：把等待中的任务抬到前面，它才真的会先跑。已经在跑的
    /// 任务不会被抢占 —— 抢占意味着丢掉已有的连接与进度，代价远大于收益。
    pub fn set_task_priority(
        self: &Arc<Self>,
        id: &str,
        priority: i32,
    ) -> Result<(), ManagerError> {
        {
            let mut inner = self.lock();
            let record = inner
                .store
                .get_mut(id)
                .ok_or_else(|| ManagerError::UnknownTask(id.to_string()))?;
            record.priority = Some(priority);
            inner.dirty = true;
        }
        self.start_pending();
        Ok(())
    }

    // ------------------------------------------------------------ 周期

    /// 每轮 tick 调用一次：补调度 + 落盘。
    ///
    /// 合并写入就发生在这里：一轮里无论回调把 `dirty` 置了多少次，只写一次。
    pub fn tick(self: &Arc<Self>) -> Result<(), ManagerError> {
        self.start_pending();
        self.flush()
    }

    /// 立即落盘（退出前调用，语义同 Swift 的 `flush()`）。
    pub fn flush(&self) -> Result<(), ManagerError> {
        let mut inner = self.lock();
        if !inner.dirty {
            return Ok(());
        }
        // 落盘前把「被打断」标记维护正确：只有仍在 active/pending 的才算。
        inner.store.save()?;
        inner.dirty = false;
        self.writes.fetch_add(1, Ordering::Relaxed);
        Ok(())
    }
}

// ---------------------------------------------------------------- 回调

impl EngineSink for DownloadManager {
    fn progress(&self, task: &TaskId, progress: EngineProgress) {
        let mut inner = self.lock();
        if let Some(record) = inner.store.get_mut(task) {
            record.downloaded = progress.downloaded;
            if progress.total > 0 {
                record.total = progress.total;
            }
            if progress.uploaded > 0 {
                record.uploaded = Some(progress.uploaded);
            }
        }
        // 进度不单独打脏：每秒 tick 会顺带保存，避免每个数据块都触发写盘。
    }

    fn finished(&self, task: &TaskId, outcome: EngineOutcome) {
        {
            let mut inner = self.lock();
            inner.finish(task, outcome);
        }
        self.record_event(task, "下载完成");
    }

    fn failed(&self, task: &TaskId, error: EngineError) {
        let cancelled = error.is_cancelled();
        let reason = error.to_string();
        {
            let mut inner = self.lock();
            if cancelled {
                inner.stop(task);
                // 取消是用户暂停引发的，pause 已经记过「已暂停」，这里不重复记。
                return;
            }
            if let Some(record) = inner.store.get_mut(task) {
                record.state = DownloadState::Error.as_str().to_owned();
                record.error = Some(reason.clone());
            }
            inner.handles.remove(task);
            inner.submitted.remove(task);
            inner.dirty = true;
        }
        self.record_event(task, format!("失败：{reason}"));
    }

    fn stopped(&self, task: &TaskId) {
        // 暂停事件由 `pause()` 在发起处记一次；引擎回调可能重复上报 stopped，
        // 在这里记会造成「已暂停」刷屏，故只回写状态。
        let mut inner = self.lock();
        inner.stop(task);
    }

    /// BT 元数据解析完成后回填真实名字与落点。
    ///
    /// 引擎写的是「下载目录 + 种子名」，与建记录时猜的落点不一致；不回填的话
    /// 详情页落点、「删除并清理」都会指向一个不存在的文件。空串表示「还不知道」，
    /// 保留原值 —— 宁可让界面继续显示占位名，也不能把已知信息清成空。
    fn resolved(&self, task: &TaskId, name: &str, destination: &str) {
        let mut inner = self.lock();
        let Some(record) = inner.store.get_mut(task) else {
            return;
        };
        let mut changed = false;
        if !name.is_empty() && record.name != name {
            record.name = name.to_string();
            changed = true;
        }
        if !destination.is_empty() && record.destination != destination {
            record.destination = destination.to_string();
            changed = true;
        }
        if changed {
            inner.dirty = true;
        }
    }
}

impl Inner {
    /// 完成回写。校验和失败的任务不得被改成 completed —— 引擎侧不可能知道
    /// 这件事，但状态机契约（§1.3 第 3 条）要求它是硬约束。
    fn finish(&mut self, id: &TaskId, outcome: EngineOutcome) {
        if let Some(record) = self.store.get_mut(id) {
            if DownloadState::parse(&record.state) == Some(DownloadState::Error) {
                // 已判错（例如校验失败）就不再接受完成回调。
                self.handles.remove(id);
                self.submitted.remove(id);
                return;
            }
            record.state = DownloadState::Completed.as_str().to_owned();
            record.downloaded = outcome.downloaded;
            if outcome.total > 0 {
                record.total = outcome.total;
            }
            record.completed_at = Some(iso_now());
            record.error = None;
        }
        self.handles.remove(id);
        self.submitted.remove(id);
        self.dirty = true;
    }

    fn stop(&mut self, id: &TaskId) {
        if let Some(record) = self.store.get_mut(id)
            && DownloadState::parse(&record.state) == Some(DownloadState::Active)
        {
            record.state = DownloadState::Paused.as_str().to_owned();
        }
        // 句柄保留：`resume` 还要用。
        self.dirty = true;
    }

    /// 单任务上限：队列份额与已保存值折叠。
    fn cap_for(&self, record: &TaskRecord) -> Option<i64> {
        let task = EngineTask::from_record(record);
        let queue_limit = self
            .scheduler
            .queues()
            .resolve(&record.queue_name)
            .map(|q| q.speed_limit)
            .unwrap_or(0);
        let active_in_queue = self
            .store
            .records()
            .iter()
            .filter(|r| {
                r.queue_name == record.queue_name
                    && DownloadState::parse(&r.state) == Some(DownloadState::Active)
            })
            .count();
        let global = Scheduler::effective_global_limit(
            self.global_limit,
            self.turtle_limit,
            self.only_when_active,
            self.user_active,
        );
        Scheduler::effective_task_cap(
            task.effective_limit(global),
            queue_limit,
            active_in_queue,
            0,
        )
    }
}

// ---------------------------------------------------------------- 命名与 id

/// 任务名：适配器给的名字优先，其次 URL 末段，最后退回 id。
///
/// 三个来源都不可信（远端页面可任意构造），一律过 [`crate::naming::sanitize_file_name`]。
/// 给「路径里没有可用文件名」的请求补上服务端给的名字。
///
/// 只在 [`siphon_protocols::remote_filename::needs_probe`] 为真时发请求 ——
/// 正常链接（`…/report.pdf`）不该因为加任务而多一次往返。探测不到就当没有，
/// 名字退化成 `download-<id>`，不阻塞任务、不报错：文件名拿不到不影响下载。
fn fill_server_names(
    requests: &mut [siphon_protocols::NormalizedRequest],
    prober: &dyn siphon_protocols::remote_filename::RangeProbe,
    options: &BTreeMap<String, String>,
    logins: &[crate::credentials::SiteLogin],
    jar: &crate::cookie_jar::CookieJar,
) {
    for req in requests.iter_mut() {
        if req.suggested_name.is_some() {
            continue;
        }
        let url = req.url.to_string();
        if !siphon_protocols::remote_filename::needs_probe(&url) {
            continue;
        }
        // 用户 option 打底、适配器给的头覆盖：`referer` 决定站点是否吐真名，
        // 而 `cookie` 只有用户能给，适配器不产出。
        let mut headers: Vec<(String, String)> = options
            .iter()
            .map(|(k, v)| (k.clone(), v.clone()))
            .collect();
        for (k, v) in &req.options {
            headers.retain(|(hold, _)| !hold.eq_ignore_ascii_case(k));
            headers.push((k.clone(), v.clone()));
        }
        // 站点登录凭据：按**这次探测要连的主机**算，不按原站算 ——
        // 直链换了主机（站点适配器改写到 CDN）就不该把原站凭据发过去。
        // 凭据不进 `req.options`（那会落进 0644 的 `tasks.json`），只在这里临时带上。
        if !headers
            .iter()
            .any(|(key, _)| key.eq_ignore_ascii_case("authorization"))
            && let Some(basic) = site_basic_authorization(logins, &req.url)
        {
            headers.push(("Authorization".to_string(), basic));
        }
        // Cookie 罐：同样按**这次探测要连的主机**算。探测的是真实服务器，
        // 少了 Cookie 常常只拿到一个 302 或一段登录页 HTML，名字就废了。
        if !headers
            .iter()
            .any(|(key, _)| key.eq_ignore_ascii_case("cookie"))
            && let Some(cookie) = jar.header_for(&req.url)
        {
            headers.push(("Cookie".to_string(), cookie));
        }
        if let Some(name) =
            siphon_protocols::remote_filename::suggested_name(prober, &url, &headers)
        {
            req.suggested_name = Some(name);
        }
    }
}

/// 「保存与分类」的落点是否由任务自己决定。
///
/// BT（librqbit）只认会话级下载目录：`EngineTask.destination` 被忽略，真实的
/// 落点是「下载目录 + 种子名」。给磁力/种子任务拼一个 `视频/` 前缀，界面会显示
/// 一个**磁盘上不存在**的路径 —— 所以这条规则要把它们排除掉，并如实写进文档。
fn honors_category_folders(proto: DownloadProtocol) -> bool {
    !matches!(
        proto,
        DownloadProtocol::Bittorrent | DownloadProtocol::Magnet
    )
}

fn task_name(req: &siphon_protocols::NormalizedRequest, id: &TaskId) -> String {
    // `data:` URI 的「路径末段」是媒体类型与载荷（`text/plain;base64,AAAA`），
    // 拿来当文件名既难看又可能超长。与 Swift 版一致，固定叫 `data.bin`；
    // 同一目录里第二条会由 `unique_destination` 变成 `data (1).bin`。
    if req.proto == DownloadProtocol::Data {
        return "data.bin".to_string();
    }
    req.suggested_name
        .as_deref()
        .and_then(crate::naming::sanitize_file_name)
        .or_else(|| crate::naming::sanitize_file_name(&req.url.last_path_component()))
        .unwrap_or_else(|| format!("download-{id}"))
}

/// 不与 `existing` 冲突的任务 id：毫秒时间戳（16 进制）+ 进程内自增序号。
///
/// 不用 UUID：不引入依赖，本地唯一性足够（跨设备合并任务表不是本层的目标）。
/// 同一毫秒内连续加任务时靠序号区分，序号已被占用就继续试。
fn fresh_id(existing: &BTreeSet<TaskId>) -> TaskId {
    let millis = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0);
    (0..10_000u32)
        .map(|seq| format!("{millis:x}-{seq:x}"))
        .find(|candidate| !existing.contains(candidate))
        .unwrap_or_else(|| format!("{millis:x}-x"))
}

// ---------------------------------------------------------------- 时间

/// 毫秒时间戳（控制面 `/recent` 的 `added`）。
fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

fn now_epoch() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

/// 定时任务到点判定。无 `startAt` 一律可启动。
fn start_reached(record: &TaskRecord, now: i64) -> bool {
    match &record.start_at {
        None => true,
        Some(text) => parse_iso_epoch(text).is_none_or(|target| target <= now),
    }
}

/// `ISO 8601` → Unix 秒。只接受 `YYYY-MM-DDTHH:MM:SS[.fff][Z|±HH:MM]`。
///
/// 解析失败按「到点」处理而不是「永远不到点」：一条写坏的时间戳不该把任务
/// 永久冻在 pending —— 那用户既看不到错误，也没法让它动。
pub(crate) fn parse_iso_epoch(text: &str) -> Option<i64> {
    let text = text.trim();
    let (date, rest) = text.split_once('T')?;
    let mut parts = date.split('-');
    let year: i64 = parts.next()?.parse().ok()?;
    let month: u32 = parts.next()?.parse().ok()?;
    let day: u32 = parts.next()?.parse().ok()?;
    if !siphon_core::civil::is_valid_ymd(year, month, day) {
        return None;
    }

    let (clock, offset) = split_offset(rest);
    let mut time = clock.split(':');
    let hour: i64 = time.next()?.parse().ok()?;
    let minute: i64 = time.next()?.parse().ok()?;
    let second: i64 = time.next()?.split('.').next()?.parse().ok()?;
    if hour > 23 || minute > 59 || second > 60 {
        return None;
    }
    let days = siphon_core::civil::days_from_civil(year, month, day);
    Some(days * 86_400 + hour * 3_600 + minute * 60 + second - offset)
}

/// 拆出「时间部分」与「时区偏移秒数」。
fn split_offset(rest: &str) -> (&str, i64) {
    if let Some(stripped) = rest.strip_suffix('Z') {
        return (stripped, 0);
    }
    // 负偏移要跳过日期部分的分隔符，只在时间之后找符号。
    for (index, ch) in rest.char_indices() {
        if (ch == '+' || ch == '-') && index > 0 {
            let (clock, zone) = rest.split_at(index);
            let sign = if ch == '+' { 1 } else { -1 };
            let mut z = zone[1..].split(':');
            let hours: i64 = z.next().and_then(|v| v.parse().ok()).unwrap_or(0);
            let minutes: i64 = z.next().and_then(|v| v.parse().ok()).unwrap_or(0);
            return (clock, sign * (hours * 3_600 + minutes * 60));
        }
    }
    (rest, 0)
}

/// 当前时间的 ISO 8601（秒级，UTC）—— 与 Swift 写入 `tasks.json` 的形态一致。
fn iso_now() -> String {
    format_iso(now_epoch())
}

fn format_iso(epoch: i64) -> String {
    let days = epoch.div_euclid(86_400);
    let secs = epoch.rem_euclid(86_400);
    let (year, month, day) = siphon_core::civil::civil_from_days(days);
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}Z",
        secs / 3_600,
        (secs % 3_600) / 60,
        secs % 60
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_iso_with_z() {
        // 用「解析 → 格式化」互逆来自证，不写死时间戳（手算易错）。
        let epoch = parse_iso_epoch("2026-12-10T09:00:00Z").expect("应能解析");
        assert_eq!(format_iso(epoch), "2026-12-10T09:00:00Z");
        assert_eq!(
            parse_iso_epoch("2026-12-10T08:59:59Z"),
            Some(epoch - 1),
            "秒级精度：少一秒就该少 1"
        );
    }

    #[test]
    fn parses_iso_with_offset() {
        // +08:00 表示本地时间比 UTC 早 8 小时 → 换算成 UTC 要减 28800。
        let utc = parse_iso_epoch("2026-12-10T09:00:00Z").unwrap();
        let local = parse_iso_epoch("2026-12-10T17:00:00+08:00").unwrap();
        assert_eq!(local, utc);
    }

    #[test]
    fn parses_millis() {
        assert_eq!(
            parse_iso_epoch("2026-12-10T09:00:00.123Z"),
            parse_iso_epoch("2026-12-10T09:00:00Z")
        );
    }

    #[test]
    fn rejects_garbage() {
        assert!(parse_iso_epoch("not a date").is_none());
        assert!(parse_iso_epoch("2026-13-01T00:00:00Z").is_none());
        assert!(parse_iso_epoch("2026-12-10T25:00:00Z").is_none());
    }

    #[test]
    fn round_trip_format() {
        let epoch = parse_iso_epoch("2026-12-10T09:00:00Z").unwrap();
        assert_eq!(format_iso(epoch), "2026-12-10T09:00:00Z");
        assert_eq!(parse_iso_epoch(&format_iso(epoch)), Some(epoch));
    }

    #[test]
    fn bt_tasks_are_excluded_from_category_folders() {
        // 「保存与分类」只对认任务级落点的引擎生效。
        assert!(honors_category_folders(DownloadProtocol::Http));
        assert!(honors_category_folders(DownloadProtocol::Https));
        assert!(honors_category_folders(DownloadProtocol::Ftp));
        // librqbit 只认会话级下载目录：拼一个 `视频/` 前缀只会显示不存在的路径。
        assert!(!honors_category_folders(DownloadProtocol::Magnet));
        assert!(!honors_category_folders(DownloadProtocol::Bittorrent));
    }

    #[test]
    fn start_gate() {
        let mut record = TaskRecord {
            id: "t".into(),
            name: "t".into(),
            source: "https://e/f".into(),
            destination: "/tmp/f".into(),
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
        assert!(start_reached(&record, 100));
        let target = parse_iso_epoch("2026-12-10T09:00:00Z").unwrap();
        record.start_at = Some("2026-12-10T09:00:00Z".into());
        assert!(!start_reached(&record, target - 1));
        assert!(start_reached(&record, target));
        // 坏时间戳按「到点」处理，避免任务被永久冻住。
        record.start_at = Some("garbage".into());
        assert!(start_reached(&record, 0));
    }

    fn credential_record(source: &str, origin: Option<&str>) -> TaskRecord {
        TaskRecord {
            id: "t".into(),
            name: "t".into(),
            source: source.into(),
            destination: "/tmp/f".into(),
            proto: "https".into(),
            state: "pending".into(),
            queue_name: "main".into(),
            downloaded: 0,
            total: 0,
            error: None,
            last_attempt_at: None,
            completed_at: None,
            uploaded: None,
            origin: origin.map(str::to_string),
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

    fn login(host: &str) -> crate::credentials::SiteLogin {
        crate::credentials::SiteLogin {
            host: host.into(),
            username: "alice".into(),
            password: "p@ss".into(),
        }
    }

    #[test]
    fn site_credential_follows_the_host_we_actually_download_from() {
        let logins = vec![login("example.com")];

        // 直链与原站同主机 → 带凭据。
        let mut task = EngineTask::from_record(&credential_record(
            "https://example.com/a.zip",
            Some("https://example.com/page"),
        ));
        apply_site_credential(
            &mut task,
            &credential_record(
                "https://example.com/a.zip",
                Some("https://example.com/page"),
            ),
            &logins,
        );
        assert!(
            task.headers
                .iter()
                .any(|(key, value)| key == "Authorization" && value == "Basic YWxpY2U6cEBzcw=="),
            "同主机应带上站点凭据：{:?}",
            task.headers
        );

        // 站点适配器把 URL 改写到别的主机（CDN）→ **不带**原站凭据。
        // 这是第 12 轮就存在的跨站泄露：凭据跟着选项走，被发到了改写后的直链。
        let mut task = EngineTask::from_record(&credential_record(
            "https://cdn.other.com/a.zip",
            Some("https://example.com/page"),
        ));
        apply_site_credential(
            &mut task,
            &credential_record(
                "https://cdn.other.com/a.zip",
                Some("https://example.com/page"),
            ),
            &logins,
        );
        assert!(
            !task
                .headers
                .iter()
                .any(|(key, _)| key.eq_ignore_ascii_case("authorization")),
            "原站凭据不该发给改写后的直链主机：{:?}",
            task.headers
        );
    }

    #[test]
    fn explicit_authorization_is_not_overridden_by_site_credential() {
        let mut record = credential_record("https://example.com/a.zip", None);
        record.options = Some(BTreeMap::from([(
            "Authorization".to_string(),
            "Bearer mine".to_string(),
        )]));
        let mut task = EngineTask::from_record(&record);
        apply_site_credential(&mut task, &record, &[login("example.com")]);
        assert_eq!(
            task.headers
                .iter()
                .find(|(key, _)| key.eq_ignore_ascii_case("authorization"))
                .map(|(_, value)| value.as_str()),
            Some("Bearer mine"),
            "用户显式给的 Authorization 优先"
        );
    }

    /// 隐私窗口 Cookie 走仅内存的表，优先于持久罐子（罐子里放的是普通任务的 Cookie）。
    #[test]
    fn private_cookie_is_injected_from_memory_and_not_from_the_jar() {
        let dir = tempfile::tempdir().unwrap();
        let jar = crate::cookie_jar::CookieJar::open(dir.path());
        jar.ingest("shared=jar-value", "example.com");
        let record = credential_record("https://example.com/a.zip", None);

        // 普通任务：从罐子取。
        let mut ordinary = EngineTask::from_record(&record);
        apply_cookie_credential(&mut ordinary, &record, &jar, None);
        assert!(
            ordinary
                .headers
                .iter()
                .any(|(k, v)| k.eq_ignore_ascii_case("cookie") && v.contains("jar-value"))
        );

        // 隐私任务：从内存表取，罐子里的值不出现。
        let mut private = EngineTask::from_record(&record);
        apply_cookie_credential(&mut private, &record, &jar, Some("secret=private-value"));
        let cookie = private
            .headers
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case("cookie"))
            .map(|(_, v)| v.as_str());
        assert_eq!(cookie, Some("secret=private-value"));
        assert!(!cookie.unwrap().contains("jar-value"));
    }

    /// 标记识别大小写不敏感，值为 "1" 才算（与 macOS `Siphon.Private=1` 同）。
    #[test]
    fn private_marker_is_case_insensitive_and_requires_one() {
        use siphon_core::options::is_private;
        assert!(is_private(&BTreeMap::from([(
            "SIPHON.PRIVATE".to_string(),
            "1".to_string()
        )])));
        assert!(!is_private(&BTreeMap::from([(
            "siphon.private".to_string(),
            "0".to_string()
        )])));
        assert!(!is_private(&BTreeMap::from([(
            "cookie".to_string(),
            "a=1".to_string()
        )])));
    }

    /// 隐私窗口任务：Cookie 既不进持久罐子，也不进 `tasks.json` 的 options。
    /// 这是第 16 轮的核心安全断言（macOS「私密任务 Cookie 永不落盘」）。
    fn add_with_options(options: BTreeMap<String, String>) -> (TaskRecord, Arc<DownloadManager>) {
        let dir = tempfile::tempdir().unwrap().keep();
        let config = crate::ManagerConfig::new(dir.clone());
        let (manager, _) =
            DownloadManager::open(config, crate::adapters::default_registry(None)).expect("open");
        let ids = manager
            .add_url("https://example.com/private.bin", &options)
            .expect("add_url");
        let record = manager.get(&ids[0]).expect("record").clone();
        (record, manager)
    }

    #[test]
    fn private_task_cookie_never_touches_disk_or_the_jar() {
        let mut options = BTreeMap::new();
        options.insert("cookie".to_string(), "secret=incognito".to_string());
        options.insert("siphon.private".to_string(), "1".to_string());
        let (record, manager) = add_with_options(options);

        // 不进 tasks.json 的 options。
        let stored = record.options.as_ref();
        assert!(
            stored.is_none_or(|opts| !opts.keys().any(|k| k.eq_ignore_ascii_case("cookie"))),
            "私密 Cookie 不能写进任务选项（会落 0644 tasks.json）：{stored:?}"
        );
        // 不进持久罐子。
        assert_eq!(manager.cookie_host_count(), 0, "私密 Cookie 不能进持久罐子");

        // 对照：普通任务的 Cookie 会进罐子。
        let mut plain = BTreeMap::new();
        plain.insert("cookie".to_string(), "normal=ok".to_string());
        let (_, manager2) = add_with_options(plain);
        assert_eq!(manager2.cookie_host_count(), 1);
    }
}
