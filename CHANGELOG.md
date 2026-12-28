# 变更记录

本项目遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/) 的结构，版本号用 `vMAJOR.MINOR.PATCH`，`.app` 内另带单调递增的 build 号。

格式约定：**Added** 新增能力 · **Changed** 行为或契约变化 · **Fixed** 缺陷修复 · **Removed** 删除 · **Security** 安全加固。0.2.0 及更早的条目按提交历史归并，粒度为里程碑而非单条提交。

## [Unreleased]

### Added（Rust 端：站点规则的自定义头真正到达引擎）

站点规则里配的 `X-Token` 之类自定义头此前存进了任务选项却到不了引擎 ——
`EngineTask::from_record` 只投影 6 类白名单头（Referer / UA / Authorization / Cookie / Origin /
Accept），属「配了不生效」的一类静默缺口。现改为投影**全部非控制键**为头：六个常见头用规范
大小写并排在最前，其余原样保留，大小写不敏感去重、先到先得。

「什么算请求头」此前散在四处、各维护一份硬编码名单，边界还不一致：协议层只挡 4 个控制键，
HTTP 引擎与 aria2 / yt-dlp / lister 只挡 2 个，于是 `category` / `queue` / `paused` 这些
**调度参数**会被当成 HTTP 头发给服务器。现收成一处判定（`siphon-core::options`），四处统一引用。

### Security（Rust 端：站点登录凭据不再落进 tasks.json）

第 12 轮引入的站点登录凭据（`Authorization: Basic …`）随任务选项写进了 `tasks.json` ——
该文件是 0644（本机人人可读），而 `credentials.json` 才是 0600；base64 不是加密，等于把守在
0600 文件里的密码复制了一份到可读文件里。现改为：**凭据不进任务选项**，改由提交期从内存里的凭据表重新推导，且**按实际要下载的主机**
（`source`）匹配。预解析抓取仍用带凭据的临时选项（只在内存）；重启后续传照样能用
（`source` 落盘），且用的是当前凭据。用户**显式**给的 Authorization 照旧随任务落盘
（与 macOS 的非私密窗口语义一致）。

同时修掉上一版就有的**跨站泄露**：凭据跟着任务选项一路走，站点适配器把 URL 改写成 CDN
直链时，原站凭据被发到了 CDN。现在凭据只发给用户为它配过的那台主机；文件名探测器按它
自己的目标主机单独计算凭据（只在内存，不进任务选项）。

### Fixed（Rust 端：控制面测试间歇失败）

`control_plane.rs` 的用例打真实外网，而引擎连接超时 20 秒、`BlockingDriver::pause` 又必须
`join` 工作线程；测试读超时恰好也取 20 秒，两边赛跑导致间歇失败（`read_to_string` panic 于
`WouldBlock`）。在回退版上复现确认为既有 flake 后，把读超时提到 90 秒（大于引擎最坏上界）。

### Added（Rust 端「站点规则 + 站点登录」：对齐 macOS 站点与登录页，补 Basic 认证）

macOS 的「站点与登录」页核心是**站点规则**（Referer / UA / 自定义头 / 文件名前后缀），Rust 端此前
只有 `SiteRuleStore` 纯数据结构、没有落盘与控制面；GAP 里另记的「HTTP Basic 挑战」macOS 其实没有，
本轮作为 Rust 增强一并补上，共用 `add_url` 的补头通道。

- 站点规则整链：`ConfigView.siteRules` + `PersistedSettings.site_rules` + manager 持有，
  `add_url` 在 normalize 前后按 URL 补头、按最终 URL 给文件名套前后缀；设置页新增「站点规则」
  分节（折叠面板 + 每行 `Key: Value` 自定义头），只填空不覆盖调用方显式给的头。
- 站点登录（HTTP Basic）：`credentials.json` 增 `site_logins`（0600），`ConfigView.siteLogins`
  只回 host / username / `secretSet`、**不回密码**，写入语义同 Secret Key（不给=保留、空串=清除）；
  `add_url` 按 host 精确 / `*.domain` 通配匹配预置 `Authorization: Basic`（curl `--netrc` 同模型），
  不跨站泄露；设置页新增「站点登录」分节，密码框不回填、勾「清除」才发空串。

### Fixed（Rust 端请求头大小写：站点规则与 Basic 头存进 options 却到不了引擎）

`EngineTask::from_record` 原先只按小写键从 `options` 取头，规范大小写的 `Referer` /
`User-Agent` / `Authorization` 会存进 options 却不进 `EngineTask.headers`。改为大小写不敏感，
真机抓包确认 Basic 与规则头真正发到匹配主机、不发到不匹配主机。

### Added（Rust 端「网络代理 + 协议网关」设置：把库里的能力接成入口）

`siphon-protocols` 里的代理路由、S3 SigV4、IPFS 改写此前只有库没有入口：`ipfs://` 只能用写死的
`https://ipfs.io`，`s3://` 因缺凭据必然失败，代理只能靠环境变量（macOS 版的 18 页设置里这两页都缺）。

- `ConfigView` 增 `ipfsGateway`、`s3`（endpoint / region / accessKey / useHttps / secretSet）、
  `proxy`（mode `off`/`manual`/`system`、type、host、port、username、noProxy、secretSet、
  pacUnevaluated），`POST /config` 校验后写入并落 `config.json`，重启自动恢复。
- 秘密与非秘密分开落盘：S3 Secret Key、代理密码写 **0600 的 `credentials.json`**（临时文件 + rename、
  拒绝符号链接），`config.json` 保持 0644 且不含密钥；`GET /config` 只回 `secretSet`，永不回显。
  写入语义统一为「不给 = 保持原值、给空串 = 清除」。
- 手动 / 系统代理热改到引擎（含 curl 子进程环境），回环地址永远直连；系统只给 PAC 时不求值 JS，
  如实上报 `pacUnevaluated`。环境变量代理只在用户没配过时采用，不会被一次保存冻进配置。
- 设置页新增「网络代理」「协议网关」两节；密码框不回填，勾选才清除。
- 真机验证：写入 → 两类文件落盘（`credentials.json` 实测 0600）→ 重启恢复 → `ipfs://` 改写成网关
  URL、`s3://` 签成预签名 URL、任务确实经所配代理（失败在 `127.0.0.1:7890`）；1270 项测试全绿。

### Added（Rust 端「保存与分类」设置：新任务按分类落子目录）

Rust 版此前所有新任务都平铺在下载根目录，macOS 版的「按类型自动归类」未移植。
本轮接出完整链路：`ConfigView` 增 `autoCategorize` / `categoryFolders`，经 `set_config`
写入并落 `config.json`；新任务按「显式分类优先，否则按扩展名派生」落到分类子目录，
目录名可在设置页逐类修改；yt-dlp 任务同样吃分类子目录。BT / 磁力任务被排除
（librqbit 只认会话级目录，否则会显示磁盘上不存在的路径）。

- 分类目录名经 `safe_folder_name` 收敛为单层，`..` / `a/b` / 空白一律折成根目录，
  手改坏的配置无法把文件写出下载目录。
- `/config` 回传的是生效表（内置名 + 用户覆盖），客户端无需自行合并默认值。
- 真机验证：写入 → 落盘 → 重启恢复 → `.mkv` 落 `Movies/` 全通过；1252 项测试全绿。

### Changed（声音页默认收起提示音配置，四个事件从 12 行压到 4 行）

统一成原生分组表单后，声音页每个事件仍占三行（开关 / 提示音下拉 / 试听与选择文件按钮行），
4 个事件加两条重复说明把整窗塞满、必须滚动。

- 每个事件默认一行：事件名、当前提示音（灰色小字）、展开箭头、行尾开关；
  需要改声音时点箭头，才展开一行 `LabeledContent("提示音")`（下拉 + 试听 + 选择文件…）。
- 删掉与页头说明重复的「可为下载完成、失败、队列开始 / 结束分别设置提示音」尾注。
- 展开行与开关状态解耦，可以先配好声音再启用事件；`verify.sh` 加反向守卫防止旧的三行写法复活。
- 真机验证：默认态一屏放下且留白充足，展开后仍一屏放下；开关可点击、下拉可弹出菜单。

