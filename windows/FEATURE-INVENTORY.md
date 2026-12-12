# Siphon macOS → Windows 功能清单与移植方案

> 目标技术路线：**C# + .NET + WinUI 3（Windows App SDK）**
> 阅读范围：`Package.swift`、`macos/Sources/Siphon/**`、`macos/Sources/SiphonNM`、`macos/Sources/SiphonCLI`、`macos/Sources/SiphonBridge`、`macos/Resources/Info.plist`、`README.md`、`MDM-GAP.md`、`scripts/*`
> 基准版本：Siphon `0.6.2`（Swift 6.4 / SwiftUI + AppKit / macOS 14+，26+ Liquid Glass）
> 图例：🟢 纯逻辑可平移　🟡 需替换平台 API　🔴 macOS 专有能力，Windows 必须重写　⛔ 平台不适用 / 建议不做

---

## 0. 本机环境结论

| 项目 | 实测结果 | 结论 |
|---|---|---|
| .NET SDK | 10.0.400、8.0.413 | 可用；骨架固定 `net8.0-windows10.0.19041.0` |
| .NET 运行时 | 6 / 7 / 8 / 9 / 10 全系列 | 可用 |
| Windows SDK | 10.0.26100、10.0.22621、10.0.19041 等 | 可用 |
| Windows App Runtime | 1.1 – 1.8（含 1.8.994.2142）及 2.x | 已安装；骨架使用 1.8 |
| WinUI 项目模板 | `dotnet new winui` 未安装 | 不影响；工程已手工搭建，NuGet 还原正常 |
| NuGet | nuget.org 可达 | 可还原 `Microsoft.WindowsAppSDK 1.8.260921001` |
| 已验证 | `dotnet build windows\Siphon.sln -p:Platform=x64` 通过；`Siphon.exe` 可启动 | ✅ 骨架可编译可运行 |

> 结论：本机具备完整的 WinUI 3 构建条件，无需安装 Visual Studio 工作负载；若要用官方模板，可选择性执行 `dotnet new install Microsoft.WindowsAppSDK.Templates`。

---

## 1. 产品结构总览

macOS 版由「MDM 产品契约层 + Siphon 下载内核 + macOS 系统集成层」三部分组成。移植时建议按同样分层拆成多个 .NET 项目：

| 建议项目 | 职责 | 对应 macOS 源码 |
|---|---|---|
| `Siphon.Core`（net8.0 类库） | 任务模型、队列、限速、协议规范化、引擎抽象、持久化、自动化契约 | `Models/`、`Managers/`、`Engines/`、`Protocols/`、`MDM/ProductContract.swift` |
| `Siphon.App`（WinUI 3，本骨架） | 主窗口、导航、任务表、详情、Options、对话框、主题 | `Views/`、`SiphonApp.swift`、`AppDelegate.swift` |
| `Siphon.Platform.Windows` | 托盘、通知、热键、开机启动、凭据、任务栏进度、Shell 集成 | `Managers/SystemPresence.swift`、`DockPresence.swift`、`GlobalHotKey.swift`、`Keychain.swift` 等 |
| `Siphon.Engine.Aria2` | aria2c.exe 进程引导 + JSON-RPC | `Engines/Aria2/` |
| `Siphon.BrowserHost`（控制台） | Native Messaging 网关 | `macos/Sources/SiphonNM/` |
| `Siphon.Cli`（控制台） | 30 个子命令 | `macos/Sources/SiphonCLI/` |
| `Siphon.Tests`（xUnit） | 官方向量、协议矩阵、端到端测试 | `macos/Tests/` + `scripts/verify.sh` |

---

## 2. 窗口、列表与产品壳（MDM 契约）

