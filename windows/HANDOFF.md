# Windows 端交接清单

> 上游基线：macOS 端 `10edccf`（CI run `48992107403` 全绿）。
> 分工：本机只做 macOS 端；Windows 改动请在 Windows 机器上按本文执行并提交。
> 本文只列**必须做**的改动和验收步骤，不重新设计任何东西。

## 0. 为什么有这份文件

macOS 端刚完成一轮「前后端接线审计」，结论之一是：`torrent-rename` 是一条从 CLI 到后端的
**100% 失败路径**——aria2 没有 torrent 内单文件重命名的 RPC，实现体恒抛
`NotSupportedException`，服务端把它映射成 `502 upstream_failure`，CLI 再变成非 0 退出码。
但这条命令同时出现在 help、REST 路由、端点表和界面提示里。

macOS 端已在 `10edccf` 里端到端删除（CLI 分支与用法、REST 路由、OpenAPI 路径与
`TorrentRename` schema、自动化 schema、原生消息异步白名单、`TorrentBackend.renameFile`
与 `supportsFileRename` 能力位）。Windows 端是三端中唯一残留，因此需要对齐。

本机没有 `dotnet`，也没有 Windows CI，所以这些改动无法在 macOS 侧验证，必须在 Windows
机器上完成。

## 1. P0 必做：端到端移除 `torrent-rename`（5 个文件、6 处）

| # | 文件 | 行 | 动作 |
|---|---|---|---|
| 1 | `windows/src/Siphon.Cli/Program.cs` | 62 | 删 `case "torrent-rename": await TorrentRename(args[1..]); break;` |
| 2 | `windows/src/Siphon.Cli/Program.cs` | 119 | 删用法行 `torrent-rename <id> <index> <new-path> ...` |
| 3 | `windows/src/Siphon.Cli/Program.cs` | 342–357 | 删 `TorrentRename` 方法整体（含 `CliException(1, "use torrent-rename ...")` 分支） |
| 4 | `windows/src/Siphon.Core/LoopbackApiServer.cs` | 416–437 | 删 `if (method == "POST" && path == "/torrent/rename") { … }` 整块（含 `catch (NotSupportedException)` → 502 映射） |
| 5 | `windows/src/Siphon.Core/DownloadManager.cs` | 2558–2564 | 删 `RenameTorrentFileAsync` 及其 XML 注释 |
| 6 | `windows/src/Siphon.Windows/OptionsWindow.xaml.cs` | 2403 | 提示串去掉 `/ torrent-rename`，保留 `torrents / torrent-info / torrent-select / torrent-recheck / torrent-seed` |

行号对应提交 `10edccf` 时的文件内容；如果你的工作副本已有其他改动，以符号内容为准。

### 为什么是删而不是修

- 第 5 处的实现体就是 `=> throw new NotSupportedException(...)`，没有任何真实逻辑可保留。
- 第 4 处把它翻译成 `502 upstream_failure`，第 1 处再变成非 0 退出码——**每一层都在报告失败**。
- 用户从 help 里看到命令、执行、得到 `upstream_failure`，只会以为自己参数写错了。

### 明确不要做

- 不要「保留方法但改成返回 501」——501 仍是 100% 失败，只是换了个错误码。
- 不要为它补 UI 入口、灰度开关或「即将支持」提示。
- `windows/src/Siphon.Core/Automation.cs` 与 `McpServer.cs` 本来就没有 rename 能力，无需改动。
- `torrent-select` / `torrent-recheck` / `torrent-seed` 都是真实实现（`recheck` 走 aria2
  `check-integrity=true` + `unpause`），一个都不要动。

## 2. 文档同步（必须与代码同一提交）

Windows 侧的文档当前对这条命令有三处互相矛盾的表述，改的时候一并统一。

| 位置 | 现状 | 改成 |
|---|---|---|
| `windows/README.md:280-282` | 「`torrent-rename` / `torrent-recheck` 仍返回 501 + 退出码 3」 | 两处都错（recheck 已真实实现，rename 是 502 不是 501）。改为：CLI 的 `torrents / torrent-info / torrent-select / torrent-recheck / video-info` 均为真实实现；`torrent-rename` 已移除（aria2 无单文件重命名 RPC） |
| `windows/README.md:306` | 示例行 `siphon torrent-rename <id> ... # 返回 not_implemented（退出码 3）` | 删除整行 |
| `windows/README.md:356` | 端点表「`/torrent/rename` `/torrent/recheck` `/video/info` → `501`」 | 拆成两行：`/torrent/recheck`、`/video/info` 为已实现；删掉 `/torrent/rename` |
| `windows/README.md:566` | 「`torrent-rename` 对齐 macOS「…时返回 upstream_failure」语义（不再是 501）」 | 改为「`torrent-rename` 已从 CLI 与 REST 移除（与 macOS `10edccf` 一致）」 |
| `windows/PORTING-AUDIT.md:198`（D10 行） | 「已实现 30 命令」+「`torrent-rename` 对齐 macOS …」 | 改为「已实现 29 命令」；删除 rename 分句，保留 recheck 说明 |
| `windows/README.md:119` 附近的 help 文本 | 与 `Program.cs:119` 同源 | 以代码为准，代码改了这里就不用了；若 README 里另有粘贴的 help 输出，同步删行 |

