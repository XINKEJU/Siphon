# Rust 端 vs macOS 端功能差距清单

> 基准：macOS Swift 客户端（`macos/`，46k 行 Swift），**不是** MDM —— MDM 对齐见 [`../../MDM-GAP.md`](../../MDM-GAP.md)。
> 对象：Rust 客户端（`rust/`，15 crate / egui），当前阶段 1–5（macOS 打包与自更新）已完成。
> 口径：只列**可验证的事实**。每行给出 macOS 侧证据、Rust 侧证据（`crate:file:line` 或实测）。
> 图例：✅ 已对齐 · ⚠️ 有实现但不达标 · ❌ 缺失 · 不做（已决策）· — 不适用。
> 优先级：**P0** 高频且低成本，本轮补 · **P1** 高频需改契约或新增视图 · **P2** 长尾/平台相关。
> 更新：2026-12-13 首次建立。

## 0. 结论

1. **底层能力大体对齐，差距集中在"控制面 → UI"的最后一公里。** Rust 后端已暴露 `/config` `/queues` `/recent` `/rules` `/video/info` `/torrent/*` 等 20+ 路由，egui UI 只消费了其中约三分之一。许多 macOS 已有的交互，Rust 侧缺的是**入口**而不是能力。
2. **真正的深水区是契约字段。** macOS 的设置页有 18 页、任务模型字段数十个；Rust 的 `ConfigView` 仅 4 字段（`download_directory` / `global_concurrent` / `speed_limit` / `conflict_policy`），`TaskView` 仅 12 字段。设置页做不深、表格列做不全，根因在这里，不在 UI 绘制。扩字段须同步 `shared/contracts/` 与 Windows，属独立大工程。
3. **平台专有的系统集成本质不可移植。** 菜单栏/Dock/通知/Quick Look/Service/开机自启/quarantine 依赖 AppKit，egui 跨平台版不追求；已在 §5 标注"不做"或"—"。
4. 本轮（第 1 轮）处理所有 **P0** 项 + UI 视觉对齐；P1/P2 按后续轮次推进。

---

## 1. 主窗口与列表

| # | 能力 | macOS | Rust | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|
| A1 | 顶部工具栏 | 8 槽 + 更多菜单，分组胶囊按钮（`ContentView+Toolbar.swift`） | ✅ 本轮补：磁铁「添加种子」直达（聚焦链接框粘贴 magnet）+ 批量胶囊「停止全部 / 清除已完成」，与菜单同源；缺 .torrent 文件导入（后端无字节路由 + UI 无文件对话框依赖） | ⚠️ | P1 | 直达按钮已完成；.torrent 导入属契约级欠账，见 §6 |
| A2 | 任务表列数 | 14 列可排序/拖宽/显隐/每列过滤（`TaskTableView.swift`） | `views/task_table.rs:78`：7 列（文件名/分类/状态/大小/进度/速度/剩余）；`TaskView` 只有 12 字段，无添加时间/完成时间/来源/引擎/落点列 | ⚠️ | P1 | 需 `TaskView` 加字段 + 契约同步；UI 已支持列宽自适应与排序 |
| A3 | 列显隐 / Columns 窗 | 表头右键过滤 + 14 列显隐窗 | ✅ 本轮补：表头右键「过滤本列 + 显示列」+ 视图菜单「显示的列…」窗；7 列可勾选（文件名恒显） | ✅ | P1 | 已完成，见 §6；列数受 `TaskView` 12 字段限制 |
| A4 | Find 窗口 | `.searchable` + 查找下一个对话框 | ✅ 本轮补：`dialogs.rs::show_find` 独立查找窗 + 查找下一个（⌘F） | ✅ | P0 | 已完成，见 §6 |
| A5 | 预览窗格 | 右侧预览（图片缩略图/ Finder 图标 + 大小进度来源） | ❌ 无；`app.rs:785` CentralPanel 只有任务表 | ❌ | P1 | UI 层加右侧可选预览面板 |
| A6 | 拖放 / 批量 / 剪贴板批量 | 拖放 + ⌘B 剪贴板批量 + 序列生成器（上限 1000） | ✅ 本轮补：`app.rs::logic` 处理 dropped_files + `dialogs.rs::show_batch` 多行粘贴（⌘B，上限 1000、去重、跳过 # 注释）；序列生成器未做 | ⚠️ | P0 | 拖放/批量已完成，序列生成器留 P2，见 §6 |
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
| B2 | 三 tab：Status/Limiter/Completion | 完整三 tab | `views/detail.rs` 单页展示全部字段，无 tab | ⚠️ | P1 | UI 层加 tab 容器 |
| B3 | 连接表（逐连接字节区间/速度） | 有 | `TaskView.peers` 仅连接数，无逐连接明细 | ❌ | P1 | 需 `TaskView` 加字段 |
| B4 | 事件流 | `TaskEventLog` JSONL 落盘 + 详情「事件」tab | ❌ Rust 无事件流 | ❌ | P2 | 后端新增 |
| B5 | 隐藏 tab / 重显 | 有 | 无 tab 故无此概念 | — | P2 | 随 B2 |
| B6 | BT 五 tab（Files/Peers/Trackers/Pieces/General） | 有 | `views/detail.rs:305` 只有文件勾选 + 8 项统计；无 peers/trackers/pieces 明细 | ⚠️ | P1 | 需 `TorrentDetail` 加字段 |

