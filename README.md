# Siphon · 虹吸

<p align="center">
  <img src="macos/Resources/AppIcon-Preview.png" width="180" alt="Siphon macOS app icon">
</p>

<p align="center">
  <img src="macos/Resources/UI-Preview.png" width="720" alt="Siphon unified glass toolbar and new window controls on macOS 27">
</p>

**多平台原生全协议下载管理器。** 仓库当前有三套客户端：macOS（Swift / SwiftUI，功能基线）、Windows（C# / .NET 8 + WinUI 3，P0 最小可用链路）与 Rust（15 crate Cargo workspace，egui UI，面向 macOS / Windows / Linux）。三端不共享代码，只共享 `shared/` 下的文案键集、规则用例与跨语言契约。

macOS 版的核心思路：**用 Swift 原生引擎承担通用协议，用 aria2 承担 BT 类内核，用一层 URI 适配把专用链 / 网关 / 系统工具统一成可下载请求，用 SwiftUI/AppKit 做符合 macOS HIG、macOS 26+ 液态玻璃（Liquid Glass）的原生界面。**

> **为什么叫虹吸**：虹吸跨过落差，靠一根连续管道把远端的流体自发引到本处。数据从远端流入本处、从多段汇成单一文件，是同一种形状。

### 平台与状态

| 平台 | 技术栈 | 当前状态 | 构建与文档 |
|---|---|---|---|
| **macOS（功能基线）** | Swift 6.4 / SwiftUI / AppKit | v0.6.4 已发布；本 README 的能力摘要、安装资产与验证步骤均指这一端 | `./scripts/build-app.sh`，见下文「从源码构建（macOS）」 |
| **Windows** | C# / .NET 8 / WinUI 3（Windows App SDK 1.8） | P0 最小可用链路已跑通：原生 HTTP、aria2、浏览器网关、CLI 共用同一份任务状态；剩余差距见 [windows/GAPS.md](windows/GAPS.md) | `dotnet build windows\Siphon.sln -p:Platform=x64`，见 [windows/README.md](windows/README.md) |
| **Rust（跨平台）** | Rust / egui + eframe | 阶段 1–3 完成：九引擎、aria2 兼容 RPC、REST / MCP、CLI、Native Messaging、macOS 自更新；远程控制与扩展生态未开始 | `cargo build --manifest-path rust/Cargo.toml`，见 [rust/README.md](rust/README.md) |

三端不共享代码，只共享 `shared/` 下的文案键集、契约与规则用例；各自独立构建链，根目录不放任何语言的包清单。

### macOS 客户端

