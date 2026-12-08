import SwiftUI
import AppKit

/// 通用 page（下载位置 / 后台与菜单栏 / 启动 / 文件处理 / 并发 / 弹窗 /
/// 系统集成 / 统计 / 自动化）。这是「设置」与旧「选项」两个通用页的并集：
/// 旧选项页独有的托盘面板与删除确认已并入，避免同一项在两处各写一遍。
struct GeneralSettingsPage: View {
    @Environment(DownloadStore.self) private var store
    @State private var launchAtLogin = LaunchAtLogin.isEnabled
    @State private var launchError: String?
    @State private var stats = TransferStats.shared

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
                Toggle(MDMI18n.t("关闭窗口后继续运行"), isOn: Binding(
                    get: { UserDefaults.standard.bool(forKey: "Siphon.backgroundRun") },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.backgroundRun") }))
                Text(MDMI18n.t("开启后关闭主窗口不会退出下载，可从菜单栏图标重新打开。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("仅显示菜单栏（隐藏 Dock 图标）"), isOn: Binding(
                    get: { UserDefaults.standard.bool(forKey: "Siphon.menuBarOnly") },
                    set: { on in
                        UserDefaults.standard.set(on, forKey: "Siphon.menuBarOnly")
                        if on {
                            UserDefaults.standard.set(true, forKey: "Siphon.backgroundRun")
                        }
                        NSApp.setActivationPolicy(on ? .accessory : .regular)
                    }))
                Text(MDMI18n.t("菜单栏图标始终可用：显示主窗口、全部暂停/恢复、打开下载目录、设置与退出。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("点击菜单栏图标显示下载面板"), isOn: Binding(
                    get: { DownloadDefaults.trayShowsDownloadsPanel },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.trayPanelKey) }))
                Text(MDMI18n.t("关闭后，点击图标改为显示 / 隐藏主窗口。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle("全局热键 \(GlobalHotKeyManager.displayText) 显示/隐藏窗口", isOn: Binding(
                    get: { GlobalHotKeyManager.isEnabled },
                    set: { GlobalHotKeyManager.shared.setEnabled($0) }))
                Text(MDMI18n.t("在其他应用前台时也能用；再次按下收起主窗口。"))
                    .font(.caption).foregroundStyle(.tertiary)

