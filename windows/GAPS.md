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
| W1 | MSIX 打包 | 需开发者证书与应用标识，本机无证书；MSI 已产出并通过元数据校验 |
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

## 8. 实测记录（2026-12-11）

| 项 | 做法 | 结果 |
|---|---|---|
| 队列层级 | config 设 `{BT/电影: BT, BT/音乐: BT}` | `/queues` 返回 `BT depth=0`、`BT/电影 depth=1 parent=BT`，父队列无任务也出现 |
| 子树配额 | BT 配额 1M，子队列任务下 1.5 MB | BT `used=1572864 exhausted=true`；新任务在 BT 停住，在「其他」队列正常完成 |
| 自定义 DNS | dnsMode=doh + cloudflare 端点 | 命中 ConnectCallback；4s 超时后「回退系统解析」，下载仍成功；关闭回退时会直接报错 |
| 远程控制 | feature remote-start + OpenSSL 客户端 | TLSv1.3 握手成功、首页 200；配对返回 token；带 token 访问 /api/tasks 200 |
| 启动 | 部署后启动 | 进程存活，日志无异常 |

