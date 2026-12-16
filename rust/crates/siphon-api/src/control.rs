//! 回环控制面的**业务路由**（与 socket 无关，可离线测试）。
//!
//! 对齐 Swift `RESTRouter`：路径 → `ControlBackend` 动作的翻译层，不含业务规则。
//! 这里只关心「哪个路径对应哪个动作、应答什么形状」，真正的暂停/删除/加任务
//! 由 [`ControlBackend`] 的实现（`siphon-runtime` 里的管理器）负责。
//!
//! # 为什么单独一个 trait
//!
//! 控制面是浏览器扩展与 MDM 的**唯一**入口，它的形状必须能被独立测试：不启
//! 管理器、不起网络，就能断言「`/act` 未知动作回 `done:false, why:"unsupported"`
//! 而不是 400」。Swift 用自己的 store 测，Rust 用假后端测。
//!
//! # 错误语义（与 Swift 一致）
//!
//! - 未知路径 → HTTP 404 + `{"ok":false,"code":"not_found"}`
//! - JSON 坏了 → HTTP 200 + `{"ok":false,"code":"invalid_params"}`（浏览器扩展
//!   读 `ok` 字段判断，不读状态码）
//! - 已知路径但动作不支持 → HTTP 200 + `{"ok":true,"act":{"done":false,"why":"unsupported"}}`
//!   —— 「不支持」是正常答复，不是错误。

use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use siphon_core::mdm_contract::{AddAnswer, DownloadInfo};

/// 站点规则类型（`siphon-protocols` 的纯数据结构），重导出给 UI 等上层使用，
/// 免得为引用一个契约字段再单独依赖协议 crate。
pub use siphon_protocols::site_rules::SiteRule;

/// `/act` 认识的动作（与 Swift `RESTRouter` 同一张表）。
pub const KNOWN_ACTS: [&str; 7] = [
    "pause",
    "resume",
    "start",
    "remove",
    "delete",
    "start_queue",
    "stop_queue",
];

/// 一次 `/add` 或 `/browser/add` 请求。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct AddRequest {
    pub url: String,
    pub name: Option<String>,
    pub headers: BTreeMap<String, String>,
    pub checksum: Option<String>,
    /// 浏览器浮钮 `video:true`：走 yt-dlp 解析而不是普通直链。
    pub video: bool,
    /// 原始 JSON，供实现方读取扩展私有字段（画质选择等）。
    pub raw: Value,
}

impl AddRequest {
    /// 从 JSON 体解析。`url` 缺失或为空返回 `None`。
    pub fn parse(body: &Value) -> Option<Self> {
        let url = body.get("url").and_then(Value::as_str)?.trim();
        if url.is_empty() {
            return None;
        }
        let name = body
            .get("name")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|n| !n.is_empty())
            .map(str::to_string);
        let checksum = body
            .get("checksum")
            .and_then(Value::as_str)
            .filter(|c| !c.is_empty())
            .map(str::to_string);
        let mut headers = BTreeMap::new();
        if let Some(map) = body.get("headers").and_then(Value::as_object) {
            for (key, value) in map {
                if let Some(text) = value.as_str() {
                    headers.insert(key.to_ascii_lowercase(), text.to_string());
                }
            }
        }
        // 浏览器交接的字段是扩展的顶层字段，不是 `headers` 里的头。这里把它们
        // 折成管理器认识的头名，否则「带登录态/防盗链的下载」会 401/403。
        copy_header(&mut headers, body, "referrer", "referer");
        copy_header(&mut headers, body, "userAgent", "user-agent");
        if !headers.contains_key("cookie")
            && let Some(cookie) = cookie_header(body)
        {
            headers.insert("cookie".to_string(), cookie);
        }
        let video = body.get("video").and_then(Value::as_bool).unwrap_or(false)
            || body.get("type").and_then(Value::as_str) == Some("video");
        Some(Self {
            url: url.to_string(),
            name,
            headers,
            checksum,
            video,
            raw: body.clone(),
        })
    }

    /// 转成管理器的 option 表：头键小写（与 `core::options` 的判定对齐）。
    ///
    /// `out` / `mirrors` / `checksum` 不是 HTTP 头，管理器会把它们当调度选项
    /// 消费；`normalizer::http_headers` 已经把这三个键排除在请求头之外。
    pub fn options(&self) -> BTreeMap<String, String> {
        let mut options = self.headers.clone();
        if let Some(name) = &self.name {
            options.insert("out".to_string(), name.clone());
        }
        if let Some(checksum) = &self.checksum {
            options.insert("checksum".to_string(), checksum.clone());
        }
        // 界面/CLI 的三个调度选项。此前只有扩展名推导，选了分类也不生效 ——
        // 「界面上有、后台不读」是最糟的一种缺失。
        for key in ["category", "queue"] {
            if let Some(value) = self
                .raw
                .get(key)
                .and_then(Value::as_str)
                .map(str::trim)
                .filter(|value| !value.is_empty())
            {
                options.insert(key.to_string(), value.to_string());
            }
        }
        let paused = self
            .raw
            .get("paused")
            .or_else(|| self.raw.get("start_paused"))
            .and_then(Value::as_bool)
            .unwrap_or(false);
        if paused {
            options.insert("paused".to_string(), "1".to_string());
        }
        // 隐私窗口：扩展把 `private`（macOS 契约里也叫 privateWindow）作为顶层
        // 布尔字段交上来。写成与 macOS `Siphon.Private` 同名的控制键，manager
        // 据此让这条任务带的 Cookie 不进持久罐子（不落盘）。它不是 HTTP 头，
        // 由 siphon-core::options 的 CONTROL_OPTION_KEYS 挡住，不会发给服务器。
        let private = self
            .raw
            .get("private")
            .or_else(|| self.raw.get("privateWindow"))
            .and_then(Value::as_bool)
            .unwrap_or(false);
        if private {
            options.insert(
                siphon_core::options::PRIVATE_OPTION_KEY.to_string(),
                "1".to_string(),
            );
        }
        if let Some(mirrors) = self
            .raw
            .get("mirrors")
            .and_then(Value::as_array)
            .map(|rows| {
                rows.iter()
                    .filter_map(Value::as_str)
                    .map(str::trim)
                    .filter(|url| !url.is_empty())
                    .collect::<Vec<_>>()
                    .join(",")
            })
            .filter(|list| !list.is_empty())
        {
            options.insert("mirrors".to_string(), mirrors);
        }
        options
    }
}

/// 把扩展顶层字段折成请求头（仅当 `headers` 里没有同名键时）。
fn copy_header(headers: &mut BTreeMap<String, String>, body: &Value, from: &str, to: &str) {
    if headers.contains_key(to) {
        return;
    }
    if let Some(text) = body
        .get(from)
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|text| !text.is_empty())
    {
        headers.insert(to.to_string(), text.to_string());
    }
}

/// 扩展可能用 `cookies`（字符串或数组）或 `cookieJar`（`[{name,value}]`）交 Cookie。
fn cookie_header(body: &Value) -> Option<String> {
    if let Some(raw) = body.get("cookies").and_then(Value::as_str) {
        let raw = raw.trim();
        if !raw.is_empty() {
            return Some(raw.to_string());
        }
    }
    if let Some(rows) = body.get("cookies").and_then(Value::as_array) {
        let joined = rows
            .iter()
            .filter_map(Value::as_str)
            .map(str::trim)
            .filter(|row| !row.is_empty())
            .collect::<Vec<_>>()
            .join("; ");
        if !joined.is_empty() {
            return Some(joined);
        }
    }
    let rows = body.get("cookieJar").and_then(Value::as_array)?;
    let joined = rows
        .iter()
        .filter_map(|row| {
            let name = row.get("name").and_then(Value::as_str)?;
            let value = row.get("value").and_then(Value::as_str)?;
            Some(format!("{name}={value}"))
        })
        .collect::<Vec<_>>()
        .join("; ");
    (!joined.is_empty()).then_some(joined)
}

