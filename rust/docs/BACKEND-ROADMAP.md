# Rust 后端引擎建设路线图

> 口径：2026-12-13 决策——**不动跨端架构**，Rust 端作为独立后端产品，只补自身欠账；
> 不做"Rust 后端 + macOS/Windows 原生前端接线"的重构（`macos/` 与 `windows/` 各自有
> 独立引擎与控制面，共享的只有 `shared/contracts/` 文档）。
> 基准：本文件记录后端自身的能力缺口与进度，与 `GAP-vs-macos.md`（UI 视角）分开。

## 四条线与依赖

| 线 | 内容 | 依赖 | 状态 |
|---|---|---|---|
| 1. 契约字段扩展 | `TaskView` / `ConfigView` / `TorrentDetail` 补齐原生前端需要的数据 | 无（最底层） | **基本完成**：TaskView（含 addedAt）、ConfigView（8 字段 + 落盘）、TorrentDetail（notes）都已补 |
| 2. 引擎能力补齐 | HTTP 远端文件名探测、全局限速引擎级令牌桶、上传限速热改、BT 加密 swarm 提示 | 部分依赖契约暴露 | **核实后收敛**：文件名探测早已接线、令牌桶已存在、MSE 已按症状提示；剩余是 librqbit / 子进程引擎的硬边界（不做） |
| 3. 远程控制 HTTPS 配对 | README 明确未实现的大块，需 TLS + 配对协议 | 依赖鉴权/契约稳定 + 各端前端配合 | **决策暂不实施**（先决条件不成立，见下） |
| 4. 稳定性与可观测性 | 三平台 CI 矩阵、BT 真机 swarm、错误语义契约测试、安装包 | 独立 | 部分完成：CI 矩阵与错误契约测试已补；BT 真机 swarm 与 Windows/Linux 安装包本机做不了 |

按依赖排序：线 1 → 线 2 → 线 3，线 4 并行可插。

## 后端欠账地图（来自 README / DEVELOPMENT.md 实测结论）

### 契约层
- `ConfigView` 原仅 4 字段（downloadDirectory / globalConcurrent / speedLimit / conflictPolicy），
  **第 2 轮已扩到 8 字段**（补 turtleLimit / onlyWhenActive / userActive / effectiveSpeedLimit）
  并接上写入；`preference_keys.rs` 的 41 键仍多数**没有运行时读写通路**（协议网关、站点登录、
  保存与分类等），扩这些仍需先建存储。
- **配置此前完全不落盘**（`dirty` 只管 `tasks.json`），连原有 4 字段重启也丢。第 2 轮补上
  `config.json`（`siphon-runtime::settings`）：读容错、写原子、启动时套回，命令行显式
  `--download-dir` 压过落盘值。
- `TaskView` 原 12 字段；`TaskRecord` 已持久化 proto / origin / speedLimit / note / completedAt
  等丰富字段，此前未投影出来。
- `TorrentDetail` 重启后 `live:false` + 空文件列表（BT 会话不过夜），是如实答复，非缺陷。
  **第 3 轮**加了 `notes`：把「为什么改不了文件选择」「没连上对端可能是 MSE 加密 swarm」
  直接写进应答，客户端不用猜。
- `addedAt` 曾来自 `manager.creation_times()`（内存映射，重启丢失）。**第 3 轮已落盘**：
  `TaskRecord.createdAt`（可选、ISO-8601）入表即写，`TaskView.addedAt` 与 `/recent` 的
  `added` 都优先读它；旧记录没有该字段时如实报 `null` / `0`，不编时间。
  `shared/contracts/task-record.v1.json` 已同步声明该可选字段。

### 引擎层
- ~~HTTP 引擎远端文件名探测未接~~ —— **已核实为过时记录**：`add_url` → `fill_server_names`
  → `remote_filename::suggested_name` → `HttpProbe`（`DownloadManager::open` 会装）已完整接线，
  只在 `needs_probe` 为真（路径点不出文件名）时才发一次 HEAD / 1 字节 Range。
- 限速现状（**第 3 轮核实**）：引擎级令牌桶**已存在**（`siphon_core::throttle::TokenBucket`，
  HTTP / stream / local 走它且可热改）；全局限速由上层折叠成每任务 cap
  （`Scheduler::effective_task_cap`）。边界在别处：BT 的单任务限速只在**添加种子时**生效
  （librqbit 桶建好不可改，热改返回 NotSupported），子进程引擎（curl / yt-dlp / rsync / scp）
  的限速是启动参数。**决策：不做跨引擎共享的全局桶** —— 它覆盖不了 librqbit 与子进程引擎，
  做了也只会让「全局限速」名不副实；这三类边界已由 `set_config` 的 `notes`（deferred）如实上报。
- 上传限速运行中修改：librqbit 只有会话级可热改，按任务只在添加时生效（Swift `setUploadLimit`
  降级为会话级）；按任务上传上限热改不支持。
- `add_trackers`：librqbit 无追加 tracker 入口，`SharedOptions.trackers` 只读。
- eD2K 引擎已声明 PerTaskLimit 但热改仍返回 NotSupported（与 HTTP 同一边界）。
- BT 加密 swarm（MSE）退化：librqbit 已知缺口。**第 3 轮**在详情 `notes` 里按症状提示
  （未完成且一个对端都没连上时才提，避免无差别噪音）。
- DNS 四位（PAC / CustomDns / DoH / DoT）：**已决策不做**（体积优先，PAC 求值需 JS 引擎，
  DoT 需另开 TLS 通道）；`/rules` 的 `proxy.pacUnevaluated` 如实上报退化。

### 平台 / 生态
- 远程控制 HTTPS 配对未实现（阶段 4–5 欠账）。**第 3 轮决策：暂不实施**，理由与设计要点见下。
- 扩展生态未实现。
- 三平台 CI 编译矩阵：**第 3 轮补上**（`.github/workflows/rust.yml`：ubuntu / macos / windows
  各跑 fmt --check、clippy、test）。⚠️ 本机只能验证 macOS；Linux / Windows 首次运行可能暴露
  平台特定缺口（原生消息宿主安装路径、文件权限、BT 会话目录），那正是矩阵要暴露的东西。
- Windows / Linux 安装包未做（本机无 dotnet / 无 Linux 工具链，需在对应平台做）。
- BT 真机 swarm 下载验证未做（需真实磁力 + 对端，本机无法自证）。

#### 远程 HTTPS 配对：为什么暂不实施

不是「忘了做」，是**先决条件不成立**：

1. 需要服务端 TLS（rustls server + 运行时自签证书生成，`rcgen` 之类新依赖）与配对协议
   （短码 / 二维码 → 一次性交换 → 长期凭据）。当前控制面是裸 TCP + Bearer 令牌。
2. 配对的信任根是「客户端要不要信这张自签证书」——TOFU 指纹校验必须由**各端原生前端**
   各自实现，而本轮口径是只做后端、不动其他端。
