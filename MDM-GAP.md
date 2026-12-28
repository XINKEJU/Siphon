# Siphon × Mister Download Manager 差距清单与重写里程碑

> 基准：MDM `0.5.2`（Rust/egui，27.5 万行，16 crate，GPL-3.0）· Siphon 当前 `main`（Swift/SwiftUI，46,023 行 Swift + 5,989 行测试，MIT）
> **2026-12-29**：Windows 版对 MDM 0.6.1 的逐行核对见 [windows/MDM-GAP-VERIFIED.md](windows/MDM-GAP-VERIFIED.md)，该轮两轮回填后 Windows 缺失项已清零；本文按 0.5.2 建立、以 macOS 为主，行状态不再随 Windows 批次更新。
> 口径：只列**可验证的事实**；「MDM」列均指 `../misterdownloadmanager-main/` 下的代码/文档；「Siphon」列均指本仓库。
> 图例：✅ 已对齐 · ⚠️ 有实现但不达标/半成品 · ❌ 缺失 · — 平台不适用或建议不做
> 优先级：**P0** 不补齐就不算「遵照 MDM」的核心 · **P1** 高频体验 · **P2** 长尾/生态

---

## 0. 结论（先看这里）

1. **不建议推倒重来。** Siphon 与 MDM 的技术栈（SwiftUI vs egui 自绘）没有任何可复用代码，但 Siphon 的下载核心、macOS 集成、浏览器网关、自动化接口已有大量 MDM 没有的资产（HLS/DASH 原生、eD2K、WebDAV/S3/IPFS、SCP/rsync/NFS、Metalink、边下边播、Webhook、JS 插件、RSS、Quick Look、Dock 进度、通知动作……）。
2. **「完全遵照」的正确形态 = 产品契约级对齐 + 能力补齐**：MDM 的窗口/菜单/对话框/选项/状态机/文件布局/自动化协议全部对齐，底层保留 Siphon 原生实现，并保留 Siphon 超出 MDM 的能力。
3. **体量估算**：矩阵共 167 个对比项，已回填行统计为 ✅≈92、⚠️≈38、❌≈31，另有 6 项标注「不做」、1 项平台不适用。2026-12-13 刷新：D8 账户（钥匙串 + 逐家实测）、D9 音效（逐事件播放）经核对为已实现，H12 多文件重命名、H8 Blocklist 改记为「不做」；D12/L6 的远程 HTTPS 存根已删除；H6 全局上传限速、H7 每任务上传限速经核对为已实现。2026-12-12 刷新：B4 事件流、B7/H4 BT 五标签页、D4 失败重试、H5/H10/H11 BT 做种/顺序/校验、K16/O5/O10 版本与更新器均已落地，N6 键集 671 → 663（删除死代码带走的 8 个孤立键），2026-12-13 设置页统一设计累计新增 34 个键 → 697。2026-12-01 审计项中 N7/E18/F3/F4/F9/I1/I2/K15 仍按原状态保留；用户已明确签名公证与 Safari 扩展不做，远程 HTTPS 降为 P2。全部对齐剩余项约 **30–50 人日**（单人 + AI 辅助）。
4. **三个硬约束需要先定**：
   - **许可证**：MDM 是 GPL-3.0。抄代码 → Siphon 必须 GPL；按行为 clean-room 重写 → 可保留 MIT。推荐后者。
   - **零依赖**：torrent 完整对齐、browser-like TLS 指纹这类能力，Swift 系统框架做不到 MDM 的程度；要么接受「aria2 上限内的对齐」，要么捆绑 Rust/C 辅助二进制（引入第三方与许可问题）。
   - **分发**：Developer ID 签名/公证需要你的账号决策（已定不做）；Safari 扩展需 $99/年 Apple 开发者账号，已定不做。

---

## 1. 总体对比

| 维度 | MDM | Siphon | 差距定性 |
|---|---|---|---|
| 技术栈 | Rust + egui 自绘 + winit/wgpu，跨平台 | Swift 6.4 + SwiftUI/AppKit，macOS 原生 | 不可移植，只能行为对齐 |
| 规模 | 274,534 行 Rust | 46,023 行 Swift（252 文件）+ 5,989 行测试（38 文件） | — |
| 许可 | GPL-3.0-or-later | MIT（aria2 独立进程调用） | 代码借用会传染 GPL |
| 平台 | Windows 主力 / Linux 完整 / macOS experimental | macOS 14+，26+ Liquid Glass | Siphon 平台更深 |
| 下载内核 | 自研 Rust 引擎（probe/planner/稀疏盘/resume/修复）+ librqbit | 自研 Swift NativeHTTP + aria2 RPC + 9 引擎 | 各有胜负 |
| 协议广度 | HTTP/FTP/FTPS/Torrent/视频(yt-dlp)/图库(gallery-dl)/CnL | MDM 全部 + HLS/DASH/eD2K/WebDAV/S3/IPFS/SCP/rsync/NFS/SMB/Metalink | **Siphon 更广** |
| UI 形态 | IDM 式单窗 + 每任务进度窗 + 12 页 Options | 原生三栏 + 单进度面板 + 12 页壳（半成品） | 结构需大改 |
| 自动化 | CLI + Automation API(JSON Schema) + MCP(7) + 远程 HTTPS + headless | CLI(29) + REST(/schema/幂等) + SSE + MDXP + MCP(7) + server card + siphon:// | 缺远程 HTTPS/页面与 headless |
| 国际化 | 87 语言 + RTL + CLDR 数字 | 92 语言 TSV（+ manifest）× 697 key + 三语人工审校 + RTL + audit 棘轮（状态见 N 组，2026-12-12 刷新） | 键已齐；未覆盖字面量 917 条（基线 981），见 `tools/i18n/audit.py` |
| 扩展 | 3 平台 manifest + 51 locale + 视频浮钮 + 页面脚本 | Chromium/Firefox + 三页 popup + 视频浮钮 + 页面早期脚本 | 中等差距 |
| 测试/发布 | CI + labserver 基准 + 安装器矩阵 + 崩溃报告 | verify.sh 34 步 + DMG + 未签名 | 发布链路弱 |

---

## 2. 逐项差距矩阵

> 「macOS 现状」= macOS Swift 版（原「Siphon 现状」列）；「Windows 现状」= WinUI 3 版（`windows/`，2026-12-28 逐项回填）。差距/优先级/路径三列以 macOS 为主线保留，Windows 差异在单元格里用「超出 macOS / 与 macOS 不同」标注。图例：✅ 已达 MDM 口径 · ⚠️ 部分 · ❌ 缺 · 不做 / — 。

