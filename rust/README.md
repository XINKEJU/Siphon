# Siphon Rust 版

> 状态：**阶段 1–3 完成，egui 桌面 UI 与 macOS 自更新已落地**（引擎抽象层与任务存储/调度、aria2 兼容 JSON-RPC、REST / MCP 回环服务、Native Messaging 网关与宿主清单安装器、CLI、无界面宿主、命令 schema 运行时校验与 `Idempotency-Key` 幂等、跨平台 GUI（含设置窗口与进度详情窗口）、网络代理与协议网关设置、macOS 打包与自更新均已实现；远程控制 / 扩展生态仍未开始）。GUI 采用 eframe 0.38 + glow（关闭 wgpu）、`system_fonts` 中文支持，release 二进制实测 **7.99 MB**（预算 10–17 MB），测试 1270 项全绿。开发文档见 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。

跨平台三端（macOS / Windows / Linux）的 Rust 客户端。当前 Siphon 的 macOS 客户端是 Swift（`macos/`），Windows 客户端是 C#（`windows/`）。

## 已锁定的决策

| 项 | 选择 |
|---|---|
| 平台范围 | 跨平台三端 |
| UI | egui / eframe（glow 后端），MIT/Apache-2.0 |
| 协议覆盖 | BT/magnet 用 librqbit；SSH 族 / NFS 走**系统工具桥**（`scp` / `rsync` / `sftp` / `mount_nfs`，不引 russh）；Metalink 自写；**不带 aria2c** |
| 体积目标 | **10–17 MB**（比现状 28 MB 小 39–64%）；代价是 BT 在加密 swarm 上退化，见下 |

移植来源分级、crate 划分、分阶段方案、体积预算与风险见 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。

> **2026-12-09 修订（三次）**：协议覆盖项原为「全协议自研，不带 aria2」→ 改为「BT/SFTP 走成熟库 + Metalink 自写」→ 曾确认保留 aria2c 回退（体积 21–28 MB）→ **最终定为不保留回退，以体积优先**。
> **2026-12-11 再修订**：SFTP 的「russh+russh-sftp」也改掉——实测 197 个传递依赖、约 1–2 MB，而 `scp`/`rsync`/`sftp`/`mount_nfs` 在 macOS 与主流 Linux 上现成可用。改为系统工具桥，与 Swift 版同一路线（Swift 走 aria2 的 libssh2，Rust 走 OpenSSH 客户端）。
> **代价必须知情**：librqbit 无 MSE 协议加密，实测加密 swarm 中 168 peer 有 147 连接失败、速度 <1 MB/s（FluxDown issue #341）。详见 DEVELOPMENT.md §1.5.4。

## 目录约定

```
rust/
  README.md              本文件
  docs/DEVELOPMENT.md    开发文档（移植方案 / 体积预算 / UI 选型）
  Cargo.toml             workspace 根
  crates/
    siphon-core/         任务模型、五态状态机、持久化契约、做种目标
    siphon-protocols/    URI 归一化、专用链、播放列表、Metalink、S3 SigV4、NetRC、代理路由决策
    siphon-engine-http/  原生分段 HTTP：动态分段、sidecar、令牌桶限速
    siphon-engine-stream/ HLS / DASH：播放列表解析、AES-128、分片组装、直播录制
    siphon-engine-ed2k/  eD2K：MD4、分块哈希、链接解析、peer TCP 传输、按块限速
    siphon-engine-external/ 外部工具：curl（FTPS/SMB…）+ yt-dlp + gallery-dl + scp/rsync/sftp/NFS
                           + 目录列表器（PROPFIND / curl --list-only）
    siphon-engine-bt/     BitTorrent：librqbit 封装、磁力/种子、快照、限速、做种目标
    siphon-engine-local/  本地导入：file:// 拷贝、data: URI、base64、限速
    siphon-runtime/      组合根：九个引擎接入统一抽象层 + DownloadManager + 限速热改
                         + 代理/协议网关配置 + 0600 凭据存储
                         + aria2 兼容层的真实存储适配
    siphon-api/          回环服务：aria2 兼容 24 方法 + 控制面（/ping /rules /act /add /browser/*）
                         + MCP 工具面（7 个工具，独立端口 18802）
    siphon-nm/           Native Messaging 网关：4 字节小端帧 ↔ 回环控制面；
                          另附 siphon-nm-install 写浏览器宿主清单
    siphon-cli/          命令行客户端：24 个入口、退出码 0/1/2/3/4；令牌来自环境变量或 0600 文件
    siphon-app/          无界面宿主 siphon-rust：令牌落盘、管理器、REST 18801 + MCP 18802
    siphon-ui/           跨平台 GUI（二进制 siphon）：eframe 0.38 + glow + 系统 CJK 字体；
                          同进程复用 siphon-app 后端；theme/icons 设计系统（配色令牌 + 自绘图标）
                          + 菜单/工具栏/侧栏/自绘任务表（右键、连选、排序）/状态栏
                          + 添加、队列、设置、进度详情四个窗口
    siphon-update/       自更新：版本比较 / 源策略 / feed 与 GitHub 解析 / SHA-256 /
                          Ed25519 验签 / .app 身份与代码签名校验 / 外部 helper 换包回滚
```