                AdvancedDetails("高级：诊断日志") {
                    HStack {
                        Text("诊断日志：\(DiagnosticLog.shared.fileURL.path)")
                            .lineLimit(1).truncationMode(.middle)
                            .foregroundStyle(.tertiary)
                        Spacer()
                        Button(MDMI18n.t("打开")) { DiagnosticLog.shared.revealInFinder() }
                            .controlSize(.small)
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
                    .font(.caption).foregroundStyle(.tertiary)
                if let launchError {
                    Text(launchError).font(.caption).foregroundStyle(.red)
                }
            }
            Section(MDMI18n.t("文件处理")) {
                Picker("同名文件", selection: Binding(
                    get: { ConflictPolicy.current },
                    set: { UserDefaults.standard.set($0.rawValue, forKey: ConflictPolicy.defaultsKey) })) {
                    ForEach(ConflictPolicy.allCases) { Text($0.label).tag($0) }
                }
                Text(MDMI18n.t("自动重命名：保留两份文件；跳过：不新建任务；覆盖：先删除同名文件再下载。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Picker("同一链接", selection: Binding(
                    get: { DuplicatePolicy.current },
                    set: { UserDefaults.standard.set($0.rawValue, forKey: DuplicatePolicy.defaultsKey) })) {
                    ForEach(DuplicatePolicy.allCases) { Text($0.label).tag($0) }
                }
                Text(MDMI18n.t("该链接已有下载完成的任务时：跳过会选中原任务，重新下载会按冲突策略生成新文件。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("删除下载前确认"), isOn: Binding(
                    get: { DownloadDefaults.confirmBeforeDeleting },
                    set: { UserDefaults.standard.set($0, forKey: DownloadDefaults.confirmDeleteKey) }))
                Text(MDMI18n.t("关闭后「删除任务及文件」直接移到废纸篓，不再弹出确认框。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            Section(MDMI18n.t("同时下载数量")) {
                Stepper(value: Binding(
                    get: { store.queues.globalConcurrent },
                    set: {
                        store.queues.setGlobalConcurrent($0)
                        store.refreshQueueLimits()
                    }), in: 1...20) {
                    Text("最多同时下载：\(store.queues.globalConcurrent) 个")
                }
                Text(MDMI18n.t("每个队列还能单独设置数量和时段（见「队列」页）。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            Section(MDMI18n.t("下载弹窗")) {
                Toggle(MDMI18n.t("新任务出现时弹出"), isOn: Binding(
                    get: { DownloadPopupController.showsOnNewDownload },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.onDownload) }))
                Text(MDMI18n.t("有新下载时，右下角会浮出小面板显示速度和进度，不会打断你正在用的软件。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("弹出时切到 Siphon 前台"), isOn: Binding(
                    get: { DownloadPopupController.activatesOnShow },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.activate) }))
                Text(MDMI18n.t("关闭时弹窗只浮在当前应用之上，不抢键盘焦点，也不会把主窗口一起带到前面。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("全部完成后自动收起"), isOn: Binding(
                    get: { DownloadPopupController.autoHidesWhenIdle },
                    set: { UserDefaults.standard.set($0, forKey: DownloadPopupController.PrefKey.autoHide) }))
                Text(MDMI18n.t("所有任务进入完成 / 失败状态后停留约 4 秒再收起，留出查看结果的时间。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Button(MDMI18n.t("预览弹窗")) { DownloadPopupController.shared.show(store: store) }
            }
            Section(MDMI18n.t("系统集成")) {
                Toggle(MDMI18n.t("Dock 图标显示下载进度"), isOn: Binding(
                    get: { PresenceDefaults.bool(PresenceDefaults.dockProgressKey, default: true) },
                    set: { on in
                        UserDefaults.standard.set(on, forKey: PresenceDefaults.dockProgressKey)
                        SystemPresence.shared.refresh(tasks: store.tasks)
                    }))
                Text(MDMI18n.t("在 Dock 图标底部画真实进度条；关闭后改为在图标角上显示百分比。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Picker("菜单栏显示", selection: Binding(
                    get: {
                        MenuBarStyle(rawValue: UserDefaults.standard.string(
                            forKey: PresenceDefaults.menuBarStyleKey) ?? "") ?? .speed
                    },
                    set: { style in
                        UserDefaults.standard.set(style.rawValue,
                                                  forKey: PresenceDefaults.menuBarStyleKey)
                        SystemPresence.shared.refresh(tasks: store.tasks)
                    })) {
                    ForEach(MenuBarStyle.allCases) { Text($0.label).tag($0) }
                }
                Text(MDMI18n.t("有任务时图标变为实心；点按可查看实时速度、全部暂停/恢复与新建下载。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("在文件「简介」中记录下载来源"), isOn: Binding(
                    get: { PresenceDefaults.bool(PresenceDefaults.recordWhereFromsKey, default: true) },
                    set: { UserDefaults.standard.set($0, forKey: PresenceDefaults.recordWhereFromsKey) }))
                Text(MDMI18n.t("在访达「简介 › 更多信息 › 来自何处」里可以看到原始下载地址。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("断网时自动暂停"), isOn: Binding(
                    get: { PresenceDefaults.bool(PresenceDefaults.pauseWhenOfflineKey, default: true) },
                    set: { UserDefaults.standard.set($0, forKey: PresenceDefaults.pauseWhenOfflineKey) }))
                Toggle(MDMI18n.t("计费网络时暂停（手机热点等）"), isOn: Binding(
                    get: { PresenceDefaults.bool(PresenceDefaults.pauseWhenMeteredKey, default: false) },
                    set: { UserDefaults.standard.set($0, forKey: PresenceDefaults.pauseWhenMeteredKey) }))
                Text(MDMI18n.t("网络恢复后只继续「被网络暂停」的任务；你手动暂停的任务不会被自动开始。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Text(MDMI18n.t("空格快速查看选中的文件；任意 App 选中链接后，可从「服务」菜单选「用 Siphon 下载」。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            Section(MDMI18n.t("传输统计")) {
                LabeledContent("今日", value: "\(Formatting.bytes(stats.todayBytes)) · \(stats.todayCompleted) 个完成")
                LabeledContent("近 7 天", value: Formatting.bytes(stats.last7DaysBytes))
                LabeledContent("累计", value: "\(Formatting.bytes(stats.totalBytes)) · \(stats.totalCompleted) 个完成")
                Text(MDMI18n.t("按天累计并持久化在本地，保留最近 90 天。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            Section(MDMI18n.t("自动化")) {
                Toggle(MDMI18n.t("启动时自动恢复未完成任务"), isOn: Binding(
                    get: { UserDefaults.standard.bool(forKey: "Siphon.autoResumeInterrupted") },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.autoResumeInterrupted") }))
                Text(MDMI18n.t("默认关闭：应用启动时不会自己开始下载。开启后，退出时没下完的任务会从已下载的进度继续。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("按类型自动归类子文件夹"), isOn: Binding(
                    get: { UserDefaults.standard.bool(forKey: "Siphon.autoCategorize") },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.autoCategorize") }))
                Text(MDMI18n.t("开启后新任务按视频 / 音频 / 文档 / 压缩包 / 镜像等自动放入子目录。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("第一次打开下载的文件时提示安全警告"), isOn: Binding(
                    get: { UserDefaults.standard.object(forKey: "Siphon.quarantineDownloads") as? Bool ?? true },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.quarantineDownloads") }))
                Text(MDMI18n.t("开启后，第一次打开下载的文件时系统会提示安全警告（和 Safari / Chrome 下载的文件一样）。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("多网卡聚合下载"), isOn: Binding(
                    get: { UserDefaults.standard.object(forKey: "Siphon.multiNic") as? Bool ?? true },
                    set: { UserDefaults.standard.set($0, forKey: "Siphon.multiNic") }))
                Text(MDMI18n.t("电脑同时连了有线和 Wi-Fi 时，大文件会尝试用两个网络一起下载；不成功会自动退回普通方式。"))
                    .font(.caption).foregroundStyle(.tertiary)

                Toggle(MDMI18n.t("定时下载时段"), isOn: Binding(
                    get: { store.scheduleWindow.enabled },
                    set: { store.scheduleWindow.enabled = $0 }))
                if store.scheduleWindow.enabled {
                    HStack {
                        TextField("开始 HH:mm", text: Binding(
                            get: { store.scheduleWindow.start },
                            set: { store.scheduleWindow.start = $0 }))
                            .textFieldStyle(.roundedBorder)
                        Text(MDMI18n.t("至")).foregroundStyle(.secondary)
                        TextField("结束 HH:mm", text: Binding(
                            get: { store.scheduleWindow.end },
                            set: { store.scheduleWindow.end = $0 }))
                            .textFieldStyle(.roundedBorder)
                    }
                    HStack(spacing: 6) {
                        ForEach(0..<7, id: \.self) { index in
                            let day = index + 1
                            Toggle(["日", "一", "二", "三", "四", "五", "六"][index], isOn: Binding(
                                get: { store.scheduleWindow.effectiveDays.contains(day) },
                                set: { on in
                                    var days = store.scheduleWindow.effectiveDays
                                    if on { days.insert(day) } else { days.remove(day) }
                                    // 全选存空集，保持「每天」的默认语义。
                                    store.scheduleWindow.daysOfWeek =
                                        days.count == 7 ? [] : days
                                }))
                            .toggleStyle(.button)
                            .controlSize(.mini)
                        }
                    }
                    Text(MDMI18n.t("只在这些星期生效（不勾选 = 每天）。时段外自动暂停（支持跨零点，如 22:00–07:00），时段内自动恢复。每 15 秒检查一次。"))
                        .font(.caption).foregroundStyle(.tertiary)
                }

                Picker("全部完成后", selection: Binding(
                    get: { store.completionAction },
                    set: { store.completionAction = $0 })) {
                    ForEach(CompletionAction.allCases) { action in
                        Text(action.rawValue).tag(action)
                    }
                }
                Text(MDMI18n.t("所有下载结束后执行一次；选「无」则不执行任何操作。"))
                    .font(.caption).foregroundStyle(.tertiary)
            }
            Section {
                Button(MDMI18n.t("从列表清除已完成任务")) { store.removeCompleted() }
            }
        }
        .formStyle(.grouped)
    }
}
