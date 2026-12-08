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

`Resources/BrowserExtension/` 提供 Manifest V3 扩展源码；App 会把它同步成两个可直接加载的目录：`~/Library/Application Support/Siphon/BrowserExtensions/Chromium`（Chrome / Edge / Brave / Opera / Vivaldi）与 `.../Firefox`（Firefox 系，manifest 已带 `browser_specific_settings`），并额外生成 `SiphonExtension.xpi`。扩展优先走 Native Messaging 网关，令牌由网关从上述 `0600` 文件带外读取；HTTP 回退需在 popup 的「设置」页手动粘贴一次令牌。`/ping` 只做存活探测，任何情况下都不下发令牌。仅绑定回环地址，不监听公网。「自动捕获复制的下载链接」与「启用本地控制接口」两个开关的状态会持久化，重启后自动恢复。

网关同时接受 MDM 的扁平消息（无 `type`）：`hello` / `rules` → `POST /rules`，`recent` → `GET /recent`，`downloadAct` → `POST /act`，下载交接 → `POST /browser/add`（`referrer`、`cookies`/`cookieJar`、`userAgent`、`filename`、`finalUrl`、`size`、`mime`、`post`、`private`、`proxy` 等字段原样转发，App 侧按能力取用）。旧版 `{type:"add"|"ping"|"recent"}` 继续可用。

### 命令行与启动开关

`SiphonCLI` 覆盖 30 个子命令（`add` / `list` / `get` / `status` / `pause` / `resume` / `priority` / `pause-all` / `resume-all` / `remove` / `remove-completed` / `start-queue` / `stop-queue` / `queues` / `config` / `config-set` / `torrents` / `torrent-info` / `torrent-select` / `torrent-rename` / `torrent-recheck` / `video-info` / `api-status` / `schema` …），退出码固定为 0 成功 / 1 用法错误 / 2 无法连接 / 3 API 错误 / 4 鉴权失败：

```bash
export SIPHON_TOKEN=$(cat "$HOME/Library/Application Support/Siphon/local-api-token")
SiphonCLI status
SiphonCLI add https://example.com/file.zip --queue main
SiphonCLI torrents && SiphonCLI torrent-select <id> 1 3 5
SiphonCLI video-info https://www.youtube.com/watch?v=… --quality 1080p
SiphonCLI schema            # 与 REST / MCP 共用的 JSON Schema
```

`GET /schema` 返回同一份版本化契约；所有写请求可带 `Idempotency-Key`，同一键+同一请求体重放首个成功响应，同键不同体返回 `409`。错误响应同时给出 `code`（`invalid_params` / `not_found` / `conflict` / `idempotency_conflict` / `upstream_failure` …）与旧版 `error` 文本。

IDM 式启动开关同样可用（`/` 或 `-` 前缀、大小写不敏感）；第二个实例会把命令交给已运行实例后静默退出：

```bash
open -a Siphon --args /d https://example.com/a.iso /p ~/Downloads /f a.iso
open -a Siphon --args /d https://example.com/a.iso /a   # 仅加入列表，不开始
open -a Siphon --args /s /exit                           # 启动主队列后保存退出
open -a Siphon --args /startup                           # 后台隐藏启动
```

### 各协议公开自测链接

`Resources/TestLinks/siphon-test-links.txt` 收录可直接粘贴到「新建下载」的公开链接，按协议分组；同目录还有 `siphon-test.m3u`（批量列表）、`siphon-test.json`、`siphon-test.meta4`（Metalink）。专用链是把其中的 W3C `dummy.pdf` 按 `AA/ZZ` 等规则编码而来，Magnet 的 infohash 由 WebTorrent 公开的 Sintel torrent 实际算出。

在 macOS 27.2 上通过本地控制接口把 14 类链接喂进真实 App 实测：HTTPS / FTP / 带凭据 SFTP / 迅雷链 / `data:` / `file://` / WebDAV 网关 / IPFS 网关 / HLS（本地与 Apple 公开流）/ DASH / Metalink / M3U 批量全部 `completed` 并校验字节；Magnet 保持 `active`（等待 DHT / peer，属正常）。测试也发现并修掉了两个真实缺陷：`ipfs://CID` 规范化多带尾斜杠导致网关 404；HLS/DASH 把「段数」当「字节数」上报，使 1.4 MB 的流显示成 `180/180`。

需要自备服务端或凭据的协议无法用公开匿名链接覆盖：SMB / NFS / AFP（需本机共享或挂载）、S3（需在「设置 → 协议网关」填密钥）、eD2K（匿名环境无源且未配服务器时明确报 `noSources`）、DRM 与网盘私有协议。公共 IPFS 网关（`ipfs.io`、`dweb.link`、`cloudflare-ipfs.com` 等）在本机网络下均超时，需在设置里换成自己可达的网关。