| # | 功能 | macOS 实现 / 平台依赖 | Windows 方案 | 可移植性 |
|---|---|---|---|---|
| A1 | 单窗口主界面：143pt 分类树 + 14 列任务表 + 状态栏 + 300pt 详情/预览列 | SwiftUI `HStack` + `GeometryReader`；`Views/ContentView.swift:145-214` | WinUI 3 `Grid` 三栏 + `NavigationView`；骨架已实现 | 🟡 |
| A2 | 顶部工具栏 11 项直达，无「更多」折叠 | `ToolbarItemGroup`；`ContentView.swift` | `CommandBar` + 11 个 `AppBarButton`；骨架已实现 | 🟡 |
| A3 | 14 列任务表：排序、拖宽、重排、显隐、每列过滤、列宽持久化 | AppKit `NSTableView` + `NSViewRepresentable`；`Views/TaskTableView.swift:39-214` | `ListView` / `ItemsRepeater` + 自绘表头；高级能力可引入 CommunityToolkit `DataGrid` | 🟡 |
| A4 | 分类树：All / Unfinished / Finished / Queues + 文件类型 + 自定义分类 | `MDMCategoryTreeView`，宽度 143pt | `NavigationView` 左栏 + 分类计数；骨架已实现（自定义分类后续） | 🟡 |
| A5 | 底部状态栏：活动数 / 总速度 / 队列 / 磁盘 / 网络 | SwiftUI `statusBar` | WinUI `Grid` 状态条；骨架已实现 | 🟢 |
| A6 | 详情列 / 预览列（图片缩略图、文件大小、进度、来源） | SwiftUI 私有列 + Quick Look 文件图标 | 详情面板 + `StorageFile` 缩略图；视频/文档预览可接 Shell 预览处理程序 | 🟡 |
| A7 | 五组菜单 Tasks / File / Downloads / View / Help + 20 个快捷键 | SwiftUI `Commands`；`SiphonApp.swift:87-289` | WinUI `MenuBar` + `KeyboardAccelerator`，或 Win32 `HMENU` | 🟡 |
| A8 | 每任务独立进度窗口：Status / Limiter / Completion 三 tab、分段位图、连接表 | AppKit `NSWindow` + `Views/MDM/MDMProgressPanel.swift` | 第二个 WinUI `Window` + `TabView` + 自绘分段条 | 🟡 |
| A9 | Options 13 页（General / File types / Save to / Downloads / Connection / Proxy / Sites / Accounts / Sounds / Regional / Archives / Remote / Extensions） | `Views/MDM/MDMOptionsView.swift`（82 KB） | `NavigationView` + `SettingsCard` 风格页面，或独立 Options 窗口 | 🟡 |
| A10 | Add URL / Add Torrent / Link Grabber / Find / Scheduler / Properties / Verify / Columns / Recent / Shortcuts 对话框 | SwiftUI `.sheet` + `fileImporter` | `ContentDialog` / 独立 `Window` + `FileOpenPicker` | 🟡 |
| A11 | 下载浮窗：右下角无焦点浮层、速度曲线、分段进度、4 秒自动收起 | `NSPanel`（nonactivating）+ `Views/DownloadPopupView.swift` | 无边框 WinUI 窗口 `MiniWindow`：工具窗 + `SWP_NOACTIVATE` 显示、速度曲线、总进度/ETA、焦点任务分段格子、最近任务切换、拖动与位置记忆、自动弹出/空闲收起/固定 | 🟢 |
| A12 | 菜单栏常驻图标、左键下载面板、右键菜单、速度/百分比文字 | `NSStatusBar` / `NSStatusItem` / `NSPopover`；`Managers/SystemPresence.swift` | `Shell_NotifyIcon` + 自绘 WinUI 弹窗（可用 H.NotifyIcon 或 Win32 互操作） | 🔴 |
| A13 | Dock 进度条、Dock 右键菜单 | `NSDockTile` + `applicationDockMenu`；`Managers/DockPresence.swift`、`AppDelegate.swift:166-214` | `ITaskbarList3.SetProgressValue/SetProgressState` + 缩略图工具栏（`ThumbBarAddButtons`）+ Jump List（`ICustomDestinationList`） | 🟢 |
| A14 | 行级拖出文件、拖入 URL/种子、剪贴板多行导入 | `NSItemProvider` / `NSPasteboard` | WinUI `DragDrop` + `Clipboard` API（WinRT） | 🟡 |
| A15 | 空格 Quick Look、⌘Y | `QLPreviewPanel`；`Managers/QuickLookController.swift` | 无系统 Quick Look；用应用内预览窗（图片/文本/WebView2）或 Shell 预览处理程序 | 🔴 |
| A16 | 删除进废纸篓、可恢复 | `NSWorkspace.recycle` | `SHFileOperation` / `IFileOperation` 送入回收站 | 🔴 |
| A17 | 下载来源写入 Finder「来自何处」+ quarantine | `setxattr(kMDItemWhereFroms)`、`com.apple.quarantine`；`MacIntegrationModel.swift:202-223`、`TaskPolicy.swift:257-270` | NTFS 备用数据流 `Zone.Identifier`（Mark of the Web）+ 自定义 ADS 记录来源 | 🔴 |
| A18 | 服务菜单「用 Siphon 下载」 | `NSServices` + `AppDelegate.downloadFromService` | 资源管理器右键「发送到」/ Shell 扩展 / 命令行参数 | 🔴 |
| A19 | 单实例 + IDM 式启动开关 `/d /p /f /a /n /s /exit /startup`，第二实例转发 | `flock` + `DistributedNotificationCenter`；`AppDelegate.swift:52-136, 266-271` | 命名 `Mutex` + 命名管道/`WM_COPYDATA` 转发；解析同一套参数 | 🔴 |
| A20 | URL scheme：`siphon://add`、`pause`、`resume`、`popup`、`options`、`show` + 18 种协议关联 | `Info.plist` `CFBundleURLTypes` + `application(_:open:)` | 注册表 `HKCU\Software\Classes\siphon` + 命令行/单实例激活 | 🔴 |

---

## 3. 下载引擎与协议矩阵

### 3.1 引擎

