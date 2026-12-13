import SwiftUI

/// 速度 tab（乌龟模式 / 全局限速 / 快速设置）。
struct SpeedSettingsView: View {
    @Environment(DownloadStore.self) private var store
    @State private var limitText = ""
    @State private var lowSpeedText = ""
    @State private var lowSpeedError: String?

    var body: some View {
        Form {
            Section(MDMI18n.t("临时减速（看网页、开会时用）")) {
                Picker("模式", selection: Binding(
                    get: { store.turtleConfig.mode },
                    set: { store.turtleConfig.mode = $0 })) {
                    ForEach(TurtleMode.allCases) { mode in
                        Text(mode.rawValue).tag(mode)
                    }
                }
                if store.turtleConfig.mode != .off {
                    LabeledContent(MDMI18n.t("限速")) {
                        HStack(spacing: 6) {
                            TextField("", value: Binding(
                                get: { store.turtleConfig.limitBytesPerSec },
                                set: { store.turtleConfig.limitBytesPerSec = $0 }),
                                format: .number)
                                .labelsHidden()
                                .textFieldStyle(.roundedBorder)
                                .frame(width: 110)
                            Text("B/s").foregroundStyle(.secondary)
                        }
                    }
                }
                if store.turtleConfig.mode == .auto {
                    LabeledContent(MDMI18n.t("时段（分钟）")) {
                        HStack(spacing: 6) {
                            TextField("", value: Binding(
                                get: { store.turtleConfig.autoStartMinutes },
                                set: { store.turtleConfig.autoStartMinutes = $0 }),
                                format: .number)
                                .labelsHidden()
                                .textFieldStyle(.roundedBorder)
                                .frame(width: 78)
                            Text("–").foregroundStyle(.secondary)
                            TextField("", value: Binding(
                                get: { store.turtleConfig.autoEndMinutes },
                                set: { store.turtleConfig.autoEndMinutes = $0 }),
                                format: .number)
                                .labelsHidden()
                                .textFieldStyle(.roundedBorder)
                                .frame(width: 78)
                        }
                    }
                    Text(MDMI18n.t("填的是从 0 点算起的分钟数（例如 22:00 填 1320），可以跨午夜；只在这个时段减速。"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                Text(MDMI18n.t("临时减速和全局限速同时设置时，以更慢的那个为准。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("全局限速")) {
                LabeledContent(MDMI18n.t("下载上限")) {
                    HStack(spacing: 6) {
                        TextField("", text: $limitText, prompt: Text(MDMI18n.t("留空为不限速")))
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 130)
                        Text("B/s").foregroundStyle(.secondary)
                        Button(MDMI18n.t("应用")) {
                            store.applySpeedLimit(limitText)
                            if store.speedLimitError == nil { limitText = store.speedLimitText }
                        }
                    }
                }
                if let err = store.speedLimitError {
                    Text(err).font(.caption).foregroundStyle(.red)
                }
                if !store.speedLimitRecent.isEmpty {
                    HStack(spacing: 6) {
                        Text(MDMI18n.t("最近自定义")).font(.caption).foregroundStyle(.secondary)
                        ForEach(store.speedLimitRecent, id: \.self) { kbps in
                            Button("\(kbps) KB/s") {
                                store.applySpeedLimit(String(kbps * 1024))
                                limitText = store.speedLimitText
                            }
                            .buttonStyle(.borderless)
                        }
                    }
                }
                Text(EngineCapabilities.summary(.globalLimit))
                    .font(.caption).foregroundStyle(.tertiary)
                Text(EngineCapabilities.summary(.perTaskLimit))
                    .font(.caption).foregroundStyle(.tertiary)
                Toggle(MDMI18n.t("仅在我使用电脑时应用全局限速"), isOn: Binding(
                    get: { store.limitOnlyWhenActive },
                    set: { store.limitOnlyWhenActive = $0 }))
                Text(MDMI18n.t("你离开电脑 1 分钟后自动解除限速，回来操作时恢复。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("做种上传限速")) {
                LabeledContent(MDMI18n.t("上传上限")) {
                    HStack(spacing: 6) {
                        TextField("", text: Binding(
                            get: { store.globalUploadLimitText },
                            set: { store.globalUploadLimitText = $0 }),
                            prompt: Text(MDMI18n.t("留空为不限速")))
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 130)
                        Text("B/s").foregroundStyle(.secondary)
                        Button(MDMI18n.t("应用")) {
                            store.applyGlobalUploadLimit(store.globalUploadLimitText)
                        }
                    }
                }
                if let err = store.globalUploadLimitError {
                    Text(err).font(.caption).foregroundStyle(.red)
                }
                Text(MDMI18n.t("只限制 BT 做种的上传带宽，不影响下载。留空或 0 为不限速；aria2 重启后自动重新应用。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("下载限额")) {
                LabeledContent(MDMI18n.t("每小时最多下载")) {
                    HStack(spacing: 6) {
                        TextField("", value: Binding(
                            get: { store.hourlyQuotaMB },
                            set: { store.hourlyQuotaMB = max(0, $0) }),
                            format: .number)
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 80)
                        Text("MB").foregroundStyle(.secondary)
                    }
                }
                if store.hourlyQuotaMB > 0 {
                    Text("本小时已用 \(Formatting.bytes(store.hourlyQuotaUsedBytes)) / \(store.hourlyQuotaMB) MB；达到后暂停全部活动任务，下一个小时自动恢复仅因限额暂停的任务。")
                        .font(.caption).foregroundStyle(.secondary)
                } else {
                    Text(MDMI18n.t("0 表示不限额。达到限额时暂停而非删除，任务保留在列表中。"))
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            Section(MDMI18n.t("下载太慢时")) {
                LabeledContent(MDMI18n.t("低速阈值")) {
                    HStack(spacing: 6) {
                        TextField("", text: $lowSpeedText, prompt: Text(MDMI18n.t("0 = 关闭")))
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 120)
                        Text("B/s").foregroundStyle(.secondary)
                        Button(MDMI18n.t("应用")) {
                        let trimmed = lowSpeedText.trimmingCharacters(in: .whitespaces)
                        if trimmed.isEmpty {
                            LowSpeedPolicy.limit = 0
                            lowSpeedError = nil
                        } else if let v = Int64(trimmed), v >= 0 {
                            LowSpeedPolicy.limit = v
                            lowSpeedError = nil
                        } else {
                            lowSpeedError = "请输入 0 或正整数（字节/秒）；0 表示关闭。"
                        }
                            lowSpeedText = "\(LowSpeedPolicy.limit)"
                        }
                    }
                }
                if let err = lowSpeedError {
                    Text(err).font(.caption).foregroundStyle(.red)
                }
                Text(MDMI18n.t("如果速度连续 10 秒低于这个值，普通网页下载会自动重连或换一个来源重试。"))
                    .font(.caption).foregroundStyle(.secondary)
                Text(EngineCapabilities.summary(.lowSpeedCutoff))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            Section(MDMI18n.t("一键限速")) {
                HStack(spacing: 8) {
                    ForEach(["", "524288", "1048576", "5242880"], id: \.self) { v in
                        Button(v.isEmpty ? "不限速" : Formatting.speed(Int64(v) ?? 0)) {
                            limitText = v
                            store.applySpeedLimit(v)
                        }
                    }
                }
            }
        }
        .formStyle(.grouped)
        .onAppear {
            limitText = store.speedLimitText
            lowSpeedText = "\(LowSpeedPolicy.limit)"
        }
    }
}
