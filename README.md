# Siphon · 虹吸

<p align="center">
  <img src="Resources/AppIcon-Preview.png" width="180" alt="Siphon macOS app icon">
</p>

<p align="center">
  <img src="Resources/UI-Preview.png" width="720" alt="Siphon unified glass toolbar and new window controls on macOS 27">
</p>

面向 macOS 的原生全协议下载管理器。核心思路：**用 aria2 做久经考验的下载内核，用一层 Swift 协议适配把专用链 / 网关 / 系统工具统一成可下载请求，用 SwiftUI/AppKit 做符合 macOS HIG、macOS 26+ 液态玻璃（Liquid Glass）的原生界面。**

> **为什么叫虹吸**：虹吸跨过落差，靠一根连续管道把远端的流体自发引到本处。aria2 是自持内核，多协议与多分段是入流，落盘的单一文件是出流。

- 语言：Swift 6.4（Swift 5.10 工具链兼容模式）
- 最低系统：macOS 14 (Sonoma)；**macOS 26+ 启用完整液态玻璃窗口（红绿灯 + 统一玻璃工具栏），前提是二进制 linked SDK ≥ 26**（由构建脚本保证，见 §7.1）；14/15 自动降级为材质外观（同一二进制）
- 依赖：零第三方 Swift 包。仅系统框架（Foundation / SwiftUI / AppKit / Network / CommonCrypto / Security）
- 外部二进制：`aria2c`（捆绑，运行必需）；系统 `/usr/bin/curl`、`scp`、`rsync`、`mount_*`（按需调用，不捆绑）；`ffmpeg`（可选，仅 HLS→通用单文件 MP4 重封装需要；DASH 的 fMP4→MP4 已用 AVFoundation 无损导出，无 ffmpeg 依赖）
- 许可证：MIT（详见 [LICENSE](LICENSE)）；aria2 以独立进程调用，见 §11

---

## 1. 为什么这样设计

在对比了 aria2、FluxDown、Gopeed、AB Download Manager、Motrix、Persepolis、HyperDM 七个项目后，取舍如下：

| 需求 | 决策 |
|---|---|
| 稳定 + 性能 | HTTP/HTTPS/FTP 及所有前端协议由**零依赖 Swift 原生引擎**（`URLSession` + Range 分段 + work-stealing）承担；aria2 只作可选外挂 |
| 小体积 | Swift 原生编译，无 Electron / Flutter / JVM 运行时；aria2c 单文件约 3–5 MB |
| 全协议 | 原生引擎覆盖 HTTP(S)/FTP 与专用链、WebDAV、S3、IPFS 网关等；aria2 独立进程覆盖 BT / Magnet / Metalink / SFTP；另有 HLS / DASH / eD2K / curl 协议族 / SCP / rsync / NFS / 本地文件与批量列表（§2） |
| 真原生 | SwiftUI + AppKit，`.app` bundle，非 WebView 外壳 |
| 集各家所长 | 队列与调度（AB DM / HyperDM）、限速（Motrix / HyperDM）、剪贴板监听（HyperDM）、浏览器/REST 集成（Gopeed / AB DM）、aria2 JSON-RPC（Motrix / Persepolis）、**动态分段 work-stealing（FluxDown）**、**任务事件 Webhook（FluxDown）**、**多 CDN 故障转移（FluxDown）**、**就地扩容 TrueSize 修正（FluxDown）**、**MCP Server（FluxDown / Gopeed）**、**自动归类归档（HyperDM）**、**PAC 代理判定（FluxDown）** |

**许可证关键**：aria2 是 GPLv2。本工程以**独立进程 + JSON-RPC**调用 aria2c，不链接 `libaria2`、不合并二进制，因此应用自身不必 GPL 化。若改为链接 libaria2，需重新评估合规义务。

### 1.1 按 Mister Download Manager 重写（MDM 对齐层）

本项目现已按 `misterdownloadmanager-main` 的**产品形态与工程契约**重写交互层，同时保留 macOS 原生 Swift 技术栈与已验证的下载引擎（egui/Windows 自绘体系不可直接移植）。

| MDM 契约 | Siphon 实现 |
|---|---|
| `Queued / Downloading / Stopped / Complete / Error` 五态 | `Sources/Siphon/MDM/ProductStatus.swift` 的 `MDMStatus`，映射原有 `DownloadState`，旧 `tasks.json` 不需迁移 |
| All Downloads / Unfinished / Finished / Queues 分类树 + 内置文件类型 | `MDMCategoryTreeView`，宽度固定 143pt |
| 14 槽列表（File Name / Q / Size / Status / Time left / Transfer rate / …） | `TaskTableRepresentable` 用 AppKit `NSTableView` 实装 14 列：可拖宽、可重排、可显隐、点表头排序、每列独立过滤，列宽/顺序/过滤条件持久化 |
| 工具栏 11 项 | Add URL / Add Torrent / Resume / Stop / Stop All / Delete / Delete Completed / Options / Scheduler / Start Queue / Stop Queue，全部直达，无「更多」折叠菜单 |
| Tasks / File / Downloads / View / Help 菜单 | `SiphonApp.swift` 的 `SiphonCommands`，每个工具栏动作都有菜单入口 |
| 独立进度窗口：Status / Limiter / Completion 三 tab、分段位图、连接表 | `Views/MDM/MDMProgressPanel.swift` |
| Options 13 页两行标签 | `Views/MDM/MDMOptionsView.swift`；新增独立的「Extensions（浏览器扩展）」页（网关状态 / 安装修复 / 接管规则入口），其余页面按 MDM 契约重写或复用真实设置面板 |
| 统一 Command / ListAnswer / RecentAnswer 契约 | `MDM/ProductContract.swift` + `MDM/StoreMDMBridge.swift` |
| 远程/popup 答案不含本地路径 | `GET /recent`（Bearer）+ `MDMRecentAnswer` 结构化保证 |
| 角色化色板 + 10 套主题（覆盖全部界面与对话框）+ 100–200% 界面缩放 + i18n 通道 | `MDM/ThemeSystem.swift`、`MDM/I18n.swift`、`tools/i18n/extract.py` |
| 扩展 popup 三页 Downloads / This page / Settings | `Resources/BrowserExtension/popup.*`（v0.5.1）：Downloads 搜索与状态筛选、暂停/继续/移除/清空已完成；This page 的 HLS/DASH/音视频清单、img/srcset 图片收集与宽高筛选、站点放行；Settings 的接管开关、代理显示、发送通道与「打开 Siphon 设置」（`siphon://options`）；只有 App 接受任务后才取消浏览器下载 |
| 扩展连接握手 hello / rules | `BrowserCaptureRules` + `POST /rules`：把文件类型、排除站点、排除地址、最小体积、种子开关、按浏览器接管开关下发给扩展，改完即生效（无需重启浏览器） |
| 原生网关自愈与连接状态 | 每次启动为已安装的 Chrome / Edge / Brave / Opera / Vivaldi / Chromium / Firefox / Zen / LibreWolf / Waterfox 补齐或修复清单（`repairIfNeeded`），`/extension-seen` 记录各浏览器与扩展版本；Options → Extensions 与「设置 → 浏览器扩展」两个入口均可查看 |
| 浏览器扩展独立入口 | Options 与「设置」都提供独立标签页：网关安装/修复/卸载、扩展目录、已连接浏览器、接管规则摘要，不再埋在「站点登录 / 集成」里 |
| 扩展安装引导 | 扩展带固定 Chromium ID（`manifest.json` 的 `key`）与独立 Firefox 包。Options / 设置 → 浏览器扩展 会为已安装浏览器写好原生网关、把扩展同步到稳定目录（`~/Library/Application Support/Siphon/BrowserExtensions/{Chromium,Firefox}`）、复制路径并打开对应扩展页；Chrome 44+ 已禁止本地 CRX 静默安装，因此改为一次「加载已解压的扩展程序」，Firefox 用 about:debugging 临时载入（或 Nightly 关闭签名校验后装 .xpi） |
| 浏览器交接字段 | `cookies`/`cookieJar`、`referrer`/`pageUrl`、`userAgent`、`filename`（`nameGuessed` 时不覆盖服务端文件名）、`finalUrl` 一次性回退、`size`/`mime`、表单 `post`/`postType` 单流重发、按任务代理/PAC、私有窗口标记（Cookie 永不落盘） |
| 扩展右键与批量 | 链接 / 图片 / 媒体 / 选区 / 本页 / 本页全部链接 / 本页全部图片；批量 4 路并发并带 `linksPart`；Option/Alt 点击与右键「用浏览器下载」保留给浏览器 |
| 视频浮钮 | `page.js` 在每个 `<video>` 上覆盖「发送到 Siphon」，跟随滚动与全屏容器，发送中/已发送/失败三态；优先发送嗅探到的 HLS/DASH，无流时回退视频直链；检测到 EME 加密时标注「受 DRM 保护」并禁用 |
| 页面早期拦截 | 已知文件扩展名的链接在点击时先问 Siphon：接受则不产生浏览器请求，一次性签名链接不会被烧掉；拒绝或失败则自动恢复浏览器导航，并先登记 browser-pass 避免二次交接 |
| 扩展捕获判定 | 按 App 的 `rules` 判断类型、站点、地址、最小体积、种子与 `opened`；自动捕获先暂停浏览器副本，App 接受后才取消，失败则恢复 |
| 扩展 51 个 locale | `Resources/BrowserExtension/_locales/`（v0.5.1）：51 个 Chrome WebExtension `_locales` 语言目录，简繁英人工文案、其余回退英文；生成器 `tools/i18n/extension_locales.py` |