| # | 功能 | macOS 实现 / 平台依赖 | Windows 方案 | 可移植性 |
|---|---|---|---|---|
| B1 | aria2c 进程引导、JSON-RPC、GID 认领、session 持久化、SIGTERM 优雅退出 | `Process` + 回环 socket；Unix 路径查找 `/opt/homebrew/bin`、`/usr/local/bin`；`Engines/Aria2/Aria2Bootstrap.swift`、`Aria2RPC.swift` | 捆绑 `aria2c.exe`，`Process` + `CreateNoWindow`；RPC 同为 HTTP/WebSocket；退出用 `CloseMainWindow`/`Kill` 或 Job Object | 🟡 |
| B2 | 原生 HTTP/HTTPS/FTP 分段下载：work-stealing、慢段抢占、断点续传、TrueSize 扩容 | `URLSession` + `FileHandle` + `F_PREALLOCATE`；`Engines/NativeHTTP/HTTPDownloadEngine.swift`（101 KB） | `HttpClient`/`SocketsHttpHandler` 或原始 `Socket`；`RandomAccess`/`SafeFileHandle`；`FSCTL_SET_SPARSE` + `SetEndOfFile` 预分配 | 🟡 |
| B3 | HLS：master/media、AES-128、BYTERANGE、EXT-X-MAP、live 轮询 | 原生 Swift + `URLSession`；`Engines/HLS/` | 逻辑平移到 C#；字节流输出一致 | 🟢 |
| B4 | DASH：SegmentTemplate/Timeline/List、init+fMP4 拼接、AVFoundation 无损扁平化 | `AVFoundation` 导出 → MP4；`Engines/DASH/` | Media Foundation（`IMFSinkWriter`/transcode）或捆绑 ffmpeg `-c copy` | 🟡 |
| B5 | eD2K：MD4、分块哈希、链接解析、原生 TCP 客户端传输 | Darwin `socket` + MD4；`Engines/ED2K/` | `System.Net.Sockets` + 纯 C# MD4；协议逻辑可平移 | 🟡 |
| B6 | curl 协议族：FTPS/SMB/SMBS/TFTP/Gopher/RTSP/IMAP/POP3/SMTP/LDAP/MQTT | `/usr/bin/curl`（系统 libcurl）；`Engines/External/CurlEngine.swift` | Windows 10+ 自带 `C:\Windows\System32\curl.exe`，或捆绑 curl；参数映射一致 | 🟡 |
| B7 | SCP / rsync / NFS / AFP | `/usr/bin/scp`、`rsync`、`mount_nfs`、`mount_afp`；`SystemTransferEngine.swift` | OpenSSH 客户端 `scp`（可选功能）；rsync 需 cwRsync/WSL；NFS 用 `WNetAddConnection2`/`net use`；AFP 已废弃，建议改 SMB | 🔴 |
| B8 | `file://` 分块复制、`data:` RFC 2397 解码 | `FileHandle`；`Engines/Local/LocalEngine.swift` | `FileStream` + `RandomAccess`；逻辑一致 | 🟢 |
| B9 | yt-dlp / gallery-dl 外部引擎 | 查找二进制并 `Process`；`Engines/YtDlp/`、`Gallery/` | 捆绑 Windows 版 `yt-dlp.exe` / `gallery-dl.exe`；参数与进度解析平移 | 🟡 |
| B10 | BT / Magnet / Metalink | aria2 `addTorrent` / `addMetalink` / `addUri` | 同一 aria2c.exe，逻辑不变 | 🟢 |
| B11 | 专用链：thunder / flashget / qqdl；WebDAV、IPFS、S3 SigV4、Metalink、播放列表 | 纯 Swift 适配层；`Protocols/` | 纯 C# 平移；S3 签名可用 `System.Security.Cryptography` | 🟢 |
| B12 | PAC 解析与 `FindProxyForURL` 执行 | `JavaScriptCore`；`Protocols/PACResolver.swift` | `Jint`/`ClearScript` 执行 JS，或 WinHTTP `WinHttpGetProxyForUrl` + WPAD | 🔴 |
| B13 | 代理路由、DNS（系统/自定义/DoH/DoT）、多网卡绑定 | `Network.framework`、`getifaddrs`；`ProxyRouter.swift`、`DNSConfig.swift`、`NetworkInterfaces.swift` | `WinHTTP`/`HttpClient` 代理、`DnsClient.NET` 或 `SocketsHttpHandler.ConnectCallback`、`NetworkInterface.GetAllNetworkInterfaces` | 🟡 |
| B14 | 多 CDN 故障转移、每主机健康度、镜像选择 | 纯逻辑；`MirrorSelector.swift`、`HostHealthStore.swift` | 直接平移 | 🟢 |
| B15 | 校验和：CRC32/MD5/SHA-1/256/384/512、服务器摘要头；完成尺寸策略；磁盘空间守卫 | `CryptoKit`/`CommonCrypto`、`statfs`、`fcntl`；`Engines/Shared/ChecksumVerifier.swift` | `System.Security.Cryptography` + 自实现 IEEE 802.3 CRC32；`DriveInfo.AvailableFreeSpace`；`GetDiskFreeSpaceEx` | 🟡 |
| B16 | 分段装配器（HLS/DASH 共用）：有界并发、严格有序落盘、段级续传、令牌桶 | 纯 Swift + `FileHandle`；`SegmentAssembler.swift` | 直接平移（`Channel`/`SemaphoreSlim`） | 🟢 |
| B17 | 外部进程执行器（stdout/stderr 重定向、避免管道死锁） | `Process` + `FileHandle`；`ExternalRunner.swift` | `Process` + `RedirectStandardOutput` 异步读取；建议统一 Job Object 管理子进程 | 🟡 |
| B18 | 边下边播预览服务器（Range 回环 HTTP） | `NWListener` + 水位线；`Managers/PreviewServer.swift` | `HttpListener`/Kestrel 绑定 `127.0.0.1`，实现 Range 与水位线 | 🟡 |
| B19 | UPnP / NAT-PMP 端口映射 | 纯 UDP/SSDP；`Managers/PortMapper.swift` | 直接平移 | 🟢 |
| B20 | 远程 ZIP 尾部目录读取、包解析（GitHub / Hugging Face / Index-of / Metalink） | `RemoteZIPReader.swift`、`Package/` | 直接平移 | 🟢 |
| B21 | 站点适配（Google Drive / Mediafire / Rapidgator / Lulustream / Gofile / Archive.org） | `SiteAdapters/`、`SiteRuleStore` | 直接平移（行为 clean-room） | 🟢 |
| B22 | 归档解压 / 测试 / 修复、自动归类 | `ArchiveManager` 调 `unzip`/`tar`/`7z` | SharpCompress 或捆绑 7-Zip；7z 支持修复/测试 | 🟡 |

