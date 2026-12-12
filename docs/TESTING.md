# 验证与回归

> `verify.sh` 的 34 步里每一步在防什么、哪些断言是「修过的 bug 不许回来」。
> 返回 [README](../README.md) · 构建方式与提交前流程见 [CONTRIBUTING.md](../CONTRIBUTING.md)

## 运行方式

```bash
./scripts/typecheck.sh   # 约 40 秒，只做类型检查，改代码时的循环
./scripts/verify.sh      # 全量 34 步，提交前必跑
```

不要用管道接 `tail` 运行 `verify.sh`：退出码会被管道末端的命令覆盖。

以下套件只覆盖 macOS 端。Windows 端用 `windows/scripts/regression.ps1`，Rust 端用 `cargo test --manifest-path rust/Cargo.toml`，三者各自独立、互不替代。

## 34 步套件的组成

`verify.sh` 共 34 步：编译、MD4/eD2K 官方向量（14 项）、HLS/DASH 解析（21 项）、并发有序落盘端到端、**真实 aria2 进程 + JSON-RPC 下载 + 字节校验**（本机缺 aria2c 时打印 SKIP；CI 设 `SIPHON_REQUIRE_ARIA2=1` 时直接失败）、**协议矩阵 124 条断言**——协议检测全表、专用链解码、M3U/PLS/ASX/WPL/JSON 解析、AWS SigV4（与独立 Python 实现的参考签名逐字节比对）、`EXT-X-MAP`、aria2 选项映射、URI 规范化、`file://` / `data:` / libcurl 三种真实落盘端到端、**迅雷链 → 规范化 → 真实 aria2 → 落盘字节校验**的完整链路，以及新增的 **PAC 解析器**（JavaScriptCore 执行 + 指令解析）与 **MCP JSON-RPC + Webhook 签名/载荷**测试。其中包含三条回归断言：`aria2.tellActive` 只接受可选的 keys 数组，早期误传 `(offset, num)` 会让 RPC 报错并被 `poll()` 吞掉，导致进度轮询整体失效；`ipfs://CID` 规范化不得带尾斜杠（否则网关 404）；分段下载进度必须按字节而非段数上报。三者均已修正并加入自动化验证。

## 安全与工程化回归

后续安全加固也各有独立回归：本地接口令牌不再经 `/ping` 下发（0600 引导文件 + 权限/符号链接校验）、自动更新强制 HTTPS 与完整 SHA-256 并校验更新包签名身份、文件名与归档条目净化（Zip Slip / 符号链接 / 解压炸弹）、`Content-Length` 分片解析、REST/MCP handler 的 MainActor 隔离、校验和全引擎覆盖、Webhook SSRF 与载荷脱敏、发布签名资产一致性。

最近一批工程化收尾：MCP 与边下边播服务器的 Host 空值 / `Content-Length` 解析和 REST 端统一（含 DNS rebinding 回归断言），预览令牌改为 `SecRandomCopyBytes` 派生的 256-bit 值并做常量时间比较；新增 `CompletionSizePolicy`，让 curl / `file:` / `data:` / scp / rsync / NFS 引擎在报 `.completed` 前用**独立字节数**（curl `%{size_download}` + 续传偏移、源文件大小、解码后载荷长度）核对落盘文件，零字节或截断不再被当成功；关键路径的静默 `try?` / 空 `catch` 改为 `os_log` 上报。第 32 步同时覆盖校验和策略与完成尺寸策略，第 34 步校验发布资产、脚本语法、源码清单一致性和 README 关键声明。

## 界面与集成回归

下载弹窗同样有回归断言（第 33 步）：所有新任务必须经 `DownloadStore.add` 统一走 `DownloadPopupController.present`（启动恢复不经过该入口，不会误弹）；面板必须是 `nonactivatingPanel` 悬浮层，弹出不得把主窗口翻到最前（`siphon://add` 处理器不再调用主窗口）；弹窗内容必须包含 `segmentSnapshot` 分段进度，偏好设置里的 `Siphon.popupOnDownload` 开关必须真实生效；弹窗底板必须是实心 `PopupSurface`（禁止 `.bar` 材质 / `NSVisualEffectView`，否则桌面会透出来）。列表批量操作也有断言：选择状态必须是 `selectedTaskIDs` 集合、`List(selection:)` 挂集合绑定、批量条与批量右键菜单存在、删除走 `pendingDeleteIDs` 统一确认、「任务」菜单必须提供所选操作。凭证作用域测试的固定端口 fixture 前会先清理上次中断遗留的 `echo_server` 孤儿进程，避免「端口被占」的假失败。

## CI

GitHub Actions 在每次 push / PR 上执行 `swift build --package-path macos` 与完整 34 步套件；`./scripts/verify.sh` 请直接运行（不要用管道接 `tail`，否则退出码会被管道末端的命令覆盖）。第 34 步曾因 `SiphonCLI` 目标断言仍读根目录 `Package.swift` 而在 main 上失败；清单迁入 `macos/` 后已改为 `macos/Package.swift`。

## 端口卫生

套件用固定端口（18765–18791）跑真实网络用例。启动时会先清理上一轮中断遗留的 python `http.server` 与 aria2c 测试 daemon：遗留的监听者会让就绪探测（纯 TCP connect）连到错误对端，套件于是把守护进程的行为报成引擎缺陷——曾因此出现第 14 步「预分配 `.part` 被当作全零发布」与第 17 步 RSS「seed run recorded both guids: got []」这两类假失败——两者都被误判为既有回归，实际是残留进程占着 18790 / 18791。`NativeHTTPResumeTests` 另在启动 fixture 前预检端口占用，占用时直接以可执行提示退出，不再静默测量陌生进程。

## 给改动补一条断言

新能力落地时同时补一条机械断言，否则它会在下一次重构里被静默删掉。项目里有两类写法：

1. **源码文本断言**（`scripts/verify.sh` 第 34 步）：`grep -q "符号" 文件` 证明关键调用还在，`! grep -q` 证明某种错误写法没有回来。目标路径优先用文件组 glob（如 `Views/ContentView*.swift`），而非单个文件名——拆分文件后断言不会失效。
2. **行为断言**：在 `macos/Tests/<主题>/main.swift` 里写一个可独立 `swiftc` 编译的最小程序，用真实 fixture（本地 HTTP 服务、模拟 peer、真实 aria2 进程）跑到字节级结论，再在第 N 步里编译执行。

两条经验：

- 加了新源文件要同步 `verify.sh` 的硬编码编译数组（`PROTOCOL_SOURCES`、aria2 / updater / preview 的用例清单），否则第 34 步前的编译会缺符号。
- 断言写的文件名如果会被拆分，改成 glob；断言里带的 `private` 前缀在可见性降级后会失效，需同步去掉。
