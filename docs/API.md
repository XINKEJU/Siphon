# 本地控制接口

> REST / MCP / CLI / 浏览器扩展四条通道的鉴权、契约与实测链接。
> 返回 [README](../README.md) · 架构与并发约定见 [ARCHITECTURE.md](ARCHITECTURE.md)


设置 → 集成 → 开启后监听 `127.0.0.1:17801`。除 `GET /ping` 外所有请求需带每安装随机令牌（设置页可复制/轮换，存于 `~/Library/Application Support/Siphon/local-api-token`，目录 `0700` / 文件 `0600`；不用登录钥匙串，避免 ad-hoc 签名每次重建都触发钥匙串授权弹窗）：

```bash
TOKEN=$(cat "$HOME/Library/Application Support/Siphon/local-api-token")

curl -X POST http://127.0.0.1:17801/add \
     -H 'Content-Type: application/json' \
     -H "Authorization: Bearer $TOKEN" \
     -d '{"url":"https://example.com/file.zip"}'

curl http://127.0.0.1:17801/ping   # 免鉴权；只返回 {"ok":true,"app":"Siphon"}
```

鉴权原因：仅绑定回环挡不住浏览器里的网页——任意网页都能向 `127.0.0.1` 发跨站 POST（简单请求无需预检），旧版响应还带 `Access-Control-Allow-Origin: *`，网页可直接读回任务列表（任务 URL 可能内嵌凭据）。现在响应不带 CORS 头、接口要求 Bearer 令牌，两条路都封死。MCP 服务（`17802`）同样要求 Bearer 令牌；aria2 RPC（`6800`）以 `--rpc-secret` 保护，每条 RPC 前置 `token:` 参数。

aria2 会话持久化：启动即带 `--save-session`（每 30 秒落盘），退出时 SIGTERM 优雅停止并同步写盘；重启后以 `--input-file` + `--deferred-input` 重载，Siphon 按源 URL / 磁力 BTIH 把 aria2 内的既有下载重新认领到任务上，配对的旧任务恢复为暂停态，未配对的留在 aria2 里静默暂停。

`macos/Resources/BrowserExtension/` 提供 Manifest V3 扩展源码；App 会把它同步成两个可直接加载的目录：`~/Library/Application Support/Siphon/BrowserExtensions/Chromium`（Chrome / Edge / Brave / Opera / Vivaldi）与 `.../Firefox`（Firefox 系，manifest 已带 `browser_specific_settings`），并额外生成 `SiphonExtension.xpi`。扩展优先走 Native Messaging 网关，令牌由网关从上述 `0600` 文件带外读取；HTTP 回退需在 popup 的「设置」页手动粘贴一次令牌。`/ping` 只做存活探测，任何情况下都不下发令牌。仅绑定回环地址，不监听公网。「自动捕获复制的下载链接」与「启用本地控制接口」两个开关的状态会持久化，重启后自动恢复。

网关同时接受 MDM 的扁平消息（无 `type`）：`hello` / `rules` → `POST /rules`，`recent` → `GET /recent`，`downloadAct` → `POST /act`，下载交接 → `POST /browser/add`（`referrer`、`cookies`/`cookieJar`、`userAgent`、`filename`、`finalUrl`、`size`、`mime`、`post`、`private`、`proxy` 等字段原样转发，App 侧按能力取用）。旧版 `{type:"add"|"ping"|"recent"}` 继续可用。

网页视频用单独一类消息，因为播放器常常不给出可下载的地址：

```http
POST /browser/video
{"video": true, "url": "https://www.youtube.com/watch?v=…", "src": "",
 "title": "…", "referrer": "…", "cookieJar": [...], "private": false}
→ {"ok": true, "via": "yt-dlp", "count": 1}
→ {"ok": false, "why": "no-ytdlp", "error": "未安装 yt-dlp（brew install yt-dlp）"}
```

`url` 是视频自己的页面（不是它被播放所在的信息流 / 频道页），`src` 是 `<video>` 自己的直链（若有）。App 优先用 yt-dlp 解析页面并合并音视频，失败时用 `src` 直链兜底；两者都不可用时按 `why` 回报：`no-ytdlp`（二进制缺失）、`unresolved`（页面里没有可解析的媒体）、`drm`（受保护）、`refused`（缺 URL）。该路径不受 `knownHosts` 白名单与「自动解析视频站」开关约束——按一次浮钮就是一次明确请求。网关对此类消息异步处理，一次慢解析不会阻塞其他浏览器消息。

嗅探结果由弹窗列出，媒体类型按响应分类：清单（HLS / DASH）优先于分片，分片与 byte-range 片段从不入列表。清单的地址可以完全没有扩展名（`/playlist?token=…`），所以判定以 `Content-Type` 为准、扩展名只作兜底。

### aria2 兼容端点与 API 自描述

同一端口对外提供一个 aria2 协议的 JSON-RPC 端点，供 AriaNg、Motrix 的 Web 扩展与既有 aria2 脚本直接使用——不必先装 aria2：

```bash
curl -X POST http://127.0.0.1:17801/jsonrpc \
     -H "Authorization: Bearer $TOKEN" \
     -d '{"jsonrpc":"2.0","id":"1","method":"aria2.addUri",
          "params":[["https://example.com/a.iso"],{"out":"a.iso"}]}'
→ {"jsonrpc":"2.0","id":"1","result":"A1B2C3D4E5F60718"}
```

