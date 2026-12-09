# aria2 JSON-RPC 兼容面契约 v1

> 对外生态契约。来源：`macos/Sources/Siphon/Managers/DownloadStore/Control/Aria2CompatRouter.swift`
> 与 `Aria2CompatMapping.swift`。
>
> **Rust 版不使用 aria2，但必须保留本契约的语义** —— AriaNg / Motrix 等第三方工具按 aria2 JSON-RPC
> 接入 Siphon。若实现漂移，这些工具会**静默失效**（不报错，只是行为不对）。

## 1. 传输层

- 协议：JSON-RPC 2.0 over HTTP POST，绑定 `127.0.0.1`（回环），与本机 REST API 共用端口
  （现有 Swift 版为 `17801`；Rust 版按共存方案取 `18801`，见 DEVELOPMENT.md §4.4）。
- 鉴权：与本机 REST 共用 Bearer token（`LocalAuthToken`）。
- 请求体：`{"jsonrpc":"2.0","id":<any>,"method":"<name>","params":[...]}`。
  `params[0]` 为 `token:<secret>` 时须跳过（aria2 客户端惯例），实现可容忍其存在。
- 响应体：`{"jsonrpc":"2.0","id":<echo>,"result":<...>}` 或
  `{"jsonrpc":"2.0","id":<echo>,"error":{"code":<int>,"message":<string>}}`。

## 2. 暴露的方法（24 个）

> 实现必须接受**全部**下列方法名；`system.listMethods` 返回的列表必须与本表一致。
> **实测为 24 个**（从 `Aria2CompatRouter.swift` 的 `listMethods` 常量逐项提取）。
> 早期文档记录的「33 个」是错的 —— 那个数字把引擎侧对 aria2 进程的调用（`getPeers` / `getTrackers` /
> `setBtTracker` / `setSeedRatio` / `setSeedTime` 等）也算进去了，但它们**不走兼容路由**，见 §7.4。

| 方法 | params | result | 备注 |
|---|---|---|---|
| `aria2.getVersion` | — | `{version, enabledFeatures}` | **`version` 必须报 `"1.37.0"`** —— 客户端据此 gate 功能 |
| `aria2.getSessionInfo` | — | `{sessionId}` | |
| `aria2.getGlobalStat` | — | `{downloadSpeed, uploadSpeed, numActive, numWaiting, numStopped}` | 数值以**字符串**返回 |
| `aria2.getGlobalOption` | — | option 对象 | |
| `aria2.changeGlobalOption` | `[options]` | `"OK"` | |
| `aria2.addUri` | `[uris[], options?]` | gid 字符串 | 见 §4 |
| `aria2.tellStatus` | `[gid, keys?]` | status 对象 | 见 §3；gid 未知时 `error.code = -1` |
| `aria2.tellActive` | `[keys?]` | status 数组 | 仅 `state == active` |
| `aria2.tellWaiting` | `[offset, num, keys?]` | status 数组 | `state == pending \|\| paused`；`offset`/`num` 缺省 `0` / `1000` |
| `aria2.tellStopped` | `[offset, num, keys?]` | status 数组 | `state == completed \|\| error`；缺省同上 |
| `aria2.getFiles` | `[gid]` | file 数组 | 见 §3.2 |
| `aria2.pause` | `[gid]` | gid | |
| `aria2.forcePause` | `[gid]` | gid | 与 `unpause` / `forceUnpause` 同一处理分支 |
| `aria2.unpause` | `[gid]` | gid | |
| `aria2.forceUnpause` | `[gid]` | gid | |
| `aria2.remove` | `[gid]` | gid | 与 `forceRemove` 同一处理分支 |
| `aria2.forceRemove` | `[gid]` | gid | |
| `aria2.pauseAll` | — | `"OK"` | |
| `aria2.unpauseAll` | — | `"OK"` | |
| `aria2.purgeDownloadResult` | — | `"OK"` | |
| `aria2.removeDownloadResult` | `[gid]` | `"OK"` | |
| `aria2.saveSession` | — | `"OK"` | |
| `system.listMethods` | — | 方法名数组 | 必须等于本表的方法名集合 |
| `system.multicall` | `[[[methodName, params...], ...]]` | 结果数组 | 批量调用；任一子调用失败返回该项的 error 对象 |

## 3. status 负载

### 3.1 字段（全部以**字符串**返回 —— aria2 兼容硬要求）

