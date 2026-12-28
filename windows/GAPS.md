# Siphon Windows 剩余差距与对齐计划

> 建立日期：2026-12-11
> 审计方式：静态代码审计（逐项读 `windows/src/**`），**以「有无真实调用点」为准**，
> 不以「文件存在」或「能力已注册」为准。上一次 [PORTING-AUDIT.md](PORTING-AUDIT.md) 的
> 95/1/0 统计因此偏高：多个模块只有 `IFeatureService` 注册（CLI `feature` 能调），
> 但下载主流程从不调用，用户界面上也没有入口。
>
> 状态图例：`TODO` 未开始 / `WIP` 实现中 / `DONE` 已实现并验证 / `WONTFIX` 明确不做（附理由）

---

## 0. 审计口径

三项判定标准，缺一不算「已实现」：

1. **有消费点**：配置字段被引擎/管理器读取，且该路径在真实下载流程里可达；
2. **有入口**：用户能在主界面或设置页触发（只有 CLI `feature` 不算，因为普通用户不会用）；
3. **有效果**：改动会产生可观察的行为差异（日志、网络、文件、界面）。

按此口径，本轮共 20 项差距，分五组。

---

## 1. 代理链路（A 组）

| ID | 问题 | 证据 | 目标实现 | 验收 |
|---|---|---|---|---|
| G01 | 代理认证对 .NET 引擎无效 | `NativeHttpEngine.cs:372`、`SegmentHttpEngine.cs:709` 用 `new WebProxy(proxyUri)`，`WebProxy(Uri)` 的 `Credentials` 为 null，`SocketsHttpHandler` 不会发 `Proxy-Authorization`；而设置页允许填用户名/口令（`OptionsWindow.xaml.cs:2004` 把 `user:pass@` 拼进 URL） | 新增 `SystemProxy.CreateWebProxy(url)`：剥离 userinfo 构造地址，解析出 `NetworkCredential` 赋给 `Credentials`；两个引擎改用它 | 起一个需要 407 的代理，填错口令任务失败、填对口令成功；HTTP 与 SOCKS5 各测一次 |
| G02 | HLS/DASH 完全绕过代理 | `StreamingEngine.cs:26` 与 `DashSupport.cs:399` 是 `static readonly HttpClient`，`CreateHandler()` 未传 proxy | 新增 `ProxyHttpScope`（`AsyncLocal<HttpClient?>`），下载入口按 URL 解析代理并压入作用域；两处静态字段改为属性：`ProxyHttpScope.Active ?? 默认客户端` | manual 死代理下 HLS/DASH 任务连接被拒；真实代理下成功 |
| G03 | 系统 curl 引擎无代理 | `SystemCurlEngine.cs` 只加了 `--interface`（228/344 行），无 `--proxy` | 加 `ProxyRouter`/`GlobalProxy.ResolveStatic` 求值，命中则追加 `--proxy <url>`（curl 原生支持 socks5） | `--proxy` 出现在命令行（日志可查）；死代理下 curl 任务失败 |
| G04 | 多镜像故障转移不覆盖 aria2 | `EngineRouter` 只对 native/segment 套 `MirrorFailoverEngine` | aria2 支持同一任务多 URI：`aria2.addUri([main, mirror...])`，由 aria2 自行回退；BT 仍单种子 | 磁力/HTTP 走 aria2 时命令行含多个 URI；主地址 404 时仍完成 |

## 2. 队列（B 组）

| ID | 问题 | 证据 | 目标实现 | 验收 |
|---|---|---|---|---|
| G05 | 无队列层级（A4） | `DownloadTask.Queue` 是 `string`，`QueuePolicy` 无 parent 字段；主界面队列导航是扁平 `foreach` | `SiphonConfig.QueueParents`（子 → 父映射）+ `QueueTree` 解析（防环）；`/queues` 返回 tree；主界面队列导航按层级缩进渲染 | 设 `BT/电影` 后导航显示两层；删除父队列时子队列上提 |
| G06 | 无每队列配额（C6） | `QueuePolicy` 只有 Mode/MaxConcurrent/WindowStart/Stop，配额只有全局 `HourlyQuota` | `QueuePolicy.HourlyQuota`；`Automation` 按队列累计新增字节，超限只暂停该队列任务 | 队列 A 配额 1MB 用尽后 A 暂停、B 不受影响 |

## 3. DNS（C 组）

| ID | 问题 | 证据 | 目标实现 | 验收 |
|---|---|---|---|---|
| G07 | 自定义 DNS 不参与下载 | `DnsResolver` 只在设置页「查询」按钮调用（`OptionsWindow.xaml.cs:2258`），下载解析走系统 DNS；配置里无 dns 字段 | 新增 `DnsMode`/`DnsEndpoint`/`DnsFallbackToSystem`；`OutboundBinding.CreateHandler` 的 `ConnectCallback` 里先自行解析（DoH/DoT）再连 IP；系统 DNS 作为回退 | 设一个不可达 DoH：回退系统 DNS 仍能下载；设有效 DoH：抓包/日志显示解析走 DoH 端点 |

## 4. 后端已写、无入口（D 组）

| ID | 功能 | 现状 | 目标实现 | 验收 |
|---|---|---|---|---|
| G08 | 远程 HTTPS 控制与配对（D11） | `RemoteControl.cs` 完整（自签证书、8 位配对码、Web 控制台、`remote-start/stop/status`），设置页/主界面/CLI 帮助零入口 | 设置页新增「远程控制」页：开关、端口、地址、指纹、配对码复制、已配对设备列表与吊销 | 开关后 LAN 内浏览器可打开控制台并配对 |
| G09 | 网盘直链解析 | `SiteAdapters.cs` 有 GDrive/MediaFire/RapidGator/Dropbox/OneDrive，能力名 `site-resolve`，无任何引擎调用 | `DownloadManager.Add` 在 HTTP(S) 且已知站点时先 `SiteResolution`，取直链再入队；失败回落原 URL | 粘贴分享链接能下到真实文件（无凭据站点给出可诊断错误） |
| G10 | ZIP 内单文件 | `RemoteZip.cs` 有 `remote-zip-list/extract` 能力，UI 无 | 主界面「打开远程 ZIP」对话框：列条目、选一个下载 | 列出条目并成功解出单文件 |
| G11 | 端口映射 | `PortMapper.cs` 有 UPnP/NAT-PMP，只挂 feature | 设置页网络页加「端口映射」卡片（探测网关、映射/取消、列表）；BT 监听端口没被映射时提示 | 有 UPnP 网关时映射成功并出现在列表 |
| G12 | 预览服务器 | `PreviewServer.cs` 有 `preview-start/stop`，主界面无 | 任务右键「边下边看」：已完成/下载中的视频起本地 HTTP 预览并打开 | 浏览器能播放正在下载的 mp4 |
| G13 | 插件系统 | `PluginHost.cs` 有 `plugin-*` 能力，设置页无插件页 | 设置页新增「插件」页：列出、启用/禁用、安装目录、示例 | 装一个示例插件后可被列出与禁用 |
| G14 | 每任务代理 | `AddOptions.Proxy` 与 CLI `--proxy` 有，任务属性窗口无 | 任务属性对话框加代理输入（留空=跟随全局） | 单任务代理覆盖全局，其他任务仍走全局 |

## 5. 清理（E 组）

| ID | 项目 | 说明 |
|---|---|---|
| G15 | 过期标注 | 网络页三条「PAC / 代理路由 / 多网卡 / 多 CDN」、CLI 页「D10 六个子命令」、关于页「Authenticode 未实现」——均已实现，标注必须删 |
| G16 | 死字段 | `SiphonConfig.CompletionAction2`（0 引用）、`RtcWakeTimer` 外的 `MdxpBridge`（0 引用）保留但要标注用途或删除 |

## 6. 明确不做（WONTFIX）

| ID | 项目 | 理由 |
|---|---|---|
| W1 | MSIX 打包 | 需求明确不需要；交付物为 MSI，安装 / 升级 / 卸载已在本机实测通过（见 REGRESSION.md 第 8 节） |
| W2 | DRM 解密 | 需 Widevine/FairPlay CDM，法律与实现成本都不成立；遇到 `ContentProtection`/`SAMPLE-AES` 明确拒绝 |
| W3 | Liquid Glass 折射 | 需 macOS 系统合成器；Windows 无公开等价 API，glass 材质用亚克力 + 高光近似 |
| W4 | eD2k Kad DHT | 需完整 Kademlia 实现；当前只支持 eD2k 服务器与链接解析，凭哈希寻源明确报错 |

---

## 7. 进度

