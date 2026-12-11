#!/usr/bin/env bash
# 用发布私钥给一个更新包生成带签名的 feed（latest.json）。
#
#   ./scripts/update-feed.sh --version 0.2.0 \
#       --url https://github.com/XINKEJU/Siphon/releases/download/v0.2.0/Siphon-Rust-0.2.0.zip \
#       [--file dist/Siphon-Rust-0.2.0.zip] [--notes "本次更新…"] [--out dist/latest.json]
#
# 摘要来源二选一：--file（对本地包现算）或 --sha256（已上传的包给出已知值）。
# --file/--sha256 都不给时，默认用 dist/ 下与版本号对应的 zip。
#
# 签名覆盖 "version\nsha256\nurl"，与 siphon-update 的 UpdateInfo::signed_payload
# 逐字节一致；改了任何一项都必须重新签。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
KEY="${SIPHON_UPDATE_KEY:-$HOME/.siphon-update-key}"
VERSION=""
URL=""
FILE=""
SHA=""
NOTES=""
OUT=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        --version) VERSION="${2:-}"; shift 2 ;;
        --url) URL="${2:-}"; shift 2 ;;
        --file) FILE="${2:-}"; shift 2 ;;
        --sha256) SHA="${2:-}"; shift 2 ;;
        --notes) NOTES="${2:-}"; shift 2 ;;
        --out) OUT="${2:-}"; shift 2 ;;
        -h|--help) sed -n '1,16p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "未知参数：$1" >&2; exit 2 ;;
    esac
done

[[ -n "$VERSION" ]] || { echo "缺少 --version" >&2; exit 2; }
[[ -n "$URL" ]] || { echo "缺少 --url（包的公网地址）" >&2; exit 2; }
[[ -f "$KEY" ]] || { echo "找不到私钥 ${KEY}（先跑 scripts/update-keygen.sh）" >&2; exit 2; }

ARGS=(feed --key "$KEY" --version "$VERSION" --url "$URL")
if [[ -n "$SHA" ]]; then
    ARGS+=(--sha256 "$SHA")
elif [[ -n "$FILE" ]]; then
    [[ -f "$FILE" ]] || { echo "找不到包：$FILE" >&2; exit 2; }
    ARGS+=(--file "$FILE")
else
    GUESS="$ROOT/dist/Siphon Rust-$VERSION.zip"
    [[ -f "$GUESS" ]] || { echo "缺 --file 或 --sha256，且 $GUESS 不存在" >&2; exit 2; }
    ARGS+=(--file "$GUESS")
fi
[[ -n "$NOTES" ]] && ARGS+=(--notes "$NOTES")

JSON="$(cargo run -q --manifest-path "$ROOT/Cargo.toml" -p siphon-update --features sign \
    --bin siphon-update-sign -- "${ARGS[@]}")"

if [[ -n "$OUT" ]]; then
    printf '%s\n' "$JSON" > "$OUT"
    echo "==> 已写入 $OUT"
else
    printf '%s\n' "$JSON"
fi
echo "    把这个文件放到 HTTPS 上，或在应用里把更新源指向它。" >&2