### Changed（设置窗口统一成一套容器 / 一套控件规格）

同一个设置窗口里并存两套视觉系统：11 个 MDM 页是 `ScrollView` + 灰底圆角卡片
（`MDMSection`），其余 7 页是原生 `Form(.grouped)`。切侧栏就换一套外观，开关也有大有小、
有的贴文字有的靠右、数值行把标签夹在两个输入框中间。

- 18 个页面全部改为原生分组表单：`Form { Section(…) { … } }.formStyle(.grouped)`。
  `MDMSection`、`MDMPageIntro`、`card(_:)` 三件套删除，`verify.sh` 加反向守卫防复活。
- 页内各写各的引导文案收敛为页头一处：`SettingsSection.subtitle` 提供一句话说明，
  `SettingsView.pageHeader` 统一画「图标 + 标题 + 说明」，所有页面同高起步、不再各自缩进。
- 控件规格统一：删掉所有 `.controlSize(.small/.mini)`；开关一律在行尾、同尺寸；
  数值行统一 `LabeledContent`（标签左、输入框右、单位灰字）；`Picker` 统一菜单样式
  （只有窗口底部的「简洁/高级」保留分段，那属于窗口 chrome）。
- 12 类跨页重复设置（剪贴板、yt-dlp、本地接口、代理、站点规则、归档、每主机、通知、
  下载弹窗、并发数量、重复链接、每小时限额）各自只留一个归属页，不再在两页挂了用法不同的控件。
- 星期多选抽成 `SettingsWeekdayChips`，通用页与队列页共用一份实现。
- 「选择文件…」按钮：`files[event].map { … }` 在值为空串（而不是 nil）时返回空标题，
  于是画成一个没有文字的灰块；改用 `fileButtonTitle(for:)`。
- 新增 11 条英文译文（上传/下载上限、低速阈值、时段、网关地址、区域、访问密钥、新任务入队等），
  键集 663 → 697；硬编码中文字面量 925 → 917（棘轮基线仍 981）。
- `verify.sh` 新增守卫：`LabeledContent` 必须出现在数值行、分号粘连写法 `Text(…); TextField(…)`
  一律不允许、分组表单行间不许再插 `Divider()`、插件开关不许缩到行首。
- 复查收尾：`MDMOptionsView+Advanced.swift` 因本轮新增行涨到 526 行，把 `MDMArchivesPage`
  拆到 `MDMOptionsView+Archives.swift`（457 / 68 行），并给设置视图扩展文件加 500 行上限守卫；
  下载页与队列页同名区块「队列」改名为「新任务入队」，避免两页看起来是同一块设置。

### Fixed（设置开关点了不动 / 同一窗口混用勾选框与滑动开关）

「站点与登录」里的「智能识别（仅下载类链接）」「解析视频站链接为直链」点下去毫无反应：
值其实写进了 `UserDefaults`，但绑定是 `Binding(get:set:)` 直接读盘，SwiftUI 收不到变更通知，
控件就一直画着旧值。同类写法还散落在通用页、下载页、保存与分类页、关于页。

- 需要副作用的项改为可观察存储：`DownloadStore.clipboardSmartDetection`（`@Observable`）。
- 其余全部换成 `@AppStorage`（唯一会主动通知 SwiftUI 的持久化绑定）；`ProxyRouter`、
  `UpdateChecker`、`GalleryDlResolver` 这类静态访问器改用 `@State` 镜像 + 写穿。
- 原先藏在 binding `set` 里的副作用（Dock 进度、菜单栏样式、仅菜单栏模式）改挂 `.onChange`。
- 设置窗口统一 `.toggleStyle(.switch)`：macOS 把裸 `Toggle` 画成勾选框，之前有的页加了
  `.switch`、有的没加，同一个窗口因此混着两种控件。
- `verify.sh` 新增 `[26c/34]`：设置视图不得再出现 `get: { UserDefaults`，并守住统一开关样式。

### Fixed（设置页崩溃：`%@` 占位符被喂了数字）

打开「语言与外观」页会让整个应用崩掉：`EXC_BAD_ACCESS` at `0x64`，栈顶是
`MDMI18n.t` → `String(format:locale:arguments:)` → `objc_opt_respondsToSelector`。原因是
`MDMI18n.t("界面缩放：%@%%", Int(theme.scale * 100))`——`%@` 要的是对象指针，`String(format:)`
把 `100` 当指针解引用，`0x64` 正是 100。这类调用不止一处（下载页、地区页、任务详情、下载弹窗
的计数都是同一个写法），只是没人点到过。

- `MDMI18n.t` 先把每个参数 `String(describing:)` 成文本，再做 `%@` 的顺序替换（`%%` 仍是 `%`，
  其它 `%x` 原样保留），不再把数值交给 CoreFoundation 当指针。全部目录键只有 `%@`，无 `%d`/`%f`。
- 新增 `macos/Tests/I18nTests`（11 条断言，含数字/浮点/布尔/缺参/`%%`/未知占位符），
  `verify.sh` 加 `[26b/34]` 步骤与「不得再 `String(format: value, arguments: args)`」守卫。

### Fixed（更新检查：分支归档 tag 不再被当成新版本）

`releases.atom` 按 **ref 创建时间**排序，而且除正式发布外还带**裸 tag**。`archive/windows-native`（2026-12-11，老结构 Windows 分支的 annotated tag）因此排到 feed 最前，而旧实现抓到第一个 `/releases/tag/` 命中就当版本——macOS「关于 → 软件更新」显示 **新版本 `archive%2Fwindows-native`**、「该版本未提供校验值，点安装会打开发布页」，真正的 0.6.4 反而看不到。两个缺陷叠加才发作：tag 的 `/` 在路径段里编码成 `%2F`，而 `isNewer` 遇到非数字段退回字典序，`"archive…" > "0"` 恒真。

- 新增 `UpdateChecker.versionFromTag`：去掉前导 `v` / `V` 后核心必须是 2–4 段纯 ASCII 数字（`-` / `+` 之后的后缀原样保留），否则不算版本；顺带做百分号解码，版本号里不再出现 `%2F`。
- Atom 解析改为**逐 `<entry>` 扫描**、取第一个版本形态的 tag，更新说明取自被选中的那条 entry（以前永远取第一条）。
- REST 的 `tag_name` 同样过闸；不通过时降级到 Atom，而不是报「GitHub 返回了无法识别的内容」。
- 资产选择跳过 Windows / Linux 包（`windows` / `win32` / `win64` / `.exe` / `.msi` / `linux` / `android` / `.apk` / `.deb` / `.rpm`），一个 release 同时挂多平台包时不会挑错。
- Rust `siphon-update` 同步修好（`version_from_tag` + 逐 entry 扫描）；Windows 端按 `windows/HANDOFF.md` §8 跟进。`shared/contracts/self-update.v1.md` 的发现顺序与版本口径同步，`verify.sh` 与两端离线测试各补断言。

### Fixed（打包：资源落点）

- `scripts/build-app.sh` 把 `Contents/Resources/...` 全部写成了 `Contents/macos/Resources/...`——仓库重构（`50183a9`）把源码路径前缀误加到了**目标**路径上，而 `Contents/macos` 从未被创建。结果是语言包、图标、`aria2c`、`SiphonNM`、浏览器扩展、第三方许可在装配阶段就 `cp` 失败，打包根本走不完；运行时又只看 `Contents/Resources`（`Bundle.main.url(forResource:)`、`resourceURL/i18n`、`CFBundleIconFile` 三处），即便目录凑巧存在也读不到。15 处落点改回 `Contents/Resources`。
- `verify.sh` 新增守卫：`build-app.sh` 不得再出现 `CONTENTS/macos`。

### Fixed（错误契约统一：code 与状态行同源）

审计最后剩下的是「契约说一套、实现做一套」：`docs/API.md` 承诺每个失败响应都带 `code`，但 401/403 只给了 `{"ok":false,"error":…}`；`AutomationError` 里 `unauthorized` / `forbidden` / `conflict` / `idempotencyConflict` 四个 case 从未被抛出，`code` / `message` / `httpStatus` 也没有读取方；而 `RESTRouter` 把同一套错误码重写成了 16 处字面量。

