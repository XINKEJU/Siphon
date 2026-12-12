# 自动化契约 v1：校验与幂等

本文件固化 CLI / REST / MCP / 浏览器扩展共用的一份**命令契约**的两件运行时语义：
请求体校验与 `Idempotency-Key` 幂等。对应实现：

- Swift：`macos/Sources/Siphon/Automation/AutomationSchema.swift`、
  `Automation/AutomationIdempotency.swift`、`Automation/AutomationService.swift`、
  `BrowserExtension/NativeMessagingServer+HTTPProtocol.swift`。
- Rust：`rust/crates/siphon-api/src/schema.rs`、`idempotency.rs`、
  `control_server.rs`、`rust/crates/siphon-app/src/boot.rs`。

契约版本与产品版本无关：`1.0.0` 的二进制也讲 `1.0.0` 的契约。
契约变更必须同步两版实现与回归测试。

---

## 1. 命令 schema（`/schema`）

`GET /schema` 返回版本化 JSON Schema（draft 2020-12），至少包含：

- `version`：契约版本（当前 `1.0.0`）。
- `acts`：可被 `/act` 执行的动作清单。
- `mcpTools`：MCP 暴露的工具名清单。
- `configKeys` / `conflictPolicies`：配置键与冲突策略枚举。
- `definitions`：请求体形状。至少要有
  `add` / `taskID` / `listQuery` / `priority` / `queueAction` / `config` /
  `torrentSelect` / `videoInfo` / `speedLimit`。不再提供 `torrentRename`：
  aria2 无单文件重命名 RPC，该动作已从 CLI、REST 与两端 schema 一并移除。

**防漂移硬性要求**：`acts` / `mcpTools` / `configKeys` 必须由代码实现引用生成，
不得手抄常量表；定义里的枚举必须与解析逻辑一致。任一侧漂移，绑定测试必须失败。

- Swift 的 `taskID` / `torrentSelect.id` 用 `format:"uuid"`；
  Rust 的任务 id 形如 `{millis:x}-{seq:x}`，改用 `minLength:1`。
  这是**唯一**被允许的形态差异，两版各自的测试必须锁住自己那一种。

### 1.1 校验器语义

`validate(value, schema, path)` 对本文档实际用到的 JSON Schema 子集做轻量校验：

| 关键字 | 处理 |
|---|---|
| `type` | `object` / `string` / `integer` / `boolean` / `array`；类型不符报错 |
| `required` | 缺失键 → `<path>.<key> is required` |
| `additionalProperties:false` | 未声明键 → `<path>.<key> is not allowed` |
| `properties` | 逐键递归，错误路径带前缀（如 `.url`、`.indexes[1]`） |
| `minLength` | 字符数（Unicode 标量）不足报错 |
| `format` | `uri` 要求带 scheme；`uuid` 要求 `8-4-4-4-12` hex |
| `enum` | 不在枚举内 → `<path> must be one of a, b, c` |
| `minimum` / `maximum` | 整数边界（含端点） |
| `items` | 数组逐项递归 |

文档未用到的关键字一律忽略（与 Swift 一致）。校验器**不得**引入完整 JSON Schema
依赖 —— 契约面只有这一份文档，递归实现远小于第三方 crate 的体积与依赖代价。

---

## 2. `Idempotency-Key` 幂等

适用范围：控制面的 **REST POST**（`/add` / `/act` / `/browser/*` 等返回
`ok` 字段的路由）。GET 与非 POST 一律忽略该头；key 为空或缺失时等同未启用。
`/jsonrpc` 虽同端口，但其应答无 `ok` 字段、幂等由 JSON-RPC `id` 保证，
**不走本层录制**（见 §2 末）。

请求指纹固定为：

```
requestHash = SHA256( "<METHOD> <path>\n<body>" )
```

其中 `<path>` 去掉 query，`<body>` 是原始 UTF-8 字节。同一 key 的判定：

| 情形 | 处理 | HTTP |
|---|---|---|
| key 未见 | 正常执行，成功后缓存应答 | 正常 |
| 同 key + 同指纹 | 回放首次成功应答，**不重复执行** | 200 |
| 同 key + 不同指纹 | 拒绝，回 `idempotency_conflict` | 409 |
| 其他 key | 互不干扰 | 正常 |

失败应答（`ok:false`）**不缓存**：客户端修正请求后可用同一 key 重试。
JSON-RPC 的应答无 `ok` 字段，不由本层录制（幂等由 RPC `id` 保证）。

错误应答形状固定为：

```json
{"ok":false,"code":"idempotency_conflict","error":"Idempotency key already used with a different request"}
```

缓存上限 **256** 条，超出按写入顺序淘汰最旧记录。Swift 用 `principal:"loopback"`
单命名空间；Rust 的缓存绑定单个回环服务实例，principal 同为 `"loopback"`。

持久化：Swift 写 `automation-idempotency.json` 到数据目录；Rust 同样在数据目录
维护该文件（`0600`，原子 rename），启动时加载，每次录制后回写。坏文件一律忽略
——幂等只是重试优化，绝不能阻断启动。

---

## 3. 绑定测试

- Rust：`rust/crates/siphon-api/tests/automation_contract.rs` 必须 `include_str!`
  本文件，断言版本号、两份定义的存在、错误码与错误文案；改动本文即重新编译校验。
- 幂等三态（回放 / 冲突 / 新 key）必须在真 socket 上有端到端测试，并用计数后端
  断言「回放与冲突不再执行业务」。
