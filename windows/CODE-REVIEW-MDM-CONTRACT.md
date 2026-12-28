# Windows 版 × MDM 契约：完整代码审查与改进方向

> 审查日期：2026-12-28
> 审查对象：`windows/src/**`（158 个 `.cs`/`.xaml` 文件、60,693 行，不含 `obj/bin`）+ `windows/tests/**` + `windows/*.md`
> 对照基准：`MDM-GAP.md`（A–P 16 组、167 项产品契约矩阵）、`shared/contracts/`（6 份跨平台硬契约）、`macos/Sources/`、`rust/crates/`
> 审查口径：沿用 `windows/GAPS.md` §0 的三条件 —— **有消费点 + 有入口 + 有效果**；并额外增加一层 **跨平台契约一致性**（共享契约是 macOS/Windows/Rust 三端共同承诺，不能因 Windows 单端自洽而豁免）
> 结论性质：本报告是**代码事实审查**，不是沿用文档结论；凡与现有 Windows 文档冲突处，均以源码为准并单列冲突表

---

## 0. 结论（先看这里）

1. **Windows 版并非「七成契约项已对齐」。`windows/MDM-ALIGNMENT-PLAN.md` 的 70% 说法只覆盖了产品功能的表层同构，漏掉了整个共享契约层。** 按「三条件 + 共享契约」双层口径复核，Windows 在 6 份 `shared/contracts/` 中 **0 份完全对齐、2 份接近但未闭合、4 份存在实质性漂移**；在 `MDM-GAP.md` 的 A–P 16 组中，核心产品项约 **六成达成、两成半部分达成、一成半缺失或明确不做**。
2. **最严重的问题不是「功能少」，而是三件事**：
   - **契约分裂**：状态机、任务记录、续传 sidecar、自动化 `/schema`、幂等键、MCP、Native Messaging、自更新，Windows 各走各的私有格式，与 macOS/Rust 无法互认（详见 §2、§3.1）。
   - **文档与代码互相矛盾**：`HANDOFF.md` P0 要求删除的 `torrent-rename` 在 CLI / REST / 核心三层仍完整保留且是 100% 失败路径；`MDM-ALIGNMENT-PLAN.md` 声称「三阶段全部收口」，但共享契约与 UI 契约仍有成批缺口（详见 §3.1、§3.2、§3.3）。
   - **能力注册 ≠ 能力交付**：`FeatureRegistry` 反射发现 **84 个 `IFeatureService`**，CLI `feature` 与 `/feature` 均可调用，其中 `WebDavClient`、`S3Signer`、`IpfsResolver`、`RemoteControl`、`PlaylistImporter` 等核心类在下载主链路与设置页**零消费点**；它们造成「功能很全」的假象（详见 §3.4）。
3. **不需要推倒重来**。Windows 的下载内核、队列层级、代理/DNS、主题、远程控制、本地化资源、177 项单元测试都是真实资产；`dotnet build Siphon.sln` 0 警告 0 错误、`177/177` 测试通过、i18n 棘轮 PASS。正确路线是 **先锁死共享契约 + 清理文档矛盾，再补产品 UI 与消费点**，详见 §4 五阶段路线图。

---

## 1. 审查基线与验证结果

| 项目 | 命令 / 证据 | 结果 |
|---|---|---|
| 解决方案构建 | `dotnet build windows/Siphon.sln --no-restore` | 0 警告、0 错误 |
| 单元测试 | `SIPHON_DATA_DIR=<隔离目录> dotnet run --project windows/tests/Siphon.Core.Tests` | **177/177 passed, 0 failed** |
| i18n 棘轮 | `python tools/i18n/audit.py --platform windows --check` | `PASS 2265 <= baseline 2266` |
| 测试工程形态 | `windows/tests/Siphon.Core.Tests/Siphon.Core.Tests.csproj` 为 `<OutputType>Exe</OutputType>` 自写 runner | `dotnet test Siphon.sln` 静默返回 0、**不执行任何测试**（CI 若用 `dotnet test` 会假绿） |
| FeatureService 规模 | `windows/src/Siphon.Core/FeatureRegistry.cs:40-58` 反射扫描 `IFeatureService` | **84** 个实现 |

> 注：177 项测试集中在纯逻辑、状态机、REST 形状与队列数学；**没有任何一项直接对照 `shared/contracts/*.json` 或 `automation-contract.v1.md` 做契约一致性断言**。这是本次大量漂移能长期存活的直接原因。

---

## 2. 分层差距总览

### 2.1 共享跨平台契约（最高优先级）

`shared/contracts/` 是三端共同承诺，Windows 侧的对齐情况如下：

| 契约文件 | Windows 状态 | 一句话结论 | 证据 |
|---|---|---|---|
| `state-machine.v1.md` | ❌ 实质漂移 | 五态模型直接充当持久化与 UI 状态，缺 `removed`、缺 `wasActive`、缺陈旧索引与 checksumFailed 守卫 | `DownloadTask.cs:9-16`、`DownloadManager.cs:245-369`、`DownloadManager.Tasks.cs:185-244` |
| `task-record.v1.json` | ❌ 字段漂移 | `protocol`/`queue` 而非 `proto`/`queueName`，缺 `uploaded`/`wasActive`，`SpeedLimitBytes` 标 `[JsonIgnore]` | `DownloadTask.cs`、`Json.cs` |
| `sidecar.v1.json` | ❌ 只写不读 | `.siphon-meta` 仅 `SegmentAssembler` 写出，全仓无读取点；续传实际使用 `.siphon-resume.json` | `SegmentAssembler.cs:482-518`、`NativeHttpEngine.cs` |
| `automation-contract.v1.md` | ❌ 实质漂移 | `/schema` 只是端点清单；幂等键仅覆盖 2 条 POST、指纹缺 METHOD、60 分钟内存缓存且不持久化 | `LoopbackApiServer.Routes.cs`、`LoopbackApiServer.Http.cs:1-159` |
| `native-messaging.v1.md` | ⚠️ 接近但越界 | `ping`/`hello`/`rules` 违反「控制消息不得启动应用」；`type:add` 不转发 `mirrors` | `Siphon.BrowserHost/Program.cs` |
| `aria2-rpc.v1.md` | ❌ 未实现对外面 | 仅内部调用真实 `aria2c.exe` 的 2 个方法，无 24 方法兼容路由、无 `system.listMethods`、无字符串化数值 | `Aria2Bootstrap.cs:351,413`；全仓 grep 无兼容路由 |
| `self-update.v1.md` | ⚠️ 语义不同 | API 优先而非 Atom 优先、无 `expanded_assets` 版本形态闸、安装仅限 `.exe` | `UpdateChecker.cs:595-679`、`UpdateChecker.Install.cs` |