### 3.2 协议覆盖清单

HTTP/HTTPS、FTP、SFTP、BitTorrent、Magnet、Metalink、HLS、DASH、eD2K、FTPS/SMB/SMBS/TFTP/Gopher/RTSP/IMAP/POP3/SMTP/LDAP/MQTT（curl）、SCP/rsync、NFS/AFP（建议 SMB 替代）、`file://`、`data:`、WebDAV(S)、S3、IPFS/IPNS、迅雷/快车/QQ旋风专用链、M3U/PLS/ASX/WPL/JSON 播放列表、yt-dlp 站点、gallery-dl 图库。

---

## 4. 任务、队列与策略

| # | 功能 | macOS 实现 / 平台依赖 | Windows 方案 | 可移植性 |
|---|---|---|---|---|
| C1 | 任务存储：`tasks.json` 原子写 + `.bak` 回滚 + 崩溃恢复 | `DownloadStore.swift`（124 KB） | 纯逻辑平移；建议直接换 SQLite（后续可选） | 🟢 |
| C2 | 五态产品状态机 Queued/Downloading/Stopped/Complete/Error | `MDM/ProductStatus.swift` | 直接平移 | 🟢 |
| C3 | 命名队列、并发/顺序模式、优先级、下载时段窗口 | `Managers/QueueManager.swift`、`TaskPolicy.swift` | 直接平移 | 🟢 |
| C4 | 令牌桶限速：全局 / 单任务 / 乌龟三档；aria2 全局限速转发 | `SpeedLimitController.swift` | 直接平移 | 🟢 |
| C5 | 「仅在我使用电脑时限速」：键鼠空闲 60 秒解除 | `CGEventSource` 空闲检测 | `GetLastInputInfo` | 🔴 |
| C6 | 每小时 N MB 限额，整点恢复被限额暂停的任务 | 纯逻辑 | 直接平移 | 🟢 |
| C7 | 自动归类到压缩包/文档/音乐/软件/视频/种子（图片与其他落在 General，macOS 侧无「图片」目录） | `CategoryStore.defaultBuiltins`、`MDMCategory.categorize` | 直接平移 | 🟢 |
| C8 | 完成动作：打开 / 睡眠 / 关机 / 退出 | `/usr/bin/osascript` 调 System Events | `SetSuspendState`、`ExitWindowsEx`（P/Invoke，需权限/策略） | 🔴 |
| C9 | 下载完成事件音效（四事件、系统声或自定义文件） | `NSSound` | `PlaySound`/MediaPlayer；系统声音用 `SystemSounds` | 🔴 |
| C10 | Scheduler：一次性/每日/启动时启动、停止时间、重试、系统唤醒后恢复 | 时段判断为纯逻辑；RTC 唤醒需 root 未做 | 纯逻辑 + `Task Scheduler`/`SetWaitableTimer`；无需 root | 🟡 |
| C11 | 防休眠（下载中保持唤醒） | `IOPMAssertion` | `SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED)` | 🔴 |
| C12 | 任务事件 Webhook：JSON POST + HMAC-SHA256 + SSRF 防护 | `URLSession`；`WebhookManager.swift` | `HttpClient` + `HMACSHA256`；逻辑平移 | 🟢 |
| C13 | 剪贴板链接监听（含中文标点切分） | `NSPasteboard.changeCount` 轮询 | `Clipboard.ContentChanged` / Win32 剪贴板查看器；解析逻辑平移 | 🟡 |
| C14 | 网络感知：断网自动暂停、恢复只继续被网络暂停的任务、计费网络暂停 | `NWPathMonitor` | `NetworkListManager`（COM）或 `NetworkInformation` | 🔴 |
| C15 | 崩溃防护、2 MB 轮转日志、主线程冻结看门狗 | signal handler + `os_log` + `sample` | `AppDomain.UnhandledException` + `EventLog`/文件日志；`MiniDumpWriteDump` | 🟡 |
| C16 | 自动更新：HTTPS feed + SHA-256 + 签名身份校验 + 替换重启 | `URLSession` + `SecStaticCode`；`UpdateChecker.swift` | `HttpClient` + Authenticode 校验（`WinVerifyTrust`）+ 自替换脚本/MSIX 更新 | 🟡 |
| C17 | 本地 API 令牌：`0600` 文件、目录 `0700`、常量时间比较 | POSIX 权限 + `SecRandomCopyBytes` | `%LOCALAPPDATA%` + ACL + `RandomNumberGenerator`；`CryptographicOperations.FixedTimeEquals` | 🔴 |
| C18 | MDXP 远程设备 JSON-RPC 桥 | `Managers/MDXPBridge.swift` | 直接平移 | 🟢 |
| C19 | 浏览器 User-Agent 探测（默认浏览器 UA） | 读 LaunchServices/浏览器 plist | 读注册表 `User-Agent` 或默认浏览器版本 | 🟡 |
| C20 | Debrid 服务（Real-Debrid 等 5 家）直链解锁 | 纯 HTTP + 钥匙串存凭据 | `HttpClient` + Credential Manager/DPAPI | 🟢 |