命令计数口径：顶层 `case` 去重后为 **30**（含 `torrent-rename`），移除后为 **29**。
已逐个核对：`add / list / get / status / pause / resume / priority / pause-all /
resume-all / remove-completed / remove / queues / config / config-set / start-queue /
stop-queue / torrents / torrent-info / torrent-select / torrent-recheck / torrent-seed /
video-info / theme-import / feature / features / api-status / schema / --version / --help`。

## 3. 验收（在 Windows 机器上，本机做不了）

根级 `./scripts/verify.sh` 与 `.github/workflows/verify.yml` 都只有 `macos` 作业，
**Windows 端没有 CI**，必须本机自证。下面五步全过才算完成：

```powershell
# 1) 构建：本仓 Windows 侧口径是 0 警告 0 错误
dotnet build windows\Siphon.sln -p:Platform=x64 -c Debug

# 2) 静态清零：期望两条都无输出
Select-String -Path windows\src\**\*.cs -Pattern 'RenameTorrentFileAsync|/torrent/rename|torrent-rename'
Select-String -Path windows\*.md -Pattern 'torrent-rename|/torrent/rename'

# 3) CLI 不再认识该命令：期望退出码 1（未知命令），而不是 3 或 502
.\windows\src\Siphon.Cli\bin\Debug\net8.0\siphon.exe torrent-rename 00000000-0000-0000-0000-000000000000 1 x
$LASTEXITCODE

# 4) REST 回到 404：期望 404，而不是 502 upstream_failure
curl.exe -s -o NUL -w "%{http_code}`n" -X POST http://127.0.0.1:17801/torrent/rename `
  -H "Authorization: Bearer $(Get-Content "$env:LOCALAPPDATA\Siphon\local-api-token")" `
  -d '{"id":"00000000-0000-0000-0000-000000000000","index":1,"newPath":"x"}'

# 5) 相邻真实命令仍然可用（防止删多了）
siphon torrents
siphon torrent-info <id>
siphon torrent-select <id> 0
siphon torrent-recheck <id>
siphon torrent-seed <id> --seed-ratio 1.5 --seed-minutes 60
```

## 4. 记录：Windows 比 macOS 多走的两步（不要在 Windows 侧倒退）

macOS 侧审计发现两处「后端完整、零启动点」，而 Windows 早就接好了。这两块以后要反过来补
macOS，不是把 Windows 改回去：

| 能力 | Windows 现状 | macOS 现状（待补） |
|---|---|---|
| 远程 HTTPS 控制台 | 选项页有启动/停止 + `feature remote-control`（`RemoteControl.cs:990`、`OptionsWindow.xaml.cs:2024`） | 已按「不做」收口：357 行存根（证书永不生成 + `/api/*` 无鉴权）整体删除，MDXP 配对与设备列表保留 |
| UPnP / NAT-PMP 映射回收 | `UnmapAsync` 有 UI 与 feature 调用（`PortMapper.cs:571`、`OptionsWindow.xaml.cs:590`） | 已补齐：`applicationWillTerminate` 调用 `PortMapper.shared.unmapAll()`，并有 verify 守卫 |

## 4b. macOS 侧 2026-12-13 的收口项（Windows 对照，供你决定是否跟）

这几项在 macOS 上是「后端有实现、链路没接通」的收尾，做完后 `verify.sh` 全绿。Windows 侧不必
照抄，但如果哪天有人问「为什么 Windows 没有 X」，这里是答案：