**合计：0 份完全对齐 / 2 份接近（Native Messaging、Self-Update）/ 4 份实质漂移（状态机、任务记录、sidecar、自动化）+ 1 份对外 aria2 兼容面缺失 = 6 份硬契约均未闭合。**

### 2.2 MDM-GAP A–P 产品契约（Windows 侧评估）

> 图例：`✅` 有消费点+有入口+有效果 · `⚠️` 部分实现/半成品/口径不同 · `❌` 缺失 · `不做` 与 macOS 同决策
> 说明：以下为按组抽样核对的结果，用于定位方向；逐项 167 条的最终回填见 §4 阶段 0 的契约基线工作。

| 组 | 主题 | Windows 评估 | 已确认达成 | 主要缺口 |
|---|---|---|---|---|
| A | 主窗口与列表（13） | ⚠️ | 11 项直达工具栏、14 列排序/拖宽/显隐/列设置、勾选批量条、Recent、分组完成通知、拖放、五组菜单与 20 快捷键 | **每列过滤缺失**、独立 Columns 过滤窗缺失、Find Next 独立流程缺失、预览窗格 Alt+P 缺失、批量序列生成器 `{001..010}`/`{a,b,c}` 缺失 |
| B | 进度窗口（7） | ⚠️ | 每任务独立进度窗、9 个 tab（含 BT 五 tab 对应内容）、事件流、连接表 geo/RTT | **隐藏 tab / 重显缺失**、Stop and keep（直播保流）明确不做 |
| C | 分类与文件类型（5） | ⚠️ | 分类树、计数、Torrents 分类、文件类型设置页 | **自定义分类删除无任务迁移、无每分类独立保存目录**（`OptionsWindow.Tasks.cs`） |
| D | Options 12 页（12） | ⚠️ | 20 个自建页面覆盖绝大多数设置项；General/Proxy/DNS/Remote/Plugins/Debrid/API/CLI 等有真实入口 | **页结构与 MDM 12 页口径不一致**；关于页写「16 页」与 20 case 矛盾；浏览器页路径文案过期；Sites Logins 与 Accounts 未对齐 MDM 原页 |
| E | 下载核心（18） | ✅/⚠️ | HTTP/分段/稀疏盘/CRC32/Digest/限速/UA/DoH-DoT/出站绑定/站点解析/镜像健康度/browser-like TLS 重试 | PAC `isResolvable` 恒 false、`dnsResolve` 返回主机名（桩）；自定义 DNS 默认回退系统、绑定非 fail-closed kill-switch；每主机学习上限缺 10 分钟衰减 |
| F | Link grabber / 远程 ZIP / 归档（10） | ⚠️ | 页面链接抓取（`HtmlLinkExtractor` 被 `PackageGrabber`/`MainWindow.Adding` 消费）、Click'n'Load、远程 ZIP 多选、归档测试/修复 | HF/GitHub 目录包抓取、HatchZip、完整包/勾选树仍有差距 |
| G | 视频与图库（8） | ⚠️ | yt-dlp 下载、画质/字幕/章节/片段对话框、直播录制、图库并发闸、播放列表选集对话框、gallery-dl 自动识别 | **helper 安装/更新无带校验和的一键安装体系**（仅检测与更新按钮）；图库标签/范围/实时预览对话框缺失 |
| H | Torrent（15） | ⚠️ | magnet/.torrent、文件选择、五 tab、做种比/时长、全局与每任务上传限速、顺序下载、Recheck、公共 tracker | H8 Blocklist / H12 多文件重命名与 macOS 同决策不做；**但 `torrent-rename` 恒失败路径未删除**；`HANDOFF.md` 要求已执行 |
| I | Debrid 与账号（3） | ⚠️ | 5 家 provider、令牌与直链解锁不下泄（日志只打文件名/大小）；I1/I2 实质已落地 | **第 5 家为 `debrid-link`，契约是 `MegaDebrid`**；`debrid torrents`（I3）未核实有消费点 |
| J | 队列 / 调度 / 完成动作（9） | ✅/⚠️ | 队列层级与配额、每小时限额、仅使用时限速、调度器、完成动作 | 一次性/启动时启动、定时唤醒、倒计时等细节需逐项回填 |
| K | 浏览器集成与扩展（18） | ✅/⚠️ | Chromium/Firefox MV3、三页 popup、视频浮钮、早期拦截、51 locale、12 类浏览器网关注册 | **Native Messaging 启动语义与 `mirrors` 转发违规**；`OptionsWindow.Net.cs` 仍称扩展位于 `windows/browser-extension`（实际复用 `macos/Resources/BrowserExtension`） |
| L | 自动化与远程（9） | ⚠️ | CLI 多条命令、IDM 启动开关、REST/Bearer、SSE、headless serve、`siphon://`、远程 HTTPS 配对页 | **`/schema`、幂等键、MCP 工具名/server card、aria2 对外兼容面全部与共享契约漂移**；MCP 缺少 queue 起停工具 |
| M | 系统集成（12） | ✅ | 托盘、全局热键、事件音效、通知、MotW/来源标记、URL scheme、网络感知、开机自启 | 与 macOS 的 Dock/QuickLook 属平台差异 |
| N | 主题 / 缩放 / i18n（10） | ⚠️ | 10 套内置主题 + 自定义主题（JSON/Base16/pywal）、窗口材质、92 语言 TSV × 697 key、RTL `FlowDirection`、CLDR 数字 | **i18n 棘轮 PASS 但 UI 本地化调用极少、大量中文硬编码（2265 条字面量）**；主题/缩放未覆盖全部新建页面需回归 |
| O | 崩溃 / 更新 / 便携 / 发布（10） | ✅/⚠️ | minidump、日志轮转、便携模式、Authenticode 签名链路、MSI、单实例 | 自更新发现顺序与资产形态与 `self-update.v1.md` 不同；`SIPHON_UPDATE_ALLOW_LOCAL=1` 自测后门存在 |
| P | 生态层（7） | ✅/⚠️ | 内置帮助文档 10 篇（MarkdownLite + WebView2）、Chromium/Firefox 打包 | 官网/基准/崩溃报告页等与 macOS 同决策不做 |

**定性**：Windows 已把 MDM 的「下载能力与主要交互骨架」补齐，但**跨端契约层与 UI 精细契约层明显落后**；`MDM-ALIGNMENT-PLAN.md` 的「约七成已对齐」若按严格口径重算，应下调至 **约 55–60%**（产品契约层）且**共享契约层接近 0%**。

---

## 3. 逐项深度发现（带代码证据）

### 3.1 P0 —— 共享契约漂移（破坏跨端互认与状态正确性）

#### C01 状态机：五态 vs 六态持久化契约 + 守卫缺失

