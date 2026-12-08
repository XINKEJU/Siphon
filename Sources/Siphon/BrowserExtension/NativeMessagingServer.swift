import Foundation
import Network
import CryptoKit

import Foundation
import Network
import CryptoKit

/// Local HTTP control endpoint for browser extensions and scripts.
///
/// The browser reaches Siphon through the `SiphonNM` Native Messaging gateway
/// (`NativeMessagingHostInstaller` writes the host manifests); the gateway then
/// forwards every message here over a loopback socket. The same endpoint also
/// serves plain `curl` and paired remote clients:
///
///     curl -X POST http://127.0.0.1:17801/add \
///          -H 'Content-Type: application/json' \
///          -H "Authorization: Bearer $(token)" \
///          -d '{"url":"https://example.com/file.zip"}'
///
/// Every request except `GET /ping` must carry the per-install token
/// (`LocalAuthToken`, shown/copyable in Settings → 集成). Responses carry no CORS
/// header, so a web page can neither read them nor attach the Authorization
/// header (its "simple request" preflight would fail).
///
/// **The token is never sent over this socket.** `/ping` is an unauthenticated
/// liveness probe; returning the token there (or installing a Native Messaging
/// host from its `Origin` header) let any local process take over the control
/// surface. The app publishes the token to a 0600 file via
/// `LocalAuthBootstrap`; the SiphonNM gateway reads it out of band.
///
/// POST /add   {"url": "...", "name"?: "...", "queue"?: "...",
///              "headers"?: {"Cookie": "...", "Referer": "..."},
///              "checksum"?: "sha256:…"}                    -> {"ok":true}
/// POST /browser/add  MDM flat hand-off (no `type`): url, referrer, cookies,
///              cookieJar, userAgent, filename, finalUrl, size, mime, post, …
/// POST /browser/video  The floating button over a video: {video:true, url,
///              src, title, referrer, cookies}. The app resolves the page with
///              yt-dlp (`why` = no-ytdlp / unresolved / drm on failure) — a
///              player that plays from a `blob:` has no address of its own.
/// POST /rules {"hello":true|"rules":true,…} -> types/capture/excludedSites/…
/// POST /extension-seen {"browser":"…","version":"…"}     -> seen summary
/// POST /act   {"act":"pause|resume|remove|…","id":"uuid"} -> {"ok":true,"act":…}
/// GET  /ping  -> {"ok":true,"app":"Siphon"}              (liveness only)
/// GET  /tasks -> {"ok":true,"tasks":[…]}                   (store-backed)
/// POST /pause /resume /remove {"id": "uuid"}               (store-backed)
///
/// `headers` pass-through matters: the extension forwards the page's cookies /
/// referer / UA, which is what makes logged-in direct links downloadable (the
/// same design ABD uses for its integration channel).
public final class NativeMessagingServer {
    public static let port: UInt16 = 17801

    var listener: NWListener?
    let queue = DispatchQueue(label: "Siphon.NativeMessaging")
    var onURL: ((String, [String: String], String?, [String]) -> Void)?
    /// Optional synchronous gate. A URL rejected here is answered with
    /// `ok:false` instead of being forwarded, so a browser that handed the
    /// download over keeps its own copy (answering ok and failing later would
    /// silently lose the file).
    var urlValidator: ((String) -> Bool)?
    /// Optional richer API surface (task list / pause / resume), wired to the store.
    var apiHandler: ((String, String, Data) -> Data)?
    /// Optional MDXP JSON-RPC endpoint (`POST /mdxp`).
    var mdxpHandler: ((Data) -> Data)?
    /// Paths whose work is async (torrent snapshots, yt-dlp resolution). They
    /// are answered off the main actor so a multi-second resolve never blocks UI.
    var asyncAPIHandler: (@Sendable (String, String, Data) async -> Data?)?
    /// Shared idempotency cache. When set, a POST carrying `Idempotency-Key`
    /// replays the first successful answer instead of re-executing.
    var idempotency: AutomationIdempotency?
    /// Paired-device tokens are accepted in addition to the local API token.
    var additionalTokenVerifier: ((String) -> Bool)?
    /// Live `GET /events` subscribers. Mutated only on `queue`.
    var sseClients: [ObjectIdentifier: NWConnection] = [:]
    /// Subset of `sseClients` connected to `GET /mdxp/events`; they receive
    /// JSON-RPC 2.0 notifications instead of the flat `event: task` frames.
    var mdxpEventClients = Set<ObjectIdentifier>()

