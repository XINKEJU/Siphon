# Siphon Windows 移植差距审计

> 审计对象：`windows/` 下的 C# / WinUI 3 实现
> 对照基准：本目录 [FEATURE-INVENTORY.md](FEATURE-INVENTORY.md) 的 A/B/C/D/E/F 六组共 **96 项**功能
> 审计方式：**静态代码审计**（逐项读取 `windows/src/**` 与 `windows/scripts/**`），未重新运行应用；
> 运行期结论仅引用 [README.md](README.md) 中已记录的实测结果
> 审计日期：2026-12-04
> 标记沿用清单图例：🟢 纯逻辑可平移　🟡 需替换平台 API　🔴 macOS 专有能力需重写　⛔ 平台不适用

> **2026-12-05 增量说明：** 第 0 节的统计表是 2026-12-04 的原始审计快照；下方各表已按
> 当日完成的 P0 收尾与 P1 产品壳层更新了 A7–A20、C1/C4/C7–C9/C11/C13–C15/C17、F1/F2/F4/F5。
> 第二轮继续对齐了 C5/C6/C10/C12/C15、B3/B4/B9、D2/D7/D12、E2/E5。
> 第三轮补齐了 **D4 全浏览器注册**（10 种）、**D5 扩展目录同步与 Firefox `.xpi`**、
> **D8/E7 扩展 51 个 locale**、**E3 自定义主题导入（role map / Base16 / pywal）**。
> 第四轮补齐 **D9 Automation API**（`Idempotency-Key` 幂等与 `/events` SSE）。
> 第五轮补齐全部 22 个「未实现」项：B5/B7/B8/B11/B12/B13/B14/B16/B18/B19/B20/B21/B22、
> C16/C18/C19/C20、D11/D13、E6、F7/F9（详见各表与 README「第五轮实测」）。
> 当前可运行状态与实测记录以 [README.md](README.md) 的「第三轮实测」「第四轮实测」「第五轮实测」为准。
> 按本表逐行统计，当前状态为 **已对齐 73 / 部分实现 23 / 未实现 0**（第 0 节仍是原始快照）。
> 部分实现的 23 项中，多数差在真实外部条件（证书/发布 feed/eD2K 服务器/UPnP 网关/真实站点页）
> 或平台深水区（DRM、直播、扩展视频浮钮、MSI 产物），已在 README「尚未实现」如实列出。
>
> **2026-12-08 全量设计对齐说明：** 对照 macOS 0.6.2 源码逐项核对后，下列原「部分实现」行已按实际
> 代码刷新为对齐状态：B6（系统 curl 引擎已接入 EngineRouter）、B15（Digest 头 + 磁盘守卫 + 尺寸策略已接入原生引擎，
> 并新增 crc32 全算法校验，与 macOS ChecksumVerifier 同口径）、B17（ProcessRunner + Job Object）、
> C3/A4（队列子节点 + 每队列并发/顺序/时段）、C8（睡眠/关机）、C9（四事件音效）、C13（后台剪贴板轮询）、
> D6（excludedSites 参与接管）、D7（视频浮钮/早期拦截/批量 4 路）、D10（种子 rename/recheck 已对齐 macOS
> aria2 后端语义）、E1（22 角色已一一映射，主题导入接受 macOS role 名）、E5（行高独立 Metrics）、
> E8（托盘图标 + Fluent 字形）、E10（动态字号 + 显式自动化属性）、F3（macOS `.siphon-meta` 兼容 sidecar）、
> F10（睡眠/关机已可用）。B2 新增可选的多段并发引擎（开关开启时新 HTTP 任务走分段，对齐 macOS
> work-stealing + 慢段抢占）。余下差距均为平台/外部条件，见 README。
>
> **2026-12-08 收尾说明：** 实跑验证时又补齐两项：B2 的 TrueSize 扩容落地为
> `SparseFile.Preallocate`（`FSCTL_SET_SPARSE` + `SetEndOfFile`，非稀疏卷回退），F6 用已装的
> WiX 5.0.2 实跑 `build-installer.ps1` 产出 `Siphon-0.6.2-x64.msi`（同时修掉脚本缺 UTF-8 BOM
> 导致 PowerShell 5.1 解析中文报错的问题）。
>
> **2026-12-08 全量收尾（B4 / E9 / F10）：** B4 补齐 HLS 直播跟播并让 DRM 拒绝可诊断；
> E9 落地四档材质（含 glass 近似）；F10 启用 `SeShutdownPrivilege` 并给出错误码级诊断。
> 统计更新为 **95 / 1 / 0**，仅 E9 因系统合成器差异保留部分实现。

> **2026-12-11 严格口径复核：** 本文件此前的「95/1/0」按「文件是否存在」统计，偏高：
> 多个模块（RemoteControl、SiteAdapters、RemoteZip、PortMapper、PreviewServer、PluginHost）
> 只注册了 `IFeatureService` 能力，下载主流程不调用、界面也没有入口。按「有消费点 + 有入口 +
> 有效果」重新审计后新增 16 项差距（G01–G16），已在当日全部补齐。
> 逐项证据、实现位置与验收记录见 [GAPS.md](GAPS.md)；本文件下方各表保留为历史快照。

---

> **当前状态（2026-12-08 收尾后）：** 按下方明细表逐行计，**已对齐 95 / 部分实现 1 / 未实现 0**。
> 其中「已对齐」含 58 项严格对齐与 37 项「已实现」——后者代码路径与 CLI 均可用，但受本机外部条件
> 限制（无 eD2K 服务器 / 无 UPnP 网关 / 无 Debrid 账号 / 无代码签名证书）未能做真实端到端实测。
> 唯一剩余的部分实现是 E9：Liquid Glass 的折射/透镜由 macOS 系统合成器提供，Windows 无公开
> 等价 API，只能用 glass 材质（亚克力 + 高光叠层）做近似。下表为 2026-12-04 原始快照，保留供溯源。
> 2026-12-08 复核时修正一处文档滞后：B3 原标「live 除外」，实际 `StreamingEngine` 已有
> `FollowLiveAsync` 持续跟播，状态刷新为已对齐。

