# Siphon for Windows

macOS 版 Siphon（Swift + SwiftUI/AppKit）的 Windows 原生移植工程。
技术栈：**C# + .NET 8 + WinUI 3（Windows App SDK 1.8）**。

当前阶段：**P0 最小可用链路已跑通**——原生 HTTP 下载、aria2 引擎、浏览器本地网关、CLI
四者共用同一份任务状态；UI 已接真实任务，不再使用示例数据。

完整功能清单与 macOS 依赖映射见 [FEATURE-INVENTORY.md](FEATURE-INVENTORY.md)；
macOS 侧最近一轮改动中需要 Windows 跟进的事项见 [HANDOFF.md](HANDOFF.md)。

## 环境要求

| 项目 | 版本 |
|---|---|
| .NET SDK | 8.0+（本机 10.0.400 / 8.0.413 均通过） |
| Windows | 10 1809+；Mica 需 Windows 11 |
| Windows SDK | 10.0.19041 或更高 |
| Windows App SDK | NuGet 1.8.260921001（工程为 self-contained） |

## 构建与运行

```powershell
# 在仓库根目录
dotnet build windows\Siphon.sln -p:Platform=x64 -c Debug

# 运行主程序
.\windows\src\Siphon.Windows\bin\x64\Debug\net8.0-windows10.0.19041.0\Siphon.exe

# CLI
.\windows\src\Siphon.Cli\bin\Debug\net8.0\siphon.exe api-status

# 浏览器网关（通常由 Chrome/Edge 拉起）
.\windows\src\Siphon.BrowserHost\bin\Debug\net8.0\Siphon.BrowserHost.exe
```

> WinUI 3 不支持 AnyCPU，构建时必须指定 `-p:Platform=x64`（或 x86 / ARM64）。

## 工程结构

```
windows/
  Siphon.sln
  FEATURE-INVENTORY.md              macOS→Windows 功能清单与平台映射
  src/Siphon.Core/                  共享核心（net8.0 类库）
    DownloadTask / TaskStore        五态任务模型与 tasks.json 原子持久化
    NativeHttpEngine                HttpClient + Range 断点续传 + 校验和
    Aria2Bootstrap / Aria2Engine    aria2c 子进程、随机端口/secret、JSON-RPC
    EngineRouter                    按协议选择引擎
    DownloadManager                 并发队列、暂停/恢复、速度采样
    LoopbackApiServer               127.0.0.1:17801 手写 HTTP + Bearer 鉴权
    SiphonPaths / LocalAuthToken    路径与令牌发布
  src/Siphon.Windows/               WinUI 3 界面（unpackaged）
  src/Siphon.Cli/                   siphon 命令行
  src/Siphon.BrowserHost/           Chrome/Edge Native Messaging 网关
  installer/                        WiX MSI 安装包（Siphon.wxs / OptionsDlg.wxs / build-installer.ps1）
  tools/aria2/aria2c.exe            aria2 1.37 便携版（GPLv2，独立进程调用）
  scripts/register-native-messaging.ps1
```

## 安装包（MSI）

`windows/installer/build-installer.ps1` 会把主程序（.NET 8 + Windows App SDK 双自包含、
unpackaged）、浏览器网关和 `windows/tools/aria2/` 便携包打成 per-user MSI。

### 构建

```powershell
# 一次性准备 WiX 5（本机没有 Visual Studio 工作负载也可以）
dotnet tool install --global wix --version 5.0.2
wix extension add -g WixToolset.UI.wixext/5.0.2

# 构建（默认 x64 / 0.6.2）
pwsh -File windows\installer\build-installer.ps1

# 指定架构与版本
pwsh -File windows\installer\build-installer.ps1 -Arch x64 -Version 0.6.2
```

产物：`build\installer\output\Siphon-<版本>-x64.msi`（脚本末尾会打印 SHA256）。
`windows/tools/aria2/aria2c.exe` 必须先就位，脚本会把它复制进安装目录的 `tools\aria2\`。

### 安装 / 卸载

安装包默认按当前用户安装到 `%LOCALAPPDATA%\Programs\Siphon`，不需要管理员权限，
安装向导里可以改目录；卸载只删除程序文件与安装时创建的快捷方式，
`%LOCALAPPDATA%\Siphon` 下的配置、任务记录和用户下载目录都不会被触碰。

| 操作 | 命令 |
|---|---|
| 图形安装 | `msiexec /i Siphon-0.6.2-x64.msi` |
| 静默安装（默认选项） | `msiexec /i Siphon-0.6.2-x64.msi /qn` |
| 指定目录 | `msiexec /i Siphon-0.6.2-x64.msi INSTALLDIR="D:\Apps\Siphon"` |
| 不要桌面快捷方式 | `msiexec /i Siphon-0.6.2-x64.msi DESKTOP_SHORTCUT=0` |
| 加浏览器宿主注册 | `msiexec /i Siphon-0.6.2-x64.msi NATIVE_MESSAGING=1` |
| 全部选项 | `msiexec /i Siphon-0.6.2-x64.msi DESKTOP_SHORTCUT=1 NATIVE_MESSAGING=1` |
| 静默卸载 | `msiexec /x Siphon-0.6.2-x64.msi /qn` |

`DESKTOP_SHORTCUT` 默认 **1**（下载器的常规预期是装完桌面就有图标），
`NATIVE_MESSAGING` 默认 0；两者都是公开属性，图形安装时对应「安装选项」页上的复选框。
安装同时会登记 `HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\Siphon.exe`，
因此 `Win+R` 输入 `siphon` 可直接启动，开始菜单搜索也能命中。
卸载项带 `InstallLocation`，「设置 → 应用 → 打开文件位置」可用。

### 浏览器原生消息宿主（应用自动完成）

应用每次启动都会自愈注册（`NativeMessagingRegistrar`），不需要安装选项：

- 清单写入 `%LOCALAPPDATA%\Siphon\native-messaging\`，`path` 是 `Siphon.BrowserHost.exe`
  的绝对路径，文件无 BOM；
- 为本机已安装的浏览器写 `HKCU\Software\<厂商>\NativeMessagingHosts\com.xinkeju.siphon`
  （Chrome / Chrome Beta / Canary / Edge / Brave / Chromium / Vivaldi / Opera /
  Firefox / Zen / LibreWolf / Waterfox）；
- 扩展同步到 `%LOCALAPPDATA%\Siphon\BrowserExtensions\{Chromium,Firefox}` 与 `SiphonExtension.xpi`。

安装包里的 `NATIVE_MESSAGING=1` 仍保留，但它只覆盖 Chrome / Edge，且清单用相对路径；
应用自注册会把它覆盖成绝对路径版本。清单里的 `allowed_origins` 固定为扩展 `manifest.json`
中公钥推导出的 ID `chrome-extension://miekohmodiedgbojhghdcjpoejfgjonl/`。
开发阶段如需换扩展 ID，仍可使用 `scripts/register-native-messaging.ps1 -ExtensionId <ID>`。

## P0 已实现

- **原生 HTTP**：单流 + HTTP Range 断点续传；暂停保留 `.siphon-part`，恢复从已有字节继续；
  完成后可选 MD5/SHA-1/SHA-256/SHA-384/SHA-512 校验并原子改名。
- **aria2**：自动定位 `tools/aria2/aria2c.exe`，动态回环端口 + RPC secret；
  支持 URL / Magnet / Metalink / .torrent；暂停/恢复映射到 aria2 pause/unpause。
- **限速**：`config.speedLimit` 支持 `1048576` / `1M` / `512K` / `0`（不限）；
  原生引擎按已下载字节做节流，aria2 引擎启动时传 `--max-overall-download-limit`，
  运行中调用 `changeGlobalOption` 立即生效；单任务可用 `task.speedLimitBytes` 覆盖。
  托盘菜单提供「不限速 / 1 MB/s / 256 KB/s」三档预设，选择后立即生效并写入配置。
- **冲突策略**：`config.conflictPolicy` = `rename`（默认，追加 ` (n)`）/ `overwrite`（覆盖）/
  `skip`（目标已存在时返回明确错误）；原生引擎与 aria2 均遵循。
- **断点认领**：`engineGid` 持久化到 `tasks.json`，重启时沿用 aria2 session 恢复原任务，
  暂停中的任务不会重复创建。
- **安全**：本地 API 令牌与 aria2 secret 文件使用 ACL 收紧为「仅当前用户 FullControl」；
  数据目录（默认 `%LOCALAPPDATA%\Siphon`）首次创建时同样收紧为仅当前用户并关闭继承，
  可用 `SIPHON_DATA_DIR` 环境变量整体迁移。
- **本地接口**：`127.0.0.1:17801`，除 `GET /ping` 外均需 `Authorization: Bearer <token>`；
  校验 Host 防 DNS rebinding；不返回 CORS 头。
- **CLI**：`add / list / get / status / pause / resume / priority / pause-all / resume-all /
  remove / remove-completed / start-queue / stop-queue / queues / config / config-set / schema`
  等；退出码 0/1/2/3/4。
- **浏览器网关**：stdio 帧协议 → 转发到本地接口；支持 legacy `{type:"add"}` 与 MDM 扁平
  `{url, referrer, cookies, userAgent, filename}` 交接；应用未启动时尝试自动拉起。
- **UI**：分类导航计数、14 列任务表、搜索、详情检查器、状态栏、暂停/继续/删除/全部停止/
  删除已完成/队列启停、添加 URL（含 Magnet）、添加 .torrent 均为真实动作。
- **托盘**：Win32 `Shell_NotifyIcon`（无第三方库）常驻图标，复用品牌图标的多尺寸 ICO，
  按任务栏明暗主题切换；左键单击弹出无边框下载面板（活动任务名/百分比/速度，失焦自动收起），
  双击还原并激活主窗口；悬停提示实时显示下载数、总速度与总百分比；右键菜单含显示/隐藏、
  暂停全部、继续全部、三档限速、开机启动（可勾选）、退出；任务栏 Jump List 提供
  「显示主窗口 / 暂停全部 / 继续全部」；关闭窗口收起为托盘，托盘菜单才是真正退出。
- **系统集成**：任务栏进度条（`ITaskbarList3`）、下载完成/失败的托盘气泡通知、
  全局热键 `Ctrl+Alt+S` 显示/隐藏主窗口；注册 `http/https/ftp/ftps/sftp/magnet` 的
  URL 能力与 `Siphon.Url/Siphon.Torrent/Siphon.Metalink` ProgID（`RegisteredApplications`，
  不抢占已有默认程序）；`.torrent/.metalink/.meta4` 增加资源管理器右键「用 Siphon 下载」，
  并生成「发送到 → Siphon」快捷方式。
