# Siphon Rust 版开发文档

> 状态：**阶段 1、2 已完成；阶段 3 的后端部分（控制面 / CLI / 浏览器桥）已完成**：引擎抽象层与任务存储/调度（siphon-core + siphon-runtime）、站点适配器接入预解析、「按 URL 加任务」与文件名探测、本地导入引擎、外部工具引擎（yt-dlp / gallery-dl / SSH 族 / NFS）、aria2 兼容 JSON-RPC 与**回环控制面**（siphon-api）、`/schema` 与 `/openapi.json`、Native Messaging 网关与宿主清单安装器（siphon-nm）、**CLI**、**无界面宿主 siphon-rust**、代理运行时、WebDAV / FTP 目录展开、eD2K 按块限速、BT 做种目标与单任务限速、运行中热改单任务限速、aria2 兼容层的真实存储适配、**MCP 工具面**、**yt-dlp 媒体解析（`/video/info`）**、**自动化契约（运行时校验器 + `Idempotency-Key` 幂等层）**。**egui 桌面 UI（`siphon-ui`）已落地**（eframe 0.38 + glow、系统 CJK 字体、同进程复用宿主后端、设置窗口与进度详情窗口；release 二进制 7.99 MB）。**自更新（检查 / 校验 / 替换 / 重启）已落地**（`siphon-update`，契约见 `shared/contracts/self-update.v1.md`）。**远程控制 / 扩展生态未开始**。当前 1177 项测试全绿，`clippy` 与 `fmt` 均干净。** 本文是移植方案与体积预算；实现进度见文末「实施记录」。
> 基准：`macos/Sources/Siphon`（252 个 Swift 文件 / 46,006 行）与 `windows/src`（83 个 C# 文件 / 44,645 行）。
> 返回 [rust/README.md](../README.md)

---

## 0. 已锁定的三个前提

本文所有结论建立在你已确认的三项决策上。若任一项改变，第 3、4 节的方案需要重做。

| 决策 | 选择 | 直接后果 |
|---|---|---|
| 平台范围 | **跨平台三端**（macOS / Windows / Linux） | UI 必须跨平台，**不能**用 AppKit/objc2；原生观感（Liquid Glass、SF Symbols）全部放弃 |
| 体积 vs 观感 | **均衡：egui 级别** | 接受 4–10 MB 的 UI 底座，自绘外观，非系统原生控件 |
| 协议覆盖 | **BT/SFTP 走成熟 Rust 库，Metalink 自写；不带 aria2** | BT/magnet 用 `librqbit`（Apache-2.0），SFTP 用 `russh`+`russh-sftp`（Apache-2.0），Metalink 自写约 200 行；**不携带 `aria2c`** —— `upstreams.toml` 的 aria2 条目对 Rust 版不适用；**代价：BT 在加密 swarm 上存在功能性退化**（见 1.5.4） |

> **修订记录（2026-12-09，三次）**
> 1. 本项原为「全协议自研，不带 aria2」。经可行性核查后改为「BT/SFTP 走成熟库 + Metalink 自写」，理由见第 1.5 节。
> 2. 曾确认「保留 aria2c 作为 BT 专用回退」，导致体积收益归零（Rust 版 21–28 MB，可能超过现状 28 MB）。
> 3. **最终决定：不保留回退，以体积优先。** 代价是接受 BT 在加密 swarm 上的退化，出路见 1.5.4（补 MSE 补丁 / UI 明示）。

第 3 项决策的代价需要先说清楚：现有 macOS 版之所以只有 28 MB，部分原因是它把 BT/SFTP/Metalink 甩给了外部 `aria2c` 进程（3.1 MB 二进制 + 7.5 MB Frameworks 依赖，**合计 10.8 MB，占 38%**）。**去掉 aria2 意味着这部分体积要由 Rust 版自己吞下**，而 librqbit + russh 的体积大概率高于 aria2c。这是「最小体积」与「协议自持」之间的核心张力，第 4 节给出解法。

需要同时明确：本文的「不走 aria2」**不等于「自研 BT 栈」**。BT 是本项目风险最高的协议，交给成熟库承接；真正自写的只有 Metalink 解析。第 1.5 节给出这一判断的完整依据。

---

## 1. 移植来源：哪些代码可以搬，哪些必须重写

### 1.1 可移植性分级（实测，非估算）

对 `macos/Sources/Siphon` 全部 248 个文件按「是否 import UI 框架 / 是否依赖平台网络与加密 API」做机械分类：

| 级别 | 文件数 | 行数 | 占比 | 含义 |
|---|---:|---:|---:|---|
| **A 纯逻辑** | 96 | 13,557 | 30% | 无 UI 依赖、无平台 API。可直接按算法重写，行为可用现有测试向量校验 |
| **B 换 API** | 48 | 11,860 | 26% | 逻辑可搬，但网络/加密/进程/文件 API 必须换成 Rust 等价物 |
| **C JS 宿主** | 6 | 909 | 2% | 依赖 JavaScriptCore（PAC 解析、插件宿主），Rust 侧需换 JS 引擎 |
| **D 界面层** | 98 | 19,049 | 42% | SwiftUI/AppKit 视图，**全部废弃重写**（egui 下无等价物） |

> 关键结论：**约 56% 的代码（25,417 行）在 Rust 版里有对应产物，42% 的界面代码必须推倒重来。** 界面不是「移植」，是「按 MDM 契约重新实现」。

### 1.2 A 级：直接按算法重写（13,557 行）

这些模块的行为已被 `macos/Tests/` 的向量测试锁定，重写后必须跑通同一批用例。

| 模块 | 行数 | 移植要点 |
|---|---:|---|
| `Engines/ED2K/*`（MD4、分块哈希、链接解析、TCP 协议） | 1,288 | 纯字节协议。MD4 有 RFC 1320 官方向量；eD2K 哈希分块 9,728,000 字节 |
| `Engines/NativeHTTP/SegmentCoordinator` | 291 | 动态分段 + work-stealing，是 Siphon 的核心差异化能力 |
| `Engines/NativeHTTP/MirrorSelector` + `HostHealthStore` | 223 | 多 CDN 故障转移与主机健康度，纯排序逻辑 |
| `Engines/NativeHTTP/SegmentAdvisor` | 69 | CPU 核数 + 每段 1 MiB 的段数决策 |
| `Protocols/SpecialLinks` / `PlaylistImporter` / `MetalinkParser` | 421 | 迅雷/快车/QQ旋风 base64 解码、M3U/PLS/ASX/WPL 展开 |
| `Protocols/S3Signer` | 166 | AWS SigV4，有独立参考向量 |
| `Protocols/NetRC` / `CredentialScope` / `ContentDisposition` | 577 | 文本解析与凭据作用域规则 |
| `Managers/SpeedLimitRecent` | 63 | **已有三端共享用例** `shared/specs/speed_limit_recent_cases.tsv`，直接对接 |
| `Managers/DownloadStore/Control/Aria2CompatRouter` | 316 | aria2 JSON-RPC 兼容层。**即使不用 aria2 也要保留**——它是对外协议契约（AriaNg/Motrix 生态接入） |
| `Managers/DownloadStore/Control/OpenAPIDocument` | 256 | OpenAPI 3.1 自描述，26 条路径 |
| `Managers/UpdateChecker+VersionRules` | 265 | 版本比较与资产页解析（digest 按 href 区间绑定） |
| `MDM/ProductStatus` / `ProductContract` / `StoreMDMBridge` | 682 | 五态状态机与 MDM 命令契约 |
| `Package/PackageNode` | 424 | GitHub/HuggingFace/Index-of 包树解析 |
| `RemoteZIPReader`（尾部目录 Range 读取） | 391 | ZIP64 EOCD 定位、central directory 解析、zip slip 防护 |
| `SiteAdapters/*` | 561 | GD/Mediafire/Rapidgator 等，**注意 Mediafire 已改为「非 HTML 即直链」** |
| `RSS/FeedManager` | 272 | Atom/RSS 解析 + guid 差分 |
| `Engines/Shared/ChecksumVerifier` | 109 | crc32/md5/sha1/sha256/384/512 |

### 1.3 B 级：逻辑保留，API 替换（11,860 行）

| Swift 依赖 | 出现文件数 | Rust 替代 | 备注 |
|---|---:|---|---|
| `URLSession` | 36 | `ureq`（同步）或 `reqwest` | 见 4.2 体积分析 |
| `FileManager` / `FileHandle` | 69 | `std::fs` + `std::os::unix::fs` | 预分配需 `F_PREALLOCATE`（macOS）/ `FSCTL_SET_SPARSE`（Win） |
| `UserDefaults` | 63 | `toml` 或 `serde_json` 配置文件 | 需自建配置层 |
| `NSLock` / `DispatchQueue` | 36 / 24 | `parking_lot` / `std::sync` | |
| `CryptoKit` / `CommonCrypto` | 23 / 4 | `ring` 或 `sha2`/`md-5`/`crc32fast` | |
| `NWListener` / `NWConnection` | 13 | `tokio::net` 或 `std::net` | 回环 HTTP 服务（REST/MCP/预览） |
| `Process()` | 12 | `std::process::Command` | 外部工具（curl/yt-dlp/gallery-dl/scp/rsync），含系统代理发现（`scutil` / `reg`） |
| `JavaScriptCore` | 7 | `boa_engine` 或 `rquickjs` | PAC `FindProxyForURL`、插件宿主 |
| `SQLite` | 1 | `rusqlite`（bundled） | 派生索引，JSON 仍权威 |

**需要重写而非替换的特例**：`Protocols/ProxyRouter`（读系统代理）、`DNSConfig`（DoH/DoT）、`NetworkInterfaces`（多网卡绑定）、`MacIntegrationModel`（Dock/菜单栏/通知）——这些在 macOS 上是系统 API，Linux 上根本没有对应物，只能按平台分别实现或直接砍掉。

### 1.4 D 级：界面全部重写（19,049 行）

现有界面是 MDM 契约的完整实现：14 列可排序/拖宽/重排/显隐/过滤的 `NSTableView`、11 项工具栏、18 页设置窗口、10 套主题、100–200% 缩放、87 语言。

egui 是**即时模式**，没有「列宽持久化」「行拖拽重排」这类保留状态控件——这些必须在 egui 之上自建。参考量级：MDM（`misterdownloadmanager`）用 egui 0.37 实现同类界面，其 `crates/app` 是整个项目里最大的 crate。

**明确不做**：Liquid Glass、SF Symbols、Quick Look、服务菜单、Dock 进度条、`kMDItemWhereFroms`、废纸篓删除。这些是 macOS 专有，跨平台版无等价物。

### 1.5 aria2 该不该自研（可行性核查，2026-12-09 补充）

这是「协议覆盖」决策的专项论证，结论是**不自研 BT 栈，但也不采用任何现成的 aria2 Rust 重构**。

#### 1.5.1 aria2 在本项目里只负责 4 个协议

按 `Models/Protocols.swift` 的 `DownloadProtocol.transport` 逐项核对，走 `default → .aria2` 分支的只有：

| 协议 | transport | 实际承接者 |
|---|---|---|
| `sftp` | `.aria2` | **aria2** |
| `bittorrent` | `.aria2` | **aria2** |
| `metalink` | `.aria2` | **aria2** |
| `magnet` | `.aria2` | **aria2** |
| `http` / `https` / `ftp` | `.native` | 原生分段 HTTP 引擎 |
| `hls` / `dash` / `ed2k` | `.hls` / `.dash` / `.ed2k` | 各自原生引擎 |
| `ftps` / `smb` / `smbs` / `curl` | `.curl` | 系统 libcurl |
| `scp` / `rsync` | `.ssh` | OpenSSH / rsync |
| `nfs` / `afp` | `.mount` | 系统挂载 |
| `file` / `data` / `playlist` | `.local` | 本地 |

**所以「重写 aria2」实际只有三块：BT 栈、Metalink、SFTP。** 远小于 aria2 全量（HTTP/FTP/BT/Metalink 全协议 + 24 个对外 RPC 方法 + 38 个 CLI flag）。

已用到的 aria2 面（移植时必须覆盖）：
- **对外 RPC 24 个方法**（实测，从 `Aria2CompatRouter.listMethods` 逐项提取）：`addUri` / `tellStatus` / `tellActive` / `tellWaiting` / `tellStopped` / `getFiles` / `getGlobalStat` / `getGlobalOption` / `changeGlobalOption` / `pause` / `forcePause` / `unpause` / `forceUnpause` / `remove` / `forceRemove` / `pauseAll` / `unpauseAll` / `purgeDownloadResult` / `removeDownloadResult` / `getVersion` / `getSessionInfo` / `saveSession` / `system.listMethods` / `system.multicall`。
  **另有引擎侧对 aria2 进程的调用**（`getPeers` / `getTrackers` / `setBtTracker` / `setSeedRatio` / `setSeedTime` / `changeOption` / `getOption` / `tellStatus` / `unpause` / `setMaxOverallUploadLimit` / `addTorrent` / `addMetalink`）走 `Aria2TorrentBackend`，**不经过兼容路由**，因此不在对外契约内。
- **CLI 38 个 flag**：`--enable-rpc` / `--rpc-secret` / `--save-session` / `--input-file` / `--enable-dht6` / `--enable-utp` / `--bt-enable-lpd` / `--bt-detach-seed-only` / `--bt-remove-unselected-file` / `--file-allocation` / `--disk-cache` / `--stop-with-process` 等。
- **⚠️ `Aria2CompatRouter`（316 行）是对外协议契约**：AriaNg / Motrix 等第三方工具按 aria2 JSON-RPC 接入本应用。**即使内部完全不用 aria2，这 24 个方法的语义也必须保留**，只是改为映射到新引擎。完整契约见 [`../shared/contracts/aria2-rpc.v1.md`](../../shared/contracts/aria2-rpc.v1.md)。

#### 1.5.2 现成的 aria2 Rust 重构：三个全部不可用

| 项目 | 许可证 | 判定 |
|---|---|---|
| `balovess/aria2_rust` | **GPL-3.0-or-later**（`Cargo.toml` 字段 + `master/LICENSE` 为 GPLv3 原文） | **与 Siphon 的 MIT 冲突，链接即传染。不可用。** |
| `myfreeer/ariax` | **无任何许可证** | **无许可证 = 默认保留全部权利，法律上不可用。** |
| `goshitsarch-eng/gosh-dl` | MIT ✅ | 技术最贴合，但采用率过低 |

补充两点实测细节：

- **ariax 的 BT 不是纯 Rust**：经 `ariax-bt-libtorrent-sys` 用 `cxx` 绑定 **libtorrent-rasterbar 2.1.1（C++）**，构建需 Boost 1.91 + OpenSSL 3.6.3 —— 等于把 aria2 的 dylib 换成 libtorrent 的，与「最小体积」直接冲突。另有 `publish = false`、MSRV 1.88、六个 Phase 6 门槛未闭环、BT 的 CI/sanitizer/fuzz 证据缺失。
  其许可证核查：根目录 `LICENSE` / `LICENSE.md` / `LICENSE.txt` / `COPYING` / `NOTICE` / `license` / `LICENSE-MIT` / `LICENSE-APACHE` **全部 404**，各 crate 的 `Cargo.toml` 也无 `license` 字段。
- **gosh-dl 是 MIT 且 API 最贴合**（原生库调用、HTTP 分段 + BT + Metalink + SQLite 持久化 + 全局/单任务限速），但 lib.rs 显示**仅 149 下载/月、仅被自身 `gosh-dl-cli` 依赖、26K SLoC**。作为唯一下载内核依赖，bus factor 风险不可接受。**定位：只借鉴算法思路，不作为依赖。**

#### 1.5.3 选定方案

| 职责 | 方案 | 许可证 | 依据 |
|---|---|---|---|
| BT / Magnet | **`librqbit`** | Apache-2.0 | 9.1.0，55,950 下载/月，27 crates 依赖，生态最成熟 |
| SFTP | **`russh` + `russh-sftp`** | Apache-2.0 | russh-sftp 4.0.0，117 万下载/月，197 crates 依赖 |
| Metalink | **自写** | — | 约 200 行 XML 解析；gosh-dl 实现可作算法参考 |
| 对外 RPC | 保留 `Aria2CompatRouter` 语义 | — | 生态契约，见 1.5.1 |

#### 1.5.4 librqbit 的已知缺口（功能性退化，非体积问题）

**librqbit 无 MSE/RC4 协议加密。** 出站与入站均为明文 19 字节握手；出站连接唯一路径是裸 `TcpStream::connect`，无 uTP（9.x 已由 `librqbit-utp` 引入，需确认版本）。

实测证据（FluxDown issue #341，librqbit 8.1.1）：微软官方 Win11 镜像磁力，7 分钟发现 168 个 peer，**147 个连接失败**，live 恒 1–4，速度 <1 MB/s；同引擎下明文 peer 为主的种子可跑 8.7 MB/s。机制是要求加密的 peer 收到明文握手后立即 RST，librqbit 读到 0 字节即标记 Dead 并指数退避（10s 起，×6，24h 封顶），这些 peer 永远连不上。qBittorrent/libtorrent 的对策是 `pe_rc4` + 加密优先明文兜底。

