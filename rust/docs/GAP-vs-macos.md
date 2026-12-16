# Rust 端 vs macOS 端功能差距清单

> 基准：macOS Swift 客户端（`macos/`，46k 行 Swift），**不是** MDM —— MDM 对齐见 [`../../MDM-GAP.md`](../../MDM-GAP.md)。
> 对象：Rust 客户端（`rust/`，15 crate / egui），当前阶段 1–5（macOS 打包与自更新）已完成。
> 口径：只列**可验证的事实**。每行给出 macOS 侧证据、Rust 侧证据（`crate:file:line` 或实测）。
> 图例：✅ 已对齐 · ⚠️ 有实现但不达标 · ❌ 缺失 · 不做（已决策）· — 不适用。
> 优先级：**P0** 高频且低成本，本轮补 · **P1** 高频需改契约或新增视图 · **P2** 长尾/平台相关。
> 更新：2026-12-16 第 21 轮（egui i18n 基座：3 核心语言 + 544 个中文原文键 + 设置页切换；Rust 独有文案仍回退中文）。第 15–20 轮的完整记录见 `BACKEND-ROADMAP.md` 与 `windows/HANDOFF.md` §9。

## 0. 结论

1. **底层能力大体对齐，差距集中在"控制面 → UI"的最后一公里。** Rust 后端已暴露 `/config` `/queues` `/recent` `/rules` `/video/info` `/torrent/*` 等 20+ 路由，egui UI 只消费了其中约三分之一。许多 macOS 已有的交互，Rust 侧缺的是**入口**而不是能力。
2. **真正的深水区是契约字段。** macOS 的设置页有 18 页、任务模型字段数十个；Rust 的 `ConfigView` 已扩到 11 组字段（下载目录 / 并发 / 限速 / 冲突策略 / 乌龟 / 仅活动时 / 自动归类 / 分类目录 / IPFS 网关 / S3 / 代理），`TaskView` 仍 12 字段。设置页做不深、表格列做不全，根因在这里，不在 UI 绘制。扩字段须同步 `shared/contracts/` 与 Windows，属独立大工程。
3. **平台专有的系统集成本质不可移植。** 菜单栏/Dock/通知/Quick Look/Service/开机自启/quarantine 依赖 AppKit，egui 跨平台版不追求；已在 §5 标注"不做"或"—"。
4. 本轮（第 1 轮）处理所有 **P0** 项 + UI 视觉对齐；P1/P2 按后续轮次推进。

---

## 1. 主窗口与列表