| 能力 | macOS 本轮 | Windows 对照 |
|---|---|---|
| 全局做种上传限速 | 设置 → 速度新增「做种上传限速」，落 `Siphon.globalUploadLimit`，aria2 `max-overall-upload-limit`，启动后自动重推 | **缺**：只有每任务 `--upload-limit`（`Aria2Engine.cs:236`、`TaskProgressWindow.xaml.cs:141`），没有全局值 |
| Blocklist 接口 | 删除 `reloadBlocklist` / `supportsBlocklist`（aria2 无 RPC，恒抛错） | 无对应实现，保持「无」 |
| 通知开关 | 三个入口统一为 `@AppStorage` 单一数据源 | 单一选项页，无此问题 |
| ⌘A 全选 | 菜单「任务 → 全选」，按当前过滤后的可见行选中 | 见下方核查项 |
| 事件日志写盘 | 移出主线程（串行 utility 队列 + 退出前 `flush()`） | 无对应模块 |

**自动化 schema 已核查**：`src/Siphon.Core/Automation.cs` 与 `McpServer.cs` 里没有
`rename` / `Rename` 字样，所以 §1 的移除**不需要**改自动化契约——与你手动 `Select-String`
的结果应当一致；如果 Windows 侧新增过自动化动作，再跑一次这条命令确认。

## 5. 已知但本轮不处理

- `LoopbackApiServer` 的 `GET /schema` 端点清单不全：只列到 `POST /feature/{name}`，
  `/torrents`、`/torrent/select`、`/video/info` 均未列出。与 rename 移除无关，但若要把
  `/schema` 当契约用，需要单独补一轮。
- `REGRESSION.md`、`installer/`、`scripts/` 均不涉及 rename，无需改动。
- 安装包与 `pending file rename`（`REGRESSION.md:253` 讲的是重启替换导致的文件占用）
  是另一件事，不要和本任务混在一起。

## 6. 建议提交

代码 + 文档放同一个提交，避免第三次出现「代码删了、文档还挂着」。

```
fix(windows): 移除恒失败的 torrent-rename 并同步文档

aria2 无 torrent 内单文件重命名 RPC：CLI 分支、REST 路由、DownloadManager 实现
三处构成一条 100% 失败的路径（恒抛 NotSupportedException → 502 upstream_failure
→ 非 0 退出码）。对齐 macOS 10edccf，删除 CLI 分支与用法行、POST /torrent/rename、
RenameTorrentFileAsync、界面提示串；命令数 30 → 29，README 与 PORTING-AUDIT D10
口径统一（原先三处互相矛盾：501 / 非 501 / not_implemented）。
```

## 7. 完成判据

- [x] `dotnet build` 0 警告 0 错误（2026-12-28 审查修复后复核）
- [x] §3 的两条 `Select-String` 均无输出（业务源码）
- [x] CLI `torrent-rename` 退出码 1；REST `POST /torrent/rename` 返回 404
- [x] `torrents / torrent-info / torrent-select / torrent-recheck / torrent-seed` 仍可用
- [x] README 四处 + `PORTING-AUDIT.md` D10 已改，命令数写作 29
- [x] 自动化契约已确认无 rename 残留（`SELECT` 两条 `Automation.cs` / `McpServer.cs`）
- [x] `git diff` 中没有与 rename 无关的顺手改动

## 8. 追加（2026-12-13）：更新检查把分支 tag 当成新版本

### 现象

macOS「关于 → 软件更新」显示 **新版本 `archive%2Fwindows-native`**、提示「该版本未提供校验值，
点安装会打开发布页」，而真正的 0.6.4 反而看不到。根因不在 macOS 的显示，而在三个平台共用的
**Atom 解析取值方式**：

1. `releases.atom` 按 **ref 创建时间**排序，而且除了正式发布还带**裸 tag**。本仓库 2026-12-11
   推了一个归档 tag `archive/windows-native`（annotated tag，唯一指向老结构 Windows 分支，
   不要删），它排在 feed 最前。
2. 旧实现取**第一个** `/releases/tag/` 命中就当成版本，于是拿到 `archive%2Fwindows-native`
   （`/` 在路径段里被编码成 `%2F`）。
3. 版本比较遇到非数字段退回字典序，`"archive…" > "0"` 恒真，于是无条件判为「有新版本」。

macOS 端已修（`UpdateChecker+VersionRules.swift`：新增 `versionFromTag` 形态闸，feed 改成逐
entry 扫描，取第一个**版本形态**的 tag；顺便让资产选择跳过 Windows/Linux 包），Rust 端
（`rust/crates/siphon-update`）已同样修好。Windows 是唯一残留。

### 要改的代码：`windows/src/Siphon.Core/AutoUpdater.cs`

**① 加三个私有/静态辅助（放在 `ParseGitHubAtom` 前面）**

