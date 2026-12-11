# Siphon Windows 回归清单

> 配套脚本：`windows/scripts/regression.ps1`（辅助进程：`windows/scripts/regression/auth_proxy.py`）
> 对应文档：[GAPS.md](GAPS.md) 第 7 节（逐项实现）与第 8 节（实测记录）
> 建立日期：2026-12-11

第 8 节原先是一次性的手工实测记录——能证明「当时通过」，但不能证明「以后没坏」。
本文件把那张表拆成两类：**能在本机自动判定的**写成脚本用例（R01–R15），
**必须依赖外部条件的**写成手工清单（M01–M07），并明确写出通过标准。

判定口径沿用 GAPS 第 0 节：有消费点、有入口、有效果。脚本只断言「有效果」这一层里
可观测的部分（REST 返回值、进程内日志、实际网络行为、真实文件），不读源码猜意图——
唯一例外是 R01 的静态项（死字段、导航项数量），因为那两项的「效果」就是源码本身。

---

## 1. 怎么跑

前置：

```powershell
# 1) 应用必须在跑（脚本通过本地回环 API 操作它，不会替你启动）
#    安装版：开始菜单启动 Siphon，或直接
& "$env:LOCALAPPDATA\Programs\Siphon\Siphon.exe"

# 2) 需要 python（提供本地文件服务器与「要密码的正向代理」）
python --version
```

执行：

```powershell
# 全量
powershell -ExecutionPolicy Bypass -File windows\scripts\regression.ps1

# 只跑代理相关
powershell -ExecutionPolicy Bypass -File windows\scripts\regression.ps1 -Filter "R0[456]"

# 单跑一项，并保留现场
powershell -ExecutionPolicy Bypass -File windows\scripts\regression.ps1 -Filter "R09" -KeepFiles
```

参数：

| 参数 | 含义 |
|---|---|
| `-Filter` | 用例编号通配或逗号列表，默认 `*` |
| `-KeepFiles` | 保留临时目录（下载产物、代理日志、解压结果） |
| `-ApiBase` | 本地 API 地址，默认 `http://127.0.0.1:17801` |
| `-DataDir` | 数据目录，默认 `%LOCALAPPDATA%\Siphon` |
| `-RepoRoot` | 仓库根，默认脚本上两级（静态检查用） |

退出码：`0` 全部通过（含 SKIP）；`1` 有 FAIL；`2` 前置不满足（API 不可达 / 没有令牌文件）。

输出是一个用例一行的 `PASS / SKIP / FAIL`，末尾汇总；SKIP 会单独列出「缺什么」，
FAIL 会单独列出断言原文。**SKIP 不等于通过**——例如没装 aria2c 时 R07 永远 SKIP，
这不代表 G04 被验证过。

---

## 2. 自动用例

