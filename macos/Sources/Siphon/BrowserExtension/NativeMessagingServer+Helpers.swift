import Foundation

extension NativeMessagingServer {

    /// Only loopback names are ours; a rebound attacker domain resolving to
    /// 127.0.0.1 sends a foreign Host header and must be rejected.
    func isLocalHost(_ lines: [String]) -> Bool {
        let host = (header(named: "Host", in: lines) ?? "").lowercased()
        let hostName: String
        if host.hasPrefix("[") {                       // [::1]:8080
            hostName = String(host.prefix(while: { $0 != "]" }))
        } else {
            hostName = String(host.split(separator: ":").first ?? "")
        }
        // A request with no Host header is not a browser/HTTP client we trust;
        // accepting it let a raw socket skip the rebinding check entirely.
        if hostName.isEmpty { return false }
        return ["127.0.0.1", "localhost", "[::1", "::1"].contains(hostName)
    }

    /// Local API token or a paired MDXP device token.
    func authorized(_ presented: String) -> Bool {
        if LocalAuthToken.verify(presented) { return true }
        return additionalTokenVerifier?(presented) ?? false
    }

    func header(named name: String, in lines: [String]) -> String? {
        for line in lines.dropFirst() {
            guard let idx = line.firstIndex(of: ":") else { continue }
            let field = String(line[..<idx]).trimmingCharacters(in: .whitespaces)
            if field.lowercased() == name.lowercased() {
                return String(line[line.index(after: idx)...]).trimmingCharacters(in: .whitespaces)
            }
        }
        return nil
    }

    /// Deliberately no `Access-Control-Allow-Origin`: granting `*` let any web
    /// page read the task list (URLs can embed credentials) cross-origin.
    func http(_ status: String, _ body: String) -> Data {
        let payload = "HTTP/1.1 \(status)\r\nContent-Type: application/json\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n\(body)"
        return payload.data(using: .utf8) ?? Data()
    }

    /// Transport-level rejection. Path, status line and body all come from one
    /// `AutomationError`, so 401/403 answers carry the `code` `docs/API.md`
    /// promises instead of an `error` string no client can branch on.
    func reject(_ error: AutomationError,
                reason: String? = nil) -> Data {
        http(error.statusText, error.body(reason: reason))
    }

    /// Status line for a body produced further down the stack. `code` decides
    /// it — reading the status off a `"ok":false` substring labelled every
    /// `not_found` and `conflict` answer as `400 Bad Request`.
    func statusLine(forBody body: String) -> String {
        guard let data = body.data(using: .utf8),
              let dict = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              (dict["ok"] as? Bool) == false else { return "200 OK" }
        let code = dict["code"] as? String ?? "invalid_params"
        return AutomationError(code: code).statusText
    }

}
