# 上架 Chrome Web Store

扩展本体在 `macos/Resources/BrowserExtension/`，打包脚本是 `scripts/pack-store.sh`。
这份文档只讲「商店那一侧」要做的事：注册账号、填什么、写什么、会被问什么。

上架的意义：Chrome 44+ 之后本地 `.crx` 不能静默安装，用户只能开开发者模式「加载已解压的扩展程序」。
上架后是一次点击安装，并且扩展更新能自动推送（这是当前最大的用户体验缺口）。

---

## 1. 注册开发者账号（一次性，约 15 分钟）

1. 打开 <https://chrome.google.com/webstore/devconsole>，用 Google 账号登录。
2. 首次进入会让你接受开发者协议并付 **5 美元一次性注册费**（信用卡或 Google Pay）。
   这是**账号级**费用，之后发布多少个扩展都不再收费。
3. 注册页会问 EEA 法律下的身份：
   - **交易者（Trader）**：商业化、付费、以公司名义发布 → **必须公开地址与电话**。
   - **非交易者（Non-trader）**：个人开发、免费开源 → 不公开个人信息。
   Siphon 是 MIT 免费开源，选 **非交易者**。将来要商业化可在后台变更。
4. 账号级硬性前置（不做就发不出去）：
   - **开启两步验证（2SV）**：Google 账号安全设置里打开，2021 年起强制，至今仍然强制。
   - **验证联系邮箱**：审核结果、下架通知都发到这里，用一个真的会看的邮箱。
   - **设置发布者显示名**：会显示在每个扩展下面，建议填品牌名 `XINKEJU`，不要用邮箱前缀。
5. 新账号默认**只能发布 2 个扩展**（2026-08-20 起的风控策略），后台可提交申请提额。
   Siphon 只发一个，不受影响。
6. 可选但值得做：验证 `github.com/XINKEJU` 域名，列表会显示「已验证发布者」徽章。

> 账单与地区：中国大陆的卡有时会被支付风控挡下，用支持外币的 Visa/MasterCard；
> 失败就换卡或改用 Google Pay，不要反复重试同一张卡。

---

## 2. 打包上传

```bash
./scripts/pack-store.sh     # → build/Siphon-extension-store.zip
```

脚本做了四件商店会在意的事：

- `manifest.json` 放在压缩包**根目录**（打包目录本身是上传失败最常见的原因）；
- 排除 `manifest-firefox.json`（多一份自相矛盾的清单会被审阅者追问）与 `siphon-extension.pem`（私钥绝不上传）；
- 去掉 Firefox 专属的 `browser_specific_settings`；
- 自检：MV3、无 `__MACOSX`、清单在根、版本号。

**版本号规则**：同一扩展的版本必须**严格递增**，且**永不复用**（不能回滚重发同一个号）。
当前 `version` 是 `0.6.2`；以后每次上传递增即可，与 App 的版本号互不影响。

`manifest.json` 里的 `"key"` 字段保留：它固定了扩展 ID，而应用的 native messaging 清单按 ID 放行，
不保留的话上架后扩展 ID 会变，网关握手直接失败。

---

## 3. 商店条目文案（可直接复制）

| 字段 | 内容 |
|---|---|
| 名称（≤75 字符） | `Siphon Connector` |
| 摘要（≤132 字符） | `Send browser downloads to the native Siphon app for macOS — multi-connection, resume, queues, and video pages.` |
| 分类 | `Productivity`（或 `Tools`） |
| 语言 | English（另有 50 个 `_locales` 语言包会自动生效） |

详细描述（英文，商店正文）：