| # | 用例 | 对应 | 断言（脚本真正检查的东西） | 依赖 / 何时 SKIP |
|---|---|---|---|---|
| R01 | 设置面与过期标注 | G15、G16 | `/config` 含 13 个代理/DNS/队列字段；`/queues` 每条含 `depth/parent/hourlyQuota/quotaUsedBytes`；设置页 `Tag=` 恰好 16 个；`src/**` 无 `CompletionAction2`；关于页仍有 DRM 的 WONTFIX 说明 | 无 |
| R02 | 队列层级与防环 | G05 | 设 `回归/甲 → 回归` 后 `/queues` 出现 `depth=1 parent=回归`，**父队列无任务也出现**；A→B→A 的环被打断；父置空后子队列回到 `depth=0` | 无 |
| R03 | 队列子树配额 | G06 | `回归` 配额 1M，任务挂在子队列 `回归/甲` 下跑 1.5 MB → 父队列 `quotaUsedBytes ≥ 1 MiB` 且 `quotaExhausted=true`；同队列新任务保持未完成且字节不增长（`< 1 KiB`）；其他队列任务正常完成；**清策略后**队列不再标记耗尽，被拦的任务与在途任务都放行并完成 | 无 |
| R04 | 代理认证 | G01 | 起一个「必须 `Proxy-Authorization`，否则 407」的本地代理：正确口令下载完成且代理日志出现 `AUTH_OK`；错误口令任务失败且错误里含 407；日志出现代理记录 | python |
| R05 | HLS/DASH 代理作用域 | G02 | 死代理（`127.0.0.1:9`）下 `hls.m3u8` 任务**必须失败**（说明分片请求没绕过 `ProxyHttpScope`）；直连下同一任务完成 | python |
| R06 | 系统 curl 代理 | G03 | `engine=curl` + 手动代理：任务完成，且日志出现 `[curl] 走代理` | 本机 `curl.exe`（Win10+ 自带） |
| R07 | aria2 多 URI 回退 | G04 | 主地址 404 + 镜像 200，`engine=aria2`：任务完成，且日志出现 `[aria2] 单任务提交 2 个 URI` | `windows\tools\aria2\aria2c.exe` 或 PATH 里的 aria2c |
| R08 | 自定义 DNS 与回退 | G07 | 不可达 DoH + 允许回退：下载成功且日志出现「回退系统解析」；关掉回退（**打到第二个端口**，见 7.1）：任务明确失败且日志出现「已关闭系统 DNS 回退」；非法 DoH 端点被 `/config` 以 400 拒绝 | python（localhost 目标 + 两个端口） |
| R09 | 远程控制 TLS 与配对 | G08 | `remote-start` 后：证书指纹是 20 字节十六进制；未带 token 的 `/api/tasks` 返回 401；`/` 返回 200 且含 Siphon；`POST /api/pair` 拿到 token；带 token 再请求 200；`remote-stop` 收尾 | 无（TLS 1.2，PowerShell 自带 SslStream） |
| R10 | 站点链接解析（负向） | G09 | 非站点 URL 入队后 `url` 未被改写；`resolveSiteLinks` 写 false 后 `/config` 立刻回读为 false | python |
| R11 | 远程 ZIP 列表与解压 | G10 | `remote-zip-list` 列出条目；`remote-zip-extract` 解出的内容与源文件逐字节一致（内容串比对） | python（提供 zip 的静态服务器） |
| R12 | 端口映射真实结果 | G11 | `portmap-add`：成功则必须有 `externalPort` 与 `method`，失败则必须有 `error`（**不允许伪成功**）；成功时撤销 | 无 |
| R13 | 预览服务器 Range | G12 | `preview-start` 返回 URL；`Range: bytes=0-99` 得到 206 且正好 100 字节；`preview-stop` 后同一 URL 不可达 | 无 |
| R14 | 插件列表与启用边界 | G13 | `plugin-list` 返回 `plugins` 数组；对不存在的插件 `plugin-enable` 必须 `ok=false` | 无 |
| R15 | 每任务代理 | G14 | 全局 `direct` + 任务级代理：任务完成、代理日志出现 `AUTH_OK`、`/tasks/{id}` 的 `proxy` 打码为 `***:***`；**未设代理的任务不产生新的 AUTH_OK**（证明没污染全局） | python |

---

## 3. 只能手工验的清单

脚本无法自建外部条件，下列项必须人工确认；每项都写清「做什么 / 看到什么算通过」。

| # | 项目 | 步骤 | 通过标准 |
|---|---|---|---|
| M01 | SOCKS5 代理 | 本地起一个 SOCKS5（如 `ssh -D 1080`），设置页代理填 `socks5://127.0.0.1:1080`，分别用 native 与 curl 引擎各下一次 | 两种引擎都完成；出口 IP 变为跳板机 IP。SOCKS5 本身无 407，G01 的认证只对 HTTP 代理成立 |
| M02 | 真实网盘直链 | 粘贴 Google Drive / MediaFire / Rapidgator / Dropbox / OneDrive 各一条分享链接 | 任务 `url` 变为直链且文件可打开；无权限的链接给出可诊断错误而不是空文件 |
| M03 | 端口映射（真网关） | 同网段带 UPnP 的路由器，网络页点「映射」，再从外网访问映射端口 | 路由器管理页能看到该映射；外网连通；删除后映射消失 |
| M04 | 插件真机 | 把示例插件目录放进 `%LOCALAPPDATA%\Siphon\plugins`，插件页列表 → 禁用 → 重新启用 | 能被列出、版本与权限正确；禁用后 `feature plugin-call` 被拒绝；启用后恢复 |
| M05 | eD2K 真实网络 | 配置真实 eD2K 服务器，`ed2k://` 链接入队；再用纯哈希链接（无文件名）入队 | 服务器链接能拿到源信息；纯哈希链接**明确报错**（Kad DHT 是 W4 WONTFIX，不能假装支持） |
| M06 | DRM 拒绝行为 | 喂一个含 `ContentProtection` 的 MPD 与一个 `SAMPLE-AES` 的 m3u8 | 任务明确失败并说明受保护，**不产出坏文件**（W2） |
| M07 | 安装 / 升级 / 卸载 | MSI 安装 → 启动 → 覆盖安装新版本 → 卸载 | 用户数据（`%LOCALAPPDATA%\Siphon`）保留；开始菜单与卸载项干净；卸载后安装目录无残留（W1 的 MSIX 仍未做） |