| # | 能力 | macOS | Rust | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|
| A1 | 顶部工具栏 | 8 槽 + 更多菜单，分组胶囊按钮（`ContentView+Toolbar.swift`） | ✅ 本轮补：磁铁「添加种子」直达（聚焦链接框粘贴 magnet）+ 批量胶囊「停止全部 / 清除已完成」，与菜单同源；缺 .torrent 文件导入（后端无字节路由 + UI 无文件对话框依赖） | ⚠️ | P1 | 直达按钮已完成；.torrent 导入属契约级欠账，见 §6 |
| A2 | 任务表列数 | 14 列可排序/拖宽/显隐/每列过滤（`TaskTableView.swift`） | ✅ 本轮补到 11 列（文件名/分类/队列/状态/大小/进度/速度/剩余/添加时间/来源/备注）。**不做落点列**：`/tasks` 列表按安全契约剥离 `destination`（浏览器扩展可读），落点只在预览窗格与详情页显示。仍缺做种比/上传速度列（`TaskView` 无字段） | ⚠️ | P1 | 见 §6 |
| A3 | 列显隐 / Columns 窗 | 表头右键过滤 + 14 列显隐窗 | ✅ 本轮补：表头右键「过滤本列 + 显示列」+ 视图菜单「显示的列…」窗；7 列可勾选（文件名恒显） | ✅ | P1 | 已完成，见 §6；列数受 `TaskView` 12 字段限制 |
| A4 | Find 窗口 | `.searchable` + 查找下一个对话框 | ✅ 本轮补：`dialogs.rs::show_find` 独立查找窗 + 查找下一个（⌘F） | ✅ | P0 | 已完成，见 §6 |
| A5 | 预览窗格 | 右侧预览（图片缩略图/ Finder 图标 + 大小进度来源） | ✅ 本轮补：视图菜单「显示/隐藏预览窗格」+ 窗格内「隐藏」按钮，右侧可拖宽（240–440），选中单条任务时显示类型图标、文件名、状态胶囊、进度、大小/速度/剩余/添加（完成）时间、来源、落点、备注与错误，出口是 详情/在访达中显示/复制链接。落点来自按 id 单取的完整体（列表不返回 `destination`）。**未做**：图片缩略图（第 19 轮评估维持不做：需引入 `image` 解码 crate + egui 纹理缓存，与本项目「体积关键、关闭 wgpu 省 34–73 MB」的体积优先口径冲突；macOS 用系统 `NSImage` 零成本，Rust 跨平台无等价 API。当前用按分类着色的类型图标代替） | ⚠️ | P1 | 已完成（缩略图属已决策不做），见 §6 |
| A6 | 拖放 / 批量 / 剪贴板批量 | 拖放 + ⌘B 剪贴板批量 + 序列生成器（上限 1000） | ✅ 第 19 轮补齐序列生成器：`model.rs::build_sequence`（数字区间/步长/补零、字母区间、逗号列表，上限 1000、`*` 占位），批量对话框内折叠面板「批量序列」生成即追加到列表；单测覆盖展开/补零/反向/上限。拖放与批量此前已完成 | ✅ | P0 | 已完成，见 §6 |
| A7 | Recent 视图 | 下载 → 最近下载…按 completedAt 倒序 | ✅ 本轮补：侧栏「最近下载」+ 视图菜单入口，`dialogs.rs::show_recent` 展示已完成历史 | ⚠️ | P1 | 已完成 UI；后端 `/recent` 按 `added` 排序且 `finished` 取当前时间（非真实完成时刻），无法严格按 completedAt 倒序 |
| A8 | 完成分组通知 | 1.2 秒窗口合并 + 动作 | ❌ Rust 无通知系统（平台相关） | — | P2 | 需平台通知桥 |
| A9 | 菜单结构 | 五菜单全动作 + 快捷键 | 四菜单（文件/任务/视图/帮助），本轮文件菜单补「添加种子（磁力链接）」；命令面板 10 动作中 8 项已有菜单入口，grabber 无后端、toggleSidebar 无状态（均不做） | ⚠️ | P2 | 已够用；非高频项不做 |
| A10 | 快捷键表窗口 | Help → 键盘快捷键窗口（20 个） | ✅ 本轮补：`dialogs.rs::show_shortcuts` + 帮助菜单入口（含 ⌘F/⌘B） | ✅ | P0 | 已完成，见 §6 |
| A11 | 顶部筛选标签 | 由分类树 + 列过滤承担，无恒 .all 死状态 | `views/sidebar.rs` 分类树承担 | ✅ | — | — |

---

## 2. 进度与详情窗口

