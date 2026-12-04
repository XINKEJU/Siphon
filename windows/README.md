# Siphon for Windows

macOS 版 Siphon（Swift + SwiftUI/AppKit）的 Windows 原生移植工程。
技术栈：**C# + .NET 8 + WinUI 3（Windows App SDK 1.8）**。

当前阶段：**P0 最小可用链路已跑通**——原生 HTTP 下载、aria2 引擎、浏览器本地网关、CLI
四者共用同一份任务状态；UI 已接真实任务，不再使用示例数据。

完整功能清单与 macOS 依赖映射见 [FEATURE-INVENTORY.md](FEATURE-INVENTORY.md)。

## 环境要求

| 项目 | 版本 |
|---|---|
| .NET SDK | 8.0+（本机 10.0.400 / 8.0.413 均通过） |
| Windows | 10 1809+；Mica 需 Windows 11 |
| Windows SDK | 10.0.19041 或更高 |
| Windows App SDK | NuGet 1.8.260921001（工程为 self-contained） |

## 构建与运行

```powershell
# 在仓库根目录
dotnet build windows\Siphon.sln -p:Platform=x64 -c Debug

# 运行主程序
.\windows\src\Siphon.Windows\bin\x64\Debug\net8.0-windows10.0.19041.0\Siphon.exe

# CLI
.\windows\src\Siphon.Cli\bin\Debug\net8.0\siphon.exe api-status

# 浏览器网关（通常由 Chrome/Edge 拉起）
.\windows\src\Siphon.BrowserHost\bin\Debug\net8.0\Siphon.BrowserHost.exe
```

> WinUI 3 不支持 AnyCPU，构建时必须指定 `-p:Platform=x64`（或 x86 / ARM64）。

## 工程结构

```
windows/
  Siphon.sln
  FEATURE-INVENTORY.md              macOS→Windows 功能清单与平台映射
  src/Siphon.Core/                  共享核心（net8.0 类库）
    DownloadTask / TaskStore        五态任务模型与 tasks.json 原子持久化
    NativeHttpEngine                HttpClient + Range 断点续传 + 校验和
    Aria2Bootstrap / Aria2Engine    aria2c 子进程、随机端口/secret、JSON-RPC
    EngineRouter                    按协议选择引擎
    DownloadManager                 并发队列、暂停/恢复、速度采样
    LoopbackApiServer               127.0.0.1:17801 手写 HTTP + Bearer 鉴权
    SiphonPaths / LocalAuthToken    路径与令牌发布
  src/Siphon.Windows/               WinUI 3 界面（unpackaged）
  src/Siphon.Cli/                   siphon 命令行
  src/Siphon.BrowserHost/           Chrome/Edge Native Messaging 网关
  installer/                        WiX MSI 安装包（Siphon.wxs / OptionsDlg.wxs / build-installer.ps1）
  tools/aria2/aria2c.exe            aria2 1.37 便携版（GPLv2，独立进程调用）
  scripts/register-native-messaging.ps1
```

## 安装包（MSI）

`windows/installer/build-installer.ps1` 会把主程序（.NET 8 + Windows App SDK 双自包含、
unpackaged）、浏览器网关和 `windows/tools/aria2/` 便携包打成 per-user MSI。

### 构建

```powershell
# 一次性准备 WiX 5（本机没有 Visual Studio 工作负载也可以）
dotnet tool install --global wix --version 5.0.2
wix extension add -g WixToolset.UI.wixext/5.0.2

# 构建（默认 x64 / 0.5.0）
pwsh -File windows\installer\build-installer.ps1

# 指定架构与版本
pwsh -File windows\installer\build-installer.ps1 -Arch x64 -Version 0.5.0
```

