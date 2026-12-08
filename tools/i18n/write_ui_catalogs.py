#!/usr/bin/env python3
"""Write the migrated UI literals into every shipped catalog.

After `migrate_ui.py` wraps `Text("中文")` as `MDMI18n.t("中文")`, this script
registers each Chinese literal as a key:

* en.tsv / embedded English       -> English translation
* zh-Hans.tsv / ChineseSimplified -> the literal itself (identity)
* zh-Hant.tsv / ChineseTraditional-> the literal itself (readable fallback;
                                     full Traditional review is tracked as
                                     a follow-up in MDM-GAP.md N6)
* every other TSV                 -> English translation (machine fallback,
                                     matching the existing `status=machine`
                                     policy for non-Chinese catalogs)

Idempotent: existing keys are never overwritten.
"""

from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TR_FILE = ROOT / "tools" / "i18n" / "ui-translations.tsv"
MDM = ROOT / "macos" / "Sources" / "Siphon" / "MDM"
I18N = ROOT / "macos" / "Resources" / "i18n"


def translations() -> dict[str, str]:
    out: dict[str, str] = {}
    for line in TR_FILE.read_text(encoding="utf-8").splitlines():
        if not line or line.startswith("#"):
            continue
        key, sep, value = line.partition("\t")
        if sep:
            out[key] = value
    return out


def swift_escape(s: str) -> str:
    return s.replace("\\", "\\\\").replace('"', '\\"')


def inject_swift_catalog(path: Path, entries: dict[str, str]) -> int:
    text = path.read_text(encoding="utf-8")
    existing = set()
    for line in text.splitlines():
        if '"' in line and ':' in line:
            existing.add(line.split('"')[1])
    to_add = {k: v for k, v in entries.items() if k not in existing}
    if not to_add:
        return 0
    lines = [f'    "{swift_escape(k)}": "{swift_escape(v)}",' for k, v in sorted(to_add.items())]
    idx = text.rfind("\n]")
    if idx < 0:
        raise SystemExit(f"no closing bracket in {path}")
    text = text[:idx] + "\n" + "\n".join(lines) + text[idx:]
    path.write_text(text, encoding="utf-8")
    return len(to_add)


def inject_tsv(path: Path, entries: dict[str, str]) -> int:
    lines = path.read_text(encoding="utf-8").splitlines()
    existing = {l.split("\t")[0] for l in lines if l and not l.startswith("#")}
    to_add = {k: v for k, v in entries.items() if k not in existing}
    if not to_add:
        return 0
    body = path.read_text(encoding="utf-8").rstrip("\n")
    path.write_text(body + "\n" + "".join(f"{k}\t{v}\n" for k, v in sorted(to_add.items())), encoding="utf-8")
    return len(to_add)


def main() -> None:
    tr = translations()
    ident = {k: k for k in tr}
    print("embedded English:", inject_swift_catalog(MDM / "MDMI18n+English.swift", tr))
    print("embedded zh-Hans:", inject_swift_catalog(MDM / "MDMI18n+ChineseSimplified.swift", ident))
    print("embedded zh-Hant:", inject_swift_catalog(MDM / "MDMI18n+ChineseTraditional.swift", ident))
    for path in sorted(I18N.glob("*.tsv")):
        if path.name == "manifest.tsv":
            continue
        if path.name == "en.tsv":
            entries = tr
        elif path.name in ("zh-Hans.tsv", "zh-Hant.tsv"):
            entries = ident
        else:
            entries = tr
        n = inject_tsv(path, entries)
        if n:
            print(f"{path.name}: +{n}")


if __name__ == "__main__":
    main()