- 语言：Swift 6.4（Swift 5.10 工具链兼容模式）
- 最低系统：macOS 14 (Sonoma)；**macOS 26+ 启用完整液态玻璃窗口**，前提是二进制 linked SDK ≥ 26（由构建脚本保证，见 [docs/UI.md](docs/UI.md)）；14/15 自动降级为材质外观（同一二进制）
- 依赖：零第三方 Swift 包；仅系统框架（Foundation / SwiftUI / AppKit / Network / CommonCrypto / Security）
- 外部二进制：`aria2c`（可选，BT / Magnet / Metalink / SFTP 需要）；系统 `curl` / `scp` / `rsync` / `mount_*`（按需调用，不捆绑）；`ffmpeg`（可选，仅 HLS 重封装为通用 MP4 时需要，DASH 用 AVFoundation 无损导出）
- 许可证：MIT（见 [LICENSE](LICENSE)）；aria2 以独立进程调用，不随仓库分发，见 [许可证与第三方](#许可证与第三方)

---

## 能力摘要（macOS 客户端）

| 维度 | 现状 |
|---|---|
| 协议 | 30+ 种真实可下：HTTP(S) / FTP / SFTP / BT / Magnet / Metalink、HLS（TS 与 fMP4）/ DASH、eD2K 客户端传输、FTPS / SMB / TFTP / RTSP 等 curl 族、SCP / rsync / NFS / AFP、`file://` / `data:` / 8 种批量列表。完整矩阵与边界见 [docs/PROTOCOLS.md](docs/PROTOCOLS.md) |
| 传输 | 原生 HTTP 引擎（Range 分段 + 动态分段 work-stealing + 多 CDN 故障转移 + 就地扩容 + 低速熔断）；aria2 作 BT 类内核；HLS / DASH 共用有序分段装配器 |
| 任务 | 命名队列、并发 / 顺序模式、下载时段窗口、令牌桶限速、按任务代理 / PAC、重试策略、自动归类归档、终态 Webhook |
| 界面 | MDM 契约的交互层：五态状态机、分类树 + 14 槽可排序列表、8 槽工具栏（含「更多」菜单承载低频动作）、单一设置窗口（⌘,，侧栏 18 页含简洁/高级两档）、独立进度窗口（含 BT 五标签页）、10 套主题、100–200% 缩放、87 种语言选择器 |
| 集成 | 浏览器扩展（MV3，接管判定 / 页面拦截 / 视频浮钮 / 51 locale）、REST + MCP + CLI 三通道、`siphon://` scheme、Dock 进度、菜单栏面板、通知动作、Quick Look |
| 工程 | 257 个 Swift 源文件（另 39 个测试文件）、业务源码单文件 ≤ 500 行（3 份生成式语言目录各 692 行）、零第三方 Swift 包依赖、34 步可复现验证 + 额外守卫、GitHub Actions CI |

---

## 安装（macOS）

最新发布：**v0.6.4**（build 12）— <https://github.com/XINKEJU/Siphon/releases/tag/v0.6.4>

| 资产 | 说明 |
|---|---|
| `Siphon-0.6.4.dmg` | 可拖拽安装的 DMG（约 11 MB，arm64） |
| `Siphon-0.6.4.zip` | 自更新优先使用的压缩包（约 10.6 MB，arm64） |
| `checksums.txt` | 上述资产的 SHA-256，用 `shasum -a 256 -c checksums.txt` 校验 |

> **其他平台**：Windows 端提供 per-user MSI 构建脚本（`windows/installer/build-installer.ps1`），Rust 端有 `rust/scripts/package-macos.sh`；两端目前都不上传 Release 资产，需自行构建。版本号各自独立，不要求与 macOS 端一致。

> **签名状态**：当前产物为 **adhoc 签名、未公证**（本机无 Developer ID 证书）。从网络下载的文件带 `com.apple.quarantine`，Gatekeeper 会拦截——首次打开请右键点「打开」，或执行 `xattr -dr com.apple.quarantine /Applications/Siphon.app`。正式分发需要 Developer ID + 公证，流程见 [CONTRIBUTING.md](CONTRIBUTING.md) 的「签名、沙盒与公证」一节；更新默认从 GitHub Releases 取版本与资产摘要，安装前会校验资产 SHA-256、bundle ID 与代码签名身份（`UpdateChecker.verifyStagedBundle`）；自定义 JSON 更新源还要求 Ed25519 签名。发现链路优先读不计配额的 `releases.atom` 与 `releases/expanded_assets/{tag}`（REST 的匿名配额只有 60 次/小时/IP），安装交给一个 detached 助手在本进程退出后替换 bundle，失败会回滚。发版走 `.github/workflows/release.yml`：`git tag vX.Y.Z && git push origin vX.Y.Z` 即产出 `.zip` / `.dmg` / `checksums.txt` 并创建 Release。

## 从源码构建（macOS）

```bash
# 1) 全量验证：编译 + 官方向量 + 解析 + 分段装配 + 真实 aria2 RPC + 协议矩阵端到端（34 步）
./scripts/verify.sh

# 2) 改代码时的快循环：约 40 秒，只做类型检查、不留产物
./scripts/typecheck.sh

# 3) 生成可双击运行的 .app（自动捆绑图标、aria2c / ffmpeg 及其依赖库）
brew install aria2            # 若尚未安装，BT 类协议需要
./scripts/build-app.sh
open build/Siphon.app

# 4) 生成可拖拽安装的 DMG（自动挂载校验签名后卸载）
./scripts/make-dmg.sh
```

全新 clone 后一条 `./scripts/build-app.sh` 即可得到带图标的 `.app`（缺图标时会自动调用 `make-icon.sh`）。`aria2c` 查找顺序：app bundle → `~/Library/Application Support/Siphon/` → `PATH` → 常见绝对路径；可用 `ARIA2C=/path/to/aria2c ./scripts/build-app.sh` 指定。完整的环境要求、打包细节与 MCP / 扩展安装说明见 [CONTRIBUTING.md](CONTRIBUTING.md)。

也可直接调试运行（需先放好 `aria2c`）：`swift run --package-path macos Siphon`。

### Windows 与 Rust 客户端

```powershell
dotnet build windows\Siphon.sln -p:Platform=x64 -c Debug
```

```bash
cargo build --manifest-path rust/Cargo.toml
cargo test --manifest-path rust/Cargo.toml
```

Windows 端必须指定 `-p:Platform=x64`（WinUI 3 不支持 AnyCPU），MSI 打包、浏览器宿主注册与安装选项见 [windows/README.md](windows/README.md)；Rust 端的 crate 划分、体积预算与验证方式见 [rust/README.md](rust/README.md)。根级 `./scripts/verify.sh` 只覆盖 macOS 端，另两端的验证各自独立。macOS 侧改动需要 Windows 跟进的事项（含精确文件与行号、验收命令）记在 [windows/HANDOFF.md](windows/HANDOFF.md)。

---

## 文档

| 文档 | 内容 |
|---|---|
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | 分层与职责边界、一次下载的数据流、并发与隔离模型、状态机、持久化与崩溃恢复、目录结构 |
| [docs/PROTOCOLS.md](docs/PROTOCOLS.md) | 协议矩阵（按引擎分组）、未纳入项及原因、增强能力来源、eD2K 与 HLS/DASH 的已知边界 |
| [docs/API.md](docs/API.md) | 本地控制接口：令牌与鉴权模型、REST 端点、MCP、CLI 命令表、浏览器扩展握手、各协议公开自测链接 |
| [docs/UI.md](docs/UI.md) | 链接 SDK 与窗口 chrome 代际、系统 chrome 的边界、当前工具栏布局、详情列与侧栏、macOS 深度集成、图标规范 |
| [docs/DESIGN.md](docs/DESIGN.md) | 与七个竞品的对照取舍、MDM 产品契约对齐表、后续路线与明确不做的部分 |
| [docs/TESTING.md](docs/TESTING.md) | `verify.sh` 34 步各自在防什么、修过的 bug 对应的回归断言、如何为新改动补断言 |
| [docs/EXTENSION-STORE.md](docs/EXTENSION-STORE.md) | 浏览器扩展上架 Chrome Web Store：开发者账号注册、打包、条目文案、逐条权限理由、审核与更新 |
| [docs/PRIVACY.md](docs/PRIVACY.md) | 扩展的隐私政策（中英），也是商店后台要填的隐私政策 URL |
| [CONTRIBUTING.md](CONTRIBUTING.md) | 环境、构建打包、验证循环、单一职责与可见性规范、签名公证、提交与发布约定 |
| [CHANGELOG.md](CHANGELOG.md) | 版本变更记录 |
| [MDM-GAP.md](MDM-GAP.md) | 与 Mister Download Manager 的功能差距清单 |
| [windows/](windows/) | WinUI 3 客户端（C#/.NET 8）：构建与运行、工程结构、MSI 打包、macOS→Windows 映射；剩余差距见 [windows/GAPS.md](windows/GAPS.md)，待跟进事项见 [windows/HANDOFF.md](windows/HANDOFF.md) |
| [rust/](rust/) | Rust 客户端：15 crate Cargo workspace（egui UI、引擎抽象、REST/MCP、CLI、自更新），独立构建链 |
| [shared/](shared/) | 跨平台共享的文案键集、规则用例与契约 |
| [third_party/](third_party/) | 借鉴来源登记、可控同步机制与归属清单 |

---

## 目录结构（摘要）

```
macos/                  macOS 原生客户端（Swift/SwiftUI，本机构建链）
windows/                WinUI 3 移植（C#，独立构建链）
rust/                   Rust 客户端：15 crate Cargo workspace（egui UI），独立构建链
shared/                 跨平台共享：i18n/keys.txt、specs/规则用例、contracts/
third_party/            借鉴来源登记 upstreams.toml、incoming/ 与 patches/、ATTRIBUTION.md
scripts/ tools/ docs/   构建验证脚本、i18n 工具、设计文档

macos/Sources/Siphon/
  SiphonApp.swift        @main 入口，单窗口 Window + Settings scene + 菜单栏 Commands
  AppDelegate.swift      生命周期、单实例锁、URL scheme / 文件打开、系统集成
  Models/                协议枚举、任务、进度、状态
  Engines/               DownloadEngine 的实现：Aria2 / NativeHTTP / HLS / DASH / ED2K / External / Local / Torrent
  Protocols/             URINormalizer、专用链、播放列表、S3 签名、PAC、代理路由
  Managers/              DownloadStore（唯一数据源）、队列、限速、预览服务、自更新、系统集成 …
  BrowserExtension/      回环 HTTP 网关（17801）、MCP 服务（17802）、Native Messaging 安装器
  MDM/                   MDM 产品层：五态、分类树、Command 契约、主题、i18n
  Views/                 SwiftUI/AppKit 视图，含设置窗口（侧栏 18 页）/ 进度窗口 / 卡片式设置页
macos/Resources/               图标、Info.plist、浏览器扩展源码、各协议自测链接
macos/Tests/                   向量、解析、协议矩阵与端到端测试
```

完整树（含每个文件的一句话职责）见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#目录结构)。

---

## 许可证与第三方

本仓库 Swift 源码采用 **MIT**（见 [LICENSE](LICENSE)）。aria2 为 **GPLv2**，**不随本仓库分发**：Siphon 以独立进程 + JSON-RPC 调用 `aria2c`，不链接 `libaria2`、不合并二进制，因此应用自身不必 GPL 化。

`build-app.sh` 会从本机 Homebrew 复制 `aria2c` 及其依赖库进 `.app`；**再分发该 `.app` 时需自行履行 aria2 的 GPLv2 义务**（提供对应源码，或仅分发上游未修改二进制）。可选的 `ffmpeg` 同理，其许可证取决于构建配置。若将来改为链接 `libaria2`，需重新评估合规义务。
