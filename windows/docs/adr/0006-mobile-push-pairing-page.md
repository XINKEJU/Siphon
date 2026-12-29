# 手机推送链接到 PC：配对页轻替代 Android 端

## 背景

Ghost 有 Android 客户端；Siphon 聚焦 Windows 桌面，现阶段不做移动端 App。已有 `CLI send` 与 HTTPS 远控服务（自签证书 + 8 位配对码 + `/api/pair` + `/api/add`），但对外缺少手机可直接打开的配对页。

## Considered Options

- **开发 Android 客户端**：超出桌面产品聚焦，维护与分发成本高。
- **仅保留 CLI send**：需要用户先在电脑上敲命令，手机分享链接无法直接推送。
- **手机友好配对页 + 二维码/短码**：`RemoteControlServer` 首页按客户端实际访问的 Host 生成 `https://<host>/?code=<8位短码>` 与内嵌二维码 SVG；手机扫码后核对证书指纹、输入/自动填入短码取得 Bearer token，即可粘贴多行链接批量推送并查看任务列表；设置页可一键启动服务、显示二维码与复制配对链接。

## Consequences

- 二维码按请求 Host 生成，手机扫码不会指到错误的网卡地址。
- 沿用自签 HTTPS + 8 位短码 + 5 分钟 TTL，除 `/api/pair` 与首页外全部要求 Bearer token。
- 手机首次访问需确认自签证书，页面展示 SHA-256 指纹供核对。
