import Foundation
import SiphonBridge

/// Native Messaging gateway between the browser extension and the Siphon app.
///
/// Chrome starts this process and speaks the framed stdio protocol. The app
/// publishes its bearer token to a 0600 file (`LocalAuthBootstrap`), which this
/// gateway reads directly — the token is never fetched over the network.
///
/// Two message families are accepted:
///
/// - **MDM-style** flat JSON: `{hello|rules}`, `{recent}`, `{downloadAct}`,
///   `{video}` (the button over a video: the app resolves the page with yt-dlp)
///   and a download (`{url, referrer, cookies, userAgent, filename, …}` with no
///   `type`). They are forwarded to the app's loopback API (`/rules`, `/recent`,
///   `/act`, `/browser/video`, `/browser/add`) so the extension keeps one contract.
/// - **Legacy Siphon**: `{type:"add"|"ping"|"recent"}` used by older builds and
///   by scripts that only know the small `add` shape.
///
/// Exits when stdin reaches EOF.
let baseURL = "http://127.0.0.1:17801"
var cachedToken: String?
/// `currentToken` is read from the read loop and from in-flight video work.
let tokenLock = NSLock()
/// Replies are written from both the read loop and video work.
let writeQueue = DispatchQueue(label: "SiphonNM.stdout")
/// In-flight video hand-offs; the gateway exits only after they answer.
let videoWork = DispatchGroup()

func request(_ method: String, _ path: String, body: [String: Any]? = nil,
             token: String? = nil, timeout: TimeInterval = 6) -> (status: Int, data: Data) {
    guard let url = URL(string: baseURL + path) else { return (0, Data()) }
    var req = URLRequest(url: url)
    req.httpMethod = method
    req.timeoutInterval = timeout
    if let token {
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
    }
    if let body, let data = try? JSONSerialization.data(withJSONObject: body) {
        req.httpBody = data
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
    }
    var status = 0
    var payload = Data()
    let sem = DispatchSemaphore(value: 0)
    URLSession.shared.dataTask(with: req) { data, response, _ in
        if let http = response as? HTTPURLResponse { status = http.statusCode }
        payload = data ?? Data()
        sem.signal()
    }.resume()
    _ = sem.wait(timeout: .now() + timeout + 2)
    return (status, payload)
}

func fetchToken() -> String? {
    // Test seam for the restart E2E harness (the app is launched with the same
    // value); a browser-launched gateway never sees this variable.
    if let override = ProcessInfo.processInfo.environment["SIPHON_LOCAL_API_TOKEN"],
       !override.isEmpty { return override }
    // Out-of-band: /ping is unauthenticated and never discloses the token.
    // Re-reading on 401 also picks up a token rotated in Settings.
    return LocalAuthBootstrap.read()
}

func currentToken() -> String? {
    tokenLock.lock()
    defer { tokenLock.unlock() }
    if let cachedToken { return cachedToken }
    cachedToken = fetchToken()
    return cachedToken
}

func invalidateToken() {
    tokenLock.lock()
    cachedToken = nil
    tokenLock.unlock()
}

/// Authenticated call with one retry: a token rotated while the app is running
/// must not make every later hand-off fail until the browser restarts.
func authed(_ method: String, _ path: String,
            body: [String: Any]? = nil,
            timeout: TimeInterval = 6) -> (status: Int, data: Data) {
    var token = currentToken()
    var result = request(method, path, body: body, token: token, timeout: timeout)
    if result.status == 401 {
        invalidateToken()
        token = currentToken()
        result = request(method, path, body: body, token: token, timeout: timeout)
    }
    return result
}

func respond(_ object: [String: Any]) {
    // Video work answers off the read loop; one frame at a time on stdout so
    // two replies can never interleave.
    writeQueue.sync { _ = NativeMessagingFraming.writeMessage(object) }
}

