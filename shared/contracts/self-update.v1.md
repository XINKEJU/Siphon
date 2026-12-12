# 自更新契约 v1

固化了「Siphon 如何发现自己有新版本、凭什么相信那个包、以及如何替换自己」。
两版实现共用同一份语义：

- Swift：`macos/Sources/Siphon/Managers/UpdateChecker*.swift`
- Rust：`rust/crates/siphon-update/src/{checker,source,signature,bundle,install,config}.rs`
- 发布工具：`rust/crates/siphon-update/src/bin/siphon-update-sign.rs`、
  `rust/scripts/{update-keygen,update-feed}.sh`、`rust/scripts/package-macos.sh`

契约版本与产品版本无关。任何一条语义变更都必须同步两版实现与测试。

---

## 1. 威胁模型（这份契约为什么长这样）

更新源的地址存在**本机可写配置**里，而更新动作会把更新源给的东西变成可执行
文件。因此以下两条是前提，不是选项：

1. 一个能改配置的本地进程，不能借此让应用执行任意代码。
2. 一个能做中间人的网络位置，不能借此让应用执行任意代码。

对应的四条硬性约束：

| 约束 | 落地位置 | 违反的后果 |
|---|---|---|
| 只接受 HTTPS 公网地址 | `trusted_url` | MITM 换包 |
| 更新包必须有 SHA-256，按落盘字节重算 | `digest::of_file` / 下载时边写边算 | 包被替换 |
| 自定义源必须带 Ed25519 签名，用内置公钥验 | `signature::verify` | 改写 feed 即可授权恶意包 |
| 暂存包必须同 bundle id / 同可执行名 / 代码签名有效且身份一致 | `bundle::verify_staged` | 用任意 app 替换 Siphon |

任何一项不通过都必须**停在原地**：已安装的应用不被改动。

---

## 2. 更新源

两种来源，信任锚不同：

| 来源 | 发现方式 | 完整性 | 来源证明 |
|---|---|---|---|
| `github` | `releases.atom` 优先，`api.github.com` 兜底 | 资产 `digest`（`sha256:`）或资产页行内 `sha256:` | 资产来自 GitHub 的 HTTPS 资产地址 + 暂存包代码签名校验 |
| `feed` | 用户配置的 HTTPS JSON | feed 内 `sha256` 必填 | Ed25519 签名（内置公钥验证） |
| `disabled` | —— | —— | 不联网 |

默认来源是 `github`，仓库默认 `XINKEJU/Siphon`（可用 `SIPHON_UPDATE_REPO` /
Info.plist `SiphonUpdateRepo` 覆盖）。

### 2.1 地址策略（`trusted_url`）

接受：`https://<host>[:443]/…`，主机名非空、无凭据。

拒绝：

- 任何非 `https` 协议（`http`、`file`、`ftp`）。
- authority 中出现 `@`（`https://user:pass@host/…`）或 `[`（**所有** IPv6 字面量）。
- 端口不是 443（含非法端口文本）。
- 主机为 `localhost`、`*.localhost`、`*.local`。
- IPv4 私有/特殊段：`0.0.0.0/8`、`10/8`、`127/8`、`169.254/16`、`172.16/12`、
  `192.168/16`、`100.64/10`。

比 Swift 版更严的一点是拒绝全部 IPv6 字面量：真实更新源不用 IP 字面量，而
解析 `[::1]` 只带来绕过私有地址检查的风险。

### 2.2 自定义 feed 格式

接受裸对象或 `{"update": {…}}` 包装：

```json
{
  "version": "0.2.0",
  "url": "https://…/Siphon-Rust-0.2.0.zip",
  "sha256": "<64 hex>",
  "signature": "<base64 Ed25519>",
  "notes": "可选，纯文本"
}
```

- `version` / `url` 缺失或为空 → 拒绝（「无法识别的内容」）。
- `sha256` 不是 64 位 hex → 视为**缺失**，检查阶段即拒绝。
- `signature` 也接受别名 `sig`。
- 有内置公钥时，缺签名 → 检查阶段拒绝（不下载几十 MB 才失败）。

### 2.3 GitHub 发现顺序

1. `GET https://github.com/{repo}/releases.atom` —— 无配额。
2. **逐 `<entry>` 扫描**，取第一个 tag 通过版本形态闸（见 §3）的 entry。Atom 按
   **ref 创建时间**排序且带裸 tag，第一个 entry 不一定是版本：分支归档 tag
   （如 `archive/windows-native`，路径段里编码成 `archive%2Fwindows-native`）
   必须被跳过，否则会被当成「新版本」提示安装。
3. 解析出 tag 后，`GET https://github.com/{repo}/releases/expanded_assets/{tag}`
   取资产名 / 地址 / `sha256:`，按 `.zip`（名含 `siphon` 优先）→ `.dmg` 排序，
   **并跳过 Windows/Linux 包**（名含 `windows`/`win32`/`win64`/`.exe`/`.msi`/
   `linux`/`android`/`.apk`/`.deb`/`.rpm`）。
