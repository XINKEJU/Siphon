import Foundation
import CryptoKit
import os
import OSLog

// MARK: - domain connection policy cache (FluxDown domain_conn_caps)

public final class DomainConnPolicy: @unchecked Sendable {
    public static let shared = DomainConnPolicy()

    struct Entry: Codable {
        var cap: Int?       // negative learning: servers that reject multi-conn
        var hint: Int?      // positive learning: connections that worked
        var updated: Date
    }

    private let lock = NSLock()
    private var table: [String: Entry] = [:]
    private let ttl: TimeInterval = 86_400
    private static let key = "Siphon.domainConnCaps"

    private init() {
        if let data = UserDefaults.standard.data(forKey: Self.key),
           let decoded = try? JSONDecoder().decode([String: Entry].self, from: data) {
            table = decoded
        }
    }

    private func fresh(_ e: Entry) -> Bool {
        Date().timeIntervalSince(e.updated) < ttl
    }

    public func effectiveMax(host: String, requested: Int) -> Int {
        guard !host.isEmpty else { return requested }
        lock.lock(); defer { lock.unlock() }
        guard let e = table[host], fresh(e) else { return requested }
        var v = requested
        if let cap = e.cap { v = min(v, max(1, cap)) }
        return max(1, v)
    }

    /// A server rejected our connection count (403/429): remember a lower cap.
    public func recordRejection(host: String, attempted: Int) {
        guard !host.isEmpty else { return }
        lock.lock(); defer { lock.unlock() }
        var e = table[host] ?? Entry(cap: nil, hint: nil, updated: Date())
        e.cap = min(max(1, attempted - 1), e.cap ?? Int.max)
        e.updated = Date()
        table[host] = e
        save()
    }

    /// A download finished cleanly using N connections: remember the hint.
    public func recordSuccess(host: String, connections: Int) {
        guard !host.isEmpty else { return }
        lock.lock(); defer { lock.unlock() }
        var e = table[host] ?? Entry(cap: nil, hint: nil, updated: Date())
        e.hint = max(e.hint ?? 0, connections)
        e.updated = Date()
        table[host] = e
        save()
    }

    /// MDM's Connection → Exceptions list also shows the caps the engine learned
    /// by itself ("(auto)" rows). They fade after the TTL, like the policy.
    public func learnedCaps() -> [(host: String, connections: Int)] {
        lock.lock(); defer { lock.unlock() }
        return table.compactMap { host, e in
            guard fresh(e) else { return nil }
            if let cap = e.cap { return (host, max(1, cap)) }
            if let hint = e.hint, hint > 0 { return (host, hint) }
            return nil
        }.sorted { $0.host.localizedStandardCompare($1.host) == .orderedAscending }
    }

    /// Caps the engine learned for servers (MDM lists them as "(auto)" rows
    /// under Connection's exceptions). Only fresh, negatively-learned caps are
    /// returned; they fade after a day.
    public func learnedCaps() -> [(host: String, cap: Int)] {
        lock.lock(); defer { lock.unlock() }
        return table.compactMap { host, entry in
            guard fresh(entry), let cap = entry.cap else { return nil }
            return (host, max(1, cap))
        }.sorted { $0.host < $1.host }
    }

    private func save() {
        if let data = try? JSONEncoder().encode(table) {
            UserDefaults.standard.set(data, forKey: Self.key)
        }
    }
}
