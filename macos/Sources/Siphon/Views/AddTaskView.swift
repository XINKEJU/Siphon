import SwiftUI
import AppKit

/// "New download" sheet. Grouped form for content, glass identity card above,
/// and a single glass button group at the bottom. macOS convention: labelled
/// rows, explicit destination picker, prominent default action.
struct AddTaskView: View {
    @Environment(DownloadStore.self) private var store
    @EnvironmentObject private var theme: MDMThemeStore
    @Environment(\.dismiss) private var dismiss

    @State private var urlString = ""
    @State private var name = ""
    @State private var queueName = "Default"
    @State private var priority = 0
    @State private var showAdvanced = false
    @State private var showBatch = false
    @State private var userAgent = ""
    @State private var referer = ""
    @State private var proxy = ""
    @State private var checksumText = ""
    @State private var detected: DownloadProtocol = .https
    @State private var clipboardLink: String?
    @State private var videoSite = false
    @State private var ytdlpQuality: YtDlpResolver.Quality = .auto
    @State private var subtitleChoice: YtDlpResolver.SubtitleChoice = .none

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            // Floating identity card. It also surfaces the detected protocol,
            // so the glass has a meaningful job instead of being decorative.
            HStack(spacing: 12) {
                Image(systemName: "arrow.down.circle.fill")
                    .font(theme.font(size: 34))
                    .foregroundStyle(Color.accentColor)
                VStack(alignment: .leading, spacing: 2) {
                    Text(MDMI18n.t("新建下载")).font(.title3.weight(.semibold))
                    Text(MDMI18n.t("链接、专用链、网关地址，或多行批量列表"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                Spacer(minLength: 6)
                ProtocolBadge(proto: detected)
            }
            .padding(18)
            .glassCard(cornerRadius: 16)
            .padding(.horizontal, 16)
            .padding(.top, 16)
            .onAppear(perform: loadClipboard)

            Divider().padding(.top, 14)

            Form {
                Section {
                    TextField(MDMI18n.t("链接（可多行，每行一个）"), text: $urlString, prompt: Text("https://… / thunder:// / ipfs:// / s3:// / img_{001..100}.jpg"), axis: .vertical)
                        .textFieldStyle(.roundedBorder)
                        .lineLimit(1...6)
                        .onChange(of: urlString) { _, v in updateDetection(v) }

                    LabeledContent(MDMI18n.t("下载引擎"), value: detected.transport.displayName)

                    Text(URINormalizer.capabilitySummary)
                        .font(.caption2)
                        .foregroundStyle(.tertiary)
                        .fixedSize(horizontal: false, vertical: true)

                    DisclosureGroup("批量序列（星号 / 数字 / 字母）", isExpanded: $showBatch) {
                        BatchSequencePanel(urlString: $urlString)
                    }

                    TextField(MDMI18n.t("文件名（可选）"), text: $name)
                        .textFieldStyle(.roundedBorder)

                    if videoSite {
                        Picker(MDMI18n.t("视频画质"), selection: $ytdlpQuality) {
                            ForEach(YtDlpResolver.Quality.allCases) { q in
                                Text(q.label).tag(q)
                            }
                        }
                        Picker(MDMI18n.t("字幕"), selection: $subtitleChoice) {
                            ForEach(YtDlpResolver.SubtitleChoice.allCases) { choice in
                                Text(choice.label).tag(choice)
                            }
                        }
                        Text(MDMI18n.t("字幕会写成独立文件；本机有 ffmpeg 时同时嵌入视频。音视频合流也需要 ffmpeg。"))
                            .font(.caption2).foregroundStyle(.tertiary)
                    }

                    Picker(MDMI18n.t("队列"), selection: $queueName) {
                        ForEach(store.queues.queues) { q in
                            Text(q.name).tag(q.name)
                        }
                    }
                    Picker(MDMI18n.t("优先级"), selection: $priority) {
                        Text(MDMI18n.t("低（-1）")).tag(-1)
                        Text(MDMI18n.t("普通（0）")).tag(0)
                        Text(MDMI18n.t("高（1）")).tag(1)
                    }

                    HStack {
                        Text(MDMI18n.t("保存到"))
                            .foregroundStyle(.secondary)
                        Spacer()
                        Text(store.downloadDirectory.path)
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .foregroundStyle(.secondary)
                        Button(MDMI18n.t("更改…")) { chooseDirectory() }
                            .controlSize(.small)
                    }
                }

                DisclosureGroup("高级选项", isExpanded: $showAdvanced) {
                    TextField("User-Agent", text: $userAgent)
                        .textFieldStyle(.roundedBorder)
                    TextField("Referer", text: $referer)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("自定义请求头会传给 aria2、libcurl 与原生 HLS/DASH 引擎。"))
                        .font(.caption)
                        .foregroundStyle(.tertiary)

                    TextField(MDMI18n.t("代理（可选，如 http://host:port 或 socks5://host:port）"), text: $proxy)
                        .textFieldStyle(.roundedBorder)
                    Text(MDMI18n.t("留空跟随全局代理；填 direct 则本任务直连。"))
                        .font(.caption)
                        .foregroundStyle(.tertiary)

                    TextField(MDMI18n.t("校验和（可选）"), text: $checksumText)
                        .textFieldStyle(.roundedBorder)
                        .font(.system(.body, design: .monospaced))
                    Text(MDMI18n.t("下载完成后自动校验，不符则自动重下一次。支持 sha512:/sha384:/sha256:/sha1:/md5: 前缀；纯十六进制串按 SHA-256 处理。"))
                        .font(.caption)
                        .foregroundStyle(.tertiary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .formStyle(.grouped)
            .frame(minHeight: 250)

            Divider()

            // One lens system for the whole action row, so adjacent glass
            // buttons merge rather than stacking separate blurs.
            GlassGroup(spacing: 10) {
                if let clip = clipboardLink {
                    Button(MDMI18n.t("粘贴剪贴板链接")) {
                        urlString = clip
                        updateDetection(urlString)
                    }
                    .controlSize(.small)
                    .glassButton()
                }
                Spacer()
                Button(MDMI18n.t("取消"), role: .cancel) { dismiss() }
                    .keyboardShortcut(.cancelAction)
                    .glassButton()
                Button(MDMI18n.t("开始下载")) { commit() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(!isValid)
                    .glassButton(prominent: true)
            }
            .padding(16)
        }
        .frame(width: 560)
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
    }

    private var isValid: Bool {
        let t = urlString.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !t.isEmpty else { return false }
        if t.contains("\n") { return !PlaylistImporter.parse(t).isEmpty }
        return URL(string: t)?.scheme != nil
    }

    /// Read the pasteboard once on appear, not on every body evaluation.
    private func loadClipboard() {
        guard let raw = NSPasteboard.general.string(forType: .string) else { return }
        let t = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.contains("://") { clipboardLink = t }
    }

    private func updateDetection(_ v: String) {
        let t = v.trimmingCharacters(in: .whitespacesAndNewlines)
        videoSite = false
        if t.contains("\n") { detected = .playlist; return }
        guard let u = URL(string: t) else { return }
        detected = DownloadProtocol.detect(from: u)
        // 只有 yt-dlp 可用且站点受支持时才展示画质选项。
        videoSite = UserDefaults.standard.bool(forKey: "Siphon.ytdlp")
            && YtDlpResolver.available()
            && YtDlpResolver.isSupported(u)
    }

    private func commit() {
        var options: [String: String] = [:]
        if !userAgent.isEmpty { options["User-Agent"] = userAgent }
        if !referer.isEmpty { options["Referer"] = referer }
        // Same key the browser hand-off uses, so both paths behave identically
        // in the native engine and in aria2.
        let trimmedProxy = proxy.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmedProxy.isEmpty { options["Siphon.Proxy"] = trimmedProxy }
        if videoSite {
            // Empty string is an explicit "no subtitles" and blocks the global
            // default injected in enqueueMedias; nil (key absent) means inherit.
            options["Siphon.Subtitles"] = subtitleChoice.languages ?? ""
        }
        let trimmedChecksum = checksumText.trimmingCharacters(in: .whitespacesAndNewlines)
        store.add(urlString: urlString,
                  name: name.isEmpty ? nil : name,
                  queueName: queueName,
                  options: options,
                  checksum: trimmedChecksum.isEmpty ? nil : trimmedChecksum.lowercased(),
                  priority: priority,
                  ytdlpQuality: videoSite ? ytdlpQuality : .auto)
        dismiss()
    }

    private func chooseDirectory() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        panel.prompt = "选择"
        if panel.runModal() == .OK, let url = panel.url {
            store.downloadDirectory = url
        }
    }
}

/// MDM's batch generator: a URL template with `*` plus a numeric, letter or
/// custom sequence. The generated form uses the brace syntax the normaliser
/// already understands (`{001..010}`, `{a,b,c}`), so one line yields many tasks.
private struct BatchSequencePanel: View {
    @Binding var urlString: String
    @ObservedObject private var theme = MDMThemeStore.shared

    @State private var template = "https://example.com/file_*.jpg"
    @State private var mode: Mode = .number
    @State private var start = "1"
    @State private var end = "10"
    @State private var step = "1"
    @State private var padding = 0
    @State private var letterStart = "a"
    @State private var letterEnd = "z"
    @State private var list = ""
    @State private var message = ""

    private enum Mode: String, CaseIterable, Identifiable {
        case number, letter, list
        var id: String { rawValue }
        var title: String {
            switch self {
            case .number: return "数字"
            case .letter: return "字母"
            case .list: return "列表"
            }
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            TextField(MDMI18n.t("模板（用 * 代表序号）"), text: $template,
                      prompt: Text("https://example.com/file_*.jpg"))
                .textFieldStyle(.roundedBorder)

            Picker(MDMI18n.t("序列"), selection: $mode) {
                ForEach(Mode.allCases) { Text($0.title).tag($0) }
            }
            .pickerStyle(.segmented)

            controls

            HStack {
                Text(countText).font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button(MDMI18n.t("生成到链接框")) { apply() }
                    .disabled(tokens.isEmpty)
            }
            if !message.isEmpty {
                Text(message).font(.caption).foregroundStyle(.secondary)
            }
            Text(MDMI18n.t("生成的片段会追加到上方链接框；花括号由统一入口展开，最多 1000 条。"))
                .font(.caption2).foregroundStyle(.tertiary)
        }
        .font(theme.font(size: 12))
    }

    @ViewBuilder
    private var controls: some View {
        switch mode {
        case .number:
            HStack(spacing: 8) {
                numberField("起", text: $start)
                numberField("止", text: $end)
                numberField("步长", text: $step)
                Stepper("补零 \(padding)", value: $padding, in: 0...8)
                    .fixedSize()
            }
        case .letter:
            HStack(spacing: 8) {
                TextField("a", text: $letterStart)
                    .textFieldStyle(.roundedBorder).frame(width: 56)
                Text(MDMI18n.t("到")).foregroundStyle(.secondary)
                TextField("z", text: $letterEnd)
                    .textFieldStyle(.roundedBorder).frame(width: 56)
            }
        case .list:
            TextField(MDMI18n.t("用逗号或空格分隔，如 hd,sd,原画"), text: $list)
                .textFieldStyle(.roundedBorder)
        }
    }

    private func numberField(_ title: String, text: Binding<String>) -> some View {
        HStack(spacing: 4) {
            Text(title).foregroundStyle(.secondary)
            TextField("", text: text)
                .textFieldStyle(.roundedBorder)
                .frame(width: 58)
        }
    }

    private var countText: String {
        tokens.isEmpty ? "填写范围后显示数量" : "将生成 \(tokens.count) 个链接"
    }

    private var tokens: [String] {
        switch mode {
        case .number:
            guard let s = Int(start), let e = Int(end) else { return [] }
            let stride = max(1, Int(step) ?? 1)
            let (lo, hi) = s <= e ? (s, e) : (e, s)
            let format = padding > 0 ? "%0\(padding)d" : "%d"
            var out: [String] = []
            var n = lo
            while n <= hi && out.count < 1000 {
                out.append(String(format: format, n))
                n += stride
            }
            return out
        case .letter:
            guard let a = letterStart.lowercased().first?.asciiValue.map(Int.init),
                  let b = letterEnd.lowercased().first?.asciiValue.map(Int.init) else { return [] }
            let (lo, hi) = a <= b ? (a, b) : (b, a)
            return (lo...hi).map { code in
                String(Character(UnicodeScalar(UInt8(code))))
            }
        case .list:
            return list.split(whereSeparator: {
                $0 == "," || $0.isWhitespace
            }).map(String.init).prefix(1000).map { $0 }
        }
    }

    private func apply() {
        let values = tokens
        guard !values.isEmpty, template.contains("*") else {
            message = template.contains("*") ? "序号范围为空" : "模板需包含 *（* 会被替换为序号）"
            return
        }
        let group = values.count == 1
            ? values[0]
            : "{" + values.joined(separator: ",") + "}"
        let line = template.replacingOccurrences(of: "*", with: group)
        if urlString.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            urlString = line
        } else {
            urlString += "\n" + line
        }
        message = "已生成 \(values.count) 个链接"
    }
}