**边界**：MDM 的 87 种语言目录结构与 RTL 已迁入；仍未移植的是 gallery-dl 图库对话框、Safari 扩展包装（需 Apple 开发者账号）、签名/公证凭据与官网/基准营销站。这些属于 MDM 生态层，不影响本机的下载核心。

---

## 2. 协议矩阵

所有输入先经过 `URINormalizer`：专用链解码、网关重写、播放列表展开，产出「URL + 请求头 + 原始协议徽章」。任务层与传输层因此完全解耦 —— 新增一个前端协议只需在适配层加一个 case。

### A. aria2 内核（真实传输）

| 协议 | URI | 说明 |
|---|---|---|
| HTTP / HTTPS | `http:` `https:` | 多连接分段、断点续传、Cookie / 自定义头 |
| FTP | `ftp:` | 被动模式、ASCII/二进制 |
| SFTP | `sftp:` | 本机 aria2 1.37.0 以 libssh2 编译（`Enabled Features: … SFTP`） |
| BitTorrent | `.torrent` / `file://…torrent` | DHT / PEX / WebSeed / 选择性下载；本地种子走 `aria2.addTorrent` |
| Magnet | `magnet:` | `dn=` 推导任务名 |
| Metalink v3 / v4 | `.metalink` `.meta4` | 本地文档走 `aria2.addMetalink` |

### B. Swift 原生引擎

| 协议 | 实现 | 状态 |
|---|---|---|
| HLS `.m3u8` | master/media 播放列表、`EXT-X-KEY` AES-128、`EXT-X-BYTERANGE`、**`EXT-X-MAP` fMP4/CMAF 初始化段** | ✅ TS 与 fMP4 字节流 |
| DASH `.mpd` | SegmentTemplate（`$Number$` / `$RepresentationID$`）、SegmentTimeline、SegmentList，init + segments 有序拼接 | ✅ fMP4 字节流 |
| eD2K `ed2k://` | MD4（RFC 1320 官方向量）、分块哈希、链接解析、**原生客户端 TCP 传输**（eMule 握手、180 KiB 分片请求、服务器找源、下载后 MD4 校验） | ✅ C2C 传输（Kad DHT / 混淆加密 / 信用系统未实现，见 §5） |

HLS / DASH 共用 `SegmentAssembler`：有界并发、严格有序落盘、按段断点续传、令牌桶限速。

### C. URI 前端（规范化后交给 aria2）

| 协议 | 转换 | 说明 |
|---|---|---|
| 迅雷 / 快车 / QQ旋风 | `thunder://` `flashget://` `qqdl://` → base64 解码出真实 URL | 容忍缺失 padding、`&port` 尾缀、大小写 |
| WebDAV / WebDAVS | `webdav(s)://user:pass@host/path` → `http(s)://…` | 凭据内嵌，由 aria2 做 Basic/Digest |
| IPFS / IPNS | `ipfs://CID/path` → `<网关>/ipfs/CID/path` | 网关可在「设置 → 协议网关」配置；也支持系统 curl 的 `--ipfs-gateway` |
| S3 兼容对象存储 | `s3://bucket/key` → AWS SigV4 预签名 HTTPS URL | AWS S3 / MinIO / R2 / Wasabi / B2；密钥存钥匙串，签名有独立参考向量测试 |

### D. 系统工具桥接（自持、零新增依赖）

| 协议 | 工具 | 说明 |
|---|---|---|
| FTPS / SMB / SMBS | `/usr/bin/curl` | 系统 libcurl 8.7.1 原生支持；`--continue-at -` 续传、`--limit-rate` 限速 |
| TFTP / Gopher / RTSP / DICT / IMAP·POP3·SMTP·LDAP / MQTT | 同上 | 统一归入 `DownloadProtocol.curl` 直通 |
| SCP / rsync | `/usr/bin/scp`、`/usr/bin/rsync` | BatchMode、断点续传、带宽限制 |
| NFS / AFP | `mount_nfs` / `mount_afp` + 复制 + `umount` | 需要本机挂载权限；失败时明确报错而非静默跳过 |

### E. 本地与批量

| 输入 | 实现 | 说明 |
|---|---|---|
| `file://` | Swift 分块复制 | 带进度与限速；aria2 不接受 `file://` 作为下载源 |
| `data:` | RFC 2397 解码 | base64 与百分号编码两种形式 |
| M3U / PLS / ASX / WPL / JSON 数组 / 多行 URL | `PlaylistImporter` 展开为多任务 | 支持 `#EXTINF` 标题、相对路径解析、单次上限 500 条 |

### 未纳入及原因

| 项目 | 原因 |
|---|---|
| eD2K Kad DHT / 混淆加密 / 信用系统 | 需要完整 eMule 栈（UDP DHT 引导、AICH 哈希集、源交换）。客户端 TCP 传输已由 `NativeED2KBackend` 纯 Swift 实现，见 §5 |
| Usenet / NNTP + NZB + yEnc + PAR2 | 需要 NNTP 订阅账号与 Reed–Solomon 修复实现，属独立子系统 |
| DRM（Widevine / FairPlay / SAMPLE-AES / ClearKey） | 需要许可证服务器与密钥协商，不在通用下载器范围 |
| 网盘私有协议（百度网盘 / 阿里云盘等） | 需账号登录与不断变化的私有签名 API，且不属于公开传输协议 |
| BT v2 / WebTorrent、HTTP/3 | 需要新版 BT 栈（BitTorrent v2 哈希模型）；HTTP/3 可经 URLSession 的 h3 自动协商获得，无 QUIC 内核需求；见 §9 |

> 本机 `aria2c --version` 实测启用 `HTTPS, SFTP, BitTorrent, Metalink`；`curl -V` 实测协议表含 `ftps smb smbs ipfs ipns tftp gopher rtsp …`（不含 sftp/scp，那两者分别由 aria2 与 OpenSSH 承担）。协议声明与实测能力一致。

### 增强能力（借鉴竞品后新增）