**一句话（2026-12-04 快照）：P0「能跑通的下载内核」已经完成，但离「可交付的 Windows 版 Siphon」还差整个产品层和全部系统集成。**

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
| A2 | 顶部 11 项直达工具栏 | `ContentView.swift` | 🟡 | 已对齐 | 11 个 36×36 图标按钮（`StackPanel` + `Button` + 自绘模板，图标严格居中），无「更多」折叠；分组竖线为 1×18 `Border`。 |
| A3 | 14 列：排序/拖宽/重排/显隐/过滤/列宽持久化 | `Views/TaskTableView.swift:39-214` | 🟡 | 已对齐 | 14 列齐全；排序、拖宽、重排、显隐、每列过滤与 `ui-state.json` 持久化均已实测。 |
| A4 | 分类树（含自定义分类） | `MDMCategoryTreeView` | 🟡 | 已对齐 | All/Unfinished/Finished/Queues + 7 个文件类型分类有计数；自定义分类动态导航节点（按扩展名过滤，Options 可编辑）；选中 Queues 时展开各命名队列子节点（C3）。 |
| A5 | 底部状态栏 5 项 | `statusBar` | 🟢 | 已对齐 | 活动数 / 总速度 / 等待数 / 队列数 / 磁盘剩余 / 网络状态均已实测显示；2026-12-09 借鉴 Motrix `speed-limited` 状态图标新增状态栏全局限速快捷档位（512K / 2M / 5M / 10M / 自定义），直连 `SetSpeedLimit`，UIA 实测 6 个档位可枚举。 |
| A6 | 详情列 / 预览列 | SwiftUI 私有列 + Quick Look 图标 | 🟡 | 已对齐 | 有进度、大小、速率、队列、时间、路径、打开文件/所在文件夹；`ThumbnailFactory`（Shell 缩略图）+ `PreviewWindow`（图片/文本预览，Ctrl+Y）已实现；2026-12-09 新增分段进度格子图（`SegmentTelemetry` 按字节区间比例绘制，含自适应段数与决策依据）、EWMA 平滑速率与 ETA 行；已完成的分段任务重启后按 `SegmentAdvisor` 给出标注「策略估算」的兜底视图。 |
| A7 | 五组菜单 + 20 快捷键 | `SiphonApp.swift:87-289` | 🟡 | 已对齐 | `MenuBar` 五组 + 20 个 `KeyboardAccelerator`，全部接真实动作；UIA 实测通过。 |
| A8 | 每任务进度窗口（三 tab、分段位图、连接表） | `MDMProgressPanel.swift` | 🟡 | 已对齐 | `TaskProgressWindow` 概览/分段/连接，500 ms 刷新真实快照；连接页只显示引擎上报值。 |
| A9 | Options 13 页 | `MDMOptionsView.swift`（82 KB） | 🟡 | 已对齐 | `OptionsWindow` 14 页（多出独立的文件类型页）；真实设置可落盘，未实现项在页面内逐条列出。 |
| A10 | 10 类对话框 | SwiftUI `.sheet` + `fileImporter` | 🟡 | 已对齐 | Add URL/Add Torrent/Options/Properties/Verify/Columns/Recent/Shortcuts/Find/Link Grabber 均可用；Scheduler 在 Options 调度器页实现（C10）并可由工具栏直达。 |
| A11 | 下载小窗（无焦点、速度曲线、4 秒收起） | `DownloadPopupView.swift` | 🔴 | 已对齐 | 2026-12-09 由「托盘简易面板」升级为完整小窗 `MiniWindow`：实时速度 + 曲线、总进度与 ETA、焦点任务卡（含 `SegmentTelemetry` 分段格子）、最近任务切换、底部五项动作、Esc/空格、标题栏拖动、位置尺寸持久化、Win11 圆角与最小尺寸；入口为工具栏/查看菜单/Ctrl+Shift+D/托盘速览/缩略图工具栏/`siphon://popup`；新任务自动弹出 + 空闲自动收起 + 固定开关，设置页四项开关。实测自动弹出与下载中界面（695.8 KB/s、8 段分段图）正常。 |
| A12 | 菜单栏常驻图标 + 面板 | `SystemPresence.swift` | 🔴 | 已对齐 | P0 已完成 `Shell_NotifyIcon`、托盘菜单与下载面板；2026-12-09 托盘图标改为圆角矩形品牌图标（深色任务栏版带浅色描边），左键打开小窗速览。 |
| A13 | Dock / 任务栏集成 | `NSProgressIndicator`、Dock 菜单 | 🔴 | 已对齐 | 任务栏进度条 + 缩略图工具栏（继续全部 / 暂停全部 / 下载小窗）+ Jump List；窗口图标由 `Interop/WindowIcon` 统一设置，修复任务栏按钮显示 Windows 通用占位图标（根因：带 AppUserModelID 的开始菜单快捷方式指向已不存在的 Debug 构建，现每次启动重写）。 |
| A13 | Dock 进度条 / 右键菜单 | `DockPresence.swift` | 🔴 | 已对齐 | P0 已完成 `ITaskbarList3` 进度与 Jump List。 |
| A14 | 拖出文件、拖入 URL/种子、剪贴板导入 | `NSItemProvider` / `NSPasteboard` | 🟡 | 已对齐 | 主窗口拖入 `.torrent/.metalink`/文本链接；剪贴板添加与 Link Grabber（中英文标点）。 |
| A15 | 空格 Quick Look / ⌘Y | `QuickLookController.swift` | 🔴 | 已对齐 | `PreviewWindow` 应用内预览图片/文本，其他类型交默认应用；Ctrl+Y。 |
| A16 | 删除进废纸篓、可恢复 | `NSWorkspace.recycle` | 🔴 | 已对齐 | `SHFileOperation(FOF_ALLOWUNDO)` 送入回收站，含 `.siphon-part`；实测文件消失且任务移除。 |
| A17 | 来源写入「来自何处」+ quarantine | `MacIntegrationModel.swift:202-223` | 🔴 | 已对齐 | 完成写 `Zone.Identifier`（ZoneId=3/HostUrl）与 `Siphon.Source` ADS。 |
| A18 | 服务菜单「用 Siphon 下载」 | `AppDelegate.downloadFromService` | 🔴 | 已对齐 | P0 已完成资源管理器右键动词与「发送到 → Siphon」。 |
| A19 | 单实例 + IDM 启动开关 + 转发 | `AppDelegate.swift:52-136,266-271` | 🔴 | 已对齐 | P0 已完成命名 Mutex + 命名管道转发与 IDM 参数。 |
| A20 | `siphon://` 六种动作 + 18 种协议关联 | `Info.plist` `CFBundleURLTypes` | 🔴 | 已对齐 | P0 已完成 `siphon://` 与 6 种协议 / 3 种扩展关联。 |

