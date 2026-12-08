# 第三方组件与许可

Siphon 本体以 MIT 分发（见仓库根目录 `LICENSE`）。**但发布的 `.app` 内捆绑了以
GPLv2+ 分发的 `aria2c` 可执行文件，以及若干第三方动态库**，因此分发包整体受这些
许可的约束。本目录内的文本随 `.app` 一起分发（`Contents/Resources/ThirdPartyNotices`），
DMG 中也会在 `.app` 同级提供一份。

## 捆绑的可执行文件

| 组件 | 版本 | 许可 | 在包内的位置 | 源码 |
|---|---|---|---|---|
| aria2（`aria2c`） | 1.37.0 | GPL-2.0-or-later | `Contents/Resources/aria2c` | https://github.com/aria2/aria2/releases/tag/release-1.37.0 |

`aria2c` 由 Siphon 以**独立子进程**方式调用（JSON-RPC over loopback），不与 Siphon
的 Swift 代码链接，二者仅通过进程边界与文本协议交互。Siphon 自身的源代码不因此
受 GPL 约束。若需要 aria2 的完整对应源码，请使用上表的发布页（版本 1.37.0）；
本仓库未对 aria2 做任何源码修改。

许可全文：`aria2-COPYING.txt`。

## 随 `aria2c` 一并重链接的动态库

`scripts/build-app.sh` 会把 Homebrew 提供的下列 dylib 复制进
`Contents/Frameworks/` 并把 `aria2c` 的安装名改为 `@executable_path/../Frameworks/…`，
以便在没有 Homebrew 的机器上运行。

| 动态库 | 组件 | 许可 |
|---|---|---|
| `libcares.2.dylib` | c-ares | MIT |
| `libcrypto.4.dylib`、`libssl.4.dylib` | OpenSSL 3 | Apache-2.0 |
| `libintl.8.dylib` | GNU gettext | LGPL-2.1-or-later |
| `libsqlite3.dylib` | SQLite | Public Domain |
| `libssh2.1.dylib` | libssh2 | BSD-3-Clause |

OpenSSL 的许可全文：`OpenSSL-LICENSE.txt`（由 aria2 的发行包提供）。
其余组件的许可文本可从其官方发布页获取；如发布需要逐一附上，在构建时把文本放入
本目录即可，`build-app.sh` 会整目录复制。

## 打包行为

- `scripts/build-app.sh`：把本目录复制到 `Contents/Resources/ThirdPartyNotices`。
- `scripts/make-dmg.sh`：在 DMG 中 `.app` 同级放置 `Licenses`（本目录的副本），
  让用户在安装前即可读到。
- `scripts/verify.sh` 第 34 步断言这两处都存在，避免回归成"只发二进制、不带许可"。

## 维护约定

新增任何第三方二进制或 dylib 时，必须同时：

1. 在上表登记组件、版本、许可与源码获取方式；
2. 把许可全文放进本目录；
3. 若为 GPL/LGPL 组件，确认调用方式（独立进程 vs 链接）与相应的义务相符。