- **单实例与外部唤起**：命名 Mutex + 命名管道把第二个进程的命令行转交给已运行实例；
  启动时幂等注册 `siphon://` 控制链接，支持
  `add` / `pause` / `resume` / `popup` / `options` / `quit`；
  兼容 IDM 风格参数 `/d <url>`、`/p <dir>`、`/f <name>`、`/a`、`/n`（静默进托盘）、
  `/s`（启动队列）、`/exit`、`/startup`。
- **14 列表格**：点击表头排序（再点切换升降序）、拖动表头左右换列、拖动列右缘调整列宽、
  右键表头切换列的显示/隐藏；表头下方每列一个筛选框，输入即按该列文本过滤；
  列宽、列序、显隐与排序状态持久化到 `%LOCALAPPDATA%\Siphon\ui-state.json`。
- **状态栏**：下载中/等待数量、队列数、实时总速度、默认下载盘剩余空间与网络可用状态。

## P1 产品壳层与策略（2026-12-05）

- **A7 五组菜单 + 20 个快捷键**：文件 / 编辑 / 查看 / 任务 / 帮助；快捷键覆盖添加、
  粘贴、查找、Link Grabber、属性、删除、回收站删除、列设置、Quick Look、进度窗口、
  继续/停止、队列启停、选项、退出与 F1 帮助。文本框获得焦点时删除类快捷键让位输入。
- **A8 每任务进度窗口**：概览 / 分段 / 连接三个 tab；数据每 500 ms 从
  `DownloadManager.Find` 读取，分段位图按真实进度点亮，连接页只显示引擎真实上报的
  `Peers`（aria2 connections），不伪造远端地址表。
- **A9 Options 16 页**：常规、网络与限速、队列、外观、通知、完成动作、调度器、
  浏览器扩展、远程控制、文件类型、本地接口、命令行、代理与 DNS、插件、高级、关于。真实生效项：下载目录、并发数、
  冲突策略、自动归档、限速、空闲限速、每小时配额、队列启停与层级/每队列配额、
  10 套主题与界面缩放、气泡通知开关、完成动作/提示音、Webhook、Click'n'Load、调度器、外部工具路径、
  接管文件类型（分组标签网格）、排除站点与最小体积、远程控制（配对码/设备吊销）、
  下载用 DNS（DoH/DoT）、端口映射、插件启用状态、
  令牌显示与轮换、日志目录、数据目录。未实现项在对应页面逐条列出，不用假控件冒充。
  剩余差距的完整审计与逐项状态见 [GAPS.md](GAPS.md)。
- **A10 对话框**：任务属性、文件哈希校验（MD5/SHA-1/SHA-256/SHA-512）、列设置与重置、
  最近任务、快捷键帮助、查找、Link Grabber；工具栏调度器按钮现在直接打开 Options 的调度器页。
- **A11 下载小窗**（`MiniWindow`，对齐 macOS `DownloadPopupView`）：无边框、置顶、工具窗
  （不占任务栏按钮、不进 Alt+Tab），显示时用 `SetWindowPos(SWP_NOACTIVATE|SWP_SHOWWINDOW)`
  不抢焦点；内容含实时速度 + 40 次采样曲线、总进度（字节合计 + ETA）、焦点任务卡
  （速度 / 进度 / `SegmentTelemetry` 分段格子 / 错误信息）、最近 6 个任务点击切换焦点；
  底部动作：暂停/继续、全部暂停/继续、文件夹、复制链接、主窗口；键盘 Esc 收起、空格切换
  焦点任务；标题栏整块可拖动（`WM_NCLBUTTONDOWN`），位置与尺寸持久化到 config；
  Windows 11 圆角（`DWMWA_WINDOW_CORNER_PREFERENCE`）与最小尺寸约束（`WM_GETMINMAXINFO`）。
  入口：工具栏「小窗」、查看菜单、Ctrl+Shift+D、托盘左键速览、任务栏缩略图工具栏按钮、
  `siphon://popup`；新任务出现时按 `MiniWindowOnDownload` 自动弹出，全部任务进入终态 4 秒后
  按 `MiniWindowAutoHide` 自动收起，固定（`MiniWindowPinned`）后常驻。设置 → 常规提供四个开关。
- **图标与任务栏**：`windows/tools/make_icons.py` 生成全部图标（纯标准库，可复现）：
  `AppIcon.ico` 为圆角矩形品牌底 + 白色下载箭头（16/20/24/32/40/48/64/96/128/256 共 10 档，
  四角透明），托盘浅/深色两版（深色版多一圈浅色描边），任务栏缩略图工具栏按钮三枚。
  窗口图标由 `Interop/WindowIcon` 统一设置（`AppWindow.SetIcon` + `WM_SETICON` 兜底）——
  WinUI 3 窗口类默认无图标，不设时任务栏显示 Windows 通用占位图形。
  任务栏按 AppUserModelID 取图标，`JumpList.EnsureStartMenuShortcut` 因此**每次启动都重写**
  开始菜单快捷方式（旧快捷方式指向已不存在的 Debug 构建时，任务栏会退回占位图标）。
- **任务栏深度集成**：进度条（`ITaskbarList3::SetProgressState/Value`）+ 缩略图工具栏
  （`ThumbBarAddButtons`：继续全部 / 暂停全部 / 下载小窗，按钮可用性随队列状态刷新，
  点击经 `WindowSubclass` 接收 `WM_COMMAND`）+ Jump List（显示主窗口 / 显示下载小窗 /
  暂停全部 / 继续全部）。
- **A14 拖放与剪贴板**：主窗口接受拖入的 `.torrent/.metalink` 与文本链接；
  菜单「从剪贴板添加」与 Link Grabber 提取 http/https/ftp/sftp/magnet，按中英文标点切分。
- **A15 Quick Look**：应用内预览图片与文本（最多 512 KB），其他类型引导用默认应用打开。
- **A16 回收站删除**：`SHFileOperation(FO_DELETE + FOF_ALLOWUNDO)` 把文件/目录送入回收站，
  同时移除任务记录；下载中的 `.siphon-part` 也一并处理。
- **A17 来源标记**：完成后写入 `Zone.Identifier`（`ZoneId=3`、`HostUrl`）与
  `Siphon.Source` 备用数据流。
- **C7 自动归档**：开启后完成时按类型移动到下载目录下的
  `Documents / Music / Video / Programs / Compressed / Torrents / General`，并更新任务路径。
- **C8/C9 完成动作与提示音**：打开文件、打开所在文件夹、完成后退出、睡眠/关机，
  四套事件音效（complete / error / queueDone / appStart）各自可选文件。
- **C11 防休眠**：有活动下载时调用 `SetThreadExecutionState(ES_SYSTEM_REQUIRED)`，空闲时释放。
- **C14 网络感知**：`NetworkChange.NetworkAvailabilityChanged` 断网自动暂停正在下载的任务，
  恢复后只继续此前被自动暂停的任务。
- **C15/F4 日志与冻结看门狗**：`%LOCALAPPDATA%\Siphon\logs\siphon.log`，2 MB 轮转为
  `siphon.1.log`；UI / AppDomain / 未观察任务异常都写入日志。UI 线程每秒写心跳，后台线程
  监控，超过 30 秒无心跳会写 `logs/freeze-*.txt`（线程状态、工作集、句柄数、线程池、IPC 状态）
  并在恢复后记录「UI 心跳恢复」；不生成内存转储，也不伪造恢复。
- **C5 空闲限速**：`GetLastInputInfo` 统计键鼠空闲时长，达到阈值后切换到
  `idleSpeedLimit`，检测到输入立即还原常驻限速；配置 `idleLimitEnabled / idleSpeedLimit /
  idleThresholdMinutes`，Options → 网络页可开关并显示当前空闲秒数。
- **C6 每小时配额**：按任务实际新增字节累计当前自然小时用量；达到 `hourlyQuota` 后暂停
  活动任务，下一个整点自动恢复此前被配额暂停的任务，不误恢复用户手动暂停的任务。
  `/automation` 返回 `quotaUsedBytes / quotaExhausted / quotaHour`。
- **C10 调度器**：支持每日时间窗口（可跨午夜）、一次性开始与启动时开始；队列状态、窗口
  切换与休眠后补判定都持久化在 `config.json`。Options → 调度器页可配置并显示当前状态/
  下一次事件，也可立即启停队列。
- **C12 Webhook**：完成/失败 JSON POST；`X-Siphon-Signature: sha256=<hex>`
  （HMAC-SHA256）。只允许 http/https，连接阶段校验解析后的全部 IP，拒绝环回、私网、
  链路本地、CGNAT、组播与保留地址；禁用系统代理防止 SSRF 校验被代理绕过。
  Options → 通知页可保存并发送测试事件，`POST /webhook/test` 同源可用。
- **D2 MCP Server**：`127.0.0.1:17802/mcp`，JSON-RPC 2.0，Bearer 令牌与 17801 共用；
  7 个工具 `siphon_list_tasks / add_download / pause_task / resume_task / remove_task /
  get_status / set_config`，另有 `GET /health` 与 `GET /mcp/card`。工具直接操作同一
  `DownloadManager`，不是只读镜像。