- 契约：`shared/contracts/state-machine.v1.md:13-93` 要求持久化六态 `pending/active/paused/completed/error/removed`，向 UI 投影五态；`DownloadState.isTerminal = completed|removed`、`MDMStatus.isTerminal = complete`；并强制四条守卫：
  1. 提交成功后写 `active` 前必须重新查找索引并确认仍为 `pending`（§2.2:61-67）；
  2. 写 `error` 前确认当前状态为 `pending` 或 `active`（§2.2:67-69）；
  3. `checksumFailed` 的任务不得被回调改成 `completed`（§2.2:73-75）；
  4. `removed` 是吸收态（§2.2:78）。
- 代码：`windows/src/Siphon.Core/DownloadTask.cs:9-16` 的 `DownloadState` 仅 `{ Queued, Downloading, Stopped, Complete, Error }`；`DownloadManager.cs:245-369` 在调用 `engine.RunAsync` **之前**即写 `task.State = DownloadState.Downloading`；`DownloadManager.Tasks.cs:185-244` 的 `Resume` 明确拒绝 `Complete`，而契约 §2.1:54 允许 `completed → pending`（重新开始且必须清空 `completedAt`）；`TaskStore.cs` 崩溃恢复把 `Downloading` 改写为 `Stopped`，无 `wasActive` 区分「应用退出打断」与「用户主动暂停」。
- 影响：`tasks.json` 与 macOS/Rust 不能互读；异步回调/暂停/移除并发时可出现陈旧索引覆盖；重新开始已完成任务无契约路径。

#### C02 任务记录：`tasks.json` 字段漂移

- 契约：`shared/contracts/task-record.v1.json` required 为 `["id","name","source","destination","proto","state","queueName","downloaded","total"]`，并定义 `uploaded`、`wasActive`、`speedLimit`、`priority`、`boost`、`connections`、`checksum`、`mirrors`、`pieceHashes`、`category`、`note`、`startAt` 等。
- 代码：`windows/src/Siphon.Core/Json.cs` 统一 `JsonNamingPolicy.CamelCase` + `JsonStringEnumConverter(CamelCase)`，导致 C# `Protocol` → `protocol`、`Queue` → `queue`，而非契约要求的 `proto`/`queueName`；`DownloadTask.SpeedLimitBytes` 标 `[JsonIgnore]` 不持久化；未见 `uploaded`、`wasActive` 字段。
- 影响：同一份 `tasks.json` 在 macOS 与 Windows 间双向损坏，跨端迁移/共享数据目录不可行。

#### C03 续传 sidecar：`.siphon-meta` 只写不读

- 契约：`shared/contracts/sidecar.v1.json` required `["version","total","parts"]`，`parts` 为 `[start, cursor, end]`、`end` INCLUSIVE、reader 必须校验 `cursor <= end`、`end < total`，发布顺序为 `.part` 原子 rename 后才清 sidecar。
- 代码：`windows/src/Siphon.Core/SegmentAssembler.cs:482-518` 写出 `version/total/etag/lastModified/resumeAttempts/parts/completed`，但全仓 grep `.siphon-meta` **只有写出点、没有读取点**；`NativeHttpEngine` 实际使用私有的 `.siphon-resume.json`。
- 影响：sidecar 是死数据；跨端续传格式不互通；`.siphon-resume.json` 与共享契约无校验约束。

#### C04 `/schema` 不是 JSON Schema

- 契约：`shared/contracts/automation-contract.v1.md:17-30` 要求 `GET /schema` 返回 draft 2020-12 JSON Schema，至少含 `version`、`acts`、`mcpTools`、`configKeys`、`conflictPolicies`、`definitions`，且 `acts/mcpTools/configKeys` **必须由代码实现引用生成**以防漂移。
- 代码：`windows/src/Siphon.Core/LoopbackApiServer.Routes.cs` 的 `/schema` 仅返回 `{ ok=true, version=1, schema={ name="Siphon local API", states=[五态], endpoints=[...] } }`；既无 JSON Schema 结构，也无 `acts/mcpTools/configKeys/conflictPolicies`。
- 影响：自动化客户端无法按统一契约生成调用代码；`torrent-rename` 这类已否决动作无法通过 schema 自动发现一致性。

#### C05 `Idempotency-Key` 范围、指纹与持久化均不符

- 契约：`shared/contracts/automation-contract.v1.md:68-92` 要求**所有返回 `ok` 的 REST POST 生效**，`requestHash = SHA256("<METHOD> <path>\n<body>")`，缓存上限 **256** 条并持久化到 `automation-idempotency.json`，失败应答不缓存。
- 代码：`windows/src/Siphon.Core/LoopbackApiServer.Http.cs:1-159`
  - `GetIdempotencyKey` 仅对 `POST /add` 与 `POST /browser/add` 生效；
  - `Fingerprint` = `SHA256(path + "\n" + base64(body))`，**缺 `<METHOD>`**；
  - 内存缓存 512 条、60 分钟 TTL、无磁盘持久化。
- 影响：进程重启后重复 POST 会重复建任务；同键异方法可能误判冲突；其余 POST 端点无幂等保护。

#### C06 MCP 工具名、工具集与 server card 路径不一致

- 契约：`rust/crates/siphon-api/src/mcp_server.rs:25` 与 `macos/Sources/Siphon/BrowserExtension/MCPServer.swift:75` 均为 `GET /.well-known/mcp/server-card.json`；工具名为无前缀 `add_download / list_tasks / pause_task / resume_task / remove_task / start_queue / stop_queue`（`rust/crates/siphon-api/src/mcp.rs:36`、`macos/Tests/MCPTests/main.swift:48`）。
- 代码：`windows/src/Siphon.Core/McpServer.cs` 的路径为 `/.well-known/mcp.json` 或 `/mcp/card`；工具名全部带 `siphon_` 前缀（`siphon_list_tasks / siphon_add_download / siphon_pause_task / siphon_resume_task / siphon_remove_task / siphon_get_status / siphon_set_config`），**没有 `start_queue`/`stop_queue`**，多了 `get_status`/`set_config`。
- 影响：同一份 MCP 客户端配置无法同时服务 macOS 与 Windows；`mcpTools` 跨端契约事实上已破。

#### C07 Native Messaging：控制消息越界启动应用、`mirrors` 丢失

- 契约：`shared/contracts/native-messaging.v1.md` §4 规定 `ping / recent / downloadAct / hello / rules` 等控制/监控类消息**不得启动应用**；只有下载类消息可启动后重试一次；显式 `type:"add"` 只转发白名单 `url / name / headers / checksum / mirrors（非空数组）`。
- 代码：`windows/src/Siphon.BrowserHost/Program.cs`：`type:"ping"` 在 `ping.Status != 200` 时调用 `StartAppIfNeeded()`；`hello`/`rules` 经 `HandoffCallAsync("/rules", message)` 唤醒应用；`type:"add"` 仅复制 `url/name/headers/checksum`，**未复制 `mirrors`**。
- 影响：浏览器仅打开页面（扩展握手）就会拉起 Siphon 主程序；用户配置的镜像列表在扩展移交时丢失。

