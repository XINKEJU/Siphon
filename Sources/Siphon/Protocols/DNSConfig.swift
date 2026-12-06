import Foundation
import Network

public enum DNSMode: String, CaseIterable, Identifiable, Codable, Sendable {
    case system, custom, doh, dot

    public var id: String { rawValue }

    public var label: String {
        switch self {
        case .system: return "跟随系统"
        case .custom: return "自定义 DNS 服务器"
        case .doh: return "DNS over HTTPS (DoH)"
        case .dot: return "DNS over TLS (DoT)"
        }
    }
}

/// Persisted DNS selection. MDM's E13 asks for system/custom/DoH/DoT; the
/// engines differ in what they can honour, so each value is applied where it is
/// real instead of silently pretending to work everywhere.
public struct DNSConfig: Codable, Equatable, Sendable {
    public var mode: DNSMode = .system
    public var servers: String = ""
    public var dohURL: String = "https://cloudflare-dns.com/dns-query"
    public var dotHost: String = "dot.pub"

    private static let key = "Siphon.dnsConfig"

    public static var current: DNSConfig {
        guard let data = UserDefaults.standard.data(forKey: key),
              let config = try? JSONDecoder().decode(DNSConfig.self, from: data) else {
            return DNSConfig()
        }
        return config
    }

    public func save() {
        if let data = try? JSONEncoder().encode(self) {
            UserDefaults.standard.set(data, forKey: Self.key)
        }
    }

    public var customServers: [String] {
        servers.split(whereSeparator: { $0 == "," || $0 == " " || $0 == ";" })
            .map(String.init)
            .filter { !$0.isEmpty }
    }

    /// aria2 only understands a list of resolver IPs at startup.
    public var aria2Arguments: [String] {
        guard mode == .custom, !customServers.isEmpty else { return [] }
        return ["--async-dns-server=" + customServers.joined(separator: ",")]
    }

    public var curlArguments: [String] {
        guard mode == .doh, let url = URL(string: dohURL), url.scheme == "https" else { return [] }
        return ["--doh-url", dohURL]
    }

    /// curl supports both DoH (`--doh-url`) and fixed host→IP pins
    /// (`--resolve`). Custom/DoT modes used to have no effect on curl beyond
    /// the "test resolution" button; pin the destination to the addresses our
    /// own resolver returns so those modes actually steer the transfer.
    public func resolvedCurlArguments(for url: URL) async -> [String] {
        var args = curlArguments
        guard let host = url.host, !host.isEmpty,
              mode == .custom || mode == .dot else { return args }
        let port = url.port ?? (url.scheme?.lowercased() == "https" ? 443 : 80)
        if let addresses = try? await DNSResolver.resolve(host) {
            for address in addresses {
                // curl expects two separate argv entries; IPv6 literals must be
                // bracketed inside the HOST:PORT:ADDRESS triplet.
                let pinned = address.contains(":") ? "[\(address)]" : address
                args += ["--resolve", "\(host):\(port):\(pinned)"]
            }
        }
        return args
    }
}

/// Minimal DNS client for the settings "test resolution" button and for DoH/DoT
/// modes that cannot be handed to aria2. Supports A records over UDP, DoH and
/// DoT; CNAME chains are walked by reading every A record in the answer.
public enum DNSResolver {
    public enum ResolveError: Error, LocalizedError {
        case invalidHost
        case invalidConfiguration
        case timeout
        case server(String)
        case noAnswers

        public var errorDescription: String? {
            switch self {
            case .invalidHost: return "域名无效"
            case .invalidConfiguration: return "DNS 配置不完整"
            case .timeout: return "DNS 查询超时"
            case .server(let message): return "DNS 服务器错误：\(message)"
            case .noAnswers: return "没有解析到 A 记录"
            }
        }
    }