| # | 能力 | macOS | Rust | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|
| B1 | 每任务独立进度窗 | 单例面板复用 | `views/detail.rs`：单例详情窗 | ✅（同形态） | — | — |
| B2 | 三 tab：Status/Limiter/Completion | 完整三 tab | ✅ 本轮补：`views/detail.rs` 分「状态/限速/完成」三页（`DetailTab` + `views/detail_tabs.rs`），动作行常驻；限速页如实说明控制面只能改全局限速，完成页给完成时间/保存位置/备注/错误 | ⚠️ | P1 | 已完成，见 §6 |
| B3 | 连接表（逐连接字节区间/速度） | 有 | `TaskView.peers` 仅连接数，无逐连接明细 | ❌ | P1 | 需 `TaskView` 加字段 |
| B4 | 事件流 | `TaskEventLog` JSONL 落盘 + 详情「事件」tab | ❌ Rust 无事件流 | ❌ | P2 | 后端新增 |
| B5 | 隐藏 tab / 重显 | 有 | 无 tab 故无此概念 | — | P2 | 随 B2 |
| B6 | BT 五 tab（Files/Peers/Trackers/Pieces/General） | 有 | ✅ 本轮补 4/5：「文件（含勾选与重校验）/ 连接 / 追踪器」三页 + General 并入状态页；`TorrentDetail` 新增 `peers`/`trackers`（引擎快照本来就有，控制面之前丢了）。**Pieces 不做**：librqbit 不公开分片位图 | ⚠️ | P1 | 见 §6 |

---

## 3. 设置（Options）

| # | 能力 | macOS | Rust | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|
| C1 | 设置页数 | 18 页 | `views/settings.rs` 单窗口 8 分节（常规 / 限速 / 保存与分类 / 队列 / 网络代理 / 协议网关 / **站点规则** / **站点登录**）+ 更新分节 | ⚠️ | P1 | 仍少于 macOS 18 页；差的是归档、通知、远程等整页功能，不是排版 |
| C2 | 下载目录/并发/限速/冲突策略 | 齐全 | ✅ 4 项均可编辑并写回后端 | ✅ | — | — |
| C3 | 协议网关/站点登录/队列/保存与分类等 | 齐全 | ✅ 已补「队列」「保存与分类」「协议网关」「网络代理」（第 11 轮），第 12 轮补「站点规则」与「站点登录」：站点规则（Referer / UA / 自定义头 / 文件名前后缀）整表落 `config.json`、控制面读写、`add_url` 补头改名；站点登录（HTTP Basic）存 **0600 `credentials.json`**，`GET /config` 只回 host/username/`secretSet`、不回密码，`add_url` 按 URL 预置 `Authorization: Basic`（curl `--netrc` 同模型），按 host 精确/通配匹配且不跨站泄露 | ✅ | P1 | 见 §6 |
| C4 | 主题外观（10 套 + 自定义 + pywal） | 齐全 | 第 19 轮：亮/暗 × **9 套强调色**（默认蓝 + metro/adwaita/breeze/luna/aero/aqua/emerald/琥珀，`theme.rs::Accent`），设置页「外观」即时切换并落 `ui-preferences.json`，老偏好无 accent 键回落默认蓝；仍无自定义配色导入 / pywal | ⚠️ | P2 | 自定义 + pywal 需格式解析 |
| C5 | 按主机 Cookie 罐 | `CookieJar.swift`：浏览器带的 `Cookie` 按精确主机缓存，扇出请求（分片/镜像/重定向）复用；有界 LRU 200 主机 / 100 条，落 `cookies.json`；「站点与登录」页显示已缓存主机数并可清空 | ✅ 第 14 轮：`siphon-runtime::cookie_jar` 移植同款边界（精确主机 / LRU 200×100 / `path`+`secure`+过期匹配 / CRLF 防护），0600 `cookies.json`（比 macOS 严一档）；`add_url` 提交期按 source 主机 ingest，提交/文件名探测按目标主机现查现带、不落 0644 的 `tasks.json` | ✅ | P1 | 引擎能力已对齐；方法 `cookie_host_count()`/`clear_cookies()` 已备，控制面端点 + 设置页显示未接（见 §6 P2） |

---

## 4. 自动化 / 控制面