### A. 主窗口与列表（13 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| A1 | 工具栏 11 项 | Add URL / Add Torrent / Resume / Stop / Stop All / Delete / Delete Completed / Options / Scheduler / Start Queue / Stop Queue（`app.rs` 工具栏数组） | 当前为 8 槽工具栏 + `ellipsis`「更多」菜单（`ContentView+Toolbar.swift`）：左侧栏 / 标题+新建 / 下载小窗 / 暂停或继续所选 / 删除所选 / 更多 / 搜索 / 右侧栏；更多含删除已完成、停止全部、启停全部队列、计划任务。Add Torrent 走 `.torrent`/`.metalink`/`.meta4` 文件选择器 | 命令栏直达：添加 URL / 添加种子 / 从剪贴板添加 / 继续 / 停止 / 删除 / 全选 / 不限速与全局限速；Add Torrent 走文件选择器与拖放 | ⚠️ | P1 | MDM 的 11 项直达口径已调整 |
| A2 | 14 列列表 | 14 列可排序、拖宽、显隐、每列过滤（`list.rs`、`selection.rs`） | AppKit `NSTableView` 实装 14 列：排序、拖宽、重排、显隐、每列过滤，列宽/顺序/过滤条件持久化（`TaskTableView.swift`） | 18 列任务表（`ColumnLayout` 0–17）：原 14 列 + 序号/下载用时/平均速度/种子数，排序、拖宽、重排、显隐、每列过滤，列宽/顺序/过滤条件持久化（ui-state.json）；种子数来自 aria2 `numSeeders` | ✅ | — | — |
| A3 | 列过滤 / Columns 窗口 | 每列过滤 + `/show columns` 列选择窗 | 表头右键「过滤…」逐列过滤；「显示 → 显示列…」打开 14 列显隐窗口，均写入同一布局 | 「列设置与过滤」对话框逐列显隐 + 过滤文本；表头右键菜单同样支持显隐与「按列过滤…」；全部随 ui-state.json 持久化 | ✅ | — | — |
| A4 | Find 窗口 | 独立 Find + Find Next（`find.rs`） | 已有 `.searchable` + 查找下一个对话框 | 顶部搜索框 + 「清除搜索与筛选」按钮 | ✅ | — | — |
| A5 | 预览窗格 Alt+P | 缩略图预览侧栏（`preview.rs`） | 右侧预览窗格：图片原位缩略图、其他类型 Finder 图标 + 大小/进度/来源；⌥⌘P 或「显示 → 预览窗格」切换（`MDMPreviewPane` + `@AppStorage`） | 独立 `PreviewWindow` 预览窗（文本/图片）+ 主窗预览分栏（`MainWindow.Preview.cs`） | ✅ | — | — |
| A6 | 拖放 / 批量 / 剪贴板批量 | droptarget + Batch + 剪贴板批量（`batch.rs`、`clipbatch.rs`） | 拖放 ✅、多行批量 ✅、⌘B 剪贴板批量 ✅；「批量下载…」含星号/数字/字母序列生成器，输出 `{001..010}` / `{a,b,c}` 由统一入口展开（上限 1000） | 拖放（文件/URL/种子）✅、多行 URL ✅、批量序列 `{001..010}/{1..10..2}/{a,b,c}`（上限 1000，`BatchSequence`）✅、剪贴板添加 ✅ | ✅ | — | — |
| A7 | Recent 应用内视图 | 弹窗“最近下载”数据 + `info/OnDisk`（`recent.rs`） | 下载 → 最近下载…：按 `completedAt` 倒序、显示大小/相对时间，支持打开与在访达中显示；`completedAt` 随 `tasks.json` 持久化 | 「最近下载」对话框（`Recent_Click`），按完成时间倒序，支持打开与所在文件夹 | ✅ | — | — |
| A8 | 完成分组摘要 | 同组只弹一个 “Downloads complete”（`finish.rs`） | 1.2 秒窗口内完成的任务合并为一条「下载完成 · N 个文件」；分组通知带「在访达中显示全部」动作 | 每刷新批次合并为一条「已完成 N 个任务」气泡；点击气泡在资源管理器中显示最近完成文件（目录上限 3，`RevealCompletedBatch`） | ✅ | — | — |
| A9 | 菜单结构 | Tasks/File/Downloads/View/Help 全动作入口 | 五菜单齐全，工具栏与「更多」菜单动作均有菜单入口，常用项带快捷键（`SiphonCommands`） | WinUI 3 无传统菜单栏；动作经命令栏/右键菜单/托盘菜单触达，未做全菜单镜像 | ✅ | — | — |
| A10 | 快捷键表 | 完整表（`docs/keyboard-shortcuts.md`） | Help → 键盘快捷键窗口列出四组、共 20 个快捷键；菜单补齐 ⌘F/⌘G/⌘B/⌥↩/⌘⌫/⌥⌘P，暂停与继续改为 ⌃⌘P/⌃⌘R | `GlobalHotkey` 全局热键 + `HelpWindow` 快捷键说明 | ✅ | — | — |
| A11 | 工具栏“更多”移除 | MDM 无 ellipsis；所有动作直达 | 当前保留 ellipsis，低频 5 项收进「更多」菜单；与 MDM 口径有差异，见 [UI.md](docs/UI.md#顶部统一工具栏当前-8-槽--更多菜单) | 命令栏直达为主，无「更多」折叠差异 | ✅ | — | — |
| A12 | 顶部筛选 | MDM 用列过滤 + 分类树 | 无顶部筛选标签；分类树（All/Unfinished/Finished/Queues）+ 每列过滤承担筛选，恒为 `.all` 的死状态已移除 | 左侧分类树（全部/未完成/已完成/队列 + 类型分类）承担筛选 + 搜索框 | ✅ | — | — |
| A13 | 窗口行为 | 固定像素布局 + 立即 viewport 对话框 | 原生窗口，布局已基本对齐 | WinUI 3 原生窗口 + `MiniWindow` 托盘速览小窗 | ✅ | — | — |

### B. 进度窗口（7 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| B1 | 每任务独立窗口 | 每个下载各自一个进度窗（`progress.rs`） | 单例面板复用（`MDMProgressPanel.swift:11-30`） | 每任务独立 `TaskProgressWindow`（`_progressWindows` 字典按 GID 分发）——超出 macOS 单面板 | ⚠️ | P0 | Swift 原生 |
| B2 | 三 tab：Status/Limiter/Completion | 完整三 tab（`progress.rs:93-105`） | 三 tab 已有 | 独立进度窗含状态/限速与完成信息；未做三 tab 细分 | ✅ | — | — |
| B3 | 连接表（服务器/速度/进度/国家/RTT） | 连接表 + geo 国家 + RTT（`server.rs`、`mdm-geo`） | 连接表逐条显示字节区间与 EWMA 速度；国家/RTT 无任何引擎上报（aria2 `getPeers` 与 HTTP 分段引擎都不带），空字段已于 2026-12-13 移除 | 分段图按字节区间比例渲染 + 每段速度；`PeerGeo.cs` 离线 geo 国家标签（ip-api.com 批量解析 + 本地缓存）与 ICMP RTT 实测，逐连接展示 | ✅ | — | — |
| B4 | 事件流 | 引擎事件进度/完成/失败 | `TaskEventLog` 记录真实状态跃迁并 JSONL 落盘（写入在后台串行队列，退出前 flush），重启后仍可查看；进度窗口「事件」标签按时间倒序显示（最多 30 条） | `TaskEventLog` JSONL 落盘 + 详情页事件流 | ✅ | — | `MDMEngineSnapshot` 不再写死空数组 |
| B5 | Stop and keep（直播保流） | `Download::keep` 保留已收字节 | HLS live 有录制；NativeHTTP 无“停止并保留”语义 | HLS live 录制（`StreamingEngine`）；「停止并保留」以暂停等价覆盖：原生引擎暂停保留 `.siphon-seg-part`/`.siphon-parts` 字节并可续传，aria2 暂停保留控制文件——与 `Download::keep` 目的（不丢已收字节）一致，无需独立语义 | ✅ | P1 | Swift 原生 |
| B6 | 隐藏 tab / 重显 | 右键 Hide tab / Show hidden tabs | 标签右键「隐藏此标签页」，眼睛菜单恢复；至少保留一个 | 单列表结构无多 tab，不适用 | ✅ | — | Swift 原生 |
| B7 | Torrent 五 tab | Files/Peers/Trackers/Pieces/General | 无 torrent 专属窗口 | `TaskProgressWindow` 九 tab：概览/分段/文件/做种/连接/Peers/Trackers/分片位图/事件（getPeers 逐连接、tellStatus.tracker、bitfield 聚合渲染）——超出 MDM 五 tab | ❌ | P1 | 见 I 组 |

### C. 分类与文件类型（5 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| C1 | 用户自定义分类 | Add/Properties/Delete + 删除时迁移（`categories.rs`） | `CategoryStore`：内置/自定义分类的新增、编辑、删除；删除时任务迁回通用，磁盘文件不动 | 分类新增/编辑/删除（`OptionsWindow.Tasks.cs` 分类编辑对话框） | ✅ | — | — |
| C2 | 每分类独立文件夹 | Save to 页可配（`options.rs`） | Save to 页为每个分类编辑子目录；「单一目录」可让全部下载落在通用目录 | 每分类子目录 + 下载目录配置 | ✅ | — | — |
| C3 | 文件类型映射可编辑 | 扩展名→类别映射（File types 页） | 分类编辑对话框可增删扩展名映射（最长扩展优先）；File types 页管自动开始类型/排除站点/地址/最小体积 | 分类扩展名映射可编辑（最长扩展优先）；自定义分类保存提示已本地化 | ✅ | — | — |
| C4 | 分类计数 | 树节点显示数量 | 有 | 侧栏树计数 | ✅ | — | — |
| C5 | Torrents 独立分类 | 有 | 有 | 「种子」独立分类 | ✅ | — | — |

### D. Options 12 页（12 项）

| # | 页 | MDM 关键内容 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| D1 | General | 托盘点击行为、全局热键、剪贴板、浏览器选择、按钮大小、Keys | General 页：开机启动、后台/仅菜单栏、托盘点击行为、全局热键、剪贴板、接管浏览器与集成测试、Keys 表、浮钮大小、删除确认 | 常规页：开机启动、托盘行为、全局热键、剪贴板监听、浏览器接管 | ✅ | — | — |
| D2 | File types | 自动开始类别、扩展名映射、排除 | 自动开始类型、排除站点、排除地址列表、最小体积；写入 `BrowserCaptureRules`，由扩展 hello/rules 执行 | 自动开始类型/排除站点/地址/最小体积，经 `BrowserExtensionInstaller` 下发扩展 | ✅ | — | Swift 原生 |
| D3 | Save to | 默认/分类/临时目录、空间策略 | 分类下拉 + 新建/编辑；每类文件类型与子目录、单一目录、服务器创建日期、Gatekeeper 标记、临时目录说明、恢复内置分类；引擎写入前校验磁盘空间 | 下载目录 + 每分类子目录；便携模式下数据随程序目录走（`SiphonPaths.IsPortable`）；`DiskGuard` 写入前空间校验 | ✅ | — | Swift 原生 |
| D4 | Downloads | 默认连接/重试/UA/完成动作/进度窗行为 | Downloads 页：进度面板三开关与预览、完成通知/动作、重复链接、UA 自动/自定义、仅入队；失败重试由 `DownloadDefaults.maxTries` / `retryWait` + `NetFailure` 指数退避与断网恢复实现，aria2 另有 `--max-tries` / `--retry-wait` | 完成动作/重复链接/UA/仅入队/重试退避 | ✅ | — | 旧的「缺失败自动重试」口径已失效 |
| D5 | Connection | 1–32/128 连接、服务器例外、Site rules、超时、browser-like | Connection 页：1–32/128 默认连接、服务器例外表（含引擎学习行）、每小时限额、超时（探测/分段共用）、站点规则入口；browser-like 标注不支持 | 并发/每小时限额/超时/服务器例外；TLS 指纹桥接见 E17 | ✅ | — | browser-like 按既定取舍不做 |
| D6 | Proxy / Socks | 手动/PAC/SOCKS/DNS(系统/DoH/DoT)/适配器绑定/例外 | 手动 HTTP/SOCKS5 + PAC；无 DoH/DoT、无 kill-switch | 手动 HTTP/SOCKS5 + PAC（`PacMiniRuntime` JS 运行时）+ DoH/DoT（`ConnectCallback` 下载链路真解析，超出 macOS）+ 出站地址绑定 | ✅ | — | Swift 原生 |
| D7 | Sites Logins | 站点用户名/密码列表 | 有站点规则与 Cookie，无登录列表 | 站点登录表（`SiteLogins` + 选项页「站点登录」卡）：来源主机命中即补 HTTP Basic 预认证头（`ApplySiteLogin`），aria2 任务同口径带认证（D7 注释锚点） | ⚠️ | P1 | Swift 原生 |
| D8 | Accounts | 5 家 debrid 登录 | 5 家 provider（Real-Debrid / AllDebrid / Premiumize / TorBox / MegaDebrid）令牌存系统钥匙串、逐家 `testAccount` 实测；Click'n'Load 2 本地接收与自动入队。主机状态缓存 `refreshHostStatus` 仍无调用点 | 6 家 provider（RD / PM / AD / TB / Debrid-Link / Mega-Debrid）密钥/凭据存 owner-only `debrid-keys.json`、逐家 testAccount 实测；CnL 2 本地接收。Mega-Debrid 为登录换 token + 失效自动重连 | ✅ | — | 见 J 组 |
| D9 | Sounds | 事件音效开关 + 文件 | 逐事件音效开关（`SoundEvent` 六类）由 `TaskPolicy` 在状态跃迁时 `NSSound` 播放，兼容旧的全开关 `Siphon.soundsEnabled`；可指定自定义音效文件 | 四事件音效（complete/error/queueDone/appStart），winmm PlaySound + 可区分 MessageBeep 回退，可配置 .wav | ✅ | — | Swift 原生 |
| D10 | Regional | 语言、数字/日期、界面大小 | 87 语言 Picker（标注人工/机器翻译）+ 界面缩放；数字/日期走系统 Locale | 92 语言目录 × 2110 key 真本地化（`L10n`，zh 恒等/en 人工/其余英文回退）+ RTL + 界面缩放 1.0–2.0 | ⚠️ | P1 | 见 N 组 |
| D11 | Archives | 自动解压、7-Zip 路径、密码、归档测试、修复策略 | 有自动解压（zip/tar/gz/7z）、详情页「校验归档」（`unzip -t` / `tar -tf` / `7z t`）与损坏后一键重下；无密码列表；逐条目 CRC 的 `ArchiveTestRepairService` 已删除（生产零调用，「修复」= 重下） | `ArchiveSupport.TestAsync`：zip 逐项 CRC32 + 其它格式 7z t（支持密码参数）+ 自动解压（zip slip 防护 + 批量）；**密码列表**（选项 → 归档，每行一个）：List/Extract/Test 遇密码错误按主密码+列表顺序自动重试；加密 zip 经中央目录 bit0 检测直通 7z（BCL 读加密条目静默产出垃圾字节的缺陷已修）；真实 7z 加密 zip/7z -mhe 行为测试覆盖 | ⚠️ | P1 | Swift + 7z 外挂 |
| D12 | Remote | 开关、监听、证书指纹、配对、设备 | 配对与 LAN 设备列表已有；无 HTTPS 服务/页面/指纹（用户决定不做签名公证，远程页面暂缓）。曾有 `RemoteControlServer` 存根（357 行），因证书生成是空实现且 `/api/*` 端点无令牌校验，2026-12-13 已删除，避免留一个不可用且不安全的监听器 | HTTPS 控制台：自签证书（RSA 2048/SHA256，持久化 + DACL 收紧）+ 证书指纹展示 + 配对码 + **配对二维码**（零依赖 QR 编码器，Nayuki 行为移植）+ 设备绑定（403 防爆破）+ 单页 Web app（见 L9） | ⚠️ | P2 | 见 M 组 |

### E. 下载核心（18 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| E1 | HTTP/HTTPS | 自研 Rust 引擎 | 自研 NativeHTTP（1938 行） | 自研 HTTP/分段引擎（`HttpDownloadEngine` / `StreamingEngine`） | ✅ | — | — |
| E2 | FTP/FTPS | 原生 FTP/FTPS 规划+worker | URLSession/curl 承担；实际可用性未复测 | `SystemCurlEngine`（系统 curl.exe）承担；2026-12-28 实测 PASS：FTP（ftp.gnu.org README 2814B）与显式 FTPS/AUTH TLS（test.rebex.net readme 379B，内容逐字节正确） | ✅ | P1 | Swift 原生补强 |
| E3 | 探测 + 单连接起步 | 第一条连接持续流式读，其余并行 | 有 Range/HEAD 探测；首连接策略不同 | HEAD/Range 探测 + `AdaptiveUriSelector` 镜像择优 + 单连接起步、渐进加连（`SegmentHttpEngine` E3，对齐 MDM「首连接持续流式读」语义） | ⚠️ | P2 | 行为对齐 |
| E4 | 动态分段 | 纯逻辑 Planner、preempt、最大段对半 | work-stealing + 慢段抢占 | 分段引擎 + work-stealing + 慢段抢占 | ✅ | — | — |
| E5 | 稀疏 part 文件 | 位置写入稀疏盘（`sparse.rs`） | `F_PREALLOCATE` 预分配 | `SparseFile`：`FSCTL_SET_SPARSE` 标记稀疏 + `SetEndOfFile` 扩容瞬时完成；不支持稀疏的卷（FAT32/exFAT/网络盘）回退普通扩容 | ⚠️ | P2 | 可选对齐 |
| E6 | 续传安全 | `.mdm.json` + If-Range + 重叠校验 + 摘要 | 续传靠 `.mdm.part` 侧车 + 远端指纹（`partURL` / `existingPartURLs`），变化即重下；`.mdm.json` 状态侧车未实现，其常量与访问器已删除 | part 侧车 + 远端指纹 + `ResumeValidator` `.siphon-resume.json` 状态侧车（RFC 7232 强 ETag / If-Range，弱 ETag 拒绝回退）——对齐 MDM 口径 | ⚠️ | P1 | Swift 原生 |
| E7 | 校验算法 | CRC32/MD5/SHA-1/256/512 + 服务器 `Digest`/`Content-MD5` | MD5/SHA-1/256/384/512；缺 CRC32 与服务器摘要头 | CRC32/MD5/SHA-1/256/512 增量校验 + RFC 3230 `Digest` 头校验（`NativeHttpEngine` B15，sha-256/1/md5/crc32）——全面对齐 | ⚠️ | P0 | Swift 原生 |
| E8 | 限速 | 每下载 + 全局 + “仅使用时” | 全局/单任务/乌龟；无“仅使用时” | 全局/单任务/乌龟 + 空闲降速（`Automation`）——超出 macOS | ⚠️ | P2 | Swift 原生 |
| E9 | 每主机学习上限 | 观察 2 次后限流，10 分钟衰减（`hosts.rs`） | 有每主机静态规则 + HostHealth，无学习上限 | `HostHealthStore` 学习上限：失败连击→指数退避冷却 15s→300s，`SegmentHttpEngine` 接线（冷却期并发夹紧 1–2）——对齐 MDM 口径 | ⚠️ | P1 | Swift 原生 |
| E10 | 慢连接丢弃 | 有 | 有（慢段抢占） | 有（慢段抢占） | ✅ | — | — |
| E11 | 连接数上限 | 1–32，解锁至 128 | 进度面板 1…32 | 单任务并发默认 1–32，可解锁至 128（E11，与 `SegmentHttpEngine.MaxConnections` 对齐） | ⚠️ | P2 | Swift 原生 |
| E12 | 代理/PAC | 手动/PAC(QuickJS)/SOCKS | 手动 + PAC(JavaScriptCore)；`isResolvable/isInNet` 为桩 | 手动 + PAC + SOCKS（`PacMiniRuntime` QuickJS 移植，`isResolvable/isInNet` 可用）——桩问题不存在 | ⚠️ | P1 | Swift 原生 |
| E13 | DNS | 系统/DoH/DoT/自定义 + 竞速 | 系统/自定义/DoH/DoT 四种模式，连接页带真实解析测试；aria2 用自定义 IP，curl 用 `--doh-url`，无竞速 | 系统/DoH/DoT；Sockets `ConnectCallback` 在 TCP 建连前按 DoH/DoT 真解析——下载链路实接（超出 macOS 仅 curl `--doh-url`）；无竞速 | ✅ | — | Swift 原生（Network.framework） |
| E14 | 适配器绑定 kill-switch | 绑定即断网，适配器消失即失败 | 多网卡分流（≥256MB），非 fail-closed | `OutboundBinding` 绑定出站地址；非 fail-closed | ⚠️ | P2 | Swift 原生 |
| E15 | 根证书 | 系统 + Mozilla 根 | 系统根（URLSession） | 系统 Windows 根证书（SChannel） | ⚠️ | P2 | 可选 |
| E16 | 默认浏览器 UA | 启动探测默认浏览器 UA | UA 固定 `Siphon/<ver>` | `BrowserUaService` 默认浏览器 UA 探测：新建任务自动补 UA（`DownloadManager.Tasks` E16/D7），引擎消费（`NativeHttpEngine`），未命中回退 Siphon 默认值 | ⚠️ | P1 | Swift 原生 |
| E17 | 浏览器式连接重试 | BoringSSL 指纹级重试（`browserlike.rs`） | 无 | yt-dlp `--impersonate`（curl_cffi）桥接：403/429/挑战页自动换浏览器指纹重试一次；`tls-fingerprint` feature 查询本机桥接状态——超出 macOS「不做」决策 | ❌ | P2 | 需 curl-impersonate 类 helper 或放弃 |
| E18 | 站点适配 | gdrive/mediafire/rapidgator/lulustream/gofile/archive.org | 无 | `SiteAdapters` 8 家：google-drive/mediafire/rapidgator/dropbox/onedrive/archive-org/gofile/lulustream——MDM 6 家全覆盖 + dropbox/onedrive 超集；另有 `SpecialLinkResolver` 专用链还原 | ❌ | P1 | Swift 原生（行为 clean-room） |

### F. Link grabber / 远程 ZIP / 归档（10 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| F1 | 页面链接抓取 | HTML 链接/媒体/refresh（`html.rs`） | 无 HTML 页面解析 | `HtmlLinkExtractor`（href/src/action/poster/data-*/srcset/meta refresh，`<base>` 重定向基准、实体解码、去 fragment 去重、注释/脚本剥离，正则 500ms 超时）——超出 macOS「不做/缺失」状态：Link Grabber 对话框「粘贴网页 URL 抓取」入口 + `html-links` CLI/REST feature + `PackageGrabber` Index-of 目录页复用；实测 GitHub releases 页解析 446 条 | ❌ | P1 | Swift 原生 |
| F2 | FTP/“Index of” 文件夹包 | `folder.rs`，递归、上限 10k/500 | 有 FTP/WebDAV 列目录，非包式抓取 | `PackageGrabber.ListIndexAsync`（「Index of」BFS 递归 ≤3 层，实测 PASS）+ `ListFtpAsync`（curl LIST，UNIX/DOS 双格式）；工具菜单「包抓取」UI | ⚠️ | P1 | Swift 原生 |
| F3 | Hugging Face 仓库/目录包 | `hub.rs` + SHA-256 | 无 | `package-grab hf-list`：仓库树 API → 通配过滤 → LFS SHA-256 随任务校验 → 批量入队（实测 tiny-random-bert 10 条 PASS） | ❌ | P1 | Swift 原生 |
| F4 | GitHub release/tag 包 | `hub.rs` | 无 | `gh-release`：releases/latest 或 /tags/{tag} → 资产清单 + digest → 勾选入队；`SIPHON_GITHUB_TOKEN` 支持 | ❌ | P1 | Swift 原生 |
| F5 | 远程 ZIP 预览 | `remotezip.rs`，尾部读目录 + ZIP64 | 无 | `RemoteZip` 尾部读中央目录 + ZIP64；对话框多选条目 + 自定义目的目录 + 逐条进度 | ❌ | P1 | Swift 原生 |
| F6 | 选择性解包下载 | 只取所选文件 | 无 | 同 F5：多选批量提取（store/deflate，CRC32 逐条校验，zip-slip 防御） | ❌ | P1 | Swift 原生 |
| F7 | 归档测试 | ZIP 进程内 + 7z t（`check.rs`） | 仅解压，无测试 | `ArchiveSupport.TestAsync`：zip 逐项 CRC32 校验 + 其它格式 `7z t`（支持密码参数） | ❌ | P1 | Swift + 7z |
| F8 | 损坏归档修复 | 只重下坏字节（`repair.rs`） | 无 | `ArchiveRepairService`：用 7z 提取并重建损坏归档（无 7z 时明确失败）；zip 逐项 CRC 定位坏项 | ❌ | P1 | Swift 原生 |
| F9 | Click'n'Load 2 | 127.0.0.1:9666，AES-128-CBC | 无 | `ClickNLoadServer` 本地接收 + 自动入队——补齐 macOS 缺项 | ❌ | P1 | Swift 原生 |
| F10 | 包/勾选/保存树 | 包与勾选、子目录 | LinkGrabber 仅多行 URL | 列清单 → 勾选 → 批量入队，相对路径映射子目录 + SHA-256 随任务校验（`MainWindow.Adding.cs`） | ⚠️ | P1 | Swift 原生 |
| F11 | HatchZip 就地解压 | 支持 | 无 | 等价覆盖：`ArchiveSupport` 解压（zip 逐项 CRC 校验 + 批量解压到目的目录）；「就地 + 删源包」为微小形态差异，不做 | ❌ | P2 | 不做/可选 |

### G. 视频与图库（8 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| G1 | yt-dlp 基础下载 | 全链路（多连接/HLS/DASH/AES/直播） | 有（并发分片、合并、续传） | 有（yt-dlp 解析 + aria2 下载内核，合并/续传） | ✅ | — | — |
| G2 | 质量/字幕/章节/片段选择 | 视频对话框 | 画质档位与字幕档位均已实现（字幕可设全局默认，浏览器/CLI 入口继承）；章节与片段选择仍缺 | 视频选项对话框：画质/字幕（含全局默认）/章节/片段选择（起点终点输入，download-sections 语义）——全齐 | ⚠️ | P2 | 余下章节/片段为 Swift 原生 + yt-dlp |
| G3 | 播放列表/频道选集 | 上限 20000 | 仅 M3U/PLS 导入 | yt-dlp 在线播放列表 + m3u/m3u8/pls/xspf 文本列表（curl 拉取 + `PlaylistImporter` 解析，上限 20000）+「播放列表选集」对话框（勾选 + 范围）——补齐 macOS 缺项；2026-12-28 实测：CCTV 视频页枚举管线 PASS（yt-dlp 真实调用 + 非播放列表地址明确报错）、m3u HTTP 拉取 + 相对地址补全 PASS（3 条）；YouTube/Vimeo 等被墙、Bilibili 412 反爬需 curl_cffi 桥接（本机 pip 源无该包，见 E17），多条目 yt-dlp 解析由单测覆盖 | ❌ | P1 | Swift 原生 |
| G4 | 直播录制 | 有 | HLS live 有；yt-dlp live 未接 | HLS live 录制（`StreamingEngine`）+ yt-dlp 直播录制（`--hls-use-mpegts`，live-from-start） | ⚠️ | P2 | Swift 原生 |
| G5 | helper 安装/更新 | yt-dlp/ffmpeg/gallery-dl/JS 运行时 | 系统集成页集中检测四款工具的状态/版本/路径与自定义路径；yt-dlp 带 SHA-256 校验一键安装，其余三款检测到 Homebrew 可在终端一键安装（固定命令、用户审阅），无静默无校验下载 | `ExternalToolInstaller` 官方发布版一键安装（资产与官方校验文件双重 SHA-256）；工具状态/版本/路径集中检测与自定义路径——安装链超出 macOS Homebrew 路线 | ✅ | — | ffmpeg/gallery-dl/7z 无带校验和的 macOS 独立构建，故走 Homebrew 而非臆造下载器 |
| G6 | gallery-dl 图库 | 4 并发、站点适配 | 自动识别 37 个图库域名，gallery-dl 引擎按帖建文件夹、解析进度；并发用工具默认 | 37 图库域名自动识别 + gallery-dl 引擎按帖建文件夹 | ⚠️ | P1 | 外部二进制 |
| G7 | 图库对话框 | 有 | 尚无标签/范围/实时预览对话框，当前走自动识别 + 任务列表 | 「图库抓取」对话框：`gallery-dl -g --range` 枚举直链 ≤5000 → 勾选 → 入队（范围 + 勾选 + 目的目录）；2026-12-28 实测 PASS：safebooru 标签搜索 `--range 1-10` 经 Core `ListGalleryUrlsAsync` 返回 10 条直链 | ❌ | P1 | Swift 原生 |
| G8 | 原生 HLS/DASH | 无（走 yt-dlp） | 有（Siphon 优势） | 有（`StreamingEngine` 原生 HLS/DASH） | ✅ 保留 | — | — |

### H. Torrent（15 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| H1 | 内核 | librqbit（fork） | aria2 JSON-RPC | aria2 JSON-RPC（`Aria2Engine` + 启动参数引导） | ✅（不同内核） | — | — |
| H2 | magnet/.torrent | 有 | 有 | 有（magnet 直传 aria2 / `.torrent` 文件选择与拖放） | ✅ | — | — |
| H3 | 文件选择 | 有（含未选文件磁盘归属） | 有（`applyBTFileSelection`） | 有（aria2 select-file） | ✅ | — | — |
| H4 | 五 tab 详情 | Files/Peers/Trackers/Pieces/General | 进度窗口五个标签页都在（`MDMProgressPanel.swift:195-199` 分发）：文件勾选、Peers 速度与连接、Trackers、Pieces 位图、General 含做种/上传限速 | 详情页有 BT 概览（`tellStatus` 文件/trackers 列表）；未做五 tab | ✅ | — | 数据全部来自 aria2 快照 |
| H5 | 做种目标 | 比率/时间/策略 | 全局做种比/时长在设置页；每任务做种比/时长/上传限速在 BT 进度面板「General」，经 aria2 per-GID `changeOption` 应用 | 全局做种设置；每任务上传限速（见 H7）；无每任务做种比/时长面板 | ✅ | — | 完成后 aria2 拒绝改选项，界面会报错而非静默失败 |
| H6 | 全局上传限速 | 有（≥16KB/s 步进） | 设置 → 速度 →「做种上传限速」，经 aria2 `max-overall-upload-limit`（`changeGlobalOption`）生效；值持久化并在 aria2 每次启动后自动重推 | `max-overall-upload-limit` 全局上传限速（`SetSeedUploadLimit`，启动后自动重推） | ✅ | — | 与下载限速分开：做种上传由 aria2 自己控速，不走令牌桶 |
| H7 | 每任务上传限速 | librqbit fork | 已实现：BT 进度面板「General」按 GID `changeOption` 写 `max-upload-limit`，能力位 `supportsPerTaskUploadLimit` 为 true | 每任务 `max-upload-limit`（`SetTaskUploadLimitAsync` per-GID） | ✅ | — | 比 MDM 的 librqbit fork 路线少一个内核算子，效果等价 |
| H8 | Blocklist | PeerGuardian/eMule .dat | 无；`TorrentBackend.reloadBlocklist` / `supportsBlocklist` 这两个恒失败的存根接口已删除 | 无（aria2 无 blocklist RPC，同 macOS 决策） | 不做 | — | aria2 无 RPC，需新内核 |
| H9 | 公共 tracker 注入 | 有 | 有（TrackerManager） | 无公共 tracker 注入（`tellStatus` 仅展示 tracker 状态） | ✅ | — | — |
| H10 | 顺序下载 | 有 | BT 进度面板有每任务开关（`stream-piece-selector` = `inorder`/`geom`）；设置页新增「新任务默认顺序下载」，在提交时写入 aria2 选项 | `stream-piece-selector=inorder`（每任务 + 新任务默认开关） | ✅ | — | aria2 无 `bt-sequential` 选项，等价实现为 `stream-piece-selector` |
| H11 | Recheck | 有 | BT 进度面板有 Recheck 按钮（aria2 `check-integrity=true` + resume）；设置页新增「新任务默认校验完整性」 | recheck（`check-integrity=true` + unpause，`DownloadManager.Torrent.cs`） | ✅ | — | `Aria2TorrentBackend.recheck` |
| H12 | 多文件重命名 | 插件实现 | 不支持；CLI/REST/OpenAPI/自动化 schema 里曾有一条恒失败的 `torrent-rename`，2026-12-12 已从四处一并移除 | 不支持（aria2 无单文件重命名 RPC） | 不做 | — | aria2 无单文件重命名 RPC，需换内核；已决策不做 |
| H13 | 安全开关（DHT/LSD/UPnP/uTP/SOCKS-only） | 有 | 部分（UPnP/NAT-PMP） | DHT/LSD/PEX 开关（`SetBtSecurity` + aria2 启动参数）；uTP aria2 1.37 不支持（评估后不做）、SOCKS-only 差异明确报错 | ⚠️ | P1 | aria2 选项 |
| H14 | RSS 规则 | 剧集语法 | 有（正则/上限/队列/子目录） | `RssFeed` 规则（标题正则 + 命名组集数/上限/保存子目录/轮询入队） | ⚠️ | P2 | Swift 原生 |
| H15 | 监视文件夹 | **MDM 也没有** | 无 | 无 | — | — | 不做 |

> **决策点**：H7/H8/H12 三项在 aria2 上无解。若必须 100% 对齐，需捆绑 librqbit（Rust）helper；否则接受 aria2 能力上限并明确标注差异。

### I. Debrid 与账号（3 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| I1 | 5 家 debrid | Real-Debrid/AllDebrid/Premiumize/TorBox/Mega-Debrid | 无 | 6 家：Real-Debrid / Premiumize / AllDebrid / TorBox / **Debrid-Link** / **Mega-Debrid**（2026-12-28 接入，超出 MDM 5 家口径）；前五家 key 存 owner-only `debrid-keys.json`，Mega-Debrid 为登录换 token（凭据对象存同文件，token 失效自动重连；免费账号明确报错需 Premium）；逐家 testAccount 实测 | ❌ | P1 | Swift 原生 |
| I2 | 直链解锁不下泄 | `unlock.rs`，不进列表/日志 | 无 | 解锁直链进主链路；日志只记 provider + 文件名 + 字节数，不落解锁 URL（`TryUnlockMagnetAsync` 口径与事件流一致） | ❌ | P1 | Swift 原生 |
| I3 | debrid torrents | 有 | 无 | magnet 经 provider 解锁为直链（unlock + seedbox/list） | ❌ | P2 | Swift 原生 |

### J. 队列 / 调度 / 完成动作（9 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| J1 | 队列 CRUD/并发/优先级/时段/限速 | 有 | 有 | 层级队列（`QueueTree` 父队列/并发模式/上限/时段窗口/每队列每小时配额） | ✅ | — | — |
| J2 | Scheduler 两页窗口 | Schedule / Files in queue | 有简化对话框 | 调度器页 + 队列页（每队列时段窗口/并发模式/上限/独立每小时配额独立编辑）；无独立「Files in queue」第二页 | ⚠️ | P1 | Swift 原生 |
| J3 | 一次性/每日/启动时启动 | 有 | 时段窗有；缺一次性/启动时 | 每日时间窗口/一次性开始/启动时开始三模式齐——补齐 macOS 缺项 | ⚠️ | P1 | Swift 原生 |
| J4 | 停止时间/重试 | 有 | 部分 | 时段停止 + 重试指数退避 | ⚠️ | P1 | Swift 原生 |
| J5 | 定时唤醒 | 电源计划/wakealarm/pmset | 系统唤醒后立即评估时段窗口并恢复；不做需 root 的 RTC 唤醒（pmset schedule wake 需 sudo） | `RtcWakeTimer` RTC 定时唤醒（触发后补判定调度器，`ArmRtcWakeTimer` 挂队列/调度变更）+ 唤醒后立即评估时段窗口 | ⚠️ | P1 | Swift 原生（IOPMAssertion/pmset） |
| J6 | 完成动作 | 打开/挂断/退出/关机/睡眠/休眠 + 倒计时 | 睡眠/关机/退 App | 睡眠/休眠/关机/退出 + 10 秒倒计时确认（真实实现）——补齐 macOS 缺的休眠 | ⚠️ | P2 | Swift 原生 |
| J7 | 下载限额 N MB/H | 有（`quota.rs`） | 每小时 N MB：达到后暂停活动任务，整点自动恢复（只恢复因限额暂停的）；设置 → 速度 | 每小时 N MB 限额（全局 + 每队列），整点自动恢复 | ✅ | — | — |
| J8 | 分组完成通知 | 有 | 每任务 | 同 A8：每刷新批次合并为一条完成气泡 + 点击揭示目录 | ⚠️ | P2 | Swift 原生 |
| J9 | “仅在我使用电脑时”限速 | 有 | 速度设置页开关，键鼠空闲 60 秒后解除限速，15 秒 tick 复检 | 空闲检测限速（`Automation.IdleSeconds` + 空闲降速） | ✅ | — | Swift 原生 |

### K. 浏览器集成与扩展（18 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| K1 | Chromium MV3 | 有 | 有（v0.6.0） | 有（共用扩展仓库） | ✅ | — | — |
| K2 | Firefox MV3 | 有（min 140） | 有 | 有 | ✅ | — | — |
| K3 | Safari | manifest 存在 | 不做：未生成 Safari 包装（`dist/safari/` 空） | 不适用（非 Apple 平台） | 不做 | — | 用户已决定不做；需 Apple 开发者账号与完整 Xcode |
| K4 | popup 三页 | Downloads/This page/Settings | 三页完整：Downloads（搜索/状态筛选/暂停/继续/移除/清空已完成）、This page（HLS/DASH 媒体、图片收集筛选、站点放行）、Settings（接管开关/代理/发送通道/打开设置） | 三页完整（共用扩展） | ✅ | — | — |
| K5 | 视频浮钮 | `video.js` 覆盖按钮，多状态/菜单 | `page.js` 在每个 `<video>` 上覆盖「发送到 Siphon」，跟随滚动/全屏容器，发送中/已发送/失败三态，优先取嗅探到的 HLS/DASH | 同左（共用 `page.js`） | ✅ | — | JS 原生 |
| K6 | 页面早期拦截 | `page.js` document_start | `page.js` document_start：已知文件扩展名在点击时先交给 Siphon，接受则不产生浏览器请求（保护一次性签名链接），拒绝则恢复浏览器导航；Option/Alt 放行 | 同左（共用 `page.js`；Windows 侧经 `BrowserExtensionInstaller` 网关接收） | ✅ | — | JS 原生 |
| K7 | 本页媒体（HLS/DASH/DRM） | 识别 + 发送 | webRequest 嗅探 HLS/DASH/音视频清单，popup 标注类型并可单发/全发；EME 加密视频的浮钮标注「受 DRM 保护」并禁用发送 | 同左 | ✅ | — | JS 原生 |
| K8 | 本页图片→Link grabber | 有 | popup 内 Link grabber：缩略图、宽高筛选、全选与批量发送；右键「本页全部图片」按 100px 过滤图标 | 同左 | ✅ | — | JS 原生 |
| K9 | 扩展 locale | 51 个 | 51 个 locale 目录已生成（简繁英人工，其余英文回退），生成器见 tools/i18n/extension_locales.py | 同左（共用） | ✅ | — | 翻译流水线 |
| K10 | 接管规则（文件类型/站点/大小） | 有，与 app 设置同步 | `hello`/`rules` 下发类型、排除站点/地址、最小体积、种子与按浏览器开关 | `BrowserExtensionInstaller` 下发同一规则集 | ✅ | — | `BrowserCaptureRules` |
| K11 | 表单重放 | 有 | `post`/`postType` 作为单流 POST 重发（不做 Range 续传） | POST 单流重发（MDXP 交接 + HTTP 引擎） | ✅ | — | `HTTPDownloadEngine` |
| K12 | 未接管/手动提示 | 有 | 失败系统通知、早期拦截失败自动回退浏览器下载、Option/Alt 放行、右键「用浏览器下载」 | 失败提示 + 回退浏览器下载 + 放行键 | ✅ | — | 对齐 |
| K13 | Recent 列表 | 有 | 有 `/recent` | 有 | ✅ | — | — |
| K14 | 原生网关安装 | 安装程序写入 + app 提示 | 手动填 ID 后每次启动自愈，覆盖 12 种浏览器目录；Options 与系统设置均新增独立「浏览器扩展」页/标签页，按浏览器展示连接状态、网关写入、扩展目录与打开扩展页。Chrome 44+ 禁止本地 CRX 静默安装，改为一次「加载已解压的扩展程序」引导；Firefox 生成带 `allowed_extensions` 的网关清单与独立包 + `.xpi` | `BrowserExtensionInstaller` 覆盖 12 种浏览器目录写入网关清单 + 每次启动自愈（`repairIfNeeded`）；Chrome 走「加载已解压的扩展程序」引导 | ✅ | — | `repairIfNeeded` / `BrowserExtensionInstallPanel` |
| K15 | 自动绑定 | MDM 无此概念（安装器绑定） | 已改手动 | 手动填扩展 ID | ⚠️ | P2 | 对齐 MDM 模式 |
| K16 | 版本一致性 | — | App 0.6.4（build 12）/ 扩展 0.6.2，两者版本独立，扩展递增即可 | Windows 版与扩展版本独立递增 | ✅ | — | `docs/STORE_LISTING.md` 已说明 |
| K17 | 交接字段 | referrer/cookies/UA/finalUrl/size/mime/post/proxy | 全量映射；finalUrl 一次性回退；按任务代理/PAC；私有窗口 Cookie 不落盘 | `MdxpBridge` 全量映射交接字段 | ✅ | — | `mdmBrowserAdd` |
| K18 | 右键与批量 | 链接/图片/媒体/选区/全部链接 | 六类菜单 + `linksPart` 批量 + Option/Alt 放行 | 同左（共用 background.js） | ✅ | — | `background.js` |

### L. 自动化与远程（9 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| L1 | CLI 子命令 | 25+（get/resume/status/list/pause/…/torrent-*/video-*/gallery-*） | `SiphonCLI` 27 条命令分支（add/list/get/status/pause/resume/priority/…/torrent-*/video-info/schema；无 gallery-*；`torrent-rename` 已移除，见 H12；图库已支持自动识别，CLI 命令待补） | `Siphon.Cli` 66 个分支（add/list/get/status/pause/resume/queue/bt/video/feature/schema 等 30+ 子命令） | ✅ | — | `macos/Sources/SiphonCLI` |
| L2 | IDM 式启动开关 | `/d /p /f /a /n /s /exit /startup` | `AppDelegate.parseLaunchCommand` 全支持，`/` 或 `-`、大小写不敏感；冷启动缓冲、第二实例经 DistributedNotificationCenter 交接后静默退出 | `LaunchRequest` 支持 `/d /p /f /a /n /s` 等开关 | ✅ | — | `AppDelegate.swift` |
| L3 | Automation API + JSON Schema | 127.0.0.1 + token + 幂等 id + 错误码 + schema | REST + Bearer；`GET /schema` 返回版本化契约；写请求支持 `Idempotency-Key`（持久化缓存，同键异体 409）；错误统一带 `code` + 兼容 `error` | `LoopbackApiServer` REST + Bearer + `IdempotencyStore` + `/schema` 版本化契约 | ✅ | — | `AutomationService` / `AutomationSchema` |
| L4 | MCP 工具 | 7 个（含 queue 操作 + 过滤） | 7 个：add_download / list_tasks（state/queue/category/query 过滤）/ pause / resume / remove / start_queue / stop_queue | 7 个：add_download / list_tasks / pause_task / resume_task / remove_task / start_queue / stop_queue（`McpServer`） | ✅ | — | `MCPServer.swift` |
| L5 | MCP server card | `/.well-known/mcp/server-card.json` | 已有（17802，免鉴权静态元数据） | 有 | ✅ | — | `MCPServer.processServerCard` |
| L6 | 远程 HTTPS 控制 | axum + 自签证书 + 指纹 + 8 位配对 + 二维码 + 内置 Web 页面 + 设备令牌 | 有配对状态机与设备列表；无 HTTPS 服务/页面/二维码（存根已删：无证书生成、端点无鉴权） | HTTPS 控制台（错峰端口 17803）：自签证书 + SHA-256 指纹展示 + 配对码 + 设备绑定（403 防爆破）+ 单页 Web app + **配对二维码**：`?code=` 配对地址生成 QR（设置页网格渲染 + serve 控制台 Unicode 半块打印 + Web 页 ?code= 自动配对）；编码器经 OpenCV/zbar 双解码器真机验证（v3/v4/v6 全部解回原文） | ⚠️ | P2 | 用户已明确不做签名公证，远程页面暂缓 |
| L7 | headless/服务器模式 | `--headless`、Docker/Unraid | 无 | `serve`/`headless`：CLI 进程内组装与主窗口相同的 Core 栈，无界面常驻本地 REST (17801) + MCP（`--no-mcp`/`--no-click-n-load` 可关） | ❌ | P2 | 可选做（macOS 场景弱） |
| L8 | 服务器环境变量 | `MDM_DATA_DIR` 等 | `SIPHON_DATA_DIR` 已有 | `SIPHON_DATA_DIR` 已有 | ✅ | — | — |
| L9 | 手机/远程页面 | 自带 Web app | 无 | `RemoteControl` 内置单页 Web app（任务列表/添加/暂停/恢复/移除，Bearer token 鉴权，页面展示 TLS 指纹） | ❌ | P1 | 见 L6 |

### M. 系统集成（12 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| M1 | 菜单栏/托盘状态 | 三平台托盘 + 面板 | 菜单栏状态文本 | `Shell_NotifyIcon` 托盘常驻 | ✅（基础） | — | — |
| M2 | 托盘下载面板 | 每任务进度/暂停/取消 | 左键 NSPopover 面板：每任务进度/暂停/继续、全部暂停/恢复、主窗口/设置/退出；右键保留菜单 | 左键速览小窗（鼠标离开 4 秒或失焦自动收起）+ 右键原生菜单 | ✅ | — | — |
| M3 | 全局显示/隐藏热键 | 2–3 键组合 | Carbon ⌥⌘D 全局显示/隐藏，可在通用设置关闭 | `GlobalHotkey` 全局热键 | ✅ | — | — |
| M4 | 事件音效 | 完成/失败等 | 完成/失败/队列开始/停止四事件，独立开关、系统声音或音频文件 | 四事件音效（winmm PlaySound / MessageBeep） | ✅ | — | NSSound |
| M5 | 通知 | 完成/组完成/更新/限额 | 通知 + 动作 | 托盘气泡通知（`NIF_INFO`） | ✅ | — | — |
| M6 | Dock 进度/菜单 | macOS Dock 进度 | 有 | Windows 等价：`TaskbarThumbBar` 缩略图按钮 + 任务栏进度 | ✅ | — | — |
| M7 | Quick Look | 无（Windows 预览窗格） | 有 | `PreviewWindow` 文本/图片预览 | ✅ 保留 | — | — |
| M8 | 删除进废纸篓 | 各平台 | 有 | 有（回收站） | ✅ | — | — |
| M9 | 下载来源/quarantine | MotW/quarantine | 有（kMDItemWhereFroms + quarantine） | Zone.Identifier MotW | ✅ | — | — |
| M10 | Services/URL scheme | .torrent/magnet 关联 | 有（33 scheme + Services） | `UrlSchemeRegistrar` siphon:// + magnet/.torrent 关联 | ✅ | — | — |
| M11 | 网络感知自动暂停 | 有（netwatch） | 有 | `NetworkChange.NetworkAddressChanged` 网络感知 | ✅ | — | — |
| M12 | 开机自启 | 有 | 有 | 有（启动项） | ✅ | — | — |

### N. 主题 / 缩放 / i18n（10 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| N1 | 10 套主题 | Classic/Native/High contrast/Metro/Adwaita/Breeze/Luna/Aero/Aqua/Emerald | 10 套 + 22 角色已建 | 10 套内置（siphon/classic/native/metro/adwaita/breeze/luna/aero/aqua/emerald）+ 自定义（`ThemeManager`） | ✅ | — | — |
| N2 | 主题覆盖全界面 | 所有控件取色 | 主窗口/分类树/列表/详情/全部对话框/下载弹窗/菜单栏面板/Options/设置均消费主题；外观切换作用于整个 App | 全界面消费主题（`ThemeManager` 切换重挂背景） | ✅ | — | — |
| N3 | 自定义主题文件 | TOML/JSON + inherits | JSON/TOML role 映射导入与移除，`MDMCustomThemeParser` | `CustomThemeStore` JSON/TOML 导入与移除 | ✅ | — | Swift 原生 |
| N4 | Base16/pywal 实时 | 有 | base00–base0F 与 pywal colors/special 映射到全部角色 | pywal colors/special 映射（`CustomTheme`） | ✅ | — | 可选 |
| N5 | 界面缩放 100–200% 生效 | 全界面 | 表格、对话框、弹窗按 scale 缩放字号/行高；系统文本样式经 dynamicTypeSize 同步 | `UiScale` 1.0–2.0 + `AccessibilityFont` | ✅ | — | — |
| N6 | 87 语言 | 88 个 TSV（87 语言） | 92 个语言 TSV + 1 个 manifest.tsv（选择器 87 语言），每个 697 key；zh-Hans/zh-Hant/en 三语人工审校，其余英文回退并在 manifest 标 `machine` | 92 语言目录 × 2110 key 真本地化（`L10n`：key = 中文字面量，zh 恒等/en 人工/其余英文回退）；源码硬编码棘轮基线 5 | ⚠️ | P1 | 键覆盖已齐；未覆盖字面量 917 条（基线 981）；Windows 侧 2026-12-28 已完成全迁移 |
| N7 | RTL | ar/he/fa/ur/ug | `MDMI18n.rtlLanguages` 含 ar/he/fa/ur/ug/ps/sd/yi，`isRTL` 驱动布局 | RTL 语言目录 + 布局方向状态显示（`Localization` RTL 集） | ✅ | — | — |
| N8 | CLDR 数字/日期 | 有 | Foundation `Locale` 系统默认 | `CultureInfo.CurrentCulture` 格式化 | ⚠️ | P2 | 可细化 |
| N9 | i18n 工具链 | extract/translate/glossary/style | `tools/i18n/{extract,audit}.py` + `macos/i18n/literal-baseline.txt` 棘轮，防硬编码中文增长 | 同一套工具链：`tools/i18n/{windows-keys.json,ui-translations-windows.tsv,write_windows_ui_catalogs.py,audit.py}`，`windows/i18n/literal-baseline.txt` 棘轮（基线 5） | ⚠️ | P1 | 补 glossary/style 校验 |
| N10 | 图标集 4 尺寸 | 有 | 系统符号 | Segoe Fluent 图标体系 | ⚠️ | P2 | 可选 |

### O. 崩溃 / 更新 / 便携 / 发布（10 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| O1 | 崩溃监视器 + minidump | 有（`mdm-crash`） | 未捕获异常与致命信号写入 `~/Library/Logs/Siphon/`，无 minidump | `MiniDumper` minidump 落盘——补齐 macOS 缺项 | ⚠️ | P2 | Swift signal handler（受限） |
| O2 | 符号化堆栈 | rust-minidump | 异常堆栈已带符号，冻结用 `sample` 输出符号；信号地址未自动 atos | minidump 需 WinDbg/外部工具符号化 | ⚠️ | P2 | atos |
| O3 | 冻结看门狗 | 8 秒 | 主线程心跳 10 秒无响应即 `sample` 落盘，60 秒节流 | `UiWatchdog` UI 线程冻结监控（线程/句柄/IPC 状态落盘） | ✅ | — | 自研心跳 |
| O4 | 日志 | logs/ 2MB 轮转 | `~/Library/Logs/Siphon/siphon.log`，2 MB 轮转保留 1 份；记录提交与终态，设置页可打开 | 日志 2 MB 轮转，设置页可打开数据目录/日志 | ✅ | — | — |
| O5 | 更新器 | 签名校验 + 替换 + 重启 | 读 `releases.atom` + `expanded_assets` 发现版本（不耗 GitHub API 配额），支持 `.dmg`/`.zip`，SHA-256 + 签名身份校验后由 detached 助手换入 | `UpdateChecker` atom feed 发现版本 + `.Install` 校验后替换 | ✅ | — | 用户决定不做 Developer ID 签名/公证，以 adhoc 发布 |
| O6 | 便携模式 | portable.zip | 无 | `SiphonPaths.IsPortable` 便携模式（数据随程序目录走，整目录拷走即迁移）——补齐 macOS「不做」项 | ❌ | 不做（macOS 弱需求） | — |
| O7 | 单实例 | token socket | flock | 单实例互斥（第二实例经 `LaunchRequest` 交接退出） | ✅ | — | — |
| O8 | DMG/安装器 | 全平台矩阵 | DMG 脚本 | zip 发布；无 MSIX/安装器矩阵 | ✅（macOS） | — | — |
| O9 | 签名/公证 | 未签名（README） | 脚本就位、无凭据 | 未签名（SmartScreen 拦截风险同 macOS adhoc） | ⚠️ | P1 | 需你的 Developer ID |
| O10 | 版本一致性 | — | App 0.6.4（build 12）/ 扩展 0.6.2；CLI 版本号从 Bundle 读取，不再硬编码 | Windows 版本独立递增，与扩展互不绑定 | ✅ | — | 已统一为各自独立版本线 |

### P. 生态层（7 项）

| # | 能力 | MDM 事实 | macOS 现状 | Windows 现状 | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|---|
| P1 | 帮助文档 34 篇 | `docs/*.md` 全量 | 仅 README | `HelpWindow` + `HelpDocs` + `MarkdownLite` 零依赖渲染 docs/*.md 全量（随安装包 `Resources/docs` 携带）+ 根 README——34 篇全对齐 | ❌ | P2 | 文档工程 |
| P2 | 官网 21 语言 | `website/` + build.py | 无 | 无 | ❌ | 不做/可选 | — |
| P3 | 基准报告 | labserver + 7 场景 | verify 有测试，无公开基准 | 无 | ❌ | P2 | 可选 |
| P4 | 商店提交包 | Chrome/Firefox/Safari | Chromium/Firefox 已打包；Safari 不做 | Chromium/Firefox 扩展包（共用）；Safari 不适用 | ✅ | — | Safari 已定不做 |
| P5 | 崩溃报告页/问题模板 | 有 | 无 | GitHub Issue 模板已落地：`bug_report.yml`（按问题域分类，引导附 `%LOCALAPPDATA%\Siphon\logs\` minidump 与 siphon.log）+ `feature_request.yml` | ✅ | P2 | 文档 |
| P6 | WinGet/SourceForge | 有 | — | 提交包就绪：`tools/winget/`（三段清单模板 + 提交步骤），首个 GitHub Release 后解析占位符即可向上游提 PR；SourceForge 不做 | ⚠️ | P2 | tools/winget |
| P7 | Docker/Unraid | 有 | — | 不适用（Windows 桌面形态） | 不做 | — | — |

---

## 3. Siphon 已超出 MDM、必须保留的能力

- **协议**：HLS（AES-128/BYTERANGE/MAP/live）、DASH（AVFoundation 扁平化）、eD2K 原生 TCP、WebDAV、S3 SigV4、IPFS/IPNS、Metalink、SCP/rsync/NFS、SMB/SMBS、curl 协议族、本地/`data:`、播放列表。
- **系统**：Quick Look、Dock 进度/菜单、端口映射 UPnP/NAT-PMP、边下边播（Range 回环服务）、Services、WhereFroms、网络感知暂停、开机自启。
- **平台集成**：MDXP JSON-RPC、Webhook（HMAC + SSRF 防护）、JS 插件、RSS、Tracker 自动更新、单任务 Boost、乌龟模式、断点 sidecar、多网卡。
- **注意**：这些能力的 UI 入口/契约也要纳入 MDM 的 Options/菜单体系，而不是删掉。

---

## 4. 分阶段重写计划（每阶段可编译 + verify.sh 通过 + UI 由你验收）

> 本节是 2026-12-08 的历史计划；当前事实以第 2 节矩阵与本文顶部口径为准。验收命令现为 `swift build --package-path macos` 与 `./scripts/verify.sh`（34 步 + 额外守卫）；界面效果由你在真机 App 中确认。提交/推送分开指令。

### 阶段 0 — 口径统一与先修（约 3–5 天）
- ✅ 修 `ProxyRouter.loadPAC` NSLock 不平衡（`ProxyRouter.swift:213-223`）。
- ✅ AddURL 的 Save-to/Category/Description 接通到 `MDMCommand` → bridge（目录、分类落盘并持久化）。
- ✅ 版本号按各自独立版本线统一：App 0.6.4 / Info.plist build 12 / 扩展 0.6.2。
- ✅ README 与实现不一致处修正（14 列、ellipsis、筛选标签、`/ping` 令牌、路线图第 8 条）。
- ✅ 删除死代码 `SidebarView` / `SpeedGraphView`。
- 验收：34 步 verify 全过；文档口径一致。

### 阶段 1 — UI 与选项完全对齐（约 10–15 天）
- 14 列列表（AppKit NSTableView 或自绘）：列过滤、列显隐（Columns 窗）、列宽持久化。
- 工具栏 11 项直达、去掉 ellipsis；菜单动作对齐；快捷键表对齐。
- 每任务进度窗口（普通 3 tab；torrent 5 tab）；Stop and keep；tab 隐藏。
- 分类：用户自定义分类 + 每分类文件夹 + 文件类型映射可编辑。
- Options 12 页真实内容（D1–D5、D7、D9、D11 先行；D8/D12 待后续阶段）。
- Find/Columns/Batch/Recent 对话框补齐。
- ✅ 主窗口骨架 A5–A8/A10：预览窗格、批量序列生成器 + ⌘B 剪贴板批量、Recent 视图、完成分组通知、Help 快捷键表。
- 验收：`swift build --package-path macos` + `./scripts/verify.sh` + 你按窗口逐项截图验收。

### 阶段 2 — 引擎/站点/抓取/归档/视频图库（约 20–30 天）
- 站点适配 6 家（行为 clean-room）；UA 探测；CRC32 + 服务器摘要头；每主机学习上限；重叠校验；FTP 补强。
- Link grabber：HTML 页面、FTP/Index-of 文件夹包、HF/GitHub 包（SHA-256）、包/勾选/保存树。
- 远程 ZIP 预览 + 选择性下载；归档测试 + 损坏修复；CnL 2。
- 视频：质量/字幕/章节/片段对话框、播放列表/频道、helper 安装；gallery-dl 图库。
- Debrid 5 家 + 直链解锁（密钥进 Keychain）。
- 验收：本地 lab 场景 + verify 新步骤；站点适配用公开测试链接。

### 阶段 3 — Torrent 完整化（约 10–15 天，或 +20 天需新内核）
- aria2 路线：五 tab 详情、安全开关、RSS 剧集规则。
- 已完成路线内的：顺序下载、recheck、做种策略面板（含全局/每任务上传限速）。
- 已决策不做：H8 Blocklist、H12 重命名（两者在 aria2 下无实现路径，相关存根接口已删除）。
- 验收：magnet/.torrent 全流程 + 五 tab 数据真实性。

### 阶段 4 — 自动化与系统集成（约 15–25 天）
- CLI（`--cli get/resume/...`）+ Automation API schema/幂等/错误码 + MCP 7 工具 + server card。
- 远程 HTTPS 控制：自签证书、指纹、配对（已有）、二维码、Web 页面、设备令牌。
- 菜单栏下载面板；全局显示/隐藏热键；事件音效；日志；Scheduler 唤醒/重试/限额。
- 验收：本地 CLI 端到端 + 手机/浏览器访问远程页（你自验）。

### 阶段 5 — i18n / 主题 / 发布（约 20–30 天）
- i18n 架构 + 首批语言（建议 10–15 种，中英完整）；RTL；CLDR 数字/日期；界面缩放全应用。
- 主题覆盖全界面；自定义主题文件（可选 Base16/pywal）。
- 发布：默认更新 feed + 版本一致性；DMG 签名/公证（需 Developer ID）与 Safari 扩展（需 $99/年）均已定不做。
- 帮助文档（可从 34 篇翻译/裁剪）；基准报告可选。
- 验收：多语言截图（你提供）、verify 全过、可分发 DMG。

---

## 5. 三条路线与推荐

| 路线 | 做法 | 优点 | 代价 | 结论 |
|---|---|---|---|---|
| **A. Clean-room Swift 全对齐（推荐）** | 按本清单分阶段重写交互与缺项，保留 Siphon 引擎/系统集成 | 保留 MIT、零 Swift 依赖、原生体验、现有 4.1 万行资产 | 工期最长；torrent/browser-like 只能到 aria2/系统框架上限 | **推荐主线** |
| B. Rust 接管（fork MDM 换皮） | 用 MDM 全套代码，改品牌/构建 | 100% 遵照、立刻可用 | 放弃 Swift/MIT/现有资产；GPL 传染；macOS 仍是 experimental；egui 非原生 | 不推荐（除非你只想要 MDM） |
| C. Swift 主体 + Rust helper | A 为主，torrent/browser-like 用捆绑 helper（librqbit / curl-impersonate） | 关键能力 100% 对齐 | 引入第三方二进制、许可与签名复杂、构建链变重 | 可选，仅在必须 H7/H8/H12 时 |

**我的建议**：走 A；阶段 0–2 先做（P0 核心），阶段 3 的 H7/H8/H12 若你不在意可明确标注为「MDM 无 aria2 等价实现」；阶段 4–5 按需推进。

---

## 6. 已定决策（2026-11-26）

1. **路线 A**：Swift 原生全对齐；保留现有 Siphon 引擎与系统集成。
2. **许可证**：保留 MIT；对 MDM 只做行为级 clean-room，禁止拷入任何 GPL 代码/资源/主题/文案。
3. **Torrent**：两段走——先按 aria2 上限对齐（3.1–3.2），再捆绑 librqbit 独立进程补齐 H7/H8/H12（3.3–3.4）；上游许可与签名链在实施前核对。
4. **i18n**：先做架构 + 首批 12 种语言（中简/中繁/英/日/韩/德/法/西/葡-BR/俄/阿/RTL 验证/土），其余后续分批。
5. **签名与 Safari**：2026-12-12 明确不做；阶段 5 只做更新 feed、版本一致性与发布包。

> 优先级确认：先完成六块大头——UI 结构（14 列/每任务进度窗/自定义分类/Options 12 页）、下载能力（站点/HF-GitHub/FTP 包/远程 ZIP/归档修复/CnL/debrid）、Torrent 完整化、自动化（CLI/Schema/MCP 7/远程 HTTPS）、i18n 与主题全覆盖。

---

## 7. 风险清单

- **SwiftUI Table 10 列限制**：14 列必须换 AppKit 表格（阶段 1 最大不确定项）。
- **GPL 传染**：任何 MDM 代码/资源（含主题 TOML、图标、文案）都不能进 MIT 仓库；只能学行为。
- **aria2 能力上限**：blocklist 与多文件重命名无解（相关接口已删除，不再对外承诺）；上传限速（全局/每任务）已用 `max-overall-upload-limit` / `max-upload-limit` 实现。
- **零依赖 vs helper**：librqbit/curl-impersonate 会打破“纯系统框架”叙事，并影响签名/公证与更新链。
- **87 语言**：机器翻译质量与维护成本极高；建议分批。
- **未签名/未公证**：目前 adhoc，Gatekeeper 会拦；更新链需签名身份。
- **测试形态**：verify.sh 是手写 CLI 套件；大改 UI 后需补 UI 冒烟（截图验收）。