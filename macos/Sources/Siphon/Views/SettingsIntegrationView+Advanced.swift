import SwiftUI
import AppKit

extension IntegrationSettingsView {

    @ViewBuilder
    var githubMirrorsSection: some View {
        Section(MDMI18n.t("palette.githubSection")) {
            Toggle(MDMI18n.t("palette.githubToggle"), isOn: Binding(
                get: { store.githubMirrorsEnabled },
                set: { store.githubMirrorsEnabled = $0 }))
            Text(MDMI18n.t("palette.githubHint"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var upnpSection: some View {
        Section(MDMI18n.t("UPnP / NAT-PMP 端口映射（BT 入站）")) {
            LabeledContent(MDMI18n.t("BT 监听端口")) {
                TextField("6881", text: $btPortText)
                    .labelsHidden()
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 100)
            }
            HStack(spacing: 10) {
                Button(MDMI18n.t("检测 NAT 类型")) {
                    let t = PortMapper.shared.detect()
                    natResult = "NAT：\(t.rawValue)  外网 IP：\(PortMapper.shared.externalIP ?? "—")"
                }
                Button(MDMI18n.t("映射端口")) {
                    // Map exactly the port aria2 is configured to listen on,
                    // not the raw text field (which may hold an uncommitted
                    // or invalid value while `btListenPort` stays valid).
                    let port = Aria2Bootstrap.btListenPort
                    Task {
                        let ok = await PortMapper.shared.mapPortAsync(internalPort: port, description: "Siphon")
                        natResult = ok
                            ? "已映射 TCP/UDP \(port) via \(PortMapper.shared.natType.rawValue)  外网 IP：\(PortMapper.shared.externalIP ?? "—")"
                            : "映射失败：\(PortMapper.shared.lastError ?? "未知原因")"
                    }
                }
                Spacer(minLength: 0)
            }
            if !natResult.isEmpty {
                Text(natResult).font(.caption).foregroundStyle(.secondary)
            }
            Text(MDMI18n.t("为 BitTorrent 入站连接做 UPnP / NAT-PMP 端口映射（TCP 与 UDP/DHT），提升做种与连接数。无可用网关或沙盒阻止组播时自动跳过并报告原因，不影响下载。"))
                .font(.caption).foregroundStyle(.secondary)
            Text(EngineCapabilities.summary(.btInboundPort))
                .font(.caption).foregroundStyle(.tertiary)
        }
    }

    @ViewBuilder
    var ed2kSection: some View {
        Section(MDMI18n.t("eD2K 服务器（原生 P2P 后端）")) {
            TextField("eD2K 服务器（每行 host:port，默认端口 4661）",
                      text: $ed2kServersText, axis: .vertical)
                .textFieldStyle(.roundedBorder)
                .lineLimit(2...4)
            HStack(spacing: 10) {
                Button(MDMI18n.t("应用")) {
                    ED2KServerList.shared.setServers(
                        ed2kServersText.components(separatedBy: .newlines))
                }
                Spacer(minLength: 0)
            }
            Text(MDMI18n.t("链接未内嵌 |sources,host:port| 时，原生 eD2K 后端会用这些服务器做 OP_GETSOURCES 寻源；服务器变更会在当前传输结束后生效，不会打断正在下载的任务。"))
                .font(.caption).foregroundStyle(.secondary)
            // Kad is a stored-only preference: the DHT is not implemented,
            // so an editable "Apply" UI was a dead switch. Keep the saved
            // value visible (and clearable) but make it explicitly inert.
            TextField("Kad 引导节点（暂未实现，仅供留存）",
                      text: $ed2kKadText, axis: .vertical)
                .textFieldStyle(.roundedBorder)
                .lineLimit(2...4)
                .disabled(true)
            HStack(spacing: 10) {
                Button(MDMI18n.t("清除")) {
                    ED2KServerList.shared.setKadBootstrap([])
                    ed2kKadText = ""
                }
                .disabled(ed2kKadText.isEmpty)
                Spacer(minLength: 0)
            }
            Text(MDMI18n.t("Kad / UDP DHT 引导尚未实现：这里只展示历史保存的配置，不会用于寻源，也不会影响后端。无内嵌源且未配置服务器的链接仍会报 noSources。"))
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var pluginSection: some View {
        Section(MDMI18n.t("插件沙箱（JavaScript 解析器 · API v2）")) {
            if pluginItems.isEmpty {
                Text(MDMI18n.t("未加载任何插件。插件目录：~/Library/Application Support/Siphon/plugins/"))
                    .font(.caption).foregroundStyle(.secondary)
            } else {
                ForEach(pluginItems) { info in
                    // Label on the left, switch on the trailing edge like every
                    // other switch in Settings; the metadata lines live inside
                    // the label so the row still reads top-down.
                    Toggle(isOn: Binding(
                        get: { info.enabled },
                        set: { on in
                            PluginHost.shared.setEnabled(name: info.name, on: on)
                            pluginItems = PluginHost.shared.pluginInfos
                        })) {
                        VStack(alignment: .leading, spacing: 2) {
                            HStack(spacing: 6) {
                                Text(info.name).font(.body)
                                Text("v\(info.version)")
                                    .font(.caption2).foregroundStyle(.secondary)
                                Text("API \(info.apiVersion)")
                                    .font(.caption2).foregroundStyle(.secondary)
                                if info.priority != 0 {
                                    Text("优先级 \(info.priority)")
                                        .font(.caption2).foregroundStyle(.secondary)
                                }
                            }
                            if let error = info.error {
                                Text(error).font(.caption2).foregroundStyle(.red)
                            } else {
                                Text(info.matches.joined(separator: " · "))
                                    .font(.caption2).foregroundStyle(.secondary)
                                    .lineLimit(1)
                            }
                            if !info.networkHosts.isEmpty {
                                Text(MDMI18n.t("网络权限：") + info.networkHosts.joined(separator: " · "))
                                    .font(.caption2).foregroundStyle(.secondary)
                                    .lineLimit(1)
                            }
                        }
                    }
                }
            }
            HStack(spacing: 10) {
                Button(MDMI18n.t("重新加载")) {
                    PluginHost.shared.reload()
                    pluginItems = PluginHost.shared.pluginInfos
                }
                Button(MDMI18n.t("打开插件目录")) {
                    NSWorkspace.shared.open(PluginHost.shared.ensurePluginsDirectory())
                }
                Button(MDMI18n.t("创建示例插件")) {
                    _ = PluginHost.shared.createExamplePlugin()
                    pluginItems = PluginHost.shared.pluginInfos
                }
                Spacer(minLength: 0)
            }
            Text("插件在 JSContext 中运行，已移除常见触网/触盘 API。manifest 的 permissions 只能申请 \"network:host\" 形式的网络白名单（fetchSync 8 秒超时、2 MiB 上限、不自动跟随重定向），并提供每个插件独立的 storage（≤256 KiB）；其他权限声明会被拒绝加载。脚本路径被限制在插件目录内且不超过 1 MiB。注意：这不是进程级沙箱，JavaScriptCore 与 App 同进程、纯 JS 死循环无法中断，恶意脚本仍可能卡住插件工作队列或利用 JSC 漏洞——请只安装可信插件。API v2 支持 priority、mirrors、checksum 与 queue 字段，v1 插件保持兼容。")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    @ViewBuilder
    var pairingSection: some View {
        Section(MDMI18n.t("远程设备配对（MDXP 设备码）")) {
            if !pairingActive {
                HStack(spacing: 10) {
                    Button(MDMI18n.t("生成配对码")) {
                        pairingCode = RemotePairing.shared.beginPairing()
                        pairingActive = true
                    }
                    Spacer(minLength: 0)
                }
            } else {
                LabeledContent(MDMI18n.t("配对码")) {
                    Text(pairingCode).font(.title3.monospaced())
                        .textSelection(.enabled)
                }
                TextField("远程设备名（可选）", text: $pairingDeviceName)
                    .textFieldStyle(.roundedBorder)
                HStack(spacing: 10) {
                    Button(MDMI18n.t("确认配对")) {
                        if RemotePairing.shared.confirmPairing(deviceName: pairingDeviceName) != nil {
                            pairedDevices = RemotePairing.shared.devices
                            pairingDeviceName = ""
                            pairingActive = false
                        }
                    }
                    Button(MDMI18n.t("取消"), role: .destructive) {
                        RemotePairing.shared.cancelPairing()
                        pairingActive = false
                    }
                    Spacer(minLength: 0)
                }
                Text(MDMI18n.t("将配对码在远程设备 / MDXP 中继上验证即可完成握手；配对后设备令牌可直接作为 MDXP 桥的 Bearer 令牌。配对码 5 分钟内有效。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            if !pairedDevices.isEmpty {
                ForEach(pairedDevices) { d in
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(d.name)
                            Text(d.token.prefix(12) + "…  ·  "
                                  + d.pairedAt.formatted(date: .abbreviated, time: .shortened))
                                .font(.caption2).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button(role: .destructive) {
                            RemotePairing.shared.remove(deviceID: d.id)
                            pairedDevices = RemotePairing.shared.devices
                        } label: { Image(systemName: "trash") }
                    }
                }
            }
        }
    }

    @ViewBuilder
    var aria2Section: some View {
        Section(MDMI18n.t("P2P 引擎（aria2，随应用打包）")) {
            LabeledContent(MDMI18n.t("引擎状态")) {
                HStack(spacing: 8) {
                    Circle()
                        .fill(store.aria2Ready ? Color.green : Color.red)
                        .frame(width: 8, height: 8)
                    Text(store.aria2Status).foregroundStyle(.secondary)
                }
            }

            Text(MDMI18n.t("aria2c 随应用打包（GPLv2，独立进程），仅用于 BitTorrent / Magnet / Metalink / SFTP。HTTP/HTTPS/FTP、eD2K 等由原生 Swift 引擎处理，无需任何外部依赖。"))
                .font(.caption).foregroundStyle(.secondary)
            HStack(spacing: 8) {
                Button(MDMI18n.t("重新启动引擎")) { Task { await store.restartAria2() } }
                Button(MDMI18n.t("停止引擎"), role: .destructive) { store.stop() }
            }
        }
    }

}