| # | 能力 | macOS | Rust | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|
| D1 | CLI 命令数 | 27 | `siphon-cli` 24 入口 + update | ✅（量级相当） | — | — |
| D2 | REST schema / 幂等 / 错误码 | 齐全 | `siphon-api` 已实现 24 aria2 方法 + 控制面 + schema + 幂等 | ✅ | — | — |
| D3 | MCP 7 工具 + server card | 有 | 有（独立端口 18802） | ✅ | — | — |
| D4 | 浏览器桥接 / 12 浏览器宿主清单 | 有 | `siphon-nm` 已实现 | ✅ | — | — |
| D5 | 远程 HTTPS / 配对 / Web 页 | 有配对与设备列表 | ❌ 未实现 | ❌ | P2 | 已明确暂缓（无签名公证） |
| D6 | headless 模式 | ❌ | `siphon-app` 无界面宿主已实现 | ✅ 保留 | — | Rust 反超 |

---

## 5. 平台集成（egui 跨平台不做）

| 能力 | macOS | Rust | 结论 |
|---|---|---|---|
| 菜单栏状态 / Dock 进度 / 通知 / Quick Look / Services / quarantine / 开机自启 / 全局热键 | 有 | 无 | **不做**（依赖 AppKit，跨平台版不追求），除通知可后续用跨平台 crate 补 |
| i18n（92 语言 / 697 键） | 有 | 第 21 轮：内嵌 3 核心语言（`zh-Hans` / `zh-Hant` / `en`）TSV，覆盖 `shared/i18n/keys.txt` 中 **544 个中文原文键**（另 153 个纯 ASCII 语义键不走 `t()`）；设置页「界面语言」下拉即时切换并落 `ui-preferences.json`，90 处已有译文的 UI 字面量改走 `i18n::ts()`，缺键回退中文原文 | ⚠️ P2：仅 3 语言（非 92）、Rust 独有文案（约 484 个唯一字面量）不在 macOS 目录里，未翻译时保持中文 |

---

## 6. 本轮（第 1 轮）执行项

**P0（本轮必做，已全部完成）**
- [x] A4 Find 窗口：`dialogs.rs::show_find`（⌘F / 任务菜单），实时过滤 + 「下一个」轮转选中；截图验收通过
- [x] A6 拖放与批量：`app.rs::logic` 处理 `raw.dropped_files`（单文件入添加框、多文件入批量框）；`dialogs.rs::show_batch`（⌘B，多行粘贴、1000 上限、去重、跳过 `#`）；`model.rs::BatchDialog::links` 单测 4 项
- [x] A10 快捷键表窗口：`dialogs.rs::show_shortcuts` + 帮助菜单入口
- [x] UI 视觉对齐：`icons.rs` 新增分组胶囊 + 圆形主按钮，`toolbar.rs` 重排为 macOS 风格紧凑工具栏；截图 `/tmp/rust-ui-after.png` 验收通过

验证：`cargo test --workspace` 全绿（含 siphon-ui 44 单测 + 2 集成）；`cargo clippy -p siphon-ui --all-targets` 无新警告；Find 对话框经真机截图确认渲染正常。键盘快捷键因本机辅助访问未授权，无法用脚本注入，改用临时强制打开验证渲染后已撤销（无残留）。

**P1（第 2 轮已完成 A3/A7）**
- [x] A3 列显隐/每列过滤：`model.rs` 用 `SortKey` 作列键存 `hidden_cols`/`column_filters`，`task_table.rs` 表头右键菜单 + `dialogs.rs::show_columns` 集中勾选窗；`UiState::visible()` 串联 AND 过滤；单测 4 项；真机截图验收（隐藏列重排、过滤后只剩匹配行）
- [x] A7 Recent 面板：侧栏 + 视图菜单入口，`dialogs.rs::show_recent` 读 `/recent` 快照，独立绘制（DownloadInfo 刻意不含本地路径）；`format_day` 纯函数为日期列免 chrono；修复 `state_label` 不认 MDM `complete` 导致 recent 全显「未知状态」的缺陷；真机截图验收（空态 + 3 条数据态）
- [x] A5 预览窗格（第 5 轮）：新增 `views/preview.rs`，`egui::Panel::right`（可拖宽 240–440）
  在内容区右侧显示单条任务的全部只读事实；视图菜单「显示/隐藏预览窗格」切换，默认关闭，
  「最近下载」视图下不出现。落点由 `app::refresh` 按唯一选中 id 单取完整体
  （`state.preview_task`，`/tasks` 列表刻意不带 `destination`）；多选/未选中各有空态提示。
  未做图片缩略图（需解码与纹理缓存），当前用按分类着色的类型图标代替