3. 这是把「本机下载器」暴露到网络的安全边界，证书轮换、令牌吊销、暴力破解防护都要先过
   安全评审。仓促上线比不做危险。

实施前需要先定：证书策略（自签 + 指纹固定 / 走用户自有证书）、配对码有效期与尝试次数、
令牌吊销与轮换、监听地址与防火墙提示。设计定下来再动手。

## 安全契约（必须保持）

- `/tasks` 列表**不得**返回 `destination`（本地路径不进列表，浏览器扩展可读到）。
  该约束已在路由出口主动剥离 `destination` 字段兜底，不依赖上游 `ControlBackend` 实现自觉。
- 所有失败响应 `{"ok":false,"code":…,"error":…}`；`code` 决定状态码（`not_found` → 404，
  业务失败 → 200，浏览器扩展按 JSON 判错）。**第 3 轮加了表驱动契约测试**
  （`every_failure_uses_the_documented_error_shape`）：22 条失败用例逐条断言形状、状态码、
  错误说明非空、且不夹带业务负载。
- `notes` 通道：用户要求的配置项没照做时必须如实说明，不静默忽略。

## 执行记录

### 第 1 轮：TaskView 契约扩展（2026-12-13）

**交付**
- `siphon-api::control::TaskView` 新增 5 字段，全部 `Option` + `serde(default)` + `skip_serializing_if`
  向后兼容：`protocol` / `origin` / `speedLimit` / `note` / `completedAt`。
- `siphon-runtime::control_backend::view_of` 从 `TaskRecord` 的持久化字段投影这 5 项——数据
  本就落盘，重启不丢，不是新造字段。
- **修复一个真机才暴露的缺陷**：`/tasks` 列表路由原用逐字段 `json!` 手工投影，导致 TaskView
  新增字段只出现在单条查询 `/tasks/{id}`（整体 serde 序列化），列表漏掉。改为整体
  `serde_json::to_value(task)` + 出口剥离 `destination`，安全约束在出口兜底。
- 单测 2 项：`view_of_exposes_persisted_fields_and_hides_destination_in_list`、
  `task_list_hides_destinations_but_detail_shows_it`（扩展断言列表含新字段）。

**验证**
- `curl /tasks`：5 字段齐全、无 destination；`curl /tasks/{id}`：5 字段 + destination 齐全。
- `cargo test --workspace` 全绿；clippy 无警告。

**未做（留后续轮次）**
- ConfigView 扩展：需先补 manager getter 与偏好存储读写通路，属独立一轮。
- addedAt：需把 `creation_times` 从内存映射改为持久化，才敢暴露。

### 第 2 轮：ConfigView 扩展 + 设置落盘（2026-12-13）

**交付**
- `ConfigView` 4 → 8 字段，新增 `turtleLimit` / `onlyWhenActive` / `userActive` /
  `effectiveSpeedLimit`，全部 `#[serde(default)]` 向后兼容。`effectiveSpeedLimit` 与
  `speedLimit` 刻意分开：后者是「用户写在输入框里的数」，前者是手动 + 乌龟 + 只在用电脑时
  折叠后**此刻实际生效**的值，混成一个字段会让用户以为自己在改乌龟速率。
- manager 补 `turtle_limit()` / `only_when_active()` / `user_active()` 三个 getter 与
  `set_only_when_active()`（此前只有构造期能设，`/config` 无法如实暴露）。
- `set_config` 接受 `turtleLimit`（文本）/ `userActive` / `onlyWhenActive`；布尔键传非布尔值
  直接报错而不是静默忽略。
- **配置落盘**：新增 `siphon-runtime::settings`（`config.json`，与 `tasks.json` 同级）。
  此前下载目录、并发、限速、乌龟开关只活在内存里，重启全退回默认值 —— 比缺字段更根本。
  读容错（缺失/损坏 → 默认值，绝不阻止启动）、写原子（临时文件 + rename）；
  `siphon-app::open_manager` 启动时套回，命令行显式 `--download-dir` 压过落盘值，
  落盘目录已消失则沿用默认并给出 notice。`userActive` 刻意**不**落盘：它是「此刻人在不在
  电脑前」的运行时输入。

**验证**
- 集成测试 5 项（`crates/siphon-runtime/tests/settings.rs`）：写 → 换新管理器 → 读回、
  目录失效回退、命令行优先、控制面折叠值与落盘、非布尔值拒绝。
- 单测 4 项（`settings.rs`）：落盘往返、缺失/损坏、缺字段与未知字段容错、无临时文件残留。
- `cargo test --workspace` 全绿；clippy 无警告。

**未做（留后续轮次）**
- 41 个偏好键对应的协议网关 / 站点登录 / 保存与分类等设置仍无存储与读写通路。
- CLI `config-set` 未加 `--turtle-limit` 等新选项（REST 已可写，CLI 留后续）。
- `addedAt` 仍需把 `creation_times` 改为持久化才敢暴露。

### 第 3 轮：契约线收尾 + 错误契约 + CI 矩阵（2026-12-13）

**交付**
- **创建时间落盘**：`TaskRecord.createdAt`（可选 ISO-8601）入表即写，导入的旧值不覆盖；
  `TaskView.addedAt` 与 `/recent` 的 `added` 优先读它，内存映射退化为兜底。旧记录没有该
  字段时如实报 `null` / `0`。`shared/contracts/task-record.v1.json` 同步声明该可选字段。
- **`TorrentDetail.notes`**：会话不在线时说明「为什么改不了文件选择」；引擎错误原样带出；
  未完成且一个对端都没连上时提示「可能是要求协议加密（MSE）的 swarm」——按症状给，不无差别警告。
- **CLI `config-set` 补三项**：`--turtle-limit` / `--only-when-active` / `--user-active`；
  开关只认 `true`/`false`，含糊取值在命令行就报错。
- **错误语义契约测试**：`every_failure_uses_the_documented_error_shape`，22 条失败用例表驱动
  断言 `{ok:false, code, error}` 形状、状态码映射、错误说明非空、不夹带业务负载。
- **Rust 三平台 CI**：`.github/workflows/rust.yml`（ubuntu / macos / windows × fmt / clippy / test）。
- **修正两条过时欠账**：HTTP 远端文件名探测早已接线；引擎级令牌桶早已存在（真正边界在
  librqbit 与子进程引擎，已决策不做跨引擎共享桶）。

**验证**
- 新增测试：创建时间集成 3 项（写 → 换新管理器 → 读回、导入值不覆盖、旧记录如实报未知）、
  `torrent_notes` 单测 3 项、CLI 2 项、错误契约 1 项。
- `cargo test --workspace` 全绿；`cargo clippy --workspace --all-targets` 无警告；
  `cargo fmt --all -- --check` 干净（顺带规整了 `siphon-update` 两处既有格式差异）。
- 真机 curl：`/tasks` 返回 `addedAt`，`/torrents/<id>` 在无会话时带 `notes`。

