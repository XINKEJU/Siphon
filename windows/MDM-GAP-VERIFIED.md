# Windows 版 × MDM 0.6.1 能力矩阵（源码核对版）

> 建立日期：2026-12-28 · 基准：MDM `main@d891c22`（v0.6.1，2026-12-26）× Siphon Windows 0.6.4（工作区，含未提交改动）
> 本文是对 [MDM-GAP.md](../MDM-GAP.md)（按 MDM 0.5.2 建立）的重建，**不修改原文件**；两文冲突处以本文的证据行为准，冲突清单见 §5。
> 路径约定：MDM 列相对 `misterdownloadmanager-main/`；Windows 列相对 `windows/`，`../macos/…`、`../shared/…` 为仓库根下路径。
> **状态**：`实现` 代码路径存在且可从主下载流程或界面到达 · `部分` 实质窄于 MDM · `缺失` 无实现 · `不做` 有明确决策
> **验证档位**（针对 Windows 当前实现，从严判定）：`自动测试` 有 `[Fact]` 或 `regression.ps1` 用例覆盖（写出用例名）· `人工验证` 有带日期的实际观察记录（写出章节）· `未测` 只有代码 · `—` 缺失/不做不适用
> 标 `※` 的行是汇总时对子代理初判做过调整的，理由见 §6。

---

## 0. 结论

| 口径 | 实现 | 部分 | 缺失 | 不做 | 合计 |
|---|---|---|---|---|---|
| 全部 | **150** | **40** | **0** | 8 | **198** |
| 旧矩阵 167 行 | 127 | 29 | 0 | 11 | 167 |
| 0.6.x 新增 38 行 | 25 | 13 | **0** | 0 | 38 |

> **2026-12-29 更新**：第 2 轮回填（A16/A17/C6/D13/E21/E22/E23/E24/E25/G12/H9/H15/H17/H18/H19/K11/K19/L11/M13/O11/O12/P3/P5，另第 1 轮 A14/A18/D14/F12/G9/G10/L12/L13）后**缺失清零**。上表合计按矩阵实测 198 个能力行修正——原「205」把 §6 的 7 行调整注记误计入行数。

| 验证档位（190 行有代码的行） | 行数 | 占比 |
|---|---|---|
| 自动测试 | **32** | 17% |
| 人工验证 | **75** | 39% |
| 未测 | **83** | 44% |

1. **旧 167 行里真正缺失的只有 5 项**：H9 公共 tracker 注入、H15 监视文件夹、K11 表单重放、P3 基准、P5 崩溃报告页。产品功能面的覆盖是实的——但 K11 在旧矩阵里标的是"已实现"。
2. **0.6.x 新增的 38 行里 26 项缺失（68%）**，旧矩阵完全没跟踪：刷新下载地址、站点规则、站点自有证书、Move/Rename、设置导入导出、种子文件搜索、Send-to-device、MCP `download_video` 等。
3. **自动测试只覆盖 21 行**，且几乎全是 REST 契约、队列数学、校验和、代理/DNS 路由；**BT（20 行）、Debrid（3 行）、浏览器接管（K 组 16 行有代码）、分段引擎的抢占分支，没有任何自动测试**。
4. **回归脚本已过期**：`regression.ps1`（最后修改 12-14）的 R01 断言设置页 = 16 项，`OptionsWindow.xaml` 现为 21 项。本文所有 `R0x` 引用表示"存在断言"，**不表示"最近通过"**；"PASS 15/15"记录是 12-11 的。
5. **两处文档虚标会影响实际使用**：K11 表单重放（Windows 代码不存在）、K17 交接字段（`/browser/add` 丢弃 `post/postType/size/mime/finalUrl`）。
6. **版本号不齐**：`Siphon.Windows.csproj` = 0.6.4，`Siphon.Core` / `Siphon.Cli` / `Siphon.BrowserHost` 三个 csproj 仍是 0.6.2；CLI `--version` 为硬编码字符串。

---

## 1. 基本面（HEAD 对 HEAD）

| | MDM | Siphon Windows |
|---|---|---|
| 版本 | 0.6.1（`Cargo.toml` 单源） | 0.6.4 主程序；其余三项目程序集 0.6.2 |
| 许可 | GPL-3.0-or-later | MIT（捆绑 aria2c 1.37.0，GPLv2） |
| 技术栈 | Rust 2024 + egui/eframe 自绘，单二进制 | C#/.NET 8 + WinUI 3，自包含（MSI 61 MB） |
| 规模 | 490 个 `.rs` / 498,021 行 / 20 crate | 176 个 `.cs` / 64,051 行 |
| 测试 | 约 3,970 个测试函数；12 crate 有集成测试；10 个 fuzz target（ClusterFuzz） | 196 个 `[Fact]`，自写 runner，不在 `.sln` 内；无 UI / 引擎端到端 |
| CI | 27 条工作流（CodeQL、OpenSSF Scorecard、ClusterFuzz、Docker） | 1 条（`windows.yml`，2026-12-28 新增） |
| 安装器 | Inno Setup：x64 / ARM64 / x86 / Win7，setup.exe + portable.zip + plain zip；SignPath | WiX MSI（只有 x64 产物）+ 便携 zip；signtool 链路通，无正式证书 |
| 文档 | `docs/` 94 篇 + 官网 53 页 | 内置 10 篇 |
| 语言 | 87（Weblate） | 92（manifest：81 机器翻译 / 11 人工审校） |
| 浏览器扩展 | Chromium / Firefox / Safari 三 manifest，52 locale | 共用 macOS 扩展：Chromium / Firefox，51 locale |
| Options | 12 页 | 21 页 |
| MCP | 8 工具（含 `download_video`），stdio | 7 工具，HTTP JSON-RPC（17802） |
| CLI | 27 个子命令 | 30 个子命令 |
| 下载内核 | 自研 `engine`（HTTP/FTP/规划/修复/TLS 指纹）+ librqbit fork | HTTP 分段自研；BT = aria2c 外挂；FTP = 系统 curl.exe；TLS 指纹 = yt-dlp 桥接 |

---

## 2. 矩阵

### A. 主窗口与列表（18）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| A1 | 工具栏 11 项 | `crates/app/src/toolbar.rs:21-35` | 实现 | `src/Siphon.Windows/MainWindow.xaml:344-360` | 人工验证（README 实机走查 2026-12-08：置灰/图标） | — |
| A2 | 列表列数 | `crates/app/src/list.rs:57-91`（**COLS=18**） | 部分 | `src/Siphon.Windows/Models/ColumnLayout.cs:15`（ColumnCount=14） | 人工验证（README 验证记录：排序/拖宽/持久化） | MDM 18 列；缺下载用时/平均速度/序号/种子数 |
| A3 | 列过滤 / Columns 窗口 | `crates/app/src/list.rs:207-264`；`app.rs:15403` | 实现 | `ColumnLayout.cs:29-30,214-233`；`MainWindow.List.cs:460-483`；`MainWindow.Dialogs.cs:713` | 未测 ※ | 旧版内联过滤框 12-08 实测后被移除；现版 flyout 为 12-28 新增 |
| A4 | Find 窗口 | `crates/app/src/find.rs:1-3` | 实现 | `MainWindow.xaml:53-56`；`MainWindow.Dialogs.cs:241-267`（FindNext） | 人工验证（README 2026-12-05：查找匹配 1 个） | Find Next（F3）为新增，未单独观察 |
| A5 | 预览窗格 Alt+P | `crates/app/src/preview.rs:1-7` | 实现 | `MainWindow.Preview.cs:15-25`；`PreviewWindow.xaml.cs` | 未测 ※ | Quick Look 独立窗 12-05 实测；Alt+P 窗格为 12-28 新增 |
| A6 | 拖放 / 批量 / 剪贴板批量 | `crates/app/src/droptarget.rs:1-6`；`batch.rs:1-3`；`clipbatch.rs:1-4` | 实现 | `MainWindow.Adding.cs:328-362`（拖放）、`:210`（BatchSequence）、`:433-465` | 人工验证（README 2026-12-05：剪贴板切分） | 序列生成器无记录 |
| A7 | Recent 视图 | `crates/app/src/recent.rs:1-5` | 实现 | `MainWindow.Dialogs.cs:274` | 未测 | — |
| A8 | 完成分组摘要 | `crates/app/src/finish.rs:2,132-153` | 实现 | `MainWindow.Detail.cs:63`；`Interop/TrayIcon.cs:386` | 人工验证（README 气泡实测；GAPS §9） | — |
| A9 | 菜单结构 | `crates/app/src/chrome.rs:315-440` | 实现 | `MainWindow.xaml:82-253`（五菜单并入标题栏） | 人工验证（README 2026-12-05 UIAutomation 5 菜单） | — |
| A10 | 快捷键表 | `docs/keyboard-shortcuts.md` | 实现 | `Interop/GlobalHotkey.cs:7,50`；`MainWindow.Dialogs.cs:901-907` | 人工验证（README 2026-12-05） | — |
| A11 | 工具栏无"更多" | `crates/app/src/toolbar.rs:21-35` | 实现 | `MainWindow.xaml:344` | 人工验证（README 实机走查） | — |
| A12 | 顶部筛选 | `crates/app/src/list.rs:207-264` | 实现 | `MainWindow.List.cs:600-660` | 未测 | — |
| A13 | 窗口行为 | `crates/app/src/dialogs.rs:267,50` | 实现 | `Interop/WindowSizing.cs`；`MiniWindow.xaml.cs` | 人工验证（README 高 DPI/拖动/浮窗） | — |
| A14 | 「下载用时」列 | `crates/app/src/list.rs:84,150-152` | 实现 | `ColumnLayout.cs:15`（18 列含下载用时/平均速度/序号）；`TaskRow.cs`（ElapsedText/ElapsedSeconds）；`MainWindow.List.cs` ApplyFilter 回写 | 未测 ※ | 0.6.x 新增；2026-12-29 实装，单次运行口径（LastAttemptAt→CompletedAt） |
| A15 | 「保存到」列 | `crates/app/src/list.rs:82,147-149` | 实现 | `MainWindow.xaml:463,633`；`MainWindow.List.cs:282` | 未测 ※ | 列机制实测过，该列内容未点名 |
| A16 | 移动/重命名 Ctrl+M | `crates/app/src/app.rs:732,990,1184,1646,2107` | 实现 | `DownloadManager.Tasks.cs:460,549`（MoveTask/RenameTask）；`MainWindow.Ops.cs:161,211`；`MainWindow.xaml` 菜单 Ctrl+M | 未测 | 0.6.x 新增；拒绝 Downloading/Queued，UniquePath 防碰撞，侧车文件随迁 |
| A17 | 丢失置灰 + 删除丢失 | `crates/app/src/list.rs:43-44,608-609,1215-1217,1329` | 实现 | `TaskRow.cs:125,142,198`（IsMissing→RowOpacity 0.45）；`MainWindow.Ops.cs:258`（RemoveMissing）；`MainWindow.xaml` 菜单 | 未测 | 0.6.x 新增；Complete 且文件不存在才判丢失 |
| A18 | 播放/演示时弹窗等待 | `crates/app/src/hold.rs:1-13` | 实现 | `Interop/UserNotificationState.cs:21`（SHQueryUserNotificationState）；`PopupHold.cs:24`（ShouldHoldPopups）；`MainWindow.List.cs:153` | 未测 | 0.6.x 新增；小窗排队，状态解除后弹 |

