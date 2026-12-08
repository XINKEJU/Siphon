import SwiftUI
import AppKit

/// 设置 → 浏览器扩展 →「连接状态」里的技术细节。
///
/// 这里原本把两段原始字符串直接塞进 `Text`：
/// `Google Chrome：扩展 v0.6.2，最近 2026-12-08T09:09:32Z` 与
/// `Chrome：chrome-extension://miek…/` + `→ /Applications/…/SiphonNM`。
/// 四个浏览器就换来一屏 ISO 时间戳和完整路径——既读不出「谁连上了」，
/// 也读不出「谁该更新」。现在按人真正会问的三件事重排：
///
/// 1. 网关是否就绪（一行状态 + 一行路径，路径中间截断）；
/// 2. 每个浏览器最近一次连接（版本号、相对时间，旧版标「旧版」）；
/// 3. 网关注册到哪里（同一份登记被多少个浏览器共用，只显示一次）。
///
/// 需要贴进 issue 的原文不删，走「复制诊断信息」——排障能力不变，界面不再是日志。
struct BrowserExtensionDiagnosticsView: View {
    /// One browser's last handshake, keyed the way the app records it.
    struct Record: Identifiable {
        let id: String
        let name: String
        let version: String
        let seenAt: Date?
        /// False when the browser has since been uninstalled (the record stays).
        let installed: Bool
    }

    /// One manifest registration, grouped so four Chrome channels do not print
    /// the same gateway path four times.
    struct Registration: Identifiable {
        let id: String
        let browsers: [String]
        let origin: String
        let path: String
    }

    let gatewayReady: Bool
    let gatewayPath: String?
    let extensionID: String
    let bundledVersion: String
    let records: [Record]
    let registrations: [Registration]
    /// Full plain-text report; only used by the copy action, never laid out.
    let rawReport: String

    @State private var copied = false

    init() {
        let installer = NativeMessagingHostInstaller.self
        gatewayReady = installer.isInstalled
        gatewayPath = installer.gatewayPath()?.path
        extensionID = installer.chromiumExtensionID
        bundledVersion = installer.extensionVersion

        let installedKeys = Set(installer.browsers().filter(\.installed).map(\.seenKey))
        let iso = ISO8601DateFormatter()
        records = BrowserCaptureRules.seen()
            .map { name, info in
                Record(id: name,
                       name: name,
                       version: info["version"] ?? "?",
                       seenAt: info["at"].flatMap { iso.date(from: $0) },
                       installed: installedKeys.contains(name))
            }
            .sorted { $0.name < $1.name }

        // Group by what actually gets registered: origin + gateway path. Every
        // Chrome channel shares one, so the row reads "Chrome、Chrome Beta、
        // Chrome Canary" once instead of repeating the same path three times.
        var groups: [String: [NativeMessagingHostInstaller.ManifestEntry]] = [:]
        for entry in installer.installedManifestEntries() {
            groups["\(entry.origin)|\(entry.gatewayPath)", default: []].append(entry)
        }
        registrations = groups.map { key, entries in
            Registration(id: key,
                         browsers: entries.map { Self.friendlyVendor($0.browser) }.sorted(),
                         origin: entries[0].origin,
                         path: entries[0].gatewayPath)
        }
        .sorted { $0.browsers.count > $1.browsers.count }

        rawReport = [
            "网关：\(gatewayPath ?? "未找到 SiphonNM")",
            "扩展 ID：\(extensionID)",
            "上次写入清单的扩展 ID：\(installer.lastInstalledExtensionID ?? "尚未写入")",
            "连接记录：\n\(BrowserCaptureRules.seenSummary())",
            "当前已安装清单：\n\(installer.installedManifestSummary())",
        ].joined(separator: "\n\n")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 6) {
                Circle()
                    .fill(gatewayReady ? Color.green : Color.orange)
                    .frame(width: 8, height: 8)
                Text(gatewayReady ? "原生网关已就绪" : "原生网关未安装")
                    .font(.caption)
                Spacer(minLength: 8)
                Button(copied ? "已复制" : "复制诊断信息") { copyReport() }
                    .controlSize(.mini)
                    .help("复制连接记录与网关登记原文，贴给别人排障用")
            }