/// 任务快照（`/tasks` 与 `/tasks/<id>`）。
///
/// `destination` 只在**单条**查询里返回：列表可能被浏览器扩展读到，本地路径
/// 不该进列表（`mdm_contract::RecentAnswer` 的同一条理由）。
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TaskView {
    pub id: String,
    pub name: String,
    pub url: String,
    pub state: String,
    /// 队列名（调度用）。
    pub queue: String,
    /// 内容分类（`general` / `video` / …）。与 `queue` 是两件事：
    /// 队列决定「同时下几个」，分类决定「归到哪个目录/哪个侧栏分组」。
    pub category: String,
    pub priority: i32,
    pub downloaded: i64,
    pub total: i64,
    pub speed: i64,
    pub peers: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub destination: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
    // 以下字段来自 TaskRecord 的持久化字段，重启后仍在。全部 Option + default
    // 是为了向后兼容：老客户端不认识也不受影响，新客户端读旧快照得到 None。
    /// 协议 raw value（http / magnet / bt / …），来自 `TaskRecord.proto`。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub protocol: Option<String>,
    /// 来源标记（浏览器/CLI/手动），来自 `TaskRecord.origin`；不是下载 URL。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub origin: Option<String>,
    /// 单任务限速（字节/秒），来自 `TaskRecord.speedLimit`。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub speed_limit: Option<i64>,
    /// 用户备注，来自 `TaskRecord.note`。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
    /// 完成时间（ISO 8601，来自 `TaskRecord.completedAt`）。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub completed_at: Option<String>,
    /// 进入任务库的时间（ISO 8601，来自 `TaskRecord.createdAt`）。
    ///
    /// 第 2 轮之前创建时间只在内存里，重启后 `/recent` 的 `added` 会退化成 0；
    /// 现在它跟着记录落盘，重启后仍在。旧记录没有该字段，读到 `null`。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub added_at: Option<String>,
    /// 最近 30 条生命周期事件（newest-first），**只在单条详情 `/tasks/{id}` 填**。
    ///
    /// 列表 `/tasks` 刻意留空（None）：事件是每任务最多 30 条的数组，塞进列表
    /// 会让 payload 膨胀；且与 `destination` 一样，列表的契约保持精简。
    /// 形状对齐 macOS `ProductContract.Event`（at + text）。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub events: Option<Vec<EventView>>,
}

/// 单条事件的最小视图（macOS `ProductContract.Event`：at + text）。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EventView {
    pub at: String,
    pub text: String,
}

/// `/queues` 里的一行队列。
///
/// `startHour` / `endHour` 用 Swift 同款的 `-1` 哨兵表示「该队列没有时间段
/// 限制」。Rust 侧目前**没有**时间段调度（[`QueueSpec`] 里就没有这两个字段），
/// 所以这里永远回 `-1` —— 报 `-1` 是如实的「不限制」，报个编造的 `0`/`24`
/// 会让客户端以为窗口存在。
///
/// `active` 是 Rust 侧多出来的字段：`QueueSpec.active` 是真实状态（停用的队列
/// 不再启动新任务），Swift 那边停队是临时动作、没有这个开关。多一个字段不会
/// 让老客户端出错，少一个字段却会让「队列为什么不动」无从判断。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QueueView {
    pub name: String,
    pub max_concurrent: usize,
    pub sequential: bool,
    pub priority: i32,
    pub speed_limit: i64,
    pub start_hour: i32,
    pub end_hour: i32,
    pub active: bool,
}

impl QueueView {
    /// 由队列定义直接投影。`-1` 的时间段是「不限制」，见结构体文档。
    pub fn of(spec: &siphon_core::scheduler::QueueSpec) -> Self {
        Self {
            name: spec.name.clone(),
            max_concurrent: spec.max_concurrent,
            sequential: spec.sequential,
            priority: spec.priority,
            speed_limit: spec.speed_limit,
            start_hour: -1,
            end_hour: -1,
            active: spec.active,
        }
    }
}

/// 队列参数局部修改（`POST /queues` 的请求体，`name` 单独传）。
///
/// 定义在 `siphon-core`：调度与持久化用的是同一份语义，契约层只做转出，
/// 不再抄一份结构 —— 抄出来的那份迟早会和调度用的字段对不上。
pub type QueuePatch = siphon_core::scheduler::QueueSpecPatch;

/// `/config` 的当前值。
///
/// `speedLimit` 是**字符串**而不是数字，与 Swift 的 `speedLimitText` 同形：
/// 空串表示不限速，其余是字节/秒的十进制文本。客户端按字符串处理就不用猜
/// 「0 是不是代表不限速」—— 在 aria2 里 `0` 恰好就是「不限速」，而在这里
/// 空串才是。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfigView {
    pub download_directory: String,
    pub global_concurrent: usize,
    pub speed_limit: String,
    pub conflict_policy: String,
    /// 乌龟模式限速，文本语义同 `speedLimit`（空串 = 没开）。
    #[serde(default)]
    pub turtle_limit: String,
    /// 「只在用电脑时限速」：用户离开电脑时不限速。
    #[serde(default)]
    pub only_when_active: bool,
    /// 用户此刻是否在电脑前。它是限速折叠的输入，客户端据此判断
    /// 「我设了只在用电脑时限速，为什么现在全速跑」。
    #[serde(default)]
    pub user_active: bool,
    /// 此刻**实际生效**的全局限速（手动 + 乌龟 + 只在用电脑时折叠后的结果）。
    ///
    /// 与 `speedLimit` 分开是因为后者是「用户在输入框里写的那个数」：开乌龟
    /// 模式后两者会不同，混成一个字段会让用户以为自己在改乌龟的速率。
    #[serde(default)]
    pub effective_speed_limit: String,
    /// 「保存与分类」：新任务按分类落到子目录。
    #[serde(default)]
    pub auto_categorize: bool,
    /// 分类 key → 子目录名（**生效值**，空串 = 下载根目录）。
    ///
    /// 回的是整张表而不是「用户改过的差量」：设置页要把它直接填进输入框，
    /// 客户端也不必自己去猜某个分类的默认目录叫什么。
    #[serde(default)]
    pub category_folders: std::collections::BTreeMap<String, String>,
    /// IPFS / IPNS 网关（`ipfs://CID` 会被改写成 `<网关>/ipfs/CID`）。
    #[serde(default)]
    pub ipfs_gateway: String,
    /// S3 兼容存储的连接配置（**不含** Secret Key）。
    #[serde(default)]
    pub s3: S3View,
    /// 代理配置（**不含**密码）。
    #[serde(default)]
    pub proxy: ProxyView,
    /// 站点规则：按主机补 Referer / User-Agent / 自定义头、改文件名。
    ///
    /// 回整表（空数组 = 没配过）；`extraHeaders` 等字段是普通请求头，不含凭据。
    #[serde(default)]
    pub site_rules: Vec<SiteRule>,
    /// HTTP Basic 站点登录清单（**不含**密码）。
    ///
    /// 回环控制面同时服务浏览器扩展，`GET /config` 不该把 Basic 密码带走；
    /// 用户名是账号名（与代理用户名一样），明文回显供设置页编辑。
    #[serde(default)]
    pub site_logins: Vec<SiteLoginView>,
    /// Cookie 罐当前缓存的主机数（只读）。
    ///
    /// 与 macOS `MDMOptionsView+Browser.swift` 的「已缓存 Cookie 主机：N」同源：
    /// 让用户看得见浏览器带的 Cookie 是否被复用；清空走 `POST /config` 的
    /// `clearCookies` 动作键。只是计数，不含 Cookie 值本身。
    #[serde(default)]
    pub cookie_hosts: usize,
    /// debrid 服务商 token 配置状态（只报「有没有」，不回显 token）。
    #[serde(default)]
    pub debrid_tokens: Vec<DebridTokenView>,
}

/// 全部 debrid 服务商的 `(id, 展示名, 注册页)`，UI 下拉与凭据校验共用一份名单。
pub const DEBRID_PROVIDERS: [(&str, &str, &str); 5] = [
    ("real-debrid", "Real-Debrid", "https://real-debrid.com"),
    ("alldebrid", "AllDebrid", "https://alldebrid.com"),
    ("premiumize", "Premiumize", "https://premiumize.me"),
    ("torbox", "TorBox", "https://torbox.app"),
    ("mega-debrid", "Mega-Debrid", "https://www.mega-debrid.eu"),
];

/// `/config` 里的一条 debrid token 状态（不含 token 本身）。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct DebridTokenView {
    /// 服务商 id（`real-debrid` / `alldebrid` / `premiumize` / `torbox` / `mega-debrid`）。
    pub provider_id: String,
    /// token 是否已保存（token 本身永不回显）。
    pub secret_set: bool,
}

/// `/config` 里的一条站点登录（不含密码）。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct SiteLoginView {
    pub host: String,
    pub username: String,
    /// 密码是否已保存（密码本身永不回显）。
    pub secret_set: bool,
}

/// `/config` 里的 S3 段。
///
/// Secret Key 只在写入方向出现（`POST /config` 的 `s3.secretKey`），读出方向永远
/// 只有 `secretSet` —— 回环控制面同时服务浏览器扩展与自动化脚本，一条 `GET /config`
/// 不该能把长期密钥带走。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct S3View {
    /// 主机，可带 `:port`，不含 scheme。
    pub endpoint: String,
    pub region: String,
    pub access_key: String,
    pub use_https: bool,
    /// Secret Key 是否已保存。
    pub secret_set: bool,
}

impl Default for S3View {
    fn default() -> Self {
        // 与后端的默认一致：新装是 https。客户端拿 `Default::default()` 拼请求时
        // 不该把「没写 useHttps」解释成「改成明文 http」。
        Self {
            endpoint: String::new(),
            region: String::new(),
            access_key: String::new(),
            use_https: true,
            secret_set: false,
        }
    }
}