## 宿主清单安装器

浏览器只把扩展的 `connectNative("com.xinkeju.siphon")` 路由到清单声明的可执行文件。
`cargo build -p siphon-nm` 之后，用同目录的 `siphon-nm-install` 写清单：

```sh
# 默认只写检测到已安装的浏览器；--all 连未安装的一起写，装完浏览器即生效
./target/debug/siphon-nm-install install --all --gateway "$PWD/target/debug/siphon-nm"
./target/debug/siphon-nm-install status      # 每份清单当前指向哪个网关
./target/debug/siphon-nm-install uninstall
```

覆盖 12 个浏览器 × 三平台：macOS 写
`~/Library/Application Support/<厂商>/NativeMessagingHosts/`；Linux 走 XDG 配置根
（Gecko 系落在 `~/.mozilla/native-messaging-hosts`）；Windows 把清单写进支持目录并注册
`HKCU\Software\<厂商>\NativeMessagingHosts\com.xinkeju.siphon`。幂等：`path` 与允许列表
一致时不重写（浏览器会缓存清单，改写会让连接闪断）。

宿主名沿用 `com.xinkeju.siphon`，与 Swift / C# 版是**替代关系**——同机都装时后注册者
覆盖 `path`，`status` 会显示清单当前指向哪个网关。

## 边界规则

1. **跨平台优先**：能跨三端的逻辑都放这里。需要 AppKit / WinUI / Keychain 等平台专有 API 的逻辑，用 cargo feature 或 `#[cfg(target_os)]` 隔离；macOS 专有的深度集成（Liquid Glass、Quick Look、服务菜单、Dock）**不做**。
2. **共享资源只从 `../shared/` 读取，不复制**：
   - `../shared/specs/` —— 平台中立的规则测试用例（如限速最近值）。
   - `../shared/i18n/keys.txt` —— 两端共用的文案键集（501 键）。
   - `../shared/contracts/` —— 跨语言契约：`task-record.v1.json`、`sidecar.v1.json`、`state-machine.v1.md`、`aria2-rpc.v1.md`、`native-messaging.v1.md`、`automation-contract.v1.md`、`self-update.v1.md`。
   Rust 实现必须与 macOS / Windows 实现跑同一份用例，保证三端行为一致。
   前 3 份契约已由 `siphon-engine-http/tests/contracts.rs` 用 `include_str!` 绑定：
   契约字段集/枚举/投影一改，测试即失败，不再依赖人工逐字段比对。`TaskRecord`
   还用 `#[serde(flatten)]` 保存未知字段，满足契约的 forward-compat 要求（读盘→写回
   不丢新版本字段）。第 4 份 `aria2-rpc.v1.md` 由 `siphon-api/tests/contracts.rs`
   绑定：24 方法名、版本号、gid 示例、状态映射漂移即失败。第 5 份
   `native-messaging.v1.md` 由 `siphon-nm/tests/contracts.rs` 绑定：帧上限、控制面
   路径、应答形状、失败文案与视频超时漂移即失败；该契约 §6 还冻结了宿主名、两个扩展
   ID、12 个浏览器与清单落盘位置，安装器实现与契约不一致同样会失败。第 6 份
   `automation-contract.v1.md` 由 `siphon-api/tests/automation_contract.rs` 绑定：
   命令 schema 的 10 个 definition、校验器关键字、`Idempotency-Key` 的指纹公式、
   `idempotency_conflict` 错误码/文案与 256 条上限漂移即失败。
