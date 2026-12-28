# Third-party notices

Siphon is MIT-licensed (see [LICENSE](LICENSE)), but the shipped `.app` bundles
components under other licences. The full texts travel with every build in
`Siphon.app/Contents/macos/Resources/ThirdPartyNotices/` and beside the app inside the
DMG (`Licenses/`).

| Component | Version | Licence | Where |
|---|---|---|---|
| aria2 (`aria2c`) | 1.37.0 | GPL-2.0-or-later | `Contents/macos/Resources/aria2c`, invoked as a separate process over loopback JSON-RPC |
| c-ares (`libcares.2.dylib`) | Homebrew build | MIT | `Contents/Frameworks/` |
| OpenSSL 3 (`libcrypto.4`, `libssl.4`) | Homebrew build | Apache-2.0 | `Contents/Frameworks/` |
| GNU gettext (`libintl.8`) | Homebrew build | LGPL-2.1-or-later | `Contents/Frameworks/` |
| SQLite (`libsqlite3`) | system | Public Domain | `Contents/Frameworks/` |
| libssh2 (`libssh2.1`) | Homebrew build | BSD-3-Clause | `Contents/Frameworks/` |
| QR Code generator (Nayuki) | master (2026-12-28) | MIT | Source-level behaviour port in `windows/src/Siphon.Core/QrCodeGenerator.cs` (Java → C#; original at <https://github.com/nayuki/QR-Code-generator>) |

`scripts/build-app.sh` relinks `aria2c` from Homebrew paths to
`@executable_path/../Frameworks/…` so the bundle runs on machines without
Homebrew. aria2 is not modified; its source is available at
<https://github.com/aria2/aria2/releases/tag/release-1.37.0>.

See [macos/Resources/ThirdPartyNotices/README.md](macos/Resources/ThirdPartyNotices/README.md)
for the maintenance rules (register, ship the text, check the linkage
obligations) that `scripts/verify.sh` enforces.
