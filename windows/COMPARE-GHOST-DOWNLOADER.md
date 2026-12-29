# Windows 版 × Ghost-Downloader-3 对比与优化建议

> 建立日期：2026-12-29 · 基准：Ghost-Downloader-3 `main@8459b75`（v4.7.3，2026-12-27）× Siphon Windows 0.6.4（提交 ce2cfab）
> 参考源码：`../Download Manager/Ghost-Downloader-3/`（Python 302 文件 / PySide6，Qt 前端 + asyncio 引擎；Windows/macOS/Linux/Android 四端）
> 本文只做对照与建议，不修改矩阵类文档（MDM-GAP-VERIFIED.md 口径不变）。

> **2026-12-30 实施状态**：G1–G6 已落地（提交见 git log）。
> - **G1 结论修正**：复核发现报告初判有误——`SegmentHttpEngine` 本就是单文件稀疏预分配 + `RandomAccess` 随机偏移直写（`.siphon-seg-part`），完成后原子改名，**从无拷贝拼装**；`SegmentAssembler` 更是直接写最终目标文件。G1 已达标，无需改造。
> - **G3** ✅ `SegmentHttpEngine` 增加看门狗：曾有进展的分段停滞 5 秒（STALL_TAKEOVER_SECONDS 口径）即被取消连接、区间释放回队列，兜底 CancelAfter 从 600s 降到只管无进展连接；另补 RFC 9110 §14.4 Content-Range 区间回包校验。
> - **G2** ✅ 分段引擎每次新请求经 `urlProvider` 重新取址（运行中 relink 在分段边界无缝生效）；`RefreshDownloadAddressAsync` 对下载中/排队任务先探测新地址总长（不一致拒绝热切换），单流引擎换址走 Pause→Resume 续传。
> - **G4** ✅ `GitHubAccelerator`：内置 ghproxy 家族镜像清单 + HF 整域替换（hf-mirror），频闪竞速（400ms 错峰、Range 0-0 探测、总长一致才参选），胜出缓存 10 分钟、全败回落原站；装饰器接入 EngineRouter，设置页「网络/代理」可开关与自定义清单（默认关）。
> - **G6** ✅ `SiteFingerprintPolicy`（"站点=目标" 快照，仿 SiteTrust）：命中站点路由直接走 yt-dlp 桥接并首跑即 `--impersonate`，不再等 403 后重试；设置页可添加/删除指纹站点。
> - **G5 一期** ✅ `ZipBrowseSupport`：两次小 Range 请求拉中央目录（EOCD/ZIP64 定位 + 目录块），条目列表标注「可提取/未下载」；已落盘条目支持 STORED 原样导出与 DEFLATED 解流导出（右键菜单「浏览压缩包…」）。二期 SparseView 按需下载未做。
> - 测试：新增 7 条纯逻辑测试（竞速变换/指纹表/ZIP 解析与截断提取），全量 265/265；构建 0 错 0 警；i18n 审计回到基线 5。
>
> **2026-12-30 第二批（G7–G13）**：
> - **G7** ✅ `BilibiliDeepPack`：弹幕 protobuf（`DmSegMobileReply.elems`）/ XML 解析 → ASS/XML 落盘；`/x/web-interface/view` 分 P 与合集解析、勾选批量入队；片段截取复用 `YtDlpOptions` + 本机 `ffmpeg --ffmpeg-location`。UI：主菜单「B 站分 P / 弹幕 / 片段…」；feature `bili-pages`。
> - **G8** ✅ 复核发现扩展 `page.js` 视频跟随浮层按钮与 `popup.html`「本页媒体」面板已存在（初判落后）；本次增强：媒体列表去重 + 类型筛选（HLS/DASH/视频/音频）+ 勾选发送 + 浮层按钮右键联动打开列表面板，扩展版本 0.6.3。
> - **G9** ✅ `ConflictQueue` 按磁盘实况排队裁决（覆盖/重命名/跳过/全选策略），设置页新增「冲突时逐个询问」，`AddOptions.ConflictPolicy` 承接裁决结果；feature `conflict-check`。
> - **G10** ✅ `windows/features/<pack>/manifest.json` 站点解析包目录约定 + `SitePackRegistry` 加载/匹配/应用（内置 bilibili、youtube 两包），随应用分发；插件市场后置；feature `site-packs`。
> - **G11** ✅ Android 端不做，轻替代落地：`RemoteControlServer` 手机友好配对页（按请求 Host 生成二维码 SVG + 8 位短码自动配对 + 多行链接批量推送 + 任务列表），设置页「手机推送」卡一键启动、Canvas 二维码与复制配对链接；feature `remote-qr`。
> - **G12** ✅ `windows/docs/adr/0001–0007` 七篇决策记录（直写与停滞接管、运行中 relink、镜像竞速默认关、站点指纹桥接、冲突队列、手机配对页、bootstrap 清单与可写目录自更新）。
> - **G13** ✅ `BootstrapLists`：应用经全局代理后台拉取 bootstrap 清单并缓存（TTL 24h、2MB 上限、内容校验、原子替换），内置快照兜底，H9 公共 tracker 优先消费缓存；`UpdateChecker.CanSelfUpdate()` 可写目录探针守卫；设置页订阅卡与 feature `bootstrap-refresh`。
> - 测试：新增 6 条纯逻辑测试（B 站 BV/分 P/弹幕 protobuf/ASS、冲突队列、站点包、bootstrap 校验），全量 271/271；构建 0 错 0 警；i18n +59 键、92 语言目录重生成、审计回到基线 5。

