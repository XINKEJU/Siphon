# Siphon Windows 移植差距审计

> 审计对象：`windows/` 下的 C# / WinUI 3 实现
> 对照基准：本目录 [FEATURE-INVENTORY.md](FEATURE-INVENTORY.md) 的 A/B/C/D/E/F 六组共 **96 项**功能
> 审计方式：**静态代码审计**（逐项读取 `windows/src/**` 与 `windows/scripts/**`），未重新运行应用；
> 运行期结论仅引用 [README.md](README.md) 中已记录的实测结果
> 审计日期：2026-12-04
> 标记沿用清单图例：🟢 纯逻辑可平移　🟡 需替换平台 API　🔴 macOS 专有能力需重写　⛔ 平台不适用

---

## 0. 结论速览

**一句话：P0「能跑通的下载内核」已经完成，但离「可交付的 Windows 版 Siphon」还差整个产品层和全部系统集成。**

| 状态 | 项数 | 占比 |
|---|---:|---:|
| 已对齐 | 7 | 7.3% |
| 部分实现 | 30 | 31.3% |
| 未实现 | 59 | 61.5% |
| **合计** | **96** | **100%** |

按功能域：

| 功能域 | 已对齐 | 部分实现 | 未实现 | 该域判断 |
|---|---:|---:|---:|---|
| A 窗口、列表与产品壳（20） | 2 | 5 | 13 | 只有主窗口骨架可用，产品级交互几乎空白 |
| B 下载引擎与协议（22） | 0 | 6 | 16 | HTTP 单流 + aria2(BT/Magnet) 可用，协议矩阵大片缺失 |
| C 任务、队列与策略（20） | 1 | 5 | 14 | 任务模型/持久化可用，策略层基本未接 |
| D 浏览器扩展与自动化（14） | 2 | 4 | 8 | 本地接口与网关通了，扩展本体和自动化全缺 |
| E 主题、缩放与 i18n（10） | 1 | 5 | 4 | 三套主题色板，无 i18n、无缩放 |
| F 存储、日志与发布（10） | 1 | 5 | 4 | 数据目录可用，日志/单实例/签名全缺 |

**四个已经真正闭环的纵向链路：**

1. 添加任务 → 原生 HTTP 单流下载 → `.siphon-part` 断点续传 → 校验和 → 原子改名。
2. Magnet / `.torrent` → aria2c 子进程（动态端口 + secret）→ `tellStatus` 回填进度 → 暂停/恢复。
3. UI / REST(17801) / CLI / 浏览器网关四方共用同一份 `DownloadManager` 任务状态。
4. `tasks.json` 原子持久化 + 崩溃后「下载中」回落为「已停止」。

**最关键的结论：** 当前完成度集中在「下载内核 + 最小壳」，而清单里占比最大的 **产品交互（11 项工具栏只是静态按钮，14 列表不能排序拖宽）、Options 13 页、每任务窗口、托盘/通知/热键/任务栏进度、URL scheme/单实例** 全部为 0。这些不是渐进优化，而是 Windows 版「像不像一个产品」的分水岭。

---

## A. 窗口、列表与产品壳（MDM 契约）

