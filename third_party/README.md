# Third-party and borrowed code

Siphon compiles **no** upstream source files. This directory records the
projects whose designs were studied, pins the maintainer's local reading copies
by SHA-256, and provides a review-first update workflow.

| File | Purpose |
|---|---|
| `upstreams.toml` | Project id, repository, license, pinned reading copies, integrated Siphon files. |
| `ATTRIBUTION.md` | Per-file map from Siphon implementation to upstream project and license. |
| `incoming/` | Staged upstream snapshots awaiting review (generated, not build inputs). |
| `patches/` | Optional local adaptation notes; patches must be applied by hand. |

## Why not `git submodule` / `git subtree`

The upstreams are different languages and licenses (AGPL/GPL/LGPL/Apache/MIT).
Vendoring their trees would add unrelated build systems and licence obligations
to a macOS app and a Windows port. Siphon borrows *algorithms and behaviour*,
then reimplements them behind its own abstractions, so a source-tree merge
would create conflicts without protecting the integration points.

## Update workflow

```bash
# What is tracked, and where each idea landed
python3 scripts/sync-upstreams.py list

# Offline provenance check (runs inside scripts/verify.sh)
python3 scripts/sync-upstreams.py verify

# Reading copies on this machine changed since they were pinned?
python3 scripts/sync-upstreams.py check-local

# Upstream published new commits? (git ls-remote only, no clone, no writes)
python3 scripts/sync-upstreams.py check-remote

# Stage a changed upstream's reference files for reading
python3 scripts/sync-upstreams.py stage fluxdown
```

`check-remote` compares `HEAD` with the `remote_head` baseline in the manifest.
`stage` copies only the declared `references` into `third_party/incoming/<id>/`;
it never writes to a file listed in `integrated_into` and prints a warning when
such a file has uncommitted local edits. Applying an upstream change is a
normal, reviewable code change in `macos/` or `windows/`, followed by updating
the `sha256`/`remote_head` values and the attribution table.

## Licences

Upstream licences are recorded per project in `upstreams.toml`. The only
third-party **binary** shipped with Siphon is `aria2c`; its GPLv2+ notice and
source offer are in `macos/Resources/ThirdPartyNotices/` and
`THIRD-PARTY-NOTICES.md`. Borrowed test data (the recent-limit fixture from
FluxDown, AGPL-3.0-only) is attributed in the fixture header. If a borrowed
idea later turns into a verbatim code copy, revisit the licence before
shipping — clean-room reimplementation is the standing policy.