- **D7/D12 浏览器扩展与 Click'n'Load 2**：扩展与 macOS 共用 `macos/Resources/BrowserExtension`
  （Manifest V3，含 `downloads` 接管、Native Messaging、媒体嗅探、剪贴板监听与固定扩展 ID），
  随应用分发到安装目录的 `BrowserExtension\`。本机 `127.0.0.1:9666` 接收端做 AES-128-CBC 解密
  （SHA256(口令)[0..16] 为密钥、IV=密钥，兼容 MD5 旧实现），支持 `urls=` 表单、纯文本或 JSON，
  去重后逐条添加，明文 POST 拒绝。
  **注意**：早期 Windows 独有一份 `windows/browser-extension`，它没有 `downloads`、
  `nativeMessaging` 权限，也没有 manifest `key`（ID 随机、与网关白名单对不上），
  装上后无法接管下载，已整体移除。
- **B3/B4 HLS / DASH**：`.m3u8` 支持 master 选最高码率、media playlist、`EXT-X-MAP`、
  `EXT-X-BYTERANGE`、AES-128（显式 IV 或媒体序列号）；`.mpd` 支持 SegmentTemplate
  （`$Number$ / $Time$ / $RepresentationID$ / $Bandwidth$`、格式化占位符、SegmentTimeline）、
  init 段与多层 BaseURL。DRM、持续跟播直播与复杂 SegmentBase 会明确报错。
- **B9 yt-dlp / gallery-dl**：可配置可执行文件路径，缺失时回落到 PATH；找不到会明确失败，
  不生成占位文件。yt-dlp 使用 `--progress-template` 解析真实字节进度，gallery-dl 按目标
  目录新增文件大小汇报；两者都已用真实二进制实测。
- **E2/E5 主题与缩放**：10 套内置主题（Siphon/Classic/Native/Metro/Adwaita/Breeze/Luna/
  Aero/Aqua/Emerald），明暗模式与主题独立选择，100–200% 字号缩放；选择写入
  `config.json`，重启后恢复。运行时切换通过根元素角色 Brush 与 ThemeResource 刷新完成。

## 第三轮：扩展分发与自定义主题（2026-12-05）

- **D4 全浏览器注册**：应用启动时由 `NativeMessagingRegistrar` 自动完成（对齐 macOS 的
  `NativeMessagingHostInstaller.repairIfNeeded`）：给本机已安装的 Chrome / Chrome Beta / Canary /
  Edge / Brave / Chromium / Vivaldi / Opera / Firefox / Zen / LibreWolf / Waterfox 写
  `HKCU\Software\<厂商>\NativeMessagingHosts\com.xinkeju.siphon`，清单落在
  `%LOCALAPPDATA%\Siphon\native-messaging\`，`path` 为网关绝对路径、无 BOM。
  Chromium 系写 `allowed_origins`，Gecko 系写 `allowed_extensions`；Brave 额外写自有键，
  Zen/LibreWolf/Waterfox 同时写自有键与 Mozilla 键。内容没变就不改写，浏览器不会闪断。
  `register-native-messaging.ps1` 保留为手动/排障入口。
- **D5/D8/E7 扩展随包分发**：应用启动时由 `BrowserExtensionInstaller` 把内置扩展同步到
  `%LOCALAPPDATA%\Siphon\BrowserExtensions\{Chromium,Firefox}`，并生成
  `SiphonExtension.xpi`；Firefox 目录使用 `manifest-firefox.json` 作为 manifest（去掉
  `background.type`）。扩展内置 51 个 `_locales`，popup、右键菜单与状态文案全部走 `chrome.i18n`，
  缺失键回退英文。目录刻意放在数据目录而不是安装目录：Chrome 会记住已解压扩展的绝对路径，
  升级换目录后浏览器会直接报「扩展不存在」。
  设置 → 集成页提供「重新注册浏览器接管 / 打开扩展目录 / 复制扩展目录路径」。
- **E3 自定义主题导入**：`CustomThemeStore` 接受 role map JSON、Base16 JSON/YAML 与
  pywal `colors.json`，归一化为角色色板写入 `custom-theme.json`；Options → 外观页提供
  「导入自定义主题」与「移除自定义主题」，也可从 CLI 执行 `siphon theme-import <file>`。
  导入后选择 `Custom` 配色即可生效，重启后保持。
- **D10 清理**：CLI 的 `torrents / torrent-info / torrent-select / torrent-rename /
  torrent-recheck / video-info` 对应服务端路由均已存在；`video-info` 已接入 yt-dlp 可用，
  `torrent-rename` / `torrent-recheck` 仍返回 501 + 退出码 3，不再是 404。
- **D9 幂等与事件流**：`POST /add` 与 `POST /browser/add` 支持 `Idempotency-Key`：
  同键同请求体在 60 分钟内返回首次结果，同键不同请求体返回 409
  `idempotency_conflict`，避免浏览器/脚本重试时重复建任务。`GET /events` 为 SSE
  （`text/event-stream`），先发 `ready`，任务状态变化时发 `tasks` 帧，15 秒心跳保活。

## 本地接口与 CLI

```powershell
$token = Get-Content "$env:LOCALAPPDATA\Siphon\local-api-token"
curl.exe -s http://127.0.0.1:17801/ping

# CLI 会自动读取上面的令牌文件；也可用 SIPHON_TOKEN 覆盖
siphon add "https://example.com/file.zip" --name file.zip --dir "$env:USERPROFILE\Downloads"
siphon add "magnet:?xt=urn:btih:..." --name demo
siphon add "https://example.com/big.bin" --engine aria2   # 强制走 aria2
siphon list
siphon status
siphon pause <id>
siphon resume <id>
siphon remove-completed
siphon torrents                        # BT 任务列表
siphon torrent-info <id>               # 含种子内文件清单与 gid
siphon torrent-select <id> 0 2         # 只下载第 1、3 个文件
siphon torrent-rename <id> ...         # 返回 not_implemented（退出码 3）
siphon torrent-recheck <id>            # 返回 not_implemented（退出码 3）
siphon torrent-seed <id> --seed-ratio 1.5 --seed-minutes 60 --upload-limit 1048576
siphon video-info <url>                # 用 yt-dlp 解析视频页，返回标题/时长/格式

# 扩展功能服务（第五轮新增，60+ 个）
siphon features --local                # 列出全部可用服务
siphon feature <服务名> '<json 参数>' --local
# 例：
siphon feature ed2k-md4-selftest '{}' --local
siphon feature ed2k-hash '{"path":"C:\\big.bin"}' --local
siphon feature segment-download '{"url":"...","dest":"...","concurrency":4}' --local
siphon feature remote-zip-list '{"url":"https://host/pkg.zip"}' --local
siphon feature archive-extract '{"path":"a.zip","dest":"out"}' --local
siphon feature pac-resolve '{"url":"...","host":"...","path":"pac.js"}' --local
siphon feature locale-list '{}' --local
siphon feature plugin-call '{"name":"demo","method":"ping"}' --local
siphon feature mdxp-call '{"method":"status"}' --local
siphon feature remote-start '{}' --local   # 自签 HTTPS + 配对码
```

```powershell
# 从浏览器/脚本唤起
start siphon://add?url=https://example.com/file.zip
start siphon://pause
start siphon://resume
start siphon://show
start siphon://options
start siphon://quit

# IDM 风格参数（第二个进程会自动转交给已运行实例）
Siphon.exe /d "https://example.com/file.zip" /p "$env:USERPROFILE\Downloads"
Siphon.exe /d "https://example.com/file.zip" /n    # 静默进托盘
Siphon.exe /startup                                 # 开机启动
```

REST 形状：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/ping` | 无需鉴权，存活探测 |
| GET | `/events` | SSE 事件流（`ready` / `tasks`），15 秒心跳 |
| GET | `/features` | 全部扩展功能服务清单（60+ 个） |
| POST | `/features/{服务名}` | 调用扩展功能服务，参数与返回同 CLI `feature` |
| GET | `/tasks` | 任务列表，支持 `state/queue/category/query` |
| GET | `/tasks/{id}` | 单个任务详情 |
| POST | `/add` | `{url, name?, dir?, queue?, later?, headers?, checksum?, engine?}`；可带 `Idempotency-Key`（60 分钟幂等）；`ed2k:` 由 eD2K 引擎接管 |
| GET | `/torrents` | BT 任务列表 |
| GET | `/torrents/{id}` | 任务详情 + 种子文件清单 + `gid` |
| POST | `/torrent/select` | `{id, indexes:[...]}` 选择要下载的文件 |
| POST | `/torrent/rename` `/torrent/recheck` `/video/info` | `501 Not Implemented` + `code:"not_implemented"` |
| POST | `/browser/add` | 浏览器扁平交接 |
| POST | `/pause` `/resume` `/remove` | `{id}` |
| POST | `/pause-all` `/resume-all` `/remove-completed` | 批量 |
| GET/POST | `/config` | 并发、限速、下载目录、冲突策略 |
| GET | `/queues` · POST `/queue` | 队列信息与启停 |
| GET | `/recent` · POST `/act` · `/rules` | 扩展契约 |

## 浏览器网关注册

应用启动时会自动完成注册与扩展同步（`NativeMessagingRegistrar` + `BrowserExtensionInstaller`），
下面两个脚本只用于手动重做或排障：

```powershell
# 手动重新注册（脚本版；应用已自动做过，通常不需要）
.\windows\scripts\register-native-messaging.ps1 -ExtensionId miekohmodiedgbojhghdcjpoejfgjonl

# 只注册 Firefox；其扩展 ID 不是 chrome-extension:// 形式
.\windows\scripts\register-native-messaging.ps1 -ExtensionId <任意占位ID> `
    -Browser firefox -FirefoxExtensionId "siphon-connector@inkeju.com"

# 手动同步扩展到浏览器目录并生成 Firefox .xpi（源为 macos/Resources/BrowserExtension）
.\windows\scripts\sync-browser-extension.ps1

# 注销全部浏览器
.\windows\scripts\register-native-messaging.ps1 -ExtensionId <扩展ID> -Unregister
```

清单写入 `%LOCALAPPDATA%\Siphon\native-messaging\com.xinkeju.siphon.json`
（Chromium 系）与 `com.xinkeju.siphon.firefox.json`（Gecko 系），`path` 为
`Siphon.BrowserHost.exe` 的绝对路径、文件无 BOM。

## 验证记录（本机实测）

- 原生 HTTP：20 MB 本地文件下载完成，SHA-256 与源文件一致；暂停后文件字节数稳定，恢复后完成且哈希一致。
- aria2：强制 `--engine aria2` 下载 20 MB，8 连接，完成后哈希一致；暂停/恢复后完成且哈希一致。
- 浏览器网关：`{type:"ping"}`、`{type:"add"}`、MDM 扁平 `{url, filename, referrer, cookies}` 均返回 `ok:true` 并创建真实任务。
- CLI：`add/list/get/status/pause/resume/config/queues/schema` 全链路通过；错误令牌返回退出码 4。
- 持久化：应用重启后 9 条测试任务与完成状态完整恢复。
- 系统集成：托盘图标注册与 ACL 收紧正常；关闭窗口后进程继续运行，双击托盘/`Ctrl+Alt+S`
  可恢复；托盘气泡显示「Siphon 下载完成 / 1 个任务已完成」；任务栏进度条随
  15%→80% 同步变化，任务完成后清除。
- 外部唤起：`siphon://show` 拉起窗口并将第二个进程退出；第二个进程 `/d ...` 的任务
  出现在同一实例（单实例转发）；`/n` 启动直接进托盘。
- 表格：点击「文件名」表头写入 `sortColumn=0`；拖动分隔条把列宽 250 → 374；
  重启后列宽仍为 374（`ui-state.json`）；右键隐藏「连接」列后表头少一列，恢复后回来。
