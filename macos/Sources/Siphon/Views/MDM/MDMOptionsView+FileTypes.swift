import SwiftUI

/// File types page: which downloads the browser hands over, which sites and
/// links it must not, and how small a file can be and still count.
///
/// The same `BrowserCaptureRules` the extension reads backs every control, so an
/// edit applies without restarting the browser. Types are shown as a tagged
/// grid grouped by what the file actually is — a 60-item space-separated line
/// (the wire format) is unreadable, and the wire format is not the user's
/// mental model. The string is still what gets stored and sent.
struct MDMFileTypesPage: View {
    @State private var types = BrowserCaptureRules.types
    @State private var excludedSites = BrowserCaptureRules.excludedSites
    @State private var addresses = BrowserCaptureRules.excludedAddresses
    @State private var minKb = BrowserCaptureRules.minKb
    @State private var editingAddresses = false
    @State private var newType = ""

    /// Groups mirror the shipped default list, so the grid always shows what a
    /// fresh install takes and what it deliberately leaves alone.
    private static let catalog: [(title: String, types: [String])] = [
        ("压缩包", ["ZIP", "RAR", "7Z", "TAR", "GZ", "BZ2", "XZ", "TGZ", "TBZ2", "LZ", "LZMA"]),
        ("文档与电子书", ["PDF", "DOC", "DOCX", "XLS", "XLSX", "PPT", "PPTX",
                     "ODT", "ODS", "ODP", "RTF", "EPUB", "MOBI", "AZW", "AZW3", "DJVU"]),
        ("安装包与镜像", ["EXE", "MSI", "DMG", "PKG", "DEB", "RPM", "APK", "IPA",
                     "APPIMAGE", "ISO", "IMG", "VMDK", "VDI", "VHD"]),
        ("音视频", ["MP3", "M4A", "AAC", "FLAC", "OGG", "WAV", "WMA", "OPUS", "AIFF", "APE",
                 "MP4", "M4V", "MKV", "WEBM", "AVI", "MOV", "FLV", "WMV",
                 "MPG", "MPEG", "3GP", "3G2", "TS", "M2TS", "VOB", "OGV"]),
        ("其他", ["TORRENT", "GGUF", "SAFETENSORS", "ONNX", "GLB", "STL", "OBJ", "FBX"]),
    ]

    /// Canonical order used whenever the stored string is rewritten, so the list
    /// does not reshuffle every time a type is toggled.
    private static var canonical: [String] { catalog.flatMap(\.types) }

    private var enabled: Set<String> {
        Set(types.uppercased().split(whereSeparator: \.isWhitespace).map(String.init))
    }

    /// Types the user added that the shipped catalog does not know about.
    private var extras: [String] {
        enabled.subtracting(Set(Self.canonical)).sorted()
    }