另：**无 WebSeeds（BEP 17/19）**，Internet Archive / Academic Torrents 类种子受影响。

**决策已定（见下），但退化幅度仍需开工前用真实 swarm 实测量化**，以便确定阶段 2 的工作量。三条出路：
1. 打补丁补 MSE（可参考 gosh-dl 的出站 RC4+DH 实现，MIT）；
2. 接受该限制，在 UI 上明示；
3. 保留「检测到加密 swarm 时回退外部 `aria2c`」的 BT 专用可选路径（不承接其他协议）。

**已决策：不保留 aria2c 回退，以体积优先（2026-12-09 最终确认）。**

理由：保留回退需随包分发 `aria2c` 3.1 MB + 6 个 dylib 7.5 MB = 10.8 MB，使 Rust 版达到 21–28 MB（可能超过现状 28 MB），「最小体积」目标完全落空。**体积是本次立项的硬目标，BT 退化是可接受的代价。**

**这条决策的后果必须明确记录 —— 它是功能性退化，不是体积权衡：**

| 后果 | 说明 |
|---|---|
| **体积目标恢复** | Rust 版回到 **10–17 MB**，可低于现状 28 MB；`aria2c` 及其 6 个 dylib 完全不打包 |
| **GPL-2.0-or-later 移除** | 不再分发 aria2 二进制，`upstreams.toml` 的 `aria2` 条目对 Rust 版不适用（Swift 版仍需要，条目保留） |
| **构建简化** | 无需移植 `Aria2Bootstrap` 的进程管理、会话恢复、GID 收养逻辑；无需三端各备 aria2c |
| **⚠️ BT 加密 swarm 退化** | **实测 168 peer 中 147 连接失败、速度 <1 MB/s**（FluxDown issue #341）。加密 peer 占比高的公网大种子（典型如 Windows 镜像）会明显掉速，甚至长时间无速度 |
| **⚠️ 无 WebSeeds（BEP 17/19）** | Internet Archive / Academic Torrents 类种子不可用 |

**退化的处置方案（二选一，或并行）：**

1. **补 MSE 补丁（推荐，阶段 2 内评估）**——在 `siphon-engine-bt` 的连接层实现出站 MSE/RC4 + DH 握手。参考 `gosh-dl` 的实现（MIT，可借鉴算法）：其 README 记载「Outgoing RC4 + DH key exchange; a peer that rejects MSE is retried over a fresh plaintext connection (default `Preferred` policy)」。
   **难点**：librqbit 的出站连接唯一路径是裸 `TcpStream::connect`（`stream_connect.rs:82`），无加密层插入点。需确认能否通过 `PeerConnection` 的 stream 抽象拦截，或必须 fork librqbit。**这是阶段 2 的技术风险项，不是确定的工作量。**
2. **UI 明示 + 降级提示（必做兜底）**——当检测到 live peer 长期为个位数且 dead 占比过高时，在任务详情提示「该 swarm 可能要求协议加密，当前 BT 引擎不支持，速度可能受限」。避免用户面对「0 速度」而无解释。

**不做的事**：不提供「用户自行安装 aria2c」的选项 —— 那会把体积问题转嫁为用户体验问题，且违背「不带 aria2」的决策。

#### 1.5.5 代理与 DNS：哪些实现、哪些如实不实现

五项能力位（`ManualProxy` / `PacProxy` / `CustomDns` / `Doh` / `Dot`）在 Swift 版里由系统网络栈（`URLSession` + `CFNetworkCopySystemProxySettings`）一并承担。Rust 版没有那条栈，逐项结论：

| 能力位 | 状态 | 说明 |
|---|---|---|
| `ManualProxy` | **已实现** | HTTP / SOCKS5 手动代理 + 系统静态代理（`scutil --proxy` / 注册表 / 环境变量）。http / stream / curl / yt-dlp / gallery-dl 五个引擎声明该位 |
| `PacProxy` | **未实现** | 只做指令解析；求值要 JS 引擎（`boa_engine` ≈ 1.5 MB + C 依赖 / `rquickjs`）。系统只给 PAC 时退化为直连，并经 `/rules` 的 `proxy.pacUnevaluated` 如实上报 |
| `CustomDns` | **未实现** | 需要自建 DNS 客户端与解析器（`hickory-dns` 会拖进约 1 MB 与异步栈）。当前一律用系统解析器 |
| `Doh` | **未实现** | DoH 本身只是「把 DNS 报文塞进 HTTPS」（RFC 8484），技术上可复用现有 HTTP 栈；但要做就得先有 DNS 报文编解码（同 `CustomDns`） | 
| `Dot` | **未实现** | 853 端口的裸 TLS 连接，现有 `ureq` 无法承载（它只做 HTTP 语义），需要另开 TLS 通道 |

**原则与其它能力位一致**：没有实现就不声明。`/rules` 报给浏览器扩展的能力位因此是诚实的——扩展不该因为「Rust 版理论上支持代理」就改变行为。

**不做 PAC 求值的理由**：一个 PAC 脚本可以调用任意 JS（`dnsDomainIs` / `isInNet` / `shExpMatch` / 甚至 `Date`）。只实现「常见辅助函数子集」等于做一个半吊子 JS 解释器，边界条件必然与浏览器不一致 —— 那比明确「不支持」更糟。这与「体积优先」的取舍方向一致。

---

## 2. 架构与 crate 划分

沿用现有四层边界（界面 / 产品 / 任务 / 引擎），按依赖方向拆 workspace：

```
rust/
  Cargo.toml                 workspace 根
  crates/
    siphon-core/             任务模型、五态状态机、引擎抽象层、任务存储、调度与限速合并
    siphon-protocols/        URINormalizer、专用链、播放列表、Metalink、S3、NetRC、凭据作用域
    siphon-engine-http/      原生分段 HTTP：SegmentCoordinator、sidecar、镜像、健康度
    siphon-engine-stream/    HLS / DASH 解析 + SegmentAssembler（共用）
    siphon-engine-ed2k/      MD4、eD2K 哈希、TCP 客户端
    siphon-engine-bt/        librqbit 封装（BT / Magnet）
    siphon-engine-local/     本地导入（file:// 拷贝、data: URI）
    siphon-engine-external/  外部进程：curl + yt-dlp + gallery-dl + scp/rsync/sftp/NFS
    siphon-runtime/          组合根：九个引擎的 trait 适配 + DownloadManager
    siphon-api/              回环 REST + MCP + aria2 兼容 JSON-RPC + OpenAPI
    siphon-nm/               Native Messaging 网关 + 宿主清单安装器（两个独立二进制）
    siphon-cli/              命令行（独立二进制）
    siphon-ui/               egui 界面
  tests/                     集成测试 + shared/specs 用例对接
```

**命名隔离**（沿用 `rust/README.md` 规则）：crate 一律 `siphon-*` 前缀，二进制名 `siphon-rust` / `siphon-nm` / `siphon-cli`，**不得**与 `Siphon`（Swift）或 `Siphon.Core`（C#）同名。

**共享资源只读不复制**：`shared/specs/speed_limit_recent_cases.tsv`（三端共用规则用例）、`shared/i18n/keys.txt`（501 键）。Rust 实现必须跑同一份用例。

---

## 3. 移植方案：分阶段

每阶段结束时 `./scripts/verify.sh` 的等价 Rust 测试必须全绿才进下一阶段。

### 阶段 0：工具链与骨架 —— **已完成**

~~**当前阻塞项：本机 rustup 已装但没有任何 toolchain。**~~

已解决：toolchain 为 `rustc 1.100.1`（`aarch64-apple-darwin`）。

产出：workspace 骨架（edition 2024 / resolver 3 / MSRV 1.89）、`siphon-core` 的任务模型与五态状态机。**CI 三平台编译矩阵尚未建立。**

### 阶段 1：下载内核（最高优先级） —— **已完成**

`siphon-core` + `siphon-protocols` + `siphon-engine-http`。

验收标准对齐 macOS 现有测试 —— 全部通过：
- 分段续传 sidecar（fingerprint + skip）✅
- 动态分段 work-stealing ✅
- 令牌桶限速（全局 / 单任务 / 乌龟三档）✅ —— 并**修正了 Swift 版的 2× 放行 bug**（见实施记录）
- 校验和 + 完成尺寸策略（**零字节或截断不算成功**）✅
- 原子改名 `.part → final` ✅

### 阶段 2：流媒体与 P2P —— 已完成（5/5）

`siphon-engine-stream`（HLS/DASH）+ `siphon-engine-ed2k` + `siphon-engine-bt` + SSH 族（**以系统工具桥的形式落在 `siphon-engine-external`**）。

> 实际进度：`siphon-engine-stream` / `siphon-engine-ed2k` / `siphon-engine-external` /
> `siphon-engine-bt` / `siphon-engine-local` 全部完成并纳入 workspace，且已通过
> `siphon-runtime` 接进统一抽象层。**SSH 族与 NFS 改走系统工具桥**
> （`system_transfer.rs`：`scp` / `rsync` / `sftp` / `mount_nfs`），不引 `russh` ——
> 与 1.5.3 的「SFTP 用 russh」选型相比，这是**体积优先**的最终取舍：三个工具
> macOS 与主流 Linux 自带，省掉 1–2 MB 与 197 个传递依赖。代价：SFTP 靠 `sftp -b`
> 批处理（无细粒度进度）、且没有 `russh` 那样的可控重连。

HLS/DASH 的边界与 macOS 版保持一致：DRM 明确拒绝、`SAMPLE-AES` 拒绝、无 `EXT-X-ENDLIST` 判定为直播并轮询。

`siphon-engine-bt` 是**封装层**而非协议实现，按 1.5.3 节选定方案接入。验收标准：
- `siphon-engine-bt`：`librqbit` 承接 BT/magnet；覆盖 `getFiles` / `getPeers` / `getTrackers` / `setSeedRatio` / `setSeedTime` 的语义（现有 UI 的五页进度窗口与自动化依赖这些）
- **不移植 `Aria2Bootstrap`**（已决策不带 aria2c，见 1.5.4）：无进程管理、会话恢复、GID 收养逻辑；BT 状态持久化改由 `siphon-core` 统一管理
- **MSE 退化处置（必做）**：至少实现「live peer 长期个位数 + dead 占比过高」时的 UI 降级提示；阶段 2 内评估补 MSE 补丁的可行性（难点见 1.5.4）
- SSH 族 / NFS：**已改为系统工具桥**（`siphon-engine-external::system_transfer`），`scp` / `rsync` / `sftp` / `mount_nfs` 四个外部工具，不引 `russh`（体积优先，见上）
- Metalink：自写解析，输出镜像 + 校验和，喂给 `siphon-engine-http`
- WebDAV / FTP 目录展开：**已落地**（`siphon-protocols::listing` 解析 + `siphon-engine-external::lister` 的 PROPFIND / `curl --list-only` + 管理器编排）
- **必须重映射 `Aria2CompatRouter` 的 24 个方法语义**，保证 AriaNg / Motrix 接入不破；契约已固化到 `shared/contracts/aria2-rpc.v1.md`（见 4.5.2）

### 阶段 3：本地服务与集成

`siphon-api` + `siphon-nm` + `siphon-cli`。

**这部分的价值最高**：浏览器扩展（MV3，含 51 locale）已经写好，只要 Rust 版实现同样的 `127.0.0.1:17801` 契约与 4 字节小端长度帧的 Native Messaging 协议，扩展可以零改动复用。保留 aria2 兼容 JSON-RPC 端点也能白得 AriaNg/Motrix 生态。

### 阶段 4：界面

`siphon-ui`（egui）。按 MDM 契约重写：分类树 + 14 列任务表 + 工具栏 + 设置窗口 + 进度窗口 + 主题 + 缩放 + i18n。

### 阶段 5：打包与自更新

三平台安装包、签名、自更新。macOS 侧可复用现有 `scripts/make-dmg.sh` 的思路。

**进度**：macOS 打包与自更新**已完成**（2026-12-11）：

- **打包**（`rust/scripts/package-macos.sh`）：`.app` + adhoc 签名 + `--dmg` + `--zip`
  + 可回滚的 `/Applications` 安装；Info.plist 写入 `SiphonUpdateRepo` 与
  `SiphonUpdatePublicKey`，构建时把公钥烘进二进制。
- **自更新**（`rust/crates/siphon-update`）：GitHub Releases（Atom 优先、资产页
  无配额、REST 兜底）与自定义 JSON 源；HTTPS-only 地址策略、必填 SHA-256、
  Ed25519 发布签名、暂存包 bundle 身份与 `codesign` 校验、外部 helper 换包并
  可回滚；GUI 设置窗口「更新」分节与 CLI `update` 子命令共用同一实现。
- **发布工具**：`keys/update-public-key.txt`、`scripts/update-keygen.sh`、
  `scripts/update-feed.sh`、`siphon-update-sign`（`sign` feature，不进正式构建）。

Windows / Linux 安装包仍未开始（`siphon-update` 在这两个平台上只做检查，
安装返回明确的 "unsupported"，不会假装成功）。

---

## 4. 最小体积方案

### 4.1 现状基线（实测）

当前 macOS `.app` 共 **28 MB**：

| 部分 | 体积 | 说明 |
|---|---:|---|
| `Contents/MacOS/Siphon` | 13 MB | Swift 主二进制（`-Osize` + WMO + dead_strip） |
| `Contents/Frameworks` | 7.5 MB | **aria2 的依赖**（libcrypto 4.8 / libsqlite3 1.2 / libssl 1.0 / libssh2 0.26 / libcares 0.22 / libintl 0.21） |
| `Resources/aria2c` | 3.1 MB | 外部 BT 内核 |
| `Resources/AppIcon.icns` | 1.7 MB | |
| `Resources/BrowserExtension` | 1.0 MB | MV3 扩展 |
| `Resources/i18n` | 392 KB | 93 个语言文件 |
| `Resources/SiphonExtension.crx` | 236 KB | |

**关键观察：10.8 MB（38%）与 aria2 相关**（`aria2c` 3.1 MB + 其 6 个 dylib 7.5 MB）。这部分体积会转移成 Rust 依赖。

归属判定依据 `otool -L`：`Resources/aria2c` 依赖全部 6 个 bundle 内 dylib；而主程序 `MacOS/Siphon` **只用系统 `/usr/lib/libsqlite3.dylib` 与 `CryptoKit.framework`，不依赖任何 bundle 内 dylib** —— 因此这 7.5 MB 纯属 aria2 携带。（`libSiphonBridge.dylib` 96 KB 属应用自身，不计入。）

### 4.2 体积预算（估算，需实测验证）

| 组件 | 估算增量 | 依据 |
|---|---:|---|
| egui + eframe（glow 后端） | 4–6 MB | 社区实测 4–10 MB；`glow` 比 `wgpu` 小 |
| HTTP 栈 + TLS | 1–2 MB | `ureq` + `rustls`：rustls/ring 约 1 MB |
| librqbit（BT） | 3–6 MB | 33K SLoC + 完整 BT 协议栈，依赖树 35–98 MB 源码 |
| russh（SFTP/SCP） | 1–2 MB | 纯 Rust SSH，需 crypto backend |
| 压缩 / 加密 / 解析 | 1 MB | flate2、sha2、quick-xml、serde |
| **合计** | **10–17 MB** | **不携带 aria2c**（已决策，见 1.5.4） |

**与现状对比**：

| 方案 | 体积 | 说明 |
|---|---:|---|
| 现有 macOS 版（Swift + aria2c） | 28 MB | 基线 |
| **Rust 版（不带 aria2c）** | **10–17 MB** | **比现状小 39–64%**；`aria2c` 及其 6 个 dylib（10.8 MB）完全不打包 |

**结论：体积目标成立。** 代价是 BT 在加密 swarm 上的功能性退化（见 1.5.4），以及放弃 WebSeeds。

**未验证的变量**：librqbit 的实际链接体积（3–6 MB 是估算）。若实测超预期，可考虑把 BT 做成可选 cargo feature（不编进默认二进制）——但这会让「BT 不可用」变成默认状态，需谨慎权衡。

### 4.3 降低体积的具体手段

**编译配置**（必做）：

```toml
[profile.release]
opt-level = "z"
lto = true
codegen-units = 1
panic = "abort"
strip = true
```

**依赖选择**（每项都影响数百 KB 到数 MB）：

| 选择 | 体积影响 | 理由 |
|---|---|---|
| `ureq` 而非 `reqwest` | 省约 1–2 MB | 实测 ureq + native-tls 比 reqwest 小 33%；不引入 tokio 运行时 |
| `glow` 而非 `wgpu` | 省数 MB | wgpu 依赖树 34–73 MB 源码 |
| 不用 `clap` | 省约 0.5 MB | 手写参数解析 |
| 不用 `regex` | 省约 1 MB | 改用手写解析 |
| `native-tls` 而非 `rustls` | 省约 1 MB，但**有代价** | 见下方风险 |