---

## 5. 浏览器扩展、本地接口与自动化

| # | 功能 | macOS 实现 / 平台依赖 | Windows 方案 | 可移植性 |
|---|---|---|---|---|
| D1 | 本地控制接口 `127.0.0.1:17801`：`/add`、`/browser/add`、`/rules`、`/act`、`/recent`、`/ping`、`/schema` | `NWListener` TCP；`BrowserExtension/NativeMessagingServer.swift:72-149` | `HttpListener` 或 Kestrel 绑定回环；端点与契约不变 | 🟡 |
| D2 | MCP Server `127.0.0.1:17802/mcp`，JSON-RPC 2.0，7 个工具 + server card | `NWListener`；`MCPServer.swift` | 同上；逻辑平移 | 🟡 |
| D3 | Native Messaging 网关（stdio 帧协议转发到本地 HTTP） | `macos/Sources/SiphonNM` + `SiphonBridge/NativeMessagingFraming.swift` | 同一 stdio 帧协议；控制台程序 `Siphon.NativeMessaging.exe` | 🟢 |
| D4 | 网关安装/修复：Chrome / Edge / Brave / Opera / Vivaldi / Chromium / Firefox / Zen / LibreWolf / Waterfox | 写 macOS `~/Library/Application Support/.../NativeMessagingHosts`；`NativeMessagingHostInstaller.swift:137-411` | `NativeMessagingRegistrar`：启动时按实际安装情况写 `HKCU\Software\<厂商>\NativeMessagingHosts\com.xinkeju.siphon`（含 Edge/Brave/Chromium/Vivaldi/Opera 与 Mozilla 键），manifest 指向网关 exe 的绝对路径 | 🔴 |
| D5 | 扩展目录同步：Chromium / Firefox 两套目录 + `SiphonExtension.xpi` | `~/Library/Application Support/Siphon/BrowserExtensions/` | `BrowserExtensionInstaller`：启动时写 `%LOCALAPPDATA%\Siphon\BrowserExtensions\{Chromium,Firefox}` + `.xpi`，源为 `macos/Resources/BrowserExtension` | 🔴 |
| D6 | 扩展规则握手 hello / rules：文件类型、排除站点/地址、最小体积、种子、按浏览器接管 | `BrowserCaptureRules.swift` | 逻辑平移；扩展 JS 无需改动 | 🟢 |
| D7 | 扩展 popup 三页、视频浮钮、页面早期拦截、右键六类、批量 4 路 | Manifest V3 JS 资源 | 直接复用 `macos/Resources/BrowserExtension`（含 `downloads` 接管、Native Messaging 与固定 `key`）；旧 `windows/browser-extension` 分支无法接管，已移除 | 🟢 |
| D8 | 扩展 51 个 locale | `_locales/**` | 原样复用 | 🟢 |
| D9 | Automation API：Bearer、`Idempotency-Key`、错误码、`/schema`、SSE | `Automation/`；`NWListener` | HTTP 服务平移 | 🟡 |
| D10 | CLI 30 个子命令、退出码 0/1/2/3/4 | `macos/Sources/SiphonCLI` | 控制台项目平移 | 🟢 |
| D11 | 远程 HTTPS 控制：自签证书、指纹、8 位配对、设备令牌、内置 Web 页面 | `Security.framework` `SecIdentity` + `NWListener` TLS；`Remote/RemoteControlServer.swift` | `X509Certificate2` + `SslStream`/Kestrel HTTPS；证书存 `Cert:\CurrentUser\My` | 🔴 |
| D12 | Click'n'Load 2（`127.0.0.1:9666`，AES-128-CBC） | `NWListener`；`Protocols/CnLService.swift` | `HttpListener` + `Aes`；逻辑平移 | 🟡 |
| D13 | JS 插件宿主：`Application Support/Siphon/plugins`，`JSContext` 执行 | `JavaScriptCore`；`Plugins/PluginHost.swift` | `Jint`/`ClearScript`；**无进程沙箱**，需保留同样的风险提示 | 🔴 |
| D14 | 单实例、URL scheme、IDM 启动参数、命令行转发 | 见 A19 / A20 | 见 A19 / A20 | 🔴 |