    public init() {}

    public func start(onURL: @escaping (String, [String: String], String?, [String]) -> Void,
                      api: ((String, String, Data) -> Data)? = nil) {
        self.onURL = onURL
        self.apiHandler = api
        stop()
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = NWEndpoint.hostPort(
            host: .ipv4(.loopback), port: NWEndpoint.Port(rawValue: Self.port)!)
        guard let listener = try? NWListener(using: params) else { return }
        listener.newConnectionHandler = { [weak self] conn in
            self?.handle(conn)
        }
        listener.start(queue: queue)
        self.listener = listener
    }

    /// Accept paired-device tokens (MDXP) alongside the local API token.
    public func setAdditionalTokenVerifier(_ verify: ((String) -> Bool)?) {
        additionalTokenVerifier = verify
    }

    /// Route `POST /mdxp` (+ `GET /mdxp/events`) through a JSON-RPC handler.
    public func setMDXPHandler(_ handler: ((Data) -> Data)?) {
        mdxpHandler = handler
    }

    /// Route async REST paths (torrents, video info) through an async handler.
    public func setAsyncAPIHandler(_ handler: (@Sendable (String, String, Data) async -> Data?)?) {
        asyncAPIHandler = handler
    }

    /// Enable `Idempotency-Key` replay on mutating requests.
    public func setIdempotency(_ store: AutomationIdempotency?) {
        idempotency = store
    }

    /// Install the pre-handoff feasibility check (see `urlValidator`). Pass nil
    /// to accept everything again.
    public func setURLValidator(_ validator: ((String) -> Bool)?) {
        urlValidator = validator
    }

    /// Test seam: install the handlers without binding the port, so `process`
    /// can be exercised directly against fabricated HTTP requests.
    func configure(onURL: @escaping (String, [String: String], String?, [String]) -> Void,
                   apiHandler: ((String, String, Data) -> Data)? = nil,
                   mdxpHandler: ((Data) -> Data)? = nil,
                   additionalTokenVerifier: ((String) -> Bool)? = nil) {
        self.onURL = onURL
        self.apiHandler = apiHandler
        self.mdxpHandler = mdxpHandler
        self.additionalTokenVerifier = additionalTokenVerifier
    }

    public func stop() {
        listener?.cancel()
        listener = nil
        for conn in sseClients.values { conn.cancel() }
        sseClients.removeAll()
        mdxpEventClients.removeAll()
    }

    /// Push one task-event frame to every subscriber. Called from the main
    /// actor; the actual socket writes are serialized on `queue`.
    ///
    /// `/events` clients get the legacy `event: task` frame with the flat task
    /// JSON. `/mdxp/events` clients get a JSON-RPC 2.0 notification:
    /// `event: message` + `data: {"jsonrpc":"2.0","method":"task.updated","params":{...}}`.
    public func broadcast(_ json: String) {
        queue.async { [weak self] in
            guard let self else { return }
            let restFrame = "event: task\ndata: \(json)\n\n"
            // Wrap the flat task object as the `params` of a JSON-RPC
            // notification. `json` is already a serialized object, so string
            // interpolation avoids a redundant parse/serialize round-trip.
            let rpcFrame = "event: message\n"
                + #"data: {"jsonrpc":"2.0","method":"task.updated","params":\#(json)}"#
                + "\n\n"
            for (key, conn) in self.sseClients {
                let frame = self.mdxpEventClients.contains(key) ? rpcFrame : restFrame
                conn.send(content: frame.data(using: .utf8),
                          completion: .contentProcessed { [weak self] error in
                              guard error != nil else { return }
                              self?.queue.async {
                                  self?.sseClients.removeValue(forKey: key)
                                  self?.mdxpEventClients.remove(key)
                              }
                          })
            }
        }
    }

}
