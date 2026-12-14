//! 引擎抽象层：让「按协议选引擎」与「统一控制」成为可能。
//!
//! # 为什么需要这一层
//!
//! 五个引擎 crate 各自定义了互不相通的入口类型：
//! `DownloadRequest`（http）、`StreamRequest`（stream）、`CurlRequest`（external）、
//! `ClientConfig`（ed2k）、`AddOptions`（bt）。各自的进度/结果类型也不一样。
//! 没有统一面时，上层无法做到：
//!
//! - 按 URL 选引擎（`siphon-protocols` 那 6 个模块因此长期没有调用者）；
//! - 统一暂停/恢复/删除（只有 BT 原生支持 pause，其余只能整任务取消）；
//! - 统一限速（折叠 `min(global, per_task)` 需要一致的入口）；
//! - 混合队列（不同类型任务共用同一组并发槽位）。
//!
//! # 为什么是「发布-订阅」而不是「阻塞 download 函数」
//!
//! BT 是会话式：`add_magnet` 返回句柄、后台推进、靠 snapshot 轮询；
//! HTTP/HLS/外部工具是一次性阻塞：调用即占线程直到结束。
//! 只有 `submit → 句柄 → 回调` 能同时容纳两种形态，而不要求 BT 假装成
//! 阻塞调用、也不要求 HTTP 假装成常驻会话。
//!
//! # 边界
//!
//! 本模块**只管形状，不管调度**：槽位、队列、优先级、`submit` 与 `resume`
//! 的区分都在 [`crate::scheduler`]。引擎只负责「给我这个任务，我推进它，
//! 有事通过 sink 喊」。
//!
//! 实现者拿到 [`EngineTask`] 后**必须自行翻译**成自己的请求类型 —— 这层
//! 刻意不做「万能请求对象」，否则每个引擎都要忽略大量与自己无关的字段，
//! 反而更容易漂移。

use std::collections::BTreeMap;
use std::path::PathBuf;
use std::sync::Arc;

use crate::model::{DownloadProtocol, TaskRecord};

/// 任务标识。与 `tasks.json` 的 `id` 同源，不另造编号。
pub type TaskId = String;

// ---------------------------------------------------------------- 能力矩阵

/// 引擎能力位。逐项对齐 Swift `EngineCapability`（9 项），
/// 但由**每个引擎自己声明**，而不是维护一张全局「能力 → 引擎名」表 ——
/// 后者总会和实现脱节（Swift 版正是为此把散文改成查表）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum Capability {
    /// 手动代理地址。
    ManualProxy,
    /// 系统 PAC 自动脚本（只有走系统网络栈的实现才可能支持）。
    PacProxy,
    /// 自定义 DNS 服务器。
    CustomDns,
    /// DNS over HTTPS。
    Doh,
    /// DNS over TLS。
    Dot,
    /// 单任务限速。
    PerTaskLimit,
    /// 全局限速。
    GlobalLimit,
    /// BT 监听端口（TCP 与 UDP/DHT 同端口）。
    BtInboundPort,
    /// 低速熔断。
    LowSpeedCutoff,
}

impl Capability {
    pub const ALL: [Self; 9] = [
        Self::ManualProxy,
        Self::PacProxy,
        Self::CustomDns,
        Self::Doh,
        Self::Dot,
        Self::PerTaskLimit,
        Self::GlobalLimit,
        Self::BtInboundPort,
        Self::LowSpeedCutoff,
    ];

    /// 稳定的机器可读名（写进 REST `/rules` 的能力位，扩展发送前要查）。
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::ManualProxy => "manualProxy",
            Self::PacProxy => "pacProxy",
            Self::CustomDns => "customDNS",
            Self::Doh => "doh",
            Self::Dot => "dot",
            Self::PerTaskLimit => "perTaskLimit",
            Self::GlobalLimit => "globalLimit",
            Self::BtInboundPort => "btInboundPort",
            Self::LowSpeedCutoff => "lowSpeedCutoff",
        }
    }

    const fn bit(self) -> u16 {
        1 << (self as u16)
    }
}

/// 能力位集。用位集而不是 `Vec`，是为了让 `capabilities()` 能是 `const fn`，
/// 也让「某能力是否被支持」不必分配。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Capabilities(u16);