**native-tls 的风险必须知情**：它把体积降到最低，但在 Linux 上需要 OpenSSL（`pkg-config` + 静态链接很麻烦，动态链接则破坏单文件分发），且 velopack 项目实测因此放弃了 native-tls。**建议：macOS/Windows 用 native-tls（走系统钥匙串与系统信任库），Linux 用 rustls。**用 cargo feature 区分，不要全局二选一。

**功能裁剪**：Linux 侧砍掉 DoH/DoT、PAC、系统代理读取、UPnP、多网卡绑定——这些在 Linux 上要么无等价物要么实现成本远高于收益。

### 4.4 与现有两端的共存方案（已决策）

**背景**：Rust 版开发期间，Swift 版（`/Applications/Siphon.app`，实测 0.6.4）仍在运行并占用固定资源。若两者同时运行且共用标识，会互相干扰。项目记忆已记录过「固定端口 + TCP-connect 探测连到残留进程造成假失败」的陷阱。

**实测的现有占用**：

| 资源 | 现有值 | 引用处 |
|---|---|---|
| REST 回环端口 | `127.0.0.1:17801` | 扩展 `background.js` 硬编码 7 处 |
| MCP 端口 | `127.0.0.1:17802` | `LocalAuthToken` |
| aria2 RPC 端口 | `6800` | `Aria2Bootstrap` |
| 偏好域 | `com.xinkeju.siphon.macos`（19 处）、`.network`、`.plugins.execution` | UserDefaults |
| 支持目录 | `~/Library/Application Support/Siphon`（11 处） | 持久化 |
| Native Messaging 主机名 | `com.xinkeju.siphon` | 扩展 `NATIVE_HOST` |

**决策：完全隔离命名空间，端口错位，扩展走 Native Messaging 免改。**

| 资源 | Rust 版取值 | 理由 |
|---|---|---|
| Bundle ID | `com.xinkeju.siphon.rust` | 与 `.macos` 隔离，可同机共存 |
| 二进制名 | `siphon-rust` | 沿用 README 规则 3 |
| REST 端口 | `127.0.0.1:18801` | **+1000 错位**，避开 17801/17802/6800 与 18765–18791 探测段 |
| MCP 端口 | `127.0.0.1:18802` | 同上 |
| 偏好域 | `com.xinkeju.siphon.rust` | 与 `.macos` 隔离 |
| 支持目录 | `~/Library/Application Support/SiphonRust` | 不污染现有数据 |
| NM 主机名 | `com.xinkeju.siphon`（**沿用**） | 见下 |

**为什么扩展可以零改动复用**（这是本方案的关键依据）：实测 `background.js` 的两条通道中，**Native Messaging 是首选**（注释原文：「preferred — the token is read by the gateway from a 0600 local file, no user setup needed」），Loopback HTTP 仅作回退且需用户手动粘贴令牌。

因此：Rust 版注册**同名** NM 主机 `com.xinkeju.siphon`，扩展无需改动即可通过首选通道工作。**但这带来一个前提**：同一台机器上只能有一个 Siphon 实例注册该 NM 主机 —— 若 Swift 版与 Rust 版同时安装，浏览器会连到后注册的那个。

**处置**：
1. Rust 版定位是「跨平台统一版」，**与 Swift 版是替代关系而非共存关系**。开发期共存仅用于对比验证。
2. NM 主机名冲突时，Rust 版启动应检测 `/Applications/Siphon.app` 是否存在并给出明确提示（而非静默抢占）。
3. Loopback 回退通道的端口变了（17801 → 18801），若用户依赖回退通道，需在扩展设置页手动改端口 —— 这是唯一需要用户介入的点，记入发布说明。

**构建隔离已核实**：`scripts/verify.sh` 与 `scripts/build-app.sh` **均无任何 `rust` 引用**，Rust 版不影响现有验证；`.gitignore:35` 已有 `rust/target/`。

### 4.5 依赖登记与共享契约（已决策）

#### 4.5.1 `third_party/upstreams.toml`：不新增条目

实测该文件的 schema 明确写着「This file records *ideas and algorithms*, not vendored source: **Siphon never copies upstream code into the build**」—— 它登记的是**借鉴对象**（含 `local_snapshot` 阅读副本与 `sha256` 钉住的 `reference_file`），不是 Cargo 依赖清单。

因此**不向其添加 librqbit / russh / russh-sftp**。理由：
- 三者是**直接链接的 Cargo 依赖**，不是「借鉴算法后自行实现」，不符合该文件语义；
- 该文件要求 `local_snapshot` 指向维护者的本地阅读副本，而这三个库不需要阅读副本；
- 依赖的许可证与版本由 `Cargo.toml` + `Cargo.lock` 权威记录，重复登记会漂移。

**`aria2` 条目对 Rust 版不适用** —— 已决策不携带 `aria2c`（1.5.4），Rust 版不再以独立进程调用它，也不分发 GPL-2.0-or-later 二进制。**该条目本身保留不动**（Swift 版仍依赖它，且它同时登记了 `AdaptiveURISelector` / `MirrorSelector` 的算法借鉴）。

**明确禁用清单**（不登记到 upstreams.toml，但必须在实现时遵守）：
- `balovess/aria2_rust`（GPL-3.0-or-later）—— 与 MIT 冲突，链接即传染；
- `myfreeer/ariax`（无许可证）—— 默认保留全部权利，法律上不可用；
- `goshitsarch-eng/gosh-dl`（MIT）—— 技术可用但采用率过低（149 下载/月、仅自身 CLI 依赖），只借鉴算法思路，不作为依赖。

#### 4.5.2 `shared/contracts/`：创建，并先提取 3 份关键契约

已落地：`shared/contracts/` 现有 6 份契约 —— `task-record.v1.json`、`sidecar.v1.json`、`state-machine.v1.md`、`aria2-rpc.v1.md`、`native-messaging.v1.md`、`automation-contract.v1.md`（提取记录见 2026-12-09 / 2026-12-10 / 2026-12-11 实施记录）。

**契约漂移由测试拦截**：6 份契约全部已绑定 —— 前 3 份由 `siphon-engine-http/tests/contracts.rs` 用 `include_str!` 绑定（字段集 / `state` 枚举 / 六态→五态投影与 `TaskRecord` / `Sidecar` / `DownloadState` 双向比对）；`aria2-rpc.v1.md` 由 `siphon-api/tests/contracts.rs` 绑定（24 方法名双向、版本号、gid 示例、状态映射）；`native-messaging.v1.md` 由 `siphon-nm/tests/contracts.rs` 绑定（帧格式与上下限、控制面路径、应答形状、失败文案、视频超时，以及 §6 的宿主名、两个扩展 ID、12 个浏览器与清单落盘位置）；`automation-contract.v1.md` 由 `siphon-api/tests/automation_contract.rs` 绑定（10 个 definition、校验器关键字、指纹公式、`idempotency_conflict` 错误码/文案、256 条上限）。契约一改，测试即失败，不再依赖人工逐字段比对。

| 契约 | 来源 | 为什么优先 |
|---|---|---|
| **aria2 JSON-RPC 兼容面** | `Aria2CompatRouter.swift`（316 行）+ `Aria2CompatMapping.swift` | **24 个方法**的语义是对外生态契约（AriaNg/Motrix 接入）。Rust 重写时若漂移，第三方工具静默失效。✅ 已固化为 `shared/contracts/aria2-rpc.v1.md` |
| **分段续传 sidecar 格式** | `HTTPDownloadEngine` 的 sidecar 读写 | 决定用户能否在 Swift 版与 Rust 版之间**迁移未完成的下载任务**。格式漂移 = 任务丢失 |
| **五态状态机 + 持久化 schema** | `MDM/ProductStatus.swift`、`DownloadStore` 持久化 | 三端状态语义一致的基础；也是 `shared/specs` 规则用例能复用的前提 |

提取方式：从 Swift 实现导出为平台中立格式（JSON Schema / TSV），**不复制 Swift 代码**。Rust 侧用 `serde` 反序列化后跑同一份用例，与现有 `speed_limit_recent_cases.tsv` 的做法一致。

> 这项工作的收益不限于 Rust 版：Windows（C#）端目前也没有这些契约的独立描述，同样靠阅读 Swift 代码对齐。

---

## 5. UI 选型：为什么是 egui

### 5.1 候选对比

| 方案 | 二进制体积 | 许可证 | 跨平台 | 无障碍 | 中文 IME | 结论 |
|---|---:|---|---|---|---|---|
| **egui / eframe（glow）** | 4–10 MB | MIT/Apache-2.0 | ✅ | AccessKit | ⚠️ 部分 | **选定** |
| FLTK-rs | ~1 MB | MIT（FLTK 本体 LGPL + 静态链接例外） | ✅ | 需额外 crate | ✅ | 体积最小但外观陈旧、无现代主题体系 |
| Slint | 3–8 MB | **GPL-3.0 / Royalty-free / 商用三选一** | ✅ | AccessKit | ✅ | **许可证与 Siphon 的 MIT 冲突** |
| Tauri | 3–10 MB | MIT/Apache-2.0 | ✅ | 最佳 | ✅ | 依赖系统 WebView，非纯 Rust，内存 30–100 MB |
| iced | 8–17 MB | MIT | ✅ | ❌ 缺陷 | ❌ 不支持 | 体积大、IME 缺失 |
| objc2 + AppKit | 最小 | MIT | ❌ 仅 macOS | ✅ | ✅ | **与「跨平台三端」决策冲突** |

### 5.2 选定 egui 的理由

1. **许可证干净**：MIT/Apache-2.0，与 Siphon 的 MIT 兼容。Slint 的 GPL-3.0 选项会迫使整个 Rust 版 GPL 化（除非走 Royalty-free 许可并强制带 `AboutSlint` 归属组件），这是许可证层面的实质风险。
2. **体积符合你的「均衡」选择**：4–10 MB 落在你选的区间内。
3. **有同类先例**：`misterdownloadmanager`（MDM，Siphon 的产品契约来源）正是用 egui 0.37 + glow 实现同类下载器界面，证明这条路可行。
4. **生态成熟**：crates.io 下载量第一的 Rust GUI，eframe 0.37（2026-10）/ 0.38（2026-12）。

### 5.3 egui 的已知代价（必须接受）

- **外观不是 macOS 原生**：没有 Liquid Glass、没有 SF Symbols、没有系统控件。10 套主题与 100–200% 缩放要在 egui 里自建。
- **14 列任务表要自建**：egui 没有保留状态的表格控件，列宽持久化、拖拽重排、每列过滤都要手写。
- **IME 支持不完整**：中文输入法在 egui 下有已知问题（MDM 为此专门 fork 了 egui/winit）。如果中文输入是硬需求，需要预留 fork 或打补丁的时间。
- **无障碍依赖 AccessKit**：屏幕阅读器支持是实验性的。

---

## 6. 风险与未决项

| 风险 | 影响 | 缓解 |
|---|---|---|
| **librqbit 体积超预期** | 破坏「最小体积」目标 | 阶段 2 先测体积，超标则考虑 BT 作为可选 cargo feature（不编进默认二进制） |
| **librqbit 无 MSE 协议加密（已接受）** | **公网加密 swarm 明显掉速：实测 168 peer 中 147 连接失败、速度 <1 MB/s；加密 peer 占比高的大种子可能长时间无速度** | **已决策不带 aria2c 回退，以体积优先**。处置见 1.5.4：① 阶段 2 评估补 MSE 补丁（难点：librqbit 出站唯一路径是裸 `TcpStream::connect`，可能需 fork）；② **必做** UI 降级提示，避免用户面对「0 速度」而无解释 |
| **BT 补丁可能需 fork librqbit** | 维护成本上升；上游 9.x 迭代时需持续 rebase | 阶段 2 先验证能否在连接层拦截；优先向上游提 PR（rqbit 已有 issue #617 请求 RC4 支持）。若必须 fork，在 `upstreams.toml` 登记 |
| **librqbit 无 WebSeeds（BEP 17/19）** | Internet Archive / Academic Torrents 类种子不可用 | 记录为已知边界，UI 明示；不承诺 |
| **NM 主机名与 Swift 版冲突** | 同一台机器只能有一个 Siphon 注册 `com.xinkeju.siphon`；浏览器会连到后注册者 | 两者是**替代关系**，开发期共存仅用于对比；Rust 版启动应检测 `/Applications/Siphon.app` 并明确提示，不静默抢占。见 4.4 |
| **Loopback 回退端口变更** | 依赖 `17801` 回退通道的用户需手动改端口（扩展首选通道是 Native Messaging，不受影响） | 记入发布说明；仅影响未使用 NM 通道的用户。见 4.4 |
| **误用 aria2 Rust 重构** | 许可证污染或法律风险 | `aria2_rust`=GPL-3.0（链接即传染）、`ariax`=无许可证（默认保留全部权利）。**两者一律不得链接**；`gosh-dl`=MIT 但采用率过低，只借鉴算法不作为依赖。见 1.5.2 |
| **丢失 aria2 RPC 兼容** | AriaNg / Motrix 生态接入失效 | 保留 `Aria2CompatRouter` 的 24 个方法语义，改为映射到新引擎。见 1.5.1；✅ 契约已固化到 `shared/contracts/aria2-rpc.v1.md` |
| **跨端契约缺失** | 三端行为漂移；Swift↔Rust 未完成任务无法迁移 | 创建 `shared/contracts/`，阶段 1 前先提取 3 份契约。见 4.5.2 |
| **egui 中文 IME** | 中文用户输入受影响 | 参考 MDM 的 egui/winit fork；或阶段 4 前先做 IME 验证 |
| **Linux 功能缺口** | 三端能力不对等 | 明确记录 Linux 侧砍掉的能力，不做虚假承诺 |
| **无 Rust toolchain** | 阶段 0 阻塞 | `rustup default stable` |
| **借鉴许可合规** | FluxDown=AGPL-3.0、MDM=GPL-3.0、gopeed=GPL-3.0 | **只借鉴算法思路，不复制源码**；沿用现有 `third_party/upstreams.toml` 登记流程。librqbit=Apache-2.0、russh/russh-sftp=Apache-2.0、egui=MIT/Apache，可安全链接 |
| **与现有两端功能重叠** | 三套客户端维护成本 | Rust 版定位为「跨平台统一版」，不追求与 macOS 版功能全等 |

### 明确不做

DRM（Widevine/FairPlay/SAMPLE-AES/ClearKey）、Usenet/NNTP、BT v2/WebTorrent、HTTP/3、网盘私有协议、eD2K Kad DHT、进程级插件沙箱。理由与 `docs/PROTOCOLS.md` 一致。

---

## 7. 下一步

按依赖顺序排列。工具链、workspace 骨架、`siphon-core` 任务模型与 4 份跨端契约均已完成，下列为剩余项。

1. **完成 `siphon-engine-bt`（进行中）**：接 librqbit 9.1，覆盖 `getFiles` / `getPeers` / `getTrackers` / `setSeedRatio` / `setSeedTime` 语义；完成后加入 workspace 并跑全量测试。
2. **`siphon-engine-ssh`**：russh + russh-sftp 承接 SFTP；SCP 仍走系统 OpenSSH（`.ssh` transport 不变）。
3. **librqbit MSE 实测 spike**：用真实加密 swarm（Win11 镜像类磁力）跑 librqbit 9.1.0，量 live/dead peer 比与实际速度。
   **目的已随决策改变**：不再是「决定要不要回退」（已定为不回退），而是**量化退化幅度** + **验证能否在连接层补 MSE**（难点见 1.5.4）。这决定阶段 2 的工作量是「加个 UI 提示」还是「fork librqbit」。
4. **体积 spike**：空壳 egui + ureq + librqbit + russh，量出真实二进制体积，验证 10–17 MB 预算（见 4.2）。若 librqbit 显著超预期，需重新权衡是否把 BT 做成可选 cargo feature。
5. ~~**阶段 3 补契约绑定**：实现 `siphon-api` 时把 `aria2-rpc.v1.md` 的 24 个方法绑进测试~~ **已完成**（`siphon-api/tests/contracts.rs`，2026-12-10）。
6. **CI 三平台编译矩阵**：当前仅有本机 `aarch64-apple-darwin`。

依赖接入按 1.5.3 执行（`Cargo.toml` + `Cargo.lock` 记录许可证与版本）；**不修改 `third_party/upstreams.toml`**（理由见 4.5.1），但遵守其中的明确禁用清单。

---

## 附：数据来源

