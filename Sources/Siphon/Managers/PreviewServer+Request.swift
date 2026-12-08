import Foundation
import Network

/// Request parsing, routing and response framing for `PreviewServer`.
///
/// Everything here is transport plumbing: read until the header block is
/// complete, reject anything that is not loopback + bearer-token, then hand the
/// byte range to the streaming pump in `PreviewServer+Streaming.swift`.
extension PreviewServer {

    // MARK: - connection handling

    func handle(_ conn: NWConnection) {
        conn.start(queue: queue)
        var buffer = Data()
        func read() {
            conn.receive(minimumIncompleteLength: 1, maximumLength: 64 * 1024) { [weak self] data, _, _, error in
                guard let self else { conn.cancel(); return }
                if let data, !data.isEmpty { buffer.append(data) }
                if error != nil {
                    conn.cancel()
                    return
                }
                guard PreviewServer.hasHeaderBlock(buffer) else {
                    read()
                    return
                }
                self.serve(conn, request: buffer)
            }
        }
        read()
    }

    static func hasHeaderBlock(_ data: Data) -> Bool {
        data.range(of: Data([0x0D, 0x0A, 0x0D, 0x0A])) != nil
    }

    private func serve(_ conn: NWConnection, request: Data) {
        guard let raw = String(data: request, encoding: .utf8) else {
            send(conn, status: "400 Bad Request", body: "bad request")
            return
        }
        let lines = raw.components(separatedBy: "\r\n")
        let parts = (lines.first ?? "").split(separator: " ")
        guard parts.count >= 2 else {
            send(conn, status: "400 Bad Request", body: "bad request")
            return
        }
        let method = String(parts[0]).uppercased()
        guard method == "GET" || method == "HEAD" else {
            send(conn, status: "405 Method Not Allowed", body: "method not allowed")
            return
        }
        guard Self.isLoopbackHost(lines) else {
            send(conn, status: "403 Forbidden", body: "invalid host")
            return
        }

        let target = String(parts[1])
        let split = target.split(separator: "?", maxSplits: 1, omittingEmptySubsequences: false)
        let path = String(split[0])
        let query = split.count > 1 ? String(split[1]) : ""
        guard !token.isEmpty,
              let tokenValue = PreviewServer.queryValue("token", in: query),
              PreviewServer.constantTimeEqual(tokenValue, token) else {
            send(conn, status: "403 Forbidden", body: "invalid token")
            return
        }
        let prefix = "/preview/"
        guard path.hasPrefix(prefix),
              let id = UUID(uuidString: String(path.dropFirst(prefix.count))),
              let entry = registry.entry(for: id) else {
            send(conn, status: "404 Not Found", body: "unknown preview")
            return
        }

        let filesize = PreviewServer.fileSize(entry.fileURL)
        let total = entry.totalBytes > 0 ? entry.totalBytes : filesize
        guard total > 0 else {
            send(conn, status: "503 Service Unavailable", body: "not started")
            return
        }

        let rangeHeader = PreviewServer.header(named: "Range", in: lines)
        let range = PreviewServer.parseRange(rangeHeader, total: total)
        guard !range.invalid, range.start < total, range.end >= range.start else {
            send(conn, status: "416 Range Not Satisfiable",
                 extraHeaders: ["Content-Range": "bytes */\(total)"],
                 body: "range")
            return
        }

        let contentType = PreviewServer.contentType(for: entry.fileURL)
        let length = range.end - range.start + 1
        let head = "HTTP/1.1 206 Partial Content\r\n"
            + "Content-Type: \(contentType)\r\n"
            + "Content-Length: \(length)\r\n"
            + "Content-Range: bytes \(range.start)-\(range.end)/\(total)\r\n"
            + "Accept-Ranges: bytes\r\n"
            + "Cache-Control: no-store\r\n"
            + "Connection: close\r\n\r\n"
        let isHead = method == "HEAD"
        conn.send(content: head.data(using: .utf8), completion: .contentProcessed { _ in
            // Cancel only after the headers are flushed; cancelling immediately
            // can reset the connection and leave the client without a status.
            if isHead { conn.cancel() }
        })

        if isHead { return }
        // The blocking wait/stream pair used to park a GCD worker for up to 30 s
        // each; run it as a Task so a slow origin costs no thread.
        Task { [weak self] in
            guard let self else { conn.cancel(); return }
            guard await self.waitUntilAvailable(taskID: id, fileURL: entry.fileURL,
                                                offset: range.start, timeout: 30) else {
                conn.cancel()
                return
            }
            await self.stream(conn, taskID: id, fileURL: entry.fileURL,
                              start: range.start, end: range.end, total: total)
        }
    }