- `AutomationError` 独立成文件（`Automation/AutomationError.swift`），新增 `statusText`（状态行）、`body(reason:)`（统一响应体）、`init(code:message:)`（反解）。`code` ↔ 状态 ↔ 响应体同源，传输层与其测试可以只编这一个文件。
- `NativeMessagingServer` 全部经 `reject(_:reason:)` 出错误：401/403 补齐 `code`（`unauthorized` / `forbidden`），409 走 `idempotency_conflict`，MDXP 未启用与未知路径走 `not_found`，请求体不是 UTF-8 走 `invalid_params`。
- **状态行不再靠猜**：同步 REST 路径原先用 `text.contains("\"ok":false") ? "400 Bad Request"`，于是 `not_found`、`conflict`、`upstream_failure` 全被标成 400。新增 `statusLine(forBody:)`，按响应体的 `code` 出状态行（404 / 409 / 502 …）。
- `RESTRouter` 的 16 处 `fail("not_found", …)` 改为 `fail(.notFound(…))`，错误码回到 `AutomationError.code` 单一口径；`DownloadStore+Integrations` 的两个兜底响应体也补上 `code`。
- 幂等文件名两处字面量合并为 `AutomationService.idempotencyFile`；`AutomationIdempotency` 写盘前自建父目录（`dataDirectory()` 只解析路径，目录不存在时原来会静默写失败）。
- `verify.sh` 新增守卫：传输层不得再手写 4xx 状态行、`RESTRouter` 不得再出现 `fail("` 字面量、状态行必须由 `statusLine(forBody:)` 决定。`NativeMessagingTests` 新增 35 条断言，覆盖 8 个错误码的响应体 / 状态行 / 反解一致性。

### Removed（死代码清仓第四轮）

扫描口径换成「词法级零引用」：先剥注释/字符串（保留 `\(…)` 插值内的真实调用），再统计每个声明在全仓的出现次数，因此框架回调、`@main`、`Info.plist` 里声明的 selector 都能排除掉。

- **两套与既有实现重复的表**：`MDMMetrics`（行高/内边距常量表，实际缩放一直走 `MDMThemeStore.scaled(_:)`）与 `AutoCategorizer`（7 类扩展名表，实际归类走 `CategoryStore` 内置分类）。`MDMCategory.folderName` 是第三份同义目录名，同样零读取。三处一并删除——重复表正是最容易与真实行为分叉的地方（`AutoCategorizer` 有「图片」目录，`CategoryStore` 没有）。
- **零引用类型**：`MDMQueue`（连同 `keepsCompleted`）、`UnavailableED2KBackend`（连同只有它抛出的 `ED2KError.backendUnavailable`）、`MDMCaptureKeysSheet`（已由 `MDMOptionsView+FileTypes` 的同名面板覆盖）。
- **零引用视图修饰器**：`glassPill` / `glassCircle` / `glassMorphID` / `glassMorphTransition` / `softScrollTopEdge`。真正在用的只有 `glassCard` / `glassButton` / `GlassGroup`，文件头注释同步收窄。
- **零引用成员**：`EngineCapabilities.supports`、`SiphonProtocol.isP2P` / `isFrontEnd`、`MDMCategory.isRoot`、`MDMProduct.appID` / `longName`、`CookieJar.cookieCount`、`I18n.allKeys`（注释声称「extractor 与完整度页面在用」，实际都没用）、`TaskPersistenceWriter.performedWrites`、`TrackerManager.sourcesKey`、`DownloadStore.conflictPrompter` 访问器（`_conflictPrompter` 本身在用）、`HTTPDownloadEngine.rampInterval`（慢启动的 2 s 由 `SegmentCoordinator` 自己硬编码）、`Aria2TorrentBackend.torrentLog`、`ArchiveManager.VerifyResult.isHealthy`、`SettingsSection.usesCardLayout`、`ED2KOpcode` 中 8 个从未收发过的操作码 + `dwordTag`。
- **服务层重复的幂等执行器**：`AutomationService.executeIdempotent` 与 `persistIdempotency`——`Idempotency-Key` 的重放/409 一直由 `NativeMessagingServer` 的传输层做，这条路没有调用者。同时把落盘补上：`AutomationIdempotency` 现在在 `record` 后把缓存异步写进 `automation-idempotency.json`（utility 队列，不在传输队列上做 I/O），`loadIdempotency` 因此不再读一个从不存在的文件。
- **8 个孤立文案键**（`queue.main` / `queue.synchronization` 与已删面板的 6 条）从 macOS + Windows 92 个 TSV、三份内嵌字典与 `shared/i18n/keys.txt` 一并移除，键集 671 → 663。

### Changed（同上）

- `verify.sh` 新增两组守卫：已删的死类型/修饰器不得无调用者复活；表格度量必须来自 `MDMThemeStore.scaled`。原先锁 `struct MDMMetrics` 的「真实缩放」断言改为锁 `func scaled`。
- `windows/FEATURE-INVENTORY.md`、`windows/PORTING-AUDIT.md` 的 C7/E5 行改指 `CategoryStore.defaultBuiltins` / `MDMThemeStore.scaled(_:)`，并注明 macOS 侧没有「图片」目录（图片落 General），Windows 若保留 7 类属自有扩展。

### Changed（接线审计第三批）

- **事件日志写盘移出主线程**：`DownloadStore` 是 `@MainActor`，而 `TaskEventLog.record` 每条事件都做 `FileHandle.synchronize()`——一批任务同时完成时（队列结束是最常见的一次多条事件）主线程被逐个 `fsync` 拖住。现在内存环形缓冲仍在调用线程同步更新（进度窗口读同一份数据），JSONL 追加与压缩改到串行 utility 队列，新增 `flush()` 供测试与 `applicationWillTerminate` 排空；新增「文件不会无限增长」的单测。
- **通知开关改为单一数据源**：同一个偏好原来在「完成与通知」「事件提示音」「系统集成」三个页面各持一份 `@State` 并手动读写 `UserDefaults`，改一处另两处要重开窗口才同步。三处统一为 `@AppStorage("Siphon.notificationsEnabled")`。
- **⌘A 全选**：`DownloadStore.selectAll` 此前无调用者，列表也没有全选入口。菜单「任务 → 全选」发通知，列表按当前分类 / 队列 / 搜索过滤后的可见行应用，而不是无差别选中全部任务。
- **全局做种上传限速**：`Aria2TorrentBackend.setGlobalUploadLimit`（`max-overall-upload-limit`）此前零调用。设置 → 速度新增「做种上传限速」，值持久化并在 aria2 每次启动后重新推送（该上限存在 aria2 自己的配置里，只放内存会在重启后丢失）；下载限速不受影响。
- **退出时回收路由器端口映射**：`PortMapper.unmapAll()` 此前零调用，用户在设置页点过「映射端口」后退出，UPnP / NAT-PMP 转发规则会一直留在路由器上（指向一个已经不存在的进程）。现在 `applicationWillTerminate` 先删除本次创建的映射再退出。
- **去掉「浏览器式 TLS 指纹」假开关**：`.constant(false)` + `.disabled(true)` 的开关会让用户以为功能存在只是没开。改为一行说明（需要 curl-impersonate 类辅助程序），不再渲染不可用的控件。

### Removed（接线审计第三批）

- **aria2 无法实现的 Blocklist 接口**：`TorrentBackend.reloadBlocklist` / `supportsBlocklist` 全仓零调用且恒抛「需要 librqbit helper」，与 `torrent-rename` 同类，从协议与 aria2 实现一并删除（`MDM-GAP` H8 记为「不做」）。
- **Debrid 主机在线状态**：`HostStatus`、`hostStatus`、`refreshHostStatus`、`status(for:)` 只在内部写入、没有任何界面读取，整块删除；`unrestrict` 仍记录 `lastError`。
- **无调用者的便利 API**：`SiteAdapterRegistry.isKnownSite`、`PlaylistImporter.extractURLs`、`ED2KEngine.hashOfFile`、`DownloadStore.taskProxy`。代理设置的读取逻辑下沉为 `DownloadTask.proxySetting`（详情页初始化改用该属性，大小写不敏感的处理只保留一处）。
- **第二轮零调用清理**：`ProxyRouter.applyProxy`（引擎各自调用 `proxyDictionary(for:)`）、`NativeMessagingHostInstaller.chromiumHostDirectories` / `firefoxHostDirectories`（`hostDirectories()` 已覆盖）、`I18n.localize`（与 `I18n.t` 逐行重复）、`DownloadStore.mdmListAnswer`（`AutomationService.list` 自己组装应答）、`BrowserCaptureRules.resetSeen`、`ProductIdentity.stateURL` / `stateSuffix`。`MDM-GAP` E6 与 `docs/ARCHITECTURE` 同步改为只承诺 `.mdm.part` 侧车。

