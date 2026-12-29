# Bootstrap 清单拉取与可写目录自更新

## 背景

Ghost ADR 0016/0037 要求：bootstrap 数据（tracker、server.met 等）由应用经全局代理拉取缓存、引擎只读本地文件；应用内自更新只覆盖可写目录安装。Siphon 已有 `UpdateChecker` 单文件自替换与 H9 公共 tracker 内置快照，但缺少订阅拉取与可写目录守卫。

## Considered Options

- **引擎启动时在线拉取 bootstrap**：离线或代理故障会拖慢/阻断任务创建。
- **将清单塞进 config.json**：二进制与配置混存，容易不一致。
- **后台拉取 + 磁盘缓存 + 内置快照兜底**：`BootstrapLists.Apply` 快照 `名称=HTTPS URL` 订阅并读 `bootstrap/<name>.txt`；`RefreshAsync` 经全局代理后台拉取（TTL 24 小时、2MB 上限、内容校验、原子替换），永不阻塞启动；`PublicTrackers` 优先使用缓存、无缓存回落内置快照。
- **自更新前探测写权限**：`UpdateChecker.CanSelfUpdate()` 在应用目录试写探针文件；只读目录拒绝生成替换脚本并引导 MSI 升级。

## Consequences

- 离线、首次启动、订阅投毒或失败均不改变现有下载行为。
- 设置页可查看各清单缓存条数并手动强制刷新。
- 安装目录在 `%LOCALAPPDATA%\Programs\Siphon` 时通常可写，应用内自替换可用；系统级只读安装自动回退 MSI。
