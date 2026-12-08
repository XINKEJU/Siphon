#!/usr/bin/env python3
"""Report (and ratchet) hard-coded user-visible strings.

The app ships 90+ language catalogs, but a string that is written straight into a
`Text("…")` literal never reaches them: switching to German leaves that string in
Chinese. This tool counts such literals so the remaining work is measurable
instead of anecdotal, and so the number can only go down.

Usage:
    python3 tools/i18n/audit.py            # human-readable report
    python3 tools/i18n/audit.py --check    # exit 1 if the total grew past the baseline
    python3 tools/i18n/audit.py --write-baseline

A line counts when it contains a quoted literal with CJK characters and is not a
comment. `MDMI18n.t("…")` arguments are excluded (the literal there is a key, and
keys are ASCII by convention). Debug/log strings are counted too — they are not
user-visible, but keeping one number makes the ratchet unambiguous; the per-file
breakdown shows where the real UI debt is.
"""

from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SOURCES = ROOT / "macos" / "Sources"
BASELINE = ROOT / "macos" / "i18n" / "literal-baseline.txt"

CJK = re.compile(r"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]")
# A double-quoted literal that contains CJK. Interpolations are fine: the static
# part still needs translating.
LITERAL = re.compile(r'"[^"\n]*[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff][^"\n]*"')
COMMENT = re.compile(r"^\s*(///|//|\*|/\*)")


def scan() -> dict[str, int]:
    counts: dict[str, int] = {}
    for path in sorted(SOURCES.rglob("*.swift")):
        # The catalogs themselves hold the translations; counting them would
        # make the baseline mostly "the thing we are trying to fill".
        if path.name.startswith("MDMI18n+"):
            continue
        n = 0
        for line in path.read_text(encoding="utf-8").splitlines():
            if COMMENT.match(line):
                continue
            if "MDMI18n.t(" in line:
                continue
            if LITERAL.search(line):
                n += 1
        if n:
            counts[str(path.relative_to(ROOT))] = n
    return counts


def total(counts: dict[str, int]) -> int:
    return sum(counts.values())


def main(argv: list[str]) -> int:
    counts = scan()
    here = total(counts)

    if "--write-baseline" in argv:
        BASELINE.parent.mkdir(parents=True, exist_ok=True)
        BASELINE.write_text(
            f"{here}\n"
            + "".join(f"{v}\t{k}\n" for k, v in
                      sorted(counts.items(), key=lambda kv: (-kv[1], kv[0]))),
            encoding="utf-8")
        print(f"baseline written: {here} literal(s) in {len(counts)} file(s)")
        return 0

    baseline = None
    if BASELINE.exists():
        first = BASELINE.read_text(encoding="utf-8").splitlines()[:1]
        if first and first[0].strip().isdigit():
            baseline = int(first[0].strip())

    if "--check" in argv:
        if baseline is None:
            print("FAIL  no macos/i18n/literal-baseline.txt; run audit.py --write-baseline",
                  file=sys.stderr)
            return 1
        if here > baseline:
            print(f"FAIL  hard-coded strings grew: {here} > {baseline}. "
                  f"Use MDMI18n.t(\"key\") and add the key to the catalogs.",
                  file=sys.stderr)
            for path, n in sorted(counts.items(), key=lambda kv: -kv[1])[:12]:
                print(f"  {n:5d}  {path}", file=sys.stderr)
            return 1
        print(f"PASS  hard-coded strings {here} <= baseline {baseline}")
        return 0

    print(f"hard-coded literals: {here}"
          + (f" (baseline {baseline})" if baseline is not None else ""))
    for path, n in sorted(counts.items(), key=lambda kv: (-kv[1], kv[0])):
        print(f"{n:6d}  {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
