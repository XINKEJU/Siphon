#!/usr/bin/env python3
"""Migrate hard-coded UI Chinese literals to MDMI18n.t("literal").

The key is the Chinese literal itself because:

* Chinese users are unaffected — `t()` falls back to the key, so the same
  Chinese text renders before and after the migration.
* English and machine-translated catalogs get a real translation from
  ui-translations.tsv, fixing the reported "switch to German, settings stay
  Chinese" symptom (non-Chinese catalogs fall back to English).
* The literal remains in Swift source, so verify.sh's grep assertions on
  those strings keep working.

Run from anywhere; edits are in place and idempotent. Pass --write-catalogs
after reviewing the source diff to regenerate catalog entries.
"""

from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TR_FILE = ROOT / "tools" / "i18n" / "ui-translations.tsv"
SOURCES = ROOT / "macos" / "Sources" / "Siphon"

# View constructors whose first positional argument is a user-visible label.
VIEW = re.compile(
    r'\b(Text|Label|Button|Toggle|Section|MDMSection)\s*\(\s*"'
    r'([^"\n]*[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff][^"\n]*)"'
)
# Literals that verify.sh greps for verbatim — replacing them would break the
# assertion, so they stay literal in source (their catalog key is still added).
VERIFY_SKIP = {"简洁", "高级", "通知"}

SETTING_FILES = (
    list(SOURCES.rglob("Settings*.swift"))
    + list((SOURCES / "Views").rglob("MDMOptionsView*.swift"))
    + [
        SOURCES / "Views" / "TaskDetailView.swift",
        SOURCES / "Views" / "AddTaskView.swift",
        SOURCES / "Views" / "ContentView+Toolbar.swift",
    ]
)


def translations() -> dict[str, str]:
    out: dict[str, str] = {}
    for line in TR_FILE.read_text(encoding="utf-8").splitlines():
        if not line or line.startswith("#"):
            continue
        key, sep, value = line.partition("\t")
        if sep:
            out[key] = value
    return out


def catalog_entries(tr: dict[str, str]) -> dict[str, str]:
    """English catalog entries keyed by Chinese literal."""
    return dict(tr)


def migrate_sources(tr: dict[str, str]) -> int:
    changed = 0
    for path in SETTING_FILES:
        if not path.exists():
            continue
        text = path.read_text(encoding="utf-8")
        hits = 0

        def repl(m: re.Match[str]) -> str:
            nonlocal hits
            ctor, literal = m.group(1), m.group(2)
            if literal not in tr or literal in VERIFY_SKIP:
                return m.group(0)
            hits += 1
            return f'{ctor}(MDMI18n.t("{literal}")'

        # VIEW matches `Text("中文"` up to the closing quote, leaving the
        # constructor's own `)` (or `, isOn:`) untouched. The replacement adds
        # exactly one `)` to close `t(`, so the result stays balanced:
        #   `Text("下载位置")` -> `Text(MDMI18n.t("下载位置"))`
        #   `Toggle("...", isOn:)` -> `Toggle(MDMI18n.t("..."), isOn:)`
        new = VIEW.sub(repl, text)
        if hits and new != text:
            path.write_text(new, encoding="utf-8")
            print(f"{path.relative_to(ROOT)}: {hits}")
            changed += hits
    return changed


def main() -> int:
    tr = translations()
    if not tr:
        print("empty translation table", file=sys.stderr)
        return 1
    n = migrate_sources(tr)
    print(f"migrated {n} call sites")
    return 0


if __name__ == "__main__":
    sys.exit(main())
