import SwiftUI

extension IntegrationSettingsView {

    @ViewBuilder
    var mcpSection: some View {
        Section(MDMI18n.t("AI 客户端（MCP）")) {
            Toggle(MDMI18n.t("启用 MCP 服务"), isOn: Binding(
                get: { store.mcpEnabled },
                set: { store.setMCPEnabled($0) }))
            HStack {
                Text("http://127.0.0.1:\(MCPServer.port)/mcp")
                    .font(.caption.monospaced())
                    .textSelection(.enabled)
                Spacer()
            }
            Text(MDMI18n.t("让 Claude / Cursor 等 AI 客户端管理下载：add_download、list_tasks、pause_task、resume_task、remove_task。客户端需在请求头配置上面的本地接口令牌。"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var mdxpBridgeSection: some View {
        Section(MDMI18n.t("MDXP 桥（远程设备）")) {
            Toggle(MDMI18n.t("启用 MDXP 桥"), isOn: Binding(
                get: { store.mdxpEnabled },
                set: { store.setMDXPEnabled($0) }))
            HStack {
                Text("POST http://127.0.0.1:\(NativeMessagingServer.port)/mdxp")
                    .font(.caption.monospaced())
                    .textSelection(.enabled)
                Spacer()
            }
            Text(MDMI18n.t("JSON-RPC 2.0：mdxp.ping、tasks.list / get / add / pause / resume / remove / priority、config.get，事件流为 GET /mdxp/events。需在下方「远程设备配对」中完成配对，并在请求头携带 Authorization: Bearer <设备令牌>；与浏览器扩展共用同一回环端口。"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var webhookSection: some View {
        Section(MDMI18n.t("任务事件 Webhook")) {
            ForEach(webhooks) { ep in
                HStack(spacing: 10) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(ep.url).font(.caption.monospaced())
                            .lineLimit(1).truncationMode(.middle)
                        if !ep.secret.isEmpty {
                            Text(MDMI18n.t("已启用签名验证")).font(.caption2)
                                .foregroundStyle(.secondary)
                        }
                    }
                    Spacer()
                    Button(role: .destructive) {
                        WebhookManager.shared.remove(id: ep.id)
                        reloadWebhooks()
                    } label: { Image(systemName: "trash") }
                }
            }
            TextField("Webhook URL（任务完成/失败时 POST）", text: $webhookURLText)
                .textFieldStyle(.roundedBorder)
            HStack(spacing: 10) {
                Button(MDMI18n.t("添加")) {
                    let url = webhookURLText.trimmingCharacters(in: .whitespaces)
                    if WebhookPolicy.isAllowed(url,
                            allowPrivate: webhookAllowPrivate) != nil {
                        WebhookManager.shared.add(url: url)
                        webhookURLText = ""
                        webhookStatus = ""
                        reloadWebhooks()
                    } else {
                        webhookStatus = "地址被拒绝：仅接受 http/https；默认禁止本机与内网地址（可在下方显式开启）"
                    }
                }
                .disabled(!webhookURLText.contains("://"))
                Spacer(minLength: 0)
            }
            Toggle(MDMI18n.t("允许本机 / 内网 Webhook 地址"), isOn: Binding(
                get: { webhookAllowPrivate },
                set: {
                    webhookAllowPrivate = $0
                    UserDefaults.standard.set($0, forKey: WebhookPolicy.allowPrivateKey)
                }))
            Text(MDMI18n.t("任务进入完成 / 出错 / 移除终态时向每个地址 POST JSON；可选签名验证。仅允许 http/https，重定向逐跳复查，任务 URL 中的凭据与预签名参数会被脱敏后发送。失败不阻塞下载，最近一次错误显示在下方。"))
                .font(.caption).foregroundStyle(.secondary)
            if !webhookStatus.isEmpty {
                Text(webhookStatus).font(.caption).foregroundStyle(.orange)
            }
            if !webhookDeliveryStatus.isEmpty {
                Text("最近一次投递：\(webhookDeliveryStatus)")
                    .font(.caption).foregroundStyle(.secondary)
                    .textSelection(.enabled)
            }
        }
    }

    @ViewBuilder
    var rssSection: some View {
        Section(MDMI18n.t("RSS 订阅下载")) {
            ForEach(store.feedManager.feeds) { feed in
                VStack(alignment: .leading, spacing: 6) {
                    HStack(spacing: 10) {
                        Circle()
                            .fill(feed.lastError == nil ? Color.green : Color.orange)
                            .frame(width: 8, height: 8)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(feed.title).font(.body)
                            Text(feed.lastError ?? feed.url.absoluteString)
                                .font(.caption2.monospaced())
                                .lineLimit(1).truncationMode(.middle)
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        Toggle("", isOn: Binding(
                            get: { feed.enabled },
                            set: { store.feedManager.setEnabled(id: feed.id, $0) }))
                            .labelsHidden()
                        Button(role: .destructive) {
                            store.feedManager.remove(id: feed.id)
                        } label: {
                            Image(systemName: "trash")
                        }
                    }
                    DisclosureGroup("下载规则") {
                        TextField("包含正则（留空 = 全部）", text: Binding(
                            get: { feed.includePattern ?? "" },
                            set: { v in store.feedManager.update(id: feed.id) {
                                $0.includePattern = v.isEmpty ? nil : v } }))
                            .textFieldStyle(.roundedBorder)
                        TextField("排除正则", text: Binding(
                            get: { feed.excludePattern ?? "" },
                            set: { v in store.feedManager.update(id: feed.id) {
                                $0.excludePattern = v.isEmpty ? nil : v } }))
                            .textFieldStyle(.roundedBorder)
                        LabeledContent(MDMI18n.t("每次最多")) {
                            HStack(spacing: 6) {
                                TextField("", value: Binding(
                                    get: { feed.maxItemsPerRefresh ?? 0 },
                                    set: { v in store.feedManager.update(id: feed.id) {
                                        $0.maxItemsPerRefresh = v > 0 ? v : nil } }),
                                    format: .number)
                                    .labelsHidden()
                                    .textFieldStyle(.roundedBorder)
                                    .frame(width: 72)
                                Text(MDMI18n.t("条")).foregroundStyle(.secondary)
                            }
                        }
                        TextField("下载队列（默认 Default）", text: Binding(
                            get: { feed.queueName ?? "" },
                            set: { v in store.feedManager.update(id: feed.id) {
                                $0.queueName = v.isEmpty ? nil : v } }))
                            .textFieldStyle(.roundedBorder)
                        TextField("子目录（相对下载根目录，可留空）", text: Binding(
                            get: { feed.subdirectory ?? "" },
                            set: { v in store.feedManager.update(id: feed.id) {
                                $0.subdirectory = v.isEmpty ? nil : v } }))
                            .textFieldStyle(.roundedBorder)
                        Text(MDMI18n.t("规则只作用于新条目；被过滤的条目会标记为已读，不会在下次刷新时重试。"))
                            .font(.caption).foregroundStyle(.secondary)
                    }
                }
                .padding(.vertical, 2)
            }
            TextField("RSS / Atom 订阅地址", text: $feedURLText)
                .textFieldStyle(.roundedBorder)
            HStack(spacing: 10) {
                Button(MDMI18n.t("添加")) {
                    if let u = URL(string: feedURLText.trimmingCharacters(
                        in: .whitespacesAndNewlines)), u.scheme != nil {
                        store.feedManager.add(url: u)
                        feedURLText = ""
                        Task { await store.feedManager.refreshAll() }
                    }
                }
                .disabled(!feedURLText.contains("://"))
                Button(MDMI18n.t("立即刷新")) { Task { await store.feedManager.refreshAll() } }
                Spacer(minLength: 0)
            }
            Text(MDMI18n.t("每次刷新按 guid 去重，只下载新条目；首次添加不下载历史内容。应用运行期间每 30 分钟自动检查一次（有活动下载时顺延）。"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var bittorrentSection: some View {
        Section(MDMI18n.t("BitTorrent 增强（Tracker / 做种）")) {
            Toggle(MDMI18n.t("自动订阅公共 Tracker 列表"), isOn: Binding(
                get: { TrackerManager.shared.autoUpdateEnabled },
                set: { TrackerManager.shared.setAutoUpdate($0) }))
            LabeledContent(MDMI18n.t("当前可用 Tracker")) {
                Text("\(TrackerManager.shared.lastTrackers.count) 个").foregroundStyle(.secondary)
            }
            if let err = TrackerManager.shared.lastError {
                Text(err).font(.caption).foregroundStyle(.secondary)
            }
            TextField("Tracker 黑名单（每行一个，自动过滤）", text: $trackerBlacklistText, axis: .vertical)
                .textFieldStyle(.roundedBorder)
                .lineLimit(2...4)
            HStack(spacing: 10) {
                Button(MDMI18n.t("应用")) { TrackerManager.shared.setBlacklist(trackerBlacklistText) }
                Button(MDMI18n.t("立即刷新 Tracker")) { Task { await TrackerManager.shared.refresh() } }
                Spacer(minLength: 0)
            }

            LabeledContent(MDMI18n.t("做种比")) {
                TextField("0 = 不限", value: $seedRatio, format: .number)
                    .labelsHidden()
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 96)
            }
            LabeledContent(MDMI18n.t("做种时长（分）")) {
                TextField("0 = 不限", value: $seedTime, format: .number)
                    .labelsHidden()
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 96)
            }
            HStack(spacing: 10) {
                Button(MDMI18n.t("应用做种设置")) { store.applySeedSettings(ratio: seedRatio, time: seedTime) }
                Spacer(minLength: 0)
            }
            Toggle(MDMI18n.t("新任务默认顺序下载"), isOn: $btSequentialByDefault)
            Toggle(MDMI18n.t("新任务默认校验完整性"), isOn: $btCheckIntegrityByDefault)
            Text(MDMI18n.t("顺序下载让视频开头先到位；校验完整性会在续传时重查已写分片。仅影响之后新建的任务，已存在的任务可在进度窗口里单独调整。"))
                .font(.caption).foregroundStyle(.secondary)
            Text(MDMI18n.t("Tracker 列表定时从公开源拉取、去重后注入 aria2；做种比/时长作用于全部 BT 任务，达到后自动停止做种。"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

}