    public static func resolve(_ host: String,
                               config: DNSConfig = .current) async throws -> [String] {
        let name = host.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty, !name.contains("/") else { throw ResolveError.invalidHost }
        switch config.mode {
        case .system:
            return try systemResolve(name)
        case .custom:
            guard let server = config.customServers.first else {
                throw ResolveError.invalidConfiguration
            }
            return try parse(await udp(query: query(name), server: server))
        case .doh:
            guard let url = URL(string: config.dohURL), url.scheme == "https" else {
                throw ResolveError.invalidConfiguration
            }
            return try parse(await doh(query: query(name), url: url))
        case .dot:
            guard !config.dotHost.isEmpty else { throw ResolveError.invalidConfiguration }
            return try parse(await dot(query: query(name), host: config.dotHost))
        }
    }

    // MARK: - wire format

    private static func query(_ name: String) -> Data {
        var data = Data([0, 0, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0])
        for label in name.split(separator: ".") {
            let bytes = Array(label.utf8)
            data.append(UInt8(bytes.count))
            data.append(contentsOf: bytes)
        }
        data.append(0)
        data.append(contentsOf: [0, 1, 0, 1]) // A, IN
        return data
    }

    private static func parse(_ data: Data) throws -> [String] {
        guard data.count >= 12 else { throw ResolveError.server("响应过短") }
        let questions = Int(readUInt16(data, 4))
        let answers = Int(readUInt16(data, 6))
        guard answers > 0 else { throw ResolveError.noAnswers }

        var offset = 12
        for _ in 0..<questions {
            try skipName(data, &offset)
            offset += 4
            guard offset <= data.count else { throw ResolveError.server("问题段损坏") }
        }
        var result: [String] = []
        for _ in 0..<answers {
            try skipName(data, &offset)
            guard offset + 10 <= data.count else { throw ResolveError.server("回答段损坏") }
            let type = readUInt16(data, offset)
            let length = Int(readUInt16(data, offset + 8))
            offset += 10
            guard offset + length <= data.count else { throw ResolveError.server("记录长度越界") }
            if type == 1, length == 4 {
                result.append("\(data[offset]).\(data[offset + 1]).\(data[offset + 2]).\(data[offset + 3])")
            }
            offset += length
        }
        let unique = Array(Set(result)).sorted()
        guard !unique.isEmpty else { throw ResolveError.noAnswers }
        return unique
    }

    private static func skipName(_ data: Data, _ offset: inout Int) throws {
        while offset < data.count {
            let length = Int(data[offset])
            if length == 0 { offset += 1; return }
            if length & 0xC0 == 0xC0 { offset += 2; return }
            offset += length + 1
        }
        throw ResolveError.server("名称段损坏")
    }

    private static func readUInt16(_ data: Data, _ offset: Int) -> UInt16 {
        (UInt16(data[offset]) << 8) | UInt16(data[offset + 1])
    }

    // MARK: - transports

    private static func systemResolve(_ host: String) throws -> [String] {
        var hints = addrinfo()
        hints.ai_family = AF_UNSPEC
        hints.ai_socktype = SOCK_STREAM
        hints.ai_flags = AI_ADDRCONFIG
        var info: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(host, nil, &hints, &info) == 0, let first = info else {
            throw ResolveError.server("系统解析失败")
        }
        defer { freeaddrinfo(first) }
        var result: [String] = []
        var cursor: UnsafeMutablePointer<addrinfo>? = first
        while let current = cursor {
            if let address = current.pointee.ai_addr {
                var buffer = [CChar](repeating: 0, count: Int(NI_MAXHOST))
                if getnameinfo(address, current.pointee.ai_addrlen, &buffer,
                               socklen_t(buffer.count), nil, 0, NI_NUMERICHOST) == 0 {
                    result.append(String(cString: buffer))
                }
            }
            cursor = current.pointee.ai_next
        }
        let unique = Array(Set(result)).sorted()
        guard !unique.isEmpty else { throw ResolveError.noAnswers }
        return unique
    }

    private static func udp(query: Data, server: String) async throws -> Data {
        try await exchange(host: server, port: 53, tls: false, payload: query)
    }