impl Capabilities {
    pub const fn none() -> Self {
        Self(0)
    }

    #[must_use]
    pub const fn with(self, capability: Capability) -> Self {
        Self(self.0 | capability.bit())
    }

    pub const fn contains(self, capability: Capability) -> bool {
        self.0 & capability.bit() != 0
    }

    /// 位集的数值形式，便于写进角色/诊断输出。
    pub const fn bits(self) -> u16 {
        self.0
    }

    pub fn iter(self) -> impl Iterator<Item = Capability> {
        Capability::ALL
            .into_iter()
            .filter(move |c| self.contains(*c))
    }

    pub fn names(self) -> Vec<&'static str> {
        self.iter().map(Capability::as_str).collect()
    }
}

// ---------------------------------------------------------------- 任务视图

/// 引擎看到的任务。是 [`TaskRecord`] 的**运行时视图**，不是磁盘格式。
///
/// 刻意与 `TaskRecord` 分开：磁盘格式受跨端契约约束（不能随手加字段），
/// 而引擎需要的是解析后的类型（`PathBuf`、协议枚举、数值选项）。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EngineTask {
    pub id: TaskId,
    pub name: String,
    pub source: String,
    pub destination: PathBuf,
    pub protocol: DownloadProtocol,
    /// 已解析的请求头（从 `options` 的常见头键推导，见 [`Self::from_record`]）。
    pub headers: Vec<(String, String)>,
    /// 原始选项，原样留给引擎自行解释（外部工具的 `--format` 之类）。
    pub options: BTreeMap<String, String>,
    /// `"algorithm:hex"` 或裸 hex。
    pub checksum: Option<String>,
    pub mirrors: Vec<String>,
    pub piece_hashes: Vec<String>,
    pub piece_length: i64,
    /// 单任务限速（字节/秒）；与全局限速折叠见 [`Self::effective_limit`]。
    pub speed_limit: Option<i64>,
    pub connections: usize,
    /// HLS/DASH 目标带宽；`None` 表示最高画质。
    pub hls_bandwidth: Option<u64>,
    pub ytdlp: bool,
    pub ytdlp_format: Option<String>,
    pub gallerydl: bool,
    /// 本任务的代理串（`host:port` 带 scheme，含凭据）；`None` = 直连。
    ///
    /// 由管理器按**该任务的 URL** 解析后填入（`ProxySettings::proxy_url_for`）：
    /// 代理决策是「按主机」的（回环与 `NO_PROXY` 直连），放在任务上比让每个
    /// 引擎自己去问一遍代理配置更省事，也让「同一批任务走不同代理」成立。
    pub proxy: Option<String>,
}

/// `options` 里这些键是「请求头」而不是工具参数。
/// 键名与 aria2 兼容层使用的一致（小写）。
const HEADER_OPTIONS: [(&str, &str); 6] = [
    ("user-agent", "User-Agent"),
    ("referer", "Referer"),
    ("cookie", "Cookie"),
    ("authorization", "Authorization"),
    ("origin", "Origin"),
    ("accept", "Accept"),
];

impl EngineTask {
    /// 与 Swift `DownloadTask.connections` 默认值一致。
    pub const DEFAULT_CONNECTIONS: usize = 8;