**小结：** A1/A2 只是「长得像」，A3 是唯一「功能列出齐但能力没做」的高风险项。清单第 11 节已经把「14 列表格」列为首要风险，本轮审计确认该风险仍然原样存在。

---

## B. 下载引擎与协议矩阵

**域结论：** 引擎层是本次移植**质量最高的一块**：aria2 独立进程（避开 GPL 传染）、原生 HTTP、统一的 `IDownloadEngine` 抽象与 `EngineRouter` 路由都设计正确，且已实测通过。但覆盖度只有 HTTP(S) + BT/Magnet 两条线，**HLS、DASH、eD2K、yt-dlp、gallery-dl、curl 协议族、SCP/rsync/NFS、`file://`/`data:`、Metalink、PAC/代理/DNS、多 CDN 故障转移、预分配、预览服务器、站点适配、归档解压全部为 0**。原生 HTTP 也只有单流（清单要求的 work-stealing/慢段抢占没有做）。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| B1 | aria2 引导 / RPC / GID / session / 优雅退出 | `Aria2Bootstrap.swift`、`Aria2RPC.swift` | 🟡 | 已对齐 | 动态回环端口、随机 secret、session 文件、`aria2.shutdown` 与 `engineGid` 持久化/重启认领均已实测；`ProcessRunner` 用 Job Object 兜底子进程树，退出时统一回收。 |
| B2 | 原生 HTTP 分段下载（work-stealing、慢段抢占、TrueSize） | `HTTPDownloadEngine.swift`（101 KB） | 🟡 | 已对齐 | `SegmentHttpEngine`：Range 探测、work-stealing（取未开始段→抢占最慢段尾半段）、慢段抢占（超时/低于 64KB/s 重新入队）、RandomAccess 随机写、完成后 SHA-256 + 全算法校验；通过 Options「常规」的「多段并发下载」开关或 `engine=segment` 启用（对齐 macOS 默认分段）。默认仍为 `NativeHttpEngine`（完整断点续传/限速/按任务代理/Digest/CRC32）。TrueSize 扩容由 `SparseFile.Preallocate` 承担：`FSCTL_SET_SPARSE` + `SetEndOfFile`，扩容瞬时且不落物理簇，非稀疏卷自动回退普通 `SetLength`；实测 256 MB 文件 `sparse:true`、`fsutil sparse queryrange` 无已分配区间，分段下载 4 段 8 MB 端到端 SHA-256 一致；2026-12-09 借鉴 FluxDown `segment_advisor.rs` / MDM `planner.rs` 新增 `SegmentAdvisor` 自适应段数与 4 KiB 对齐切分（实测 8 MB 在 8 核机器由固定 4 段→8 段）；2026-12-09 新增 `SegmentTelemetry` 进程内发布每段 `Start/End/Cursor`，供详情面板绘制真实分段图（含 work-stealing 动态拆分），44 项算法断言全通过。 |
| B3 | HLS（master/media、AES-128、BYTERANGE、live） | `Engines/HLS/` | 🟢 | 已对齐 | `StreamingEngine` 支持 master 选码率、media、MAP、BYTERANGE、AES-128；无 `#EXT-X-ENDLIST` 判定为直播并进入 `FollowLiveAsync` 持续跟播（见 B4），`SAMPLE-AES`/`SAMPLE-AES-CTR` 明确拒绝。 |
| B4 | DASH（SegmentTemplate/Timeline、init+fMP4） | `Engines/DASH/` | 🟡 | 已对齐 | SegmentTemplate（Number/Time/RepresentationID/Bandwidth + SegmentTimeline）、init 与多层 BaseURL 已实测；SegmentBase（sidx 盒真实字节解析）、SegmentList（Initialization/SegmentURL）已实现并有 CLI `dash-parse-segmentbase`/`dash-parse-segmentlist` 实测。**HLS 直播跟播已实现**（`FollowLiveAsync`：无 `#EXT-X-ENDLIST` 时每 4 秒轮询 media playlist，按 URL 去重追加新分片，ENDLIST 或取消时收尾，对齐 macOS `startLivePoll` 的轮询录制模型），已用滚动增长的本地直播源实测（首屏 3 段 + 追加 6 段、顺序正确）。DRM：macOS 同样没有 CDM 解密路径，Windows 侧对 DASH `ContentProtection` 识别 Widevine/PlayReady/ClearKey/FairPlay 后明确拒绝，对 HLS `SAMPLE-AES`/`SAMPLE-AES-CTR` 也明确拒绝（此前会静默返回密文产出坏文件，已修）。 |
| B5 | eD2K（MD4、分块哈希、TCP 客户端） | `Engines/ED2K/` | 🟡 | 已实现（托管核心） | `Ed2kSupport.cs`：托管 MD4（含自校验）、9500KiB 分块哈希、`ed2k://` 解析/构造、eD2K TCP 引擎（HELLO/LOGIN/FILE_REQUEST/FILE_DATA 等）并接入 `EngineRouter`；CLI `ed2k-md4-selftest`、`ed2k-hash`、`ed2k-parse` 实测通过。新增 `ed2k-probe`（连接服务器 + 登录握手诊断）：本机网络是透明代理（连 `192.0.2.1` 保留地址都显示可连），TCP 能建立但收不到握手，**真实服务器路径仍未能实测**；文件传输另需可用 peer。 |
| B6 | curl 协议族（FTPS/SMB/SMBS/TFTP/RTSP/IMAP…） | `CurlEngine.swift` | 🟡 | 已对齐 | `SystemCurlEngine` 接入 `EngineRouter`，调用系统 `curl.exe` 覆盖 FTP/FTPS/SFTP/SMB/SMBS/TFTP/Gopher/RTSP/IMAP/POP3/SMTP/LDAP/MQTT；CLI `curl-probe`/`curl-download` 实测。SFTP 取决于系统 curl 是否带 libssh2。 |
| B7 | SCP / rsync / NFS / AFP | `SystemTransferEngine.swift` | 🔴 | 已实现（scp/rsync） | `ProtocolSupport.cs` `ScpRsyncEngine`：`ArgumentList` 严格拼接调用系统 `scp` / `rsync -av --partial --progress`，支持 `scp://`、`rsync://`、`user@host:path`；NFS/AFP 挂载辅助可用时调用、缺失时明确报错。本机无 rsync/scp 服务器，未实测传输。 |
| B8 | `file://` 分块复制、`data:` 解码 | `Engines/Local/LocalEngine.swift` | 🟢 | 已实现 | `ProtocolSupport.cs` `LocalFileEngine`：`file://` 解码分块复制（可配块大小、进度、冲突策略）、`data:` URI（base64/percent）落盘；CLI `local-copy`（含 SHA-256）、`data-decode` 实测通过。 |
| B9 | yt-dlp / gallery-dl | `Engines/YtDlp/`、`Gallery/` | 🟡 | 已实现 | `ExternalToolEngine`：可配置路径/PATH 查找，yt-dlp 解析 `--progress-template`，gallery-dl 按新增文件大小汇报；缺失时明确失败。已用真实二进制实测。 |
| B10 | BT / Magnet / Metalink | aria2 `addTorrent`/`addMetalink`/`addUri` | 🟢 | 已对齐 | BT/`.torrent`/Magnet 与本地/URL `.metalink`（`addMetalink` + `followedBy` GID 派生）均已用真实文件实测。 |
| B11 | 专用链、WebDAV(S)、IPFS、S3 SigV4、播放列表 | `Protocols/` | 🟢 | 已实现 | `ProtocolSupport.cs`：`SpecialLinkResolver`（thunder/flashget/qqdl/magnet）、`WebDavClient`（PROPFIND/GET）、`S3Signer`（SigV4 官方向量自校验通过）、`PlaylistImporter`（m3u/pls/xspf）、`IpfsResolver`；CLI `special-link`、`webdav-list`、`s3-sign`、`s3-selftest`、`playlist-parse`、`ipfs-resolve` 实测通过。 |
| B12 | PAC 解析与 `FindProxyForURL` | `PACResolver.swift` | 🔴 | 已实现 | `PacResolver.cs`：Node.js 子进程执行 PAC 脚本 + node 缺失时的内置精简解释器回退（shExpMatch/isInNet/dnsDomainIs 等），DIRECT/PROXY/SOCKS 结构化解析；CLI `pac-resolve`（node 引擎）实测 PROXY 与 SOCKS5 两种决策。 |
| B13 | 代理路由、DNS（DoH/DoT）、多网卡绑定 | `ProxyRouter`/`DNSConfig`/`NetworkInterfaces` | 🟡 | 已对齐 | `NetworkSupport.cs`：`ProxyRouter`（规则持久化）、`DnsResolver`（RFC8484 DoH + SslStream DoT，A/AAAA）、`NetworkInterfaces` 枚举、`CreateBoundSocket`。**DoH 与 DoT 均已真实外网实测**（1.1.1.1 解析 example.com）。DoT 修了两个问题：① 传 IP 时 `TargetHost` 会把 IP 字面量塞进 SNI，DoT 服务器直接断开（EOF），现改为 IP 场景不发 SNI，并用回调校验证书链 + SAN 中确实包含该 IP；② 读取失败前会先做一次握手确认。 |
| B14 | 多 CDN 故障转移、主机健康度 | `MirrorSelector.swift` | 🟢 | 已实现 | `MirrorSupport.cs`：`HostHealthStore`（成功/失败计数、错误率、冷却、持久化）+ `MirrorSelector`（健康度/延迟/权重排序）+ `MirrorHttpEngine`；CLI `mirror-health`、`mirror-select` 实测通过。 |
| B15 | 校验和、服务器摘要、完成尺寸策略、磁盘守卫 | `Engines/Shared/` | 🟡 | 已对齐 | `IntegritySupport` + `ChecksumVerifier`：`crc32/md5/sha1/sha256/sha384/sha512`（CRC32 为 IEEE 802.3，已用 zlib 向量核对）；spec 接受 `algorithm:hex` 与裸 hex，归一化 crc-32/sha-256 等别名。RFC 3230 `Digest` 头已接入原生引擎下载流程（异步多算法）；磁盘守卫 `DiskGuard`、完成尺寸策略 `SizePolicy` 已接入。`checksum-verify`/`integrity-digest`/`integrity-disk`/`integrity-size` CLI 实测。 |
| B16 | 分段装配器（有界并发、有序落盘、段级续传、令牌桶） | `SegmentAssembler.swift` | 🟢 | 已实现 | `SegmentAssembler.cs`：HTTP Range + 有界并发（SemaphoreSlim）、预分配随机写、`.siphon-parts` 段级续传、`TokenBucket` 限速、MD5/SHA256 校验；CLI `segment-download` 对本地 Range 服务器实测 4 段并发 + 限速，SHA-256/MD5 一致。 |
| B17 | 外部进程执行器（防管道死锁、统一回收） | `ExternalRunner.swift` | 🟡 | 已对齐 | `ProcessRunner.cs`：异步泵读 stdout/stderr 防死锁 + Job Object 统一回收子进程树；`Aria2Bootstrap` 异步读日志，`ExternalToolEngine`/curl/PAC/插件宿主共用 runner。 |
| B18 | 边下边播预览服务器（Range 回环） | `PreviewServer.swift` | 🟡 | 已实现 | `PreviewServer.cs`：回环 HTTP 服务、Range 206/Content-Range、HEAD、MIME 推断、单文件 token 防目录穿越；CLI `preview-start`/`preview-stop` 实测返回 token URL。 |
| B19 | UPnP / NAT-PMP 端口映射 | `PortMapper.swift` | 🟢 | 已实现（未实测路由器） | `PortMapper.cs`：SSDP M-SEARCH + 设备 XML + SOAP AddPortMapping/DeletePortMapping，NAT-PMP UDP 53541 真实包实现；无路由器响应时明确失败。本环境无可用 UPnP 网关，协议路径未实测。 |
| B20 | 远程 ZIP 尾部目录 / 包解析 | `RemoteZIPReader.swift`、`Package/` | 🟢 | 已实现 | `RemoteZip.cs` `RemoteZipReader`：Range 读取 EOCD（含 ZIP64 定位）、central directory 解析、按条目 Range 解压（deflate/store）、zip slip 防护；CLI `remote-zip-list`、`remote-zip-extract` 对本地服务器实测通过。 |
| B21 | 站点适配（GD/Mediafire/Rapidgator 等） | `SiteAdapters/` | 🟢 | 已对齐 | `SiteAdapters.cs`：Google Drive、Mediafire、Rapidgator、Dropbox、OneDrive、直接链接兜底 + `SiteAdapterRegistry`。**Mediafire 真实页面已实测通过**：站点现在会直接 302 到文件本体，原来的「只解析 HTML 找 downloadButton」会误报「未找到链接」，现改为先看响应类型——非 HTML 即认定最终地址就是直链并取 `Content-Disposition` 文件名（实测拿到 `FWG Sample.pdf`、15083230 字节），Rapidgator 同步同一处理。 |
| B22 | 归档解压/测试/修复、自动归类 | `ArchiveManager.swift` | 🟡 | 已实现 | `ArchiveSupport.cs` `ArchiveManager`：zip（System.IO.Compression）/tar 系（内置）/7z/rar（外部 7z）、CRC 测试、7z 修复、按扩展自动归类、zip slip 防护；CLI `archive-list`、`archive-test`、`archive-extract`、`archive-classify` 实测通过。 |

