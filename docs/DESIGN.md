# 设计取舍与路线

> 为什么选这套技术栈、按什么产品契约重写交互层、哪些路线明确不做。
> 返回 [README](../README.md) · 模块分层见 [ARCHITECTURE.md](ARCHITECTURE.md)

## 技术选型

在对比了 aria2、FluxDown、Gopeed、AB Download Manager、Motrix、Persepolis、HyperDM 七个项目后，取舍如下：

| 需求 | 决策 |
|---|---|
| 稳定 + 性能 | HTTP/HTTPS/FTP 及所有前端协议由**零依赖 Swift 原生引擎**（`URLSession` + Range 分段 + work-stealing）承担；aria2 只作可选外挂 |
| 小体积 | Swift 原生编译，无 Electron / Flutter / JVM 运行时；aria2c 单文件约 3–5 MB |
| 全协议 | 原生引擎覆盖 HTTP(S)/FTP 与专用链、WebDAV、S3、IPFS 网关等；aria2 独立进程覆盖 BT / Magnet / Metalink / SFTP；另有 HLS / DASH / eD2K / curl 协议族 / SCP / rsync / NFS / 本地文件与批量列表（见 [协议矩阵](PROTOCOLS.md)） |
| 真原生 | SwiftUI + AppKit，`.app` bundle，非 WebView 外壳 |
| 集各家所长 | 队列与调度（AB DM / HyperDM）、限速（Motrix / HyperDM）、剪贴板监听（HyperDM）、浏览器/REST 集成（Gopeed / AB DM）、aria2 JSON-RPC（Motrix / Persepolis）、**动态分段 work-stealing（FluxDown）**、**任务事件 Webhook（FluxDown）**、**多 CDN 故障转移（FluxDown）**、**就地扩容 TrueSize 修正（FluxDown）**、**MCP Server（FluxDown / Gopeed）**、**自动归类归档（HyperDM）**、**PAC 代理判定（FluxDown）** |

**许可证关键**：aria2 是 GPLv2。本工程以**独立进程 + JSON-RPC**调用 aria2c，不链接 `libaria2`、不合并二进制，因此应用自身不必 GPL 化。若改为链接 libaria2，需重新评估合规义务。

## 按 Mister Download Manager 重写（MDM 对齐层）

本项目现已按 `misterdownloadmanager-main` 的**产品形态与工程契约**重写交互层，同时保留 macOS 原生 Swift 技术栈与已验证的下载引擎（egui/Windows 自绘体系不可直接移植）。

