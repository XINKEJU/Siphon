# Siphon Rust 版（预留位置）

> 状态：**仅预留目录与文档，暂无任何实现代码，不参与构建与验证。**

这里为将来的 **Rust 版本**保留扩展位置。当前 Siphon 的 macOS 客户端是 Swift（`macos/`），Windows 客户端是 C#（`windows/`）；Rust 版本尚未立项，本目录只用于锁定命名、目录与依赖边界，避免未来开工时与现有两端冲突。

## 为什么预留

- `docs/REVIEW-2026-12-08.md` 与 `MDM-GAP.md` 的结论一致：跨平台内核（协议、限速、分段、校验、持久化）最适合用 Rust 统一；上层 UI 继续各平台原生。
- 同目录的 MDM（Rust/egui）、FluxDown（Rust 引擎）、gopeed（Go）已证明这条路可行。借鉴来源与许可登记在 [`../third_party/`](../third_party/)。
- 提前占位可避免：crate 名与现有 Swift 模块 / C# 程序集重名；依赖引入后污染 `Package.swift` 或 Windows 工程；构建脚本扫描到半成品源码。

## 目录约定

```
rust/
  README.md        本文件（唯一的现状说明）
  src/.gitkeep     未来 crate 源码位置（当前为空）
  tests/.gitkeep   未来集成测试位置（当前为空）
```

未来启用时，直接在此放入 `Cargo.toml` + `src/lib.rs`；`src/` 与 `tests/` 已建好，不必改动其它分区。

## 边界规则（开工前必须遵守）

1. **只放跨平台、无 UI 依赖的代码**（协议解析、限速、规则、校验、纯算法）。任何需要 AppKit / WinUI / Keychain / 浏览器扩展运行时的逻辑，仍属于 `macos/` 或 `windows/`。
2. **共享资源只从 `../shared/` 读取，不复制**：
   - `../shared/specs/` —— 平台中立的规则测试用例（如限速最近值）。
   - `../shared/i18n/keys.txt` —— 两端共用的文案键集。
   - `../shared/contracts/` —— 未来放 IDL / JSON Schema 等跨语言契约。
   Rust 实现必须与 macOS / Windows 实现跑同一份用例，保证三端行为一致。
3. **命名隔离**：crate 名用 `siphon-*` 前缀（建议 `siphon-core`），二进制名用 `siphon-rust`；不得与 `Siphon`（Swift）或 `Siphon.Core`（C#）同名。偏好键、配置文件路径、端口也需带平台前缀，避免与现有进程冲突。
4. **构建隔离**：Rust 的构建产物放进 `rust/target/`，不写入 `build/` 或 `.build/`；根级 `scripts/build-app.sh`、`scripts/verify.sh` 不会扫描 `rust/`，因此本目录当前不影响任何现有验证。
5. **借鉴必须登记**：参考了第三方项目的新代码，先在 `../third_party/upstreams.toml` 增加条目（`id` / `remote` / `license` / `references` / `integrated_into`），并保留来源与许可证说明，再写实现。

## 当前状态

- 没有 `Cargo.toml`、没有 `.rs` 文件、没有依赖 —— 这是刻意的，防止被误认为可用客户端。
- 不纳入 `scripts/verify.sh`；本机也未安装 Rust 工具链（无需安装）。
- 需要了解现有共享规则时，读 [`../shared/specs/`](../shared/specs/) 和 [`../third_party/`](../third_party/) 即可。
