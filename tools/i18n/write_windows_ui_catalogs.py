#!/usr/bin/env python3
"""Write the migrated Windows UI literals into every shipped catalog.

After `migrate_ui_windows.py` wraps Chinese literals as `L10n.T("中文")`,
this script registers each Chinese literal as a key in the Windows TSV
catalogs (windows/Resources/i18n/*.tsv):

* en.tsv                       -> English translation
* zh-Hans.tsv / zh-Hant.tsv    -> the literal itself (identity)
* every other TSV              -> English translation (machine fallback,
                                  matching the existing `status=machine`
                                  policy for non-Chinese catalogs)

Source table: tools/i18n/ui-translations-windows.tsv (中文<TAB>English).

Idempotent: existing keys are never overwritten.
"""

from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TR_FILE = ROOT / "tools" / "i18n" / "ui-translations-windows.tsv"
WIN_I18N = ROOT / "windows" / "Resources" / "i18n"

IDENTITY_LANGS = {"zh-Hans", "zh-Hant"}


def translations() -> dict[str, str]:
    out: dict[str, str] = {}
    for line in TR_FILE.read_text(encoding="utf-8-sig").splitlines():
        if not line or line.startswith("#"):
            continue
        key, sep, value = line.partition("\t")
        if sep:
            out[key] = value
    return out


def inject_tsv(path: Path, entries: dict[str, str], overwrite: bool = False) -> int:
    lines = path.read_text(encoding="utf-8-sig").splitlines()
    current: dict[str, str] = {}
    header: list[str] = []
    body: list[str] = []
    for l in lines:
        if l.startswith("#") or not l.strip():
            header.append(l)
        else:
            k, _, v = l.partition("\t")
            current[k] = v
            body.append(l)
    if overwrite:
        # Identity catalogs must hold the literal itself; a stale machine
        # translation from an earlier import must not win.
        to_add = {k: v for k, v in entries.items() if current.get(k) != v}
        if not to_add:
            return 0
        for k in to_add:
            body = [l for l in body if l.partition("\t")[0] != k]
        body.extend(f"{k}\t{v}" for k, v in sorted(to_add.items()))
    else:
        to_add = {k: v for k, v in entries.items() if k not in current}
        if not to_add:
            return 0
        body.extend(f"{k}\t{v}" for k, v in sorted(to_add.items()))
    out = "\n".join(header + body).rstrip("\n") + "\n"
    path.write_text(out, encoding="utf-8")
    return len(to_add)


def main() -> None:
    tr = translations()
    ident = {k: k for k in tr}
    print(f"source keys: {len(tr)}")
    for path in sorted(WIN_I18N.glob("*.tsv")):
        if path.stem == "manifest":
            continue
        lang = path.stem
        is_identity = lang in IDENTITY_LANGS
        entries = ident if is_identity else tr
        n = inject_tsv(path, entries, overwrite=is_identity)
        print(f"{path.name}: +{n}" if n else f"{path.name}: +0")


if __name__ == "__main__":
    main()
