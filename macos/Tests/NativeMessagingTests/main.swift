import Foundation

// Regression test for NativeMessagingServer's request parsing. The old code read
// only one 64 KB chunk, so a TCP-split or large POST lost its body. The fix keeps
// reading until `hasCompleteRequest` sees a full header + body. We unit-test the
// request-completeness predicate and the parser directly.

var failures = 0
func check(_ ok: Bool, _ label: String, _ detail: String = "") {
    print("\(ok ? "PASS" : "FAIL")  \(label)\(detail.isEmpty ? "" : ": \(detail)")")
    if !ok { failures += 1 }
}

// The server now requires a bearer token on everything except /ping. Tests run
// with a fixed token so they never touch the login keychain.
LocalAuthToken.testingToken = "test-token"

let s = NativeMessagingServer()
let hdr = "POST /add HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer test-token\r\nContent-Type: application/json\r\nContent-Length: 30\r\n\r\n"
let body = "{\"url\":\"https://x.test/a.bin\"}"
let full = Data((hdr + body).utf8)

// A header that arrives before its body must be reported incomplete so the server
// keeps reading, instead of dropping the body.
check(!s.hasCompleteRequest(Data(hdr.utf8)), "split header-only request is incomplete")
check(s.hasCompleteRequest(full), "full request (header + body) is complete")

// GET has no body; headers alone are enough.
let getReq = "GET /ping HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"
check(s.hasCompleteRequest(Data(getReq.utf8)), "GET request is complete from headers")

// End-to-end parsing still works.
if let resp = String(data: s.process(full), encoding: .utf8) {
    check(resp.contains("\"ok\":true"), "POST /add returns ok")
} else { check(false, "process produced no response") }
if let resp = String(data: s.process(Data(getReq.utf8)), encoding: .utf8) {
    check(resp.contains("\"app\":\"Siphon\""), "GET /ping returns app banner")
} else { check(false, "process produced no response") }

// Multi-byte UTF-8 body: a CJK filename in the URL. Body length must be counted in
// BYTES, not Swift characters — otherwise the predicate would never see "enough"
// characters for a multi-byte payload and would hang waiting for more bytes.
let mbBodyStr = "{\"url\":\"https://x.test/中文文件名.bin\"}"
let mbBody = mbBodyStr.data(using: .utf8)!
let mbLen = mbBody.count
check(mbLen > mbBodyStr.count, "multibyte body has more bytes than characters (sanity)")
let mbHdr = "POST /add HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer test-token\r\nContent-Type: application/json\r\nContent-Length: \(mbLen)\r\n\r\n"
let mbFull = Data(mbHdr.utf8) + mbBody
check(s.hasCompleteRequest(mbFull), "multibyte UTF-8 POST body measured by bytes, not characters")
check(!s.hasCompleteRequest(Data(mbHdr.utf8)), "multibyte POST split header-only is incomplete")
// And the full multi-byte request still parses correctly (URL preserved).
if let resp = String(data: s.process(mbFull), encoding: .utf8) {
    check(resp.contains("\"ok\":true"), "multibyte POST /add returns ok")
} else { check(false, "process produced no response for multibyte body") }

// MARK: - headers passthrough + checksum + REST API routing