产物：`build\installer\output\Siphon-<版本>-x64.msi`（脚本末尾会打印 SHA256）。
`windows/tools/aria2/aria2c.exe` 必须先就位，脚本会把它复制进安装目录的 `tools\aria2\`。

### 安装 / 卸载

安装包默认按当前用户安装到 `%LOCALAPPDATA%\Programs\Siphon`，不需要管理员权限，
安装向导里可以改目录；卸载只删除程序文件与安装时创建的快捷方式，
`%LOCALAPPDATA%\Siphon` 下的配置、任务记录和用户下载目录都不会被触碰。

| 操作 | 命令 |
|---|---|
| 图形安装 | `msiexec /i Siphon-0.5.0-x64.msi` |
| 静默安装（默认选项） | `msiexec /i Siphon-0.5.0-x64.msi /qn` |
| 指定目录 | `msiexec /i Siphon-0.5.0-x64.msi INSTALLDIR="D:\Apps\Siphon"` |
| 加桌面快捷方式 | `msiexec /i Siphon-0.5.0-x64.msi DESKTOP_SHORTCUT=1` |
| 加浏览器宿主注册 | `msiexec /i Siphon-0.5.0-x64.msi NATIVE_MESSAGING=1` |
| 全部选项 | `msiexec /i Siphon-0.5.0-x64.msi DESKTOP_SHORTCUT=1 NATIVE_MESSAGING=1` |
| 静默卸载 | `msiexec /x Siphon-0.5.0-x64.msi /qn` |

`DESKTOP_SHORTCUT` 与 `NATIVE_MESSAGING` 都是公开属性，默认为 0（不勾选），
图形安装时对应“安装选项”页上的两个复选框。

### 浏览器原生消息宿主（可选）

勾选该选项或传 `NATIVE_MESSAGING=1` 时，安装程序会：

- 在安装目录写入 `com.xinkeju.siphon.json`（`path` 是相对清单文件的
  `Siphon.BrowserHost.exe`，可通过 Chrome / Edge 的清单规则定位宿主）；
- 在 `HKCU\Software\Google\Chrome\NativeMessagingHosts\com.xinkeju.siphon`
  与 `HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.xinkeju.siphon`
  写入指向该清单的默认值；
- 卸载时连同清单与两个注册表项一起删除。

清单里的 `allowed_origins` 固定为扩展 `manifest.json` 中公钥推导出的 ID
`chrome-extension://miekohmodiedgbojhghdcjpoejfgjonl/`。开发阶段如需换扩展 ID，
仍可使用 `scripts/register-native-messaging.ps1 -ExtensionId <ID>` 重新登记。

## P0 已实现

- **原生 HTTP**：单流 + HTTP Range 断点续传；暂停保留 `.siphon-part`，恢复从已有字节继续；
  完成后可选 MD5/SHA-1/SHA-256/SHA-384/SHA-512 校验并原子改名。
- **aria2**：自动定位 `tools/aria2/aria2c.exe`，动态回环端口 + RPC secret；
  支持 URL / Magnet / Metalink / .torrent；暂停/恢复映射到 aria2 pause/unpause。
- **限速**：`config.speedLimit` 支持 `1048576` / `1M` / `512K` / `0`（不限）；
  原生引擎按已下载字节做节流，aria2 引擎启动时传 `--max-overall-download-limit`，
  运行中调用 `changeGlobalOption` 立即生效；单任务可用 `task.speedLimitBytes` 覆盖。
- **冲突策略**：`config.conflictPolicy` = `rename`（默认，追加 ` (n)`）/ `overwrite`（覆盖）/
  `skip`（目标已存在时返回明确错误）；原生引擎与 aria2 均遵循。
- **断点认领**：`engineGid` 持久化到 `tasks.json`，重启时沿用 aria2 session 恢复原任务，
  暂停中的任务不会重复创建。
- **安全**：本地 API 令牌与 aria2 secret 文件使用 ACL 收紧为「仅当前用户 FullControl」。
- **本地接口**：`127.0.0.1:17801`，除 `GET /ping` 外均需 `Authorization: Bearer <token>`；
  校验 Host 防 DNS rebinding；不返回 CORS 头。
- **CLI**：`add / list / get / status / pause / resume / priority / pause-all / resume-all /
  remove / remove-completed / start-queue / stop-queue / queues / config / config-set / schema`
  等；退出码 0/1/2/3/4。
- **浏览器网关**：stdio 帧协议 → 转发到本地接口；支持 legacy `{type:"add"}` 与 MDM 扁平
  `{url, referrer, cookies, userAgent, filename}` 交接；应用未启动时尝试自动拉起。
- **UI**：分类导航计数、14 列任务表、搜索、详情检查器、状态栏、暂停/继续/删除/全部停止/
  删除已完成/队列启停、添加 URL（含 Magnet）、添加 .torrent 均为真实动作。
- **托盘**：Win32 `Shell_NotifyIcon`（无第三方库）常驻图标，复用品牌图标的多尺寸 ICO，
  按任务栏明暗主题切换；左键双击还原并激活主窗口；右键菜单含显示/隐藏、暂停全部、
  继续全部、退出；关闭窗口收起为托盘，托盘菜单才是真正退出。

## 本地接口与 CLI