**域结论：** 主窗口的三栏结构、11 项工具栏、14 列表、分类导航、详情列、状态栏都已真实接入任务数据，属于「骨架完成」。但清单描述的**交互深度**几乎全部缺失：表格无排序/拖宽/重排/显隐/每列过滤/列宽持久化，无五组菜单与 20 个快捷键，Options 13 页、每任务进度窗口、下载浮窗、托盘、Dock 等价物（任务栏进度）、Quick Look、回收站、Shell 集成全部未实现。这是当前差距最大的一域（13/20 未实现）。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| A1 | 单窗口三栏主界面 | `Views/ContentView.swift:145-214` | 🟡 | 已对齐 | `MainWindow.xaml` NavigationView + 14 列表 + 300px 详情列；分类栏 232px（非 143pt）。 |
| A2 | 顶部 11 项直达工具栏 | `ContentView.swift` | 🟡 | 已对齐 | `CommandBar` 中 11 个 `AppBarButton`，无「更多」折叠。 |
| A3 | 14 列：排序/拖宽/重排/显隐/过滤/列宽持久化 | `Views/TaskTableView.swift:39-214` | 🟡 | 部分实现 | 14 列齐全但为固定 1912px 宽度，整表横向滚动；六项高级能力全部缺失。 |
| A4 | 分类树（含自定义分类） | `MDMCategoryTreeView` | 🟡 | 部分实现 | All/Unfinished/Finished/Queues + 7 个文件类型分类有计数；无自定义分类、无队列子节点。 |
| A5 | 底部状态栏 5 项 | `statusBar` | 🟢 | 部分实现 | 仅活动数 / 总速度 / 等待数；缺队列数、磁盘、网络。 |
| A6 | 详情列 / 预览列 | SwiftUI 私有列 + Quick Look 图标 | 🟡 | 部分实现 | 有进度、大小、速率、队列、时间、路径、打开文件/所在文件夹；无缩略图、无内容预览。 |
| A7 | 五组菜单 + 20 快捷键 | `SiphonApp.swift:87-289` | 🟡 | 未实现 | 无 `MenuBar`、无 `KeyboardAccelerator`，全部动作只能点按钮。 |
| A8 | 每任务进度窗口（三 tab、分段位图、连接表） | `MDMProgressPanel.swift` | 🟡 | 未实现 | 无第二个 Window，无 tab/分段条/连接表。 |
| A9 | Options 13 页 | `MDMOptionsView.swift`（82 KB） | 🟡 | 未实现 | 仅一个只读信息 `ContentDialog`，13 页一个都没建。 |
| A10 | 10 类对话框 | SwiftUI `.sheet` + `fileImporter` | 🟡 | 部分实现 | 有 Add URL / Add Torrent / Options 信息 / 搜索；缺 Link Grabber、Find、Scheduler、Properties、Verify、Columns、Recent、Shortcuts。 |
| A11 | 下载浮窗（无焦点、速度曲线、4 秒收起） | `DownloadPopupView.swift` | 🔴 | 未实现 | 无 `WS_EX_NOACTIVATE` 浮窗。 |
| A12 | 菜单栏常驻图标 + 面板 | `SystemPresence.swift` | 🔴 | 未实现 | 无 `Shell_NotifyIcon`、无托盘菜单/浮层。 |
| A13 | Dock 进度条 / 右键菜单 | `DockPresence.swift` | 🔴 | 未实现 | 无 `ITaskbarList3` 进度、无 Jump List。 |
| A14 | 拖出文件、拖入 URL/种子、剪贴板导入 | `NSItemProvider` / `NSPasteboard` | 🟡 | 未实现 | 无 DragDrop、无 Clipboard 监听。 |
| A15 | 空格 Quick Look / ⌘Y | `QuickLookController.swift` | 🔴 | 未实现 | 无应用内预览窗，也未接 Shell 预览处理程序。 |
| A16 | 删除进废纸篓、可恢复 | `NSWorkspace.recycle` | 🔴 | 未实现 | 「删除」只移出任务列表并保留文件，无回收站操作。 |
| A17 | 来源写入「来自何处」+ quarantine | `MacIntegrationModel.swift:202-223` | 🔴 | 未实现 | 未写 `Zone.Identifier` / 自定义 ADS。 |
| A18 | 服务菜单「用 Siphon 下载」 | `AppDelegate.downloadFromService` | 🔴 | 未实现 | 无 Shell 扩展、无「发送到」、无对应命令行入口。 |
| A19 | 单实例 + IDM 启动开关 + 转发 | `AppDelegate.swift:52-136,266-271` | 🔴 | 未实现 | 无 Mutex/命名管道/`WM_COPYDATA`，重复启动会开两个实例。 |
| A20 | `siphon://` 六种动作 + 18 种协议关联 | `Info.plist` `CFBundleURLTypes` | 🔴 | 未实现 | 无注册表 `HKCU\Software\Classes\siphon`，无协议关联。 |

**小结：** A1/A2 只是「长得像」，A3 是唯一「功能列出齐但能力没做」的高风险项。清单第 11 节已经把「14 列表格」列为首要风险，本轮审计确认该风险仍然原样存在。