### B. 进度窗口（7）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| B1 | 每任务独立窗口 | `crates/app/src/progress.rs:772` | 实现 | `MainWindow.xaml.cs:81`（`_progressWindows`） | 未测 ※ | 单窗 12-05 实测；多实例 12-28 新增未观察 |
| B2 | 三 tab | `crates/app/src/progress.rs:207-209` | 实现（超出） | `TaskProgressWindow.xaml.cs:55-58`；`.xaml:57-252`（9 tab） | 人工验证（README 2026-12-05 三 tab） | — |
| B3 | 连接表 geo/RTT | `crates/app/src/progress.rs:1204-1208`；`crates/geo/src/lib.rs:184` | 实现 | `TaskProgressWindow.xaml.cs:319-322`；`PeerGeo.cs:269,334,388-395` | 人工验证（GAPS §12.1 PASS 表） | geo 走 ip-api.com HTTP 明文 |
| B4 | 事件流 | `crates/engine/src/download.rs:1477-1488` | 实现 | `TaskEventLog.cs:13-37`；`TaskProgressWindow.xaml:244` | 未测 | — |
| B5 | Stop and keep | `crates/engine/src/download.rs:2437-2449` | 不做 | GAPS.md:234 | — | HLS 直播另有 StreamingEngine |
| B6 | 隐藏 tab / 重显 | `crates/app/src/progress.rs:417-418,216-225` | 实现 | `TaskProgressWindow.xaml.cs:583-601` | 未测 | — |
| B7 | Torrent 五 tab | `crates/app/src/progress.rs:241-250` | 实现 | `TaskProgressWindow.xaml:135,187,231`；`.xaml.cs:311-360` | 未测 | 需真实 BT 数据源，无观察记录 |

### C. 分类与文件类型（6）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| C1 | 用户自定义分类 | `crates/app/src/categories.rs:1-3,531` | 实现 | `OptionsWindow.Tasks.cs:230-343`（删除迁移 `:308-314`） | 未测 | — |
| C2 | 每分类独立文件夹 | `crates/app/src/options.rs:426-428,524` | 实现 | `OptionsWindow.Tasks.cs:277,311`；`DownloadManager.Tasks.cs:45,653` | 人工验证（README 2026-12-05 自动归档） | — |
| C3 | 类型映射可编辑 | `crates/app/src/options.rs:821`；`categories.rs:107` | 实现 | `OptionsWindow.Tasks.cs:258,343` | 未测 | — |
| C4 | 分类计数 | `crates/app/src/app.rs:18136-18145` | 实现 | `MainWindow.List.cs:600-638` | 未测 | — |
| C5 | Torrents 独立分类 | `crates/app/src/model.rs:320-327` | 实现 | `MainWindow.xaml:324`；`MainWindow.List.cs:606` | 未测 | — |
| C6 | 分类可限定站点 | `crates/app/src/categories.rs:181` | 实现 | `DownloadTask.cs`（CustomCategorySites）；`OptionsWindow.Tasks.cs:284,335,365`（站点编辑列）；`MainWindow.List.cs:561,610`（MatchesSites 过滤） | 未测 | 0.6.x 新增；域名后缀匹配，随分类删除同步清理 |

### D. Options（14）

MDM 12 页（`crates/app/src/options.rs:8215-8250`）：General / File types / Save to / Downloads / Connection / Remote / Proxy-Socks / Sites Logins / Accounts / Sounds / Regional / Archives。Siphon Windows 21 页（`OptionsWindow.xaml:40-100`），页结构与 MDM 不一一对应。

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| D1 | General | `crates/app/src/options.rs:1497`；`hotkey.rs:1-3` | 部分 | `OptionsWindow.Look.cs:657-674`；`MainWindow.Tray.cs:123-127` | 人工验证（README 2026-12-05 托盘/热键） | 无托盘点击行为配置 |
| D2 | File types | `crates/app/src/options.rs:2094` | 实现 | `DownloadManager.Settings.cs:237-262` | 自动测试（CaptureTypesAndAutomationTests.Normalize_TrimsDotsAndUppercases，仅纯逻辑；另 README 2026-12-08） | — |
| D3 | Save to | `crates/app/src/options.rs:2222` | 实现 | `OptionsWindow.Tasks.cs:16-100,274`；`DiskGuard.cs:27-36` | 人工验证（README 2026-12-05） | — |
| D4 | Downloads | `crates/app/src/options.rs:2504,3066` | 实现 | `OptionsWindow.Tasks.cs:617-640`；`DownloadManager.Settings.cs:346-352`；`RetryPolicy.cs:8` | 自动测试（SchedulingMathTests.RetryPolicy_*，仅纯逻辑） | — |
| D5 | Connection | `crates/app/src/options.rs:2748,2904` | 部分 | `OptionsWindow.Net.cs:69-113` | 人工验证（README C6 配额；GAPS §12.2） | 无站点规则/服务器例外/超时项 |
| D6 | Proxy / DNS / 适配器 | `crates/app/src/options.rs:3072,229,457` | 实现 | `DnsResolver.cs:36-50`；`PacResolver.cs`；`OutboundBinding.cs:31-39` | 自动测试（R04/R05/R08；PacMiniRuntimeTests） | — |
| D7 | Sites Logins | `crates/app/src/options.rs:3727-3742` | 实现 | `SiteLogins.cs:15,237` | 人工验证（GAPS §9 set/list/remove PASS） | — |
| D8 | Accounts（debrid） | `crates/debrid/src/lib.rs:11-12`（5 家） | 实现（6 家） | `DebridService.cs:31-36,148,177` | 人工验证（README 第五轮 debrid-providers） | 逐家 testAccount 链路无记录 |
| D9 | Sounds | `crates/app/src/options.rs:4677`；`settings.rs:600` | 实现 | `Services/EventSoundPlayer.cs:9-20`；`config.EventSoundsDisabled` | 未测 | — |
| D10 | Regional | `crates/app/src/options.rs:4474` | 实现 | `Localization.cs:36-102`；`L10n.cs` | 人工验证（README 第五轮 locale-set ar） | 界面缩放见 N5 |
| D11 | Archives | `crates/app/src/options.rs:4080,4219-4231` | 实现 | `ArchiveSupport.cs:117-216`；`OptionsWindow.Net.cs:785` | 人工验证（README 第五轮 archive-*） | 7z/rar 走外挂 |
| D12 | Remote | `crates/app/src/options.rs:4939-4944` | 实现 | `RemoteControl.cs:13-46` | 自动测试（R09：TLS/401/配对） | — |
| D13 | 设置导出/导入 | `crates/app/src/options.rs:190`；`settingsio.rs:525-529` | 实现 | `OptionsWindow.Platform.cs:303-366`（FileSavePicker/FileOpenPicker + JSON 全量导出 / 反射回填导入） | 未测 | 0.6.x 新增；导入后引擎/代理等需重启完全生效（界面已提示） |
| D14 | 进度窗启动最小化 | `crates/app/src/settings.rs:473`；`progress.rs:469` | 实现 | `config`（DownloadTask.cs OpenProgressWindowOnStart/ProgressWindowStartMinimized）；`OptionsWindow.Tasks.cs:75,80`；`MainWindow.Dialogs.cs:879,884` | 未测 | 0.6.x 新增 |