| 能力 | 说明 | 来源 |
|---|---|---|
| 动态分段 work-stealing | 协调器按需派发字节区间，慢段在运行时被对半拆分给空闲连接 | FluxDown `segment_coordinator` |
| 任务事件 Webhook | 任务进入完成 / 出错 / 移除终态时 POST JSON（可选 HMAC-SHA256 签名） | FluxDown task-event webhooks |
| 多 CDN 故障转移 | 任务可挂多个镜像 URL，主源失败时依次切换 | FluxDown `multi_cdn` / `route_health` |
| 就地扩容（TrueSize 修正） | 多段下载途中服务器自报总大小变大时延长预分配、追加尾段，已下字节零丢弃（最多 3 次） | FluxDown `MAX_SIZE_EXPANSIONS` |
| MCP Server | 回环 HTTP + JSON-RPC 2.0，暴露 add_download / list_tasks / pause / resume / remove | FluxDown / Gopeed `mcpserver` |
| 自动归类归档 | 按扩展名归入 视频/音乐/图片/文档/压缩包/软件/种子 子目录（可关） | HyperDM `categorizer` |
| 下载弹窗（NDM 式） | 检测到新任务时右下角浮出紧凑面板：实时速度曲线 + 峰值/均值、全部活动任务的总进度/剩余时间、当前任务的分段进度与最近任务切换；默认浮在当前应用之上**不抢焦点**，也可在设置里改为切前台；全部完成后约 4 秒自动收起；⇧⌘D 或菜单栏随时唤起 | NetTransport / NDM 浮窗 |
| 列表批量操作 | ⌘ 点选 / ⇧ 区间 / ⌘A 全选后，选中 2 项以上会浮出批量操作条：暂停、继续、拷贝多条链接、在访达中显示、删除；右键菜单作用于**整组选择**；删除前统一确认（删文件 / 仅移出列表）；侧边详情列切换为多选汇总（总大小、已下载、状态分布）；「任务」菜单另有 ⌃⌘P / ⌃⌘R / ⇧⌘C 快捷键 | Motrix / NDM / aria2 GUI |
| PAC 代理判定 | 读系统 PAC/代理设置，用 JavaScriptCore 执行 `FindProxyForURL`，按主机选代理（回环直连） | FluxDown `pac_js` |
| macOS 系统集成 | Dock 真实进度条与右键菜单、菜单栏左键下载面板（每任务进度/暂停）+ 右键菜单、⌥⌘D 全局显示/隐藏、通知动作、空格 Quick Look、拖出文件、废纸篓删除、Finder「来自何处」、服务菜单、断网自动暂停、2 MB 轮转诊断日志（详见 §7.5） | 原生 AppKit + Motrix/gopeed 的桌面经验 |

---

## 3. 构建与运行

### 下载已发布版本

最新发布：**v0.5.1**（build 6）— <https://github.com/XINKEJU/Siphon/releases/tag/v0.5.1>

| 资产 | 说明 |
|---|---|
| `Siphon-0.5.1.dmg` | 可拖拽安装的 DMG（约 11 MB，arm64） |
| `checksums.txt` | 上述 DMG 的 SHA-256：`f6593273e1905ff82b458d8447bbed5702ecd5f58cee28cfde271a24abaae953` |

> **签名状态**：本仓库当前发布的产物为 **adhoc 签名、未公证**（本机无 Developer ID 证书，见 §11）。从网络下载会带 `com.apple.quarantine`，Gatekeeper 会拦截——首次打开请右键点「打开」，或执行 `xattr -dr com.apple.quarantine /Applications/Siphon.app`。校验 DMG 完整性用 `shasum -a 256 -c checksums.txt`。

### 从源码构建

```bash
cd Siphon

# 1) 验证：编译 + 官方向量 + 解析 + 分段装配 + 真实 aria2 RPC + 全协议矩阵端到端
./scripts/verify.sh

# 2) 快速编译检查：约 35 秒，只做类型检查、不留产物（改代码时用这个循环）
./scripts/typecheck.sh

# 3) 仅编译
swift build

# 4) 生成可双击运行的 .app（自动捆绑图标、aria2c / ffmpeg 及其依赖库）
brew install aria2            # 若尚未安装
./scripts/build-app.sh
open build/Siphon.app

# 5) 从矢量源重新生成应用图标（改了 scripts/MakeIcon.swift 后执行）
./scripts/make-icon.sh

# 6) 生成可拖拽安装的 DMG（自动挂载校验签名后卸载）
./scripts/make-dmg.sh
```

`build-app.sh` 在缺少 `Resources/AppIcon.icns` 时会自动调用 `make-icon.sh`，因此全新 clone 后一条命令即可得到带图标的 `.app`。安装时把 `build/Siphon.app` 拖进「应用程序」，或挂载 `build/Siphon-<版本>.dmg` 拖入其中的 Applications 快捷方式；命令行可用 `ditto build/Siphon.app /Applications/Siphon.app`（`ditto` 会保留代码签名与扩展属性）。

`verify.sh` 共 34 步：编译、MD4/eD2K 官方向量（14 项）、HLS/DASH 解析（21 项）、并发有序落盘端到端、**真实 aria2 进程 + JSON-RPC 下载 + 字节校验**（本机缺 aria2c 时打印 SKIP；CI 设 `SIPHON_REQUIRE_ARIA2=1` 时直接失败）、**协议矩阵 124 条断言**——协议检测全表、专用链解码、M3U/PLS/ASX/WPL/JSON 解析、AWS SigV4（与独立 Python 实现的参考签名逐字节比对）、`EXT-X-MAP`、aria2 选项映射、URI 规范化、`file://` / `data:` / libcurl 三种真实落盘端到端、**迅雷链 → 规范化 → 真实 aria2 → 落盘字节校验**的完整链路，以及新增的 **PAC 解析器**（JavaScriptCore 执行 + 指令解析）与 **MCP JSON-RPC + Webhook 签名/载荷**测试。其中包含三条回归断言：`aria2.tellActive` 只接受可选的 keys 数组，早期误传 `(offset, num)` 会让 RPC 报错并被 `poll()` 吞掉，导致进度轮询整体失效；`ipfs://CID` 规范化不得带尾斜杠（否则网关 404）；分段下载进度必须按字节而非段数上报。三者均已修正并加入自动化验证。

后续安全加固也各有独立回归：本地接口令牌不再经 `/ping` 下发（0600 引导文件 + 权限/符号链接校验）、自动更新强制 HTTPS 与完整 SHA-256 并校验更新包签名身份、文件名与归档条目净化（Zip Slip / 符号链接 / 解压炸弹）、`Content-Length` 分片解析、REST/MCP handler 的 MainActor 隔离、校验和全引擎覆盖、Webhook SSRF 与载荷脱敏、发布签名资产一致性。

下载弹窗同样有回归断言（第 33 步）：所有新任务必须经 `DownloadStore.add` 统一走 `DownloadPopupController.present`（启动恢复不经过该入口，不会误弹）；面板必须是 `nonactivatingPanel` 悬浮层，弹出不得把主窗口翻到最前（`siphon://add` 处理器不再调用主窗口）；弹窗内容必须包含 `segmentSnapshot` 分段进度，偏好设置里的 `Siphon.popupOnDownload` 开关必须真实生效；弹窗底板必须是实心 `PopupSurface`（禁止 `.bar` 材质 / `NSVisualEffectView`，否则桌面会透出来）。列表批量操作也有断言：选择状态必须是 `selectedTaskIDs` 集合、`List(selection:)` 挂集合绑定、批量条与批量右键菜单存在、删除走 `pendingDeleteIDs` 统一确认、「任务」菜单必须提供所选操作。凭证作用域测试的固定端口 fixture 前会先清理上次中断遗留的 `echo_server` 孤儿进程，避免「端口被占」的假失败。

最近一批工程化收尾：MCP 与边下边播服务器的 Host 空值 / `Content-Length` 解析和 REST 端统一（含 DNS rebinding 回归断言），预览令牌改为 `SecRandomCopyBytes` 派生的 256-bit 值并做常量时间比较；新增 `CompletionSizePolicy`，让 curl / `file:` / `data:` / scp / rsync / NFS 引擎在报 `.completed` 前用**独立字节数**（curl `%{size_download}` + 续传偏移、源文件大小、解码后载荷长度）核对落盘文件，零字节或截断不再被当成功；关键路径的静默 `try?` / 空 `catch` 改为 `os_log` 上报。第 32 步同时覆盖校验和策略与完成尺寸策略，第 34 步校验发布资产、脚本语法、源码清单一致性和 README 关键声明。

GitHub Actions 在每次 push / PR 上执行 `swift build` 与完整 34 步套件；`./scripts/verify.sh` 请直接运行（不要用管道接 `tail`，否则退出码会被管道末端的命令覆盖）。

也可直接调试运行（需已在 `Resources/` 或 `~/Library/Application Support/Siphon/` 放置 `aria2c`）：

```bash
swift run Siphon
```

`aria2c` 查找顺序：① App Bundle `Contents/Resources/aria2c` → ② `~/Library/Application Support/Siphon/aria2c` → ③ `PATH` 中查找（Apple Silicon 为 `/opt/homebrew/bin`，Intel 为 `/usr/local/bin`）→ ④ 常见绝对路径。可用 `ARIA2C=/path/to/aria2c ./scripts/build-app.sh` 指定。