实现范围：`addUri` / `tellStatus` / `tellActive` / `tellWaiting` / `tellStopped` / `getFiles` / `pause` / `forcePause` / `unpause` / `forceUnpause` / `remove` / `forceRemove` / `pauseAll` / `unpauseAll` / `purgeDownloadResult` / `removeDownloadResult` / `getGlobalStat` / `getGlobalOption` / `changeGlobalOption` / `getVersion` / `getSessionInfo` / `saveSession`，外加 `system.multicall` 与 `system.listMethods`。`system.multicall` 的返回形状与 aria2 一致（每个结果包一层数组）。

三条约定：

- **gid 由任务 UUID 前 16 位十六进制派生**（大写），无会话表即可反查，重启后仍稳定。
- **`out` 只保留最后一段文件名**：远程调用者不能用 `../../etc/x` 跳出下载目录。`header`（`"Name: value"` 数组）、`referer`、`user-agent` 翻译成引擎认识的请求头。
- **没实现的就报没实现**：BT 专用方法（`addTorrent` 等）返回 `-32601`，而不是返回一个看似成功的空结果。`split` / `max-connection-per-server` 被接受但忽略——连接数由引擎自己的 `SegmentAdvisor` 决定，谎报一个数字只会误导客户端。

API 自描述有两个入口：`GET /schema` 是项目自己的版本化命令契约（CLI / MCP / 远程客户端共用），`GET /openapi.json` 是标准 OpenAPI 3.1 描述（25 条已实现路径、bearer 认证、请求体 schema），用来生成 SDK 或让 AI 客户端自发现能力。`verify.sh` 断言 OpenAPI 里声明的每条路径在 `RESTRouter` 中确有对应分支，避免文档漂移。

### 命令行与启动开关

`SiphonCLI` 覆盖 27 条命令分支（`get`/`info`、`remove`/`delete`、`pause`/`resume`、`start`/`stop`、`--version`/`-v` 等别名共用分支）（`add` / `list` / `get` / `status` / `pause` / `resume` / `priority` / `pause-all` / `resume-all` / `remove` / `remove-completed` / `start-queue` / `stop-queue` / `queues` / `config` / `config-set` / `torrents` / `torrent-info` / `torrent-select` / `torrent-recheck` / `video-info` / `api-status` / `schema` …），退出码固定为 0 成功 / 1 用法错误 / 2 无法连接 / 3 API 错误 / 4 鉴权失败：

```bash
export SIPHON_TOKEN=$(cat "$HOME/Library/Application Support/Siphon/local-api-token")
SiphonCLI status
SiphonCLI add https://example.com/file.zip --queue main
SiphonCLI torrents && SiphonCLI torrent-select <id> 1 3 5
SiphonCLI video-info https://www.youtube.com/watch?v=… --quality 1080p
SiphonCLI schema            # 与 REST / MCP 共用的 JSON Schema
```

`GET /schema` 返回同一份版本化契约；所有写请求可带 `Idempotency-Key`，同一键+同一请求体重放首个成功响应，同键不同体返回 `409`。

每个失败响应都是 `{"ok":false,"code":…,"error":…}`，`code` 与 HTTP 状态行来自同一张表（`AutomationError`）：`invalid_params` 400 / `unauthorized` 401 / `forbidden` 403 / `not_found` 404 / `conflict` 409 / `idempotency_conflict` 409 / `upstream_failure` 502 / `internal_error` 500。`error` 保留旧版可读文本，老客户端不受影响。

IDM 式启动开关同样可用（`/` 或 `-` 前缀、大小写不敏感）；第二个实例会把命令交给已运行实例后静默退出：

```bash
open -a Siphon --args /d https://example.com/a.iso /p ~/Downloads /f a.iso
open -a Siphon --args /d https://example.com/a.iso /a   # 仅加入列表，不开始
open -a Siphon --args /s /exit                           # 启动主队列后保存退出
open -a Siphon --args /startup                           # 后台隐藏启动
```

### 各协议公开自测链接

`macos/Resources/TestLinks/siphon-test-links.txt` 收录可直接粘贴到「新建下载」的公开链接，按协议分组；同目录还有 `siphon-test.m3u`（批量列表）、`siphon-test.json`、`siphon-test.meta4`（Metalink）。专用链是把其中的 W3C `dummy.pdf` 按 `AA/ZZ` 等规则编码而来，Magnet 的 infohash 由 WebTorrent 公开的 Sintel torrent 实际算出。

在 macOS 27.2 上通过本地控制接口把 14 类链接喂进真实 App 实测：HTTPS / FTP / 带凭据 SFTP / 迅雷链 / `data:` / `file://` / WebDAV 网关 / IPFS 网关 / HLS（本地与 Apple 公开流）/ DASH / Metalink / M3U 批量全部 `completed` 并校验字节；Magnet 保持 `active`（等待 DHT / peer，属正常）。测试也发现并修掉了两个真实缺陷：`ipfs://CID` 规范化多带尾斜杠导致网关 404；HLS/DASH 把「段数」当「字节数」上报，使 1.4 MB 的流显示成 `180/180`。

需要自备服务端或凭据的协议无法用公开匿名链接覆盖：SMB / NFS / AFP（需本机共享或挂载）、S3（需在「设置 → 协议网关」填密钥）、eD2K（匿名环境无源且未配服务器时明确报 `noSources`）、DRM 与网盘私有协议。公共 IPFS 网关（`ipfs.io`、`dweb.link`、`cloudflare-ipfs.com` 等）在本机网络下均超时，需在设置里换成自己可达的网关。