### E. 下载核心（25）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| E1 | HTTP/HTTPS | `crates/engine/src/download.rs:1-4`；默认 8 连接 `settings.rs:939` | 实现 | `SegmentHttpEngine.cs:34`；`DownloadTask.cs:502,587` | 人工验证（README 20MB 哈希一致；GAPS §12.2） | — |
| E2 | FTP/FTPS | `crates/engine/src/ftp.rs:1-2`（原生，REST+RETR 分段） | 部分 ※ | `SystemCurlEngine.cs:24-27`；`IDownloadEngine.cs:89` | 未测（GAPS §12.2「真机 FTP 未复测」） | 委托系统 curl.exe，无分段 |
| E3 | 探测 + 单连接起步 | `download.rs:3-4`；`planner.rs:28-34` | 实现 | `SegmentHttpEngine.cs:63-90,591-598` | 人工验证（GAPS §12.2） | 0-0 探测，非首连接流式 |
| E4 | 动态分段 | `planner.rs:1-11,434` | 实现 | `SegmentAdvisor.cs:36-85`；`SegmentHttpEngine.cs:418-433` | 人工验证（GAPS §12.2 4/8/64 段） | 抢占分支无专项测试 |
| E5 | 稀疏 part | `crates/engine/src/sparse.rs:22,28-94` | 实现 | `SparseFile.cs:16,38-78`；`SegmentHttpEngine.cs:319,680` | 人工验证（GAPS §12.2 fsutil） | — |
| E6 | 续传安全 | `crates/engine/src/state.rs:19,118-165`；`repair.rs:17-24` | 部分 | `ResumeValidator.cs:64,132,160-186`；`SidecarContract.cs:13`；`NativeHttpEngine.cs:54,128` | 未测 | 有 If-Range + 侧车；无重叠区重验；"改文件后拒绝续传"未测 |
| E7 | 校验算法 | `crates/engine/src/verify.rs:22-36,54` | 实现 | `IntegritySupport.cs:89-96,179-209`；`NativeHttpEngine.cs:237` | 自动测试（IntegrityTests.Compute_Crc32/Sha256/Md5_KnownVector、TryVerifyWantDigest_*） | — |
| E8 | 限速 | `crates/engine/src/limiter.rs:15-17` | 实现 | `DownloadManager.Settings.cs:29-43`；`Automation.cs:57` | 人工验证（README 8MB@1MB/s） | — |
| E9 | 每主机学习上限 | `crates/engine/src/hosts.rs:21-23,67` | 部分 | `MirrorSupport.cs:178-208,143`；`SegmentHttpEngine.cs:193-197` | 未测 | 失败冷却降并发，非学习允许数 |
| E10 | 慢连接丢弃 | `planner.rs:5-7,349,578` | 实现 | `SegmentHttpEngine.cs:36-39,418-433` | 未测 | — |
| E11 | 连接数上限 | `settings.rs:1747-1750`；`download.rs:112` | 实现 | `SegmentHttpEngine.cs:34`；`DownloadTask.cs:587` | 人工验证（GAPS §12.2 64 并发） | 直接 1–128，无解锁分档 |
| E12 | 代理/PAC | `crates/engine/src/pac.rs:17-18,181,197`（QuickJS） | 实现 | `PacResolver.cs:19-26`；`PacMiniRuntime.cs:829-832`；`GlobalProxy.cs:206,222` | 自动测试（PacMiniRuntimeTests，仅纯逻辑） | isInNet/isResolvable 无单测 |
| E13 | DNS | `crates/engine/src/dns.rs:95-125,5-7`（竞速） | 实现 | `DnsResolver.cs:36-43`；`OutboundBinding.cs:230-258` | 自动测试（R08） | 无并行竞速 |
| E14 | 适配器绑定 kill-switch | `crates/engine/src/net.rs:1-6,31-36` | 部分 | `OutboundBinding.cs:31,226-264,331` | 未测 | 绑源地址；无"适配器消失即失败" |
| E15 | 根证书 | `crates/engine/src/tls.rs:1-4`（系统 + Mozilla） | 不做 ※ | 决策 `MDM-ALIGNMENT-PLAN.md:67` | — | 系统根 |
| E16 | 默认浏览器 UA | `crates/engine/src/agent.rs:258,321-328` | 实现 | `BrowserUserAgent.cs:26-60`；`DownloadManager.Tasks.cs:502-515` | 未测 | — |
| E17 | 浏览器式 TLS 重试 | `crates/engine/src/browserlike.rs:1-6`（BoringSSL） | 部分 ※ | `TlsFingerprint.cs:15-28,67-90`；`ExternalToolEngine.cs:122-125` | 未测（GAPS §12「待复测」） | 仅 yt-dlp 桥接；直链引擎不伪装 |
| E18 | 站点适配 | `crates/engine/src/sites/mod.rs:6-14`（9 家） | 实现 | `SiteAdapters.cs:176-580`；`DownloadManager.Run.cs:111` | 自动测试（R10 负向；另 GAPS §11 archive.org） | 缺 itch/samefile/wetransfer；多 Dropbox/OneDrive |
| E19 | thunder/flashget/qqdl | `crates/app/src/clipbatch.rs:190-204` | 实现 | `SpecialLinkResolver.cs:16,46-50`；`DownloadManager.Tasks.cs:15` | 自动测试（DownloadManagerStateTests.Add_ThunderLinkUnwrapsRealUrlAndName） | 0.6.x 新增行；测试仅覆盖 thunder |
| E20 | 一下载多镜像 | `crates/engine/src/mirrors.rs:1-11`（并行取段） | 部分 | `DownloadTask.cs:189`；`MirrorFailover.cs:42-100` | 自动测试（R07，仅 aria2 路径） | 0.6.x 新增行；逐个故障转移，非并行多源 |
| E21 | 刷新下载地址 | `download.rs:3154,574` | 实现 | `DownloadManager.Tasks.cs:679`（RefreshDownloadAddressAsync：站点适配器→页面直链匹配，stopped/error 自动恢复）；`MainWindow.Ops.cs:125`（菜单） | 未测 | 0.6.x 新增 |
| E22 | 站点自有证书 | `crates/engine/src/tls.rs:416-465` | 实现 | `SiteTrust.cs:18,30,47`（指纹快照/匹配）；`NativeHttpEngine.cs:381` 起（BuildClient：命中站点用 HttpClientHandler + ServerCertificateCustomValidationCallback 放行） | 自动测试（MdmGapBatch2Tests.SiteTrust_EmptyThumbprint_TrustsAnyCertForHost） | 0.6.x 新增；空指纹=信任该站任意证书；命中时降级为无自定义 DNS/出站绑定 |
| E23 | 站点规则 | `crates/ipc/src/siterules.rs:28-48` | 实现 | `SiteRules.cs:46,50`（Match/Apply）；`DownloadManager.Tasks.cs:90`（添加时套用）；`OptionsWindow.Proxy.cs` 站点规则卡 | 自动测试（MdmGapBatch2Tests.SiteRule_SuffixMatch_AndApply / SiteRuleSet_MatchReturnsFirstHit） | 0.6.x 新增；UA/头/代理只补空缺，任务自有值优先 |
| E24 | `.ef2` 文件名 | `crates/engine/src/naming.rs:113-124` | 实现 | `Ef2List.cs`（filename 行清洗/路径剥离）；`MainWindow.Adding.cs:315,319,471`（拖放 .ef2/.txt/.htm 导入） | 自动测试（MdmGapBatch2Tests.Ef2List_Filename_SanitizesFolderParts） | 0.6.x 新增；解析器上轮已有，本批接上拖放入口 |
| E25 | itch / Tumblr / TikTok / Facebook 短链 | `crates/engine/src/sites/itch.rs`；`crates/ipc/src/pages.rs:44-48,221-222` | 部分 | `VideoPageDetector.cs`（30+ 站点页面识别，含 TikTok t/ 与 vm./vt.、fb share/r、.tumblr.com）；`DownloadManager.Tasks.cs:94`（命中→yt-dlp 路由） | 自动测试（MdmGapBatch2Tests.VideoPageDetector_* 三组） | 0.6.x 新增；页面识别已做；itch 的 mdm-upload 签名直链刷新协议依赖 MDM 扩展协同，未移植 |

