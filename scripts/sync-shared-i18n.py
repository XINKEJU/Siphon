#!/usr/bin/env python3
"""Keep every platform's i18n catalogs aligned with the shared key set.

The canonical key list is the macOS English catalog (the platform where the
keys are authored). Other platforms keep their own translations; this tool only
*appends* keys they are missing, using the canonical English value. It never
rewrites an existing value, so translator work on either platform is preserved.

Usage:
    python3 scripts/sync-shared-i18n.py --check   # report drift, exit 1 if any
    python3 scripts/sync-shared-i18n.py --apply   # write keys.txt + missing keys
"""

from __future__ import annotations

import argparse
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CANONICAL = ROOT / "macos" / "Resources" / "i18n" / "en.tsv"
SHARED_KEYS = ROOT / "shared" / "i18n" / "keys.txt"
PLATFORMS = [
    ROOT / "macos" / "Resources" / "i18n",
    ROOT / "windows" / "Resources" / "i18n",
]


def entries(path: Path) -> dict[str, str]:
    result: dict[str, str] = {}
    for line in path.read_text(encoding="utf-8").splitlines():
        if not line or line.startswith("#"):
            continue
        key, _, value = line.partition("\t")
        result[key] = value
    return result


def main() -> int:
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--check", action="store_true")
    mode.add_argument("--apply", action="store_true")
    args = parser.parse_args()

    canonical = entries(CANONICAL)
    keys = sorted(canonical)
    drift: list[str] = []

    shared_now = SHARED_KEYS.read_text(encoding="utf-8").splitlines() if SHARED_KEYS.exists() else []
    if shared_now != keys:
        drift.append(f"shared/i18n/keys.txt differs from canonical catalog ({len(keys)} keys)")

    for directory in PLATFORMS:
        for path in sorted(directory.glob("*.tsv")):
            if path.name == "manifest.tsv":
                continue
            known = entries(path)
            missing = [key for key in keys if key not in known]
            if missing:
                drift.append(f"{path.relative_to(ROOT)}: missing {len(missing)} keys")

    if args.check:
        if drift:
            for line in drift[:12]:
                print(f"FAIL  {line}")
            if len(drift) > 12:
                print(f"FAIL  ... and {len(drift) - 12} more")
            return 1
        print(f"PASS  shared i18n key set ({len(keys)} keys, {len(PLATFORMS)} platforms)")
        return 0

    SHARED_KEYS.parent.mkdir(parents=True, exist_ok=True)
    SHARED_KEYS.write_text("\n".join(keys) + "\n", encoding="utf-8")
    changed = 0
    added = 0
    for directory in PLATFORMS:
        for path in sorted(directory.glob("*.tsv")):
            if path.name == "manifest.tsv":
                continue
            known = entries(path)
            missing = [key for key in keys if key not in known]
            if not missing:
                continue
            body = path.read_text(encoding="utf-8").rstrip("\n")
            body += "\n" + "".join(f"{key}\t{canonical[key]}\n" for key in missing)
            path.write_text(body, encoding="utf-8")
            changed += 1
            added += len(missing)
    print(f"synced {len(keys)} canonical keys; added {added} keys to {changed} catalogs")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
