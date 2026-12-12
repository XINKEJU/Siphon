# 贡献与工程规范

> 从 clone 到能跑、从改代码到能提交，以及签名/公证这类发布前必须知道的事。
> 返回 [README](README.md) · 验证细节见 [TESTING.md](docs/TESTING.md) · 架构见 [ARCHITECTURE.md](docs/ARCHITECTURE.md)

## 环境要求

- macOS 14 (Sonoma) 或更高；**链接的 macOS SDK 决定窗口代际**，见 [UI.md](docs/UI.md)。
- Swift 6.4 工具链（Swift 5.10 兼容模式编译），零第三方 Swift 包依赖。
- `aria2`（可选但强烈建议：`brew install aria2`）。缺少时 `verify.sh` 第 6 步打印 SKIP；CI 用 `SIPHON_REQUIRE_ARIA2=1` 把它变成硬失败。

## 构建与打包

```bash
cd Siphon

# 1) 验证：编译 + 官方向量 + 解析 + 分段装配 + 真实 aria2 RPC + 全协议矩阵端到端
./scripts/verify.sh

# 2) 快速编译检查：约 40 秒，只做类型检查、不留产物（改代码时用这个循环）
./scripts/typecheck.sh

# 3) 仅编译（SwiftPM 清单在 macos/Package.swift，产物落在 macos/.build）
swift build --package-path macos

# 4) 生成可双击运行的 .app（自动捆绑图标、aria2c / ffmpeg 及其依赖库）
brew install aria2            # 若尚未安装
./scripts/build-app.sh
open build/Siphon.app

# 5) 从矢量源重新生成应用图标（改了 scripts/MakeIcon.swift 后执行）
./scripts/make-icon.sh

# 6) 生成可拖拽安装的 DMG（自动挂载校验签名后卸载）
./scripts/make-dmg.sh
```

`build-app.sh` 在缺少 `macos/Resources/AppIcon.icns` 时会自动调用 `make-icon.sh`，因此全新 clone 后一条命令即可得到带图标的 `.app`。安装时把 `build/Siphon.app` 拖进「应用程序」，或挂载 `build/Siphon-<版本>.dmg` 拖入其中的 Applications 快捷方式；命令行可用 `ditto build/Siphon.app /Applications/Siphon.app`（`ditto` 会保留代码签名与扩展属性）。

`aria2c` 查找顺序：① App Bundle `Contents/macos/Resources/aria2c` → ② `~/Library/Application Support/Siphon/aria2c` → ③ `PATH` 中查找（Apple Silicon 为 `/opt/homebrew/bin`，Intel 为 `/usr/local/bin`）→ ④ 常见绝对路径。可用 `ARIA2C=/path/to/aria2c ./scripts/build-app.sh` 指定。

**打包脚本已处理的分发细节**（已实测）：
- Homebrew 的 `aria2c` 动态链接 6 个 `/opt/homebrew/opt/*/lib/*.dylib`。`build-app.sh` 会把这些库连同传递依赖复制进 `Contents/Frameworks/`，用 `install_name_tool` 改写为 `@executable_path/../Frameworks/`，产物在无 Homebrew 的机器上也能运行。
- 改写 Mach-O 会使原代码签名失效（内核会以 SIGKILL/137 结束进程），脚本对每个嵌套二进制**逐个重签**后再签整个 bundle，并做 `codesign --verify --deep --strict` 校验。
- `macos/Package.swift` 用 `-platform_version` 把 `LC_BUILD_VERSION.sdk` 固定在 26.0；`build-app.sh` 再用 `vtool` 提升到本机实际 SDK（27.2），否则 macOS 26+ 会把整个窗口 chrome 降级为旧式不透明标题栏与老红绿灯（详见 §7.1）。可用 `vtool -show-build build/Siphon.app/Contents/MacOS/Siphon` 自查。
- 当前实测产物约 **26.5 MB**（主程序 12 MB + 图标 1.7 MB + aria2c 3.1 MB + 依赖库 7.6 MB），arm64、adhoc 签名，含 `Contents/macos/Resources/AppIcon.icns`；打成 DMG 后约 11 MB。