**未做（本机做不了 / 先决条件不成立）**
- BT 真机 swarm 下载验证（需真实磁力 + 对端）。
- Windows / Linux 安装包（本机无 dotnet / Linux 工具链）。
- 远程 HTTPS 配对（见上方决策说明）。
- 41 个偏好键对应的协议网关 / 站点登录 / 保存与分类等设置存储。

### 第 4 轮：BT 真机验证暴露的三处缺陷（2026-12-13）

第 3 轮留下的「BT 真机 swarm 验证」在本轮做完了：Debian 官方种子（794,820,608 字节）
真机下载完成，`state=completed`、`completedAt` 写入、`/recent` 的 `added` / `finished`
都对。验证过程暴露并修掉三处**离线测试全绿、真机才发作**的缺陷。

**1. 自死锁：`start_pending` 持锁归还引擎句柄（严重）**
- 现象：下载停在 758 MB，`/tasks` 全部超时（`curl --max-time 8` 无响应），
  `/health` 却正常 —— 说明进程没死、只有任务面卡住。
- 取证：`sample` 采样调用栈，主线程卡在
  `tick → start_pending → BtDriver::remove → pause → JoinHandle::join`，
  而两个 `siphon-bt-poll` 线程都卡在 `EngineSink::progress → DownloadManager::lock()`。
  **主线程持锁去 join 一个正在等同一把锁的线程**。
- 根因：`start_pending` 第三段在 `else`（任务已不是 pending）分支里**持锁**调
  `engine.remove(&handle, false)`，而 BT 的 `remove → pause` 会 `join` 轮询线程。
- 修法：归还句柄移到**锁外**（`leftover` 把手柄带出临界区再还）。

**2. 并发调度把同一个 pending 任务提交两次**
- 现象：同一个种子起了**两个**轮询线程；后一轮在「归还句柄」里还会把正在跑的传输拆掉。
- 根因：`tick`（主线程）与 `/add`（REST 线程）会并发进入 `start_pending`，两边同时
  看到同一个 pending 任务就各 submit 一次。
- 修法：`Inner.claiming` 认领表 —— 锁内决策时跳过已被认领的任务，每条出口（成功 /
  失败 / 归还）都释放认领。漏释放等于任务永久卡在 pending，所以三条出口都写了。

**3. BT 的名字与落点不跟磁盘一致**
- 现象：磁力任务名为 `download-<id>`、落点记成 `download-<id>`，磁盘上却是
  `debian-13.8.0-amd64-netinst.iso` —— 详情页落点与「删除并清理」都指向不存在的文件。
- 修法两条：
  - 磁力 `dn`（display name）解析成 `suggested_name`（百分号解码、空值忽略），
    任务一进表就有真名。
  - `EngineSink::resolved(task, name, destination)`（默认空实现，只给元数据晚到的引擎用）：
    BT 轮询在元数据解析完成后回填一次真实名字与落点（单文件 = 目录 + 文件名，
    多种子 = 目录 + 种子名）。空串表示「还不知道」，不得清空已有记录。

**顺带修正一处不实说明**
- 任务刚完成、进程还活着时，`/torrents/<id>` 却报「BT 会话不在线…重启后只剩 tasks.json」。
  真实原因是完成 / 出错时管理器主动回收了句柄。`notes` 通道改为按任务状态分：
  已完成 / 已出错（并带失败原因）/ 才是真的会话不在线。

**验证**
- 回归门两条，**先在回退版上确认会失败**再恢复修复：
  - `giving_the_handle_back_must_not_hold_the_manager_lock` —— 引擎在 `remove` 里回调
    管理器；无修复时 5 秒超时（复现真机死锁），有修复时通过。
  - `concurrent_scheduling_submits_a_pending_task_only_once` —— 无修复时提交 5 次
    （真机是两个轮询线程），有修复时恰好 1 次。
- 新增：`resolved` 回填 2 项（替换占位名 / 空值不清空）、磁力 `dn` 2 项（解码与空值）、
  `offline_notes` 1 项。
- `cargo test --workspace` 1216 项全绿；clippy 无警告；fmt 干净。
- 真机：完整下载 794,820,608 字节（约 7.5 MB/s），`/tasks`、`/tasks/<id>`、`/recent`、
  `/torrents/<id>`、`/pause`、`/resume`、`/remove-completed` 全部秒回，服务存活。

**未做（已知边界）**
- BT 引擎忽略任务级落点：写的是「下载目录 + 种子名」，`out` 选项对 BT 无效
  （记录会按引擎真实落点回填，但不会按用户指定的名字落盘）。
- 已完成 / 已出错的种子拿不到文件列表（句柄已回收），要重新开始任务后才有。
- `.torrent` 文件导入仍缺字节路由（UI 侧也没有文件对话框依赖）。
- Windows / Linux 安装包、远程 HTTPS 配对、41 个偏好键设置存储：同前。

### 第 5 轮：Rust 三平台 CI 从「从没绿过」到全绿（2026-12-13）

第 3 轮加的 `.github/workflows/rust.yml` 首跑即红，此后逐轮修（每轮约 7 分钟）：

| 平台 | 症状 | 性质 | 修法 |
|---|---|---|---|
| Windows | clippy 编译失败：`std::os::unix` 出现在测试代码里（`#!/bin/sh` 桩 + chmod、symlink、`/bin/sh -c` 子进程） | 测试代码也要编译（`--all-targets`） | 分别加 `#[cfg(all(test, unix))]` / `#[cfg(unix)]` / 整文件 `#![cfg(unix)]`；`control_plane.rs` 只把假 yt-dlp 那段与两条用例加 cfg，其余控制面用例三平台全跑 |
| Ubuntu | `siphon-nm` CLI 往返用例写死 macOS 布局 | 测试写错 | 改为递归扫 `.json` 清单（不假设布局）；Windows 上跳过（会写真实 HKCU 注册表） |
| Ubuntu | `siphon-update` 的 `install()` 在非 macOS 直接回 `Unsupported` | 测试写错 | 用例加 `#[cfg(target_os = "macos")]` |
| Ubuntu | `settings_survive_a_restart` 依赖 `$HOME/Downloads` 存在 | 测试写错 | 测试把落点钉到临时目录里真实存在的子目录 |
| Windows | `expand_tilde` 只认 `HOME` | **产品缺口** | 补 `USERPROFILE` 回退（与 manager / product 一致） |
| Windows | `file://C:\Users\…` 里没有正斜杠，整段被当成 authority → 端口解析失败，**本地导入一律 `MalformedUrl`** | **产品缺口** | `normalize` 入口加 `windows_file_url()`：盘符开头的反斜杠路径归一成 `file:///C:/…`；UNC 刻意不猜，保持原样如实报错 |

顺带：`control_plane` 的 `call()` 读超时 5s → 20s（全工作区并行跑时偶发 panic）。

**验证**：`verify`（macOS Swift 门禁）与 `rust`（ubuntu / macos / windows × fmt / clippy / test）
在 `099ba7a` 上同时全绿；本机 `cargo test --workspace` 1217 项全绿。