- 代码分类：对 `macos/Sources/Siphon` 248 个文件按 import 与平台 API 调用机械统计
- 协议归属：`Models/Protocols.swift` 的 `DownloadProtocol.transport` 逐项核对
- aria2 依赖面：对外 RPC 24 个方法（从 `Aria2CompatRouter.listMethods` 常量逐项提取）+ 引擎侧调用 12 个 + 38 个 CLI flag
- 体积基线：`build/Siphon.app` 实测；aria2 归属由 `otool -L Resources/aria2c` 与 `otool -L MacOS/Siphon` 对比判定
- 共存资源占用：`grep` 统计端口（17801/17802/6800）、偏好域（`com.xinkeju.siphon.*`）、支持目录；扩展通道优先级读 `macos/Resources/BrowserExtension/background.js` 头部注释
- 依赖体积、下载量与许可证：crates.io / lib.rs（2026-12 查询）
- 许可证核查：直接抓取 `raw.githubusercontent.com` 的 LICENSE 原文与 `Cargo.toml` 的 `license` 字段（`ariax` 根目录 8 种常见许可证文件名全部 404）
- `upstreams.toml` 语义：读文件头 schema 注释（「records *ideas and algorithms*, not vendored source」）
- `shared/` 现状：2026-12-09 提取契约后为 `specs/` + `i18n/` + `contracts/`（当时 4 份；2026-12-10 新增第 5 份 `native-messaging.v1.md`）
- MSE 缺口实测：FluxDown issue #341（librqbit 8.1.1，Win11 镜像磁力，168 peer / 147 失败）
- 竞品参考：`../FluxDown-main`（AGPL-3.0）、`../misterdownloadmanager-main`（GPL-3.0）的 Cargo.toml 与 workspace 结构

---

## 实施记录

### 2026-12-12：界面重做（设计系统 / 分类图标 / 四个窗口打磨）

**起点是一张截图**：界面全是 egui 默认控件，工具栏一排灰图标，文件名前是一个
空心方框，后端已有的优先级、队列、BT 文件选择、落点信息一个都没露出来。

**先修数据，再修皮肤。** 三个"看起来是 UI 问题"的缺陷，根因都在契约层：

| 现象 | 真因 | 修法 |
|---|---|---|
| 分类列全显示 `main`，侧栏分类计数恒为 0 | `TaskView` 没有 `category`，视图被投影成队列名 | `TaskView`/`/tasks` 增加 `category`；记录为空时按扩展名推导 |
| 速度列永远是 `0 B/s` | `view_of` 把 `speed` 写死为 0（记录不存速度） | 控制面加 `SpeedMeter`：两次快照差 / 时间差，<50 ms 采样不算 |
| 详情显示"尚未确定落点"，按钮全灰 | `/tasks` 刻意不返回 `destination` | 详情按 id 取完整体（`face.task`），与列表同节奏刷新 |

**添加对话框原本是摆设**：`start_paused` 写成 `later`、分类/队列选项后端不读。
本轮让 `AddRequest::options()` 真正转发 `category` / `queue` / `paused`，并在
`add_url` 落到 `TaskRecord`（`paused` 直接以暂停态入库，调度器不会拉起）。
`add_request` 抽成纯函数并加断言，防止字段名再次写错。

**视觉层**：

- `theme.rs`：深浅两套配色令牌（新增 violet / teal 两个识别色）、8px 网格间距、
  字号阶梯、卡片/浮层/胶囊样式；`set_style_of(Light/Dark)` 两份都写，避免跟随
  系统切换时被默认样式盖回去。
- `icons.rs`：12 枚手绘矢量图标扩到 19 枚（Music/Archive/Doc/Code/Contrast/Moon 等），
  零字体体积；图标按钮 28→30 px。
- 任务表：分类色块图标（24 px 淡底 + 13 px 图形）、状态胶囊、进度条、优先级
  徽标、可排序表头、Shift 按可见顺序连选、右键菜单、空态引导。
- 工具栏分组 + 竖分隔线；状态栏把 REST/MCP 收进"控制面"弹层（可复制），
  并补"暂停"计数；侧栏底部改为累计下载量（不再与状态栏重复显示速度）。
- 设置窗口分节（常规 / 更新）+ 分隔线 + 主按钮；更新源下拉与字段标签统一。

**验证证据**：

- 1177 项测试全绿（+21：UI 42、api 84、runtime 134 中的新增项），clippy 0 警告，fmt 干净。
- 真机截图逐项核对：主界面（6 条任务：2 下载中 / 2 暂停 / 2 完成）、详情窗口
  （落点显示真实路径）、添加对话框（分类/队列下拉 + 保存位置）、设置窗口、
  队列窗口、深色主题。
- release 7.99 MiB（+0.11 MiB），zip 7.18 MiB；已装入 `/Applications/Siphon Rust.app`，
  `/ping` 与鉴权 `/tasks` 正常。

**仍未做**：列表内 hovers 行内快捷按钮、i18n、Windows/Linux 安装包。


### 2026-12-11：自更新（检查 → 校验 → 替换 → 重启）

**为什么值得单独一个 crate**：更新是唯一会**替换可执行文件**的功能，它的信任
链、失败语义、可测性都不能塞进 UI 或控制面。`siphon-update` 因此按「纯策略 /
网络 / 文件」分层，每一层都能单独断言：

| 模块 | 可测方式 |
|---|---|
| `version` / `source` / `signature` | 纯函数，固定向量（含 RFC 8032 与真实发布签名的 feed） |
| `digest` / `bundle` | 临时目录 + 真实 `codesign` / `ditto` / `zip` |
| `install` | 真实 helper 脚本干跑：换包成功、复制失败回滚 |
| `checker` | 本地构造的应用包走完 `prepare`（除下载外的全部步骤） |

**四条硬性约束**（详见契约 §1）：HTTPS 公网地址；SHA-256 按落盘字节重算；
自定义源必须 Ed25519 签名（内置公钥）；暂存包必须同 bundle id / 可执行名 /
签名身份。任何一条不过就停在原地。

**两个只有真跑才会发现的问题**：

1. **同仓库两条产品线**。Rust 版默认读 `XINKEJU/Siphon`，而该仓库的 `latest`
   是 Swift 版的 `v0.6.4`。没有资产筛选时，0.1.0 会「发现新版本 0.6.4」并下载
   Swift 版 zip。加 `asset_hint = "rust"`（只接受资产名含 `rust` 的包）后，
   实测 `siphon-cli update check` 输出「已是最新版本（0.1.0）」—— 不误报，也
   不会白下载一次注定被 bundle 校验拒绝的包。
2. **GUI 安装后必须让进程退干净**。helper 靠 `kill -0 <pid>` 判断何时能换包；
   若 UI 只是隐藏窗口而不退出，helper 会等满 180 秒后放弃。这里的做法是
   `ViewportCommand::Close` → `run_native` 返回 → `main` 结束，进程退出。

**实测证据**：

- 打包产物：`Siphon Rust-0.1.0.zip` 7.51 MiB，解包后 `codesign --verify --deep
  --strict` 通过；Info.plist 含 repo 与公钥。
- 发布闭环：`update-feed.sh` 生成带签名的 `latest.json`，`siphon-update-sign
  verify` 回读判定「签名有效」。
- GUI 启动检查：把 `lastCheckEpoch` 改到 8 小时前再启动，5 秒后落盘时间戳
  变为当前（证明「检查 → 网络 → 落盘」整条链路真的执行了，且限速生效）。
- CLI 保护：无 `--yes` 退出 3；应用在跑时拒绝安装并说明原因（退出 3）。
- 体积：主二进制 7.88 MiB（+0.08 MiB，含 ed25519 验签与更新逻辑）。


### 2026-12-11：阶段 5 起步——macOS 打包与安装

- **目标**：用户「打包安装」。产出一个能装、能从 Finder 启动、与已装 Swift 版互不干扰的 Rust 版 app。
- **脚本**：`rust/scripts/package-macos.sh`，四个动作可组合：默认产出 `dist/Siphon Rust.app`；`--dmg` 出 `Siphon Rust-<版本>.dmg`；`--install` 装到 `/Applications`（旧版先 `mv` 到临时目录，复制失败则回滚）。
- **与 Swift 版脚本的本质差异**：Swift 版 `scripts/build-app.sh` 要捆绑 aria2c、relink Homebrew dylib、带 SwiftBridge、重新打包 CRX；Rust 版**全都不需要**——二进制自带全部引擎，`otool -L` 只链系统框架，所以没有 Frameworks 目录，脚本不到 170 行。
- **命名隔离**（照 §4.4 已定取值）：`Siphon Rust.app` + `com.xinkeju.siphon.rust` + `SiphonRust` 数据目录 + 回环 18801/18802（Swift 版 17801），**可同机共存**。URL scheme 默认不注册（避免两版争抢 `siphon://`），`SIPHON_RUST_SCHEMES=1` 才注册 `siphonrust://`。
- **踩到的坑**：
  1. bash 3.2 把 `$VERSION）` 里的全角括号吃进变量名 → `VERSION�: unbound variable`。修法：中文紧邻处一律 `${VAR}`。
  2. 首次自检误判「app 没起来」：查了 17801（实际 18801），且 `lsof -p PID -iTCP` 多条件默认是 **OR** 不是 AND（该加 `-a`），一度以为进程无监听。实际 `open` 后 <1 s 就绑好 18801/18802。
- **实测**：app 约 11 MB，dmg 7.4 MB；dmg 挂载后 `codesign --verify --deep --strict` 通过、`Applications` 软链存在；`/ping` → `{"app":"Siphon","ok":true}`，`/tasks` 无鉴权 401 / 带令牌空列表，`siphon-cli status` 自动读 0600 令牌成功；`--no-bt` 与默认 BT 两种启动路径均 0 秒就绪。
- **未做**：Developer ID 正式签名与公证（脚本已留环境变量）、自更新、Windows/Linux 安装包。

### 2026-12-11：阶段 4 补齐——设置窗口 + 进度详情窗口

- **目标**：阶段 4 契约（`§5`：分类树 + 任务表 + 工具栏 + 设置窗口 + 进度窗口 + 主题 + 缩放 + i18n）里，上一轮只做了分类树 / 任务表 / 工具栏 / 主题 / 缩放，缺设置与进度两个窗口。本轮补齐；i18n 因 93 个语言文件的体量单列，仍不做。
- **设置窗口**：`views/settings.rs` 呈现后端 `ConfigView` 四项（下载目录 / 全局并发 / 限速 / 冲突策略）。冲突策略只读展示——Rust 侧固定 `rename`，做成可编辑等于承诺做不到的功能。`model::build_config_patch` 只下发**用户真改的字段**：目录相同不下发（避免无谓建目录）、并发校验 `>= 1`、限速空串是「显式解除」而非「不改」。`app::save_settings` 调真 `ControlBackend::set_config`，把 `ConfigOutcome.notes`（如「全局并发 7 不会让队列 main 多跑」）原样显示——这正是 notes 通道存在的意义，绝不静默吞掉。
- **偏好分流**：新增 `preferences.rs`，只存主题/缩放到 `data_dir/ui-preferences.json`，**不进控制面**（REST/MCP/浏览器扩展不该看到客户端外观）。写盘用「临时文件 + rename」原子替换，进程被强杀最多留 `.tmp`；读失败 / JSON 损坏 / 字段缺失都回默认值，外观丢了不阻止启动；`zoom` 非法值 clamp 到 0.5–2.0。与后端 `tick()` 共用 500 ms 合并节奏，值不变不写盘。
- **进度详情窗口**：`views/detail.rs` 展示 `TaskView` 全字段（状态/分类/下载量/总量/速度/ETA/连接数/优先级/保存位置/id） + 进度条 + 错误；BT 任务按需取 `face.torrent(id)` 展示文件列表 / 上传量 / 分享率 / 做种者。 **`live:false` 如实标注**「BT 会话已重启，文件列表不可用」，不编空清单冒充。工具栏「详情」按钮仅在单选 1 项时可用，任务表双击文件名直接打开。
- **验证**：UI crate 11 → **20 项测试**（新增偏好读写 4 项、patch 校验 3 项、UTF-8 截断 1 项、真后端设置往返 1 项）。集成测试 `settings_round_trip_reaches_the_real_backend` 第一次跑就抓到「全局并发 7 > 队列上限 4」会返回 notes——证明 notes 通道在真后端确实工作，改测干净路径（并发 3）后通过。全 workspace 测试 / clippy / fmt 干净；体积 7.80 MB（仅 +16 KB，未引入新依赖）。

### 2026-12-11：egui 桌面 UI（跨平台，体积/性能达标）

- **目标**：用户要求「跨平台、体积小、性能强」的 UI。复用 §5 已完成的选型论证（egui / eframe + glow），不动后端语义。
- **依赖纪律**：`eframe 0.38` 显式 `default-features = false`，只开 `glow` / `accesskit` / `clipboard` / `default_fonts` / `links` / `wayland` / `x11`，**关掉 wgpu**（其依赖树 34–73 MB，是体积超标的唯一主因）；额外开 `system_fonts` —— 中文用户的硬需求，否则 egui 默认字体下界面全是豆腐块。`rust-version = 1.95` 只在本 crate 抬高（eframe 0.38 的 MSRV），不拖累其余 crate 的 1.89。
- **同进程接线**：把 `siphon-app::boot` 拆出 `start() -> Runtime` 与 `run()`；GUI 与无界面宿主共用同一套令牌落盘 / 管理器 / REST + MCP 双监听 / 幂等持久化 / 周期落盘逻辑。GUI 启动后 `/ping` 免鉴权、`/tasks` 需鉴权返回 401 已用真进程验证 —— 不会出现「开了界面浏览器桥就断」。
- **绘制层**：`views/`（侧栏分类树 / 任务表 / 工具栏 / 状态栏 / 添加与删除确认对话框）＋ 可单测的纯逻辑层 `format`（体积/速度/ETA/状态与分类中文名）和 `model`（分类/关键字过滤、四键排序、多选）。慢操作 `add` 放后台线程经 channel 回传并 `request_repaint`，不阻塞 UI 帧；500 ms 定时刷新任务表。亮暗主题与 100–200% 缩放仅在值变化时应用，避免每帧 `set_visuals` / `set_zoom_factor` 的无谓开销。
- **体积实测**：`cargo build --release --bin siphon` → **8,165,168 字节（7.79 MiB）**，profile 已 `opt-level="z"` + `lto` + `codegen-units=1` + `panic="abort"` + `strip=true`；`otool -L` 仅链接系统框架（AppKit / OpenGL / CoreText 等），无捆绑第三方 dylib。显著低于 §4.2 的 10–17 MB 预算。
- **验证**：11 项 UI 测试（10 单测 + 1 真进程后端接线）全绿；真机启动 PID 存活且 REST 对外可用；workspace 全量测试、`clippy`、`fmt` 干净。测试中途磁盘耗尽（仅剩 116 MB），清理 12 GB 可重建的 `target/debug` 缓存后恢复。

### 2026-12-11：自动化契约收口到 100%（运行时校验器 + 幂等层）

- **目标**：进度表最后一项「进行中」的后端工作。`schema.rs` / `openapi.rs` 此前只生成文档，缺两处真实语义 —— Swift `AutomationSchema.validate` 的运行时校验器（CLI/REST/MCP 按同一份文档校验）与 `AutomationIdempotency` 的 `Idempotency-Key` 幂等重放（浏览器在不可靠网络上重试 POST 时会重复建任务）。
- `schema.rs`（新 `validate` / `schema_for`）：轻量 JSON Schema 校验器，覆盖 `object/string/integer/boolean/array` 与 `required`/`additionalProperties`/`properties`/`minLength`/`format(uri,uuid)`/`enum`/`minimum`/`maximum`/`items`，语义对齐 Swift，不引 `jsonschema` crate（体积预算 §4.2）。补齐 Swift 有而 Rust 漏掉的 `listQuery` / `speedLimit` definitions；`taskID.id` 保留 `minLength:1`（Rust id 非 UUID，是有意差异，见新增契约 §1）。修复「类型不符时 `as_*()?` 被当成无错误」的校验器漏洞。
- `idempotency.rs`（新）：`SHA256("<METHOD> <path>\n<body>")` 指纹（与 Swift 逐字节一致）、`Lookup{Miss,Conflict,Hit}`、只缓存 `ok:true` 应答（客户端修正后可重试）、256 条按写入顺序淘汰、可选持久化（0600 + 原子 rename，坏文件忽略不阻断启动）。
- `control_server.rs`：`ControlConfig` 注入 `Arc<Idempotency>`（默认内存态，向后兼容），socket 层在鉴权后、dispatch 前做幂等查询（Hit 回放 / Conflict 回 409 `idempotency_conflict`），成功后录制。`siphon-app` 启动时绑定数据目录 `automation-idempotency.json` 并加载，重启后重试仍命中。
- `shared/contracts/automation-contract.v1.md`（新第 6 份契约）+ `siphon-api/tests/automation_contract.rs`：`include_str!` 绑定版本、10 个 definition、校验关键字、指纹公式、错误码/文案、256 上限；socket 层端到端用计数后端断言「回放与冲突不再执行业务」。
- 回归中抓到并修复一处真实 bug：幂等录制的 `ok:true` 字节匹配误写 `windows(7)`（标记长 9 字节），导致录制从未发生 —— 单元测试全绿但端到端计数暴露，故保留双层测试。

### 2026-12-11：控制面 / CLI / 浏览器桥收口到 100%（无界面宿主）

