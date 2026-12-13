#!/usr/bin/env bash
# Rust 版 macOS 打包：产出独立的「Siphon Rust.app」，可与 Swift 版并存。
#
# 与 scripts/build-app.sh（Swift 版）的关键差异：Rust 版自带全部引擎，
# **不捆绑 aria2c / dylib / SwiftBridge**，也不需要 relink Homebrew 依赖 ——
# 二进制只链系统框架（AppKit / OpenGL / CoreText 等）。因此这里没有 Frameworks 目录。
#
# 命名隔离：Swift 版是 `Siphon.app` + `com.xinkeju.siphon.macos`；这里是
# `Siphon Rust.app` + `com.xinkeju.siphon.rust`，数据目录也不同
# （`~/Library/Application Support/SiphonRust`），同机共存不互相读写令牌/任务。
#
# 用法：
#   ./scripts/package-macos.sh              # 产出 rust/dist/Siphon Rust.app
#   ./scripts/package-macos.sh --dmg        # 另出 dmg
#   ./scripts/package-macos.sh --zip        # 另出 GitHub Release 用的 zip
#   ./scripts/package-macos.sh --install    # 装到 /Applications
#   ./scripts/package-macos.sh --dmg --install
#
# 默认 adhoc 签名：本机可运行；分发需 Developer ID + notarize（见 scripts/notarize.sh）。
#
# 自更新相关：打包时把 keys/update-public-key.txt 烘进二进制（build.rs 读取），
# 同时写进 Info.plist 供外部工具检查。--zip 产出的包可直接作为 GitHub Release
# 资产，自更新按资产摘要校验。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"   # rust/
REPO="$(cd "$ROOT/.." && pwd)"                             # 仓库根
APP_NAME="Siphon Rust"
BUNDLE_ID="com.xinkeju.siphon.rust"
EXEC_NAME="Siphon"
VERSION="$(sed -n '/\[workspace.package\]/,/^\[/p' "$ROOT/Cargo.toml" \
    | grep -m1 '^version' | sed 's/.*"\(.*\)".*/\1/')"
BUILD_VERSION="$(echo "$VERSION" | awk -F. '{printf "%d%02d%02d", $1, $2, $3}')"
MIN_MACOS="13.0"
DIST="$ROOT/dist"
APP="$DIST/$APP_NAME.app"
CONTENTS="$APP/Contents"
# 图标用 Rust 版自己的 `rust/assets/AppIcon.icns`，**不要**用
# `macos/Resources/AppIcon.icns`：后者是满铺方形（四角不透明、无留白），
# macOS 不会替应用图标自动加圆角，放进 Dock 会比邻居大一圈且四角是尖的。
# `rust/assets/` 里的图标由 `scripts/make-icon.swift` 按 HIG 网格裁成圆角矩形。
ICON="$ROOT/assets/AppIcon.icns"

# 更新源：仓库可在打包时覆盖（fork 后不必改代码）。
UPDATE_REPO="${SIPHON_UPDATE_REPO:-XINKEJU/Siphon}"
UPDATE_FEED="${SIPHON_UPDATE_FEED:-}"
KEYS_FILE="$ROOT/keys/update-public-key.txt"
PUBKEY=""
if [[ -f "$KEYS_FILE" ]]; then
    PUBKEY="$(tr -d '\n' < "$KEYS_FILE" | xargs)"
fi

WANT_DMG=0
WANT_ZIP=0
WANT_INSTALL=0
for arg in "$@"; do
    case "$arg" in
        --dmg) WANT_DMG=1 ;;
        --zip) WANT_ZIP=1 ;;
        --install) WANT_INSTALL=1 ;;
        -h|--help) sed -n '1,25p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "未知参数：$arg" >&2; exit 2 ;;
    esac
done

echo "==> 构建 release（siphon / siphon-cli / siphon-nm）"
if [[ -n "$PUBKEY" ]]; then
    # 环境变量优先于 keys 文件：让「这次构建用哪把公钥」可在命令行显式指定。
    export SIPHON_UPDATE_PUBLIC_KEY="$PUBKEY"
    echo "    内置更新公钥：${PUBKEY:0:8}…"