---

## 0. 项目画像

| | Ghost-Downloader-3 | Siphon Windows |
|---|---|---|
| 技术栈 | Python + PySide6（QFluentWidgets fork）+ wreq（Rust TLS 库）；Android 端 Compose | C#/.NET 8 + WinUI 3，自包含 MSI |
| 引擎 | 自研 asyncio HTTP 引擎（wreq 全浏览器 TLS 指纹）+ 插件 pack 承载全部协议/站点 | 分段 HTTP 自研；BT = aria2c 外挂；FTP = curl.exe；TLS = yt-dlp 桥接 |
| 架构 | `features/<pack>` 插件制：每个 pack 自带 manifest/task/卡片 UI/i18n，可隔离安装（插件市场 ADR 0043） | 功能内聚在 Siphon.Core，REST/CLI feature 注册（FeatureRegistry） |
| 文档纪律 | 43 篇 ADR + GLOSSARY 锁名词 + CLAUDE.md 动词表 | MDM-GAP 系列矩阵 + 内置 10 篇帮助 |
| 测试 | 65 个测试文件，pack 与引擎均有 pytest | 252 个 [Fact]（自定义 runner），BT/引擎端到端无覆盖 |

---

## 1. 值得吸收的能力（按收益排序）

### P0 —— 直接对标、收益立现

| # | 能力 | Ghost 的做法（证据） | Siphon 现状 | 建议 |
|---|---|---|---|---|
| G1 | **分段直写，免合并** | `FileWriter.write(offset, chunk)` 随机位置 pwrite + 批量落盘（`app/platform/file_writer.py`），多 subworker 各写各的区间，完成即文件就绪 | `SegmentHttpEngine` 分段落 part 文件，完成后 `SegmentAssembler` 拼装成成品 | 改为对目标文件按偏移写入（`FileStream.Seek + Write`，FileShare.ReadWrite 已在用）。收益：完成瞬间可用、断电不丢已完成字节、省一次全文件拷贝；SSD 上还能省临时空间峰值 |
| G2 | **下载途中热编辑任务** | `HttpTask.canEdit = True` + `relink()`（`features/http_pack/task.py:77`）：换链接（校验文件大小与 Range 支持）、换 UA/请求头/代理，进度不丢 | E21 刷新地址只在 stopped/error 态生效；UA/头/代理改动需重建任务 | 把 E21 升级为「运行中 relink」：同大小校验通过即无缝换源续传。MDM 0.6.x 也没有这个，属于超越两个参考的机会 |
| G3 | **停滞接管** | `STALL_TAKEOVER_SECONDS = 5`：subworker 5 秒无进展即被健康 worker 吞并（`_mergeRight`），`MAX_BAD_RANGE_RESPONSES = 3` 容错 | 有慢段抢占与 stall 排队（H19），但无「把停滞段区间实时转给活跃连接」 | 慢段/停滞段的区间再分配到活跃 subworker，消尾段长尾。与现有 SegmentTelemetry 数据可直接对接 |
| G4 | **内置 GitHub / HuggingFace 加速** | `features/github_pack/config.py`：可编辑 ghproxy 镜像列表 + `app/sources.py` `staggered_race` 多源竞速取最新可用镜像 | 有通用 MirrorSupport/MirrorFailover，但无内置 GitHub/HF 镜像源与竞速探测 | 新增「GitHub 加速」开关：release/zip 链接自动走镜像竞速（Ghost 的镜像清单可白嫖），命中失败自动回落原站 |
| G5 | **ZIP 边下边看、按需解压** | `features/zip_pack`：Range 读 ZIP 尾部中央目录（`TAIL_SIZE=(64<<10)+98`）→ 列出条目 → 只下载选中文件（SparseView）；支持 STORED/DEFLATE/BZIP2/LZMA/ZSTD | ArchiveSupport 只做下载后自动解压/测试/修复 | 对 >100MB ZIP 探测中央目录，任务页加「浏览压缩包」；选择性下载既是体验差异也是流量省钱 |

### P1 —— 明显加分，工作量中等