---

## B. 下载引擎与协议矩阵

**域结论：** 引擎层是本次移植**质量最高的一块**：aria2 独立进程（避开 GPL 传染）、原生 HTTP、统一的 `IDownloadEngine` 抽象与 `EngineRouter` 路由都设计正确，且已实测通过。但覆盖度只有 HTTP(S) + BT/Magnet 两条线，**HLS、DASH、eD2K、yt-dlp、gallery-dl、curl 协议族、SCP/rsync/NFS、`file://`/`data:`、Metalink、PAC/代理/DNS、多 CDN 故障转移、预分配、预览服务器、站点适配、归档解压全部为 0**。原生 HTTP 也只有单流（清单要求的 work-stealing/慢段抢占没有做）。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| B1 | aria2 引导 / RPC / GID / session / 优雅退出 | `Aria2Bootstrap.swift`、`Aria2RPC.swift` | 🟡 | 部分实现 | 动态回环端口、随机 secret、session 文件、`aria2.shutdown` 均有；`EngineGid` 标了 `JsonIgnore` 不持久化，重启后不能认领原 GID；无 Job Object 兜底子进程树。 |
| B2 | 原生 HTTP 分段下载（work-stealing、慢段抢占、TrueSize） | `HTTPDownloadEngine.swift`（101 KB） | 🟡 | 部分实现 | `NativeHttpEngine` 单流 + Range 续传 + 缓冲写盘；无分段并发、无慢段抢占、无稀疏预分配/TrueSize。 |
| B3 | HLS（master/media、AES-128、BYTERANGE、live） | `Engines/HLS/` | 🟢 | 未实现 | 无。 |
| B4 | DASH（SegmentTemplate/Timeline、init+fMP4） | `Engines/DASH/` | 🟡 | 未实现 | 无，也未接 Media Foundation / ffmpeg。 |
| B5 | eD2K（MD4、分块哈希、TCP 客户端） | `Engines/ED2K/` | 🟡 | 未实现 | 仅 `TaskNaming` 识别 `ed2k:` 前缀，随后被错误路由到 aria2（aria2 不支持 eD2K），实际不可用。 |
| B6 | curl 协议族（FTPS/SMB/SMBS/TFTP/RTSP/IMAP…） | `CurlEngine.swift` | 🟡 | 部分实现 | HTTP/HTTPS 走原生；FTP/FTPS 可借 aria2（SFTP 取决于 aria2 构建是否带 libssh2）；未调用系统 `curl.exe`，SMB/SMBS/TFTP/Gopher/RTSP/邮件协议/LDAP/MQTT 全缺。 |
| B7 | SCP / rsync / NFS / AFP | `SystemTransferEngine.swift` | 🔴 | 未实现 | 无 OpenSSH/cwRsync/WSL/`WNetAddConnection2` 任一集成。 |
| B8 | `file://` 分块复制、`data:` 解码 | `Engines/Local/LocalEngine.swift` | 🟢 | 未实现 | `file:` 协议会被路由给 aria2（不支持），`data:` 无解析。 |
| B9 | yt-dlp / gallery-dl | `Engines/YtDlp/`、`Gallery/` | 🟡 | 未实现 | 未捆绑二进制，无参数与进度解析。 |
| B10 | BT / Magnet / Metalink | aria2 `addTorrent`/`addMetalink`/`addUri` | 🟢 | 部分实现 | BT/`.torrent`/Magnet 已通；**无 `addMetalink`**，`.metalink` 只会被当普通文件下载。 |
| B11 | 专用链、WebDAV(S)、IPFS、S3 SigV4、播放列表 | `Protocols/` | 🟢 | 未实现 | 迅雷/快车/QQ旋风、IPFS/IPNS、S3 签名、M3U/PLS/ASX/WPL 全缺；http(s) 形式的 WebDAV 能下但不走 PROPFIND。 |
| B12 | PAC 解析与 `FindProxyForURL` | `PACResolver.swift` | 🔴 | 未实现 | 无 Jint/ClearScript，也未用 `WinHttpGetProxyForUrl`。 |
| B13 | 代理路由、DNS（DoH/DoT）、多网卡绑定 | `ProxyRouter`/`DNSConfig`/`NetworkInterfaces` | 🟡 | 未实现 | `SocketsHttpHandler` 用系统默认代理与 DNS；无自定义解析、无地址绑定。 |
| B14 | 多 CDN 故障转移、主机健康度 | `MirrorSelector.swift` | 🟢 | 未实现 | 无。 |
| B15 | 校验和、服务器摘要、完成尺寸策略、磁盘守卫 | `Engines/Shared/` | 🟡 | 部分实现 | 已支持 MD5/SHA-1/256/384/512 与完成后校验（含续传补算已有字节）；无 `Digest` 头校验、无磁盘空间守卫、无完成尺寸策略。 |
| B16 | 分段装配器（有界并发、有序落盘、段级续传、令牌桶） | `SegmentAssembler.swift` | 🟢 | 未实现 | 无（依赖 B3/B4）。 |
| B17 | 外部进程执行器（防管道死锁、统一回收） | `ExternalRunner.swift` | 🟡 | 部分实现 | `Aria2Bootstrap` 异步读 stdout/stderr 避免死锁；无通用 runner，无 Job Object 统一回收。 |
| B18 | 边下边播预览服务器（Range 回环） | `PreviewServer.swift` | 🟡 | 未实现 | 无。 |
| B19 | UPnP / NAT-PMP 端口映射 | `PortMapper.swift` | 🟢 | 未实现 | aria2 启动参数未开 UPnP，也无原生实现。 |
| B20 | 远程 ZIP 尾部目录 / 包解析 | `RemoteZIPReader.swift`、`Package/` | 🟢 | 未实现 | 无。 |
| B21 | 站点适配（GD/Mediafire/Rapidgator 等） | `SiteAdapters/` | 🟢 | 未实现 | 无。 |
| B22 | 归档解压/测试/修复、自动归类 | `ArchiveManager.swift` | 🟡 | 未实现 | 未引 SharpCompress，未捆绑 7-Zip。 |

