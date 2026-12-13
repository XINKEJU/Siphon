#!/usr/bin/env bash
# Verifies the core algorithms and the whole package build.
# Usage: ./scripts/verify.sh
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

# SwiftPM 清单在 macos/Package.swift，产物与 overlay 都在 macos/.build。
SWIFT_PKG="$ROOT/macos"
SWIFT_BUILD="$SWIFT_PKG/.build"

# Some Command Line Tools updates leave two module maps declaring SwiftBridging.
# build-app.sh shadows the stale one with a VFS overlay; do the same here so the
# swiftc type-check fallback and every unit-test compilation use one toolchain.
SDK_OVERLAY="${SIPHON_SDK_OVERLAY:-$SWIFT_BUILD/vfs-overlay.json}"
if [[ ! -f "$SDK_OVERLAY" ]]; then
    CLT_INCLUDE="$(cd "$(dirname "$(xcrun --find swiftc)")/../include/swift" 2>/dev/null && pwd || true)"
    if [[ -n "$CLT_INCLUDE" && -f "$CLT_INCLUDE/module.modulemap" \
          && -f "$CLT_INCLUDE/bridging.modulemap" ]] \
       && grep -q "module SwiftBridging" "$CLT_INCLUDE/module.modulemap" \
       && grep -q "module SwiftBridging" "$CLT_INCLUDE/bridging.modulemap"; then
        mkdir -p "$SWIFT_BUILD"
        : > "$SWIFT_BUILD/empty.modulemap"
        cat > "$SDK_OVERLAY" <<JSON
{
  "version": 0,
  "roots": [
    { "type": "file", "name": "$CLT_INCLUDE/bridging.modulemap",
      "external-contents": "$SWIFT_BUILD/empty.modulemap" }
  ]
}
JSON
    fi
fi
if [[ -f "$SDK_OVERLAY" ]]; then
    swiftc() { xcrun swiftc -vfsoverlay "$SDK_OVERLAY" "$@"; }
fi