**教训**：本机只有 macOS，跨平台失败只有 CI 能暴露 —— 新加 CI 必须盯首轮结果；
「测试失败」要先判是测试写错还是产品真缺口（这次 `expand_tilde` 与 `file://` 都是后者）。

### 第 6 轮：保存与分类（2026-12-14）

> 本轮成果在上一会话中已写入工作副本，但因故未提交、未验证即被中断；本轮接手后
> 先确认它是完整闭环而非半成品，跑通全部门禁与真机验证，再正式落库。

**交付**
- `ConfigView` 加 `autoCategorize` / `categoryFolders` 两字段（均 `#[serde(default)]`）。
  `categoryFolders` 回**生效表**（内置目录名 + 用户覆盖），客户端不必自己合并默认值。
- `set_config` 接受两键：`autoCategorize` 必须是布尔值，`categoryFolders` 必须是
  `key → 字符串` 对象，整表替换（局部合并表达不出「清空某目录」）。改完落 `config.json`。
- `Product::folder_for_task`：显式分类优先（内置 key 用它自己的目录，`general` = 根目录），
  否则按文件名派生；覆盖值经 `safe_folder_name` 收敛成**单层**路径分量，`..` / `a/b` /
  空白一律折成根目录，手改坏的 `config.json` 无法把文件写出下载目录。
- 落点接线：`add_url` 的每条请求按自己的分类拼子目录；yt-dlp 子进程引擎的 `-o` 同样吃
  分类子目录；**BT / 磁力排除**（librqbit 只认会话级下载目录，任务级落点被忽略，
  拼前缀只会让界面显示一个磁盘上不存在的路径）。
- `PersistedSettings` 加两字段，启动恢复与下载目录同一时机；老 `config.json` 缺字段读默认值。

**验证**
- `cargo check` / `cargo fmt --check` / `cargo clippy --workspace --all-targets -- -D warnings`
  全绿；`cargo test --workspace` 1252 项全绿（新增 32 项：分类派生、覆盖净化、路径逃逸、
  BT 排除、patch 增量、落盘往返）。
- 真机（headless `--port 18931 --no-mcp --no-bt`）：`POST /config` 写入 → `/config` 回生效表 →
  `config.json` 落盘 → 重启后 `/config` 恢复；新任务 `.mkv` 落 `Movies/sample.mkv`；
  覆盖值 `../../escape` 在回包与落点都收敛为 `escape`。

**未做**
- 协议网关（IPFS / S3 的 UI 配置与落盘；PAC 已决策不做）、站点登录（密钥安全存储）。

### 第 7 轮：网络代理与协议网关（2026-12-15）

> 对应 GAP 清单第 11 轮。到上一轮为止，`siphon-protocols` 里的代理路由、S3 SigV4、IPFS 改写
> 都是**只有库、没有入口**：`ipfs://` 只能用写死的 `https://ipfs.io`，`s3://` 因缺凭据必然失败，
> 代理只能靠环境变量。本轮把这三处接成「设置 → 落盘 → 重启恢复 → 引擎真用上」的闭环，
> 并顺带立了一条秘密落盘口径。

**交付**

- `siphon-runtime::credentials`（新）：`credentials.json` 只存秘密（`s3SecretKey` / `proxyPassword`），
  **0600 + 临时文件 + rename**，符号链接拒绝覆盖，读失败/坏 JSON 一律当「没配过」。
  `config.json` 继续 0644，只放端点、区域、Access Key、代理主机端口等非秘密字段。
- `ConfigView` 加三段（均 `#[serde(default)]`，老客户端不受影响）：
  - `ipfsGateway`：生效网关值；
  - `s3`：`endpoint` / `region` / `accessKey` / `useHttps` / `secretSet`；
  - `proxy`：`mode`（`off`/`manual`/`system`）/ `type` / `host` / `port` / `username` / `noProxy` /
    `secretSet` / `pacUnevaluated`。
  **读出方向永远没有密钥本身**：回环控制面同时服务浏览器扩展，`GET /config` 不该能带走长期密钥。
- `set_config` 三个新键，逐个先校验再写入（不做半写半错）：
  - `ipfsGateway` 只收 `http(s)`，去尾斜杠；空串 = 回内置默认（不是「网关为空」）；
  - `s3.endpoint` 去 scheme / 尾斜杠，`region` 非空，`useHttps` 布尔；
  - `proxy.mode` 枚举校验，`manual` 要求主机 + 1–65535 端口，`system` 才去读系统代理；
  - `secretKey` / `password`：**不给 = 保持原值，给空串 = 清除**（回显既然不给，清除就必须能表达）。
- 生效链路：`DownloadManager::update_protocol_settings` / `set_proxy_settings`（锁内改，`Arc`
  不替换，引擎与探测器的代理串自然落到新配置）；`PersistedSettings` 加 `ipfsGateway` / `s3` /
  `proxy`，启动时 `apply` 合并凭据套回。
- 环境变量代理不再被「顺手冻住」：只有用户显式写过代理（`POST /config` 或落盘值恢复）才落盘，
  否则继续沿用 `HTTP_PROXY` / `HTTPS_PROXY` 的发现结果。
- 设置页新增两节：「网络代理」（模式/类型/主机/端口/用户名/密码/旁路）与「协议网关」
  （IPFS 网关 + S3 五项）。密码框不回填，只有勾「清除已保存的…」才发空串。

**验证**

- `cargo test --workspace` 1270 项全绿（新增 18 项）：凭据文件权限/往返/坏文件/符号链接、
  网关落盘与「密钥不进 `config.json`」、`ipfs://` 改写、`s3://` 预签名、空网关回默认、
  S3/代理各 6 类形状错误、代理密码改写与清除、代理路由（旁路直连 vs 走代理）、
  UI patch 的「输入才发 / 勾选才清」与手动代理全量下发。
- `cargo clippy --workspace --all-targets -- -D warnings` 与 `cargo fmt --all -- --check` 干净。
- 真机（headless `--port 18871 --no-mcp --no-bt`）：
  - `POST /config` 写入网关 + S3 + `socks5://alice@127.0.0.1:7890` → `config.json` 有端点/区域/
    Access Key、**没有** Secret Key 与代理密码；`credentials.json` 有两者，`stat` 实测 `0600`；
  - 重启后 `GET /config` 三段全部恢复，`/rules` 的 `proxy.manual` 为真；
  - `ipfs://bafyCID/demo.bin` 建任务后 URL 为 `https://gw.example/ipfs/bafyCID/demo.bin`；
  - `s3://bucket/demo.bin` 签成 `http://minio.example:9000/bucket/demo.bin?X-Amz-Algorithm=…&X-Amz-Signature=…`；
  - 两条任务都因 `Couldn't connect to 127.0.0.1 port 7890` 失败 —— 反证代理确实下发到了 curl 子进程。

**未做（已知边界）**
- PAC 仍不求值（已决策）；系统只给 PAC 时只上报 `pacUnevaluated`，不假装代理生效。
- S3 的 `sessionToken`（临时凭据）暂不暴露：`s3::Config` 有字段，设置页与 `/config` 都还没接。