else
    echo "!! 警告：缺少 keys/update-public-key.txt，自定义更新源只能检查、不能自动安装"
    echo "         运行 scripts/update-keygen.sh 生成一对发布密钥"
fi
cargo build --release -p siphon-ui -p siphon-cli -p siphon-nm --bins \
    --manifest-path "$ROOT/Cargo.toml"
BIN_DIR="$ROOT/target/release"
for bin in siphon siphon-cli siphon-nm; do
    [[ -x "$BIN_DIR/$bin" ]] || { echo "!! 缺少产物 $BIN_DIR/$bin" >&2; exit 1; }
done

echo "==> 组装 $APP"
rm -rf "$APP"
mkdir -p "$CONTENTS/MacOS" "$CONTENTS/Resources"
install -m 755 "$BIN_DIR/siphon" "$CONTENTS/MacOS/$EXEC_NAME"
install -m 755 "$BIN_DIR/siphon-cli" "$CONTENTS/MacOS/siphon-cli"
install -m 755 "$BIN_DIR/siphon-nm" "$CONTENTS/MacOS/siphon-nm"

[[ -f "$ICON" ]] || { echo "!! 缺少图标 $ICON" >&2; exit 1; }
install -m 644 "$ICON" "$CONTENTS/Resources/AppIcon.icns"

# URL scheme 默认**不注册**：`siphon://`、`magnet://` 等若与 Swift 版同时注册，
# 系统会在两个 app 之间随机路由。需要 Rust 版接管时显式开开关。
SCHEMES_BLOCK=""
if [[ "${SIPHON_RUST_SCHEMES:-0}" == "1" ]]; then
    SCHEMES_BLOCK="    <key>CFBundleURLTypes</key>
    <array>
        <dict>
            <key>CFBundleURLName</key>
            <string>Siphon Rust Control Links</string>
            <key>CFBundleURLSchemes</key>
            <array>
                <string>siphonrust</string>
            </array>
        </dict>
    </array>
"
    echo "==> 已注册 siphonrust:// 控制链接（不占用 Swift 版的 siphon://）"
fi

# 自更新相关键：仓库名给「检查更新」用；公钥让外部工具能核对构建身份；
# 默认 feed 是可选的自定义源（留空则用 GitHub Releases）。
UPDATE_PLIST_BLOCK=""
if [[ -n "$UPDATE_REPO" ]]; then
    UPDATE_PLIST_BLOCK="    <key>SiphonUpdateRepo</key>
    <string>${UPDATE_REPO}</string>
"
fi
if [[ -n "$PUBKEY" ]]; then
    UPDATE_PLIST_BLOCK="${UPDATE_PLIST_BLOCK}    <key>SiphonUpdatePublicKey</key>
    <string>${PUBKEY}</string>
"
fi
if [[ -n "$UPDATE_FEED" ]]; then
    UPDATE_PLIST_BLOCK="${UPDATE_PLIST_BLOCK}    <key>SiphonDefaultUpdateFeed</key>
    <string>${UPDATE_FEED}</string>
"
fi

cat > "$CONTENTS/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>zh_CN</string>
    <key>CFBundleExecutable</key>
    <string>${EXEC_NAME}</string>
    <key>CFBundleIdentifier</key>
    <string>${BUNDLE_ID}</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>${APP_NAME}</string>
    <key>CFBundleDisplayName</key>
    <string>${APP_NAME}</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>${VERSION}</string>
    <key>CFBundleVersion</key>
    <string>${BUILD_VERSION}</string>
    <key>LSMinimumSystemVersion</key>
    <string>${MIN_MACOS}</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSLocalNetworkUsageDescription</key>
    <string>Siphon Rust 使用本地网络进行 BT/UPnP 连接与局域网传输。</string>
    <key>NSSupportsAutomaticTermination</key>
    <false/>
    <key>NSSupportsSuddenTermination</key>
    <false/>
    <key>LSUIElement</key>
    <false/>
