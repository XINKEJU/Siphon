# 协议矩阵与边界

> 每个协议由哪个引擎承担、走到哪一步算「已验证」、以及在哪些条件下明确拒绝。
> 返回 [README](../README.md) · 引擎分层见 [ARCHITECTURE.md](ARCHITECTURE.md)

## 协议矩阵

所有输入先经过 `URINormalizer`：专用链解码、网关重写、播放列表展开，产出「URL + 请求头 + 原始协议徽章」。任务层与传输层因此完全解耦 —— 新增一个前端协议只需在适配层加一个 case。

### A. aria2 内核（真实传输）

| 协议 | URI | 说明 |
|---|---|---|
| HTTP / HTTPS | `http:` `https:` | 多连接分段、断点续传、Cookie / 自定义头 |
| FTP | `ftp:` | 被动模式、ASCII/二进制 |
| SFTP | `sftp:` | 本机 aria2 1.37.0 以 libssh2 编译（`Enabled Features: … SFTP`） |
| BitTorrent | `.torrent` / `file://…torrent` | DHT / PEX / WebSeed / 选择性下载；本地种子走 `aria2.addTorrent` |
| Magnet | `magnet:` | `dn=` 推导任务名 |
| Metalink v3 / v4 | `.metalink` `.meta4` | 本地文档走 `aria2.addMetalink` |

### B. Swift 原生引擎

| 协议 | 实现 | 状态 |
|---|---|---|
| HLS `.m3u8` | master/media 播放列表、`EXT-X-KEY` AES-128、`EXT-X-BYTERANGE`、**`EXT-X-MAP` fMP4/CMAF 初始化段** | ✅ TS 与 fMP4 字节流 |
| DASH `.mpd` | SegmentTemplate（`$Number$` / `$RepresentationID$`）、SegmentTimeline、SegmentList，init + segments 有序拼接 | ✅ fMP4 字节流 |
| eD2K `ed2k://` | MD4（RFC 1320 官方向量）、分块哈希、链接解析、**原生客户端 TCP 传输**（eMule 握手、180 KiB 分片请求、服务器找源、下载后 MD4 校验） | ✅ C2C 传输（Kad DHT / 混淆加密 / 信用系统未实现，见本文 eD2K 一节） |

HLS / DASH 共用 `SegmentAssembler`：有界并发、严格有序落盘、按段断点续传、令牌桶限速。

### C. URI 前端（规范化后交给 aria2）

| 协议 | 转换 | 说明 |
|---|---|---|
| 迅雷 / 快车 / QQ旋风 | `thunder://` `flashget://` `qqdl://` → base64 解码出真实 URL | 容忍缺失 padding、`&port` 尾缀、大小写 |
| WebDAV / WebDAVS | `webdav(s)://user:pass@host/path` → `http(s)://…` | 凭据内嵌，由 aria2 做 Basic/Digest |
| IPFS / IPNS | `ipfs://CID/path` → `<网关>/ipfs/CID/path` | 网关可在「设置 → 协议网关」配置；也支持系统 curl 的 `--ipfs-gateway` |
| S3 兼容对象存储 | `s3://bucket/key` → AWS SigV4 预签名 HTTPS URL | AWS S3 / MinIO / R2 / Wasabi / B2；密钥存钥匙串，签名有独立参考向量测试 |

### D. 系统工具桥接（自持、零新增依赖）

| 协议 | 工具 | 说明 |
|---|---|---|
| FTPS / SMB / SMBS | `/usr/bin/curl` | 系统 libcurl 8.7.1 原生支持；`--continue-at -` 续传、`--limit-rate` 限速 |
| TFTP / Gopher / RTSP / DICT / IMAP·POP3·SMTP·LDAP / MQTT | 同上 | 统一归入 `DownloadProtocol.curl` 直通 |
| SCP / rsync | `/usr/bin/scp`、`/usr/bin/rsync` | BatchMode、断点续传、带宽限制 |
| NFS / AFP | `mount_nfs` / `mount_afp` + 复制 + `umount` | 需要本机挂载权限；失败时明确报错而非静默跳过 |

### E. 本地与批量

| 输入 | 实现 | 说明 |
|---|---|---|
| `file://` | Swift 分块复制 | 带进度与限速；aria2 不接受 `file://` 作为下载源 |
| `data:` | RFC 2397 解码 | base64 与百分号编码两种形式 |
| M3U / PLS / ASX / WPL / JSON 数组 / 多行 URL | `PlaylistImporter` 展开为多任务 | 支持 `#EXTINF` 标题、相对路径解析、单次上限 500 条 |