- [x] A2 后续（第 8 轮）队列列：任务表新增「队列」列（排序/过滤/显隐与其它列同权），
  空队列名按默认队列 `main` 显示；`drop_rank` 调整为「分类先让位、队列保留」——分类在侧栏已有，
  队列回答「为什么这条还没开始」。**落点列不做**：`/tasks` 列表按安全契约剥离 `destination`
  （浏览器扩展可读），落点继续只在预览窗格与详情页出现
- [x] A1 工具栏直达（第 3 轮）：磁铁「添加种子」按钮（`Action::AddTorrent` → `AddDialog::open_torrent` 聚焦链接框粘贴 magnet）+ 批量胶囊「停止全部（PauseAll）/ 清除已完成（RemoveCompleted）」，与菜单同源、启用态由全局计数决定；文件菜单补「添加种子（磁力链接）」；`focus_url` 单测 1 项；真机截图验收（磁铁图标可辨、批量胶囊禁用/启用态正确、种子对话框链接框聚焦）。.torrent 文件导入未做——后端无字节路由 + 无文件对话框依赖，属契约级欠账
- [x] A2 任务表扩列（第 4 轮）：新增「添加时间 / 来源 / 备注」三列，数据取自后端第 1/3 轮已落盘的
  `TaskView.addedAt` / `origin` / `note`+`error`；`Added` 排序改为真实时间（`format::iso_epoch`，
  缺字段退回 id 的十六进制毫秒前缀），不再按 id 字符串字典序；丢列改成按 `Col::drop_rank`
  让位（来源/备注最先让位，分类与添加时间在默认窗口宽度下保留），`NAME_MIN` 降到 200 让默认
  窗口刚好放得下 7 列。时间按 UTC 显示并在表头提示（GUI 无时区数据、不引入 `chrono`）。
  未做：队列/落点/做种比/上传速度列（落点只在单条详情返回，列表刻意剥离 destination）
- [x] B2 详情分 tab（第 6 轮）：`DetailTab`（状态/限速/完成）+ `views/detail_tabs.rs`，动作行常驻顶部；
  限速页只读展示单任务限速并说明「控制面只有全局限速写入入口，BT 引擎不支持热改」，
  完成页展示完成/添加时间、保存位置、备注与错误，并提供在访达中显示/复制链接
- [x] B6 BT 分页（第 7 轮）：`TorrentDetail` 加 `peers`/`trackers`（`TorrentPeerView`/`TorrentTrackerView`，
  空数组不序列化，`live:false` 时客户端不会画成「0 个连接」），runtime 从引擎快照映射；
  详情窗口新增「文件 / 连接 / 追踪器」三页，仅种子任务出现（`DetailTab::resolved`），普通任务仍是三页。
  **Pieces 页不做**：librqbit 不公开分片位图，进度只到文件级，不画假的分片图
- [x] C3 队列设置（第 9 轮）：`POST /queues`（只带请求体里出现的字段，缺省项保持原值）+
  `QueueSpecPatch`/`QueueTable::apply_patch` + `config.json` 的 `queues` 字段；设置页新增「队列」分节，
  并发 ±1 与启停改完即生效（不走「保存」按钮），失败时回读真实状态。停用队列是真的停：
  `Scheduler` 出队时会跳过 `active == false` 的队列
