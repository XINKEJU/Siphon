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

- [ ] `dotnet build` 0 警告 0 错误
- [ ] §3 的两条 `Select-String` 均无输出
- [ ] CLI `torrent-rename` 退出码 1；REST `POST /torrent/rename` 返回 404
- [ ] `torrents / torrent-info / torrent-select / torrent-recheck / torrent-seed` 仍可用
- [ ] README 四处 + `PORTING-AUDIT.md` D10 已改，命令数写作 29
- [ ] 自动化契约已确认无 rename 残留（`SELECT` 两条 `Automation.cs` / `McpServer.cs`）
- [ ] `git diff` 中没有与 rename 无关的顺手改动