## 未纳入及原因

| 项目 | 原因 |
|---|---|
| eD2K Kad DHT / 混淆加密 / 信用系统 | 需要完整 eMule 栈（UDP DHT 引导、AICH 哈希集、源交换）。客户端 TCP 传输已由 `NativeED2KBackend` 纯 Swift 实现，见本文 eD2K 一节 |
| Usenet / NNTP + NZB + yEnc + PAR2 | 需要 NNTP 订阅账号与 Reed–Solomon 修复实现，属独立子系统 |
| DRM（Widevine / FairPlay / SAMPLE-AES / ClearKey） | 需要许可证服务器与密钥协商，不在通用下载器范围 |
| 网盘私有协议（百度网盘 / 阿里云盘等） | 需账号登录与不断变化的私有签名 API，且不属于公开传输协议 |
| BT v2 / WebTorrent、HTTP/3 | 需要新版 BT 栈（BitTorrent v2 哈希模型）；HTTP/3 可经 URLSession 的 h3 自动协商获得，无 QUIC 内核需求；见 [DESIGN.md](DESIGN.md) 的后续路线 |

> 本机 `aria2c --version` 实测启用 `HTTPS, SFTP, BitTorrent, Metalink`；`curl -V` 实测协议表含 `ftps smb smbs ipfs ipns tftp gopher rtsp …`（不含 sftp/scp，那两者分别由 aria2 与 OpenSSH 承担）。协议声明与实测能力一致。

## 增强能力（借鉴竞品后新增）

| 能力 | 说明 | 来源 |
|---|---|---|
| 动态分段 work-stealing | 协调器按需派发字节区间，慢段在运行时被对半拆分给空闲连接 | FluxDown `segment_coordinator` |
| 任务事件 Webhook | 任务进入完成 / 出错 / 移除终态时 POST JSON（可选 HMAC-SHA256 签名） | FluxDown task-event webhooks |
| 多 CDN 故障转移 | 任务可挂多个镜像 URL，主源失败时依次切换 | FluxDown `multi_cdn` / `route_health` |
| 就地扩容（TrueSize 修正） | 多段下载途中服务器自报总大小变大时延长预分配、追加尾段，已下字节零丢弃（最多 3 次） | FluxDown `MAX_SIZE_EXPANSIONS` |
| MCP Server | 回环 HTTP + JSON-RPC 2.0，暴露 add_download / list_tasks / pause / resume / remove | FluxDown / Gopeed `mcpserver` |
| 自动归类归档 | 按扩展名归入 视频/音乐/图片/文档/压缩包/软件/种子 子目录（可关） | HyperDM `categorizer` |
| 下载弹窗（NDM 式） | 检测到新任务时右下角浮出紧凑面板：实时速度曲线 + 峰值/均值、全部活动任务的总进度/剩余时间、当前任务的分段进度与最近任务切换；默认浮在当前应用之上**不抢焦点**，也可在设置里改为切前台；全部完成后约 4 秒自动收起；⇧⌘D 或菜单栏随时唤起 | NetTransport / NDM 浮窗 |
| 列表批量操作 | ⌘ 点选 / ⇧ 区间 / ⌘A 全选后，选中 2 项以上会浮出批量操作条：暂停、继续、拷贝多条链接、在访达中显示、删除；右键菜单作用于**整组选择**；删除前统一确认（删文件 / 仅移出列表）；侧边详情列切换为多选汇总（总大小、已下载、状态分布）；「任务」菜单另有 ⌃⌘P / ⌃⌘R / ⇧⌘C 快捷键 | Motrix / NDM / aria2 GUI |
| PAC 代理判定 | 读系统 PAC/代理设置，用 JavaScriptCore 执行 `FindProxyForURL`，按主机选代理（回环直连） | FluxDown `pac_js` |
| macOS 系统集成 | Dock 真实进度条与右键菜单、菜单栏左键下载面板（每任务进度/暂停）+ 右键菜单、⌥⌘D 全局显示/隐藏、通知动作、空格 Quick Look、拖出文件、废纸篓删除、Finder「来自何处」、服务菜单、断网自动暂停、2 MB 轮转诊断日志（详见 [UI.md](UI.md) 的 macOS 深度适配） | 原生 AppKit + Motrix/gopeed 的桌面经验 |