**打包脚本已处理的分发细节**（已实测）：
- Homebrew 的 `aria2c` 动态链接 6 个 `/opt/homebrew/opt/*/lib/*.dylib`。`build-app.sh` 会把这些库连同传递依赖复制进 `Contents/Frameworks/`，用 `install_name_tool` 改写为 `@executable_path/../Frameworks/`，产物在无 Homebrew 的机器上也能运行。
- 改写 Mach-O 会使原代码签名失效（内核会以 SIGKILL/137 结束进程），脚本对每个嵌套二进制**逐个重签**后再签整个 bundle，并做 `codesign --verify --deep --strict` 校验。
- `Package.swift` 用 `-platform_version` 把 `LC_BUILD_VERSION.sdk` 固定在 26.0；`build-app.sh` 再用 `vtool` 提升到本机实际 SDK（27.2），否则 macOS 26+ 会把整个窗口 chrome 降级为旧式不透明标题栏与老红绿灯（详见 §7.1）。可用 `vtool -show-build build/Siphon.app/Contents/MacOS/Siphon` 自查。
- 当前实测产物约 **26.5 MB**（主程序 12 MB + 图标 1.7 MB + aria2c 3.1 MB + 依赖库 7.6 MB），arm64、adhoc 签名，含 `Contents/Resources/AppIcon.icns`；打成 DMG 后约 11 MB。

> 跨架构分发：当前为 arm64。若需通用二进制，用 `lipo -create` 合成 arm64 + x86_64 的 aria2c 及其 dylib（注意 OpenSSL 等库的架构也要匹配），或分别出两个架构的包。正式发布还需 Developer ID 签名 + 公证 + Hardened Runtime。

---

## 4. 目录结构

```
Sources/Siphon/
  SiphonApp.swift              @main 入口，单窗口 Window + Settings scene + 菜单栏 Commands
  Models/                         协议枚举、任务、进度、状态
  Engines/
    Engine.swift                  统一引擎协议 + 主线程回调协议
    Aria2/                       进程引导、JSON-RPC 客户端、GID 映射与轮询
    Shared/SegmentAssembler.swift  HLS/DASH 共用的并发分段装配器
    Shared/ExternalRunner.swift    外部进程执行器（stdout/stderr 重定向到文件，避免管道死锁）
    NativeHTTP/                  原生 HTTP(S)/FTP 分段引擎（按职责拆分为 14 个文件）
      HTTPDownloadEngine.swift     类型声明 + 存储属性 + 协议入口方法
      HTTPDownloadEngine+*.swift   扩展：CoreFlow 入口 / Transfer 传输主流程 / Workers 工作池 / Streaming 流式下载 / ChecksumProbe 校验探测
      SegmentCoordinator.swift     动态分段 + work stealing 协调器
      TaskThrottler.swift          单任务令牌桶限速
      DomainConnPolicy.swift       域名连接数策略缓存（24h TTL）
      DownloadSidecar.swift        断点续传 sidecar 模型 + 读写
      SidecarSaver.swift           节流的 sidecar 落盘器
      SizePlan.swift               服务端扩大 total 时的原地扩容计划
      LowSpeedPolicy.swift         低速熔断阈值
    HLS/                         m3u8 解析 + AES-128 解密 + TS/fMP4 输出
    DASH/                        MPD 解析 + 初始化段/媒体段
    ED2K/                        MD4、eD2K 哈希、链接解析、传输后端抽象
    External/CurlEngine.swift      libcurl 协议族（FTPS/SMB/TFTP/Gopher/RTSP…）
    External/SystemTransferEngine.swift  SCP/rsync + NFS/AFP 挂载桥接
    Local/LocalEngine.swift        file:// 复制、RFC 2397 data: URI
  Protocols/                      协议适配层
    URINormalizer.swift           统一入口：解码、网关重写、批量展开
    SpecialLinks.swift            迅雷 / 快车 / QQ旋风 专用链
    PlaylistImporter.swift        M3U/PLS/ASX/WPL/JSON/多行列表
    S3Signer.swift                AWS SigV4 预签名（CommonCrypto）
    ProtocolSettings.swift        网关配置 + S3 密钥存钥匙串
    PACResolver.swift             PAC 脚本解析 + JavaScriptCore 执行 FindProxyForURL
    ProxyRouter.swift             读系统代理/PAC，按主机选代理（回环直连，默认关闭）
  Managers/
    DownloadStore/                任务路由、状态聚合、持久化（主数据源）
      DownloadStore.swift         类型声明 + 全部存储属性 + init
      DownloadStore+*.swift       按职责拆分的扩展：生命周期 / 调度 / 新增 / 持久化 / REST / MCP …
    QueueManager.swift           命名队列、并发/顺序模式、下载时段窗口
    SpeedLimitController.swift   令牌桶（原生引擎）+ aria2 全局限速转发
    ClipboardMonitor.swift       剪贴板链接捕获
    WebhookManager.swift         任务终态事件 Webhook（JSON POST + HMAC-SHA256 签名）
    SystemPresence.swift         菜单栏图标 + 通知（主类、存储属性、通知枚举）
    SystemPresence+*.swift       MenuBar / NotificationPrefs / Notifications
  BrowserExtension/
    NativeMessagingServer.swift  本地 HTTP 控制接口（NWListener, 127.0.0.1:17801；生命周期 / 配置）
    NativeMessagingServer+*.swift  HTTPProtocol 请求路由 / Helpers 鉴权与响应
    AutomationIdempotency.swift  自动化请求的幂等缓存（线程安全，与 HTTP 服务解耦）
    NativeMessagingHostInstaller.swift  Native Messaging host 清单安装 + 各浏览器厂商路径
      NativeMessagingHostInstaller+*.swift  清单生成 / 路径解析 / 目录同步
    MCPServer.swift              MCP 服务（JSON-RPC 2.0, 127.0.0.1:17802，AI 客户端管理下载）
  Plugins/
    PluginHost.swift             JavaScript 插件宿主（类型声明 + 加载/管理）
    PluginHost+*.swift           扩展：Resolution 匹配 / Capabilities 权限能力 / Example 示例 / URL 辅助
  MDM/                            MDM 对齐的产品层（状态机 / 分类 / Command 契约 / 主题 / i18n）
    ProductIdentity.swift          应用身份、.mdm.part/.mdm.json 命名契约、数据目录
    ProductStatus.swift            MDMStatus 五态 + MDMCategory 分类树
    ProductContract.swift          MDMCommand / ListAnswer / RecentAnswer / Snapshot
    StoreMDMBridge.swift           统一命令到 DownloadStore 的适配器
    ThemeSystem.swift              角色色板、10 套主题、明暗、100–200% 缩放
    I18n.swift                     语言状态、键回退、目录加载（主类）
    MDMI18n+*.swift                内嵌语言目录：English / ChineseSimplified / ChineseTraditional
  Views/
    Glass.swift                   浮层控件的玻璃自适应组件（26+ 玻璃 / 14–15 材质回退）
    ContentView.swift              MDM 四区布局（主视图 + 基础布局链）
    ContentView+*.swift            子视图：Dialogs / Panels / StatusBar / Toolbar / BatchPanel / PreviewPane / Formatters
    TaskTableView.swift            任务表主视图 + 列/布局模型
    TaskTableView+*.swift          Views / Coordinator（生命周期 / Appearance / DataSource / ContextMenus）
    DownloadPopupView.swift       下载小窗主视图
    DownloadPopupView+*.swift     Components 控件 / Progress 进度条
    SettingsIntegrationView.swift 集成设置（主视图 + 18 个 Section 计算属性调度）
    SettingsIntegrationView+*.swift  Basics / Integrations / Advanced / Helpers
    BrowserExtensionSettingsView.swift  浏览器扩展设置（独立标签页）
    MDM/
      MDMOptionsView.swift        Options 窗口主视图 + 页面枚举
      MDMOptionsView+*.swift      FileTypes / Browser / General / Downloads / Advanced / Components
      MDMDialogs.swift            地址 / 链接抓取对话框
      MDMDialogs+*.swift          Tasks 任务类 / Info 信息类对话框
      MDMProgressPanel.swift      进度窗口控制器 + 主视图
      MDMProgressView+Torrent.swift  BT 五标签页
    ...                          检查器 / 设置 / 表单
Resources/
  UI-Preview.png                 真实窗口截图：新版红绿灯 + 顶部玻璃工具栏（macOS 27.2，深色模式）
  AppIcon.icns                   打包进 .app 的图标（Info.plist 以 CFBundleIconFile 引用）
  AppIcon-1024.png               1024 不透明主图（App Store 规格，无 alpha 通道）
  AppIcon-Preview.png            圆角 + 阴影的访达效果预览
  AppIcon.iconset/               10 个按原生分辨率渲染的 PNG
  Assets.xcassets/AppIcon.appiconset/   Xcode 可直接使用的 asset catalog
  Info.plist                     18 种 URL scheme、文档类型、最低系统版本
  BrowserExtension/              Manifest V3 扩展示例
  TestLinks/                     各协议公开自测链接 + M3U / JSON / Meta4 夹具
scripts/
  build-app.sh                   release 编译 + .app 组装 + SDK 标记提升 + dylib 重链接 + 重签名
  make-dmg.sh                    可拖拽安装的 DMG（含挂载后签名校验）
  make-icon.sh / MakeIcon.swift  矢量图标生成器
  verify.sh                      34 步可复现验证（含 CI 严格模式）
Tests/                           向量、解析、协议矩阵与端到端测试
  ProtocolTests/                 协议适配与 file/data/libcurl 真实落盘
```