3. **命名隔离**：crate 名用 `siphon-*` 前缀，二进制名用 `siphon-rust` / `siphon-nm` / `siphon-cli`；不得与 `Siphon`（Swift）或 `Siphon.Core`（C#）同名。**已定取值**（详见 DEVELOPMENT.md §4.4）：Bundle ID `com.xinkeju.siphon.rust`、偏好域 `com.xinkeju.siphon.rust`、支持目录 `~/Library/Application Support/SiphonRust`、REST `127.0.0.1:18801`、MCP `127.0.0.1:18802` —— 全部与现有 Swift 版错位，可同机共存。Native Messaging 主机名**沿用** `com.xinkeju.siphon`（扩展首选通道，零改动复用的前提），因此两者是**替代关系**，同时安装时浏览器只会连到后注册者。
4. **构建隔离**：Rust 的构建产物放进 `rust/target/`，不写入 `build/` 或 `.build/`；根级 `scripts/build-app.sh`、`scripts/verify.sh` 不会扫描 `rust/`，因此本目录不影响任何现有验证。
5. **借鉴必须登记**：参考了第三方项目的新代码，先在 `../third_party/upstreams.toml` 增加条目（`id` / `remote` / `license` / `references` / `integrated_into`），并保留来源与许可证说明，再写实现。
   **注意**：该文件登记的是「借鉴的算法」而非 Cargo 依赖（schema 原文：*records ideas and algorithms, not vendored source*），因此**不向其添加 librqbit / russh / russh-sftp** —— 三者是直接链接的依赖，由 `Cargo.toml` + `Cargo.lock` 记录。`aria2` 条目**对 Rust 版不适用**（不带 aria2c），但条目本身保留（Swift 版仍依赖，且登记了 `AdaptiveURISelector` / `MirrorSelector` 的算法借鉴）。
   **明确禁用**：`balovess/aria2_rust`（GPL-3.0-or-later，与 MIT 冲突）、`myfreeer/ariax`（无许可证）、`goshitsarch-eng/gosh-dl`（MIT 但仅 149 下载/月，只借鉴算法不作为依赖）。
6. **体积优先于方便**：`siphon-protocols` 刻意不引入 `url` / `regex` / `base64` / `percent-encoding` / `quick-xml` / `chrono` / `hmac`。每处手写都配了对照官方向量或 Swift 版向量的测试，替代「依赖可信」这一前提。理由与对照表见 `crates/siphon-protocols/src/lib.rs`。

## 当前状态

