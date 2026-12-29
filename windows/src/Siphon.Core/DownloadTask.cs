using System.Text.Json;

namespace Siphon.Core;

/// <summary>
/// 下载任务状态。持久化六态与 shared/contracts/state-machine.v1.md 对齐
/// （pending / active / paused / completed / error / removed），界面五态由
/// <see cref="LoopbackApiServer.StateText"/> 投影：removed 与 paused 同为 stopped。
/// </summary>
public enum DownloadState
{
    Queued,
    Downloading,
    Stopped,
    Complete,
    Error,
    Removed
}

/// <summary>
/// 一条下载任务。属性直接映射到 tasks.json 与本地 REST API，
/// 引擎只更新数值字段，调度与持久化由 <see cref="DownloadManager"/> 负责。
/// </summary>
public sealed class DownloadTask
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>界面显示名（默认取 URL 最后一段）。</summary>
    public string Name { get; set; } = "";

    /// <summary>原始 URL / magnet / torrent 文件路径。</summary>
    public string Source { get; set; } = "";

    /// <summary>
    /// B14：同一文件的备用镜像（多 CDN）。故障转移时按主机健康度排序后逐个尝试；
    /// 为空表示只有主地址，行为与旧版本一致。
    /// </summary>
    public List<string> Mirrors { get; set; } = new();

    /// <summary>最终落盘完整路径。</summary>
    public string Destination { get; set; } = "";

    /// <summary>协议标识：http / https / magnet / torrent / metalink。</summary>
    public string Protocol { get; set; } = "https";

    public DownloadState State { get; set; } = DownloadState.Queued;

    public long Downloaded { get; set; }

    public long Total { get; set; }

    /// <summary>做种上传字节数；非 BT 引擎为 null，避免伪造零值（task-record.v1.json）。</summary>
    public long? Uploaded { get; set; }

    /// <summary>用户提供的原始链接，在归一化之前保存（task-record.v1.json origin）。</summary>
    public string? Origin { get; set; }

    /// <summary>
    /// 保存时任务是否处于 active / pending（应用退出打断，而非用户主动暂停）。
    /// 驱动 TaskStore 崩溃恢复：true → 恢复入队，false → 保持停止。
    /// </summary>
    public bool WasActive { get; set; }

    /// <summary>由调度器定期采样得到的瞬时速度（字节/秒）。</summary>
    public double Speed { get; set; }

    /// <summary>基于 EWMA 平滑速度估算的剩余秒数；速度或总量未知时为 null。</summary>
    public double? EtaSeconds { get; set; }

    /// <summary>aria2 报告的连接数 / 做种数；原生引擎为 0。</summary>
    public int Peers { get; set; }

    /// <summary>A2：aria2 报告的做种数（numSeeders）；仅 BT 任务非零，对齐 MDM 种子数列。</summary>
    public int Seeders { get; set; }

    public string Queue { get; set; } = "Default";

    public int Priority { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    /// <summary>"algorithm:hex" 或裸十六进制（默认 SHA-256）。</summary>
    public string? Checksum { get; set; }

    public string? Note { get; set; }

    public string? Category { get; set; }

    /// <summary>浏览器扩展附加的 Cookie / Referer / User-Agent 等请求头。</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// K11：表单重放（POST）。浏览器扩展接管表单提交产生的下载时带上表单体，
    /// 原生 HTTP 引擎用 POST + application/x-www-form-urlencoded 重放请求取文件；
    /// 空 = 普通 GET。仅原生引擎支持（aria2/curl 不重放表单）。
    /// </summary>
    public string? PostData { get; set; }

    /// <summary>H19：最近一次有实际字节推进的时刻（运行期字段，不落盘）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset LastProgressAt { get; set; } = DateTimeOffset.Now;

    /// <summary>本地 .torrent 文件路径（添加种子时落盘，重启后 aria2 仍可读取）。</summary>
    public string? TorrentFile { get; set; }

    /// <summary>本地 .metalink 文件路径；必须走 aria2.addMetalink，而不是 addTorrent。</summary>
    public string? MetalinkFile { get; set; }

    /// <summary>当前使用的引擎名（native / aria2），仅用于展示与诊断。</summary>
    public string? Engine { get; set; }

    /// <summary>添加任务时生效的冲突策略：rename / overwrite / skip / ask。</summary>
    public string ConflictPolicy { get; set; } = "rename";

    /// <summary>运行期从全局配置解析出的限速（字节/秒，0 表示不限速），不写入 tasks.json。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long SpeedLimitBytes { get; set; }

    /// <summary>用户在添加时强制指定的引擎（native / aria2）；为空表示自动路由。</summary>
    public string? PreferredEngine { get; set; }

    /// <summary>aria2 GID；持久化后重启可尝试认领原下载。</summary>
    public string? EngineGid { get; set; }

    /// <summary>C10：已自动重试次数；手动继续会清零。</summary>
    public int RetryCount { get; set; }

    /// <summary>按任务代理：direct / system / auto_detect / http(s) URL / host:port。</summary>
    public string? Proxy { get; set; }

    /// <summary>
    /// G2/G4：视频扩展选项（画质/字幕/章节片段/直播），JSON 序列化的
    /// <see cref="YtDlpTaskOptions"/>；由 yt-dlp 引擎展开为命令行参数。
    /// </summary>
    public string? YtDlpOptions { get; set; }

    public bool IsComplete => State == DownloadState.Complete;

    public double ProgressPercent => Total > 0
        ? Math.Clamp(Downloaded * 100d / Total, 0, 100)
        : State == DownloadState.Complete ? 100 : 0;

    public DownloadTask Clone() => new()
    {
        Id = Id,
        Name = Name,
        Source = Source,
        Destination = Destination,
        Protocol = Protocol,
        State = State,
        Downloaded = Downloaded,
        Total = Total,
        Uploaded = Uploaded,
        Origin = Origin,
        WasActive = WasActive,
        Speed = Speed,
        Peers = Peers,
        Seeders = Seeders,
        Queue = Queue,
        Priority = Priority,
        Error = Error,
        CreatedAt = CreatedAt,
        CompletedAt = CompletedAt,
        LastAttemptAt = LastAttemptAt,
        Checksum = Checksum,
        Note = Note,
        Category = Category,
        Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase),
        TorrentFile = TorrentFile,
        MetalinkFile = MetalinkFile,
        Engine = Engine,
        ConflictPolicy = ConflictPolicy,
        PreferredEngine = PreferredEngine,
        EngineGid = EngineGid,
        RetryCount = RetryCount,
        Proxy = Proxy,
        YtDlpOptions = YtDlpOptions,
        Mirrors = new List<string>(Mirrors),
        PostData = PostData
    };
}