- **目标**：前端（egui）先不动，把后端三条线真正能跑起来。此前 `siphon-app` 只有一个 `Cargo.toml`（连 `src/main.rs` 都没有、也没进 workspace），REST / MCP / CLI / NM 各自可测却没有一个进程把它们组合起来，`/video/info` 也只有默认「不支持」实现。
- `siphon-app`（新 `boot.rs` + `main.rs`，入 workspace）：0700 数据目录 + 0600 令牌（复用 `local_auth` 的读写规则，拒绝 symlink）；`DownloadManager::open` 注入真实 `HttpFetcher`；`default_registry` 带上 `BtDriver`，**BT 初始化失败只降级不阻断启动**；REST 18801 / MCP 18802 共用同一令牌，端口可由参数或环境变量覆盖；1 秒 `tick()` 合并落盘。
- `siphon-cli`：`HttpTransport::from_env` 在 `SIPHON_TOKEN` 缺省时自动读数据目录的 0600 `local-api-token`（与网关同源），显式空串仍表示「不带令牌」。无 UI 环境下 CLI 开箱即用。
- `siphon-engine-external/resolver.rs`（新）：对齐 Swift `YtDlpResolver.resolveForDownload`，`yt-dlp -J --no-warnings --playlist-items 1:50`，解析单视频 / 前 50 条播放列表，输出 `pageUrl` + 画质选择器；容器扩展名按 H.264+AAC→mp4、其余→mkv 的规则预估；32 MiB 输出上限。
- `ControlFace::video_info` 接上解析器，并先查引擎能力位（没注册 yt-dlp 就算机器上有二进制也报「没有解析能力」）；`/browser/video` 的 `quality` 不再被丢弃，映射成 `TaskRecord.ytdlp_format` 的 `-f` 表达式。
- `/rules` 的「扩展连过」记录收紧为只在 `hello:true` / `rules:true` 时落盘（此前带 UA 的普通探测也会记成一次安装），与 Swift 一致。
- 回归：新增 `siphon-app/tests/smoke.rs` 真进程端到端（启动宿主 → 探针免鉴权 / 其余 401 → REST 配置真改 → MCP 卡片与鉴权 → CLI 跨进程调用），总测试 927 → **1032**；clippy 0 警告、fmt 干净。

### 2026-12-11：引擎抽象层与任务存储（此前最关键的欠账）

- **问题**：五个引擎各用自有请求/进度类型，互不相通；`TaskStore` 只是 trait，唯一实现是进程内 `InMemoryStore`；`site_adapters` / `playlist` / `metalink` / `pac` 在 `siphon-protocols` 之外**零调用者**。三者合起来意味着「按 URL 选引擎、统一暂停、统一限速、重启恢复」全都做不到。
- `siphon-core/src/engine.rs`（新增）：`EngineTask`（运行时视图，从 `TaskRecord` 构造）、`EngineProgress` / `EngineOutcome` / `SegmentView`、`EngineSink`（progress / finished / failed / stopped）、`EngineHandle`、`Capability` 位集（9 项对齐 Swift `EngineCapability`）、`DownloadEngine` trait、`EngineRegistry`（**注册顺序即路由优先级**）。形态选 `submit → 句柄 → 回调` 而非阻塞函数，因为 BT 是会话式、其余是一次性。
- `siphon-core/src/store.rs`（新增）：`tasks.json` + 三代备份（`.bak` / `.bak2` / `.bak3`）+ 写入闸门（读不出就归档为 `.unreadable-<秒>`，归档失败则整场封笔不予写入）+ 原子写（tmp + rename）+ 合并写入（由 tick 统一触发）。新增 `tasks.json.count` 记录上次成功保存条数，用来区分「主文件被异常写空」与「用户自己删空」——这是 Swift 版靠 UserDefaults 基线解决的问题。
- 恢复语义照搬契约：`restored_state()` 把非终态降为 `paused`，唯一例外是未到点的定时任务保持 `pending`。**`error` 不是终态**（契约 §1.2 只认 completed/removed），因此也降为 paused，错误文案留在行里。
- `siphon-core/src/scheduler.rs`（新增）：全局/队列槽位、任务与队列双优先级排序（稳定排序保创建顺序）、`sequential` 队列、队列缺失回退默认队列、boost 单任务独占、`startAt` 由调用方谓词过滤；`effective_global_limit`（手动 ∩ 乌龟，含「只在用电脑时」）与 `effective_task_cap`（队列份额均分，至少 1 字节/秒）逐条对齐 Swift `SpeedPolicy`。
- **给 HTTP 引擎补取消**：`DownloadRequest.cancel` 是**字段**而非参数，所以既有调用点与测试零改动；worker 取活前与读循环各检查一次，取消时 `return Err(Cancelled)` 而**不是 break**（break 会把半截分段 `complete_part` 标记完成，续传就会跳过缺失尾部）。取消不记源健康度、不触发换源、不参与完成判定。
- `siphon-runtime`（新增 crate）：`BlockingDriver`（HTTP / HLS-DASH / eD2K / curl 共用，pause = 置标志并 **join 线程**后才返回）+ `BtDriver`（会话式，250 ms 轮询快照）+ `DownloadManager`（任务表 + 调度 + 引擎粘合）。
- **管理器三段式锁**：锁内决策 → 锁外 `submit`（回调可自由进来）→ 锁内按 id 回写且**只在该任务仍为 pending 时写**。少了第三段的检查，用户在这几微秒里暂停/删除的任务会被改回 active。
- 能力边界诚实化：`default_registry` 不注册 SFTP/SCP/rsync/SMB/NFS/AFP、不注册本地文件与播放列表引擎，因此 `can_accept` 对这些协议返回 `false`（浏览器接管前能拿到诚实的「不接受」）。~~eD2K 不声明 `PerTaskLimit`（限速仍空实现）~~（2026-12-11 补上）；任何引擎都不声明 `GlobalLimit`（全局限速靠上层把 `min(全局, 单任务)` 折叠进任务）。
- 测试：core 由 72 增至 123（引擎层 11、存储 16、调度 24）；runtime 20（6 单测 + 14 端到端：提交/完成/失败/并发上限/暂停恢复/移除/区分取消与错误/完成不覆盖错误/重启降级/写入合并/限速折叠/定时）。合计 614 → **686**。
- 未做：全局限速仍是「上层折叠」而非引擎级令牌桶；~~运行中热改单任务限速不支持~~（2026-12-11 补上，见实施记录）。~~`site_adapters` 未接预解析~~、~~管理器无「按 URL 加任务」入口~~（均由后续两条实施记录补齐）。仍缺：HTTP 引擎的远端文件名探测（`remote_filename::suggested_name` 需要一个 `RangeProbe` 实现，接上后可在 URL 无文件名时拿到 `Content-Disposition` 里的真名）。

### 2026-12-11：站点适配器接入预解析阶段

- **位置**：`siphon-protocols::normalizer`（即 Swift `URINormalizer` 的对应层）。`http` / `https` 输入先过 `site_adapters::resolve`：认领 → 解析成直链 + 头部 + 元数据；未认领 → 原样透传；**认领但解析失败 → 报错**（`NormalizeError::SiteAdapter`），不再排一个注定下回 HTML 的任务。
- **I/O 仍然只在 trait 后面**：适配器要的 `PageFetcher` 由 `Fetcher` 桥接（`SitePage`）。`Fetcher` 新增带默认实现的 `fetch_bytes`（默认走 `fetch_text` 转字节），因此既有实现零改动；真实实现 `siphon_runtime::HttpFetcher` 覆盖它，保住原始编码。
- **直链不再抓页面**：同一主机既有页面也有直链端点，Swift 版对直链也会先抓一遍页面（`SiteAdapterHTTP.fetch` 无大小上限 = 把整个文件读进内存）。新增 `AdapterId::is_direct_download`：`drive.usercontent.google.com`、`download*.mediafire.com`、`archive.org/download/...` 三个有把握的形状直接透传；判不准的仍走解析。
- **合并规则**：适配器产出的头叠加在调用方 option 之上（同名键以适配器为准，它知道该站点要什么）；用户独有的 `cookie` / `authorization` 适配器不产出，原样保留。`origin` 始终是用户粘贴的原文 —— 直链会过期，重试要重新解析。
- **真实抓取器** `siphon-runtime/src/fetch.rs`：ureq + 10 s 连接 / 20 s 读超时、默认桌面 UA（调用方可覆盖）、**16 MiB 响应上限**（多读 1 字节判定超限，不把大文件读进内存）、非 2xx/3xx 一律错误。
- 测试 686 → **699**：protocols 233 → 242（直链形状、直链不抓取、Drive 页面 → 直链 + Referer + 文件名、同键覆盖、认领失败报错、状态码与传输失败分开报、未认领 host 不透传抓取、播放列表条目同样过适配器），runtime 20 → 24（9 单测 + 14 端到端 + 1 doctest：默认 UA、调用方 UA 优先、404 是状态错误而非正文）。

### 2026-12-11：`DownloadManager::add_url`（把预解析接进任务表）

- **链路**：`normalize`（站点适配器 / 播放列表 / Metalink）→ 命名与落点 → 入表 → 调度。一个输入可产出多条任务（M3U、Metalink、Gofile 多文件），返回新建 id 列表。
- **三段锁用法**：锁外归一化（会发网络请求，绝不能持锁）→ 锁内「协议可行性预检 + 命名/落点/建记录」（不碰引擎）→ 锁外 `start_pending`。预检先跑完整批，避免「一半进表、一半报没有引擎」。
- **命名**（`siphon-runtime/src/naming.rs`）：名字来自远端（`og:title`、`Content-Disposition`、URL 末段），一律净化——路径分隔符与 NUL 换 `_`、控制字符丢弃、尾部点/空格删除、整名全是点时拒绝、Windows 保留名加 `_`、按字符截断到 180（不切坏 UTF-8）。数字与百分号编码的中文名由 `Uri::last_path_component` 解码。
- **落点**：`a.zip` → `a (1).zip` → `a (2).zip`；比较用**小写路径**（macOS/Windows 默认大小写不敏感），并同时看磁盘已存在文件与「本轮已分配」集合——只看磁盘会在并发 `add_url` 时撞名。
- **id**：`<毫秒时间戳 hex>-<序号 hex>`，与表内已有 id 比对；不引 UUID 依赖（跨设备合并任务表不是本层目标）。
- **配置**：`ManagerConfig` 新增 `download_dir`（默认 `<HOME>/Downloads`，取不到 `HOME` 用 `USERPROFILE`，再退回任务库目录）与 `normalize_settings`。`open_with(config, registry, fetcher)` 允许注入抓取后端，`open` 用 `HttpFetcher`。`ManagerError` 新增 `Normalize(#[from] NormalizeError)`。
- **已知大小**先写进 `total`（排队时就能显示总量），引擎实测后会覆盖；`origin` 保留用户原文，`options` 保留适配器头。
- 测试 699 → **720**：core 123 → 124（`TaskRecord::new` 产出能过读盘校验的 pending 行）；runtime 24 → 44（naming 8 单测：净化/截断/保留名/大小写不敏感/点文件/已存在文件；`add_url` 12 项：直链建任务并调度、百分号解码、适配器名/Referer/origin、M3U 展开两条、磁盘同名不覆盖、两次调用不撞、`..%2F` 不越出下载目录、认领失败不留半条、无引擎整批拒绝、option 落表、默认 HttpFetcher 路径）。

### 2026-12-11：回环控制面（`siphon-api`）

- 新增 `control.rs`（纯路由，可离线测试）、`control_server.rs`（socket + 鉴权）、`http_io.rs`（最小 HTTP/1.1 读写，与 aria2 面共用）。
- 路径表对齐 Swift `RESTRouter`：`GET /ping`、`GET /recent`、`GET|POST /rules`、`POST /act`、`POST /add`、`POST /browser/add`、`POST /browser/video`、`GET /tasks`、`GET /tasks/<id>`、`POST /pause|/resume|/remove`、`POST /pause-all|/resume-all|/remove-completed`。
- 三条错误语义：未知路径 404 + `code:"not_found"`；JSON 坏/缺 url → **HTTP 200** + `code:"invalid_params"`；`/act` 未知动作 → `{"ok":true,"act":{"done":false,"why":"unsupported"}}`（「不支持」是正常答复，不是错误）。
- 鉴权：Bearer 复用 `core::local_auth` 常量时间比较，**唯一例外是 `/ping`**（契约 §3：它是无鉴权探针，不得返回敏感信息）。
- `ControlBackend` trait 把路由与实现分开：`siphon-api` 不认识管理器；`siphon-runtime` 用 `ControlFace(Arc<DownloadManager>)` 实现它（孤儿规则不允许直接给 `Arc<…>` 写 impl，而 `add_url`/`resume` 又要 `&Arc<Self>`）。
- `/recent` 用 `mdm_contract::DownloadInfo` 投影，**不含本地路径**；落点只在 `/tasks/<id>`。`added` 时间：`tasks.json` 没有创建时间字段（与 Swift `TaskRecord` 一致），管理器在 `created` 表里记本次会话的新建时间，重启恢复的行给 `0`——宁可用 0 也不编假时间。
- `/browser/video` 入队 `ytdlp=true` 的任务（命名、落点、扩展名 `.mkv`），解析交给 yt-dlp 引擎；没有注册 yt-dlp 时回 `ok:false, note:"缺少可选工具：yt-dlp"`。
- `/rules` 报 `videoIntent` / `galleryIntent` / 引擎能力位 / 下载目录。
- **顺手修掉一个真 bug**：`pause` / `resume` / `remove` 原来用 `engine_for(protocol)` 找引擎，对 yt-dlp / gallery-dl 任务会拿到 http 引擎并报 `UnknownHandle`；现在统一走 `engine_for_task`。
- 测试 778 → **797**：api 17 → 27（路由 10 项 + http_io 1），runtime 58 → 67（真 socket 端到端 9 项：`/ping` 免鉴权、其余 401、add 建真任务且 recent 不含路径、act 真改状态、未知 act、videoIntent 开关、browser/video 入队并完成、无 yt-dlp 回 note、坏 JSON 与 404）。

### 2026-12-11：外部工具 yt-dlp / gallery-dl

- `siphon-engine-external` 新增三个模块：`child.rs`（子进程：逐行喂回调、kill 取消、stderr 只留尾部 400 字节）、`tools.rs`（可执行文件定位：显式环境变量 → PATH → 常见安装位置）、`ytdlp.rs` / `gallerydl.rs`。
- **取消后不 join 读取线程**：被 kill 的进程可能留下孙进程（ffmpeg 合并、gallery-dl 的下载器）持有管道写端，`join` 会把取消拖到孙进程退出。
- **快进程的进度不能丢**：子进程可能在第一次轮询前就跑完，因此退出后再 flush 一次 stdout 线程攒下的进度，否则快任务只剩最后一条「完成」。
- yt-dlp 关键参数：`--concurrent-fragments 8`（默认 1 太慢）、`--newline --progress --progress-template SIPHONPROG:%(progress.downloaded_bytes)s|…`（默认 `\r` 覆盖同一行，管道里读不到）、`--continue`（目标已存在即续传）、`--merge-output-format` 按扩展名选（认不出给 mkv）。进度解析容 `NA`/空值，总量取 `total` 与 `total_bytes_estimate` 的较大值。
- 反爬：403/429/Cloudflare 挑战页**只伪装重试一次**（`--impersonate`，借 yt-dlp 的 curl_cffi 浏览器指纹），再失败就把原始 stderr 报上去，不掩盖原因、不无限重试。
- gallery-dl：落点是**目录**（`-d 父` + `-D 子`），进度是**文件计数**（`3/12`），完成判定看目录总字节数 > 0；限速按 KiB 传（文档写的是 `500k`，裸整数单位不同）；`remove` 不删已下载图片。
- 路由：两者 `supports()` 恒为 false（同一段 https 可能是网页/视频页/相册页），新增 `EngineRegistry::engine_for_task(&EngineTask)` —— 显式标记 `ytdlp` / `gallerydl` 压过协议路由。管理器调度改用该入口。
- 测试 747 → **778**：external 7 → 34（child 4、tools 3、ytdlp 10 + 5 真子进程、gallery-dl 5 + 5 真子进程），runtime 54 → 58（yt-dlp 标记压过协议路由、gallery-dl 落目录、工具缺失报错、无标记仍走协议路由）。真子进程用例用 `/bin/sh` 脚本冒充工具，从 `-o` / `-d` / `-D` 推落点，不注入环境变量。

### 2026-12-11：本地导入引擎（`siphon-engine-local`）