### Added（接线审计第三批）

- `verify.sh` 新增 8 组接线守卫：事件日志不得回到主线程且退出前 flush、退出时回收 UPnP/NAT-PMP 映射、⌘A 必须走可见行、通知偏好只能有一个 `@AppStorage` 源、上传限速必须接到 aria2 并在重启后重推、不得重新引入 Blocklist 接口、视图不得渲染永久禁用的开关、已删的死 API 不得无调用者复活。
- 新增两个文案键（「做种上传限速」及其说明）并同步 macOS + Windows 92 个 TSV、三份内嵌字典与 `shared/i18n/keys.txt`（670 → 671）；同时清掉「浏览器式 TLS 指纹」的孤立键。审计棘轮基线由 984 下调到 981（新增文案全部走 `MDMI18n.t`，未新增硬编码）。

### Added（体验收尾）

- **事件日志跨重启保留**：`TaskEventLog` 从纯内存环形缓冲改为 JSONL 落盘（`~/Library/Application Support/Siphon/task-events.jsonl`），每 200 次追加压缩一次；新增可注入目录的初始化钩子与独立单测，验证重启后仍能查看任务状态变化，损坏行会被跳过而非丢失全部历史。
- **归档完整性校验与坏档重下**：已完成任务若为可识别归档，详情页提供「校验归档」（zip 用 `unzip -t`、tar 用 `tar -tf`、7z/rar 用 `7z t`），损坏时给出一键「重新下载」——复用原链接、选项与校验和，由既有冲突策略生成新文件名，绝不覆盖损坏副本。校验命令映射为纯函数并有单测。
- **其余外部工具的终端一键安装**：ffmpeg / gallery-dl / 7z 没有 yt-dlp 级别的带校验和独立 macOS 构建，因此不臆造静默下载器；检测到 Homebrew 时显示「在终端安装」，打开含固定命令的终端脚本供用户审阅后执行，未安装 Homebrew 时保留复制命令与官网入口。

### Removed（接线清理）

- **删除 `RemoteControlServer` 存根**：357 行、含自签 TLS 监听与内嵌页面，但全仓零调用；`loadOrCreateIdentity()` 只查钥匙串、不会生成证书（无身份即抛错），且 `/api/tasks`、`/api/add`、`/api/pause|resume|remove` 没有任何令牌校验。接一个开关只会得到一个「启不来、起来了也不安全」的后门，故整体删除；配对状态机与设备列表（MDXP）保留，远程页面仍按既定决策暂缓。
- **连接表移除恒空的「国家 / RTT」**：`MDMEngineSnapshot` 从 `Siphon.ServerCountry` / `Siphon.ServerRTT` 读取，而全仓没有任何写入点（aria2 `getPeers` 与 HTTP 分段引擎都不上报国家或往返时延），界面因此永远不显示这两项。删除字段、构造参数与渲染分支；需要时按「离线 IP 表 + 实测 RTT」重做，而不是留一个空壳字段。
- **`torrent-rename` 从所有对外承诺中移除**：`aria2` 不提供 torrent 内单文件重命名的 RPC，后端一直恒抛 `unsupported`，但同一条命令仍出现在 CLI 用法、`POST /torrent/rename`、OpenAPI 文档和 `AutomationSchema` 的 `torrentRename` 定义里——调用必然失败。本轮从 CLI 命令与用法、REST 路由、OpenAPI 路径与 `TorrentRename` schema、自动化 schema、原生消息白名单以及 `TorrentBackend.renameFile` / `supportsFileRename` 一并删除；OpenAPI 现在声明 25 条路径、CLI 27 条命令分支。
- **删除零调用的 `ArchiveTestRepairService`**：163 行的 ZIP 逐条目 CRC 校验与成员恢复只在测试里被调用，生产入口为零；归档「修复」的实际路径是「校验归档 → 损坏则重新下载」。同时移除其专属单测与 `verify.sh` 的编译/存在断言，`RemoteZIPReader` 的解析测试保留。

### Fixed（接线清理）

- **SQLite 任务索引第一次有了读路径**：索引在每次保存时按行 upsert，但 `loadAll()` 只有测试调用——纯写入开销，还多了一个会漂移的真相源。现在当 `tasks.json` 连同三代备份都无法解码时，启动会从索引恢复任务并给出明确提示；JSON 仍是权威，索引只做最后兜底。
- **归档「重新下载」落回原目录**：此前只复用链接、选项与校验和，不传目录，重新下载的文件会落到默认下载目录（开启自动分类时还会再嵌一层同名类型文件夹）。`add` / `addNormalized` / `enqueueMedias` 新增 `exactDirectory`，重新下载传入原任务的父目录，由 `taskDirectory` 跳过分类推断。
- **归档页错误提示归位**：`ArchiveManager.lastError` 同时服务自动解压与后处理命令，原先只渲染在「完成后处理命令」区块内，解压失败看起来像命令有问题；现改为页面级状态行，显示在两个区块之上。

### Added

- **外部工具检测与一键安装**：设置 → 系统集成新增「外部工具」区，集中显示 yt-dlp、ffmpeg、gallery-dl、7z 的安装状态、版本与路径；yt-dlp 可从 GitHub 官方发布下载并按 `SHA2-256SUMS` 校验后安装到 `~/Library/Application Support/Siphon/Tools/`，其余工具提供可复制的安装命令与官网入口。四款工具都支持自定义路径覆盖，解析器与 ffmpeg 探测均读取该覆盖；工具放在应用包之外，自更新不会删除。
- **进度窗口事件流与逐连接速度**：`TaskEventLog` 记录真实状态跃迁，进度窗口新增「事件」标签按时间倒序展示最近 30 条；原生 HTTP 引擎的 EWMA 分段速度接入连接表。逐连接的「国家 / RTT」已随本轮清理移除（无引擎上报，见 Removed）。
- **BT 默认值可由新任务继承**：设置页新增「新任务默认顺序下载」与「新任务默认校验完整性」，在任务提交时写入 aria2 的 `stream-piece-selector` / `check-integrity`；已存在任务仍可在 BT 进度面板单独调整。
- **视频字幕选择**：新建下载对话框在视频站点链接下提供字幕档位（不下载 / 跟随界面语言 / 中文 / 英文 / 中英双语）。选择经 `Siphon.Subtitles` hand-off 键传入 yt-dlp，生成外挂字幕文件，本机有 ffmpeg 时同时嵌入；该键不会被误当作 HTTP 头发给站点。
- **默认字幕档位覆盖所有视频入口**：设置 → 系统集成的 yt-dlp 区新增「新任务默认字幕」，浏览器视频按钮、CLI 与本地接口提交的视频任务在共同入队点 `enqueueMedias` 继承该默认值；新建下载对话框中的单次选择（含「不下载字幕」的空值信号）优先，不会被全局默认覆盖。
- **本地化硬编码清理（第二轮）**：把 8 个高集中视图的 126 处静态 UI 文案接入 `MDMI18n.t`，新增 126 个键并给出英文译文；审计基线从 1111 降到 985 并下调棘轮，键集扩至 670（现为 671），macOS + Windows 92 个 TSV 与内嵌目录同步。
- **多平台目录分区**：仓库顶层重排为 `macos/`（Swift 客户端，源码/资源/测试/i18n）、`windows/`（C# WinUI 3）、`rust/`（Rust 客户端，详见下条）、`shared/`（跨平台共享键集与规则用例）、`third_party/`（借鉴登记与同步）。各平台的命名、依赖与构建链互不相交；脚本、文档与 CI 的路径引用同步更新，`verify.sh` 全绿。
- **Rust 客户端**（`rust/`）：已实现为 15 个 crate 的 Cargo workspace，含 egui/eframe GUI、任务核心与调度、HTTP / BT / eD2K / 外部工具 / 本地 / 流媒体引擎、aria2 兼容 JSON-RPC、REST / MCP、Native Messaging 网关与宿主清单安装器、CLI、无界面宿主、macOS 打包与自更新。命名、端口、产物目录与宿主名均与 Swift 版隔离；根级 `verify.sh` 不扫描它，按 `rust/README.md` 独立构建验证。
- **借鉴项目的可控同步机制**（`third_party/`）：`upstreams.toml` 登记 8 个上游的 remote、许可证、参考文件 SHA-256 与已移植文件；`scripts/sync-upstreams.py` 的 `check` / `check-local` / `check-remote` / `incoming` 模式只把上游变化暂存到 `third_party/incoming/` 并打印差异，**绝不覆盖本地改动**；`ATTRIBUTION.md` 由登记表自动生成，逐文件标注来源与许可。AGPL/GPL 上游只移植思路、不引入源码。
- **共享文案键集**（`scripts/sync-shared-i18n.py`）：把 macOS 与 Windows 两端 `en.tsv` 的键抽到 `shared/i18n/keys.txt`（当前 671 个），`verify.sh` 增加一致性断言，防止一端加键另一端静默回退到键名。
- **最近自定义限速值**（FluxDown `speed_limit_recent.rs`，AGPL-3.0-only）：内置档位不占最近三位、重复值前移而非追加、非正整数与字符串丢弃。纯函数实现在 `SpeedLimitRecent.swift`，接进偏好键与设置页；`shared/specs/speed_limit_recent_cases.tsv` 是三端共用的用例来源。

