import SwiftUI
import AppKit

extension IntegrationSettingsView {

    static func headerText(_ headers: [String: String]) -> String {
        headers.sorted { $0.key.localizedStandardCompare($1.key) == .orderedAscending }
            .map { "\($0.key): \($0.value)" }
            .joined(separator: "\n")
    }

    static func parseHeaders(_ text: String) -> [String: String] {
        var out: [String: String] = [:]
        for line in text.split(whereSeparator: { $0.isNewline }) {
            guard let idx = line.firstIndex(of: ":") else { continue }
            let key = String(line[..<idx]).trimmingCharacters(in: .whitespaces)
            let value = String(line[line.index(after: idx)...])
                .trimmingCharacters(in: .whitespaces)
            guard !key.isEmpty, !value.isEmpty else { continue }
            out[key] = value
        }
        return out
    }

    func reloadWebhooks() {
        webhooks = WebhookManager.shared.endpoints
    }

    var proxyStatusText: String {
        if ProxyRouter.shared.manualEnabled, ProxyRouter.shared.manualProxy.isValid {
            let mp = ProxyRouter.shared.manualProxy
            return "手动 \(mp.type.rawValue.uppercased()) \(mp.host):\(mp.port)"
        }
        if ProxyRouter.shared.enabled {
            if let pac = ProxyRouter.shared.systemPACURL {
                return "系统 PAC：\(pac.host ?? pac.absoluteString)"
            }
            if let sp = ProxyRouter.shared.systemProxy {
                return "系统代理 \(sp.host):\(sp.port)"
            }
            return "系统代理（未配置）"
        }
        return "直连"
    }

    func saveManualProxy() {
        var mp = ManualProxy()
        mp.type = proxyType
        mp.host = proxyHost.trimmingCharacters(in: .whitespaces)
        mp.port = Int(proxyPort) ?? 0
        mp.username = proxyUsername
        mp.password = proxyPassword
        ProxyRouter.shared.manualProxy = mp
    }

}