**协议矩阵实况：** 可下载 `http/https/ftp/ftps/magnet/torrent`，`sftp` 仅在 aria2 构建包含 libssh2 时可用；其余清单协议均不可用。`metalink`、`ed2k` 会被识别但落到错误的引擎上，属于「看起来支持、实际报错」的坑（见第 6 节）。

---

## C. 任务、队列与策略

**域结论：** 五态状态机、并发调度、优先级、暂停/恢复、批量操作、速度采样都是真实实现，任务状态机（C2）是全部 96 项里最完整的一项。**但策略层几乎全空**：限速只是存了字符串没生效、队列只有名字没有队列语义、自动归类只做分类计数不移动文件、空闲检测/每小时限额/完成动作/音效/调度/防休眠/Webhook/剪贴板/网络感知/崩溃防护/自动更新/本地 API ACL/MDXP/UA 探测/Debrid 全部未做。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| C1 | `tasks.json` 原子写 + `.bak` 回滚 + 崩溃恢复 | `DownloadStore.swift`（124 KB） | 🟢 | 部分实现 | 有 tmp + `File.Replace`/`Move` 原子写、损坏文件 `.bad-时间戳` 备份、启动时 Downloading→Stopped；无 `.bak` 双份回滚。 |
| C2 | 五态状态机 | `MDM/ProductStatus.swift` | 🟢 | 已对齐 | `DownloadState` 与 queued/downloading/stopped/complete/error 一一对应，REST 与 UI 文案一致。 |
| C3 | 命名队列、并发/顺序、优先级、时段窗口 | `QueueManager.swift`、`TaskPolicy.swift` | 🟢 | 部分实现 | `Queue` 字段、`GlobalConcurrent`、`Priority`（调度排序）生效；无每队列并发/顺序模式/时段窗口/队列子节点。 |
| C4 | 令牌桶限速（全局/单任务/乌龟）+ aria2 转发 | `SpeedLimitController.swift` | 🟢 | 部分实现 | `Config.SpeedLimit` 只被 `/config` 读写；原生引擎不读它，aria2 启动参数也没有 `--max-overall-download-limit`，**限速实际不生效**。 |
| C5 | 「仅在使用电脑时限速」 | `CGEventSource` 空闲检测 | 🔴 | 未实现 | 无 `GetLastInputInfo`。 |
| C6 | 每小时 N MB 限额、整点恢复 | 纯逻辑 | 🟢 | 未实现 | 无。 |
| C7 | 自动归类到 7 类目录 | `TaskPolicy.AutoCategorizer` | 🟢 | 部分实现 | `TaskNaming.CategoryKey` 可归类并被左侧导航计数；完成后不移动文件、无归类目录。 |
| C8 | 完成动作：打开/睡眠/关机/退出 | `osascript` | 🔴 | 未实现 | 无 `SetSuspendState`/`ExitWindowsEx`。 |
| C9 | 完成事件音效（四事件） | `NSSound` | 🔴 | 未实现 | 无。 |
| C10 | Scheduler（一次性/每日/启动、停止时间、重试、唤醒恢复） | 时段判断 + RTC | 🟡 | 未实现 | 工具栏按钮只输出「后续阶段接入」提示。 |
| C11 | 防休眠 | `IOPMAssertion` | 🔴 | 未实现 | 无 `SetThreadExecutionState`。 |
| C12 | Webhook（JSON POST + HMAC-SHA256 + SSRF 防护） | `WebhookManager.swift` | 🟢 | 未实现 | 无。 |
| C13 | 剪贴板链接监听（中文标点切分） | `NSPasteboard.changeCount` | 🟡 | 未实现 | 无。 |
| C14 | 网络感知（断网暂停/恢复、计费网络） | `NWPathMonitor` | 🔴 | 未实现 | 无 `NetworkListManager`/`NetworkInformation`。 |
| C15 | 崩溃防护、2 MB 轮转日志、冻结看门狗 | signal + `os_log` + `sample` | 🟡 | 未实现 | 只有 `Debug.WriteLine`，无全局异常捕获、无日志文件、无看门狗。 |
| C16 | 自动更新（feed + SHA-256 + 签名校验 + 自替换） | `UpdateChecker.swift` | 🟡 | 未实现 | 无 `WinVerifyTrust`，无更新通道。 |
| C17 | 本地 API 令牌：`0600`、目录 `0700`、常量时间比较 | POSIX 权限 + `SecRandomCopyBytes` | 🔴 | 部分实现 | 32 字节 `RandomNumberGenerator` 令牌、隐藏属性、手写常量时间比较；**未收紧 ACL**（无「仅当前用户」DACL），无轮换入口。 |
| C18 | MDXP 远程设备 JSON-RPC 桥 | `MDXPBridge.swift` | 🟢 | 未实现 | 无。 |
| C19 | 默认浏览器 UA 探测 | LaunchServices/plist | 🟡 | 未实现 | 无。 |
| C20 | Debrid 5 家直链解锁 | HTTP + 钥匙串 | 🟢 | 未实现 | 无，也未接 Credential Manager/DPAPI。 |