### F. Link grabber / 远程 ZIP / 归档（13）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| F1 | 页面链接抓取 | `crates/engine/src/html.rs:182,263` | 实现 | `HtmlLinkExtractor.cs:39`；`MainWindow.Adding.cs:523` | 人工验证（GAPS §9：446 条 PASS） | — |
| F2 | FTP/"Index of" 目录包 | `crates/engine/src/folder.rs:90,24-28`（深 10） | 部分（BFS ≤3 层） | `PackageGrabber.cs:232,309` | 人工验证（GAPS §11 index-list） | FTP 路径未实测 |
| F3 | Hugging Face 包 | `crates/engine/src/hub.rs:163,365` | 实现 | `PackageGrabber.cs:43,113` | 人工验证（GAPS §11：10 条 PASS） | — |
| F4 | GitHub release 包 | `crates/engine/src/hub.rs:164,214` | 实现 | `PackageGrabber.cs:139` | 未测 ※ | 只观测到 403 配额错误路径 |
| F5 | 远程 ZIP 预览 | `crates/engine/src/remotezip.rs:242,314,565` | 实现 | `RemoteZip.cs:37,87`；`MainWindow.Adding.cs:1112` | 自动测试（R11RemoteZip） | — |
| F6 | 选择性解包 | `remotezip.rs:882` | 实现 | `MainWindow.Adding.cs:1223,1260` | 自动测试（R11） | — |
| F7 | 归档测试 | `crates/extract/src/check.rs:63` | 实现 | `ArchiveSupport.cs:184`；`OptionsWindow.Net.cs:817` | 未测 | — |
| F8 | 损坏修复 | `crates/engine/src/repair.rs:24,77`（只重下坏字节） | 部分 ※ | `ArchiveSupport.cs:260`（7z 重建） | 未测 | 机制不同：重建归档，非重下坏字节 |
| F9 | Click'n'Load 2 | `crates/cnl/src/lib.rs:43`；`crypto.rs:5` | 实现 | `ClickNLoadServer.cs:23`；`MainWindow.xaml.cs:385-389` | 人工验证（README 2026-12-05） | — |
| F10 | 包/勾选/保存树 | `crates/app/src/grabber.rs:87,295` | 部分 | `MainWindow.Adding.cs:628-677` | 未测 | 无包树/按包密码/解压开关 |
| F11 | HatchZip | `crates/extract/src/hatchzip.rs:30` | 不做 | `MDM-ALIGNMENT-PLAN.md:85` | — | — |
| F12 | .torrent 存普通下载 | `crates/app/src/app.rs:34826`；`settings.rs:661` | 实现 | `DownloadTask.cs:496`（SaveTorrentLinksAsFiles）；`DownloadManager.Settings.cs:476`；`DownloadManager.Tasks.cs:45`（http(s) 的 .torrent 按普通文件走） | 自动测试（LoopbackApiContractTests） | 0.6.x 新增；默认关（与 MDM 一致） |
| F13 | Link grabber 长列表 | `grabber.rs:360,366-389,1012` | 部分 | `MainWindow.Adding.cs:593,613` | 未测 | 0.6.x 新增；ContentDialog 不可调大小 |

### G. 视频与图库（12）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| G1 | yt-dlp 基础下载 | `crates/tools/src/resolve.rs:1`；`streams.rs:13` | 实现 | `ExternalToolEngine.cs:15`；`DownloadManager.Run.cs:176` | 人工验证（README 2026-12-05 真实 yt-dlp） | — |
| G2 | 画质/字幕/章节/片段 | `crates/app/src/videodlg.rs:195,230` | 实现 | `MainWindow.Adding.cs:803-877`；`YtDlpOptions.cs:63,106,145` | 人工验证（GAPS §12.3 参数级） | 真实站点未测 |
| G3 | 播放列表/频道选集 | `crates/tools/src/playlist.rs:19` | 实现 | `PlaylistSupport.cs:13,144`；`MainWindow.Adding.cs:917` | 未测 ※ | 仅 m3u/pls 文本解析有纯逻辑测试；在线枚举未测 |
| G4 | 直播录制 | `crates/tools/src/streams.rs:39,366` | 实现 | `StreamingEngine.cs:140`；`YtDlpOptions.cs:145-149` | 人工验证（README B4 直播跟播 9 段） ※ | yt-dlp 直播路径未测 |
| G5 | helper 安装/更新 | `crates/tools/src/gallery.rs:47-69`；`jsruntime.rs:14` | 部分（两款） | `ExternalToolInstaller.cs:25-35`；`OptionsWindow.Platform.cs:326-332` | 未测 | 无 ffmpeg/7z/JS 运行时安装 |
| G6 | gallery-dl | `crates/tools/src/gallery.rs:47` | 实现 | `ExternalToolEngine.cs:197,210`；`MainWindow.Adding.cs:1030` | 人工验证（README 2026-12-05 gallery-dl） | 旧文档「37 域名识别」在 windows/src 无对应 |
| G7 | 图库对话框 | `crates/app/src/gallerydlg.rs` | 部分 | `MainWindow.Adding.cs:1030`；`PlaylistSupport.cs:226` | 未测 | 无标签/实时预览 |
| G8 | 原生 HLS/DASH | MDM 无（走 yt-dlp） | 实现 | `StreamingEngine.cs:97,140`；`DashSupport.cs` | 自动测试（R05） | Siphon 优势项 |
| G9 | 「仅字幕」一键 | `videodlg.rs:199-204` | 实现 | `YtDlpOptions.cs:22`（SubsOnly）+ `:138`（--skip-download + --write-subs）；`McpServer.cs:404`（subs_only） | 自动测试（MdmGapBatch1Tests） | 0.6.1 新增 |
| G10 | 视频音轨语言 | `videodlg.rs:222-225` | 实现 | `YtDlpOptions.cs:24`（AudioLanguage）+ `:73`（-f 选择器含音轨语言）；`McpServer.cs:260`（audio_lang） | 自动测试（MdmGapBatch1Tests） | 0.6.x 新增 |
| G11 | 视频查询换身份重试 | `crates/tools/src/agents.rs:1-10` | 部分 | `TlsFingerprint.cs:31`；`ExternalToolEngine.cs:94-128` | 未测 | 仅下载被拦后单目标重试；无按站记忆 |
| G12 | YouTube JS 运行时 | `crates/tools/src/jsruntime.rs:14`；`deno.rs:1-5` | 实现 | `JsRuntimeProbe.cs:11`（PATH 探测 node/deno/bun + --version）；`OptionsWindow.Platform.cs:293`；`Siphon.Cli/Program.cs:626`（self-check 输出） | 未测 | 0.6.x 新增 |

### H. Torrent（20）