do {
    let srv = NativeMessagingServer()
    var captured: (url: String, options: [String: String], checksum: String?, mirrors: [String])?
    srv.configure(onURL: { url, options, checksum, mirrors in
        captured = (url, options, checksum, mirrors)
    })
    // Extension background.js replays the page request: headers dict + referer
    // folded in, checksum from the popup's verify field, plus mirror URLs.
    let addBody = #"{"url":"https://host.test/f.zip","headers":{"User-Agent":"SiphonTest/1.0","Referer":"https://host.test/page","Cookie":"k=v\r\nX-Injected: 1"},"checksum":"sha256:abc123","mirrors":["https://cdn.test/f.zip","https://mirror.test/f.zip"]}"#
    let addReq = "POST /add HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer test-token\r\nContent-Length: \(addBody.utf8.count)\r\n\r\n" + addBody
    let resp = srv.process(Data(addReq.utf8))
    check(String(data: resp, encoding: .utf8)!.contains("\"ok\":true"), "/add with headers accepted")
    guard let cap = captured else {
        check(false, "handler captured add payload")
        if failures == 0 { print("NATIVE MESSAGING TESTS PASSED") }
        else { print("NATIVE MESSAGING TESTS FAILED: \(failures)"); exit(1) }
        exit(1)
    }
    check(cap.url == "https://host.test/f.zip", "url captured")
    check(cap.options["User-Agent"] == "SiphonTest/1.0", "User-Agent header passed through")
    check(cap.options["Referer"] == "https://host.test/page", "Referer header passed through")
    check(cap.options["Cookie"] == "k=v X-Injected: 1" || cap.options["Cookie"] == "k=vX-Injected: 1",
          "CRLF stripped from header values", "got \(cap.options["Cookie"] ?? "nil")")
    check(cap.checksum == "sha256:abc123", "checksum passed through")
    check(cap.mirrors == ["https://cdn.test/f.zip", "https://mirror.test/f.zip"],
          "mirrors passed through")

    // REST surface routes through apiHandler with method/path/body intact.
    var routed: (method: String, path: String, body: String)?
    let srv2 = NativeMessagingServer()
    srv2.configure(onURL: { _, _, _, _ in },
                   apiHandler: { method, path, body in
                       routed = (method, path, String(data: body, encoding: .utf8) ?? "")
                       return Data(#"{"ok":true,"tasks":[]}"#.utf8)
                   })
    let tasksReq = "GET /tasks HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer test-token\r\n\r\n"
    let r1 = String(data: srv2.process(Data(tasksReq.utf8)), encoding: .utf8) ?? ""
    check(r1.contains("200 OK") && r1.contains("\"ok\":true"), "GET /tasks routed to api handler",
          "got \(r1.prefix(60))")
    check(routed?.method == "GET" && routed?.path == "/tasks", "routing captured GET /tasks")

    let pauseBody = #"{"id":"11111111-2222-3333-4444-555555555555"}"#
    let pauseReq = "POST /pause HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer test-token\r\nContent-Length: \(pauseBody.utf8.count)\r\n\r\n" + pauseBody
    let r2 = String(data: srv2.process(Data(pauseReq.utf8)), encoding: .utf8) ?? ""
    check(r2.contains("200 OK"), "POST /pause routed to api handler")
    check(routed?.method == "POST" && routed?.path == "/pause" && routed?.body == pauseBody,
          "routing captured POST /pause with body")

    // Unknown paths fall through to the api handler too (which answers 404-ish).
    let nfReq = "GET /nope HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer test-token\r\n\r\n"
    let r3 = String(data: srv2.process(Data(nfReq.utf8)), encoding: .utf8) ?? ""
    check(routed?.path == "/nope", "unknown path reaches api handler for store-side 404")
    _ = r3
}

// MARK: - MDM-style control messages (hello / rules, flat hand-off, act)

do {
    let srv = NativeMessagingServer()
    var routedPath = ""
    var routedBody = ""
    srv.configure(onURL: { _, _, _, _ in },
                  apiHandler: { _, path, body in
                      routedPath = path
                      routedBody = String(data: body, encoding: .utf8) ?? ""
                      return Data(#"{"ok":true,"types":"ZIP PDF MP4"}"#.utf8)
                  })
    func post(_ path: String, _ body: String) -> String {
        let req = "POST \(path) HTTP/1.1\r\nHost: 127.0.0.1\r\n"
            + "Authorization: Bearer test-token\r\nContent-Length: \(body.utf8.count)\r\n\r\n"
            + body
        return String(data: srv.process(Data(req.utf8)), encoding: .utf8) ?? ""
    }

    let rulesBody = #"{"hello":true,"userAgent":"Mozilla/5.0 Brave/126.0","brands":["Brave"],"v":"0.9.0"}"#
    let rulesResp = post("/rules", rulesBody)
    check(routedPath == "/rules", "hello routed to /rules", "got \(routedPath)")
    check(rulesResp.contains("200 OK") && rulesResp.contains("ZIP PDF MP4"),
          "rules answer passes through unchanged")

    let handoff = #"{"url":"https://x.test/f.zip","referrer":"https://x.test/p","cookies":"a=b","filename":"f.zip"}"#
    _ = post("/browser/add", handoff)
    check(routedPath == "/browser/add", "flat hand-off routed to /browser/add", "got \(routedPath)")
    check(routedBody == handoff, "hand-off body forwarded verbatim")

    _ = post("/extension-seen", #"{"browser":"Brave","version":"0.9.0"}"#)
    check(routedPath == "/extension-seen", "extension-seen routed")

    _ = post("/act", #"{"act":"pause","id":"11111111-2222-3333-4444-555555555555"}"#)
    check(routedPath == "/act", "download act routed")
}

// MARK: - the video button's page-resolution path

// `POST /browser/video` looks like a hand-off but waits on yt-dlp, so it must
// reach the async surface; the sync hop would block the main actor for seconds.
do {
    let srv = NativeMessagingServer()
    srv.setAsyncAPIHandler { _, _, _ in Data(#"{"ok":true}"#.utf8) }
    func asyncPath(_ method: String, _ path: String) -> Bool {
        let body = #"{"video":true,"url":"https://www.youtube.com/watch?v=abc123"}"#
        let req = "\(method) \(path) HTTP/1.1\r\nHost: 127.0.0.1\r\n"
            + "Authorization: Bearer t\r\nContent-Length: \(body.utf8.count)\r\n\r\n" + body
        return srv.isAsyncRESTRequest(Data(req.utf8))
    }
    check(asyncPath("POST", "/browser/video"),
          "video hand-off routed to the async surface")
    check(asyncPath("POST", "/browser/add"), "flat hand-off stays async")
    check(!asyncPath("POST", "/rules"), "rules stays on the sync path")
}

// MARK: - capture rules answer

check(BrowserCaptureRules.browserName(
    userAgent: "Mozilla/5.0 (Macintosh) AppleWebKit/537.36 Chrome/126 Safari/537.36",
    brands: ["Brave"]) == "Brave", "brands win for Brave")
check(BrowserCaptureRules.browserName(
    userAgent: "Mozilla/5.0 (Macintosh) AppleWebKit/537.36 Chrome/126 Safari/537.36 Edg/126",
    brands: []) == "Microsoft Edge", "Edge UA recognised")
check(BrowserCaptureRules.browserName(
    userAgent: "Mozilla/5.0 (Macintosh) AppleWebKit/537.36 Chrome/126 Safari/537.36",
    brands: ["Google Chrome"]) == "Google Chrome", "Chrome UA recognised")
check(BrowserCaptureRules.browserName(
    userAgent: "Mozilla/5.0 (Macintosh) Gecko/20100101 Firefox/128.0",
    brands: []) == "Firefox", "Firefox UA recognised")

let on = BrowserCaptureRules.answer(browser: "Google Chrome", appVersion: "9.9.9",
                                    integrationOn: true)
check(on["ok"] as? Bool == true, "rules answer ok")
check(on["videoIntent"] as? Bool == true,
      "rules answer advertises the video hand-off capability")
check(on["version"] as? String == "9.9.9", "rules answer carries app version")
check(!(on["types"] as? String ?? "").isEmpty, "rules answer carries file types")
check(on["capture"] as? Bool == true, "capture on when integration is on")
check(on["captureOff"] == nil, "no captureOff while capturing")

let off = BrowserCaptureRules.answer(browser: "Google Chrome", appVersion: "9.9.9",
                                     integrationOn: false)
check(off["capture"] as? Bool == false, "capture off when integration is off")
check(off["captureOff"] as? String == "integration-off", "captureOff names the reason")

// One error vocabulary: body, `code` and status line all come from the same case.
// 401/403 used to answer with `{"ok":false,"error":…}` and no `code` at all, and
// the REST path dressed every `not_found` / `conflict` up as `400 Bad Request`.
let allErrors: [AutomationError] = [
    .invalidParams("bad"), .unauthorized, .forbidden, .notFound("nope"),
    .conflict("taken"), .idempotencyConflict, .upstreamFailure("net"),
    .internalError("boom"),
]
for error in allErrors {
    let object = (try? JSONSerialization.jsonObject(with: Data(error.body().utf8))) as? [String: Any]
    check(object?["code"] as? String == error.code, "body carries code \(error.code)")
    check(object?["ok"] as? Bool == false, "body says ok:false for \(error.code)")
    check(error.statusText.hasPrefix("\(error.httpStatus) "),
          "status line matches status for \(error.code)")
    check(AutomationError(code: error.code).statusText == error.statusText,
          "code decodes back to the same status for \(error.code)")
}
check(AutomationError.forbidden.body(reason: "invalid host")
        .contains(#""error":"invalid host""#),
      "reason overrides the canned message without adding a case")
check(AutomationError.notFound("x").statusText == "404 Not Found",
      "not_found maps to 404, not the 400 the REST path used to send")
check(AutomationError.conflict("x").httpStatus == 409, "conflict maps to 409")

if failures == 0 { print("NATIVE MESSAGING TESTS PASSED") }
else { print("NATIVE MESSAGING TESTS FAILED: \(failures)"); exit(1) }