| MDM 契约 | Siphon 实现 |
|---|---|
| `Queued / Downloading / Stopped / Complete / Error` 五态 | `macos/Sources/Siphon/MDM/ProductStatus.swift` 的 `MDMStatus`，映射原有 `DownloadState`，旧 `tasks.json` 不需迁移 |
| All Downloads / Unfinished / Finished / Queues 分类树 + 内置文件类型 | `MDMCategoryTreeView`，宽度固定 143pt |
| 14 槽列表（File Name / Q / Size / Status / Time left / Transfer rate / …） | `TaskTableRepresentable` 用 AppKit `NSTableView` 实装 14 列：可拖宽、可重排、可显隐、点表头排序、每列独立过滤，列宽/顺序/过滤条件持久化 |
| 工具栏 8 槽 + 更多菜单 | 当前 `ContentView+Toolbar.swift`：左侧栏开关、标题 + 新建下载、下载小窗、暂停/继续所选、删除所选、更多菜单（删除已完成 / 停止全部 / 启停全部队列 / 计划任务）、搜索、右侧栏开关；设置走标准 ⌘,（应用菜单 → 设置…），不占工具栏位。历史 MDM「11 项直达」口径已调整 |
| Tasks / File / Downloads / View / Help 菜单 | `SiphonApp.swift` 的 `SiphonCommands`，每个工具栏动作都有菜单入口 |
| 独立进度窗口：Status / Limiter / Completion 三 tab、分段位图、连接表 | `Views/MDM/MDMProgressPanel.swift` |
| 单一设置窗口（⌘,）18 页侧栏 | `Views/SettingsSection.swift` + `Views/SettingsView.swift`。此前存在两套互不相干的偏好界面：macOS `Settings` 场景（7 个 tab）与 MDM 风格的「选项」sheet（13 页），二者瓜分同一批 `UserDefaults` 且各自都配不全。现已合并为唯一的设置窗口：侧栏 5 组 18 页，卡片式页面复用原「选项」内容，`Form` 页面保持系统原生风格；不再有 sheet、不再有第二个 ⌘, 绑定 |
| 统一 Command / ListAnswer / RecentAnswer 契约 | `MDM/ProductContract.swift` + `MDM/StoreMDMBridge.swift` |
| 远程/popup 答案不含本地路径 | `GET /recent`（Bearer）+ `MDMRecentAnswer` 结构化保证 |
| 角色化色板 + 10 套主题（覆盖全部界面与对话框）+ 100–200% 界面缩放 + i18n 通道 | `MDM/ThemeSystem.swift`、`MDM/I18n.swift`、`tools/i18n/extract.py` |
| 扩展 popup 三页 Downloads / This page / Settings | `macos/Resources/BrowserExtension/popup.*`（当前）：Downloads 搜索与状态筛选、暂停/继续/移除/清空已完成；This page 的 HLS/DASH/音视频清单、img/srcset 图片收集与宽高筛选、站点放行；Settings 的接管开关、代理显示、发送通道与「打开 Siphon 设置」（`siphon://options`）；只有 App 接受任务后才取消浏览器下载 |
| 扩展连接握手 hello / rules | `BrowserCaptureRules` + `POST /rules`：把文件类型、排除站点、排除地址、最小体积、种子开关、按浏览器接管开关下发给扩展，改完即生效（无需重启浏览器） |
| 原生网关自愈与连接状态 | 每次启动为已安装的 Chrome / Edge / Brave / Opera / Vivaldi / Chromium / Firefox / Zen / LibreWolf / Waterfox 补齐或修复清单（`repairIfNeeded`），`/extension-seen` 记录各浏览器与扩展版本；统一在「设置 → 浏览器扩展」查看 |
| 浏览器扩展独立入口 | 「设置 → 浏览器扩展」单页承载：网关安装/修复/卸载、扩展目录、已连接浏览器、接管规则与浮钮大小，不再埋在「站点与登录 / 系统集成」里 |
| 扩展安装引导 | 扩展带固定 Chromium ID（`manifest.json` 的 `key`）与独立 Firefox 包。「设置 → 浏览器扩展」会为已安装浏览器写好原生网关、把扩展同步到稳定目录（`~/Library/Application Support/Siphon/BrowserExtensions/{Chromium,Firefox}`）、复制路径并打开对应扩展页；Chrome 44+ 已禁止本地 CRX 静默安装，因此改为一次「加载已解压的扩展程序」，Firefox 用 about:debugging 临时载入（或 Nightly 关闭签名校验后装 .xpi） |
| 浏览器交接字段 | `cookies`/`cookieJar`、`referrer`/`pageUrl`、`userAgent`、`filename`（`nameGuessed` 时不覆盖服务端文件名）、`finalUrl` 一次性回退、`size`/`mime`、表单 `post`/`postType` 单流重发、按任务代理/PAC、私有窗口标记（Cookie 永不落盘） |
| 扩展右键与批量 | 链接 / 图片 / 媒体 / 选区 / 本页 / 本页全部链接 / 本页全部图片；批量 4 路并发并带 `linksPart`；Option/Alt 点击与右键「用浏览器下载」保留给浏览器 |
| 视频浮钮 | `page.js` 在每个 `<video>` 上覆盖「发送到 Siphon」，跟随滚动与全屏容器，发送中/已发送/失败三态；优先发送嗅探到的 HLS/DASH，无流时回退视频直链；检测到 EME 加密时标注「受 DRM 保护」并禁用 |
| 页面早期拦截 | 已知文件扩展名的链接在点击时先问 Siphon：接受则不产生浏览器请求，一次性签名链接不会被烧掉；拒绝或失败则自动恢复浏览器导航，并先登记 browser-pass 避免二次交接 |
| 扩展捕获判定 | 按 App 的 `rules` 判断类型、站点、地址、最小体积、种子与 `opened`；自动捕获先暂停浏览器副本，App 接受后才取消，失败则恢复 |
| 扩展 51 个 locale | `macos/Resources/BrowserExtension/_locales/`（当前）：51 个 Chrome WebExtension `_locales` 语言目录，简繁英人工文案、其余回退英文；生成器 `tools/i18n/extension_locales.py` |