/// <summary>添加任务时的可选参数。</summary>
public sealed class AddOptions
{
    public string? Name { get; set; }
    public string? Directory { get; set; }
    public string? Category { get; set; }
    public string? Queue { get; set; }
    public bool Later { get; set; }
    public string? Checksum { get; set; }
    public string? Note { get; set; }
    public int Priority { get; set; }
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>按任务代理；为空表示继承全局代理。</summary>
    public string? Proxy { get; set; }

    /// <summary>B14：同一文件的备用镜像（多 CDN）；为空表示只有主地址。</summary>
    public List<string>? Mirrors { get; set; }

    /// <summary>强制指定引擎（native / aria2）；为空时按协议自动选择。</summary>
    public string? Engine { get; set; }

    /// <summary>G2/G4：视频扩展选项 JSON（yt-dlp 引擎消费）；为空表示默认参数。</summary>
    public string? YtDlpOptions { get; set; }

    /// <summary>K11：表单重放（POST）体；空 = GET。见 <see cref="DownloadTask.PostData"/>。</summary>
    public string? PostData { get; set; }

    /// <summary>G9：冲突裁决结果（overwrite / rename / skip）；空 = 使用全局冲突策略。</summary>
    public string? ConflictPolicy { get; set; }
}

/// <summary>全局配置，持久化到 %LOCALAPPDATA%\Siphon\config.json。</summary>
/// <summary>C3：单个队列的调度策略。</summary>
public sealed class QueuePolicy
{
    /// <summary>parallel（默认，受 GlobalConcurrent 约束）或 sequential。</summary>
    public string Mode { get; set; } = "parallel";