- [x] C3 保存与分类（第 10 轮）：`ConfigView` 加 `autoCategorize` / `categoryFolders`（回生效表）；
  `set_config` 接受两键并落盘；`Product::folder_for_task` 按「显式分类优先，否则按文件名派生」
  决定子目录，覆盖值经 `safe_folder_name` 收敛为单层（路径逃逸防护）；BT / 磁力排除
  （librqbit 只认会话级目录，拼前缀会显示不存在的路径）；设置页给开关 + 6 个分类目录名。
  真机验证：写入 → `config.json` 落盘 → 重启恢复 → 新任务 `.mkv` 落 `Movies/` 全通过，
  路径逃逸 `../../escape` 收敛为 `escape`
- [x] C3 协议网关 + 网络代理（第 11 轮）：`siphon-runtime::credentials`（0600、原子写、拒符号
  链接）承接 S3 Secret Key 与代理密码；`ConfigView` 加 `ipfsGateway` / `s3`（endpoint/region/
  accessKey/useHttps/secretSet）/ `proxy`（mode/type/host/port/username/noProxy/secretSet/
  pacUnevaluated）；`set_config` 先校验后写入，`config.json` 只留非秘密字段，`GET /config` 永不
  回显密钥；启动时 `PersistedSettings::apply` 合并凭据套回。设置页新增「网络代理」「协议网关」
  两节（密码框不回填、勾选才清除）。真机验证：写入 → 两类文件落盘（`credentials.json` 实测
  0600）→ 重启恢复 → `ipfs://` 改写成网关 URL、`s3://` 签成预签名 URL、任务经 `127.0.0.1:7890`
  代理失败（证明确实走了代理）全部通过
- [x] C3 站点规则 + 站点登录（第 12 轮）：对齐 macOS「站点与登录」页的实际功能（站点规则，
   而非它并不存在的 Basic 清单）。`SiteRuleStore` 从纯数据接成整链：`ConfigView.siteRules` +
   `PersistedSettings.site_rules` + manager 持有 + `add_url` 在 normalize 前后按 URL 补头改名；
   设置页「站点规则」分节（折叠面板 + 每行 `Key: Value` 自定义头）。站点登录按 GAP 字面补 Rust
   增强：`credentials.json` 加 `site_logins`（0600），`ConfigView.siteLogins` 只回 host/username/
   `secretSet` 不回密码，`set_config` 整表替换、密码「不给=保留、空串=清除」，`add_url` 按 host
   预置 `Authorization: Basic`。**实现选择**：用预认证头（curl `--netrc` / aria2 同模型）而非
   「401 挑战→重试」状态机 —— 协议层零 I/O、引擎侧三处（探测/worker/预解析）各自实现重试
   既放大改动又不增加功能；预置头一处接线全链路生效。**真机抓包**：匹配主机的 GET 收到
   `Authorization: Basic …` + 规则 `Referer`/`User-Agent`，不匹配主机（localhost）三者全无。
   顺带修一个既有缺陷：`EngineTask::from_record` 原来只按小写键取头，规范大小写的
   `Referer`/`User-Agent`/`Authorization` 存进 options 却到不了引擎（真机抓包暴露），改为
   大小写不敏感。PAC 仍不做（系统只给 PAC 时如实上报 `pacUnevaluated`）