### 第 8 轮：站点规则与站点登录（2026-12-15）

> 对应 GAP 第 12 轮。用户确认「两者都做」：既按 macOS 实际基准补齐站点规则整链，
> 也按 GAP 字面补 Rust 独有的 HTTP Basic 站点登录。两者共用 `add_url` 的补头通道。

**交付**

- **站点规则整链**（对齐 macOS `SiteRuleStore` / `MDMSitesLoginsPage` 的实际功能）：
  - 契约：`ConfigView.site_rules: Vec<SiteRule>`（复用 `siphon-protocols::site_rules::SiteRule`，
    经 `siphon_api::control` 重导出给 UI，UI 不必直接依赖协议 crate）。
  - 存储：`PersistedSettings.site_rules` 落 `config.json`；manager 的 `Inner` 持有 `SiteRuleStore`，
    启动时 `apply` 恢复、`POST /config` 整表替换（`siteRules` 数组，空主机拒绝）。
  - 生效：`add_url` 在 normalize **前**按输入 URL 补头（防盗链第一跳也要带），normalize **后**
    按改写 URL 再补一次（直链主机可能不同）；文件名按最终 URL 套前缀/后缀（插在扩展名之前）。
  - UI：设置页「站点规则」分节，折叠面板 + `Key: Value` 多行自定义头，只填空不覆盖显式头。
- **站点登录（HTTP Basic，Rust 增强）**：
  - `credentials.rs` 加 `site_logins: Vec<SiteLogin>`（`host` 精确/`*.domain` 通配）；密码与
    用户名都在 0600 `credentials.json`，`config.json` 只留非秘密字段。
  - `ConfigView.site_logins: Vec<SiteLoginView>` 只回 host/username/`secretSet`，`GET /config`
    永不回显密码（契约测试锁死）；`set_config` 整表替换、同 host 去重、密码「不给=保留旧值、
    空串=清除」。
  - 生效：`add_url` 按 URL host 查凭据，预置 `Authorization: Basic <base64(user:pass)>` 进
    options（curl `--netrc` / aria2 同模型）。用户或站点规则显式给的 Authorization 优先；
    凭据只按匹配主机预置，不跟着改写后的直链走（避免跨站泄露）。
  - UI：设置页「站点登录」分节，用户名明文回填、密码框不回填、勾「清除」才发空串。
- **顺带修复既有缺陷**：`EngineTask::from_record` 原来只按小写键从 options 取头，站点规则/
  站点登录用的规范大小写（`Referer`/`User-Agent`/`Authorization`）存进 options 却到不了引擎；
  改为大小写不敏感，并加回归测试（真机抓包才暴露）。

**实现选择：预认证头，不做 401 挑战状态机**

`siphon-protocols` 是零 I/O 纯逻辑层，不能持有凭据；探测/worker/预解析抓取是三条独立请求路径，
各自实现「401 → 读 `WWW-Authenticate` → 带凭据重试」会放大改动且不增加用户可见功能。预置
`Authorization` 一处接线全链路生效，与 curl `--netrc`、aria2 `http-user` 语义一致。

**验证**

- `cargo fmt --check` / `cargo clippy --workspace --all-targets -- -D warnings` 干净；
  `cargo test --workspace` **1284 项全绿**（新增 13：凭据匹配/编码/往返、契约不回显密码、
  Basic 预置与隔离、站点规则补头改名、UI 头文本往返）。
- 真机（headless `--port 18941 --no-bt --no-mcp`）：
  - `POST /config` 写站点规则 + 两条站点登录 → `GET /config` 回 host/username/`secretSet`、
    **无密码字段**；`credentials.json` 实测 `0600` 且含密码，`config.json` 无密码关键字；
  - 「只改用户名」保留密码、「password 空串」清除密码（`secretSet` 转 false）、kill 重启后
    站点规则与站点登录全部恢复；
  - 本地捕获服务器抓包：配置 host=`127.0.0.1` 后任务 GET 收到
    `Authorization: Basic YWxpY2U6cEBzcw==` + 规则 `Referer` + `User-Agent: SiteUA/1.0`；
    改投 `localhost`（不匹配主机）三者全无 —— 凭据与规则均未跨站泄露。

**未做（已知边界）**
- PAC 仍不求值、S3 `sessionToken` 仍不暴露（同前）。

---

## 第 13 轮：站点规则自定义头进引擎 + 站点凭据不落盘

上一轮留的尾巴是「站点规则的 `extraHeaders` 自定义头到不了引擎」。本轮把它补上，同时收口
一个上一轮引入的秘密落盘面。

### 1. 「什么算请求头」收成一处判定

此前这条判定散在四处，各维护一份硬编码名单，边界还各不相同：

| 位置 | 旧名单 | 漏掉的控制键 |
|---|---|---|
| 协议层 `http_headers` | `dir` / `out` / `mirrors` / `checksum` | `category` / `queue` / `paused` |
| HTTP 引擎 `is_internal_option` | `dir` / `out` | 其余五个 |
| aria2 / yt-dlp / lister 参数过滤 | `dir` / `out` | 其余五个 |

后果：`category` / `queue` / `paused` 是**调度参数**，却会被当成 HTTP 头发到服务器上。

本轮新增 `siphon-core::options`（唯一判定处）：`CONTROL_OPTION_KEYS`（7 个控制键）、
`KNOWN_HEADER_NAMES`（6 个规范头名）、`is_control_option`、`canonical_header_name`、
`project_headers`。四处全部改为引用它。`siphon-protocols` 依赖 `siphon-core`，所以常量放 core
最底层最省依赖。

### 2. 自定义头真正到达引擎

`EngineTask::from_record` 从「只投影 6 类白名单头」改为「投影**全部非控制键**」：
六个常见头用规范大小写并按原顺序排在最前，其余键（`X-Token` 等）原样保留，
大小写不敏感去重、先到先得（与旧实现语义一致），空值跳过。

### 3. 站点凭据不落 `tasks.json`

第 12 轮的站点登录凭据（`Authorization: Basic …`）随任务选项写进了 `tasks.json` ——
而该文件是 **0644**（本机人人可读），`credentials.json` 才是 0600。base64 不是加密，
等于把守在 0600 文件里的密码复制了一份到可读文件里。

改为：**凭据不进任务选项**，改由提交期（`apply_site_credential`）从内存里的凭据表重新推导，
**按实际要下载的主机**（`source`）匹配：

- 预解析抓取仍用带凭据的临时选项（只在内存里，不落盘）；
- 落盘的 `record.options` 里没有凭据；
- 提交时从凭据表重新推导 → 重启后续传照样能用（`source` 会落盘），且用的是**当前**凭据；
- 用户**显式**给的 Authorization 照旧随任务落盘（与 macOS 的非私密窗口语义一致）。

