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
#   ./scripts/package-macos.sh --install    # 装到 /Applications
#   ./scripts/package-macos.sh --dmg --install
#
# 默认 adhoc 签名：本机可运行；分发需 Developer ID + notarize（见 scripts/notarize.sh）。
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
ICON="$REPO/macos/Resources/AppIcon.icns"

WANT_DMG=0
WANT_INSTALL=0
for arg in "$@"; do
    case "$arg" in
        --dmg) WANT_DMG=1 ;;
        --install) WANT_INSTALL=1 ;;
        -h|--help) sed -n '1,25p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "未知参数：$arg" >&2; exit 2 ;;
    esac
done

echo "==> 构建 release（siphon / siphon-cli / siphon-nm）"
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
${SCHEMES_BLOCK}    <key>NSHumanReadableCopyright</key>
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
