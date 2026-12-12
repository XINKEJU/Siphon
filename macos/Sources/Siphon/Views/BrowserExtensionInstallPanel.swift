import SwiftUI

/// Shared "connect the browser extension" panel.
///
/// Chrome 44+ on macOS refuses to install a local CRX through `External
/// Extensions`, and Firefox refuses unsigned add-ons on release builds, so a
/// silent one-click install is impossible for both. The panel therefore opens
/// the browser's extensions page and copies the loadable folder to the
/// clipboard.
///
/// Presentation is split by `settingsAdvanced`: the default view shows one
/// guided action and a per-browser status, while the advanced view keeps the
/// original developer controls (prepare / repair / uninstall, host paths and
/// the full CRX / manifest notes). No capability is removed in simple mode —
/// the technical controls simply sit behind a disclosure.
struct BrowserExtensionInstallPanel: View {
    @Environment(\.settingsAdvanced) private var advanced
    @Environment(DownloadStore.self) private var store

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
        Group {
            if advanced { developerBody } else { friendlyBody }
        }
        .onAppear(perform: refresh)
    }

    // MARK: - Simple (default) presentation

    private var friendlyBody: some View {
        VStack(alignment: .leading, spacing: 10) {
            MDMHint(text: MDMI18n.t("Siphon 通过一个浏览器扩展接管下载。点下面的按钮，会自动打开浏览器的扩展页面，并复制好需要选择的文件夹路径。"))

            // This is a real feature switch, not a diagnostic. It must stay on
            // the surface in simple mode: capture is off by default, and with
            // it off the loopback server and bootstrap token never exist, so
            // the extension cannot connect even if the user follows the steps.
            Toggle(MDMI18n.t("让浏览器里的下载交给 Siphon"), isOn: Binding(
                get: { store.browserCaptureEnabled },
                set: { store.setBrowserCaptureEnabled($0) }))
            Text(MDMI18n.t("关闭后浏览器会按原来的方式下载，不影响已经添加的任务。"))
                .font(.caption)
                .foregroundStyle(.tertiary)

            HStack(spacing: 10) {
                Button {
                    startConnecting()
                } label: {
                    Label(connectedCount > 0 ? "继续连接其他浏览器" : "开始连接",
                          systemImage: "link")
                }
                .buttonStyle(.borderedProminent)
                .disabled(installed.isEmpty || preparing)
                Text(connectedCount > 0 ? "已连接 \(connectedCount) 个浏览器" : "尚未连接")
                    .font(.caption).foregroundStyle(.secondary)
                Spacer(minLength: 8)
                Button {
                    refresh()
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
                .controlSize(.small)
                .help(MDMI18n.t("重新检查连接状态"))
            }

            if installed.isEmpty {
                Text(MDMI18n.t("没有检测到 Chrome、Edge、Firefox 等受支持的浏览器。安装其中一个后再回来。"))
                    .font(.caption).foregroundStyle(.secondary)
            } else {
                ForEach(installed) { browser in
                    friendlyRow(browser)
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
                    Text("Chrome / Edge / Brave / Opera / Vivaldi")
                        .font(.caption.weight(.semibold))
                    Text(MDMI18n.t("1. 点「去开启」，浏览器会打开扩展页面，文件夹路径已经自动复制好；2. 打开页面右上角的「开发者模式」；3. 点「加载已解压的扩展程序」，在文件框按 ⌘⇧G 粘贴路径并选择文件夹。只需设置一次，以后 App 更新时在扩展页点一次「重新加载」即可。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Text("Firefox / Zen / LibreWolf / Waterfox")
                        .font(.caption.weight(.semibold)).padding(.top, 2)
                    Text(MDMI18n.t("1. 点「去开启」进入附加组件调试页；2. 点「临时载入附加组件」；3. 选择 Firefox 文件夹里的 manifest.json。Firefox 正式版重启浏览器后需要重新载入一次。"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                .padding(.top, 4)
            } label: {
                Text(MDMI18n.t("第一次使用？查看连接步骤")).font(.caption)
            }

            AdvancedDetails("高级：安装文件与网关维护") {
                developerTools
            }
        }
    }

    private func friendlyRow(_ browser: NativeMessagingHostInstaller.Browser) -> some View {
        let connected = seen[browser.seenKey] != nil
        return HStack(alignment: .top, spacing: 8) {
            Image(systemName: connected ? "checkmark.circle.fill" : "circle")
                .foregroundStyle(connected ? .green : .secondary)
                .padding(.top, 2)
            VStack(alignment: .leading, spacing: 2) {
                Text(browser.name).font(.subheadline)
                Text(connected ? "已连接，可以正常接管下载" : "还没开启扩展")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            Spacer(minLength: 8)
            Button(connected ? "打开扩展页" : "去开启") { open(browser) }
                .controlSize(.small)
            Button {
                BrowserExtensionLauncher.reveal(folder(for: browser))
            } label: {
                Image(systemName: "folder")
            }
            .controlSize(.small)
            .help(MDMI18n.t("在 Finder 中显示扩展文件夹"))
        }
        .padding(.vertical, 2)
    }

    // MARK: - Advanced presentation (original developer-facing view)

    private var developerBody: some View {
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
                .help(MDMI18n.t("重新读取浏览器与连接记录"))
                Button(preparing ? "正在准备…" : "准备安装文件") { prepare() }
                    .disabled(preparing)
                Button(MDMI18n.t("修复网关")) { repair() }
                Button(MDMI18n.t("卸载"), role: .destructive) { uninstall() }
            }

            if installed.isEmpty {
                Text(MDMI18n.t("未检测到 Chrome / Edge / Firefox 等受支持的浏览器。"))
                    .font(.caption).foregroundStyle(.secondary)
            } else {
                ForEach(installed) { browser in
                    developerRow(browser)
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
                    Text(MDMI18n.t("1. 点上面的「打开扩展页」；2. 打开右上角「开发者模式」；3. 点「加载已解压的扩展程序」，在文件框按 ⌘⇧G 粘贴已复制的路径并选择 Chromium 目录。装一次即可长期保留，App 更新后只需在扩展页点一次「重新加载」。"))
                        .font(.caption).foregroundStyle(.secondary)
                    Text("Firefox / Zen / LibreWolf / Waterfox")
                        .font(.caption.weight(.semibold)).padding(.top, 2)
                    Text(MDMI18n.t("1. 点「打开扩展页」进入 about:debugging；2. 点「临时载入附加组件」；3. 选择 Firefox 目录里的 manifest.json（或 SiphonExtension.xpi）。Firefox 正式版不允许未签名扩展常驻，重启浏览器后需要重新载入；如使用 Developer Edition / Nightly，可在 about:config 把 xpinstall.signatures.required 设为 false 后安装目录里的 .xpi。"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                .padding(.top, 4)
            } label: {
                Text(MDMI18n.t("安装步骤")).font(.caption)
            }

            Text(MDMI18n.t("说明：Chrome 44 起，macOS 上不再允许用本地 CRX 静默安装扩展（必须来自 Chrome 应用商店），所以早先的「一键安装」不会生效。Safari 需要 Apple 开发者账号，未内置。"))
                .font(.caption2).foregroundStyle(.tertiary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func developerRow(_ browser: NativeMessagingHostInstaller.Browser) -> some View {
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
                Text(folder(for: browser).path)
                    .font(.caption2.monospaced())
                    .foregroundStyle(.tertiary)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .textSelection(.enabled)
            }
            Spacer(minLength: 8)
            Button(MDMI18n.t("打开扩展页")) { open(browser) }
                .controlSize(.small)
            Button {
                BrowserExtensionLauncher.reveal(folder(for: browser))
            } label: {
                Image(systemName: "folder")
            }
            .controlSize(.small)
            .help(MDMI18n.t("在 Finder 中显示扩展目录"))
        }
    }

    /// Developer maintenance controls, reachable from simple mode too.
    private var developerTools: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Button(preparing ? "正在准备…" : "准备安装文件") { prepare() }
                    .disabled(preparing)
                Button(MDMI18n.t("修复网关")) { repair() }
                Button(MDMI18n.t("卸载"), role: .destructive) { uninstall() }
            }
            ForEach(installed) { browser in
                Text("\(browser.name)：\(folder(for: browser).path)")
                    .font(.caption2.monospaced())
                    .foregroundStyle(.secondary)
                    .textSelection(.enabled)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Text(MDMI18n.t("说明：Chrome 44 起，macOS 上不再允许用本地 CRX 静默安装扩展（必须来自 Chrome 应用商店），所以早先的「一键安装」不会生效。Safari 需要 Apple 开发者账号，未内置。"))
                .font(.caption2).foregroundStyle(.tertiary)
                .fixedSize(horizontal: false, vertical: true)
        }
    }

    private func folder(for browser: NativeMessagingHostInstaller.Browser) -> URL {
        browser.family == .chromium
            ? NativeMessagingHostInstaller.chromiumExtensionFolder
            : NativeMessagingHostInstaller.firefoxExtensionFolder
    }

    // MARK: - actions

    private func startConnecting() {
        // The primary action must be sufficient on its own. A first-time user
        // should not have to discover and flip a hidden technical switch before
        // the extension can reach the loopback server.
        if !store.browserCaptureEnabled { store.setBrowserCaptureEnabled(true) }
        let target = installed.first { seen[$0.seenKey] == nil } ?? installed.first
        guard let target else { return }
        open(target)
    }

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
            message = advanced
                ? "已写入 \(hosts.count) 份原生网关清单；扩展目录已准备就绪"
                    + (folders.isEmpty ? "（无需更新）" : "，已同步最新代码")
                : "已准备好扩展文件。接下来在浏览器里点一次「加载」即可，路径已自动复制。"
            refresh()
        } catch {
            message = advanced ? error.localizedDescription
                               : "准备失败：\(error.localizedDescription)"
        }
    }

    private func repair() {
        let written = NativeMessagingHostInstaller.repairIfNeeded()
        message = advanced
            ? (written.isEmpty ? "网关与扩展目录已是最新" : "已修复 \(written.count) 项（网关清单或扩展目录）")
            : (written.isEmpty ? "连接配置已是最新，无需修复" : "已自动修复 \(written.count) 项连接配置")
        refresh()
    }

    private func uninstall() {
        NativeMessagingHostInstaller.uninstall()
        message = advanced
            ? "已移除原生网关清单。已加载的扩展请在浏览器的扩展页里自行移除。"
            : "已断开浏览器连接。浏览器里已加载的扩展，请在扩展页面自行移除。"
        refresh()
    }

    private func open(_ browser: NativeMessagingHostInstaller.Browser) {
        // Auto-enabling capture belongs to the primary "开始连接" action only.
        // Re-enabling it here would silently override a switch the user has
        // deliberately turned off in simple mode.
        do {
            _ = try NativeMessagingHostInstaller.install(
                extensionID: NativeMessagingHostInstaller.extensionID,
                onlyInstalled: true)
            _ = try NativeMessagingHostInstaller.prepareExtensionFolders()
        } catch {
            message = advanced ? error.localizedDescription
                               : "打开失败：\(error.localizedDescription)"
            return
        }
        let result = BrowserExtensionLauncher.openExtensionsPage(for: browser)
        message = advanced
            ? result
            : "已打开 \(browser.name) 的扩展页面，文件夹路径已复制。按下面的「连接步骤」操作一次即可。"
        if !advanced && !store.browserCaptureEnabled {
            message += " 注意：「让浏览器里的下载交给 Siphon」目前是关闭的，需要先打开它，扩展才能连上。"
        }
        refresh()
    }
}