| crate | 状态 | 测试 |
|---|---|---:|
| `siphon-core` | 完成（任务模型 / 状态机 / **引擎抽象层** / **任务存储** / **调度与限速合并** / **令牌桶** / **做种目标规则**） | 162 |
| `siphon-engine-http` | 完成（含 30 个端到端 + 7 个契约回归 + 坏分片修复 + 分段级镜像分配；令牌桶已下沉 core） | 170 |
| `siphon-engine-stream` | 完成（含 11 个端到端） | 25 |
| `siphon-engine-ed2k` | 完成（含 6 个端到端 + **按块令牌桶限速**，7 个端到端） | 37 |
| `siphon-engine-external` | 完成（curl + yt-dlp + gallery-dl + SSH 族 / NFS 系统工具桥 + **目录列表器** + **yt-dlp `-J` 媒体解析**，共用子进程机制与工具定位） | 56 |
| `siphon-engine-bt` | 完成（librqbit 9.1 封装 + **单任务下载限速** + **做种目标簿记**；5 单测 + 4 集成） | 9 |
| `siphon-engine-local` | 完成（`file://` 流式拷贝 / `data:` URI 落盘 / 手写 base64 / 取消与限速；10 单测 + 6 集成） | 16 |
| `siphon-protocols` | 完成（含站点适配器接入归一化、文件名探测判定、代理路由决策、**目录列表解析**） | 268 |
| `siphon-api` | 完成（aria2 兼容 24 方法 + 回环 JSON-RPC + 控制面全路由与 socket 层 + `/schema` `/openapi.json` + **自动化契约：运行时校验器 + `Idempotency-Key` 幂等层** + **MCP 工具面与独立监听**） | 87 |
| `siphon-nm` | 完成（帧协议 + 两族消息分发 + 令牌刷新 + 宿主清单安装器；14 单测 + 7 契约 + 8 端到端 + 13 安装器） | 42 |
| `siphon-runtime` | 完成（**九个引擎**的 trait 适配 + DownloadManager（`add_url` / 视频入口 / 文件名探测）+ 控制面门面（配置 / 队列 / 优先级 / 种子 / 视频解析）+ 代理路由（**手动/系统代理热改**）+ HttpFetcher + HttpProbe + 命名净化 + 目录展开 + **限速热改** + `ManagerStore` + **0600 凭据存储**） | 177 |
| `siphon-cli` | 完成（24 个入口 + `update`、退出码 0/1/2/3/4、`ok:false` 当失败、客户端过滤；真控制面端到端） | 61 |
| `siphon-app` | 完成（无界面宿主：0700 数据目录 + 0600 令牌与凭据、REST/MCP 双监听、BT 可降级、1 秒合并落盘；真进程端到端） | 5 |
| `siphon-ui` | 完成（跨平台 GUI：eframe 0.38 + glow、系统 CJK 字体、**设计系统**（配色令牌 / 8px 网格 / 自绘矢量图标）、菜单栏 + 分组工具栏 + 侧栏（分组计数、累计下载）+ 自绘任务表（分类彩色图标、状态胶囊、进度条、优先级徽标、可排序表头、Shift 连选、右键菜单）+ 状态栏（计数 / 吞吐 / 控制面弹层）；添加对话框（分类与队列下拉、保存位置、回车提交）、队列窗口、设置窗口（分节 + `/config` 增量写入 + 更新 / **网络代理** / **协议网关**分节）、进度详情窗口（按 id 取含落点的完整体、BT 文件/上传/分享率）；亮暗主题 + 100–200% 缩放 + 偏好持久化；74 项测试 + 真进程 REST 与设置往返验证） | 74 |
| `siphon-update` | 完成（GitHub Releases（Atom 优先 / 资产页 / REST 兜底 + 资产标记筛选）与自定义签名源；HTTPS-only、SHA-256、Ed25519、bundle 身份与 `codesign` 校验、helper 换包回滚；CLI `update` 与 GUI 共用） | 81 |
| **合计** | | **1270** |

`cargo test --workspace` / `cargo clippy --workspace --all-targets` /
`cargo fmt --all -- --check` 三项均干净（2026-12-15 实测）。
不纳入 `scripts/verify.sh`（Rust 侧自成一系）。

启动方式：

```sh
# 图形界面（与无界面宿主共用同一套后端启动逻辑）
cargo run -p siphon-ui --bin siphon -- --data-dir /tmp/SiphonUI --no-bt
# 无界面宿主（无图形会话 / 服务器）
cargo run -p siphon-app -- --data-dir /tmp/SiphonRust --no-bt
# 启动日志打印 REST 地址与 TOKEN；CLI 可显式导出或自动读 0600 文件
SIPHON_TOKEN=<日志里的 TOKEN> cargo run -p siphon-cli -- status
```

两者共用参数（`--data-dir` / `--download-dir` / `--port` / `--mcp-port` / `--no-bt`），
可在同一数据目录交替启动；GUI 进程内 REST/MCP 与浏览器桥同样可用。

## 网络配置与凭据

数据目录里有两份配置，秘密与非秘密**分开**：

| 文件 | 内容 | 权限 |
|---|---|---|
| `config.json` | 下载目录、并发、限速、队列、`ipfsGateway`、`s3`（端点/区域/Access Key/`useHttps`）、`proxy`（模式/类型/主机/端口/用户名/旁路） | 0644 |
| `credentials.json` | `s3SecretKey`、`proxyPassword` | **0600** |

