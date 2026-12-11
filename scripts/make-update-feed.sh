#!/usr/bin/env bash
# Build the signed update feed consumed by UpdateChecker.
#
#   ./scripts/make-update-feed.sh <version> <package> [url] [notes]
#
# Examples:
#   ./scripts/make-update-feed.sh 0.5.2 build/Siphon-0.5.2.dmg
#   ./scripts/make-update-feed.sh 0.5.2 build/Siphon-0.5.2.dmg \
#       https://github.com/XINKEJU/Siphon/releases/download/v0.5.2/Siphon-0.5.2.dmg
#
# The updater is not a plain "download latest.json" flow. UpdateChecker refuses
# a feed unless all of the following hold, so this script produces every field:
#
#   * `sha256`    — mandatory, exactly 64 hex chars (isValidSHA256).
#   * `signature` — mandatory whenever Info.plist embeds SiphonUpdatePublicKey.
#                   It is an Ed25519 signature over the exact payload
#                   "<version>\n<sha256>\n<url>", verified against the public key
#                   baked into the running app. A feed that rewrites both the
#                   hash and the package still cannot authorise an install.
#   * `url`       — must be HTTPS, no credentials, no loopback/private host
#                   (trustedURL). Only port 443 is accepted.
#
# The Ed25519 private key stays offline. Point SIPHON_UPDATE_KEY at it (default
# ~/.siphon-update-key); it is never written to the repo or the app bundle.
#
# Output: JSON on stdout, or to $OUT when set. Upload it as a Release asset and
# point the app at it (SIPHON_UPDATE_FEED at build time, or Settings → 关于).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
KEY="${SIPHON_UPDATE_KEY:-$HOME/.siphon-update-key}"
SIGNER="$ROOT/scripts/update-sign.swift"

usage() {
    cat >&2 <<'EOF'
usage: make-update-feed.sh <version> <package> [url] [notes]

  version   marketing version, e.g. 0.5.2 (must match CFBundleShortVersionString)
  package   path to the .dmg / .zip the feed points at
  url       public HTTPS download URL; defaults to the GitHub Releases asset
  notes     release notes (optional)

env:
  SIPHON_UPDATE_KEY    Ed25519 private key file (default ~/.siphon-update-key)
  SIPHON_UPDATE_REPO   owner/name for the default URL (default XINKEJU/Siphon)
  OUT                  write JSON here instead of stdout
EOF
    exit 1
}

[[ $# -ge 2 ]] || usage

VERSION="$1"
PACKAGE="$2"
URL="${3:-}"
NOTES="${4:-}"
REPO="${SIPHON_UPDATE_REPO:-XINKEJU/Siphon}"

# Version must match the bundle's marketing version or the app will report
# "already up to date" and never offer the update.
if [[ ! "$VERSION" =~ ^[0-9]+(\.[0-9]+)*$ ]]; then
    echo "error: version must be dotted numeric (got '$VERSION')" >&2
    exit 1
fi
[[ -f "$PACKAGE" ]] || { echo "error: package not found: $PACKAGE" >&2; exit 1; }

if [[ -z "$URL" ]]; then
    URL="https://github.com/$REPO/releases/download/v$VERSION/$(basename "$PACKAGE")"
fi

# Mirror UpdateChecker.trustedURL's policy here so a bad URL fails at release
# time instead of being rejected on every user's machine.
if [[ ! "$URL" =~ ^https://[^/@[:space:]]+(:443)?(/|$) ]]; then
    echo "error: url must be HTTPS without credentials or a non-443 port" >&2
    echo "       got: $URL" >&2
    exit 1
fi
case "$URL" in
    *://localhost/*|*://127.*/*|*://192.168.*/*|*://10.*/*|*://172.1[6-9].*/*|*://172.2[0-9].*/*|*://172.3[01].*/*|*://169.254.*/*)
        echo "error: url must not target loopback or a private network" >&2
        exit 1 ;;
esac

[[ -f "$KEY" ]] || {
    echo "error: update private key not found at $KEY" >&2
    echo "       generate one with: swift scripts/update-sign.swift generate $KEY" >&2
    echo "       then embed the printed public key as SiphonUpdatePublicKey." >&2
    exit 1
}
[[ -f "$SIGNER" ]] || { echo "error: signer missing: $SIGNER" >&2; exit 1; }

# Some Command Line Tools updates leave two module maps declaring SwiftBridging,
# which breaks `swift <script>` (CryptoKit imports it). Reuse the VFS overlay
# that typecheck.sh/verify.sh generate, and compile the signer to a binary so
# this works on such toolchains too. A signer that cannot run is a release
# blocker, so fail loudly rather than emitting an unsigned feed.
SDK_OVERLAY="${SIPHON_SDK_OVERLAY:-$ROOT/macos/.build/vfs-overlay.json}"
SIGNER_BIN="$(mktemp -d)/update-sign"
compile_signer() {
    local args=(swiftc -O -o "$SIGNER_BIN" "$SIGNER")
    [[ -f "$SDK_OVERLAY" ]] && args+=(-vfsoverlay "$SDK_OVERLAY")
    xcrun "${args[@]}"
}
if ! compile_signer 2>/dev/null; then
    echo "error: could not compile $SIGNER (toolchain problem)." >&2
    echo "       try: swiftc -o /tmp/update-sign $SIGNER" >&2
    exit 1
fi

SHA256="$(shasum -a 256 "$PACKAGE" | awk '{print $1}')"
if [[ ! "$SHA256" =~ ^[0-9a-f]{64}$ ]]; then
    echo "error: computed sha256 is not 64 hex chars: $SHA256" >&2
    exit 1
fi

# The signed payload is "<version>\n<sha256>\n<url>" — byte-identical to what
# UpdateChecker.verifyUpdateSignature reconstructs. Do not reorder or reformat.
SIGNATURE="$("$SIGNER_BIN" sign "$KEY" "$VERSION" "$SHA256" "$URL")"
if [[ -z "$SIGNATURE" ]]; then
    echo "error: signing produced no output" >&2
    exit 1
fi

# Emit via a here-doc rather than a printf format string: notes may contain
# quotes, backslashes or newlines and must not be able to break the JSON.
JSON="$(python3 - "$VERSION" "$URL" "$SHA256" "$SIGNATURE" "$NOTES" <<'PY'
import json, sys
version, url, sha, sig, notes = sys.argv[1:6]
doc = {"version": version, "url": url, "sha256": sha, "signature": sig}
if notes:
    doc["notes"] = notes
print(json.dumps({"update": doc}, indent=2, ensure_ascii=False))
PY
)"

if [[ -n "${OUT:-}" ]]; then
    printf '%s\n' "$JSON" > "$OUT"
    echo "==> Wrote $OUT" >&2
else
    printf '%s\n' "$JSON"
fi

{
    echo "==> version   $VERSION"
    echo "==> package   $PACKAGE"
    echo "==> sha256    $SHA256"
    echo "==> url       $URL"
    echo "==> signature ${SIGNATURE:0:16}…"
    echo
    echo "Next:"
    echo "  1. Upload the package and this feed to the v$VERSION release."
    echo "  2. Build with the feed baked in:"
    echo "       SIPHON_UPDATE_FEED='<feed url>' ./scripts/build-app.sh"
    echo "     or set it later in Settings → 关于 → 高级."
} >&2