- 列重排 / 过滤：拖动「文件名」表头到第 3 槽位，`ui-state.json` 写入 `order=[1,2,0,...]`
  且表头 X 顺序变为「队列、大小、文件名」；在文件名筛选框输入 `bt`，可见行 9 → 1。
- 状态栏：显示「1 个队列」「磁盘 1.6 GB 可用」「网络正常」。
- 托盘：左键唤起下载面板窗口（标题「Siphon 下载面板」、可见、失焦收起）；三档限速
  依次写入 `speedLimit=1M / 256K / 空`；Jump List 提交后在 `CustomDestinations` 生成数据文件。
- 本地 Metalink：`.metalink` 文件直接走 `aria2.addMetalink`，1 MiB 内容按 SHA-256 校验完成
  （同时修复 `addMetalink` 返回 GID 数组的解析）。
- 数据目录：`SIPHON_DATA_DIR` 指向自定义目录后文件落在该目录；`icacls` 仅当前用户 `(F)`，
  无继承项。
- Shell 集成：`HKCU\Software\Siphon\Capabilities` 登记 6 种 URL 协议与 3 种文件扩展名，
  `RegisteredApplications`、magnet 关联、`SystemFileAssociations` 右键动词与
  `SendTo\Siphon.lnk` 均已写入。
- 限速：8 MB 文件 + 1 MB/s，原生引擎 9.1 s、aria2 引擎 9.5 s 完成，SHA-256 均一致。
- 冲突策略：`rename` 生成 `conflict (1).txt` 并保留原文件；`overwrite` 覆盖成功；
  `skip` 返回明确错误（退出码 3）。
- Metalink / .torrent URL：`.metalink` 与 `.torrent` 走 `addMetalink`/`addTorrent`，
  跟随 `followedBy` 派生 GID，落盘真实内容而非种子文件本身，哈希一致。
- 重启认领：暂停任务重启后沿用原 `engineGid` 恢复并完成，文件不重复。
- 令牌 ACL：`icacls` 仅显示当前用户 `(F)`，无继承的 SYSTEM/Administrators/Users。
- `.bak` 回滚：主文件损坏时从 `tasks.json.bak` 恢复，并保留 `.bad-<时间戳>`。

### 2026-12-05 产品壳层与 P1 实测

- 菜单与快捷键：UIAutomation 找到「文件 / 编辑 / 查看 / 任务 / 帮助」5 个菜单与 20 个
  `KeyboardAccelerator`；`Ctrl+Shift+O` 打开 Options 14 页。
- Options：13 个导航项逐页切换均成功，进程保持响应；「应用常规设置」写入
  `config.json`（`downloadDirectory/concurrent/conflictPolicy/autoCategorize`）。
- 每任务进度窗口：`查看 → 任务进度窗口` 打开「Siphon 任务进度」，
  UIAutomation 检出「概览 / 分段 / 连接」3 个 tab，数据来自真实任务快照。
- Quick Look：下载的 `ui-test.html` 在预览窗中显示源文本 `siphon ui test`；
  不支持的扩展名显示提示并给出「用默认应用打开」。
- 文件校验：SHA-256 计算结果为 64 位十六进制；MD5/SHA-1/SHA-512 同步计算，
  对话框可关闭且不阻塞主窗口。
- Link Grabber：剪贴板文本「看这两个：https://example.com/a.zip，https://example.com/b.zip。」
  正确切分为 2 个链接，中文逗号与句号被剥离。
- 查找：输入 `payload` 后提示「匹配 1 个任务」。
- 列设置：取消「连接」列后 `ui-state.json` 的 `hidden[10]=true`；「重置列布局」恢复默认。
- 回收站删除：对已完成的 `payload.bin` 执行「删除任务并送入回收站」，磁盘文件消失
  （进入回收站），`tasks.json` 中任务被移除。
- 来源标记：本地 HTTP 下载 1 MiB 完成后，`payload.bin` 的 `Zone.Identifier` 含
  `ZoneId=3`/`HostUrl=127.0.0.1`，`Siphon.Source` 含完整 URL。
- 下载浮窗：`PostMessage(tray, WM_TRAYLPARAM, …, WM_LBUTTONUP)` 后窗口可见，
  前台窗口句柄前后一致（未抢焦点），5 秒后重新隐藏（4 秒定时器）。
- 自动归档：`autoCategorize=true` 下载 `report.pdf` 后落在
  `Downloads\Documents\report.pdf`，任务 `destination` 与 `category` 同步更新。
- 日志：`logs\siphon.log` 记录启动与「自动归档：report.pdf → Documents」，
  UI/AppDomain/未观察任务异常均接入全局处理。

### 2026-12-05 第二轮实测（C5/C6/C10/C12/C15 + 协议扩展）

- 隔离数据目录 `SIPHON_DATA_DIR=%TEMP%\SiphonAutoTest\data`；单实例标识已包含数据目录
  哈希，测试实例不会与日常实例互相转交命令行。
- **C6 配额**：限速 200K、配额 1M 下载 5 MiB 文件，约 1 MiB 后 `/automation` 返回
  `quotaExhausted=true`、任务 `stopped`；关闭配额后自动恢复并完成到 5 MiB。
- **C5 空闲限速**：阈值 1 分钟、空闲限速 128K、常驻 1M；无输入时
  `idleActive=true / effectiveSpeedLimitBytes=131072`，注入一次鼠标输入后 3 秒内还原
  `1048576`。
- **C10 调度器**：每日窗口（当前时间前 2 分钟开始、12 秒后停止）进入窗口即启动队列，
  跨过后自动停止；一次性模式、启动模式与手动启停均通过 `/automation` 验证。
- **C12 Webhook**：`127.0.0.1:18080`、`localhost`、`192.168.1.5`、`169.254.1.1` 与
  `file:///` 全部被拒（`blocked=true`）；`https://httpbin.org/post` 返回 HTTP 200，
  证明公网投递与 HMAC 头路径可用（本机系统代理场景下已改为直连）。
- **C15 看门狗**：用 `SuspendThread` 暂停 UI 线程 36 秒，后台线程写出
  `logs/freeze-20261205-013251.txt`（含 `线程 48168 状态=Wait 等待原因=Suspended`、
  工作集/句柄/线程池/IPC 状态），恢复后日志出现「UI 心跳恢复，界面重新响应」。
- **D2 MCP**：`initialize / tools/list / tools/call` 实测；7 个工具全部返回真实数据，
  `siphon_add_download` 创建的任务可从 17801 `/tasks` 读到并成功删除。
- **D12 Click'n'Load**：PowerShell AES 生成 `data=`，`received=2, added=2`（重复链接去重），
  错误口令返回 HTTP 400；任务通过真实下载完成。
- **B3/B4**：本地 master/media HLS、AES-128 HLS 与 SegmentTemplate DASH 三种源均完成，
  输出 SHA-256 与预期拼接完全一致（6000 / 6000 / 1900 字节）。
- **B9**：临时安装真实 yt-dlp 2026.11.23 与 gallery-dl 1.32.21，通过包装脚本实测：
  yt-dlp 下载 1300 字节文本、gallery-dl 下载 4096 字节图片，状态均为 complete。
- **E2/E5**：截图验证 Classic 浅色 + 120% 与运行时切换 Emerald 深色 + 100%，
  配置写入 `config.json`，重启后保持。

### 2026-12-05 第三轮实测（D4/D5/D8/E3/E7）

- **扩展 locale**：51 个 `_locales/<locale>/messages.json` 全部生成，JSON 可解析、键集合
  完全一致；popup / 右键菜单 / 状态文案走 `chrome.i18n.getMessage`，缺失键回退英文。
- **扩展分发**：`BrowserExtensionInstaller` 生成的 Chromium 目录与 Firefox 目录均含 51 个
  locale；`SiphonExtension.xpi` 内含 Firefox manifest
  （`browser_specific_settings.gecko.id = siphon-connector@inkeju.com`、background scripts）
  与 51 份 locale 文件。扩展 manifest 带 `key`，「加载已解压的扩展」得到的 ID 固定为
  `miekohmodiedgbojhghdcjpoejfgjonl`，与网关 `allowed_origins` 一致。
- **全浏览器注册**：以测试扩展 ID 执行 `-Browser all` 后，9 个 HKCU 根键 9/9 命中；
  Chromium 系 manifest 含 `allowed_origins`，Gecko 系含 `allowed_extensions`；
  随后 `-Unregister` 清理，剩余键 0、manifest 0。
- **自定义主题导入**：`siphon theme-import` 分别导入 role map JSON、Base16 YAML 与 pywal
  colors.json，三种格式都返回归一化角色色板并写入 `custom-theme.json`（退出码 0）；
  不可识别文件返回退出码 3 并保留原主题文件不变。
- **构建**：`dotnet build windows/Siphon.sln -p:Platform=x64` 0 警告 0 错误。

### 2026-12-05 第四轮实测（D9 幂等与 SSE）

- 隔离数据目录 `SIPHON_DATA_DIR=%TEMP%\siphon-d9-test\data` 启动应用，`/ping` 返回
  `{"ok":true,"app":"Siphon","port":17801}`。
- 同一 `Idempotency-Key: idem-test-001` + 同一请求体连续 `POST /add`：两次均返回
  `id` `c746cf03-…`（同一任务），`/tasks` 只有 1 条；同键换请求体返回 HTTP 409
  与 `code:"idempotency_conflict"`。
- `GET /events` 建立 SSE 长连接：先收到 `event: ready`，随后 `POST /add` 触发任务变化时
  收到 `event: tasks` 帧，帧内 `tasks` 从 0 条变为 2 条且名称与新建任务一致。
- 测试结束后仅停止测试实例（PID 12740），其他正在运行的 Siphon 实例未受影响。

### 2026-12-05 第五轮实测（22 个「未实现」项清零）

新增约 15 个 Core 服务文件 + `FeatureRegistry`，统一经 `IFeatureService` 暴露为 60+ 个
`feature <服务名>` CLI 子命令与 `POST /features/<服务名>` REST 路由。本轮 40 项自动化
验证套件（本地 Range/WebDAV 服务器 + 夹具）连续两轮 **40/40 通过**：

- **自校验**：`ed2k-md4-selftest`（"abc" → a448017a…）、`s3-selftest`（SigV4 修复 URI
  编码后与 AWS/Python 交叉验证一致）均 `pass:true`。
- **协议**：`local-copy`（SHA-256 一致）、`data-decode`、`special-link`（thunder 解码）、
  `playlist-parse`（m3u8 标题/时长）、`ipfs-resolve`、`site-resolve`（direct 兜底）、
  `webdav-list`（PROPFIND 解析 207 多状态）通过。