/// `/config` 里的代理段。
///
/// `mode`：`off`（直连）/ `manual`（用手动代理）/ `system`（读系统代理设置）。
/// `system` 模式下 `host`/`port` 只是上一份手动配置的残留，客户端不该拿它判断
/// 「现在走哪个代理」—— 那要看 `/rules` 的 `proxy` 段。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProxyView {
    /// `off` / `manual` / `system`
    pub mode: String,
    /// `http` / `socks5`
    pub kind: String,
    pub host: String,
    pub port: u16,
    pub username: String,
    /// 额外旁路（叠加在内置的 `NO_PROXY` 之上）。
    pub no_proxy: String,
    /// 代理密码是否已保存（不回显密码本身）。
    pub secret_set: bool,
    /// 系统只配置了 PAC 脚本：本实现不求值 JS，代理由此不生效。
    pub pac_unevaluated: bool,
}

impl Default for ProxyView {
    fn default() -> Self {
        Self {
            mode: "off".into(),
            kind: "http".into(),
            host: String::new(),
            port: 0,
            username: String::new(),
            no_proxy: String::new(),
            secret_set: false,
            pac_unevaluated: false,
        }
    }
}

/// `/torrents` 的一行。字段与 Swift `handleAsync` 里的列表项一致。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TorrentView {
    pub id: String,
    pub name: String,
    pub state: String,
    pub downloaded: i64,
    pub total: i64,
    pub speed: i64,
    pub peers: i64,
}

/// 种子内的一个文件。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TorrentFileView {
    pub index: usize,
    pub path: String,
    pub length: i64,
    pub completed: i64,
    pub selected: bool,
    pub priority: i32,
}

/// 种子的一个对端（连接 tab 的一行）。
///
/// `address` 同时充当稳定 id：librqbit 不给对端 peer_id，编一个哈希当 id 只会
/// 让两次快照之间对不上。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TorrentPeerView {
    pub address: String,
    /// 对端客户端名；引擎不知道时为空串（不显示成 `unknown`）。
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub client: String,
    pub downloaded: i64,
    pub uploaded: i64,
    /// 引擎的内部连接状态（`live` / `queued` / `dead`）。
    pub state: String,
}

/// 种子声明的一个 tracker。
///
/// `status` 固定为 `unknown`：librqbit 不公开 announce 结果，这里如实留空，
/// 不把「有 URL」当成「工作中」。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TorrentTrackerView {
    pub url: String,
    pub status: String,
}

/// `/torrents/<id>` 的详细快照。
///
/// `live` 是 Rust 侧多出来的字段：BT 会话不过夜，重启后任务只剩 `tasks.json`
/// 里的那一行，拿不到文件列表与 peer 数。此时 `live:false` + 空的 `files`
/// 是**如实**的答复；编一份假的文件清单会让「为什么改不了文件选择」无处追。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TorrentDetail {
    pub id: String,
    pub name: String,
    pub info_hash: String,
    pub total_size: i64,
    pub downloaded: i64,
    pub uploaded: i64,
    pub download_speed: i64,
    pub upload_speed: i64,
    pub seeders: i64,
    pub leechers: i64,
    pub share_ratio: f64,
    pub is_sequential: bool,
    pub files: Vec<TorrentFileView>,
    /// 已连接或曾连接的对端。空数组的两种含义由 `live` 区分：`live:true` 是
    /// 真的没连上人，`live:false` 是拿不到快照——客户端不能把后者画成「0 个连接」。
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub peers: Vec<TorrentPeerView>,
    /// 种子声明的 tracker。librqbit 只给 URL，不给 announce 状态与健康度。
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub trackers: Vec<TorrentTrackerView>,
    pub live: bool,
    /// 必须告诉客户端的已知限制（如实说明，不是错误）。
    ///
    /// 空数组不进应答：没有要说明的事就别让客户端多一条分支。
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub notes: Vec<String>,
}

/// `/video/info` 的一条媒体变体。
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MediaView {
    pub url: String,
    pub title: String,
    pub ext: String,
    pub page_url: String,
    pub selector: String,
}

/// `/config` 一次写入的结果。
///
/// `notes` 是「你要求的这一项没照做，原因如下」的通道。比如冲突策略在 Rust
/// 侧还没实现，用户 `config-set --conflict-policy skip` 时不能悄悄当没发生：
/// 应答里 `config.conflictPolicy` 会仍是 `rename`（真实现状），`notes` 说明
/// 为什么。空 `notes` 表示**全部照做**。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ConfigOutcome {
    pub config: ConfigView,
    pub notes: Vec<String>,
}

impl ConfigOutcome {
    pub fn only(config: ConfigView) -> Self {
        Self {
            config,
            notes: Vec::new(),
        }
    }
}

/// `/act` 的结果。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ActOutcome {
    pub done: bool,
    pub why: Option<String>,
    /// 「这个服务端**永远**做不到」—— 与「这次被拒绝」区分开。
    ///
    /// 两者在应答里的 `code` 不同（`unsupported` / `conflict`）：前者说明
    /// 换参数也没用，该换工具；后者说明换个时机或换个值也许能过。混成一个
    /// 字符串的话，CLI 只能打印 `failed`，用户无从判断。
    pub never: bool,
}

impl ActOutcome {
    pub fn done() -> Self {
        Self {
            done: true,
            why: None,
            never: false,
        }
    }

    pub fn unsupported() -> Self {
        Self {
            done: false,
            why: Some("unsupported".to_string()),
            never: true,
        }
    }

    /// 永远做不到，但把**为什么**写清楚（`unsupported` 三个字太笼统）。
    pub fn never(why: impl Into<String>) -> Self {
        Self {
            done: false,
            why: Some(why.into()),
            never: true,
        }
    }

    pub fn failed(why: impl Into<String>) -> Self {
        Self {
            done: false,
            why: Some(why.into()),
            never: false,
        }
    }
}

/// 控制面的后端：实现方是 `siphon-runtime` 的 `DownloadManager`。
/// `POST /queues` 的结果：全局并发 + 整表最新状态。
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct QueueOutcome {
    pub global_concurrent: usize,
    pub queues: Vec<QueueView>,
    /// 没照做的部分（例如落盘失败），客户端要把它显示出来。
    pub notes: Vec<String>,
}

impl QueueOutcome {
    pub fn only(global_concurrent: usize, queues: Vec<QueueView>) -> Self {
        Self {
            global_concurrent,
            queues,
            notes: Vec::new(),
        }
    }
}

/// 控制面后端：HTTP 路由只做解析与序列化，状态全在实现方。
pub trait ControlBackend: Send + Sync {
    /// `/ping` 应答里的应用名。
    fn app_label(&self) -> String;

    /// 最近任务（新→旧），**不含本地路径**。
    fn recent(&self, limit: usize) -> Vec<DownloadInfo>;

    /// 任务列表。
    fn tasks(&self) -> Vec<TaskView>;

    /// 单条任务（含 `destination`）。
    fn task(&self, id: &str) -> Option<TaskView> {
        let _ = id;
        None
    }

    /// 执行 `/act`。
    fn act(&self, act: &str, ids: &[String]) -> ActOutcome;

    /// `/add` 与 `/browser/add`：**同步返回真实结果**。
    ///
    /// 浏览器看到 `ok:true` 才会取消自己的下载，所以这里不能「先答应后做」。
    fn add(&self, request: &AddRequest) -> AddAnswer;

    /// `/browser/video`：用 yt-dlp 解析页面再入队。
    fn video(&self, request: &AddRequest) -> AddAnswer {
        let _ = request;
        AddAnswer::failed("no-ytdlp")
    }

    /// `/rules` 的应答体（能力位、站点规则、浏览器采集开关）。
    fn rules(&self) -> Value {
        json!({})
    }

    /// 带 `hello` 体的 `/rules`：实现方据此记录是哪个浏览器、哪个版本连上来。
    ///
    /// 默认忽略 `hello`，保持老后端的形状不变。
    fn rules_with(&self, hello: &Value) -> Value {
        let _ = hello;
        self.rules()
    }

    /// `/extension-seen`：记录一次扩展连接并回可读摘要。
    fn extension_seen(&self, body: &Value) -> String {
        let _ = body;
        "还没有扩展连接过（安装扩展后重新打开浏览器）".to_string()
    }

    /// 同端口的 aria2 JSON-RPC。`None` 表示该后端不提供兼容层（回 404）。
    fn aria2(&self, body: &[u8]) -> Option<Vec<u8>> {
        let _ = body;
        None
    }

    /// `/config` 的当前值。
    fn config(&self) -> ConfigView {
        ConfigView::default()
    }

    /// `/config` 的写入：返回**写入后**的完整值与没照做的项。
    ///
    /// `Err` 的文案会原样进 `error` 字段：配置项写不进去必须能被看见，
    /// 静默忽略等于让「我明明设了限速」变成一个查不出的幽灵。
    fn set_config(&self, patch: &Value) -> Result<ConfigOutcome, String> {
        let _ = patch;
        Err("该服务端不支持修改配置".to_string())
    }

    /// 清空按主机 Cookie 罐。默认不做（老后端没有 Cookie 罐）。
    ///
    /// 返回清空后的完整配置，供 UI 直接刷新「已缓存 Cookie 主机」计数，
    /// 不必再发一次 `GET /config`。
    fn clear_cookies(&self) -> Result<ConfigOutcome, String> {
        Err("该服务端不支持清空 Cookie 缓存".to_string())
    }