---

## 3. 设置（Options）

| # | 能力 | macOS | Rust | 差距 | 优先级 | 路径 |
|---|---|---|---|---|---|---|
| C1 | 设置页数 | 18 页 | `views/settings.rs:52` 单窗口 2 分节（常规 4 项 + 更新） | ⚠️ | P1 | 后端已扩 `turtleLimit`/`onlyWhenActive`/`userActive`/`effectiveSpeedLimit` 并落盘，UI 尚未接线 |
| C2 | 下载目录/并发/限速/冲突策略 | 齐全 | ✅ 4 项均可编辑并写回后端 | ✅ | — | — |
| C3 | 协议网关/站点登录/队列/保存与分类等 | 齐全 | ❌ 后端仍无对应配置存储（`preference_keys.rs` 的 41 键只是常量） | ❌ | P1 | 需扩 `ConfigView` + 后端存储；限速类已落地 |
| C4 | 主题外观（10 套 + 自定义 + pywal） | 齐全 | 内置亮/暗 2 套（`theme.rs`），无自定义主题导入 | ⚠️ | P2 | UI + 格式解析 |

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
| i18n（92 语言 / 697 键） | 有 | ❌ UI 全中文硬编码，Rust 端无 i18n 层 | ⚠️ P2：`rust/keys/` 目录已有，需接 egui 文本 |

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
- [ ] A5 预览窗格（需 TaskView 落点字段）
- [x] A1 工具栏直达（第 3 轮）：磁铁「添加种子」按钮（`Action::AddTorrent` → `AddDialog::open_torrent` 聚焦链接框粘贴 magnet）+ 批量胶囊「停止全部（PauseAll）/ 清除已完成（RemoveCompleted）」，与菜单同源、启用态由全局计数决定；文件菜单补「添加种子（磁力链接）」；`focus_url` 单测 1 项；真机截图验收（磁铁图标可辨、批量胶囊禁用/启用态正确、种子对话框链接框聚焦）。.torrent 文件导入未做——后端无字节路由 + 无文件对话框依赖，属契约级欠账
- [ ] A2 任务表扩列：后端 TaskView 已扩 6 字段（protocol/origin/speedLimit/note/completedAt/addedAt，见 rust/docs/BACKEND-ROADMAP.md），UI 侧列渲染留后续；添加时间已于后端第 3 轮落盘（`TaskRecord.createdAt`），重启后仍在
- [ ] B2/B6 详情分 tab + BT 五 tab（需 TorrentDetail 契约）
- [ ] C1/C3 设置分节扩展：后端建设第 2 轮已把 `ConfigView` 扩到 8 字段（新增 `turtleLimit`/`onlyWhenActive`/`userActive`/`effectiveSpeedLimit`）并让设置落盘（`config.json`，重启恢复），UI 侧尚未接线；协议网关/站点登录/保存与分类等仍无后端存储

**P2（长尾/平台）**
- [ ] D5 远程 HTTPS（已暂缓）
- [ ] i18n 接入 egui
- [ ] 事件流、逐连接明细、debrid、link grabber、归档/视频对话框