```csharp
    /// <summary>
    /// tag → 版本号；**不是版本形态的 tag 返回 null**（与 macOS 版
    /// UpdateChecker.versionFromTag 逐条对齐）。
    /// GitHub 的 releases.atom 按 ref 创建时间排序且带裸 tag，所以第一个 entry
    /// 不一定是版本；分支归档 tag（如 archive%2Fwindows-native）必须被跳过，
    /// 否则会被当成新版本提示安装。前导 v 可有可无，核心是 2–4 段纯 ASCII 数字；
    /// `-`/`+` 后缀原样保留。
    /// </summary>
    public static string? VersionFromTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return null;
        }

        var decoded = Uri.UnescapeDataString(tag.Trim());
        var version = decoded.StartsWith('v') || decoded.StartsWith('V') ? decoded[1..] : decoded;
        if (version.Length == 0)
        {
            return null;
        }

        var core = version.Split('-', '+')[0];
        var parts = core.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
        {
            return null;
        }

        foreach (var part in parts)
        {
            if (part.Length == 0 || !part.All(c => c is >= '0' and <= '9'))
            {
                return null;
            }
        }

        return version;
    }

    /// <summary>feed 里的 &lt;entry&gt; 片段；没有 &lt;entry&gt; 包裹时整段当一条。</summary>
    private static IEnumerable<string> AtomEntries(string xml)
    {
        const string open = "<entry>";
        const string close = "</entry>";
        var rest = xml;
        var found = false;
        while (true)
        {
            var start = rest.IndexOf(open, StringComparison.Ordinal);
            if (start < 0)
            {
                break;
            }

            var after = rest[(start + open.Length)..];
            var end = after.IndexOf(close, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            found = true;
            yield return after[..end];
            rest = after[(end + close.Length)..];
        }

        if (!found)
        {
            yield return xml;
        }
    }

    /// <summary>一条 entry 指向的 tag，只认 /releases/tag/ 链接，避免说明正文里
    /// 提到别的 tag 时带偏版本。</summary>
    private static string? AtomTag(string entry)
    {
        const string marker = "/releases/tag/";
        var search = entry;
        while (true)
        {
            var hit = search.IndexOf(marker, StringComparison.Ordinal);
            if (hit < 0)
            {
                return null;
            }

            var rest = search[(hit + marker.Length)..];
            var length = 0;
            while (length < rest.Length && rest[length] is not ('"' or '\'' or '<' or '>' or '/' or '?' or '#' or '&'))
            {
                length++;
            }

            var tag = rest[..length].Trim();
            if (tag.Length > 0)
            {
                return tag;
            }

            search = rest;
        }
    }
```

**② `ParseGitHubAtom` 整体换成逐 entry 扫描**（原 389–420 行，到 `Sha256Digest` 的注释前）

```csharp
    public static GitHubRelease? ParseGitHubAtom(string xml, string repo)
    {
        foreach (var entry in AtomEntries(xml))
        {
            var tag = AtomTag(entry);
            var version = VersionFromTag(tag);
            if (tag is null || version is null)
            {
                continue;
            }

            var page = $"https://github.com/{repo}/releases/tag/{tag}";
            return new GitHubRelease(version, "", page, null, null, null, FromAtom: true);
        }

        return null;
    }
```

**③ `ParseGitHubRelease` 里的版本提取换成同一个闸**（原 353–358 行）

```csharp
        var tag = node["tag_name"]?.ToString()?.Trim() ?? "";
        var version = VersionFromTag(tag);
        if (version is null)
        {
            return null;
        }
```

`UpdateChecker.CheckAsync` 在 REST 解析为 null 时的降级路径也要落到 Atom（REST 的
`releases/latest` 同样可能被裸 tag 抢到）。若现有代码在 `ParseGitHubRelease` 返回 null 时
直接报「无法识别」，把它改成先试 `FetchGitHubAtomAsync(...)` 再报错。

### 不要做

- **不要删 tag `archive/windows-native`**：它是老结构 Windows 分支唯一的引用（仓库只有
  `main` 一个分支），删了那批提交就只剩 reflog。
- 不要在 `VersionFromTag` 里做「预发布语义」猜测——只判形态，比较语义仍是 `IsNewer` 的事。
- 不要只补 `%2F` 解码就算修好：解码后 `archive/windows-native` 仍然是 `"archive…" > "0"`。

### 验收

```powershell
# 1) 构建仍 0 警告 0 错误
dotnet build windows\Siphon.sln -p:Platform=x64 -c Debug

# 2) 静态：三处都应该有新实现（都应各有一行输出）
Select-String -Path windows\src\Siphon.Core\AutoUpdater.cs -Pattern 'VersionFromTag\(|AtomEntries\(|AtomTag\('

# 3) 真实 feed：打开选项 → 关于/更新 → 检查更新（来源 GitHub Releases）
#    期望「已是最新版本」，且不再出现「新版本 archive%2Fwindows-native」
```