---

## D. 浏览器扩展、本地接口与自动化

**域结论：** 「本地接口 + 网关」这条链是完整的：17801 的端点集合与安全模型、stdio 帧协议、自动拉起、令牌回读都能用。但**扩展本体没有随 Windows 版分发**（没有 MV3 资源、没有 51 个 locale、没有目录同步），D4 只注册了 Chrome/Edge 两个浏览器，MCP、远程 HTTPS、Click'n'Load、JS 插件宿主、单实例/URL scheme 全部未实现。另外 CLI 有 6 个子命令打到了服务端不存在的端点，属于半成品。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| D1 | 本地控制接口 `127.0.0.1:17801` 七组端点 | `NativeMessagingServer.swift:72-149` | 🟡 | 已对齐 | `/ping /tasks /tasks/{id} /add /browser/add /rules /act /recent /schema` 全部实现；绑定回环、Host 校验防 rebinding、除 `/ping` 外 Bearer、无 CORS。 |
| D2 | MCP Server `17802/mcp`（7 工具 + server card） | `MCPServer.swift` | 🟡 | 未实现 | 无。 |
| D3 | Native Messaging stdio 网关 | `Sources/SiphonNM` | 🟢 | 已对齐 | 4 字节小端长度帧、`{type:...}` 与 MDM 扁平两种交接、应用未启动时自动拉起。 |
| D4 | 网关安装/修复 10 种浏览器 | `NativeMessagingHostInstaller.swift:137-411` | 🔴 | 部分实现 | `scripts/register-native-messaging.ps1` 只写 Chrome 与 Edge；Brave/Chromium/Vivaldi/Opera/Firefox/Zen/LibreWolf/Waterfox 未注册。 |
| D5 | 扩展目录同步（Chromium/Firefox + `.xpi`） | `~/Library/Application Support/Siphon/BrowserExtensions/` | 🔴 | 未实现 | 无目录、无 `.xpi` 生成。 |
| D6 | 扩展规则握手（文件类型/排除站点/最小体积/按浏览器接管） | `BrowserCaptureRules.swift` | 🟢 | 部分实现 | `/rules` 与 `hello` 握手有返回，但 `excludedSites` 恒为空，规则不参与接管判断。 |
| D7 | 扩展 popup / 视频浮钮 / 早期拦截 / 右键六类 / 批量 4 路 | Manifest V3 资源 | 🟢 | 未实现 | `windows/` 内没有任何扩展资源。 |
| D8 | 51 个 `_locales` | `_locales/**` | 🟢 | 未实现 | 未随包。 |
| D9 | Automation API（Bearer、Idempotency-Key、错误码、`/schema`、SSE） | `Automation/` | 🟡 | 部分实现 | 有 Bearer、`/schema`、统一 `{ok,code,error}`；无 `Idempotency-Key`、无 SSE 事件流、无正式错误码表。 |
| D10 | CLI 30 子命令、退出码 0/1/2/3/4 | `Sources/SiphonCLI` | 🟢 | 部分实现 | 已实现 25+ 命令与 5 档退出码；`torrents`、`torrent-info`、`torrent-select`、`torrent-rename`、`torrent-recheck`、`video-info` 请求 `/torrents*`、`/torrent/*`、`/video/info`，**服务端没有这些路由，必然 404**。 |
| D11 | 远程 HTTPS 控制（自签证书、指纹、8 位配对、Web 页面） | `RemoteControlServer.swift` | 🔴 | 未实现 | 无。 |
| D12 | Click'n'Load 2（9666，AES-128-CBC） | `CnLService.swift` | 🟡 | 未实现 | 无。 |
| D13 | JS 插件宿主 | `PluginHost.swift` | 🔴 | 未实现 | 无 Jint/ClearScript。 |
| D14 | 单实例 / URL scheme / IDM 参数 / 命令行转发 | 见 A19/A20 | 🔴 | 未实现 | 见 A19/A20。 |

