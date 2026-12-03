import SwiftUI

/// Shared "install the browser extension" panel.
///
/// Chrome 44+ on macOS refuses to install a local CRX through `External
/// Extensions`, and Firefox refuses unsigned add-ons on release builds, so a
/// silent one-click install is impossible for both. This panel instead makes
/// the developer route short: write the native gateway, refresh a stable
/// extension folder, copy its path and open the browser's extensions page.
struct BrowserExtensionInstallPanel: View {
    @State private var browsers: [NativeMessagingHostInstaller.Browser] = []
    @State private var seen: [String: [String: String]] = [:]
    @State private var message = ""
    @State private var preparing = false
    @State private var showSteps = false

    private var installed: [NativeMessagingHostInstaller.Browser] {
        browsers.filter(\.installed)
    }

    private var connectedCount: Int {
        installed.filter { seen[$0.seenKey] != nil }.count
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Circle()
                    .fill(connectedCount > 0 ? Color.green : Color.orange)
                    .frame(width: 8, height: 8)
                Text(connectedCount > 0
                     ? "\(connectedCount) 个浏览器已连接扩展"
                     : "还没有扩展连接过")
                    .font(.subheadline)
                Spacer()
                Button {
                    refresh()
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
                .help("重新读取浏览器与连接记录")
                Button(preparing ? "正在准备…" : "准备安装文件") { prepare() }
                    .disabled(preparing)
                Button("修复网关") { repair() }
                Button("卸载", role: .destructive) { uninstall() }
            }

            if installed.isEmpty {
                Text("未检测到 Chrome / Edge / Firefox 等受支持的浏览器。")
                    .font(.caption).foregroundStyle(.secondary)
            } else {
                ForEach(installed) { browser in
                    browserRow(browser)
                }
            }

            if !message.isEmpty {
                Text(message)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            DisclosureGroup(isExpanded: $showSteps) {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Chrome / Edge / Brave / Opera / Vivaldi / Chromium")
                        .font(.caption.weight(.semibold))
                    Text("1. 点上面的「打开扩展页」；2. 打开右上角「开发者模式」；3. 点「加载已解压的扩展程序」，在文件框按 ⌘⇧G 粘贴已复制的路径并选择 Chromium 目录。装一次即可长期保留，App 更新后只需在扩展页点一次「重新加载」。")
                        .font(.caption).foregroundStyle(.secondary)
                    Text("Firefox / Zen / LibreWolf / Waterfox")
                        .font(.caption.weight(.semibold)).padding(.top, 2)
                    Text("1. 点「打开扩展页」进入 about:debugging；2. 点「临时载入附加组件」；3. 选择 Firefox 目录里的 manifest.json（或 SiphonExtension.xpi）。Firefox 正式版不允许未签名扩展常驻，重启浏览器后需要重新载入；如使用 Developer Edition / Nightly，可在 about:config 把 xpinstall.signatures.required 设为 false 后安装目录里的 .xpi。")
                        .font(.caption).foregroundStyle(.secondary)
                }
                .padding(.top, 4)
            } label: {
                Text("安装步骤").font(.caption)
            }

            Text("说明：Chrome 44 起，macOS 上不再允许用本地 CRX 静默安装扩展（必须来自 Chrome 应用商店），所以早先的「一键安装」不会生效。Safari 需要 Apple 开发者账号，未内置。")
                .font(.caption2).foregroundStyle(.tertiary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .onAppear(perform: refresh)
    }

    private func browserRow(_ browser: NativeMessagingHostInstaller.Browser) -> some View {
        let info = seen[browser.seenKey]
        let connected = info != nil
        return HStack(alignment: .top, spacing: 8) {
            Circle()
                .fill(connected ? Color.green : Color.orange)
                .frame(width: 8, height: 8)
                .padding(.top, 5)
            VStack(alignment: .leading, spacing: 2) {
                Text(browser.name).font(.subheadline)
                Text(connected
                     ? "扩展已连接 · v\(info?["version"] ?? "?")"
                     : "网关已就绪 · 扩展尚未连接")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                Text(browser.family == .chromium
                     ? NativeMessagingHostInstaller.chromiumExtensionFolder.path
                     : NativeMessagingHostInstaller.firefoxExtensionFolder.path)
                    .font(.caption2.monospaced())
                    .foregroundStyle(.tertiary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .textSelection(.enabled)
            }
            Spacer(minLength: 8)
            Button("打开扩展页") { open(browser) }
                .controlSize(.small)
            Button {
                let folder = browser.family == .chromium
                    ? NativeMessagingHostInstaller.chromiumExtensionFolder
                    : NativeMessagingHostInstaller.firefoxExtensionFolder
                BrowserExtensionLauncher.reveal(folder)
            } label: {
                Image(systemName: "folder")
            }
            .controlSize(.small)
            .help("在 Finder 中显示扩展目录")
        }
    }

    // MARK: - actions

    private func refresh() {
        browsers = NativeMessagingHostInstaller.browsers()
        seen = BrowserCaptureRules.seen()
    }

    private func prepare() {
        preparing = true
        defer { preparing = false }
        do {
            let hosts = try NativeMessagingHostInstaller.install(
                extensionID: NativeMessagingHostInstaller.extensionID,
                onlyInstalled: true)
            let folders = try NativeMessagingHostInstaller.prepareExtensionFolders()
            message = "已写入 \(hosts.count) 份原生网关清单；扩展目录已准备就绪"
                + (folders.isEmpty ? "（无需更新）" : "，已同步最新代码")
            refresh()
        } catch {
            message = error.localizedDescription
        }
    }

    private func repair() {
        let written = NativeMessagingHostInstaller.repairIfNeeded()
        message = written.isEmpty
            ? "网关与扩展目录已是最新"
            : "已修复 \(written.count) 项（网关清单或扩展目录）"
        refresh()
    }

    private func uninstall() {
        NativeMessagingHostInstaller.uninstall()
        message = "已移除原生网关清单。已加载的扩展请在浏览器的扩展页里自行移除。"
        refresh()
    }

    private func open(_ browser: NativeMessagingHostInstaller.Browser) {
        do {
            _ = try NativeMessagingHostInstaller.install(
                extensionID: NativeMessagingHostInstaller.extensionID,
                onlyInstalled: true)
            _ = try NativeMessagingHostInstaller.prepareExtensionFolders()
        } catch {
            message = error.localizedDescription
            return
        }
        message = BrowserExtensionLauncher.openExtensionsPage(for: browser)
        refresh()
    }
}
