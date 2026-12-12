# 架构与并发模型

> 一次下载从 URL 入队到字节落盘要经过哪几层、每层的职责边界、哪些状态跨线程。
> 返回 [README](../README.md) · 协议分工见 [PROTOCOLS.md](PROTOCOLS.md) · 界面层见 [UI.md](UI.md)

## 分层

| 层 | 位置 | 职责 | 不许做的事 |
|---|---|---|---|
| 界面层 | `Views/`、`AppDelegate.swift` | SwiftUI/AppKit 呈现、工具栏与菜单、系统集成（Dock / 菜单栏 / 通知 / Quick Look） | 不直接读写任务状态，不自己调引擎 |
| 产品层 | `MDM/` | 五态映射、分类树、`MDMCommand` 契约、主题、i18n | 不含传输逻辑 |
| 任务层 | `Managers/DownloadStore/` | 唯一数据源：任务增删改、调度、队列、持久化、REST/MCP 命令落地 | 不知道协议细节，只选引擎 |
| 引擎层 | `Engines/` | `DownloadEngine` 的十个实现（aria2 / 原生 HTTP / HLS / DASH / eD2K / curl 族 / 系统工具 / 本地 / yt-dlp / gallery-dl），负责真实传输与进度上报 | 不碰 UI，不直接落库 |
| 协议适配 | `Protocols/` | `URINormalizer` 统一入口：专用链解码、网关重写、播放列表展开 | 不发起传输 |
| 本地服务 | `BrowserExtension/`、`Managers/PreviewServer*` | 回环 HTTP（17801 控制 / 17802 MCP / 17803 预览） | 不绕过任务层改状态 |

## 一次下载的数据流

1. **规范化**：URL 交给 `URINormalizer`，产出 `URL + 请求头 + 原始协议徽章`。专用链（迅雷 / 快车 / QQ旋风）在这里解码，WebDAV / IPFS / S3 在这里改写成 HTTPS，M3U/PLS 在这里展开成多条。
2. **建任务**：`DownloadStore.add` 做去重（同 URL / 同 BTIH）、命名冲突解决、`ConflictPolicy` 落盘决策，写入内存与 `tasks.json`。
3. **选引擎**：按 `DownloadProtocol.transport` 在 `DownloadEngine.canHandle` 之间路由；aria2 实例按需拉起，原生引擎常驻。
4. **传输**：引擎在后台 `Task` 中推进，通过 `EngineDelegate`（`@MainActor` 协议）回报字节与状态；预览水位同时写给 `PreviewRegistry`。
5. **终态校验**：非 aria2 引擎在报 `.completed` 前用 `CompletionSizePolicy` 以独立字节数核对落盘文件，零字节或截断不算成功。
6. **收尾**：原子改名 `.part → final`、写 `kMDItemWhereFroms`、按扩展名归档、发通知与 Webhook、更新 Dock 与菜单栏。

## 并发与隔离

| 边界 | 机制 | 原因 |
|---|---|---|
| 任务状态 | `DownloadStore` 为 `@MainActor` | SwiftUI 观察与改写必须同域，避免锁和 UI 竞争 |
| 引擎 → 任务层 | `EngineDelegate` 声明为 `@MainActor` 协议，引擎侧 `await delegate?.` | 回调天然跳回主 actor，引擎线程不必知道 UI 存在 |
| 引擎内部共享表 | aria2 的 GID 映射、预览水位等用 `NSLock` 保护的引用类型（`@unchecked Sendable` + 锁） | 这些表被提交路径、WebSocket 回调、轮询循环同时触碰，跨 actor 传递裸字典会撕裂 |
| 分段并发 | `SegmentAssembler` 用 `TaskGroup` + 有界并发，按区间派发 | 动态分段 work-stealing 需要运行时可重排任务 |
| 回环服务 | `NWListener` + 并发 `DispatchQueue`；handler 回到主 actor 才改 store | 网络回调不占主线程，状态修改仍串行 |
| 字节泵 | 预览流用 `withCheckedThrowingContinuation` 桥接 `NWConnection.send` | 回调式 API 转 async，等待期间不占线程 |

原则：**同一个可变状态只有一个归属域**。需要跨域时传值（snapshot），不传引用。