---

## E. 主题、缩放与 i18n

**域结论：** 主题系统只做到「角色 Brush + 明/暗/高对比」。清单里的 10 套内置主题、自定义主题导入、100–200% 缩放、87 种语言、51 个扩展 locale 全部未做；图标用 Segoe Fluent 顶替 SF Symbols 是可接受替代，但 21 个角色图标没有成套实现。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| E1 | 22 个 `MDMRole` 角色色板 | `ThemeSystem.swift:8-17,125-145` | 🟢 | 部分实现 | `SiphonTheme.xaml` 有 surface/text/accent/status 等角色 Brush，控件不写死颜色；未与 22 个 role 一一映射。 |
| E2 | 10 套内置主题 + Custom | `ThemeSystem.swift:19-28,178-253` | 🟡 | 部分实现 | 只有 Default（深）/Light/HighContrast 三套；Classic/Native/Metro/Adwaita/Breeze/Luna/Aero/Aqua/Emerald 缺。 |
| E3 | 自定义主题导入（role map、Base16、pywal） | `MDMCustomThemeParser` | 🟢 | 未实现 | 无 JSON/TOML 解析。 |
| E4 | 明暗跟随系统 / 强制明暗 | `NSApp.appearance` | 🟡 | 已对齐 | 默认跟随系统，标题栏三档切换（作用在 `RootLayout.RequestedTheme`）。 |
| E5 | 界面缩放 100–200%（字体与行高同步） | `MDMThemeStore.scale`、`MDMMetrics` | 🟡 | 未实现 | 无缩放设置。 |
| E6 | 87 种语言、TSV 目录、英文回退、RTL | `I18n.swift:21-49,93-127` | 🟢 | 未实现 | 界面文案全部硬编码中文。 |
| E7 | 扩展 51 个 locale | `Resources/BrowserExtension/_locales` | 🟢 | 未实现 | 见 D8。 |
| E8 | 21 个角色图标 / 菜单栏图标 | SF Symbols | 🟡 | 部分实现 | 使用 Fluent 字形 + 扩展名映射图标；无成套 21 角色图标，无托盘图标。 |
| E9 | 玻璃/材质 | `Views/Glass.swift` | 🔴 | 部分实现 | Mica → Acrylic → 纯色三级回退；非 Liquid Glass。 |
| E10 | 无障碍（动态字号、VoiceOver 标签） | SwiftUI accessibility | 🟡 | 部分实现 | 有高对比主题字典、WinUI 默认 UIA 支持；无显式 `AutomationProperties`、无动态字号。 |