### 文件组织规范（可维护性约定）

单个源文件只承载一个职责。当一个类型超过约 500 行、或一个类里出现彼此独立的顶层类型时，按以下约定拆分——所有拆分都是纯物理搬运，不改变行为、接口或界面：

- **主文件**（`Type.swift`）只保留类型声明、全部存储属性、`init` 与协议入口方法；
- **扩展文件**（`Type+Aspect.swift`）按职责分组该类型的方法（如 `+CoreFlow`、`+Persistence`、`+Torrent`）；
- **独立顶层类型**各自成文件（如 `SegmentCoordinator.swift`、`AutomationIdempotency.swift`）；
- **SwiftUI 子视图**按功能分组到 `MainView+Group.swift`（如 `MDMOptionsView+General.swift`）。

可见性约定：Swift 的 `private` 只在**同一文件**内可见，扩展分散到多文件后，被跨文件访问的属性与方法改为 `internal`（默认访问级别）。约定这些成员只在类型自身的扩展内使用，外部读写仍统一走公开方法。类型内部的局部状态（锁保护的私有字段、辅助方法）保持 `private` 不变。

每次改动后先跑 `./scripts/typecheck.sh`（约 40 秒，全 target 类型检查），提交前跑 `./scripts/verify.sh`（完整回归）。

**当前状态**：`Sources/` 下共 228 个 Swift 文件，**没有任何文件超过 500 行**（最大的 `AppDelegate.swift` 为 486 行）。

**拆分后的两项硬性约束**：

1. **语句等价性校验**——每次拆分后，把备份文件与全部新文件各自去掉空行、注释与 `import`，规范化可见性降级（`private` → 默认）后按语句计数比对，必须零差异（仅允许新增 `extension X {` / `}` 包装行）。这一步能在编译通过之外，机械地证明「行为与界面没变」。
2. **同步更新引用方**——`scripts/verify.sh` 用硬编码源文件列表编译测试，并含大量「某段代码必须在某个文件里」的文本断言；`tools/i18n/extract.py` 按文件名读取语言字典。拆分后必须同步改这两处，否则 verify 会在第 34 步失败。经验做法是先把脚本里所有针对源码的 `grep` 断言（含跨行续行）逐条 `eval` 预检，几秒内就能定位失效项，不必每次空耗两分半钟跑完整套件。

---

## 5. eD2K：已实现什么、边界在哪

**已实现且经端到端测试验证**：纯 Swift MD4（RFC 1320，7/7 官方向量通过）、eD2K 分块哈希（9,728,000 字节分块）、流式哈希、`ed2k://` 链接解析（文件名/大小/哈希/sources），以及 **`NativeED2KBackend` 真实客户端 TCP 传输**：

1. HELLO + eMule info 握手，读 HELLOANSWER
2. STARTUPLOADREQ → ACCEPTUPLOADREQ 排队握手
3. REQUESTPARTS / SENDINGPART 按 180 KiB 块拉取，按绝对偏移写入
4. 下载完成后按链接内 eD2K 哈希校验，对端谎报数据不会产生"假成功"

找源路径：链接自带 `|sources,host:port|` 优先；无内嵌源时向配置的 eD2K 服务器发 OP_GETSOURCES（设置里可配服务器列表）。

**明确不做**：Kad UDP DHT 引导、协议混淆/加密、AICH 哈希集、源交换（peer ↔ peer）、信用系统 —— 这些需要活跃 P2P 网络与完整 eMule 栈。链接无源且未配服务器时明确报 `noSources`，不会挂起或伪造进度。

## 5.1 eD2K 的已知边界与测试

- E2E 测试（`Tests/ED2KNativeTests`）用本地模拟 peer 走完整握手→分片→校验链路，覆盖取消与对端中途断连。
- 传输走专用非协作队列 + 令牌桶，限速与其他引擎一致。
- 混合哈希（eMule AICH）与 no-source 网络环境属于运行时外部条件，不在自动化测试范围内。

---

## 6. HLS / DASH 的已知边界

- **HLS**：TS 播放列表输出按序拼接的 MPEG-TS；带 `EXT-X-MAP` 的 fMP4/CMAF 播放列表会先写入初始化段再按序写入 moof/mdat 分片（初始化段不参与 AES 解密，IV 序号相应偏移）。输出是有效 fragmented-MP4 字节流，不是带扁平 `moov` 的通用单文件 MP4。
- **DASH**：输出为 `init + segments` 的 fMP4 字节流；`DASHEngine.flatten` 内置 AVFoundation 无损导出（passthrough，无重编码），自动转成带扁平 `moov` 的通用单文件 MP4，无 ffmpeg 依赖。
- **DRM**（Widevine / FairPlay / ClearKey 等）不在范围内。
- **直播流**：无 `EXT-X-ENDLIST` 的 HLS 播放列表由 `HLSEngine.startLivePoll` 持续轮询录制新段（动态 MPD 同理按快照 + 手动刷新处理；持续录制 DASH 暂未做）。
- HLS 转通用单文件 MP4 仍需重封装：若捆绑了 `ffmpeg` 可在落盘后加一步 `-c copy` 重封装以获得最佳兼容性（DASH 无此需要，见上）。

---

## 7. 窗口框架与液态玻璃 UI（macOS 26+）

### 7.1 关键：链接 SDK 决定窗口 chrome 代际

macOS 26+ 不只看系统版本，还看主可执行文件 `LC_BUILD_VERSION` 的 **sdk 字段**来决定是否给 app 新版窗口外观。SwiftPM 会把部署目标同时写进 `minos` 和 `sdk`：`platforms: [.macOS(.v14)]` 产出的二进制是 `minos 14.0 / sdk 14.0`，即便用 Xcode 27 SDK 编译、跑在 macOS 27 上，AppKit 仍会**降级成不透明旧标题栏 + 老式红绿灯**。这不是控件画得不够，而是整个 chrome 被系统换掉了。

修复分两层，均已固化：

| 位置 | 做法 |
|---|---|
| `Package.swift` | `linkerSettings: [.unsafeFlags([... "-platform_version", "macos", "14.0", "26.0"])]`，让 `swift build` / `swift run` 的二进制声明 sdk ≥ 26 |
| `scripts/build-app.sh` | 打包时用 `vtool -set-build-version macos <minos> $(xcrun --show-sdk-version) -replace` 提升到实际 SDK（本机 27.2），再统一重签 |

自查：

```bash
vtool -show-build build/Siphon.app/Contents/MacOS/Siphon | grep -E 'minos|sdk'
# minos 14.0 / sdk 27.2  ← 新版红绿灯与玻璃工具栏生效
```

实测对比：仅把 sdk 从 `14.0` 改成 `27.2`（UI 代码零改动），红绿灯即从实心圆变成带玻璃圆形底座的新样式，侧栏开关与顶部按钮自动合并进系统玻璃胶囊，失焦时整套玻璃按系统规则变灰。

### 7.2 系统 chrome 不手绘