```
Siphon Connector hands downloads from your browser to Siphon, a native macOS
download manager. It is a companion to the desktop app, not a standalone
downloader — nothing is downloaded by the extension itself.

What it does

• Intercepts browser downloads and forwards them to the app, where they get
  multi-connection transfers, resume, per-task speed limits and queues.
• Adds a floating button on pages that contain video or audio, so a stream the
  browser cannot save (HLS/DASH, blob: URLs) can still be downloaded.
• Sends the current tab's URL, title and cookies to the locally running app so
  it can fetch content that requires your session.
• Mirrors the browser's proxy configuration to the app, so downloads follow the
  same route as the page you are viewing.
• Shows the app's queue in the popup: progress, pause, resume, open file.

Privacy

Everything stays on your machine. The extension talks only to 127.0.0.1 (the
local app) and to the site you are already on. There is no account, no analytics,
no remote logging, and no remotely hosted code. See the privacy policy:
https://github.com/XINKEJU/Siphon/blob/main/docs/PRIVACY.md

Requires the free, open-source Siphon app for macOS:
https://github.com/XINKEJU/Siphon/releases
```

---

## 4. 隐私页（Privacy practices）

商店对「能看网页内容」的扩展一律要求隐私政策 URL 与逐项说明。勾选与填写要点：

- **单一用途（Single purpose）**：
  `Forward downloads from the browser to the local Siphon desktop app.`
- **隐私政策 URL**：
  `https://github.com/XINKEJU/Siphon/blob/main/docs/PRIVACY.md`
  （必须是公网可访问的页面，不能是 PDF、不能是下载链接；GitHub 页面满足要求）
- **数据使用披露**：
  - 网站内容（Website content）：**是**——读取页面地址、标题、响应头的 `Content-Type`/`Content-Length` 用于判断是否可下载。
  - 身份验证信息（Authentication information）：**是**——用户点击浮钮时读取当前站点的 Cookie，仅通过 native messaging 交给**本机** App，不发送到任何服务器。
  - 个人标识、健康、财务、位置、通讯录：**否**。
  - 用途勾选：**仅用于扩展的单一用途**；不用于广告、不出售、不用于信用评估。

---

## 5. 逐条权限理由（英文，逐项粘贴）

商店会为 `permissions` 每一项要一段理由，敏感权限（`cookies`、`webRequest`、`tabs`、`downloads`）会触发人工深审。
以下是按代码实际调用写的，**别改成更宽泛的说法**，与代码不一致是常见拒因。

| 权限 | 理由（English） |
|---|---|
| `downloads` | `Listen for downloads the browser starts, cancel them, and hand the URL to the desktop app so the download is performed with multi-connection resume. Also used to trigger a download of a link the app reports as already available.` |
| `contextMenus` | `Add a "Download with Siphon" item to the right-click menu on links, images and media.` |
| `storage` | `Persist the user's preferences (button size, which links are auto-forwarded, popup sort order) and the local API token.` |
| `cookies` | `When the user clicks the floating download button, read the cookies of that site so the local app can fetch the media with the user's existing session. Cookies are passed only to the locally running app over native messaging and are never sent to any server.` |
| `webRequest` | `Observe response status, Content-Type, Content-Length and Content-Range headers to tell real media files from HTML pages and to exclude segmented or ranged responses. Requests are never blocked or modified.` |
| `scripting` | `Inject the floating download button into pages that contain video or audio, and read the page's media elements when the user clicks it.` |
| `proxy` | `Read (never change) the browser's proxy configuration so the desktop app routes its downloads through the same proxy as the page the user is viewing.` |
| `tabs` | `Know which tab is active so the floating button and the popup act on the page the user is looking at, and open links in a new tab.` |
| `nativeMessaging` | `Communicate with the locally installed Siphon desktop app, which performs the actual downloads. This is the only channel between the extension and the app.` |
| `notifications` | `Notify the user when a link was handed to the app, or when the app is not running.` |
| `host_permissions: http://127.0.0.1/*` | `Reach the local app's HTTP API bound to loopback only.` |
| `optional_host_permissions: http://*/*, https://*/*` | `Requested at runtime, per site, only when the user clicks the floating button or chooses to forward downloads on that site. Used to fetch the page and its media playlist to resolve a downloadable stream.` |

---

## 6. 视觉素材

| 素材 | 要求 | 现有 |
|---|---|---|
| 图标 | 128×128 PNG | `macos/Resources/BrowserExtension/icons/icon128.png` ✓ |
| 截图 | 1280×800 或 640×400，1–5 张，**至少一张** | 需现拍 |
| 宣传图（可选） | 440×280；大图 1400×560 | 可不做 |