补充的人工确认（一分钟能看完，不单列编号）：
设置页 16 个页面逐个点开，确认没有「未实现」的空控件；任务右键菜单的
「边下边看 / 停止所有预览服务 / 打开远程 ZIP」三项各点一次。

---

## 4. 脚本对你的数据做了什么

脚本会改配置、建任务、配对设备，因此每一项都成对：

| 副作用 | 还原方式 |
|---|---|
| `proxyMode/proxyUrl/proxyBypass` | 开跑前快照，结束写回（含 SKIP/FAIL 路径，`finally` 里执行） |
| `dnsMode/dnsEndpoint/dnsFallbackToSystem` | 同上 |
| `outboundInterface` | 同上 |
| `queueParents` / `queuePolicies` | 先清空当前值再写回快照，避免残留测试队列 |
| 测试任务 | `/act remove` 批量删除 |
| `remote-paired.json` | 快照字节，`remote-stop` 之后原样放回（原本不存在则删除） |
| 临时文件 | `%TEMP%\siphon-reg-<时间戳>`，默认删除，`-KeepFiles` 保留 |
| 远程控制证书 `remote-cert.pfx` | **不动**（首次 `remote-start` 会自行生成，属于正常状态） |

下载产物落在临时目录，不会写进你的下载目录（所有 `/add` 都带 `dir`）。

---

## 5. 失败排查

1. 先看脚本末尾的 FAIL 明细，断言原文里带期望值与实际值；
2. `-KeepFiles` 重跑同一项，临时目录里有：`ok.bin / big.bin / hls.m3u8 / seg0.ts / bundle.zip`、
   `auth-proxy.log`（代理侧看到的请求与 407 记录）、解压结果；
3. 应用日志：`%LOCALAPPDATA%\Siphon\logs\siphon.log`，脚本断言的日志行都在这里：
   - `[curl] 走代理 …`（G03）
   - `[aria2] 单任务提交 N 个 URI`（G04）
   - `回退系统解析` / `已关闭系统 DNS 回退`（G07，见 7.2）
   - `队列「X」配额已用尽` / `已恢复`（G06）
   - `[remote] 已启动 HTTPS 控制台`（G08）
4. API 层面直接复现（把 `$TOK` 换成 `%LOCALAPPDATA%\Siphon\local-api-token` 的内容）：
   ```powershell
   $h = @{ Authorization = "Bearer $TOK" }
   Invoke-RestMethod -Headers $h http://127.0.0.1:17801/config
   Invoke-RestMethod -Headers $h http://127.0.0.1:17801/queues
   ```
5. 配置被改坏时，删掉 `config.json` 不划算——它同时存着下载目录等设置。
   脚本的还原是「字段级」的，若仍怀疑残留，用 `/config` 逐字段对照 GAPS 第 7 节的默认值。

---

## 6. 运行记录

<!-- 每次发版前跑一遍，把结果填在这里；只写结论与异常项，不抄全部输出。 -->

| 日期 | 版本 | 结果 | 说明 |
|---|---|---|---|
| 2026-12-11 | 0.6.2 | 15 PASS / 0 SKIP / 0 FAIL | 首次建立脚本化回归；首轮 6 项 FAIL，其中 3 项是本脚本自身的设计错误、3 项反证出真实缺陷（见 7.1–7.3），修完复跑全绿 |
| 2026-12-11 | 0.6.2 | 15 PASS / 0 SKIP / 0 FAIL | 修完 `DnsRouting` 负缓存与 `PreviewServer` 未观察异常后复跑：日志不再出现「未观察的任务异常」 |
| 2026-12-11 | 0.6.2 | 15 PASS / 0 SKIP / 0 FAIL | 数据还原成出厂状态（无任务、无队列）后对**部署版 MSI** 复跑；R01 因「`/queues` 为空」暴露 7.5，修完复跑全绿 |
| 2026-12-11 | 0.6.2 | MSI：安装 / 同版本重装 / 卸载 全绿 | 卸载后 12 项残留检查全部「已清除」（含开机自启、默认应用登记、协议、右键动词、发送到）；见第 8 节 |

---