    /// <summary>该队列最大并发数；0 表示跟随全局。</summary>
    public int MaxConcurrent { get; set; }

    /// <summary>时段窗口开始 HH:mm；空表示不限制。</summary>
    public string WindowStart { get; set; } = "";

    /// <summary>时段窗口结束 HH:mm；可与开始时间跨午夜。</summary>
    public string WindowStop { get; set; } = "";

    /// <summary>是否处于窗口内（由调度器按本地时间计算并覆写）。</summary>
    public bool WindowActive { get; set; } = true;

    /// <summary>
    /// G06：该队列每小时新增字节上限，写法同全局配额（<c>1G</c> / <c>500M</c>）；空表示不限。
    /// 超限后只暂停本队列的活动任务，其他队列继续跑。
    /// </summary>
    public string HourlyQuota { get; set; } = "";
}

public sealed class SiphonConfig
{
    public int GlobalConcurrent { get; set; } = 4;
    public string SpeedLimit { get; set; } = "";
    public string DownloadDirectory { get; set; } = SiphonPaths.DefaultDownloadDirectory;
    public string ConflictPolicy { get; set; } = "rename";
    public bool QueueRunning { get; set; } = true;

    /// <summary>完成/失败的托盘气泡通知开关。</summary>
    public bool NotificationsEnabled { get; set; } = true;

    /// <summary>M3：全局热键开关（默认 Ctrl+Alt+S 唤起主窗口）。</summary>
    public bool GlobalHotkeyEnabled { get; set; } = true;

    /// <summary>M3：全局热键手势，形如 Ctrl+Alt+S / Win+Shift+D。</summary>
    public string GlobalHotkeyGesture { get; set; } = "Ctrl+Alt+S";

    /// <summary>C7：完成后按文件类型自动归档到下载目录下的分类子目录。</summary>
    public bool AutoCategorize { get; set; }

    /// <summary>C8：完成动作 none / openFile / openFolder / exit。</summary>
    public string CompletionAction { get; set; } = "none";

    /// <summary>C9：完成事件提示音。</summary>
    public bool CompletionSound { get; set; }

    /// <summary>
    /// E9：窗口材质。mica（默认）/ acrylic / glass（近似 Liquid Glass）/ solid。
    /// macOS 的 Liquid Glass 依赖系统合成器，Windows 无对应 API，glass 用
    /// 亚克力背景 + 高光叠层做最接近的近似。
    /// </summary>
    public string Material { get; set; } = "mica";

    /// <summary>左侧分类栏是否展开；折叠后只保留 48px 图标条。</summary>
    public bool NavPaneOpen { get; set; } = true;

    /// <summary>
    /// IPFS / IPNS 网关前缀；空表示用 IpfsResolver 的默认公共网关。
    /// 添加 ipfs:// / ipns:// 任务时重写为 &lt;网关&gt;/ipfs/&lt;CID&gt; 交给原生 HTTP 引擎（对齐 macOS）。
    /// </summary>
    public string IpfsGateway { get; set; } = "";

    /// <summary>右侧任务详情检查器是否展开；折叠后只保留 44px 竖条。</summary>
    public bool DetailPaneOpen { get; set; } = true;

    /// <summary>
    /// 主窗口上次的位置与尺寸（物理像素）；宽高 &lt;= 0 表示还没有保存过，
    /// 启动时用默认尺寸并居中。最大化时保存的是还原后的普通窗口矩形。
    /// </summary>
    public int MainWindowX { get; set; }

    public int MainWindowY { get; set; }

    public int MainWindowWidth { get; set; }

    public int MainWindowHeight { get; set; }

    /// <summary>主窗口上次是否处于最大化状态。</summary>
    public bool MainWindowMaximized { get; set; }

    /// <summary>A11 下载小窗：新任务出现时自动弹出（默认开，对齐 macOS popupOnDownload）。</summary>
    public bool MiniWindowOnDownload { get; set; } = true;

    /// <summary>小窗弹出时是否把主窗口带到前台（默认关，避免打断正在输入的浏览器）。</summary>
    public bool MiniWindowActivate { get; set; }