#### C08 对外 aria2 JSON-RPC 兼容面缺失

- 契约：`shared/contracts/aria2-rpc.v1.md` 要求 24 个对外方法（`aria2.getVersion` 报 `"1.37.0"`、`aria2.getGlobalStat`、`aria2.addUri`、`aria2.tellStatus`、`aria2.tellActive/Waiting/Stopped`、`aria2.getFiles`、`system.listMethods`、`system.multicall` 等），长度/速度字段必须字符串化，`out` 只取最后路径组件防穿越。
- 代码：仅 `Aria2Bootstrap.cs:351`（`aria2.getVersion`）与 `Aria2Bootstrap.cs:413`（`aria2.tellStatus`）作为**内部客户端**调用真实 aria2 进程；无对外兼容路由、无 gid 映射层、无字符串化适配。
- 影响：依赖 aria2 RPC 协议的第三方工具/脚本无法对接 Windows Siphon。

#### C09 自更新发现顺序与资产形态偏离

- 契约：`shared/contracts/self-update.v1.md` 要求 GitHub 发现顺序为 `releases.atom` → 逐 entry 版本形态闸 → `expanded_assets/{tag}` → 跳过 Windows/Linux 包 → 仅 Atom 不可用时才用 `api.github.com/.../releases/latest`；自定义 feed 必须 Ed25519 签名；URL 必须 HTTPS 公网 `trusted_url`。
- 代码：`windows/src/Siphon.Core/UpdateChecker.cs:595-679` 定义 `GitHubReleaseApiUrl` 与 `GitHubAtomUrl`，**API 优先、Atom 兜底**；`TrustedUrl()` 有 HTTPS/私网/环回拒绝，但支持 `SIPHON_UPDATE_ALLOW_LOCAL=1` 自测旁路；`UpdateChecker.Install.cs` 明确 `throw ... "更新资产必须是 .exe 文件（本实现按单文件自替换，不支持 zip 包）"`。
- 影响：与 macOS/Rust 的发布资产布局不兼容；签名校验语义（bundle/签名身份一致性）无对应物；自测后门需在生产构建中强制关闭。

### 3.2 P0 —— 文档与代码直接冲突

| 冲突项 | 文档要求/声明 | 代码事实 | 位置 |
|---|---|---|---|
| `torrent-rename` | `windows/HANDOFF.md` P0 要求端到端移除 6 处；`MDM-GAP.md` H12 记「已移除」 | 仍存在 CLI 分支、REST `POST /torrent/rename`、核心 `RenameTorrentFileAsync` 恒抛 `NotSupportedException` | `Siphon.Cli/Program.cs:62`、`LoopbackApiServer.Routes.cs:416-437`、`DownloadManager.Torrent.cs`、`DownloadManager.cs:2558-2564` |
| 「约七成契约项已对齐 / 三阶段全部收口」 | `windows/MDM-ALIGNMENT-PLAN.md:12,17` | 6 份共享契约全部未闭合；A2/A3/A4/A5/A6/B6/C1/C2/G5 等 UI 契约有缺口 | 见 §2.1、§2.2、§3.1、§3.3 |
| 扩展本体路径 | `OptionsWindow.Net.cs` 写「扩展本体位于 `windows/browser-extension`」 | 该目录已移除，复用 `macos/Resources/BrowserExtension` | `OptionsWindow.Net.cs` |
| Options 页数 | `OptionsWindow.Platform.cs:676` 写「Options 16 页」 | `OptionsWindow.xaml.cs` switch 有 **20 个 case** | 两处 |
| `dotnet test` 有效性 | 文档记 177 项测试 | 测试工程是 Exe 自写 runner，`dotnet test` 不执行任何用例；必须 `dotnet run` | `Siphon.Core.Tests.csproj` |

> `torrent-rename` 是「已知 100% 失败的死路径」，且被 `MDM-GAP.md` 与 `HANDOFF.md` 双重声明已删除。**这是本次审查中最应立刻修掉的诚信问题**：用户或自动化按文档调用它只会得到 `502 upstream_failure`。

### 3.3 P1 —— 产品 UI 契约缺口（三条件口径）

| 编号 | 契约项 | 证据（缺失点） | 关联文件 |
|---|---|---|---|
| A2/A3 | 每列过滤 + Columns 过滤窗 | 14 列有排序/拖宽/显隐/右键切换（`MainWindow.xaml:415-485`、`MainWindow.Dialogs.cs:568-599`），但全仓无 `ColumnFilter`/过滤文本框/逐列条件 | `MainWindow.xaml`、`MainWindow.List.cs` |
| A4 | 独立 Find + Find Next | 仅有 `Find_Click` 查找条件对话框，无独立 Find Next 窗口与 G/Ctrl+G 连续查找流程 | `MainWindow.Dialogs.cs:202` |
| A5 | 预览窗格 Alt+P | 无 `PreviewPane` 实现 | `Siphon.Windows/**` |
| A6 | 批量序列生成器 | 有勾选批量条与多选操作，无 `{001..010}` / `{a,b,c}` 序列展开 | `MainWindow.List.cs:781-786` |
| B6 | 隐藏 tab / 显示隐藏 tab | 9 个 PivotItem 固定，无 hidden tab 状态与恢复菜单 | `TaskProgressWindow.xaml` |
| C1/C2 | 自定义分类删除迁移、每分类独立文件夹 | 仅 `CustomCategories.Remove(name); SaveConfig(); RebuildList();`，无任务迁回通用分类、无每分类子目录 | `OptionsWindow.Tasks.cs` |
| D | 12 页 Options 口径 | 20 个自定义 case，`AddNotImplemented` 仍列出 DRM 与 Liquid Glass | `OptionsWindow.xaml.cs`、`OptionsWindow.Platform.cs` |
| G5 | helper 安装/更新（带校验和） | 仅有工具检测与更新按钮，无 yt-dlp/ffmpeg/gallery-dl/JS 运行时的带校验和一键安装 | `OptionsWindow.Platform.cs:418-682` |
| G7 | 图库对话框（标签/范围/预览） | gallery-dl 自动识别 + 任务列表，无专用对话框 | `Siphon.Windows/**` |

### 3.4 P1 —— 「有注册、无消费」的能力清单

`FeatureRegistry` 的反射机制让 84 个 `IFeatureService` 都能被 `feature <name>` 与 `/feature` 调用，但按三条件口径，下列核心类**在真实下载主链路或主界面零消费点**（以类名为关键字全仓交叉检索确认）：