---

## F. 存储、日志、发布与沙盒

**域结论：** 数据目录与任务持久化可用，但**日志、单实例、自动更新、代码签名、安装包**五项工程化能力为 0，意味着当前只能算「开发机可运行」，还不是可分发形态。另外清单写的 `SIPHON_DATA_DIR` 覆盖并未实现。

| # | 功能 | macOS 现状 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|
| F1 | 数据目录 | `~/Library/Application Support/Siphon` | 部分实现 | 统一走 `%LOCALAPPDATA%\Siphon`；`SiphonPaths.Root` 是只读属性，**未支持 `SIPHON_DATA_DIR` 覆盖**（与清单第 8 节描述不符）。 |
| F2 | 任务持久化 | `tasks.json` 原子写 + `.bak` | 部分实现 | 同 C1：原子写 + `.bad` 备份，无 `.bak` 回滚。 |
| F3 | 断点续传 sidecar | `.mdm.part` / `.mdm.json` | 部分实现 | 只有 `.siphon-part` 保存数据；无 `.mdm.json` 形式的元数据 sidecar。 |
| F4 | 日志（2 MB 轮转） | `~/Library/Logs/Siphon/siphon.log` | 未实现 | 无日志文件与轮转。 |
| F5 | 单实例锁 | `flock` | 未实现 | 无命名 Mutex。 |
| F6 | 打包 | `.app` + DMG | 部分实现 | unpackaged self-contained 可直接跑；无 MSI/Inno/MSIX 产物。 |
| F7 | 签名 | Developer ID + notarize | 未实现 | 无 Authenticode。 |
| F8 | 沙盒 | 默认关闭 App Sandbox | 已对齐 | unpackaged 完整信任，语义上与 macOS「关闭沙盒」一致（未采用 MSIX 容器）。 |
| F9 | 自动更新 | 自研 feed + 签名校验 | 未实现 | 无。 |
| F10 | 权限 | 文件/网络/钥匙串/自动化 | 部分实现 | 纯用户态权限；关机/休眠等需提权动作本身也未实现。 |

---

## 6. 需要优先修正的「半成品」

这些项状态是「部分实现」，但按现状使用会**直接失败或静默不生效**，优先级高于继续铺新功能：