**顺带修掉一个跨站泄露**（第 12 轮就有，其文档却声称不会）：第 12 轮把凭据放进任务选项，
选项会一路跟着请求走，于是站点适配器把 URL 改写成 **CDN 直链**时，原站凭据被发到了 CDN。
现在凭据只发给**用户为它配过的那台主机**：提交期按 `source` 匹配（直链换了主机就不带），
文件名探测器按它自己的目标主机单独算（只在内存，不进任务选项）。
另外，凭据的摘除时机提前到第二次补头**之前** —— 否则站点规则自己配的 `Authorization`
会被我们注入的那一个挡掉（静默丢失）。

### 验证

- `cargo fmt --check` / `cargo clippy --workspace --all-targets -- -D warnings` 干净；
  `cargo test --workspace` **1293 项全绿**（新增 9：`options` 模块 6 项 + 自定义头到引擎 1 项 +
  凭据归属 2 项）。
- 真机（headless `--port 18961 --no-bt --no-mcp`）：
  - 匹配主机（`127.0.0.1`）的 GET 与探测 HEAD 都收到
    `Authorization: Basic YWxpY2U6cEBzcw==` + `Referer` + `User-Agent: SiteUA/1.0` +
    站点规则自定义头 `X-Token`；任务状态 `completed`；
  - `tasks.json`（0644）里**没有** `Authorization`、没有 base64 凭据串；凭据仍在 0600 的
    `credentials.json` 里；
  - 不匹配主机（`localhost`）只有引擎默认 UA —— 凭据与规则均未跨站泄露；
  - **重启续传**：任务在传输中被 kill，重启后恢复为 `paused`（`source` 落盘），续传时
    慢服务器再次收到带 `Authorization` 的请求 —— 凭据是从凭据表重新推导的，不是从落盘记录里
    读出来的。

### 顺带修一个既有 flake

`control_plane.rs` 的用例打真实外网（`example.com`），而引擎的连接超时是 20 秒、
`BlockingDriver::pause` 又必须 `join` 工作线程 —— 测试的读超时恰好也取 20 秒，两边赛跑，
间歇失败（`read_to_string` panic 于 `WouldBlock`）。在回退版上复现确认是既有 flake 后，
把读超时提到 90 秒（大于引擎的最坏上界：连接 20s + 读 60s）。

### 已知边界（记入 GAP §2 P2）

- 私密窗口未接线：`mdm_contract::Command.private_window` 声明了但运行时从不消费，
  `TaskRecord` 也没有对应字段 —— macOS 侧「私密窗口任务的 cookie/authorization 永不落盘」
  在 Rust 端没有对应实现（当前等价于「全部任务都保留」，与 macOS 非私密窗口一致）。
- 暂停会等传输线程收尾，而 HTTP 请求无法被取消标志打断：网络不通时「暂停」最多卡 20 秒。
- `config.json` 是 0644，而站点规则的自定义头可能含 token。

## 第 14 轮：按主机 Cookie 罐（2026-12-16）

> 对应 GAP C5。上一会话把改动留在快照里未提交、未验证即中断；本轮按纪律先把快照 rsync 到
> git 副本、跑通门禁与单测，确认闭环后才提交推送（commit `f28abd5`）。

### 交付

- **`siphon-runtime::cookie_jar`（新模块）**：移植 macOS `CookieJar.swift`，按**精确主机**
  缓存浏览器扩展带来的 `Cookie`（`a=1; b=2`）。边界与 macOS 同款：host-only 不漏给兄弟子域、
  有界 LRU（200 主机 / 每主机 100 条）、RFC 6265 路径匹配、`secure` 只在 https 发送、过期即丢、
  CRLF 片段一律拒收（防头注入）。落 `cookies.json`，**0600 + 临时文件 + rename + 拒符号链接**
  —— 比 macOS 落 Application Support（默认 0644）严一档。读容错：文件缺失 / 坏 JSON / 符号链接
  都当空罐子，不让一份坏缓存挡住启动。
- **接线**：`add_url` 提交期从 options 的 `Cookie` 头（键名大小写不敏感）按每条输入 URL 的主机
  ingest；提交期 `apply_cookie_credential` 与文件名探测 `fill_server_names` 按**实际目标主机**
  现查现带，走的是与站点凭据同一条理由 —— Cookie 是凭据，不落 0644 的 `tasks.json`，
  重启后由罐子（0600）而非任务记录供给。用户显式给的 Cookie 优先，注入只填空不覆盖。
- **锁边界**：罐子用 `Arc` 放在 `DownloadManager` 的 `inner` 锁**外**，读多写少且写盘在锁外做；
  `start_pending` 在锁内决策时只克隆 `Arc`，提交在锁外查罐子，避免与管理器的锁嵌套
  （第 4 轮 BT 自死锁的同类教训）。

### 验证

- `cargo fmt --all -- --check`、`cargo clippy --workspace --all-targets -- -D warnings` 干净；
  `cargo test --workspace` 全绿。cookie_jar 14 项单测：同主机命中 / 主机隔离 / 端口不算主机 /
  同名覆盖 / 畸形与 CRLF 跳过 / secure 不降级 / 过期丢弃 / 路径边界 / 每主机与全局 LRU /
  0600 / 符号链接不覆盖 / 坏文件容错 / 存读往返 / 清空。
- 补记时发现快照代码有三处**未经门禁**的欠账，均在本轮修复后才推送：两处单测构造 `Cookie`
  漏填 `secure`/`expires_at`（E0063 编译错）、`ingest` 在符号链接场景仍写入内存（与
  `load`/`save_to` 口径不一，抽出 `is_symlink()` 统一判定）、clippy `sort_by` → `sort_by_key`。
  这正是「快照不经验证不推送」纪律的现实依据。

### 已知边界（记入 GAP §3 C5 / §6 P2）

- 本轮只做了引擎能力：`cookie_host_count()` / `clear_cookies()` / `cookie_jar()` 方法已备，
  但**控制面无端点、egui 设置页无「已缓存 Cookie 主机 + 清空」入口**（macOS 在
  `MDMOptionsView+Browser.swift:120-133` 有）。用户暂时看不到缓存主机数，清空只能删文件。
- 私密窗口（第 13 轮边界）若日后接线，Cookie 罐也要跟着按「仅内存、不落盘」处理 —— 当前
  罐子一律落盘，与 macOS 非私密窗口语义一致。

---

## 第 15–19 轮（2026-12-16）：补齐 GAP 的实现层欠账

> 这几轮把 GAP §6 P2 里「实现层可补」的项逐轮落地。每轮独立 fmt/clippy/test 门禁 + 真机验证后
> 推送；跨端契约变化记在 `windows/HANDOFF.md` §9。轮次与提交对应关系：
> 15 → Cookie 罐控制面 + UI（`77907fa..3448dbd`）、16 → 安全契约（`3448dbd..a417a74`）、
> 17 → 事件流（`a417a74..2d28f91`）、18 → Recent 排序（`2d28f91..4990921`）、19 → UI 长尾。

### 第 15 轮：Cookie 罐接入控制面与设置页