    /// <summary>小窗未固定时，全部任务进入终态后自动收起（默认开，对齐 macOS popupAutoHide）。</summary>
    public bool MiniWindowAutoHide { get; set; } = true;

    /// <summary>小窗是否被用户固定；固定后不自动收起。</summary>
    public bool MiniWindowPinned { get; set; }

    /// <summary>小窗上次的位置与尺寸（物理像素）；宽高为 0 表示贴着任务栏角落。</summary>
    public int MiniWindowX { get; set; }

    public int MiniWindowY { get; set; }

    public int MiniWindowWidth { get; set; }

    public int MiniWindowHeight { get; set; }

    /// <summary>C5：空闲限速开关。</summary>
    public bool IdleLimitEnabled { get; set; }

    /// <summary>C5：空闲时使用的限速文本（语法同 SpeedLimit）。</summary>
    public string IdleSpeedLimit { get; set; } = "256K";

    /// <summary>C5：无输入多少分钟后判定为空闲。</summary>
    public int IdleThresholdMinutes { get; set; } = 5;

    /// <summary>C6：每小时下载配额开关。</summary>
    public bool HourlyQuotaEnabled { get; set; }

    /// <summary>C6：每小时配额文本（语法同 SpeedLimit，但表示字节总量）。</summary>
    public string HourlyQuota { get; set; } = "2G";

    /// <summary>C10：调度器开关。</summary>
    public bool SchedulerEnabled { get; set; }

    /// <summary>C10：调度模式 daily / once / startup。</summary>
    public string SchedulerMode { get; set; } = "daily";

    /// <summary>C10：每日开始时间 HH:mm。</summary>
    public string SchedulerStartTime { get; set; } = "01:00";

    /// <summary>C10：每日停止时间 HH:mm；可与开始时间跨午夜。</summary>
    public string SchedulerStopTime { get; set; } = "07:00";

    /// <summary>C10：一次性开始时间（本地时间 yyyy-MM-dd HH:mm）。</summary>
    public string SchedulerOnceAt { get; set; } = "";

    /// <summary>C10：已经触发过的一次性时间；避免重启后重复启动队列。</summary>
    public string SchedulerOnceDone { get; set; } = "";

    /// <summary>C10：下载失败后自动重试（只对传输类错误生效）。</summary>
    public bool AutoRetryEnabled { get; set; } = true;

    /// <summary>C10：最大自动重试次数。</summary>
    public int AutoRetryMax { get; set; } = 3;

    /// <summary>C10：每次重试前的等待秒数。</summary>
    public int AutoRetryDelaySeconds { get; set; } = 15;

    /// <summary>aria2 最大尝试次数（0.6.0 与 macOS DownloadDefaults 对齐）。</summary>
    public int MaxTries { get; set; } = 5;

    /// <summary>aria2 重试等待秒数；原生引擎把它作为退避下限。</summary>
    public int RetryWaitSeconds { get; set; } = 5;

    /// <summary>启动时静默检查更新（无更新源时完全惰性）。</summary>
    public bool UpdateAutoCheckEnabled { get; set; } = true;

    /// <summary>上次启动检查的 UTC 时间；6 小时内不重复探测。</summary>
    public string UpdateLastCheckUtc { get; set; } = "";

    /// <summary>C12：完成/失败 Webhook 地址；空表示不启用。</summary>
    public string WebhookUrl { get; set; } = "";

    /// <summary>C12：Webhook HMAC-SHA256 密钥；为空则只发送签名头中的空签名。</summary>
    public string WebhookSecret { get; set; } = "";

    public bool WebhookOnComplete { get; set; } = true;

    public bool WebhookOnError { get; set; } = true;

    /// <summary>D12：Click'n'Load 2 本地接收开关（127.0.0.1:9666）。</summary>
    public bool ClickNLoadEnabled { get; set; } = true;

    /// <summary>D12：Click'n'Load 解密口令；首次启动时自动生成。</summary>
    public string ClickNLoadPassword { get; set; } = "";

    /// <summary>E2：主题配色 ID（siphon / classic / native / ...）。</summary>
    public string ThemeId { get; set; } = "siphon";