| 问题 | 现象 | 证据 |
|---|---|---|
| 限速不生效 | `/config` 能设 `speedLimit`，下载速度不变 | `DownloadManager.SetSpeedLimit` 只写配置；`NativeHttpEngine` 不读；`Aria2Bootstrap.BuildArguments` 无 `--max-overall-download-limit` |
| 冲突策略不生效 | `/config` 能设 `conflictPolicy`，实际永远重命名 | `TaskNaming.UniquePath` 固定追加 ` (n)`，未读 `ConflictPolicy` |
| CLI 6 个子命令必 404 | `siphon torrents` 等失败 | `Program.cs:59-64,355-372` 请求 `/torrents*`、`/torrent/*`、`/video/info`；`LoopbackApiServer.Route` 无对应分支 |
| Metalink 假支持 | `.metalink` 被当普通文件下载 | `TaskNaming.RequiresAria2` 路由到 aria2，但 `Aria2Engine.AddAsync` 只调 `addUri`/`addTorrent`，无 `addMetalink` |
| eD2K 假支持 | `ed2k:` 任务进入 aria2 后报错 | `TaskNaming.DetectProtocol` 识别 `ed2k`，`RequiresAria2` 返回 true，aria2 不支持该协议 |
| 重启无法认领 aria2 GID | 重启后在跑的 BT 任务会重复添加 | `DownloadTask.EngineGid` 标 `[JsonIgnore]`，`tasks.json` 不保存 |
| `/add` 加 `.torrent` URL 不走 addTorrent | 得到的是种子文件本身而非内容 | `/add` → `DownloadManager.Add` → `Aria2Engine` 以 `addUri` 添加 |
| 令牌文件权限未收紧 | 同机其他用户可能可读 | `LocalAuthToken.WriteFile` 只设 `Hidden`，无 DACL |
| SQLite/`.bak` 描述不符 | 清单说 `.bak` 回滚，实际只有 `.bad` 备份 | `TaskStore.Load/Save` |

---

## 7. 建议的下一步（按「用户能感知到什么」排序）

**P0 收尾（把 P0 从「跑通」变成「可用」）**
1. 修掉第 6 节的 9 个半成品，尤其是限速、CLI 404、Metalink/eD2K 错误路由。
2. 单实例 + `siphon://` 注册表 + IDM 启动参数（A19/A20/D14）——这是被外部程序调用的入口，缺了它浏览器/命令行体验是断的。
3. 托盘 + 通知 + 任务栏进度 + 全局热键 + 开机启动（A12/A13）——Windows 下载器的基本预期。
4. 表格能力（A3）：排序 → 拖宽 → 显隐 → 列宽持久化，按此顺序做。

**P1（产品深度）**
5. Options 13 页（A9）、每任务进度窗口（A8）、书签式对话框补齐（A10）。
6. 调度器（C10）、自动归类落盘（C7）、完成动作/音效（C8/C9）、防休眠（C11）。
7. 日志/崩溃防护（C15/F4）、Webhook（C12）、剪贴板与网络感知（C13/C14）。

**P2（协议与生态）**
8. HLS/DASH/yt-dlp/gallery-dl/curl 协议族（B3/B4/B6/B9）。
9. 扩展资源随包 + 全浏览器注册（D4/D5/D7/D8）。
10. MCP 与远程控制（D2/D11）、i18n 与主题（E2/E3/E5/E6）、自动更新与签名（C16/F6/F7/F9）。

---

## 8. 审计依据

| 层级 | 文件 |
|---|---|
| 核心 | `src/Siphon.Core/DownloadManager.cs`、`DownloadTask.cs`、`TaskStore.cs`、`NativeHttpEngine.cs`、`Aria2Bootstrap.cs`、`Aria2Engine.cs`、`IDownloadEngine.cs`、`TaskNaming.cs`、`LoopbackApiServer.cs`、`SiphonPaths.cs` |
| 界面 | `src/Siphon.Windows/MainWindow.xaml(.cs)`、`Models/TaskRow.cs`、`Themes/SiphonTheme.xaml`、`App.xaml.cs` |
| 命令行 / 网关 | `src/Siphon.Cli/Program.cs`、`src/Siphon.BrowserHost/Program.cs`、`scripts/register-native-messaging.ps1` |
| 分发 | `tools/aria2/aria2c.exe`（GPLv2，独立进程）、`Siphon.Windows.csproj`（unpackaged / self-contained） |

> 注：本审计为静态代码审计。`README.md` 第「验证记录」节记录了原生 HTTP、aria2、浏览器网关、CLI、持久化的本机实测通过项，本审计视其为有效证据，但未在本次审计中重新执行。