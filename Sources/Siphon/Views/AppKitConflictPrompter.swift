import AppKit

/// `ConflictPrompting` 的 AppKit 实现：三态冲突对话框与重复下载确认。
///
/// 放在视图层：Store 只认识协议，想换成 sheet、或者在自动化场景里换成静默实现，
/// 都不需要改 Store 与 DestinationResolver。
final class AppKitConflictPrompter: ConflictPrompting {
    func askFileConflict(fileName: String) -> (policy: ConflictPolicy, remember: Bool) {
        let alert = NSAlert()
        alert.messageText = "文件已存在"
        alert.informativeText = "“\(fileName)”已存在于目标文件夹，请选择处理方式。"
        alert.addButton(withTitle: "覆盖")
        alert.addButton(withTitle: "重命名")
        alert.addButton(withTitle: "跳过")
        let remember = NSButton(checkboxWithTitle: "记住选择，应用到全部",
                                target: nil, action: nil)
        alert.accessoryView = remember

        let policy: ConflictPolicy
        switch alert.runModal() {
        case .alertFirstButtonReturn: policy = .overwrite
        case .alertSecondButtonReturn: policy = .rename
        default: policy = .skip
        }
        return (policy, remember.state == .on)
    }

    func askRedownload(name: String) -> (proceed: Bool, remember: Bool) {
        let alert = NSAlert()
        alert.messageText = "该链接已下载完成"
        alert.informativeText = "「\(name)」已在任务列表中完成。是否重新下载？"
        alert.addButton(withTitle: "重新下载")
        alert.addButton(withTitle: "跳过")
        let remember = NSButton(checkboxWithTitle: "记住选择", target: nil, action: nil)
        alert.accessoryView = remember

        return (alert.runModal() == .alertFirstButtonReturn, remember.state == .on)
    }
}