    /// 从持久化行构造引擎视图。
    ///
    /// 未知协议回退到 `Https`（与 Swift `TaskRecord.task` 的 `?? .https` 一致）：
    /// 宁可让引擎按 HTTP 试一次，也不要把任务变成「无引擎可用」的死行。
    pub fn from_record(record: &TaskRecord) -> Self {
        let protocol = DownloadProtocol::parse(&record.proto).unwrap_or(DownloadProtocol::Https);
        let options: BTreeMap<String, String> = record.options.clone().unwrap_or_default();
        // 大小写不敏感地取头：站点规则补的 `Referer`/`User-Agent` 与预置的
        // `Authorization` 用的是规范大小写，而 aria2 层给的是小写键。只按小写
        // 精确匹配会让这些头在 `options` 里存着却到不了引擎（真机抓包才暴露）。
        let headers = HEADER_OPTIONS
            .iter()
            .filter_map(|(key, name)| {
                options
                    .iter()
                    .find(|(option_key, _)| option_key.eq_ignore_ascii_case(key))
                    .map(|(_, value)| value)
                    .filter(|value| !value.is_empty())
                    .map(|value| ((*name).to_owned(), value.clone()))
            })
            .collect();
        Self {
            id: record.id.clone(),
            name: record.name.clone(),
            source: record.source.clone(),
            destination: PathBuf::from(&record.destination),
            protocol,
            headers,
            options,
            checksum: record.checksum.clone(),
            mirrors: record.mirrors.clone().unwrap_or_default(),
            piece_hashes: record.piece_hashes.clone().unwrap_or_default(),
            piece_length: record.piece_length.unwrap_or(0),
            speed_limit: record.speed_limit.filter(|n| *n > 0),
            connections: record
                .connections
                .filter(|n| *n > 0)
                .map(|n| n as usize)
                .unwrap_or(Self::DEFAULT_CONNECTIONS),
            hls_bandwidth: record.hls_bandwidth.and_then(|n| u64::try_from(n).ok()),
            ytdlp: record.ytdlp.unwrap_or(false),
            ytdlp_format: record.ytdlp_format.clone(),
            gallerydl: record.gallerydl.unwrap_or(false),
            // 代理是运行时决策，不落盘（与 Swift 版一致：每次开始重新算）。
            proxy: None,
        }
    }

    /// 生效限速：`min(全局, 单任务)`。
    ///
    /// 这是 Swift `DownloadStore.effectiveCap` 的核心规则（那边还要按队列
    /// 平摊，平摊在调度器里做，引擎只看到最终值）。`<= 0` 一律视作不限速。
    pub fn effective_limit(&self, global: Option<i64>) -> Option<i64> {
        let g = global.filter(|n| *n > 0);
        let t = self.speed_limit.filter(|n| *n > 0);
        match (g, t) {
            (Some(g), Some(t)) => Some(g.min(t)),
            (Some(g), None) => Some(g),
            (None, Some(t)) => Some(t),
            (None, None) => None,
        }
    }
}

// ---------------------------------------------------------------- 进度与结果

/// 一次进度快照。字段与 Swift `DownloadProgress` 的可观测部分对齐。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct EngineProgress {
    pub downloaded: i64,
    /// 总量；未知时为 0（区别于「确实是 0 字节」由引擎自己判定）。
    pub total: i64,
    pub uploaded: i64,
    /// 字节/秒；无法测量时为 0。
    pub speed: i64,
}

impl EngineProgress {
    /// 完成比例（0.0–1.0）；总量未知时为 0。
    pub fn fraction(&self) -> f64 {
        if self.total <= 0 {
            return 0.0;
        }
        (self.downloaded as f64 / self.total as f64).clamp(0.0, 1.0)
    }
}

/// 成功结束的证据。刻意只放「可核对的事实」，不放引擎内部状态。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct EngineOutcome {
    pub total: i64,
    pub downloaded: i64,
    /// 本次是否走了续传（磁盘上已有 sidecar 且通过校验）。
    pub resumed: bool,
    pub peak_connections: usize,
}

/// 一个分段的可视化快照（检查器里的分段条）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SegmentView {
    pub start: i64,
    /// 含结束字节；`-1` 表示总大小未知。
    pub end: i64,
    pub cursor: i64,
}

impl SegmentView {
    pub fn span(&self) -> i64 {
        if self.end >= self.start {
            self.end - self.start + 1
        } else {
            0
        }
    }

    pub fn fraction(&self) -> f64 {
        let span = self.span();
        if span <= 0 {
            return 0.0;
        }
        (((self.cursor - self.start) as f64) / (span as f64)).clamp(0.0, 1.0)
    }
}

// ---------------------------------------------------------------- 错误