```powershell
$token = Get-Content "$env:LOCALAPPDATA\Siphon\local-api-token"
curl.exe -s http://127.0.0.1:17801/ping

# CLI 会自动读取上面的令牌文件；也可用 SIPHON_TOKEN 覆盖
siphon add "https://example.com/file.zip" --name file.zip --dir "$env:USERPROFILE\Downloads"
siphon add "magnet:?xt=urn:btih:..." --name demo
siphon add "https://example.com/big.bin" --engine aria2   # 强制走 aria2
siphon list
siphon status
siphon pause <id>
siphon resume <id>
siphon remove-completed
siphon torrents                        # BT 任务列表
siphon torrent-info <id>               # 含种子内文件清单与 gid
siphon torrent-select <id> 0 2         # 只下载第 1、3 个文件
siphon torrent-rename <id> ...         # 返回 not_implemented（退出码 3）
siphon torrent-recheck <id>            # 返回 not_implemented（退出码 3）
siphon video-info <url>                # 返回 not_implemented（退出码 3）
```

REST 形状：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/ping` | 无需鉴权，存活探测 |
| GET | `/tasks` | 任务列表，支持 `state/queue/category/query` |
| GET | `/tasks/{id}` | 单个任务详情 |
| POST | `/add` | `{url, name?, dir?, queue?, later?, headers?, checksum?, engine?}`；`ed2k:` 返回 `unsupported` |
| GET | `/torrents` | BT 任务列表 |
| GET | `/torrents/{id}` | 任务详情 + 种子文件清单 + `gid` |
| POST | `/torrent/select` | `{id, indexes:[...]}` 选择要下载的文件 |
| POST | `/torrent/rename` `/torrent/recheck` `/video/info` | `501 Not Implemented` + `code:"not_implemented"` |
| POST | `/browser/add` | 浏览器扁平交接 |
| POST | `/pause` `/resume` `/remove` | `{id}` |
| POST | `/pause-all` `/resume-all` `/remove-completed` | 批量 |
| GET/POST | `/config` | 并发、限速、下载目录、冲突策略 |
| GET | `/queues` · POST `/queue` | 队列信息与启停 |
| GET | `/recent` · POST `/act` · `/rules` | 扩展契约 |

## 浏览器网关注册

```powershell
# 先编译，再把 <扩展ID> 换成扩展的 chrome-extension:// ID
.\windows\scripts\register-native-messaging.ps1 -ExtensionId <扩展ID>

# 注销
.\windows\scripts\register-native-messaging.ps1 -ExtensionId <扩展ID> -Unregister
```

脚本会写入 `%LOCALAPPDATA%\Siphon\native-messaging\com.xinkeju.siphon.json`，并在
`HKCU\Software\Google\Chrome\NativeMessagingHosts` 与
`HKCU\Software\Microsoft\Edge\NativeMessagingHosts` 注册同一个主机名。

## 验证记录（本机实测）

- 原生 HTTP：20 MB 本地文件下载完成，SHA-256 与源文件一致；暂停后文件字节数稳定，恢复后完成且哈希一致。
- aria2：强制 `--engine aria2` 下载 20 MB，8 连接，完成后哈希一致；暂停/恢复后完成且哈希一致。
- 浏览器网关：`{type:"ping"}`、`{type:"add"}`、MDM 扁平 `{url, filename, referrer, cookies}` 均返回 `ok:true` 并创建真实任务。
- CLI：`add/list/get/status/pause/resume/config/queues/schema` 全链路通过；错误令牌返回退出码 4。
- 持久化：应用重启后 9 条测试任务与完成状态完整恢复。
- 限速：8 MB 文件 + 1 MB/s，原生引擎 9.1 s、aria2 引擎 9.5 s 完成，SHA-256 均一致。
- 冲突策略：`rename` 生成 `conflict (1).txt` 并保留原文件；`overwrite` 覆盖成功；
  `skip` 返回明确错误（退出码 3）。
- Metalink / .torrent URL：`.metalink` 与 `.torrent` 走 `addMetalink`/`addTorrent`，
  跟随 `followedBy` 派生 GID，落盘真实内容而非种子文件本身，哈希一致。
- 重启认领：暂停任务重启后沿用原 `engineGid` 恢复并完成，文件不重复。
- 令牌 ACL：`icacls` 仅显示当前用户 `(F)`，无继承的 SYSTEM/Administrators/Users。
- `.bak` 回滚：主文件损坏时从 `tasks.json.bak` 恢复，并保留 `.bad-<时间戳>`。

## 尚未实现（后续阶段）

- Options 13 页、每任务进度窗口、列排序/拖宽/显隐与列宽持久化。
- 通知、全局热键、开机启动、任务栏进度。
- HLS / DASH / yt-dlp / gallery-dl、eD2K、Metalink 分片校验、多段 work-stealing。
  eD2K 目前会返回明确 `unsupported` 错误，不会静默落到 aria2。
- 自定义分类、调度器、远程配对、MDXP。