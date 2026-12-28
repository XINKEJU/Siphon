# Windows 版 MDM 契约对齐开发计划

> **2026-12-28 审查修订**：本文件 §0「约七成契约项已对齐 / 三阶段全部收口」仅覆盖产品功能表层同构，未计入 `shared/contracts/` 跨平台硬契约与部分 UI 契约。完整代码审查、证据行号与后续改进方向见 [CODE-REVIEW-MDM-CONTRACT.md](CODE-REVIEW-MDM-CONTRACT.md)；本文件保留为历史开发记录，状态以审查报告为准。
>
> **2026-12-28 修复落地**：审查报告 §4 的五阶段改进方向已全部实施（死路径清理、六份共享契约收敛、UI 契约补齐、PAC/DNS/镜像语义、SharedContractTests 防漂移），构建 0 警告 0 错误、测试 188/188 通过。逐项清单见审查报告 §7「修复执行记录」。

> 建立日期：2026-12-28
> 依据：`MDM-GAP.md`（A–P 共 16 组契约矩阵）+ `windows/GAPS.md` + 2026-12-28 全量源码核对
> 口径：沿用 GAPS.md 三条件 —— **有消费点（引擎/管理器真实读取）+ 有入口（主界面/设置页可触发）+ 有效果**，缺一不算对齐。
> 状态图例：`✅` 已对齐 / `⚠️` 部分（半实现或缺入口）/ `❌` 缺失 / `不做` 与 macOS 同决策

---

## 0. 结论（先看这里）

- Windows 版核心下载能力（引擎矩阵、分段、aria2/BT、限速、队列/调度、浏览器扩展、本地接口/CLI/REST、远程 HTTPS、更新器、主题）已与 macOS 同构，**约七成契约项已对齐**。
- 2026-12-28 本轮已补齐：Dark 标题栏、打开文件/定位目录、网盘解锁（Debrid）、站点登录、归档、全局上传限速、顺序下载、DHT/LSD/PEX、浏览器 UA、网页链接抓取、BT 文件选择页、分组完成通知（详见 GAPS.md 第 9 节）。
- 2026-12-28 阶段一（11 项）全部落地：I2 直链不下泄、E7 CRC32/Digest（核实为**已实现**，计划初版「现状」过时）、M3 全局热键、D4 重试 UI、D10 区域语言页、B4 任务事件流、B1 多实例进度窗、B7 Peers/Trackers/分片三 tab、J6 休眠/挂断/倒计时、F5/F6 远程 ZIP 升级为多选批量（核实为 UI 已有单条目版）、A8 气泡点击显示全部（详见 GAPS.md 第 10 节）。
- 2026-12-28 阶段二（14 项）全部落地（其中 E6/L2/L9/J3 核实为已实现补记；B5 升级为「不做」，详见 GAPS.md 第 11 节）。
- 2026-12-28 阶段三启动：E17 TLS 指纹重试完成（决策：借 yt-dlp 的 curl_cffi 桥接，不内置 curl-impersonate）、B3 连接表 geo/RTT 完成（特殊段离线标签 + geo-cache 本地缓存 + ip-api 批量解析 + ICMP 实测 RTT，均接入 Peers tab 两列与 `feature peer-geo`）、E 组核心补强完成（E3 单连接起步渐进加连、E5 稀疏 part 接入分段引擎、E11 连接数解锁 128、E2 核实 curl 路由、E15 决策系统根）、G 组完成（G2 视频选项对话框：画质/字幕/章节/片段 + G4 直播录制 + G6 图库并发闸 4）、K15/D9/D12/A11 完成（三项核实补记 + D9 逐事件开关），详见 GAPS.md 第 12 节）、O1 minidump 完成（dbghelp 小型 dump + feature crash-dump 自检 magic=MDMP PASS）、O6 便携模式完成（portable.flag 数据根切换 + -PortableZip 打包）。
- 2026-12-28 阶段三收尾完成，**三阶段全部收口**：O9 签名链路实测（见 GAPS.md 第 12.7 节）、uTP/SOCKS-only 评估（aria2 1.37 无 uTP；SOCKS 差异已明确报错）、L1 gallery-* CLI 命令（macOS 侧也「待补」，Windows 先行）、L7 headless serve 模式（无界面常驻 REST+MCP）、N8/N10 核实为已对齐补记、P1 内置帮助文档（MarkdownLite + WebView2 离线渲染 10 篇）——全部实测 PASS，详见 GAPS.md 第 12.7–12.8 节。
- 本计划按三个阶段推进，每阶段可编译、可实测、有验收标准（见第 4 节）。

---

## 1. 差距清单（按 MDM-GAP 分组）

> 「现状」栏为 2026-12-28 对 Windows 源码的实际核对结果，不是沿用 macOS 的矩阵描述。