MDM 内核：librqbit fork（`Cargo.toml:376`，`anefzaoui/rqbit` rev 8b3065ba；fork 特性见 `Cargo.toml:344-375`：每种子限速、MSE 加密、文件优先级、uTP、web seeds）。Siphon Windows：`tools/aria2/aria2c.exe` 1.37.0 外挂进程（`Aria2Bootstrap.cs:158-214`）。

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| H1 | 内核 | 见上 | 实现（异内核） | `Aria2Bootstrap.cs:158-214` | 自动测试（R07） | uTP/加密选项 aria2 无 |
| H2 | magnet/.torrent | `crates/app/src/torrentdlg.rs:26`；`torrents.rs:581` | 实现 | `Aria2Engine.cs:328-331,350` | 人工验证（README .torrent URL 哈希一致） | magnet 元数据获取无记录 |
| H3 | 文件选择 | `torrentdlg.rs:51` | 实现 | `DownloadManager.Torrent.cs:40-74`；`TaskProgressWindow.xaml.cs:236` | 未测 | — |
| H4 | 五 tab 详情 | `progress.rs:2424-2432` | 实现 | `TaskProgressWindow.xaml:57-252`；`.xaml.cs:191,317,345,368` | 未测 | README 只测过早先 3 tab |
| H5 | 做种目标 | `torrentdlg.rs:2155-2235` | 部分 | `Aria2Engine.cs:231-236`；`TaskProgressWindow.xaml.cs:164` | 未测 | 仅每任务；无全局策略 |
| H6 | 全局上传限速 | `crates/torrent/src/lib.rs:2287` | 实现 | `DownloadManager.Settings.cs:66-92`；`OptionsWindow.Net.cs:249` | 未测 | — |
| H7 | 每任务上传限速 | `Cargo.toml:344` | 实现 | `Aria2Engine.cs:238-239` | 未测 | aria2 RPC 足以覆盖 |
| H8 | Blocklist | `crates/torrent/src/blocklist.rs:12` | 不做 | 决策 `MDM-GAP.md:164` | — | aria2 无 RPC |
| H9 | 公共 tracker 注入 | `crates/torrent/src/public_trackers.rs`；`torrents.rs:784` | 实现 | `PublicTrackers.cs`（默认 12 条 ngosang 快照 + 自定义去重合并）；`Aria2Engine.cs:308-311`（bt-tracker per-add 注入）；`OptionsWindow.Net.cs` 开关 | 自动测试（MdmGapBatch2Tests.PublicTrackers_DefaultList_AndDisabled） | aria2 `announce-list` 可用未接 |
| H10 | 顺序下载 | `crates/torrent/src/lib.rs:1901` | 实现 | `Aria2Engine.cs:297-301`；`Settings.cs:99` | 未测 | — |
| H11 | Recheck | `crates/torrent/src/lib.rs:1958-1969` | 部分（无 UI 入口） | `DownloadManager.Torrent.cs:79-111`；`Siphon.Cli/Program.cs:352` | 未测 | 仅 CLI/REST |
| H12 | 多文件重命名 | `crates/torrent/src/rename_plugin.rs:183` | 不做 | 决策 `MDM-GAP.md:168` | — | aria2 无 RPC |
| H13 | 安全开关 | `crates/app/src/torrents.rs:3408`；`Cargo.toml:358-361` | 部分 | `DownloadManager.Settings.cs:111`；`Aria2Bootstrap.cs:186-189` | 未测 | DHT/LSD/PEX 有；UPnP/uTP 无 |
| H14 | RSS 规则 | `crates/app/src/rss.rs:419,495` | 实现 | `RssFeeds.cs:235-300`；`DownloadManager.Queues.cs:248-255` | 人工验证（GAPS §11 feature rss） | 正则 + 命名组，非 SxxEyy 语法 |
| H15 | 监视文件夹 | `crates/torrent/src/watch.rs:77`（0.6.x 新增） | 实现 | `TorrentFolderWatcher.cs:9`（FileSystemWatcher *.torrent + 2s 防抖 + 60s 重建）；`DownloadManager.cs:82`；`DownloadManager.Settings.cs:153`；`OptionsWindow.Net.cs` | 未测 | 旧矩阵「MDM 也没有」已过时 |
| H16 | 每种子分享上限 + 动作 | `crates/app/src/sharelimits.rs:16,100` | 部分 | `Aria2Engine.cs:231-236`；`Aria2Bootstrap.cs:182-183` | 未测 | 无达限动作/空闲上限 |
| H17 | 种子内文件搜索 | `crates/app/src/filematch.rs` | 实现 | `TorrentFileFilter.cs:10`（空=全部 / 子串 / `*?` 文件名通配 / `/…/` 正则三模式）；`TaskProgressWindow.xaml.cs:197`（FilesSearchBox 走三模式过滤） | 自动测试（TorrentFileFilterTests 6 例：空/子串/通配/正则/非法正则/字面量） | 0.6.x 新增 |
| H18 | 保存 .torrent 为… | `crates/app/src/torrents.rs:394` | 实现 | `MainWindow.Ops.cs:60`（SaveSelectedTorrent→FileSavePicker 拷贝）；`Aria2Engine.cs:317`（magnet bt-save-metadata 落 .torrent） | 未测 | 0.6.x 新增 |
| H19 | 无 peer 不占队列位 | `crates/app/src/queue.rs:16`（STALL_AFTER=5min） | 实现 | `DownloadManager.cs:206`（StalledForQueue：Downloading+BT/磁力+零速+5min 无进度）；`DownloadManager.cs:230,257`（stalled 排除出并发计数）；`DownloadTask.LastProgressAt` | 未测 | 0.6.x 新增；非 RPC 硬缺 |
| H20 | 完成种子保留窗口 | `progress.rs:2415-2432` | 部分 | `MainWindow.Dialogs.cs:850` | 未测 | 0.6.x 新增 |

### I. Debrid（3）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| I1 | 5 家 debrid | `crates/debrid/src/{realdebrid,alldebrid,premiumize,torbox,megadebrid}.rs`；`lib.rs:821` | 实现（6 家） | `DebridService.cs:29-36`；`DownloadManager.Run.cs:19-59` | 未测 | 旧文档「逐家 testAccount 实测」无带日期记录 |
| I2 | 直链不下泄 | `crates/debrid/src/lib.rs:835` | 实现 | `DownloadManager.Run.cs:47-51` | 未测 | 仅源码审查记录 |
| I3 | debrid torrents | `crates/debrid/src/torrents.rs:290,164` | 部分 | `DebridService.cs:236`；`OptionsWindow.Net.cs:681-699` | 未测 | 无 provider 托管下载 |

### J. 队列 / 调度 / 完成动作（11）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| J1 | 队列 CRUD/并发/优先级/时段 | `crates/app/src/queue.rs:136-241` | 实现 | `DownloadManager.cs:191-311`；`QueueTree.cs` | 自动测试（R02；QueueTreeTests） | — |
| J2 | Scheduler 两页窗口 | `crates/app/src/scheduler.rs:311` | 部分 | `OptionsWindow.Tasks.cs:658-667` | 人工验证（README C10） | 无 Files-in-queue 页 |
| J3 | 一次性/每日/启动时 | `queue.rs:80-89` | 实现 | `DownloadManager.Queues.cs:528-625` | 人工验证（README C10 三模式） | — |
| J4 | 停止时间/重试 | `queue.rs:28`；`download.rs:131-133` | 实现 | `Queues.cs:611-618`；`RetryPolicy.cs` | 自动测试（SchedulingMathTests.RetryPolicy_*，仅纯逻辑） | 端到端重试无记录 |
| J5 | 定时唤醒 | `scheduler.rs:235-239` | 实现 | `RtcWakeTimer.cs:52`（CreateWaitableTimerExW）；`Queues.cs:722` | 未测 | 旧矩阵「无 RTC 唤醒」与代码不符 |
| J6 | 完成动作 | `queue.rs:52-69`；`app.rs:14860,2596` | 实现 | `MainWindow.Detail.cs:169-266`；`Interop/SystemIntegration.cs:89-110,182-188` | 人工验证（README F10；GAPS §10） | — |
| J7 | 限额 N MB/H | `crates/app/src/quota.rs:15-72` | 实现 | `Queues.cs:292-465` | 自动测试（R03） | — |
| J8 | 分组完成通知 | `app.rs:2256,4221-4231` | 实现 | `MainWindow.Detail.cs:63-100` | 人工验证（README 气泡） | 分组合并版未复测 |
| J9 | 仅使用时限速 | `settings.rs:218,1874` | 实现 | `Queues.cs:257-275`；`Automation.cs:56` | 人工验证（README C5） | — |
| J10 | 新增不恢复手动暂停 | CHANGELOG 0.6.1 #2736 | 实现 | `DownloadManager.cs:216`；`Queues.cs:466-481` | 未测 | 0.6.x 新增行 |
| J11 | 合计校验磁盘空间 | `crates/engine/src/disk.rs:136-188` | 部分 | `DiskGuard.cs:38-81`（仅 3/5 引擎消费） | 未测 | 0.6.x 新增行；native/aria2 不检查 |

### K. 浏览器集成与扩展（20）