func jsonObject(_ data: Data) -> [String: Any]? {
    (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
}

func isTrue(_ value: Any?) -> Bool {
    if let b = value as? Bool { return b }
    if let n = value as? NSNumber { return n.boolValue }
    return false
}

/// Answer for a control message the app could not serve: `why` is what MDM's
/// extension uses to tell "not running" from "I won't take this one".
func failure(_ status: Int, _ data: Data) -> [String: Any] {
    let reason = (jsonObject(data)?["error"] as? String)
        ?? String(data: data, encoding: .utf8)
        ?? ""
    if status == 0 {
        return ["ok": false, "why": "not-running",
                "error": "Siphon 未运行或本地控制接口未开启"]
    }
    if status == 401 || status == 403 {
        return ["ok": false, "why": "not-running",
                "error": "本地令牌无效。请在 Siphon 设置 → 集成 中确认本地控制接口已开启"]
    }
    return ["ok": false, "why": status >= 500 ? "not-running" : "refused",
            "error": reason.isEmpty ? "Siphon 返回 HTTP \(status)" : reason]
}

// MARK: - starting the app

/// A shipped gateway lives in `Siphon.app/Contents/Resources`; in a `swift build`
/// checkout there is no bundle, and the browser's copy can never start one.
func appBundleURL() -> URL? {
    let exe = URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath()
    let candidate = exe.deletingLastPathComponent()   // Resources
        .deletingLastPathComponent()                  // Contents
        .deletingLastPathComponent()                  // Siphon.app
    return candidate.pathExtension == "app" ? candidate : nil
}

/// A hand-off must not be lost because Siphon was closed: start it the way MDM's
/// helper does (behind the browser, `-g`) and wait briefly for the control port.
func startAppIfNeeded() {
    guard ProcessInfo.processInfo.environment["SIPHON_NM_NO_AUTOSTART"] != "1",
          let bundle = appBundleURL(),
          request("GET", "/ping").status != 200 else { return }
    let child = Process()
    child.executableURL = URL(fileURLWithPath: "/usr/bin/open")
    child.arguments = ["-g", bundle.path]
    do { try child.run() } catch { return }
    child.waitUntilExit()
    for _ in 0..<50 {
        if request("GET", "/ping").status == 200 { return }
        Thread.sleep(forTimeInterval: 0.2)
    }
}

// MARK: - MDM-style messages

/// A download hand-off may start the app; a control/monitoring message may not
/// (MDM's `recent` and `downloadAct` never launch anything).
func handoffCall(_ path: String, body: [String: Any],
                 timeout: TimeInterval = 6) -> (status: Int, data: Data) {
    var result = authed("POST", path, body: body, timeout: timeout)
    if result.status == 0 {
        startAppIfNeeded()
        invalidateToken()
        result = authed("POST", path, body: body, timeout: timeout)
    }
    return result
}

func handleRules(_ message: [String: Any]) {
    let (status, data) = authed("POST", "/rules", body: message)
    guard status == 200, let reply = jsonObject(data) else {
        respond(failure(status, data))
        return
    }
    // The app's answer already has the wire shape (ok/types/capture/…).
    respond(reply)
}

func handleRecent() {
    let (status, data) = authed("GET", "/recent")
    guard status == 200, let object = jsonObject(data) else {
        respond(failure(status, data))
        return
    }
    respond(["ok": true, "recent": object["recent"] ?? []])
}

func handleAct(_ act: [String: Any]) {
    let (status, data) = authed("POST", "/act", body: act)
    guard status == 200, let reply = jsonObject(data) else {
        respond(failure(status, data))
        return
    }
    respond(reply)
}

/// The floating video button's hand-off: the app resolves the video's page with
/// yt-dlp, which reads the site and can take far longer than a plain add. The
/// app's answer already carries `why` (`no-ytdlp` / `unresolved` / `drm`), so it
/// is forwarded untouched — the button turns it into a specific message.
func handleVideo(_ message: [String: Any]) {
    let (status, data) = handoffCall("/browser/video", body: message, timeout: 60)
    guard status == 200, let reply = jsonObject(data) else {
        respond(failure(status, data))
        return
    }
    respond(reply)
}

/// A flat download hand-off. Everything the browser knows travels unchanged;
/// the app decides which fields it can use (cookies, referrer, UA, file name,
/// final URL, form data…) and ignores the rest.
func handleHandoff(_ message: [String: Any]) {
    guard let url = message["url"] as? String, !url.isEmpty else {
        respond(["ok": false, "why": "refused", "error": "missing url"])
        return
    }
    let (status, data) = handoffCall("/browser/add", body: message)
    guard status == 200, let reply = jsonObject(data) else {
        respond(failure(status, data))
        return
    }
    respond(reply["ok"] as? Bool == true
            ? ["ok": true]
            : failure(status, data))
}

// MARK: - dispatch

func handle(_ message: [String: Any]) {
    let type = (message["type"] as? String) ?? ""

    switch type {
    case "ping":
        let (status, _) = request("GET", "/ping")
        if status != 200 {
            respond(["ok": false, "why": "not-running",
                     "error": "Siphon 未运行或本地控制接口未开启"])
        } else if currentToken() == nil {
            respond(["ok": false, "why": "not-running",
                     "error": "未找到本地令牌文件，请在 Siphon 设置 → 集成 中开启本地控制接口并重新生成令牌"])
        } else {
            respond(["ok": true, "app": "Siphon"])
        }

    case "recent":
        handleRecent()

    case "video":
        handleVideo(message)

    case "add":
        // Legacy shape. Kept for older extension builds and scripts.
        var payload: [String: Any] = [:]
        if let url = message["url"] as? String { payload["url"] = url }
        if let name = message["name"] as? String { payload["name"] = name }
        if let headers = message["headers"] as? [String: String] { payload["headers"] = headers }
        if let checksum = message["checksum"] as? String { payload["checksum"] = checksum }
        if let mirrors = message["mirrors"] as? [String], !mirrors.isEmpty {
            payload["mirrors"] = mirrors
        }
        let (status, data) = handoffCall("/add", body: payload)
        if status == 200 {
            respond(["ok": true])
        } else {
            respond(failure(status, data))
        }

    default:
        // MDM's extension sends no `type`: the keys themselves say what it is.
        if isTrue(message["hello"]) || isTrue(message["rules"]) {
            handleRules(message)
        } else if isTrue(message["video"]) {
            // MDM's video button: `{video:true, url, src, title, cookies}`.
            handleVideo(message)
        } else if message["recent"] != nil {
            handleRecent()
        } else if let act = message["downloadAct"] as? [String: Any] {
            handleAct(act)
        } else if message["url"] is String {
            handleHandoff(message)
        } else if let action = message["action"] as? String, action == "recent" {
            handleRecent()
        } else {
            respond(["ok": false, "error": "unknown message"])
        }
    }
}

/// A video hand-off waits on yt-dlp while the app reads the site, which takes
/// seconds. Serving it inline would stall every other browser message behind it:
/// a download clicked during a resolve would hit the extension's native timeout
/// and be pushed onto the HTTP fallback. Only this family leaves the read loop.
func isVideoHandoff(_ message: [String: Any]) -> Bool {
    isTrue(message["video"]) || (message["type"] as? String) == "video"
}

while let message = NativeMessagingFraming.readMessage() {
    if isVideoHandoff(message) {
        videoWork.enter()
        DispatchQueue.global(qos: .userInitiated).async {
            handle(message)
            videoWork.leave()
        }
    } else {
        handle(message)
    }
}
// stdin closed: let outstanding video answers finish before the process ends.
videoWork.wait()