### A. 主窗口与列表

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| A8 | 分组完成通知带「在资源管理器中显示全部」动作 | ✅ 阶段一完成（TrayIcon.BalloonClicked=NIN_BALLOONUSERCLICK；气泡点击打开最近完成文件所在目录，多目录上限 3 个） | ✅ | P1 | 一 |
| A11 | 工具栏动作直达（MDM 无「更多」） | ✅ 核实已实现（计划初版现状过时）：工具栏已为 **11 项直达、无「更多」折叠**（队列启停合成一个切换按钮），对齐 MDM「所有动作直达」口径 | ✅ | P2 | 三 |

### B. 进度窗口

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| B1 | 每任务独立进度窗口 | ✅ 阶段一完成（`_progressWindows: Dictionary<Guid, TaskProgressWindow>`，同任务复用、不同任务各开各的，主窗口退出统一关闭） | ✅ | P1 | 一 |
| B3 | 连接表 geo 国家 / RTT | ✅ 阶段三完成（Peers tab 新增「国家」「RTT」两列；`PeerGeoStore`：特殊段离线标签（局域网/回环/运营商内网/链路本地）+ 本地持久缓存 geo-cache.json（ip→国家码，上限 1 万条）+ ip-api 批量解析（100 IP/次、全局节流 4.5 秒、失败不缓存不伪造）；`PeerRttStore`：ICMP 实测 1 秒超时、缓存 60 秒、并发上限 8，不通显示「-」；`feature peer-geo` lookup/rtt/clear） | ✅ | P2 | 三 |
| B4 | 任务事件流 | ✅ 阶段一完成（Core `TaskEventLog` JSONL 落 `%LOCALAPPDATA%\Siphon\events\`；创建/开始/完成/失败/取消/解锁/自动解压七个记录点；进度窗「事件」tab 倒序 ≤30 条，重启可回看） | ✅ | P1 | 一 |
| B5 | Stop and keep（直播保流，保留已收字节） | 无对应语义（aria2 无 forceSave RPC；原生引擎手动暂停可保留 part，语义近似但不一致） | 不做 | P1 | — |
| B7 | Torrent 五 tab（Files/Peers/Trackers/Pieces/General） | ✅ 阶段一完成（Peers=getPeers 逐连接 ip/客户端/上下行；Trackers=tellStatus.tracker；分片=bitfield 位图按 128 格聚合渲染；进度窗现 9 个 tab） | ✅ | P1 | 一 |

### D. Options 页

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| D4 | Downloads 页：重试/UA/连接数 UI | ✅ 阶段一完成（常规页「重试设置」卡：开关+次数 1–20+间隔 1–3600s，走 `SetAutoRetry`；连接数原已可调 1–32；UA 开关原已就位） | ✅ | P0 | 一 |
| D9 | Sounds：逐事件音效 + 自定义文件 | ✅ 阶段三补齐：自定义 .wav + 测试播放此前已核实存在（计划现状列「无自定义文件」过时）；本轮补 macOS 的**逐事件独立开关**（`EventSoundsDisabled` 列表 + 设置页每行「启用」勾选 + Play 链路传递）。事件 4 类 = macOS 枚举实况（MDM-GAP「六类」文案与 macOS 实现不符，以实现为准），Windows 另含 appStart | ✅ | P2 | 三 |
| D10 | Regional 语言切换页 | ✅ 阶段一完成（新增「区域与语言」页：92 语言 Picker + RTL 预览与方向状态；外观页原有切换保留。注：初版「现状」过时——外观页 E6 已有语言切换） | ✅ | P0 | 一 |
| D12 | 远程设备管理 UI | ✅ 核实已实现（计划现状列过时）：设置页远程区已有**设备列表（名称+配对时间）+ 逐设备「吊销」按钮**，`server.Devices` / `RevokeDevices` API 完整；HTTPS 远程服务 + 配对此前实测 PASS | ✅ | P2 | 三 |

### E. 下载核心

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| E2 | FTP/FTPS | ✅ 阶段三核实（curl 协议族路由已覆盖 ftp/ftps/sftp 等（`IDownloadEngine.CanHandle` → curl-download）；包抓取 `ftp-list` 支持 ftp/ftps LIST（UNIX/DOS 双格式，阶段二实测解析逻辑）。真机 FTP 下载路径未复测：沙箱 NAT 阻断 21 端口数据通道（与阶段二同口径记录）） | ✅ | P2 | 三 |
| E3 | 探测 + 单连接起步语义 | ✅ 阶段三完成（分段引擎 worker 渐进启动：首连接立即开跑，其余按每批 4 个、间隔 500ms 渐进加入，work-stealing 语义不变；<32MB 或并发 <4 时不启用以免白加延迟；telemetry 理由标注「单连接起步、渐进加连（E3）」） | ✅ | P2 | 三 |
| E5 | 稀疏 part 文件 | ✅ 阶段三完成（分段引擎 `RunSegmentedAsync` 打开句柄后 `FSCTL_SET_SPARSE` + `RandomAccess.SetLength`；单流回退 `CopyWholeAsync` 走 `SparseFile.Preallocate`；不支持稀疏的卷静默回退不中断；此前仅 Ed2k/SegmentAssembler 接入） | ✅ | P2 | 三 |
| E6 | 续传状态 `.json` 侧车 | ✅ **核实为已实现**（计划初版「现状」过时）：`ResumeStateStore` `.siphon-resume.json`（url/total/length/etag/last-modified，原子写）+ RFC 7232 强 ETag 校验（`ResumeValidation`），NativeHttpEngine/SegmentAssembler 全链路消费 | ✅ | P1 | 二 |
| E7 | CRC32 校验 + 服务器 Digest 头 | ✅ **核实为已实现**（计划初版「现状」过时）：`ChecksumVerifier` 支持 crc32（8 位 hex 归一化）；`NativeHttpEngine` 消费 RFC 3230 `Digest` 头（sha-256/1/md5/crc32）；分段引擎全文件校验。CLI 实测 crc32 往返 PASS | ✅ | P0 | 一 |
| E9 | 每主机学习上限（观察→限流→衰减） | ✅ 阶段二完成（`HostHealthStore` 失败连击→指数退避冷却 15s→300s；`SegmentHttpEngine.DownloadAsync` 接线：冷却期并发夹紧 1–2 + 失败/成功上报驱动学习曲线） | ✅ | P1 | 二 |
| E11 | 连接数解锁至 128 | ✅ 阶段三完成（`MaxConnections` 32→128 + config 夹紧 1–128 + 设置页 NumberBox 上限 128；段数切分上限保持 SegmentAdvisor 64，连接数与段数语义分离；实测 64 并发 64 段下载 sha256 一致） | ✅ | P2 | 三 |
| E15 | 根证书（Mozilla 包） | ✅ 决策：**与 macOS 同口径不做**（系统根 Schannel/URLSession 已覆盖主流 CA；MDM 矩阵中 macOS 亦为系统根，Mozilla 包标注「可选」；如未来私有 CA 场景出现，可走 curl `--cacert` 扩展，暂不内置） | 不做 | P2 | — |
| E17 | browser-like TLS 指纹重试 | ✅ 阶段三完成（`TlsFingerprintSupport`：判定 403/429/Cloudflare 挑战页→借 yt-dlp 的 curl_cffi `--impersonate` 重试一次（yt-dlp 引擎与播放列表枚举两处接线）；不内置 curl-impersonate（与 macOS 同决策，直链引擎 TLS 指纹受限为已知差异）；`feature tls-fingerprint` 状态/判定查询；实测：探测出最新目标 chrome-152、blocked 判定 403/Cloudflare 命中与「Unsupported URL」不误判均 PASS） | ✅ | P2 | 三 |
| E18 | 站点适配 | ✅ 阶段二完成（新增 archive-org=metadata API 多文件、gofile=wt 令牌+contents API、lulustream=播放器直链提取；archive.org 实测 fav-mallow_mp3 → 5 链接 PASS） | ✅ | P1 | 二 |

### F. Link grabber / 包抓取 / 归档

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| F1 | 页面链接抓取 | ✅ 本轮（`HtmlLinkExtractor` + Link Grabber 网页抓取） | — | — | — |
| F2 | FTP /「Index of」目录包 | ✅ 阶段二完成（`PackageGrabber.ListIndexAsync` BFS 递归 ≤3 层 + `ListFtpAsync` 经系统 curl LIST（UNIX/DOS 双格式）；工具菜单「包抓取」UI；index-list 实测 Mozilla autoindex PASS；FTP 路径未实测（无服务器）） | ✅ | P1 | 二 |
| F3 | Hugging Face 仓库/目录包 | ✅ 阶段二完成（`package-grab action=hf-list`：仓库树 API → 通配过滤 → LFS SHA-256 随任务校验 → 批量入队；实测 tiny-random-bert 10 条 PASS） | ✅ | P1 | 二 |
| F4 | GitHub release/tag 包 | ✅ 阶段二完成（releases/latest 或 /tags/{tag} → 资产清单 + digest SHA-256 → 勾选入队；`SIPHON_GITHUB_TOKEN` 环境变量支持；实测配额 403 时错误明确（匿名配额受限，提示设 Token）） | ✅ | P1 | 二 |
| F5 | 远程 ZIP 预览 | ✅ **UI 已有，阶段一升级**（初版「现状」过时——工具菜单已有单条目版）：现为多选条目 + 自定义目的目录（默认 下载目录\ZIP 名）+ 逐条进度 | ✅ | P1 | 一 |
| F6 | 选择性解包下载（只取所选文件） | ✅ 同 F5：多选批量提取（store/deflate，CRC32 逐条校验，zip-slip 防御） | ✅ | P1 | 一 |
| F7 | 归档测试 | ✅ 本轮（归档页「校验完整性」，zip CRC / 7z t） | — | — | — |
| F8 | 损坏归档修复 | ✅ 本轮（7z 提取重建 `.repair`；macOS 仅重下，Windows 已超出） | — | — | — |
| F9 | Click'n'Load 2 | 本地网关 + `SetClickNLoad` 已有 | ✅ | — | — |
| F10 | 包 / 勾选 / 保存目录树 | ✅ 阶段二完成（Link Grabber：关键字实时过滤 + 按域名分组统计 + 保存子目录；包抓取对话框：相对路径映射子目录） | ✅ | P1 | 二 |
| F11 | HatchZip 就地解压 | 无 | 不做 | — | — |

### G. 视频与图库

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| G1/G5/G8 | yt-dlp 链路 / 工具管理 / 原生 HLS·DASH | 已有（ExternalToolEngine + StreamingEngine + DashSupport） | ✅ | — | — |
| G2 | 章节 / 片段选择 | ⚠️→✅：核实画质/字幕档位此前在 Windows 侧也缺失（计划初版现状列系 macOS 抄写）；本轮一并落地——工具菜单「视频选项下载」对话框（画质 6 档 -f 选择器、字幕语言+嵌入、章节关键字、片段起止 HH:MM:SS/秒数），选项 JSON 随任务存储、yt-dlp 引擎展开为命令行；`feature ytdlp-options` 可预览生成的参数 | ✅ | P2 | 三 |
| G3 | 播放列表 / 频道选集 | ✅ 阶段二完成（`PlaylistSupport.ListOnlineAsync`：yt-dlp --flat-playlist -J 枚举，上限 20000；工具菜单「播放列表选集」对话框：勾选 + 范围选择；依赖本机 yt-dlp，未实测真实列表） | ✅ | P1 | 二 |
| G4 | yt-dlp 直播录制 | ✅ 阶段三完成：对话框「直播录制」开关 → `--hls-use-mpegts --live-from-start`；yt-dlp 引擎统一补 `--concurrent-fragments 8`（与 rust DEFAULT_FRAGMENTS 对齐） | ✅ | P2 | 三 |
| G6 | 图库并发/站点适配 | ✅ 阶段三完成：gallery-dl 进程并发闸（SemaphoreSlim=4，对齐 MDM「4 并发」事实）；gallery-dl 引擎 + 域名识别已有 | ✅ | P2 | 三 |
| G7 | 图库对话框（标签/范围/预览） | ✅ 阶段二完成（`gallery-dl -g --range` 枚举直链 ≤5000；工具菜单「图库抓取」对话框：范围 + 勾选 + 入队；依赖本机 gallery-dl，未实测真实图库） | ✅ | P1 | 二 |

### H. Torrent

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| H3/H4 | 文件选择 / 五 tab | ✅ 同 B7：五 tab 齐了（概览/分段/文件/做种/连接 + Peers/Trackers/分片/事件） | ✅ | P1 | 一 |
| H5/H6/H7/H10/H11/H13 | 做种目标 / 全局与每任务上传限速 / 顺序下载 / Recheck / DHT·LSD·PEX·UPnP | ✅（本轮补齐 H6/H10/H13 的 UI 与参数；每任务限速与 Recheck 原有） | — | — | — |
| H8 | Blocklist | aria2 无对应 RPC | 不做 | — | — |
| H12 | 多文件重命名 | aria2 无单文件重命名 RPC | 不做 | — | — |
| H14 | RSS 订阅规则 | ✅ 阶段二完成（`RssFeeds`：源管理 rss-feeds.json + RSS/Atom 解析 + 标题正则（含 (?<ep>\d+)）+ 每次上限 + 15 分钟轮询挂 `AutomationTick`；设置页新增「RSS 订阅」（21 页）；`feature rss` add/list/remove 实测 PASS） | ✅ | P1 | 二 |
| H15 | 监视文件夹 | MDM 也没有 | 不做 | — | — |

### I. Debrid 与账号

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| I1 | 5 家 debrid 登录 + 自动解锁 | ✅ 本轮（网盘解锁页 + 磁力自动解锁） | — | — | — |
| I2 | 直链解锁不下泄（不进列表/日志） | ✅ 阶段一完成（`TryUnlockMagnetAsync` 日志只记 provider+文件名+字节数；事件流同口径；`DebridService` 全文审查无 URL 落盘点） | ✅ | P0 | 一 |
| I3 | debrid torrents 列表 | ✅ 阶段二完成（网盘解锁页新增「查看账户任务」：5 家 provider 切换 + 字段自适应（filename/name/title、progress、status）+ 刷新） | ✅ | P1 | 二 |

### J. 队列 / 调度 / 完成动作

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| J2 | Scheduler 两页窗口 | ✅ 以等价形态对齐：调度器页 + 队列页（每队列时段窗口/并发模式/上限/独立每小时配额独立编辑）；功能内容全覆盖，仅无独立「Files in queue」第二页（2026-12-28 决策为文档化差异） | ✅ | P2 | 三 |
| J3 | 一次性 / 启动时启动 | ✅ **核实为已实现**：调度器页三模式齐全（每日窗口 / 一次性开始 yyyy-MM-dd HH:mm / 启动时开始） | ✅ | P1 | 二 |
| J6 | 完成动作：休眠 / 挂断 / 倒计时 | ✅ 阶段一完成（新增 hibernate=SetSuspendState(true)、disconnect=rasdial /disconnect 挂断 RAS；睡眠/休眠/关机前 10 秒倒计时确认框，可取消） | ✅ | P1 | 一 |
| 其余 J 组（J1/J5/J7/J8/J9） | 队列树 / RTC 唤醒评估 / 每时限额 / 分组通知 / 使用时限速 | ✅（J8 本轮完成文案分组，动作项归 A8） | — | — | — |

### K. 浏览器集成

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| K1–K14 / K16–K18 | MV3 双内核 / popup / 浮钮 / 拦截 / 媒体嗅探 / 网关自愈 / 交接字段 | ✅（BrowserHost + gateway + 扩展页） | — | — | — |
| K15 | 安装器自动绑定网关 | ✅ 决策：**不做安装器自动绑定**（MDM 无此概念，macOS 也「已改手动」对齐）；Windows 口径 = 手动写入 + **每次启动自愈**（App.xaml.cs 与 macOS `repairIfNeeded` 对齐），设置页「浏览器扩展」页可手动写网关 | ✅ | P2 | 三 |

### L. 自动化与远程

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| L1 | CLI 子命令（gallery-* 等） | ✅ 阶段三完成：`gallery-add`（engine=gallery-dl 直达 /add，支持 --dir/--category/--queue/--later）、`gallery-check`（探测 yt-dlp / gallery-dl 路径、版本与来源，底座 `external-tools` feature）、`serve|headless`。macOS CLI 尚无 gallery-*（GAP 注明「待补」），Windows 先行补齐 MDM 契约 | ✅ | P2 | 三 |
| L2 | IDM 式启动开关 `/d /p /f /a /n /s` | ✅ **核实为已实现**（计划初版「现状」过时）：`LaunchRequest.Parse` 完整支持 /d /p /f /a /n /s /exit /startup，`/` 与 `-` 等价，另有 siphon://add/pause/resume/popup/options/quit | ✅ | P1 | 二 |
| L3/L4/L5 | REST + schema + MCP + server card | ✅（LoopbackApiServer `/schema`、McpServer） | — | — | — |
| L6 | 远程 HTTPS 控制 | ✅（自签证书 + 配对码，实测 PASS） | — | — | — |
| L7 | headless / Docker | ✅ 阶段三完成：CLI `serve|headless` 无界面常驻（CLI 进程内组装与 GUI 相同的 DownloadManager + 本地 REST 17801 + MCP 17802 + Click'n'Load，Ctrl+C 优雅退出，`--no-mcp/--no-click-n-load` 可裁剪）。Docker/Unraid：见 MDM-GAP P7 已定「不做」（Windows 容器镜像 2GB+ 且许可受限，headless CLI + Windows 服务计划任务即可覆盖同一场景） | ✅ | P2 | 三 |
| L9 | 手机 / 远程 Web 页面 | ✅ **核实为已实现**（计划初版「现状」过时）：`RemoteControlServer` 内置单页 Web app（任务列表/添加/暂停/恢复/移除，Bearer token 鉴权，TLS 指纹展示） | ✅ | P1 | 二 |

### M. 系统集成

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| M1–M12 大部分 | 托盘/面板/任务栏进度/音效/通知/Quick Look/回收站/MotW/scheme/netwatch/自启 | ✅（TrayIcon、MiniWindow、TaskbarProgress、EventSoundPlayer、PreviewWindow、ShellFileOperations、SourceTagging） | — | — | — |
| M3 | 全局热键 | ✅ 阶段一完成（`Interop.GlobalHotkey`：HWND_MESSAGE 消息窗 + RegisterHotKey + 子类化 WndProc；默认 Ctrl+Alt+S，手势可配置，被占用明确报错；常规页新增开关与手势输入） | ✅ | P0 | 一 |
| M6 | 任务栏进度 | ✅（Windows 特有，超出 MDM） | — | — | — |

### N. 主题 / 缩放 / i18n

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| N1–N5 | 主题 / 覆盖 / 自定义 / 缩放 | ✅（ThemeManager 10 套 + MaterialManager + UiScale） | — | — | — |
| N6 | 语言覆盖 / 字面量棘轮 | ✅ 阶段二完成（`audit.py --platform windows` 扫描 `windows/src/**/*.cs`（跳过 obj/bin）；基线 `windows/i18n/literal-baseline.txt`：2207 条 / 79 文件；双平台 --check PASS） | ✅ | P1 | 二 |
| N8 | CLDR 数字/日期细化 | ✅ **核实为已对齐**（计划初版「现状」过时）：.NET 8 在 Windows 上默认 ICU 模式（Windows 10 1903+ 系统自带 ICU），CultureInfo/DateTimeFormat/CompareInfo 的数据源就是 CLDR——与 macOS Foundation Locale 同为 CLDR，数字分组、日期/时间、货币、排序全部按区域规则一致解析，无需额外代码 | ✅ | P2 | 三 |
| N10 | 图标集 4 尺寸 | ✅ **核实为已对齐**：AppIcon.ico 内含 16/20/24/32/40/48/64/96/128/256 十个尺寸（实测解析 ICO 目录），远超 MDM 要求的 4 尺寸；托盘 SiphonTray/Dark.ico 亦多尺寸。UI 内符号走系统 Segoe Fluent Icons 字体——与 macOS SF Symbols「系统符号」同口径 | ✅ | P2 | 三 |

### O. 崩溃 / 更新 / 发布

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| O1/O2 | minidump + 符号化 | ✅ 阶段三完成：`MiniDumper`（dbghelp `MiniDumpWriteDump`，小型 dump = 数据段+句柄+卸载模块+线程信息，约 2.2MB）挂 AppDomain 致命异常（IsTerminating），落 `logs\crash-*.dmp`；`feature crash-dump`（status/test/clear），自检实测 magic=MDMP PASS。O2 符号化：dump 内含模块与线程信息，用 WinDbg/VS 加载时按需取符号（构建不带 PDB 分发，与 MDM 口径一致） | ✅ | P2 | 三 |
| O5/O7/O8/O10 | 更新器 / 单实例 / MSI / 版本线 | ✅（AutoUpdater + releases.atom + 签名校验 + MSI） | — | — | — |
| O6 | 便携 zip | ✅ 阶段三完成：`SiphonPaths` 支持 exe 旁 `portable.flag` → 数据根切 `<exe 目录>\Data`（任务/配置/日志随程序目录走，整目录拷走即迁移）；单实例标识按数据目录派生，便携版与安装版天然并存互不干扰；`build-installer.ps1 -PortableZip` 在 MSI 清单 harvest 之后写标记 + README 并压缩出 `Siphon-Portable-<arch>-<ver>.zip`（不进 MSI）；设置页数据目录行显示便携标识 | ✅ | P2 | 三 |
| O9 | 代码签名 | ✅ 阶段三完成：签名链路实测通过（F6 骨架 + 本轮修复与实测，见 GAPS.md 第 12.7 节）。正式签名证书为外部依赖（同 macOS O9「需 Developer ID」口径），凭据到位后 `build-installer.ps1 -SignPfxPath/-SignThumbprint` 或环境变量 `SIPHON_SIGN_*` 即出全签名产物 | ✅（脚本就位 + 链路实测；正式证书待置备） | P1 | 三 |

### P. 生态层

| # | 能力 | Windows 现状 | 差距 | 优先级 | 阶段 |
|---|---|---|---|---|---|
| P1 | 帮助文档 | ✅ 阶段三完成：内置帮助窗口（`HelpWindow`，帮助菜单「帮助文档…」+ Ctrl+F1）——左侧文档列表右侧 WebView2 离线渲染，零依赖 `MarkdownLite` 渲染器（标题/列表/表格/代码块/引用/链接/强调），文档源 = 仓库 `docs/*.md` 9 篇 + README（MDM 是 34 篇，Siphon 文档集本身即此规模）；打包时 `build-installer.ps1` 复制到 `Resources\docs`，开发时向上回溯仓库目录 | ✅ | P2 | 三 |

---

## 2. 分阶段开发计划

每阶段一个 PR / 一批提交；每项完成即在 `windows/GAPS.md` 追加实测记录（构建 0 警告 0 错误 + CLI 冒烟 + UI 实测路径）。

### 阶段一：快赢与核心体验（P0 全部 + B 组 P1）——✅ 2026-12-28 全部完成

> 完成记录与验收结果见 `GAPS.md` 第 10 节。E7 与 F5/F6 经源码核实为「计划初版现状描述过时」：能力早已落地，本轮做的是补记 + 增强（F5/F6 升级为多选批量）。

目标：全部是「Core 已有基础，补接线/补 UI」或小改动，1 个迭代内可完成。

1. **I2 直链不下泄**：`TryUnlockMagnetAsync` 日志去掉 URL（只记 provider + 文件名 + 字节数）；审查 `DebridService`/`SiphonLog` 其余落盘点。
2. **E7**：`checksum-verify` 加 CRC32；`NativeHttpEngine` 消费 `Digest` / `Content-MD5` 响应头即时校验。
3. **M3**：实现 `RegisterHotKey`（Ctrl+Alt+S 可配置），与关于页口径一致。
4. **D4**：Downloads/网络页补 重试次数 / 重试间隔 / 解锁连接数（1–32，预留 128）。
5. **D10**：Options 增「区域与语言」页：语言 Picker（`Localization.Available`）+ RTL 预览 + 缩放入口。
6. **B4**：Core 新增 `TaskEventLog`（JSONL 落盘，状态跃迁写入）；任务进度窗加「事件」tab（倒序 ≤30 条）。
7. **B1**：`TaskProgressWindow` 支持多实例（`Dictionary<Guid, Window>`），每任务独立窗口；行为与托盘/列表双击联动。
8. **B7/H4**：进度窗补 Peers（`aria2.getPeers`：ip/speed/client）/ Trackers（`tellStatus.tracker`）/ Pieces（`bitfield` 位图）三个 tab。
9. **J6**：完成动作补 休眠（Hibernate）/ 挂断（Disconnect）/ 倒计时确认框。
10. **F5/F6**：Link Grabber / 工具菜单加「远程 ZIP…」：输入 URL → 列条目 → 勾选 → 选择性解包下载（复用 remote-zip-* feature）。
11. **A8**：完成通知加动作「在资源管理器中显示全部」（托盘气泡点击打开最后完成任务的目录；分组时打开并多选）。

验收：`dotnet build … -c Debug` 0/0；`siphon feature` 全量冒烟；进度窗五 tab 在真实 BT 任务上有数据；事件页在重启后仍可查看。

### 阶段二：能力新建（P1 缺失项）——✅ 2026-12-28 全部完成

> 其中 E6 / L2 / L9 / J3 四项经源码核实为「计划初版现状描述过时」，能力早已落地，本轮做的是核实补记。B5 Stop and keep 升级为「不做」（aria2 无对应 RPC，原生语义不一致，与 macOS 同决策）。

目标：新建 Core 能力并接 UI，每项独立可验收。

1. **F3 Hugging Face 包**：`hub.rs` 行为 clean-room 重写（仓库树 API → 文件清单 → SHA-256 校验 → 批量入队）。
2. **F4 GitHub release 包**：releases/latest 资产清单 → 勾选下载（复用 html-links/REST，注意 API 配额）。
3. **F2 FTP / Index of 目录包**：递归列目录（上限 10k/500MB 策略对齐）→ 包式批量入队。
4. **F10 包/勾选/保存树**：Link Grabber 结果支持按域名/扩展名分组、勾选与「保存到」子目录树。
5. **H14 RSS 规则**：订阅源管理 + 剧集正则 + 上限 + 队列/子目录；轮询入队（Core + 设置页 + 任务列表标记）。
6. **E18**：`SiteLinkResolver` 增 lulustream / gofile / archive.org 三家适配。
7. **E9**：每主机学习上限（连续 2 次超时→限流，10 分钟衰减），接 HostHealth。
8. **E6**：续传状态 `.siphon.json` 侧车（对齐 macOS 语义：partURL/etag/last-modified/total）。
9. **G3/G7**：播放列表选集对话框（playlist-parse 结果 → 勾选/范围/上限 20000）与图库对话框（gallery-dl 标签/范围/预览）。
10. **I3**：网盘解锁页加「任务列表」区（`ListAsync` 渲染各家 transfer/torrents + 刷新）。
11. **L2**：`Siphon.exe` 启动参数解析 `/d /p /f /a /n /s /exit`（IDM 兼容，大小写与 `-` 等价）。
12. **L9**：远程服务内置 Web 页面（单页任务列表/暂停/恢复，token 鉴权）。
13. **J3**：调度器 UI 补「一次性 / 启动时」两模式（Core 已支持 once）。
14. **N6**：抽取 Windows 字面量基线（对齐 macOS `literal-baseline.txt` 棘轮），接入 `tools/i18n/audit.py`。

验收：每项一条 `feature` CLI 冒烟 + UI 实测记录；RSS 轮询在调度器 tick 内真实触发。

### 阶段三：长尾与工程化（P2）——✅ 全部完成（2026-12-28 收口）

1. **E17**：✅ 2026-12-28 完成——决策：不内置 curl-impersonate（多 10–20MB 分发体积 + 一份签名与许可，且 .NET SslStream 无法定制 ClientHello）；改为借本机 yt-dlp 自带的 curl_cffi 桥接（`--impersonate`）做一次性反爬重试，与 macOS / rust 三端同构。落地：`TlsFingerprintSupport`（`--list-impersonate-targets` 探测按二进制路径+修改时间缓存，取最新 Chrome 指纹）、`ExternalToolEngine`/`PlaylistSupport` 失败且 `LooksBlocked`（403/429/cloudflare/captcha/challenge 等模式，与 rust 端一致）时重试一次、设置页高级区说明 + `feature tls-fingerprint` 查询。直链引擎的 TLS 指纹伪装记入 GAPS.md 差异表。
2. **B3**：✅ 2026-12-28 完成——`PeerGeo.cs`（geo 三层数据源 + ICMP RTT）接 Peers tab 两列 + `feature peer-geo`；实测见 GAPS.md 第 12 节。与 macOS「空字段宁可移除」的决策不同，Windows 用真实数据源补齐了 MDM 的 geo/RTT 契约（geo 为在线批量解析 + 本地缓存，RTT 为 ICMP 实测，均如实标注来源与失败态）。
3. **E2/E3/E5/E11/E15**：✅ 2026-12-28 完成——E2 核实 curl 路由已覆盖（真机 FTP 待复测）；E3 单连接起步渐进加连；E5 稀疏预分配接入分段引擎（分段 + 单流两路径）；E11 连接数解锁 128；E15 决策「与 macOS 同口径不做（系统根）」。实测见 GAPS.md 第 12.2 节。
4. **G2/G4/G6**：✅ 2026-12-28 完成——G2 视频/字幕/章节/片段选项对话框（核实 Windows 侧画质/字幕此前也缺，一并落地）；G4 直播录制开关（--hls-use-mpegts --live-from-start）+ 引擎统一 --concurrent-fragments 8；G6 gallery-dl 进程并发闸 = 4。见 GAPS.md 第 12.3 节。
5. **uTP/SOCKS-only**：✅ 2026-12-28 评估完成——uTP：aria2 1.37.0 无任何 uTP 选项（`--help=bt` 全量核对），peer wire 仅 TCP，uTP 属内核级缺失、不可标注也不可配置，记入内核差异；SOCKS：BT/磁力/Metalink 不支持 SOCKS 代理（`--all-proxy` 仅 http），Windows 已实现「明确报错而非静默直连」（Aria2Engine.cs），HTTP(S) 全引擎链路 SOCKS5 已覆盖（原生/分段/HLS/DASH/curl/yt-dlp/gallery-dl）。见 GAPS.md 第 12.8 节。
6. **K15/D9/D12/A11**：✅ 2026-12-28 完成——K15 决策「不做安装器自动绑定（MDM 无此概念），手动 + 启动自愈已对齐」；D9 补逐事件独立开关（自定义 .wav 与测试播放核实已存在）；D12 设备列表/吊销 UI 核实已完整；A11 工具栏 11 项直达核实已无「更多」。四项中三项为核实补记，见 GAPS.md 第 12.4 节。
7. **O1**：✅ 2026-12-28 完成——`MiniDumper.cs`（dbghelp `MiniDumpWriteDump` 小型 dump）挂致命异常 + `feature crash-dump`（status/test/clear）；自检写真实 dump 验证 magic=MDMP PASS。见 GAPS.md 第 12.5 节。
8. **O6**：✅ 2026-12-28 完成——便携模式（`portable.flag` → `<exe 目录>\Data` 数据根）+ `-PortableZip` 打包开关；`crash-dump`/peer-geo 双 feature 实测数据根切换 PASS。见 GAPS.md 第 12.6 节。
9. **O9**：✅ 2026-12-28 完成——签名链路自签证书端到端实测（exe/dll/MSI 签名 + RFC3161 时间戳 + verify），修复 `Get-SignTool` 非版本目录排序 bug，新增 CI 环境变量凭据（`SIPHON_SIGN_PFX` 等）与 `-AllowUntrustedRoot` 自签放行开关，修脚本正常完成仍透传退出码 1 的问题。正式 CA 证书待置备，见 GAPS.md 第 12.7 节。
10. **L1/L7/N8/N10/P1**：✅ 2026-12-28 全部完成——CLI `gallery-add/gallery-check`（`external-tools` feature，冒烟 PASS）；CLI `serve|headless`（无界面常驻 REST+MCP，实测 api-status/gallery-add/list 全链路 PASS）；N8/N10 核实为已对齐补记（ICU=CLDR；AppIcon.ico 10 尺寸实测）；内置帮助文档窗口（MarkdownLite + WebView2，10 篇离线渲染冒烟 PASS，含表格）。uTP/SOCKS-only 评估结论见第 5 项。至此阶段三全部条目收口。
8. **L1** CLI gallery-* 命令；**N8/N10** CLDR 细化与图标集；**P1** 帮助文档工程（34 篇迁移）。

验收：各 P2 项完成或写明「不做/差异保留」决策，进入 `GAPS.md` 的 WONTFIX/差异表。

---

## 3. 明确不做（与 macOS 同决策）

| 项 | 理由 |
|---|---|
| H8 Blocklist | aria2 无对应 RPC，需换内核 |
| H12 种子内单文件重命名 | aria2 无单文件重命名 RPC |
| H15 监视文件夹 | MDM 也没有 |
| F11 HatchZip | 低频，按需再议 |
| Safari 包装 | 平台不适用 |

---

## 4. 度量

- 完成定义：三条件（消费点/入口/效果）全满足，且在 `GAPS.md` 有实测记录行。
- 每阶段结束时统计：`对齐 / 部分 / 缺失 / 不做` 四档计数变化，更新本文件第 0 节结论。