    /// `/queues`：全局并发上限 + 队列表。
    fn queues(&self) -> (usize, Vec<QueueView>) {
        (1, Vec::new())
    }

    /// `POST /queues`：改一个队列的并发/优先级/串行/限速/启用。
    ///
    /// 返回**整表**的最新状态：客户端不必再发一次 `GET /queues`，也避免
    /// 「我改的是第 2 个队列，但列表顺序变了」的对不上。
    fn update_queue(&self, name: &str, patch: &QueuePatch) -> Result<QueueOutcome, String> {
        let _ = (name, patch);
        Err("该服务端不支持修改队列".to_string())
    }

    /// `/queue`：启动/停止某个队列（`name` 为空时对全部队列生效）。
    fn queue_action(&self, action: &str, name: Option<&str>) -> ActOutcome {
        let _ = (action, name);
        ActOutcome::unsupported()
    }

    /// `/priority`：改任务调度优先级。
    fn set_priority(&self, id: &str, priority: i32) -> ActOutcome {
        let _ = (id, priority);
        ActOutcome::unsupported()
    }

    /// BT 任务列表。
    fn torrents(&self) -> Vec<TorrentView> {
        Vec::new()
    }

    /// 单个种子的详细快照；不是 BT 任务或不存在时回 `None`。
    fn torrent(&self, id: &str) -> Option<TorrentDetail> {
        let _ = id;
        None
    }

    /// 改种子内选中的文件（`indexes` 是从 1 开始的文件序号）。
    fn torrent_select(&self, id: &str, indexes: &[usize]) -> ActOutcome {
        let _ = (id, indexes);
        ActOutcome::unsupported()
    }

    /// 改名种子内的某个文件。
    fn torrent_rename(&self, id: &str, index: usize, new_path: &str) -> ActOutcome {
        let _ = (id, index, new_path);
        ActOutcome::unsupported()
    }

    /// 强制重校验。
    fn torrent_recheck(&self, id: &str) -> ActOutcome {
        let _ = id;
        ActOutcome::unsupported()
    }

    /// `/video/info`：解析页面上的媒体变体。
    ///
    /// 默认实现**必须**报错而不是回空列表：空列表会让浮钮显示「没有可下载的
    /// 视频」，掩盖「这台机器上根本没有 yt-dlp」这一真实原因。
    fn video_info(&self, url: &str, quality: Option<&str>) -> Result<Vec<MediaView>, String> {
        let _ = (url, quality);
        Err("该服务端没有视频解析能力（需要 yt-dlp）".to_string())
    }
}

/// 一次路由的结果。
#[derive(Debug, Clone)]
pub struct Reply {
    pub status: u16,
    pub body: Value,
}

impl Reply {
    fn ok(body: Value) -> Self {
        Self { status: 200, body }
    }

    fn fail(status: u16, code: &str, message: &str) -> Self {
        Self {
            status,
            body: json!({"ok": false, "code": code, "error": message}),
        }
    }

    /// 编码成 JSON 字节。
    pub fn encode(&self) -> Vec<u8> {
        self.body.to_string().into_bytes()
    }
}