| 规则 | 落地 |
|---|---|
| 窗口控件由系统绘制 | 红绿灯、圆角、统一标题栏、侧栏玻璃全部交给 AppKit；不叠加自定义背景、描边、着色或 `.glassEffect` |
| 工具栏玻璃由系统绘制 | 只用标准 `ToolbarItem` / `ToolbarItemGroup` / `Menu` / `.searchable`；Apple 明确要求移除栏后自定义背景，否则破坏滚动边缘效果 |
| 玻璃只属于浮层控件 | 任务列表、正文、进度条、检查器 `Form` 保持不透明；自定义玻璃仅用于行内圆形按钮与表单中的浮层控件（`Glass.swift`） |
| 空状态用系统组件 | `ContentUnavailableView`，不再自绘玻璃卡片 |
| 侧栏底部用普通内容 | 侧栏本身已是玻璃，再叠玻璃卡片会双重合成；下载位置与引擎状态改为纯文本行 |
| 滚动边缘柔化 | `.scrollEdgeEffectStyle(.soft, for: .top)` |
| 微小元素不用玻璃 | 协议徽章保留彩色胶囊，避免失去对比度 |

### 7.3 顶部统一工具栏（MDM 11 项，全部直达）

工具栏只保留 MDM 的 11 个动作，按用途分四类（`ToolbarItemGroup(placement: .primaryAction)`；macOS 26+ 在队列组前加 `ToolbarSpacer(.fixed)` 分隔）：

- **添加**：`Add URL`（⌘N）、`Add Torrent`（`.torrent` / `.metalink` / `.meta4` 文件选择器）
- **传输**：`Resume`、`Stop`、`Stop All`，按所选任务或全部任务执行；没有可操作任务时自动禁用
- **列表与设置**：`Delete`（二次确认，可移到废纸篓或仅移出列表）、`Delete Completed`、`Options`（⌘,）、`Scheduler`
- **队列**：`Start Queue`、`Stop Queue`；左侧分类树选中具体队列时只作用于该队列，否则作用于全部队列

没有 `ellipsis`「更多」菜单：MDM 的工具栏不留折叠项，低频动作（Link grabber、稍后下载、查找、属性、校验和、批量添加）放在「任务」菜单。搜索仍是系统 `.searchable`，按任务名 / 规范化 URL / 原始专用链 / 协议名过滤；详情区不声明自己的 `.toolbar`，避免向窗口工具栏注入未分组的第四组。

### 7.4 详情呈现与侧边栏开关

当前主窗口是 MDM 式三栏布局：左侧分类树、中间任务列表与底部状态栏、右侧可选详情列。**不再**使用 `NavigationSplitView`，也不再依赖系统 `.inspector(isPresented:)`。原顶部四筛选标签没有保留：MDM 用分类树 + 每列过滤，因此列表不再持有恒为 `.all` 的 `filter` 状态；All Downloads / Unfinished / Finished / Queues 由分类树切换，列级过滤在表头右键「过滤…」，列显隐在「显示 → 显示列…」。

「菜单栏 → 显示 → 显示侧边栏」（⌘⌥I）由 `SiphonApp` 中的 `@AppStorage("Siphon.showInspector")` 驱动，控制面板显隐并跨启动保留，同一绑定下发给 `ContentView` 与 `SiphonCommands`：

- 面板关闭：点击任务通过 `.sheet` 打开 `TaskDetailView`；
- 面板开启：右侧显示 300 pt 的 `TaskDetailView` 详情列，点击任务只更新选中项、不再叠加 sheet；未选中时显示空状态提示。

早期版本把该绑定传成 `.constant(false)`，导致开关点了没有任何效果 —— 已修正为真实状态绑定，并把菜单栏对应项补齐（HIG：工具栏动作必须能从菜单栏访问）。

同列的预览窗格由「显示 → 预览窗格」（⌥⌘P，`@AppStorage("Siphon.showPreview")`）控制：选中任务后显示图片缩略图或 Finder 文件图标，以及大小、已下载、进度与来源；完成后可直接打开或在访达中显示。预览窗格优先于详情列占用右侧 300 pt。

`Downloads → 最近下载…` 打开应用内 Recent 视图：按 `completedAt`（新增字段，随 `tasks.json` 持久化）倒序显示最近 50 个完成任务，支持打开与在访达中显示。相同 1.2 秒窗口内完成的多个任务只弹一条「下载完成 · N 个文件」通知，并带「在访达中显示全部」动作；单个任务仍保留打开/定位动作。`Help → 键盘快捷键` 列出四组共 20 个快捷键；「任务 → 批量下载…」内新增星号/数字/字母序列生成器，生成 `{001..010}` / `{a,b,c}` 片段交给统一入口展开，⌘B 可直接把剪贴板里的多行链接批量入队。

**Options 前五页**（`MDMOptionsView.swift`）按 MDM 契约重写：General 管开机启动、托盘点击行为、全局热键、剪贴板、接管浏览器与集成测试、Keys 表、浮钮大小与删除确认；File types 管自动开始类型、排除站点/地址与最小体积；Save to 管分类下拉、新建/编辑对话框、每类文件类型与子目录、单一目录、服务器创建日期、Gatekeeper 标记与恢复内置分类；Downloads 管进度面板行为、完成通知/动作、重复链接、User-Agent 自动/自定义与「仅入队」；Connection 管 1–32/128 连接、服务器例外（含引擎学习行）、每小时限额、超时与站点规则入口。所有开关都接到真实消费者：扩展 hello/rules、原生 HTTP 引擎（连接数 / UA / 超时 / 创建日期）、`DownloadStore`（目录、仅入队、删除确认、托盘）。browser-like TLS 指纹按既定取舍不做，页面以禁用行说明。

**兼容性**：部署目标仍是 macOS 14。`glassEffect`、`ToolbarSpacer` 等 26 API 全部收敛在 `if #available(macOS 26.0, *)`；14/15 回退到 `Material`、`.bordered` 按钮与标准工具栏，单一二进制覆盖两代外观。

**单窗口**：入口用 `Window` 而非 `WindowGroup`，避免每个 `magnet:` / `ed2k:` 链接新建窗口叠影，并消除默认「新建窗口」与 ⌘N 的冲突。

> 实测环境 macOS 27.2：用真实窗口截图验证空状态、双任务状态、失焦状态，确认分组胶囊、蓝色主操作、搜索字段、无底部悬浮条遮挡、列表无幽灵行。图标仍是标准兼容 `.icns`（系统自动套圆角）；Apple 的分层玻璃图标需 Icon Composer 生成 `.icon`，本机无该工具，故未包含。

---

## 7.5 macOS 深度适配

下载器的「原生感」不在窗口画得多像，而在系统该有的地方它都在。当前已接上的系统能力：

| 能力 | 实现位置 | 行为 |
|---|---|---|
| Dock 进度条 | `Managers/DockPresence.swift` + `MacIntegrationModel.DockProgressModel` | 按字节加权重画图标底部进度条；只剩暂停任务时用中性色；总大小未知（chunked / HLS live）画“不确定态”而不是假装 0%。关闭后回退为角标百分比 |
| Dock 右键菜单 | `AppDelegate.applicationDockMenu` | 新建下载 / 显示弹窗 / 全部暂停 / 恢复全部 / 打开下载目录，且按当前任务状态决定可用性 |
| 菜单栏实时状态 | `Managers/SystemPresence.swift` | 图标随活动状态变实心；标题可显示下载速度（默认）、百分比或仅图标；**左键**弹出下载面板（最近任务的进度、暂停/继续、全部暂停/恢复、主窗口/设置/退出），**右键**显示传统菜单，第一行是「N 个进行中 · 1.4 MB/s」 |
| 通知动作 | 同上（`UNNotificationCategory`） | 完成：[在访达中显示][打开文件]；失败：[在访达中显示][重试]。点横幅直接定位文件，文件不在了才回主窗口 |
| Quick Look | `Managers/QuickLookController.swift` + 本地键盘监视 | 列表里按空格预览选中文件（⌘Y 亦可），支持多选翻页、视频播放；与访达同一套共享面板 |
| 拖出文件 | `TaskListView` 行级 `onDrag` | 已落盘的任务可直接拖到访达 / 邮件 / 剪辑软件，不必先开文件夹 |
| 废纸篓语义 | `DownloadStore.removeAndDelete` | 删除任务时把成品与 `.part` 移入废纸篓（可恢复）；引擎控制文件才直接删 |
| 下载来源 | `DownloadOriginMetadata` | 完成后写入 `com.apple.metadata:kMDItemWhereFroms`，访达「简介 › 更多信息 › 来自何处」可查原始地址；隔离属性（`com.apple.quarantine`）此前已有 |
| 服务菜单 | `NSServices` + `AppDelegate.downloadFromService` | 任意 App 选中链接 → 右键「服务」→「用 Siphon 下载」；中文冒号/句号/括号包裹的链接也能正确切出 |
| 网络感知 | `Managers/NetworkMonitor.swift` + `NetworkPolicy` | `NWPathMonitor` 断网时主动暂停（避免几十条连接同时超时留下半截分片），恢复后**只继续被网络暂停的任务**；可选计费网络暂停；状态栏显示「网络已断开 / 计费网络」 |