- **归档**：`archive-list/test/extract/classify` 对 zip 夹具通过（zip slip 防护在实现内）。
- **分段与远端 ZIP**：`segment-download` 4 段并发 + 限速，SHA-256/MD5 校验一致；
  `remote-zip-list/extract` 经 Range 读取 EOCD 与 central directory 成功解出条目。
- **网络**：`pac-resolve`（node 引擎，PROXY/SOCKS5 两种决策）、`proxy-rules/route`（规则
  持久化）、`mirror-health/select`、`network-interfaces` 通过。
- **服务**：`browser-ua` 识别 Microsoft Edge 158（Blink）；`sign-status` 检出 signtool
  10.0.26100 与证书存储；`debrid-providers` 列出 5 家；`plugin-install` + `plugin-call`
  demo 插件安装并调用成功；`mdxp-call status` 返回 `mdxp/1`；`update-check` 对
  HTTPS 404 优雅报错（HTTP 源按安全策略拒绝）；`remote-start` 返回自签 HTTPS URL、
  SHA-256 指纹与 8 位配对码，`remote-stop` 正常停止。
- **i18n（E6）**：`locale-list` 枚举全部 TSV 语言，`locale-translate` 中/阿回退正确，
  `locale-set ar` 返回 `rtl:true`；主窗口导航、RootGrid FlowDirection 与选项外观页
  语言选择已接入。
- **构建**：0 警告 0 错误。测试用临时目录/服务器已清理。

### 2026-12-08 远端 0.6.2 对齐

远端 `5d65c42..bf5a83c` 共 22 个提交（0.5.1 / 0.6.0 / 0.6.2）已合并到本分支，Windows 侧同步实现：

- **可配置重试真正生效**：`DownloadManager.RunTaskAsync` 按 `AutoRetryMax` / `AutoRetryDelaySeconds` 重试，
  `RetryWaitSeconds` 作为退避下限；aria2 启动参数改为读取 `MaxTries` / `RetryWaitSeconds`。
- **按任务代理**：`add --proxy <值>`、`POST /add`、`POST /browser/add` 均接受 `proxy`；
  原生引擎为任务建独立 `HttpClient` 代理通道，`EngineRouter` 下的 aria2 走
  `all-proxy/http-proxy/https-proxy`（`direct`/`system`/`auto_detect` 表示绕过全局）。
  可用 `siphon feature task-proxy '{"proxy":"..."}' --local` 检视翻译结果。
- **启动更新检查 + Ed25519 验签**：启动时静默检查（6 小时节流，失败不弹窗）；更新源
  `version\nsha256\nurl` 的 Ed25519 签名用 BouncyCastle 校验，缺签名或验签失败直接拒绝。
  自测：`siphon feature update-verify-signature '{...}' --local`。
- **BT 做种面板**：任务进度窗口新增「做种」页，按 GID 写入 `seed-ratio` / `seed-time` /
  `max-upload-limit`，不会误改全局；CLI `torrent-seed <id> [--seed-ratio N] [--seed-minutes N] [--upload-limit BYTES]`。
- **视频交接**：`POST /video/info` 与 `POST /browser/video` 用 yt-dlp 解析视频页并返回 `why` 原因码；
  浏览器宿主将视频消息异步处理，慢解析不再阻塞其他消息；扩展按 `Content-Type` 分类并排除分片，
  失败提示拆成 `no-ytdlp` / `unnamed` / `not-running` / `unauthorized` 等具体原因。
- **文案**：界面与文档统一用「设置」，`siphon://settings` 入口保持可用；版本号统一提升到 0.6.2。

验证：`dotnet build windows/Siphon.sln -p:Platform=x64` 0 警告 0 错误；扩展三个 JS 通过 `node --check`；
Ed25519 签名向量真/篡改两例分别返回 `verified:true/false`；5 组代理值翻译符合预期。

### 2026-12-08 全量功能设计对齐（逐项对照 macOS 0.6.2 源码）

以 `FEATURE-INVENTORY.md` 的 96 项为基准，对照 macOS 源码逐项核对，把原「部分实现」中
代码已落地或本轮补齐的项目刷新为对齐状态，当前 **已对齐 95 / 部分实现 1 / 未实现 0**。

- **校验口径统一（B15）**：新增 `ChecksumVerifier`，支持 `crc32/md5/sha1/sha256/sha384/sha512`，
  spec 接受 `algorithm:hex` 与裸 hex，并归一化 `crc-32`/`sha-256` 等别名，与 macOS
  `ChecksumVerifier.normalize` 同口径。CRC32 为 IEEE 802.3，已用 Python zlib 向量核对
  （`README.md` → `4e5a3cbc`）。RFC 3230 `Digest` 响应头校验已接入原生下载主流程（异步多算法）。
  新增 `siphon feature checksum-verify '{"path":...,"spec":"crc32:..."}' --local`。
- **种子命令语义（D10）**：`torrent-recheck` 对齐 macOS aria2 后端——`changeOption(check-integrity=true)`
  + `unpause`；`torrent-rename` 对齐 macOS「aria2 不支持单文件重命名时返回 upstream_failure」
  语义（不再是 501）。CLI 帮助同步更新。
- **多段并发引擎（B2）**：`SegmentHttpEngine` 具备 Range 探测、work-stealing（取未开始段→
  抢占最慢段尾半段）、慢段抢占（超时/低于 64 KB/s 重新入队）、RandomAccess 随机写与完成校验。
  新增 Options「常规 → 多段并发下载」开关（`SegmentDownloadEnabled`，默认关闭）；开启后新建的
  HTTP(S) 任务走分段引擎，显式 `engine=segment`/`engine=native` 可强制。默认仍保留单流引擎以
  保证断点续传/限速/按任务代理/Digest 的完整能力。
- **队列子节点（A4/C3）**：分类树选中「队列」时展开各命名队列子节点（tag `queue:<名称>`），
  点击按队列过滤，计数实时刷新，与 macOS `MDMCategoryTreeView` 一致。
- **角色色板（E1）**：`CustomTheme` 的 role map 接受 macOS 22 个 `MDMRole` 原名
  （listbackground/selectionfocus/meterfill/surfaceraised…），导入 macOS 主题无需翻译。
- **续传 sidecar（F3）**：分段下载额外写出 macOS `Sidecar.path` 兼容的 `<目标>.siphon-meta`
  （version/total/etag/lastModified/resumeAttempts/parts/completed），两边工具可互读进度。
- **UA 版本**：所有引擎 User-Agent 统一为 `Siphon/0.6.2 (Windows)`。

验证：`dotnet build windows/Siphon.sln -p:Platform=x64` 0 警告 0 错误；`checksum-verify`
对 crc32 真/篡改两例分别返回 `ok:true/false`、crc-32 别名与 sha-256 裸 hex 均正确归一化、
非法 spec 明确报错；CRC32 与 Python zlib 交叉验证一致。

### 2026-12-08 远端 129cbb7 对齐（更新源默认 GitHub / 文件类型标签页 / 主题名 / 关于页）

远端新增两个 macOS 提交（`6690bde`、`129cbb7`），Windows 侧同步落地：

- **更新检查默认拉 GitHub Releases**：默认源改为 `GET /repos/{owner}/{repo}/releases/latest`
  （`XINKEJU/Siphon`，可用 `SIPHON_UPDATE_REPO` 覆盖）。版本取 `tag_name` 去 `v` 前缀，
  说明取 `body`，安装包取首个 `.exe`（优先名字含 siphon），SHA-256 取资产 `digest` 字段；
  `draft`/`prerelease` 跳过。REST 按 IP 限流 60 次/小时，`403`/`429` 或网络失败时回落
  `releases.atom`（无配额、无资产列表），只提示版本并打开发布页。
- **更新来源可选**：新增 `UpdateSource`（`github` / `feed` / `disabled`），配置写入
  `update-config.json` 的 `source`；已配置的自定义 feed 优先于默认源，显式 `source` 优先级最高。
  CLI 新增 `siphon feature update-source '{"source":"github"}' --local`（读取/设置来源与 feed URL），
  以及离线自测 `update-parse-release`（解析 release JSON 或 atom，核对 digest 前缀与 draft 跳过）。
- **安装路径分信任根**：GitHub 发布由资产 SHA-256 授权（不要求 Ed25519）；无摘要的版本不自动替换，
  只给发布页。自定义 feed 仍强制 Ed25519 验签。`UpdateCheckResult` 增 `PageUrl` / `Origin`。
- **文件类型页（新增第 14 页）**：接管规则从「只有配置项、没有界面」改为分组标签网格
  ——压缩包 / 文档与电子书 / 安装包与镜像 / 音视频 / 其他，点击切换、可加自定义类型、
  可全部接管；超长扩展名用自绘 `ChipFlowPanel` 流式换行，不被拆行。同页维护排除站点与最小体积，
  写入 `CaptureExtensions` / `ExcludedSites` / `CaptureMinSize`，扩展读 `/rules` 立即生效。
- **主题名中文化**：外观页主题显示为「中文名（原名）」，如「经典（Classic）」「Windows 7（Aero）」
  「水蓝（Aqua）」「翡翠（Emerald）」。
- **关于页**：新增作者区（XINKEJU · github.com/XINKEJU，可点击）、当前版本行、更新说明与
  「在 GitHub 查看这次发布」、更新来源选择器（仅自定义源显示 URL 输入）、启动自动检查开关；
  顺带修正过时的「未实现」列表（HLS/DASH/eD2K/yt-dlp 等早已落地）。
- **版本号**：三个 Windows 项目的程序集版本统一为 `0.6.2`，`UpdateChecker.CurrentVersion`
  不再回落到 `1.0.0.0`。

验证：`dotnet build windows/Siphon.sln -p:Platform=x64` 0 警告 0 错误；`update-source` 默认返回
`github` + 正确 release/atom 地址；`update-parse-release` 对 draft 拒绝、对 `SHA256:` 大写前缀
正确提取、对 atom 只给版本与页面；真实 `update-check` 命中 GitHub API（latest 0.6.0，origin github，
macOS 资产无 `.exe` 因此 `eligible:false` 且给出发布页）；`source=disabled` 时明确返回
「更新检查已关闭」；残留 feedUrl 在 `source=github` 下不再劫持检查。

### 2026-12-08 收尾实测（B2 稀疏预分配 / F6 产出 MSI / 版本统一）

这轮不是「再读一遍代码」，而是把两项一直标着「部分实现」的项真正跑起来，并顺带修掉实测暴露的问题：