- **aria2 兼容的 JSON-RPC 端点**（`POST /jsonrpc`）：`addUri` / `tellStatus` / `tellActive` / `tellWaiting` / `tellStopped` / `getFiles` / `pause` / `unpause` / `remove` / `pauseAll` / `unpauseAll` / `purgeDownloadResult` / `getGlobalStat` / `getGlobalOption` / `changeGlobalOption` / `getVersion` / `saveSession`，含 `system.multicall` 与 `system.listMethods`。gid 由任务 UUID 前 16 位十六进制派生，无需会话表即可反查。据此 AriaNg、Motrix 的 Web 扩展与既有 aria2 脚本可直接驱动 Siphon，不必再装 aria2。`out` 只保留最后一段路径，远程调用者无法用 `../` 跳出下载目录；`header` / `referer` / `user-agent` 翻译成引擎认识的请求头。未实现的 BT 专用方法返回 `-32601`，而不是假装成功。
- **OpenAPI 3.1 描述**（`GET /openapi.json`）：26 条已实现路径、bearer 认证与请求体 schema 全部声明。第三方可直接生成 SDK，AI 客户端也能靠它自发现能力；`verify.sh` 断言文档里每条路径在 `RESTRouter` 里确实有对应分支，防止文档漂移。
- **连接数顾问**（`SegmentAdvisor`）：每任务并发不再只按体积分两档，改为「每段至少 1 MiB」+「CPU 核数 + 2」+ 用户设置三者取最小，并回报被压缩的原因（写进诊断日志）。服务端不支持 Range 或总大小未知时固定单流。7 个边界用例进了 `SegmentTests`。
- **转封装前的 2 倍磁盘预检**：HLS 音视频合流与 DASH 扁平化都会在源文件仍在的情况下写新容器，峰值约为 2 倍源体积。现在预检按 `peakMultiplier: 2` + 64 MiB 固定余量计算，空间不足时优雅降级（保留可直接播放的分片文件），而不是在最后一步撞 ENOSPC 白费整次下载。
- **第三方许可随包分发**：`macos/Resources/ThirdPartyNotices/`（aria2 的 GPLv2 全文、OpenSSL 许可、组件清单与源码地址）随 `.app` 进入 `Contents/Resources/ThirdPartyNotices`，DMG 里另在 `.app` 同级放一份 `Licenses/`。捆绑 GPL 二进制必须带许可文本，此前只发二进制。
- **本地化债务的度量与棘轮**：`tools/i18n/audit.py` 统计未走 `MDMI18n` 的字面量（当前 984 条，按文件给出分布），`--check` 只允许下降不允许上升，已接入 `verify.sh`。
- **任务列表页接入语言目录**：空状态、删除确认、拖放提示改走 `MDMI18n.t`，简繁英三语补齐键。
- **⌘K 命令面板**：全局注册第二个 Carbon 热键（与 ⌥⌘D 互不干扰），搜索式面板列出 10 个常用动作；`CommandRegistry` 只存可测试的元数据，动作执行交回 `ContentView.runCommand`，不复制业务逻辑。中英三语标题与快捷键说明已入目录。
- **GitHub 镜像解析**（gopeed `githubmirror` 模型）：release / raw 链接追加 gh-proxy 与 jsDelivr 候选，官方 URL 永远排第一；API、带凭据与非 GitHub 主机不改写。候选进入既有 `MirrorSelector` / `HostHealthStore` 按测速与健康度排序，设置页可关闭。15 个纯函数测试覆盖去重、凭据拒绝与路径规则。
- **SQLite 派生任务索引**：`tasks-index.sqlite3` 以 WAL 模式按行保存任务，只 upsert 变化的记录；可按状态直接计数，不必解码整表。JSON 仍是权威快照并保留三代备份与坏文件保护，索引可随时从快照重建。规范化键序避免 `JSONEncoder` 键顺序抖动导致的误写。19 个独立测试覆盖增量、状态迁移、删除与重开。

### Changed

- **文档口径同步**：README、CONTRIBUTING、docs/UI、docs/DESIGN、docs/TESTING、docs/API、MDM-GAP 与商店清单按当前代码对齐：最新 Release 为 v0.6.4（build 12）、macOS 工程 257 个源文件、语言目录 670 键 / 未覆盖字面量 984 条、工具栏 8 槽 + 更多菜单、Rust 已是独立 Cargo workspace。历史里程碑以原日期保留，当前事实以代码与本节为准。
- **README 改为三平台定位**：此前 README 只描述 macOS，`windows/` 还写作「仅说明、不在构建链内」。现补「平台与状态」表，按真实代码交代 macOS（Swift，功能基线）、Windows（C#/.NET 8 + WinUI 3，P0 链路 + MSI 脚本）与 Rust（15 crate、egui、跨平台）的技术栈、完成度、构建命令与独立构建链；能力摘要、安装资产与 `verify.sh` 明确标注为 macOS 端口径。
- **Safari 扩展明确不做**：签名公证与 Safari 扩展一并记为已定决策（2026-12-12）。`MDM-GAP.md` 的 K3 行从「P2 待办」改为「不做」，P4、阶段 5 与决策节同步；`docs/DESIGN.md`、`dist/STORE_LISTING.md`、`docs/EXTENSION-STORE.md` 一并改写，避免后续按待办排期。
- **任务列表刷新改为差量**：`updateNSView` 此前在每次 store 变更时无条件重设主题（遍历所有行视图 + 强制 `tile()` 重布局）并重绘全部行列；进度是每个活跃任务 4 次/秒，滚动因此掉帧。现在主题按「主题/外观/深色/缩放/自定义主题」签名短路，绘制只覆盖可见行，筛选表头只在筛选集合或语言变化时重建；`TaskListView.visible` 由每帧算两次改为一次。
- **任务列表写盘移到后台**：`tasks.json` 的整表编码与原子写在主 actor 上执行，千级任务时一次状态变化会卡住主线程几十毫秒。现在由 `TaskPersistenceWriter` 在专用串行队列上编码并写盘，连续变更合并成一次写（N 次保存在突发里最多两次落盘），`applicationWillTerminate` 用 `flushPersistence()` 等它排空。坏文件保护与三代备份轮转逻辑不变。
- **`ArchiveManager` 拆到 500 行以内**：后处理命令执行移入 `ArchiveManager+PostProcessing.swift`，跨文件访问的 `queue` / `setLastError` / `clearLastError` 按项目约定降级为 internal。
- **CLI 不再硬编码版本号**：`--version` 从 `.app` 的 `CFBundleShortVersionString` 读取（此前印 `0.5.1`，而应用已是 `0.6.4`）。
- **本地化键覆盖补齐到全部 92 个 TSV**：此前 89 个语言文件停在 127 键，缺命令面板、删除确认、空状态等 30 个新键，切语言后会露回 raw key。现在每个目录都是 670 键，`verify.sh` 加断言锁住键集一致性。
- **设置页与高频视图接入语言目录**：把 398 处 `Text("中文")` 改为 `MDMI18n.t("中文")`（中文原文作 key，中文用户零影响），英文与其余语言提供译文/英文回退，修掉「切到德语后设置页仍是中文」。审计基线从 1509 降到 1111。`extract.py` 同时修好含转义引号值的解析。

