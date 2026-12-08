import Foundation
import CryptoKit
import os
import OSLog

// 校验和验证与断点续传探测。
extension HTTPDownloadEngine {

    // MARK: - checksum

    func verifyChecksum(fileAt url: URL, spec: String) throws -> Bool {
        try ChecksumVerifier.verify(fileAt: url, spec: spec)
    }

    // MARK: - probe

    struct ProbeInfo {
        var total: Int64 = 0
        var canRange = false
        var etag: String?
        var lastModified: String?
        /// True when the server explicitly reported the size (Content-Length or
        /// a Content-Range total). total == 0 alone is ambiguous with "unknown".
        var knownTotal = false
    }

    func probe(url: URL, headers: [String: String],
                       task: DownloadTask? = nil) async throws -> ProbeInfo {
        var result = ProbeInfo()
        // HEAD 与 Range-GET 都被拒时，现在的行为是「空探测 → 单路 GET 再试」，
        // 这对「既不回 Content-Length 又不支持 Range」的服务器是对的；但 TCP
        // 层直接失败（代理端口没开、DNS 失败、连接被拒）时再试必然还是失败，
        // 只会让任务永远卡在 active 0 B。区分这两种情况：拿到过 HTTP 响应就
        // 继续宽容，纯连接错误则立即抛出（附上代理信息，方便定位死代理）。
        var connectError: Error?
        var gotHTTPResponse = false
        var head = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        head.timeoutInterval = DownloadDefaults.connectionTimeout
        head.httpMethod = "HEAD"
        for (k, v) in headers where !["dir", "out"].contains(k.lowercased()) {
            head.setValue(v, forHTTPHeaderField: k)
        }
        do {
            let (_, resp) = try await session(for: url, task: task).data(for: head)
            gotHTTPResponse = true
            if let http = resp as? HTTPURLResponse,
               (200...299).contains(http.statusCode) {
                if http.value(forHTTPHeaderField: "Content-Length") != nil { result.knownTotal = true }
                result.total = Int64(http.value(forHTTPHeaderField: "Content-Length") ?? "0") ?? 0
                result.canRange = (http.value(forHTTPHeaderField: "Accept-Ranges")?
                    .lowercased().contains("bytes")) ?? false
                result.etag = http.value(forHTTPHeaderField: "ETag")
                result.lastModified = http.value(forHTTPHeaderField: "Last-Modified")
                if result.total > 0 || result.canRange { return result }
            }
        } catch { connectError = error }
        // Zero-length Range GET fallback (also covers FTP, which ignores HEAD).
        var r2 = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        r2.timeoutInterval = DownloadDefaults.connectionTimeout
        r2.httpMethod = "GET"
        r2.setValue("bytes=0-0", forHTTPHeaderField: "Range")
        do {
            let (_, resp) = try await session(for: url, task: task).bytes(for: r2)
            gotHTTPResponse = true
            if let http = resp as? HTTPURLResponse {
                if http.statusCode == 206 {
                    result.canRange = true
                    let cr = http.value(forHTTPHeaderField: "Content-Range") ?? ""
                    if let slash = cr.firstIndex(of: "/") {
                        let denom = String(cr[cr.index(after: slash)...])
                            .trimmingCharacters(in: .whitespaces)
                        if denom != "*" {
                            result.knownTotal = true
                            result.total = Int64(denom) ?? 0
                        }
                    }
                    result.etag = http.value(forHTTPHeaderField: "ETag")
                    result.lastModified = http.value(forHTTPHeaderField: "Last-Modified")
                } else if (200...299).contains(http.statusCode) {
                    result.total = Int64(http.value(forHTTPHeaderField: "Content-Length") ?? "0") ?? 0
                    result.canRange = false
                    result.knownTotal = http.value(forHTTPHeaderField: "Content-Length") != nil
                }
            }
        } catch { connectError = connectError ?? error }
        if !gotHTTPResponse, let connectError {
            if ProxyRouter.shared.proxyDictionary(for: url) != nil {
                throw NetFailure.unknown("代理不可用（\(connectError.localizedDescription)）：请检查设置里的代理 / PAC 配置")
            }
            throw connectError
        }
        return result
    }

    /// Conditional-request probe (aria2 --conditional-get): HEAD with
    /// If-Modified-Since; true only on an explicit 304. Any failure or 200
    /// means "download normally".
    func notModified(url: URL, headers: [String: String],
                             task: DownloadTask? = nil) async -> Bool {
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData)
        req.timeoutInterval = DownloadDefaults.connectionTimeout
        req.httpMethod = "HEAD"
        for (k, v) in headers where !["dir", "out"].contains(k.lowercased()) {
            req.setValue(v, forHTTPHeaderField: k)
        }
        guard let (_, resp) = try? await session(for: url, task: task).data(for: req),
              let http = resp as? HTTPURLResponse else { return false }
        return http.statusCode == 304
    }

    static let httpDateFormatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(identifier: "GMT")
        f.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
        return f
    }()

    static func httpDate(_ date: Date) -> String {
        httpDateFormatter.string(from: date)
    }

    func fileSize(_ url: URL) -> Int64? {
        ((try? FileManager.default.attributesOfItem(atPath: url.path))?[.size] as? NSNumber)?.int64Value
    }

    func maxPartCursor(_ sc: DownloadSidecar) -> Int64 {
        // Sidecar.load guarantees >= 3 entries, but this helper is also called
        // from tests with hand-built payloads; stay defensive.
        sc.parts.compactMap { $0.count >= 3 ? $0[1] : nil }.max() ?? 0
    }

    func report(_ state: DownloadState, for id: UUID, error: Error? = nil) async {
        diagnostics.withLock { $0.state = state }
        await delegate?.engineDidChangeState(taskID: id, state: state, error: error)
    }
}