| ID | 状态 | 实现位置 | 验收记录 |
|---|---|---|---|
| G01 | DONE | `SystemProxy.CreateWebProxy`；`NativeHttpEngine` / `SegmentHttpEngine` 改用它 | 单测级：`WebProxy.Credentials` 非空；日志出现"通过需要认证的代理" |
| G02 | DONE | 新增 `ProxyHttpScope`（AsyncLocal）；`StreamingEngine` / `DashSupportHttpClient` 改属性 | 作用域外仍用默认连接池，作用域内释放后不残留代理连接 |
| G03 | DONE | `SystemCurlEngine` 下载与探测均追加 `--proxy` | 命令行含 `--proxy <url>`（curl 支持 socks5） |
| G04 | DONE | `Aria2Bootstrap.AddUriAsync(IReadOnlyList<string>)`；`Aria2Engine` 传 `RankCandidates` | 多 URI 提交，主地址失败由 aria2 内部回退 |
| G05 | DONE | 新增 `QueueTree`；`SiphonConfig.QueueParents`；`SetQueueParent` / `GetQueueTree`；主界面导航缩进；`/queues` 返回 depth/parent | 父队列即使无任务也显示；环与自指在 Load 时清洗 |
| G06 | DONE | `QueuePolicy.HourlyQuota`；`_queueQuotaUsed/_queueQuotaPaused/_queueQuotaExhausted`；`QueueSubtreeUsed` / `QueueQuotaBlocked`；`AutomationStatus.QueueQuotas` | 实测：父队列 BT 配额 1M，子队列 BT/电影 下了 1.5 MB 后父队列 `used=1572864 exhausted=true`；同刻新任务在 BT → `queued` 不动，在「其他」队列 → 正常完成 |
| G07 | DONE | 新增 `DnsRouting`；`OutboundBinding.Configure` 常驻 ConnectCallback（连接时动态读配置）；`SetDns` + 设置页卡片 | 实测：dnsMode=doh 时下载走 ConnectCallback，日志「自定义 DNS 解析 localhost 失败，回退系统解析」后下载成功；解析限时 4s + 60s 负缓存，避免 DoH 挂起拖死连接 |
| G08 | DONE | 新增 Options「远程控制」页；`RemoteControlServer.Devices/RevokeDevices`、`PairedDeviceInfo` | 实测：`feature remote-start` 起服务 → OpenSSL 客户端 TLSv1.3 握手 + HTTP 200 拿到控制台首页 → `POST /api/pair` 返回 token → 带 token 调 `/api/tasks` 返回 200。过程中修掉证书 ephemeral key 导致握手 EOF 的缺陷 |
| G09 | DONE | 新增 `SiteLinkResolver`；`DownloadManager.ResolveSiteLinkAsync` 在 `_router.Resolve` 之前执行；`ResolveSiteLinks` 开关 | 只对五个具体站点生效；失败保留原地址；首个链接为主、其余进 Mirrors |
| G10 | DONE | 文件菜单「打开远程 ZIP…」对话框（列出条目 → 选一个解出） | 走 `RemoteZipReader` 的 Range 读取与 zip-slip 防护 |
| G11 | DONE | 网络页「端口映射」卡片：协议/内网/外网 + 列表 + 删除 | 无网关时显示 `PortMapper.LastError`，不伪造成功 |
| G12 | DONE | 任务菜单「边下边看（浏览器播放）」/「停止所有预览服务」 | 指向 `.siphon-part`，MIME 按最终文件名推断 |
| G13 | DONE | 新增 Options「插件」页：列出/启用/禁用/打开目录 | 复用 `PluginHost.List/Reload/SetEnabled` |
| G14 | DONE | 任务属性对话框加代理输入；`DownloadManager.SetTaskProxy` | 空或 `direct` 清空；非法值给示例不落盘 |
| G15 | DONE | 删除网络页三条、CLI 页 D10、关于页 Authenticode、高级页签名旧标注 | 页面不再出现已实现的能力 |
| G16 | DONE | 删除 `CompletionAction2` | 全仓 0 引用 |
| W1–W4 | WONTFIX | — | 见第 6 节理由 |

本轮同时修掉的既有缺陷：
- `/queues` 路由原来回填 `globalConcurrent`、`sequential=false`，与真实策略不符 → 现在按 `QueuePolicies` + 层级输出，并附 `hourlyQuota/quotaUsedBytes/quotaExhausted`；
- `/config` 原来只返回 13 个字段，代理/绑定/DNS/镜像设置全部不可见 → 现在补齐 `proxyMode/proxyUrl/proxyBypass/outboundInterface/dnsMode/dnsEndpoint/dnsFallbackToSystem/dnsStatus/resolveSiteLinks/mirrorFailover*`；
- `NativeHttpEngine.CreateClient` 与 `SegmentHttpEngine.CreateClient` 原来不挂 ConnectCallback，导致自定义 DNS 与出站绑定对「无代理」这条主路径完全无效（实测 DNS 一通不上）；
- 队列配额原来只按队列自身累计，把任务挂到子队列即可绕过父队列配额 → 改为按子树累计与拦截；
- 设置页「代理与 DNS」原先没有真正生效的 DNS 配置（只有查询按钮）→ 现在有独立「下载使用的 DNS」卡片；
- 远程控制的 TLS 服务能监听但**握手直接 EOF**：新建证书直接用 `RSA.Create()` 的私钥是 ephemeral 的，
  Windows SslStream 拒绝（日志「the platform does not support ephemeral keys」）→ 创建后立刻导出 PFX
  并用 `UserKeySet | PersistKeySet | Exportable` 重新加载，加载路径同样带 flags。
- `DnsRouting` 的 60 秒负缓存命中时直接返回「请回退」，**没看 `FallbackToSystem`**：关掉回退后
  只要 60 秒内失败过一次，后续连接仍会静默走系统 DNS（由回归脚本 R08 反证）→ 负缓存命中且
  地址为空时，关闭回退就抛与冷路径一致的异常；
- `PreviewServer` 停止时 `GetContextAsync().WaitAsync(token)` 被取消，底层任务随后以
  `ObjectDisposedException` 失败且无人观察，finalizer 把它抛成「未观察的任务异常」（日志两条
  ERROR + 堆栈）→ 取消分支显式 `ObserveQuietly(pending)`。

## 8. 实测记录（2026-12-11）

第 8 节原来是一张一次性手工表。现在已经固化成可重复执行的脚本：
**`windows/scripts/regression.ps1`**（15 个自动用例 R01–R15）+ **`windows/REGRESSION.md`**
（跑法、每项断言、只能人工验的 M01–M07、失败排查）。

```powershell
& "$env:LOCALAPPDATA\Programs\Siphon\Siphon.exe"          # 应用跑起来
powershell -ExecutionPolicy Bypass -File windows\scripts\regression.ps1
# 最近一次：PASS 15 / SKIP 0 / FAIL 0（2026-12-11，0.6.2）
```

当前结果（脚本实际输出，非人工转述）：

| 用例 | 覆盖面 | 结果 |
|---|---|---|
| R01 | 设置面 + 死字段 + 16 页导航 | PASS |
| R02 | 队列层级、父队列无任务可见、防环、上提 | PASS |
| R03 | 子树累计耗尽、同队列拦截、旁路放行、解除后恢复 | PASS |
| R04 | HTTP 代理认证（`AUTH_OK` vs 407） | PASS |
| R05 | HLS/DASH 代理作用域（死代理必失败） | PASS |
| R06 | curl `--proxy` | PASS |
| R07 | aria2 单任务多 URI 回退 | PASS |
| R08 | DoH 回退 / 关回退即失败 / 非法端点 400 | PASS |
| R09 | 远程控制 TLS + 401/200 + 配对 | PASS |
| R10 | 站点解析开关（负向） | PASS |
| R11 | 远程 ZIP Range 列表 + 解压内容一致 | PASS |
| R12 | 端口映射不伪成功 | PASS |
| R13 | 预览服务 Range 206 + 停止后不可达 | PASS |
| R14 | 插件列表 + 不存在的插件被拒 | PASS |
| R15 | 每任务代理打码且不污染全局 | PASS |

写脚本的过程又反证出三个真实缺陷（不是脚本 bug，已修）：**DNS 负缓存绕过「关闭系统 DNS
回退」开关**、**预览服务停止时漏观察 `GetContextAsync` 导致「未观察的任务异常」**、以及
两处测试设计错误（连接池复用让 DNS 断言失效、配额 Tick 与下载竞速）。细节见
`REGRESSION.md` 第 7 节。

早前的手工实测（保留作为历史基线）：

| 项 | 做法 | 结果 |
|---|---|---|
| 队列层级 | config 设 `{BT/电影: BT, BT/音乐: BT}` | `/queues` 返回 `BT depth=0`、`BT/电影 depth=1 parent=BT`，父队列无任务也出现 |
| 子树配额 | BT 配额 1M，子队列任务下 1.5 MB | BT `used=1572864 exhausted=true`；新任务在 BT 停住，在「其他」队列正常完成 |
| 自定义 DNS | dnsMode=doh + cloudflare 端点 | 命中 ConnectCallback；4s 超时后「回退系统解析」，下载仍成功；关闭回退时会直接报错 |
| 远程控制 | feature remote-start + OpenSSL 客户端 | TLSv1.3 握手成功、首页 200；配对返回 token；带 token 访问 /api/tasks 200 |
| 启动 | 部署后启动 | 进程存活，日志无异常 |

---

## 9. 实测记录（2026-12-28：Dark 标题栏 / 打开文件 / MDM 差距补齐）

本轮修复（用户报告三项）：