    /// <summary>E2：主题模式 system / light / dark。</summary>
    public string ThemeMode { get; set; } = "system";

    /// <summary>E5：界面缩放 1.0–2.0。</summary>
    public double UiScale { get; set; } = 1.0;

    /// <summary>E10：是否跟随系统文本缩放。默认 false，恢复 v0.6.4 引入动态字号前的行为。</summary>
    public bool FollowSystemTextScale { get; set; } = false;

    /// <summary>E10：独立字号微调系数 1.0–2.0（FollowSystemTextScale = false 时生效）。</summary>
    public double OverrideTextScale { get; set; } = 1.0;

    /// <summary>B13：全局代理模式 direct / system / manual / pac；默认直连，保持旧行为。</summary>
    public string ProxyMode { get; set; } = "direct";

    /// <summary>B13：手动代理地址（http://host:port 或 socks5://host:port，可含 user:pass）。</summary>
    public string ProxyUrl { get; set; } = "";

    /// <summary>B13：代理绕过列表（分号分隔，支持 &lt;local&gt; 与通配符）。</summary>
    public string ProxyBypass { get; set; } = "";

    /// <summary>B13：自定义 PAC 脚本 URL（ProxyMode = pac 时生效，http/https）。</summary>
    public string ProxyPacUrl { get; set; } = "";

    /// <summary>
    /// B13：出站绑定地址（本机 IP，或网卡名/接口 ID；空表示按系统默认路由）。
    /// 只影响新建连接的源地址，回环与内网访问同样遵守。
    /// </summary>
    public string OutboundInterface { get; set; } = "";

    /// <summary>B14：是否对带镜像的任务启用故障转移（失败/超时自动换下一个镜像）。</summary>
    public bool MirrorFailoverEnabled { get; set; } = true;

    /// <summary>B14：单镜像尝试超时（秒），超时即换下一个镜像。</summary>
    public int MirrorAttemptTimeoutSeconds { get; set; } = 30;