- **B2 TrueSize 扩容**：新增 `Siphon.Core/SparseFile.cs`——`FSCTL_SET_SPARSE` 标记稀疏后
  `SetEndOfFile` 扩逻辑长度，语义对齐 macOS `F_PREALLOCATE`（先有完整长度，随机写不再反复扩展）。
  `SegmentAssembler` 与 eD2K 的块写入都改走 `SparseFile.Preallocate`；FAT32/exFAT/网络重定向等
  不支持稀疏的卷自动回退普通 `SetLength`，失败绝不中断下载。
  新增离线自测 `siphon feature sparse-preallocate '{"path":...,"length":...}' --local`。
- **F6 安装包**：用已装的 WiX 5.0.2 实跑 `windows/installer/build-installer.ps1`，产出
  `build/installer/output/Siphon-0.6.2-x64.msi`（74.8 MiB，per-user，zh-CN）。
  首次运行暴露真实缺陷：脚本是 UTF-8 **无 BOM**，Windows PowerShell 5.1 按 ANSI 解析，
  中文字符串被拆成非法 token 直接 `ParserError`——这正是此前「WiX 源已就绪但从未产出 MSI」的根因，
  已补 BOM 修复。另两个 `scripts/*.ps1` 为纯 ASCII，无需处理。
- **版本号收口**：`Siphon.Core` 与 `Siphon.BrowserHost` 的 csproj 之前没有 `<Version>`，
  程序集实际是 `1.0.0.0`，与「三个项目统一 0.6.2」的说法不符。已补齐，现在四个项目的
  文件版本均为 `0.6.2.0`。

验证：`dotnet build windows/Siphon.sln -p:Platform=x64` 0 警告 0 错误；
`sparse-preallocate` 对 256 MiB 返回 `sparse:true`，`fsutil sparse queryflag` 报「该文件被设为稀疏」，
`fsutil sparse queryrange` 无已分配区间（逻辑 268435456 字节、物理 0 簇）；
分段下载端到端用本地 Range 服务跑 4 段 8 MiB，`shaMatch:true`；
MSI 的 `wix-ir.json` 中 Package `Version`=0.6.2、`UpgradeCode` 仍为 `23359D51-…`（升级链不断）、
culture 2052，harvest 的 513 个文件版本均为 0.6.2.0。**MSI 尚未在本机做安装/升级/卸载回归**。

### 2026-12-08 全量收尾（B4 直播跟播 / E9 材质 / F10 权限）

- **B4 直播跟播**：`StreamingEngine.FollowLiveAsync` 对齐 macOS `startLivePoll` 的轮询录制模型——
  media playlist 没有 `#EXT-X-ENDLIST` 时判定为直播，先下当前窗口，再每 4 秒重读播放列表，
  按分片 URL 去重把新分片追加到文件尾，出现 ENDLIST 或任务取消时收尾；单次拉取失败只记日志不中断。
  实测：本地滚动直播源（初始 3 段、每 2 秒加 1 段、10 秒后补 ENDLIST）下共落 9 段、顺序正确。
- **B4 DRM 语义**：DASH 的 `ContentProtection` 现在会识别 Widevine / PlayReady / ClearKey / FairPlay
  再报错；HLS 的 `SAMPLE-AES` / `SAMPLE-AES-CTR` 也明确拒绝——此前这类分片会把密文直接写进产物，
  得到一个能播但花屏的坏文件，现在改为显式失败。macOS 同样没有 CDM 解密路径，两边行为一致。
- **E9 材质**：新增 `MaterialManager` 与 `config.json` 的 `material` 字段，设置页「外观」可切
  mica / acrylic / **glass** / solid，切换即时生效并同步到主窗口。glass = 亚克力背景 +
  自绘高光叠层（斜向白色渐变 + 顶部 1px 亮边），是 WinUI 3 上能做的最接近近似；
  Liquid Glass 的折射/透镜来自 macOS 系统合成器，Windows 无公开 API，这一点如实保留为差距。
- **F10 权限**：睡眠/关机前启用 `SeShutdownPrivilege`（默认禁用，不启用时部分机器直接
  `ERROR_PRIVILEGE_NOT_HELD`），失败原因按 Win32 错误码翻译进 `LastPowerError` 并显示在状态栏
  与托盘气泡；关机额外短暂等待以捕获「拒绝访问」这类立即失败。设置页显示当前是否提权。

验证：`dotnet build windows/Siphon.sln -p:Platform=x64` 0 警告 0 错误；直播跟播 9 段顺序正确；
真实 DoH（`https://1.1.1.1/dns-query` 解析 example.com）返回 A 记录；真实 Authenticode 签名
（本机 signtool + 自签证书）`signed:true`，随后 `sign-verify` 正确报 `verified:false`
（自签根不受信，符合预期）；UPnP 无网关时明确返回「未发现可用的 NAT 网关」而非静默成功。

### 2026-12-08 环境实测补充（DoT / 站点适配 / 更新链路）

这一轮把「代码就绪但没跑过」的项逐个拉到真实环境，又修掉三个真缺陷：

- **DoT 传 IP 必然失败**：`TargetHost = "1.1.1.1"` 会让 .NET 把 IP 字面量当 SNI 发出去，
  Cloudflare 等服务器直接断开，表现为 `Received an unexpected EOF`。改为 IP 场景不发 SNI，
  并用回调校验「证书链可信 + SAN 里确实有该 IP」。实测 `1.1.1.1` 与 `dns.alidns.com` 两种写法
  都能解析 example.com。
- **MediaFire 真实页面解析失败**：站点现在直接 302 到文件本体，原实现只按 HTML 找
  `downloadButton`，于是报「未找到下载链接」。`SiteFetch` 改为先看响应类型：非 HTML 就认定
  最终地址即直链，文件名取 `Content-Disposition`。实测拿到 `FWG Sample.pdf`（15083230 字节）
  的真实 `download####.mediafire.com` 地址；Rapidgator 同步同样处理。
- **更新链路检查通过、安装却报错**：`update-check` 用 `asset.publicKey ?? feed.publicKey ?? env`
  验签，而 `update-install` 只看资产级公钥，同一个 feed 会出现「检查通过、安装说缺少公钥」；
  更严重的是安装阶段还对同一个 `signature` 字段按 RSA 分离签名再验一遍——macOS 只用
  Ed25519 覆盖 `version\nsha256\nurl`。已按 macOS 口径统一：签名只在 `VerifyFeedSignature` 验一次，
  完整性由 SHA-256 + 字节数保证。

验证（本地 feed 端到端，`SIPHON_UPDATE_ALLOW_LOCAL=1`）：自建 Ed25519 密钥签名 feed →
`update-check` 返回 0.6.2 → 0.6.3、`eligible:true`；篡改 sha256 后正确拒绝（「Ed25519 签名校验失败」）；
`update-install --dryRun` 下载并核对 SHA-256 成功，只准备替换脚本、不动当前程序。

## 2026-12-08 实机验证（GUI 走查 + MSI 回归）

沙箱关闭后补做了之前无法完成的实测，并修掉 4 处只有真实运行才暴露的缺陷。

### GUI 走查（截图 + UI Automation）

- 主窗口与 14 个设置页逐页切换截图核对：结构、文案、标签流式换行（`ChipFlowPanel`）均正常。
- **设置窗口在高 DPI 下被折小**：`AppWindow.Resize(860, 640)` 在 125% 缩放下只得到
  660×492（正好乘了 96/125），右侧内容被裁切、导航只露 5 项。新增
  `Interop/WindowSizing.cs`，按 `XamlRoot.RasterizationScale` 用 `SetWindowPos` 精确设置；
  设置 / 任务进度 / 预览 / 下载面板四个窗口统一走该路径，设置页现为 900×700 DIP。
- 设置页 `ScrollViewer` 关闭横向滚动，内容按视口宽度换行，不再出现半截文字。
- **窗口材质实测**：同一窗口分别以 mica / glass / solid 启动并逐像素比对，mica 与 solid
  有 18.5% 像素差异（平均差 14.4/765），说明 `SystemBackdrop` 确实生效；观感差异细微是因为
  Mica BaseAlt 本身接近浅灰，不是没生效。

### 安装包回归（真实 msiexec）

- 干净安装 0.6.2：606 个文件、开始菜单快捷方式、ARP 条目正常，启动后界面完整。
- 同版本重装、`msiexec /famus` 修复：均保持 606 文件不丢失。
- 卸载：安装目录、ARP 条目、快捷方式全部清除，`%LOCALAPPDATA%\Siphon` 用户数据保留。
- **装完桌面没有图标、系统里也搜不到**：`DESKTOP_SHORTCUT` 默认值写成了 0，安装选项页的复选框
  默认不勾，用户不主动勾就永远没有桌面快捷方式；同时没登记 `App Paths`，开始菜单搜索和
  `Win+R` 都找不到主程序；ARP 条目 `InstallLocation` 为空，「打开文件位置」是灰的。
  已改：`DESKTOP_SHORTCUT` 默认 1、新增 `App Paths\Siphon.exe` 组件、`ARPINSTALLLOCATION`
  在 `CostFinalize` 后写入；顺带去掉多余的空白 `ALLUSERS` 属性（它会把卸载项推到 HKLM），
  并给 `MajorUpgrade` 加 `AllowSameVersionUpgrades="yes"`，避免同版本重打变成并排安装两份。
  实测：静默安装后桌面出现 `Siphon.lnk`（指向 `%LOCALAPPDATA%\Programs\Siphon\Siphon.exe`），
  `HKCU\...\App Paths\Siphon.exe` 就位，卸载项 `InstallLocation` 有值，且只有一条 Siphon 记录。
- **图标是白的**：`Siphon.Windows.csproj` 从来没有设 `<ApplicationIcon>`，apphost 里没有图标资源，
  桌面快捷方式、「设置 → 应用」、任务栏全是空白图标（`ARPPRODUCTICON` 也一起失效）。
  已从 macOS 的 `macos/Resources/AppIcon.iconset` 转出多尺寸 `Assets/AppIcon.ico`（16/32/64/128/256，
  ICO 内嵌 PNG 负载）并设为 `ApplicationIcon`；实测 `Siphon.exe` 由 279,040 字节增至 386,560 字节，
  内含 5 个 PNG 图标条目，MSI 体积 74.8 MB → 75.2 MB。