4. Atom 不可用时才用 `GET https://api.github.com/repos/{repo}/releases/latest`，
   带 `If-None-Match`（304 不计配额）与 `X-GitHub-Api-Version: 2022-11-28`。
   其 `tag_name` 同样要过版本形态闸；不通过则回退 Atom，而不是报「无法识别」。
5. `403` / `429`（配额耗尽）→ 回退 Atom；`404` → 「还没有发布版本」。
6. `draft` / `prerelease` 一律忽略。
7. 没有任何可下载资产的发布仍返回版本号与 `page_url`，供「打开发布页」。

### 2.4 签名载荷

```
<version> "\n" <sha256 小写 hex> "\n" <url>
```

- 换行是 `\n`，不是 `\r\n`；字段顺序固定；不加尾随换行。
- `sha256` 一律归一化为小写后再签名/验签。
- 私钥格式：32 字节 seed 的 hex（`~/.siphon-update-key`，权限 0600）。
- 公钥：32 字节 base64，存放于 `rust/keys/update-public-key.txt`，构建时经
  `build.rs` 烘进二进制；运行时可被 `SIPHON_UPDATE_PUBLIC_KEY` 覆盖（仅用于
  没有正式发布密钥的开发构建）。

判定四态，**不可合并**：

| 结果 | 含义 | 处理 |
|---|---|---|
| `valid` | 签名与内置公钥匹配 | 放行 |
| `invalid` | 签名不匹配 / 非法点 / 非法 base64 | 拒绝 |
| `missing` | 源里没带签名 | `github` 放行（另有信任锚）；`feed` 拒绝 |
| `unavailable` | 本构建没内置公钥 | 一律拒绝自动安装（检查可继续） |

---

## 3. 版本比较

按 `.` 切分逐段比较；段数不等时缺段按 `"0"` 补齐；**两边都能解析成整数**时
按数值比，否则整段按字符串比。

- 相等返回「不是更新」：`1.2` 与 `1.2.0` 视为相同，不提示升级。
- 不实现预发布语义（`1.0.0-beta` 的先后由字典序决定）。
- GitHub tag 去掉一个前导 `v` / `V` 作为版本，**但 tag 必须是版本形态**：
  去掉 `v` 后核心为 2–4 段纯 ASCII 数字（`-`/`+` 之后的后缀原样保留）。
  不满足就不是版本，不能拿来比较——否则非数字首段会退回字典序，
  `archive…` 恒大于 `0`，任何分支 tag 都会被判为「有新版」。

---

## 4. 检查的触发与限速

| 场景 | 行为 |
|---|---|
| 手动检查（GUI 按钮 / `update check` / CLI） | 一定访问更新源，不写限速时间戳 |
| 启动检查 | 仅当 `autoCheck` 且来源非 `disabled` |
| 启动检查间隔 | 距上次 ≥ 6 小时；**请求前**先写时间戳（挂起的源不会被每次重启重试） |
| 检查失败 | 启动检查**静默**（不弹窗、不占状态栏）；手动检查如实显示原因 |

偏好落盘：`<data-dir>/update-preferences.json`，字段
`source` / `repo` / `feedUrl` / `autoCheck` / `lastCheckEpoch` / `releaseETag`。

- 逐字段兜底：某个字段损坏只回退该字段，不整份丢弃。
- `feedUrl: null` 与 `feedUrl: ""` 语义不同：前者「从未配置」，后者「用户显式清空」。
- 写入用「临时文件 + rename」，避免半截文件。

---

## 5. 安装

### 5.1 顺序（每步失败即终止，磁盘上已安装的应用不动）

1. `bundle` 存在（在 `.app` 内）；否则 `not_installed`。
2. 包地址过 `trusted_url`。
3. 需要签名却缺公钥/缺签名 → 在下载前拒绝。
4. 下载到 `<data-dir>/Updates/work-<version>/update.<zip|dmg>`（边写边算 SHA-256，
   上限 512 MiB）。
5. 摘要比对（落盘字节）。
6. 验签（载荷见 §2.4；`github` 允许 `missing`，`feed` 不允许）。
7. 解包：`.zip` 用 `ditto -x -k`；`.dmg` 用 `hdiutil attach -nobrowse -readonly`
   挂载后 `ditto` 拷出再 `detach`。最多下探两层找 `.app`。
8. 复制到 `<data-dir>/Updates/Siphon-<version>.app`。
9. 暂存包校验：真实目录（非符号链接）、`CFBundleIdentifier` 一致、
   `CFBundleExecutable` 一致且可执行、`codesign --verify --deep --strict` 通过、
   签名身份（`team:<TeamIdentifier>` 或 `adhoc`）与当前应用一致。
