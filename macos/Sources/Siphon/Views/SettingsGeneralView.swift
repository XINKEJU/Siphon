import SwiftUI
import AppKit

/// 通用 page（下载位置 / 后台与菜单栏 / 启动 / 文件处理 / 系统集成 / 统计 /
/// 自动化）。并发数量归「队列」页，下载弹窗归「下载」页，安全标记归
/// 「保存与分类」页——同一项设置只在一个页面出现，避免两页各写一遍。
struct GeneralSettingsPage: View {
    @Environment(DownloadStore.self) private var store
    @State private var launchAtLogin = LaunchAtLogin.isEnabled
    @State private var launchError: String?
    @State private var stats = TransferStats.shared
    /// The hot key lives in a manager, not in `UserDefaults`; mirror it so the
    /// switch repaints when the manager rejects (or fixes) the value.
    @State private var hotKeyEnabled = GlobalHotKeyManager.isEnabled

    // Every preference below is `@AppStorage`, not a `Binding` over
    // `UserDefaults`: only `@AppStorage` is observable, and a switch whose
    // binding cannot notify keeps its old picture after you flip it.
    @AppStorage(PreferenceKey.backgroundRun) private var backgroundRun = false
    @AppStorage(PreferenceKey.menuBarOnly) private var menuBarOnly = false
    @AppStorage(DownloadDefaults.trayPanelKey) private var trayShowsPanel = true
    @AppStorage(DownloadDefaults.confirmDeleteKey) private var confirmBeforeDeleting = true
    @AppStorage(ConflictPolicy.defaultsKey) private var conflictPolicy: ConflictPolicy = .rename
    @AppStorage(DuplicatePolicy.defaultsKey) private var duplicatePolicy: DuplicatePolicy = .ask
    @AppStorage(PresenceDefaults.dockProgressKey) private var dockProgress = true
    @AppStorage(PresenceDefaults.menuBarStyleKey) private var menuBarStyle: MenuBarStyle = .speed
    @AppStorage(PresenceDefaults.recordWhereFromsKey) private var recordWhereFroms = true
    @AppStorage(PresenceDefaults.pauseWhenOfflineKey) private var pauseWhenOffline = true
    @AppStorage(PresenceDefaults.pauseWhenMeteredKey) private var pauseWhenMetered = false
    @AppStorage(PreferenceKey.autoResumeInterrupted) private var autoResumeInterrupted = false
    @AppStorage(PreferenceKey.autoCategorize) private var autoCategorize = false
    @AppStorage(PreferenceKey.multiNic) private var multiNic = true

