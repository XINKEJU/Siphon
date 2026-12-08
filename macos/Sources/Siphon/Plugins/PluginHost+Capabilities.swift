import Foundation
import JavaScriptCore
import OSLog

extension PluginHost {

    // MARK: - capability: manifest permissions

    /// `"network:api.example.com"` / `"network:*.example.com"` → 主机模式；
    /// 其他任何权限字符串返回 nil（加载时据此拒绝）。
    static func networkHost(_ permission: String) -> String? {
        let prefix = "network:"
        guard permission.lowercased().hasPrefix(prefix) else { return nil }
        let raw = String(permission.dropFirst(prefix.count))
            .trimmingCharacters(in: .whitespaces)
            .lowercased()
        guard !raw.isEmpty, raw.count <= 253 else { return nil }
        let host = raw.hasPrefix("*.") ? String(raw.dropFirst(2)) : raw
        guard !host.isEmpty, host != "*" else { return nil }
        let allowed = CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyz0123456789.-")
        guard host.unicodeScalars.allSatisfy({ allowed.contains($0) }) else { return nil }
        return raw
    }

    static func hostAllowed(_ host: String, _ patterns: [String]) -> Bool {
        let h = host.lowercased()
        for pattern in patterns {
            if pattern.hasPrefix("*.") {
                let suffix = String(pattern.dropFirst(1))   // ".example.com"
                if h.hasSuffix(suffix), h.count > suffix.count { return true }
            } else if h == pattern {
                return true
            }
        }
        return false
    }

    // MARK: - capability: storage

    /// 每个插件一份的小型持久化 KV（`.storage.json`）。所有访问都发生在
    /// 插件执行队列上，因此不需要额外加锁。
    final class PluginStorage {
        static let maxBytes = 256 * 1024
        private let url: URL
        private var values: [String: Any]

        init(pluginDir: URL) {
            url = pluginDir.appendingPathComponent(".storage.json")
            if let data = try? Data(contentsOf: url),
               let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
                values = obj
            } else {
                values = [:]
            }
        }

        func get(_ key: String) -> Any? { values[key] }

        func keys() -> [String] { values.keys.sorted() }