**协议矩阵实况：** 可下载 `http/https/ftp/ftps/magnet/torrent`，`sftp` 仅在 aria2 构建包含 libssh2 时可用；其余清单协议均不可用。`metalink`、`ed2k` 会被识别但落到错误的引擎上，属于「看起来支持、实际报错」的坑（见第 6 节）。

---

## C. 任务、队列与策略

**域结论：** 五态状态机、并发调度、优先级、暂停/恢复、批量操作、速度采样都是真实实现，任务状态机（C2）是全部 96 项里最完整的一项。**但策略层几乎全空**：限速只是存了字符串没生效、队列只有名字没有队列语义、自动归类只做分类计数不移动文件、空闲检测/每小时限额/完成动作/音效/调度/防休眠/Webhook/剪贴板/网络感知/崩溃防护/自动更新/本地 API ACL/MDXP/UA 探测/Debrid 全部未做。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| C1 | `tasks.json` 原子写 + `.bak` 回滚 + 崩溃恢复 | `DownloadStore.swift`（124 KB） | 🟢 | 已对齐 | P0 已补 `.bak` 双份回滚与损坏文件 `.bad-时间戳` 保留。 |
| C2 | 五态状态机 | `MDM/ProductStatus.swift` | 🟢 | 已对齐 | `DownloadState` 与 queued/downloading/stopped/complete/error 一一对应，REST 与 UI 文案一致。 |
| C3 | 命名队列、并发/顺序、优先级、时段窗口 | `QueueManager.swift`、`TaskPolicy.swift` | 🟢 | 已对齐 | `Queue` 字段、`GlobalConcurrent`、`Priority`（调度排序）生效；每队列并发上限 / 顺序模式 / 时段窗口（`QueuePolicies`）已在 `Schedule()` 按队列策略调度；分类树选中 Queues 时展开队列子节点（A4）。 |
| C4 | 令牌桶限速（全局/单任务/乌龟）+ aria2 转发 | `SpeedLimitController.swift` | 🟢 | 已对齐 | P0 已让原生引擎节流、aria2 传 `--max-overall-download-limit`/`changeGlobalOption`；实测 8 MB @1 MB/s。 |
| C5 | 「仅在使用电脑时限速」 | `CGEventSource` 空闲检测 | 🔴 | 已实现 | `IdleMonitor` 使用 `GetLastInputInfo`；空闲达阈值切到空闲限速，输入恢复后还原；Options 与 `/automation` 可观测。 |
| C6 | 每小时 N MB 限额、整点恢复 | 纯逻辑 | 🟢 | 已实现 | 按任务 Downloaded 增量累计；超限暂停活动任务，整点恢复仅限配额暂停集合；实测 1M 配额触发并恢复。 |
| C7 | 自动归类到 6 类目录（图片落 General） | `CategoryStore.defaultBuiltins`、`MDMCategory.categorize` | 🟢 | 已对齐 | 完成后真实移动到 `Documents/Music/Video/Programs/Compressed/Torrents/General` 并更新 `destination/category`；实测 `report.pdf → Documents`。macOS 侧无「图片」目录，Windows 若要保留 7 类属自有扩展。 |
| C8 | 完成动作：打开/睡眠/关机/退出 | `osascript` | 🔴 | 已对齐 | 打开文件、打开文件夹、退出，以及 `SetSuspendState` 睡眠、`shutdown /s /t 30` 关机（可 `shutdown /a` 取消）均已实现。 |
| C9 | 完成事件音效（四事件） | `NSSound` | 🔴 | 已对齐 | `EventSoundPlayer` 四类事件（complete/error/queueDone/appStart）各可配 .wav；缺省回退为可区分的四种 `MessageBeep`。 |
| C10 | Scheduler（一次性/每日/启动、停止时间、重试、唤醒恢复） | 时段判断 + RTC | 🟡 | 已实现 | 每日窗口（可跨午夜）、一次性、启动时启动；休眠通过 tick 间隔检测补判定；Options 调度器页与 `/automation` 状态真实可用。 |
| C11 | 防休眠 | `IOPMAssertion` | 🔴 | 已对齐 | 有活动下载时 `SetThreadExecutionState(ES_SYSTEM_REQUIRED)`，空闲释放。 |
| C12 | Webhook（JSON POST + HMAC-SHA256 + SSRF 防护） | `WebhookManager.swift` | 🟢 | 已实现 | `WebhookNotifier`：HMAC 签名、仅 http/https、连接阶段拒绝回环/私网/链路本地/CGNAT；`/webhook/test` 已实测拒绝本地目标、公网 200。 |
| C13 | 剪贴板链接监听（中文标点切分） | `NSPasteboard.changeCount` | 🟡 | 已对齐 | 按需「从剪贴板添加」与 Link Grabber（中文标点切分）；`DispatcherTimer` 1.5 秒后台轮询监听，可选自动加入任务，Options 可启停。 |
| C14 | 网络感知（断网暂停/恢复、计费网络） | `NWPathMonitor` | 🔴 | 已对齐 | `NetworkChange.NetworkAvailabilityChanged` 断网暂停、恢复后继续此前任务；计费网络未区分。 |
| C15 | 崩溃防护、2 MB 轮转日志、冻结看门狗 | signal + `os_log` + `sample` | 🟡 | 已实现 | 日志轮转 + UI/AppDomain 异常 + `UiWatchdog`（1 秒心跳、30 秒阈值、`freeze-*.txt` 线程/句柄/IPC 快照、恢复日志）；已用 `SuspendThread` 实测。 |
| C16 | 自动更新（feed + SHA-256 + 签名校验 + 自替换） | `UpdateChecker.swift` | 🟡 | 已实现 | `AutoUpdater.cs` `UpdateChecker`：默认源为 GitHub Releases（`releases/latest`，资产 `digest` 授权，403/429 回落 `releases.atom`），可选自定义 JSON feed（`source=feed`，强制 Ed25519）或关闭；SHA-256 校验、RSA 验签、自替换 `.cmd` 脚本与回滚齐备；CLI `update-check`/`update-install`/`update-source`/`update-parse-release` 实测。真实安装需发布带 `.exe` 资产与摘要的版本。 |
| C17 | 本地 API 令牌：`0600`、目录 `0700`、常量时间比较 | POSIX 权限 + `SecRandomCopyBytes` | 🔴 | 已对齐 | 令牌/数据目录 ACL 仅当前用户；Options 本地接口页提供令牌显示与轮换。 |
| C18 | MDXP 远程设备 JSON-RPC 桥 | `MDXPBridge.swift` | 🟢 | 已实现 | `MdxpBridge.cs`：JSON-RPC 2.0，status/tasks.list/add/pause/resume/remove/config.get/set，支持进程内 `DownloadManager` 与回环 API 两条路径；CLI `mdxp-call` 实测 status 返回 `mdxp/1`。 |
| C19 | 默认浏览器 UA 探测 | LaunchServices/plist | 🟡 | 已实现 | `BrowserUserAgent.cs`：UserChoice ProgId + App Paths + 版本资源，输出 defaultBrowser/UA/engine/version；CLI `browser-ua` 实测识别 Microsoft Edge 158（Blink）。 |
| C20 | Debrid 5 家直链解锁 | HTTP + 钥匙串 | 🟢 | 已实现（未实测真实账号） | `DebridService.cs`：Real-Debrid/Premiumize/AllDebrid/TorBox/Debrid-Link 的 addMagnet/unlock/status/list，API key 支持参数与 owner-only `debrid-keys.json`；CLI `debrid-providers` 实测。真实解锁需有效账号 API key。 |