- 新 crate `siphon-engine-local`，对应 Swift `Engines/Local/LocalEngine.swift`：`file://` 流式拷贝 + `data:` URI 落盘。aria2 的 `addUri` 不接受本地文件，`data:` 也没有网络栈，所以这两类必须自己实现。
- **不续传**（与 Swift 一致，先删目标再从头拷）：本地拷贝的「续传」没有收益，判断「已拷前缀是否与源一致」要真读一遍源，不快也不安全。
- **不信任目标长度**：完成判定用本次实际写入字节数与源大小对账，避免「上次残留的同名文件」被当成已完成证据；拷贝期间源被追加/截断 → `SourceChanged`。
- **取消是错误不是完成**：返回 `LocalError::Cancelled`，上层据此标 `Paused`（返回 `Ok` 会被当成下完了）。
- 手写 base64（`data_uri.rs`，RFC 4648 向量 + 往返）：只用到标准字母表，引 crate 不划算。宽容空白与缺填充，但**字母表外字符直接报错**、`len % 4 == 1` 也报错 —— 静默丢字符会让文件内容悄悄出错。百分号解码复用 `siphon-protocols::percent`。
- `file_path_from_url` 处理 `file:///abs`、`file://localhost/abs`、`file:/abs` 与 Windows `file:///C:/x`（去掉盘符前斜杠）。
- **令牌桶下沉**：`throttle.rs` 从 `siphon-engine-http` 移到 `siphon-core`（`pub use siphon_core::throttle;` 保持旧路径可用），本地拷贝因此能共享同一份限速实现，不产生 engine→engine 依赖。
- 路由：`local_driver` 排在 `curl` 之前（curl 也认 `file://`，但它是子进程实现，没有进度回调、只能杀进程取消）。`default_registry` 现为六件套。
- `data:` 任务的命名固定 `data.bin`（载荷不是文件名；同目录第二条自动变 `data (1).bin`）。
- 测试 727 → **747**：core 124 → 134（令牌桶 10 项迁入）、engine-http 179 → 170（迁出）、`siphon-engine-local` 16（10 单测 + 6 集成：拷贝与进度、缺源、目录源、取消、覆盖旧目标、空文件、data URI、百分号路径、URL 变体、非本地源）、runtime 50 → 54（file:// 端到端落盘、data: 端到端、缺文件报错、local 抢在 curl 之前）。

### 2026-12-11：文件名探测（RangeProbe）与 `add_url` 收尾

- 上一轮留下的洞：URL 没有可用文件名时（`/download?id=123`）只能退化成路径末段。现在接上 `remote_filename::suggested_name` 了。
- `siphon-protocols/src/remote_filename.rs` 新增 `needs_probe(url)`：末段为空、末段无点、或末段是端点名（`download`/`get`/`stream`/`download.php` 等 15 项，表与 Swift `needsServerFilename` 一致）才值得探测。正常链接 `…/report.pdf` 不探测——每加一个任务多一次往返不可接受。
- `siphon-runtime/src/probe.rs` 新增 `HttpProbe`（ureq）：按协议层的 `PROBE_PLAN` 先 HEAD，被拒或无头再 `GET` + `Range: bytes=0-0`。**不读正文**（要的是响应头）；超时 10 秒短于抓取器的 20 秒（探测在「加任务」的同步路径上，拿不到名字也该让任务能下）；传输层失败返回 `None`，404/405 这类状态码照实返回，让上层继续下一招。
- `DownloadManager`：`ManagerConfig.prober`（`Option<Arc<dyn RangeProbe + Send + Sync>>`，手写 `Debug` 只标有没有），`open` 默认装 `HttpProbe`，`open_with` 不动它，因此测试注入 `None` 完全不碰网络。探测在**锁外**跑（与 `normalize` 同理），用户 option 打底、适配器头覆盖（`referer` 决定站点给不给真名）。
- 探测失败不影响建任务：名字退化成路径末段或 `download-<id>`，不报错。
- 测试 720 → **727**：protocols 242 → 243（`needs_probe` 形状表），runtime 44 → 50（probe 3 单测：HEAD 够用、HEAD 被拒走 Range GET、连接失败不当状态码；`add_url` 3 项：端点链接取服务端名、正常链接零探测、探测失败仍可下）。

### 2026-12-11：SSH 族与 NFS 系统工具桥

- `siphon-engine-external/src/system_transfer.rs`（新），对应 Swift `Engines/External/SystemTransferEngine.swift`：`scp` / `rsync` / `sftp` 走 OpenSSH，`nfs://` 走 `mount_nfs -o ro` + 分块拷贝 + `umount`。不内嵌 SSH 栈（`russh` 会拖进整套异步与加密实现），这三个工具 macOS 与主流 Linux 都自带。
- **与 Swift 版唯一的架构差异是 SFTP**：Swift 借 aria2 的 libssh2，Rust 版没有 aria2，因此走 `sftp` 批处理，或者交给编译带 libssh2 的 curl（`curl --version` 的 Protocols 里有 `sftp`）。
- 三条踩过的坑：① `sftp` 的 `-c` 是 **cipher** 不是命令，批处理只能走 `-b <file>`（临时文件，跑完删）；② `scp` / `rsync` 都带 `-q`，**退出码 0 也可能什么都没写**，完成判定必须看到「非空普通文件」，否则任务假绿；③ 限速单位各不相同 —— `rsync --bwlimit` 是 KiB/s，`scp -l` 是 Kbit/s（÷128），`sftp` 没有限速参数，所以 `system` 驱动**刻意不声明 `PerTaskLimit`**。
- **远程路径要百分号解码**：`Uri::path()` 返回的是 URL 编码原文，直接交给 scp/sftp 会去传一个名叫 `a%20b.bin` 的文件。新增 `remote_path()` 用 `percent::decode_lossy` 解一次，`scp` 规格串与 sftp 批处理都用它。
- NFS 不用 `fs::copy`：那是一次不可打断的内核拷贝，限速器没有介入点。改为 1 MiB 分块 + `TokenBucket`，取消可在块边界响应。挂载点用 `siphon-mount-<pid>-<原子序号>`（用 `pid + 路径长度` 会撞名）；**无论拷贝成败都卸载**，否则下次同名挂载直接失败。
- AFP 明确报错（现代 macOS 已移除 `mount_afp`），不假装能转。
- 路由：`default_registry` 把 `system` 插在 `curl` 之前 —— curl 也认 `scp://` / `sftp://`，但它是子进程实现、没有进度回调、取消只能杀进程。协议按 `engine.available()` **动态决定**：没装 `sftp` 就 `can_accept(Sftp) == false`，不静默落到 curl 去猜。
- 测试 797 → **822**：external 34 → 47（`system_transfer` 6 单测 + 6 真子进程：真 sftp 读批处理、`-b` 内容正确、scp 退出码 0 无文件报错、非零退出带 stderr、取消返回 cancelled、NFS 挂载→拷贝→卸载），runtime 67 → 79（`system_transfer` 8 端到端：scp 落盘、零退出无文件为 error、失败带 stderr、sftp 走批处理且临时文件被清、缺 sftp 时协议不可接、NFS 挂载拷贝卸载、挂载点为空也要卸载，`default_registry` 里 `curl` 排在协议路由末位）。

### 2026-12-11：代理运行时（手动 / 系统静态 / 子进程环境）

- **拆成三层**，与 Swift 版揉在一个 `ProxyRouter` 类里的做法不同：
  - `siphon-protocols/src/proxy.rs` —— **纯决策**：`ManualProxy`、`ProxySettings::route`、`is_loopback`、`bypassed`、`process_environment`。零 I/O，13 项单测。
  - `siphon-runtime/src/system_proxy.rs` —— **读系统设置**：环境变量 → macOS `scutil --proxy` → Windows 注册表。解析函数吃固定文本，因此可在任何平台上测。
  - `siphon-runtime/src/proxy.rs` —— **`ProxyRouter`**：持配置（`RwLock`，可热改）、按代理串缓存 `ureq::Agent`、给子进程环境。
- **不用 `CFNetworkCopySystemProxySettings`**：那要拖进 `core-foundation`。`scutil --proxy` 是同一个系统配置的文本出口，解析二十行且可离线测。
- **决策顺序**：回环 → `NO_PROXY` → 手动 → 系统静态 → 直连。回环判定与 Swift `isLoopback` 对齐（`localhost` / `127.0.0.1` / `::1` / `.local`），额外认整个 `127.0.0.0/8`；`NO_PROXY` 支持 `*` / `host` / `.domain` / `host:port` 四种形状（与 curl 一致，裸 IPv6 不会被当成「带端口」拆坏）。
- **代理按任务解析**：管理器在 `start_pending` 把 `proxy_url_for(record.source)` 写进 `EngineTask.proxy`（**按直链算，不按用户粘的页面**）。理由：同一批任务可能落在不同主机上，把决策放在任务上比让每个引擎各自去问配置更省事，也让「回环直连」自动成立。
- **各引擎怎么用**：
  - http / stream：`DownloadRequest.proxy` / `StreamRequest.proxy` → 引擎内按代理串缓存 Agent（连接池复用）；
  - curl / yt-dlp / gallery-dl：**环境变量**（`HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY` + 小写形式 + `NO_PROXY`）。走环境而不是 `--proxy` 参数，是因为 yt-dlp 会起 ffmpeg，环境变量能一并覆盖子进程；
  - **SSH 族 / NFS 刻意不设**：`scp` / `rsync` / `sftp` 是 SSH 连接，HTTP 代理对它们没有意义（要跳板得用 `-o ProxyCommand`）。静默塞进去只会让人以为 SSH 也走了代理。
- **直连也要写环境**：`proxy = None` 时把三个变量置**空串**并写 `NO_PROXY=*`。否则父进程环境里的代理会被子进程继承——「关掉代理」在环境变量层面只有这一种可靠表达。
- **PAC 的诚实边界**：`pac.rs` 只有指令解析（`"PROXY h:p; DIRECT"` → `[Directive]`），求值要 JS 引擎（`boa_engine` / `rquickjs` 属 C 级依赖，与体积优先冲突）。因此系统里配了 PAC 而没有静态代理时**只能直连**，同时 `ProxySettings::pac_unevaluated()` 为真，经 `/rules` 的 `proxy.pacUnevaluated` 如实报给前端。一旦有上层实现 `PacEvaluator`，接到同一处即可，其余部分不用改。
- **能力位**：http / stream / curl / yt-dlp / gallery-dl 现在**声明** `ManualProxy`（它们真的会走代理）；`PacProxy` / `CustomDns` / `Doh` / `Dot` 仍然谁都没声明——没有实现就不许诺。
- 测试 822 → **857**：protocols 243 → 256（13 项：代理串编码/解析、回环、`NO_PROXY` 四种形状、手动优先于系统、直连时环境变量被压掉、PAC 缺口如实上报、默认端口）；runtime 79 → 102（lib 20 → 39：`system_proxy` 10 项（环境变量 / `scutil` / 注册表文本）、`ProxyRouter` 6 项（Agent 缓存、热改、畸形串退回直连）、fetch 2 项（**真代理服务器**：目标主机故意不可解析，证明流量确实走了代理；回环不代理）；端到端 4 项：远端任务带上代理串、回环任务不带、凭据进 URL、`NO_PROXY` 命中与关闭代理）。

### 2026-12-11：WebDAV / FTP 目录展开

- **问题**：`webdav(s)://host/pub/`、`ftp://host/pub/` 这类目录链接过去只会被 `normalize` 拒绝（`DirectoryListingUnavailable`）——用户「复制一个目录地址」这个最常见用法直接失败。而 aria2 本来就只下单个文件，没有递归能力。
- **分三层**（与代理那次同一个思路：纯逻辑与 I/O 分开）：
  - `siphon-protocols/src/listing.rs` —— **判定与解析**，零 I/O：`looks_like_directory`、`webdav::parse_multistatus`（手写 XML 扫描）、`ftp::parse_listing`（MLSD / `ls -l` / NLST 三种形状）、`child_url`（目录 + 编码后的名字）。
  - `siphon-engine-external/src/lister.rs` —— **真实 I/O**：`curl -X PROPFIND -H 'Depth: 1' --data-binary <body>`、`curl --list-only`。不自己写 FTP 客户端：curl 的 FTP 后端已经做完 EPSV 数据连接、`MLSD` 失败回退 `LIST` 这些硬活。
  - `siphon-runtime::DownloadManager::add_url` —— **编排**：目录 → 每个文件一条链接 → 交给 `normalize`。
- **`href` 末端的斜杠就是集合**：有些服务器回显目录时既不给 `<collection/>` 也不给尺寸，只给 `/pub/`。不认这条就会把目录自身当成文件去下载。这是移植时踩到的第一个坑。
- **`; ` 切分位置**：MLSD 事实串是 `type=file;size=10; 名字`，名字里可以有空格，所以必须从**最后一个** `; ` 切。切错了会把名字截断。
- **不递归**：子目录只识别不展开（`list_files` 过滤掉）。公开 FTP 站点递归下去会瞬间产出上千条任务，而用户想要的往往只是当前这一层。符号链接（`ls -l` 的 `l` 行）也当文件处理，避免链接环。
- **两条反面语义**：列出成功但没有任何文件 → 报错（`DirectoryListingUnavailable`），不留半条任务；列出失败 → 带服务器原文的 `DirectoryListingFailed`（新增变体，与「没有实现/没有工具」分开）。
- `webdav://` 的子链接仍会被 `normalize` 改写成等价的 `http://`（curl 只认 http 语义），协议标记保留 `webdav`。
- 测试 857 → **876**：protocols 256 → 265（9 项：目录形状、子链接拼装与编码、多状态解析（带/不带命名空间、CDATA、注释、截断输入、`href` 尾斜杠、缺 `displayname` 回退）、MLSD、`ls -l` 与 NLST、`.`/`..` 丢弃）；external 46 单测 + 4 真子进程（断言传给 curl 的参数里是 `--list-only` / `PROPFIND` + `Depth: 1`，失败带 stderr，缺 curl 报 `ToolMissing`）；runtime 6 端到端（FTP 目录展开成两条任务且子目录不生成任务、WebDAV 展开、空列表报错、列举失败带原因、没有列表器时原样透传、普通文件链接不触发列表）。

### 2026-12-11：MCP 工具面（AI 客户端管理下载）

- **对应物**：Swift 的 `BrowserExtension/MCPServer.swift`（305 行）与 `DownloadStore+MCP.swift`（7 个工具）。传输是回环 HTTP + JSON-RPC 2.0，端口同样 +1000 错位：`17802` → `18802`。**独立监听**而不挂在回环控制面上，因为开关是独立的 —— 关掉浏览器接管不该把 AI 接口一起关掉。
- **只做协议，不碰业务**：7 个工具全部落在 `ControlBackend`（`recent` / `add` / `act`）上，所以 `siphon-api` 里能完全离线测。真暂停、真删除、真加任务由管理器负责，MCP 这层不知道下载内部。
- **两处刻意与 Swift 不同**：
  1. **通知不回应答**。Swift 对 `notifications/initialized` 回了 `{"jsonrpc":"2.0","id":null,"result":{}}`。JSON-RPC 2.0 §4.1 规定没有 `id` 的消息是通知、**不得**应答；MCP 客户端按规范解析，多出来的应答会被当成一次无主响应。这里返回 204 且无体。
  2. **`tools/call` 的 `isError` 写真值**。Swift 永远写 `false`，工具报错只体现在文本的 `error:` 前缀里。规范要求 `isError` 反映失败，否则客户端分不清「工具正常返回了一句带 error 的话」和「工具失败了」。
- **`list_tasks` 复用 `recent`**：`DownloadInfo` 已经含 id / 文件名 / 状态 / 大小 / 已下 / 类别 / 队列，正好够 state / queue / category / query 四个过滤，不必另做一套任务投影。类别由 `mdm_contract::CategorySet` 派生 —— 与界面和 MDM 同一份规则。
- **网络边界**（`mcp_server.rs`，与 `control_server.rs` 同构）：只绑 `127.0.0.1`；`Host` 必须是回环名，**缺 Host 也拒**（少一道校验等于没有，这是 DNS rebinding 的唯一防线）；Bearer 鉴权对 `/mcp` 一律要求，唯一例外是 `GET /.well-known/mcp/server-card.json` —— 客户端要靠它发现服务，所以它只含静态元数据（测试断言体里不出现令牌与 `/Users`）。令牌为空时**一律拒绝**，不像 `/ping` 那样敞开。
- 测试 905 → **927**：`siphon-api` 27 → 48。单测 11 项（协议版本与 Swift 锁在同一修订、通知回 204、7 个工具名与 schema、未知工具 `-32602` / 未知方法 `-32601` / 坏 JSON `-32700`、`add_download` 真的进了后端且缺 url 走 `isError`、后端失败时 `isError` 为真、`list_tasks` 的四种过滤与行格式与空结果文案、按 id 的三个动作把 id 传下去而队列动作不带 id、服务卡片不泄密、端口等于 Swift +1000）+ socket 端 4 项（Host 归一化（含裸 IPv6 不被当 host:port 拆）、只有回环名过闸、鉴权要求非空令牌、默认端口）+ 真 TCP 端到端 7 项（服务卡片免鉴权、无令牌/错令牌 401、非回环 Host 403、`tools/list` 往返、通知 204 无体、未知路径 404、`tools/call` 真到后端）。

### 2026-12-11：运行中热改单任务限速 + aria2 兼容层接上真实任务表

两块合在一起的原因：它们各自都是「看着做完了，其实是空的」——限速改了不生效、RPC 全绿但驱动不到任何任务。补完这两处，引擎层才没有「声明了却做不到」的剩余项。

**一、运行中热改单任务限速**

