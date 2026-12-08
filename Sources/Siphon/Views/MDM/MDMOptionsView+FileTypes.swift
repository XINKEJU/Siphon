import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// MDM's File types page: the file types that start a download automatically,
/// the sites/addresses that must not, and the minimum size worth taking.
/// Every control writes to `BrowserCaptureRules`, the same answer the browser
/// extension reads, so edits apply without restarting the browser.
struct MDMFileTypesPage: View {
    @State private var types = BrowserCaptureRules.types
    @State private var excludedSites = BrowserCaptureRules.excludedSites
    @State private var addresses = BrowserCaptureRules.excludedAddresses
    @State private var minKb = BrowserCaptureRules.minKb
    @State private var editingAddresses = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("这里决定哪些文件会自动交给 Siphon 下载。改完重新打开浏览器即可生效。")

            MDMSection("自动开始下载以下文件类型") {
                TextEditor(text: $types)
                    .font(.caption.monospaced())
                    .frame(height: 82)
                    .overlay { RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary).allowsHitTesting(false) }
                    .onChange(of: types) { _, new in BrowserCaptureRules.types = new }
                HStack {
                    Button("恢复默认") {
                        types = BrowserCaptureRules.defaultTypes
                        BrowserCaptureRules.types = types
                    }
                    Spacer()
                    Text("用空格分开，例如 ZIP MP4 DMG").font(.caption).foregroundStyle(.tertiary)
                }
            }

            MDMSection("这些网站不自动接管") {
                TextField("example.com *.example.com", text: $excludedSites)
                    .textFieldStyle(.roundedBorder)
                    .onChange(of: excludedSites) { _, new in
                        BrowserCaptureRules.excludedSites = new
                    }
                HStack {
                    Button("清空") {
                        excludedSites = ""
                        BrowserCaptureRules.excludedSites = ""
                    }
                    Spacer()
                    Text("用空格分开，子网站同样生效").font(.caption).foregroundStyle(.tertiary)
                }
            }

            MDMSection("这些具体链接不自动接管") {
                HStack {
                    Text(addresses.isEmpty ? "尚未添加地址" : "已添加 \(addresses.count) 条地址")
                        .font(.caption).foregroundStyle(.secondary)
                    Spacer()
                    Button("编辑列表…") { editingAddresses = true }
                }
            }

            MDMSection("最小文件大小") {
                HStack {
                    Text("小于")
                    TextField("0", value: $minKb, format: .number)
                        .textFieldStyle(.roundedBorder).frame(width: 86)
                        .onChange(of: minKb) { _, new in BrowserCaptureRules.minKb = max(0, new) }
                    Text("KB 的文件留给浏览器（0 = 全部接管）")
                    Spacer()
                }
                Text("收据、图标这类小文件不弹下载面板。")
                    .font(.caption).foregroundStyle(.tertiary)
            }
        }
        .sheet(isPresented: $editingAddresses) {
            MDMAddressListSheet(addresses: $addresses)
        }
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
            Text("不自动接管的链接").font(.headline)
            Text("每行填一个完整链接，大小写不影响。").font(.caption).foregroundStyle(.secondary)
            TextEditor(text: $text)
                .font(.caption.monospaced())
                .frame(height: 180)
                .overlay { RoundedRectangle(cornerRadius: 5).strokeBorder(.quaternary).allowsHitTesting(false) }
            HStack {
                Button("清空") {
                    text = ""
                    addresses = []
                    BrowserCaptureRules.excludedAddresses = []
                }
                Spacer()
                Button("取消") { dismiss() }
                Button("保存") {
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