#[derive(Debug, thiserror::Error)]
pub enum EngineError {
    #[error("没有引擎能处理该协议：{0}")]
    NoEngine(String),
    #[error("引擎「{engine}」不可用：{reason}")]
    Unavailable { engine: String, reason: String },
    #[error("引擎不认识句柄 {0}")]
    UnknownHandle(u64),
    #[error("该引擎不支持{0}")]
    NotSupported(&'static str),
    #[error("{0}")]
    Failed(String),
    /// 主动取消：**不是失败**，不触发重试、不计入主机健康度。
    #[error("已取消")]
    Cancelled,
}

impl EngineError {
    /// 是否属于「用户主动停」的范畴。调度器据此决定回 `Paused` 还是 `Error`。
    pub fn is_cancelled(&self) -> bool {
        matches!(self, Self::Cancelled)
    }
}

// ---------------------------------------------------------------- 回调

/// 引擎 → 上层的单向回调。
///
/// 同步接口：引擎在自己的后台线程里直接调用，实现者必须**不做阻塞工作**
/// （调度器一侧需要的话自己转投队列）。
///
/// 全部方法都带 `task`：一个引擎实例可能同时推进多个任务（BT 尤其如此），
/// 回调不能依赖「当前上下文里的那个任务」。
pub trait EngineSink: Send + Sync {
    fn progress(&self, task: &TaskId, progress: EngineProgress);

    /// 正常结束。调用后该句柄失效。
    fn finished(&self, task: &TaskId, outcome: EngineOutcome);

    /// 失败或被取消。调用后该句柄失效。
    fn failed(&self, task: &TaskId, error: EngineError);

    /// 已停下但既非完成也非失败（暂停生效）。句柄仍可用于 `resume`。
    fn stopped(&self, _task: &TaskId) {}

    /// 引擎解析出任务的**真实**名字与落点（元数据晚到的引擎用，如 BT 磁力链接）。
    ///
    /// 默认什么都不做：一次性引擎在 `submit` 时就已知道落点，用不上它。
    /// 名字或落点为空表示「还不知道」，实现方**不得**据此清空已有记录。
    ///
    /// 为什么需要它：magnet 在元数据解析完成前既没有名字也不知道落盘路径，
    /// 而 BT 引擎写的是「下载目录 + 种子名」，与管理器建记录时猜的落点并不一致
    /// —— 不回填的话，详情页的落点、「删除并清理」指向的都是一个不存在的文件。
    fn resolved(&self, _task: &TaskId, _name: &str, _destination: &str) {}
}

/// 引擎内部的句柄。不透明：上层只负责传回同一个值。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EngineHandle {
    pub engine: &'static str,
    pub token: u64,
}

impl EngineHandle {
    pub const fn new(engine: &'static str, token: u64) -> Self {
        Self { engine, token }
    }
}

// ---------------------------------------------------------------- 引擎

/// 所有下载引擎的统一入口。
///
/// 实现约束（写在 trait 上而不是文档里，因为违约最难查）：
///
/// 1. `submit` 返回后引擎**必须在后台推进**，不得阻塞调用线程。上层会在
///    同一线程里连续提交多个任务。
/// 2. `pause` 返回 `Ok` 表示「已经停下」；仅置个标志而线程还在写的实现
///    会让上层把任务标成 `Paused` 却仍在落盘 —— 这是数据损坏的经典来源。
/// 3. `remove` 必须让此后不再有任何回调（先停线程，再返回）。
/// 4. `resume` 必须能重建被 `pause` 打断的进度（典型实现：取消旧线程，
///    再以同一份 sidecar/会话续传）。
pub trait DownloadEngine: Send + Sync {
    /// 稳定标识，写进 REST `/rules` 与诊断输出。短横线小写。
    fn name(&self) -> &'static str;

    /// 该引擎能否处理这个协议。允许多个引擎同时支持一个协议（按注册顺序选）。
    fn supports(&self, protocol: DownloadProtocol) -> bool;

    /// 自报能力位。默认无能力，实现者按实际行为声明。
    fn capabilities(&self) -> Capabilities {
        Capabilities::none()
    }

    fn submit(
        &self,
        task: EngineTask,
        sink: Arc<dyn EngineSink>,
    ) -> Result<EngineHandle, EngineError>;

    fn pause(&self, handle: &EngineHandle) -> Result<(), EngineError>;

    fn resume(&self, handle: &EngineHandle, sink: Arc<dyn EngineSink>) -> Result<(), EngineError>;

    /// 删除任务。`delete_partial` 为真时连 `.part` 与 sidecar 一起清掉。
    fn remove(&self, handle: &EngineHandle, delete_partial: bool) -> Result<(), EngineError>;