---

## 6. macOS 专有能力 → Windows 对应实现（速查表）

| macOS 能力 | 源码位置 | 使用的系统 API | Windows 等价实现 |
|---|---|---|---|
| 菜单栏图标 / 面板 | `Managers/SystemPresence.swift` | `NSStatusBar`、`NSPopover`、`NSMenu` | `Shell_NotifyIcon` + 自绘 WinUI 浮窗；或 H.NotifyIcon |
| Dock 进度 / 菜单 | `Managers/DockPresence.swift`、`AppDelegate.swift` | `NSDockTile`、`applicationDockMenu` | `ITaskbarList3` + Jump List |
| 系统通知 + 动作 | `SystemPresence.swift:299-468` | `UNUserNotificationCenter`、`UNNotificationCategory` | `AppNotificationManager` + `AppNotificationButton`（Windows App SDK） |
| 全局快捷键 ⌥⌘D | `Managers/GlobalHotKey.swift` | Carbon `RegisterEventHotKey` | `RegisterHotKey` + 消息循环 |
| 开机启动 | `Managers/LaunchAtLogin.swift` | `SMAppService.mainApp` | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 或 Task Scheduler |
| 钥匙串 | `Managers/Keychain.swift` | `Security.framework` `SecItem*` | Windows Credential Manager 或 DPAPI（`ProtectedData`） |
| 安全随机数 | `PreviewServer.swift:105`、`RemotePairing.swift:177` | `SecRandomCopyBytes` | `RandomNumberGenerator.Fill` |
| 剪贴板 | `ClipboardMonitor.swift`、多处 | `NSPasteboard` | WinRT `Clipboard` 或 Win32 剪贴板 |
| 网络状态 | `Managers/NetworkMonitor.swift` | `NWPathMonitor` | `INetworkListManager` / `NetworkInformation` |
| 本地 TCP/TLS 服务 | `NativeMessagingServer`、`MCPServer`、`PreviewServer`、`RemoteControlServer` | `NWListener`、`NWProtocolTLS` | `HttpListener` / `Kestrel` / `TcpListener` + `SslStream` |
| 快速预览 | `Managers/QuickLookController.swift` | `QLPreviewPanel` | 应用内预览 / Shell 预览处理程序 |
| 废纸篓删除 | `DownloadStore.removeAndDelete` | `NSWorkspace.recycle` | `SHFileOperation` / `IFileOperation` |
| 文件来源 / quarantine | `MacIntegrationModel.swift:202-223`、`TaskPolicy.swift:257-270` | `setxattr`、`kMDItemWhereFroms`、`com.apple.quarantine` | NTFS ADS `Zone.Identifier`（MotW）+ 自定义 ADS |
| 服务菜单 | `AppDelegate.downloadFromService` | `NSServices`、`NSPasteboard` | Shell 扩展 / 发送到 / 命令行 |
| 单实例与转发 | `AppDelegate.swift:302-345, 266-271` | `flock`、`DistributedNotificationCenter` | 命名 `Mutex` + 命名管道 / `WM_COPYDATA` |
| 设备休眠 / 关机 | `TaskPolicy.swift:82-101` | `osascript` 调 System Events | `SetSuspendState`、`ExitWindowsEx` |
| 键鼠空闲检测 | `DownloadStore` 的「仅使用时」策略 | `CGEventSource` 秒级空闲 | `GetLastInputInfo` |
| 防休眠 | 下载中保持唤醒 | `IOPMAssertion` | `SetThreadExecutionState` |
| 网卡枚举 / 绑定 | `Engines/NativeHTTP/NetworkInterfaces.swift` | `getifaddrs`、`bind` 到接口 | `NetworkInterface.GetAllNetworkInterfaces`、`Socket.Bind` 到地址 |
| 预分配文件 | `Engines/Shared/DiskSpaceGuard.swift:59` | `fcntl(F_PREALLOCATE)` | `FSCTL_SET_SPARSE` + `SetEndOfFile`（或 `SetFileValidData`，需权限） |
| PAC JS | `Protocols/PACResolver.swift` | `JavaScriptCore` | `Jint` / `ClearScript`；或 WinHTTP `WinHttpGetProxyForUrl` |
| 归档解压 | `Managers/ArchiveManager.swift` | `/usr/bin/unzip`、`tar`、`7z` | SharpCompress / 7-Zip |
| 外部工具 | `CurlEngine`、`SystemTransferEngine` | `/usr/bin/curl`、`scp`、`rsync`、`mount_*` | 自带 `curl.exe`、OpenSSH `scp`、cwRsync/WSL、SMB 映射 |
| 日志 | `Managers/DiagnosticLog.swift` | `os_log` + 文件 | 文件日志 + `EventLog`（可选） |
| 崩溃捕获 | `Managers/CrashGuard.swift` | POSIX signal | `AppDomain.UnhandledException` + `MiniDumpWriteDump` |
| 更新校验 | `Managers/UpdateChecker.swift` | `SecStaticCode` 校验签名 | `WinVerifyTrust` 校验 Authenticode / MSIX 签名 |
| 数据目录 | `MDM/ProductIdentity.swift:32-38` | `~/Library/Application Support/Siphon` | `%LOCALAPPDATA%\Siphon`（可用 `SIPHON_DATA_DIR` 覆盖） |
| 扩展注册 | `NativeMessagingHostInstaller.swift:363-411` | `~/Library/Application Support/.../NativeMessagingHosts` | `HKCU\Software\...\NativeMessagingHosts` 注册表 + manifest JSON |