扩展本体与 macOS 共用（`../macos/Resources/BrowserExtension/`）。

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| K1 | Chromium MV3 | `extension/manifest.json:2,8` | 实现 | `../macos/Resources/BrowserExtension/manifest.json:2` | 人工验证（README 第三轮） | — |
| K2 | Firefox MV3 | `extension/manifest.firefox.json:2,11`（min 115） | 实现 | `manifest-firefox.json:2,10` | 人工验证（README 第三轮 xpi） | 旧矩阵「min 140」过时 |
| K3 | Safari | `extension/manifest.safari.json:2,62` | 不做 | 决策 `MDM-GAP.md` K3 | — | — |
| K4 | popup 三页 | `extension/popup.html` | 实现 | `popup.html:359-362` | 未测 | — |
| K5 | 视频浮钮 | `extension/video.js:277-377` | 实现 | `page.js:301,288-294` | 未测 | 简版：无页内画质菜单 |
| K6 | 页面早期拦截 | `manifest.json:45,55`；`background.js` earlyClick | 实现 | `background.js:214-249`；`page.js:54,152-168` | 未测 | — |
| K7 | 本页媒体嗅探 | `extension/background.js`；`video.js:102` | 实现 | `background.js:979-1022`；`page.js:288-294,411` | 未测 | — |
| K8 | 本页图片 | `extension/background.js:1606-1639` | 实现 | `popup.js:326-342` | 未测 | — |
| K9 | 扩展 locale | `extension/_locales/`（52） | 实现 | `_locales/`（51） | 人工验证（README 第三轮） | — |
| K10 | 接管规则同步 | `crates/ipc/src/capture.rs:76,246,267` | 部分 | `LoopbackApiServer.Routes.cs:791-827` | 未测 | torrents 钉 true、excludedAddresses 恒空、panelSize 钉 1.0 |
| K11 | 表单重放（POST） | `extension/background.js:951-952,557-569` | 实现 | `DownloadTask.cs`（PostData 字段 + TaskRecord 持久化）；`NativeHttpEngine.cs:67-70`（POST form-urlencoded）；`IDownloadEngine.cs:128`（非空 PostData 强制原生 HTTP）；`LoopbackApiServer.Routes.cs`（/add post_data）；CLI add --post-data | 自动测试（MdmGapBatch2Tests.TaskRecord_PostData_RoundTrips） | 旧矩阵「POST 单流重发」虚标 |
| K12 | 未接管/手动提示 | `extension/background.js` | 实现 | `background.js:1473,1486,1560,1598` | 未测 | — |
| K13 | Recent 列表 | `extension/background.js:396-416` | 实现 | `LoopbackApiServer.Routes.cs:770-788` | 未测 | — |
| K14 | 原生网关安装 | `crates/nmhost/src/main.rs:1515,1526,1707` | 实现 | `Interop/NativeMessagingRegistrar.cs:67-102`；`App.xaml.cs:75-80` | 人工验证（README 第三轮 9/9 键） | — |
| K15 | 安装器自动绑定 | MDM 无此概念 | 不做 | 决策 `GAPS.md:311` | — | — |
| K16 | 版本独立 | 版本独立递增 | 实现 | `Siphon.Cli/Program.cs:76`；`manifest.json:5` | 未测 | 见 O10 版本不齐 |
| K17 | 交接字段 | `extension/background.js:552-569`（全量） | 部分 | `LoopbackApiServer.Routes.cs:416-455`（只消费 6 字段） | 未测 | 丢弃 finalUrl/size/mime/post/postType；`MdxpBridge.cs` 无外部引用 |
| K18 | 右键与批量 | `extension/background.js` | 实现 | `background.js:1564-1588,564,623` | 未测 | — |
| K19 | Edge 商店副本可用 | `crates/ipc/src/extension.rs:14,43-48` | 部分 | `NativeMessagingRegistrar.cs:36,46,320`（多 ID 白名单 + IsValidChromiumId 校验，allowed_origins 逐 ID 生成） | 未测 | 0.6.1 新增；白名单机制已就绪，Edge 商店 ID 为占位（EDGE_ADDONS_ID_PENDING），发布后回填 |
| K20 | 浮钮缩放/放置/全屏 | `extension/video.js:1071-1074,12,64,1300-1346,1270` | 部分 | `page.js:334-341`；`Routes.cs:823`（panelSize 钉 1.0） | 未测 | 无拖放/全屏开关 |

### L. 自动化与远程（13）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| L1 | CLI 子命令 | `crates/cli/src/lib.rs:41-543`（27） | 实现（30） | `Siphon.Cli/Program.cs:37-74` | 人工验证（GAPS §9、§12.8） | Siphon 无 pair/send/unpair |
| L2 | IDM 式启动开关 | `crates/ipc/src/lib.rs:1173,1318` | 实现 | `Interop/LaunchRequest.cs:46,68-115` | 人工验证（README 外部唤起） | — |
| L3 | Automation API + Schema | `docs/automation-api.schema.json:1` | 实现 | `LoopbackApiServer.Http.cs:112-126`；`AutomationSchema.cs:40`；`IdempotencyStore.cs:13-33` | 自动测试（LoopbackApiContractTests.Idempotency_*、SharedContractTests.AutomationSchema_FollowsDraft2020_12Shape） | — |
| L4 | MCP 工具 | `crates/mcp/src/lib.rs:240-436`（**8**，stdio） | 部分（7，HTTP） | `McpServer.cs:245-260,515-518` | 人工验证（README D2 七工具） | 差 `download_video` |
| L5 | MCP server card | `docs/ai-assistants.md:96`（官网托管） | 实现 | `McpServer.cs:157-162`（应用内） | 未测 | Siphon 反超 |
| L6 | 远程 HTTPS 控制 | `crates/remote/src/tls.rs:1-4`；`pairing.rs`；`pake.rs` | 部分 | `RemoteControl.cs:91-98,168-193,217-259` | 自动测试（R09） | 无二维码、无 PAKE |
| L7 | headless | `crates/app/src/headless.rs:1-22` | 部分 | `Siphon.Cli/Program.cs:461-481` | 人工验证（GAPS §12.8） | Docker/Unraid 不做 |
| L8 | 服务器环境变量 | `headless.rs:11,58` | 实现 | `SiphonPaths.cs:29-35` | 人工验证（README 数据目录） | 仅 1 个变量 |
| L9 | 手机/远程页面 | `crates/remote/src/http.rs:1-3` | 实现 | `RemoteControl.cs:389,916` | 自动测试（R09 仅可达性） | 页面功能未断言 |
| L10 | 对外 aria2 RPC | `crates/aria2/src/lib.rs:1-8`；`rpc.rs:30` | 部分 | `Aria2Compat.cs:15-23`；`Routes.cs:30-32` | 未测 | 0.6.x 新增行；无 WebSocket 通知、仅回环 |
| L11 | Send to device | `crates/cli/src/lib.rs:522-531`；`remote/src/client.rs:485,552` | 实现 | `Siphon.Cli/Program.cs:498`（send --to/--token/--name → 远端 /api/add Bearer POST，兼容裸 host:port 与 /api 后缀） | 未测 | 0.6.x 新增 |
| L12 | MCP `download_video` | `crates/mcp/src/lib.rs:376` | 实现 | `McpServer.cs:240`（工具名单）+ `:254`（Schema：画质/字幕/音轨/片段/直播）+ `:404`（参数解析） | 自动测试（MdmGapBatch1Tests） | 0.6.1 新增；MDM 第 8 个 MCP 工具 |
| L13 | CLI resume 选项 | `crates/cli/src/lib.rs:543,567-580` | 实现 | `Siphon.Cli/Program.cs:271`（resume --checksum <alg:hex>，写法与 add 一致） | 未测 | 0.6.x 新增 |

### M. 系统集成（13）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| M1 | 托盘常驻 | `crates/app/src/tray.rs:1-3` | 实现 | `Interop/TrayIcon.cs:13` | 人工验证（README 2026-12-05） | — |
| M2 | 托盘下载面板 | `crates/app/src/traypanel.rs:1-3` | 实现 | `MiniWindow.xaml.cs:24-32`；`MainWindow.Tray.cs:148` | 人工验证（README 2026-12-05） | — |
| M3 | 全局热键 | `crates/app/src/hotkey.rs:1-3` | 实现 | `Interop/GlobalHotkey.cs:50` | 人工验证（GAPS §10） | — |
| M4 | 事件音效 | `settings.rs:600` | 实现 | `Services/EventSoundPlayer.cs:9-20` | 未测 | 同 D9 |
| M5 | 通知 | `crates/app/src/finish.rs:1-3`；`app.rs:2233` | 实现 | `MainWindow.Detail.cs:63-121`；`TrayIcon.cs:394,229` | 人工验证（README 气泡） | — |
| M6 | 任务栏进度 | `crates/app/src/sysprogress.rs:1-2` | 实现 | `Interop/TaskbarProgress.cs:73`；`TaskbarThumbBar.cs:14` | 人工验证（README 15%→80%） | — |
| M7 | Quick Look 预览 | MDM 无 | 实现 | `PreviewWindow.xaml.cs:15` | 人工验证（README 2026-12-05） | Siphon 保留 |
| M8 | 删除进回收站 | `crates/app/src/trash.rs:1-3` | 实现 | `Interop/ShellFileOperations.cs:8-16` | 人工验证（README 2026-12-05） | — |
| M9 | MotW / 来源标记 | `crates/app/src/webmark.rs:3` | 实现 | `MainWindow.Detail.cs:94` | 人工验证（README 2026-12-05） | — |
| M10 | URL scheme / 文件关联 | `crates/app/src/unix.rs:1506-1516` | 实现 | `Interop/UrlSchemeRegistrar.cs:5-8` | 人工验证（README；REGRESSION §6） | — |
| M11 | 网络感知自动暂停 | `crates/app/src/netwatch.rs:1-3`（实为适配器监视） | 实现 | `MainWindow.xaml.cs:140,552-555` | 未测 | 断网自动暂停为 Siphon 独有 |
| M12 | 开机自启 | `crates/app/src/unix.rs:746-846` | 实现 | `Interop/StartupRegistration.cs:5-8` | 人工验证（REGRESSION §6） | — |
| M13 | 遵循系统动画设置 | `crates/app/src/theme.rs:2745-2756` | 实现 | `Services/MotionPrefs.cs:11`（UISettings.AnimationsEnabled）；`OptionsWindow.Look.cs:189`（状态行 + AllowAnimations 守卫自绘动效） | 未测 | 0.6.x 新增 |