---

## D. 浏览器扩展、本地接口与自动化

**域结论：** 「本地接口 + 网关」这条链是完整的：17801 的端点集合与安全模型、stdio 帧协议、自动拉起、令牌回读都能用。但**扩展本体没有随 Windows 版分发**（没有 MV3 资源、没有 51 个 locale、没有目录同步），D4 只注册了 Chrome/Edge 两个浏览器，MCP、远程 HTTPS、Click'n'Load、JS 插件宿主、单实例/URL scheme 全部未实现。另外 CLI 有 6 个子命令打到了服务端不存在的端点，属于半成品。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| D1 | 本地控制接口 `127.0.0.1:17801` 七组端点 | `NativeMessagingServer.swift:72-149` | 🟡 | 已对齐 | `/ping /tasks /tasks/{id} /add /browser/add /rules /act /recent /schema` 全部实现；绑定回环、Host 校验防 rebinding、除 `/ping` 外 Bearer、无 CORS。 |
| D2 | MCP Server `17802/mcp`（7 工具 + server card） | `MCPServer.swift` | 🟡 | 已实现 | `McpServer`：JSON-RPC 2.0、Bearer 与 17801 共用、`initialize/tools/list/tools/call/ping`；7 工具真实操作 `DownloadManager`；`GET /mcp/card`。已实测。 |
| D3 | Native Messaging stdio 网关 | `macos/Sources/SiphonNM` | 🟢 | 已对齐 | 4 字节小端长度帧、`{type:...}` 与 MDM 扁平两种交接、应用未启动时自动拉起。 |
| D4 | 网关安装/修复 10 种浏览器 | `NativeMessagingHostInstaller.swift:137-411` | 🔴 | 已实现 | `NativeMessagingRegistrar` 在应用启动时自愈：按实际安装情况写 Chrome/Chrome Beta/Canary/Edge/Brave/Chromium/Vivaldi/Opera/Firefox/Zen/LibreWolf/Waterfox 的 HKCU 键；清单 `path` 为绝对路径、无 BOM；Chromium 系写 `allowed_origins`，Gecko 系写 `allowed_extensions`。`register-native-messaging.ps1` 保留为手动入口。 |
| D5 | 扩展目录同步（Chromium/Firefox + `.xpi`） | `~/Library/Application Support/Siphon/BrowserExtensions/` | 🔴 | 已实现 | `BrowserExtensionInstaller` 启动时写 `%LOCALAPPDATA%\Siphon\BrowserExtensions\{Chromium,Firefox}` 并生成 `SiphonExtension.xpi`；源为 `macos/Resources/BrowserExtension`（与 macOS 同一份）。 |
| D6 | 扩展规则握手（文件类型/排除站点/最小体积/按浏览器接管） | `BrowserCaptureRules.swift` | 🟢 | 已对齐 | `/rules` 与 `hello` 握手返回文件类型/排除站点/最小体积；`excludedSites`/`captureExtensions`/`captureMinSize` 参与接管判断，命中排除站点返回 403 `site_excluded`。Options 新增「文件类型」页，用分组标签网格维护三类规则，扩展无需重启。 |
| D7 | 扩展 popup / 视频浮钮 / 早期拦截 / 右键六类 / 批量 4 路 | Manifest V3 资源 | 🟢 | 已对齐 | Windows 直接复用 `macos/Resources/BrowserExtension`（与 macOS 同一份）：`downloads.onCreated` 接管 + `chrome.downloads.cancel`、Native Messaging 优先 / HTTP 回退、`page.js` 视频浮钮与媒体嗅探、右键菜单、批量限流；失败原因按 `no-ytdlp`/`unnamed`/`not-running`/`unauthorized` 分类。原先的 `windows/browser-extension` 分支缺 `downloads`、`nativeMessaging` 与 manifest `key`，装上也无法接管，已移除。 |
| D8 | 51 个 `_locales` | `_locales/**` | 🟢 | 已实现 | 随 `macos/Resources/BrowserExtension/_locales` 一并分发，51 种语言；`default_locale=en`，popup/右键/menu 文案全部走 `chrome.i18n`，缺失键回退英文。 |
| D9 | Automation API（Bearer、Idempotency-Key、错误码、`/schema`、SSE） | `Automation/` | 🟡 | 已实现 | Bearer、`/schema`、统一 `{ok,code,error}`；`Idempotency-Key` 对 `/add` 与 `/browser/add` 做 60 分钟幂等（同键同体回放、异体 409 `idempotency_conflict`）；`GET /events` 为 SSE，推送 `ready`/`tasks` 帧并 15 秒心跳。 |
| D10 | CLI 30 子命令、退出码 0/1/2/3/4 | `macos/Sources/SiphonCLI` | 🟢 | 已对齐 | 已实现 30 命令与 5 档退出码；`torrents`/`torrent-info`/`torrent-select`/`video-info`（yt-dlp 解析视频页）/0.6.2 `torrent-seed` 可用。`torrent-recheck` 按 aria2 `check-integrity=true` + unpause 真实实现；`torrent-rename` 对齐 macOS aria2 后端「不支持时返回 upstream_failure」语义（非 501）。 |
| D11 | 远程 HTTPS 控制（自签证书、指纹、8 位配对、Web 页面） | `RemoteControlServer.swift` | 🔴 | 已实现 | `RemoteControl.cs` `RemoteControlServer`：CertificateRequest 自签证书（owner-only 存储）、8 位配对码、token 鉴权、内嵌任务管理 Web 页、指纹展示；CLI `remote-start`/`remote-status`/`remote-stop` 实测启动返回 URL/指纹/配对码并正常停止。 |
| D12 | Click'n'Load 2（9666，AES-128-CBC） | `CnLService.swift` | 🟡 | 已实现 | `ClickNLoadServer`：只绑定回环、Host 校验、AES-128-CBC/SHA256 口令派生 + MD5 兼容、表单/文本/JSON、去重、明文拒绝；Options 可启停；已用 AES 脚本实测。 |
| D13 | JS 插件宿主 | `PluginHost.swift` | 🔴 | 已实现 | `PluginHost.cs`：Node.js 子进程 + JSON-RPC over stdio，插件目录/manifest/权限校验、超时与崩溃重启、桥接 log/config/http API；CLI `plugin-install`、`plugin-call`、`plugin-list` 实测 demo 插件安装与调用成功。 |
| D14 | 单实例 / URL scheme / IDM 参数 / 命令行转发 | 见 A19/A20 | 🔴 | 已实现 | 命名 Mutex + 命名管道转发、`siphon://` 六动作、IDM `/d /p /n /startup` 均已实测，见 A19/A20。 |

