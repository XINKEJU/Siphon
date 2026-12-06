import SwiftUI

/// 速度 tab（乌龟模式 / 全局限速 / 快速设置）。
struct SpeedSettingsView: View {
    @Environment(DownloadStore.self) private var store
    @State private var limitText = ""
    @State private var lowSpeedText = ""

    var body: some View {
        Form {
            Section("乌龟模式（三档限速）") {
                Picker("模式", selection: Binding(
                    get: { store.turtleConfig.mode },
                    set: { store.turtleConfig.mode = $0 })) {
                    ForEach(TurtleMode.allCases) { mode in
                        Text(mode.rawValue).tag(mode)
                    }
                }
                .pickerStyle(.segmented)
                if store.turtleConfig.mode != .off {
                    HStack {
                        Text("限速")
                        TextField("字节/秒", value: Binding(
                            get: { store.turtleConfig.limitBytesPerSec },
                            set: { store.turtleConfig.limitBytesPerSec = $0 }),
                            format: .number)
                            .textFieldStyle(.roundedBorder)
                        Text("B/s").foregroundStyle(.secondary)
                    }
                }
                if store.turtleConfig.mode == .auto {
                    HStack {
                        Text("时段")
                        TextField("开始(分)", value: Binding(
                            get: { store.turtleConfig.autoStartMinutes },
                            set: { store.turtleConfig.autoStartMinutes = $0 }),
                            format: .number)
                            .textFieldStyle(.roundedBorder)
                        Text("–").foregroundStyle(.secondary)
                        TextField("结束(分)", value: Binding(
                            get: { store.turtleConfig.autoEndMinutes },
                            set: { store.turtleConfig.autoEndMinutes = $0 }),
                            format: .number)
                            .textFieldStyle(.roundedBorder)
                    }
                    Text("开始/结束为当日分钟数（如 1320=22:00，420=07:00），支持跨零点。仅此时段内限速。")
                        .font(.caption).foregroundStyle(.secondary)
                }
                Text("乌龟模式与全局限速叠加，取二者较小值。")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("全局限速") {
                HStack {
                    TextField("字节/秒", text: $limitText, prompt: Text("留空为不限速"))
                        .textFieldStyle(.roundedBorder)
                    Button("应用") { store.applySpeedLimit(limitText) }
                }
                Text("同时作用于 aria2（--max-overall-download-limit）、原生 HTTP/HLS/DASH（令牌桶）与外部工具。")
                    .font(.caption).foregroundStyle(.secondary)
                Text(EngineCapabilities.summary(.perTaskLimit))
                    .font(.caption).foregroundStyle(.tertiary)
                Toggle("仅在我使用电脑时应用全局限速", isOn: Binding(
                    get: { store.limitOnlyWhenActive },
                    set: { store.limitOnlyWhenActive = $0 }))
                Text("键盘/鼠标空闲超过 1 分钟后自动解除限速，回来操作时恢复；与 MDM 的同名选项一致。")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("下载限额") {
                HStack {
                    Text("每小时最多下载")
                    TextField("0 = 不限", value: Binding(
                        get: { store.hourlyQuotaMB },
                        set: { store.hourlyQuotaMB = max(0, $0) }),
                        format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 100)
                    Text("MB").foregroundStyle(.secondary)
                }
                if store.hourlyQuotaMB > 0 {
                    Text("本小时已用 \(Formatting.bytes(store.hourlyQuotaUsedBytes)) / \(store.hourlyQuotaMB) MB；达到后暂停全部活动任务，下一个小时自动恢复仅因限额暂停的任务。")
                        .font(.caption).foregroundStyle(.secondary)
                } else {
                    Text("0 表示不限额。达到限额时暂停而非删除，任务保留在列表中。")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            Section("低速熔断") {
                HStack {
                    TextField("字节/秒", text: $lowSpeedText, prompt: Text("0 = 关闭"))
                        .textFieldStyle(.roundedBorder)
                    Text("B/s").foregroundStyle(.secondary)
                    Button("应用") {
                        LowSpeedPolicy.limit = Int64(lowSpeedText.trimmingCharacters(in: .whitespaces)) ?? 0
                        lowSpeedText = "\(LowSpeedPolicy.limit)"
                    }
                }
                Text("连接持续 10 秒低于该速度时，自动断开并尝试下一来源（aria2 lowest-speed-limit 模型）。")
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section("快速设置") {
                GlassGroup(spacing: 8) {
                    ForEach(["", "524288", "1048576", "5242880"], id: \.self) { v in
                        Button(v.isEmpty ? "不限速" : Formatting.speed(Int64(v) ?? 0)) {
                            limitText = v
                            store.applySpeedLimit(v)
                        }
                        .controlSize(.small)
                        .glassButton()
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
