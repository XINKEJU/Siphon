# 站点级 TLS 指纹走 yt-dlp 桥接

## 背景

反爬站点要求浏览器 TLS 指纹。Ghost 用 Rust `wreq` 在进程内模拟全浏览器握手；Siphon 已在 403/429 时借 yt-dlp 的 `curl_cffi` 桥接（`--impersonate`）重试一次，避免引入重型原生 TLS 依赖。

## Considered Options

- **内置 curl-impersonate / wreq 绑定**：维护成本高、跨平台构建复杂，与既有 yt-dlp 桥接重复。
- **全局所有请求都走桥接**：牺牲分段、限速、恢复校验等原生引擎能力。
- **站点级指纹表 + 首跑即伪装**：配置「站点=目标」快照，命中站点从第一次请求就路由到 yt-dlp 引擎并首跑 `--impersonate`；未命中仍按原决策，失败后才借桥接重试。

## Consequences

- 保持单文件自包含发布体积不变，复用已随包分发的 yt-dlp。
- 命中站点不再经历一次必然失败的 403 教训，但仍失去分段并发（与浏览器抓取语义一致）。