### 建议提交

```
fix(windows): 更新检查不再把分支归档 tag 当成新版本

releases.atom 按 ref 创建时间排序且带裸 tag，取第一个 /releases/tag/ 命中会把
archive/windows-native（百分号编码成 archive%2Fwindows-native）当成新版本，
而非数字段退回字典序又让 "archive…" > "0" 恒真，于是真正的 0.6.4 被挡住。
新增 VersionFromTag 形态闸（前导 v 可选 + 2–4 段纯数字），atom 改为逐 entry
扫描，REST 的 tag_name 同样过闸并降级到 atom。对齐 macOS 0.6.4+ 与 Rust 端。
```


---

## 9. 追加（2026-12-16）：Rust 控制面 JSON 契约扩展（15–17 轮）

> Windows 端有自己独立的引擎与控制面，不依赖 Rust 后端；本节只是**契约告知**，
> 不影响 §1–8 的 P0 任务。若将来 Windows 客户端要对接 Rust headless 后端
> （`siphon-rust` 的 REST），需知悉以下新增字段。全部是 **可选字段**，旧客户端
> 按 JSON 忽略未知键即可，不破坏兼容。

| 轮 | 路由 | 新增字段 / 行为 | Windows 端含义 |
|---|---|---|---|
| 15 | `GET /config` | `config.cookieHosts`（整数，只读） | 已缓存 Cookie 的主机数；不回显 Cookie 值 |
| 15 | `POST /config` | 动作键 `clearCookies: true` | 清空 Cookie 罐；返回体 `notes` 含说明 |
| 16 | `POST /add` | 顶层 `private: true` | 隐私窗口任务：其 Cookie 只留内存、不落盘；`options` 里注入 `siphon.private=1`（控制键，不发成 HTTP 头） |
| 17 | `GET /tasks/{id}` | `task.events: [{at, text}]`（newest-first，最多 30 条） | 生命周期事件流；**列表 `GET /tasks` 不带此字段**（避免 payload 膨胀） |
| 18 | `GET /recent` | 排序改为按 `completedAt` 倒序（此前按加入时间）；`finished` 用真实完成时刻而非查询时刻 | 「最近下载」的顺序与时间更准确 |
| 19 | — | 纯 GUI 偏好（9 套强调色）落 `ui-preferences.json`，不进控制面 | 无契约变化 |
| 20 | `GET /config` | `config.debridTokens: [{providerId, secretSet}]`（只读状态，不回显 token） | debrid 服务商 token 是否已配置 |
| 20 | `POST /config` | 动作键 `debridTokens: {providerId: token}`（空串 = 清除，未知 id 报 `invalid_params`） | token 只进 0600 `credentials.json`；`GET /config` 不能带走明文 |
| 21 | — | 纯 GUI 偏好：`ui-preferences.json` 新增 `language`（`zh-Hans` / `zh-Hant` / `en`） | 无控制面契约变化；老文件缺字段回落 `zh-Hans` |

落地文件（Rust 侧，供对照）：`rust/crates/siphon-api/src/control.rs`（契约结构）、
`rust/crates/siphon-runtime/src/{control_backend,manager,task_events,cookie_jar,options,debrid_service}.rs`、
`rust/crates/siphon-protocols/src/debrid.rs`（5 家协议解析）、
`rust/crates/siphon-ui/src/views/settings.rs`（Cookie / Debrid / 主题 / 界面语言入口）与 `detail_tabs.rs`（事件 tab）、
`rust/crates/siphon-ui/src/i18n.rs` + `assets/i18n/{en,zh-Hans,zh-Hant}.tsv`（第 21 轮内嵌语言表，
复用 macOS 目录的中文原文键；Rust 独有文案缺键时保持中文）。`language` 只写本地
`ui-preferences.json`，不进 `config.json`，Windows 端无需读取或同步。

磁盘文件权限口径（三端建议对齐）：`config.json` / `credentials.json` / `cookies.json` /
`task-events.jsonl` 在 Rust 端均为 **0600 + 原子写 + 拒符号链接**；
`tasks.json` 保持 0644（不含任何凭据）。私密任务的 `cookie` / `authorization`
在写 `tasks.json` 前必须剥离（`shared/contracts/task-record.v1.json` 的
`x-siphon-rules.private-tasks` 已有此约束）。debrid token 与站点登录密码同属秘密，
只进 0600 `credentials.json`；`GET /config` 对这三类秘密一律只回 `secretSet` 布尔值。
