# Siphon borrowings and their sources

This table is generated from `upstreams.toml`. An entry means the Siphon file
implements an idea observed in the upstream project; it does **not** mean
upstream source is compiled into Siphon. See each file header for the exact
design decision that was borrowed and what Siphon changed.

| Siphon file | Source project | Upstream license | What was taken |
|---|---|---|---|
| `macos/Sources/Siphon/Engines/NativeHTTP/SegmentAdvisor.swift` | [FluxDown](https://github.com/zerx-lab/FluxDown) | AGPL-3.0-only | aria2 JSON-RPC facade, OpenAPI, segment advisor, disk precheck, host health, webhooks, command palette, mark-of-the-web |
| `macos/Sources/Siphon/Engines/Shared/DiskSpaceGuard.swift` | [FluxDown](https://github.com/zerx-lab/FluxDown) | AGPL-3.0-only | aria2 JSON-RPC facade, OpenAPI, segment advisor, disk precheck, host health, webhooks, command palette, mark-of-the-web |
| `macos/Sources/Siphon/Managers/DownloadStore/Control/Aria2CompatRouter.swift` | [FluxDown](https://github.com/zerx-lab/FluxDown) | AGPL-3.0-only | aria2 JSON-RPC facade, OpenAPI, segment advisor, disk precheck, host health, webhooks, command palette, mark-of-the-web |
| `macos/Sources/Siphon/Managers/DownloadStore/Control/OpenAPIDocument.swift` | [FluxDown](https://github.com/zerx-lab/FluxDown) | AGPL-3.0-only | aria2 JSON-RPC facade, OpenAPI, segment advisor, disk precheck, host health, webhooks, command palette, mark-of-the-web |
| `macos/Sources/Siphon/Managers/CommandRegistry.swift` | [FluxDown](https://github.com/zerx-lab/FluxDown) | AGPL-3.0-only | aria2 JSON-RPC facade, OpenAPI, segment advisor, disk precheck, host health, webhooks, command palette, mark-of-the-web |
| `macos/Sources/Siphon/Managers/SpeedLimitRecent.swift` | [FluxDown](https://github.com/zerx-lab/FluxDown) | AGPL-3.0-only | aria2 JSON-RPC facade, OpenAPI, segment advisor, disk precheck, host health, webhooks, command palette, mark-of-the-web |
| `macos/Sources/Siphon/Engines/NativeHTTP/GitHubMirrorResolver.swift` | [gopeed](https://github.com/GopeedLab/gopeed) | GPL-3.0-only | GitHub release/raw mirror rules and BT tracker subscription |
| `macos/Sources/Siphon/Managers/TrackerManager.swift` | [gopeed](https://github.com/GopeedLab/gopeed) | GPL-3.0-only | GitHub release/raw mirror rules and BT tracker subscription |
| `macos/Sources/Siphon/Engines/NativeHTTP/MirrorSelector.swift` | [aria2](https://github.com/aria2/aria2) | GPL-2.0-or-later (shipped binary); libaria2 LGPL | Adaptive URI selection, lowest-speed-limit policy and option mapping |
| `macos/Sources/Siphon/Engines/NativeHTTP/HTTPDownloadEngine+CoreFlow.swift` | [aria2](https://github.com/aria2/aria2) | GPL-2.0-or-later (shipped binary); libaria2 LGPL | Adaptive URI selection, lowest-speed-limit policy and option mapping |
| `macos/Sources/Siphon/Managers/CommandRegistry.swift` | [Mister Download Manager](https://github.com/anefzaoui/misterdownloadmanager) | GPL-3.0-only | Palette interaction research used for the Siphon command palette; no Rust source imported |
| `macos/Sources/Siphon/Managers/ClipboardMonitor.swift` | [HyperDM](https://github.com/0xAr4fat/HyperDM) | LGPL-3.0-only | Clipboard capture and schedule-window queue behaviour; implementations are native Swift with different persistence and UI |
| `macos/Sources/Siphon/Managers/QueueManager.swift` | [HyperDM](https://github.com/0xAr4fat/HyperDM) | LGPL-3.0-only | Clipboard capture and schedule-window queue behaviour; implementations are native Swift with different persistence and UI |
| `macos/Sources/Siphon/Managers/QueueManager.swift` | [AB Download Manager](https://github.com/amir1376/ab-download-manager) | Apache-2.0 | Queue scheduling / maximum-split-size ideas and REST API surface research; no Kotlin source imported |
| `macos/Sources/Siphon/Managers/DownloadStore/Control/OpenAPIDocument.swift` | [AB Download Manager](https://github.com/amir1376/ab-download-manager) | Apache-2.0 | Queue scheduling / maximum-split-size ideas and REST API surface research; no Kotlin source imported |
| `macos/Sources/Siphon/Managers/TrackerManager.swift` | [Motrix](https://github.com/agalwood/Motrix) | MIT | Tracker auto-subscription and live HLS polling patterns; no JavaScript source imported |
| `macos/Sources/Siphon/Engines/HLS/HLSEngine.swift` | [Motrix](https://github.com/agalwood/Motrix) | MIT | Tracker auto-subscription and live HLS polling patterns; no JavaScript source imported |
| `macos/Sources/Siphon/RSS/FeedManager.swift` | [persepolis](https://github.com/persepolisdm/persepolis) | GPL-3.0-only | RSS/Atom subscription pattern; Python implementation not imported |

The shipped aria2c binary is a separate GPL work; its licence text and source
offer are distributed in `macos/Resources/ThirdPartyNotices/` and listed in
`THIRD-PARTY-NOTICES.md`. AGPL/GPL upstream ideas were reimplemented in Swift
rather than copied; the shared fixture for recent speed limits carries an
explicit AGPL attribution in its header.