---

## E. 主题、缩放与 i18n

**域结论：** 主题系统只做到「角色 Brush + 明/暗/高对比」。清单里的 10 套内置主题、自定义主题导入、100–200% 缩放、87 种语言、51 个扩展 locale 全部未做；图标用 Segoe Fluent 顶替 SF Symbols 是可接受替代，但 21 个角色图标没有成套实现。

| # | 功能 | macOS 依据 | 可移植性 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|---|
| E1 | 22 个 `MDMRole` 角色色板 | `ThemeSystem.swift:8-17,125-145` | 🟢 | 已对齐 | `ThemeManager.BuildRoles` 将 macOS 22 个 MDMRole 一一映射为 `MDMRole*Brush`（listBackground/listRow/selectionFocus/caption/meterFill/groupLine/surfaceRaised…），全部主题共用；`CustomTheme` 的 role map 接受 macOS 角色原名（listbackground/selectionfocus/meterfill 等），导入零翻译。 |
| E2 | 10 套内置主题 + Custom | `ThemeSystem.swift:19-28,178-253` | 🟡 | 已实现 | `ThemeManager` 提供 Siphon/Classic/Native/Metro/Adwaita/Breeze/Luna/Aero/Aqua/Emerald + Custom，明暗模式独立，写入 config；Custom 由 E3 导入后生效。 |
| E3 | 自定义主题导入（role map、Base16、pywal） | `MDMCustomThemeParser` | 🟢 | 已实现 | `CustomThemeStore` 解析 role map JSON、Base16 JSON/YAML 与 pywal colors.json，归一化为角色色板写入 `custom-theme.json`；Options 外观页可文件导入/移除，`siphon theme-import <file>` 可 CLI 导入。 |
| E4 | 明暗跟随系统 / 强制明暗 | `NSApp.appearance` | 🟡 | 已对齐 | 默认跟随系统，标题栏三档切换（作用在 `RootLayout.RequestedTheme`）。 |
| E5 | 界面缩放 100–200%（字体与行高同步） | `MDMThemeStore.scale`、`MDMThemeStore.scaled(_:)` | 🟡 | 已对齐 | 100–200% 缩放；`ThemeManager.ApplyMetrics` 独立建模正文/标题行高、控件/行/导航项高度（`SiphonMetric*`），随 UiScale 同步；字号按基准值缩放，重启保持。 |
| E6 | 87 种语言、TSV 目录、英文回退、RTL | `I18n.swift:21-49,93-127` | 🟢 | 已实现 | `Localization.cs` + `windows/Resources/i18n`（全部 TSV 已随包）：多目录查找、BCP47 回退、缺键英文兜底、RTL 检测（`locale-set ar` 实测 rtl=true）；主窗口导航与选项外观页已接入，RootGrid FlowDirection 随语言切换。 |
| E7 | 扩展 51 个 locale | `macos/Resources/BrowserExtension/_locales` | 🟢 | 已实现 | 见 D8；`.xpi` 内实测 51 个 `_locales/*/messages.json`。 |
| E8 | 21 个角色图标 / 菜单栏图标 | SF Symbols | 🟡 | 已对齐 | `GlyphMap` 统一分类/角色→Fluent 字形映射（对应 macOS 11 个 MDMCategory symbolName + 扩展名映射），主导航/任务行/详情页共用；`TrayIcon` 明暗双版托盘图标 + 状态文字。SF Symbols 无 Windows 等价物，用 Fluent 字形替代。 |
| E9 | 玻璃/材质 | `Views/Glass.swift` | 🔴 | 部分实现 | `MaterialManager` 提供四档材质：mica / acrylic / **glass** / solid，设置页「外观」可切换并即时生效、写入 `config.json` 的 `material`。glass = 亚克力背景 + 自绘高光叠层（斜向白色渐变 + 顶部 1px 亮边）。已用逐像素比对实测：mica 与 solid 有 18.5% 像素差异，确认 `SystemBackdrop` 真实生效。**仍缺系统合成器级别的折射与透镜效果**（无公开 API），故保留部分实现。 |
| E10 | 无障碍（动态字号、VoiceOver 标签） | SwiftUI accessibility | 🟡 | 已对齐 | `AccessibilityFont` 跟随 Windows 系统文本大小（UISettings.TextScaleFactorChanged 实时跟随）或独立 100–200% 微调，与 UiScale 相乘；高对比主题字典；主窗口/选项/进度窗关键控件均有显式 `AutomationProperties.Name`，RTL 随语言切换。 |