    var body: some View {
        Form {
            Section(MDMI18n.t("自动接管的文件类型")) {
                HStack {
                    Label("\(enabled.count) 种类型已接管", systemImage: "checkmark.seal")
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button(MDMI18n.t("全部接管")) { write(Set(Self.canonical)) }
                        .font(.caption)
                    Button(MDMI18n.t("恢复默认")) {
                        types = BrowserCaptureRules.defaultTypes
                        BrowserCaptureRules.types = types
                    }
                    .font(.caption)
                }

                ForEach(Self.catalog, id: \.title) { group in
                    VStack(alignment: .leading, spacing: 6) {
                        Text(group.title)
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(.secondary)
                        ChipFlow(spacing: 6) {
                            ForEach(group.types, id: \.self) { type in
                                typeChip(type)
                            }
                        }
                    }
                    .padding(.top, 2)
                }

                if !extras.isEmpty {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(MDMI18n.t("自定义")).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                        ChipFlow(spacing: 6) {
                            ForEach(extras, id: \.self) { type in typeChip(type) }
                        }
                    }
                    .padding(.top, 2)
                }

                TextField("添加类型，例如 ISO", text: $newType)
                    .textFieldStyle(.roundedBorder)
                    .onSubmit { addType() }
                HStack(spacing: 10) {
                    Button(MDMI18n.t("添加")) { addType() }
                        .disabled(normalizedNewType.isEmpty)
                    Text(MDMI18n.t("点标签切换是否接管")).font(.caption).foregroundStyle(.secondary)
                    Spacer()
                }
            }

            Section("这些网站不自动接管") {
                TextField("要排除的站点", text: $excludedSites,
                          prompt: Text("example.com *.example.com"))
                    .textFieldStyle(.roundedBorder)
                    .onChange(of: excludedSites) { _, new in
                        BrowserCaptureRules.excludedSites = new
                    }
                HStack {
                    Button(MDMI18n.t("清空")) {
                        excludedSites = ""
                        BrowserCaptureRules.excludedSites = ""
                    }
                    Spacer()
                    Text(MDMI18n.t("用空格分开，子网站同样生效")).font(.caption).foregroundStyle(.secondary)
                }
            }

            Section("这些具体链接不自动接管") {
                HStack {
                    Text(addresses.isEmpty ? "尚未添加地址" : "已添加 \(addresses.count) 条地址")
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button(MDMI18n.t("编辑列表…")) { editingAddresses = true }
                }
            }

            Section("最小文件大小") {
                LabeledContent(MDMI18n.t("小于")) {
                    HStack(spacing: 6) {
                        TextField("", value: $minKb, format: .number)
                            .labelsHidden()
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 72)
                            .onChange(of: minKb) { _, new in BrowserCaptureRules.minKb = max(0, new) }
                        Text("KB").foregroundStyle(.secondary)
                    }
                }
                Text(MDMI18n.t("收据、图标这类小文件不弹下载面板。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .sheet(isPresented: $editingAddresses) {
            MDMAddressListSheet(addresses: $addresses)
        }
    }

    // MARK: - chips

    private func typeChip(_ type: String) -> some View {
        let on = enabled.contains(type.uppercased())
        return Button {
            var next = enabled
            if on { next.remove(type.uppercased()) } else { next.insert(type.uppercased()) }
            write(next)
        } label: {
            HStack(spacing: 3) {
                if on {
                    Image(systemName: "checkmark").font(.system(size: 9, weight: .bold))
                }
                Text(type).font(.caption.monospaced())
            }
            .padding(.horizontal, 7)
            .padding(.vertical, 3)
            .lineLimit(1)
            .fixedSize()
            .background(
                RoundedRectangle(cornerRadius: 6)
                    .fill(on ? Color.accentColor.opacity(0.18) : Color.primary.opacity(0.06))
            )
            .overlay(
                RoundedRectangle(cornerRadius: 6)
                    .strokeBorder(on ? Color.accentColor.opacity(0.55) : Color.primary.opacity(0.12))
            )
            .foregroundStyle(on ? Color.accentColor : Color.secondary)
        }
        .buttonStyle(.plain)
        .help(on ? "\(type)：已接管，点击取消" : "\(type)：未接管，点击加入")
    }

    // MARK: - editing

    private var normalizedNewType: String {
        newType.trimmingCharacters(in: .whitespaces)
            .trimmingCharacters(in: CharacterSet(charactersIn: ".。"))
            .uppercased()
    }

    private func addType() {
        let type = normalizedNewType
        guard !type.isEmpty, !type.contains(" ") else { return }
        var next = enabled
        next.insert(type)
        write(next)
        newType = ""
    }

    /// Rewrites the stored space-separated string in canonical order so toggling
    /// one chip does not shuffle the rest.
    private func write(_ set: Set<String>) {
        let known = Self.canonical.filter(set.contains)
        let extra = set.subtracting(known).sorted()
        types = (known + extra).joined(separator: " ")
        BrowserCaptureRules.types = types
    }
}

/// One address per line, like MDM's "Edit list ..." dialog.
struct MDMAddressListSheet: View {
    @Environment(\.dismiss) private var dismiss
    @Binding var addresses: [String]
    @State private var text: String

    init(addresses: Binding<[String]>) {
        _addresses = addresses
        _text = State(initialValue: addresses.wrappedValue.joined(separator: "\n"))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(MDMI18n.t("不自动接管的链接")).font(.headline)
            Text(MDMI18n.t("每行填一个完整链接，大小写不影响。")).font(.caption).foregroundStyle(.secondary)
            TextEditor(text: $text)
                .font(.caption.monospaced())
                .frame(height: 180)
                .overlay { RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary).allowsHitTesting(false) }
            HStack {
                Button(MDMI18n.t("清空")) {
                    text = ""
                    addresses = []
                    BrowserCaptureRules.excludedAddresses = []
                }
                Spacer()
                Button(MDMI18n.t("取消")) { dismiss() }
                Button(MDMI18n.t("保存")) {
                    addresses = text.split(whereSeparator: \.isNewline)
                        .map { $0.trimmingCharacters(in: .whitespaces) }
                        .filter { !$0.isEmpty }
                    BrowserCaptureRules.excludedAddresses = addresses
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .frame(width: 520)
    }
}

/// Wraps its children onto as many lines as needed, sizing each one to its own
/// content. A `LazyVGrid` gives every chip the same width, which splits long
/// extensions ("APPIMAGE", "SAFETENSORS") across two lines inside the chip.
struct ChipFlow: Layout {
    var spacing: CGFloat = 6

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let maxWidth = proposal.width ?? .infinity
        var x: CGFloat = 0, y: CGFloat = 0, lineHeight: CGFloat = 0
        for view in subviews {
            let size = view.sizeThatFits(.unspecified)
            if x > 0, x + size.width > maxWidth {
                x = 0
                y += lineHeight + spacing
                lineHeight = 0
            }
            x += size.width + spacing
            lineHeight = max(lineHeight, size.height)
        }
        return CGSize(width: maxWidth.isFinite ? maxWidth : x, height: y + lineHeight)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize,
                       subviews: Subviews, cache: inout ()) {
        var x = bounds.minX, y = bounds.minY, lineHeight: CGFloat = 0
        for view in subviews {
            let size = view.sizeThatFits(.unspecified)
            if x > bounds.minX, x + size.width > bounds.maxX {
                x = bounds.minX
                y += lineHeight + spacing
                lineHeight = 0
            }
            view.place(at: CGPoint(x: x, y: y), proposal: ProposedViewSize(size))
            x += size.width + spacing
            lineHeight = max(lineHeight, size.height)
        }
    }
}