---

## 7. 主题、缩放与 i18n

| # | 功能 | macOS 实现 | Windows 方案 | 可移植性 |
|---|---|---|---|---|
| E1 | 角色色板（22 个 `MDMRole`），绘制代码不写死颜色 | `MDM/ThemeSystem.swift:8-17, 125-145` | WinUI `ThemeDictionaries` + 角色 Brush；骨架已建立 | 🟢 |
| E2 | 10 套内置主题：Classic / Native / High contrast / Metro / Adwaita / Breeze / Luna / Aero / Aqua / Emerald + Custom | `ThemeSystem.swift:19-28, 178-253` | 同名主题映射到 ResourceDictionary 变量；骨架先做 Classic 明暗两套 | 🟡 |
| E3 | 自定义主题导入：role map、Base16、pywal（JSON/TOML） | `MDMCustomThemeParser`；`ThemeSystem.swift:293-398` | 纯 C# 平移 JSON/TOML 解析 | 🟢 |
| E4 | 明暗模式跟随系统 / 强制明暗 | `NSApp.appearance` | `ElementTheme` + `Application.RequestedTheme`；骨架已实现标题栏切换 | 🟡 |
| E5 | 界面缩放 100–200%，字体与行高真实放大 | `MDMThemeStore.scale`、`MDMThemeStore.scaled(_:)` | 资源字典字号/尺寸按比例切换，或 `Viewbox`（不推荐位图缩放） | 🟡 |
| E6 | 87 种语言、TSV 目录、英文回退、RTL（8 种） | `MDM/I18n.swift:21-49, 93-127` | 直接复用 TSV；`FlowDirection.RightToLeft`；资源加载改为嵌入文件 | 🟢 |
| E7 | 浏览器扩展 51 个 `_locales` | `macos/Resources/BrowserExtension/_locales` | 原样复用 | 🟢 |
| E8 | 21 个角色图标 / 菜单栏图标 | SF Symbols | Segoe Fluent Icons / 自绘 SVG；骨架已用 Fluent 图标 | 🟡 |
| E9 | 玻璃/材质（macOS 26 Liquid Glass） | `Views/Glass.swift` | Mica / Acrylic + 圆角半透明卡片；骨架已启用 Mica | 🔴 |
| E10 | 无障碍：动态字号、VoiceOver 标签 | SwiftUI accessibility | UI Automation 属性 + 高对比度主题 | 🟡 |

---

## 8. 存储、日志、发布与沙盒