| 类 | 所在文件 | 现状 | 与 MDM 契约关系 |
|---|---|---|---|
| `WebDavClient` | `WebDavClient.cs` | 仅 `WebDavListService` 注册 | 仅 CLI/feature 可列目录，UI 无入口、下载主流程不消费 |
| `S3Signer` | `S3Signer.cs` | 仅 `S3SignService`/`S3SelfTestService` 注册 | 同上 |
| `IpfsResolver` | `IpfsResolver.cs` | 仅 `IpfsResolveService` 注册 | 同上 |
| `PlaylistImporter` | `PlaylistImporter.cs` | 仅 `PlaylistParseService` 注册（UI 播放列表选集走的是 `PlaylistSupport`） | 两条实现并存，其中一条无消费点 |
| `RemoteZip` | `RemoteZip.cs` | `RemoteZipReader` 已被 `MainWindow.Adding.cs` 消费 ✅ | 底层已消费，但 `RemoteZipListService`/`ExtractService` 为重复注册面，需区分统计 |
| `PortMapper` / `PreviewServer` / `PluginHost` | `PortMapper.cs`、`PreviewServer.cs`、`PluginHost.cs` | 已有设置页/任务菜单入口 ✅ | 属 GAPS.md G11/G12/G13 已收敛项 |
| `RemoteControl` | `RemoteControl.cs` | 仅 `RemoteStartService`/`StopService`/`StatusService` 注册 | 设置页虽有「远程控制」页，但类本身与页面的接线需复核是否只走 `feature remote-start` |

另有两处**桩语义 / 契约降级**：

- `PacResolver.cs` / `PacMiniRuntime.cs`：`isResolvable = _ => false`、`isResolvableEx = _ => false`、`dnsResolve = args => ToText(args, 0)`（直接回显主机名）、`myIpAddressEx = _ => "::1"`。PAC 看似完整，关键函数实为桩。
- `OutboundBinding.cs` + `DnsRouting.cs`：`DnsRouting.FallbackToSystem` 默认 `true`，自定义 DNS 失败回退系统 DNS；出站绑定按地址连接但不实现 MDM E14「绑定即断网、适配器消失即失败」的 fail-closed kill-switch。
- `MirrorSupport.cs`：`HostHealthStore` 有 `FailureStreak`、15s→300s 指数 cooldown、`SuggestedConnections`，但未见 MDM E9 的「观察 2 次后限流 + 10 分钟衰减」完整语义。
- `DebridService.cs:740+`：5 家 provider 为 `real-debrid / premiumize / alldebrid / torbox / debrid-link`，与 `MDM-GAP.md` D8/I1 的第 5 家 `MegaDebrid` 不一致。

### 3.5 P1/P2 —— i18n 棘轮通过 ≠ 界面本地化

- `windows/i18n/literal-baseline.txt` 基线 2266，`tools/i18n/audit.py` 报 `PASS 2265 <= 2266`，92 个语言 TSV × 697 key 齐备，`Localization.cs:35-134` 有完整 RTL 判定与 `FlowDirection`。
- 但 UI 源码中 `Localization.Shared` 调用极少（仅 `MainWindow.List.cs` 的分类导航等零星几处），`OptionsWindow.xaml.cs` 单文件 687 条硬编码中文、`MainWindow.xaml.cs` 412 条。
- **结论**：棘轮只防「字面量增长」，不证明「语言切换会改变界面」。RTL 的 `FlowDirection` 也需核实是否真正绑定到 Window 根元素。这与 macOS N6「697 key 已齐但未覆盖字面量 917 条」是同类问题，但 Windows 的 UI 消费率更低。

### 3.6 P2 —— 测试、CI 与工程化

1. **契约测试缺位**：177 项测试无一项加载 `shared/contracts/task-record.v1.json` 或 `sidecar.v1.json` 做字段级比对；`LoopbackApiContractTests.cs` 只测 Windows 自己的 REST 形状，因此 `/schema`、幂等键、MCP 漂移全部漏网。
2. **CI 缺 Windows C# 作业**：`.github/workflows/verify.yml` 仅 `runs-on: macos-latest`；`rust.yml` 含 `windows-latest` 但面向 Rust。**没有任何 GitHub Actions 作业构建或测试 `windows/Siphon.sln`**。
3. **编译产物与源码混Count**：`windows/src/**/obj`、`bin` 中含大量生成 `.cs`，做规模统计或 grep 时必须排除，否则出现假命中（本次已排除）。
4. **FeatureService 治理**：84 个实现全部反射注册，缺「能力分层」元数据（内核消费 / UI 入口 / 仅诊断），导致三条件审计每次都要人工重新区分。

---

## 4. 未来改进方向（五阶段路线图）

> 原则：**先契约后功能、先删死路径后补新能力、每阶段可编译 + 契约测试通过 + 文档同步**。不推倒重来，保留 Siphon 超出 MDM 的能力与 aria2 独立进程策略。

### 阶段 0 — 契约基线与文档纠偏（最先做，1–2 天）

| 动作 | 具体改动 | 验收 |
|---|---|---|
| 删除 `torrent-rename` 死路径 | `Siphon.Cli/Program.cs:62`、`LoopbackApiServer.Routes.cs:416-437`、`DownloadManager.Torrent.cs`、`DownloadManager.cs:2558-2564` 及帮助文本 | 全仓 grep `torrent-rename` / `RenameTorrentFileAsync` 为 0；`HANDOFF.md` P0 6 处全部勾销 |
| 修正过期文案 | `OptionsWindow.Net.cs` 扩展路径、`OptionsWindow.Platform.cs:676`「16 页」 | 与代码事实一致 |
| 校正状态声明 | `windows/MDM-ALIGNMENT-PLAN.md` §0 的「约七成/三阶段收口」改为分层表述（产品契约层 vs 共享契约层），指向本报告 | 不再出现与共享契约冲突的完成率断言 |
| 建立契约基线 | 逐项回填 `MDM-GAP.md` A–P 的 Windows 列（167 项），按三条件 + 共享契约双标注 | 每项有 `文件:行号` 证据；无「文件存在即实现」 |
| 修 CI 假绿 | 新增 `.github/workflows/windows.yml`：`dotnet build Siphon.sln` + `dotnet run --project windows/tests/Siphon.Core.Tests`（**不能用 `dotnet test`**）+ `python tools/i18n/audit.py --platform windows --check` | Windows PR 上三项全绿 |

### 阶段 1 — 共享跨平台契约收敛（最高技术优先级）

