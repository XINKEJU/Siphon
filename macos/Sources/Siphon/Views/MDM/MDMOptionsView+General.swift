import SwiftUI
import AppKit
import UniformTypeIdentifiers

/// MDM's Save to page: pick a category, edit its file types / folder, choose
/// whether every download shares one folder, and set file attributes.
struct MDMSaveToPage: View {
    @Environment(DownloadStore.self) private var store
    @State private var selectedKey = MDMCategory.general.rawValue
    @State private var editor: CategoryDraft?
    @State private var oneFolder = UserDefaults.standard.bool(forKey: "Siphon.oneDownloadFolder")
    @State private var restoreAsk = false

    private var categories: [UserCategory] { CategoryStore.shared.categories }
    private var selected: UserCategory? { CategoryStore.shared.category(forKey: selectedKey) }
    private var isGeneral: Bool { selectedKey == MDMCategory.general.rawValue }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            MDMPageIntro("按文件类型把下载自动放进不同文件夹。改动只影响新下载，已下载的文件不会移动。")

            MDMSection("保存位置") {
                HStack(spacing: 8) {
                    Picker("分类", selection: $selectedKey) {
                        ForEach(categories) { cat in
                            Text(cat.name).tag(cat.key)
                        }
                    }
                    .frame(maxWidth: 240)
                    Button(MDMI18n.t("新建…")) {
                        editor = CategoryDraft(
                            category: UserCategory(key: UUID().uuidString, name: "",
                                                   symbolName: "folder", folderName: "",
                                                   extensions: [], autoStart: true,
                                                   isBuiltin: false),
                            isNew: true)
                    }
                    Button(MDMI18n.t("编辑…")) {
                        if let selected { editor = CategoryDraft(category: selected, isNew: false) }
                    }
                    .disabled(selected == nil)
                    Spacer()
                }

                if let cat = selected {
                    VStack(alignment: .leading, spacing: 4) {
                        Text("自动放入「\(cat.name)」分类的文件类型")
                            .font(.caption).foregroundStyle(.secondary)
                        Text(cat.extensions.isEmpty ? "（无，按扩展名不归类）"
                                                   : cat.extensions.joined(separator: "  "))
                            .font(.caption.monospaced())
                            .textSelection(.enabled)
                    }
                    Divider()
                    Text(isGeneral ? "「通用」分类的下载目录（根目录）"
                                   : "「\(cat.name)」分类的默认目录（相对根目录）")
                        .font(.caption).foregroundStyle(.secondary)
                    if isGeneral {
                        HStack {
                            Text(store.downloadDirectory.path)
                                .lineLimit(1).truncationMode(.middle)
                                .foregroundStyle(.secondary)
                            Spacer()
                            Button(MDMI18n.t("浏览…")) { chooseRoot() }
                        }
                    } else {
                        TextField("子目录（留空则存到根目录）", text: folderBinding(cat))
                            .textFieldStyle(.roundedBorder)
                    }
                }

                Divider()
                Toggle(MDMI18n.t("把每个下载都保存到「通用」分类的文件夹"), isOn: $oneFolder)
                    .onChange(of: oneFolder) { _, new in
                        UserDefaults.standard.set(new, forKey: "Siphon.oneDownloadFolder")
                    }
                Text(MDMI18n.t("开启后所有分类的下载都落在根目录；分类仍用于列表归类，已有任务保持原位。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("下载文件的安全标记") {
                Toggle(MDMI18n.t("按服务器提供的日期设置文件创建时间"), isOn: Binding(
                    get: { DownloadDefaults.setServerCreationDate },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.setServerDateKey) }))
                Toggle(MDMI18n.t("打开下载的文件时提示安全警告"), isOn: Binding(
                    get: {
                        UserDefaults.standard.object(forKey: "Siphon.quarantineDownloads") as? Bool ?? true
                    },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.quarantineDownloads") }))
                Text(MDMI18n.t("开启后首次打开被下载的文件时，系统会像对待 Safari / Chrome 下载一样提示安全警告。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }

            MDMSection("下载过程") {
                Text(MDMI18n.t("下载中的文件直接写入目标文件夹，完成后自动改名，不需要额外整理。"))
                    .font(.caption).foregroundStyle(.secondary)
                AdvancedDetails("高级：临时文件与磁盘空间检查") {
                    Text(MDMI18n.t("不单独使用临时目录：每个连接直接写入与成品同目录的 .part 文件，完成后原子重命名为最终文件，因此无需拼接步骤。开始前引擎会检查剩余空间，空间不足时以明确错误停止，不会把磁盘写满。"))
                        .font(.caption).foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }

            HStack {
                Button(MDMI18n.t("恢复内置分类")) { restoreAsk = true }
                Spacer()
            }
            .font(.caption)
        }
        .sheet(item: $editor) { draft in
            CategoryEditorSheet(draft: draft) { key in
                selectedKey = key
            }
        }
        .confirmationDialog("恢复内置分类？", isPresented: $restoreAsk) {
            Button(MDMI18n.t("恢复"), role: .destructive) {
                CategoryStore.shared.restoreBuiltins()
                selectedKey = MDMCategory.general.rawValue
            }
            Button(MDMI18n.t("取消"), role: .cancel) {}
        } message: {
            Text(MDMI18n.t("内置分类的名称、文件类型与目录回到出厂状态；自定义分类保持不变，已下载的文件不会被移动。"))
        }
    }

    private func folderBinding(_ category: UserCategory) -> Binding<String> {
        Binding(
            get: { CategoryStore.shared.category(forKey: category.key)?.folderName ?? "" },
            set: { new in
                guard var current = CategoryStore.shared.category(forKey: category.key),
                      current.folderName != new else { return }
                current.folderName = new
                CategoryStore.shared.update(current)
            })
    }

    private func chooseRoot() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = false
        if panel.runModal() == .OK, let url = panel.url {
            store.downloadDirectory = url
        }
    }
}


struct CategoryDraft: Identifiable {
    var category: UserCategory
    let isNew: Bool
    var id: String { category.key }
}


/// New / Edit category dialog (MDM's CategoryDialog): name, symbol, subfolder,
/// extensions and whether new downloads in it start immediately.
struct CategoryEditorSheet: View {
    @Environment(DownloadStore.self) private var store
    @Environment(\.dismiss) private var dismiss
    let draft: CategoryDraft
    let onSave: (String) -> Void

    @State private var name: String
    @State private var symbol: String
    @State private var folder: String
    @State private var extensions: String
    @State private var autoStart: Bool

    private let symbols = ["folder", "doc", "archivebox", "music.note", "film",
                           "app.dashed", "arrow.down.circle", "star", "book",
                           "photo", "paintpalette", "tag"]

    init(draft: CategoryDraft, onSave: @escaping (String) -> Void) {
        self.draft = draft
        self.onSave = onSave
        _name = State(initialValue: draft.category.name)
        _symbol = State(initialValue: draft.category.symbolName)
        _folder = State(initialValue: draft.category.folderName)
        _extensions = State(initialValue: draft.category.extensions.joined(separator: ", "))
        _autoStart = State(initialValue: draft.category.autoStart)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(draft.isNew ? "新建分类" : "编辑分类").font(.headline)
            HStack {
                TextField("分类名", text: $name).textFieldStyle(.roundedBorder)
                Picker("", selection: $symbol) {
                    ForEach(symbols, id: \.self) { Image(systemName: $0).tag($0) }
                }
                .pickerStyle(.menu)
                .frame(width: 44)
            }
            TextField("子目录名（留空则存到根目录）", text: $folder)
                .textFieldStyle(.roundedBorder)
                .disabled(draft.category.key == MDMCategory.general.rawValue)
            if draft.category.key == MDMCategory.general.rawValue {
                Text(MDMI18n.t("「通用」分类始终使用下载根目录，子目录固定为空。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            TextField("扩展名，逗号分隔（如 zip, rar）", text: $extensions)
                .textFieldStyle(.roundedBorder)
                .font(.caption.monospaced())
            Toggle(MDMI18n.t("此类新下载自动开始"), isOn: $autoStart)
            Text(MDMI18n.t("文件类型在保存后立即用于归类新任务；已下载的文件不会被移动。"))
                .font(.caption).foregroundStyle(.tertiary)
            HStack {
                if !draft.isNew, !draft.category.isBuiltin {
                    Button(MDMI18n.t("删除"), role: .destructive) {
                        CategoryStore.shared.remove(key: draft.category.key, store: store)
                        onSave(MDMCategory.general.rawValue)
                        dismiss()
                    }
                }
                Spacer()
                Button(MDMI18n.t("取消")) { dismiss() }
                Button(MDMI18n.t("保存")) { save() }
                    .keyboardShortcut(.defaultAction)
                    .disabled(name.trimmingCharacters(in: .whitespaces).isEmpty)
            }
        }
        .padding(18)
        .frame(width: 520)
    }

    private func save() {
        let parsed = extensions
            .split(whereSeparator: { $0 == "," || $0 == " " || $0.isNewline })
            .map(String.init)
        let trimmedName = name.trimmingCharacters(in: .whitespaces)
        if draft.isNew {
            let cat = CategoryStore.shared.add(name: trimmedName, symbolName: symbol,
                                               folderName: folder, extensions: parsed,
                                               autoStart: autoStart)
            onSave(cat.key)
        } else {
            var updated = draft.category
            updated.name = trimmedName
            updated.symbolName = symbol
            updated.folderName = draft.category.key == MDMCategory.general.rawValue ? "" : folder
            updated.extensions = parsed
            updated.autoStart = autoStart
            CategoryStore.shared.update(updated)
            onSave(updated.key)
        }
        dismiss()
    }
}