    /// 热更新单任务限速；`None` 表示解除。
    ///
    /// 默认实现返回 [`EngineError::NotSupported`] 而**不是** `Ok(())`：
    /// 静默成功会让上层以为限速已经生效，实际还在全速跑 —— 这类「假装做到了」
    /// 比明确拒绝危险得多。真正支持的引擎（令牌桶可以就地改）自己覆盖。
    fn set_task_speed_limit(
        &self,
        _handle: &EngineHandle,
        _limit: Option<i64>,
    ) -> Result<(), EngineError> {
        Err(EngineError::NotSupported("运行中修改单任务限速"))
    }

    /// 更新全局限速。同样：不支持就不要声明 `GlobalLimit`。
    fn set_global_speed_limit(&self, _limit: Option<i64>) -> Result<(), EngineError> {
        Ok(())
    }

    /// 活跃分段快照；不支持分段可视化的引擎返回空。
    fn segments(&self, _handle: &EngineHandle) -> Vec<SegmentView> {
        Vec::new()
    }
}

// ---------------------------------------------------------------- 路由

/// 引擎注册表：按协议路由，按能力聚合。
///
/// **注册顺序即优先级**：同一个协议被多个引擎支持时取最先注册的。
/// 这条规则必须显式（而不是「随便挑一个」），否则同一 URL 在不同运行里
/// 会落到不同引擎，故障无法复现。
#[derive(Clone, Default)]
pub struct EngineRegistry {
    engines: Vec<Arc<dyn DownloadEngine>>,
}

impl EngineRegistry {
    pub fn new(engines: Vec<Arc<dyn DownloadEngine>>) -> Self {
        Self { engines }
    }

    pub fn push(&mut self, engine: Arc<dyn DownloadEngine>) {
        self.engines.push(engine);
    }

    pub fn is_empty(&self) -> bool {
        self.engines.is_empty()
    }

    pub fn len(&self) -> usize {
        self.engines.len()
    }

    pub fn all(&self) -> &[Arc<dyn DownloadEngine>] {
        &self.engines
    }

    /// 按注册顺序找第一个能处理该协议的引擎。
    pub fn engine_for(&self, protocol: DownloadProtocol) -> Option<Arc<dyn DownloadEngine>> {
        self.engines
            .iter()
            .find(|e| e.supports(protocol))
            .map(Arc::clone)
    }

    /// 浏览器接管前的同步可行性判断：一旦回了 `ok`，浏览器就取消自己的下载，
    /// 之后任何失败都等于把文件丢掉。所以只答「有没有引擎」这个能瞬间确定的问题。
    pub fn can_accept(&self, protocol: DownloadProtocol) -> bool {
        self.engine_for(protocol).is_some()
    }

    /// 该能力是否被**任一**引擎支持。
    pub fn supports_capability(&self, capability: Capability) -> bool {
        self.engines
            .iter()
            .any(|e| e.capabilities().contains(capability))
    }