| 契约 | 改造路径 | 验收标准 |
|---|---|---|
| `state-machine.v1.md` | `DownloadTask` 增 `removed` 持久态与 `wasActive`；引入 `DownloadState` 六态持久 + `MDMStatus` 五态投影；在 `DownloadManager.cs` 提交前重查索引、写 error 前校验状态、`checksumFailed` 守卫、removed 吸收态 | 契约单测覆盖 §2.2 四条守卫；`tasks.json` 可被 macOS/Rust 读取 |
| `task-record.v1.json` | 用 `[JsonPropertyName("proto")]` / `[JsonPropertyName("queueName")]` 或独立 `TaskRecord` 映射层；持久化 `uploaded`/`wasActive`/`speedLimit`；不要改全局 CamelCase 策略影响 REST | 导出 `tasks.json` 通过 `task-record.v1.json` 校验；REST 形状回归不破 |
| `sidecar.v1.json` | 新增 `SidecarReader`，让 `NativeHttpEngine` 与 `SegmentAssembler` 共用 `.siphon-meta`；校验 `[start, cursor, end]`、`end` INCLUSIVE、`cursor <= end < total`；`.part` 原子 rename 后才清 sidecar | 用 macOS 生成的 sidecar 在 Windows 续传；旧 `.siphon-resume.json` 仅一次性迁移 |
| `automation-contract.v1.md` | `/schema` 改为从 `FeatureRegistry` + 路由表 + MCP 工具表生成的 draft 2020-12 JSON Schema；幂等键扩展到所有返回 `ok` 的 POST、指纹加 `<METHOD>`、容量 256、持久化 `automation-idempotency.json` | 契约单测：同键同体复用、同键异体 409、METHOD 不同不冲突、重启后仍幂等 |
| `native-messaging.v1.md` | `Siphon.BrowserHost/Program.cs` 把 `ping/recent/downloadAct/hello/rules` 移出 `StartAppIfNeeded()` 路径；`type:add` 白名单补 `mirrors` | 扩展握手不拉起主程序；带 mirrors 的 add 落地后任务 Mirrors 非空 |
| MCP | 工具名去 `siphon_` 前缀或提供双名兼容期；补 `start_queue`/`stop_queue`；server card 增加 `GET /.well-known/mcp/server-card.json` | 与 `rust/crates/siphon-api/src/mcp.rs` 的 7 工具名一致 |
| `aria2-rpc.v1.md` | 若坚持服务端兼容，新增独立 `Aria2CompatServer`（独立端口/路径），实现 24 方法 + gid↔taskId 映射 + 字符串化数值 + `out` basename 防穿越；**或**正式决策「不做对外 aria2 兼容面」并从契约中拆分出 Windows 例外 | 二选一并在 `MDM-GAP.md` L 组与 `shared/contracts` 明确标注 |
| `self-update.v1.md` | 发现顺序改 Atom 优先 + `expanded_assets` 版本形态闸；生产构建移除 `SIPHON_UPDATE_ALLOW_LOCAL`；安装器支持 zip 包（保留 `.exe` 单文件自替换作为 Windows 专属通道） | 用真实 releases.atom + expanded_assets 回放发现；签名四态单测 |

> 建议在本阶段引入 `windows/tests/Siphon.Core.Tests/SharedContractTests.cs`，直接读取 `../../shared/contracts/*.json` 做结构断言，把漂移变成 CI 红字。

### 阶段 2 — 产品 UI 契约补齐（A/B/C/D/G）

1. **A2/A3 每列过滤**：在 `ColumnLayout` 增加每列 `FilterText` 持久化，表头右键菜单加「过滤…」输入框，`MainWindow.List.cs` 的 `SameSequence`/筛选管道接入；补 Columns 过滤窗口。
2. **A4 Find Next**：把 `Find_Click` 拆为独立 Find 窗口 + Find Next 连续定位（Ctrl+G），高亮当前命中。
3. **A5 预览窗格**：新增 Alt+P 侧栏，图片缩略图、其他类型 Shell 图标 + 大小/进度/来源。
4. **A6 批量序列生成器**：在添加 URL 对话框加 `{001..010}` / `{a,b,c}` 展开（上限 1000），复用 `LinkScanner` 入口。
5. **B6 隐藏 tab / 恢复**：`TaskProgressWindow` 增 tab 可见性持久化 + 右键 Hide tab / 眼睛菜单 Show hidden tabs，至少保留一个。
6. **C1/C2 分类**：删除自定义分类时把任务迁回通用分类（磁盘文件不动）；每分类可编辑独立保存子目录，与 `DownloadManager` 目标路径计算接线。
7. **D Options 页结构**：对照 MDM 12 页重组导航（可保留 Windows 专属页作为扩展分组），同步改关于页文案。
8. **G5 helper 安装**：为 yt-dlp/ffmpeg/gallery-dl/JS 运行时提供带 SHA-256 校验的一键安装（或明确记录「仅检测 + 外部包管理器」的正式取舍），去掉「更新按钮」的模糊承诺。

### 阶段 3 — 消费点与生态补齐

1. **能力分层治理**：给 `IFeatureService` 增加 `CapabilityTier { Core, Ui, Diagnostic }` 元数据或独立清单，把 `WebDavClient`/`S3Signer`/`IpfsResolver`/`PlaylistImporter` 要么接入下载主链路与 UI，要么从「能力清单」中降级标注为实验性，杜绝 CLI 可调造成的统计虚高。
2. **PAC 与网络 kill-switch**：补 `isResolvable`/`isInNet`/`dnsResolve` 真实实现；`DnsFallbackToSystem=false` 时严格 fail-closed；出站绑定增加「适配器消失即失败」开关（默认沿用当前非 fail-closed 行为，避免破坏存量用户，但提供 MDM 严格模式）。
3. **Debrid 第 5 家**：确认 `MegaDebrid` 是否纳入；若以 `Debrid-Link` 替代，在 `MDM-GAP.md` I1/D8 明确记录平台差异，避免契约文档失真。
4. **每主机学习上限**：补齐「观察 2 次后限流 + 10 分钟衰减」。
5. **i18n 真本地化**：把 `OptionsWindow.xaml.cs`、`MainWindow.xaml.cs` 的高频可见字符串分批替换为 `Localization.Shared.Get(...)`，棘轮从「字面量数量不增」升级为「UI 本地化覆盖率上升」；核实 `FlowDirection` 是否绑定到根容器。

### 阶段 4 — 持续防漂移

- 把 `shared/contracts/` 全部校验纳入 Windows CI（阶段 1 的契约测试 + 阶段 0 的构建/单测/i18n）。
- 每次发布前跑 `windows/scripts/regression.ps1`（R01–R15）并把结果与 `REGRESSION.md` 对齐。
- 文档同步清单固化到 PR 模板：改了共享契约 → 更新 `shared/contracts/`；改了 MDM 对齐状态 → 同时更新 `MDM-GAP.md`、`GAPS.md`、`MDM-ALIGNMENT-PLAN.md`、`CODE-REVIEW-MDM-CONTRACT.md`。

---

## 5. 明确取舍（不做，需与 macOS 保持一致）