| # | 功能 | macOS 现状 | Windows 方案 |
|---|---|---|---|
| F1 | 数据目录 | `~/Library/Application Support/Siphon` | `%LOCALAPPDATA%\Siphon`（支持 `SIPHON_DATA_DIR`） |
| F2 | 任务持久化 | `tasks.json` 原子写 + `.bak` | 同构；后续可迁移 SQLite |
| F3 | 断点续传 sidecar | `.mdm.part` / `.mdm.json` | 同后缀，文件系统无关 |
| F4 | 日志 | `~/Library/Logs/Siphon/siphon.log`，2 MB 轮转 | `%LOCALAPPDATA%\Siphon\logs\`，同样轮转 |
| F5 | 单实例锁 | `flock` | 命名 `Mutex` |
| F6 | 打包 | `.app` + DMG | MSIX（商店/签名）或 unpackaged + MSI/Inno Setup；骨架为 unpackaged 自包含 |
| F7 | 签名 | Developer ID + notarize | Authenticode 代码签名 + MSIX 签名；EV 证书可减少 SmartScreen 提示 |
| F8 | 沙盒 | 默认关闭 App Sandbox | MSIX 容器 / 完整信任；unpackaged 无沙盒 |
| F9 | 自动更新 | Sparkle 风格自研 feed + 签名校验 | MSIX App Installer 自动更新，或自研 + `WinVerifyTrust` |
| F10 | 权限 | 文件访问、网络、钥匙串、自动化 | 普通 Win32 权限；UAC 仅关机/休眠等动作可能需要 |

---

## 9. 明确边界与需要决策的点

| 项目 | 结论 |
|---|---|
| Safari 扩展 | ⛔ 需要 Apple 开发者账号与 Xcode 包装，Windows 版不做 |
| AFP 挂载 | ⛔ macOS 专有协议，建议 Windows 用 SMB 替代 |
| Quick Look 完全一致 | ⛔ 无系统等价面板；用应用内预览或 Shell 预览处理程序替代 |
| macOS Services 菜单 | ⛔ 改为资源管理器右键/发送到或命令行 |
| JavaScriptCore 插件沙箱 | 🔴 换成 Jint/ClearScript；仍无进程隔离，保留风险提示 |
| Keychain ACL 语义 | 🟡 用 DPAPI/Credential Manager，无法 1:1 复刻 |
| `F_PREALLOCATE` 稀疏语义 | 🟡 Windows 用 sparse 文件 + `SetEndOfFile`，行为接近但不完全相同 |
| aria2 许可证 | aria2 为 GPLv2；继续独立进程 + JSON-RPC，不链接 libaria2，应用可保持 MIT |
| MDM 代码/主题/文案 | MDM 为 GPL-3.0；只做行为级 clean-room，禁止拷入代码与资源 |
| 每任务上传限速 / Blocklist / 多文件重命名 | aria2 无等价能力；需新内核或明确标注不支持 |
| Windows 10 支持 | 骨架 `TargetPlatformMinVersion=10.0.17763`；Mica 仅 Win11，Win10 回退 Acrylic/纯色 |

---

## 10. 建议移植顺序（待你确认后细化排期）

**P0 — 可用的下载器骨架**
1. `Siphon.Core`：任务模型、五态、持久化、队列、限速、URINormalizer。
2. 原生 HTTP 引擎 + aria2c.exe 引擎 + 本地 `file://` / `data:`。
3. 主窗口真实数据接入：14 列表、分类过滤、暂停/继续/删除、状态栏。
4. 本地控制接口 + Native Messaging 网关 + Chrome/Edge 注册。
5. CLI 的 `add/list/status/pause/resume/remove`。

**P1 — 体验与系统集成**
1. HLS / DASH / yt-dlp / BT 文件选择。
2. 托盘 + 通知 + 全局热键 + 开机启动 + 任务栏进度。
3. Options 13 页、每任务进度窗口、下载浮窗。
4. Webhook、Scheduler、自动归类、归档、崩溃日志。
5. Automation API + MCP + 远程 HTTPS。

**P2 — 长尾能力**
1. eD2K、SCP/rsync、SMB/NFS、curl 协议族。
2. 站点适配、包解析、远程 ZIP、RSS、插件宿主。
3. 87 语言、10 套主题、自定义主题导入、RTL。
4. 自动更新、MSIX 打包、签名与发布。

> 具体排期需你确认范围优先级后另行制定；本清单只做能力与依赖映射，不包含时间估算。

---

## 11. 主要风险

1. **14 列可拖拽/可过滤表格**：WinUI 3 没有 AppKit `NSTableView` 等价物，需自绘或引入 CommunityToolkit DataGrid；这是 UI 层最大不确定项。
2. **托盘与无焦点浮窗**：WinUI 3 无内置托盘控件，需要 Win32 互操作；无焦点浮窗需 `WS_EX_NOACTIVATE`。
3. **原生 HTTP 引擎对齐**：`URLSession` 的连接复用/取消语义与 `HttpClient` 不同，可能需要原始 `Socket` 实现以确保分段控制与吞吐。
4. **系统集成差异**：Quick Look、Services、WhereFroms、quarantine 只能近似，需在 UI 上明确说明替代行为。
5. **第三方二进制**：aria2c / ffmpeg / yt-dlp / 7z 的许可证、签名与更新链需要在发布阶段统一治理。
6. **打包形态**：unpackaged 便于调用外部进程与写任意目录；MSIX 更安全但会限制文件/注册表访问，需要尽早决策。
7. **许可证**：aria2（GPLv2，独立进程可规避传染）与 MDM（GPL-3.0，只做行为对齐）。

---

## 12. 本次已交付的骨架

| 文件 | 说明 |
|---|---|
| `windows/Siphon.sln` | 解决方案，x64 构建通过 |
| `windows/src/Siphon.Windows/Siphon.Windows.csproj` | WinUI 3 / .NET 8 / Windows App SDK 1.8，unpackaged 自包含 |
| `App.xaml(.cs)` | 应用入口与资源字典合并 |
| `Themes/SiphonTheme.xaml` | 角色色板、明暗/高对比主题、品牌渐变、控件样式 |
| `MainWindow.xaml(.cs)` | 自定义标题栏、分类导航、11 项工具栏、14 列表、详情检查器、状态栏 |
| `Models/DownloadItem.cs`、`SampleTasks.cs` | 14 列占位模型与 7 条示例数据（接入引擎后删除） |

**未实现（按约定留空）**：真实引擎、任务存储、命令动作、Options 13 页、托盘、通知、热键、浏览器网关、CLI、自动化接口。