- [x] C3 站点规则自定义头进引擎（第 13 轮）：第 12 轮留的尾巴 —— `extraHeaders` 里的
  `X-Token` 之类存进了任务选项，却到不了引擎（`EngineTask::from_record` 只投影 6 类白名单头）。
  本轮把「什么算请求头」收成**一处**判定（新增 `siphon-core::options`）：控制键名单
  （`dir`/`out`/`mirrors`/`checksum`/`category`/`queue`/`paused`）与规范头名映射只此一份，
  协议层 `http_headers`、HTTP 引擎 `is_internal_option`、aria2/yt-dlp/lister 的参数过滤
  全部改为引用它。`from_record` 改为投影**全部非控制键**为头（六个常见头用规范大小写并排在
  最前，其余原样保留，大小写不敏感去重、先到先得），自定义头因此真正到达引擎。顺带修掉一个
  既有隐患：协议层此前只挡 4 个控制键，`category`/`queue`/`paused` 会被当作 HTTP 头发出去。
  **同时收口秘密落盘**：第 12 轮的站点登录凭据（`Authorization: Basic …`）会随任务选项原样写进
  `tasks.json`（0644，本机人人可读），等于把 `credentials.json`（0600）里守着的东西复制一份到
  可读文件里，而 base64 不是加密。本轮改为：**凭据不进任务选项**，改由提交期
  （`apply_site_credential`）按**实际要下载的主机**（`source`）从内存凭据表重新推导 —— 预解析抓取
  仍用带凭据的临时选项，落盘的那份没有它；重启后续传照样能用（`source` 落盘），且用的是当前
  凭据。用户**显式**给的 Authorization 照旧随任务落盘（与 macOS 的非私密窗口语义一致）。
  **顺带修掉第 12 轮就有的跨站泄露**（其文档却声称不会）：凭据跟着任务选项一路走，站点适配器
  把 URL 改写成 CDN 直链时，原站凭据被发到了 CDN；现在凭据只发给用户为它配过的那台主机。
  **真机抓包**：匹配主机的 GET 收到 `Authorization: Basic …` + `Referer` + `User-Agent` +
  站点规则自定义头 `X-Token`；`tasks.json` 里**没有**凭据；不匹配主机（localhost）全无。
- [x] C5 按主机 Cookie 罐（第 14 轮）：浏览器扩展提交时带的 `Cookie` 头此前只作用于**第一条**
  请求，播放列表分片 / 镜像 / 重定向后的落点这些「浏览器没机会带 Cookie」的扇出请求会掉进
  401/403。新增 `siphon-runtime::cookie_jar`，边界移植自 macOS `CookieJar.swift`：按**精确主机**
  （host-only，不漏给兄弟子域）、有界 LRU（200 主机 × 100 条）、`path`/`secure`/过期匹配、
  CRLF 头注入防护；落 `cookies.json` 且 **0600**（比 macOS 落 Application Support 默认 0644 严一档）。
  `add_url` 提交期从 options 的 `Cookie`（大小写不敏感）按每条输入 URL 的主机 ingest；
  提交期（`apply_cookie_credential`）与文件名探测（`fill_server_names`）按**实际目标主机**现查现带，
  与站点凭据同一条理由不落 0644 的 `tasks.json`，显式 Cookie 优先、只填空不覆盖。
  manager 的 `cookie_jar` 用 `Arc` 放在锁外，避免与管理器的锁嵌套。
  验证：`cargo test --workspace` 全绿（cookie_jar 14 项：主机隔离 / 覆盖 / 畸形 / secure / 过期 /
  路径 / LRU / 0600 / 符号链接 / 坏文件 / 往返 / 清空），fmt/clippy 干净。

**P2（长尾/平台）**
- [x] Cookie 罐控制面与 UI（第 15 轮）：`ConfigView.cookie_hosts` 经 `GET /config` 暴露主机数，
      `ControlBackend::clear_cookies` + `POST /config` 动作键 `clearCookies` 清空（不新增路由），
      egui「站点规则」分节显示「已缓存 Cookie 主机：N + 清空」。真机：/add 带 cookies 后 0→1，
      cookies.json 0600，clearCookies 归零
- [x] 安全契约（第 16 轮）：`config.json` 从 0644 改 0600 + 原子写 + 拒符号链接（站点规则自定义头
      可能含 token）；私密窗口 `/add` 的 `private:true` 注入 `Siphon.Private` 控制键，其 Cookie
      摘到**仅内存**表、不进持久罐 / 不落 0644 的 `tasks.json`，提交期按 id 注入、删除即清除。
      真机：私密任务 cookieHosts=0 且 tasks.json 无 Cookie，普通任务=1
