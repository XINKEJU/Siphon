#!/usr/bin/env bash
# 生成发布签名密钥对。
#
#   ./scripts/update-keygen.sh            # 已有则不动
#   ./scripts/update-keygen.sh --force    # 重新生成（会让既有 feed 的签名全部失效）
#
# 产出两样东西：
#   rust/keys/update-public-key.txt   —— base64 公钥，**提交进仓库**，构建时烘进二进制
#   ${SIPHON_UPDATE_KEY:-~/.siphon-update-key} —— 32 字节 seed 的 hex，权限 0600，**绝不入库**
#
# 私钥丢了不影响已发布的包（公钥仍在应用里，旧签名继续有效），只是无法再签新 feed。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
KEY="${SIPHON_UPDATE_KEY:-$HOME/.siphon-update-key}"
PUB="$ROOT/keys/update-public-key.txt"
FORCE=""
for arg in "$@"; do
    case "$arg" in
        --force) FORCE="--force" ;;
        -h|--help) sed -n '1,18p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "未知参数：$arg" >&2; exit 2 ;;
    esac
done

if [[ -f "$KEY" && -f "$PUB" && -z "$FORCE" ]]; then
    echo "已存在密钥：$KEY"
    echo "            $PUB"
    echo "重新生成请加 --force（会让既有 feed 的签名失效）。"
    exit 0
fi
if [[ -n "$FORCE" && -f "$PUB" ]]; then
    echo "!! --force 会替换公钥：已经发布、用旧私钥签的 feed 将无法再被新构建验证。"
fi

mkdir -p "$(dirname "$PUB")"
echo "==> 生成密钥对（私钥：$KEY）"
# keygen 把公钥写到 stdout，把人类提示写到 stderr；这里只取 stdout。
PUBKEY="$(cargo run -q --manifest-path "$ROOT/Cargo.toml" -p siphon-update --features sign \
    --bin siphon-update-sign -- keygen --out "$KEY" $FORCE)"
printf '%s\n' "$PUBKEY" > "$PUB"

echo "==> 公钥已写入 $PUB"
echo "    公钥：$PUBKEY"
echo "    请提交 ${PUB#$ROOT/}，并把私钥留在本机。"
