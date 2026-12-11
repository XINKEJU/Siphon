#!/usr/bin/env bash
# Fast "does it still compile?" loop: type-checks every production target with
# swiftc, without SwiftPM's manifest and without producing a binary.
#
# Use it while editing (≈40 s on an M-series Mac). For the full gate — unit
# vectors, parsers, real aria2 RPC, protocol matrix — run ./scripts/verify.sh
# instead. Both use the same source list, so a green typecheck here means the
# only thing verify.sh can still catch is behaviour, not compilation.
#
# Usage:
#   ./scripts/typecheck.sh            # all targets
#   ./scripts/typecheck.sh Siphon     # one target: Siphon | SiphonNM | SiphonCLI
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

# overlay 与 SwiftPM 产物同在 macos/.build。
SWIFT_BUILD="$ROOT/macos/.build"

# Some Command Line Tools updates leave two module maps declaring SwiftBridging.
# Shadow the stale copy through a VFS overlay, exactly like verify.sh does, so
# this script and the full build see one toolchain.
SDK_OVERLAY="${SIPHON_SDK_OVERLAY:-$SWIFT_BUILD/vfs-overlay.json}"
if [[ ! -f "$SDK_OVERLAY" ]]; then
    CLT_INCLUDE="$(cd "$(dirname "$(xcrun --find swiftc)")/../include/swift" 2>/dev/null && pwd || true)"
    if [[ -n "$CLT_INCLUDE" && -f "$CLT_INCLUDE/module.modulemap" \
          && -f "$CLT_INCLUDE/bridging.modulemap" ]] \
       && grep -q "module SwiftBridging" "$CLT_INCLUDE/module.modulemap" \
       && grep -q "module SwiftBridging" "$CLT_INCLUDE/bridging.modulemap"; then
        mkdir -p "$SWIFT_BUILD"
        : > "$SWIFT_BUILD/empty.modulemap"
        cat > "$SDK_OVERLAY" <<JSON
{
  "version": 0,
  "roots": [
    { "type": "file", "name": "$CLT_INCLUDE/bridging.modulemap",
      "external-contents": "$SWIFT_BUILD/empty.modulemap" }
  ]
}
JSON
    fi
fi

SWIFTC=(xcrun swiftc)
[[ -f "$SDK_OVERLAY" ]] && SWIFTC+=(-vfsoverlay "$SDK_OVERLAY")

TARGET="${1:-all}"
MODULE_DIR="$(mktemp -d)"
trap 'rm -rf "$MODULE_DIR"' EXIT

echo "==> SiphonBridge"
"${SWIFTC[@]}" -emit-module -module-name SiphonBridge \
    -emit-module-path "$MODULE_DIR/SiphonBridge.swiftmodule" \
    macos/Sources/SiphonBridge/*.swift

if [[ "$TARGET" == "all" || "$TARGET" == "SiphonNM" ]]; then
    echo "==> SiphonNM"
    "${SWIFTC[@]}" -typecheck -module-name SiphonNM -I "$MODULE_DIR" \
        macos/Sources/SiphonNM/*.swift
fi

if [[ "$TARGET" == "all" || "$TARGET" == "SiphonCLI" ]]; then
    echo "==> SiphonCLI"
    "${SWIFTC[@]}" -typecheck -parse-as-library -module-name SiphonCLI \
        macos/Sources/SiphonCLI/*.swift
fi

if [[ "$TARGET" == "all" || "$TARGET" == "Siphon" ]]; then
    echo "==> Siphon (app target)"
    APP_SOURCES=()
    while IFS= read -r src; do APP_SOURCES+=("$src"); done \
        < <(find macos/Sources/Siphon macos/Sources/SiphonBridge -name '*.swift' | sort)
    "${SWIFTC[@]}" -typecheck -parse-as-library -module-name Siphon \
        -I "$MODULE_DIR" \
        -framework AppKit -framework SwiftUI -framework Network \
        -framework SystemConfiguration -framework JavaScriptCore \
        -framework Security -framework AVFoundation \
        -framework UniformTypeIdentifiers -framework CryptoKit \
        "${APP_SOURCES[@]}"
fi

echo "PASS  type-check ($TARGET)"