    /// 支持某能力的引擎名（按注册顺序），用于设置页文案与 `/rules`。
    pub fn engines_with(&self, capability: Capability) -> Vec<&'static str> {
        self.engines
            .iter()
            .filter(|e| e.capabilities().contains(capability))
            .map(|e| e.name())
            .collect()
    }

    /// 全部引擎名，按注册顺序。
    pub fn names(&self) -> Vec<&'static str> {
        self.engines.iter().map(|e| e.name()).collect()
    }

    /// 按名字找引擎（句柄路由与诊断用）。
    pub fn by_name(&self, name: &str) -> Option<Arc<dyn DownloadEngine>> {
        self.engines
            .iter()
            .find(|e| e.name() == name)
            .map(Arc::clone)
    }

    /// 按**任务**找引擎：显式投递优先于协议路由。
    ///
    /// `yt-dlp` / `gallery-dl` 不参与协议路由（同一段 https 地址可能是网页、
    /// 视频页或相册页，`supports()` 对它们永远返回 `false`），只有任务上的
    /// `ytdlp` / `gallerydl` 标记能说清该用哪个。因此这里是任务 → 引擎的
    /// **唯一**入口，调度器不该自己拿 `engine_for(protocol)`。
    pub fn engine_for_task(&self, task: &EngineTask) -> Option<Arc<dyn DownloadEngine>> {
        if task.ytdlp {
            return self.by_name("yt-dlp");
        }
        if task.gallerydl {
            return self.by_name("gallery-dl");
        }
        self.engine_for(task.protocol)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn record(proto: &str) -> TaskRecord {
        TaskRecord {
            id: "t1".into(),
            name: "file.bin".into(),
            source: "https://example.com/file.bin".into(),
            destination: "/tmp/file.bin".into(),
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

    #[test]
    fn capabilities_round_trip() {
        let caps = Capabilities::none()
            .with(Capability::PerTaskLimit)
            .with(Capability::GlobalLimit);
        assert!(caps.contains(Capability::PerTaskLimit));
        assert!(caps.contains(Capability::GlobalLimit));
        assert!(!caps.contains(Capability::Doh));
        assert_eq!(caps.names(), vec!["perTaskLimit", "globalLimit"]);
        assert_eq!(caps.iter().count(), 2);
    }

    #[test]
    fn capability_names_are_stable() {
        // 这些字符串会进 REST `/rules`，扩展按名字查 —— 改名即破坏兼容。
        let names: Vec<&str> = Capability::ALL.iter().map(|c| c.as_str()).collect();
        assert_eq!(
            names,
            vec![
                "manualProxy",
                "pacProxy",
                "customDNS",
                "doh",
                "dot",
                "perTaskLimit",
                "globalLimit",
                "btInboundPort",
                "lowSpeedCutoff"
            ]
        );
    }

    #[test]
    fn task_view_extracts_headers_from_options() {
        let mut r = record("https");
        r.options = Some(BTreeMap::from([
            ("user-agent".to_owned(), "Siphon/1.0".to_owned()),
            ("referer".to_owned(), "https://example.com/".to_owned()),
            ("out".to_owned(), "ignored.bin".to_owned()),
        ]));
        let task = EngineTask::from_record(&r);
        assert_eq!(
            task.headers,
            vec![
                ("User-Agent".to_owned(), "Siphon/1.0".to_owned()),
                ("Referer".to_owned(), "https://example.com/".to_owned())
            ]
        );
        // 非头选项原样保留给引擎解释，不进 headers。
        assert!(task.options.contains_key("out"));
    }

    #[test]
    fn canonical_case_header_keys_are_recognized() {
        // 站点规则补头与站点登录预置的 Authorization 用规范大小写（Referer /
        // Authorization），不是 aria2 的小写键。真机抓包发现只按小写查会让这些头
        // 存进 options 却到不了引擎。
        let mut r = record("https");
        r.options = Some(BTreeMap::from([
            ("Referer".to_owned(), "https://example.com/".to_owned()),
            ("User-Agent".to_owned(), "SiteUA/1.0".to_owned()),
            (
                "Authorization".to_owned(),
                "Basic YWxpY2U6cEBzcw==".to_owned(),
            ),
        ]));
        let task = EngineTask::from_record(&r);
        let headers: BTreeMap<_, _> = task.headers.into_iter().collect();
        assert_eq!(
            headers.get("Referer").map(String::as_str),
            Some("https://example.com/")
        );
        assert_eq!(
            headers.get("User-Agent").map(String::as_str),
            Some("SiteUA/1.0")
        );
        assert_eq!(
            headers.get("Authorization").map(String::as_str),
            Some("Basic YWxpY2U6cEBzcw==")
        );
    }

    #[test]
    fn unknown_protocol_falls_back_to_https() {
        let task = EngineTask::from_record(&record("not-a-protocol"));
        assert_eq!(task.protocol, DownloadProtocol::Https);
    }

    #[test]
    fn effective_limit_folds_global_and_task() {
        let mut task = EngineTask::from_record(&record("https"));
        assert_eq!(task.effective_limit(Some(1_000)), Some(1_000));
        task.speed_limit = Some(400);
        assert_eq!(task.effective_limit(Some(1_000)), Some(400));
        assert_eq!(task.effective_limit(None), Some(400));
        assert_eq!(task.effective_limit(Some(0)), Some(400));
        task.speed_limit = Some(0);
        assert_eq!(task.effective_limit(Some(0)), None);
    }

    #[test]
    fn defaults_match_swift_expectations() {
        let task = EngineTask::from_record(&record("https"));
        assert_eq!(task.connections, EngineTask::DEFAULT_CONNECTIONS);
        assert!(!task.ytdlp);
        assert!(!task.gallerydl);
        assert!(task.mirrors.is_empty());
        assert_eq!(task.speed_limit, None);
    }

    #[test]
    fn progress_fraction_handles_unknown_total() {
        assert_eq!(EngineProgress::default().fraction(), 0.0);
        let p = EngineProgress {
            downloaded: 50,
            total: 200,
            ..Default::default()
        };
        assert!((p.fraction() - 0.25).abs() < f64::EPSILON);
        let over = EngineProgress {
            downloaded: 300,
            total: 200,
            ..Default::default()
        };
        assert_eq!(over.fraction(), 1.0);
    }

    #[test]
    fn segment_view_fraction() {
        let s = SegmentView {
            start: 100,
            end: 199,
            cursor: 150,
        };
        assert_eq!(s.span(), 100);
        assert!((s.fraction() - 0.5).abs() < f64::EPSILON);
        let unknown = SegmentView {
            start: 0,
            end: -1,
            cursor: 10,
        };
        assert_eq!(unknown.span(), 0);
        assert_eq!(unknown.fraction(), 0.0);
    }

    // ------------------------------------------------------------ 路由

    struct Fake {
        name: &'static str,
        protocols: Vec<DownloadProtocol>,
        caps: Capabilities,
    }

    impl DownloadEngine for Fake {
        fn name(&self) -> &'static str {
            self.name
        }
        fn supports(&self, p: DownloadProtocol) -> bool {
            self.protocols.contains(&p)
        }
        fn capabilities(&self) -> Capabilities {
            self.caps
        }
        fn submit(
            &self,
            _task: EngineTask,
            _sink: Arc<dyn EngineSink>,
        ) -> Result<EngineHandle, EngineError> {
            Ok(EngineHandle::new(self.name, 1))
        }
        fn pause(&self, _h: &EngineHandle) -> Result<(), EngineError> {
            Ok(())
        }
        fn resume(&self, _h: &EngineHandle, _sink: Arc<dyn EngineSink>) -> Result<(), EngineError> {
            Ok(())
        }
        fn remove(&self, _h: &EngineHandle, _delete: bool) -> Result<(), EngineError> {
            Ok(())
        }
    }

    fn registry() -> EngineRegistry {
        EngineRegistry::new(vec![
            Arc::new(Fake {
                name: "http",
                protocols: vec![DownloadProtocol::Http, DownloadProtocol::Https],
                caps: Capabilities::none()
                    .with(Capability::PerTaskLimit)
                    .with(Capability::GlobalLimit),
            }),
            Arc::new(Fake {
                name: "bt",
                protocols: vec![DownloadProtocol::Bittorrent, DownloadProtocol::Magnet],
                caps: Capabilities::none().with(Capability::BtInboundPort),
            }),
        ])
    }

    #[test]
    fn routes_by_protocol() {
        let r = registry();
        assert_eq!(
            r.engine_for(DownloadProtocol::Https).unwrap().name(),
            "http"
        );
        assert_eq!(r.engine_for(DownloadProtocol::Magnet).unwrap().name(), "bt");
        assert!(r.engine_for(DownloadProtocol::Sftp).is_none());
        assert!(!r.can_accept(DownloadProtocol::Sftp));
        assert!(r.can_accept(DownloadProtocol::Http));
    }

    #[test]
    fn registration_order_wins() {
        // 两个引擎都声明支持 https 时，先注册的胜出 —— 这条必须是确定的。
        let mut r = registry();
        r.push(Arc::new(Fake {
            name: "curl",
            protocols: vec![DownloadProtocol::Https],
            caps: Capabilities::none(),
        }));
        assert_eq!(
            r.engine_for(DownloadProtocol::Https).unwrap().name(),
            "http"
        );
    }

    #[test]
    fn aggregates_capabilities() {
        let r = registry();
        assert!(r.supports_capability(Capability::PerTaskLimit));
        assert!(r.supports_capability(Capability::BtInboundPort));
        assert!(!r.supports_capability(Capability::Doh));
        assert_eq!(r.engines_with(Capability::GlobalLimit), vec!["http"]);
        assert_eq!(r.names(), vec!["http", "bt"]);
        assert!(r.by_name("bt").is_some());
        assert!(r.by_name("nope").is_none());
    }
}