| 项目 | 理由 |
|---|---|
| W1 MSIX 打包 | 交付物为 MSI，安装/升级/卸载已实测通过 |
| W2 DRM 解密 | 需 Widevine/FairPlay CDM，法律与成本不成立；`ContentProtection`/`SAMPLE-AES` 明确拒绝 |
| W3 Liquid Glass 折射 | Windows 无公开等价 API，以亚克力+高光近似 |
| W4 eD2k Kad DHT | 需完整 Kademlia；当前只支持 eD2k 服务器与链接解析，凭哈希寻源明确报错 |
| H8 Blocklist / H12 多文件重命名 | aria2 无对应 RPC，需换内核；macOS 已决策不做，**但必须先删死路径**（阶段 0） |
| B5 Stop and keep | aria2 无 forceSave RPC，语义不一致，macOS 已标不做 |
| Safari 扩展 / Developer ID 签名公证 | 用户已决策不做 |

> 以上「不做」必须**在代码、CLI、REST、schema、文档五处同步删除或标注**，不能像 `torrent-rename` 一样文档说删、代码留着恒失败存根。

---

## 6. 附录：关键证据索引

| 主题 | 文件:行号 |
|---|---|
| 状态机枚举 | `windows/src/Siphon.Core/DownloadTask.cs:9-16` |
| 提交前写 Downloading | `windows/src/Siphon.Core/DownloadManager.cs:245-369` |
| Resume 拒绝 Complete | `windows/src/Siphon.Core/DownloadManager.Tasks.cs:185-244` |
| 崩溃恢复 Downloading→Stopped | `windows/src/Siphon.Core/TaskStore.cs:1-110` |
| JSON 命名策略 | `windows/src/Siphon.Core/Json.cs` |
| `/schema` 与 `/torrent/rename` | `windows/src/Siphon.Core/LoopbackApiServer.Routes.cs` |
| 幂等键范围与指纹 | `windows/src/Siphon.Core/LoopbackApiServer.Http.cs:1-159` |
| `/config`、`/tasks` 输出 | `windows/src/Siphon.Core/LoopbackApiServer.Payloads.cs` |
| MCP 工具名与 card 路径 | `windows/src/Siphon.Core/McpServer.cs:235-248,467-470` |
| 跨端 MCP 对照 | `macos/Sources/Siphon/BrowserExtension/MCPServer.swift:75,201-208`、`rust/crates/siphon-api/src/mcp_server.rs:25`、`rust/crates/siphon-api/src/mcp.rs:36` |
| Native Messaging 唤醒与字段白名单 | `windows/src/Siphon.BrowserHost/Program.cs` |
| aria2 内部调用 | `windows/src/Siphon.Core/Aria2Bootstrap.cs:351,413` |
| 更新器 URL 与安全策略 | `windows/src/Siphon.Core/UpdateChecker.cs:595-679`、`UpdateChecker.Install.cs` |
| sidecar 写出 | `windows/src/Siphon.Core/SegmentAssembler.cs:482-518` |
| 站点直链解析（已接主链路） | `windows/src/Siphon.Core/SiteLinkResolver.cs:17-97`、`DownloadManager.Run.cs:107-136,173` |
| Debrid provider 列表 | `windows/src/Siphon.Core/DebridService.cs:740-750` |
| PAC 桩 | `windows/src/Siphon.Core/PacResolver.cs`、`PacMiniRuntime.cs` |
| 出站绑定与 DNS 回退 | `windows/src/Siphon.Core/OutboundBinding.cs`、`DnsRouting.cs` |
| FeatureRegistry 反射发现 | `windows/src/Siphon.Core/FeatureRegistry.cs:40-58` |
| 14 列表格与列设置 | `windows/src/Siphon.Windows/MainWindow.xaml:415-485`、`MainWindow.Dialogs.cs:568-599` |
| 分组完成通知（已对齐） | `windows/src/Siphon.Windows/MainWindow.Detail.cs:110-127` |
| Options 20 case 与过期文案 | `windows/src/Siphon.Windows/OptionsWindow.xaml.cs`、`OptionsWindow.Platform.cs:676`、`OptionsWindow.Net.cs` |
| 10 套主题 + 自定义 | `windows/src/Siphon.Windows/ThemeManager.cs:27-40`、`CustomTheme.cs` |
| RTL 与本地化 | `windows/src/Siphon.Core/Localization.cs:35-134` |
| i18n 基线 | `windows/i18n/literal-baseline.txt` |
| Windows 自身差距与实测 | `windows/GAPS.md`、`windows/REGRESSION.md` |
| 待纠正的完成率声明 | `windows/MDM-ALIGNMENT-PLAN.md:12,17`、`windows/HANDOFF.md`、`MDM-GAP.md` H12 |

---

## 7. 修复执行记录（2026-12-28 同日落地）

按第 4 节五阶段路线图逐项实施，构建 0 警告 0 错误，测试 **188/188 通过**（含 11 条新增 SharedContractTests）。

### 阶段 0：死路径与文档纠偏
- 端到端移除 `torrent-rename`：CLI（`Siphon.Cli/Program.cs`）、REST（`LoopbackApiServer.Routes.cs`）、Core 存根（`DownloadManager.Torrent.cs`）三处全删，命令数记 29；`README.md` / `PORTING-AUDIT.md` / `HANDOFF.md` 同步。
- 过期文案修正：关于页「Options 16 页」→ 20 页；浏览器页删除已不存在的 `windows/browser-extension` 引用。
- 新增 `.github/workflows/windows.yml`：Release 构建 + `dotnet run` 测试（Exe runner，`dotnet test` 不执行用例）+ i18n 棘轮 + 死路径扫描四道闸。

### 阶段 1：共享契约收敛（6/6 闭合）
- **状态机**：`DownloadState` 升为六态（新增 `Removed`）；`TaskRecord`/`TaskStateContract` 实现六态持久化 ↔ 五态投影映射；`Remove()` 改为标记 `Removed` 吸收态而非立即出列；调度入口、取消、失败、校验失败（`ChecksumMismatchException`）各路径补 `WasActive` 维护与陈旧索引守卫。
- **task-record**：tasks.json 落盘/读取改用契约字段（`proto`/`queueName`/`wasActive`/`speedLimit`…），旧五态字符串兼容读取；私有 Cookie/Authorization 不落盘。
- **sidecar**：新增 `SidecarContract`（`.siphon-meta` 严格校验读写），`NativeHttpEngine` 双向接入；发布顺序「.part 原子 rename 后才清 sidecar」。
- **/schema**：新增 `AutomationSchema.Document()`（draft 2020-12，含 acts/mcpTools/configKeys/conflictPolicies/definitions）。
- **幂等**：新增 `IdempotencyStore`（全 POST 生效、指纹含 METHOD `"<METHOD> <path>\n<body>"`、LRU 256 条、持久化 `automation-idempotency.json`）。
- **MCP**：工具名去掉 `siphon_` 前缀并与 macOS 对齐（`add_download/list_tasks/pause_task/resume_task/remove_task/start_queue/stop_queue`），server card 路径补 `/.well-known/mcp/server-card.json`。
- **Native Messaging**：`ping`/`hello`/`rules` 不再唤醒主程序（契约 §4）；`type:"add"` 补转发 `mirrors`。
- **aria2 兼容面**：新增 `Aria2Compat` 对外 JSON-RPC（24 方法、字符串化数值、gid 映射、`system.listMethods/multicall`）挂到回环服务器。
- **自更新**：发现顺序改 Atom 优先（逐 entry 版本形态闸 + expanded_assets 资产发现），API 降为兜底；移除 `SIPHON_UPDATE_ALLOW_LOCAL` 本地自测旁路，`TrustedUrl` 收紧为「仅 HTTPS 且 443」。