## 状态机

`DownloadState` 是持久化的真相，`MDMStatus` 是展示给 MDM 契约的五态视图，二者一一映射，旧 `tasks.json` 无需迁移。

| 内部状态 | MDM 五态 | 说明 |
|---|---|---|
| `active` | Downloading | 有活跃传输 |
| `pending` | Queued | 排队等槽位或时段窗口 |
| `paused` | Stopped | 用户暂停、断网暂停、做种上限触发 |
| `completed` | Complete | 终态，且已通过完成尺寸校验 |
| `error` | Error | 带 `errorMessage`，可重试 |
| `removed` | —（不出现在列表） | 仅移出列表，文件保留 |

## 持久化与恢复

- **任务库**：`tasks.json` 原子写（临时文件 → `rename`）+ 同目录 `.bak` 回滚 + 启动时崩溃恢复。
- **分段续传**：每个任务在下载目录旁写 sidecar JSON，由 `SidecarSaver` 节流落盘；解析失败即从头下载，不会读到半截状态。
- **aria2 会话**：启动带 `--save-session`（30 秒落盘），退出 SIGTERM 优雅停止；重启后按源 URL / BTIH 把既有 GID 认领回任务，并一律置为暂停。
- **自更新残留**：新版先暂存到 `~/Library/Application Support/Siphon/Updates`，由 detached 助手在本进程退出后 `ditto` 到 `<App>.new.<pid>`、换入、失败回滚、清理暂存并重新 `open`。中途崩溃留下的 `<App>.old` / 暂存副本在下次启动时由 `UpdateChecker.cleanupStaleBackup` 清除。

## 目录结构

仓库顶层按「平台 / 共享 / 来源」分成五个互不相交的分区，避免命名、依赖与构建冲突：

| 分区 | 职责 | 构建链 |
|---|---|---|
| `macos/` | macOS 原生客户端（Swift/SwiftUI/AppKit），源码、资源、测试、生成 i18n | `macos/Package.swift`（`swift build --package-path macos`）+ `scripts/build-app.sh` |
| `windows/` | WinUI 3 原生移植（C#），自带资源与安装器 | `windows/` 下独立 PowerShell / msbuild |
| `rust/` | Rust 客户端：15 个 crate 的 Cargo workspace，含 egui 桌面 UI | `rust/Cargo.toml`（`cargo build --manifest-path rust/Cargo.toml`） |
| `shared/` | 三端共用的文案键集 `i18n/keys.txt`、规则用例 `specs/`、跨语言契约 `contracts/` | 由脚本读取，不作为源码编译 |
| `third_party/` | 借鉴来源登记 `upstreams.toml`、`incoming/` 快照、`patches/`、`ATTRIBUTION.md` | 只由 `scripts/sync-upstreams.py` 管理 |

`scripts/` 与 `tools/` 只放根级工具；各平台私有脚本留在本平台目录内。新增平台时新建顶层分区，不向 `macos/` 或根级塞入另一语言的代码。**根目录不放任何语言的包清单**：SwiftPM 清单在 `macos/`，Cargo 在 `rust/`，msbuild 在 `windows/`，三端各自自包含。

下面是当前 macOS 客户端的详细树：

