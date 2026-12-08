#!/usr/bin/env python3
"""Controlled update workflow for the projects Siphon learns from.

Siphon does not vendor upstream source into its build. This tool keeps the
provenance manifest honest, notices when an upstream moves, and *stages* new
reading copies for review. It never edits an integrated file: applying an idea
is always a deliberate, reviewable code change in the platform tree.

    python3 scripts/sync-upstreams.py list
    python3 scripts/sync-upstreams.py verify          # offline, part of verify.sh
    python3 scripts/sync-upstreams.py check-local     # compare reading copies
    python3 scripts/sync-upstreams.py check-remote    # git ls-remote, no clone
    python3 scripts/sync-upstreams.py stage fluxdown  # stage changed references
"""

from __future__ import annotations

import argparse
import hashlib
import shutil
import subprocess
import sys
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "third_party" / "upstreams.toml"
ATTRIBUTION = ROOT / "third_party" / "ATTRIBUTION.md"


def load() -> dict:
    with MANIFEST.open("rb") as fh:
        return tomllib.load(fh)


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def snapshot_dir(upstream: dict) -> Path:
    return (ROOT / upstream["local_snapshot"]).resolve()


def cmd_list(data: dict) -> int:
    print(f"{len(data['upstream'])} upstream projects tracked in third_party/upstreams.toml\n")
    for item in data["upstream"]:
        print(f"{item['id']:<24} {item['name']:<28} {item['license']}")
        print(f"  remote: {item['remote']}")
        print(f"  integrated: {len(item['integrated_into'])} Siphon files\n")
    return 0


def cmd_verify(data: dict) -> int:
    errors: list[str] = []
    attribution = ATTRIBUTION.read_text(encoding="utf-8")
    seen: set[str] = set()
    for item in data["upstream"]:
        uid = item["id"]
        if uid in seen:
            errors.append(f"duplicate id {uid}")
        seen.add(uid)
        for field in ("remote", "remote_head", "license", "local_snapshot", "note"):
            if not item.get(field):
                errors.append(f"{uid}: missing {field}")
        if len(item.get("remote_head", "")) != 40:
            errors.append(f"{uid}: remote_head is not a 40-char commit id")
        for rel in item["integrated_into"]:
            if not (ROOT / rel).exists():
                errors.append(f"{uid}: integrated file missing: {rel}")
            if rel not in attribution:
                errors.append(f"{uid}: {rel} not documented in ATTRIBUTION.md")
        for ref in item["references"]:
            if len(ref.get("sha256", "")) != 64:
                errors.append(f"{uid}: bad sha256 for {ref.get('path')}")
    if errors:
        for error in errors[:20]:
            print(f"FAIL  {error}", file=sys.stderr)
        return 1
    total = sum(len(item["integrated_into"]) for item in data["upstream"])
    print(f"PASS  upstream provenance ({len(data['upstream'])} projects, {total} integrated files)")
    return 0


def cmd_check_local(data: dict) -> int:
    drift = 0
    missing = 0
    for item in data["upstream"]:
        base = snapshot_dir(item)
        for ref in item["references"]:
            source = base / ref["path"]
            if not source.exists():
                print(f"MISS  {item['id']}: {source}")
                missing += 1
                continue
            current = sha256(source)
            if current != ref["sha256"]:
                print(f"DRIFT {item['id']}: {ref['path']} changed since baseline")
                drift += 1
    print(f"local snapshots: {drift} drifted, {missing} missing")
    return 1 if drift else 0


def cmd_check_remote(data: dict) -> int:
    changed = 0
    failed = 0
    for item in data["upstream"]:
        try:
            result = subprocess.run(
                ["git", "ls-remote", item["remote"], "HEAD"],
                capture_output=True, text=True, timeout=25, check=True,
            )
        except (subprocess.TimeoutExpired, subprocess.CalledProcessError) as exc:
            print(f"SKIP  {item['id']}: {str(exc)[:70]}")
            failed += 1
            continue
        head = result.stdout.split()[0] if result.stdout else ""
        if head and head != item.get("remote_head"):
            print(f"NEW   {item['id']}: {item['remote_head'][:8]} -> {head[:8]}")
            changed += 1
        else:
            print(f"OK    {item['id']}: {head[:8] if head else 'no HEAD'}")
    print(f"remote heads: {changed} changed, {failed} unreachable")
    return 0


def cmd_stage(data: dict, uid: str) -> int:
    item = next((u for u in data["upstream"] if u["id"] == uid), None)
    if item is None:
        print(f"unknown upstream: {uid}", file=sys.stderr)
        return 2
    base = snapshot_dir(item)
    if not base.is_dir():
        print(f"reading snapshot missing: {base}", file=sys.stderr)
        return 1

    # Guard the rule: warn loudly if a target file has uncommitted edits.
    for rel in item["integrated_into"]:
        checked = subprocess.run(
            ["git", "diff", "--quiet", "HEAD", "--", rel], cwd=ROOT
        )
        if checked.returncode != 0:
            print(f"NOTE  {rel} has local edits; keep them, apply ideas by hand")

    staged = ROOT / "third_party" / "incoming" / uid
    staged.mkdir(parents=True, exist_ok=True)
    for ref in item["references"]:
        source = base / ref["path"]
        if not source.exists():
            print(f"MISS  {source}")
            continue
        current = sha256(source)
        if current == ref["sha256"]:
            print(f"OK    {ref['path']} unchanged")
            continue
        target = staged / ref["path"]
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, target)
        print(f"STAGE {ref['path']} -> {target.relative_to(ROOT)} ({current[:12]})")
    print("Review staged files, then update the manifest sha256 and port the idea by hand.")
    print("No integrated file was modified.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["list", "verify", "check-local", "check-remote", "stage"])
    parser.add_argument("upstream_id", nargs="?")
    args = parser.parse_args()
    data = load()
    if args.command == "list":
        return cmd_list(data)
    if args.command == "verify":
        return cmd_verify(data)
    if args.command == "check-local":
        return cmd_check_local(data)
    if args.command == "check-remote":
        return cmd_check_remote(data)
    if args.command == "stage":
        if not args.upstream_id:
            print("stage requires an upstream id", file=sys.stderr)
            return 2
        return cmd_stage(data, args.upstream_id)
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