            if let gatewayPath {
                Text(gatewayPath)
                    .font(.caption2.monospaced())
                    .foregroundStyle(.tertiary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .textSelection(.enabled)
            }

            if records.isEmpty {
                Text("还没有浏览器连过（装好扩展后重新打开浏览器即可）")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            } else {
                Divider()
                Text("最近连接").font(.caption2.weight(.semibold)).foregroundStyle(.secondary)
                ForEach(records) { record in
                    recordRow(record)
                }
            }

            if !registrations.isEmpty {
                Divider()
                Text("网关注册").font(.caption2.weight(.semibold)).foregroundStyle(.secondary)
                ForEach(Array(registrations.enumerated()), id: \.element.id) { index, registration in
                    registrationRow(registration,
                                    showsPath: index == 0
                                        || registrations[index - 1].path != registration.path)
                }
            }
        }
    }

    // MARK: - rows

    private func recordRow(_ record: Record) -> some View {
        HStack(spacing: 6) {
            Image(systemName: record.installed ? "checkmark.circle.fill" : "minus.circle")
                .font(.caption2)
                .foregroundStyle(record.installed ? Color.green : Color.secondary)
            Text(record.name).font(.caption)
            Text("v\(record.version)")
                .font(.caption2.monospacedDigit())
                .foregroundStyle(.secondary)
            if isOutdated(record) {
                Text("旧版")
                    .font(.caption2)
                    .foregroundStyle(.orange)
            }
            if !record.installed {
                Text("浏览器已移除")
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }
            Spacer(minLength: 8)
            Text(relative(record.seenAt))
                .font(.caption2)
                .foregroundStyle(.tertiary)
        }
    }

    private func registrationRow(_ registration: Registration,
                                 showsPath: Bool) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            HStack(spacing: 6) {
                Text(registration.browsers.joined(separator: "、"))
                    .font(.caption)
                    .lineLimit(1)
                    .truncationMode(.tail)
                Spacer(minLength: 8)
                Text(shortenedOrigin(registration.origin))
                    .font(.caption2.monospaced())
                    .foregroundStyle(.secondary)
            }
            // Every browser points at the same gateway; printing the identical
            // path twice is exactly the noise this page is trying to lose.
            if showsPath {
                Text(registration.path)
                    .font(.caption2.monospaced())
                    .foregroundStyle(.tertiary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .textSelection(.enabled)
            }
        }
    }

    // MARK: - formatting

    /// `chrome-extension://<32 chars>/` and `siphon-connector@…` mean nothing to
    /// a user; what matters is "extension" versus "add-on".
    private func shortenedOrigin(_ origin: String) -> String {
        let prefix = "chrome-extension://"
        if origin.hasPrefix(prefix) {
            let id = origin.dropFirst(prefix.count)
                .trimmingCharacters(in: CharacterSet(charactersIn: "/"))
            return "扩展 \(abbreviate(String(id)))"
        }
        if origin.contains("@") { return "Firefox 扩展" }
        return origin
    }

    private func abbreviate(_ value: String) -> String {
        value.count <= 14 ? value : "\(value.prefix(6))…\(value.suffix(4))"
    }

    private static let relativeFormatter: RelativeDateTimeFormatter = {
        let formatter = RelativeDateTimeFormatter()
        formatter.locale = Locale(identifier: "zh_Hans")
        formatter.unitsStyle = .abbreviated
        return formatter
    }()

    private func relative(_ date: Date?) -> String {
        guard let date else { return "时间未知" }
        let delta = Date().timeIntervalSince(date)
        // RelativeDateTimeFormatter renders anything under a minute as "0秒前".
        if delta < 60 { return "刚刚" }
        return Self.relativeFormatter.localizedString(for: date, relativeTo: Date())
    }

    /// Native-messaging folders are named after the vendor directory, not the
    /// product: `Mozilla` is where Firefox looks, `Brave-Browser` is Brave.
    private static func friendlyVendor(_ folder: String) -> String {
        switch folder {
        case "Mozilla": return "Firefox"
        case "Brave-Browser": return "Brave"
        default: return folder
        }
    }

    /// Only a genuinely older version is worth flagging: a browser still on
    /// 0.5.0 cannot use the current protocol, and saying so beats showing two
    /// numbers the reader has to compare themselves.
    private func isOutdated(_ record: Record) -> Bool {
        guard record.version != "?", record.version != bundledVersion else { return false }
        let old = versionParts(record.version)
        let new = versionParts(bundledVersion)
        guard !old.isEmpty, !new.isEmpty else { return false }
        return old.lexicographicallyPrecedes(new)
    }

    private func versionParts(_ value: String) -> [Int] {
        let parts = value.split(separator: ".").prefix(3).map { Int($0) ?? 0 }
        return parts.isEmpty ? [] : parts
    }

    // MARK: - actions

    private func copyReport() {
        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.setString(rawReport, forType: .string)
        copied = true
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 1_500_000_000)
            copied = false
        }
    }
}