```
macos/Sources/Siphon/
  SiphonApp.swift              @main 入口，单窗口 Window + Settings scene + 菜单栏 Commands
  Models/                         协议枚举、任务、进度、状态
  Engines/
    Engine.swift                  统一引擎协议 + 主线程回调协议
    Aria2/                       进程引导、JSON-RPC 客户端、GID 映射与轮询
    Shared/SegmentAssembler.swift  HLS/DASH 共用的并发分段装配器
    Shared/ExternalRunner.swift    外部进程执行器（stdout/stderr 重定向到文件，避免管道死锁）
    NativeHTTP/                  原生 HTTP(S)/FTP 分段引擎（按职责拆分为 17 个文件）
      HTTPDownloadEngine.swift     类型声明 + 存储属性 + 协议入口方法
      HTTPDownloadEngine+*.swift   扩展：CoreFlow 入口 / Transfer 传输主流程 / Workers 工作池 / Streaming 流式下载 / ChecksumProbe 校验探测 / ProgressTracker 进度节流
      SegmentCoordinator.swift     动态分段 + work stealing 协调器
      TaskThrottler.swift          单任务令牌桶限速
      DomainConnPolicy.swift       域名连接数策略缓存（24h TTL）
      DownloadSidecar.swift        断点续传 sidecar 模型 + 读写
      SidecarSaver.swift           节流的 sidecar 落盘器
      SizePlan.swift               服务端扩大 total 时的原地扩容计划
      LowSpeedPolicy.swift         低速熔断阈值
      MirrorSelector.swift         多镜像故障转移选择器
      HostHealthStore.swift        按主机的健康度记忆（失败降权 / 恢复）
      NetworkInterfaces.swift      默认出口网卡与 IPv4 地址枚举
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
    CommandRegistry.swift        ⌘K 命令面板的动作元数据（执行仍交回 ContentView）
    ClipboardMonitor.swift       剪贴板链接捕获
    WebhookManager.swift         任务终态事件 Webhook（JSON POST + HMAC-SHA256 签名）
    SystemPresence.swift         菜单栏图标 + 通知（主类、存储属性、通知枚举）
    SystemPresence+*.swift       MenuBar / NotificationPrefs / Notifications
    PreviewServer.swift          边下边播回环 HTTP（Range 206/416、令牌、Host 校验）
    PreviewServer+*.swift        Request 请求解析路由 / Streaming 水位感知字节泵
    PreviewRegistry.swift        预览字节水位（引擎上报 → 服务端门控）
    TaskIndexDatabase.swift      SQLite 派生任务索引（WAL，按状态计数；JSON 快照仍为权威，索引仅在一次快照与三代备份都不可读时兜底恢复）
    TaskEventLog.swift           任务生命周期事件（200 条环形缓冲 + JSONL；写盘在串行 utility 队列，退出前 flush）
    PortMapper.swift             UPnP / NAT-PMP 端口映射与回收（退出时 unmapAll，不留路由器转发规则）
    UpdateChecker.swift          自更新（Atom/资产页零配额发现、REST 补充、6 小时启动检查）
    UpdateChecker+*.swift        VersionRules 纯策略（含资产页解析）/ BundleTrust 签名与身份 / Install 下载→解包→交接助手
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
    ProductIdentity.swift          应用身份、`.mdm.part`（含 `.part` 兼容）命名契约、数据目录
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
    SettingsSection.swift         设置窗口的侧栏（5 组 / 18 页）与「简洁 / 高级」可见性规则
    SettingsView.swift            唯一设置窗口：侧栏 + 详情（⌘,）
    SettingsGeneralView.swift     通用页：原「设置·通用」与「选项·通用」的并集
    SettingsIntegrationView.swift 集成设置（主视图 + 18 个 Section 计算属性调度）
    SettingsIntegrationView+*.swift  Basics / Integrations / Advanced / Helpers
    BrowserExtensionSettingsView.swift  浏览器扩展设置（含网页视频浮钮大小）
    MDM/
      MDMOptionsView+*.swift      卡片式设置页（FileTypes / Browser / General / Downloads /
                                  Advanced / Components）。文件名沿用历史名称：这些页面
                                  原是独立「选项」窗口的内容，现在由 SettingsView 承载。
      MDMDialogs.swift            地址 / 链接抓取对话框
      MDMDialogs+*.swift          Tasks 任务类 / Info 信息类对话框
      MDMProgressPanel.swift      进度窗口控制器 + 主视图
      MDMProgressView+Torrent.swift  BT 五标签页
    ...                          检查器 / 设置 / 表单
macos/Resources/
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
macos/Tests/                           向量、解析、协议矩阵与端到端测试
  ProtocolTests/                 协议适配与 file/data/libcurl 真实落盘

## 单一职责与文件规模

拆分规范、可见性约定与验证循环见 [CONTRIBUTING.md](../CONTRIBUTING.md)。当前 `macos/Sources/` 下 **257 个 Swift 源文件 + 39 个测试文件**；业务源码单文件 ≤ 500 行（最大 `AppDelegate.swift` 496 行），3 份生成式语言目录各 692 行。
