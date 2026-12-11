#!/usr/bin/env bash
# Build a real, codesigned-by-adhoc macOS .app bundle. HTTP/HTTPS/FTP, HLS, DASH,
# eD2K and the vendor-link front-ends are handled by the native Swift engines.
# aria2c is REQUIRED and bundled (with its Homebrew dylibs relinked) because it powers
# BitTorrent / Magnet / Metalink / SFTP — a build without it would silently ship a
# downloader missing four protocols. ffmpeg is not required (DASH flattening is native
# AVFoundation). The build FAILS if aria2c cannot be found.
# Usage:
#   ./scripts/build-app.sh                 # release .app in ./build/
#   ARIA2C=/path/to/aria2c ./scripts/build-app.sh
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

# SwiftPM 清单在 macos/Package.swift：产物落在 macos/.build，脚本自建的
# module / overlay 也统一放进去，保持根目录只有 build/ 一个产物目录。
SWIFT_PKG="$ROOT/macos"
SWIFT_BUILD="$SWIFT_PKG/.build"

APP="$ROOT/build/Siphon.app"
CONTENTS="$APP/Contents"

echo "==> Building release binary"
BIN_DIR="$SWIFT_BUILD/release"
BIN="$BIN_DIR/Siphon"
BUILD_MODE=swiftpm
if ! swift build -c release --package-path "$SWIFT_PKG" >"$ROOT/build-swift.log" 2>&1; then
    # Some Command Line Tools point releases ship a PackageDescription dylib
    # built by an older compiler than the installed swiftc. SwiftPM then cannot
    # link even a trivial manifest. Compile the same sources directly with
    # swiftc so a healthy SDK can still produce a shippable bundle.
    echo "!!  swift build failed (see build-swift.log); using swiftc fallback" >&2
    sed -n '1,8p' "$ROOT/build-swift.log" >&2
    BUILD_MODE=swiftc
    mkdir -p "$BIN_DIR" "$SWIFT_BUILD/local-module"
    SDK_OVERLAY="${SIPHON_SDK_OVERLAY:-}"
    SDK_PATH="${SIPHON_SDK_PATH:-}"
    # An interrupted Command Line Tools update can leave two module maps that
    # both declare `SwiftBridging` (usr/include/swift/module.modulemap and
    # bridging.modulemap). swiftc then refuses to compile anything with
    # "redefinition of module 'SwiftBridging'". Shadow the stale copy through a
    # VFS overlay instead of touching the system installation.
    if [[ -z "$SDK_OVERLAY" ]]; then
        CLT_INCLUDE="$(cd "$(dirname "$(xcrun --find swiftc)")/../include/swift" 2>/dev/null && pwd || true)"
        if [[ -n "$CLT_INCLUDE" \
              && -f "$CLT_INCLUDE/module.modulemap" \
              && -f "$CLT_INCLUDE/bridging.modulemap" ]] \
           && grep -q "module SwiftBridging" "$CLT_INCLUDE/module.modulemap" \
           && grep -q "module SwiftBridging" "$CLT_INCLUDE/bridging.modulemap"; then
            mkdir -p "$SWIFT_BUILD"
            : > "$SWIFT_BUILD/empty.modulemap"
            cat > "$SWIFT_BUILD/vfs-overlay.json" <<JSON
{
  "version": 0,
  "roots": [
    {
      "type": "file",
      "name": "$CLT_INCLUDE/bridging.modulemap",
      "external-contents": "$SWIFT_BUILD/empty.modulemap"
    }
  ]
}
JSON
            SDK_OVERLAY="$SWIFT_BUILD/vfs-overlay.json"
            echo "!!  duplicate SwiftBridging module maps; using VFS overlay" >&2
        fi
    fi
    EXTRA=()
    if [[ -n "$SDK_OVERLAY" ]]; then EXTRA+=(-vfsoverlay "$SDK_OVERLAY"); fi
    if [[ -n "$SDK_PATH" ]]; then EXTRA+=(-sdk "$SDK_PATH"); fi

    MODULE_DIR="$SWIFT_BUILD/local-module"
    # Pin the deployment target: some toolchains default to the SDK's newest
    # version, which makes the bundle refuse to launch on older macOS.
    TARGET="$(uname -m)-apple-macosx14.0"
    swiftc -O ${EXTRA[@]+"${EXTRA[@]}"} -target "$TARGET" -parse-as-library \
      -emit-library -emit-module -module-name SiphonBridge \
      -emit-module-path "$MODULE_DIR/SiphonBridge.swiftmodule" \
      -o "$MODULE_DIR/libSiphonBridge.dylib" macos/Sources/SiphonBridge/*.swift

    APP_SOURCES=()
    while IFS= read -r src; do APP_SOURCES+=("$src"); done < <(find macos/Sources/Siphon macos/Sources/SiphonBridge -name '*.swift' | sort)
    swiftc -O ${EXTRA[@]+"${EXTRA[@]}"} -target "$TARGET" -parse-as-library \
      -framework AppKit -framework SwiftUI -framework Network \
      -framework SystemConfiguration -framework JavaScriptCore \
      -framework Security -framework AVFoundation \
      -framework UniformTypeIdentifiers -framework CryptoKit \
      -lsqlite3 \
      -o "$BIN" "${APP_SOURCES[@]}"

    swiftc -O ${EXTRA[@]+"${EXTRA[@]}"} -target "$TARGET" -I "$MODULE_DIR" \
      -L "$MODULE_DIR" -lSiphonBridge -o "$BIN_DIR/SiphonNM" macos/Sources/SiphonNM/*.swift

    # Terminal client for the loopback Automation API.
    swiftc -O ${EXTRA[@]+"${EXTRA[@]}"} -target "$TARGET" -parse-as-library \
      -o "$BIN_DIR/SiphonCLI" macos/Sources/SiphonCLI/*.swift
    # NM lives in macos/Resources/, so resolve the bridge dylib relative to it.
    install_name_tool -change "$MODULE_DIR/libSiphonBridge.dylib" \
      "@executable_path/../Frameworks/libSiphonBridge.dylib" \
      "$BIN_DIR/SiphonNM" 2>/dev/null || true
fi
echo "==> Binary build mode: $BUILD_MODE"

echo "==> Assembling $APP"
rm -rf "$APP"
mkdir -p "$CONTENTS/MacOS" "$CONTENTS/Resources"
cp "$BIN" "$CONTENTS/MacOS/Siphon"
# Terminal client ships alongside the app binary.
if [[ -f "$BIN_DIR/SiphonCLI" ]]; then
    cp "$BIN_DIR/SiphonCLI" "$CONTENTS/MacOS/SiphonCLI"
fi
cp "$ROOT/macos/Resources/Info.plist" "$CONTENTS/Info.plist"
# Self-update trust: the Ed25519 release public key (base64, 32 raw bytes) is
# shipped in macos/Resources/Info.plist. SIPHON_UPDATE_PUBLIC_KEY overrides it when
# rotating the key. The private key stays offline and signs
# "version\nsha256\nurl" with scripts/update-sign.swift; without a valid
# signature the updater refuses the package.
if [[ -n "${SIPHON_UPDATE_PUBLIC_KEY:-}" ]]; then
    /usr/libexec/PlistBuddy -c "Set :SiphonUpdatePublicKey $SIPHON_UPDATE_PUBLIC_KEY" \
        "$CONTENTS/Info.plist"
    echo "==> Embedded update signing public key (override)"
fi
# Default update feed. Empty by default: the updater stays inert until a feed is
# baked in here or configured by the user. SIPHON_UPDATE_FEED overrides it, and
# an empty value strips the key so a build can opt out explicitly. The feed must
# be the signed JSON produced by scripts/make-update-feed.sh — UpdateChecker
# refuses an unsigned feed when a public key is embedded.
if [[ -n "${SIPHON_UPDATE_FEED:-}" ]]; then
    /usr/libexec/PlistBuddy -c "Set :SiphonDefaultUpdateFeed $SIPHON_UPDATE_FEED" \
        "$CONTENTS/Info.plist"
    echo "==> Embedded default update feed: $SIPHON_UPDATE_FEED"
elif /usr/libexec/PlistBuddy -c "Print :SiphonDefaultUpdateFeed" \
        "$CONTENTS/Info.plist" >/dev/null 2>&1; then
    /usr/libexec/PlistBuddy -c "Delete :SiphonDefaultUpdateFeed" "$CONTENTS/Info.plist"
    echo "==> No default update feed (updater stays inert)"
fi
# 87-language catalog: TSV files are loaded at runtime by MDMI18n.
if [[ -d "$ROOT/macos/Resources/i18n" ]]; then
    cp -R "$ROOT/macos/Resources/i18n" "$CONTENTS/macos/Resources/i18n"
fi

# Third-party licences must travel with the bundle: aria2c is GPLv2+ and is
# shipped as a real executable here, so "we only call it as a subprocess" is not
# enough — the recipient needs the licence text and a source pointer too.
if [[ -d "$ROOT/macos/Resources/ThirdPartyNotices" ]]; then
    rm -rf "$CONTENTS/macos/Resources/ThirdPartyNotices"
    cp -R "$ROOT/macos/Resources/ThirdPartyNotices" "$CONTENTS/macos/Resources/ThirdPartyNotices"
fi

# Lift LC_BUILD_VERSION.sdk to the SDK actually used for this build. Package.swift
# pins 26.0 so plain `swift run` also gets the modern chrome; here we use the real
# SDK (e.g. 27.2) so the shipped bundle adopts the newest window metrics. macOS
# 26+ falls back to the opaque pre-Tahoe title bar when this field says 14.0.
APP_BIN="$CONTENTS/MacOS/Siphon"
SDK_VERSION="$(xcrun --show-sdk-version)"
# Always honour the declared minimum from Info.plist. Reading minos back from the
# binary is circular and would preserve a too-new value from a bad toolchain
# default, which makes the app refuse to launch on older macOS.
MIN_VERSION="$(plutil -extract LSMinimumSystemVersion raw "$ROOT/macos/Resources/Info.plist" 2>/dev/null || echo 14.0)"
LD_VERSION="$(vtool -show-build "$APP_BIN" | awk '/version/{print $2; exit}')"
VTOOL_TMP="$(mktemp)"
if vtool -set-build-version macos "${MIN_VERSION:-14.0}" "$SDK_VERSION" \
        -tool ld "${LD_VERSION:-1}" -replace -output "$VTOOL_TMP" "$APP_BIN" >/dev/null 2>&1; then
    cp "$VTOOL_TMP" "$APP_BIN"
    chmod +x "$APP_BIN"
    echo "==> Linked SDK $SDK_VERSION (modern window chrome enabled)"
else
    echo "!!  vtool could not update LC_BUILD_VERSION; window chrome may fall back" >&2
fi
rm -f "$VTOOL_TMP"

# App icon. Generate from the vector source if this is a fresh clone.
if [[ ! -f "$ROOT/macos/Resources/AppIcon.icns" ]]; then
    echo "==> Generating app icon from vector source"
    "$ROOT/scripts/make-icon.sh"
fi
cp "$ROOT/macos/Resources/AppIcon.icns" "$CONTENTS/macos/Resources/AppIcon.icns"

# Locate aria2c: explicit env var, Homebrew (Apple Silicon / Intel), or PATH.
ARIA2C="${ARIA2C:-}"
if [[ -z "$ARIA2C" ]]; then
    for c in /opt/homebrew/bin/aria2c /usr/local/bin/aria2c; do
        [[ -x "$c" ]] && ARIA2C="$c" && break
    done
fi
if [[ -z "$ARIA2C" ]] && command -v aria2c >/dev/null 2>&1; then
    ARIA2C="$(command -v aria2c)"
fi

# Fail loudly rather than shipping an app that claims P2P support but cannot
# deliver it. Install with `brew install aria2` or pass ARIA2C=/path/to/aria2c.
if [[ -z "$ARIA2C" || ! -x "$ARIA2C" ]]; then
    echo "ERROR: aria2c is required — BT / Magnet / Metalink / SFTP depend on it." >&2
    echo "       Install it with 'brew install aria2', then re-run, or pass" >&2
    echo "       ARIA2C=/path/to/aria2c ./scripts/build-app.sh" >&2
    exit 1
fi

FRAMEWORKS="$CONTENTS/Frameworks"
mkdir -p "$FRAMEWORKS"
if [[ "$BUILD_MODE" == "swiftc" ]]; then
    cp "$SWIFT_BUILD/local-module/libSiphonBridge.dylib" "$FRAMEWORKS/libSiphonBridge.dylib"
    chmod u+w "$FRAMEWORKS/libSiphonBridge.dylib"
    install_name_tool -id "@executable_path/../Frameworks/libSiphonBridge.dylib" \
      "$FRAMEWORKS/libSiphonBridge.dylib" 2>/dev/null || true
    echo "==> Bundled swiftc-fallback SiphonBridge dylib"
fi
SEEN_DIR="$(mktemp -d)"
trap 'rm -rf "$SEEN_DIR"' EXIT
RELINK_COUNT=0

# A Homebrew aria2c links against /opt/homebrew/opt/*/lib/*.dylib. Copy those
# into the bundle and rewrite load commands to @executable_path so the app runs
# on machines without Homebrew. Handle transitive deps (e.g. libssl -> libcrypto).
# Uses marker files instead of associative arrays: /bin/bash on macOS is 3.2.
relink() {
    local target="$1"
    local key
    key="$(printf '%s' "$target" | shasum | awk '{print $1}')"
    [[ -f "$SEEN_DIR/$key" ]] && return
    : > "$SEEN_DIR/$key"
    RELINK_COUNT=$((RELINK_COUNT + 1))
    chmod u+w "$target" 2>/dev/null || true
    while read -r lib; do
        case "$lib" in
            /opt/homebrew/*|/usr/local/*)
                local name dest
                name="$(basename "$lib")"
                dest="$FRAMEWORKS/$name"
                if [[ ! -f "$dest" ]]; then
                    cp -L "$lib" "$dest" 2>/dev/null || continue
                    chmod u+w "$dest"
                    install_name_tool -id "@executable_path/../Frameworks/$name" "$dest" 2>/dev/null || true
                fi
                install_name_tool -change "$lib" \
                    "@executable_path/../Frameworks/$name" "$target" 2>/dev/null || true
                relink "$dest"
                ;;
        esac
    done < <(otool -L "$target" 2>/dev/null | awk 'NR>1 {print $1}')
}

cp "$ARIA2C" "$CONTENTS/macos/Resources/aria2c"
chmod +x "$CONTENTS/macos/Resources/aria2c"
relink "$CONTENTS/macos/Resources/aria2c"
echo "==> Bundled aria2c from $ARIA2C ($RELINK_COUNT image(s) relinked)"

# Native Messaging gateway + unpacked browser extension. Chrome spawns the
# gateway from the path written by Settings → 集成 → 安装原生网关.
cp "$SWIFT_BUILD/release/SiphonNM" "$CONTENTS/macos/Resources/SiphonNM"
chmod +x "$CONTENTS/macos/Resources/SiphonNM"
SIPHON_NM_RELINK_BEFORE="$RELINK_COUNT"
relink "$CONTENTS/macos/Resources/SiphonNM"
echo "==> Bundled SiphonNM gateway (relinked $((RELINK_COUNT - SIPHON_NM_RELINK_BEFORE)) image(s))"
rm -rf "$CONTENTS/macos/Resources/BrowserExtension"
cp -R "$ROOT/macos/Resources/BrowserExtension" "$CONTENTS/macos/Resources/BrowserExtension"
# One-click install: Chrome/Edge/Brave read a signed CRX from an external
# extension entry. Repack it when Chrome is available (same key as the
# manifest's "key"), otherwise ship the last packed copy.
CHROME_BIN="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
EXT_KEY="$ROOT/tools/extension/siphon-extension.pem"
if [[ -x "$CHROME_BIN" && -f "$EXT_KEY" ]]; then
    rm -f "$ROOT/macos/Resources/BrowserExtension.crx"
    "$CHROME_BIN" --pack-extension="$ROOT/macos/Resources/BrowserExtension" \
        --pack-extension-key="$EXT_KEY" --no-message-box >/dev/null 2>&1 || true
fi
if [[ -f "$ROOT/macos/Resources/BrowserExtension.crx" ]]; then
    cp "$ROOT/macos/Resources/BrowserExtension.crx" "$CONTENTS/macos/Resources/SiphonExtension.crx"
    echo "==> Bundled browser extension (v2, signed CRX for one-click install)"
else
    echo "!!  BrowserExtension.crx missing; one-click install will be unavailable" >&2
    echo "==> Bundled browser extension (v2)"
fi
echo "    Frameworks: $(ls -1 "$FRAMEWORKS" | tr '\n' ' ')"

# Re-sign every nested Mach-O explicitly. `--deep` alone does NOT reliably
# re-sign helper executables in macos/Resources/ or dylibs in Frameworks/, and an
# install_name_tool-modified binary with a stale signature is SIGKILLed (137)
# by the kernel at launch.
# --- Code signing ----------------------------------------------------------
# Local builds stay adhoc (no Developer ID required). For distribution:
#   SIPHON_SIGN_IDENTITY="Developer ID Application: Name (TEAMID)" \
#   SIPHON_SANDBOX=1 ./scripts/build-app.sh
#   ./scripts/make-dmg.sh
#   NOTARY_PROFILE=AC_PASSWORD ./scripts/notarize.sh
# Hardened Runtime and entitlements are only applied to non-adhoc builds, so
# the default path keeps the existing helper/dylib behaviour intact.
SIGN_IDENTITY="${SIPHON_SIGN_IDENTITY:--}"
ENABLE_SANDBOX="${SIPHON_SANDBOX:-0}"
SIGN_OPTS=()
APP_ENTITLEMENTS=()
HELPER_ENTITLEMENTS=()
if [[ "$SIGN_IDENTITY" != "-" ]]; then
    SIGN_OPTS=(--options runtime --timestamp)
    if [[ "$ENABLE_SANDBOX" == "1" ]]; then
        APP_ENTITLEMENTS=(--entitlements "$ROOT/macos/Resources/Siphon.entitlements")
        HELPER_ENTITLEMENTS=(--entitlements "$ROOT/macos/Resources/SiphonHelper.entitlements")
    fi
fi

echo "==> Signing nested binaries (identity: $SIGN_IDENTITY)"
for img in "$CONTENTS/macos/Resources/aria2c" \
           "$CONTENTS/macos/Resources/SiphonNM" \
           "$FRAMEWORKS"/*.dylib; do
    [[ -f "$img" ]] || continue
    # macOS ships bash 3.2: with `set -u`, expanding an empty array via
    # "${ARR[@]}" raises "unbound variable". The +"..." form expands to zero
    # arguments instead. Keep this pattern for every optional flag array.
    if ! codesign --force --sign "$SIGN_IDENTITY" \
            ${SIGN_OPTS[@]+"${SIGN_OPTS[@]}"} \
            ${HELPER_ENTITLEMENTS[@]+"${HELPER_ENTITLEMENTS[@]}"} \
            "$img" >/dev/null 2>&1; then
        echo "!!  codesign failed for $img" >&2
        exit 1
    fi
done
if ! codesign --force --sign "$SIGN_IDENTITY" \
        ${SIGN_OPTS[@]+"${SIGN_OPTS[@]}"} \
        ${APP_ENTITLEMENTS[@]+"${APP_ENTITLEMENTS[@]}"} \
        "$APP" >/dev/null 2>&1; then
    echo "!!  codesign failed for $APP" >&2
    exit 1
fi

if codesign --verify --deep --strict --verbose=1 "$APP" >/dev/null 2>&1; then
    echo "==> Signature verified"
else
    echo "!!  Signature verification failed" >&2
    exit 1
fi

if [[ "$SIGN_IDENTITY" == "-" ]]; then
    echo "!!  adhoc signature: this build runs locally but Gatekeeper will reject"
    echo "    it after download/quarantine. Use a Developer ID + notarization to ship."
else
    echo "==> Hardened Runtime: $( [[ ${#SIGN_OPTS[@]} -gt 0 ]] && echo enabled || echo disabled )"
    echo "==> Sandbox entitlements: $( [[ ${#APP_ENTITLEMENTS[@]} -gt 0 ]] && echo enabled || echo disabled )"
    if ! spctl -a -vvv -t execute "$APP" 2>&1 | tail -3; then
        echo "!!  Gatekeeper not yet satisfied (expected before notarization)"
    fi
fi

echo "==> Done: $APP"
echo "    open \"$APP\""
