# 界面、窗口代际与系统集成

> 液态玻璃窗口的前提条件、系统 chrome 的边界、MDM 工具栏契约，以及接入了哪些 macOS 原生能力。
> 返回 [README](../README.md) · 产品契约见 [DESIGN.md](DESIGN.md)

## 窗口框架与液态玻璃 UI（macOS 26+）

### 关键：链接 SDK 决定窗口 chrome 代际

macOS 26+ 不只看系统版本，还看主可执行文件 `LC_BUILD_VERSION` 的 **sdk 字段**来决定是否给 app 新版窗口外观。SwiftPM 会把部署目标同时写进 `minos` 和 `sdk`：`platforms: [.macOS(.v14)]` 产出的二进制是 `minos 14.0 / sdk 14.0`，即便用 Xcode 27 SDK 编译、跑在 macOS 27 上，AppKit 仍会**降级成不透明旧标题栏 + 老式红绿灯**。这不是控件画得不够，而是整个 chrome 被系统换掉了。

修复分两层，均已固化：

| 位置 | 做法 |
|---|---|
| `macos/Package.swift` | `linkerSettings: [.unsafeFlags([... "-platform_version", "macos", "14.0", "26.0"])]`，让 `swift build` / `swift run` 的二进制声明 sdk ≥ 26 |
| `scripts/build-app.sh` | 打包时用 `vtool -set-build-version macos <minos> $(xcrun --show-sdk-version) -replace` 提升到实际 SDK（本机 27.2），再统一重签 |

自查：

```bash
vtool -show-build build/Siphon.app/Contents/MacOS/Siphon | grep -E 'minos|sdk'
# minos 14.0 / sdk 27.2  ← 新版红绿灯与玻璃工具栏生效
```

实测对比：仅把 sdk 从 `14.0` 改成 `27.2`（UI 代码零改动），红绿灯即从实心圆变成带玻璃圆形底座的新样式，侧栏开关与顶部按钮自动合并进系统玻璃胶囊，失焦时整套玻璃按系统规则变灰。

### 系统 chrome 不手绘

| 规则 | 落地 |
|---|---|
| 窗口控件由系统绘制 | 红绿灯、圆角、统一标题栏、侧栏玻璃全部交给 AppKit；不叠加自定义背景、描边、着色或 `.glassEffect` |
| 工具栏玻璃由系统绘制 | 只用标准 `ToolbarItem` / `ToolbarItemGroup` / `Menu` / `.searchable`；Apple 明确要求移除栏后自定义背景，否则破坏滚动边缘效果 |
| 玻璃只属于浮层控件 | 任务列表、正文、进度条、检查器 `Form` 保持不透明；自定义玻璃仅用于行内圆形按钮与表单中的浮层控件（`Glass.swift`） |
| 空状态用系统组件 | `ContentUnavailableView`，不再自绘玻璃卡片 |
| 侧栏底部用普通内容 | 侧栏本身已是玻璃，再叠玻璃卡片会双重合成；下载位置与引擎状态改为纯文本行 |
| 滚动边缘柔化 | `.scrollEdgeEffectStyle(.soft, for: .top)` |
| 微小元素不用玻璃 | 协议徽章保留彩色胶囊，避免失去对比度 |

### 顶部统一工具栏（MDM 11 项，全部直达）

工具栏只保留 MDM 的 11 个动作，按用途分四类（`ToolbarItemGroup(placement: .primaryAction)`；macOS 26+ 在队列组前加 `ToolbarSpacer(.fixed)` 分隔）：

- **添加**：`Add URL`（⌘N）、`Add Torrent`（`.torrent` / `.metalink` / `.meta4` 文件选择器）
- **传输**：`Resume`、`Stop`、`Stop All`，按所选任务或全部任务执行；没有可操作任务时自动禁用
- **列表与设置**：`Delete`（二次确认，可移到废纸篓或仅移出列表）、`Delete Completed`、`Scheduler`；设置窗口走标准 ⌘,（应用菜单 → 设置…）
- **队列**：`Start Queue`、`Stop Queue`；左侧分类树选中具体队列时只作用于该队列，否则作用于全部队列

没有 `ellipsis`「更多」菜单：MDM 的工具栏不留折叠项，低频动作（Link grabber、稍后下载、查找、属性、校验和、批量添加）放在「任务」菜单。搜索仍是系统 `.searchable`，按任务名 / 规范化 URL / 原始专用链 / 协议名过滤；详情区不声明自己的 `.toolbar`，避免向窗口工具栏注入未分组的第四组。

### 详情呈现与侧边栏开关

当前主窗口是 MDM 式三栏布局：左侧分类树、中间任务列表与底部状态栏、右侧可选详情列。**不再**使用 `NavigationSplitView`，也不再依赖系统 `.inspector(isPresented:)`。原顶部四筛选标签没有保留：MDM 用分类树 + 每列过滤，因此列表不再持有恒为 `.all` 的 `filter` 状态；All Downloads / Unfinished / Finished / Queues 由分类树切换，列级过滤在表头右键「过滤…」，列显隐在「显示 → 显示列…」。

「菜单栏 → 显示 → 显示侧边栏」（⌘⌥I）由 `SiphonApp` 中的 `@AppStorage("Siphon.showInspector")` 驱动，控制面板显隐并跨启动保留，同一绑定下发给 `ContentView` 与 `SiphonCommands`：

- 面板关闭：点击任务通过 `.sheet` 打开 `TaskDetailView`；
- 面板开启：右侧显示 300 pt 的 `TaskDetailView` 详情列，点击任务只更新选中项、不再叠加 sheet；未选中时显示空状态提示。