---

## F. 存储、日志、发布与沙盒

**域结论：** 数据目录与任务持久化可用，但**日志、单实例、自动更新、代码签名、安装包**五项工程化能力为 0，意味着当前只能算「开发机可运行」，还不是可分发形态。另外清单写的 `SIPHON_DATA_DIR` 覆盖并未实现。

| # | 功能 | macOS 现状 | 状态 | Windows 现状与缺失点 |
|---|---|---|---|---|
| F1 | 数据目录 | `~/Library/Application Support/Siphon` | 已对齐 | 支持 `SIPHON_DATA_DIR` 覆盖，首次创建收紧 ACL。 |
| F2 | 任务持久化 | `tasks.json` 原子写 + `.bak` | 已对齐 | 原子写 + `.bak` 回滚 + `.bad` 备份。 |
| F3 | 断点续传 sidecar | `.mdm.part` / `.mdm.json` | 已实现 | 单流 `.siphon-part` 续传 + 完成元数据 `.siphon.json`；分段续传 `.siphon-parts`（段级），并额外写出 macOS `Sidecar.path` 兼容的 `<目标>.siphon-meta`（version/total/etag/lastModified/resumeAttempts/parts/completed），两边工具可互读续传进度；2026-12-09 借鉴 gopeed `extractIfRangeValidator` / HyperDM `matches_remote` 新增 `ResumeValidator`：强 ETag 优先、弱 ETag 阻断日期回退、续传前 1 字节 If-Range 探测、资源版本变化时丢弃 part 全量重下（端到端实测通过）。 |
| F4 | 日志（2 MB 轮转） | `~/Library/Logs/Siphon/siphon.log` | 已对齐 | `SiphonLog` 写入 `%LOCALAPPDATA%\Siphon\logs\siphon.log`，2 MB 轮转。 |
| F5 | 单实例锁 | `flock` | 已对齐 | P0 已完成命名 Mutex + 命名管道转发。 |
| F6 | 打包 | `.app` + DMG | 已对齐 | unpackaged self-contained 可直接跑；`installer/Siphon.wxs` + `build-installer.ps1` 实跑产出 **`build/installer/output/Siphon-0.6.2-x64.msi`**（74.8 MiB，per-user，zh-CN，Version 0.6.2，UpgradeCode `23359D51-…` 稳定，606 个文件含 aria2 与 93 个 i18n 文件）。已完成真实 msiexec 回归：干净安装 / 同版本重装 / `/famus` 修复 / 卸载全部通过，卸载后安装目录、ARP、快捷方式清除而用户数据保留。修掉两处打包缺陷：脚本缺 UTF-8 BOM 导致 PowerShell 5.1 解析中文报错；`macos/Resources/i18n` 未打包导致安装版文案退化成资源键名。**已知限制：从 0.5.0 升级需先卸载**（那版程序集是 1.0.0.0，MSI 拒绝降级覆盖，详见 README）。桌面快捷方式默认创建、登记 `App Paths`、卸载项带 `InstallLocation`，见 README「安装包回归」；2026-12-09 修复脚本取 PRI 时可能命中普通 build 旧资源、导致 XAML 改动不进安装包的缺陷（改按 `LastWriteTime` 取最新），最终产物 75.2 MB、SHA256 `377A618EDD9D2CCF228778E012763FA1B5B1079E39CBCDCDE96274DE567F587B`，同版本重装实测 DLL 与 PRI 均被覆盖。 |
| F7 | 签名 | Developer ID + notarize | 已实现（基础设施） | `SigningSupport.cs`：signtool 检测（本机 10.0.26100）、`sign-file`（SHA256 + RFC3161 时间戳）、`sign-verify`（/pa）、RSA SHA256 分离签名验证（供更新用）；CLI `sign-status` 实测列出证书。真实 Authenticode 签名仍需代码签名证书。 |
| F8 | 沙盒 | 默认关闭 App Sandbox | 已对齐 | unpackaged 完整信任，语义上与 macOS「关闭沙盒」一致（未采用 MSIX 容器）。 |
| F9 | 自动更新 | 自研 feed + 签名校验 | 已实现（同 C16） | `AutoUpdater.cs` 与 `SigningSupport.cs` 组合覆盖 feed/校验/验签/自替换/回滚，见 C16。发布与签名证书属外部条件。 |
| F10 | 权限 | 文件/网络/钥匙串/自动化 | 已对齐 | 纯用户态权限：文件/网络访问、DPAPI 凭据、本地 API ACL 已实现。睡眠/关机在调用前**启用 `SeShutdownPrivilege`**（该特权默认禁用，不启用时部分机器直接 `ERROR_PRIVILEGE_NOT_HELD`），失败原因写入 `SystemIntegration.LastPowerError` 并按 Win32 错误码翻译（5/1300/1314 分别提示拒绝访问、特权未分配、权限不足）；关机用 `shutdown.exe` 并短暂等待捕获立即失败。设置页「完成动作」显示当前是否提权。组策略层面的限制无法绕过，但行为与提示已与 macOS 同级。 |

---

## 6. 需要优先修正的「半成品」

> 本节是 2026-12-04 的审计快照。限速、冲突策略、Metalink 分片、eD2K 错误路由、aria2 GID
> 认领、令牌 ACL、`.torrent` URL 路由与 CLI 404（`/torrents*`、`/torrent/*`、`/video/info`
> 服务端路由已存在，未实现项返回 501/退出码 3）均已在 P0/P1 修复（见 README）；SQLite
> 描述差异仍保留，作为后续清理项。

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