        /// false = 键非法、值无法 JSON 序列化，或整体超出 256 KiB。
        @discardableResult
        func set(_ key: String, _ value: Any?) -> Bool {
            guard !key.isEmpty, key.count <= 128 else { return false }
            var next = values
            if let value {
                guard JSONSerialization.isValidJSONObject(["v": value]) else { return false }
                next[key] = value
            } else {
                next.removeValue(forKey: key)
            }
            guard let data = try? JSONSerialization.data(withJSONObject: next),
                  data.count <= Self.maxBytes else { return false }
            values = next
            try? data.write(to: url, options: .atomic)
            return true
        }
    }

    static func installStorage(for pluginDir: URL, into ctx: JSContext) {
        let storage = PluginStorage(pluginDir: pluginDir)
        let get: @convention(block) (String) -> JSValue? = { key in
            guard let value = storage.get(key) else { return JSValue(undefinedIn: ctx) }
            return JSValue(object: value, in: ctx)
        }
        let set: @convention(block) (String, Any?) -> Bool = { key, value in
            storage.set(key, value)
        }
        let remove: @convention(block) (String) -> Bool = { key in
            storage.set(key, nil)
        }
        let keys: @convention(block) () -> [String] = { storage.keys() }
        let obj = JSValue(newObjectIn: ctx)
        obj?.setObject(unsafeBitCast(get, to: AnyObject.self), forKeyedSubscript: "get")
        obj?.setObject(unsafeBitCast(set, to: AnyObject.self), forKeyedSubscript: "set")
        obj?.setObject(unsafeBitCast(remove, to: AnyObject.self), forKeyedSubscript: "remove")
        obj?.setObject(unsafeBitCast(keys, to: AnyObject.self), forKeyedSubscript: "keys")
        ctx.setObject(obj, forKeyedSubscript: "storage" as NSString)
    }

    // MARK: - capability: whitelisted network

    static func installFetch(allowedHosts: [String], into ctx: JSContext) {
        let fetch: @convention(block) (String, JSValue?) -> JSValue? = { urlString, options in
            fetchSync(urlString: urlString, options: options,
                      allowedHosts: allowedHosts, context: ctx)
        }
        ctx.setObject(unsafeBitCast(fetch, to: AnyObject.self),
                      forKeyedSubscript: "fetchSync" as NSString)
    }

    /// 同步 HTTP GET/POST（仅供插件调用，运行在插件执行队列上）：
    /// 白名单主机、8 秒超时、2 MiB 上限、不自动跟随重定向。
    static func fetchSync(urlString: String, options: JSValue?,
                                  allowedHosts: [String], context: JSContext) -> JSValue? {
        guard !allowedHosts.isEmpty else {
            return responseObject(context: context, status: 0,
                                  error: "插件未声明 network 权限")
        }
        guard let url = URL(string: urlString),
              let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https",
              let host = url.host, hostAllowed(host, allowedHosts) else {
            return responseObject(context: context, status: 0,
                                  error: "URL 不在插件的 network 白名单内")
        }
        var opts: [String: Any] = [:]
        for (key, value) in options?.toDictionary() ?? [:] {
            if let key = key as? String { opts[key] = value }
        }
        var request = URLRequest(url: url)
        request.timeoutInterval = 8
        request.httpMethod = ((opts["method"] as? String) ?? "GET").uppercased()
        guard request.httpMethod == "GET" || request.httpMethod == "POST" else {
            return responseObject(context: context, status: 0, error: "仅支持 GET/POST")
        }
        if let headers = opts["headers"] as? [AnyHashable: Any] {
            for (key, value) in headers {
                if let key = key as? String { request.setValue("\(value)", forHTTPHeaderField: key) }
            }
        }
        if let body = opts["body"] as? String {
            guard body.utf8.count <= 1 << 20 else {
                return responseObject(context: context, status: 0, error: "请求体超过 1 MiB")
            }
            request.httpBody = Data(body.utf8)
        }

        let delegate = PluginFetchDelegate(allowedHosts: allowedHosts)
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 8
        config.timeoutIntervalForResource = 9
        config.httpShouldSetCookies = false
        config.httpCookieAcceptPolicy = .never
        let session = URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        session.dataTask(with: request).resume()
        let finished = delegate.wait()
        return responseObject(context: context, status: delegate.statusCode,
                              body: delegate.body, headers: delegate.responseHeaders,
                              error: finished ? delegate.failure : "请求超时")
    }

    static func responseObject(context: JSContext, status: Int, body: Data? = nil,
                                       headers: [String: String] = [:],
                                       error: String? = nil) -> JSValue? {
        let obj = JSValue(newObjectIn: context)
        obj?.setObject(status, forKeyedSubscript: "status")
        obj?.setObject(status >= 200 && status < 300, forKeyedSubscript: "ok")
        obj?.setObject(JSValue(object: headers, in: context), forKeyedSubscript: "headers")
        if let body {
            if let text = String(data: body, encoding: .utf8) {
                obj?.setObject(text, forKeyedSubscript: "body")
            } else {
                obj?.setObject(body.base64EncodedString(), forKeyedSubscript: "bodyBase64")
            }
            obj?.setObject(body.count, forKeyedSubscript: "bytes")
        }
        if let error { obj?.setObject(error, forKeyedSubscript: "error") }
        return obj
    }

    final class PluginFetchDelegate: NSObject, URLSessionDataDelegate, @unchecked Sendable {
        static let maxBody = 2 * 1024 * 1024
        private let allowedHosts: [String]
        private let semaphore = DispatchSemaphore(value: 0)
        private let lock = NSLock()
        private var data = Data()
        private var status = 0
        private var headers: [String: String] = [:]
        private var failureText: String?
        private var overflow = false
        private var finished = false

        init(allowedHosts: [String]) { self.allowedHosts = allowedHosts }

        var statusCode: Int { lock.lock(); defer { lock.unlock() }; return status }
        var body: Data { lock.lock(); defer { lock.unlock() }; return data }
        var responseHeaders: [String: String] {
            lock.lock(); defer { lock.unlock() }; return headers
        }
        var failure: String? { lock.lock(); defer { lock.unlock() }; return failureText }

        func wait() -> Bool { semaphore.wait(timeout: .now() + 9) == .success }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask,
                        didReceive response: URLResponse,
                        completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
            lock.lock()
            status = (response as? HTTPURLResponse)?.statusCode ?? 0
            var merged: [String: String] = [:]
            for (key, value) in (response as? HTTPURLResponse)?.allHeaderFields ?? [:] {
                if let key = key as? String { merged[key] = "\(value)" }
            }
            headers = merged
            lock.unlock()
            completionHandler(.allow)
        }

        func urlSession(_ session: URLSession, dataTask: URLSessionDataTask,
                        didReceive chunk: Data) {
            lock.lock()
            if data.count + chunk.count > Self.maxBody {
                overflow = true
                lock.unlock()
                dataTask.cancel()
                return
            }
            data.append(chunk)
            lock.unlock()
        }

        func urlSession(_ session: URLSession, task: URLSessionTask,
                        willPerformHTTPRedirection response: HTTPURLResponse,
                        newRequest request: URLRequest,
                        completionHandler: @escaping (URLRequest?) -> Void) {
            // 不自动跟随：跳转目标可能不在白名单里，交回插件自行判断。
            completionHandler(nil)
        }

        func urlSession(_ session: URLSession, task: URLSessionTask,
                        didCompleteWithError error: Error?) {
            lock.lock()
            if let error { failureText = error.localizedDescription }
            if overflow { failureText = "响应超过 2 MiB" }
            finished = true
            lock.unlock()
            semaphore.signal()
        }
    }

}
