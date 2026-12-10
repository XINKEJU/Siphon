# Native Messaging 契约 v1

本文件定义浏览器扩展与 Siphon Native Messaging 网关之间的**稳定线协议**。
Swift 版网关为 `macos/Sources/SiphonNM/main.swift`，Rust 版为
`rust/crates/siphon-nm`。两版必须接受同一组浏览器消息并产生同一组应答形状，
扩展才能零改动复用。契约变更必须同步两版实现与回归测试。

---

## 1. 帧格式

- 平台 Native Messaging 标准：**4 字节小端无符号长度 + UTF-8 JSON 对象**。
- 单帧 JSON 必须是对象；数组、标量、空体均为协议错误，网关退出或忽略。
- 入站 JSON 上限 **4 MiB**（`4 * 1024 * 1024`）；超限帧不解析，网关退出。
- 出站 JSON 上限 **1 MiB**（`1 * 1024 * 1024`）；超限应答不写出。
- `stdin` 到达 EOF 时网关在写完在途应答后退出；浏览器把该退出视为正常关闭。

---

## 2. 令牌来源

- 令牌**不得**经回环 HTTP 传递（`/ping` 无鉴权，泄露即等于交出控制面）。
- 网关优先读环境变量 `SIPHON_LOCAL_API_TOKEN`（仅测试/显式覆盖）。
- 否则从 0600 令牌文件读取；文件必须是普通文件，群/其他权限位必须为零。
- 401 响应触发一次缓存失效与重读，随后重试同一请求一次；旋转令牌无需重启浏览器。
- 发给控制面的鉴权头为 `Authorization: Bearer <token>`。

---

## 3. 消息分发

### 3.1 显式 `type` 消息

| 消息 | 控制面请求 | 应答 |
|---|---|---|
| `{"type":"ping"}` | `GET /ping`（无鉴权） | `{"ok":true,"app":"Siphon"}`；令牌缺失或探测失败见 §5 |
| `{"type":"recent"}` | `GET /recent` | `{"ok":true,"recent":<服务端 recent>}` |
| `{"type":"video",...}` | `POST /browser/video` | 服务端对象原样透传；超时 60 秒 |
| `{"type":"add","url":...}` | `POST /add` | `{"ok":true}` 或 §5 错误 |

`type:"add"` 只转下列字段，避免把扩展私有字段传给控制面：
`url` / `name` / `headers` / `checksum` / `mirrors`（非空数组）。

### 3.2 MDM 风格扁平消息（无 `type`）

按以下顺序判定，命中即止：

1. `hello:true` 或 `rules:true` → `POST /rules`，请求体为**整个原消息**，应答原样透传。
2. `video:true` → `POST /browser/video`，请求体为整个原消息，应答原样透传；超时 60 秒。
3. 存在 `recent` 键 → `GET /recent`。
4. `downloadAct` 为对象 → `POST /act`，请求体为该对象，应答原样透传。
5. `url` 为字符串 → `POST /browser/add`，请求体为整个原消息；空 URL 直接 `refused`。
6. `action == "recent"` → `GET /recent`。
7. 其余 → `{"ok":false,"error":"unknown message"}`。

`rules` 应答字段（由服务端生成，网关不得改写）至少包含
`ok` / `types` / `capture` / `videoIntent`；`capture:false` 时带 `captureOff`。

---

## 4. 启动与并发语义

- 下载类消息（`type:"add"`、扁平 hand-off、`type:"video"`、`video:true`）在控制面返回连接失败（状态 `0`）时可尝试启动应用，然后重试一次；控制/监控类消息（`ping` / `recent` / `downloadAct` / `hello` / `rules`）**不得启动应用**。
- 视频类消息可能等待 yt-dlp 数秒，必须在读循环之外处理，避免阻塞后续浏览器消息；其余消息按到达顺序同步处理。
- 所有应答必须串行写入 stdout，禁止两帧交错。
- `stdin` EOF 后必须等待所有在途视频应答写完再退出。

---

## 5. 失败应答

控制面返回非 200 或响应不是对象时，网关返回：

```json
{"ok":false,"why":"not-running|refused","error":"..."}
```

判定规则：

| 条件 | `why` | `error` |
|---|---|---|
| 状态 `0`（连接失败） | `not-running` | `Siphon 未运行或本地控制接口未开启` |
| 状态 `401` / `403` | `not-running` | `本地令牌无效。请在 Siphon 设置 → 集成 中确认本地控制接口已开启` |
| 状态 `>= 500` | `not-running` | 服务端 `error` 字段，缺失时为 `Siphon 返回 HTTP <status>` |
| 其他状态 | `refused` | 服务端 `error` 字段，缺失时为 `Siphon 返回 HTTP <status>` |

`type:"ping"` 专用失败：探测失败用 `Siphon 未运行或本地控制接口未开启`；
令牌缺失用 `未找到本地令牌文件，请在 Siphon 设置 → 集成 中开启本地控制接口并重新生成令牌`。
两者均为 `{"ok":false,"why":"not-running","error":...}`。

---

## 6. 宿主清单

浏览器只把扩展的 `connectNative("com.xinkeju.siphon")` 路由到本清单声明的
可执行文件；清单写错，扩展就永远连不上。

- 宿主名固定 **`com.xinkeju.siphon`**，扩展硬编码，不可换名。一个宿主名只能指向
  一个网关，因此同机装多版实现时后写者覆盖 `path`。
- Chromium 扩展 ID 固定 **`miekohmodiedgbojhghdcjpoejfgjonl`**（由扩展 `manifest.json`
  的 `key` 钉死）；Firefox 附加组件 ID 为 **`siphon-connector@inkeju.com`**。
- 清单必含 `name` / `description` / `path` / `type:"stdio"`，并按族**二选一**：
  - Chromium：`allowed_origins: ["chrome-extension://miekohmodiedgbojhghdcjpoejfgjonl/"]`
  - Firefox：`allowed_extensions: ["siphon-connector@inkeju.com"]`
  Firefox 拒绝只有 `allowed_origins` 的清单，两族因此必须是不同的文件内容。
- `path` 必须是网关可执行文件的**绝对路径**；Firefox 不接受相对路径。
- 落盘位置：

| 平台 | 位置 |
|---|---|
| macOS | `~/Library/Application Support/<厂商>/NativeMessagingHosts/com.xinkeju.siphon.json` |
| Linux | Chromium 系 `$XDG_CONFIG_HOME/<厂商>/NativeMessagingHosts/`；Gecko 系 `~/.mozilla/native-messaging-hosts/` |
| Windows | `HKCU\Software\<厂商>\NativeMessagingHosts\com.xinkeju.siphon` 的默认值指向清单；清单本体在支持目录：Chromium 用 `com.xinkeju.siphon.json`，Gecko 用 `com.xinkeju.siphon.firefox.json` |

- 覆盖 12 个浏览器：Chrome / Chrome Beta / Chrome Canary / Chromium / Edge / Brave /
  Opera / Vivaldi / Firefox / Zen / LibreWolf / Waterfox。
- **幂等**：`path` 与允许列表都已一致时，不得重写清单或注册表键——浏览器会缓存
  清单，无谓改写会让扩展连接闪断。
- **卸载**必须同时清掉 Windows 注册表键；共用键（Chrome 键、Mozilla 键）只处理一次。
