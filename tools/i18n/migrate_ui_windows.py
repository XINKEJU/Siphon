#!/usr/bin/env python3
"""Migrate hard-coded Windows UI Chinese literals to L10n.T("literal").

Same contract as the macOS migrate_ui.py:

* The key is the Chinese literal itself, so Chinese users are unaffected —
  Localization.Get falls back to the key when no catalog entry matches.
* English and machine-translated catalogs get real translations from
  ui-translations.tsv (written into windows/Resources/i18n by
  write_windows_ui_catalogs.py).
* Plain literals wrap directly; *simple* interpolated strings
  ($"下载失败：{url}") become L10n.T("下载失败：{0}", url).

Safety rules (a line is left untouched when any applies):
* comment-only line
* already contains `L10n.T(` (idempotency)
* contains a comparison/lookup on the same line (==, !=, case ", StartsWith,
  EndsWith, .Equals(, switch) — localized keys must never feed equality
* the literal is a string indexer argument: ["…"]

Usage:
    python3 tools/i18n/migrate_ui_windows.py --dry-run   # report only
    python3 tools/i18n/migrate_ui_windows.py --apply     # edit sources
    Writes the effective key set to tools/i18n/windows-keys.json.
"""

from __future__ import annotations

import argparse
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SRC = ROOT / "windows" / "src"
KEYS_OUT = ROOT / "tools" / "i18n" / "windows-keys.json"

CJK = re.compile(r"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]")
COMMENT = re.compile(r"^\s*(///|//|\*|/\*)")
UNSAFE = re.compile(r"==|!=|case\s+" "|StartsWith\s*\(|EndsWith\s*\(|\.Equals\s*\(|\bswitch\b")
# plain "…CJK…" literal, not preceded by @ or by L10n.T(
PLAIN = re.compile(
    r'(?<!@)(?<!L10n\.T\()"([^"\n]*[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff][^"\n]*)"')
# simple interpolation: holes carry no nested braces or quotes, no {{ }} escapes
INTERP = re.compile(r'\$"((?:[^"{}\\]|\{[^{}"]*\})+)"')
HOLE = re.compile(r"\{([^{}]*)\}")
INDEXER = re.compile(r'\[\s*"[^"]*"\s*\]')


def convert_interpolated(content: str) -> tuple[str, list[str]] | None:
    """$-string content -> (template, args); None when not safely convertible."""
    if "{" not in content:
        return content, []
    if "{{" in content or "}}" in content:
        return None
    args: list[str] = []

    def hole(m: re.Match[str]) -> str:
        expr = m.group(1).strip()
        # keep alignment / format specifiers: {expr,-8:N2} -> {0,-8:N2}
        spec = ""
        if "," in expr or ":" in expr:
            for sep in (",", ":"):
                idx = expr.find(sep)
                if idx >= 0:
                    spec = expr[idx:]
                    expr = expr[:idx]
                    break
        args.append(expr)
        return "{" + str(len(args) - 1) + spec + "}"

    template = HOLE.sub(hole, content)
    return template, args


def migrate_file(path: Path, apply: bool) -> tuple[int, set[str], int]:
    text = path.read_text(encoding="utf-8")
    lines = text.splitlines(keepends=True)
    changed = 0
    keys: set[str] = set()
    skipped_interp = 0
    out: list[str] = []

    def plain_sub(m: re.Match[str]) -> str:
        lit = m.group(1)
        keys.add(lit)
        return f'L10n.T("{lit}")'

    def interp_sub(m: re.Match[str]) -> str:
        nonlocal skipped_interp
        conv = convert_interpolated(m.group(1))
        if conv is None:
            skipped_interp += 1
            return m.group(0)
        template, args = conv
        if CJK.search(template) is None:
            return m.group(0)
        keys.add(template)
        if args:
            return f'L10n.T("{template}", {", ".join(args)})'
        return f'L10n.T("{template}")'

    for line in lines:
        raw = line
        if COMMENT.match(line) or "L10n.T(" in line or CJK.search(line) is None:
            out.append(line)
            continue
        if UNSAFE.search(line) or INDEXER.search(line):
            out.append(line)
            continue

        # 1) safe interpolations first; 2) any leftover $-string means the
        # line is not safely convertible (nested quotes/braces) — leave as-is;
        # 3) plain literal wrap.
        converted = INTERP.sub(interp_sub, line)
        if '$"' in converted:
            out.append(line)
            continue
        line = PLAIN.sub(plain_sub, converted)
        if line != raw:
            changed += 1
        out.append(line)

    if apply and changed:
        path.write_text("".join(out), encoding="utf-8")
    return changed, keys, skipped_interp


def main() -> int:
    parser = argparse.ArgumentParser()
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--dry-run", action="store_true")
    group.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    apply = args.apply

    total_files = 0
    all_keys: set[str] = set()
    skipped_interp = 0
    for path in sorted(SRC.rglob("*.cs")):
        if path.name == "L10n.cs":
            continue
        if any(part in {"obj", "bin"} for part in path.parts):
            continue
        changed, keys, skipped = migrate_file(path, apply)
        if changed or keys:
            total_files += 1
            all_keys |= keys
            skipped_interp += skipped
            print(f"{changed:4d}  {path.relative_to(ROOT)}")

    KEYS_OUT.write_text(
        json.dumps(sorted(all_keys), ensure_ascii=False, indent=0),
        encoding="utf-8")
    print(f"\nfiles touched: {total_files}, keys: {len(all_keys)}, "
          f"interpolations left as-is: {skipped_interp}, apply={apply}")
    return 0


if __name__ == "__main__":
    main()