| 字段 | 值 |
|---|---|
| `gid` | 见 §5 |
| `status` | 见 §3.3 |
| `totalLength` | `totalBytes` 的十进制字符串 |
| `completedLength` | `downloadedBytes` |
| `downloadSpeed` | `speedBytesPerSec` |
| `uploadLength` | `uploadedBytes ?? 0` |
| `uploadSpeed` | `uploadSpeedBytesPerSec ?? 0` |
| `connections` | `connectedPeers` |
| `numSeeders` | `connectedPeers`（与 `connections` 同值） |
| `seeder` | `uploadSpeedBytesPerSec != nil ? "true" : "false"` |
| `dir` | destination 的**父目录**路径 |
| `files` | 见 §3.2 |
| `errorCode` | 仅当有错误时出现，固定 `"1"` |
| `errorMessage` | 仅当有错误时出现，取 `errorDescription` |

`keys` 参数非空时，只返回 `keys` 中的字段（`reduce`）；空数组或缺省表示返回全部。

### 3.2 files 负载

单元素数组（HTTP 下载只有一个文件）：

```json
[{"index":"1","path":"<destination 绝对路径>","length":"<totalBytes>",
  "completedLength":"<downloadedBytes>","selected":"true"}]
```

> BT 多文件任务在 Rust 版应按 torrent 的文件列表返回多个元素 —— 现有 Swift 版因为把 BT 交给 aria2，
> 这里只有单文件。Rust 版自行承接 BT 后，此处是**已知的语义扩展点**。

### 3.3 状态映射（`DownloadState` → aria2 `status`）

```
active    → "active"
pending   → "waiting"
paused    → "paused"
completed → "complete"
error     → "error"
removed   → "removed"
```

> 与 `MDMStatus` 五态投影**不同**，不要混用（见 `state-machine.v1.md` §1.1）。

## 4. `aria2.addUri` 选项映射

| aria2 选项 | 处理 |
|---|---|
| `uris[0]` | 主源 URL（走 `URINormalizer` 归一化） |
| `uris[1...]` | 作为 **mirrors** 传入 |
| `header` | `["Name: value", ...]` → 请求头字典；按首个 `:` 分割，两侧 trim；空名丢弃 |
| `referer` | → `Referer` 头（非空时） |
| `user-agent` | → `User-Agent` 头（非空时） |
| `dir` | 目标目录；须做 `~` 展开 |
| `out` | **只取最后一个路径组件** —— 见 §4.1 |

未列出的选项**忽略**（不报错，保持向前兼容）。

### 4.1 `out` 的路径穿越防护（安全要求）

`out` 可能含路径，只能取最后一段，防止远程调用方用 `../../etc/whatever` 走出下载目录：

```
out 以 "/" 结尾        → 忽略（返回 nil）
取 lastPathComponent
结果为空 / "." / ".."  → 忽略（返回 nil）
```

实现 MUST 保留此防护。

## 5. gid 映射（无状态，双向可逆）

```
gid = UUID 去掉连字符后的前 16 个十六进制字符，转大写
```

例：`3F2504E0-4F89-11D3-9A0C-0305E82C3301` → `3F2504E04F8911D3`

- aria2 gid 是 16 位大写十六进制；取 UUID 前 8 字节（碰撞概率约 2⁻⁶⁴）即可。
- **映射必须无状态**：同一任务永远报同一 gid，且能反解回任务，无需会话表。

## 6. 错误码

| code | 含义 |
|---|---|
| `-32602` | 参数非法（如 `addUri` 的第一个参数不是非空 URI 数组） |
| `-1` | 业务错误（gid 找不到、无法入队等） |

## 7. 实现注意事项

1. **不要返回 400/500**：aria2 客户端把 HTTP 错误视为连接失败；业务错误一律走 JSON-RPC `error` 对象。
2. **`getVersion` 的版本号是契约的一部分**，不是实现版本号。
3. **数值必须是字符串**：aria2 的 JSON-RPC 把长度/速度都编码为字符串，客户端依赖这一点。
4. **BT 相关方法**（`getPeers` / `getTrackers` / `setBtTracker` / `setSeedRatio` / `setSeedTime`）
   **不在本兼容面内** —— 现有 Swift 版通过 `Aria2TorrentBackend` 直接调 aria2 进程，未走兼容路由。
   Rust 版若要暴露，需要新增并记录（属于契约扩展，不在 v1 范围）。
