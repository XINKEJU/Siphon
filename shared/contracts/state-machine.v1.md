# Siphon 状态机契约 v1

> 跨平台状态机契约。来源：`macos/Sources/Siphon/Models/DownloadState.swift`、`MDM/ProductStatus.swift`、
> `Managers/DownloadStore/DownloadStore+{Scheduler,TaskActions,EngineCallbacks,Lifecycle}.swift`。
> macOS（Swift）、Windows（C#）、Rust 三端实现 MUST 遵守本文件。

## 1. 两层状态：持久化六态 vs 用户可见五态

Siphon 有**两个**状态枚举，不要混淆：

| 层 | 枚举 | 取值 | 用途 |
|---|---|---|---|
| 持久化 / 引擎 | `DownloadState` | `pending` `active` `paused` `completed` `error` `removed` | 写入 `tasks.json`（见 `task-record.v1.json` 的 `state` 字段） |
| 用户可见 | `MDMStatus` | `queued` `downloading` `stopped` `complete` `error` | 列表与进度窗口只显示这五个 |

引擎内部还有更细的阶段（probing、verifying、merging、stopping），**不进入任何列表，也不持久化**。

### 1.1 六态 → 五态投影（唯一权威映射）

```
pending   → queued
active    → downloading
paused    → stopped
completed → complete
error     → error
removed   → stopped        ← 注意：removed 与 paused 同投影
```

反向映射（`MDMStatus.state`）是**有损的**：`stopped` 只能还原为 `paused`，无法还原 `removed`。
因此**禁止**用五态反推持久化状态 —— 五态只用于显示。

### 1.2 终态判定

- `DownloadState.isTerminal` = `completed` **或** `removed`
- `MDMStatus.isTerminal` = `complete`（**仅** complete）

两者语义不同，实现时不要混用：`removed` 在引擎层是终态，在界面层不是。

## 2. 转移规则

### 2.1 允许的转移

| 从 | 到 | 触发 |
|---|---|---|
| `pending` | `active` | 调度器提交给引擎成功 |
| `pending` | `error` | 调度/提交失败 |
| `pending` | `paused` | 用户暂停；或「仅加入队列」创建 |
| `active` | `paused` | 用户暂停；或被 Boost 任务挤占 |
| `active` | `completed` | 引擎报告完成（含校验和通过） |
| `active` | `error` | 引擎失败 |
| `active` | `pending` | 引擎回调要求重新排队 |
| `paused` | `pending` | 用户继续 / 调度器重新拾取 |
| `error` | `pending` | 用户重试 |
| `completed` | `pending` | 用户重新开始（`completedAt` 必须清空） |
| 任意 | `removed` | 用户移除 |

### 2.2 必须遵守的守卫（防止陈旧索引写入）

这几条是从现有实现里提取的**硬约束**，违反会导致状态错乱：

1. **提交成功后写 `active` 前，必须重新查找索引并确认仍为 `pending`。**
   任务可能在引擎启动期间被暂停或移除，此时不得覆盖：
   ```swift
   guard let finalIndex = tasks.firstIndex(where: { $0.id == id }),
         tasks[finalIndex].state == .pending else { continue }
   ```
2. **写 `error` 前，必须确认当前状态是 `pending` 或 `active`。**
   ```swift
   guard tasks[i].state == .pending || tasks[i].state == .active else { return }
   ```
   已暂停/已移除的任务不得被一次迟到的调度失败改成 `error`。

3. **校验和已失败的任务，不得被引擎回调改成 `completed` 或其他非 error/removed 状态：**
   ```swift
   if checksumFailed.contains(taskID), state != .error, state != .removed { return }
   ```

4. **`removed` 是吸收态**：一旦进入，不得被任何后续回调改回其他状态。

### 2.3 附带副作用

| 转移 | 必须同步做的事 |
|---|---|
| → `completed` | 设 `completedAt = now`；标记下载来源元数据（quarantine / whereFroms）；重定向预览；触发归档解压与后处理；播放完成音；`save()`；发 webhook |
| → `pending` / → `active` | **清空 `completedAt = nil`**（否则重启任务仍留在「最近完成」里） |
| → `error` | 写 `errorDescription`；**必须 `save()`** —— 否则磁盘上仍是 `active`，自动恢复会重试一个已失败的任务 |
| → `completed` / `error` / `removed` | 发任务事件 webhook；写诊断日志 |

`completedAt` 的清空规则来自现有实现注释：「Recent ordering uses completion time, so a re-started task drops out of Recent until it finishes again」。

## 3. 与 `wasActive` 的关系

`TaskRecord.wasActive` 记录保存时任务是否处于 `active`/`pending`（即被应用退出打断，而非用户主动暂停）。
它是**独立的布尔标记**，不参与状态机转移，只用于启动时的中断任务恢复判定。

> 注意：`autoResumeInterrupted` 在 macOS 版默认**关闭**（opt-in）。历史上默认开启导致每次启动都重跑未完成任务
> （例如浏览器拉起应用时用户看到「一打开就下载一堆」）。新实现若要开启，必须同样做成显式选项。

## 4. 平台差异

| 能力 | macOS | Windows | Linux | Rust 版 |
|---|---|---|---|---|
| quarantine / mark-of-the-web | ✅ xattr | ✅  zone identifier | ❌ 无等价物 | 按平台 `cfg` 隔离 |
| whereFroms（Finder「来自何处」） | ✅ | ❌ | ❌ | 仅 macOS |
| 完成提示音 | ✅ | ✅ | ✅ | 三端各自实现 |
| webhook | ✅ | ✅ | ✅ | ✅ |

实现时**不得**在不具备该能力的平台上静默跳过而让上层以为已执行 —— 要么按平台隔离，要么明确记录为未实现。