设置 → 通用 → 系统集成 集中了这些开关，全部即时生效。回归脚本用 `MacIntegrationTests` 覆盖纯逻辑（字节加权、菜单栏文案、网络策略、链接切分、xattr 编码），并用 grep 断言防止这些“静默失效”的能力被误删。

### 借鉴但未做（明确取舍）

- **aria2 磁盘/文件系统自适应调优**（Motrix 按 APFS/SSD/网络盘推 `file-allocation`、`disk-cache`）：Siphon 的默认引擎是 URLSession 原生分段，aria2 只作 BT 外挂，收益有限。
- **proxy 按域名规则引擎**：已有 PAC + 站点规则（`ProxyRouter` / `SiteRuleStore`），Surge 式规则表不是下载器的优先级。
- **App Intents / Shortcuts**：需要 Xcode 的 intent metadata 提取，SPM 直构建链路不可靠；`siphon://` URL scheme + 服务菜单已覆盖自动化入口。
- **BT 做种/分享率 UI**：aria2 已接 `seed-ratio`，但没有做 Motrix 那种按任务覆盖的完整面板。
- **Spotlight（CoreSpotlight）索引已完成文件**：下载目录本来就在访达索引内，重复索引收益低于成本。

---

## 8. 本地控制接口

设置 → 集成 → 开启后监听 `127.0.0.1:17801`。除 `GET /ping` 外所有请求需带每安装随机令牌（设置页可复制/轮换，存于 `~/Library/Application Support/Siphon/local-api-token`，目录 `0700` / 文件 `0600`；不用登录钥匙串，避免 ad-hoc 签名每次重建都触发钥匙串授权弹窗）：

```bash
TOKEN=$(cat "$HOME/Library/Application Support/Siphon/local-api-token")

curl -X POST http://127.0.0.1:17801/add \
     -H 'Content-Type: application/json' \
     -H "Authorization: Bearer $TOKEN" \
     -d '{"url":"https://example.com/file.zip"}'

curl http://127.0.0.1:17801/ping   # 免鉴权；只返回 {"ok":true,"app":"Siphon"}
```

鉴权原因：仅绑定回环挡不住浏览器里的网页——任意网页都能向 `127.0.0.1` 发跨站 POST（简单请求无需预检），旧版响应还带 `Access-Control-Allow-Origin: *`，网页可直接读回任务列表（任务 URL 可能内嵌凭据）。现在响应不带 CORS 头、接口要求 Bearer 令牌，两条路都封死。MCP 服务（`17802`）同样要求 Bearer 令牌；aria2 RPC（`6800`）以 `--rpc-secret` 保护，每条 RPC 前置 `token:` 参数。

aria2 会话持久化：启动即带 `--save-session`（每 30 秒落盘），退出时 SIGTERM 优雅停止并同步写盘；重启后以 `--input-file` + `--deferred-input` 重载，Siphon 按源 URL / 磁力 BTIH 把 aria2 内的既有下载重新认领到任务上，配对的旧任务恢复为暂停态，未配对的留在 aria2 里静默暂停。

`Resources/BrowserExtension/` 提供 Manifest V3 扩展源码；App 会把它同步成两个可直接加载的目录：`~/Library/Application Support/Siphon/BrowserExtensions/Chromium`（Chrome / Edge / Brave / Opera / Vivaldi）与 `.../Firefox`（Firefox 系，manifest 已带 `browser_specific_settings`），并额外生成 `SiphonExtension.xpi`。扩展优先走 Native Messaging 网关，令牌由网关从上述 `0600` 文件带外读取；HTTP 回退需在 popup 的「设置」页手动粘贴一次令牌。`/ping` 只做存活探测，任何情况下都不下发令牌。仅绑定回环地址，不监听公网。「自动捕获复制的下载链接」与「启用本地控制接口」两个开关的状态会持久化，重启后自动恢复。

网关同时接受 MDM 的扁平消息（无 `type`）：`hello` / `rules` → `POST /rules`，`recent` → `GET /recent`，`downloadAct` → `POST /act`，下载交接 → `POST /browser/add`（`referrer`、`cookies`/`cookieJar`、`userAgent`、`filename`、`finalUrl`、`size`、`mime`、`post`、`private`、`proxy` 等字段原样转发，App 侧按能力取用）。旧版 `{type:"add"|"ping"|"recent"}` 继续可用。

### 8.1 命令行与启动开关

`SiphonCLI` 覆盖 30 个子命令（`add` / `list` / `get` / `status` / `pause` / `resume` / `priority` / `pause-all` / `resume-all` / `remove` / `remove-completed` / `start-queue` / `stop-queue` / `queues` / `config` / `config-set` / `torrents` / `torrent-info` / `torrent-select` / `torrent-rename` / `torrent-recheck` / `video-info` / `api-status` / `schema` …），退出码固定为 0 成功 / 1 用法错误 / 2 无法连接 / 3 API 错误 / 4 鉴权失败：

```bash
export SIPHON_TOKEN=$(cat "$HOME/Library/Application Support/Siphon/local-api-token")
SiphonCLI status
SiphonCLI add https://example.com/file.zip --queue main
SiphonCLI torrents && SiphonCLI torrent-select <id> 1 3 5
SiphonCLI video-info https://www.youtube.com/watch?v=… --quality 1080p
SiphonCLI schema            # 与 REST / MCP 共用的 JSON Schema
```

`GET /schema` 返回同一份版本化契约；所有写请求可带 `Idempotency-Key`，同一键+同一请求体重放首个成功响应，同键不同体返回 `409`。错误响应同时给出 `code`（`invalid_params` / `not_found` / `conflict` / `idempotency_conflict` / `upstream_failure` …）与旧版 `error` 文本。

IDM 式启动开关同样可用（`/` 或 `-` 前缀、大小写不敏感）；第二个实例会把命令交给已运行实例后静默退出：

```bash
open -a Siphon --args /d https://example.com/a.iso /p ~/Downloads /f a.iso
open -a Siphon --args /d https://example.com/a.iso /a   # 仅加入列表，不开始
open -a Siphon --args /s /exit                           # 启动主队列后保存退出
open -a Siphon --args /startup                           # 后台隐藏启动
```

### 8.2 各协议公开自测链接

`Resources/TestLinks/siphon-test-links.txt` 收录可直接粘贴到「新建下载」的公开链接，按协议分组；同目录还有 `siphon-test.m3u`（批量列表）、`siphon-test.json`、`siphon-test.meta4`（Metalink）。专用链是把其中的 W3C `dummy.pdf` 按 `AA/ZZ` 等规则编码而来，Magnet 的 infohash 由 WebTorrent 公开的 Sintel torrent 实际算出。

在 macOS 27.2 上通过本地控制接口把 14 类链接喂进真实 App 实测：HTTPS / FTP / 带凭据 SFTP / 迅雷链 / `data:` / `file://` / WebDAV 网关 / IPFS 网关 / HLS（本地与 Apple 公开流）/ DASH / Metalink / M3U 批量全部 `completed` 并校验字节；Magnet 保持 `active`（等待 DHT / peer，属正常）。测试也发现并修掉了两个真实缺陷：`ipfs://CID` 规范化多带尾斜杠导致网关 404；HLS/DASH 把「段数」当「字节数」上报，使 1.4 MB 的流显示成 `180/180`。