## 7. 写脚本时被反证出来的问题

这一节记的是「脚本写完之后，跑起来推翻结论」的部分。之所以留在这里而不是悄悄修掉，
是因为它们都不是拼写错误，而是**用错的假设**——同样的问题还会回来。

### 7.1 连接池会让 DNS 断言完全失效（测试设计错误）

R08 原本在同一端口上做两次下载：先「允许回退」再「关闭回退」，指望第二次必然走一次
DNS 查询。实际结果是任务 **0.09 秒完成、日志一行没写**——因为 `SocketsHttpHandler`
按 `(scheme, host, port)` 复用连接，第二次直接复用了第一次的 TCP 连接，`ConnectCallback`
根本没被调用。

结论：**凡是要验证「建连阶段」行为的用例，都必须换端口或换主机**。脚本因此起了第二个
文件服务器（`$script:AltPort`），R08 的第二段打到新端口上，才真正触发解析。
这不是产品缺陷：连接复用跳过 DNS 是 HTTP 的正常语义。

### 7.2 负缓存会绕过「关闭系统 DNS 回退」（真实缺陷）

`DnsRouting` 会把解析失败负缓存 60 秒，命中缓存时直接 `return null`（表示「请调用方回退
系统 DNS」）。但这条捷径**没看 `FallbackToSystem`**——用户明确关掉回退后，只要 60 秒内
解析失败过一次，后续连接仍会静默走系统 DNS，既不报错也不记日志。

修复：缓存命中且地址为 null 时，若已关闭回退则抛出与冷路径一致的异常
（`自定义 DNS 解析 X 失败，且已关闭系统 DNS 回退`）。冷热两条路径的语义必须一致。

### 7.3 预览服务停止时漏观察一个任务（真实缺陷）

`PreviewServer.AcceptLoopAsync` 用 `listener.GetContextAsync().WaitAsync(token)` 等连接。
`WaitAsync` 被取消后，底层 `GetContextAsync` 仍挂在那里，等 `listener.Close()` 时以
`ObjectDisposedException` 失败——这个任务没人 await 过，于是 finalizer 线程把它抛成
「未观察的任务异常」，日志里留下一条 ERROR 和整段堆栈（实测 18:30、18:42 各一条）。

修复：取消分支里显式 `ObserveQuietly(pending)`（`ContinueWith` 里读一次 `t.Exception`），
把异常标成已观察。修复后同一套用例跑完，日志里不再新增该 ERROR。

### 7.4 配额耗尽不是「瞬间判定」（测试设计错误）
R03 最初断言「1.5 MB 任务必须完整完成，然后父队列耗尽」。但配额 Tick 与下载是并行的：
本机回环几十毫秒就能把这 1.5 MB 跑完，而 Tick 可能先到一步、把在途任务暂停（`state=stopped`），
于是同一个正确实现会在两次运行里给出不同结果。

现在断言的是**判定结果**而不是瞬时状态：父队列必须被判定耗尽、同队列新任务不动、
旁路队列照常、解除策略后全部放行并完成。这样与 Tick 的先后顺序无关。

### 7.5 干净安装下 `/queues` 是空的（测试设计错误）

R01 原来直接取 `$queues.queues[0]` 断言字段。在跑过测试的机器上永远有待清理的队列，
所以它一直「绿」；把数据还原成出厂状态（无任务、无队列层级）后再跑，列表是空数组，
`$null.PSObject` 直接炸掉。

修复：用例自己造一条父子关系（`R01队列/子 → R01队列`），断言完再清掉。顺带把
`$queues.queues[0]` 换成按名字查找 —— 队列顺序不属于契约。

教训：只要用例依赖「上一次运行留下的状态」，它在干净机器上就一定会挂。

---

## 8. 安装包（MSI）生命周期

这一步不能脚本化（装/卸载会动 `%LOCALAPPDATA%\Programs\Siphon`，脚本跑在已安装的实例上），
所以按下面的顺序手验，每次发版前做一遍。

```powershell
$msi = "build\installer\output\Siphon-0.6.2-x64.msi"
msiexec /i $msi /qn /norestart        # 安装
msiexec /i $msi /qn /norestart        # 再装一次 = 同版本重装 / 升级路径
msiexec /x $msi /qn /norestart        # 卸载
```

安装后逐项确认（PowerShell 一行一条，`True/False` 直接看）：