/// 路径 → 动作。
///
/// `/ping` 是唯一无鉴权路径（见契约 §3），鉴权在 socket 层处理。
pub fn dispatch(method: &str, path: &str, body: &[u8], backend: &dyn ControlBackend) -> Reply {
    let method = method.to_ascii_uppercase();
    let path = path.split('?').next().unwrap_or(path);
    let json_body = || serde_json::from_slice::<Value>(body).ok();
    match (method.as_str(), path) {
        ("GET", "/ping") => Reply::ok(json!({"ok": true, "app": backend.app_label()})),
        ("GET", "/recent") => {
            let recent = backend.recent(60);
            Reply::ok(json!({"ok": true, "recent": recent}))
        }
        ("GET", "/rules") | ("POST", "/rules") => {
            let hello = json_body().unwrap_or_else(|| json!({}));
            let mut answer = backend.rules_with(&hello);
            if let Some(object) = answer.as_object_mut() {
                object.insert("ok".into(), json!(true));
                Reply::ok(answer)
            } else {
                Reply::ok(json!({"ok": true}))
            }
        }
        ("POST", "/extension-seen") => {
            let body = json_body().unwrap_or_else(|| json!({}));
            Reply::ok(json!({"ok": true, "seen": backend.extension_seen(&body)}))
        }
        ("GET", "/openapi.json") => Reply::ok(crate::openapi::document()),
        ("POST", "/act") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let act = body
                .get("act")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            if !KNOWN_ACTS.contains(&act.as_str()) {
                return Reply::ok(json!({
                    "ok": true,
                    "act": {"done": false, "why": "unsupported"}
                }));
            }
            let ids = body
                .get("id")
                .and_then(Value::as_str)
                .map(|id| vec![id.to_string()])
                .unwrap_or_default();
            let outcome = backend.act(&act, &ids);
            let mut act_json = json!({"done": outcome.done});
            if let Some(why) = outcome.why {
                act_json["why"] = json!(why);
            }
            Reply::ok(json!({"ok": true, "act": act_json}))
        }
        ("POST", "/add") | ("POST", "/browser/add") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(request) = AddRequest::parse(&body) else {
                return Reply::fail(200, "invalid_params", "missing url");
            };
            let answer = backend.add(&request);
            Reply::ok(serde_json::to_value(answer).unwrap_or_else(|_| json!({"ok": false})))
        }
        ("POST", "/browser/video") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(request) = AddRequest::parse(&body) else {
                return Reply::fail(200, "invalid_params", "missing url");
            };
            let answer = backend.video(&request);
            Reply::ok(serde_json::to_value(answer).unwrap_or_else(|_| json!({"ok": false})))
        }
        ("GET", "/tasks") => {
            // 整体序列化 TaskView，而不是逐字段 json!：后者曾让 TaskView 新增的
            // protocol/origin/speedLimit/note/completedAt 五个字段只出现在单条
            // 查询里，列表却漏掉——离线单测全绿，真机才暴露。
            // 本地落点在**出口处**剥离：不依赖上游 ControlBackend 实现是否
            // 自觉置 None（测试桩就可能不遵守），安全约束必须在出口兜底。
            let tasks: Vec<Value> = backend
                .tasks()
                .into_iter()
                .map(|task| {
                    let mut value = serde_json::to_value(task).unwrap_or_else(|_| json!({}));
                    if let Some(object) = value.as_object_mut() {
                        object.remove("destination");
                    }
                    value
                })
                .collect();
            Reply::ok(json!({"ok": true, "tasks": tasks}))
        }
        ("GET", p) if p.starts_with("/tasks/") => {
            let id = &p["/tasks/".len()..];
            match backend.task(id) {
                Some(task) => Reply::ok(json!({"ok": true, "task": task})),
                None => Reply::fail(404, "not_found", "task not found"),
            }
        }
        ("POST", "/pause") | ("POST", "/resume") | ("POST", "/remove") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(id) = body
                .get("id")
                .and_then(Value::as_str)
                .filter(|id| !id.is_empty())
            else {
                return Reply::fail(200, "invalid_params", "missing id");
            };
            let act = &path[1..];
            let outcome = backend.act(act, &[id.to_string()]);
            if outcome.done {
                Reply::ok(json!({"ok": true}))
            } else {
                let why = outcome.why.unwrap_or_else(|| "failed".into());
                Reply::fail(404, "not_found", &why)
            }
        }
        ("POST", "/pause-all") | ("POST", "/resume-all") => {
            let act = if path == "/pause-all" {
                "pause"
            } else {
                "resume"
            };
            let ids: Vec<String> = backend
                .tasks()
                .into_iter()
                .filter(|task| {
                    if act == "pause" {
                        matches!(task.state.as_str(), "active" | "pending")
                    } else {
                        task.state == "paused"
                    }
                })
                .map(|task| task.id)
                .collect();
            backend.act(act, &ids);
            Reply::ok(json!({"ok": true, "count": ids.len()}))
        }
        ("POST", "/remove-completed") => {
            let ids: Vec<String> = backend
                .tasks()
                .into_iter()
                .filter(|task| task.state == "completed")
                .map(|task| task.id)
                .collect();
            backend.act("remove", &ids);
            Reply::ok(json!({"ok": true, "count": ids.len()}))
        }
        ("GET", "/schema") => Reply::ok(json!({
            "ok": true,
            "schema": crate::schema::document(),
            "version": crate::schema::VERSION,
        })),
        ("GET", "/config") => Reply::ok(json!({"ok": true, "config": backend.config()})),
        ("POST", "/config") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            match backend.set_config(&body) {
                Ok(outcome) => {
                    let mut answer = json!({"ok": true, "config": outcome.config});
                    // 空 notes 不进应答：多一个空数组只会让客户端多一条分支。
                    if !outcome.notes.is_empty() {
                        answer["notes"] = json!(outcome.notes);
                    }
                    Reply::ok(answer)
                }
                Err(why) => Reply::fail(200, "invalid_params", &why),
            }
        }
        ("GET", "/queues") => {
            let (global, queues) = backend.queues();
            Reply::ok(json!({
                "ok": true,
                "globalConcurrent": global,
                "queues": queues,
            }))
        }
        ("POST", "/queues") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(name) = body
                .get("name")
                .and_then(Value::as_str)
                .map(str::trim)
                .filter(|name| !name.is_empty())
            else {
                return Reply::fail(200, "invalid_params", "missing queue name");
            };
            // 只把请求体里出现的字段放进 patch：缺省项保持后端当前值，
            // 不能让客户端「只想改并发」却把优先级重置成 0。
            let mut patch = QueuePatch::default();
            if let Some(value) = body.get("maxConcurrent") {
                let Some(n) = value.as_u64() else {
                    return Reply::fail(200, "invalid_params", "maxConcurrent 必须是正整数");
                };
                patch.max_concurrent = Some(n as usize);
            }
            if let Some(value) = body.get("priority") {
                let Some(priority) = value.as_i64().and_then(|v| i32::try_from(v).ok()) else {
                    return Reply::fail(200, "invalid_params", "priority out of range");
                };
                patch.priority = Some(priority);
            }
            if let Some(value) = body.get("sequential") {
                let Some(flag) = value.as_bool() else {
                    return Reply::fail(200, "invalid_params", "sequential 必须是布尔值");
                };
                patch.sequential = Some(flag);
            }
            if let Some(value) = body.get("active") {
                let Some(flag) = value.as_bool() else {
                    return Reply::fail(200, "invalid_params", "active 必须是布尔值");
                };
                patch.active = Some(flag);
            }
            if let Some(value) = body.get("speedLimit") {
                let Some(limit) = value.as_i64() else {
                    return Reply::fail(200, "invalid_params", "speedLimit 必须是整数");
                };
                patch.speed_limit = Some(limit);
            }
            if patch.is_empty() {
                return Reply::fail(200, "invalid_params", "nothing to update");
            }
            match backend.update_queue(name, &patch) {
                Ok(outcome) => {
                    let mut answer = json!({
                        "ok": true,
                        "globalConcurrent": outcome.global_concurrent,
                        "queues": outcome.queues,
                    });
                    if !outcome.notes.is_empty() {
                        answer["notes"] = json!(outcome.notes);
                    }
                    Reply::ok(answer)
                }
                Err(why) => Reply::fail(200, "invalid_params", &why),
            }
        }
        ("POST", "/queue") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let action = body
                .get("action")
                .and_then(Value::as_str)
                .unwrap_or_default();
            if action != "start_queue" && action != "stop_queue" {
                return Reply::fail(200, "invalid_params", "unknown queue action");
            }
            let name = body
                .get("name")
                .and_then(Value::as_str)
                .filter(|n| !n.is_empty());
            outcome_reply(backend.queue_action(action, name))
        }
        ("POST", "/priority") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(id) = body
                .get("id")
                .and_then(Value::as_str)
                .filter(|id| !id.is_empty())
            else {
                return Reply::fail(200, "invalid_params", "missing id or priority");
            };
            let Some(priority) = body.get("priority").and_then(Value::as_i64) else {
                return Reply::fail(200, "invalid_params", "missing id or priority");
            };
            // 优先级是 i32（`TaskRecord.priority`）；越界的值直接拒绝，
            // 不要静默截断成一个用户没设过的数。
            let Ok(priority) = i32::try_from(priority) else {
                return Reply::fail(200, "invalid_params", "priority out of range");
            };
            outcome_reply(backend.set_priority(id, priority))
        }
        ("GET", "/torrents") => Reply::ok(json!({
            "ok": true,
            "torrents": backend.torrents(),
        })),
        ("GET", p) if p.starts_with("/torrents/") => {
            let id = &p["/torrents/".len()..];
            match backend.torrent(id) {
                Some(detail) => Reply::ok(json!({"ok": true, "torrent": detail})),
                None => Reply::fail(404, "not_found", "torrent not found"),
            }
        }
        ("POST", "/torrent/select") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let id = body
                .get("id")
                .and_then(Value::as_str)
                .filter(|id| !id.is_empty());
            // 文件序号从 1 开始（librqbit 与 Swift 都这样），0 是无效值。
            let indexes: Vec<usize> = body
                .get("indexes")
                .and_then(Value::as_array)
                .map(|rows| {
                    rows.iter()
                        .filter_map(Value::as_u64)
                        // 文件序号从 1 开始（librqbit 与 Swift 都这样），0 是无效值。
                        .filter(|n| *n >= 1)
                        .filter_map(|n| usize::try_from(n).ok())
                        .collect()
                })
                .unwrap_or_default();
            let Some(id) = id.filter(|_| !indexes.is_empty()) else {
                return Reply::fail(200, "invalid_params", "missing id or indexes");
            };
            outcome_reply(backend.torrent_select(id, &indexes))
        }
        ("POST", "/torrent/rename") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let id = body.get("id").and_then(Value::as_str);
            let index = body.get("index").and_then(Value::as_u64);
            let new_path = body
                .get("newPath")
                .and_then(Value::as_str)
                .filter(|p| !p.is_empty());
            let (Some(id), Some(index), Some(new_path)) = (id, index, new_path) else {
                return Reply::fail(200, "invalid_params", "missing id, index or newPath");
            };
            let Ok(index) = usize::try_from(index) else {
                return Reply::fail(200, "invalid_params", "index out of range");
            };
            outcome_reply(backend.torrent_rename(id, index, new_path))
        }
        ("POST", "/torrent/recheck") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(id) = body
                .get("id")
                .and_then(Value::as_str)
                .filter(|id| !id.is_empty())
            else {
                return Reply::fail(200, "invalid_params", "missing id");
            };
            outcome_reply(backend.torrent_recheck(id))
        }
        ("POST", "/video/info") => {
            let Some(body) = json_body() else {
                return Reply::fail(200, "invalid_params", "malformed json");
            };
            let Some(url) = body
                .get("url")
                .and_then(Value::as_str)
                .filter(|url| !url.is_empty())
            else {
                return Reply::fail(200, "invalid_params", "missing url");
            };
            let quality = body.get("quality").and_then(Value::as_str);
            match backend.video_info(url, quality) {
                Ok(media) => Reply::ok(json!({"ok": true, "media": media})),
                Err(why) => Reply::fail(200, "upstream_failure", &why),
            }
        }
        _ => Reply::fail(404, "not_found", "not found"),
    }
}