- `ConfigView.cookie_hosts`（只读）经 `GET /config` 暴露缓存主机数；`ControlBackend::clear_cookies`
  默认方法 + `set_config` 的动作键 `clearCookies` 清空 —— 动作键走既有 `POST /config`，
  **不新增路由**，OpenAPI 25 路径计数不变。
- egui「站点规则」分节显示「已缓存 Cookie 主机：N」与清空按钮，对齐 macOS
  `MDMOptionsView+Browser.swift:120-133`。`SettingsDialog.cookie_hosts` 只读字段，`reload` 填充，
  `build_config_patch` 天然不下发（不在 ConfigPatch 里）。
- 真机（headless `siphon-rust`，端口 19015）：`/add` 带 `cookies` 后 `cookieHosts` 0→1，
  `cookies.json` 0600，`POST /config {clearCookies:true}` 归零且 notes 正确。

### 第 16 轮：安全契约——config.json 0600 + 私密窗口 Cookie 永不落盘

- `settings::save` 从 `std::fs::write` 改为 0600 临时文件 + rename + 拒符号链接（对齐
  `credentials.rs`）；更新其顶部权限表注释。单测 `#[cfg(unix)]` 验权限与符号链接。
- 私密窗口此前只是 `mdm_contract::Command` 里声明但运行时不消费。本轮：`AddRequest::options`
  读 `raw["private"]`，为真注入控制键 `Siphon.Private=1`；`siphon-core::options` 的
  `CONTROL_OPTION_KEYS` 从 7 扩到 8（该键不会被当 HTTP 头发出）；`add_url` 建 record 时把
  `cookie` 从 `req.options` 摘到 `Inner.private_cookies`（**仅内存，不落盘**），提交期
  `apply_cookie_credential` 按 id 优先注入内存 Cookie，`remove` 即清除。
- **对齐边界**：私密 Cookie 不进持久罐、不落 0644 `tasks.json`（真机验证 cookieHosts=0、
  tasks.json 无 Cookie；普通任务=1）。私密任务的文件名探测不带 Cookie（罐里没有），
  可能拿不到真实文件名，但不会泄露 —— 记为已知边界。
- clippy 修 `tempdir::into_path` 弃用 → `keep()`。

### 第 17 轮：任务生命周期事件流 + 详情事件 tab

- 新增 `siphon-runtime::task_events::TaskEventLog`：容量 200 环形缓冲、`task-events.jsonl`
  **0600 + 拒符号链接**、坏行跳过、按 task 过滤、newest-first。事件形状 `{at, text}` 复用
  `siphon_api::control::EventView`（与 macOS `ProductContract.Event` 同形）。
- `DownloadManager` 持 `Arc<TaskEventLog>`（锁外），在 加入队列 / 开始下载 / 暂停 / 继续 /
  完成 / 失败 / 移除 处 `record_event`。**锁边界**：所有 record 都在 `inner` 锁释放后调用，
  避免与管理器锁嵌套。`stopped` 回调刻意不记（避免与 `pause()` 重复）。
- `TaskView.events: Option<Vec<EventView>>` 仅 `ControlFace::task(id)` 填充，列表 `tasks()`
  为 `None`（避免 payload 膨胀），`view_of` 显式补 `events: None`。egui 详情新增「事件」tab。
- 真机（端口 19017/19018）：详情含「已加入队列 / 开始下载 / 失败」三条且 newest-first，
  列表无 events，重启后仍读到 3 条。**排查记录**：曾误判「重启后丢失」，根因是验证脚本
  取错层级（响应是 `{"ok":true,"task":{...}}`），功能本身正常；期间用真实 JSONL 文件的
  临时集成测试证伪了「open 读取失败」假设，测完即删。

### 第 18 轮：最近下载按完成时间排序 + Windows 契约告知

- 勘察发现做种比 / 上传速度 / 逐连接明细**已在 `TorrentDetail` 契约**（BT 详情），
  任务列表 `TaskView` 不带是设计选择（BT 数据是快照级、不落 TaskRecord），强行塞进列表
  需在 `tasks()` 里逐个查 BT 快照，改动大且语义不佳 —— 不做，记为「逐连接 UI 呈现未做」。
- 真正的缺陷是 `GET /recent`：按 `added` 排序、`finished` 用 `now_ms()`（查询时刻）而非真实
  完成时间。改为按 `completedAt` 倒序、`finished` 用落盘完成时刻（对齐 macOS），
  无完成时间的退回 added。单测构造两条 completedAt 交错记录验证顺序。
- `windows/HANDOFF.md` 追加 §9：15–18 轮控制面 JSON 契约扩展告知（cookieHosts / clearCookies /
  private / events / recent 排序），全部可选字段、旧客户端忽略未知键即可，不阻塞 Windows
  现有开发。

### 第 19 轮：UI 长尾——序列生成器 + 9 套强调色主题

- **序列生成器**（`model.rs::build_sequence`）：模板里 `*` 占位，三种模式 —— 数字
  （起止/步长/补零，方向校验，`saturating_add` 防溢出）、字母（单字符起止）、逗号列表；
  上限 1000。批量对话框加折叠面板「批量序列」，生成即追加到多行列表，所见即所得。
  改为**直接展开成具体链接**（而非花括号模板），绕开生成器语法与 normalizer `{}` 语法并存
  的困惑。`SequenceSpec` 字段用 `String` 存以承载输入中间态（空串 / `"1x"`），解析放
  `build_sequence` 并给具体错误文案。单测 2 项：展开/补零/字母/列表 + 坏模板/反向/上限。
- **主题扩展**（`theme.rs::Accent`）：默认蓝 + 8 套 tint（metro/adwaita/breeze/luna/aero/
  aqua/emerald/琥珀），hue/sat 取自 macOS `ThemeSystem.swift`。强调色系列（accent/hover/
  soft/selected）由 `HsvaGamma` 派生，与 macOS `tinted` 同口径（明度浅 0.78 / 深 0.95）。
  **零侵入接线**：用 egui `Context` 的 data 槽（`Id::unique(IdSalt::new(...))`）传 accent，
  `apply` 写入、`pal()` 读回派生 —— 不改 35 处 `pal()` 调用点。`Accent::Azure` 直接返回
  历史硬编码，老用户升级外观**逐位不变**。偏好 `ui-preferences.json` 加 `accent` 字段，
  `serde(default)` 让老文件回落默认蓝。设置页「外观」加下拉，即时生效 + 落盘。
- **验证**：fmt/clippy/test 全绿（siphon-ui 84 单测）。主题单测：默认蓝逐位一致、每套
  强调色与面板可区分且文字有反差、9 套互不相同、`apply` 写 data 槽能被 `pal` 机制读回
  （无头 `egui::Context`）。**GUI 点验边界**：本机只有 headless 服务，egui 窗口无法在无头
  环境点击，主题切换与序列面板的视觉渲染未做真机截图（如实记录）。