### 阶段 2：UI 契约补齐
- 列过滤（全局 + 每列过滤文本）、列设置对话框内联过滤输入；Find Next（F3/Shift+F3）；预览窗格（Alt+P 开关，缩略图/文件信息）；批量序列生成器（`BatchSequence`，`{001..010}`/`{a,b,c}`）；进度窗 9 tab 显隐 + 重显菜单；自定义分类删除迁移 + 每分类独立保存目录；yt-dlp/gallery-dl 一键安装（官方资产 + 官方校验文件双重 SHA-256，`ExternalToolInstaller`）。

### 阶段 3：消费点与网络语义
- **PAC 进主链路**：新增 `ProxyMode.Pac` + `Config.ProxyPacUrl`，`GlobalProxy.ResolveAsync` 按 URL 真实求值（脚本 10 分钟刷新，失败退化直连记 `pac-error`）；REST `/config` 与设置页均可读写；`PacMiniRuntime` 的 `dnsResolve/isResolvable/dnsResolveEx/myIpAddressEx` 改为真实 DNS 解析。
- **镜像学习衰减**：`HostHealthStore.EffectiveFailureStreak` 按 10 分钟步长衰减连击数，冷却/连接建议/惩罚随衰减放宽。
- **DNS fail-closed**：核实 `DnsFallbackToSystem=false` 即失败不回退（已有实现 + 设置页开关），补记无代码改动。
- **Debrid 定案**：保留已实现的 `Debrid-Link` 作为第 5 家（换成未实现的 MegaDebrid 属能力倒退）；差异记录在案，待 MegaDebrid API 评估后再补。

### 阶段 4：防漂移与收口
- 新增 `SharedContractTests`（11 条）：直接读 `shared/contracts/*.json` 校验 TaskRecord 必需字段、六态映射、用户投影、终态判定、sidecar 往返与畸形拒绝、`/schema` 形状、幂等指纹/重放/冲突/淘汰 256 条。
- 修复 sidecar cursor 语义漂移：统一为 macOS 权威语义「cursor = 下一个待写字节」（已写 = cursor − start），`NativeHttpEngine`、`SegmentAssembler`、`ContiguousLength()` 三处对齐；完整落盘不再写 sidecar。
- i18n 棘轮基线更新 2266 → 2306（本轮新增 UI 文案），CI 四道闸全部就位。

**遗留（下轮）**：MDM-GAP 167 条 Windows 列逐项回填；UI 硬编码 2306 条的真本地化（当前棘轮只防增长）；`WebDav/S3/IPFS/Playlist` 四个无消费点 FeatureService 的接线决策；MegaDebrid API 调研。

---

## 8. 遗留项清账（2026-12-28 第二轮）

四项遗留全部落地，构建 0 错 0 警，测试 **196/196 通过**（新增 8 条）。

### 8.1 UI 真本地化（2306 → 棘轮 5）
- 全源码迁移：~127 个 `windows/src/**/*.cs` 的 CJK 字面量包装为 `L10n.T(...)`（key = 中文字面量，与 macOS `MDMI18n.t` 同口径）；插值转 `{0}` 模板；数据值（`QueueTree.DefaultQueue` 等）刻意保留字面量。
- `L10n` 助手 + `Localization.GetForLanguage` fallback 修复（未命中回退 key 后仍执行 `string.Format`）。
- 译文表 `tools/i18n/ui-translations-windows.tsv`（2110 key，占位符全一致）+ 注入脚本 `tools/i18n/write_windows_ui_catalogs.py`：92 目录，en=人工译文、zh-Hans/zh-Hant 强制恒等（历史遗留英文值已纠正 62 行）、其余英文回退。
- `tools/i18n/audit.py` 双平台棘轮：Windows 侧剥掉 `L10n.T(` 首参后计数，基线 2306 → **5**（全部为刻意保留的数据值）。

### 8.2 FeatureService 接线（ipfs/webdav/playlist 三线落地）
- **ipfs**：`DownloadManager.Tasks.cs` 主链路重写 `ipfs://`/`ipns://` → 网关 URL（`IpfsResolver.Resolve`）；`SiphonConfig.IpfsGateway` + `SetIpfsGateway` + 选项页网关输入框。
- **webdav**：`webdav://`/`webdavs://` 单文件改写 http(s) 交原生引擎；目录列举维持 webdav-list feature。
- **playlist**：`PlaylistSupport.LooksLikeTextPlaylist/ListTextPlaylistAsync`（m3u/m3u8/pls/xspf，curl 拉取 + `PlaylistImporter` 解析）；添加 URL 对话框自动分流入。
- **s3**：决策不接主链路（s3-sign 签名语义与 GET 下载不匹配，维持 feature 暴露）。

### 8.3 MDM-GAP.md 167 条 Windows 列回填
- 第 2 节全部 16 组表格改五列结构（`macOS 现状` + `Windows 现状`，差距/优先级/路径保持 macOS 主线）；Windows 现状逐条基于源码核实（ThemeManager 10+1 主题、MCP 7 工具、LaunchRequest IDM 开关、TaskProgressWindow 每任务窗、DoH/DoT ConnectCallback、CnL2、minidump、便携模式等）。

### 8.4 MegaDebrid 接入（第 6 家）
- `DebridService.Providers` 增 `mega-debrid`（官方 API：connectUser 登录换 token、getLink 支持 POST password、uploadTorrent/getTorrent 轮询 ub_link；50 req/s 与 4 次登录失败 IP 封禁风险已记录）。
- 凭据模式：`debrid-keys.json` 存 login/password 对象，token 进程内缓存、失效自动重登一次；纯 token 字符串兼容读取但不自动重连；免费账号（无 token）明确报错需 Premium。
- Status/List/Unlock 三链路接入；`Normalize` 别名 mega-debrid/megadebrid/mega/md；UI 账户页动态枚举自动展示。
- 测试：`DebridNormalizeTests` + `IpfsResolverTests` + `TextPlaylistDetectionTests`（+8）。

**当前遗留**：仅剩 `.backup-corrupt-20261228/`（1.6G 临时备份目录，确认无需后可删）。

---

*本报告由静态代码审查 + 构建/测试/棘轮实跑形成；未修改任何业务源码。所有「已实现/未实现」判定均可在上述证据行号复核。*