截图怎么拍（商店不认自己裁的尺寸）：

```bash
# 1. 窗口设成 1280×800（Retina 下截出来是 2560×1600，商店会自动缩，安全）
# 2. ⌘⇧4 空格 → 点窗口 → 得到精确 PNG
# 建议三张：弹出面板列表 / 网页上的浮钮 / 视频页识别到清晰度
```

每张图不要写过多文字，商店会因「截图里塞满宣传语」按垃圾信息驳回。

---

## 7. 提交审核

1. 后台 **Add new item** → 上传 `build/Siphon-extension-store.zip`。
   2026-08 起，草稿一上传就会跑自动安装测试，包里坏文件会立刻失败，不必等到审核。
2. **Store listing**：填 §3 的文案与截图。
3. **Privacy practices**：填 §4、§5。
4. **Distribution**：Visibility 选 Public，地区全选，定价 Free。
5. **Test instructions**（有 native messaging 依赖的扩展必填，否则大概率「功能无法确认」被拒）：

```
This extension is a companion to a free open-source macOS app and performs no
downloads by itself.

1. The app is at https://github.com/XINKEJU/Siphon/releases (macOS 13+).
2. Install and launch it; Settings → 集成 → 打开「本地 API」 and 「浏览器扩展」.
3. Install the extension, then click the toolbar icon: the popup shows the
   connection state and the current queue.
4. On a page with a video, a floating button appears in the corner; clicking it
   sends the page to the app.

Without the app installed, the popup still opens and shows "not connected" —
that is the expected offline state, not a broken build.
Screenshots in the listing show every state with the app running.
```

6. **Submit for review**。首次含敏感权限通常在 1–7 个工作日，有摄像头/凭证类权限会更久。

---

## 8. 通过之后

- 商店里点 **Publish** 才对外可见（审核通过 ≠ 已发布）。
- 之后每次更新：改 `manifest.json` 的 `version` → `./scripts/pack-store.sh` → 后台 **Package → Upload new package** → 提交。
  已安装用户由 Chrome 自动升级，不需要他们做任何事。**仍开着的旧标签页要刷新**才会加载新内容脚本。
- 扩展 ID 由清单里的 `key` 固定；应用侧 `macos/Resources/NativeMessagingHost/*.json`
  的 `allowed_origins` 必须与之匹配，换包不改 ID 就不用动应用。

---

## 9. 已知会被问到的三个点

1. **nativeMessaging 但商店里没有桌面端**：用 §7 的测试说明 + 列表里的截图说清「配套 App」，
   并在描述首段就写明它不自己下载。这是这类扩展最常见的拒因。
2. **全域可选权限（`http://*/*`）**：我们声明为 `optional_host_permissions`，
   运行时按站点申请。审核会问「为什么不是 activeTab」——理由就是 §5 最后一行：浮钮要在用户没点图标时也能判断页面有无媒体。
3. **`proxy` 权限**：只读取、不修改（代码是 `chrome.proxy.settings.get`）。
   理由里明确写 "read (never change)"，并在测试说明里指出它用于让下载与页面走同一代理。

---

## 10. Firefox（可选，免费）

Firefox 没有 5 美元费用，用 AMO（addons.mozilla.org）开发者账号直接提交。
清单用 `manifest-firefox.json`（同一个目录，`browser_specific_settings.gecko.id` 已在里面）。
Firefox 用 `manifest.json` 时 `browser_specific_settings` 才不会报错，所以**打 AMO 包时不要再剥这个字段**：

```bash
cd macos/Resources/BrowserExtension && zip -qrX ../../build/Siphon-firefox-{VERSION}.zip . \
  -x "manifest-firefox.json" "*.pem"
```
（AMO 同样要求 `manifest.json` 的名字；提交时把 `manifest-firefox.json` 改名为 `manifest.json` 再打包，
或用 AMO 的「源代码提交」流程。Safari 需要 Apple 开发者账号与完整 Xcode，本项目已明确不做。）