- **双击图标「打不开」**：关闭按钮只是把窗口收进托盘（`AppWindow.Hide()`），但第二个实例转交命令行时
  `OnForwardedArguments` 只处理参数、从不恢复窗口；更糟的是空命令行（普通双击）压根不会触发事件
  （`if (args is { Length: > 0 })` 把它过滤掉了），于是「已有一个隐藏实例 → 双击毫无反应」。
  已改：`SingleInstance` 空参数也回调、`App.OnForwardedArguments` 先 `window.BringToFront()`
  再处理参数、`MainWindow` 暴露 `BringToFront()`（内部走 `ShowFromTray`）。
  实测：`taskkill /PID`（不带 `/F`）让窗口收起到托盘后，再启动一次，窗口标题从 `SiphonTrayWindow`
  变回 `Siphon`、主窗口句柄恢复，进程仍是原来那一个。
- **工具栏三个一模一样的方框、部分按钮点了没反应**：`停止`/`全部停止`/`停止队列` 都用了 `E71A`，
  而这个码点在 Segoe Fluent Icons 里是**空心方框**（glyf 里只有内外两个轮廓），三个并排等于三个占位符。
  已改：`停止` → `E769`（暂停双竖条）、`全部停止` → `EE95`（实心方块）、`停止队列` 保留 `E71A`（空心），
  并给 11 个按钮全部补了 `ToolTipService.ToolTip`（写明动作与副作用，例如「停止队列：暂停队列调度，
  已在下载的任务不受影响」）。「点了没反应」是另一回事：按钮从来没有 `IsEnabled` 管理，
  无选中项时点继续/停止只往底部状态栏写一行 11px 灰字。新增 `UpdateCommandState()`，
  按选中项状态与任务集合置灰不可用的按钮（继续仅停止/出错可用、全部停止仅在有活动任务时可用、
  启动/停止队列按 `Config.QueueRunning` 互斥）。
- **安装版界面全是 `category.all` 这类资源键名**：`Localization` 靠从 exe 目录向上回溯找
  `macos/Resources/i18n`，装到 `%LOCALAPPDATA%\Programs` 后回溯不到，所有文案退化成键名。
  打包脚本新增第 4 步，把 `windows/Resources/i18n`（93 个文件）复制进安装目录的
  `Resources\i18n`，安装版与开发版文案一致。
- **默认语言写死英文**：未保存过语言时固定用 `en`，中文系统上出现「界面中文、分类英文」的割裂。
  改为跟随系统界面语言、解析不到再退回英文；顺带修掉 `Localization.Shared` 静态初始化早于
  `Aliases` 字段导致的 `TypeInitializationException`（改为 `Lazy`）。
- **0.5.0 → 0.6.2 升级会丢主程序**：0.5.0 那版程序集是 `1.0.0.0`（当时 csproj 缺 `<Version>`），
  高于 0.6.2 的 `0.6.2.0`，MSI 判定为降级并拒绝覆盖（日志：
  `Disallowing installation ... higher versioned keyfile exists`），随后 `RemoveExistingProducts`
  删掉旧文件，结果 `Siphon.exe` / `Siphon.dll` 等 5 个带版本资源的文件消失。
  已修版本号根因；`MajorUpgrade` 显式改为 `Schedule="afterInstallValidate"`，组件 GUID 按版本加盐。
  **从 0.5.0 升级仍需先卸载**——这是历史版本号错误的后果，0.6.x 之间升级不受影响。
- **设置窗口拖不动**：WinUI 3 新建窗口默认落在 `(0,0)`，而本机任务栏停靠在屏幕顶部
  （工作区 `top=42`）。125% 缩放下标题栏只有约 29px 高，整条落在任务栏下面——
  用 `WindowFromPoint` 在标题栏位置取到的是任务栏窗口（`Shell_TrayWnd`），按下鼠标命中的是任务栏，
  窗口自己虽然对 `WM_NCHITTEST` 仍返回 `HTCAPTION`，但永远收不到那次点击。
  已改：`WindowSizing` 除尺寸外还负责摆放——用 `MonitorFromWindow` + `GetMonitorInfo` 取工作区
  （已排除任务栏），居中到主窗口并把坐标夹进工作区，构造期一次、`Loaded` 后按真实缩放再校正一次
  （第二次只夹取不重新居中，避免把用户刚挪好的窗口弹回去）；设置 / 任务进度 / 预览三个子窗口
  都传入主窗口作为参照。实测：设置窗口由 `(0,0)` 变为居中 `(319,367)`，标题栏位置
  `WindowFromPoint` 命中窗口自身，模拟拖动后窗口位置由 `319,367` 变为 `218,406`。
- **顶部三行占掉 171px**：标题栏 48 DIP、独立菜单行 34 DIP、工具栏 46 DIP，三段各带边框与内边距，
  在 125% 缩放下合计约 171 物理像素，1280 高的屏上等于白白少看两行任务。
  已改：主菜单并入标题栏（`文件/编辑/查看/任务/帮助` 紧接品牌标识，右侧留白仍可拖动窗口），
  删掉独立菜单行；工具栏按钮 40×40 → 34×32、`CommandBar` 46 → 36、外框内边距 4 → 2。
  现在顶部只剩两行（标题栏 + 工具栏）约 110 物理像素，比原来少 61px。
  实测：菜单在标题栏内可正常展开（`文件` → 7 项含快捷键提示），标题栏空白处拖动窗口
  `(102,120) → (158,160)` 正常，搜索框与主题按钮、最小化/最大化/关闭三键互不重叠。
- **工具栏图标被切掉上下边**：把 `AppBarButton` 压到 34×32 时图标被裁——模板里 `ContentPresenter`
  的最小尺寸是 40×40，按钮比它矮就会裁内容。已恢复 40×40，改由 `CommandBar` 46 → 44、外框内边距 4 → 2
  来收高度，图标完整且行高仍比原来少 10px。
- **表头每列都挂了一个「筛选」输入框**：14 个 `TextBox` 占掉整整 30px，而顶部已经有全局搜索框
  （按文件名与来源匹配）。已整行删除，`_columnFilters` / `ColumnFilter_TextChanged` /
  `MatchesColumnFilters` / `ColumnText` 一并移除；排序仍走表头点击（`ColumnHeader_Tapped`）。
- **表头排序箭头是豆腐块**：`SortGlyph` 用的是图标码点 `E70D`/`E70E`，但 `TextBlock` 没有指定
  图标字体，用正文字体渲染就是一个空心方框。新增 `SiphonSortGlyphStyle`
  （`FontFamily="{ThemeResource SymbolThemeFontFamily}"`）套到 14 个 `SortGlyph` 上。

## 图标居中与搜索框

- **侧栏图标偏右**：折叠态（48 DIP）里图标的水平位置是「项左边缘 + 24 DIP」，不是「项内居中」。
  导航项原本带 `Margin="6,1"`，项左边缘右移 6 DIP，整列图标跟着右移 6 DIP，看起来贴着右边缘。
  已改为 `Margin="0,1"` + `Padding="0"`：项宽回到 48 DIP，图标中心落在 24 DIP，与窄栏中线重合
  （实测图标中心 38.5–40.5px，栏中线 40px）。展开态文字排版不变。
- **工具栏图标下沉**：`AppBarButton` 的默认模板给隐藏的 `Label` 预留了行高，图标在 40×40 里
  被压到下半部分（实测比按钮中心低 5.5px / 4.4 DIP）。`CommandBar` 也带来额外缩进。
  已整块换成 `StackPanel` + `Button` + 自绘 `SiphonIconButtonStyle`：模板里 `ContentPresenter`
  双居中，36×36 按钮、16px 图标、`Spacing="2"`，分组竖线改用 1×18 的 `Border`。
  实测 11 个图标相对按钮中心的垂直偏移为 0px。
  悬停/按下/禁用三态改由模板的 `VisualState` 驱动（悬停只叠一层 `Opacity` 控制的主题色，
  按下再压 0.75，禁用 0.35），不再依赖 `AppBarButton` 的隐式样式。
- **搜索框占位文字下半截被切**：`Height="30"` 小于 `AutoSuggestBox` 内层 `TextBox` 的
  最小高度 32，文字被顶到框底、下缘被裁（实测文字上留白 18px、下留白 2px）。
  已改为 `MinHeight="34"` 让控件自己按内容居中，现在上下留白各 13px。

## 左右面板折叠

两侧面板都能收起，状态写入 `config.json`（`navPaneOpen` / `detailPaneOpen`），重启后保持。

- **左侧分类栏**：`NavigationView` 打开内置汉堡按钮（`IsPaneToggleButtonVisible`），
  展开 232 DIP、折叠 48 DIP 只留图标。`PaneOpened` / `PaneClosed` 回写配置并同步菜单勾选。
- **右侧任务详情**：`DetailColumn` 展开 300 DIP，折叠 44 DIP 竖条——竖条顶部是展开按钮，
  下面是竖排的「任务详情」。折叠时列表自动变宽（`Grid` 星号列吸收剩余宽度）。
- **入口**：汉堡按钮、详情标题栏右侧的 `›`、详情竖条上的 `‹`、`查看` 菜单的两个勾选项、
  `Ctrl+B` / `Ctrl+Shift+B`。
- **快捷键为什么要焦点**：`KeyboardAccelerator` 走焦点链，焦点不在 XAML 树内（例如刚启动时
  焦点在窗口框架上）就不触发。已改为启动时 `TaskList.Focus(...)`，方向键可直接选任务，
  快捷键也不再需要先点一下窗口。

实测：汉堡按钮、`›`、`Ctrl+B`、`Ctrl+Shift+B` 四条路径都能开合，配置随之改写；
重启后按上次状态恢复；`查看` 菜单勾选与面板状态始终一致。

## 2026-12-09 借鉴同类开源项目的引擎算法（功能 / 算法层）

参考 `Desktop/Download Manager` 下的 aria2、gopeed、FluxDown、MisterDownloadManager、
HyperDM、AB Download Manager、Motrix、Persepolis。本轮**只搬引擎算法，不动界面**。

