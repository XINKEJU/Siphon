# Rust 后端引擎建设路线图

> 口径：2026-12-13 决策——**不动跨端架构**，Rust 端作为独立后端产品，只补自身欠账；
> 不做"Rust 后端 + macOS/Windows 原生前端接线"的重构（`macos/` 与 `windows/` 各自有
> 独立引擎与控制面，共享的只有 `shared/contracts/` 文档）。
> 基准：本文件记录后端自身的能力缺口与进度，与 `GAP-vs-macos.md`（UI 视角）分开。

## 四条线与依赖

| 线 | 内容 | 依赖 | 状态 |
|---|---|---|---|
| 1. 契约字段扩展 | `TaskView` / `ConfigView` / `TorrentDetail` 补齐原生前端需要的数据 | 无（最底层） | 进行中：TaskView、ConfigView 已完成；TorrentDetail 未动 |
| 2. 引擎能力补齐 | HTTP 远端文件名探测、全局限速引擎级令牌桶、上传限速热改、BT 加密 swarm 提示 | 部分依赖契约暴露 | 未开始 |
| 3. 远程控制 HTTPS 配对 | README 明确未实现的大块，需 TLS + 配对协议 | 依赖鉴权/契约稳定 | 未开始 |
| 4. 稳定性与可观测性 | 三平台 CI 矩阵、BT 真机 swarm、错误语义契约测试、安装包 | 独立 | 未开始 |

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
- `addedAt` 来自 `manager.creation_times()`（内存映射，重启丢失），与 `/recent` 同源。
  **刻意不暴露到 TaskView**：重启后变 null 会误导客户端，除非先做持久化。

### 引擎层
- HTTP 引擎远端文件名探测未接（`remote_filename::suggested_name` 需要 `RangeProbe` 实现，
  接上后可从 `Content-Disposition` 拿真名）。
- 全局限速仍是"上层折叠"而非引擎级令牌桶。
- 上传限速运行中修改：librqbit 只有会话级可热改，按任务只在添加时生效（Swift `setUploadLimit`
  降级为会话级）；按任务上传上限热改不支持。
- `add_trackers`：librqbit 无追加 tracker 入口，`SharedOptions.trackers` 只读。
- eD2K 引擎已声明 PerTaskLimit 但热改仍返回 NotSupported（与 HTTP 同一边界）。
- BT 加密 swarm（MSE）退化：librqbit 已知缺口，需在详情提示"该 swarm 可能要求协议加密"。
- DNS 四位（PAC / CustomDns / DoH / DoT）：**已决策不做**（体积优先，PAC 求值需 JS 引擎，
  DoT 需另开 TLS 通道）；`/rules` 的 `proxy.pacUnevaluated` 如实上报退化。

### 平台 / 生态
- 远程控制 HTTPS 配对未实现（阶段 4–5 欠账）。
- 扩展生态未实现。
- 三平台 CI 编译矩阵尚未建立（CI 只有 macos 作业）。
- Windows / Linux 安装包未做。
- BT 真机 swarm 下载验证未做（需真实磁力 + 对端）。

## 安全契约（必须保持）

- `/tasks` 列表**不得**返回 `destination`（本地路径不进列表，浏览器扩展可读到）。
  该约束已在路由出口主动剥离 `destination` 字段兜底，不依赖上游 `ControlBackend` 实现自觉。
- 所有失败响应 `{"ok":false,"code":…,"error":…}`；`code` 与 HTTP 状态同源顶层 `AutomationError`。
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