### N. 主题 / 缩放 / i18n（11）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| N1 | 10 套主题 | `crates/app/src/palette.rs:713-745` | 实现 | `ThemeManager.cs:31-40` | 人工验证（README Classic/Emerald） | — |
| N2 | 主题覆盖全界面 | `crates/app/src/theme.rs:36-70` | 实现 | `ThemeManager.cs:70,106-110` | 人工验证（README 材质像素比对） | — |
| N3 | 自定义主题文件 | `crates/app/src/themefile.rs:3-31` | 实现 | `CustomTheme.cs:18-19`；`OptionsWindow.Look.cs:108-139` | 人工验证（README theme-import） | 无 inherits |
| N4 | Base16/pywal | `themefile.rs:27-31`；`theme.rs:259` | 部分 | `CustomTheme.cs:19,153,221` | 人工验证（README pywal 导入） | 静态导入，无 wal 变更监听 |
| N5 | 界面缩放 100–200% | `crates/app/src/scale.rs:1-13` | 实现 | `ThemeManager.cs:288`；`DownloadTask.cs:383,588` | 人工验证（README 120%/100%） | — |
| N6 | 87 语言 | `crates/app/src/i18n.rs:729`；`i18n/` 88 TSV | 实现（92） | `Localization.cs:16-45`；`Resources/i18n` 93 文件 | 人工验证（README locale-*；GAPS §11 audit PASS） ※ | 92 目录均为真实译文（81 机器 / 11 审校）；CODE-REVIEW §8.1「其余英文回退」已过时 |
| N7 | RTL | `crates/app/src/direction.rs:1-13` | 实现 | `Localization.cs:35-44,112-118` | 人工验证（README locale-set ar） | — |
| N8 | CLDR 数字/日期 | `crates/app/src/regional.rs:1-13` | 实现 | `Localization.cs:236` | 未测 | GAPS §12.8 为文档结论非实测 |
| N9 | i18n 工具链 | `tools/i18n/`（extract、glossary） | 实现 | `tools/i18n/audit.py`；`windows/i18n/literal-baseline.txt` | 人工验证（GAPS §11 --check PASS） | 无 glossary/style 校验 |
| N10 | 图标集 | `crates/app/src/themeicons.rs:116-117`（4 尺寸） | 实现 | `Services/GlyphMap.cs:3-10`；ICO 10 尺寸 | 人工验证（GAPS §12.8 ICO 解析） | 系统符号字体 |
| N11 | 自定义字体与字号 | `crates/app/src/app.rs:784-792`；`lib.rs:829` | 部分 | `Services/AccessibilityFont.cs:3-19` | 未测 | 0.6.x 新增；无字体文件选择 |

### O. 崩溃 / 更新 / 便携 / 发布（12）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| O1 | 崩溃监视 + minidump | `crates/crash/src/monitor.rs:2`（进程外） | 实现（进程内） | `MiniDumper.cs:13-25`；`App.xaml.cs:27-42` | 人工验证（GAPS §12.5 magic=MDMP） | 挂 AppDomain.UnhandledException；卡死只落线程文本 |
| O2 | 符号化堆栈 | `crates/crash/src/bin/mdm-symbolicate.rs:1-2` | 不做 | 决策 `GAPS.md` §12.5 | — | 需 WinDbg/VS |
| O3 | 冻结看门狗 | `crates/app/src/crash.rs:4-5`（8 秒） | 实现（30 秒） | `Interop/UiWatchdog.cs:9-15` | 人工验证（README C15 SuspendThread） | — |
| O4 | 日志 2MB 轮转 | `crates/crash/src/logs.rs:22` | 实现 | `SiphonLog.cs:7-12` | 未测 | 轮转阈值未单独验证 |
| O5 | 更新器 | `crates/app/src/update.rs:1-5`（自替换重启） | 实现 | `UpdateChecker.cs`；`UpdateChecker.Install.cs:10-54,171` | 自动测试（UpdateCheckerLogicTests 13 例；另 README 本地 feed 端到端） | 安装 = 验签后拉起脚本 |
| O6 | 便携模式 | `crates/app/src/options.rs:1526` | 实现 | `SiphonPaths.cs:10-28` | 人工验证（GAPS §12.6） | — |
| O7 | 单实例 | `crates/ipc/src/lib.rs:719-721` | 实现 | `Interop/SingleInstance.cs:11-33` | 人工验证（README siphon://show） | — |
| O8 | 安装器矩阵 | `.github/workflows/release.yml`；`tools/installer/mdm.iss` | 部分 | `installer/Siphon.wxs`；`build-installer.ps1:64` | 人工验证（README msiexec；REGRESSION §6） | 仅 x64 |
| O9 | 签名 | `.signpath/artifact-configuration.xml:5-15` | 部分 | `build-installer.ps1:104-133` | 人工验证（GAPS §12.7 自签） | 无正式证书 |
| O10 | 版本一致性 | `crates/version/src/winres.rs`（单源） | 实现 | 四个 csproj `<Version>` 均为 0.6.4（2026-12-29 对齐，原先 Core/Cli/BrowserHost 停在 0.6.2）；`Siphon.Cli/Program.cs:76` 的 `--version` 字符串同步 | 人工验证（csproj 逐个核对） | CLI `--version` 仍是硬编码字符串，非单源 |
| O11 | 崩溃自动上报 + 函数索引 | `crates/app/src/crashsend.rs:2-23`；`tools/installer/symbols.py:207-209` | 部分 | `CrashReporter.cs:13`（crash-*.json + Process.Modules 模块索引写 logs/crash/）；`App.xaml.cs:25,35`（两处未处理异常钩子） | 自动测试（MdmGapBatch2Tests.CrashReporter_WritesReportAndModuleIndex） | 0.6.x 新增；写本地报告，无自动上传（MDM 上传也需配置） |
| O12 | 安装末尾自检 | `crates/app/src/selfcheck.rs:1-6`；`mdm.iss:330,406-413` | 部分 | `Siphon.Cli/Program.cs:560`（self-check：数据目录可写/config/tasks.json/aria2c/令牌/jsRuntime，失败 exit 2） | 未测 | 0.6.x 新增；MSI 末尾未自动调用，需手动 `siphon self-check` |

### P. 生态层（7）

| # | 能力 | MDM 事实（文件:行） | Windows 状态 | Windows 证据（文件:line） | 验证档位（依据） | 备注 |
|---|---|---|---|---|---|---|
| P1 | 帮助文档 | `docs/*.md` 94 篇 | 部分（内置 10 篇） | `HelpDocs.cs:52`；`MarkdownLite.cs:157` | 人工验证（GAPS §12.8 探针） | 旧口径「34 篇」过时 |
| P2 | 官网 | `website/content/` 53 页 | 不做 | 决策 `MDM-GAP.md:286` | — | — |
| P3 | 基准报告 | `tools/bench/`（可复跑） | 实现 | `Siphon.Cli/Program.cs:644`（bench --mb N：SHA-256/gzip/磁盘写三项吞吐，结果写 logs/bench/bench-*.json）；`scripts/bench.ps1`（端到端变体：本地 Range 服务器 + 真实下载链路按轮报 MB/s） | 未测（两个脚本语法均已校验；需装好的 Siphon 运行中才能出数） | — |
| P4 | 商店提交包 | `extension/` 三 manifest；`tools/safari/` | 部分（未上架） | README 随包；`../docs/EXTENSION-STORE.md:3` | 未测 | Safari 不做 |
| P5 | 崩溃报告页/问题模板 | `.github/ISSUE_TEMPLATE`；`crashsend.rs` | 实现 | `.github/ISSUE_TEMPLATE/crash_report.yml` + `bug_report.yml`（版本/OS/复现步骤/日志附件路径字段） | — | 本地 minidump 见 O1；CrashReporter 报告路径可填入模板 |
| P6 | WinGet / SourceForge | `README.md:135-152` | 不做 | 决策 `MDM-GAP.md:290` | — | — |
| P7 | Docker / Unraid | 根 `Dockerfile`；`docker/` | 不做 | 决策 `GAPS.md:365` | — | headless CLI 覆盖 |

---

## 3. 0.6.x 新增行汇总（38 行，旧矩阵未跟踪）

| 状态 | 行 |
|---|---|
| 实现（25） | A14 下载用时列 · A15 保存到列 · A16 Move/Rename · A17 丢失置灰 · A18 弹窗等待 · C6 分类限定站点 · D13 设置导入导出 · D14 进度窗最小化 · E19 thunder/flashget/qqdl · E21 刷新地址 · E22 站点证书 · E23 站点规则 · E24 .ef2 · F12 .torrent 存普通下载 · G9 仅字幕 · G10 音轨语言 · G12 Node.js 运行时 · H17 文件搜索 · H18 保存 .torrent · H19 无 peer 不占位 · J10 新增不恢复手动暂停 · L11 Send to device · L12 MCP download_video · L13 CLI resume 选项 · M13 动画设置（2026-12-29 两轮回填） |
| 部分（13） | N11 自定义字体 · E20 多镜像 · F13 grabber 长列表 · G11 视频查询换身份 · H16 分享上限动作 · H20 完成种子窗口 · J11 合计磁盘空间 · K20 浮钮缩放放置 · L10 对外 aria2 RPC · E25 页面识别（itch 签名刷新未移植） · K19 Edge 商店 ID 占位 · O11 崩溃本地报告（无上传） · O12 CLI 自检（MSI 末尾未自动调用） |
| 缺失（0） | —（2026-12-29 清零） |