/// 把 [`ActOutcome`] 变成应答。
///
/// 与 `/act` 不同：这些路径是**幂等命令**，「做不到」就是失败，不能回
/// `ok:true`。`code` 让客户端能区分两种失败 —— `unsupported` 是「这个服务端
/// 永远做不到」，`conflict` 是「换个参数或换个时机也许能过」。混成一个
/// 字符串的话，`siphon torrent-rename` 只会说「failed」，用户无从判断该
/// 换工具还是换参数。
fn outcome_reply(outcome: ActOutcome) -> Reply {
    if outcome.done {
        return Reply::ok(json!({"ok": true}));
    }
    let why = outcome.why.unwrap_or_else(|| "failed".into());
    let code = if outcome.never {
        "unsupported"
    } else {
        "conflict"
    };
    Reply::fail(200, code, &why)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    #[test]
    fn site_login_view_never_serializes_a_password() {
        let view = SiteLoginView {
            host: "example.com".into(),
            username: "alice".into(),
            secret_set: true,
        };
        let value = serde_json::to_value(&view).expect("serialize");
        let object = value.as_object().expect("object");
        assert!(!object.contains_key("password"), "密码字段不得进入应答");
        assert!(!object.contains_key("secretKey"));
        assert_eq!(object["host"], json!("example.com"));
        assert_eq!(object["username"], json!("alice"));
        assert_eq!(object["secretSet"], json!(true));
    }

    struct Fake {
        adds: Mutex<Vec<AddRequest>>,
        acts: Mutex<Vec<(String, Vec<String>)>>,
        tasks: Vec<TaskView>,
    }

    impl Fake {
        fn new() -> Self {
            Self {
                adds: Mutex::new(Vec::new()),
                acts: Mutex::new(Vec::new()),
                tasks: vec![
                    TaskView {
                        id: "a".into(),
                        name: "a.zip".into(),
                        url: "https://x/a.zip".into(),
                        state: "active".into(),
                        queue: "main".into(),
                        downloaded: 10,
                        total: 100,
                        destination: Some("/tmp/a.zip".into()),
                        protocol: Some("http".into()),
                        origin: Some("browser".into()),
                        speed_limit: Some(2048),
                        note: Some("一个备注".into()),
                        completed_at: Some("2026-12-13T09:00:00Z".into()),
                        ..Default::default()
                    },
                    TaskView {
                        id: "b".into(),
                        name: "b.zip".into(),
                        url: "https://x/b.zip".into(),
                        state: "completed".into(),
                        queue: "main".into(),
                        downloaded: 5,
                        total: 5,
                        ..Default::default()
                    },
                ],
            }
        }
    }

    impl ControlBackend for Fake {
        fn app_label(&self) -> String {
            "Siphon".into()
        }

        fn recent(&self, limit: usize) -> Vec<DownloadInfo> {
            let _ = limit;
            Vec::new()
        }

        fn tasks(&self) -> Vec<TaskView> {
            self.tasks.clone()
        }

        fn task(&self, id: &str) -> Option<TaskView> {
            self.tasks.iter().find(|t| t.id == id).cloned()
        }

        fn act(&self, act: &str, ids: &[String]) -> ActOutcome {
            self.acts
                .lock()
                .unwrap()
                .push((act.to_string(), ids.to_vec()));
            if act == "remove" && ids.is_empty() {
                return ActOutcome::done();
            }
            ActOutcome::done()
        }

        fn add(&self, request: &AddRequest) -> AddAnswer {
            self.adds.lock().unwrap().push(request.clone());
            AddAnswer::ok("new-id")
        }

        fn rules(&self) -> Value {
            json!({"videoIntent": true})
        }
    }

    fn body(value: Value) -> Vec<u8> {
        value.to_string().into_bytes()
    }

    #[test]
    fn ping_answers_without_any_payload() {
        let reply = dispatch("GET", "/ping", b"", &Fake::new());
        assert_eq!(reply.status, 200);
        assert_eq!(reply.body, json!({"ok": true, "app": "Siphon"}));
    }

    #[test]
    fn act_rejects_unknown_actions_without_an_http_error() {
        let fake = Fake::new();
        let reply = dispatch("POST", "/act", &body(json!({"act": "explode"})), &fake);
        assert_eq!(reply.status, 200);
        assert_eq!(reply.body["act"]["done"], json!(false));
        assert_eq!(reply.body["act"]["why"], json!("unsupported"));
        // 未知动作不该被转给后端。
        assert!(fake.acts.lock().unwrap().is_empty());
    }

    #[test]
    fn act_passes_the_single_id_through() {
        let fake = Fake::new();
        let reply = dispatch(
            "POST",
            "/act",
            &body(json!({"act": "pause", "id": "abc"})),
            &fake,
        );
        assert_eq!(reply.body["act"]["done"], json!(true));
        assert_eq!(
            fake.acts.lock().unwrap()[0],
            ("pause".to_string(), vec!["abc".to_string()])
        );
    }

    #[test]
    fn browser_add_parses_headers_and_reports_the_real_id() {
        let fake = Fake::new();
        let reply = dispatch(
            "POST",
            "/browser/add",
            &body(json!({
                "url": " https://x/f.zip ",
                "name": "f.zip",
                "headers": {"Cookie": "a=b", "Referer": "https://x/"},
                "checksum": "sha-256:abc"
            })),
            &fake,
        );
        assert_eq!(reply.body["ok"], json!(true));
        assert_eq!(reply.body["id"], json!("new-id"));
        let adds = fake.adds.lock().unwrap();
        assert_eq!(adds[0].url, "https://x/f.zip");
        assert_eq!(adds[0].name.as_deref(), Some("f.zip"));
        assert_eq!(adds[0].checksum.as_deref(), Some("sha-256:abc"));
        // 头键统一小写，与 core::options 的判定对齐。
        assert_eq!(
            adds[0].headers.get("cookie").map(String::as_str),
            Some("a=b")
        );
        assert!(!adds[0].video);
    }

    #[test]
    fn video_flag_is_detected_from_both_shapes() {
        let fake = Fake::new();
        dispatch(
            "POST",
            "/browser/video",
            &body(json!({"url": "https://x/v", "video": true})),
            &fake,
        );
        dispatch(
            "POST",
            "/browser/video",
            &body(json!({"url": "https://x/v", "type": "video"})),
            &fake,
        );
        assert!(fake.adds.lock().unwrap().is_empty());
        // `video` 路径走 backend.video，默认实现回 no-ytdlp。
        let reply = dispatch(
            "POST",
            "/browser/video",
            &body(json!({"url": "https://x/v"})),
            &fake,
        );
        assert_eq!(reply.body["ok"], json!(false));
        assert_eq!(reply.body["note"], json!("no-ytdlp"));
    }

    #[test]
    fn malformed_bodies_and_missing_urls_are_invalid_params() {
        let fake = Fake::new();
        let reply = dispatch("POST", "/add", b"{not json", &fake);
        assert_eq!(reply.status, 200);
        assert_eq!(reply.body["code"], json!("invalid_params"));

        let reply = dispatch("POST", "/add", &body(json!({"name": "x"})), &fake);
        assert_eq!(reply.body["code"], json!("invalid_params"));
        assert!(reply.body["error"].as_str().unwrap().contains("url"));
    }

    #[test]
    fn add_options_carry_category_queue_and_paused() {
        let body = json!({
            "url": "https://x/a.mp3",
            "category": "music",
            "queue": "main",
            "paused": true
        });
        let options = AddRequest::parse(&body).unwrap().options();
        assert_eq!(options.get("category").map(String::as_str), Some("music"));
        assert_eq!(options.get("queue").map(String::as_str), Some("main"));
        assert_eq!(options.get("paused").map(String::as_str), Some("1"));

        // 空白分类不写进选项：否则记录里会落一个空串，视图推导被它挡住。
        let blank = json!({"url": "https://x/a", "category": "   "});
        let options = AddRequest::parse(&blank).unwrap().options();
        assert!(!options.contains_key("category"));

        // `start_paused` 是界面旧字段名的兼容别名。
        let alias = json!({"url": "https://x/a", "start_paused": true});
        assert!(
            AddRequest::parse(&alias)
                .unwrap()
                .options()
                .contains_key("paused")
        );
    }

    #[test]
    fn task_list_hides_destinations_but_detail_shows_it() {
        let fake = Fake::new();
        let list = dispatch("GET", "/tasks", b"", &fake);
        let tasks = list.body["tasks"].as_array().unwrap();
        assert_eq!(tasks.len(), 2);
        assert!(tasks[0].get("destination").is_none());
        // 列表必须用整体序列化：新增字段若只在单条查询出现，这里会漏掉。
        assert_eq!(tasks[0]["protocol"], json!("http"));
        assert_eq!(tasks[0]["origin"], json!("browser"));
        assert_eq!(tasks[0]["speedLimit"], json!(2048));
        assert_eq!(tasks[0]["note"], json!("一个备注"));
        assert_eq!(tasks[0]["completedAt"], json!("2026-12-13T09:00:00Z"));

        let detail = dispatch("GET", "/tasks/a", b"", &fake);
        assert_eq!(detail.body["task"]["destination"], json!("/tmp/a.zip"));
        assert_eq!(detail.body["task"]["protocol"], json!("http"));

        let missing = dispatch("GET", "/tasks/zzz", b"", &fake);
        assert_eq!(missing.status, 404);
        assert_eq!(missing.body["code"], json!("not_found"));
    }

    #[test]
    fn bulk_endpoints_expand_to_one_act_per_matching_task() {
        let fake = Fake::new();
        let reply = dispatch("POST", "/pause-all", b"", &fake);
        assert_eq!(reply.body["count"], json!(1));
        let reply = dispatch("POST", "/remove-completed", b"", &fake);
        assert_eq!(reply.body["count"], json!(1));
        let acts = fake.acts.lock().unwrap();
        assert_eq!(acts[0].0, "pause");
        assert_eq!(acts[0].1, vec!["a".to_string()]);
        assert_eq!(acts[1].0, "remove");
        assert_eq!(acts[1].1, vec!["b".to_string()]);
    }

    #[test]
    fn query_strings_are_ignored_and_unknown_paths_are_404() {
        let fake = Fake::new();
        assert_eq!(dispatch("GET", "/ping?x=1", b"", &fake).status, 200);
        let reply = dispatch("GET", "/nope", b"", &fake);
        assert_eq!(reply.status, 404);
        assert_eq!(reply.body["code"], json!("not_found"));
    }

    /// 错误语义契约：任何失败应答都必须是 `{"ok":false,"code":…,"error":…}`，
    /// 且状态码由 `code` 决定 —— `not_found` 走 404，业务失败走 200（浏览器
    /// 扩展按 JSON 判错，不是按状态码）。
    ///
    /// 这条契约靠**表驱动**守住：以后新增路由时，只要它的失败分支没走
    /// `Reply::fail`，把用例加进来就会红。
    #[test]
    fn every_failure_uses_the_documented_error_shape() {
        let fake = Fake::new();
        let cases: Vec<(&str, &str, &[u8], u16, &str)> = vec![
            ("GET", "/nope", b"", 404, "not_found"),
            ("GET", "/tasks/zzz", b"", 404, "not_found"),
            ("GET", "/torrents/zzz", b"", 404, "not_found"),
            ("POST", "/add", b"{ not json", 200, "invalid_params"),
            ("POST", "/add", b"{}", 200, "invalid_params"),
            ("POST", "/browser/add", b"{}", 200, "invalid_params"),
            ("POST", "/browser/video", b"{}", 200, "invalid_params"),
            ("POST", "/pause", b"{", 200, "invalid_params"),
            ("POST", "/pause", b"{}", 200, "invalid_params"),
            ("POST", "/resume", b"{}", 200, "invalid_params"),
            ("POST", "/remove", b"{}", 200, "invalid_params"),
            ("POST", "/config", b"{", 200, "invalid_params"),
            ("POST", "/queue", b"{", 200, "invalid_params"),
            (
                "POST",
                "/queue",
                br#"{"action":"nope"}"#,
                200,
                "invalid_params",
            ),
            ("POST", "/priority", b"{", 200, "invalid_params"),
            ("POST", "/priority", b"{}", 200, "invalid_params"),
            (
                "POST",
                "/priority",
                br#"{"id":"a","priority":99999999999}"#,
                200,
                "invalid_params",
            ),
            ("POST", "/torrent/select", b"{", 200, "invalid_params"),
            ("POST", "/torrent/select", b"{}", 200, "invalid_params"),
            ("POST", "/torrent/rename", b"{}", 200, "invalid_params"),
            ("POST", "/torrent/recheck", b"{}", 200, "invalid_params"),
            ("POST", "/video/info", b"{}", 200, "invalid_params"),
        ];

        for (method, path, body, status, code) in cases {
            let reply = dispatch(method, path, body, &fake);
            assert_eq!(reply.status, status, "{method} {path}");
            let object = reply
                .body
                .as_object()
                .unwrap_or_else(|| panic!("{method} {path} 的失败应答必须是对象"));
            assert_eq!(object.get("ok"), Some(&json!(false)), "{method} {path}");
            assert_eq!(
                object.get("code").and_then(Value::as_str),
                Some(code),
                "{method} {path}"
            );
            let message = object.get("error").and_then(Value::as_str).unwrap_or("");
            assert!(
                !message.is_empty(),
                "{method} {path} 必须给出可读的错误说明"
            );
            // 失败应答里不得夹带业务负载：出错时还顺手回一份数据，客户端
            // 很容易把半截数据当成有效结果。
            for leaked in ["task", "tasks", "config", "torrent", "recent", "media"] {
                assert!(
                    !object.contains_key(leaked),
                    "{method} {path} 的失败应答夹带了 {leaked}"
                );
            }
        }
    }

    // ------------------------------------------------ 配置 / 队列 / 优先级

    /// 会真的记住配置与队列动作的后端。默认实现只回「不支持」，那是
    /// 另一个测试（`defaults_are_honest_about_what_they_cannot_do`）的事。
    struct Configured {
        config: Mutex<ConfigView>,
        queue_calls: Mutex<Vec<(String, Option<String>)>>,
        priorities: Mutex<Vec<(String, i32)>>,
        torrents: Vec<TorrentView>,
        selectable: Mutex<Vec<usize>>,
    }

    impl Configured {
        fn new() -> Self {
            Self {
                config: Mutex::new(ConfigView {
                    download_directory: "/tmp/dl".into(),
                    global_concurrent: 3,
                    speed_limit: String::new(),
                    conflict_policy: "rename".into(),
                    ..Default::default()
                }),
                queue_calls: Mutex::new(Vec::new()),
                priorities: Mutex::new(Vec::new()),
                torrents: vec![TorrentView {
                    id: "t1".into(),
                    name: "ubuntu.iso".into(),
                    state: "active".into(),
                    downloaded: 100,
                    total: 200,
                    ..Default::default()
                }],
                selectable: Mutex::new(vec![1, 2]),
            }
        }
    }

    impl ControlBackend for Configured {
        fn app_label(&self) -> String {
            "Siphon".into()
        }

        fn recent(&self, limit: usize) -> Vec<DownloadInfo> {
            let _ = limit;
            Vec::new()
        }

        fn tasks(&self) -> Vec<TaskView> {
            Vec::new()
        }

        fn act(&self, act: &str, ids: &[String]) -> ActOutcome {
            let _ = (act, ids);
            ActOutcome::done()
        }

        fn add(&self, request: &AddRequest) -> AddAnswer {
            let _ = request;
            AddAnswer::ok("id")
        }

        fn config(&self) -> ConfigView {
            self.config.lock().unwrap().clone()
        }

        fn set_config(&self, patch: &Value) -> Result<ConfigOutcome, String> {
            let mut config = self.config.lock().unwrap();
            if let Some(n) = patch.get("globalConcurrent").and_then(Value::as_u64) {
                config.global_concurrent = n as usize;
            }
            if let Some(limit) = patch.get("speedLimit").and_then(Value::as_str) {
                config.speed_limit = limit.to_string();
            }
            Ok(ConfigOutcome::only(config.clone()))
        }

        fn queues(&self) -> (usize, Vec<QueueView>) {
            (
                3,
                vec![QueueView {
                    name: "main".into(),
                    max_concurrent: 2,
                    active: true,
                    ..Default::default()
                }],
            )
        }

        fn queue_action(&self, action: &str, name: Option<&str>) -> ActOutcome {
            self.queue_calls
                .lock()
                .unwrap()
                .push((action.to_string(), name.map(str::to_string)));
            ActOutcome::done()
        }

        fn set_priority(&self, id: &str, priority: i32) -> ActOutcome {
            self.priorities
                .lock()
                .unwrap()
                .push((id.to_string(), priority));
            ActOutcome::done()
        }

        fn torrents(&self) -> Vec<TorrentView> {
            self.torrents.clone()
        }

        fn torrent(&self, id: &str) -> Option<TorrentDetail> {
            self.torrents
                .iter()
                .find(|t| t.id == id)
                .map(|t| TorrentDetail {
                    id: t.id.clone(),
                    name: t.name.clone(),
                    total_size: 200,
                    downloaded: 100,
                    live: true,
                    ..Default::default()
                })
        }

        fn torrent_select(&self, id: &str, indexes: &[usize]) -> ActOutcome {
            if id != "t1" {
                return ActOutcome::failed("torrent not found");
            }
            // 记录一下真实收到的序号，验证 0 已被过滤。
            let mut seen = self.selectable.lock().unwrap();
            seen.clear();
            seen.extend_from_slice(indexes);
            ActOutcome::done()
        }

        fn video_info(&self, url: &str, quality: Option<&str>) -> Result<Vec<MediaView>, String> {
            if url.contains("drm") {
                return Err("drm protected".into());
            }
            Ok(vec![MediaView {
                url: format!("{url}#{quality:?}"),
                title: "t".into(),
                ..Default::default()
            }])
        }
    }

    #[test]
    fn config_returns_what_the_backend_applied() {
        let fake = Configured::new();
        let reply = dispatch("GET", "/config", b"", &fake);
        assert_eq!(reply.body["config"]["globalConcurrent"], json!(3));
        assert_eq!(reply.body["config"]["downloadDirectory"], json!("/tmp/dl"));

        let reply = dispatch(
            "POST",
            "/config",
            &body(json!({"globalConcurrent": 7, "speedLimit": "1048576"})),
            &fake,
        );
        assert_eq!(reply.body["ok"], json!(true));
        assert_eq!(reply.body["config"]["globalConcurrent"], json!(7));
        assert_eq!(reply.body["config"]["speedLimit"], json!("1048576"));
    }

    #[test]
    fn config_write_failure_is_reported_not_swallowed() {
        // 默认实现拒绝写配置：`/config` 是读不了的，必须回 ok:false。
        let reply = dispatch(
            "POST",
            "/config",
            &body(json!({"globalConcurrent": 1})),
            &Fake::new(),
        );
        assert_eq!(reply.body["ok"], json!(false));
        assert_eq!(reply.body["code"], json!("invalid_params"));
    }

    #[test]
    fn queues_report_the_global_cap_next_to_the_list() {
        let reply = dispatch("GET", "/queues", b"", &Configured::new());
        assert_eq!(reply.body["globalConcurrent"], json!(3));
        assert_eq!(reply.body["queues"][0]["name"], json!("main"));
    }

    #[test]
    fn queue_endpoint_refuses_verbs_outside_the_two_it_knows() {
        let fake = Configured::new();
        let reply = dispatch(
            "POST",
            "/queue",
            &body(json!({"action": "delete_queue"})),
            &fake,
        );
        assert_eq!(reply.body["code"], json!("invalid_params"));
        assert!(fake.queue_calls.lock().unwrap().is_empty());

        let reply = dispatch(
            "POST",
            "/queue",
            &body(json!({"action": "stop_queue", "name": "main"})),
            &fake,
        );
        assert_eq!(reply.body["ok"], json!(true));
        assert_eq!(
            fake.queue_calls.lock().unwrap()[0],
            ("stop_queue".to_string(), Some("main".to_string()))
        );
    }

    #[test]
    fn priority_needs_an_in_range_integer() {
        let fake = Configured::new();
        let missing = dispatch("POST", "/priority", &body(json!({"id": "a"})), &fake);
        assert_eq!(missing.body["code"], json!("invalid_params"));

        let huge = dispatch(
            "POST",
            "/priority",
            &body(json!({"id": "a", "priority": 9_999_999_999_i64})),
            &fake,
        );
        assert_eq!(huge.body["code"], json!("invalid_params"));
        assert!(huge.body["error"].as_str().unwrap().contains("range"));
        assert!(fake.priorities.lock().unwrap().is_empty());

        let ok = dispatch(
            "POST",
            "/priority",
            &body(json!({"id": "a", "priority": -3})),
            &fake,
        );
        assert_eq!(ok.body["ok"], json!(true));
        assert_eq!(fake.priorities.lock().unwrap()[0], ("a".to_string(), -3));
    }

    // ------------------------------------------------------------ 种子

    #[test]
    fn torrent_routes_project_detail_and_404_the_unknown() {
        let fake = Configured::new();
        let list = dispatch("GET", "/torrents", b"", &fake);
        assert_eq!(list.body["torrents"][0]["name"], json!("ubuntu.iso"));

        let detail = dispatch("GET", "/torrents/t1", b"", &fake);
        assert_eq!(detail.body["torrent"]["live"], json!(true));

        let missing = dispatch("GET", "/torrents/zzz", b"", &fake);
        assert_eq!(missing.status, 404);
        assert_eq!(missing.body["code"], json!("not_found"));
    }

    #[test]
    fn torrent_select_drops_zero_indexes_and_requires_both_fields() {
        let fake = Configured::new();
        let reply = dispatch(
            "POST",
            "/torrent/select",
            &body(json!({"id": "t1", "indexes": [0, 2, 3]})),
            &fake,
        );
        assert_eq!(reply.body["ok"], json!(true));
        // 文件序号从 1 开始：0 必须被挡在路由层。
        assert_eq!(*fake.selectable.lock().unwrap(), vec![2, 3]);

        let empty = dispatch(
            "POST",
            "/torrent/select",
            &body(json!({"id": "t1", "indexes": []})),
            &fake,
        );
        assert_eq!(empty.body["code"], json!("invalid_params"));
    }

    #[test]
    fn torrent_rename_and_recheck_report_unsupported_with_a_code() {
        // 默认实现什么都没做 → 必须是 `unsupported` 而不是 ok。
        let fake = Fake::new();
        let rename = dispatch(
            "POST",
            "/torrent/rename",
            &body(json!({"id": "t1", "index": 1, "newPath": "a/b"})),
            &fake,
        );
        assert_eq!(rename.status, 200);
        assert_eq!(rename.body["ok"], json!(false));
        assert_eq!(rename.body["code"], json!("unsupported"));

        let recheck = dispatch(
            "POST",
            "/torrent/recheck",
            &body(json!({"id": "t1"})),
            &fake,
        );
        assert_eq!(recheck.body["code"], json!("unsupported"));
    }

    #[test]
    fn zero_outcomes_stay_unsupported_but_other_failures_are_conflicts() {
        assert_eq!(
            outcome_reply(ActOutcome::unsupported()).body["code"],
            json!("unsupported")
        );
        let conflict = outcome_reply(ActOutcome::failed("selection rejected"));
        assert_eq!(conflict.body["code"], json!("conflict"));
        assert_eq!(conflict.body["error"], json!("selection rejected"));
    }

    // --------------------------------------------------------- 视频解析

    #[test]
    fn video_info_failure_is_an_error_not_an_empty_list() {
        let reply = dispatch(
            "POST",
            "/video/info",
            &body(json!({"url": "https://x/drm", "quality": "720p"})),
            &Configured::new(),
        );
        assert_eq!(reply.body["ok"], json!(false));
        assert_eq!(reply.body["code"], json!("upstream_failure"));

        let ok = dispatch(
            "POST",
            "/video/info",
            &body(json!({"url": "https://x/v", "quality": "720p"})),
            &Configured::new(),
        );
        assert_eq!(ok.body["ok"], json!(true));
        assert_eq!(
            ok.body["media"][0]["url"],
            json!("https://x/v#Some(\"720p\")")
        );
    }

    #[test]
    fn default_backends_admit_they_cannot_resolve_videos() {
        // 没有 yt-dlp 的宿主必须说「没有解析能力」，而不是回空列表。
        let reply = dispatch(
            "POST",
            "/video/info",
            &body(json!({"url": "https://x/v"})),
            &Fake::new(),
        );
        assert_eq!(reply.body["ok"], json!(false));
        assert!(
            reply.body["error"].as_str().unwrap().contains("yt-dlp"),
            "{}",
            reply.body
        );
    }

    #[test]
    fn schema_is_served_with_its_version() {
        let reply = dispatch("GET", "/schema", b"", &Fake::new());
        assert_eq!(reply.body["ok"], json!(true));
        assert_eq!(reply.body["version"], json!(crate::schema::VERSION));
        assert!(reply.body["schema"]["definitions"]["add"].is_object());
    }

    #[test]
    fn post_queues_applies_only_the_fields_in_the_body() {
        struct Queuey;
        impl ControlBackend for Queuey {
            fn app_label(&self) -> String {
                "queuey".into()
            }
            fn recent(&self, _limit: usize) -> Vec<DownloadInfo> {
                Vec::new()
            }
            fn tasks(&self) -> Vec<TaskView> {
                Vec::new()
            }
            fn act(&self, _act: &str, _ids: &[String]) -> ActOutcome {
                ActOutcome::done()
            }
            fn add(&self, _request: &AddRequest) -> AddAnswer {
                AddAnswer::failed("nope")
            }
            fn update_queue(&self, name: &str, patch: &QueuePatch) -> Result<QueueOutcome, String> {
                if name != "main" {
                    return Err(format!("没有这个队列：{name}"));
                }
                Ok(QueueOutcome {
                    global_concurrent: 4,
                    queues: vec![QueueView {
                        name: name.to_string(),
                        // 没带 maxConcurrent 的 patch 不该改动并发（默认 1）。
                        max_concurrent: patch.max_concurrent.unwrap_or(1),
                        active: patch.active.unwrap_or(true),
                        ..QueueView::default()
                    }],
                    notes: Vec::new(),
                })
            }
        }

        let reply = dispatch(
            "POST",
            "/queues",
            br#"{"name":"main","maxConcurrent":3}"#,
            &Queuey,
        );
        assert_eq!(reply.body["ok"], json!(true));
        assert_eq!(reply.body["queues"][0]["maxConcurrent"], json!(3));
        assert_eq!(reply.body["queues"][0]["active"], json!(true));

        // 只改启用状态时不能把并发顺手写回旧值（这里是 1，说明确实没带）。
        let reply = dispatch(
            "POST",
            "/queues",
            br#"{"name":"main","active":false}"#,
            &Queuey,
        );
        assert_eq!(reply.body["queues"][0]["active"], json!(false));
        assert_eq!(reply.body["queues"][0]["maxConcurrent"], json!(1));

        // 空 patch / 缺名字 / 类型不对都要报错，而不是静默成功。
        let bad_bodies: [&[u8]; 4] = [
            br#"{"name":"main"}"#,
            br#"{}"#,
            br#"{"name":"main","maxConcurrent":-2}"#,
            br#"{"name":"main","active":"yes"}"#,
        ];
        for body in bad_bodies {
            let reply = dispatch("POST", "/queues", body, &Queuey);
            assert_eq!(
                reply.body["ok"],
                json!(false),
                "{:?}",
                std::str::from_utf8(body)
            );
        }

        // 后端自己不认识的队列名：把错误原样回给客户端。
        let reply = dispatch(
            "POST",
            "/queues",
            br#"{"name":"bt","active":true}"#,
            &Queuey,
        );
        assert_eq!(reply.body["ok"], json!(false));
        assert!(
            reply.body["error"]
                .as_str()
                .unwrap()
                .contains("没有这个队列"),
            "{:?}",
            reply.body
        );
    }

    #[test]
    fn torrent_detail_carries_peers_and_trackers_and_hides_them_when_empty() {
        let detail = TorrentDetail {
            id: "t".into(),
            name: "示例".into(),
            info_hash: "ab".repeat(20),
            peers: vec![TorrentPeerView {
                address: "1.2.3.4:6881".into(),
                client: String::new(),
                downloaded: 10,
                uploaded: 20,
                state: "live".into(),
            }],
            trackers: vec![TorrentTrackerView {
                url: "udp://tracker.example:80".into(),
                status: "unknown".into(),
            }],
            ..Default::default()
        };
        let value = serde_json::to_value(&detail).unwrap();
        assert_eq!(value["peers"][0]["address"], json!("1.2.3.4:6881"));
        // 客户端名未知时不写空串：客户端无需区分「空」与「没有」。
        assert!(value["peers"][0].get("client").is_none(), "{value}");
        assert_eq!(value["trackers"][0]["status"], json!("unknown"));
        let back: TorrentDetail = serde_json::from_value(value).unwrap();
        assert_eq!(back, detail);

        // 拿不到快照（`live:false`）时两个数组都不出现，避免客户端画成「0 个连接」。
        let offline = serde_json::to_value(TorrentDetail::default()).unwrap();
        assert!(offline.get("peers").is_none(), "{offline}");
        assert!(offline.get("trackers").is_none(), "{offline}");
    }
}
