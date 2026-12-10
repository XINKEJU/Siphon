# Siphon Rust 版

> 状态：**阶段 1 已完成，阶段 2 进行中**（HLS/DASH、eD2K、外部 curl、BT 已落地；SFTP 未开始）。开发文档见 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。

跨平台三端（macOS / Windows / Linux）的 Rust 客户端。当前 Siphon 的 macOS 客户端是 Swift（`macos/`），Windows 客户端是 C#（`windows/`）。

## 已锁定的决策

| 项 | 选择 |
|---|---|
| 平台范围 | 跨平台三端 |
| UI | egui / eframe（glow 后端），MIT/Apache-2.0 |
| 协议覆盖 | BT/magnet 用 librqbit，SFTP 用 russh+russh-sftp，Metalink 自写；**不带 aria2c** |
| 体积目标 | **10–17 MB**（比现状 28 MB 小 39–64%）；代价是 BT 在加密 swarm 上退化，见下 |

移植来源分级、crate 划分、分阶段方案、体积预算与风险见 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。

> **2026-12-09 修订（三次）**：协议覆盖项原为「全协议自研，不带 aria2」→ 改为「BT/SFTP 走成熟库 + Metalink 自写」→ 曾确认保留 aria2c 回退（体积 21–28 MB）→ **最终定为不保留回退，以体积优先**。
> **代价必须知情**：librqbit 无 MSE 协议加密，实测加密 swarm 中 168 peer 有 147 连接失败、速度 <1 MB/s（FluxDown issue #341）。详见 DEVELOPMENT.md §1.5.4。

## 目录约定

```
rust/
  README.md              本文件
  docs/DEVELOPMENT.md    开发文档（移植方案 / 体积预算 / UI 选型）
  Cargo.toml             workspace 根
  crates/
    siphon-core/         任务模型、五态状态机、持久化契约
    siphon-protocols/    URI 归一化、专用链、播放列表、Metalink、S3 SigV4、NetRC
    siphon-engine-http/  原生分段 HTTP：动态分段、sidecar、令牌桶限速
    siphon-engine-stream/ HLS / DASH：播放列表解析、AES-128、分片组装、直播录制
    siphon-engine-ed2k/  eD2K：MD4、分块哈希、链接解析、peer TCP 传输
    siphon-engine-external/ 外部 curl：FTPS/SMB 等系统协议、续传、限速
    siphon-engine-bt/     BitTorrent：librqbit 封装、磁力/种子、快照与文件选择
```

## 边界规则

1. **跨平台优先**：能跨三端的逻辑都放这里。需要 AppKit / WinUI / Keychain 等平台专有 API 的逻辑，用 cargo feature 或 `#[cfg(target_os)]` 隔离；macOS 专有的深度集成（Liquid Glass、Quick Look、服务菜单、Dock）**不做**。
2. **共享资源只从 `../shared/` 读取，不复制**：
   - `../shared/specs/` —— 平台中立的规则测试用例（如限速最近值）。
   - `../shared/i18n/keys.txt` —— 两端共用的文案键集（501 键）。
   - `../shared/contracts/` —— 跨语言契约：`task-record.v1.json`、`sidecar.v1.json`、`state-machine.v1.md`、`aria2-rpc.v1.md`。
   Rust 实现必须与 macOS / Windows 实现跑同一份用例，保证三端行为一致。
   前 3 份契约已由 `siphon-engine-http/tests/contracts.rs` 用 `include_str!` 绑定：
   契约字段集/枚举/投影一改，测试即失败，不再依赖人工逐字段比对。`TaskRecord`
   还用 `#[serde(flatten)]` 保存未知字段，满足契约的 forward-compat 要求（读盘→写回
   不丢新版本字段）。`aria2-rpc.v1.md` 在阶段 3 实现 `siphon-api` 时补绑定。
3. **命名隔离**：crate 名用 `siphon-*` 前缀，二进制名用 `siphon-rust`；不得与 `Siphon`（Swift）或 `Siphon.Core`（C#）同名。**已定取值**（详见 DEVELOPMENT.md §4.4）：Bundle ID `com.xinkeju.siphon.rust`、偏好域 `com.xinkeju.siphon.rust`、支持目录 `~/Library/Application Support/SiphonRust`、REST `127.0.0.1:18801`、MCP `127.0.0.1:18802` —— 全部与现有 Swift 版错位，可同机共存。Native Messaging 主机名**沿用** `com.xinkeju.siphon`（扩展首选通道，零改动复用的前提），因此两者是**替代关系**，同时安装时浏览器只会连到后注册者。
4. **构建隔离**：Rust 的构建产物放进 `rust/target/`，不写入 `build/` 或 `.build/`；根级 `scripts/build-app.sh`、`scripts/verify.sh` 不会扫描 `rust/`，因此本目录不影响任何现有验证。
5. **借鉴必须登记**：参考了第三方项目的新代码，先在 `../third_party/upstreams.toml` 增加条目（`id` / `remote` / `license` / `references` / `integrated_into`），并保留来源与许可证说明，再写实现。
   **注意**：该文件登记的是「借鉴的算法」而非 Cargo 依赖（schema 原文：*records ideas and algorithms, not vendored source*），因此**不向其添加 librqbit / russh / russh-sftp** —— 三者是直接链接的依赖，由 `Cargo.toml` + `Cargo.lock` 记录。`aria2` 条目**对 Rust 版不适用**（不带 aria2c），但条目本身保留（Swift 版仍依赖，且登记了 `AdaptiveURISelector` / `MirrorSelector` 的算法借鉴）。
   **明确禁用**：`balovess/aria2_rust`（GPL-3.0-or-later，与 MIT 冲突）、`myfreeer/ariax`（无许可证）、`goshitsarch-eng/gosh-dl`（MIT 但仅 149 下载/月，只借鉴算法不作为依赖）。
6. **体积优先于方便**：`siphon-protocols` 刻意不引入 `url` / `regex` / `base64` / `percent-encoding` / `quick-xml` / `chrono` / `hmac`。每处手写都配了对照官方向量或 Swift 版向量的测试，替代「依赖可信」这一前提。理由与对照表见 `crates/siphon-protocols/src/lib.rs`。

## 当前状态

| crate | 状态 | 测试 |
|---|---|---:|
| `siphon-core` | 完成 | 72 |
| `siphon-engine-http` | 完成（含 30 个端到端 + 7 个契约回归 + 坏分片修复 + 分段级镜像分配） | 179 |
| `siphon-engine-stream` | 完成（含 11 个端到端） | 25 |
| `siphon-engine-ed2k` | 完成（含 6 个端到端） | 36 |
| `siphon-engine-external` | 完成（含 5 个端到端） | 7 |
| `siphon-engine-bt` | 完成（librqbit 9.1 封装，3 单元测试） | 3 |
| `siphon-protocols` | 完成 | 233 |
| **合计** | | **555** |

`cargo test --workspace` / `cargo clippy --workspace --all-targets` /
`cargo fmt --all -- --check` 三项均干净（2026-12-10 实测）。
不纳入 `scripts/verify.sh`（Rust 侧自成一系）。

**尚未实现**（阶段 2–5）：`siphon-engine-ssh`、`siphon-api`、`siphon-nm`、
`siphon-cli`、`siphon-ui`；
站点适配器；WebDAV / FTP 目录展开。