| 项 | 问题 | 修复 |
| --- | --- | --- |
| Dark 标题栏 | 深色主题下最小化/最大化/关闭按钮黑底黑字 | `MainWindow.ApplyTitleBarColors`：按 `ThemeManager.ResolveDark` 显式设置 `AppWindow.TitleBar.ButtonForeground*` / `ButtonHoverBackground*`，随主题切换即时刷新 |
| 打开文件失败 | 路径混用 `/` 与 `\`（config.json / tasks.json 外部写入），`UseShellExecute` 找不到文件 | 新增 `SiphonPaths.NormalizePath`；`SiphonConfig.Load` / `DownloadManager.Initialize` / `ExpandDirectory` 统一归一化；所有打开/定位入口走 `Interop.ShellLauncher`（打开失败有明确提示，reveal 失败回退打开所在目录并提示） |
| 所在文件夹跳到文档目录 | `explorer /select,` 收到混用分隔符路径时解析失败 | 同上：`ShellLauncher.RevealInExplorer` 先归一化再 select，文件已不存在时向上找第一个存在的目录 |

本轮 MDM 差距补齐（对齐「有消费点 + 有入口 + 有效果」口径）：

| 项 | 内容 | 入口 / 效果 |
| --- | --- | --- |
| I1 Debrid 自动解锁 | `DownloadManager.TryUnlockMagnetAsync`：磁力任务开始时对已存 Key 的提供商依次 `UnlockAsync`，成功即换直链并记镜像 | 新设置页「网盘解锁」：5 家 Key 保存/删除/测试账户 + 自动解锁开关 |
| D7 站点登录 | `SiteLogins`（site-logins.json，owner-only ACL）+ 原生/分段引擎请求头自动附带 Authorization；aria2 走 http-user/http-passwd | 新设置页「站点登录」增删（支持 `*.example.com` 通配）；CLI/REST `feature site-logins`（实测 set/list/remove PASS） |
| D11 归档 | `Config.AutoExtractArchives` 完成后自动解压到同名子目录；7z 路径/密码配置化（`ArchiveManager.ConfiguredSevenZipPath`） | 新设置页「归档」：开关 + 密码 + 7z 路径 + 校验/解压/修复工具 |
| H6 全局上传限速 | `SetGlobalUploadLimit` → aria2 `--max-overall-upload-limit` + 运行中 `changeGlobalOption` 热改 | 设置页「网络与限速」新卡片 |
| H10 顺序下载 | aria2 新任务 `stream-piece-selector=inorder`（torrent/bittorrent/magnet） | 网络页开关，即时生效（新任务） |
| H13 BT 安全开关 | DHT / LSD / PEX 映射为 aria2 启动参数（原为写死开启） | 网络页三个开关 |
| E16 浏览器 UA | 新建任务写入 `BrowserUserAgent.Detect().Ua`（探测失败回退 Siphon UA）；`NativeHttpEngine.ApplyHeaders` 不再覆盖任务自带 UA | 网络页开关 |
| F1 网页链接抓取 | `HtmlLinkExtractor` / `HtmlLinksService`（`feature html-links`，实测 GitHub releases 页解析 446 条） | Link Grabber 对话框新增「粘贴网页 URL 抓取」，结果并入候选列表 |
| BT 文件选择 | `GetTorrentFilesAsync` / `SelectTorrentFilesAsync`（已有）接 UI | 任务进度窗口新「文件」页：加载列表 / 勾选 / 应用所选 |
| 分组完成通知 | 托盘气泡列出已完成任务名（前 3 个 + 「等 N 个」） | `NotifyCompletions` |

验证：`dotnet build windows/Siphon.sln -p:Platform=x64 -c Debug` 0 警告 0 错误；CLI `feature` 共 77 项（新增 site-logins / html-links）；Debug 实测 site-logins CRUD 与 html-links 抓取 PASS。设置页从 16 页扩到 19 页（网盘解锁 / 归档 / 站点登录）。

---

## 10. 实测记录（2026-12-28：对齐计划阶段一 11 项全部完成）

对应 `MDM-ALIGNMENT-PLAN.md` 阶段一。构建 0 警告 0 错误；CRC32 往返 CLI 实测 PASS；Debug 版启动运行正常。

| 项 | 内容 | 入口 / 效果 |
| --- | --- | --- |
| I2 直链不下泄 | `TryUnlockMagnetAsync` 日志只记 provider + 文件名 + 字节数；事件流同口径；`DebridService` 全文审查无 URL 落盘点 | 解锁成功日志不再包含直链 |
| E7 CRC32/Digest | **核实为已实现**（计划初版「现状」过时）：`ChecksumVerifier` crc32（8 位 hex）、`NativeHttpEngine` RFC 3230 Digest、分段引擎全文件校验均在 | CLI `integrity-digest algorithm=crc32` → `checksum-verify spec=crc32:78cf4b96` 往返 PASS |
| M3 全局热键 | 新增 `Interop.GlobalHotkey`：HWND_MESSAGE 消息窗 + RegisterHotKey + WndProc 子类化；`GlobalHotkeyEnabled` / `GlobalHotkeyGesture` 配置 | 常规页「热键」卡（开关 + 手势）；Ctrl+Alt+S 唤起主窗口；占用时报「已被其他程序占用」 |
| D4 重试 UI | 常规页新增「重试设置」卡（开关 + 次数 1–20 + 间隔 1–3600s） | 走 `SetAutoRetry`，aria2 侧 MaxTries/retry-wait 同步生效 |
| D10 区域语言页 | 设置页新增「区域与语言」（现 20 页）：92 语言 Picker + RTL 预览 + 方向状态 | 外观页原有切换保留；切换即持久化 localization.json |
| B4 任务事件流 | Core 新增 `TaskEventLog`：JSONL 落 `events\<taskId>.jsonl`；创建/开始/完成/失败/取消/解锁/自动解压 7 个记录点 | 进度窗「事件」tab：最新在前 ≤30 条，重启后可回看 |
| B1 多实例进度窗 | `TaskProgressWindow` 改为 `Dictionary<Guid, Window>`：每任务独立窗口，同任务复用，主窗口退出统一关闭 | 列表/托盘双击均走 `ShowProgressWindow(taskId)` |
| B7/H4 五 tab | 新增 Peers（getPeers 逐连接 ip/客户端/上下行速度）/ Trackers（tellStatus.tracker）/ 分片（bitfield → 128 格位图聚合渲染）/ 事件 四个 tab（进度窗现 9 tab） | 数据全部来自 aria2 真实 RPC；非 BT 任务明确提示 |
| J6 完成动作 | `SystemIntegration.HibernateNow`（SetSuspendState hibernate）、`DisconnectRas`（rasdial /disconnect）；睡眠/休眠/关机前 10 秒倒计时确认框（可取消，超时自动执行） | 完成动作下拉新增「休眠」「挂断拨号/VPN」两项 |
| F5/F6 远程 ZIP | **UI 已有**（工具菜单「打开远程 ZIP…」，计划初版漏核），升级为：多选条目批量提取 + 自定义目的目录（默认 下载目录\ZIP 名）+ 逐条进度 | store/deflate + CRC32 逐条校验 + zip-slip 防御不变 |
| A8 气泡动作 | `TrayIcon.BalloonClicked`（NIN_BALLOONUSERCLICK）；完成气泡点击 → 打开最近完成文件所在目录（多目录上限 3 个，优先 select 具体文件） | 气泡文案加「点击气泡可在资源管理器中查看」 |

文档同步：`MDM-ALIGNMENT-PLAN.md` 第 1 节 13 行状态更新 + 第 0 节结论更新 + 阶段一标注完成；E7/F5/F6/D10 的「现状」过时点已在文中更正。

---

## 11. 实测记录（2026-12-28：对齐计划阶段二——14 项全部完成）

| 项 | 内容 | 入口 / 验证 |
| --- | --- | --- |
| F3 HF 包 | `PackageGrabber.ListHuggingFaceAsync`：仓库树 API → 通配过滤 → LFS SHA-256 → 批量入队（Checksum 随任务） | 工具菜单「包抓取」+ `feature package-grab action=hf-list`；实测 tiny-random-bert 10 条、model.safetensors 带 sha256 **PASS** |
| F4 GitHub release | `ListGitHubReleaseAsync`：latest/tags 资产清单 + digest；`SIPHON_GITHUB_TOKEN` 支持 | 同上入口；实测 403 配额报错路径（明确提示设 Token），正常路径同构 |
| F2 目录包 | `ListIndexAsync`（BFS ≤3 层，同主机防护）+ `ListFtpAsync`（系统 curl LIST，UNIX/DOS 双格式） | `index-list` 实测 Mozilla autoindex **PASS**；FTP 路径未实测（无服务器） |
| F10 Link Grabber | 关键字实时过滤 + 域名分组统计 + 保存子目录（AddOptions.Directory） | UI |
| H14 RSS | `RssFeeds.cs`：rss-feeds.json 源管理 + RSS/Atom 解析 + 标题正则（(?<ep>\d+)）+ 每次上限 1–50 + 15 分钟轮询挂 `DownloadManager.AutomationTick`；任务备注 RSS:名称 | 设置页新增「RSS 订阅」（设置页 20→21 页）+ `feature rss` add/list/remove 实测 **PASS**（check 需应用运行） |
| E18 站点适配 | archive-org（metadata API 多文件）、gofile（wt 令牌 + contents API）、lulustream（播放器直链提取） | `feature site-resolve` 实测 archive.org details → 5 链接 **PASS** |
| E9 学习上限 | `SegmentHttpEngine.DownloadAsync` 接线 `HostHealthStore.SuggestedConnections`（连续失败 → 指数退避冷却，并发夹紧 1–2）+ 成功/失败上报 | 源码接线；telemetry 原因栏显示「主机处于限流窗口」 |
| E6 续传侧车 | **核实为已实现**（计划过时）：`.siphon-resume.json` + RFC 7232 强 ETag | 源码核实补记 |
| G3 播放列表 | `PlaylistSupport.ListOnlineAsync`（yt-dlp --flat-playlist -J，上限 20000） | 工具菜单「播放列表选集」对话框（勾选/范围）；依赖本机 yt-dlp |
| G7 图库 | `gallery-dl -g --range` 枚举直链 ≤5000 | 工具菜单「图库抓取」对话框；依赖本机 gallery-dl |
| I3 Debrid 列表 | 网盘解锁页「查看账户任务」：5 家切换 + 字段自适应 + 刷新 | UI |
| J3 调度器 | **核实为已实现**（三模式齐全） | 源码核实补记 |
| L2 IDM 参数 | **核实为已实现**（LaunchRequest 完整） | 源码核实补记 |
| L9 远程 Web | **核实为已实现**（内置单页 + token） | 源码核实补记 |
| N6 棘轮 | `audit.py --platform windows`；基线 `windows/i18n/literal-baseline.txt`（2207 条 / 79 文件） | `--check` 双平台 **PASS** |
| B5 Stop and keep | 升级为「不做」：aria2 无 forceSave RPC，原生语义不一致 | 决策记录 |

验证：`dotnet build windows/Siphon.sln -p:Platform=x64 -c Debug` 0 警告 0 错误；CLI `feature` 新增 package-grab / rss；Debug 实测 HF 清单、index 清单、archive.org 解析、RSS CRUD 全部 PASS。冒烟期间修复三处：HF 仓库 URL 整段转义（斜杠被编码致 400）、`expand=false` 参数（API 400）、Index 列表路径切片越界。


---

## 12. 实测记录（2026-12-28：对齐计划阶段三启动——E17 browser-like TLS 指纹重试）

**决策记录**：不内置 curl-impersonate——分发要多 10–20MB、多一份签名与许可，且 .NET `SslStream` 无法定制 ClientHello（扩展顺序 / padding 固定）；改为**借本机 yt-dlp 自带的 curl_cffi 桥接（`--impersonate`）**做一次性反爬重试，与 macOS / rust 三端同构。直链引擎（NativeHttpEngine / SegmentHttpEngine）的 TLS 指纹伪装为已知差异，记入差异表（对反爬直链站建议改走 yt-dlp / curl 引擎）。

| 项 | 内容 | 入口 / 验证 |
| --- | --- | --- |
| E17 探测 | `TlsFingerprintSupport.ImpersonationTarget`：`yt-dlp --list-impersonate-targets` → 形状校验（Client-N）→ 取最新 `chrome-N` 指纹；结果按二进制路径 + mtime 缓存（探测要起 Python 进程，不在每次下载时跑） | `feature tls-fingerprint action=status` 实测：未装 yt-dlp → `available:false` 如实报告；临时指向 yt-dlp.exe → 探测出最新目标 **chrome-152，available:true PASS**（验证后配置已恢复） |
| E17 判定 | `LooksBlocked`：403/429/cloudflare/captcha/just a moment/access denied/challenge/bot verification（与 rust 端 `looks_blocked` 模式一致） | `feature tls-fingerprint action=test` 实测：403 命中、Cloudflare 命中、「Unsupported URL」不误判 **PASS** |
| E17 重试（yt-dlp 引擎） | `ExternalToolEngine.RunYtDlpAsync`：退出码非 0 且 LooksBlocked 且有桥接 → `--impersonate <target>` 重跑一次；伪装也失败把原始 stderr 报上，不掩盖原因；日志记 `[tls-fp]` | 源码接线（真实反爬站点待复测，逻辑与 macOS/rust 同构） |
| E17 重试（播放列表枚举） | `PlaylistSupport.ListOnlineAsync`：同判定 → `--impersonate` 重试一次 | 源码接线 |
| E17 UI 入口 | 设置 → 高级「外部工具」卡片新增说明行：桥接语义 + 直链引擎不内置 curl-impersonate 的口径 + CLI 查询指引 | UI |
| E17 feature | `TlsFingerprintService`（`tls-fingerprint`）：action=status（决策/路径/目标/可用性）+ action=test（blocked 判定） | `feature list` 计入，CLI 冒烟全 PASS |

验证：`dotnet build` Debug 0 警告 0 错误；i18n 字面量基线更新（2215 条 / 80 文件），双平台 `--check` **PASS**。

### 12.1 B3 连接表 geo 国家 / RTT（2026-12-28，阶段三第 2 项）

**口径说明**：macOS 对 B3 的处理是「空字段宁可移除」（ProductContract.swift：getPeers 与分段引擎都不上报国家/RTT）；Windows 这轮用真实数据源补齐，不伪造：

- **geo 国家**（`PeerGeoStore`）三层：① 特殊段离线判定（回环/局域网 RFC1918/运营商内网 CGNAT/链路本地/IPv6 ULA→中文标签）；② 本地持久缓存 `%LOCALAPPDATA%\Siphon\geo-cache.json`（ip→国家码，上限 10000 条，原子写，重启仍命中）；③ 缓存未命中且网络可用 → ip-api.com/batch 批量解析（100 IP/次、全局节流 ≥4.5 秒、失败不缓存，UI 显示「未知」）。
- **RTT**（`PeerRttStore`）：ICMP Echo 实测，1 秒超时、结果缓存 60 秒、并发上限 8；不响应 ICMP 的 peer 显示「-」（网关/部分 ISP 拦 ICMP 属正常）。
- **UI**：任务进度窗 Peers tab 新增「国家」「RTT」两列；预热异步（`WarmAsync`），本次刷新先显示缓存值，解析完成后下个 tick（≤4 秒）生效；IPv6 peer 剥端口兼容方括号写法。
- **feature**：`peer-geo` action=lookup（geo 解析）/ rtt（同步实测）/ clear（清缓存）。

| 验证 | 结果 |
| --- | --- |
| `feature peer-geo action=lookup ips=8.8.8.8,114.114.114.114,192.168.1.1,127.0.0.1,100.64.1.1` | 局域网/回环/运营商内网 标签正确；8.8.8.8→US、114.114.114.114→CN **PASS** |
| 二次查询 | 全部命中缓存（瞬时返回），geo-cache.json 落盘 `{"8.8.8.8":"US","114.114.114.114":"CN"}` **PASS** |
| `action=rtt` | 8.8.8.8→204/207 ms 实测 PASS；114.114.114.114/192.168.1.1 不响应 ICMP →「-」如实显示 |
| 构建 / i18n | Debug 0 警告 0 错误；基线 2224 条 / 81 文件，双平台 `--check` **PASS** |

已知限制：geo 依赖 ip-api.com 免费接口（HTTPS 需付费 key，故走 HTTP 明文——只上传 peer IP 本身，不含用户数据；离线时只显示缓存与特殊段标签，不影响下载）。

### 12.2 E 组下载核心补强：E3 / E5 / E11 / E2 / E15（2026-12-28，阶段三第 3 项）

| 项 | 内容 | 验证 |
| --- | --- | --- |
| E3 单连接起步 | 分段引擎 worker 渐进启动：首连接立即，其余每批 4 个、间隔 500ms（`RunSegmentedAsync`）；<32MB 或并发 <4 不启用；telemetry 理由带「单连接起步、渐进加连（E3）」标记 | 本地 Range 服务器（127.0.0.1:18080，40MB 随机文件）8 段 8 连接：sha256 与源一致 **PASS** |
| E5 稀疏 part | 分段路径：`FSCTL_SET_SPARSE` + `RandomAccess.SetLength`（total 已知时）；单流回退：`SparseFile.Preallocate`（此前仅 Ed2k/SegmentAssembler 接入）；失败静默回退不中断 | 50MB 单流下载 `fsutil sparse queryflag` = **已设为稀疏**；40MB 8 段下载同样 **已设为稀疏**；sha256 一致 **PASS** |
| E11 连接数 128 | `SegmentHttpEngine.MaxConnections` 32→128；config 加载/`SetSegmentConcurrency` 夹紧 1–128；设置页 NumberBox 上限 128；段数上限保持 SegmentAdvisor 64（语义分离） | 64 段 64 并发下载 40MB：sha256 一致 **PASS**（旧版会在 32 处截断） |
| E2 FTP/FTPS | 核实：curl 协议族路由（`IDownloadEngine.CanHandle` → curl-download）与 `PackageGrabber.ListFtpAsync`（ftp/ftps LIST）均已就位 | 真机 FTP 下载未复测：沙箱 NAT 阻断 21 端口数据通道（`speedtest.tele2.net` 连接建立后数据通道无返回），与阶段二口径一致 |
| E15 根证书 | 决策：**与 macOS 同口径不做**——系统根（Schannel）已覆盖主流 CA；MDM 矩阵中 macOS 亦为系统根、Mozilla 包标注「可选」；未来私有 CA 场景可走 curl `--cacert` 扩展 | 决策记录 |

外部源实测备注：公网多连接测试源在沙箱内不可用（Hetzner 对并行 Range 严格 429、OVH SSL 被代理拦截、thinkbroadband HTTP 502 / HTTPS SSL 失败、GitHub latest/download 资产名 404），改用本地 Range HTTP 服务器完成端到端验证（40MB 随机文件，源哈希 b29aaa…cddde）。构建 Debug 0 警告 0 错误；i18n 基线 2225 条 / 81 文件，双平台 `--check` **PASS**。

### 12.3 G2 / G4 / G6 视频与图库（2026-12-28，阶段三第 4 项）

**现状修正**：计划初版 G2 的「画质与字幕档位已有」系从 macOS 抄写——Windows 源码核实**从未实现**（全源码无 subtitle/quality/-f 相关代码）。本轮把画质/字幕与章节/片段一并落地。

| 项 | 内容 | 验证 |
| --- | --- | --- |
| G2 画质 | 6 档下拉（最佳/4K/2K/1080p/720p/480p）→ bestvideo[height<=H]+bestaudio 兜底 best；非档位输入视为手写 -f 表达式原样透传 | `feature ytdlp-options quality=1080p` 生成正确选择器 **PASS** |
| G2 字幕 | 语言下拉（不下载/全部/简中/简中+英/自定义）+ 嵌入开关 → --write-subs --sub-langs [--embed-subs] | `subs=all embed-subs=true` **PASS** |
| G2 章节 | 章节关键字（逗号分隔）→ 每个关键字一条 --download-sections 章节匹配 | `chapters=intro,OP` → 两条 sections **PASS** |
| G2 片段 | 起止时间（HH:MM:SS / 秒数两种写法，非法输入拒绝不猜）→ --download-sections 区间选择；只有起点为 start-inf | `start=90 end=150` → `*00:01:30-00:02:30` **PASS**；`start=00:01:30` → `*00:01:30-inf` **PASS** |
| G4 直播录制 | 对话框开关 → --hls-use-mpegts --live-from-start（mpegts 断流不丢已录内容）；yt-dlp 引擎统一补 --concurrent-fragments 8（对齐 rust DEFAULT_FRAGMENTS） | `live=true quality=720p` **PASS** |
| G6 图库并发 | GalleryGate SemaphoreSlim(4)：同时最多 4 个 gallery-dl 进程（任务级 GlobalConcurrent 之上再收紧一层，对齐 MDM「4 并发」事实） | 闸逻辑编译验证；真实 4 进程并发待装 gallery-dl 后复测 |
| 选项存储 | YtDlpTaskOptions JSON 存 DownloadTask.YtDlpOptions（AddOptions/Clone 全链路透传），引擎启动时 BuildArguments 展开 | 全组合冒烟 PASS；空选项只产出 --concurrent-fragments 8（不加噪音参数） |

- **UI 入口**：工具菜单「视频选项下载（画质/字幕/章节/直播）…」对话框 → AddOptions.Engine=ytdlp + YtDlpOptions=JSON 入队。
- **feature**：`ytdlp-options`（quality/subs/embed-subs/start/end/chapters/live → options JSON + args 预览），CLI 与 UI 联调用；兼容数值/字符串两种入参（CLI 把 90 解析成 Int64 的坑已修）。
- **已知限制**：真实站点端到端（含直播）依赖本机 yt-dlp，与阶段二 G3/G7 同口径记录「依赖外部工具，未实测真实下载」；字幕嵌入需 ffmpeg。
- 验证：Siphon.Core / Siphon.Windows / Siphon.Cli 三项目构建 0 警告 0 错误；i18n 基线 2247 条 / 82 文件，双平台 --check **PASS**。

### 12.4 K15 / D9 / D12 / A11（2026-12-28，阶段三第 5 项）

本批为「核实 + 决策」批次：源码逐项核对后发现三项已在早前会话实现（计划初版现状过时），一项补齐真实差距。

| 项 | 结论 | 依据 |
| --- | --- | --- |
| K15 安装器自动绑定 | ✅ 决策：**不做**——MDM 无此概念（安装器绑定），macOS 也「已改手动」对齐；Windows 口径 = 手动写入 + 每次启动自愈（App.xaml.cs 注释明确与 macOS `NativeMessagingHostInstaller.repairIfNeeded` 对齐），设置页「浏览器扩展」页提供手动写网关 | 决策记录 |
| D9 逐事件音效 | ✅ 补齐——自定义 .wav + 文件选择器 + 「测试」播放此前已实现（计划现状列「无自定义音频文件」过时）；本轮补 macOS TaskPolicy 的**逐事件独立开关**：`config.EventSoundsDisabled`（关闭列表）+ 设置页每行「启用」勾选 + 四个 Play 调用点传递 | 构建 0/0；关闭事件 → 回退可区分系统提示音（与总开关关闭语义一致） |
| D9 事件数口径 | MDM-GAP 称 SoundEvent「六类」，但 macOS 枚举实况只有 4 类（completed / failed / queueStarted / queueStopped）；Windows 4 类且另含 appStart——**以两端实现为准**，不做虚构的第六类 | 源码核对 TaskPolicy.swift:121 |
| D12 远程设备管理 UI | ✅ 核实已实现——设置页远程区已有设备列表（名称 + 配对时间）+ 逐设备「吊销」按钮；`RemoteControlServer.Devices` / `RevokeDevices(id)` API 完整；HTTPS 服务 + 8 位配对码 + 证书指纹此前实测 PASS | 源码核对 OptionsWindow 远程区 + RemoteControl.cs:653/669 |
| A11 工具栏直达 | ✅ 核实已实现——工具栏已为 **11 项直达、无「更多」折叠**（计划现状列「8 槽 + ellipsis」过时），队列启停合成一个切换按钮，对齐 MDM「所有动作直达」口径 | 源码核对 MainWindow.xaml:329 |

验证：Siphon.Windows / Siphon.Cli 构建 0 警告 0 错误；i18n 基线随新增文案更新，双平台 --check PASS。

### 12.5 O1 崩溃 minidump（2026-12-28，阶段三第 6 项）

| 项 | 内容 | 验证 |
| --- | --- | --- |
| 写 dump | `MiniDumper.WriteDump`：dbghelp `MiniDumpWriteDump`，小型 dump 类型（WithDataSegs + WithHandleData + WithUnloadedModules + WithThreadInfo，不抓全内存），落 `%LOCALAPPDATA%\Siphon\logs\crash-<时间戳>-<pid>.dmp`；崩溃路径上失败只记 Debug 不抛 | `feature crash-dump action=test` 自检：**2323041 字节（2.2MB），magic=MDMP PASS** |
| 触发点 | `AppDomain.CurrentDomain.UnhandledException` 且 `IsTerminating=true`（进程确定终止时同步写）；UI 线程被 handler 兜住的异常（Handled=true）不写，避免噪音 dump；TaskScheduler 未观察异常只记日志 | 源码接线 App.xaml.cs |
| feature | `crash-dump` action=status（目录清单/总量/最近 dump）/ test（对当前进程真实写一个 dump 验证链路）/ clear（清理） | status 列出 dump 文件 PASS；clear removed=1 PASS |
| O2 符号化 | dump 内含模块与线程信息；符号化按需用 WinDbg/VS 加载 + 对应版本 PDB（构建不带 PDB 分发，与 MDM 口径一致） | 决策记录 |

- 冒烟时抓到并修复一个真 bug：`SafeFileHandle.SetHandleAsInvalid()` 会让 `FileStream.Dispose` 不 CloseHandle——dump 写完后文件一直被自身占用，后续读取报「being used by another process」。改为同步调用完成后直接 `Dispose`。
- 构建三项目 0 警告 0 错误；i18n 基线 2256 条 / 83 文件，双平台 --check **PASS**。

### 12.6 O6 便携模式 / 便携 zip（2026-12-28，阶段三第 7 项）

| 项 | 内容 | 验证 |
| --- | --- | --- |
| 便携数据根 | `SiphonPaths.IsPortable`：exe 旁存在 `portable.flag` → `Root = <exe 目录>\Data`（优先级在 SIPHON_DATA_DIR 之后）；任务/配置/日志/geo 缓存全部随程序目录走 | 探针 + CLI 双验证：flag 在位时 `crash-dump action=test` 的 dump 落在 `<exe 目录>\Data\logs\crash-*.dmp`（magic=MDMP）；移除 flag 回 `%LOCALAPPDATA%\Siphon` |
| 并存隔离 | 单实例 Mutex/管道名按 `SiphonPaths.Root` 哈希派生（既有设计），便携版与安装版各自独立实例，不互相转交命令行、不共抢 tasks.json | 源码核对 SingleInstance.cs:26-30 |
| 打包 | `build-installer.ps1 -PortableZip`：同一暂存目录复用（publish/PRI 补齐/网关/aria2/i18n/瘦身/签名全套机制），**MSI 清单 harvest 之后**才写 `portable.flag` + `README-Portable.txt`（不混进安装包），`Compress-Archive` 出 `Siphon-Portable-<arch>-<ver>.zip` 并打印 SHA256 | 打包实测见下 |
| UI | 设置页「数据目录」行追加「（便携模式：数据随程序目录走，整目录拷走即迁移）」 | UI |
| ACL 注意 | Data 目录沿用 EnsureCreated 的 owner-only 收紧；FAT32/exFAT（U 盘）无 ACL 时静默跳过，不影响便携使用 | 既有行为 |

README 明确：删掉 portable.flag 即回安装版数据目录；换目录解压后需在设置 → 浏览器扩展重写原生网关（注册表指向绝对路径）。

### 12.7 O9 代码签名（2026-12-28，阶段三第 8 项）

| 项 | 内容 | 验证 |
| --- | --- | --- |
| 结论 | **签名链路端到端实测通过；正式 CA 证书为外部依赖**（同 macOS O9「脚本就位、需 Developer ID」口径）。凭据到位后零改动出全签名产物 | 本轮自签证书实测 |
| 骨架（F6 既有） | `build-installer.ps1`：`Get-SignTool`（自动选最新 Windows SDK）、`Invoke-SignFile`（SHA256 双哈希 + RFC3161 时间戳 + 签后 `verify /pa`），MSI 清单 harvest 前签 stage 顶层 exe + Siphon.dll/Siphon.Core.dll，MSI 打包后再签 MSI 本体；便携 zip 与 MSI 共用同一已签暂存目录，zip 内二进制天然带签名 | 实测：exe/dll/MSI 均 `Successfully signed`，`Get-AuthenticodeSignature` 见 SignerCertificate + TimeStamperCertificate |
| 本轮修复 1 | `Get-SignTool` 版本排序 bug：`Windows Kits\10\bin` 下混有 `x86/x64/arm64` 非版本目录，`[version]"x64"` 抛非终止错误、选号不可靠 → 先按 `^\d+\.\d+\.\d+(\.\d+)?$` 过滤再排序 | 复现错误 → 修复后稳定取 10.0.26100.0 |
| 本轮修复 2 | 脚本正常完成仍向 CI 透传退出码 1（signtool verify 失败码残留 `$LASTEXITCODE`）→ 末尾显式 `exit 0`（失败路径仍走 throw） | 回归重跑 `ExitCode=0` |
| CI 凭据 | 新增环境变量回退（命令行参数优先）：`SIPHON_SIGN_PFX` / `SIPHON_SIGN_PFX_PASSWORD` / `SIPHON_SIGN_THUMBPRINT` / `SIPHON_SIGN_TIMESTAMP_URL`，密码不进命令行历史 | 代码审阅 |
| 自签放行 | `-AllowUntrustedRoot`：自签/内部证书场景 verify /pa 因根不受信必然失败，加开关降级为警告（正式发布必须去掉） | 实测：不加热 throw，加热走警告并继续 |
| 使用方式 | `-SignPfxPath x.pfx -SignPfxPassword …` 或 `-SignThumbprint …`（CurrentUser\My），二选一；时间戳默认 DigiCert | — |
| 差异保留 | 与 macOS 相同：不做 EV 证书硬件 token 流程、不做微软商店分发签名；正式证书置备前产物不带签名，SmartScreen 提示照旧 | — |

实测记录：`-SkipPublish -Version 0.6.3 -SignPfxPath <自签测试证书> -AllowUntrustedRoot` 全流程 PASS（MSI 58.2 MB + 便携 zip 71.0 MB 重出）；时间戳服务 RFC3161 打戳成功。测试证书已标注 `NOT for release`，30 天过期，测试 PFX 文件已删除。

### 12.8 阶段三收口：uTP/SOCKS-only、L1、L7、N8/N10、P1（2026-12-28）

| 项 | 内容 | 验证 |
| --- | --- | --- |
| uTP 评估 | aria2 1.37.0 全量选项核对（`--help=bt`）**无任何 uTP 选项**——aria2 的 peer wire 仅 TCP，uTP 属内核级缺失：不可配置、不可标注、换内核（libtorrent）才可能有。与 macOS 同内核（aria2），两端同缺，记内核差异而非 Windows 差距 | aria2c --help=bt 全文 grep |
| SOCKS-only 评估 | BT / 磁力 / Metalink 不支持 SOCKS 代理（aria2 `--all-proxy` 仅 http）；Windows 已实现**明确报错而非静默直连**（Aria2Engine.cs:204-211）。HTTP(S) 侧 SOCKS5 全覆盖：原生/分段/HLS/DASH 引擎、curl、yt-dlp、gallery-dl（ExternalToolEngine 统一注入） | 既有实现核对 + OptionsWindow 说明文案 |
| L1 gallery-* CLI | `gallery-add <url> [--dir/--category/--queue/--later]` → `/add engine=gallery-dl`（GUI 图库抓取对话框早已支持，CLI 此前缺直达命令；macOS CLI 也无 gallery-*，GAP 注明「待补」，Windows 先行补齐）；`gallery-check [--local]` → 新 `external-tools` feature，探测 yt-dlp / gallery-dl 的解析路径（配置 > 应用目录 > PATH）、`--version` 与来源 | CLI `--local` 冒烟：gallery-check 如实报告本机未安装；serve 实例下 gallery-add 建任务 + list + remove 全链路 PASS |
| L7 headless | CLI `serve|headless [--no-mcp] [--no-click-n-load]`：CLI 进程内组装与 GUI 完全相同的 `DownloadManager.Initialize()` + 本地 REST(17801) + MCP(17802) + Click'n'Load(9666，随配置)，`SiphonPaths.Root` 照常生效（便携模式可用），Ctrl+C 优雅退出（DisposeAsync 落盘）。Docker/Unraid 按 MDM-GAP P7 口径「不做」（Windows 容器镜像 2GB+ 且许可受限；headless CLI + 计划任务覆盖同一场景） | 后台起 serve → `api-status` 返回 ok/version/port → gallery-add/list/remove 全通过 → 停止 |
| N8 CLDR | **核实为已对齐**：.NET 8 Windows 默认 ICU 模式（Win10 1903+ 系统自带 ICU），CultureInfo/DateTimeFormat/CompareInfo 数据源即 CLDR，与 macOS Foundation Locale 同源；数字分组、日期时间、货币、排序按区域一致，无需额外代码 | 文档结论（.NET 8 官方全球化行为） |
| N10 图标集 | **核实为已对齐**：实测解析 ICO 目录——AppIcon.ico 含 16/20/24/32/40/48/64/96/128/256 十个尺寸（> MDM 4 尺寸），托盘 SiphonTray/SiphonTrayDark.ico 亦多尺寸；UI 符号走系统 Segoe Fluent Icons，与 macOS SF Symbols 同口径 | PowerShell 解析 ICO 头逐尺寸列出 |
| P1 帮助文档 | 新增 `HelpDocs`（文档定位：`<exe>\Resources\docs` → `SiphonPaths.Root\docs` → 开发时向上回溯 `<repo>/docs`）+ `MarkdownLite`（零依赖 md→html：标题/列表/表格/代码块/引用/水平线/行内 code/粗体/斜体/链接）+ `HelpWindow`（帮助菜单「帮助文档…」+ Ctrl+F1，左列表右 WebView2，深浅色跟随主题模式）；打包脚本复制 docs/*.md → `Resources\docs`。文档源 = docs/ 9 篇 + README（MDM 34 篇，Siphon 文档集本身即此规模，记客观差异） | 临时 console 探针：10 篇全部发现、标题提取正确、h1/code/table/th 渲染 PASS、无残留 md 标记；GUI 启动冒烟存活 |

### 13 维护性重构：超大 code-behind / 调度器拆分（2026-12-28）

| 文件（原行数） | 拆分后 | 说明 |
| --- | --- | --- |
| MainWindow.xaml.cs（5210） | `MainWindow.xaml.cs` 769（骨架：生命周期/窗口/热键/启动参数/剪贴板监听）+ List 868（任务列表/筛选/排序/列交互/导航徽标）+ Detail 669（详情检查器/分段图/状态栏/速度图/任务栏进度）+ Ops 370（暂停/恢复/删除/队列/文件操作）+ Adding 1336（添加 URL/种子/拖放/Link Grabber/包抓取/视频选项/播放列表/图库/远程 ZIP）+ Dialogs 805（主题/缩放/限速/属性/校验/列设置/预览/帮助）+ Tray 334（托盘/迷你窗/面板开合） | WinUI partial class 按功能域分文件 |
| OptionsWindow.xaml.cs（4419） | `OptionsWindow.xaml.cs` 220（骨架：导航/构造/保存/页面构建 helper）+ Tasks 765 + Net 1379（网络/文件类型/网盘/归档/站点/浏览器/远程）+ Proxy 708 + Look 691（外观/区域/RSS/通知）+ Platform 682（插件/API/CLI/高级/关于） | 按设置页语义分组 |
| DownloadManager.cs（3293） | `DownloadManager.cs` 412（字段/构造/初始化/快照/事件/持久化调度/Tick/Dispose）+ Tasks 570（任务 CRUD/命名/去重/自动分类）+ Settings 635（40+ Set* 配置项）+ Queues 766（队列树/配额/调度器/RTC 唤醒）+ Run 368（任务执行/磁力解锁/自动解压/站点解析/Webhook）+ Torrent 368（select/recheck/rename/files/peers/trackers/bitfield）+ Persistence 90（sidecar/代理与头清洗） | 调度器按职责分域 |
| 工具 | `tools/split_partial.py` + 3 份 spec（JSON names/ranges 映射）：成员块（含 XML doc/attribute）机械搬移，未分配成员断言失败；源文件覆写放在全部组文件写出之后（中途失败不破坏源）；编译器兜底验证成员无缺失/重复 | 全部成员守恒（编译 0/0） |

**行为零变化**：纯搬移（不改任何语句、顺序、文案）。验证：`dotnet build` 0 警告 0 错误；GUI 启动存活；CLI `api-status/list/schema/feature` 经 REST 全链路 PASS。

**后续阈值约定**：单文件 > 2000 行即拆。

**第二轮（同日）**：ProtocolSupport（1779）与 LoopbackApiServer（1755）也完成拆分，windows/src 单文件最大行数降至约 1400：

| 文件（原行数） | 拆分后 | 方式 |
| --- | --- | --- |
| LoopbackApiServer.cs（1755） | `LoopbackApiServer.cs` 182（骨架：监听生命周期/Accept/客户端处理/Dispose/嵌套 record）+ Routes 943（Dispatch/Route 端点集/排除规则/动作）+ Payloads 164（配置与任务摘要投影）+ Json 227（请求体解析 helper）+ Http 235（HTTP 读取/SSE/响应写出/幂等） | partial class 按协议层分文件 |
| ProtocolSupport.cs（1779） | 删除原杂烩文件，19 个类型按域归位 9 个文件：DataUriCodec 159、LocalFileEngine 177、ScpRsyncEngine 442、SpecialLinkResolver 219、WebDavClient 180、S3Signer 295、PlaylistImporter 256、IpfsResolver 89、TransferServices 76（record 与对应 feature 服务随宿主类同文件） | 一类型一文件（非 partial，多类型杂烩按域重组） |
| 工具 | 新增 `tools/split_types.py` + `split-protocolsupport.json`（类型→文件映射，未分配类型断言失败）；`split_partial.py` 增补元组返回签名提取修正 | 与第一轮同约定：先写全部输出、最后动源文件 |

**第三轮（同日，按职责审查而非行数）**：逐文件审查类型构成与内部职责，拆掉真正的「多域杂烩」，保留内聚的单域文件：

| 原文件（wc 行数） | 审查结论 | 处置 |
| --- | --- | --- |
| NetworkSupport.cs（857） | 三个不相关域混装：代理路由规则（ProxyRouter）、DNS/DoH 解析（DnsResolver）、网卡枚举（NetworkInterfaces）+ 4 个 feature 服务 | 拆为 ProxyRouter 420 / DnsResolver 499 / NetworkInterfaces 122（feature 服务随宿主域） |
| IntegritySupport.cs（599） | 哈希校验、磁盘空间守卫（DiskGuard）、尺寸策略（SizePolicy）三个不相关域 | 拆为 IntegritySupport 490 / DiskGuard 132 / SizePolicy 126 |
| Ed2kSupport.cs（1440） | 通用密码学原语（MD4）、ed2k 协议（URI/opcode/分块哈希/服务器表）、传输引擎三层职责 | 拆为 Md4 106 / Ed2kProtocol 747 / Ed2kEngine 893 |
| PacResolver.cs（1184） | PAC 决策与内嵌 JS 子集解释器（PacMiniRuntime：词法/语法/求值，自包含子系统） | 拆为 PacResolver 452 / PacMiniRuntime 935 |
| SystemProxy.cs（777） | 系统代理探测（注册表/WPAD 读取）与全局代理状态管理（GlobalProxy，10 处引用的共享组件） | 拆为 SystemProxy 679 / GlobalProxy 241 |
| AutoUpdater.cs（1315） | UpdateChecker 六职责混杂：源配置/feed 拉取解析/版本比较/签名验证/安装替换/历史回滚；4+2 个 feature 服务 | UpdateChecker 按职责拆 partial：骨架 811（发现与校验）/ Install 272（安装与替换脚本）/ History 182（历史与回滚）；feature 服务归 UpdateServices 267 |
| DashSupport.cs | **归属错误**：DashSupportHttpClient 被 StreamingEngine、ProxyHttpScope 共享，却埋在 DASH 域文件里 | 抽为独立文件 DashSupportHttpClient.cs（88 行），DashSupport 回归纯 DASH 解析域 |

**审查后保留不拆**（单域内聚，拆分会增加耦合而非减少）：RemoteControl 927（配对/证书/HTTP 管道/远程 API 共享 token 与设备存储状态，强耦合于一个域）；ArchiveSupport 917（按 zip/tar/7z 格式分支但同属压缩包域）；PluginHost 893（清单/进程/桥接/状态同属插件宿主）；StreamingEngine 877（单引擎单一职责）；DebridService 745（多 provider 为策略变体）；LoopbackApiServer.Routes 840（端点集天然长，单一职责）；code-behind partial（按页面域聚合，事件处理器必须挂在窗口类，内部纯逻辑抽 Core 列为后续候选）。

**原则沉淀**：拆分依据是「职责边界」而非行数——先看类型构成（多类型杂烩 → 按域归位）、再看单类内部（多职责 → partial 按职责分文件或抽协作类）、共享组件埋在专属文件里也算违规（DashSupportHttpClient 案例）；同名目标文件与 delete_source 组合会误删输出（工具已两次踩坑，源同名时必须 delete_source=false）。

### 14 P0 测试工程：纯逻辑单元测试层（2026-12-28）

**工程**：`windows/tests/Siphon.Core.Tests`（net8.0 控制台，零外部依赖）。
沙箱环境 NuGet 不可达，xUnit/NUnit/MSTest 均无法还原——测试写成框架无关的 `[Fact]` 方法 + 反射运行器（`Program.cs`：发现/执行/计数/退出码 0-1），断言集合 `TestSupport.cs`（Equal/True/Throws/Null/Contains，byte[] 与异常消息友好格式）。**NuGet 可用时迁移 xUnit 只需换 csproj 包引用，测试代码零改动。**

**运行**：`dotnet run --project windows/tests/Siphon.Core.Tests`（退出码即 CI 结果）。三层齐备，当前 **151/151 PASS**（连跑两遍确认确定性）。

**覆盖范围**（7 个纯逻辑域，全部确定性、无网络）：

| 域 | 用例 | 备注 |
| --- | --- | --- |
| Md4 | RFC 1320 全部 7 个官方向量 + SelfTest | 实现经 RFC 原文、Windows CryptoAPI（certutil）双重独立验证正确；测试初期用错向量，RFC 原文仲裁后修正 |
| Ed2kUri / Ed2kChunkHasher / Ed2kProtocol.Encode | 链接解析/非法拒绝/Build 往返/分块合并/帧编码 | hash 归一大写、帧格式 marker+len(LE)+opcode+payload |
| PlaylistImporter | m3u（EXTINF）/pls/xspf/json 四格式 | JSON 形式不解析 duration（设计如此） |
| DataUriCodec | 百分号/base64/webp 变体解码 + Encode 往返 | |
| ChecksumVerifier / IntegritySupport | SHA256/MD5/CRC32 已知向量 + VerifyAndDescribe 通过/不匹配抛 InvalidDataException + Want-Digest（RFC 9530）头校验 | spec 格式 `algorithm:hex`（冒号） |
| UpdateChecker 纯函数 | IsNewer 数值比较/缺失段补 0/null 语义 + IsValidSha256 + ParseFeed 平铺/包装/缺字段抛错 | null current = 首装语义，任何候选即新 |
| PacMiniRuntime | 字面返回/isPlainHostName/dnsDomainIs（domain 不带前导点）/字符串拼接变量/缺 FindProxyForURL 或缺 return 抛错 | internal 类型经 Core 的 `InternalsVisibleTo` 直测 |

### 14.1 P0 第二层：DownloadManager 队列/配额/调度状态机（2026-12-28）

**文件**：`QueueTreeTests.cs` + `QuotaParsingTests`（队列层级与配额解析，27 例）、`SchedulingMathTests.cs`（调度数学，22 例）、`DownloadManagerStateTests.cs`（真实状态机，19 例）。

| 域 | 用例 | 要点 |
| --- | --- | --- |
| QueueTree | Normalize 归一/自指与空父/ChildrenOf 排序去自指/DepthOf 链与环防护（环上节点深度封 1）/All 父队列无任务也出现（大小写不敏感去重保留首写法）/Flatten 父在子前、环上节点按根各出现一次/Subtree 配额覆盖整棵子树/IsSelfOrDescendantOf 祖先拦子树、大小写不敏感/DisplayPath 根先拼接/Normalize(config) 清自指+空值+环（成环边按写入序只删环上的） | 队列层级是纯状态机，全部无 IO |
| QuotaParsing（ParseSpeedLimit） | 空/非法/负数/0 → 0；kb/k/mb/m/gb/g ×1024 逐级；纯字节透传 | 全局配额与队列配额共用 |
| RetryPolicy | NominalDelay 0.5s 指数翻倍 30s 封顶、负 attempt 夹回 0；DelayFor 固定 Random 抖动带内、零抖动等于标称、下限 10ms | 指数退避防重试风暴 |
| SpeedEstimator | 首采样直取；EWMA 0.75/0.25；>5s 陈旧采样重置不混合；NaN/负采样忽略；Decay 半衰期 3s（3s→一半、长闲置→0）；ETA 完成→0、速度或总量未知→null | 与 Tick 的调度采样语义一致 |
| DownloadTask | ProgressPercent 夹 100、total=0 时 complete→100 否则 0；Clone 深隔离（Headers/Mirrors 独立） | |
| DownloadManager 真实状态机 | Add→Queued（含迅雷链接还原、名称推断、目标目录）、空 URL 抛 ArgumentException、Pause→Stopped（幂等）、Resume→Queued（QueueRunning=false 不拉起引擎）、PauseAll/ResumeAll 批量、Remove 后快照空、未知 id 全部 no-throw、GetTotals（waiting=queued+stopped）、快照按 CreatedAt 排序、Find 返回独立 Clone、TaskStore 往返保状态、SetQueuePolicy/SetQueueParent（自指上提为根）| 构造器传临时 TaskStore + QueueRunning=false + 关通知，无 Initialize、无引擎启动、不碰网络与真实配置；迅雷还原依赖 SpecialLinkResolver 的 base64 AA/ZZ 语义 |

### 14.2 P0 第三层：LoopbackApiServer REST 契约（2026-12-28）

**文件**：`LoopbackApiPayloadTests.cs`（载荷纯函数 21 例，反射调私有静态，生产零改动）、`LoopbackApiContractTests.cs`（真实回环服务器端到端 15 例）。

| 契约面 | 验证 |
| --- | --- |
| 五态投影 | StateText 全映射 + 未知回落 "unknown"；/schema 的 states 严格等于 queued,downloading,stopped,complete,error（对齐 state-machine.v1.md 的 MDMStatus） |
| 错误封套 | `{ok:false, code, error}`：401 unauthorized、403 invalid_host、400 invalid_params、404 not_found、409 idempotency_conflict |
| 载荷形状 | TaskSummary 键集 id/name/url/state/priority/downloaded/total/speed/etaSeconds/queue（etaSeconds 未知时省略——WhenWritingNull，为发现的真实契约行为）；TaskDetail 含 destination/createdAt（ISO 8601）/completedAt null 时省略；id 均为 GUID 字符串 |
| 安全 | /ping 免鉴权；/tasks 无/错 token 均 401；Host 头非本机（evil.example.com）→ 403 invalid_host（DNS rebinding 防护） |
| 端到端流转 | POST /add（单/多 URL/缺 url 400）→ GET /tasks（形状+state 过滤）→ POST /pause→stopped → /resume→queued → /remove→GET 404；未知路由 404 not_found |
| 幂等 | 同键同体重放返回同一响应且不重复建任务；同键异体 409 |

**端到端测试基建**：令牌经 `SIPHON_LOCAL_API_TOKEN` 进程环境变量注入（LocalAuthToken 首选来源，全程不碰真实用户文件）；端口用 TcpListener(0) 探测空闲端口；管理器用临时 TaskStore + QueueRunning=false。私有函数经反射调用（HttpRequest 嵌套 record 亦由反射构造），生产代码零改动。

**教训沉淀**：params 形参传字面量 `null` 会绑定到数组本身而非单参数（反射助手需归一）；STJ `WhenWritingNull` 会把匿名对象里的 null 属性整个省掉——REST 契约里 etaSeconds/completedAt 是「未知即省略」而非「恒存在」；Assert.Equal 对数组是引用比较，序列断言一律用字符串拼接。

### 15 P1：code-behind 纯逻辑下沉 Core——LinkScanner（2026-12-28）

把 `MainWindow.Adding.cs` 的两个纯逻辑成员下沉到 Core，MainWindow 侧仅保留两行薄委托（调用点零改动、行为零变化）：

- **`LinkScanner.ExtractLinks(text)`**：自由文本链接提取（Link Grabber / 剪贴板导入共用）。原 `LinkPattern` 正则（http/https/ftp/sftp/magnet，排除中英标点）、`LinkTrimChars` 尾部修剪、长度 >8 与忽略大小写去重全部随迁；正则加 500ms 超时（对齐 HtmlLinkExtractor 的做法）。`MainWindow.xaml.cs` 的 `LinkPattern` 字段删除（唯一使用方就是旧 ExtractLinks）。
- **`LinkScanner.DescribeUrl(url)`**：添加对话框底部的识别提示。依赖的 `TaskNaming.CategoryKey` 本就在 Core，随迁无障碍。
- **不合并**：`ClickNLoadServer.ExtractLinks`（Core 内私有，面向解密后的 Click-n-Load 文本：JSON urls/url 参数/逐行解析，与自由文本提取是不同域）；`HtmlLinkExtractor`（HTML 属性级抓取 + 相对地址解析，同为不同域）。

**测试**：`LinkScannerTests.cs` 17 例（151 → 168，两遍 PASS）。覆盖：空白拒绝、单链接、中英标点尾部修剪、路径内部括号不误删、四协议全识别、忽略大小写去重、长度阈值（"http://a" 恰 8 字符被拒）、多链接保序去重；DescribeUrl 的 magnet/ed2k/ftp/非法 URI/无文件名/视频/软件/种子/未知扩展名九种文案分支。

**网络插曲**：api.nuget.org 与国内镜像当日均不可达，Windows 工程改用离线 restore（`--configfile` 指向空源配置，包全在本地缓存）+ `-p:Platform=x64`（WindowsAppSDKSelfContained 必须显式指定架构）构建通过。

### 16 P1（续）：OptionsWindow.Net 纯逻辑下沉（2026-12-28）

三处下沉，行为零变化：

1. **CaptureCatalog → `BrowserCaptureTypes.Groups`（单一事实来源）**：设置页「文件类型」的分组目录（原 OptionsWindow.Net 手写一份）迁入 Core；`BrowserCaptureTypes.Default` 改为由 `Groups` 平铺生成（值不变）。原先靠 OptionsWindow 静态构造器在运行时校验「UI 目录与握手白名单一致」，现在两者出自同一份数据，天然一致，该校验（throw）删除。`CaptureCanonical` 的 5 处调用点改用 `BrowserCaptureTypes.Default`。
2. **NormalizeType → `BrowserCaptureTypes.Normalize`**：归一化用户输入的扩展名（去空白、去中英前导点、转大写）。
3. **AutomationSummary → `AutomationStatus.Describe()`**：空闲降速 + 每小时配额的人读摘要文案（纯投影，`AutomationStatus` 本就在 Core）。设置页与本地 REST（`/automation` 返回 status 原始 JSON）语义不冲突——REST 给机器，Describe 给人。

**测试**：`CaptureTypesAndAutomationTests.cs` 9 例（168 → 177，两遍 PASS）。覆盖：Groups 平铺 = Default、无重复全大写、每组代表类型抽查（防平铺丢组）、分组标题稳定、Normalize 五种输入；Describe 的配额开/关/用尽后缀、空闲未触发、不限速回落。

**再次踩坑自记**：Assert.Equal 对数组是引用比较（14 节教训），本轮又踩一次才想起——序列断言一律 `string.Join` 后比较字符串。

### 17 事故复盘：P0 测试污染真实用户配置（2026-12-28）

**现象**：用户报告 0.6.4「无法正常下载」。排查发现 `%LOCALAPPDATA%\Siphon\config.json` 的 `downloadDirectory` 指向测试临时目录（`Temp\siphon-state-tests\…`）、`queueRunning=false`、`notificationsEnabled=false`——与 `DownloadManagerStateTests` 构造参数逐字段吻合；队列处于暂停态是「无法下载」的直接原因。

**根因**：`DownloadManager` 的 `Add/SetXxx/SetQueueParent` 等入口都会 `Config.Save()`，写死 `SiphonPaths.ConfigFile`。`SiphonPaths.Root` 本就支持 `SIPHON_DATA_DIR` 环境变量重定向（注释写明"测试/高级部署"），但 P0 测试没有设置它——契约测试起真实 DownloadManager 时，所有配置写入都落到了真实用户配置。TaskStore 是路径参数化的所以 tasks.json 未受污染；aria2 引擎是按需启动的，队列暂停即不启动。

**修复**：`Siphon.Core.Tests/Program.Main` 第一行设置 `SIPHON_DATA_DIR` 指向测试专属目录。注意 `SiphonPaths.Root` 是静态缓存（类型首访时解析），环境变量必须在任何测试实例化 DownloadManager 之前设置。测试重跑 177/177，真实 config mtime 不再变化。

**用户数据恢复**：备份为 `config.json.polluted-backup-20261228`，恢复三个污染字段为默认值（downloadDirectory=%USERPROFILE%\Downloads、queueRunning=true、notificationsEnabled=true），重启应用后 Ubuntu ISO 任务以 ~5-8 MB/s 恢复下载。

**教训**：凡走真实 DownloadManager 的测试必须重定向数据目录；「行为零变化」的验证也要覆盖副作用面（不只是返回值，还有落盘）。 此前两句「全程不碰真实用户文件」的判断只对了一半——令牌与任务存储隔离了，配置持久化没有。