MODELS=(macos/Sources/Siphon/Models/*.swift)
# DownloadState.displayName now resolves through the shared i18n catalog.
MODELS+=(macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift)
ED2K=(macos/Sources/Siphon/Engines/ED2K/MD4.swift
      macos/Sources/Siphon/Engines/ED2K/ED2KHash.swift
      macos/Sources/Siphon/Engines/ED2K/ED2KURI.swift)
SHARED=(macos/Sources/Siphon/Engines/Engine.swift
        macos/Sources/Siphon/Engines/Shared/NetFailure.swift
        macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift
        macos/Sources/Siphon/Engines/Shared/SegmentAssembler.swift
        macos/Sources/Siphon/Managers/SpeedLimitController.swift
        macos/Sources/Siphon/Protocols/NetRC.swift
        macos/Sources/Siphon/Protocols/CredentialScope.swift
        macos/Sources/Siphon/Protocols/ProxyRouter.swift
        macos/Sources/Siphon/Protocols/PACResolver.swift
        macos/Sources/Siphon/Managers/Keychain.swift
        macos/Sources/Siphon/Engines/HLS/HLSParser.swift
        macos/Sources/Siphon/Engines/DASH/DASHMPDParser.swift)
# HTTPDownloadEngine pulls in PAC/proxy routing and the per-host override store.
# Aria2Bootstrap reads the retry policy from DownloadDefaults, which in turn
# needs PerHostSettings and BrowserUserAgent — keep the three together.
ARIA2_DEFAULTS=(macos/Sources/Siphon/Protocols/PerHostSettings.swift
                macos/Sources/Siphon/MDM/DownloadDefaults.swift
                macos/Sources/Siphon/Managers/BrowserUserAgent.swift)
HTTP_EXTRA=(macos/Sources/Siphon/Engines/Shared/NetFailure.swift
            macos/Sources/Siphon/Protocols/PACResolver.swift
            macos/Sources/Siphon/Protocols/ProxyRouter.swift
            macos/Sources/Siphon/Protocols/PerHostSettings.swift
            macos/Sources/Siphon/MDM/DownloadDefaults.swift
            macos/Sources/Siphon/Managers/BrowserUserAgent.swift
            macos/Sources/Siphon/Protocols/NetRC.swift
            macos/Sources/Siphon/Protocols/CredentialScope.swift
            macos/Sources/Siphon/Engines/NativeHTTP/MirrorSelector.swift
            macos/Sources/Siphon/Engines/NativeHTTP/HostHealthStore.swift
            macos/Sources/Siphon/Engines/NativeHTTP/NetworkInterfaces.swift
            macos/Sources/Siphon/Protocols/ProtocolSettings.swift
            macos/Sources/Siphon/Managers/Keychain.swift
            macos/Sources/Siphon/Protocols/S3Signer.swift
            macos/Sources/Siphon/Engines/Shared/ExternalRunner.swift
            macos/Sources/Siphon/Engines/Shared/ChecksumVerifier.swift
            macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift
            macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift
            macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift
            macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift
            macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift
            macos/Sources/Siphon/Engines/NativeHTTP/SegmentAdvisor.swift
            macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift
            macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift
            macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift
            macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift)

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"; kill "${SERVER_PID:-}" "${SERVER2_PID:-}" "${SERVER3_PID:-}" \
      "${SERVER4_PID:-}" "${ED2K_PID:-}" 2>/dev/null || true' EXIT

# Reap fixtures left behind by an interrupted run. Every network test binds a
# *fixed* port and its readiness probe is a plain TCP connect, so a stale
# listener makes the probe succeed against the wrong peer: the suite then
# measures a daemon instead of its fixture and reports a code bug that is not
# there (an orphaned aria2c on 18790 once "proved" that a preallocated `.part`
# was published as zeros). Only test-owned processes are touched: python
# `http.server` fixtures and aria2 daemons whose download dir is the system
# temp dir. The user's real app daemon works in their download folder and is
# never matched.
REAPED=0
for pat in "http.server 187" "echo_server.py"; do
    if pkill -f "$pat" 2>/dev/null; then REAPED=$((REAPED + 1)); fi
done
for pid in $(pgrep -f "aria2c" 2>/dev/null || true); do
    cmdline="$(ps -o command= -p "$pid" 2>/dev/null || true)"
    case "$cmdline" in
        *"/var/folders/"*|*"/T/tmp"*)
            case "$cmdline" in
                *"--enable-rpc"*) kill "$pid" 2>/dev/null && REAPED=$((REAPED + 1)) ;;
            esac
            ;;
    esac
done
[[ "$REAPED" -gt 0 ]] && echo "NOTE  reaped $REAPED stale fixture process(es) from an earlier run"

echo "== [1/34] swift build =="
if swift build --package-path "$SWIFT_PKG" >"$TMP/build.log" 2>&1; then
    echo "PASS  swift build"
else
    # Some Command Line Tools updates ship a PackageDescription dylib built by
    # an older compiler, so SwiftPM cannot link the manifest even though the
    # SDK and sources are fine. Fall back to type-checking every production
    # target directly with swiftc — the same sources, without the manifest.
    echo "NOTE  swift build unavailable (toolchain manifest ABI); using swiftc type-check" >&2
    sed -n '1,6p' "$TMP/build.log" >&2
    "${SWIFTC:-swiftc}" -typecheck -parse-as-library -module-name SiphonBridge \
      macos/Sources/SiphonBridge/*.swift
    "${SWIFTC:-swiftc}" -emit-module -module-name SiphonBridge \
      -emit-module-path "$TMP/SiphonBridge.swiftmodule" macos/Sources/SiphonBridge/*.swift
    "${SWIFTC:-swiftc}" -typecheck -module-name SiphonNM -I "$TMP" macos/Sources/SiphonNM/*.swift
    SIPHON_APP_SOURCES=()
    while IFS= read -r src; do SIPHON_APP_SOURCES+=("$src"); done < <(find macos/Sources/Siphon macos/Sources/SiphonBridge -name '*.swift' | sort)
    "${SWIFTC:-swiftc}" -typecheck -parse-as-library -module-name Siphon \
      "${SIPHON_APP_SOURCES[@]}"
    echo "PASS  all production targets type-check"
fi

echo "== [1c/34] command palette registry =="
swiftc -o "$TMP/commands" macos/Tests/CommandRegistryTests/main.swift \
    macos/Sources/Siphon/Managers/CommandRegistry.swift
"$TMP/commands"

echo "== [1e/34] task event log (JSONL persistence + reopen) =="
swiftc -o "$TMP/events" macos/Tests/TaskEventLogTests/main.swift \
    macos/Sources/Siphon/Managers/TaskEventLog.swift
"$TMP/events"

echo "== [1d/34] recent speed limits (shared spec) =="
swiftc -o "$TMP/speedrecent" macos/Tests/SpeedLimitRecentTests/main.swift \
    macos/Sources/Siphon/Managers/SpeedLimitRecent.swift
"$TMP/speedrecent" shared/specs/speed_limit_recent_cases.tsv

echo "== [1a/34] GitHub mirror resolution =="
swiftc -o "$TMP/githubmirror" macos/Tests/GitHubMirrorTests/main.swift \
    macos/Sources/Siphon/Engines/NativeHTTP/GitHubMirrorResolver.swift
"$TMP/githubmirror"

echo "== [1b/34] SQLite task index (incremental + state queries) =="
swiftc -o "$TMP/taskindex" macos/Tests/TaskIndexTests/main.swift \
    macos/Sources/Siphon/Managers/DownloadStore/Services/TaskIndexDatabase.swift \
    macos/Sources/Siphon/Managers/DownloadStore/Services/TaskRecord.swift \
    "${MODELS[@]}" -lsqlite3
"$TMP/taskindex"
# An index nobody reads is pure write cost: keep the corruption fallback wired.
grep -q 'taskIndex.loadAll()' macos/Sources/Siphon/Managers/DownloadStore/DownloadStore+Persistence.swift || {
    echo "task index has no production reader (loadAll is never called)" >&2; exit 1; }

echo "== [2/34] MD4 / eD2K / link vectors =="
swiftc -o "$TMP/vectors" macos/Tests/VectorTests/main.swift "${MODELS[@]}" "${ED2K[@]}"
"$TMP/vectors"

echo "== [3/34] HLS / DASH parsers =="
swiftc -o "$TMP/parsers" macos/Tests/ParserTests/main.swift "${MODELS[@]}" "${SHARED[@]}"
"$TMP/parsers"

echo "== [4/34] concurrent ordered segment assembly =="
( cd macos/Tests/fixtures && exec python3 -m http.server 18765 --bind 127.0.0.1 ) \
    > "$TMP/server.log" 2>&1 &
SERVER_PID=$!
# Wait for the fixture server without `sleep`-looping on the build.
for _ in $(seq 1 50); do
    if curl -sf -o /dev/null http://127.0.0.1:18765/media.m3u8; then break; fi
    python3 -c 'import time; time.sleep(0.1)'
done
# -parse-as-library: this test uses an @main async entry point (a file named
# main.swift is otherwise treated as a top-level script).
swiftc -parse-as-library -o "$TMP/segments" macos/Tests/SegmentTests/main.swift \
    macos/Sources/Siphon/Engines/NativeHTTP/SegmentAdvisor.swift \
    "${MODELS[@]}" "${SHARED[@]}"
"$TMP/segments"

echo "== [5/34] segmented resume sidecar (fingerprint + skip) =="
# Reuses the :18765 fixture server started above.
swiftc -parse-as-library -o "$TMP/resume-sidecar" macos/Tests/ResumeTests/main.swift \
    "${MODELS[@]}" "${SHARED[@]}"
"$TMP/resume-sidecar"

KEYCHAIN=(macos/Sources/Siphon/Managers/Keychain.swift
          macos/Sources/Siphon/Managers/LocalAuthToken.swift
          macos/Sources/SiphonBridge/LocalAuthBootstrap.swift)

echo "== [6/34] real aria2 JSON-RPC download (skipped if aria2c absent) =="
if command -v aria2c >/dev/null 2>&1; then
    ( cd macos/Tests/fixtures-aria2 && exec python3 -m http.server 18766 --bind 127.0.0.1 ) \
        > "$TMP/server2.log" 2>&1 &
    SERVER2_PID=$!
    trap 'rm -rf "$TMP"; kill "${SERVER_PID:-}" "${SERVER2_PID:-}" "${SERVER3_PID:-}" 2>/dev/null || true' EXIT
    for _ in $(seq 1 50); do
        if curl -sf -o /dev/null http://127.0.0.1:18766/file.bin; then break; fi
        python3 -c 'import time; time.sleep(0.1)'
    done
    swiftc -framework Network -framework SystemConfiguration -framework JavaScriptCore \
        -o "$TMP/aria2e2e" macos/Tests/Aria2RPCTests/main.swift \
        "${MODELS[@]}" macos/Sources/Siphon/Engines/Engine.swift \
        macos/Sources/Siphon/Protocols/DNSConfig.swift \
        macos/Sources/Siphon/Protocols/ProxyRouter.swift \
        macos/Sources/Siphon/Protocols/PACResolver.swift \
        "${KEYCHAIN[@]}" \
        macos/Sources/Siphon/Engines/Shared/NetFailure.swift \
        macos/Sources/Siphon/Engines/Shared/ChecksumVerifier.swift \
        macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift \
        macos/Sources/Siphon/Engines/Shared/TorrentProbe.swift \
        macos/Sources/Siphon/Engines/Aria2/Aria2Bootstrap.swift \
        macos/Sources/Siphon/Engines/Aria2/Aria2RPC.swift \
        macos/Sources/Siphon/Engines/Aria2/Aria2Engine.swift \
        macos/Sources/Siphon/Engines/Aria2/Aria2Engine+*.swift \
        macos/Sources/Siphon/Engines/Torrent/TorrentBackend.swift \
        macos/Sources/Siphon/Engines/Torrent/Aria2TorrentBackend.swift \
        "${ARIA2_DEFAULTS[@]}"
    SIPHON_ARIA2_RPC_SECRET="verify-only-aria2-secret" "$TMP/aria2e2e"
    kill "$SERVER2_PID" 2>/dev/null || true
else
    # CI sets SIPHON_REQUIRE_ARIA2=1: a missing aria2c must fail the job rather
    # than quietly skipping the only real JSON-RPC download test.
    if [[ "${SIPHON_REQUIRE_ARIA2:-0}" == "1" ]]; then
        echo "FAIL  aria2c is required (SIPHON_REQUIRE_ARIA2=1)" >&2
        exit 1
    fi
    echo "SKIP  aria2c not installed (brew install aria2 to enable)"
fi

echo "== [7/34] protocol matrix: detection, vendor links, playlists, SigV4, normalization, engine E2E =="
# Fixture server on :18765 is still running from step 4 and serves seg0.ts.
PROTOCOL_SOURCES=(
    macos/Sources/Siphon/Engines/Engine.swift
    "${MODELS[@]}"
    macos/Sources/Siphon/Protocols/SpecialLinks.swift
    macos/Sources/Siphon/Protocols/PlaylistImporter.swift
    macos/Sources/Siphon/Protocols/NetRC.swift
    macos/Sources/Siphon/Protocols/S3Signer.swift
    macos/Sources/Siphon/Protocols/ProtocolSettings.swift
    macos/Sources/Siphon/Protocols/DNSConfig.swift
    macos/Sources/Siphon/Protocols/ProxyRouter.swift
    macos/Sources/Siphon/Protocols/PACResolver.swift
    "${KEYCHAIN[@]}"
    macos/Sources/Siphon/Protocols/URINormalizer.swift
    macos/Sources/Siphon/SiteAdapters/SiteAdapterRegistry.swift
    macos/Sources/Siphon/SiteAdapters/SiteAdapters.swift
    macos/Sources/Siphon/Engines/Torrent/TorrentBackend.swift
    macos/Sources/Siphon/Engines/Torrent/Aria2TorrentBackend.swift
    macos/Sources/Siphon/Protocols/MetalinkParser.swift
    macos/Sources/Siphon/Protocols/WebDAVLister.swift
    macos/Sources/Siphon/Protocols/FTPDirectoryLister.swift
    macos/Sources/Siphon/Engines/HLS/HLSParser.swift
    macos/Sources/Siphon/Engines/Shared/ExternalRunner.swift
    macos/Sources/Siphon/Engines/Shared/NetFailure.swift
    macos/Sources/Siphon/Engines/Shared/ChecksumVerifier.swift
    macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift
    macos/Sources/Siphon/Engines/Shared/TorrentProbe.swift
    macos/Sources/Siphon/Engines/Shared/CompletionSizePolicy.swift
    macos/Sources/Siphon/Managers/SpeedLimitController.swift
    macos/Sources/Siphon/Engines/Local/LocalEngine.swift
    macos/Sources/Siphon/Engines/External/CurlEngine.swift
    macos/Sources/Siphon/Engines/Aria2/Aria2Bootstrap.swift
    macos/Sources/Siphon/Engines/Aria2/Aria2RPC.swift
    macos/Sources/Siphon/Engines/Aria2/Aria2Engine.swift
    macos/Sources/Siphon/Engines/Aria2/Aria2Engine+*.swift
    "${ARIA2_DEFAULTS[@]}"
)
swiftc -framework Network -framework SystemConfiguration -framework JavaScriptCore \
    -o "$TMP/protocols" macos/Tests/ProtocolTests/main.swift "${PROTOCOL_SOURCES[@]}"
"$TMP/protocols"

echo "== [8/34] ED2K engine (resume destination regression) =="
swiftc -o "$TMP/ed2kengine" macos/Tests/ED2KTests/main.swift \
    macos/Sources/Siphon/Models/*.swift \
    macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift \
    macos/Sources/Siphon/Engines/Engine.swift \
    macos/Sources/Siphon/Managers/SpeedLimitController.swift \
    macos/Sources/Siphon/Engines/Shared/NetFailure.swift \
    macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift \
    macos/Sources/Siphon/Engines/ED2K/*.swift
"$TMP/ed2kengine"

echo "== [9/34] NativeMessagingServer (split-request regression) =="
swiftc -framework Network -o "$TMP/nativemsg" \
    macos/Tests/NativeMessagingTests/main.swift \
    macos/Sources/Siphon/BrowserExtension/NativeMessagingServer.swift macos/Sources/Siphon/BrowserExtension/NativeMessagingServer+*.swift \
    macos/Sources/Siphon/BrowserExtension/AutomationIdempotency.swift \
    macos/Sources/Siphon/Automation/AutomationError.swift \
    macos/Sources/Siphon/BrowserExtension/NativeMessagingHostInstaller*.swift \
    macos/Sources/Siphon/BrowserExtension/BrowserCaptureRules.swift \
    macos/Sources/Siphon/MDM/ProductIdentity.swift \
    macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift \
    "${KEYCHAIN[@]}"
"$TMP/nativemsg"

echo "== [10/34] native HTTP download engine (no external tools) =="
mkdir -p macos/Tests/fixtures-http
# Deterministic ~5 MiB fixture so the test can verify exact byte equality.
python3 - <<'PY'
import os
p = "macos/Tests/fixtures-http/big.bin"
if not os.path.exists(p):
    n = 5_000_000
    s = 123456789
    with open(p, "wb") as f:
        for _ in range(0, n, 65536):
            chunk = bytearray(min(65536, n - _))
            for j in range(len(chunk)):
                s = (1103515245 * s + 12345) & 0x7fffffff
                chunk[j] = s & 0xff
            f.write(chunk)
PY

# Range-capable fixture server on :18767 (python -m http.server does not honour
# Range, so we serve a tiny handler that does).
cat > "$TMP/range_server.py" <<'PY'
import http.server, socketserver, os, re
ROOT = os.path.join(os.getcwd(), "macos/Tests/fixtures-http")
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        path = os.path.join(ROOT, self.path.lstrip("/"))
        if not os.path.isfile(path):
            self.send_error(404); return
        size = os.path.getsize(path)
        rng = self.headers.get("Range")
        if rng:
            m = re.match(r"bytes=(\d+)-(\d*)", rng)
            start = int(m.group(1)); end = size - 1
            if m.group(2): end = min(int(m.group(2)), size - 1)
            with open(path, "rb") as f:
                f.seek(start); data = f.read(end - start + 1)
            self.send_response(206)
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Length", str(end - start + 1))
            self.end_headers(); self.wfile.write(data)
        else:
            with open(path, "rb") as f: data = f.read()
            self.send_response(200)
            self.send_header("Accept-Ranges", "bytes")
            self.send_header("Content-Length", str(size))
            self.end_headers(); self.wfile.write(data)
    def do_POST(self):
        # A form that answers with the file (the browser hand-off replays it).
        length = int(self.headers.get("Content-Length") or 0)
        self.rfile.read(length)
        path = os.path.join(ROOT, "big.bin")
        with open(path, "rb") as f:
            data = f.read()
        self.send_response(200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)
    def log_message(self, *a): pass
socketserver.TCPServer.allow_reuse_address = True
with socketserver.TCPServer(("127.0.0.1", 18767), H) as s:
    s.serve_forever()
PY
python3 "$TMP/range_server.py" > "$TMP/range_server.log" 2>&1 &
SERVER3_PID=$!
for _ in $(seq 1 50); do
    if curl -sf -o /dev/null http://127.0.0.1:18767/big.bin; then break; fi
    python3 -c 'import time; time.sleep(0.1)'
done
swiftc -framework SystemConfiguration -framework JavaScriptCore -o "$TMP/nativehttp" macos/Tests/NativeHTTPTests/main.swift \
    "${MODELS[@]}" macos/Sources/Siphon/Engines/Engine.swift \
    macos/Sources/Siphon/Managers/SpeedLimitController.swift \
    "${HTTP_EXTRA[@]}"
"$TMP/nativehttp"
kill "$SERVER3_PID" 2>/dev/null || true

echo "== [11/34] native eD2K transport (real wire protocol E2E) =="
# Deterministic multi-block fixture (>2 x 180 KiB + short tail); both the Swift
# test and the independent Python peer read the same file.
FIXTURE=macos/Tests/fixtures-ed2k/fixture.bin
mkdir -p macos/Tests/fixtures-ed2k
if [[ ! -f "$FIXTURE" ]]; then
    python3 - "$FIXTURE" <<'PY'
import sys
seed = 0x9E3779B97F4A7C15
size = 180*1024*2 + 12345
with open(sys.argv[1], "wb") as f:
    for _ in range(size):
        seed = (seed * 6364136223846793005 + 1442695040888963407) & 0xFFFFFFFFFFFFFFFF
        f.write(bytes([(seed >> 33) & 0xFF]))
PY
fi
python3 macos/Tests/fixtures-ed2k/ed2k_peer.py "$FIXTURE" 18770 > "$TMP/ed2k_peer.log" 2>&1 &
ED2K_PID=$!
for _ in $(seq 1 50); do
    if python3 -c "import socket,sys; s=socket.socket(); sys.exit(0 if s.connect_ex(('127.0.0.1',18770))==0 else 1)" 2>/dev/null; then break; fi
    python3 -c 'import time; time.sleep(0.1)'
done
swiftc -o "$TMP/ed2knative" macos/Tests/ED2KNativeTests/main.swift \
    macos/Sources/Siphon/Models/*.swift \
    macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift \
    macos/Sources/Siphon/Engines/Engine.swift \
    macos/Sources/Siphon/Managers/SpeedLimitController.swift \
    macos/Sources/Siphon/Engines/Shared/NetFailure.swift \
    macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift \
    macos/Sources/Siphon/Engines/ED2K/*.swift
"$TMP/ed2knative"
kill "$ED2K_PID" 2>/dev/null || true

echo "== [12/34] LocalEngine + CurlEngine transport smoke =="
( cd macos/Tests/fixtures-http && exec python3 -m http.server 18773 --bind 127.0.0.1 ) \
    > "$TMP/server4.log" 2>&1 &
SERVER4_PID=$!
for _ in $(seq 1 50); do
    if curl -sf -o /dev/null http://127.0.0.1:18773/big.bin; then break; fi
    python3 -c 'import time; time.sleep(0.1)'
done
SMOKE=(macos/Sources/Siphon/Engines/Engine.swift
       "${MODELS[@]}"
       macos/Sources/Siphon/Protocols/NetRC.swift
       macos/Sources/Siphon/Protocols/S3Signer.swift
       macos/Sources/Siphon/Protocols/ProtocolSettings.swift
       macos/Sources/Siphon/Protocols/DNSConfig.swift
       macos/Sources/Siphon/Protocols/ProxyRouter.swift
       macos/Sources/Siphon/Protocols/PACResolver.swift
       "${KEYCHAIN[@]}"
       macos/Sources/Siphon/Engines/Shared/ExternalRunner.swift
       macos/Sources/Siphon/Engines/Shared/CompletionSizePolicy.swift
       macos/Sources/Siphon/Managers/SpeedLimitController.swift
       macos/Sources/Siphon/Engines/Local/LocalEngine.swift
       macos/Sources/Siphon/Engines/External/CurlEngine.swift)
swiftc -framework Network -framework SystemConfiguration -framework JavaScriptCore \
    -o "$TMP/smoke" macos/Tests/TransferSmokeTests/main.swift "${SMOKE[@]}"
"$TMP/smoke"
kill "$SERVER4_PID" 2>/dev/null || true

echo "== [13/34] Info.plist scheme registration matches URISchemes.registered =="
python3 - <<'PY'
import plistlib, re, sys
p = plistlib.load(open('macos/Resources/Info.plist', 'rb'))
plist_schemes = sorted({s for e in p['CFBundleURLTypes'] for s in e['CFBundleURLSchemes']})
src = open('macos/Sources/Siphon/Models/Protocols.swift').read()
m = re.search(r'public static let registered: \[String\] = \[(.*?)\]', src, re.S)
if not m:
    sys.exit('URISchemes.registered not found in Protocols.swift')
swift_schemes = sorted(set(re.findall(r'"([a-z0-9]+)"', m.group(1))))
missing_in_plist = set(swift_schemes) - set(plist_schemes)
missing_in_swift = set(plist_schemes) - set(swift_schemes)
if missing_in_plist or missing_in_swift:
    sys.exit(f'scheme mismatch: plist-only={sorted(missing_in_swift)} '
             f'swift-only={sorted(missing_in_plist)}')
print(f'OK  {len(swift_schemes)} schemes registered in both Info.plist and URISchemes.registered')
PY

echo "== [14/34] native HTTP resume suite (.part publish, ETag pinning, checksum) =="
swiftc -framework SystemConfiguration -framework JavaScriptCore -o "$TMP/resume" macos/Tests/NativeHTTPResumeTests/main.swift \
    "${MODELS[@]}" macos/Sources/Siphon/Engines/Engine.swift \
    macos/Sources/Siphon/Managers/SpeedLimitController.swift \
    "${HTTP_EXTRA[@]}"
"$TMP/resume"

echo "== [15/34] yt-dlp resolver (stub binary, offline) =="
swiftc -framework SystemConfiguration -framework JavaScriptCore \
    -o "$TMP/ytdlp" macos/Tests/YtDlpTests/main.swift \
    macos/Sources/Siphon/Protocols/YtDlpResolver.swift \
    macos/Sources/Siphon/Protocols/ProxyRouter.swift \
    macos/Sources/Siphon/Protocols/PACResolver.swift \
    "${KEYCHAIN[@]}" \
    macos/Sources/Siphon/Engines/Shared/ExternalRunner.swift "${MODELS[@]}"
"$TMP/ytdlp"

echo "== [16/34] JavaScriptCore plugin host (sandbox + CRLF guard) =="
swiftc -framework JavaScriptCore -o "$TMP/plugins" \
    macos/Tests/PluginHostTests/main.swift macos/Sources/Siphon/Plugins/PluginHost*.swift
"$TMP/plugins"

echo "== [17/34] RSS/Atom feed parsing + guid diffing (loopback) =="
swiftc -framework Network -o "$TMP/feeds" \
    macos/Tests/RSSFeedTests/main.swift macos/Sources/Siphon/RSS/FeedManager.swift
"$TMP/feeds"

echo "== [18/34] FTP directory listing (MLSD/LIST/NLST parser) =="
swiftc -framework SystemConfiguration -framework JavaScriptCore \
    -o "$TMP/ftplist" macos/Tests/FTPListerTests/main.swift \
    macos/Sources/Siphon/Models/*.swift \
    macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift \
    macos/Sources/Siphon/Protocols/FTPDirectoryLister.swift \
    macos/Sources/Siphon/Protocols/ProtocolSettings.swift \
    macos/Sources/Siphon/Protocols/ProxyRouter.swift \
    macos/Sources/Siphon/Protocols/PACResolver.swift \
    "${KEYCHAIN[@]}" \
    macos/Sources/Siphon/Protocols/S3Signer.swift \
    macos/Sources/Siphon/Engines/Shared/ExternalRunner.swift
"$TMP/ftplist"

echo "== [19/34] turtle three-tier limiter (off/on/auto window fold) =="
swiftc -framework AppKit -o "$TMP/turtle" macos/Tests/TurtleTests/main.swift \
    macos/Sources/Siphon/Managers/TaskPolicy.swift
"$TMP/turtle"

echo "== [20/34] per-task token-bucket throttler =="
swiftc -framework SystemConfiguration -framework JavaScriptCore -parse-as-library -o "$TMP/throttle" macos/Tests/ThrottlerTests/main.swift \
    "${MODELS[@]}" macos/Sources/Siphon/Engines/Engine.swift \
    macos/Sources/Siphon/Managers/SpeedLimitController.swift \
    "${HTTP_EXTRA[@]}"
"$TMP/throttle"

echo "== [21/34] PAC resolver (parse + JavaScriptCore evaluation) =="
swiftc -framework JavaScriptCore -o "$TMP/pac" \
    macos/Tests/PACResolverTests/main.swift macos/Sources/Siphon/Protocols/PACResolver.swift
"$TMP/pac"

echo "== [22/34] MCP JSON-RPC + webhook payload =="
swiftc -framework Network -o "$TMP/mcp" \
    macos/Tests/MCPTests/main.swift \
    macos/Sources/Siphon/BrowserExtension/MCPServer.swift \
    macos/Sources/Siphon/Managers/DownloadStore/Control/Aria2CompatMapping.swift \
    macos/Sources/Siphon/Managers/WebhookManager.swift \
    macos/Sources/Siphon/Managers/WebhookPolicy.swift \
    "${KEYCHAIN[@]}"
"$TMP/mcp"

echo "== [23/34] loopback API token (REST + MCP auth, no CORS) =="
swiftc -framework Network -o "$TMP/localauth" \
    macos/Tests/LocalAuthTests/main.swift \
    macos/Sources/Siphon/BrowserExtension/NativeMessagingServer.swift macos/Sources/Siphon/BrowserExtension/NativeMessagingServer+*.swift \
    macos/Sources/Siphon/BrowserExtension/AutomationIdempotency.swift \
    macos/Sources/Siphon/Automation/AutomationError.swift \
    macos/Sources/Siphon/BrowserExtension/NativeMessagingHostInstaller*.swift \
    macos/Sources/Siphon/BrowserExtension/MCPServer.swift \
    macos/Sources/Siphon/MDM/ProductIdentity.swift \
    macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift \
    "${KEYCHAIN[@]}"
"$TMP/localauth"

echo "== [24/34] credential scoping (site/origin filter, redirect guard, segment assembler) =="
# The fixtures bind fixed ports (18891/18892). A run that was interrupted leaves
# an echo_server orphaned, and the next run then fails with "fixture servers
# unreachable" for no code reason — reap them first.
pkill -f "fixtures-credscope/echo_server.py" 2>/dev/null || true
swiftc -parse-as-library -o "$TMP/credscope" macos/Tests/CredentialScopeTests/main.swift \
    "${MODELS[@]}" "${SHARED[@]}"
"$TMP/credscope"

echo "== [25/34] Metalink v3/v4 + WebDAV PROPFIND parsers (offline) =="
swiftc -o "$TMP/metalink" macos/Tests/MetalinkTests/main.swift macos/Sources/Siphon/Protocols/MetalinkParser.swift
"$TMP/metalink"
swiftc -o "$TMP/webdav" macos/Tests/WebDAVTests/main.swift macos/Sources/Siphon/Protocols/WebDAVLister.swift
"$TMP/webdav"

echo "== [26/34] self-update feed parsing + version compare + SHA-256 (offline) =="
swiftc -framework AppKit -o "$TMP/updater" macos/Tests/UpdateCheckerTests/main.swift \
    macos/Sources/Siphon/Managers/UpdateChecker.swift macos/Sources/Siphon/Managers/UpdateChecker+*.swift
"$TMP/updater"
# "Check for updates" is a working button out of the box: the default source is
# the project's GitHub Releases, not an empty feed the user has to fill in.
grep -Fq 'https://api.github.com/repos/\(githubRepo)/releases/latest' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq '            return .github' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq 'let info = Self.parseGitHubRelease(data)' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq 'nonisolated public static func parseGitHubRelease' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
# A GitHub release is authorised by the asset digest plus the staged-bundle
# checks; only a custom feed additionally needs the Ed25519 signature.
grep -Fq 'if info.origin == .github { break }' macos/Sources/Siphon/Managers/UpdateChecker+Install.swift
grep -Fq '此版本未提供校验值，已打开 GitHub 下载页面' macos/Sources/Siphon/Managers/UpdateChecker+Install.swift
grep -Fq 'if sourceChoice == .feed {' macos/Sources/Siphon/Views/SettingsAboutView.swift
# A rate-limited API must still report a version: the Atom feed has no quota.
grep -Fq 'https://github.com/\(githubRepo)/releases.atom' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq 'nonisolated public static func parseGitHubAtom' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'await checkGitHubAtom()' macos/Sources/Siphon/Managers/UpdateChecker.swift
# A tag is only a version when it is dotted-numeric. `releases.atom` is ordered
# by ref creation and carries plain tags too, so the branch-archive tag
# `archive/windows-native` led the feed and macOS announced it as "新版本
# archive%2Fwindows-native" — a Windows ref shown as a macOS update. The feed is
# scanned entry by entry now; taking the first `/releases/tag/` hit is the bug.
grep -Fq 'nonisolated public static func versionFromTag' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'let version = versionFromTag(tag) else { return nil }' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'for entry in atomEntries(in: text)' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'let version = versionFromTag(rawTag) else { continue }' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
! grep -Fq 'let tagStart = text.range(of: marker)' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
# A release that ships one package per platform must resolve to the macOS one,
# not to a sibling Windows/Linux archive.
grep -Fq 'guard !isForeignPackage(name) else { return nil }' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
# Zero-quota discovery: the REST API allows 60 requests/hour/IP and this machine
# can burn that budget without Siphon asking anything, so the update check must
# read the public pages (Atom for the tag + notes, expanded_assets for the
# package URL and its sha256) before touching the API.
grep -Fq 'nonisolated static func expandedAssetsURL' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'nonisolated static func parseExpandedAssets' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'nonisolated static func preferredAsset' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'releases/expanded_assets/' macos/Sources/Siphon/Managers/UpdateChecker+VersionRules.swift
grep -Fq 'private func loadGitHubAtom() async -> Bool' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq 'if await loadGitHubAtom() { return }' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq 'private func loadGitHubAsset(tag: String) async -> ReleaseAsset?' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq 'If-None-Match' macos/Sources/Siphon/Managers/UpdateChecker.swift
grep -Fq 'case 304:' macos/Sources/Siphon/Managers/UpdateChecker.swift
# The install must not move the running bundle out from under the process:
# a detached helper waits for the PID, then ditto/mv/open (and rolls back if the
# swap fails halfway). Replacing `.dmg`-only releases needs hdiutil too.
grep -Fq 'nonisolated static func launchInstaller' macos/Sources/Siphon/Managers/UpdateChecker+Install.swift
grep -Fq 'nonisolated static func stagingDirectory' macos/Sources/Siphon/Managers/UpdateChecker+Install.swift
grep -Fq 'nonisolated static func unpack(_ package: URL, into dir: URL)' macos/Sources/Siphon/Managers/UpdateChecker+Install.swift
grep -Fq 'hdiutil' macos/Sources/Siphon/Managers/UpdateChecker+Install.swift
! grep -Fq 'try FileManager.default.moveItem(at: current, to: backup)' macos/Sources/Siphon/Managers/UpdateChecker+Install.swift

echo "== [26b/34] i18n placeholder substitution (crash regression) =="
# `t("… %@ …", someInt)` used to hand the number to String(format:) as an object
# pointer; CoreFoundation dereferenced it (0x64 for 100) and the 语言与外观 page
# died with EXC_BAD_ACCESS inside SwiftUI's body evaluation. Arguments are
# stringified before substitution now, and no catalog key uses %d / %f.
swiftc -o "$TMP/i18n" macos/Tests/I18nTests/main.swift \
    macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift
"$TMP/i18n"
grep -Fq 'static func fill(_ format: String, with args: [String]) -> String' macos/Sources/Siphon/MDM/I18n.swift
! grep -Fq 'return String(format: value, arguments: args)' macos/Sources/Siphon/MDM/I18n.swift

echo "== [26c/34] settings switches are observable, one switch style =="
# A `Binding(get:set:)` that only reads/writes `UserDefaults` cannot notify
# SwiftUI, so the control keeps its old picture after a click — exactly how
# 「智能识别（仅下载类链接）」and「解析视频站链接为直链」ended up looking dead.
# Settings views must go through @AppStorage / @State / an @Observable store.
! grep -rFq 'get: { UserDefaults' macos/Sources/Siphon/Views
grep -Fq 'public var clipboardSmartDetection' \
    macos/Sources/Siphon/Managers/DownloadStore/DownloadStore.swift
grep -Fq 'store.setClipboardSmartDetection($0)' \
    macos/Sources/Siphon/Views/MDM/MDMOptionsView+Browser.swift
grep -Fq '@AppStorage(PreferenceKey.ytdlp)' \
    macos/Sources/Siphon/Views/MDM/MDMOptionsView+Browser.swift
grep -Fq 'Picker("捕获后行为", selection: $clipboardMode)' \
    macos/Sources/Siphon/Views/MDM/MDMOptionsView+Browser.swift
# macOS draws a bare `Toggle` as a checkbox; panes that added an explicit
# `.switch` therefore sat next to panes that did not inside one window.
grep -Fq '.toggleStyle(.switch)' macos/Sources/Siphon/Views/SettingsView.swift
# rar used to be listed as unsupported. macOS ships no decoder, but p7zip's
# `7z` reads both 7z and rar, so the two share one listing/extraction path and a
# missing decoder is reported as an install hint instead of a silent nil.
grep -Fq 'case .sevenZip, .rar:' macos/Sources/Siphon/Managers/ArchiveManager.swift
grep -Fq 'private func missingTool(for kind: ArchiveKind)' macos/Sources/Siphon/Managers/ArchiveManager.swift
grep -Fq 'brew install p7zip' macos/Sources/Siphon/Managers/ArchiveManager.swift
# Archive integrity verification + one-tap re-download must stay wired.
grep -q 'public func verify(_ archive: URL) -> VerifyResult' macos/Sources/Siphon/Managers/ArchiveManager+Verification.swift || {
    echo "archive integrity verification is missing" >&2; exit 1; }
grep -q 'static func verifyCommand(for kind: ArchiveKind' macos/Sources/Siphon/Managers/ArchiveManager+Verification.swift || {
    echo "archive verify command mapping is not testable" >&2; exit 1; }
grep -q 'ArchiveVerifySection' macos/Sources/Siphon/Views/TaskDetailView.swift || {
    echo "archive verify UI is not mounted on task detail" >&2; exit 1; }
grep -q 'store.add(urlString: task.source.absoluteString' macos/Sources/Siphon/Views/TaskDetailView+ArchiveVerify.swift || {
    echo "re-download does not resubmit the original source" >&2; exit 1; }
# Re-download must pin the folder the original landed in. Going through the
# save-to / category resolution again either nests 视频/视频 or drops the file
# into the default download directory.
grep -q 'exactDirectory: task.destination.deletingLastPathComponent()' macos/Sources/Siphon/Views/TaskDetailView+ArchiveVerify.swift || {
    echo "re-download does not reuse the original folder" >&2; exit 1; }
grep -q 'func taskDirectory(for fileName: String, base: URL?, category: String?,' macos/Sources/Siphon/Managers/DownloadStore/DownloadStore+Destination.swift || {
    echo "exact-directory bypass for re-download is missing" >&2; exit 1; }
# One archive status line for both features: an extraction failure used to be
# rendered inside 「完成后处理命令」, where it read as a command problem.
python3 - <<'PY'
import io, sys
page = io.open("macos/Sources/Siphon/Views/MDM/MDMOptionsView+Archives.swift",
               encoding="utf-8").read()
start = page.index("struct MDMArchivesPage")
end = page.find("\nstruct ", start + 10)
body = page[start:] if end < 0 else page[start:end]
status = body.find("Text(archiveStatus)")
command_section = body.find('Section(MDMI18n.t("完成后处理命令"))')
if status < 0 or command_section < 0 or status > command_section:
    sys.exit("FAIL  archive status is not shown above the post-process section")
PY
# aria2 has no RPC for renaming a file inside a torrent, so the operation must
# not be advertised anywhere: it used to exist in CLI usage, the REST router,
# the OpenAPI document and the automation schema, and every call failed.
if grep -q 'torrent-rename\|torrentRename\|/torrent/rename\|renameFile' \
     macos/Sources/SiphonCLI/SiphonCLI.swift \
     macos/Sources/Siphon/Managers/DownloadStore/Control/RESTRouter.swift \
     macos/Sources/Siphon/Managers/DownloadStore/Control/OpenAPIDocument.swift \
     macos/Sources/Siphon/Automation/AutomationSchema.swift \
     macos/Sources/Siphon/Engines/Torrent/TorrentBackend.swift; then
    echo "torrent-rename is advertised again but every backend call fails" >&2; exit 1
fi
# The other helpers have no checksummed standalone build; the honest one-tap
# path is a fixed Homebrew command the user reviews in Terminal.
grep -q 'static func homebrewPath()' macos/Sources/Siphon/Managers/ExternalTools.swift || {
    echo "Homebrew detection for helper install is missing" >&2; exit 1; }
grep -q 'openHomebrewInstall(for tool: ExternalTool)' macos/Sources/Siphon/Managers/ExternalTools.swift || {
    echo "Homebrew install handoff is missing" >&2; exit 1; }
grep -q '在终端安装' macos/Sources/Siphon/Views/SettingsIntegrationView+Tools.swift || {
    echo "Terminal install button is not mounted" >&2; exit 1; }
! grep -Fq 'rar 暂不支持' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift macos/Sources/Siphon/Views/MDM/MDMOptionsView+Archives.swift macos/Sources/Siphon/Views/SettingsIntegrationView+Advanced.swift

# Wiring guards (2026-12-13 audit). Each one pins a path that used to have a
# backend implementation with no caller, or a control that persisted nothing.
# 1) The event log appends + fsyncs on a utility queue, not on @MainActor, and
#    the quit hook drains it so the last state change reaches disk.
grep -q 'ioQueue.async' macos/Sources/Siphon/Managers/TaskEventLog.swift || {
    echo "event log writes are back on the calling (main) actor" >&2; exit 1; }
grep -q 'TaskEventLog.shared.flush()' macos/Sources/Siphon/AppDelegate.swift || {
    echo "event log is not flushed at quit" >&2; exit 1; }
# 2) Router mappings created by the port-mapping button must be removed at quit,
#    otherwise the forwarding rule outlives the process.
grep -q 'PortMapper.shared.unmapAll()' macos/Sources/Siphon/AppDelegate.swift || {
    echo "UPnP/NAT-PMP mappings are never removed" >&2; exit 1; }
# 3) ⌘A: the menu posts, the list applies it to the rows it is showing.
grep -q 'mdmSelectAll' macos/Sources/Siphon/SiphonApp.swift || {
    echo "Select All menu command is missing" >&2; exit 1; }
grep -Fq 'store.selectAll(visible.map(\.id))' macos/Sources/Siphon/Views/TaskListView.swift || {
    echo "Select All does not respect the active filter" >&2; exit 1; }
# 4) Notification switch: one preference, one home. It used to be exposed on
#    three pages (integration tab, downloads, sounds) with three copies that
#    disagreed until the window was reopened; 声音页 is the only owner now.
[[ $(grep -rl '@AppStorage("Siphon.notificationsEnabled")' \
      macos/Sources/Siphon/Views | wc -l | tr -d ' ') -eq 1 ]] || {
    echo "notification switch is exposed on more than one page" >&2; exit 1; }
grep -q '@AppStorage("Siphon.notificationsEnabled")' \
    macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift || {
    echo "notification switch left the sounds page" >&2; exit 1; }
! grep -rq 'set(.*forKey: "Siphon.notificationsEnabled")' macos/Sources/Siphon/Views || {
    echo "a view still writes the notification pref by hand" >&2; exit 1; }
# 5) Global seeding upload cap: UI → store → aria2, and re-applied after restart
#    (aria2 keeps its own config, so an in-memory value is lost on relaunch).
grep -q 'applyGlobalUploadLimit' macos/Sources/Siphon/Views/SettingsSpeedView.swift || {
    echo "seeding upload cap has no UI" >&2; exit 1; }
grep -q 'setGlobalUploadLimit(upload == 0 ? nil : upload)' \
    macos/Sources/Siphon/Managers/DownloadStore/DownloadStore+Lifecycle.swift || {
    echo "seeding upload cap is not re-applied after an aria2 restart" >&2; exit 1; }
# 6) aria2 has no RPC for blocklist reloading; the protocol must not advertise it
#    again (same rule that retired per-file rename).
! grep -q 'reloadBlocklist\|supportsBlocklist' macos/Sources/Siphon/Engines/Torrent/*.swift || {
    echo "torrent backend advertises a blocklist API aria2 cannot implement" >&2; exit 1; }
# 7) A disabled switch is not a feature. `.constant(false)` toggles told users a
#    capability existed and was off; the caption-only form is the honest one.
! grep -rq 'isOn: .constant(' macos/Sources/Siphon/Views || {
    echo "a view still renders a permanently disabled switch" >&2; exit 1; }
# 8) Convenience APIs with no caller are deleted, not kept "for later".
! grep -rq 'isKnownSite\|extractURLs(from\|refreshHostStatus\|func hashOfFile\|HostStatus' \
    macos/Sources macos/Tests || {
    echo "a dead convenience API came back without a caller" >&2; exit 1; }
# 9) Dead-code sweep (fourth pass): whole types and view modifiers that nothing
#    referenced. Keep the list to names unique enough that a hit is a real
#    regression rather than an unrelated identifier. Two of them were duplicate
#    tables for facts that already had one owner (MDMMetrics vs theme.scaled,
#    AutoCategorizer vs CategoryStore builtins), which is how they drifted.
! grep -rqE 'MDMMetrics|MDMQueue|AutoCategorizer|UnavailableED2KBackend|MDMCaptureKeysSheet|glassPill|glassCircle|glassMorphID|glassMorphTransition|softScrollTopEdge|executeIdempotent|TaskIDCommand|usesCardLayout|performedWrites|rampInterval|func dwordTag' \
    macos/Sources macos/Tests || {
    echo "a type or helper deleted for having no caller came back" >&2; exit 1; }
# 10) Settings scaling must stay the single scaled() path (the removed metrics
#     table returned constants nobody read).
grep -q 'theme.scaled(' macos/Sources/Siphon/Views/TaskTableView+Coordinator+Appearance.swift || {
    echo "table metrics no longer come from MDMThemeStore.scaled" >&2; exit 1; }
# 11) The derived index is resynced from the authoritative snapshot at launch,
#     otherwise rows from a crashed session survive and the corruption-recovery
#     path hands them back as phantom tasks.
grep -q 'taskIndex.rebuild(from: records)' \
    macos/Sources/Siphon/Managers/DownloadStore/DownloadStore+Persistence.swift || {
    echo "task index is not resynced from the snapshot at launch" >&2; exit 1; }
# 12) One error vocabulary. Every failure body carries a `code`, and both the
#     code and the status line come from `AutomationError` — 401/403 used to
#     ship `{"ok":false,"error":…}` with no code, and every `not_found` /
#     `conflict` answer was labelled `400 Bad Request`.
grep -Fq 'func reject(_ error: AutomationError' \
    macos/Sources/Siphon/BrowserExtension/NativeMessagingServer+Helpers.swift || {
    echo "transport no longer builds rejections from AutomationError" >&2; exit 1; }
! grep -q 'http("4' macos/Sources/Siphon/BrowserExtension/NativeMessagingServer+HTTPProtocol.swift || {
    echo "a hand-written 4xx status line came back (use reject(_:reason:))" >&2; exit 1; }
! grep -q 'fail("' macos/Sources/Siphon/Managers/DownloadStore/Control/RESTRouter.swift || {
    echo "REST error codes are string literals again instead of AutomationError.code" >&2; exit 1; }
grep -Fq 'statusLine(forBody: text)' \
    macos/Sources/Siphon/BrowserExtension/NativeMessagingServer+HTTPProtocol.swift || {
    echo "handler bodies no longer decide their own status line" >&2; exit 1; }
# 13) Bundle resources belong in Contents/Resources — `Bundle.main.url(forResource:)`,
#     the i18n loader and `CFBundleIconFile` all read there. The repo restructure
#     rewrote these destinations to Contents/macos/Resources, which failed the
#     assembly step of every build.
! grep -q 'CONTENTS/macos' scripts/build-app.sh || {
    echo "build-app.sh copies bundle resources under Contents/macos again" >&2; exit 1; }

# Translation coverage is per-language state, not a global claim: each TSV
# carries `# status=`, and the picker tags the unchecked ones.
grep -Fq 'static func parseStatus(at url: URL)' macos/Sources/Siphon/MDM/I18n.swift
grep -Fq '# status=' macos/Resources/i18n/*.tsv
grep -Fq 'machineTranslatedSuffix' macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'MDMI18n.reviewedCount' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift

# Speed limits must actually reach the engine that runs the transfer. Three
# silent gaps are regression-guarded here: curl relaunched its process on every
# `reapplyTaskCaps` (throwing away progress) and ignored global-cap changes;
# mounted NFS copied with `FileManager.copyItem` (one kernel copy, no pacing at
# all); gallery-dl was wired to nothing, not even the global cap.
grep -Fq 'guard appliedLimit[id] != want else { return }' macos/Sources/Siphon/Engines/External/CurlEngine.swift
grep -Fq 'for id in Array(tasks.keys) { await applyLimitChange(id) }' macos/Sources/Siphon/Engines/External/CurlEngine.swift
grep -Fq 'public func setTaskSpeedLimit' macos/Sources/Siphon/Engines/External/SystemTransferEngine.swift
grep -Fq 'try await copyThrottled(from: source' macos/Sources/Siphon/Engines/External/SystemTransferEngine.swift
grep -Fq 'PerTaskSpeedLimitController.shared.consume(taskID, data.count)' macos/Sources/Siphon/Engines/External/SystemTransferEngine.swift
! grep -Fq 'fm.copyItem(at: source' macos/Sources/Siphon/Engines/External/SystemTransferEngine.swift
grep -Fq 'args += ["--limit-rate"' macos/Sources/Siphon/Engines/Gallery/GalleryDlEngine.swift
grep -Fq 'public func setGlobalSpeedLimit' macos/Sources/Siphon/Engines/Gallery/GalleryDlEngine.swift
grep -Fq '.globalLimit: ["http"' macos/Sources/Siphon/Engines/Engine.swift
grep -Fq '"gallery-dl", "system"]' macos/Sources/Siphon/Engines/Engine.swift
! grep -Fq 'gallery-dl、eD2K 与系统传输暂不支持' macos/Sources/Siphon/Engines/Engine.swift

# The store archive must keep manifest.json at the root and never ship the Firefox
# manifest or the signing key; the store docs carry the permission justifications
# the dashboard asks for verbatim.
[[ -x scripts/pack-store.sh ]] || { echo "pack-store.sh missing" >&2; exit 1; }
grep -Fq 'manifest.json must be at the archive root' scripts/pack-store.sh
grep -Fq -- "manifest-firefox.json" scripts/pack-store.sh
grep -Fq -- "*.pem" scripts/pack-store.sh
[[ -f docs/EXTENSION-STORE.md && -f docs/PRIVACY.md ]] || { echo "store docs missing" >&2; exit 1; }
grep -Fq 'https://github.com/XINKEJU/Siphon/blob/main/docs/PRIVACY.md' docs/EXTENSION-STORE.md
grep -Fq '[docs/EXTENSION-STORE.md](docs/EXTENSION-STORE.md)' README.md

# curl-impersonate is deliberately not bundled: when the installed yt-dlp has its
# curl_cffi bridge, the TLS fingerprint comes from there (`--impersonate`), and a
# blocked site is retried once before the real error is reported.
grep -Fq 'public static func impersonationTarget' macos/Sources/Siphon/Protocols/YtDlpResolver.swift
grep -Fq -- '["--impersonate", target' macos/Sources/Siphon/Protocols/YtDlpResolver.swift
grep -Fq 'static func looksBlocked' macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift
grep -Fq 'impersonated.insert(task.id)' macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift

echo "== [27/34] netrc parsing + host lookup (offline) =="
swiftc -o "$TMP/netrc" macos/Tests/NetRCTests/main.swift macos/Sources/Siphon/Protocols/NetRC.swift
"$TMP/netrc"

echo "== [28/34] streaming preview server (Range + live watermark) =="
swiftc -framework Network -framework Security -o "$TMP/preview" \
    macos/Tests/PreviewServerTests/main.swift \
    macos/Sources/Siphon/Managers/PreviewRegistry.swift macos/Sources/Siphon/Managers/PreviewServer.swift macos/Sources/Siphon/Managers/PreviewServer+*.swift
"$TMP/preview"

echo "== [29/34] native messaging framing (4-byte LE length + caps) =="
swiftc -o "$TMP/nmframing" macos/Tests/NMFramingTests/main.swift \
    macos/Sources/SiphonBridge/NativeMessagingFraming.swift
"$TMP/nmframing"

echo "== [30/34] MDXP JSON-RPC bridge (dispatch + error codes) =="
swiftc -o "$TMP/mdxp" macos/Tests/MDXPBridgeTests/main.swift \
    macos/Sources/Siphon/Managers/MDXPBridge.swift
"$TMP/mdxp"

# Heavy and GUI-dependent: launches the real app, SIGKILLs it mid-download and
# relaunches it. Opt-in so the normal suite stays headless.
if [[ "${SIPHON_GUI_RESTART_E2E:-0}" == "1" ]]; then
    echo "== [opt] GUI restart E2E (A1 auto-resume) =="
    "$ROOT/scripts/verify-restart.sh"
fi

echo "== [31/34] archive safety (Zip Slip, symlinks, entry caps, name sanitizer) =="
python3 - "$TMP" <<'PY'
import sys, os, zipfile
root = sys.argv[1]
with zipfile.ZipFile(os.path.join(root, "traversal.zip"), "w") as z:
    z.writestr("../escaped.txt", "pwned")
    z.writestr("a.txt", "hello")
with zipfile.ZipFile(os.path.join(root, "symlink.zip"), "w") as z:
    info = zipfile.ZipInfo("evil-link")
    info.create_system = 3
    info.external_attr = (0o120777 << 16)
    z.writestr(info, "/etc/passwd")
    z.writestr("a.txt", "hello")
with zipfile.ZipFile(os.path.join(root, "clean.zip"), "w") as z:
    z.writestr("a.txt", "hello")
PY
swiftc -o "$TMP/archivesafety" macos/Tests/ArchiveSafetyTests/main.swift \
    macos/Sources/Siphon/Managers/ArchiveManager.swift \
    macos/Sources/Siphon/Managers/ArchiveManager+PostProcessing.swift \
    macos/Sources/Siphon/Managers/ArchiveManager+Verification.swift \
    macos/Sources/Siphon/Protocols/ContentDisposition.swift
"$TMP/archivesafety" "$TMP/traversal.zip" "$TMP/symlink.zip" "$TMP/clean.zip"

echo "== [32/34] checksum coverage + completion size policy (no silent completion) =="
swiftc -o "$TMP/checksumpolicy" macos/Tests/ChecksumPolicyTests/main.swift \
    macos/Sources/Siphon/Managers/ChecksumPolicy.swift \
    macos/Sources/Siphon/Engines/Shared/CompletionSizePolicy.swift
"$TMP/checksumpolicy"

echo "== [33/34] macOS integration model (Dock / menu bar / network / services / origin) =="
swiftc -o "$TMP/macintegration" macos/Tests/MacIntegrationTests/main.swift \
    macos/Sources/Siphon/Managers/MacIntegrationModel.swift
"$TMP/macintegration"

echo "== [34/34] release assets + source-list consistency =="
plutil -lint macos/Resources/Siphon.entitlements macos/Resources/SiphonHelper.entitlements >/dev/null
bash -n scripts/build-app.sh scripts/notarize.sh scripts/make-dmg.sh scripts/verify.sh
[[ -x scripts/notarize.sh ]] || { echo "notarize.sh is not executable" >&2; exit 1; }
grep -q "SIPHON_SIGN_IDENTITY" scripts/build-app.sh
grep -q "UpdateChecker.verifyStagedBundle" README.md
# Guard the regressions fixed in the last batch: a dead inspector toggle, a
# missing completion-size assertion, and a weak preview token.
grep -q '@AppStorage("Siphon.showInspector")' macos/Sources/Siphon/SiphonApp.swift
! grep -q 'showingInspector: .constant(false)' macos/Sources/Siphon/SiphonApp.swift
grep -q "CompletionSizePolicy" macos/Sources/Siphon/Engines/External/CurlEngine.swift
grep -q "CompletionSizePolicy" macos/Sources/Siphon/Engines/Local/LocalEngine.swift
grep -q "CompletionSizePolicy" macos/Sources/Siphon/Engines/External/SystemTransferEngine.swift
grep -q "SecRandomCopyBytes" macos/Sources/Siphon/Managers/PreviewServer.swift
grep -q "constantTimeEqual" macos/Sources/Siphon/Managers/PreviewServer.swift
[[ -f .github/workflows/verify.yml ]] || { echo "CI workflow missing" >&2; exit 1; }
grep -q "SIPHON_REQUIRE_ARIA2" .github/workflows/verify.yml
# A tag has to produce something the updater can install: the release workflow
# must upload the .zip (preferred by the updater), the .dmg and checksums, and
# it must not silently ship an adhoc build without saying so.
[[ -f .github/workflows/release.yml ]] || { echo "release workflow missing" >&2; exit 1; }
grep -q 'tags: \["v\*"\]' .github/workflows/release.yml
grep -q 'Siphon-$version.zip' .github/workflows/release.yml
grep -q 'checksums.txt' .github/workflows/release.yml
grep -q 'gh release create' .github/workflows/release.yml
grep -q 'notarytool submit' .github/workflows/release.yml
grep -q 'Gatekeeper will block' .github/workflows/release.yml
# The bundle ships aria2c (GPLv2+) plus relinked Homebrew dylibs, so the licence
# texts and a source pointer must travel with it. "We only call it as a
# subprocess" is not a substitute for shipping the text.
[[ -f macos/Resources/ThirdPartyNotices/aria2-COPYING.txt ]] || {
    echo "aria2 GPL text missing from macos/Resources/ThirdPartyNotices" >&2; exit 1; }
[[ -f macos/Resources/ThirdPartyNotices/OpenSSL-LICENSE.txt ]] || {
    echo "OpenSSL licence text missing from macos/Resources/ThirdPartyNotices" >&2; exit 1; }
grep -q "GPL-2.0" macos/Resources/ThirdPartyNotices/README.md
grep -q "github.com/aria2/aria2" macos/Resources/ThirdPartyNotices/README.md
grep -q "ThirdPartyNotices" scripts/build-app.sh
grep -q "Licenses/aria2-COPYING.txt" scripts/make-dmg.sh
# The CLI used to print a hard-coded version that drifted three releases behind
# the app; it must derive it from the bundle instead.
! grep -q 'Siphon CLI 0\.' macos/Sources/SiphonCLI/SiphonCLI.swift
grep -q 'CFBundleShortVersionString' macos/Sources/SiphonCLI/SiphonCLI.swift
# Archival files must stay under the ceiling; the post-processing half of
# ArchiveManager lives in its own file now.
awk 'END { if (NR > 500) { print FILENAME " is " NR " lines" > "/dev/stderr"; exit 1 } }' \
    macos/Sources/Siphon/Managers/ArchiveManager.swift
[[ -f macos/Sources/Siphon/Managers/ArchiveManager+PostProcessing.swift ]] || {
    echo "ArchiveManager post-processing file missing" >&2; exit 1; }
# Settings panes are split by feature, not accumulated in one giant file.
# The archives page used to push MDMOptionsView+Advanced.swift over the ceiling.
for f in macos/Sources/Siphon/Views/MDM/MDMOptionsView+*.swift \
         macos/Sources/Siphon/Views/SettingsIntegrationView+*.swift; do
    awk 'END { if (NR > 500) { print FILENAME " is " NR " lines" > "/dev/stderr"; exit 1 } }' "$f" || exit 1
done
[[ -f macos/Sources/Siphon/Views/MDM/MDMOptionsView+Archives.swift ]] || {
    echo "Archives settings slice missing" >&2; exit 1; }
# Optional helpers must keep a single detection/install surface. A dropped case
# here silently sends users back to a bare "brew install" hint with no version
# or override, which was the original onboarding gap.
ET=macos/Sources/Siphon/Managers/ExternalTools.swift
[[ -f "$ET" ]] || { echo "ExternalTools.swift missing" >&2; exit 1; }
for tool in ytdlp ffmpeg gallerydl sevenzip; do
    grep -q "case $tool" "$ET" || { echo "ExternalTool case $tool missing" >&2; exit 1; }
done
grep -q 'supportsDirectInstall' "$ET" || { echo "direct-install rule missing" >&2; exit 1; }
grep -q 'Siphon.toolPath' "$ET" || { echo "tool path override missing" >&2; exit 1; }
grep -q 'ExternalToolsSection()' macos/Sources/Siphon/Views/SettingsIntegrationView.swift || {
    echo "External tools settings section not mounted" >&2; exit 1; }
# The progress window used to hard-code an empty event stream and nil geo/RTT.
# Guard the three wires that replaced it: real state events, per-segment EWMA
# speed, and a visible events tab.
grep -q 'TaskEventLog.shared.record' \
    macos/Sources/Siphon/Managers/DownloadStore/DownloadStore+EngineCallbacks.swift || {
    echo "task event stream is not fed by state transitions" >&2; exit 1; }
! grep -q 'events = \[\]' macos/Sources/Siphon/MDM/ProductContract.swift || {
    echo "progress snapshot still hard-codes an empty event stream" >&2; exit 1; }
# Events must survive a restart: JSONL persistence + reopen hook.
grep -q 'task-events.jsonl' macos/Sources/Siphon/Managers/TaskEventLog.swift || {
    echo "task event log is not persisted" >&2; exit 1; }
grep -q 'init(directory: URL?)' macos/Sources/Siphon/Managers/TaskEventLog.swift || {
    echo "task event log has no testable storage hook" >&2; exit 1; }
grep -q 'speed: Int64(speeds' \
    macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift || {
    echo "segment speed is not exposed to the progress window" >&2; exit 1; }
grep -q '\.events: eventsTab' macos/Sources/Siphon/Views/MDM/MDMProgressPanel.swift || {
    echo "progress events tab missing" >&2; exit 1; }
# BT options used to exist only as runtime changeOption calls, so a torrent
# added after the user changed them still used the old defaults.
grep -q 'btSequentialByDefault' \
    macos/Sources/Siphon/Engines/Aria2/Aria2Engine+Options.swift || {
    echo "BT sequential default is not applied to new tasks" >&2; exit 1; }
grep -q 'btCheckIntegrityByDefault' \
    macos/Sources/Siphon/Engines/Aria2/Aria2Engine+Options.swift || {
    echo "BT integrity default is not applied to new tasks" >&2; exit 1; }
grep -q '新任务默认顺序下载' \
    macos/Sources/Siphon/Views/SettingsIntegrationView+Integrations.swift || {
    echo "BT defaults are not exposed in settings" >&2; exit 1; }
# Subtitles travel as a Siphon hand-off key and must never leak into headers.
grep -q 'Siphon.Subtitles' macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift || {
    echo "yt-dlp subtitle hand-off is missing" >&2; exit 1; }
grep -q 'hasPrefix("siphon.")' macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift || {
    echo "Siphon hand-off keys would be sent as HTTP headers" >&2; exit 1; }
grep -q 'Self.isHTTPHeaderOption(k)' macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift || {
    echo "yt-dlp header filter is not applied" >&2; exit 1; }
grep -q 'static func proxyValue' macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift || {
    echo "yt-dlp proxy hand-off parser is missing" >&2; exit 1; }
grep -q '\["--proxy", proxy\]' macos/Sources/Siphon/Engines/YtDlp/YtDlpEngine.swift || {
    echo "yt-dlp proxy is not passed as a CLI option" >&2; exit 1; }
grep -q 'subtitleChoice' macos/Sources/Siphon/Views/AddTaskView.swift || {
    echo "subtitle picker missing from Add Task" >&2; exit 1; }
# Default subtitles must be injected at the shared enqueue point so the browser
# button / CLI / REST inherit them, while an explicit empty string from Add Task
# still means "no subtitles" and is not overwritten by the global default.
grep -q 'static let defaultKey = "Siphon.defaultSubtitles"' macos/Sources/Siphon/Protocols/YtDlpResolver.swift || {
    echo "default subtitle preference key is missing" >&2; exit 1; }
grep -q 'SubtitleChoice.savedDefault.languages' macos/Sources/Siphon/Managers/DownloadStore/DownloadStore+AddTask.swift || {
    echo "default subtitles are not injected at enqueueMedias" >&2; exit 1; }
grep -q 'options\["Siphon.Subtitles"\] = subtitleChoice.languages ?? ""' macos/Sources/Siphon/Views/AddTaskView.swift || {
    echo "explicit no-subtitle choice would be overridden by the default" >&2; exit 1; }
grep -q 'Picker(MDMI18n.t("新任务默认字幕"), selection: $subtitleChoice)' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Browser.swift || {
    echo "default subtitle picker missing from settings" >&2; exit 1; }
# Hard-coded UI strings never reach the 90+ shipping catalogs. The ratchet lets
# the number fall but not grow: new user-visible text must go through MDMI18n.t.
python3 tools/i18n/audit.py --check
# Accessibility is a product requirement for a native macOS app, not a nicety:
# icon-only toolbar buttons and the task grid's cells must carry a name.
[[ $(grep -rho "accessibilityLabel" macos/Sources/Siphon/Views --include="*.swift" | wc -l) -ge 10 ]] || {
    echo "accessibility labels regressed (expected >= 10 in Views)" >&2; exit 1; }
grep -q "setAccessibilityLabel(column.title)" macos/Sources/Siphon/Views/TaskTableView+Coordinator+DataSource.swift
# aria2 compatibility + API discovery. AriaNg and friends need `/jsonrpc`; any
# client that reads OpenAPI must be told the truth about what exists.
grep -q 'path == "/jsonrpc"' macos/Sources/Siphon/BrowserExtension/NativeMessagingServer+HTTPProtocol.swift
grep -q "Aria2CompatRouter.handle" macos/Sources/Siphon/Managers/DownloadStore/Control/RESTRouter.swift
grep -q "system.multicall" macos/Sources/Siphon/Managers/DownloadStore/Control/Aria2CompatRouter.swift
grep -q "aria2.addUri" macos/Sources/Siphon/Managers/DownloadStore/Control/Aria2CompatRouter.swift
python3 - <<'PY'
import re, sys
doc = open("macos/Sources/Siphon/Managers/DownloadStore/Control/OpenAPIDocument.swift", encoding="utf-8").read()
router = open("macos/Sources/Siphon/Managers/DownloadStore/Control/RESTRouter.swift", encoding="utf-8").read()
paths = re.findall(r'path: "([^"]+)"', doc)
missing = [p for p in paths if p not in router and p.split("{")[0].rstrip("/") not in router]
if missing:
    sys.exit("FAIL  OpenAPI advertises paths the router does not answer: " + ", ".join(missing))
if '"openapi": "3.1.0"' not in doc:
    sys.exit("FAIL  OpenAPI document is not 3.1")
if '"bearerAuth"' not in doc:
    sys.exit("FAIL  OpenAPI document must declare the bearer scheme")
if '"/openapi.json"' not in router:
    sys.exit("FAIL  /openapi.json is not routed")
print(f"PASS  OpenAPI {len(paths)} paths all routed")
PY
# Browser capture: onCreated downloads must not be vetoed by an extension
# allow-list, failed hand-offs must be visible, and the popup must expose its
# own ID so the native-host whitelist can be configured correctly.
grep -q "item.totalBytes" macos/Resources/BrowserExtension/background.js
grep -q "showFailureNotification" macos/Resources/BrowserExtension/background.js
grep -q 'type: "diagnose"' macos/Resources/BrowserExtension/background.js
grep -q "chrome.runtime.id" macos/Resources/BrowserExtension/background.js
grep -q "browser_specific_settings" macos/Resources/BrowserExtension/manifest.json
grep -q "installedManifestSummary" macos/Sources/Siphon/Views/BrowserExtensionDiagnosticsView.swift macos/Sources/Siphon/BrowserExtension/NativeMessagingHostInstaller+Manifest.swift
# 连接记录与网关清单必须是可扫读的行，不能是塞进 Text 的原始多行字符串：
# 「浏览器：扩展 vX，最近 ISO 时间」和「vendor：origin \n → path」这种排障日记
# 普通人读不出「谁该更新」，原文只能走「复制诊断信息」。
grep -q "复制诊断信息" macos/Sources/Siphon/Views/BrowserExtensionDiagnosticsView.swift
grep -q "relative(record.seenAt)" macos/Sources/Siphon/Views/BrowserExtensionDiagnosticsView.swift
grep -q "installedManifestEntries()" macos/Sources/Siphon/Views/BrowserExtensionDiagnosticsView.swift
! grep -q "连接记录（含旧版扩展与已移除的浏览器）" macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
! grep -q "自动绑定扩展 ID，无需手动填写" macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
# Media sniffing must classify by Content-Type, not only by URL extension:
# manifests and media are served from addresses with no extension, and segments
# or byte ranges must never reach the list. Manifest probing and the yt-dlp
# page hand-off are the two ways a blob:/MSE player is still made downloadable.
grep -q "function classifyResponse" macos/Resources/BrowserExtension/background.js
grep -q "webRequest.onResponseStarted" macos/Resources/BrowserExtension/background.js
grep -q "function probeManifests" macos/Resources/BrowserExtension/background.js
grep -q "function sniffManifest" macos/Resources/BrowserExtension/background.js
grep -q "function videoHandoff" macos/Resources/BrowserExtension/background.js
grep -q 'BROWSER_VIDEO = "http://127.0.0.1:17801/browser/video"' macos/Resources/BrowserExtension/background.js
grep -q "SEGMENT_EXT" macos/Resources/BrowserExtension/background.js
! grep -Fq 'urls.filter(u => /\.(m3u8|mpd)' macos/Resources/BrowserExtension/background.js
grep -q "function videoPage" macos/Resources/BrowserExtension/page.js
grep -q "item.kind" macos/Resources/BrowserExtension/popup.js
# The video hand-off needs the app's capability flag: an older app would read
# `{video:true}` as a plain download and save the page's HTML.
grep -q '"videoIntent": true' macos/Sources/Siphon/BrowserExtension/BrowserCaptureRules.swift
grep -q "videoIntent !== true" macos/Resources/BrowserExtension/background.js
grep -q "mdmBrowserVideoAsync" macos/Sources/Siphon/MDM/StoreMDMBridge.swift
grep -q '"/browser/video"' macos/Sources/Siphon/BrowserExtension/NativeMessagingServer+HTTPProtocol.swift
grep -q '"/browser/video"' macos/Sources/Siphon/Managers/DownloadStore/Control/RESTRouter.swift
grep -q '"/browser/video"' macos/Sources/SiphonNM/main.swift
# A handler that throws must still answer: an unanswered message is exactly what
# made the floating button collapse into a generic "发送失败" with no lead.
grep -q "pageMediaHandoff" macos/Resources/BrowserExtension/background.js
grep -q 'why: "failed"' macos/Resources/BrowserExtension/background.js
grep -q "failure.why" macos/Resources/BrowserExtension/background.js
grep -q "page_btnReload" macos/Resources/BrowserExtension/page.js
grep -q "page_btnNotRunning" macos/Resources/BrowserExtension/page.js
grep -q "page_btnToken" macos/Resources/BrowserExtension/page.js
# Download popup: every new task must surface the compact NDM-style panel
# (speed / overall / per-segment), it must float without activating the app,
# and a new download must no longer raise the full main window.
grep -q "DownloadPopupController.shared.present" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q "nonactivatingPanel" macos/Sources/Siphon/Managers/DownloadPopupController.swift
grep -q "segmentSnapshot(for: taskID)" macos/Sources/Siphon/Views/DownloadPopupView*.swift
grep -q "DownloadPopupController.PrefKey.onDownload" macos/Sources/Siphon/Views/MDM/MDMOptionsView+Downloads.swift
! sed -n '/case "add":/,/case "pause":/p' macos/Sources/Siphon/AppDelegate.swift | grep -q "showMainWindow"
# The panel content must stay fully opaque: a transparent底板 lets the desktop
# bleed through and makes the compact window look like floating frosted glass.
grep -q "PopupSurface()" macos/Sources/Siphon/Views/DownloadPopupView*.swift
! grep -q "background(.bar" macos/Sources/Siphon/Views/DownloadPopupView*.swift
! grep -q "NSVisualEffectView" macos/Sources/Siphon/Views/DownloadPopupView*.swift
# Batch operations: selection is a set (⌘/⇧-click), the list exposes a bulk bar,
# the context menu acts on the whole selection, deletes are confirmed once for
# the group, and the 「任务」menu reuses the same store methods.
grep -q "public var selectedTaskIDs" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q "func deleteTasks" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q "func pauseTasks" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q "TaskTableRepresentable(" macos/Sources/Siphon/Views/TaskListView.swift
grep -q "private var batchBar" macos/Sources/Siphon/Views/TaskListView.swift
grep -q "func batchContextMenu(store:" macos/Sources/Siphon/Views/TaskTableView*.swift
grep -q "BatchSelectionPanel" macos/Sources/Siphon/Views/ContentView*.swift
# Main window must fill the window: HSplitView lays out at its subviews' ideal
# height (~135pt) on this toolchain and centres a thin strip, so the three-pane
# body uses an HStack inside a GeometryReader frame instead.
grep -q "GeometryReader { geo in" macos/Sources/Siphon/Views/ContentView*.swift
grep -q "var mainLayout: some View" macos/Sources/Siphon/Views/ContentView*.swift
grep -q "HStack(spacing: 0)" macos/Sources/Siphon/Views/ContentView*.swift
! grep -q "HSplitView {" macos/Sources/Siphon/Views/ContentView*.swift
grep -q "frame(minWidth: 700, maxWidth: .infinity, minHeight: 450, maxHeight: .infinity)" macos/Sources/Siphon/SiphonApp.swift
grep -q "windowResizability(.contentMinSize)" macos/Sources/Siphon/SiphonApp.swift
grep -q "MDMI18n.t(\"menu.pauseSelected\")" macos/Sources/Siphon/SiphonApp.swift
grep -q '"menu.pauseSelected": "暂停所选"' macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift
! grep -q "deleteCandidate" macos/Sources/Siphon/Views/TaskListView.swift
# Probe fail-fast: a TCP-level failure (dead manual proxy, refused connection)
# must surface as a task error instead of looping forever at "active 0 B".
grep -q "gotHTTPResponse" macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift
grep -q "代理不可用" macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift
# Single-instance lock must use flock: NSDistributedLock represents the lock as a
# directory, so a SIGKILLed instance left behind a "bad lock" that bricked every
# later launch — and deleting that directory would release a *live* peer's lock.
grep -q "flock(fd, LOCK_EX | LOCK_NB)" macos/Sources/Siphon/AppDelegate.swift
! grep -q "NSDistributedLock" macos/Sources/Siphon/AppDelegate.swift
# Self-generated secrets (REST token, aria2 RPC secret) must live in 0600
# files, not the keychain: every reinstall of an ad-hoc-signed build changes
# its CDHash, and the keychain ACL check would raise a modal prompt at launch.
# Reading migrated keychain items is forbidden — only the data-free existence
# probe (Keychain.hasSecret) may be used before deletion.
grep -q "LocalAuthBootstrap.read()" macos/Sources/Siphon/Managers/LocalAuthToken.swift
grep -q 'LocalAuthBootstrap.read(fileName: fileName)' macos/Sources/Siphon/Engines/Aria2/Aria2Bootstrap.swift
! grep -q "Keychain.secret" macos/Sources/Siphon/Managers/LocalAuthToken.swift
! grep -q "Keychain.secret" macos/Sources/Siphon/Engines/Aria2/Aria2Bootstrap.swift
# ---- Regression guards for the settings/state-machine audit (P0..P2) ----
# P0-1: a fatal worker must stop the whole pool, or the TaskGroup spins forever.
grep -q "var isStopped: Bool" macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift
grep -q "if coordinator.isStopped { return }" macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift
# P0-2: "all done" actions must require *completed*, not merely "no active/pending".
grep -q 'tasks.allSatisfy({ $0.state == .completed })' macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
# P0-3: the properties dialog edits in place instead of remove()+add().
grep -q "public func updateTask(id:" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
! grep -q "store.remove(task.id)" macos/Sources/Siphon/Views/MDM/MDMDialogs*.swift
# P0-4/5: DASH parse failure must throw, and scheduling writes through a fresh index.
grep -q "throw URLError(.cannotParseResponse)" macos/Sources/Siphon/Engines/DASH/DASHEngine.swift
grep -q "func markTaskError" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
# P0-6: popup shortcuts only apply while the popup itself is key and has no sheet.
grep -q "private func shouldHandleKey" macos/Sources/Siphon/Managers/DownloadPopupController.swift
# P1: daemon-death detection, persisted caps, real BT listen port, UDP mapping.
grep -q "exitedUnexpectedly" macos/Sources/Siphon/Engines/Aria2/Aria2Bootstrap.swift
grep -q "static let speedLimitText" macos/Sources/Siphon/Managers/PreferenceKey.swift
grep -Fq -- '--listen-port=\(Self.btListenPort)' macos/Sources/Siphon/Engines/Aria2/Aria2Bootstrap.swift
grep -q 'uniquingKeysWith' macos/Sources/Siphon/Engines/NativeHTTP/MirrorSelector.swift
grep -q "proxyPasswordAccount" macos/Sources/Siphon/Protocols/ProxyRouter.swift
# NAT-PMP (RFC 6886 §3.3): op 1=UDP, 2=TCP; reply op is 128+op, not 128.
grep -q 'proto == "UDP" ? 1 : 2' macos/Sources/Siphon/Managers/PortMapper.swift
grep -q '128 + opcode' macos/Sources/Siphon/Managers/PortMapper.swift
grep -q "natPMPExternalAddress" macos/Sources/Siphon/Managers/PortMapper.swift
# P2: unknown-size progress, RPC id lock, localized state labels, timer teardown.
grep -q "public var isIndeterminate: Bool { totalBytes <= 0 }" macos/Sources/Siphon/Models/DownloadProgress.swift
grep -q "private func nextID()" macos/Sources/Siphon/Engines/Aria2/Aria2RPC.swift
grep -q 'MDMI18n.t("status.removed")' macos/Sources/Siphon/Models/DownloadState.swift
grep -q "schedulerTimer?.cancel()" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
# ---- Regression guards for the UI→backend / defensive audit ----
# A1: Kad nodes are a stored-only preference. An editable "Apply" switch was a
# dead control, and its didChange post rebuilt the eD2K backend mid-transfer.
grep -Fq -- 'Kad 引导节点（暂未实现，仅供留存）' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
grep -Fq -- 'setKadBootstrap([])' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
python3 - <<'PY'
import re, sys
s = open("macos/Sources/Siphon/Engines/ED2K/ED2KServerList.swift", encoding="utf-8").read()
m = re.search(r"func setKadBootstrap.*?\n    \}", s, re.S)
if not m or "NotificationCenter" in m.group(0):
    sys.exit("FAIL  setKadBootstrap must not post didChange (live backend swap)")
PY
# The engine serializes its state and defers server changes until idle.
grep -Fq -- 'private let lock = NSLock()' macos/Sources/Siphon/Engines/ED2K/ED2KEngine.swift
grep -q "pendingServers" macos/Sources/Siphon/Engines/ED2K/ED2KEngine.swift
grep -Fq -- 'defer { finish(task.id) }' macos/Sources/Siphon/Engines/ED2K/ED2KEngine.swift
# D1: a malformed .siphon-meta must never reach row[0..2] indexing.
grep -Fq -- 'sc.parts = sc.parts.filter { $0.count >= 3 }' \
    macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift
grep -Fq -- 'let resumedParts: [SegmentCoordinator.Part] = {' \
    macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift
grep -Fq -- 'compactMap { $0.count >= 3 ? $0[1] : nil }' \
    macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine*.swift macos/Sources/Siphon/Engines/NativeHTTP/TaskThrottler.swift macos/Sources/Siphon/Engines/NativeHTTP/DomainConnPolicy.swift macos/Sources/Siphon/Engines/NativeHTTP/SegmentCoordinator.swift macos/Sources/Siphon/Engines/NativeHTTP/DownloadSidecar.swift macos/Sources/Siphon/Engines/NativeHTTP/SidecarSaver.swift macos/Sources/Siphon/Engines/NativeHTTP/SizePlan.swift macos/Sources/Siphon/Engines/NativeHTTP/LowSpeedPolicy.swift
grep -q "siphon-sidecar-robustness" macos/Tests/NativeHTTPResumeTests/main.swift
# D6: no force-unwrap of the Quartz "any event" sentinel.
! grep -Fq -- 'CGEventType(rawValue: ~0)!' macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -Fq -- 'CGEventType(rawValue: ~0) ?? .null' macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
# D3: a non-numeric global cap is rejected with visible feedback, not silently
# persisted as "unlimited".
grep -Fq -- 'public var speedLimitError: String?' macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -Fq -- 'speedLimitError = "请输入' macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q "store.speedLimitError == nil" macos/Sources/Siphon/Views/SettingsSpeedView.swift
grep -q "store.speedLimitError" macos/Sources/Siphon/Views/MDM/MDMProgress*.swift macos/Sources/Siphon/Views/MDM/MDMProgressView*.swift
# D2/D5: hours are clamped everywhere and a wholesale queue replace migrates
# tasks out of removed queues instead of stranding them as pending forever.
grep -Fq -- 'public func normalized() -> DownloadQueue' macos/Sources/Siphon/Managers/QueueManager.swift
grep -Fq -- 'if s == e { return true }' macos/Sources/Siphon/Managers/QueueManager.swift
grep -Fq -- 'min(23, max(0, n))' macos/Sources/Siphon/Views/SettingsQueuesView.swift
grep -q "removedNames" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
# Low-speed cutoff copy must match the capability matrix (native HTTP only).
grep -q "lowSpeedCutoff" macos/Sources/Siphon/Engines/Engine.swift
grep -q "EngineCapabilities.summary(.lowSpeedCutoff)" macos/Sources/Siphon/Views/SettingsSpeedView.swift
! grep -q "aria2 lowest-speed-limit 模型" macos/Sources/Siphon/Views/SettingsSpeedView.swift
# Dead fields/keys: videoLookup is now a real setting consumed by page.js,
# Siphon.extensionID has a read-side consumer, and the sound migration key is
# documented rather than deleted.
grep -Fq -- '"videoLookup": videoLookup' macos/Sources/Siphon/BrowserExtension/BrowserCaptureRules.swift
grep -q "videoLookupKey" macos/Sources/Siphon/BrowserExtension/BrowserCaptureRules.swift
grep -q "BrowserCaptureRules.videoLookup" macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
grep -Fq -- 'videoLookup === false' macos/Resources/BrowserExtension/page.js
grep -q "setVideoLookup" macos/Resources/BrowserExtension/page.js
grep -q "lastInstalledExtensionID" macos/Sources/Siphon/BrowserExtension/NativeMessagingHostInstaller*.swift
grep -q "lastInstalledExtensionID" macos/Sources/Siphon/Views/BrowserExtensionDiagnosticsView.swift macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
grep -q "Migration-only read" macos/Sources/Siphon/Managers/TaskPolicy.swift
# P2-24: the new key must be registered in all embedded catalogs and every
# shipped TSV, else non-Chinese UIs fall back to English or a raw key.
[[ $(grep -h '"status.removed"' macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift | wc -l) -eq 3 ]]
[[ $(grep -l '^status.removed' macos/Resources/i18n/*.tsv | wc -l) -eq 92 ]]
# P1-11: the settings page maps the port aria2 actually listens on, and the
# onChange guard must ignore the onAppear replay (no spurious NAT overwrite).
grep -q "port != Aria2Bootstrap.btListenPort" macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
grep -q "let port = Aria2Bootstrap.btListenPort" macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
# A stale `captureAll: false` in extension storage silently disables capture;
# keep the one-time upgrade repair and the version bump that triggers it.
grep -q "CAPTURE_MIGRATION_KEY" macos/Resources/BrowserExtension/background.js
grep -q '"version": "0.6.2"' macos/Resources/BrowserExtension/manifest.json
grep -q '"version": "0.6.2"' macos/Resources/BrowserExtension/manifest-firefox.json
python3 -c 'import json; json.load(open("macos/Resources/BrowserExtension/manifest.json"))'
python3 -c 'import json; json.load(open("macos/Resources/BrowserExtension/manifest-firefox.json"))'
if command -v node >/dev/null 2>&1; then
    node --check macos/Resources/BrowserExtension/background.js
    node --check macos/Resources/BrowserExtension/popup.js
    node --check macos/Resources/BrowserExtension/page.js
fi
# MDM-style hand-off: flat fields, bulk page grabs and the browser-pass escape.
grep -q "BROWSER_ADD" macos/Resources/BrowserExtension/background.js
grep -q "linksPart" macos/Resources/BrowserExtension/background.js
grep -q "siphon-all-links" macos/Resources/BrowserExtension/background.js
grep -q "contentDispositionFilename" macos/Resources/BrowserExtension/background.js
grep -q '"proxy"' macos/Resources/BrowserExtension/manifest.json
# In-page video button + image Link grabber: the overlay must ask the worker
# for sniffed streams, and right-click must offer a whole-page image grab.
grep -q "siphon-video-button" macos/Resources/BrowserExtension/page.js
grep -q 'type: "pageMedia"' macos/Resources/BrowserExtension/page.js
grep -q "siphon-all-images" macos/Resources/BrowserExtension/background.js
grep -q "collectPageImages" macos/Resources/BrowserExtension/background.js
# Early interception: known file links are taken before the browser burns a
# single-use URL, and DRM media is marked instead of silently failing.
grep -q 'type: "earlyClick"' macos/Resources/BrowserExtension/page.js
grep -q 'type === "earlyClick"' macos/Resources/BrowserExtension/background.js
grep -q "shouldTakeEarly" macos/Resources/BrowserExtension/background.js
grep -q 'addEventListener("encrypted"' macos/Resources/BrowserExtension/page.js
# macOS 深度适配：Dock 真实进度 + Dock 菜单、Quick Look、废纸篓语义、
# Finder「来自何处」、Services 菜单、网络感知。这些能力都是“静默失效”型，
# 删掉不会让编译失败，所以必须由回归脚本盯着。
grep -q "NSApp.dockTile.contentView" macos/Sources/Siphon/Managers/DockPresence.swift
grep -q "DockPresence.shared.update" macos/Sources/Siphon/Managers/SystemPresence*.swift
grep -q "applicationDockMenu" macos/Sources/Siphon/AppDelegate.swift
grep -q "QLPreviewPanel" macos/Sources/Siphon/Managers/QuickLookController.swift
grep -q "trashItem" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q "com.apple.metadata:kMDItemWhereFroms" macos/Sources/Siphon/Managers/MacIntegrationModel.swift
grep -q "NWPathMonitor" macos/Sources/Siphon/Managers/NetworkMonitor.swift
grep -q "handleNetworkChange" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q "servicesProvider" macos/Sources/Siphon/AppDelegate.swift
! grep -q "永久删除磁盘上的文件" macos/Sources/Siphon/Views/TaskListView.swift
python3 -c 'import plistlib; p=plistlib.load(open("macos/Resources/Info.plist","rb")); s=p["NSServices"][0]; assert s["NSMessage"]=="downloadFromService" and s["NSPortName"]=="Siphon"'
# MDM-aligned product layer. These are structural contracts whose removal
# would compile fine but silently regress the rewrite: state adapter, 14-column
# list, category tree, Options pages, progress tabs, path-free recent API,
# popup tabs and the "cancel only after the app accepted" rule.
grep -q "enum MDMStatus" macos/Sources/Siphon/MDM/ProductStatus.swift
grep -q "case queued" macos/Sources/Siphon/MDM/ProductStatus.swift
grep -q "enum MDMCategory" macos/Sources/Siphon/MDM/ProductStatus.swift
grep -q "143" macos/Sources/Siphon/Views/MDM/CategoryTreeView.swift
grep -q 'case fileName, queue, size, status, timeLeft, transferRate, lastTry' macos/Sources/Siphon/Views/TaskTableView*.swift
grep -q "case description, added, source, peers, shareRatio, uploadSpeed, saveTo" macos/Sources/Siphon/Views/TaskTableView*.swift
grep -q 'case connection, proxySocks, remote' macos/Sources/Siphon/Views/SettingsSection.swift
grep -q 'case .proxySocks: MDMProxySocksPage()' macos/Sources/Siphon/Views/SettingsView.swift
grep -q "case status, events, limiter, completion" macos/Sources/Siphon/Views/MDM/MDMProgress*.swift macos/Sources/Siphon/Views/MDM/MDMProgressView*.swift
grep -q "func mdmRecentAnswer" macos/Sources/Siphon/MDM/StoreMDMBridge.swift
grep -q 'case ("GET", "/recent")' macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
grep -q 'case "recent"' macos/Sources/SiphonNM/main.swift
# The three popup tabs are localised at build time; assert on the structural
# markers, not on any particular language's label ("下载" / "Downloads").
grep -q 'data-tab="main"' macos/Resources/BrowserExtension/popup.html
grep -q 'data-tab="media"' macos/Resources/BrowserExtension/popup.html
grep -q 'data-tab="config"' macos/Resources/BrowserExtension/popup.html
# Extension locales: 51 Chrome `_locales` directories (en/zh_CN/zh_TW are
# hand-written, the rest fall back to English) wired through the manifest and
# used at runtime by both the popup and the in-page script.
grep -q '"default_locale": "en"' macos/Resources/BrowserExtension/manifest.json
grep -q '__MSG_extName__' macos/Resources/BrowserExtension/manifest.json
[[ -f macos/Resources/BrowserExtension/_locales/en/messages.json ]] \
    || { echo "extension _locales/en/messages.json missing" >&2; exit 1; }
[[ $(find macos/Resources/BrowserExtension/_locales -mindepth 1 -maxdepth 1 -type d | wc -l) -ge 51 ]] \
    || { echo "fewer than 51 extension locales" >&2; exit 1; }
grep -q "i18n.getMessage" macos/Resources/BrowserExtension/popup.js
grep -q "i18n.getMessage" macos/Resources/BrowserExtension/page.js
grep -q 'type === "recent"' macos/Resources/BrowserExtension/background.js
grep -q 'type === "setSiteCapture"' macos/Resources/BrowserExtension/background.js
# The app must cancel the browser download only after /add succeeded.
grep -q 'if (result.ok)' macos/Resources/BrowserExtension/background.js
grep -q 'chrome.downloads.cancel(item.id)' macos/Resources/BrowserExtension/background.js
python3 tools/i18n/extract.py >/dev/null
# Every extracted key must have an English value in the embedded catalog;
# an untranslated key would surface as a raw "status.removed" in the UI.
python3 - <<'PY'
import sys
for line in open("macos/i18n/en.tsv", encoding="utf-8"):
    line = line.rstrip("\n")
    if not line or line.startswith("#"):
        continue
    key, _, value = line.partition("\t")
    if key == value:
        print("untranslated key in generated catalog: " + key, file=sys.stderr)
        sys.exit(1)
PY
# Stage 3: unified torrent backend and five-tab progress window.
grep -q "protocol TorrentBackend" macos/Sources/Siphon/Engines/Torrent/TorrentBackend.swift
grep -q "struct TorrentSnapshot" macos/Sources/Siphon/Engines/Torrent/TorrentBackend.swift
grep -q "class Aria2TorrentBackend" macos/Sources/Siphon/Engines/Torrent/Aria2TorrentBackend.swift
grep -q "case files, peers, trackers, pieces, general" macos/Sources/Siphon/Views/MDM/MDMProgress*.swift macos/Sources/Siphon/Views/MDM/MDMProgressView*.swift
grep -q "func torrentSnapshot" macos/Sources/Siphon/Managers/DownloadStore/*.swift macos/Sources/Siphon/Managers/DownloadStore/Control/*.swift macos/Sources/Siphon/Managers/DownloadStore/Services/*.swift
# Stage 4: automation service, CLI, MCP 7 tools and server card. (The remote
# HTTPS console stub was deleted: it could not mint a certificate and its /api
# endpoints had no token check.)
grep -q "class AutomationService" macos/Sources/Siphon/Automation/AutomationService.swift
grep -q "enum AutomationSchema" macos/Sources/Siphon/Automation/AutomationSchema.swift
grep -q "start_queue" macos/Sources/Siphon/BrowserExtension/MCPServer.swift
grep -q "stop_queue" macos/Sources/Siphon/BrowserExtension/MCPServer.swift
grep -q "processServerCard" macos/Sources/Siphon/BrowserExtension/MCPServer.swift
grep -q "struct SiphonCLI" macos/Sources/SiphonCLI/SiphonCLI.swift
grep -q "SiphonCLI" macos/Package.swift
# Stage 5: 87 languages, RTL, real scaling.
grep -q "availableLanguages" macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift
grep -q "rtlLanguages" macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift
grep -q "languageCode" macos/Sources/Siphon/MDM/I18n.swift macos/Sources/Siphon/MDM/MDMI18n+*.swift
grep -q "func scaled" macos/Sources/Siphon/MDM/ThemeSystem.swift
[[ -f macos/Resources/i18n/zh-Hans.tsv ]] || { echo "i18n catalog missing" >&2; exit 1; }
[[ $(ls macos/Resources/i18n/*.tsv | wc -l) -ge 87 ]] || { echo "fewer than 87 language files" >&2; exit 1; }
# Every shipped TSV must carry the same key set as en.tsv. New keys used by
# MDM-aligned views are added with an English fallback value for machine-
# translated catalogs; a language silently drifting to a smaller key set makes
# the completeness report lie and sends non-Chinese UIs back to raw keys.
python3 - <<'PY'
import sys
from pathlib import Path
def keys(p):
    return {l.split('\t')[0] for l in Path(p).read_text(encoding='utf-8').splitlines()
            if l and not l.startswith('#')}
root = Path('macos/Resources/i18n')
en = keys(root / 'en.tsv')
drift = []
for f in sorted(root.glob('*.tsv')):
    if f.name == 'manifest.tsv':
        continue
    missing = en - keys(f)
    if missing:
        drift.append((f.name, sorted(missing)[:5]))
if drift:
    for name, sample in drift:
        print(f'{name} missing {len(sample)}+ keys: {sample}', file=sys.stderr)
    sys.exit(1)
print(f'i18n key parity: {len(list(root.glob("*.tsv")))-1} catalogs x {len(en)} keys')
PY
# Shared key set: macOS and Windows catalogs must agree with shared/keys.txt.
# Missing keys fall back to the key name on Windows, so drift is user-visible.
python3 scripts/sync-shared-i18n.py --check
# Simplified Chinese must be fully translated: no value may fall back to the
# English source. Technical tokens that are identical by design are allowlisted.
python3 - <<'PY'
import sys
allow = {"app.name", "options.socks", "options.proxy"}
def load(path):
    out = {}
    for line in open(path, encoding="utf-8"):
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        key, _, value = line.partition("\t")
        out[key] = value
    return out
en = load("macos/Resources/i18n/en.tsv")
zh = load("macos/Resources/i18n/zh-Hans.tsv")
bad = [k for k in en if k in zh and zh[k] == en[k] and k not in allow]
if bad:
    print("zh-Hans still English: " + ", ".join(sorted(bad)[:12]), file=sys.stderr)
    sys.exit(1)
PY
# Stage 2 remainder: package grabber, remote ZIP, archive repair, CnL2, debrid.
grep -q "struct PackageNode" macos/Sources/Siphon/Package/PackageNode.swift
grep -q "enum PackageResolver" macos/Sources/Siphon/Package/PackageResolver.swift
grep -q "struct RemoteZIPReader" macos/Sources/Siphon/Protocols/RemoteZIPReader.swift
grep -q "class CnLService" macos/Sources/Siphon/Protocols/CnLService.swift
grep -q "enum CnLCrypto" macos/Sources/Siphon/Protocols/CnLPayload.swift
grep -q "protocol DebridProvider" macos/Sources/Siphon/Managers/DebridService.swift
grep -q "PackageRow" macos/Sources/Siphon/Views/MDM/MDMDialogs*.swift
grep -q "MDMAccountsPage" macos/Sources/Siphon/Views/MDM/MDMOptionsView*.swift

# The suite hand-lists swiftc inputs. Report coverage and fail on stale paths:
# a newly added source that is referenced must be added to the right list, or a
# step breaks; a path that was deleted must be removed from the list.
python3 - <<'PY'
import glob, os, re, sys
script = open("scripts/verify.sh", encoding="utf-8").read()
tokens = re.findall(r"macos/Sources/[\w/\-+*.]+\.swift", script)
referenced = set()
for token in tokens:
    # Lists may use shell globs (`Type+*.swift`) so a physical split does not
    # silently drop files from a hand-listed swiftc invocation: expand them and
    # treat the real files as referenced. A glob that matches nothing contributes
    # no path (there is nothing to be stale).
    if "*" in token:
        referenced.update(glob.glob(token))
    else:
        referenced.add(token)
sources = [os.path.join(root, name)
           for root, _, files in os.walk("Sources")
           for name in files if name.endswith(".swift")]
stale = sorted(p for p in referenced if not os.path.isfile(p))
if stale:
    print("FAIL  verify.sh references missing sources:", stale)
    sys.exit(1)
uncovered = sorted(p for p in sources if p not in referenced)
print(f"INFO  {len(sources) - len(uncovered)}/{len(sources)} Swift sources compiled by the suite")
print(f"INFO  {len(uncovered)} sources covered by `swift build` only (no swiftc unit step)")
PY
echo "PASS  release assets + source lists"

echo "== site-adapter parser tests (offline fixtures, no network) =="
swiftc -o "$TMP/sites" macos/Tests/SiteAdapterTests/main.swift \
    macos/Sources/Siphon/SiteAdapters/SiteAdapterRegistry.swift \
    macos/Sources/Siphon/SiteAdapters/SiteAdapters.swift
"$TMP/sites"

echo "== stage 2 tests: package tree, remote zip, CnL, debrid =="
python3 macos/Tests/fixtures/make_stage2_fixtures.py >/dev/null
swiftc -o "$TMP/stage2" macos/Tests/Stage2Tests/main.swift \
    macos/Sources/Siphon/Package/PackageNode.swift \
    macos/Sources/Siphon/Package/PackageResolver.swift \
    macos/Sources/Siphon/Protocols/RemoteZIPReader.swift \
    macos/Sources/Siphon/Protocols/CnLPayload.swift \
    macos/Sources/Siphon/Managers/DebridService.swift \
    macos/Sources/Siphon/Managers/Keychain.swift \
    macos/Sources/Siphon/SiteAdapters/SiteAdapterRegistry.swift \
    macos/Sources/Siphon/SiteAdapters/SiteAdapters.swift
"$TMP/stage2"

echo
echo
echo "== user-friendly settings regression guards =="
# The default experience is 简洁 (false) and survives restarts.
grep -q 'static let defaultsKey = "Siphon.settingsAdvancedMode"' macos/Sources/Siphon/Views/MDM/SettingsExperience.swift
grep -q 'advanced = UserDefaults.standard.bool(forKey: Self.defaultsKey)' macos/Sources/Siphon/Views/MDM/SettingsExperience.swift
grep -q 'static let defaultValue = false' macos/Sources/Siphon/Views/MDM/SettingsExperience.swift
# One settings window: it injects the mode and exposes the switch. The old
# 「选项」 sheet is gone, so these must live in exactly one file.
grep -Fq 'environment(\.settingsAdvanced, experience.advanced)' macos/Sources/Siphon/Views/SettingsView.swift
grep -q 'Text("简洁").tag(false)' macos/Sources/Siphon/Views/SettingsView.swift
grep -q 'Text("高级").tag(true)' macos/Sources/Siphon/Views/SettingsView.swift
# 简洁 restricts the sidebar to the everyday pages; the rest stay reachable.
grep -q 'everydayOnly: !experience.advanced' macos/Sources/Siphon/Views/SettingsView.swift
grep -q 'var isEveryday: Bool' macos/Sources/Siphon/Views/SettingsSection.swift
grep -q 'if !advanced && !active.isEveryday { selection = .general }' macos/Sources/Siphon/Views/SettingsView.swift
# A second preference window must never come back: no sheet, no toolbar
# shortcut stealing ⌘, from the standard Settings menu item.
! grep -q 'showingOptions' macos/Sources/Siphon/Views/ContentView.swift
! grep -q 'MDMOptionsView(' macos/Sources/Siphon/Views/ContentView+Dialogs.swift
! grep -q 'keyboardShortcut(",", modifiers: .command)' macos/Sources/Siphon/Views/ContentView+Toolbar.swift
! grep -q 'mdmOpenOptions' macos/Sources/Siphon/SiphonApp.swift
# Extension IDs / manifests / paths live behind a disclosure, not on the surface.
grep -q 'AdvancedDetails("高级：连接状态与技术参数")' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
grep -q 'if advanced { developerBody } else { friendlyBody }' macos/Sources/Siphon/Views/BrowserExtensionInstallPanel.swift
grep -q '"开始连接"' macos/Sources/Siphon/Views/BrowserExtensionInstallPanel.swift
grep -Fq '已连接 \(connectedBrowsers) 个浏览器' macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
# browserCaptureEnabled defaults to false and gates the loopback server and the
# bootstrap token. Hiding its switch in simple mode would make "开始连接" a
# no-op, so the plain-language toggle must stay on the surface and the primary
# action must enable capture itself.
grep -Fq 'Toggle(MDMI18n.t("让浏览器里的下载交给 Siphon")' macos/Sources/Siphon/Views/BrowserExtensionInstallPanel.swift
grep -Fq 'if !store.browserCaptureEnabled { store.setBrowserCaptureEnabled(true) }' macos/Sources/Siphon/Views/BrowserExtensionInstallPanel.swift
! grep -Fq 'autoEnableCaptureIfNeeded()' macos/Sources/Siphon/Views/BrowserExtensionInstallPanel.swift
grep -Fq '注意：「让浏览器里的下载交给 Siphon」目前是关闭的' macos/Sources/Siphon/Views/BrowserExtensionInstallPanel.swift
# The About page no longer opens with a list of engine internals.
grep -Fq 'AdvancedDetails("高级：下载内核与协议清单")' macos/Sources/Siphon/Views/SettingsAboutView.swift
echo "PASS  user-friendly settings guards"

echo
echo "== settings visual consistency guards =="
# One container, one row rhythm. Every pane is a native grouped `Form`; the
# MDM card boxes (`MDMSection`) are gone, and a second visual system must not
# creep back in, or switching tabs changes the whole look again.
! grep -rq 'MDMSection(' macos/Sources/Siphon/Views
! grep -rq 'MDMPageIntro(' macos/Sources/Siphon/Views
! grep -Fq 'func card<Content: View>' macos/Sources/Siphon/Views/SettingsView.swift
grep -Fq '.formStyle(.grouped)' macos/Sources/Siphon/Views/SettingsView.swift
# Every pane opens with the same header: symbol, title, one sentence. The
# sentence comes from SettingsSection so no page can start differently.
grep -Fq 'private var pageHeader: some View' macos/Sources/Siphon/Views/SettingsView.swift
grep -Fq 'Text(active.subtitle)' macos/Sources/Siphon/Views/SettingsView.swift
grep -Fq 'var subtitle: String' macos/Sources/Siphon/Views/SettingsSection.swift
# The eleven MDM-era panes are forms now, not gray boxes.
grep -Fq 'Form {' macos/Sources/Siphon/Views/MDM/MDMOptionsView+General.swift
grep -Fq 'Form {' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Downloads.swift
grep -Fq 'Form {' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'Form {' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Browser.swift
grep -Fq 'Form {' macos/Sources/Siphon/Views/MDM/MDMOptionsView+FileTypes.swift
grep -Fq 'Form {' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Archives.swift
grep -Fq 'Section("连接状态")' macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
grep -Fq 'Section(MDMI18n.t("事件提示音")' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'Section(MDMI18n.t("语言与外观")' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'Section(MDMI18n.t("连接方式")' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'Section(MDMI18n.t("网盘加速解析")' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
# One picker style and one control size: macOS draws `.menu` as a pop-up, and a
# stray `.segmented` inside an ordinary row made two pages disagree. The window
# footer's 简洁/高级 segmented control is chrome, so SettingsView is excluded.
! grep -q 'pickerStyle(.segmented)' \
    macos/Sources/Siphon/Views/SettingsGeneralView.swift \
    macos/Sources/Siphon/Views/SettingsSpeedView.swift \
    macos/Sources/Siphon/Views/SettingsQueuesView.swift \
    macos/Sources/Siphon/Views/SettingsAboutView.swift \
    macos/Sources/Siphon/Views/SettingsGatewayView.swift \
    macos/Sources/Siphon/Views/SettingsIntegrationView.swift \
    macos/Sources/Siphon/Views/SettingsIntegrationView+*.swift \
    macos/Sources/Siphon/Views/MDM/MDMOptionsView+*.swift
! grep -q 'controlSize(.mini)' \
    macos/Sources/Siphon/Views/SettingsGeneralView.swift \
    macos/Sources/Siphon/Views/SettingsSpeedView.swift \
    macos/Sources/Siphon/Views/SettingsQueuesView.swift \
    macos/Sources/Siphon/Views/SettingsAboutView.swift \
    macos/Sources/Siphon/Views/MDM/MDMOptionsView+*.swift
# 星期多选只有一个实现，通用页与队列页共用同一个控件。
grep -Fq 'struct SettingsWeekdayChips' macos/Sources/Siphon/Views/SettingsControls.swift
grep -Fq 'SettingsWeekdayChips(days: Binding(' macos/Sources/Siphon/Views/SettingsGeneralView.swift
grep -Fq 'SettingsWeekdayChips(days: Binding(' macos/Sources/Siphon/Views/SettingsQueuesView.swift
# 标签在左、控件在右。旧写法把标签和输入框塞进同一个 HStack
# （`Text("做种比"); TextField(…)`），同一个页面里控件位置左右不一；
# 分号粘连的语句一律不允许，短输入行必须是 `LabeledContent`。
! grep -rEq 'Text\(MDMI18n\.t\("[^"]*"\)\);' macos/Sources/Siphon/Views
grep -Fq 'LabeledContent(MDMI18n.t("做种比"))' macos/Sources/Siphon/Views/SettingsIntegrationView+Integrations.swift
grep -Fq 'LabeledContent(MDMI18n.t("做种时长（分）"))' macos/Sources/Siphon/Views/SettingsIntegrationView+Integrations.swift
grep -Fq 'LabeledContent(MDMI18n.t("当前可用 Tracker"))' macos/Sources/Siphon/Views/SettingsIntegrationView+Integrations.swift
grep -Fq 'LabeledContent(MDMI18n.t("BT 监听端口"))' macos/Sources/Siphon/Views/SettingsIntegrationView+Advanced.swift
grep -Fq 'LabeledContent(MDMI18n.t("地址"))' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'LabeledContent(MDMI18n.t("端口"))' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'LabeledContent(MDMI18n.t("网关地址"))' macos/Sources/Siphon/Views/SettingsGatewayView.swift
grep -Fq 'LabeledContent(MDMI18n.t("访问密钥"))' macos/Sources/Siphon/Views/SettingsGatewayView.swift
# 插件行的开关也必须在行尾（和其他开关一致），不能缩到行首。
! grep -Fq 'HStack(alignment: .top) {' macos/Sources/Siphon/Views/SettingsIntegrationView+Advanced.swift
# 自定义提示音按钮的标题曾因 `files[event].map` 对空字符串取值而变成空白灰块。
! grep -Fq 'files[event].map {' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'fileButtonTitle(for: event)' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
# 声音页曾让每个事件占三行（开关 / 提示音下拉 / 按钮行），4 个事件就撑满整窗。
# 现在每事件默认一行，提示音控件收进按需展开的一行。
! grep -Fq 'Picker(MDMI18n.t("提示音"), selection:' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
! grep -Fq '可为下载完成、失败、队列开始 / 结束分别设置提示音' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'LabeledContent(MDMI18n.t("提示音"))' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'Text(soundLabel(for: event))' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
grep -Fq 'toggleExpansion(event)' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Advanced.swift
# 分组表单的每一行自带分隔线，行间再插 `Divider()` 会画出双线。
! grep -q 'Divider()' \
    macos/Sources/Siphon/Views/SettingsQueuesView.swift \
    macos/Sources/Siphon/Views/SettingsGatewayView.swift \
    macos/Sources/Siphon/Views/SettingsIntegrationView+Advanced.swift \
    macos/Sources/Siphon/Views/SettingsIntegrationView+Integrations.swift \
    macos/Sources/Siphon/Views/SettingsIntegrationView+Tools.swift
# A setting lives on exactly one page: the duplicated sections (clipboard,
# yt-dlp, local API, proxy, site rules, archive, per-host, notifications, popup,
# concurrency, duplicate links, hourly quota) used to show the same switch on
# two pages with different neighbours.
! grep -q 'var proxySection' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift
! grep -q 'var clipboardSection' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift
! grep -q 'var archiveSection' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift
! grep -q 'var perHostSection' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift
! grep -q '同时下载数量' macos/Sources/Siphon/Views/SettingsGeneralView.swift
! grep -q 'MDMI18n.t("下载弹窗")' macos/Sources/Siphon/Views/SettingsGeneralView.swift
! grep -q 'Section(MDMI18n.t("重复链接"))' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Downloads.swift
! grep -q 'Section(MDMI18n.t("下载限额"))' macos/Sources/Siphon/Views/MDM/MDMOptionsView+Downloads.swift
grep -Fq 'Section(MDMI18n.t("下载限额"))' macos/Sources/Siphon/Views/SettingsSpeedView.swift
# The ⌘, window is uniformly Form + grouped; no glass controls in any tab.
grep -Fq '.formStyle(.grouped)' macos/Sources/Siphon/Views/SettingsAboutView.swift
! grep -q 'glassCard' macos/Sources/Siphon/Views/SettingsAboutView.swift
! grep -q 'GlassGroup' macos/Sources/Siphon/Views/SettingsSpeedView.swift
! grep -q 'glassButton' macos/Sources/Siphon/Views/SettingsGatewayView.swift
! grep -q 'glassCard' macos/Sources/Siphon/Views/SettingsIntegrationView*.swift macos/Sources/Siphon/Views/BrowserExtensionSettingsView.swift
echo "PASS  settings visual consistency guards"

echo
echo "== settings behaviour guards =="
# Every sidebar row must have a pane. The list is data-driven off
# SettingsSection.allCases, so a case added without a matching switch branch
# would render an empty detail pane without any compiler error — catch it here.
python3 - <<'PY'
import re, sys
sec = open("macos/Sources/Siphon/Views/SettingsSection.swift", encoding="utf-8").read()
view = open("macos/Sources/Siphon/Views/SettingsView.swift", encoding="utf-8").read()
body = re.search(r"enum SettingsSection[^{]*\{(.*?)\n    var title", sec, re.S)
if not body:
    sys.exit("FAIL  cannot parse SettingsSection cases")
cases = []
for chunk in re.findall(r"case ([A-Za-z, ]+)", body.group(1)):
    cases += [c.strip() for c in chunk.split(",") if c.strip()]
missing = [c for c in cases if f"case .{c}:" not in view]
if missing:
    sys.exit("FAIL  sidebar sections without a pane: " + ", ".join(missing))
print(f"PASS  all {len(cases)} settings sections have a pane")
PY
# The sidebar itself must stay a real List with a selection binding; a plain
# VStack of buttons loses keyboard navigation and the system sidebar material.
grep -Fq 'List(selection: $selection)' macos/Sources/Siphon/Views/SettingsView.swift
grep -Fq 'ForEach(SettingsGroup.allCases)' macos/Sources/Siphon/Views/SettingsView.swift
grep -Fq '.listStyle(.sidebar)' macos/Sources/Siphon/Views/SettingsView.swift
# Every pane is its own `Form`; no outer ScrollView/`card` wrapper may come back,
# or a pane would scroll inside a scroll view again.
! grep -Fq 'private func card<Content: View>' macos/Sources/Siphon/Views/SettingsView.swift
! grep -Fq 'ScrollView {' macos/Sources/Siphon/Views/SettingsView.swift
! grep -Fq 'card(MDM' macos/Sources/Siphon/Views/SettingsView.swift
# The primary action must still auto-enable capture (first-run reachability).
grep -Fq 'if !store.browserCaptureEnabled { store.setBrowserCaptureEnabled(true) }' macos/Sources/Siphon/Views/BrowserExtensionInstallPanel.swift
# Opening Settings from code must go through the menu item first. Trusting
# `showSettingsWindow:` (or the legacy selector) swallows the call: it returns
# true without raising the scene, so `siphon://settings` and the menu-bar panel
# silently do nothing. The menu path is the only one wired to the scene.
python3 - <<'PY'
import sys
src = open("macos/Sources/Siphon/Managers/SettingsWindow.swift", encoding="utf-8").read()
body = src.split("static func open()", 1)
if len(body) != 2:
    sys.exit("FAIL  SettingsWindow.open() disappeared")
open_body = body[1].split("@discardableResult", 1)[0]
menu = open_body.find("performMenuItem()")
show = open_body.find('Selector(("showSettingsWindow:"))')
if menu < 0:
    sys.exit("FAIL  SettingsWindow.open() no longer tries the menu item")
if show >= 0 and show < menu:
    sys.exit("FAIL  SettingsWindow.open() trusts showSettingsWindow: before the menu item")
if "guard item.isEnabled else { return true }" not in src:
    sys.exit("FAIL  SettingsWindow no longer treats a disabled Settings item as success")
print("PASS  Settings opens through the menu item, not the responder chain")
PY
# Theme names are looked up as `theme.<rawValue>`, a key the TSV extractor
# cannot see (it is built by interpolation). Every enum case must therefore
# exist in all three embedded catalogs, otherwise the picker renders the raw
# key again — the exact bug this guard exists for.
python3 - <<'PY'
import re, sys
theme = open("macos/Sources/Siphon/MDM/ThemeSystem.swift", encoding="utf-8").read()
body = re.search(r"enum MDMTheme[^{]*\{(.*?)\n\}", theme, re.S)
if not body:
    sys.exit("FAIL  cannot parse MDMTheme cases")
cases = [c.strip() for c in re.findall(r"case ([A-Za-z, ]+)", body.group(1))
         for c in c.split(",") if c.strip()]
files = {
    "zh-Hans": "macos/Sources/Siphon/MDM/MDMI18n+ChineseSimplified.swift",
    "zh-Hant": "macos/Sources/Siphon/MDM/MDMI18n+ChineseTraditional.swift",
    "en": "macos/Sources/Siphon/MDM/MDMI18n+English.swift",
}
for code, path in files.items():
    src = open(path, encoding="utf-8").read()
    missing = [c for c in cases if f'"theme.{c}"' not in src]
    if missing:
        sys.exit(f"FAIL  {code} catalog lacks theme keys: " + ", ".join(missing))
# A catalog that is replaced by its TSV loses interpolated keys; it must merge.
i18n = open("macos/Sources/Siphon/MDM/I18n.swift", encoding="utf-8").read()
if ".merging(dict)" not in i18n:
    sys.exit("FAIL  TSV catalogs must merge over the embedded catalog, not replace it")
print(f"PASS  all {len(cases)} theme names exist in {len(files)} catalogs (merged, not replaced)")
PY
echo "PASS  settings behaviour guards"

echo
echo "ALL CHECKS PASSED"