### Fixed

- **yt-dlp 代理与 hand-off 键过滤**：`Siphon.Proxy` / `Siphon.ProxyPac` 现解析为 `--proxy` 参数，PAC 求值失败时直连；`Siphon.*` 控制键（含 `Siphon.Private`、`Siphon.CnL`）不再作为 HTTP 头发给视频站，避免配置泄漏。
- **CI 清单路径**：`scripts/verify.sh` 第 34 步仍以根目录 `Package.swift` 断言 `SiphonCLI` target，SwiftPM 清单迁入 `macos/` 后 main 分支 CI 在此退出 2；改为 `macos/Package.swift`，恢复全量验证。
- **`TaskTableView.swift` 重复 `import`**：文件头有两组 `import SwiftUI / import AppKit`。
- **无障碍名称缺失**：工具栏图标按钮只有 `.help`（工具提示，不是 VoiceOver 名称）、任务表格的单元格只暴露裸字符串（"1.2 MB" 不带列名）、进度条无值描述。现在按钮有 `accessibilityLabel`，单元格暴露「列名 + 值」，详情页与进度面板的进度条有可朗读的百分比。

## [0.6.4] - 2026-12-08

### Added

- **单任务限速覆盖全部能限速的引擎**：`curl`、`scp`/`rsync`/NFS 挂载、`gallery-dl` 此前只是「体积在、限速不在」——全局值与单任务值存了但没人读。现在四类引擎都按 `min(全局, 单任务)` 折叠取值；NFS 拷贝改为 1 MiB 分块 + 令牌桶，改限速即时生效且不重传已拷部分；rsync 改限速会带 `--partial` 续传重启，scp 不支持续传所以在下次开始/续传时生效（文案已说明）。
- **反爬站点自动换浏览器指纹**：不内置 curl-impersonate。检测到 `yt-dlp` 自带 `curl_cffi` 桥接时（`--list-impersonate-targets`，按二进制路径 + 修改时间缓存），解析与下载各给一次 `--impersonate` 重试；只在真的被 403/429/挑战页挡住时触发，不影响原本能下的站点。
- **上架 Chrome Web Store 的一整套材料**：`scripts/pack-store.sh` 产出根目录带 `manifest.json` 的商店包（剔除 Firefox 清单与私钥、自动自检 MV3 与版本），`docs/EXTENSION-STORE.md` 记录注册流程（5 美元一次性、2SV、邮箱验证、交易者/非交易者、新账号 2 个扩展上限）、条目文案与逐条权限理由，`docs/PRIVACY.md` 是可直接填进后台的隐私政策。

### Fixed

- **改限速会白白重传**：`reapplyTaskCaps` 在每次任务状态变化时都会调 `setTaskSpeedLimit`，curl 引擎原本无条件重启子进程，于是暂停/完成/换队列都会打断正在跑的传输。现在只在折叠后的值真的变化时才重启。
- **全局限速对运行中的任务无效**：curl、scp/rsync、gallery-dl 的 `setGlobalSpeedLimit` 过去只存值不推送，改完之后老进程仍按旧速度跑。现在逐任务重算并立即应用。
- **「全局限速对所有下载方式都生效」是假话**：eD2K 的 `setGlobalSpeedLimit` 是空实现。新增 `EngineCapabilities.globalLimit` 能力位，速度页文案由能力矩阵生成，明确写出 eD2K 不受限。

### Windows（2026-12-28 随 Windows 包发布追加）

#### Added