    // MARK: - helpers

    private static let loopbackHosts: Set<String> = ["127.0.0.1", "localhost", "::1"]

    /// DNS-rebinding guard. A request with no Host header used to be accepted:
    /// a raw loopback socket could omit it entirely and skip the check.
    static func isLoopbackHost(_ lines: [String]) -> Bool {
        guard let host = header(named: "Host", in: lines),
              !host.isEmpty,
              let name = hostName(from: host) else { return false }
        return loopbackHosts.contains(name)
    }

    /// Strip an optional port and IPv6 brackets: `[::1]:17803` → `::1`.
    static func hostName(from host: String) -> String? {
        let value = host.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !value.isEmpty else { return nil }
        if value.hasPrefix("[") {
            guard let close = value.firstIndex(of: "]") else { return nil }
            let inner = String(value[value.index(after: value.startIndex)..<close])
            return inner.isEmpty ? nil : inner
        }
        if value.filter({ $0 == ":" }).count > 1 { return value }
        let name = String(value.split(separator: ":").first ?? "")
        return name.isEmpty ? nil : name
    }

    private static func header(named name: String, in lines: [String]) -> String? {
        for line in lines.dropFirst() {
            guard let idx = line.firstIndex(of: ":") else { continue }
            let field = String(line[..<idx]).trimmingCharacters(in: .whitespaces)
            if field.lowercased() == name.lowercased() {
                return String(line[line.index(after: idx)...]).trimmingCharacters(in: .whitespaces)
            }
        }
        return nil
    }

    private func send(_ conn: NWConnection, status: String,
                      extraHeaders: [String: String] = [:], body: String) {
        var head = "HTTP/1.1 \(status)\r\nContent-Type: text/plain; charset=utf-8\r\n"
            + "Content-Length: \(body.utf8.count)\r\nConnection: close\r\n"
        for (k, v) in extraHeaders { head += "\(k): \(v)\r\n" }
        head += "\r\n"
        conn.send(content: (head + body).data(using: .utf8),
                  completion: .contentProcessed { _ in conn.cancel() })
    }

    static func queryValue(_ name: String, in query: String) -> String? {
        for pair in query.split(separator: "&") {
            let kv = pair.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
            guard kv.count == 2, String(kv[0]) == name else { continue }
            return String(kv[1])
        }
        return nil
    }

    /// Parse a single `bytes=` range. A missing header means "whole file".
    static func parseRange(_ raw: String?, total: Int64) -> ByteRange {
        guard var value = raw?.trimmingCharacters(in: .whitespacesAndNewlines),
              !value.isEmpty else {
            return ByteRange(start: 0, end: total - 1, invalid: false)
        }
        guard value.hasPrefix("bytes=") else {
            return ByteRange(start: 0, end: -1, invalid: true)
        }
        value = String(value.dropFirst("bytes=".count))
        guard !value.contains(",") else {
            return ByteRange(start: 0, end: -1, invalid: true)
        }
        let halves = value.split(separator: "-", maxSplits: 1, omittingEmptySubsequences: false)
        guard halves.count == 2 else {
            return ByteRange(start: 0, end: -1, invalid: true)
        }
        let left = String(halves[0]), right = String(halves[1])
        if left.isEmpty {
            // Suffix range: last N bytes.
            guard let n = Int64(right), n > 0 else {
                return ByteRange(start: 0, end: -1, invalid: true)
            }
            let start = max(0, total - n)
            return ByteRange(start: start, end: total - 1, invalid: false)
        }
        guard let start = Int64(left), start >= 0 else {
            return ByteRange(start: 0, end: -1, invalid: true)
        }
        var end = right.isEmpty ? total - 1 : (Int64(right) ?? -1)
        if end < 0 { return ByteRange(start: 0, end: -1, invalid: true) }
        end = min(end, total - 1)
        if start >= total || end < start {
            return ByteRange(start: start, end: end, invalid: true)
        }
        return ByteRange(start: start, end: end, invalid: false)
    }
}