- **评估为不做的项**（记入 GAP）：图片缩略图（`image` crate + 纹理缓存，与「关闭 wgpu 省
  34–73 MB」的体积优先冲突；macOS 用 NSImage 零成本，跨平台无等价 API）；归档/视频对话框、
  debrid、link grabber（外部解码器 unrar/7z/ffmpeg + 站点 API 凭据，重依赖）。

---

## 第 20 轮（2026-12-16）：debrid 解析基座（5 家服务商）

### 交付

- **协议层** `siphon-protocols::debrid`：5 家服务商（Real-Debrid / AllDebrid / Premiumize /
  TorBox / Mega-Debrid）的 `unrestrict_request` / `account_request` 请求构造与
  `parse_unrestrict` / `parse_account` 应答解析，纯逻辑、零新依赖。移植自 macOS
  `Managers/DebridService.swift`（446 行）：各家的端点、Bearer 头、表单字段名、成功判据
  逐一对齐；表单值先解码再按 RFC3986 编一层，避免双重编码。HTTP 状态映射对齐
  （401/403→Unauthorized、429→QuotaExceeded）。6 项单测覆盖 id 往返 / 编码 / 5 家成功与
  错误路径 / 账户 / 路径末段文件名。
- **网络层** `siphon-runtime::debrid_service`：`unrestrict()` / `account()` 用 workspace
  已有的 ureq 发请求（不新增 TLS 栈），token 只在内存参数中传给请求头。
  `target_url` 参数供测试把端点指向本地 mock server。3 项真 socket 测试：Bearer 头与
  表单体确实发出、401 归类为 Unauthorized、空 token 在联网前拒绝。
- **凭据**：`credentials.json` 加 `debrid_tokens`（BTreeMap<providerId,token>），沿用 0600 +
  原子写 + 拒符号链接；`is_empty` / `trimmed` 同步。`POST /config` 的 `debridTokens` 动作键
  整表增量配置（空串 = 清除，未知 id 报 `invalid_params`），`GET /config` 只回
  `debridTokens: [{providerId, secretSet}]`，**从不回显 token**（回环控制面同时服务扩展）。
- **契约层**：`DEBRID_PROVIDERS` 常量（id/展示名/注册页）由 UI 下拉、凭据校验、控制面共用；
  协议层与契约层名单一致性有守卫测试（防漂移）。
- **UI**：设置页新增「网盘解析（Debrid）」分节——5 家各一个密码框（永不回填）、
  「已保存」标记、清除勾选、获取 Token 链接；只提交用户输入或勾选清除的服务商。

### 验证

- fmt / clippy `-D warnings` / `cargo test --workspace` 全绿。
- 真机（headless 端口 19019）：初始 `debridTokens=[]` → 配置两家后 GET /config 只回两条
  `{secretSet:true}` 且响应全文无明文 token → `credentials.json` 为 0600 且含真 token →
  空串清除一家后另一家保留 → 未知 id 返回 `{"ok":false,"code":"invalid_params"}`。

### 已知边界（记入 GAP §6 P2）

- **自动 unrestrict 未接线**：付费链接提交时自动识别托管商并按 token 转直链需要真实
  token 才能端到端验证，本机不具备。`debrid_service::unrestrict()` 已备好，留待有凭据
  环境接 `add_url` 预解析路径。
- **link grabber / 扩展生态不做**：macOS 侧是浏览器扩展（CRX）+ 安装/诊断面板，属平台
  集成；剪贴板监听由扩展完成，非 Rust 端能独立补齐。
- **归档 / 视频对话框不做**：需 unrar/7z/ffmpeg 外部解码器，跨平台重依赖，超出体积优先口径。

---

## 第 21 轮（2026-12-16）：egui i18n 基座

### 交付

- **语言层** `siphon-ui/src/i18n.rs`：`Language {ZhHans, ZhHant, En}` + `from_id` / `label`，
  偏好文件 `ui-preferences.json` 加 `language` 字段（`serde(default)` 老文件回落简体）。
  TSV 来自 `macos/Resources/i18n/`，`include_str!` 内嵌，`OnceLock<HashMap>` 惰性解析，
  零运行时文件 IO、零新依赖（三份共 ~167 KB，与已有图标 152 KB 同量级）。
- **键口径**：`shared/i18n/keys.txt` 的 697 个目录键里，**544 个是中文原文键**（含 15 个
  以「1. 」开头、带点号的长提示），153 个是 `menu.tasks` 这类纯 ASCII 语义键。
  `parse()` **只按「键含 CJK」判定**，不能按点号判定（否则会漏掉那 15 条长提示）；
  语义键不进表，`t("menu.tasks")` 原样返回。中文原文键在 `en.tsv` 中 100% 命中。
- **调用形态**：`t()` / `translate()` 返回 `String`；新增 `ts(key: &'static str) -> &'static str`
  直接返回 TSV 中的静态译文（缺键回退原文），用于替换 `&str` / `&'static str` 位置，
  不改变既有函数签名、不分配；`t_args()` 按序替换 `%@`（参数先 `String` 化，避开
  `String(format:)` 把整数当指针的历史崩溃）。90 处已有译文的 UI 字面量改走 `ts()`，
  覆盖状态标签、列头、按钮、设置页分节、队列与快捷键窗口等。
- **接线**：启动时从偏好恢复语言并 `set_language`；`apply_theme()` 每帧同步
  `state.language`（设置页下拉改状态，下一帧绘制即生效）；保存偏好写回 `language`。
  设置页「界面语言」下拉列三种核心语言，旁注「未翻译的文案保持中文原文」。

### 验证

- 6 项 i18n 单测：语言 id 往返、中文键→英文、缺键回退、`%@` 按序替换、语义键不载入、
  544 个中文目录键 100% 命中；`siphon-ui` 91 单测 + 2 集成测试全绿。
- `cargo test --workspace` / `cargo clippy --workspace --all-targets -- -D warnings` /
  `scripts/verify.sh` 全绿。
- `cargo test --workspace` 首轮出现一次 debrid 真 socket 测试 `Invalid argument (os error 22)`；
  同一测试单独重跑 5/5 通过，随后全量重跑通过，判为既有并行时序 flake（与 i18n 无关，
  记录在此供后续复现）。
- **GUI 点验边界**：本机无图形会话，语言下拉的实际重绘未做截图点验；已通过代码审查确认
  `apply_theme()` 每帧同步 + `ts()` 走全局语言，并由单测覆盖翻译表与列头路径。

### 已知边界（记入 GAP §5 / §6）

- 只内嵌 3 核心语言，不是 macOS 的 92 语种；扩语种需复制对应 TSV 并加 `Language` 变体。
- Rust 端独有的约 484 个中文文案（状态提示、错误说明、debrid / Cookie 等新增分节）不在
  macOS 目录里，未翻译时保持中文原文。全量英文化须走 `tools/i18n/ui-translations.tsv`
  → `write_ui_catalogs.py` → `extract.py` → `sync-shared-i18n.py --apply` 的目录流程，
  会同时影响 macOS 与 Windows 资源，属独立工程。