- [x] 事件流（第 17 轮）：`siphon-runtime::task_events`（容量 200 环形、`task-events.jsonl` 0600、
      坏行跳过、按任务 newest-first），在 加入队列/开始下载/暂停/继续/完成/失败/移除 处记录；
      `TaskView.events` 仅单条详情带出、列表不带；egui 详情新增「事件」tab。真机：详情含三条且
      顺序正确，列表无 events，重启后仍读到（JSONL 持久化）
- [x] 最近下载排序（第 18 轮）：`GET /recent` 从按 added 改为按真实 `completedAt` 倒序，
      `finished` 用落盘完成时刻而非查询时刻（对齐 macOS）
- [x] 序列生成器（第 19 轮）：`model.rs::build_sequence`（数字/字母/列表，上限 1000），
      批量对话框折叠面板即时生成追加；见 A6
- [x] 主题扩展（第 19 轮）：9 套强调色（默认蓝逐位不变 + 8 套 tint），设置页即时切换、
      落 `ui-preferences.json`、老偏好回落默认蓝；见 C4。自定义配色 / pywal 仍未做
- [ ] 图片缩略图（第 19 轮评估维持不做）：需 `image` 解码 crate + 纹理缓存，与体积优先冲突；
      macOS 用系统 NSImage 零成本，跨平台无等价 API。当前用分类色类型图标代替
- [x] debrid 解析基座（第 20 轮）：`siphon-protocols::debrid` 5 家服务商请求构造 + 应答解析
      （Bearer token + 表单，纯逻辑零新依赖），`siphon-runtime::debrid_service` 用 workspace 已有
      ureq 发请求（真 socket 测试验 Bearer 头 / 表单编码 / 401→Unauthorized）；token 落 0600
      `credentials.json` 的 `debridTokens`，`GET /config` 只报 providerId + secretSet 不回显，
      设置页「网盘解析（Debrid）」5 家密码框 + 获取 Token 链接。协议层/契约层名单一致性有守卫。
      **未接线**：自动 unrestrict（付费链接提交时自动转直链）需识别托管商并按 token 解析，
      没有真实 token 无法端到端验证，留待有凭据环境接；`debrid_service` 已备 `unrestrict()`。
- [ ] link grabber / 扩展生态：macOS 侧是浏览器扩展（CRX）+ 安装/诊断面板，属平台集成，
      Rust 端无对应扩展二进制；剪贴板监听由扩展完成，非 Rust 端能独立补齐
- [ ] 归档 / 视频对话框：需外部解码器（unrar/7z/ffmpeg），跨平台重依赖，超出体积优先口径
- [x] i18n 接入 egui（第 21 轮）：`siphon-ui::i18n` 用 `include_str!` 内嵌 3 核心语言 TSV
      （~167 KB，不新增依赖 / 不做运行时文件 IO），`ts()` 返回 `&'static str` 以零分配替换
      `&str` 位置、`t_args()` 按序替换 `%@`（不喂 `String(format:)`）；90 处已有译文的 UI 文案
      接入，设置页「界面语言」即时切换并持久化。**边界**：只做 3 语言（macOS 92 语种中
      reviewed 的核心子集）；Rust 端独有的约 484 个中文文案不在 macOS 目录里，按缺键回退
      原文（设置页已注明），要全量英文化需走 macOS 的 `tools/i18n` Catalog 流程扩三端目录。
- [ ] D5 远程 HTTPS（已暂缓，先决条件 TOFU 指纹校验 + 安全评审不成立）
- [ ] 逐连接明细：连接数已在 `TorrentDetail.peers`，逐连接详情的 UI 呈现未做
- [ ] 暂停会等传输线程收尾：`BlockingDriver::pause` 必须 `join` 工作线程，而线程正卡在 HTTP
      请求里时无法被取消 —— 网络不通时「暂停」最多卡 20 秒（引擎连接超时）。要根治得让
      HTTP 请求可被取消标志打断，或给连接超时设更短的值