- **为什么以前做不到**：令牌桶在引擎开跑时按 `task.speed_limit` 新建，桶对象在引擎内部，外面拿不到引用 —— 改任务字段对已在跑的传输没有影响。`set_task_speed_limit` 只能返回 `NotSupported`。
- **解法是换所有权，不是换算法**：`siphon-core::throttle::TokenBucket` 本来就能就地 `set_limit`（模块文档标题就叫「热更新」），缺的只是让**驱动建桶、引擎用桶、热改改桶**这三方指向同一个对象。`BlockingDriver` 新增 `Limiter = Arc<TokenBucket>` 并作为 `RunFn` 的第四个参数传给引擎闭包；四个带桶的引擎（http / stream / local / ed2k）各在请求上加 `limiter: Option<Arc<TokenBucket>>`，传了就用自己的桶改用它。HTTP 的 `suggested_chunk()` 每轮循环都重算，所以改小限速当场就换小读块。
- **子进程引擎刻意不跟**：curl 的 `--limit-rate`、yt-dlp 的 `--limit-rate`、rsync 的 `--bwlimit`、scp 的 `-l` 都是启动参数，没有可就地改的桶。`BlockingDriver` 因此多一个 `live_limit` 标志（builder `with_live_limit()`），只有真的把桶递进引擎的才许打它；没打就返回 `NotSupported`。**这是防「假装改成功」的闸门**：改了没人读的桶 = 静默失效，比明确拒绝危险。
- **trait 默认实现从 `Ok(())` 改成 `Err(NotSupported)`**：原来的默认成功等于对任何引擎都撒谎。
- **管理器侧的 `apply_effective_limits`**：三段式锁照旧（锁内算谁该是多少 → 锁外调引擎 → 锁内回写 `applied`）。只在**生效值真变化**时才动手 —— UI 拖一次滑块会连发十几个设置，每次都重置令牌桶等于让传输反复重新起步。返回 `LimitChange { applied, deferred }`：做不到的进 `deferred` 并带原因，**不替用户重启任务**（scp 不支持续传，重启会从头再来，这个代价得由调用方决定）。`set_global_limit` / `set_turtle_limit` / `set_user_active` 三个入口都接上，另加 `set_task_limit(id, limit)`。
- **BT 仍是 `NotSupported`**：librqbit 的 `ratelimits` 在 `AddTorrentOptions` 里，事后无按任务改的入口；要热改只能暂停再继续（重 `add` 时桶按新值重建）。错误文案把这条路径说清楚。

**二、`ManagerStore`（aria2 兼容层的真实存储）**

- **问题**：`siphon-api` 落地时 `TaskStore` 只有 `InMemoryStore` —— 24 个方法语义、gid 无状态派生、六态投影全做完并有契约回归，但**驱动不到任何真实任务**，AriaNg / Motrix 接进来只会看到空列表。
- **做法**：`siphon-runtime/src/task_store.rs` 实现那个 12 方法的小契约，`siphon-api` 因此保持对调度与持久化零依赖。翻译规则写在模块文档里，三条要点：id 就是 `TaskRecord.id`（gid 由它派生，不能另编）；`add` 走 `add_url`（归一化 / 命名 / 落点冲突 / 站点适配器全部复用，重写必然与主路径分歧）；`set_speed_limit` 走 `set_global_limit`（正好对应 aria2 的全局值，而且**真能**立刻推给运行中的任务）。
- **`aria2` 的 `out` 以前没人认**：`normalize` 会把它从头里剥掉，管理器也没读 —— 客户端指定 `out=xxx` 会被静默忽略。现在 `add_url` 认它，但**只在一次输入只产出一条时**采用：播放列表一次产出几十条，共用一个名字只会挤成 `a (1)`、`a (2)`，既不是用户要的也掩盖了「名字不该共用」。
- **限速文本宁可报错也不静默当 0**：`"10 MB"`、`"-5"` 一律报错。静默把「限速 10 MB」变成「不限速」是这类解析最坏的失败方式。空串按不限处理（与 aria2 的 `""` = `"0"` 一致）。
- **全部在跑的任务都没能热改时 `set_speed_limit` 报错**：返回 OK 会让客户端以为限速已生效。部分生效则算成功（已完成/暂停的任务本来没有传输可限）。
- 测试 892 → **905**：core 143（不变）；runtime 107 → 120（`hot_limit` 3 项：引擎读到的桶与驱动改的桶是同一个对象（假引擎每轮读 `limit()`，改完必须看到新值，解除也必须透传）、没声明 `with_live_limit` 时拒绝且观测值不变（证明拒绝是真的）、未知句柄报错不静默；`task_store` 7 项：list/get 投影、`out` 经真实归一化管线生效并落进配置目录、暂停/恢复/批量动作打到管理器、全局选项报真实生效值、畸形限速报错、限速推给运行中任务、**从 JSON-RPC 入口走 `tellStatus` / `tellActive` / `tellStopped` 看到真实任务**；`manager` 14 → 17：热改打到运行中的任务、同值不重复推、全局压过单任务、解除后回落、不支持热改的引擎进 `deferred` 且不记 `applied`、已完成任务不受影响）。bt 9（不变）。

### 2026-12-11：BT 做种目标与单任务限速

- **问题**：`siphon-engine-bt` 只声明了 `BtInboundPort`。Swift 侧 `setSeedRatio` / `setSeedTime`（aria2 的 `--seed-ratio` / `--seed-time`）与 `getTrackers` 三件在 Rust 版都缺；更要紧的是**默认行为反了**：Swift 的 aria2 带 `--bt-detach-seed-only=true` 且 `seed-time` 默认 0，所以「下载完成即停」；librqbit 的默认是「完成后一直做种」。不显式对齐的话，Rust 版会静默变成一个永远在上传的客户端，BT 任务也永远进不了 `completed`。
- **`siphon-core/src/seed.rs`（新增，9 项测试）**：`SeedGoal` 三态枚举 + `evaluate` 纯判定 + `share_ratio`。这里刻意**没有**照搬 aria2 的两个数字，因为那两个 `0` 方向相反：`--seed-ratio=0` 是「不论比率都做种」，`--seed-time=0` 是「下载完成后不做种」。Swift 在 `DownloadStore+SpeedControl.swift` 的注释写「0 = unlimited」对后者是错的（实际生效的永远是 aria2 语义）。数字语义只在 `SeedGoal::from_targets` 一处保留并逐条注明，要用「一直做种」得显式选 `Forever`。
- **默认值对齐**：`SeedGoal::default_goal() == StopWhenComplete`，`BtConfig::seed_goal` 默认就是它 —— 这是 librqbit 与 aria2 行为差异的落点，不是随意取值。
- **`siphon-engine-bt`**：`TorrentSnapshot` 补 `share_ratio` / `seeding_seconds` / `seed_goal` 与 `seed_stop()`（把纯规则套到快照字段上，轮询线程与测试共用同一口径）；`BtEngine` 用 `Mutex<HashMap<usize, …>>` 簿记每种子目标与「首次观察到完成」的时刻。目标按 **id** 而不是句柄存：librqbit 侧完全没有这个概念，用 id 才能在没有活种子时单测。`remove` 会调 `forget_seed_goal` 清表 —— librqbit 的会话 id 会回收，留着旧表会让新种子继承上一个目标。改目标时**重置做种计时**，否则「改成 10 分钟」会因已做种两小时而立刻到期。
- **单任务下载限速顺带接上**：`AddTorrentOptions::ratelimits` 一直都在，之前当成「librqbit 不支持每任务限速」是误判。`AddOptions.speed_limit` → `LimitsConfig{download_bps}`（`NonZeroU32` 约束：0/负值当不限，超 u32 截断而不是溢出成 0 —— 溢出成 0 会被读成「不限速」，正好反了）。`BtDriver` 因此补 `Capability::PerTaskLimit`。
- **仍不支持的**：按任务**上传**上限的运行中修改（librqbit 只有会话级可热改，按任务只在添加时生效），所以 Swift 的 `setUploadLimit` 降级为会话级；`add_trackers`（librqbit 无追加 tracker 的入口，`SharedOptions.trackers` 是只读集合）。
- **`siphon-runtime/src/bt.rs` 轮询线程**：完成之后不再直接报 finished，而是先 `snapshot.seed_stop()`：`Some(_)` → **先 `pause` 再报 finished**（只报不暂停会让「已完成」的任务在后台继续上传），`None` → 报满进度 + 上传量、**不报 finished**（任务在管理器里保持 active 才符合「还在上传」）。用 pause 而不用 remove：aria2 的 `bt-detach-seed-only` 是把种子从列表摘掉，摘掉之后「继续」要重新添加，收益为零。`BtDriver` 另加 `set_seed_goal` / `seed_goal` 两个入口（热改不重启轮询，下一帧就生效）。
- 测试 877 → **892**：core 134 → 143（seed 9 项：默认值、`Forever`、比率/时长阈值「≥ 而非 >」、先到先停、空种子不因比率停、`share_ratio` 的 0/∞、`from_targets` 的六种组合与畸形比率、访问器与稳定名）；bt 3 → 9（`model` 快照的比率与停止判定、`AddOptions::limits` 的单位与截断；集成 4 项：默认目标取会话值、按种子隔离、`BtConfig.seed_goal` 生效、`forget_seed_goal` 回落到默认 —— 会话用「不监听 / 不开 DHT / 不连 tracker」的离线配置，不需要真 swarm）。

### 2026-12-11：eD2K 按块限速（限速能力位补齐）

- **问题**：`siphon-engine-ed2k` 一直是 `default_registry` 里唯一不声明 `PerTaskLimit` 的引擎 —— 界面切「限速」对它是空转，文案也不能承诺。这是 `EngineCapability` 能力矩阵里最后一处「声明了但没实现」的缺口。
- **位置**：`siphon-engine-ed2k/src/client.rs` 的 `download()` 多一个 `speed_limit: Option<i64>` 参数，主循环开头用 `siphon_core::throttle::TokenBucket::new(speed_limit, Instant::now())` 建桶，`on_bytes` 回调里 `bucket.consume(bytes)`。**没有新写限速算法** —— HTTP 引擎的令牌桶早已下沉到 `siphon-core::throttle`，这正是当初下沉的目的（新增消费者零成本）。
- **精度是「一块」而不是「一秒」**：eD2K 的传输单位是 180 KiB 的块，回调按块到达，所以桶只能在块边界上消费。设 512 KiB/s 时实际观测是「先突发约一块、然后按块节流」，与 HTTP 引擎按 worker 读循环消费的粒度不同。这**不是**实现缺陷：要在块内节流就必须把 socket 读拆成小块，而那会让 peer 协议状态机复杂化、收益为零。
- **能力位同时更正**：`siphon-runtime/src/adapters.rs` 的 `ed2k_driver` 补 `Capability::PerTaskLimit`，并把 `task.speed_limit` 传下去。因此上层那套「`min(全局, 单任务)` 折叠进 `task.speed_limit`」的既有权重逻辑对它自动生效，无需管理器改动。
- **仍然不支持热改**：与 HTTP 引擎同一个边界 —— 桶在开跑时建好，`set_task_speed_limit` 对运行中的 eD2K 任务仍返回 `NotSupported`（暂停再恢复才生效）。
- 测试 876 → **877**：`tests/ed2k_download.rs` 新增 `a_speed_limit_slows_the_transfer_down`（192 KiB、512 KiB/s，断言 `elapsed >= 250ms`；不限速时同一路径约 0ms），旧调用点全部补 `None`。

### 2026-12-10：阶段 3 第二块（Native Messaging 网关）完成

- 新增 `siphon-nm` crate 与 `siphon-nm` 独立二进制，加入 workspace。浏览器扩展的首选通道因此可以零改动复用：4 字节小端帧在 `framing.rs` 一处定义，入站 4 MiB / 出站 1 MiB，半帧与 EOF 分开处理。
- 两族消息分发完全对齐 Swift `SiphonNM/main.swift`：显式 `type`（`ping` / `recent` / `video` / `add`）与 MDM 扁平消息（`hello` / `rules` / `video` / `recent` / `downloadAct` / `url` / `action:"recent"`），请求体按契约原样透传或白名单裁剪；`type:"add"` 只带 `url`/`name`/`headers`/`checksum`/`mirrors`。
- 鉴权：令牌从 0600 文件带外读取（拒绝符号链接与群/其他权限），环境变量 `SIPHON_LOCAL_API_TOKEN` 可覆盖；401 触发一次缓存失效与重读，令牌旋转无需重启浏览器。`ping` 只用无鉴权探针，但会检查本地令牌是否存在。
- 启动语义：只有下载类消息在状态 0 时可尝试启动应用并重试；控制/监控类消息绝不启动。Rust 应用尚无 bundle，默认 `NoopLauncher`，可用 `SIPHON_NM_LAUNCH_COMMAND` 显式注入启动命令。端口默认 18801，`SIPHON_LOCAL_API_PORT` 可覆盖。
- 并发语义：视频类消息在工作线程处理，stdout 写入由 `Mutex` 串行化；stdin EOF 后 `join` 所有在途视频线程再退出。
- 传输层用标准库 `TcpStream` 手写最小 HTTP/1.1，不引 axum/ureq；`ControlClient` trait 让测试注入脚本化响应。
- 契约 `native-messaging.v1.md` 由 `include_str!` 绑定，漂移即失败；测试含 14 单测 + 5 契约回归 + 8 端到端（其中一项直接启动 `CARGO_BIN_EXE_siphon-nm` 跑真实帧往返）。该轮结束时合计 599 通过，clippy/fmt 全绿（契约随宿主清单安装器增至 7 项，见下一节）。
- 与尚未落地的 Rust REST 控制面做进程级联调（当前用脚本化/真实假服务器验证）。宿主清单安装器已于同日稍后完成，见下一节。

### 2026-12-10：阶段 3 第三块（宿主清单安装器）完成

- 新增 `install` 模块与第二个二进制 `siphon-nm-install`（`install` / `uninstall` / `status`，支持 `--all` / `--gateway` / `--extension-id` / `--json`）。网关本体保持无参数，浏览器传的 origin 参数不会撞上子命令。
- 12 个浏览器一张静态表：Chrome / Chrome Beta / Canary / Chromium / Edge / Brave / Opera / Vivaldi（Chromium 族）与 Firefox / Zen / LibreWolf / Waterfox（Gecko 族）。表里带三平台各自的落点：macOS 相对 home 的厂商目录、Linux 的 `$CONFIG` / `$HOME` 前缀、Windows 的 HKCU 键族与安装标记。
- 清单分族：Chromium 只写 `allowed_origins`，Gecko 只写 `allowed_extensions`（Firefox 拒绝只有 origins 的清单）。macOS/Linux 目录天然按厂商分开，因此同名不同内容；Windows 两族共用支持目录，故拆成 `.json` 与 `.firefox.json` 两份。
- 幂等：`path` 与允许列表都一致时不落盘；注册表值用 `Registry::get` 读回比对，避免每次启动重写让扩展连接闪断。写入走「临时文件 + rename」，浏览器读不到半截清单。
- 卸载同时清注册表键，共用键（Chrome 键、Mozilla 键）只处理一次。
- 平台抽象：`Flavor`（MacOs / Linux / Windows）+ 可注入的 `Detect`（home / 配置根 / PATH / 环境变量）与 `Registry`（内存实现 + `reg.exe` 实现），因此三套布局都能在任意宿主上测。
- 测试 13 项：族区分清单、三平台落点、幂等、换网关重写、注册表去重与取值、按安装状态过滤、卸载、状态过期判定、白名单被篡改后修复、扩展 ID 校验，以及一项直接启动 `CARGO_BIN_EXE_siphon-nm-install` 走 `install → status --json → uninstall` 的往返。
- 契约 §6 冻结宿主名、两个扩展 ID、12 个浏览器与落盘位置；实现与契约不一致即测试失败。
- 未做：浏览器扩展目录（unpacked 扩展副本）与 `.xpi` 打包（macOS 侧 `prepareExtensionFolders` 的能力）；Flatpak/Snap 的沙箱路径；系统级（`/usr/lib`、HKLM）注册。

### 2026-12-10：阶段 3 第一块（aria2 兼容 JSON-RPC）完成