**边界**：MDM 的 87 种语言选择器与 RTL 已迁入（92 个语言 TSV + manifest；选择器 87 语言）；仍未移植的是 gallery-dl 图库对话框与官网/基准营销站；Safari 扩展包装（需 Apple 开发者账号与完整 Xcode）与签名/公证（需 Developer ID）已明确不做。这些属于 MDM 生态层，不影响本机的下载核心。

---

## 后续路线与明确取舍

> 状态：✅ 已完成 · ⚠️ 部分完成 · ⬜ 未开始（本轮安全加固后同步）

1. ⬜ eD2K 补齐 eMule 栈：Kad UDP DHT 找源、协议混淆/加密、源交换与信用系统（客户端 TCP 传输已完成，见 [PROTOCOLS.md](PROTOCOLS.md) 的 eD2K 一节）
2. ⬜ HLS→通用单文件 MP4 的重封装管线（DASH 已由 AVFoundation 完成）；若捆绑 `ffmpeg` 可直接 `-c copy`，否则需纯 Swift MP4 demux/remux
3. ⬜ Usenet：NNTP over TLS + NZB + yEnc + PAR2 修复
4. ⬜ BT v2 / WebTorrent；HTTP/3 跟随系统 `URLSession` 协商，工程内没有独立 QUIC 内核
5. ⚠️ WebDAV 目录浏览与上传（PROPFIND 递归）；当前支持单文件下载
6. ✅ 持久化已改为 `tasks.json` 原子写 + `.bak` 回滚 + 崩溃恢复，并新增 `tasks-index.sqlite3` 派生索引（WAL，按状态计数）；⚠️ 段级续传记录仍是 sidecar JSON，可评估迁入
7. ✅ 签名基础设施（entitlements、Hardened Runtime 可选签名、`notarize.sh`、更新包签名身份校验）已就位；⚠️ **实际 Developer ID 签名与公证仍需账号凭据**，见 [CONTRIBUTING.md](../CONTRIBUTING.md#签名沙盒与公证) 的「签名、沙盒与公证」一节
8. ✅ BT 文件选择（Tracker 管理、RSS 订阅、下载完成脚本亦已实现）
9. ⬜ 进程级插件沙箱：插件能力已收窄为 manifest 声明的 `network:host` 白名单（`fetchSync` 8 秒超时、2 MiB 上限、不跟随重定向）+ 每插件独立的 `storage`（≤256 KiB），解析在工作线程串行执行；但 JavaScriptCore 仍与 App 同进程、纯 JS 死循环无法中断，见设置页说明
10. ⚠️ 关键路径的 XCTest / UI 测试与覆盖率门槛：当前是手写 `swiftc` 回归套件（34 步）+ GitHub Actions CI；套件已自带源码清单一致性检查，但尚无行覆盖率门槛
11. ✅ 本轮 P0/P1 加固已落地：本地令牌带外分发、更新链来源与签名校验、文件名/归档/后处理加固、MainActor 隔离、签名与公证基础设施、校验和全引擎覆盖、Webhook SSRF 防护、UI 侧栏死开关与文档一致性
12. ⬜ 剩余 P2：Keychain ACL 收紧、S3 Access Key 移出 UserDefaults、resume sidecar HMAC、Strict Concurrency complete、`@unchecked Sendable` 逐个复核、ExternalRunner 超时、URL scheme 白名单、本地化 / 无障碍 / 通用二进制