    private static func dot(query: Data, host: String) async throws -> Data {
        var framed = Data([UInt8(query.count >> 8), UInt8(query.count & 0xFF)])
        framed.append(query)
        let response = try await exchange(host: host, port: 853, tls: true, payload: framed)
        guard response.count >= 2 else { throw ResolveError.server("DoT 响应过短") }
        let length = Int(response[0]) << 8 | Int(response[1])
        guard response.count >= 2 + length else { throw ResolveError.server("DoT 响应被截断") }
        return response.subdata(in: 2..<(2 + length))
    }

    private static func doh(query: Data, url: URL) async throws -> Data {
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.httpBody = query
        request.setValue("application/dns-message", forHTTPHeaderField: "Content-Type")
        request.setValue("application/dns-message", forHTTPHeaderField: "Accept")
        request.timeoutInterval = 10
        let (data, response) = try await URLSession.shared.data(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
            throw ResolveError.server("DoH HTTP 状态异常")
        }
        return data
    }

    private static func exchange(host: String, port: UInt16, tls: Bool,
                                 payload: Data) async throws -> Data {
        let parameters: NWParameters
        if tls {
            let options = NWProtocolTLS.Options()
            sec_protocol_options_set_tls_server_name(options.securityProtocolOptions, host)
            sec_protocol_options_add_tls_application_protocol(options.securityProtocolOptions, "dot")
            parameters = NWParameters(tls: options)
        } else {
            parameters = .udp
        }
        let connection = NWConnection(host: NWEndpoint.Host(host),
                                      port: NWEndpoint.Port(rawValue: port)!, using: parameters)
        return try await withCheckedThrowingContinuation { continuation in
            // 回调来自 Network 的串行队列和全局超时队列，finish 必须能被多线程
            // 并发调用且只生效一次；用加锁的 Sendable Resumer 代替闭包内局部
            // 函数，既不触发 Swift 6 的并发诊断，也不会重复 resume。
            let resumer = DNSExchangeResumer(continuation: continuation, connection: connection)
            connection.stateUpdateHandler = { state in
                if case .failed(let error) = state { resumer.finish(.failure(error)) }
                if case .waiting(let error) = state { resumer.finish(.failure(error)) }
            }
            connection.start(queue: .global())
            connection.send(content: payload, completion: .contentProcessed { error in
                if let error { resumer.finish(.failure(error)); return }
                var buffer = Data()
                func receive() {
                    connection.receive(minimumIncompleteLength: 1, maximumLength: 65535) {
                        data, _, isComplete, error in
                        if let data { buffer.append(data) }
                        if let error { resumer.finish(.failure(error)); return }
                        if !tls, !buffer.isEmpty { resumer.finish(.success(buffer)); return }
                        if tls, buffer.count >= 2 {
                            let length = Int(buffer[0]) << 8 | Int(buffer[1])
                            if buffer.count >= 2 + length {
                                resumer.finish(.success(buffer))
                                return
                            }
                        }
                        if isComplete {
                            resumer.finish(buffer.isEmpty ? .failure(ResolveError.server("连接已关闭"))
                                                         : .success(buffer))
                        } else {
                            receive()
                        }
                    }
                }
                receive()
            })
            DispatchQueue.global().asyncAfter(deadline: .now() + 10) {
                resumer.finish(.failure(ResolveError.timeout))
            }
        }
    }
}

/// 一次性、线程安全的 continuation 恢复器：先到先得，后到的调用直接丢弃，
/// 首个调用负责 cancel 连接再 resume。
private final class DNSExchangeResumer: @unchecked Sendable {
    private let lock = NSLock()
    private var finished = false
    private let connection: NWConnection
    private let continuation: CheckedContinuation<Data, Error>

    init(continuation: CheckedContinuation<Data, Error>, connection: NWConnection) {
        self.continuation = continuation
        self.connection = connection
    }

    func finish(_ result: Result<Data, Error>) {
        lock.lock()
        if finished { lock.unlock(); return }
        finished = true
        lock.unlock()
        connection.cancel()
        continuation.resume(with: result)
    }
}