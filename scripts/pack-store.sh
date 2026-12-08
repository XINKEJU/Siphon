#!/usr/bin/env bash
# Build the Chrome Web Store upload archive.
#
# The store rejects an archive whose manifest.json is not at the archive root, and
# it reads that manifest for the version (which must be strictly higher than the
# last upload — a number is never reusable). Two files are excluded on purpose:
#   * manifest-firefox.json — a second, contradictory manifest confuses review.
#   * siphon-extension.pem — the private key that produced the CRX ID. Never ship it.
# The Firefox-only `browser_specific_settings` block is stripped for the same
# reason: Chrome ignores it, but a reviewer reading two manifests asks questions.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SRC="$ROOT/macos/Resources/BrowserExtension"
OUT="$ROOT/build"
ZIP="$OUT/Siphon-extension-store.zip"
STAGE="$OUT/.store-stage"

[[ -f "$SRC/manifest.json" ]] || { echo "missing $SRC/manifest.json" >&2; exit 1; }

rm -rf "$STAGE"
mkdir -p "$STAGE" "$OUT"
rsync -a --exclude 'manifest-firefox.json' --exclude '*.pem' \
      --exclude '.DS_Store' --exclude '__MACOSX' "$SRC/" "$STAGE/"

python3 - "$STAGE/manifest.json" <<'PY'
import json, sys
path = sys.argv[1]
manifest = json.load(open(path, encoding="utf-8"))
manifest.pop("browser_specific_settings", None)
json.dump(manifest, open(path, "w", encoding="utf-8"), ensure_ascii=False, indent=2)
PY

rm -f "$ZIP"
(cd "$STAGE" && zip -qrX "$ZIP" .)
rm -rf "$STAGE"

python3 - "$ZIP" <<'PY'
import json, sys, zipfile
path = sys.argv[1]
z = zipfile.ZipFile(path)
names = z.namelist()
assert "manifest.json" in names, "manifest.json must be at the archive root"
assert not any(n.endswith("manifest-firefox.json") for n in names), "firefox manifest leaked"
assert not any(n.endswith(".pem") for n in names), "signing key leaked"
assert not any(n.startswith("__MACOSX") for n in names), "finder metadata leaked"
m = json.loads(z.read("manifest.json"))
assert m.get("manifest_version") == 3, "store requires Manifest V3"
assert "browser_specific_settings" not in m
print(f"PASS  {path}")
print(f"      name={m['name']}  version={m['version']}  files={len(names)}  "
      f"permissions={len(m.get('permissions', []))}")
PY