---

## eD2K：已实现什么、边界在哪

**已实现且经端到端测试验证**：纯 Swift MD4（RFC 1320，7/7 官方向量通过）、eD2K 分块哈希（9,728,000 字节分块）、流式哈希、`ed2k://` 链接解析（文件名/大小/哈希/sources），以及 **`NativeED2KBackend` 真实客户端 TCP 传输**：

1. HELLO + eMule info 握手，读 HELLOANSWER
2. STARTUPLOADREQ → ACCEPTUPLOADREQ 排队握手
3. REQUESTPARTS / SENDINGPART 按 180 KiB 块拉取，按绝对偏移写入
4. 下载完成后按链接内 eD2K 哈希校验，对端谎报数据不会产生"假成功"

找源路径：链接自带 `|sources,host:port|` 优先；无内嵌源时向配置的 eD2K 服务器发 OP_GETSOURCES（设置里可配服务器列表）。

**明确不做**：Kad UDP DHT 引导、协议混淆/加密、AICH 哈希集、源交换（peer ↔ peer）、信用系统 —— 这些需要活跃 P2P 网络与完整 eMule 栈。链接无源且未配服务器时明确报 `noSources`，不会挂起或伪造进度。

## eD2K 的已知边界与测试

- E2E 测试（`macos/Tests/ED2KNativeTests`）用本地模拟 peer 走完整握手→分片→校验链路，覆盖取消与对端中途断连。
- 传输走专用非协作队列 + 令牌桶，限速与其他引擎一致。
- 混合哈希（eMule AICH）与 no-source 网络环境属于运行时外部条件，不在自动化测试范围内。

---

## HLS / DASH 的已知边界

- **HLS**：TS 播放列表输出按序拼接的 MPEG-TS；带 `EXT-X-MAP` 的 fMP4/CMAF 播放列表会先写入初始化段再按序写入 moof/mdat 分片（初始化段不参与 AES 解密，IV 序号相应偏移）。输出是有效 fragmented-MP4 字节流，不是带扁平 `moov` 的通用单文件 MP4。
- **DASH**：输出为 `init + segments` 的 fMP4 字节流；`DASHEngine.flatten` 内置 AVFoundation 无损导出（passthrough，无重编码），自动转成带扁平 `moov` 的通用单文件 MP4，无 ffmpeg 依赖。
- **DRM**（Widevine / FairPlay / ClearKey 等）不在范围内。
- **直播流**：无 `EXT-X-ENDLIST` 的 HLS 播放列表由 `HLSEngine.startLivePoll` 持续轮询录制新段（动态 MPD 同理按快照 + 手动刷新处理；持续录制 DASH 暂未做）。
- HLS 转通用单文件 MP4 仍需重封装：若捆绑了 `ffmpeg` 可在落盘后加一步 `-c copy` 重封装以获得最佳兼容性（DASH 无此需要，见上）。

## 从网页里认出清单

网页里的流不是靠地址猜的。扩展在 `onResponseStarted` 上按 `Content-Type` 分类（`mpegurl` → HLS，`dash+xml` → DASH，`video/*` / `audio/*` → 单文件），地址扩展名只在响应没有类型时兜底——现代播放器的清单常常写作 `/playlist?token=…`，任何扩展名匹配都抓不到。三条硬性排除：

- **分片不是媒体**：`video/mp2t`、`video/iso.segment`、`audio/iso.segment`，以及 `.ts` / `.m4s` / `.m4f` / `.cmf*` 一律不入列表；同目录下已有清单时，该目录里的文件也按分片处理。
- **byte-range 片段不是媒体**：`206`、带 `Content-Range`、地址带 `range=` 的响应都跳过，除非它是 `<video>` 自己的请求（`type=media`）。
- **疑似清单要读一眼**：类型是纯文本 / 无类型 / `octet-stream` / XML 的小响应先记为「可能是清单」，只在用户真的点了浮钮且没有已知清单时取前 4 KB 判断 `#EXTM3U` / `<MPD`，确认后才入列表。

清单按帧记录，浮钮取该帧加载最早的那一条——master 播放列表先于其变体加载，取最新往往只拿到一个码率。播放器用 `blob:` 播放（MSE）时线上全是分片，没有任何地址能命名媒体，此时扩展把视频自己的页面地址交给 App，由 yt-dlp 解析（见 [API.md](API.md) 的 `/browser/video`）。