| 检查点 | 期望 |
|---|---|
| `%LOCALAPPDATA%\Programs\Siphon\Siphon.exe` | 存在，版本与 MSI 一致 |
| 开始菜单 `Siphon\Siphon.lnk` | 存在（`DESKTOP_SHORTCUT=0` 时桌面那条不存在） |
| `HKCU\...\App Paths\Siphon.exe` | 指向安装目录 |
| 卸载项（`DisplayName = Siphon`） | 恰好 **1** 条；重复安装不能变成两条 |
| 应用启动后 `127.0.0.1:17801/config` | 200，且 `/mcp`（17802）与远程控制默认端口（17803）不冲突 |

卸载后下列项必须全部消失（2026-12-11 实测全绿）：

| 残留点 | 来源 | 清理方式 |
|---|---|---|
| 程序目录 / 快捷方式 / App Paths / 卸载项 | 安装组件 | 组件自带 |
| `HKCU\...\Run\Siphon`（开机自启） | 应用运行期写入 | 卸载自定义动作 `reg delete`（`RemoveRegistry` 表只在安装期生效，实测删不掉） |
| `HKCU\Software\RegisteredApplications\Siphon` | 应用运行期写入 | 同上 |
| `HKCU\Software\Classes\siphon`、`Siphon.Url/Torrent/Metalink` | `UrlSchemeRegistrar` | `RemoveRegistryKey Action=removeOnUninstall` |
| `HKCU\Software\Siphon`（Capabilities + 标记） | 同上 | 同上 |
| `SystemFileAssociations\.{torrent,metalink,meta4}\shell\SiphonDownload` | 同上 | 同上 |
| `%APPDATA%\...\SendTo\Siphon.lnk` | 同上 | `RemoveFile On=uninstall` |

**不清理**：`%LOCALAPPDATA%\Siphon`（配置、任务、日志、证书）。卸载重装应当保留用户数据；
`Software\Classes\magnet` 也不清 —— 只有确认没被别的客户端认领时我们才写它，删除会连累别人。

### 8.1 升级时应用正在运行

`msiexec /i` 在应用运行时返回 0、文件时间戳也更新，但正在使用的 `Siphon.exe` / 部分 dll
会被写进 `PendingFileRenameOperations`，**真正替换要等重启**；期间 ARP 已显示新版本。
这是 Windows Installer 的既有行为，不用 `util:CloseApplication` 就无法避免（本机 WiX 没装
Util 扩展，离线构建会失败）。发版说明里应提醒：升级前先退出 Siphon。

---

## 9. 本轮（关于页与安装包）发现的问题

| 问题 | 证据 | 处理 |
|---|---|---|
| 关于页/高级页仍把 MSIX 与「MSI 回归」列为未实现 | 截图：设置 → 关于底部「尚未实现」卡片 | MSIX 按需求不做；MSI 已实测（见第 8 节）。两处列表改为只留 DRM 与 Liquid Glass |
| 远程控制默认端口 17802 与 MCP Server 相同 | `RemoteControlServer.DefaultPort == McpServer.DefaultPort`，MCP 在启动时就占 127.0.0.1:17802；远程监听 0.0.0.0，Windows 允许「通配 + 具体」共存，本机访问可能落到明文 MCP 上，TLS 直接失败 | 默认改 17803；设置页与 CLI 示例同步 |
| 远程控制台显示的地址是虚拟网卡 | `GetLocalAddress()` 取 `Dns.GetHostAddresses` 第一个 IPv4，实测拿到 `192.168.225.1`（VMware 仅主机网卡），手机连不上 | 改为优先选「有默认网关」的网卡地址，APIPA（169.254）跳过 |
| 卸载后 `Run\Siphon` 仍在 | 卸载后实测 `Run\Siphon` = 旧路径；下次登录系统去找已删除的 exe | 见第 8 节；`RemoveRegistry` 表实测删不掉「装完之后才写」的值，改用卸载自定义动作 |
| 覆盖 `magnet` 处理程序 | `EnsureMagnetHandler` 无条件写 `HKCU\Software\Classes\magnet`，与类注释「不抢已有默认程序」矛盾，会顶掉 qBittorrent 等 | 先读 `magnet\shell\open\command`，已指向别人就跳过；集成版本号升到 3 以刷新旧安装 |
| 关于页写「Options 14 页」 | 实际导航项 16 | 改为 16 |
| 远程控制每次被非 TLS 客户端探测都写 WARN | 日志连续出现 `[remote] 处理连接失败：Authentication failed` | 握手失败单独归类，限流成 10 分钟一条 INFO |