> 跨架构分发：当前为 arm64。若需通用二进制，用 `lipo -create` 合成 arm64 + x86_64 的 aria2c 及其 dylib（注意 OpenSSL 等库的架构也要匹配），或分别出两个架构的包。正式发布还需 Developer ID 签名 + 公证 + Hardened Runtime。

## 验证循环

- 改代码时：`./scripts/typecheck.sh`（约 40 秒，全 target 类型检查，无产物）。
- 提交前：`./scripts/verify.sh`（34 步，含真实 aria2 RPC 与协议矩阵端到端）。必须直接运行，不要接 `tail`——退出码会被管道覆盖。
- 新增能力要同时补一条机械断言，见 [TESTING.md](docs/TESTING.md#给改动补一条断言)。

**三端独立构建链**：根级 `scripts/verify.sh` / `build-app.sh` 只覆盖 macOS 端。`rust/` 是独立 Cargo workspace，改动时按 [rust/README.md](rust/README.md) 与 [rust/docs/DEVELOPMENT.md](rust/docs/DEVELOPMENT.md) 单独运行 `cargo test --manifest-path rust/Cargo.toml`；`windows/` 是独立的 .NET 解决方案，按 [windows/README.md](windows/README.md) 用 `dotnet build windows\Siphon.sln -p:Platform=x64` 构建、`windows/scripts/regression.ps1` 跑回归。不要把这两端算进「零第三方 Swift 包」或 macOS 的验证步骤。

## 代码组织规范


### 文件组织规范（可维护性约定）

单个源文件只承载一个职责。当一个类型超过约 500 行、或一个类里出现彼此独立的顶层类型时，按以下约定拆分——所有拆分都是纯物理搬运，不改变行为、接口或界面：

- **主文件**（`Type.swift`）只保留类型声明、全部存储属性、`init` 与协议入口方法；
- **扩展文件**（`Type+Aspect.swift`）按职责分组该类型的方法（如 `+CoreFlow`、`+Persistence`、`+Torrent`）；
- **独立顶层类型**各自成文件（如 `SegmentCoordinator.swift`、`AutomationIdempotency.swift`）；
- **SwiftUI 子视图**按功能分组到 `MainView+Group.swift`（如 `MDMOptionsView+General.swift`）。

可见性约定：Swift 的 `private` 只在**同一文件**内可见，扩展分散到多文件后，被跨文件访问的属性与方法改为 `internal`（默认访问级别）。约定这些成员只在类型自身的扩展内使用，外部读写仍统一走公开方法。类型内部的局部状态（锁保护的私有字段、辅助方法）保持 `private` 不变。

每次改动后先跑 `./scripts/typecheck.sh`（约 40 秒，全 target 类型检查），提交前跑 `./scripts/verify.sh`（完整回归）。

**当前状态**：`macos/Sources/` 下共 257 个 Swift 源文件（另 39 个测试文件）；业务源码单文件 ≤ 500 行（最大 `AppDelegate.swift` 为 496 行），3 份由 `tools/i18n/write_ui_catalogs.py` 生成的语言目录各 692 行。

**拆分后的两项硬性约束**：

1. **语句等价性校验**——每次拆分后，把备份文件与全部新文件各自去掉空行、注释与 `import`，规范化可见性降级（`private` → 默认）后按语句计数比对，必须零差异（仅允许新增 `extension X {` / `}` 包装行）。这一步能在编译通过之外，机械地证明「行为与界面没变」。
2. **同步更新引用方**——`scripts/verify.sh` 用硬编码源文件列表编译测试，并含大量「某段代码必须在某个文件里」的文本断言；`tools/i18n/extract.py` 按文件名读取语言字典。拆分后必须同步改这两处，否则 verify 会在第 34 步失败。经验做法是先把脚本里所有针对源码的 `grep` 断言（含跨行续行）逐条 `eval` 预检，几秒内就能定位失效项，不必每次空耗两分半钟跑完整套件。

---

## 签名、沙盒与公证


**当前交付状态：adhoc 签名，未公证，未启用 App Sandbox。** 本机没有 Developer ID 证书，因此 `build-app.sh` 默认产物只能在本机直接打开；一旦通过下载/网络传输带上 `com.apple.quarantine`，Gatekeeper 会拒绝。正式分发必须完成下表三步。

已发布的 **v0.6.4** Release 同样是 adhoc 产物：下载后首次打开需右键点「打开」，或执行 `xattr -dr com.apple.quarantine /Applications/Siphon.app` 清除隔离属性。

| 步骤 | 命令 | 前置条件 |
|---|---|---|
| 1. 用开发者身份签名 | `SIPHON_SIGN_IDENTITY="Developer ID Application: Name (TEAMID)" SIPHON_SANDBOX=1 ./scripts/build-app.sh` | Apple Developer Program、`Developer ID Application` 证书 |
| 2. 生成 DMG | `./scripts/make-dmg.sh` | 同上 |
| 3. 公证 + staple | `NOTARY_PROFILE=AC_PASSWORD ./scripts/notarize.sh build/Siphon.app` → 重新执行第 2 步 | `xcrun notarytool store-credentials`（Apple ID / Team ID / App 专用密码） |

非 adhoc 构建会自动启用 **Hardened Runtime**（`--options runtime --timestamp`）、附加 `macos/Resources/Siphon.entitlements`，并对嵌套的 `aria2c` / `SiphonNM` / Homebrew dylib 逐个签名后附加 `macos/Resources/SiphonHelper.entitlements`。签名结束后脚本强制 `codesign --verify --deep --strict`，失败即退出（旧版只打印警告）。`notarize.sh` 会校验签名身份与 runtime 标志，再走 `notarytool submit --wait` → `stapler staple` → `spctl -a -vvv`。

**为什么沙盒默认关闭**：Siphon 目前会写入用户自选的任意下载目录、启动外部进程（`curl` / `scp` / `rsync` / `unzip` / `/bin/sh` 后处理）、绑定 17801/17802 回环端口、读写登录钥匙串、执行 JavaScriptCore（PAC / 插件）。这些能力在 App Sandbox 下需要逐项申请 entitlement 并用 security-scoped bookmark 重写文件访问，直接开启会让现有功能静默失效。随附的 entitlements 是可审计的**迁移起点**（含 `network.server`、`files.user-selected.read-write`、`cs.allow-jit`、`cs.disable-library-validation` 等），启用前必须按 §4 的验证套件与实网冒烟清单逐项复测。

即便完成公证，也请注意 §9 与审计结论中的边界：adhoc 构建下自动更新的 HTTPS feed 哈希是唯一信任根；Developer ID 构建会额外校验更新包的签名身份与当前应用一致（见 `UpdateChecker.verifyStagedBundle`）。

## 提交与发布约定

提交信息用「类型: 摘要」的形式，类型取 `feat` / `fix` / `refactor` / `docs` / `build` / `style` / `test` 之一，摘要写清用户可感知的变化：

```
feat(settings): 设置界面用户友好化与视觉体系统一
fix(table): replace per-column header filter fields with click-to-sort headers
refactor: 按单一职责规范拆分全部大文件并发布 0.5.1
release: 0.6.0（build 7）
```

发布流程：

1. `./scripts/verify.sh` 全绿。
2. 更新 `CHANGELOG.md` 与 `README.md` 里的版本号、DMG 哈希。
3. `./scripts/build-app.sh && ./scripts/make-dmg.sh`，确认 `vtool -show-build` 的 `sdk` 已是本机 SDK。
4. `git tag vX.Y.Z && git push origin main --tags`，上传 DMG 与 `checksums.txt`。
5. 有 Developer ID 时追加 `./scripts/notarize.sh`，否则在 Release 说明里标注 adhoc 与首次打开方式。