${SCHEMES_BLOCK}${UPDATE_PLIST_BLOCK}    <key>NSHumanReadableCopyright</key>
    <string>© 2026 XINKEJU · MIT License · Rust 版（与 Swift 版并存）</string>
</dict>
</plist>
PLIST

plutil -lint "$CONTENTS/Info.plist" >/dev/null
echo "==> Info.plist 校验通过（${BUNDLE_ID} ${VERSION}）"

# 签名顺序：先内部可执行，再 bundle。adhoc 下 `--deep` 不足以覆盖附加可执行，
# 必须逐个签，否则内核会在启动时 SIGKILL（137）。
echo "==> 签名（adhoc）"
SIGN_IDENTITY="${SIPHON_SIGN_IDENTITY:--}"
for img in "$CONTENTS/MacOS/siphon-cli" "$CONTENTS/MacOS/siphon-nm" "$CONTENTS/MacOS/$EXEC_NAME"; do
    codesign --force --sign "$SIGN_IDENTITY" "$img" >/dev/null
done
codesign --force --sign "$SIGN_IDENTITY" "$APP" >/dev/null
codesign --verify --deep --strict --verbose=2 "$APP" 2>&1 | tail -1

echo "==> 完成：${APP}（$(du -sh "$APP" | awk '{print $1}')）"

if [[ "$WANT_DMG" == "1" ]]; then
    DMG="$DIST/$APP_NAME-$VERSION.dmg"
    STAGE="$(mktemp -d /tmp/siphon-rust-dmg.XXXXXX)"
    trap 'rm -rf "$STAGE"' EXIT
    # ditto 保留签名与扩展属性；cp -R 会丢签名相关元数据。
    ditto "$APP" "$STAGE/$APP_NAME.app"
    ln -s /Applications "$STAGE/Applications"
    echo "==> 生成 $DMG"
    rm -f "$DMG"
    hdiutil create -volname "$APP_NAME" -srcfolder "$STAGE" \
        -ov -format UDZO -o "$DMG" >/dev/null
    echo "==> 完成：${DMG}（$(du -h "$DMG" | awk '{print $1}')）"
fi

if [[ "$WANT_ZIP" == "1" ]]; then
    ZIP="$DIST/$APP_NAME-$VERSION.zip"
    echo "==> 生成 ${ZIP}（GitHub Release 资产 / 自更新包）"
    rm -f "$ZIP"
    # --keepParent：zip 内保留 `Siphon Rust.app` 目录本身，解包后才找得到 .app。
    ditto -c -k --keepParent "$APP" "$ZIP"
    echo "==> 完成：${ZIP}（$(du -h "$ZIP" | awk '{print $1}')）"
    echo "    发布后可用 scripts/update-feed.sh 生成带签名的 latest.json"
fi

if [[ "$WANT_INSTALL" == "1" ]]; then
    TARGET="/Applications/$APP_NAME.app"
    echo "==> 安装到 $TARGET"
    # 旧版本先挪走而非直接删：复制失败时可回滚，也不会误伤别的 app。
    OLD=""
    if [[ -d "$TARGET" ]]; then
        OLD="$(mktemp -d /tmp/siphon-rust-old.XXXXXX)"
        mv "$TARGET" "$OLD/$APP_NAME.app"
    fi
    if ditto "$APP" "$TARGET"; then
        [[ -n "$OLD" ]] && rm -rf "$OLD"
        echo "==> 已安装：$TARGET"
    else
        echo "!! 安装失败，正在回滚" >&2
        rm -rf "$TARGET"
        [[ -n "$OLD" ]] && mv "$OLD/$APP_NAME.app" "$TARGET"
        exit 1
    fi
    echo "    启动：open \"$TARGET\""
    echo "    回环端口 18801 / MCP 18802（Swift 版是 17801），数据目录独立，可同机共存。"
    echo "    浏览器桥沿用主机名 com.xinkeju.siphon：两版同时装时扩展只连后注册者。"
fi