    var body: some View {
        Form {
            Section(MDMI18n.t("下载位置")) {
                HStack {
                    Text(store.downloadDirectory.path)
                        .lineLimit(1).truncationMode(.middle)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button(MDMI18n.t("更改…")) {
                        let p = NSOpenPanel()
                        p.canChooseDirectories = true; p.canChooseFiles = false
                        if p.runModal() == .OK, let u = p.url { store.downloadDirectory = u }
                    }
                }
            }
            Section(MDMI18n.t("后台运行")) {
                Toggle(MDMI18n.t("关闭窗口后继续运行"), isOn: $backgroundRun)
                Text(MDMI18n.t("开启后关闭主窗口不会退出下载，可从菜单栏图标重新打开。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("仅显示菜单栏（隐藏 Dock 图标）"), isOn: $menuBarOnly)
                Text(MDMI18n.t("菜单栏图标始终可用：显示主窗口、全部暂停/恢复、打开下载目录、设置与退出。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("点击菜单栏图标显示下载面板"), isOn: $trayShowsPanel)
                Text(MDMI18n.t("关闭后，点击图标改为显示 / 隐藏主窗口。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle("全局热键 \(GlobalHotKeyManager.displayText) 显示/隐藏窗口", isOn: Binding(
                    get: { hotKeyEnabled },
                    set: { on in
                        GlobalHotKeyManager.shared.setEnabled(on)
                        hotKeyEnabled = GlobalHotKeyManager.isEnabled
                    }))
                Text(MDMI18n.t("在其他应用前台时也能用；再次按下收起主窗口。"))
                    .font(.caption).foregroundStyle(.secondary)

                AdvancedDetails("高级：诊断日志") {
                    HStack {
                        Text("诊断日志：\(DiagnosticLog.shared.fileURL.path)")
                            .lineLimit(1).truncationMode(.middle)
                            .foregroundStyle(.tertiary)
                        Spacer()
                        Button(MDMI18n.t("打开")) { DiagnosticLog.shared.revealInFinder() }
                    }
                    .font(.caption)
                }

                Toggle(MDMI18n.t("开机自动启动"), isOn: Binding(
                    get: { launchAtLogin },
                    set: { on in
                        do {
                            try LaunchAtLogin.setEnabled(on)
                            launchAtLogin = LaunchAtLogin.isEnabled
                            launchError = nil
                        } catch {
                            launchAtLogin = LaunchAtLogin.isEnabled
                            launchError = error.localizedDescription
                        }
                    }))
                Text(LaunchAtLogin.statusText)
                    .font(.caption).foregroundStyle(.secondary)
                if let launchError {
                    Text(launchError).font(.caption).foregroundStyle(.red)
                }
            }
            Section(MDMI18n.t("文件处理")) {
                Picker("同名文件", selection: $conflictPolicy) {
                    ForEach(ConflictPolicy.allCases) { Text($0.label).tag($0) }
                }
                Text(MDMI18n.t("自动重命名：保留两份文件；跳过：不新建任务；覆盖：先删除同名文件再下载。"))
                    .font(.caption).foregroundStyle(.secondary)

                Picker("同一链接", selection: $duplicatePolicy) {
                    ForEach(DuplicatePolicy.allCases) { Text($0.label).tag($0) }
                }
                Text(MDMI18n.t("该链接已有下载完成的任务时：跳过会选中原任务，重新下载会按冲突策略生成新文件。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("删除下载前确认"), isOn: $confirmBeforeDeleting)
                Text(MDMI18n.t("关闭后「删除任务及文件」直接移到废纸篓，不再弹出确认框。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("系统集成")) {
                Toggle(MDMI18n.t("Dock 图标显示下载进度"), isOn: $dockProgress)
                Text(MDMI18n.t("在 Dock 图标底部画真实进度条；关闭后改为在图标角上显示百分比。"))
                    .font(.caption).foregroundStyle(.secondary)

                Picker("菜单栏显示", selection: $menuBarStyle) {
                    ForEach(MenuBarStyle.allCases) { Text($0.label).tag($0) }
                }
                Text(MDMI18n.t("有任务时图标变为实心；点按可查看实时速度、全部暂停/恢复与新建下载。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("在文件「简介」中记录下载来源"), isOn: $recordWhereFroms)
                Text(MDMI18n.t("在访达「简介 › 更多信息 › 来自何处」里可以看到原始下载地址。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("断网时自动暂停"), isOn: $pauseWhenOffline)
                Toggle(MDMI18n.t("计费网络时暂停（手机热点等）"), isOn: $pauseWhenMetered)
                Text(MDMI18n.t("网络恢复后只继续「被网络暂停」的任务；你手动暂停的任务不会被自动开始。"))
                    .font(.caption).foregroundStyle(.secondary)

                Text(MDMI18n.t("空格快速查看选中的文件；任意 App 选中链接后，可从「服务」菜单选「用 Siphon 下载」。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("传输统计")) {
                LabeledContent("今日", value: "\(Formatting.bytes(stats.todayBytes)) · \(stats.todayCompleted) 个完成")
                LabeledContent("近 7 天", value: Formatting.bytes(stats.last7DaysBytes))
                LabeledContent("累计", value: "\(Formatting.bytes(stats.totalBytes)) · \(stats.totalCompleted) 个完成")
                Text(MDMI18n.t("按天累计并持久化在本地，保留最近 90 天。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section(MDMI18n.t("自动化")) {
                Toggle(MDMI18n.t("启动时自动恢复未完成任务"), isOn: $autoResumeInterrupted)
                Text(MDMI18n.t("默认关闭：应用启动时不会自己开始下载。开启后，退出时没下完的任务会从已下载的进度继续。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("按类型自动归类子文件夹"), isOn: $autoCategorize)
                Text(MDMI18n.t("开启后新任务按视频 / 音频 / 文档 / 压缩包 / 镜像等自动放入子目录。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("多网卡聚合下载"), isOn: $multiNic)
                Text(MDMI18n.t("电脑同时连了有线和 Wi-Fi 时，大文件会尝试用两个网络一起下载；不成功会自动退回普通方式。"))
                    .font(.caption).foregroundStyle(.secondary)

                Toggle(MDMI18n.t("定时下载时段"), isOn: Binding(
                    get: { store.scheduleWindow.enabled },
                    set: { store.scheduleWindow.enabled = $0 }))
                if store.scheduleWindow.enabled {
                    HStack(spacing: 6) {
                        TextField("开始 HH:mm", text: Binding(
                            get: { store.scheduleWindow.start },
                            set: { store.scheduleWindow.start = $0 }))
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 96)
                        Text(MDMI18n.t("至")).foregroundStyle(.secondary)
                        TextField("结束 HH:mm", text: Binding(
                            get: { store.scheduleWindow.end },
                            set: { store.scheduleWindow.end = $0 }))
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 96)
                        Spacer(minLength: 0)
                    }
                    SettingsWeekdayChips(days: Binding(
                        get: { store.scheduleWindow.daysOfWeek },
                        set: { store.scheduleWindow.daysOfWeek = $0 }))
                    Text(MDMI18n.t("只在这些星期生效（不勾选 = 每天）。时段外自动暂停（支持跨零点，如 22:00–07:00），时段内自动恢复。每 15 秒检查一次。"))
                        .font(.caption).foregroundStyle(.secondary)
                }

                Picker("全部完成后", selection: Binding(
                    get: { store.completionAction },
                    set: { store.completionAction = $0 })) {
                    ForEach(CompletionAction.allCases) { action in
                        Text(action.rawValue).tag(action)
                    }
                }
                Text(MDMI18n.t("所有下载结束后执行一次；选「无」则不执行任何操作。"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            Section {
                Button(MDMI18n.t("从列表清除已完成任务")) { store.removeCompleted() }
            }
        }
        .formStyle(.grouped)
        // Side effects that used to sit inside the binding's `set` now follow
        // the stored value, so they also fire when it changes from elsewhere.
        .onChange(of: menuBarOnly) { _, on in
            if on { backgroundRun = true }
            NSApp.setActivationPolicy(on ? .accessory : .regular)
        }
        .onChange(of: dockProgress) { _, _ in
            SystemPresence.shared.refresh(tasks: store.tasks)
        }
        .onChange(of: menuBarStyle) { _, _ in
            SystemPresence.shared.refresh(tasks: store.tasks)
        }
    }
}