- **Authenticode 签名链路（O9）**：打包脚本支持 `-SignPfxPath` / `-SignThumbprint` / `-AllowUntrustedRoot`，CI 经 `SIPHON_SIGN_PFX` / `_PASSWORD` / `_THUMBPRINT` / `_TIMESTAMP_URL` 环境变量凭据注入；RFC3161 时间戳，产物以 `signtool verify /pa` 收尾。凭据未配置时打未签名包，构建不再因缺证书中断。
- **本地 API 新能力**：gallery-add / gallery-check 端点与 CLI 同名命令（配合 `/serve` 无头模式）；CLI 新增 `serve`（headless 托管回环 API）。
- **帮助文档中心**：`HelpDocs`（按 `<exe>\Resources\docs` → 数据目录 → 开发树回溯定位）+ `MarkdownLite`（零依赖 Markdown → HTML：标题/列表/表格/代码块/行内样式/链接）+ 帮助窗口（左目录右内容，深浅色跟随主题，Ctrl+F1 快捷键），打包时把 docs/*.md 复制进 `Resources\docs`。
- **纯逻辑测试网（177 例，零依赖反射运行器，退出码可接 CI）**：三层覆盖——纯算法（MD4 全 RFC 向量、ed2k、播放列表、DataURI、校验和、PAC 迷你运行时）；DownloadManager 状态机（队列层级/配额/退避调度/持久化往返，真实管理器 + 临时存储）；LoopbackApiServer 契约（真实回环服务器端到端：鉴权、DNS rebinding 防护、五态投影、幂等重放/冲突）。

#### Changed

- **维护性重构（行为零变化）**：三个 4400+ 行的巨型文件按功能域拆分（MainWindow 6 个 partial、OptionsWindow 5 个、DownloadManager 6 个），杂烩文件按职责二次归位（NetworkSupport/IntegritySupport/Ed2kSupport/PacResolver/SystemProxy/AutoUpdater 等），终态单文件不超过 1257 行。
- **code-behind 纯逻辑下沉 Core**：`LinkScanner`（自由文本链接提取 + URL 识别提示）；文件类型分组目录并入 `BrowserCaptureTypes.Groups` 成为单一事实来源（`Default` 白名单由分组平铺生成，删除运行时一致性校验）；`AutomationStatus.Describe()` 承接自动化状态摘要文案。
- **Windows 版本号追平 v0.6.4 tag**：csproj + CLI banner + REST /ping + 全部出站 User-Agent 共 8 处 0.6.3 → 0.6.4。

## [0.6.3] - 2026-12-08

### Added

- **更新检查不再受 GitHub 限流影响**：`GET /releases/latest` 的匿名配额是 **60 次/小时/IP**，一台机器把配额用光（实测 `remaining: 0`）之后，检查更新就只剩「有版本号、装不了」——一键安装形同虚设。现在先读两个**不计配额**的公开页面：`releases.atom` 取最新 tag 与发布说明，`releases/expanded_assets/{tag}` 取安装包名、下载地址与 GitHub 打印的 `sha256:`；REST 退为补充源，并带 `If-None-Match` 条件请求（304 不扣配额）。
- **支持 `.dmg` 安装包**：此前只认 `.zip`，而仓库的 Release 资产一直是 `.dmg`，等于自更新对自家产物无效。现在 `hdiutil attach -readonly` 挂载后把 `.app` 复制出来再卸载，`.zip` 仍走 `ditto -x -k`。
- **「检查更新」能装上非 zip 版本**：无摘要时不再直接放弃，资产页给出 `sha256` 即走完整校验链路（哈希 → 代码签名身份 → 用户确认）。
- **Release 发版流水线**：`.github/workflows/release.yml` 在 `v*` tag 上构建、打包 `.zip` + `.dmg`、生成 `checksums.txt` 并创建 Release；配了 Developer ID 机密就签名并公证，没配则明确标注 adhoc。
- **rar 解压**：macOS 不自带 rar 解码器，改由 p7zip 的 `7z` 承担（与 7z 共用同一套列表/解压路径）。缺工具时提示 `brew install p7zip`，不再静默返回 nil。

### Changed

- **自更新不再搬运行中的 bundle**：原实现把 `/Applications/Siphon.app` 直接 `moveItem` 到 `.old` 再把新包放进去——进程仍在从被搬走的路径执行，`open` 只会把旧实例重新激活，且沙盒或权限不足时替换失败会留下 `.old`。现在把新版暂存到 `~/Library/Application Support/Siphon/Updates`，交给一个 detached 助手：等本进程退出 → `ditto` 到同级 `.new` → 换入 → 换入失败则回滚 → 清理暂存 → 重新 `open`。
- **语言列表标注机器翻译**：87 种语言里只有 11 种是人工校对（各 TSV 头部的 `# status=`），其余是机器翻译。选择器给未校对的语言加「（机器翻译）」后缀，底部说明改为按实际数量动态生成，不再笼统写「常用的 12 种已人工校对」。

### Fixed

- **语言文件状态无人读**：`# status=reviewed|machine` 一直写在 TSV 头部，但代码从未解析，界面上无法区分校对与机翻。新增 `MDMI18n.parseStatus` 与 `isReviewed(_:)`。

## [0.6.2] - 2026-12-08

### Added

- `docs/` 文档体系：`ARCHITECTURE.md`（分层、并发模型、状态机、持久化）、`PROTOCOLS.md`（协议矩阵与边界）、`API.md`（REST / MCP / CLI / 扩展握手）、`UI.md`（窗口代际与系统集成）、`DESIGN.md`（技术选型与 MDM 契约）、`TESTING.md`（34 步套件与回归断言）。
- `CONTRIBUTING.md`：环境要求、构建打包、验证循环、代码组织规范、签名与公证、提交与发布流程。
- `CHANGELOG.md`：本文件，补齐 v0.2.0 以来的版本变更。
- **浏览器视频检测按响应分类（应用 0.6.1 build 8，扩展 0.6.2）**：媒体判定由「地址扩展名」改为「`Content-Type` 为准」（对齐 MDM 的 `mediaKind`）——HLS / DASH / 视频 / 音频按响应头识别，分片（`m4s` / `ts` / `cmf*`、`video/mp2t`、`iso.segment`）与 byte-range 片段不入列表，无类型响应才回退到扩展名；疑似清单的文本响应按 4 KB 读取确认真身后再列。
- **浮钮在无清单时改用 yt-dlp 解析视频页**：blob:/MSE 播放器（YouTube、B 站等）线上只有分片，任何地址都命名不了媒体；扩展改为把视频自己的页面地址、标题、Cookie 与（若有）直链交给 App 解析。`page.js` 推导 `youtu.be` / `watch` / `shorts` / `live` / `embed` 地址，信息流里的播放器由页面 MAIN world 的播放器 API 取 video id。
- `POST /browser/video` 端点与网关 `{video:true}` 消息；该消息族在网关内异步处理，一次慢解析不再阻塞其他浏览器消息。

### Changed

- 浮钮的失败提示按应用返回的 `why` 区分：`no-ytdlp` →「未安装 yt-dlp」、`app-outdated` →「请更新 Siphon」、`not-running` →「Siphon 未响应」、`unnamed` →「无法识别此视频」、HTTP 401 →「令牌无效」，其余带原因的失败 →「发送失败」并在悬停提示里给出应用/网关的原文，只有确实没有可下载媒体时才说「未找到媒体」。更新扩展后仍停留在旧脚本上的标签页 →「请刷新页面」。弹窗媒体列表按 `kind` 标注 HLS / DASH / 视频 / 音频。

- README 由 587 行的单文件总文档瘦身为导览（定位、能力摘要、构建三步、目录索引、文档索引），技术细节迁入 `docs/` 对应专题。
- `NativeHTTP/` 实际文件数由 14 增至 17（新增 `ProgressTracker`、`MirrorSelector`、`HostHealthStore`、`NetworkInterfaces`），文档同步修正。
- **设置界面合并为一套**：此前同时存在两个互不相干的偏好界面——macOS `Settings` 场景（7 个 tab，`SettingsView.swift`）与 MDM 风格「选项」sheet（13 页，`MDMOptionsView.swift`）。二者读写同一批 `UserDefaults`，可见页面却完全不重叠：速度 / 队列 / 集成 / 协议网关 / 关于只在设置里，文件类型 / 保存到 / 下载 / 连接 / 代理 / 远程 / 账户 / 声音 / 区域 / 压缩包只在选项里，任何一个窗口都配不全。同一个 ⌘, 还被应用菜单「设置…」、工具栏「选项…」按钮、菜单栏「设置…」三处重复绑定。现合并为唯一设置窗口：侧栏 5 组 18 页（`SettingsSection.swift` 描述页面清单与简洁/高级可见性，`SettingsView.swift` 承载侧栏与详情），卡片式页面沿用原「选项」的 `MDMPageIntro` + `MDMSection` 骨架，`Form` 页面保持系统原生风格。
- 「通用」与「浏览器扩展」两个页此前在两处各手写过一遍，现各自合并为单一实现：旧选项页独有的托盘点击行为、删除前确认并入通用页，浮钮大小并入浏览器扩展页。

- **「检查更新」改成真能用的按钮**：此前默认没有更新源，按钮只会回「未配置更新源」，等于摆设。现在默认拉取 `XINKEJU/Siphon` 的 GitHub Releases（`GET /releases/latest`），版本取自 `tag_name`、更新说明取自 `body`、安装包取 `.zip` 资产并用 GitHub 给出的 `digest` 作为 SHA-256；发现新版本可一键下载安装，缺摘要的版本改为打开发布页面。GitHub 的 REST 接口按 IP 限流（60 次/小时），被限流时自动改用无配额的 `releases.atom` 取得版本，仍然能提示更新（装包改走发布页面）。「关于」页的高级区可切换为自定义 JSON 更新源或关闭检查。
- **主题名不再显示原始 key**：`theme.classic` 之类是 `t("theme.\(rawValue)")` 动态拼出来的键，`tools/i18n/extract.py` 看不到它们，于是 `en.tsv` / `zh-Hans.tsv` 里没有 —— 而 TSV 是**替换**内置字典而非合并，查表双双落空，界面上直接显示 `theme.classic`。现在 TSV 合并到内置字典（缺键回退），补齐 `theme.highContrast`，并把主题名改成「中文名（原名）」：经典（Classic）、高对比（High Contrast）、磁贴（Metro）、GNOME（Adwaita）、KDE（Breeze）、Windows XP（Luna）、Windows 7（Aero）、水蓝（Aqua）……
- **浏览器扩展页不再是一堵字墙**：接管规则（文件类型、排除站点、排除地址、最小体积）原本在这一页和「文件类型」页各有一套编辑器，说明文字层层堆叠。现在规则只在「文件类型」页维护，扩展页保留状态、连接、四个开关与浮钮大小，并留一个「去设置」跳到规则页。
- **文件类型改用分组标签**：60 多个扩展名原本是一整段空格分隔文本塞在 `TextEditor` 里，读不出也改不动。现在是按压缩包 / 文档与电子书 / 安装包与镜像 / 音视频 / 其他分组的标签网格，点一下切换是否接管，可添加自定义类型，底部仍写回原来的空格分隔串。
- **「关于」页标注作者**：新增作者区（XINKEJU · github.com/XINKEJU，可点击），`NSHumanReadableCopyright` 补上年份、作者与仓库地址。

### Removed

- 独立的「选项」窗口：`MDMOptionsView.swift`（外壳 + `MDMOptionsPage` 枚举）、主窗口 sheet、工具栏「选项…」按钮（原 11 项工具栏回到 10 项）、任务菜单「选项…」项、`mdmOpenOptions` 通知。⌘, 只由标准「设置…」菜单项持有，四种入口不再指向两个不同界面。

### Fixed

- **主题选择器显示 `theme.classic`**：见上条「主题名」——根因是 TSV 目录覆盖了内置字典，而不是缺翻译。verify 新增守卫：`MDMTheme` 每个 case 必须同时存在于三份内置字典，且 `I18n.swift` 必须保留 `.merging(dict)`。

- **`siphon://settings` 与菜单栏面板打不开设置**：`NSApp.sendAction("showSettingsWindow:")` 在本应用（同时拥有主 `Window` 场景）上会返回 `true` 却不抬起 Settings 场景，原有的提前返回把后面的兜底路径整个吞掉。改为直接激活 SwiftUI 注册的「设置…」菜单项（唯一真正绑定到场景的入口），仅在该项缺失时才回退到两个 selector；菜单项被禁用时视为窗口已在最前。
- **浮钮报「发送失败」却没有线索**：`pageMedia` 处理体抛错时整条消息不予应答，而「没有应答」只能被渲染成通用失败。改为把处理体抽成返回值的 `pageMediaHandoff`，外层统一兜底应答 `why: "failed"` 并带上异常原文；批量交接 `sendBatch` 也把第一个失败的原因（`error` / `why` / `status`）向上传递。
- **连不上应用与「应用过旧」被混为一谈**：`/rules` 取不到（网关或应用不可达）现在回 `not-running`，只有应用确实作答且没有 `videoIntent` 才回 `app-outdated`。
- 套件不再因残留 fixture 进程产生假失败：启动时清理上一轮中断遗留的 `http.server` / aria2c，第 14 步（原生 HTTP 续传）与第 17 步（RSS guid 差分）此前被误判为既有回归的两处失败随之消失；固定端口 fixture 增加占用预检。
- **`TextEditor` 上的描边覆盖层拦掉点击**：`MDMOptionsView+Browser.swift`、`MDMOptionsView+FileTypes.swift`（2 处）、`MDMDialogs.swift` 用 `.overlay(RoundedRectangle().strokeBorder(.quaternary))` 给无边框 `TextEditor` 画描边，覆盖层未声明 `.allowsHitTesting(false)`，整块文本框因此无法聚焦、无法选中，表现为「按钮/输入框点不动」。四处均改为不参与命中测试。
- **空动作按钮**：「下载 → 病毒检查」里的「编辑…」是 `Button("编辑…") {}`（悬空动作，仅靠 `.disabled(true)` 掩盖），已移除并改为指向「压缩与归档」页的说明文字。
- 键盘快捷键说明页把 ⌘, 标注为「选项」，与实际打开的窗口不符；菜单栏项「偏好设置…」改为 macOS 13+ 的标准叫法「设置…」。

### Refactor

- 拆分三个越线文件，恢复「单文件不超过 500 行」的单一职责约定，语句等价性校验零差异：
  - `PreviewServer.swift`（523 行）→ `PreviewServer.swift` + `+Request` / `+Streaming`，`PreviewRegistry` 独立成文件。
  - `UpdateChecker.swift`（511 行）→ `UpdateChecker.swift` + `+VersionRules` / `+BundleTrust` / `+Install`。
  - `Aria2Engine.swift`（501 行）→ `Aria2Engine.swift` + `+WebSocket` / `+Options` / `+Polling` / `+Torrent`。
- 当前 `macos/Sources/` 共 239 个文件，最大 `AppDelegate.swift` 490 行。

## [0.6.0] - 2026-12-08

### Added

- **启动更新检查**：`UpdateChecker.checkOnLaunch()` 默认开启，6 小时内不重复探测，失败静默；无更新源时完全惰性。
- **更新包 Ed25519 签名校验**：更新源须对 `version\nsha256\nurl` 签名，公钥烧进 app（`SiphonUpdatePublicKey`），被篡改的 feed 无法自证其包；私钥离线，由 `scripts/update-sign.swift` 使用。
- **可配置重试**：任务重试次数与间隔可在设置里调整，替代固定值。
- **按任务代理**：任务级 `Siphon.Proxy` 支持 `direct` / `system` / 直连 URL / `host:port`，原生引擎与 aria2 都生效（此前 aria2 会静默丢弃未知选项，导致 BT / Magnet 的按任务代理形同虚设）。
- **BT 做种面板**：做种率、做种时长、Tracker 管理入口。

### Changed

- 更新包校验从「仅校验 feed 提供的哈希」升级为「哈希 + 签名身份 + `codesign --verify` + bundle ID / 可执行文件一致性」，任一环节失败即中止，不替换正在运行的应用。

### Security

- 更新源仅接受 HTTPS、拒绝内嵌凭据与回环 / 私网 / 链路本地地址；缺失 SHA-256 的 feed 在检查阶段即被拒绝。

## [0.5.1] - 2026-12-08

### Changed

- 按「单文件单职责」规范拆分全部超过 500 行的源文件；主文件保留类型声明、存储属性与协议入口，逻辑按职责落到 `Type+Aspect.swift` 扩展。全部拆分经语句等价性校验（规范化后语句计数比对，零差异）。
- 可见性约定：跨文件访问的成员由 `private` 降级为 `internal`，类型内部局部状态仍为 `private`。
- `scripts/verify.sh` 的硬编码源文件列表与文本断言同步改为文件组 glob；`tools/i18n/extract.py` 改为扫描整个 `MDM/*.swift` 提取语言目录。

### Fixed

- 收紧持久化、下载、浏览器交接与自更新链路的边界条件（P1/P2 审计项）。
- 修复 `verify.sh` 第 34 步因拆分导致的源码清单与断言不一致。

## [0.2.0] - 2026-11-26

### Added

- 全协议覆盖：HTTP(S) / FTP / SFTP / BT / Magnet / Metalink 由 aria2 承担，HLS / DASH / eD2K 由 Swift 原生引擎承担，FTPS / SMB / TFTP 等走系统 `curl`，SCP / rsync / NFS / AFP 走系统工具桥接。
- URI 前端层 `URINormalizer`：迅雷 / 快车 / QQ旋风专用链、WebDAV、IPFS 网关、S3 SigV4 预签名、M3U / PLS / ASX / WPL / JSON 批量展开。
- 原生 HTTP 引擎：`URLSession` + Range 分段 + 动态分段 work-stealing、多 CDN 故障转移、就地扩容（TrueSize 修正）、低速熔断、域名连接数策略。
- 任务层：命名队列、并发 / 顺序模式、下载时段窗口、令牌桶限速、剪贴板监听、终态事件 Webhook（HMAC-SHA256）。
- 本地控制接口：回环 HTTP + Bearer 令牌（`0600` 引导文件）、MCP 服务（JSON-RPC 2.0）、`SiphonCLI` 30 子命令、`siphon://` URL scheme 与 IDM 式启动开关。
- 浏览器扩展（Manifest V3）：接管判定、页面早期拦截、视频浮钮、右键与批量、51 个 locale。
- macOS 深度集成：Dock 进度与右键菜单、菜单栏实时状态、通知动作、Quick Look、拖出文件、废纸篓语义、下载来源、服务菜单、网络感知。
- 安全加固：本地令牌不再经 `/ping` 下发、归档条目净化（Zip Slip / 符号链接 / 解压炸弹）、`Content-Length` 分片解析、校验和全引擎覆盖、完成尺寸策略、Webhook SSRF 防护。

### Changed

- 交互层按 Mister Download Manager 的产品契约重写：五态状态机、分类树 + 14 槽列表、11 项工具栏、13 页 Options、独立进度窗口（Status / Limiter / Completion + BT 五标签页）、10 套主题与 100–200% 缩放。
- 构建链路：`LC_BUILD_VERSION.sdk` 固定 ≥ 26 并在打包时提升到本机 SDK，解决 macOS 26+ 窗口 chrome 被降级为旧式标题栏的问题。

### Fixed

- 进度轮询改用合规的 `tellActive(keys:)` 参数（早期误传 offset/num 会被 RPC 拒绝并被吞掉，导致进度整体失效）。
- `ipfs://CID` 规范化不再多带尾斜杠（否则网关 404）；HLS / DASH 按字节而非段数上报进度。
- 单实例锁改用 `flock`（`NSDistributedLock` 以目录表示锁，进程被 SIGKILL 后残留会让后续启动全部失败）。

## 0.1.0 及更早

初始可用版本：原生 Swift 下载核心（HTTP 分段 + 续传 + sidecar）、SwiftUI 窗口与 macOS 26 液态玻璃适配、`file://` / `data:` / 播放列表导入、DMG 打包与可复现构建脚本。