| # | 能力 | Ghost 的做法 | Siphon 现状 | 建议 |
|---|---|---|---|---|
| G6 | **全量浏览器 TLS 指纹** | wreq `Emulation`（Chrome/Edge/Firefox/Safari-iOS 全家族）按站点 UA 自动匹配（`app/client.py:matchEmulation`），HTTP/2 窗口都可调（ADR 0041） | TlsFingerprintSupport 只在反爬 403/429 时借 yt-dlp `--impersonate` 重试一次 | 保持 yt-dlp 桥接为主的决策合理（README 已论证不内置 curl-impersonate）；可加「站点级默认指纹」配置：命中记录的站点直接走桥接而非失败后重试 |
| G7 | **B 站深度包** | 账号登录态、弹幕下载（`bili_pack/danmaku.py`）、播放列表/合集分 P、**截取片段**（frame-sheet 视觉选段 `cards.py:475`） | yt-dlp 引擎覆盖基础解析；仅字幕/音轨已做 | 优先弹幕下载与合集分 P 批量（yt-dlp 已给数据，差的是任务拆分与 UI）；片段截取依赖 ffmpeg 已在包内（ffmpeg_pack 同款思路） |
| G8 | **浏览器扩展「视频跟随」按钮** | 下载按钮覆盖在视频画面上，点一下即接管，扩展窗口列出页面全部媒体（README） | 扩展为通用资源捕获（macOS 共用扩展） | 在扩展里加媒体列表面板与视频浮层按钮，Siphon 协议只需复用现有 native messaging |
| G9 | **名称冲突交互队列** | `name_conflict_queue.py` + ADR 0014「disk is the truth」：冲突按磁盘实况排队、逐个裁决 | UniquePath 自动改名/防碰撞，无交互裁决 | 冲突时弹统一裁决对话框（覆盖/重命名/跳过/全选策略），比静默改名更符合下载器预期 |

### P2 —— 长线/生态

| # | 能力 | Ghost 的做法 | 建议 |
|---|---|---|---|
| G10 | 插件市场（`market_service.py` + 隔离 pack，ADR 0043） | Siphon 的 FeatureRegistry 已有 feature 概念；可先把「站点解析包」做成目录约定（如 windows/features/），市场后置 |
| G11 | Android 客户端 | 不建议做；Windows 产品聚焦桌面，可把「手机推送链接到 PC」作为轻替代（CLI send 已有，差一个对外的二维码/短码配对页） |
| G12 | 43 篇 ADR 的决策记录纪律 | Siphon 文档强在矩阵核对、弱在决策留痕。后续大决策（如 G1 改直写）按 Ghost 格式补 ADR，成本极低、收益在回溯 |
| G13 | 自更新 bootstrap 列表（ADR 0016/0037：应用拉取 bootstrap 清单、可写目录自更新） | Siphon 有 UpdateChecker；升级安装走 MSI。可暂不动 |

### Ghost 也值得学、但与 MDM 对齐不冲突的工程细节

- **RFC 9110 §14.4 Content-Range 严格校验**（`matchRange`）：Siphon 的续传校验已强（强 ETag/If-Range），补一条 Content-Range 区间回包匹配即可。
- **永久错误提前判死**（`PERMANENT_STATUS` 401/403/404/410/451 不重试、`FATAL_IO_ERRNO` 磁盘满/只读立即停）：避免无意义重试烧时间。
- **动词表 + 名词锁定**（CLAUDE.md）：Siphon 注释与 L10n 键可受益于同一动词语义表。

---

## 2. Siphon 已有、Ghost 没有的（无需动）

- aria2 外挂 BT（Ghost 自研 BT 较轻）、debrid 6 家、HLS 流媒体引擎、eD2K、WebDAV/S3/IPFS/SCP/rsync、Metalink、RSS 规则、Webhook/MCP/CLI 30 命令、ClickNLoad、批量序列、约束恢复校验（强 ETag）、崩溃 minidump、约束更严的 MDM 对齐矩阵。
- 双方都有 aria2 RPC 兼容层（Siphon `Aria2Compat.cs` 414 行）——L10 收尾建议对照 Ghost 的 `aria2_rpc.py`（HTTP+WS 双通道、batch 请求、2MB 请求上限）补齐差异。

---

## 3. 建议的落地顺序

1. **G1 分段直写免合并**（架构性，越早改成本越低；G3/G5 都依赖它）
2. **G3 停滞段区间转移 + G2 运行中 relink**（同一批引擎改动，测试可共享）
3. **G4 GitHub/HF 加速 + G6 站点级指纹**（一批站点体验项）
4. **G5 ZIP 边下边看**（UI 工作量大，可拆两期：先中央目录浏览，后 SparseView 按需下载）
5. G7/G8/G9 按用户反馈排期（✅ 已落地，见顶部第二批状态）
6. G10/G11 轻替代/G12/G13 已落地；下一阶段可做 G5 二期 SparseView 按需下载、G10 插件市场与 L10 aria2 RPC 差异补齐