10. 启动外部 helper；调用方**立即退出进程**。

### 5.2 替换 helper

一个 `/bin/bash` 脚本（参数：app / staged / pid / log / open，路径全部走参数，
不拼进脚本文本）：

1. 每 100 ms 轮询 `kill -0 <pid>`，最长 180 秒；超时 → 放弃安装并清理暂存，退出 2。
2. `ditto staged <app>.new.<pid>`；失败 → 不动原包，退出 2。
3. `mv <app> <app>.old` 且 `mv <app>.new <app>`；任一失败 → 回滚（若 app 不存在
   就把 `.old` 搬回），清理 `.new`。
4. 删除暂存包与脚本自身，`open <app>`。

退出码：`0` 已替换（或已回滚且旧包仍在）、`2` 复制失败且未动旧包。
全过程写入 `<data-dir>/Updates/install.log`（覆盖写）。

### 5.3 启动清理

启动时删除 `<app>.old` 与 `Updates/` 下的孤儿目录/文件，**保留 `install.log`**
（它是上一次安装为什么失败的唯一线索）。

---

## 6. 交互语义

- **确认**：只有用户按下确认区的「安装并重启」才会下载。确认区必须展示
  版本、来源 host、SHA-256 前 16 位、信任锚（GitHub 资产摘要 / 发布签名）。
- **进度**：四个阶段 `downloading` → `verifying` → `unpacking` → `checking`；
  总长未知时显示不确定进度，不得伪造百分比。
- **不可安装的版本**（无 `sha256`）：只提供「打开发布页」，不提供安装入口。
- **成功**：提示「已启动安装助手」，随后关闭窗口/进程退出。
- **失败**：显示分类原因；不得显示「已是最新」或「失败」的混淆文案。

---

## 7. CLI 契约

```
siphon-cli update [status|check|install [--yes]] [--json]
```

- 省略子命令 = `status`（只列版本/来源/上次检查，不联网）。
- `check`：成功时退出 0；检查失败走 stderr，退出 3。
- `install`：**必须** `--yes`，否则退出 3 并说明；
  若回环 `/ping` 可连通（应用在跑）则拒绝安装，退出 3；
  成功后打印日志路径，进程退出，helper 接管替换。
- `--yes` 只用于 `install`，给其他子命令带上它是用法错误（退出 1）。

---

## 8. 失败分类（文案必须可行动）

| 类别 | 示例文案 |
|---|---|
| 来源地址非法 | 更新源必须是 HTTPS 公网地址（不接受本地/内网地址） |
| 缺摘要 | 更新源缺少有效的 SHA-256 校验值，已拒绝更新 |
| 缺签名 / 签名错 | 更新源缺少签名，已拒绝更新 / 更新包签名校验未通过 |
| 无内置公钥 | 此构建未内置更新公钥，自动安装已禁用 |
| 摘要不符 | 更新包校验失败（SHA-256 不匹配），已取消 |
| 包不是同一个应用 | 应用标识与当前应用不一致（a ≠ b） |
| 代码签名无效 | 代码签名无效：… |
| 不在 .app 内 | 当前程序不在 .app 内，无法自动替换；请从发布页手动下载 |
| 平台的限制 | 当前平台不支持自动安装：…（目前只有 macOS 实现） |

---

## 9. 验收清单（两版都必须过）

1. `1.2` vs `1.2.0` 不视为更新；`0.10.0` > `0.9.0`。
2. `http://`、`file://`、`localhost`、`127.0.0.1`、`192.168.*`、带凭据的 URL 全部拒绝。
3. 63 位 / 含非 hex 的摘要被视为缺失。
4. feed 的 `sha`/`version`/`url` 任一改动都会让既有签名失效。
5. 没有内置公钥时，自定义源不能自动安装（`unavailable`），且**不下载**。
6. 摘要正确的「另一个 app」仍被拒绝（bundle id / 可执行名 / 签名身份）。
7. 暂存包被改动（未重签）→ `codesign --verify` 失败 → 拒绝。
8. helper 在复制失败时不动旧包；成功后 `.old` 与暂存包都不残留。
9. 启动检查 6 小时内不重复请求；手动检查不受限。
10. 检查失败不显示为「已是最新」。

---

## 10. 发布流程

```bash
# 一次性
rust/scripts/update-keygen.sh                  # → keys/update-public-key.txt（提交）+ 本机私钥

# 每次发版
rust/scripts/package-macos.sh --zip --dmg      # → dist/Siphon Rust-<v>.zip / .dmg
# 上传 zip/dmg 到 GitHub Release（tag v<v>），然后（可选）为自定义源签发 feed：
rust/scripts/update-feed.sh --version 0.2.0 \
    --url https://github.com/XINKEJU/Siphon/releases/download/v0.2.0/Siphon-Rust-0.2.0.zip
```

GitHub 来源不需要 feed：应用直接读 Releases，用资产摘要校验。