- 秘密只从 `credentials.json` 读：`GET /config` 只回 `secretSet` 布尔，`POST /config` 给空串才表示清除，
  不给该键表示保持原值。回环控制面同时服务浏览器扩展与自动化脚本，一条 `GET /config`
  不该能把长期密钥带走。
- `POST /config` 接受三段：`ipfsGateway`（只收 `http(s)`，空串 = 回默认 `https://ipfs.io`）、
  `s3`、`proxy`（`mode` = `off` / `manual` / `system`）。
- `ipfs://` / `ipns://` 改写成 `<网关>/ipfs|ipns/<CID>`；`s3://bucket/key` 签成 AWS SigV4 预签名 URL
  （AWS S3 / MinIO / R2 / Wasabi / B2 通用），缺凭据时如实报「S3 凭据未配置」而不是签一个必然 403 的地址。
- 代理三种模式：`manual` 走手动代理，`system` 读系统代理设置（`scutil` / 注册表），`off` 直连。
  **PAC 不求值 JS**（已决策不做），系统只给 PAC 时 `/config` 的 `proxy.pacUnevaluated` 与 `/rules`
  都会如实说明；回环地址永远直连。
- 环境变量 `HTTP_PROXY` / `HTTPS_PROXY` / `NO_PROXY` 仍然生效，但只有在用户没在设置里写过代理时
  才被采用 —— 否则一次保存就会把当时的环境变量冻进 `config.json`。

## 打包与安装（macOS）

```sh
cd rust
./scripts/package-macos.sh            # 产出 dist/Siphon Rust.app
./scripts/package-macos.sh --install  # 装到 /Applications（旧版先移走，失败可回滚）
./scripts/package-macos.sh --dmg      # 另出 dist/Siphon Rust-<版本>.dmg
./scripts/package-macos.sh --zip      # 另出 GitHub Release / 自更新用的 zip
```

- **产物**：`Siphon Rust.app`（约 11 MB），内含 `Siphon`（GUI）、`siphon-cli`、`siphon-nm`；
  不捆绑 aria2c / 第三方 dylib——Rust 版自带全部引擎，`otool -L` 只链系统框架。
- **签名**：默认 adhoc（`-`），本机可直接运行。分发需 Developer ID + 公证：
  `SIPHON_SIGN_IDENTITY="Developer ID Application: …" ./scripts/package-macos.sh --dmg`
  后再走 `scripts/notarize.sh`。
- **与 Swift 版共存**：Bundle ID `com.xinkeju.siphon.rust`、数据目录
  `~/Library/Application Support/SiphonRust`、回环端口 **18801/18802**（Swift 版是
  17801）全部错位，可同机并存、互不读写。唯一交集是浏览器桥主机名沿用
  `com.xinkeju.siphon`——两版同时安装时扩展只会连到后注册者（替代关系）。
- **图标**：复用 `macos/Resources/AppIcon.icns`，避免维护第二套。URL scheme 默认不注册
  （避免与 Swift 版争抢 `siphon://`）；需要时设 `SIPHON_RUST_SCHEMES=1`。
- **首次启动自检**（实测）：`open "/Applications/Siphon Rust.app"` 后 <1 s 内
  `GET http://127.0.0.1:18801/ping` 返回 `{"app":"Siphon","ok":true}`；
  `/tasks` 无鉴权 401、带令牌 `{"ok":true,"tasks":[]}`；`siphon-cli status` 能自动读 0600 令牌。

## 打包与安装（Windows）

```powershell
# 编译三个真实二进制 + 生成 MSI（一条命令）
.\installer\build-installer.ps1

# 指定架构/版本，或跳过编译复用已就绪的二进制
.\installer\build-installer.ps1 -Arch x64 -Version 0.1.0
.\installer\build-installer.ps1 -SkipBuild
```

- **产物**：`build/rust-installer/output/SiphonRust-<版本>-<架构>.msi`（0.1.0 x64 约 5.4 MB），
  内含 `siphon.exe`（GUI）、`siphon-cli.exe`、`siphon-nm.exe`；更新公钥由
  `siphon-update/build.rs` 在编译时从 `keys/update-public-key.txt` 烘焙。