- 新增 `siphon-api` crate，加入 workspace：回环 `127.0.0.1:18801` 的 `POST /jsonrpc`，对齐 `aria2-rpc.v1.md` 的全部 24 个方法。
- **架构**：兼容层对 `TaskStore` trait 编程（`store.rs`），不依赖尚未落地的 DownloadStore / `TaskRecord` 持久化形状；提供 `InMemoryStore` 供测试与后续真实实现参考。待 DownloadStore 完成后只需实现该 trait 即可接入，无需改动 aria2 层。
- **纯映射**（`aria2.rs`，对齐 Swift `Aria2CompatRouter` / `Aria2CompatMapping`）：gid 无状态派生（UUID 前 16 hex 大写，契约示例逐字对齐）、`out` 路径穿越防护（只取末段、拒绝 `..`/`.`/尾斜杠）、`header` 解析 + referer/user-agent、六态→aria2 状态映射（与五态投影**不同**）、status/files/globalStat payload 全字段字符串化、`keys` 子集裁剪、`system.multicall` 单项结果包装、token 首参丢弃。
- **错误语义**：业务错误走 JSON-RPC error 对象、HTTP 200（不返回 4xx/5xx，aria2 客户端视 HTTP 错误为连接失败）；鉴权失败才返回 401。gid 未知 `-1`、参数非法 `-32602`、不支持方法 `-32601`。
- **HTTP 层**（`server.rs`）：标准库 `TcpListener` 手写最小 HTTP/1.1（只处理 POST /jsonrpc），不引入 axum/hyper —— 符合最小体积约束。Bearer 鉴权复用 `siphon-core::local_auth`（常量时间比较）。8 MiB body 上限。
- **契约绑定**：`siphon-api/tests/contracts.rs` 用 `include_str!` 绑定 `aria2-rpc.v1.md`，24 方法名双向比对 + 版本号 + gid 示例 + 状态映射；已做漂移探针验证（改契约方法名→测试失败→还原）。
- 测试：12 单元 + 5 契约回归。当时合计 572 通过，clippy/fmt 全绿（当前累计数见文首状态）。
- 当时未做：REST / MCP / Native Messaging / CLI（阶段 3 剩余块）；Native Messaging 已于同日稍后完成（见上节）。`getGlobalOption`/`changeGlobalOption` 目前只覆盖限速/目录/并发三项（契约对齐 Swift 的最小集），未接持久化偏好；BT 多文件 `getFiles` 语义扩展点（契约 §3.2）。

### 2026-12-10：阶段 2 第四块（BitTorrent）完成

- 补齐 `siphon-engine-bt`：新增 `src/lib.rs` 声明 `engine`/`error`/`model` 三个模块并 re-export 公共类型（`BtEngine`、`BtConfig`、`AddOptions`、`TorrentHandle`、`BtError` 与五个快照模型）；`Cargo.toml` 原有依赖声明完整，无需改动。workspace 成员加入该 crate。
- librqbit 9.1 API 漂移适配：9.1 起 `torrent_state` 模块私有、`ManagedTorrentHandle` 不再从根 re-export，改用本地 `type ManagedTorrentHandle = Arc<ManagedTorrent>`（`ManagedTorrent` 从根导出，类型等价）。核对 `SessionOptions`（含 `Default`）、`DhtSessionConfig`、`SessionPersistenceConfig::Json`、`TorrentStatsState` 四变体、`AddTorrentOptions` 字段均保持兼容，其余代码无需改动。
- clippy：`bool::then(|| ..)` 改 `then_some(..)` 消掉 1 条 `unnecessary_lazy_evaluations`。
- 引擎能力：同步 API + 私有 tokio 运行时；磁力/种子文件添加、暂停/继续、删除、快照、文件选择、等待完成；快照对齐 Swift `TorrentSnapshot`（分块位图/tracker 状态/上传限速因 librqbit 无公开 API 而降级，见模型文档）。
- 测试：3 个模型单元测试（状态字符串对齐 Swift、进度钳制、文件路径显示）。该轮结束时合计 555 通过，clippy/fmt 全绿。
- 未做：BT 真机 swarm 下载验证（需真实磁力 + 对端，属集成测试范畴）；librqbit 加密 swarm 退化量化（见 §1.5.4 spike）。

### 2026-12-10：HTTP 引擎分段级镜像分配对齐

- 补齐 Swift `MirrorEndpoint` + `pickEndpoint` + `probeMirrors` 一层。此前 Rust 只有整条候选链故障转移（`download_with_failover`），单次传输内不会把分段分散到多镜像。
- `mirror.rs` 新增 `MirrorEndpoint { url, headers }` 与纯函数 `pick_endpoint`：`score(url) / (1 + usage[url])` 取最大，同分保持输入顺序（primary 在前），单端点退化为 0。对齐 aria2 `AdaptiveURISelector` / Swift 加权最小连接。
- `probe_mirrors` 并发 HEAD 探测（一端点一线程）：状态 2xx、Content-Length 与主源一致、双方 ETag 一致才纳入；按输入索引回填保持顺序；`scope_headers` 复用 `siphon-protocols::credential_scope::headers` 按目标 origin 剥离 `Authorization`/`Cookie`（新增 engine-http → protocols 依赖）。阈值 `MIRROR_PROBE_MIN_SIZE = 16 MiB`，与 Swift 一致。
- `DownloadEngine` 现持有会话级 `MirrorSelector` + `HostHealthStore`（Swift `.shared`，跨任务不跨进程）。worker 每次 `claim()` 后选源、usage +1，传输结束（成功 `record` / 失败 `record_failure`）后 -1 并回写速度与健康度；单端点时行为与旧版完全一致。
- `DownloadRequest` 新增 `mirrors: Vec<String>`；镜像探测失败/不一致被静默丢弃，退化为单源，不影响既有故障转移。坏分片修复仍从 primary 重下（`refetch_range`）。
- 测试 +9：mirror 6 单测（权重/连接分散/失败主机降权/单端点/同分顺序/端点主机）+ 3 端到端（探测过滤同文件、跨域剥离凭据、注入镜像速度后镜像确实承接分段）。该轮结束时合计 552 通过，clippy/fmt 全绿。

### 2026-12-10：收尾（契约回归测试 + clippy/fmt 清零）

- `cargo test --workspace` 当时实测 572 项通过（core 72 / engine-http 179 / stream 25 / ed2k 36 / external 7 / bt 3 / protocols 233 / api 17）；此后新增 `nm` 42 项（网关 29 + 宿主清单安装器 13）与 core/runtime 的引擎抽象层 72 项，又经站点适配器接入与 add_url（protocols 242、runtime 44、core 124），当前累计 797（见文首状态）。
- 清掉 5 条 clippy 警告：3 处 `manual_ignore_case_cmp` 改用 `eq_ignore_ascii_case`，2 处 `needless_range_loop` 改为直接迭代切片/键；`cargo fmt --all` 统一 10 个文件格式。三项检查均干净。
- 新增 `siphon-engine-http/tests/contracts.rs`（6 测试）：用 `include_str!` 绑定 `task-record.v1.json` / `sidecar.v1.json` / `state-machine.v1.md`，覆盖字段集、必填字段、`state` 枚举、六态→五态投影、sidecar 未知字段拒绝与短行丢弃。契约漂移现在会让测试失败。
- 删除 `rust/tests/testthat/` 空目录与无效的 `rust/tests/` 根测试目录：workspace 是虚拟清单，根级 `tests/` 不会被 `cargo test --workspace` 编译，跨 crate 集成测试一律放 crate 级 `tests/`。

### 2026-12-10：TaskRecord forward-compat 补齐

- `TaskRecord` 增加 `#[serde(flatten)] extra: BTreeMap<String, Value>`，未知字段读盘后原样写回，满足 `task-record.v1.json` 的 `additionalProperties: true` / forward-compat 规则；此前从未保存，降级读取会静默丢新版本字段。
- `serde_json` 从 `siphon-core` 的 dev-dependency 提升为正常依赖（`Value` 成为运行时字段类型）。
- 新增回归：`model.rs` 验证嵌套对象/数组原样往返、已知字段不漏进 `extra`；`contracts.rs` 验证契约字段集 + 未知字段同时写回。

### 2026-12-10：HTTP 引擎坏分片定向修复对齐

新增 `siphon-engine-http/src/piece_repair.rs`，补齐原始对齐矩阵中 HTTP 引擎的最后一项功能缺口：

- `bad_piece_ranges` 按 `pieceLength` 逐块 SHA-1 校验（Metalink `<pieces type="sha-1">`），返回坏块字节范围；超出 EOF 的块忽略，相邻/重叠坏块合并以减少 Range 请求。对齐 Swift `badPieceRanges`，差异仅在大小写不敏感比较用 `eq_ignore_ascii_case`。
- `DownloadRequest` 新增 `piece_hashes` / `piece_length`；`download` 在完成尺寸守卫之后、整文件 checksum 之前插入修复循环，`MAX_REPAIR_ROUNDS = 2`（对齐 Swift `maxPieceRepairRounds`）。
- 修复只用 Range 请求重下坏块并覆写 `.part` 对应偏移，不动好字节；仍失败返回 `ChecksumMismatch` → failover 走整文件重试（不发布文件）。
- 测试：`piece_repair.rs` 5 单元 + 2 端到端（首个 Range 损坏首字节后定向修复成功、hash 恒不匹配时 2 轮后失败且不发布）。

### 2026-12-10：阶段 2 第三块（外部 curl）完成

新增 `siphon-engine-external`（7 测试：2 单元 + 5 端到端，Unix）。

- 以子进程方式调用系统 `curl`，承接 FTPS / SMB / SMBS / TFTP / Gopher / RTSP 等系统协议；不打包 libcurl，继承系统信任库与凭据。
- 续传（`--continue-at -`，目标已存在时自动续传）、`--limit-rate` 限速、`~/.netrc`（URL 无凭据且文件存在时）、自定义请求头（过滤内部 `dir` / `out`）。
- 进度来自定时轮询目标文件大小；完成判定复用 `siphon-engine-http::completion`，要求「续传前大小 + 本次上报字节数」与磁盘一致。
- 取消直接 kill 子进程，不等待管道读取线程（避免孙进程拖住取消）。
- 未移植：DNSConfig（Rust 尚无 DNS 覆盖层）、`SystemTransferEngine`（URLSession 为 Apple 专属）。

### 2026-12-10：阶段 2 第二块（eD2K）完成

新增 `siphon-engine-ed2k`（36 测试：30 单元 + 6 端到端）。

- **哈希**：自写 MD4（RFC 1320 向量），9,728,000 字节分块、块摘要再 MD4；整倍数不追加空块，与 aMule/libed2k 及 Swift 版一致。
- **链接**：`ed2k://|file|…` 解析，支持 `|sources,host:port|`；`|server|` 按 Swift 边界拒绝；文件名仅在切分后做百分号解码（修正 Swift 解析顺序缺陷）。
- **传输**：HELLO / eMule info / STARTUPLOADREQ / REQUESTPARTS（每批 3×180 KiB）/ SENDINGPART / END_OF_DOWNLOAD；32 位与 64 位分块；无内嵌源时走服务器 OP_GETSOURCES，Kad 未实现并明确报 `NoSources`。
- **完成校验**：整文件 eD2K 哈希与链接不一致时，把成品改名 `<dest>.corrupt` 并返回 `HashMismatch`，避免损坏文件以正式文件名留在目标目录。
- 不引入异步运行时；取消用 `Arc<AtomicBool>`；未移植全局限速与磁盘预检。

### 2026-12-10：阶段 2 第一块（HLS / DASH）完成

新增 `siphon-engine-stream`（25 测试：14 解析 + 11 端到端）。

- **HTTP 引擎补齐**：校验和不匹配时先删 `.part` + sidecar，再对同一源整文件重下一次（`max_checksum_retries`，默认 1）。坏字节可能来自任何一个源，保留已下数据只会把损坏带进重试。新增 1 个端到端回归（首个 Range 响应故意翻转末字节）。

- **解析**：HLS 主/媒体播放列表、`EXT-X-BYTERANGE` 隐式续接、`EXT-X-MAP` fMP4、AUDIO rendition 与变体关联、AES-128 IV；DASH `SegmentTemplate`（`$Number$` 定长 / `SegmentTimeline`）、`SegmentList`、音视频 AdaptationSet 识别。
- **下载**：有界并发（默认 6）、严格顺序落盘、分片级续传（`<dest>.siphon-resume.json`，指纹校验）、令牌桶限速、磁盘空间守卫。
- **直播**：无 `EXT-X-ENDLIST` 时按 4 秒轮询追加新分片，直到收尾或取消。
- **DRM**：`SAMPLE-AES` / `SAMPLE-AES-CTR` / 非 `identity` 的 `KEYFORMAT` 在解析后立即拒绝，绝不抓取分片。
- **分离音轨**：HLS AUDIO rendition 与 DASH audio AdaptationSet 单独下载；合并只在系统存在 `ffmpeg` 时进行（`-c copy`，不重编码），否则保留视频轨——与 Swift 版「合并失败保留可播放视频」一致。

与 Swift 版的有意差异（均为修补）：`$Time$` / `$Bandwidth$` 占位符、AdaptationSet 级 `SegmentTemplate` 与 MPD/Period/AdaptationSet 三级 `BaseURL` 继承；AES 密钥取不到时报错而不是把密文当成品；DASH 输出保持碎片化 MP4（Swift 在 macOS 上用 AVFoundation 压平）。

### 2026-12-09：阶段 0 + 阶段 1 完成

**workspace**：`edition = 2024`、`resolver = "3"`、MSRV 1.89；release 用 `opt-level = "z"` + LTO + `codegen-units = 1` + `panic = "abort"` + `strip`。

| crate | 测试 | 覆盖 |
|---|---:|---|
| `siphon-core` | 22 | 任务模型、六态/五态状态机、`TaskRecord` 磁盘形状、敏感 option 剥离 |
| `siphon-engine-http` | 95 | 动态分段、work-stealing、令牌桶、sidecar、校验和、完成尺寸、原子改名；其中 20 个是自建本地服务器的端到端 |
| `siphon-protocols` | 121 | URI 解析/相对解析、协议探测、专用链、播放列表、Metalink、S3 SigV4、NetRC、Content-Disposition、括号展开、归一化 |
| **合计** | **258** | `clippy` 零警告、`fmt --check` 干净 |

**已提取 5 份跨端契约**（`shared/contracts/`）：`task-record.v1.json`、`sidecar.v1.json`、`state-machine.v1.md`、`aria2-rpc.v1.md`、`native-messaging.v1.md`。

#### 修正的 Swift 版缺陷

| 缺陷 | 位置 | 表现 | 修复 |
|---|---|---|---|
| **限速实际 1.5–2.7 倍** | `TaskThrottler.swift`、`SpeedLimitController.swift` | 额度不足时把 token 清零并 sleep，**等待期间攒下的令牌在下次调用被重复发放** → 「等 1 s、写 200 KB」 | 把 `lastRefill` 推进到「等待结束」时刻（预支未来令牌）；`ThrottlerTests` 加两项回归，修复前失败、修复后通过 |
| **播放列表 JSON object 分支是死代码** | `PlaylistImporter.swift` | `parseJSON` 写了 `{"urls":[…]}` 分支，但入口只在 `hasPrefix("[")` 时尝试 JSON，永不可达 | Rust 版补 `{` 前缀分支，两种形状都可达 |
| **`registered` 与承认表存在空洞** | `Models/Protocols.swift` | `ldap` / `ldaps` 出现在 `registered`（声明能从浏览器接收）却不在 `libcurlOnly`（承认能处理）→ 链接能递进来，探测却落到 `.https` | Rust 版把两者补进 `LIBCURL_ONLY`；加测试断言「所有 registered scheme 都被承认」 |
| **S3 `*` 被编码成 `%2A`** | `S3Signer.swift` | 与 S3 期望的规范 URI 不一致 → `403 SignatureDoesNotMatch` | Swift 版已修（`uriEncodePath` 保留字面 `*`）；Rust 版沿用并加回归测试 |

#### 与本文原方案的偏离

1. **Metalink 解析器自写而非「约 200 行」** —— 实际约 500 行（含 XML 扫描器、实体解码、v3/v4 双方言、逐块哈希）。`quick-xml` 会给二进制加体积，而 Metalink 结构固定，手写可控。
2. **`siphon-protocols` 零「方便」依赖** —— 手写 `uri` / `base64` / `percent` / XML 扫描 / HMAC / 日期换算，排除 `url`、`regex`、`base64`、`percent-encoding`、`quick-xml`、`chrono`、`hmac`。每处都配了对照官方向量（RFC 4648、RFC 4231、AWS SigV4 官方示例、RFC 3986 §5.2）或 Swift 版向量（`ProtocolTests` / `MetalinkTests` / `NetRCTests` / `ParserTests`）的测试。
3. **目录展开（WebDAV PROPFIND / FTP MLSD）不放进 `siphon-protocols`** —— 它们是引擎能力。目录 URL 返回 `NormalizeError::DirectoryListingUnavailable`，由上层决定展开还是透传。
4. **`normalize` 从 `async` 变为同步** —— 网络访问抽成 `Fetcher` trait，使协议判定可完全离线确定性测试（这是本项目最需要回归保护的部分）。
5. **自有 scheme 改为 `siphon-rust`** —— 避免与已安装的 Swift 版抢同一个 URL handler。

#### 体积实测

- `siphon-engine-http` release rlib：约 1.29 MB
- `siphon-protocols` release rlib：约 1.15 MB（含 `sha2` / `serde_json`，两者已被 `siphon-engine-http` 链接，**未新增任何外部 crate**）

#### 阶段 2 的前置项（尚未完成）

- librqbit MSE 实测 spike（量化退化幅度 + 验证能否在连接层补 MSE）
- 体积 spike：空壳 egui + ureq + librqbit + russh，验证 10–17 MB 预算
- CI 三平台编译矩阵