\* K11 属旧 167 行，但旧矩阵标"已实现"，代码不存在，一并列入。

---

## 4. 验证欠账（66 行"有代码、未测"，按风险排序）

| 风险 | 行 | 说明 |
|---|---|---|
| 可能产出坏文件 / 丢数据 | E6 · J11 · F7 · F8 · E10 | 续传"改文件后拒绝"从未验证；合计磁盘空间只在 3/5 引擎；归档测试/修复、慢段抢占无记录 |
| 浏览器接管实际效果 | K4 K5 K6 K7 K8 K10 K12 K13 K16 K17 K18 K20 | K 组 16 行有代码的行里 12 行未测；交接字段丢弃、表单重放缺失 |
| BT 全组 | H3 H4 H5 H6 H7 H10 H11 H13 H16 H20 | 做种限速、顺序下载、DHT 开关、文件选择均无观察记录；回归脚本 0 个 BT 用例 |
| Debrid | I1 I2 I3 | 旧文档「逐家 testAccount 实测」无带日期记录 |
| 12-28 当天新增 UI | A3 A5 B1 B6 B7 C1 C3 C4 C5 D9 N11 | 列过滤 flyout、预览窗格、多实例进度窗、隐藏 tab、Peers/Trackers/分片 tab、自定义分类 |
| 网络 | E2 E9 E14 E16 E17 E12 | 真机 FTP、每主机学习、适配器 kill-switch、默认浏览器 UA、TLS 指纹重试均未复测 |
| 视频/图库 | G3 G5 G7 G11 F4 | 在线播放列表、helper 安装、图库对话框；GitHub release 包只观测到 403 错误路径 |
| 其余 | A7 A12 A15 F10 F13 H2(magnet) J5 J10 K16 L5 L10 M4 M11 N8 O4 P4 | — |

---

## 5. 与旧文档的冲突清单（以本文证据行为准）

| # | 旧文档说法 | 代码事实 | 证据 |
|---|---|---|---|
| 1 | MDM-GAP.md A2「MDM 14 列」 | MDM 18 列 | `crates/app/src/list.rs:57` |
| 2 | MDM-GAP.md A3 Windows「无逐列过滤」 | 已有逐列过滤 | `MainWindow.List.cs:477` |
| 3 | MDM-GAP.md A9 Windows「WinUI 3 无传统菜单栏」 | 五菜单并入标题栏 | `MainWindow.xaml:82-253` |
| 4 | MDM-GAP.md E7 Windows「服务器摘要头未接」 | 已接并有测试 | `NativeHttpEngine.cs:237`；IntegrityTests |
| 5 | MDM-GAP.md E11 Windows「1–32」 | 1–128 | `SegmentHttpEngine.cs:34` |
| 6 | MDM-GAP.md F1/F5/F6 Windows「无」 | 已实现 | `HtmlLinkExtractor.cs:39`；`RemoteZip.cs:37`；R11 |
| 7 | MDM-GAP.md H7「aria2 上无解」 | per-GID `max-upload-limit` 已实现 | `Aria2Engine.cs:238-239` |
| 8 | MDM-GAP.md H15「MDM 也没有监视文件夹」 | MDM 0.6.x 有 | `crates/torrent/src/watch.rs:77` |
| 9 | MDM-GAP.md J5 Windows「无 RTC 定时唤醒」 | 已实现 | `RtcWakeTimer.cs:52`；`Queues.cs:722` |
| 10 | MDM-GAP.md K11 Windows「POST 单流重发」 | 不存在 | `DownloadTask.cs:174-197` |
| 11 | MDM-GAP.md K17「MdxpBridge 全量映射交接字段」 | 只消费 6 字段；MdxpBridge 无外部引用 | `LoopbackApiServer.Routes.cs:416-455` |
| 12 | MDM-GAP.md L4「两端均 7 工具」 | MDM 8 工具 | `crates/mcp/src/lib.rs:376` |
| 13 | MDM-GAP.md L5 server card 记在 MDM 应用名下 | MDM 由官网托管；Siphon 应用内 | `docs/ai-assistants.md:96` |
| 14 | MDM-GAP.md I1 Windows「逐家 testAccount 实测」 | 无带日期记录 | — |
| 15 | MDM-GAP.md D1 Windows「托盘行为」 | 无托盘点击行为配置 | — |
| 16 | MDM-GAP.md G6 Windows「37 图库域名自动识别」 | windows/src 无域名清单 | `ExternalToolEngine.cs:197,210` |
| 17 | MDM-GAP.md P1「MDM 34 篇」 | 94 篇 | `ls docs/*.md` |
| 18 | MDM-GAP.md M11 MDM 事实「netwatch 网络感知暂停」 | netwatch 是适配器监视 | `crates/app/src/netwatch.rs:1-3` |
| 19 | MDM-GAP.md K2「Firefox min 140」 | 115 | `extension/manifest.firefox.json:11` |
| 20 | windows/README.md:579「UA 统一 Siphon/0.6.2」 | 已改默认浏览器 UA | `BrowserUserAgent.cs:26` |
| 21 | windows/README.md 2026-12-08「四项目统一 0.6.2」；Release 0.6.4「bump 8 version refs」 | 三项目仍 0.6.2 | 三个 csproj `<Version>` |
| 22 | CODE-REVIEW §8.1「其余英文回退」 | 92 目录均为真实译文 | `Resources/i18n/*.tsv`；manifest 81 machine / 11 reviewed |
| 23 | regression.ps1 R01「设置页 16 项」 | 21 项 | `scripts/regression.ps1:552-553`；`OptionsWindow.xaml` |

---

## 6. 汇总时对子代理初判的调整

| 行 | 初判 → 终判 | 理由 |
|---|---|---|
| F8 | 实现 → 部分 | MDM 只重下坏字节区间；Windows 用 7z 重建归档，机制不同 |
| P5 | 部分 → 缺失 | 该行指报告页/问题模板；本地 minidump 属 O1 |
| E2 | 实现 → 部分 | 委托系统 curl.exe，无分段，真机未复测 |
| E15 | 部分 → 不做 | 有明确决策（`MDM-ALIGNMENT-PLAN.md:67`） |
| E17 | 实现 → 部分 | 仅 yt-dlp 桥接；直链引擎不伪装，实质窄于 MDM 引擎内 BoringSSL |
| A3 / A5 / B1 | 人工验证 → 未测 | 现版实现（列过滤 flyout、Alt+P 窗格、多实例进度窗）为 12-28 新增，实测记录针对的是早先形态 |
| A15 / F4 | 人工验证 → 未测 | 记录未点名该列内容 / 只观测到错误路径 |
| G3 | 自动测试 → 未测 | 测试只覆盖文本列表解析，在线枚举（能力本体）无覆盖 |
| G4 | 自动测试 → 人工验证 | R05 断言的是 HLS 代理作用域，不是直播跟播 |
| N6 | 维持实现，更正备注 | 直接核对 92 个 TSV：无一以英文为主，与 CODE-REVIEW「英文回退」说法相反 |

---

## 7. 方法与局限

- **静态核对，未运行**任何构建、测试或回归脚本；"196/196"、"PASS 15/15"等通过数来自仓库文档。
- 6 个只读子代理按组核对两边源码，每行给出 `文件:行`；MDM 列与 Windows 列的行号均来自 grep/read。
- 汇总者直接复核了：12 条否定性结论（H9 E21 A16 H15 E23 D13 L11 A17 E22 G9 G10，grep 对照组命中 >0、目标项 0）、csproj 版本号、regression.ps1 R01 断言、`/browser/add` 与 `AddOptions` 字段、92 个语言目录的译文比对、14 列逐列过滤的存在性。
- **未逐条复核**的内容：MDM 列的全部行号、Windows 列中未被抽查的行号、"人工验证"所引章节与行内容的逐字对应。
- 行号基于 2026-12-28 的工作区（Siphon 侧含未提交改动）；MDM 侧基于 `d891c22`。任何一方再改动后行号即失效。
- `部分` 的判定含主观阈值（实质窄于 MDM 即记部分），边界行可争论；`未测` 的判定是严格的（无测试且无带日期观察记录）。
- MDM 的 Android / Windows 7 / 官网等平台与生态项未逐行列入（与 Windows 桌面下载器无直接可比性），仅在 §1 基本面体现。
