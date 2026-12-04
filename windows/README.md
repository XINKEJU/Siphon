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
  tools/aria2/aria2c.exe            aria2 1.37 便携版（GPLv2，独立进程调用）
  scripts/register-native-messaging.ps1
```

## P0 已实现

- **原生 HTTP**：单流 + HTTP Range 断点续传；暂停保留 `.siphon-part`，恢复从已有字节继续；
  完成后可选 MD5/SHA-1/SHA-256/SHA-384/SHA-512 校验并原子改名。
- **aria2**：自动定位 `tools/aria2/aria2c.exe`，动态回环端口 + RPC secret；
  支持 URL / Magnet / Metalink / .torrent；暂停/恢复映射到 aria2 pause/unpause。
- **本地接口**：`127.0.0.1:17801`，除 `GET /ping` 外均需 `Authorization: Bearer <token>`；
  校验 Host 防 DNS rebinding；不返回 CORS 头。
- **CLI**：`add / list / get / status / pause / resume / priority / pause-all / resume-all /
  remove / remove-completed / start-queue / stop-queue / queues / config / config-set / schema`
  等；退出码 0/1/2/3/4。
- **浏览器网关**：stdio 帧协议 → 转发到本地接口；支持 legacy `{type:"add"}` 与 MDM 扁平
  `{url, referrer, cookies, userAgent, filename}` 交接；应用未启动时尝试自动拉起。
- **UI**：分类导航计数、14 列任务表、搜索、详情检查器、状态栏、暂停/继续/删除/全部停止/
  删除已完成/队列启停、添加 URL（含 Magnet）、添加 .torrent 均为真实动作。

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
```

REST 形状：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/ping` | 无需鉴权，存活探测 |
| GET | `/tasks` | 任务列表，支持 `state/queue/category/query` |
| GET | `/tasks/{id}` | 单个任务详情 |
| POST | `/add` | `{url, name?, dir?, queue?, later?, headers?, checksum?, engine?}` |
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

## 尚未实现（后续阶段）

- Options 13 页、每任务进度窗口、列排序/拖宽/显隐与列宽持久化。
- 托盘（Win32 `Shell_NotifyIcon`）、通知、全局热键、开机启动、任务栏进度。
- HLS / DASH / eD2K / yt-dlp / gallery-dl、Metalink 分片校验、多段 work-stealing。
- 自定义分类、调度器、限速实际执行、MCP / 远程配对、MDXP。