早期版本把该绑定传成 `.constant(false)`，导致开关点了没有任何效果 —— 已修正为真实状态绑定，并把菜单栏对应项补齐（HIG：工具栏动作必须能从菜单栏访问）。

同列的预览窗格由「显示 → 预览窗格」（⌥⌘P，`@AppStorage("Siphon.showPreview")`）控制：选中任务后显示图片缩略图或 Finder 文件图标，以及大小、已下载、进度与来源；完成后可直接打开或在访达中显示。预览窗格优先于详情列占用右侧 300 pt。

`Downloads → 最近下载…` 打开应用内 Recent 视图：按 `completedAt`（新增字段，随 `tasks.json` 持久化）倒序显示最近 50 个完成任务，支持打开与在访达中显示。相同 1.2 秒窗口内完成的多个任务只弹一条「下载完成 · N 个文件」通知，并带「在访达中显示全部」动作；单个任务仍保留打开/定位动作。`Help → 键盘快捷键` 列出四组共 20 个快捷键；「任务 → 批量下载…」内新增星号/数字/字母序列生成器，生成 `{001..010}` / `{a,b,c}` 片段交给统一入口展开，⌘B 可直接把剪贴板里的多行链接批量入队。

**设置窗口**（⌘,，`Views/SettingsView.swift` + `Views/SettingsSection.swift`）是唯一入口，侧栏分五组 18 页：基础（通用 / 保存与分类 / 文件类型 / 下载 / 声音 / 语言与外观）、浏览器（浏览器扩展 / 站点与登录）、网络（连接 / 代理 / 远程访问）、性能与调度（速度 / 队列）、高级（账户 / 压缩与归档 / 系统集成 / 协议网关 / 关于）。「简洁 / 高级」开关控制侧栏精简程度：简洁只留日常六页，技术参数收进 `AdvancedDetails` 折叠区；高级展开全部页面与排障信息。

通用页是原「设置·通用」与「选项·通用」两个页面的并集：下载位置、后台运行、仅显示菜单栏、托盘点击行为、全局热键、开机启动、文件处理（同名文件 / 同一链接 / 删除前确认）、并发、下载弹窗、系统集成、传输统计与自动化（含安全隔离、多网卡、定时时段、完成后动作）。

卡片式页面沿用原「选项」的视觉骨架（`MDMPageIntro` + `MDMSection`）：文件类型管自动开始类型、排除站点/地址与最小体积；保存与分类管分类下拉、新建/编辑对话框、每类文件类型与子目录、单一目录、服务器创建时间与恢复内置分类；下载管进度面板行为、完成通知/动作、重复链接、User-Agent 自动/自定义与「仅入队」；连接管 1–32/128 连接、服务器例外（含引擎学习行）、每小时限额、超时与站点规则入口。所有开关都接到真实消费者：扩展 hello/rules、原生 HTTP 引擎（连接数 / UA / 超时 / 创建日期）、`DownloadStore`（目录、仅入队、删除确认、托盘）。browser-like TLS 指纹按既定取舍不做，页面以禁用行说明。

**兼容性**：部署目标仍是 macOS 14。`glassEffect`、`ToolbarSpacer` 等 26 API 全部收敛在 `if #available(macOS 26.0, *)`；14/15 回退到 `Material`、`.bordered` 按钮与标准工具栏，单一二进制覆盖两代外观。

**单窗口**：入口用 `Window` 而非 `WindowGroup`，避免每个 `magnet:` / `ed2k:` 链接新建窗口叠影，并消除默认「新建窗口」与 ⌘N 的冲突。

> 实测环境 macOS 27.2：用真实窗口截图验证空状态、双任务状态、失焦状态，确认分组胶囊、蓝色主操作、搜索字段、无底部悬浮条遮挡、列表无幽灵行。图标仍是标准兼容 `.icns`（系统自动套圆角）；Apple 的分层玻璃图标需 Icon Composer 生成 `.icon`，本机无该工具，故未包含。

---

## macOS 深度适配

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
`scripts/MakeIcon.swift` 是唯一的矢量源（CoreGraphics），`./scripts/make-icon.sh` 生成全部产物。设计遵循 macOS Big Sur+ 应用图标规范：

- **方形、不透明、不自带圆角**：由系统统一套用连续曲率圆角遮罩；已用 `NSWorkspace` 解析 `Siphon.app` 实测，系统渲染出的图标自动带圆角且无裁切
- **主体位于安全区**：单一白色圆润下载符号（箭头 + 落点横条），四周留白约 20%，不含任何文字
- **层次克制**：青蓝 → 靛蓝 → 紫的对角渐变、左上柔光、顶部玻璃高光、极淡的斜向流线（呼应「虹吸」），符号一次柔和投影
- **每个尺寸独立渲染**：16 / 32 / 128 / 256 / 512 及各自 @2x 共 10 张，而非从 1024 缩放；`<64px` 自动简化（去掉托盘与阴影、加粗笔画、纯白主体），菜单栏与列表视图下仍可辨识
- **主图无 alpha 通道**：`AppIcon-1024.png` 由纯 `CGContext` 输出 RGB；`.icns` 经 `iconutil` 生成并已往返校验 10 个尺寸齐全

除图标资源外，仓库还附带 `macos/Resources/Assets.xcassets/AppIcon.appiconset/`，可直接用 Xcode 打开。

> macOS 26 的**分层玻璃图标**需要 Apple Icon Composer 产出的 `.icon` bundle（含玻璃层与 Clear / Dark / Tinted 变体）。当前交付的是标准不透明 `.icns`，系统会自动套用圆角；本机未安装 Icon Composer CLI，因此没有生成 `.icon`。这与上文描述的界面液态玻璃是两件事。
