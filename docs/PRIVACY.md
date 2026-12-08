# Siphon Connector 隐私政策 / Privacy Policy

**适用范围 / Scope**：本文档描述浏览器扩展 **Siphon Connector**（Chrome / Edge / Brave / Firefox）处理数据的方式。
配套的 macOS 应用 Siphon 同样开源，可自行审计：<https://github.com/XINKEJU/Siphon>。

最后更新：2026-12-08

---

## 中文

### 一句话

扩展只与本机运行的应用（`127.0.0.1`）和你正在浏览的网站通信；没有账号、没有埋点、没有第三方服务器。

### 扩展做什么

Siphon Connector 是 macOS 应用 Siphon 的配套连接器。它**自己不下载任何文件**，
只把浏览器的下载请求与页面上的媒体地址交给本机的应用，由应用完成传输。

### 处理哪些数据（全部只在本机流转）

| 数据 | 何时读取 | 用途 | 去向 |
|---|---|---|---|
| 当前标签页的地址、标题 | 你点击工具栏图标或页面浮钮时 | 让应用知道要下载什么 | 仅经 native messaging 交给本机应用 |
| 页面里 `<video>`/`<audio>`/链接的地址 | 你点击浮钮时 | 生成下载任务 | 同上 |
| 网络响应头（`Content-Type`、`Content-Length`、`Content-Range`、状态码） | 浏览过程中被动观察 | 判断是否为可下载的媒体、排除分片与 Range 响应 | 不落盘、不外发 |
| 站点 Cookie | **仅在你点击浮钮时**，针对该站点 | 让应用带上你的登录态去取需要会话的媒体 | 仅交给本机应用，不发送到任何服务器 |
| 浏览器的代理配置 | 你触发一次下载时 | 让应用沿与页面相同的代理下载 | 仅交给本机应用 |
| 你的扩展设置（按钮大小、自动接管规则、列表排序等） | 你修改设置时 | 记住偏好 | 存于浏览器本地 `chrome.storage` |

### 不做什么

- **不上传到任何第三方服务器**：扩展没有自己的后端，没有分析 SDK，没有错误上报，没有远程日志。
- **不收集**个人身份、健康、财务、位置、通讯录、浏览历史清单。
- **不做广告**，不出售、不出租、不共享任何数据，不用于信用评估。
- **不加载远程代码**：Manifest V3 禁止，本项目也未使用；所有逻辑都在提交到商店的包里。
- **不修改或拦截网络请求**：`webRequest` 只做观察（读取响应头），不阻断、不改写。

### 数据保留与删除

- Cookie、地址等信息在内存中短暂使用，随请求结束丢弃。
- 设置存于浏览器本地，卸载扩展或用浏览器的「清除扩展数据」即可删除。
- 本机应用保存的下载记录只在你自己的磁盘上，由你在应用里删除。

### 权限与用途

每一项权限的用途见 `docs/EXTENSION-STORE.md` 的权限理由表；
本仓库源码即为完整实现，可逐条核对（`macos/Resources/BrowserExtension/`）。

### 儿童

本扩展不面向 13 岁以下儿童，也不收集任何年龄信息。

### 变更与联系方式

政策变更会更新本文件的「最后更新」日期并提交到仓库，历史可查。
问题与数据相关的请求请开 issue：<https://github.com/XINKEJU/Siphon/issues>

---

## English

### In one sentence

The extension talks only to the app running on your own machine (`127.0.0.1`) and to the site you are already
visiting. No account, no analytics, no third-party server.

### What it does

Siphon Connector is the browser companion for the macOS app Siphon. It **does not download anything itself**;
it hands download requests and media URLs to the local app, which performs the transfer.

### What it handles — and where it goes

- **Page URL and title** — read when you click the toolbar icon or the floating button; passed to the local app.
- **Media/link URLs on the page** — read when you click the floating button; passed to the local app.
- **Response headers** (`Content-Type`, `Content-Length`, `Content-Range`, status) — observed passively while you
  browse, used to tell real media from HTML and to exclude segmented/ranged responses. Never stored, never sent anywhere.
- **Site cookies** — read **only** for the site you are on and **only** when you click the floating button, so the
  local app can fetch media that requires your session. Passed to the local app over native messaging only.
- **Browser proxy configuration** — read (never modified) and passed to the local app so downloads use the same route.
- **Your settings** — stored locally in `chrome.storage`.

### What it never does

- No data is sent to any server operated by us or by a third party. No analytics SDK, no crash reporting, no remote logging.
- No collection of identity, health, financial, location, contacts, or browsing-history lists.
- No advertising, no sale or sharing of data, no use for creditworthiness.
- No remotely hosted code (prohibited by Manifest V3 and absent here).
- No request blocking or modification: `webRequest` is used observationally only.

### Retention and deletion

Cookies and URLs are used transiently in memory and discarded with the request. Settings live in local browser
storage and are removed when you uninstall the extension or clear extension data. Download history kept by the
desktop app stays on your disk and is deleted by you in the app.

### Children

Not directed to children under 13; no age data is collected.

### Changes and contact

Changes update the date above and are committed to the repository, so the history is auditable.
Open an issue for questions or data requests: <https://github.com/XINKEJU/Siphon/issues>

---

MIT License · © 2026 XINKEJU · <https://github.com/XINKEJU/Siphon>