| 借鉴点 | 来源 | 落地 | 解决的真实问题 |
| --- | --- | --- | --- |
| 续传强校验（If-Range + 强 ETag / Last-Modified） | gopeed `internal/protocol/http/helper.go` 的 `extractIfRangeValidator` / `isStrongETag`、HyperDM `chunk_manager.py` 的 `matches_remote` | `ResumeValidator.cs`；`NativeHttpEngine` 续传前发 1 字节 `Range: 0-0` + `If-Range` 探测；`SegmentAssembler` 把 validator 纳入 `.siphon-parts` 指纹 | 旧实现只按 `.siphon-part` 长度发 Range：URL 不变但服务端换了文件（大小相同）时，会把新版本尾段拼到旧版本前缀上，**静默产出损坏文件**。现在 200/ETag 不一致一律丢弃 part 从头下 |
| 自适应分段数 + 4 KiB 对齐切分 | FluxDown `native/engine/src/segment_advisor.rs`、MDM `crates/engine/src/planner.rs`（IDM 动态二分规则） | `SegmentAdvisor.cs`；`SegmentHttpEngine` / `SegmentAssembler` 默认 `segments=0` 走自动；work-stealing 抢占中点按 4 KiB 对齐且不小于 `min_split` | 原来段数写死 4：1 MB 小文件也开 4 条连接（握手/慢启动亏），大文件在 16 核机器上又吃不满带宽。现按文件大小（每段 ≥1 MB）、逻辑核数（4× cores，上限 64）、主机历史 EWMA 吞吐算上限；带宽越低并行度越保守 |
| 指数退避重试 + EWMA 速度 / ETA | HyperDM `downloader.py`（`backoff_base * 2^(attempt-1)`、`0.75*speed + 0.25*inst`） | `RetryPolicy.cs` / `SpeedEstimator.cs`；两处引擎退避、`DownloadManager.Tick`、本地 API `etaSeconds` | 原来 `200*(attempt+1)` 线性退避会让所有分段同时重试；速度是 500 ms 窗口的瞬时值，显示跳数且没有剩余时间 |
| 自适应 URI 选择（探索 / 利用 + 超时倍增） | aria2 `src/AdaptiveURISelector.cc` | `AdaptiveUriSelector.cs`；`mirror-select mode=adaptive`、新增 `mirror-download` 服务、`MirrorHttpEngine` 上报观测 | 原来 `MirrorSelector` 纯打分贪心：没测过的镜像永远得不到机会、所有连接一窝蜂压到当时最快的节点。现至少先探测 3 个镜像，之后在最优速度 25% 容差集合内随机选，久未复测的按 `2^counter` 天重采样，全超时后 timeout 30→60 s 重试 |

**验证**（`.workbuddy/tmp/algocheck`，38 项断言全通过）：

- 纯算法：强/弱 ETag 判定、Last-Modified 需 `Date − LM ≥ 1s`、四种续传决策、
  分段数边界与带宽单调性、4 KiB 对齐、退避序列与 ±15% 抖动、EWMA = 125 B/s 时
  ETA = 8 s、aria2 三镜像探测 / 容差随机 / timeout 倍增 / 最低速阈值下调。
- 端到端（本地 Range+ETag 服务器，8 MB 文件，中途取消留 part）：
  - ETag 不变 → 第二次走 206 续传，文件 8 MB 全 `A` 完整（`ranges=2, mismatch=0`）。
  - 服务端把内容换成同大小的 `B` 并改 ETag → `If-Range` 探测返回 200，
    丢弃 part 全量重下，文件 8 MB 全 `B`（`mismatch=1, ranges=0`），**没有拼出混合体**。
- CLI 实测：`mirror-download` 首个镜像端口不通时自动切到第二个（`attempts=2`，8 MB 下载成功）；
  `segment-http-download` 自动分段从固定 4 段变为 8 段；`mirror-select mode=adaptive`
  返回 `exploratory=true` 与自适应后的 `lowestSpeedLimit`。
- 全解决方案构建 0 警告 0 错误。

## 2026-12-09 借鉴同类开源项目的前端交互设计（第二批）

延续上一轮的引擎算法借鉴，本轮把**已经落地的算法能力接到界面上**，并补齐同类产品里
验证过的交互范式。功能与算法仍是主线，界面只是把它们变得可见、可操作。

| 借鉴点 | 来源 | 落地 | 作用 |
| --- | --- | --- | --- |
| 分块 / 分段进度视图 | AB Download Manager 分块进度、aria2 分段状态展示 | 新增 `SegmentTelemetry`（Core 发布、UI 只读）：`SegmentHttpEngine` / `SegmentAssembler` 上报每段 `Start/End/Cursor`；详情面板按字节区间比例画分段格子，绿=完成、蓝=传输中、灰=等待，work-stealing 拆分后格子自动变多 | 把 `SegmentAdvisor` 的自适应段数、决策依据与 work-stealing 实时拆分直接呈现，而不是只有抽象百分比 |
| EWMA 平滑速率 / ETA 展示 | HyperDM 速率平滑；gopeed `speed_monitor_card.dart` 详情指标 | 列表「剩余时间」与详情「剩余时间 / 平滑速率」改用 `DownloadTask.EtaSeconds`（`SpeedEstimator` 0.75/0.25 EWMA）；详情底部显示引擎与段数 | 瞬时速度抖动时剩余时间不再来回跳 |
| 批量选择 + 行右键菜单 | gopeed `task_batch_selection_controller.dart`、AB Download Manager 多选、Motrix 上下文菜单 | `ListView` 改 `Extended`；选中 2 项以上浮出批量条（继续 / 停止 / 删除 / 全选 / 取消选择）；右键未选中行先切成唯一选中项，菜单含继续、停止、删除、复制地址、打开文件夹、全选 | 工具栏、批量条、右键菜单共用同一份选中集合，批量动作不会只作用于主选中项 |
| 拖放落点高亮 | Motrix `drop-zone.tsx` | 拖入链接或 `.torrent` / `.metalink` 时显示全窗口落点层并按内容给出不同文案；原有拖放添加逻辑保留 | 之前只有系统拖拽小图标，没有明确「松开落在哪里」 |
| 状态栏限速档位 | Motrix `speed-limited` / `speed-auto` 状态图标 | 状态栏新增可点击的「不限速 / 限速 N MB/s」，菜单给 512K / 2M / 5M / 10M / 自定义，直连 `DownloadManager.SetSpeedLimit` | 改一个限速值不必打开整个设置窗口 |
| 重启后的分段视图兜底 | — | 运行时快照不持久化；对已完成的 `segment-http` 任务用同一套 `SegmentAdvisor` 估算并明确标注「策略估算」 | 重启应用后详情面板不会突然少一块 |

**验证**：

- `.workbuddy/tmp/algocheck` 从 38 项扩到 **44 项断言全通过**（新增分段遥测 Start / Report /
  Complete / Clear、真实分段下载后满格、重启估算兜底）。
- 全解决方案 `dotnet build Siphon.sln -c Release -p:Platform=x64` 0 警告 0 错误。
- 安装版 UI Automation + 截图实测：批量条位于窗口底部（`y=1421`，不遮列标题）；选中 8 MB
  分段任务显示「8 段 · 自适应分段 · 已完成」与
  `分段依据：file=8388608 B, bySize=8, cores=32, ioCap=64 → 8`；限速菜单 6 个档位可枚举；
  拖放高亮层 `IsHitTestVisible=False`，不拦截原有操作。
- 修复打包脚本一处真实缺陷：`Siphon.pri` 原先取 `Get-ChildItem | Select -First 1`，
  可能命中普通 build 的旧资源，导致 **XAML 改了但安装包里仍是旧界面**；现按
  `LastWriteTime` 降序取最新的一份（与 win-x64 publish 产物配套）。

**MSI**：`build/installer/output/Siphon-0.6.2-x64.msi`，75.0 MB，
SHA256 `A1FA8041AE575D159943A1C9649DFCE3D2171414953C01DE5045C9945F8369F4`
（本轮补上「卸载时清理运行期注册」后重打；安装 / 同版本重装 / 卸载已实测，卸载后 12 项残留检查全清，
见 [REGRESSION.md](REGRESSION.md) 第 8 节）。

## 尚未实现（后续阶段）

**2026-12-11 审计口径更新**：完整清单与逐项状态见 [GAPS.md](GAPS.md)。差异在于判定标准
从「文件存在／能力已注册」收紧为「有真实消费点 + 有界面入口 + 有可观察效果」，因此 GAPS.md
在此前 96 项之外又列出了 16 项真实缺口，本轮已全部补齐（G01–G16 均为 DONE）。

剩余只有三类明确不做的项（WONTFIX，理由见 GAPS.md 第 6 节）：
DRM 解密（需 CDM）、Liquid Glass 折射（无等价 API）、
eD2k Kad DHT（需完整 Kademlia 实现，凭哈希寻源目前明确报错）。
MSIX 包装按需求不做，交付物是 MSI；安装 / 升级 / 卸载已在本机实测（见 REGRESSION.md）。

另有若干「代码已就绪、受本机外部条件限制未能端到端实测」的能力：
eD2K 真实服务器下载、UPnP 真实网关、Debrid 真实账号、OneDrive / Google Drive 真实页面。
这些在 GAPS.md 中都不是 TODO，缺的是外部条件而不是实现。

## 回归验证

GAPS.md 第 8 节已从「一次性手工记录」固化为可重复执行的两层：

- **`scripts/regression.ps1`** —— 15 个自动用例（R01–R15），直接打本地回环 API，
  断言 REST 返回值、进程日志与实际网络行为；用例自带环境快照与还原，跑完不留痕迹。
- **`REGRESSION.md`** —— 跑法、每项断言与依赖、只能人工验的 M01–M07、失败排查，
  以及第 7 节记录「写脚本时被反证出来的真实缺陷」（DNS 负缓存绕过回退开关、
  预览服务未观察任务异常、连接池复用让 DNS 断言失效等）。

```powershell
& "$env:LOCALAPPDATA\Programs\Siphon\Siphon.exe"
powershell -ExecutionPolicy Bypass -File windows\scripts\regression.ps1
```
### 2026-12-28 Dark 标题栏 / 打开文件 / MDM 差距补齐实测

- `dotnet build windows/Siphon.sln -p:Platform=x64 -c Debug`：0 警告 0 错误。
- Dark 主题下标题栏最小化/最大化/关闭按钮为白色可见（`ApplyTitleBarColors`），随主题切换即时刷新。
- `SiphonPaths.NormalizePath` 统一归一化 config/tasks 里的混用分隔符路径；打开文件与「所在文件夹」全部走 `Interop.ShellLauncher`（reveal 失败回退打开所在目录）。
- 设置页 16 → 19 页：网盘解锁（Debrid Key 管理 + 磁力自动解锁）、归档（自动解压/密码/7z + 校验/解压/修复）、站点登录（HTTP Basic 预认证）。
- CLI `feature` 共 77 项；实测 `site-logins` set/list/remove PASS、`html-links` 对 GitHub releases 页解析 446 条链接 PASS。
- Link Grabber 新增网页 URL 抓取；任务进度窗口新增「文件」页（BT 文件勾选下载）；托盘完成通知列出任务名。
- 明细见 `GAPS.md` 第 9 节。