- **安装**：per-user，无需管理员权限，默认落到 `%LOCALAPPDATA%\Programs\SiphonRust`；
  创建开始菜单与桌面快捷方式（`DESKTOP_SHORTCUT=0` 可关），并注册 App Paths
  （`Win+R → siphon`）。静默安装：`msiexec /i SiphonRust-0.1.0-x64.msi /qn`。
- **无黑窗**：release GUI 用 windows 子系统（debug 保留控制台便于 `cargo run` 看日志），
  从快捷方式启动不会弹黑洞控制台。连接信息写到 `%APPDATA%\SiphonRust\startup.txt`
  （TOKEN / REST / MCP / 数据目录），需要时打开文件看；`siphon-cli` 自动读 0600 令牌文件。
- **添加入口**：工具栏/菜单只有一个「添加任务」，链接、磁力链接、本地路径共用同一对话框，
  打开即聚焦链接框，粘贴后回车提交。
- **依赖**：Rust 1.95+（siphon-ui 的 MSRV）、WiX 5 全局工具 + UI 扩展
  （`dotnet tool install --global wix --version 5.0.2`、`wix extension add -g WixToolset.UI.wixext/5.0.2`）。
- **与 C# 版隔离**：独立 UpgradeCode、独立安装目录 `SiphonRust`、独立注册表键
  `Software\XINKEJU\SiphonRust`；数据目录 `%APPDATA%\SiphonRust` 由程序自身解析。
  浏览器桥主机名沿用 `com.xinkeju.siphon`（与 C# 版替代关系，扩展零改动复用），
  卸载时由 `siphon-nm-install` 负责清理宿主注册（MSI 只兜底清 HKCU 键）。
- **卸载**：`msiexec /x SiphonRust-0.1.0-x64.msi /qn`，或「设置 → 应用」里卸载。

## 自更新

应用能自己检查并安装新版本，语义固化在
[`../shared/contracts/self-update.v1.md`](../shared/contracts/self-update.v1.md)：

```sh
# 一次性：生成发布密钥对（公钥提交进仓库，私钥留在本机 ~/.siphon-update-key）
./scripts/update-keygen.sh

# 每次发版：先打包出 zip，再（可选）为自定义源签发 feed
./scripts/package-macos.sh --zip
./scripts/update-feed.sh --version 0.2.0 \
    --url https://github.com/XINKEJU/Siphon/releases/download/v0.2.0/Siphon-Rust-0.2.0.zip
```

- **界面**：设置 → 更新（即时生效，不参与「保存」）：来源（GitHub Releases /
  自定义 JSON / 关闭）、仓库、自动检查、检查更新、安装并重启（带确认区）。
  状态栏在有新版本时出现「可更新到 x.y.z」。
- **CLI**：`siphon-cli update [status|check|install --yes] [--json]`。
  安装前必须 `--yes`，且应用正在运行（回环 `/ping` 连通）时拒绝。
- **信任链**：只接受 HTTPS 公网地址；SHA-256 必填并按落盘字节重算；自定义源
  必须带 Ed25519 签名（公钥烘进二进制）；暂存包必须同 bundle id / 可执行名 /
  签名身份并通过 `codesign --verify --deep --strict`。
- **资产筛选**：Rust 版与 Swift 版同仓库发布，只接受资产名含 `rust` 的包
  （`asset_hint`）。同仓库 `latest` 是 Swift 版时，Rust 版会如实报「已是最新」，
  不会误报、不会下载错的包。
- **替换**：全部校验通过后才由外部 helper 在本进程退出后 `ditto` + `mv` 换包，
  失败回滚；日志在 `<数据目录>/Updates/install.log`。

**尚未实现**（阶段 4–5）：远程控制（HTTPS 配对）、扩展生态；
子进程引擎（curl / yt-dlp / gallery-dl / SSH 族）的
运行中限速热改（限速是启动参数，scp 又不支持续传，不能靠重启代替）；
DNS 侧四项能力位（`PacProxy` / `CustomDns` / `Doh` / `Dot`）仍**没有实现者**
—— PAC 要执行 JS，DoH/DoT 要自己的 DNS 客户端，见 DEVELOPMENT.md §1.5.5。