需要自备服务端或凭据的协议无法用公开匿名链接覆盖：SMB / NFS / AFP（需本机共享或挂载）、S3（需在「设置 → 协议网关」填密钥）、eD2K（匿名环境无源且未配服务器时明确报 `noSources`）、DRM 与网盘私有协议。公共 IPFS 网关（`ipfs.io`、`dweb.link`、`cloudflare-ipfs.com` 等）在本机网络下均超时，需在设置里换成自己可达的网关。

---

## 9. 后续路线建议

> 状态：✅ 已完成 · ⚠️ 部分完成 · ⬜ 未开始（本轮安全加固后同步）

1. ⬜ eD2K 补齐 eMule 栈：Kad UDP DHT 找源、协议混淆/加密、源交换与信用系统（客户端 TCP 传输已完成，见 §5）
2. ⬜ HLS→通用单文件 MP4 的重封装管线（DASH 已由 AVFoundation 完成）；若捆绑 `ffmpeg` 可直接 `-c copy`，否则需纯 Swift MP4 demux/remux
3. ⬜ Usenet：NNTP over TLS + NZB + yEnc + PAR2 修复
4. ⬜ BT v2 / WebTorrent；HTTP/3 跟随系统 `URLSession` 协商，工程内没有独立 QUIC 内核
5. ⚠️ WebDAV 目录浏览与上传（PROPFIND 递归）；当前支持单文件下载
6. ✅ 持久化已改为 `tasks.json` 原子写 + `.bak` 回滚 + 崩溃恢复；⚠️ 段级续传记录仍是 sidecar JSON，可评估迁到 SQLite/WAL
7. ✅ 签名基础设施（entitlements、Hardened Runtime 可选签名、`notarize.sh`、更新包签名身份校验）已就位；⚠️ **实际 Developer ID 签名与公证仍需账号凭据**，见 §11
8. ✅ BT 文件选择（Tracker 管理、RSS 订阅、下载完成脚本亦已实现）
9. ⬜ 进程级插件沙箱：插件能力已收窄为 manifest 声明的 `network:host` 白名单（`fetchSync` 8 秒超时、2 MiB 上限、不跟随重定向）+ 每插件独立的 `storage`（≤256 KiB），解析在工作线程串行执行；但 JavaScriptCore 仍与 App 同进程、纯 JS 死循环无法中断，见设置页说明
10. ⚠️ 关键路径的 XCTest / UI 测试与覆盖率门槛：当前是手写 `swiftc` 回归套件（34 步）+ GitHub Actions CI；套件已自带源码清单一致性检查，但尚无行覆盖率门槛
11. ✅ 本轮 P0/P1 加固已落地：本地令牌带外分发、更新链来源与签名校验、文件名/归档/后处理加固、MainActor 隔离、签名与公证基础设施、校验和全引擎覆盖、Webhook SSRF 防护、UI 侧栏死开关与文档一致性
12. ⬜ 剩余 P2：Keychain ACL 收紧、S3 Access Key 移出 UserDefaults、resume sidecar HMAC、Strict Concurrency complete、`@unchecked Sendable` 逐个复核、ExternalRunner 超时、URL scheme 白名单、本地化 / 无障碍 / 通用二进制

---

## 10. 应用图标

`scripts/MakeIcon.swift` 是唯一的矢量源（CoreGraphics），`./scripts/make-icon.sh` 生成全部产物。设计遵循 macOS Big Sur+ 应用图标规范：

- **方形、不透明、不自带圆角**：由系统统一套用连续曲率圆角遮罩；已用 `NSWorkspace` 解析 `Siphon.app` 实测，系统渲染出的图标自动带圆角且无裁切
- **主体位于安全区**：单一白色圆润下载符号（箭头 + 落点横条），四周留白约 20%，不含任何文字
- **层次克制**：青蓝 → 靛蓝 → 紫的对角渐变、左上柔光、顶部玻璃高光、极淡的斜向流线（呼应「虹吸」），符号一次柔和投影
- **每个尺寸独立渲染**：16 / 32 / 128 / 256 / 512 及各自 @2x 共 10 张，而非从 1024 缩放；`<64px` 自动简化（去掉托盘与阴影、加粗笔画、纯白主体），菜单栏与列表视图下仍可辨识
- **主图无 alpha 通道**：`AppIcon-1024.png` 由纯 `CGContext` 输出 RGB；`.icns` 经 `iconutil` 生成并已往返校验 10 个尺寸齐全

除图标资源外，仓库还附带 `Resources/Assets.xcassets/AppIcon.appiconset/`，可直接用 Xcode 打开。

> macOS 26 的**分层玻璃图标**需要 Apple Icon Composer 产出的 `.icon` bundle（含玻璃层与 Clear / Dark / Tinted 变体）。当前交付的是标准不透明 `.icns`，系统会自动套用圆角；本机未安装 Icon Composer CLI，因此没有生成 `.icon`。这与 §7 的界面液态玻璃是两件事。

---

## 11. 签名、沙盒与公证

**当前交付状态：adhoc 签名，未公证，未启用 App Sandbox。** 本机没有 Developer ID 证书，因此 `build-app.sh` 默认产物只能在本机直接打开；一旦通过下载/网络传输带上 `com.apple.quarantine`，Gatekeeper 会拒绝。正式分发必须完成下表三步。

已发布的 **v0.5.1** Release 同样是 adhoc 产物：下载后首次打开需右键点「打开」，或执行 `xattr -dr com.apple.quarantine /Applications/Siphon.app` 清除隔离属性。

| 步骤 | 命令 | 前置条件 |
|---|---|---|
| 1. 用开发者身份签名 | `SIPHON_SIGN_IDENTITY="Developer ID Application: Name (TEAMID)" SIPHON_SANDBOX=1 ./scripts/build-app.sh` | Apple Developer Program、`Developer ID Application` 证书 |
| 2. 生成 DMG | `./scripts/make-dmg.sh` | 同上 |
| 3. 公证 + staple | `NOTARY_PROFILE=AC_PASSWORD ./scripts/notarize.sh build/Siphon.app` → 重新执行第 2 步 | `xcrun notarytool store-credentials`（Apple ID / Team ID / App 专用密码） |

非 adhoc 构建会自动启用 **Hardened Runtime**（`--options runtime --timestamp`）、附加 `Resources/Siphon.entitlements`，并对嵌套的 `aria2c` / `SiphonNM` / Homebrew dylib 逐个签名后附加 `Resources/SiphonHelper.entitlements`。签名结束后脚本强制 `codesign --verify --deep --strict`，失败即退出（旧版只打印警告）。`notarize.sh` 会校验签名身份与 runtime 标志，再走 `notarytool submit --wait` → `stapler staple` → `spctl -a -vvv`。

**为什么沙盒默认关闭**：Siphon 目前会写入用户自选的任意下载目录、启动外部进程（`curl` / `scp` / `rsync` / `unzip` / `/bin/sh` 后处理）、绑定 17801/17802 回环端口、读写登录钥匙串、执行 JavaScriptCore（PAC / 插件）。这些能力在 App Sandbox 下需要逐项申请 entitlement 并用 security-scoped bookmark 重写文件访问，直接开启会让现有功能静默失效。随附的 entitlements 是可审计的**迁移起点**（含 `network.server`、`files.user-selected.read-write`、`cs.allow-jit`、`cs.disable-library-validation` 等），启用前必须按 §4 的验证套件与实网冒烟清单逐项复测。

即便完成公证，也请注意 §9 与审计结论中的边界：adhoc 构建下自动更新的 HTTPS feed 哈希是唯一信任根；Developer ID 构建会额外校验更新包的签名身份与当前应用一致（见 `UpdateChecker.verifyStagedBundle`）。

---

## 12. 许可证与第三方

本仓库 Swift 源码采用 **MIT**（见 [LICENSE](LICENSE)）。aria2 为 **GPLv2**，**不随本仓库分发**：Siphon 以独立进程 + JSON-RPC 调用 `aria2c`，不链接 `libaria2`、不合并二进制，因此应用自身不必 GPL 化。

`build-app.sh` 会从本机 Homebrew 复制 `aria2c` 及其依赖库到 `.app` 中；**再分发该 `.app` 时需自行履行 aria2 的 GPLv2 义务**（提供对应源码，或仅分发上游未修改二进制）。可选的 `ffmpeg` 同理，其许可证取决于构建配置。若将来改为链接 `libaria2`，需重新评估合规义务。