    /// <summary>C3：每个队列的并发上限与调度模式；键为队列名，"sequential" 表示顺序模式。</summary>
    public Dictionary<string, QueuePolicy> QueuePolicies { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// G05：队列父子关系（子队列名 → 父队列名）。
    ///
    /// 队列名本身仍存在 <see cref="DownloadTask.Queue"/> 里，这里只补层级，所以老配置、
    /// REST 的 <c>queue</c> 字段与 CLI 参数都不用迁移。由 <see cref="QueueTree"/> 负责防环清洗。
    /// </summary>
    public Dictionary<string, string> QueueParents { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A4：自定义分类（名称 → 扩展名列表，如 "设计" → [".psd", ".ai"]）。</summary>
    public Dictionary<string, List<string>> CustomCategories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// C6：自定义分类的站点限定（名称 → 域名后缀列表，如 "软件" → ["github.com"]）。
    /// 非空时任务来源主机需命中其一才归入该分类；空列表表示不限定站点。
    /// </summary>
    public Dictionary<string, List<string>> CustomCategorySites { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>E23：站点规则（站点后缀 → UA / 请求头 / 代理），任务添加时套用。</summary>
    public List<SiteRule> SiteRules { get; set; } = new();

    /// <summary>E22：站点自有证书信任表（host → SHA-256 指纹，留空信任该站任意证书）。</summary>
    public Dictionary<string, string> SiteTrustedCertificates { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>C2：每个分类独立的保存目录（分类名称 → 绝对路径）；空表示跟随全局下载目录。</summary>
    public Dictionary<string, string> CategoryDirectories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>C9：四类事件音效文件路径；空用系统默认提示音。事件 = complete / error / queueDone / appStart。</summary>
    public Dictionary<string, string> EventSounds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>C9：启用事件音效总开关（替代旧 CompletionSound 语义，二者任一开启即生效）。</summary>
    public bool EventSoundsEnabled { get; set; }

    /// <summary>
    /// D9：逐事件独立关闭列表（事件键）。不在列表中的事件沿用总开关；
    /// 列表内的事件关闭时不播 .wav、回退系统提示音（与总开关关闭语义一致）。
    /// </summary>
    public List<string> EventSoundsDisabled { get; set; } = new();

    /// <summary>C13：后台剪贴板链接监听开关。</summary>
    public bool ClipboardMonitorEnabled { get; set; }

    /// <summary>C13：剪贴板监听发现的链接是否自动加入任务（false 时只弹通知/入待确认列表）。</summary>
    public bool ClipboardAutoAdd { get; set; }

    /// <summary>D6：排除站点列表（域名后缀），浏览器扩展握手返回且参与接管判断。</summary>
    public List<string> ExcludedSites { get; set; } = new();

    /// <summary>D6：只对指定文件扩展名接管的白名单；空表示不限制。</summary>
    public List<string> CaptureExtensions { get; set; } = new();

    /// <summary>D6：接管的最小文件体积（字节）；0 表示不限制。</summary>
    public long CaptureMinSize { get; set; }

    /// <summary>F3：写入 .siphon.json 元数据 sidecar（URL/时间/校验和等）。</summary>
    public bool SidecarMetadataEnabled { get; set; } = true;

    /// <summary>B15：下载前磁盘空间守卫：目标盘剩余空间低于该字节时拒绝启动任务；0 关闭。</summary>
    public long MinFreeDiskBytes { get; set; }

    /// <summary>B15：完成尺寸策略：ignore / warn / fail（实际尺寸与预期不符时的行为）。</summary>
    public string SizeMismatchPolicy { get; set; } = "warn";

    /// <summary>
    /// G07：DNS 解析模式：<c>system</c>（默认，走系统解析器）/ <c>doh</c> / <c>dot</c>。
    /// 非 system 时下载客户端的 <c>ConnectCallback</c> 会先自行解析再连 IP，
    /// 这样自定义 DNS 才真正参与下载，而不只是设置页里的一个查询按钮。
    /// </summary>
    public string DnsMode { get; set; } = "system";

    /// <summary>G07：DoH/DoT 端点（http(s):// 或 dot://）；空表示用 DnsResolver 的默认端点。</summary>
    public string DnsEndpoint { get; set; } = "";

    /// <summary>G07：自定义解析失败时是否回退系统 DNS（默认开，避免自定义 DNS 挂掉后完全断网）。</summary>
    public bool DnsFallbackToSystem { get; set; } = true;

    /// <summary>
    /// G09：http(s) 任务启动前是否用站点适配器把分享页解析成直链
    /// （Google Drive / Mediafire / Rapidgator / Dropbox / OneDrive）。
    /// 解析失败保留原地址，只有具体站点参与，普通直链完全不受影响。
    /// </summary>
    public bool ResolveSiteLinks { get; set; } = true;

    /// <summary>
    /// F12：把 http(s) 的 .torrent 链接当作普通文件下载，而不是交给 aria2 做元数据下载。
    /// 默认关（与 MDM 一致）；只影响没有显式指定引擎的新任务，magnet: 与本地 .torrent 文件不受影响。
    /// </summary>
    public bool SaveTorrentLinksAsFiles { get; set; }

    /// <summary>D14：任务开始下载时自动为它打开进度窗口（每个任务每次运行只开一次，用户关掉后不再重开）。</summary>
    public bool OpenProgressWindowOnStart { get; set; }

    /// <summary>D14：自动打开的进度窗口以最小化方式出现，不抢前台。</summary>
    public bool ProgressWindowStartMinimized { get; set; }

    /// <summary>
    /// B2：HTTP(S) 是否默认走多段并发引擎（对齐 macOS HTTPDownloadEngine 的
    /// work-stealing / 慢段抢占）。默认 false：native 单流引擎具备断点续传、
    /// 限速、按任务代理、Digest 等完整能力；开启后新任务走分段引擎，
    /// 已进行中的任务仍沿用原引擎。显式 engine=segment 不受此开关影响。
    /// </summary>
    public bool SegmentDownloadEnabled { get; set; }

    /// <summary>
    /// 分段引擎的同时连接数（默认 8）。段数是按文件大小/核数/带宽规划的上限，
    /// 这里决定「同时有多少条连接在拉」。旧实现硬编码 4，多核机器上吃不满带宽；
    /// 提高到 8 后配合 work-stealing 才能让 1 MB/段以上的大文件真正并行。
    /// E11：上限从 32 解锁至 128（与 SegmentHttpEngine.MaxConnections 对齐）。
    /// </summary>
    public int SegmentConcurrency { get; set; } = 8;

    /// <summary>B6：yt-dlp 可执行文件路径；为空时尝试从 PATH 查找。</summary>
    public string YtDlpPath { get; set; } = "";

    /// <summary>B7：gallery-dl 可执行文件路径；为空时尝试从 PATH 查找。</summary>
    public string GalleryDlPath { get; set; } = "";

    /// <summary>D8/I1：磁力任务开始时用已配置的 Debrid 账号解锁成直链（需同时保存 provider 的 API Key）。</summary>
    public bool DebridAutoUnlock { get; set; }

    /// <summary>D11：完成后自动解压 zip/tar/7z/rar 归档到同名子目录。</summary>
    public bool AutoExtractArchives { get; set; }

    /// <summary>D11：自动解压/校验归档时使用的密码（可留空）。</summary>
    public string ArchivePassword { get; set; } = "";

    /// <summary>
    /// D11 密码列表：解压/校验遇「密码错误/加密归档」时按顺序自动尝试。
    /// 与 ArchivePassword（主密码，作为首选候选）互补；均为明文存于 config.json。
    /// </summary>
    public List<string> ArchivePasswords { get; set; } = new();

    /// <summary>D11：自定义 7z.exe 路径；留空则从 PATH 与 Program Files 自动查找。</summary>
    public string SevenZipPath { get; set; } = "";

    /// <summary>H6：全局上传限速（字节/秒或 1M 这类写法，空/0 不限）。只作用于 aria2 / BT 做种。</summary>
    public string GlobalUploadLimit { get; set; } = "";

    /// <summary>H10：新种子任务默认顺序下载（aria2 stream-piece-selector=inorder）。</summary>
    public bool SequentialDownload { get; set; }

    /// <summary>H13：BT 安全开关——DHT / LSD / PEX（关闭后只靠 tracker 与已交换到的 peer）。</summary>
    public bool BtDhtEnabled { get; set; } = true;
    public bool BtLsdEnabled { get; set; } = true;
    public bool BtPexEnabled { get; set; } = true;

    /// <summary>H9：公共 tracker 注入开关（默认开，对齐 MDM）。</summary>
    public bool PublicTrackersEnabled { get; set; } = true;

    /// <summary>H9：用户补充的 tracker 列表（逗号 / 换行 / 分号分隔），追加在默认列表之后。</summary>
    public string PublicTrackersCustom { get; set; } = "";

    /// <summary>H15：监视文件夹列表；目录里出现新的 .torrent 自动入队。</summary>
    public List<string> WatchDirectories { get; set; } = new();

    /// <summary>
    /// G4：GitHub / HuggingFace 镜像加速开关。开启后命中 GitHub 系与 HF 系的
    /// 下载地址按镜像清单频闪竞速选路，全部失败自动回落原站；默认关闭（第三方镜像）。
    /// </summary>
    public bool GitHubAccelerate { get; set; }

    /// <summary>G4：自定义镜像前缀清单（每行一个，须以 / 结尾）；空 = 用内置默认清单。</summary>
    public List<string> GitHubMirrors { get; set; } = new();

    /// <summary>
    /// G6：站点级 TLS 指纹表（"站点域名=impersonate 目标" 每行一条，目标可空 =
    /// 用 yt-dlp 桥接的默认目标）。命中站点直接走浏览器指纹通道，不再等 403 后重试。
    /// </summary>
    public List<string> SiteFingerprints { get; set; } = new();

    /// <summary>G13：bootstrap 清单订阅（每行 "名称=https://..."），应用后台拉取并缓存，内置快照兜底。</summary>
    public List<string> BootstrapUrls { get; set; } = new();

    /// <summary>E16：新建任务默认使用系统默认浏览器的 User-Agent（探测失败回退 Siphon UA）。</summary>
    public bool DefaultBrowserUserAgent { get; set; }

    /// <summary>把 "1048576" / "1M" / "512K" / "0" 解析成字节/秒；0 表示不限速。</summary>
    public static long ParseSpeedLimit(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var value = text.Trim().ToLowerInvariant();
        long multiplier = 1;
        if (value.EndsWith("kb") || value.EndsWith("k"))
        {
            multiplier = 1024;
            value = value.TrimEnd('b').TrimEnd('k');
        }
        else if (value.EndsWith("mb") || value.EndsWith("m"))
        {
            multiplier = 1024 * 1024;
            value = value.TrimEnd('b').TrimEnd('m');
        }
        else if (value.EndsWith("gb") || value.EndsWith("g"))
        {
            multiplier = 1024L * 1024 * 1024;
            value = value.TrimEnd('b').TrimEnd('g');
        }

        return long.TryParse(value, out var number) && number > 0 ? number * multiplier : 0;
    }

    public static SiphonConfig Load()
    {
        try
        {
            if (File.Exists(SiphonPaths.ConfigFile))            {
                var text = File.ReadAllText(SiphonPaths.ConfigFile);
                var loaded = JsonSerializer.Deserialize<SiphonConfig>(text, Json.Options);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.DownloadDirectory))
                    {
                        loaded.DownloadDirectory = SiphonPaths.DefaultDownloadDirectory;
                    }
                    else
                    {
                        // 手工编辑/测试脚本写入的正斜杠路径统一成反斜杠绝对路径。
                        loaded.DownloadDirectory = SiphonPaths.NormalizePath(
                            loaded.DownloadDirectory, SiphonPaths.DefaultDownloadDirectory);
                    }

                    loaded.GlobalConcurrent = Math.Clamp(loaded.GlobalConcurrent, 1, 32);
                    // 旧 config.json 没有该键时反序列化得到默认 8；越界值夹回 1–128（E11）。
                    loaded.SegmentConcurrency = Math.Clamp(loaded.SegmentConcurrency, 1, 128);
                    loaded.UiScale = loaded.UiScale is > 0 and var scale ? Math.Clamp(scale, 1.0, 2.0) : 1.0;
                    loaded.OverrideTextScale = loaded.OverrideTextScale is > 0 and var textScale
                        ? Math.Clamp(textScale, 1.0, 2.0)
                        : 1.0;
                    // B13：代理模式白名单兜底；手动代理保留原文（设置页负责校验并给出提示）。
                    loaded.ProxyMode = ProxyModeExtensions.Parse(loaded.ProxyMode).ToId();
                    loaded.ProxyUrl = (loaded.ProxyUrl ?? "").Trim();
                    loaded.ProxyBypass = (loaded.ProxyBypass ?? "").Trim();
                    // B13：出站绑定只接受本机真实地址；网卡名在这里解析成地址，非法值清空。
                    loaded.OutboundInterface = OutboundBinding.Normalize(loaded.OutboundInterface);
                    // B14：镜像故障转移的单镜像超时；开关保持布尔值本身即可。
                    loaded.MirrorAttemptTimeoutSeconds = Math.Clamp(loaded.MirrorAttemptTimeoutSeconds, 5, 600);
                    // G07：DNS 模式白名单；端点保留原文（设置页负责校验并提示）。
                    loaded.DnsMode = (loaded.DnsMode ?? "").Trim().ToLowerInvariant() switch
                    {
                        "doh" => "doh",
                        "dot" => "dot",
                        _ => "system"
                    };
                    loaded.DnsEndpoint = (loaded.DnsEndpoint ?? "").Trim();
                    // G05：清掉自指与成环的父子关系，避免导航树渲染时死循环。
                    QueueTree.Normalize(loaded);
                    return loaded;
                }
            }
        }
        catch
        {
            // 配置损坏时回落到默认值，不影响任务列表恢复。
        }

        return new SiphonConfig();
    }

    public void Save()
    {
        try
        {
            SiphonPaths.EnsureCreated();
            var temp = SiphonPaths.ConfigFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json.Options));
            File.Move(temp, SiphonPaths.ConfigFile, overwrite: true);
        }
        catch
        {
            // 配置写入失败不应中断下载。
        }
    }
}