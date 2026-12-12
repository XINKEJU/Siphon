import SwiftUI
import AppKit

import SwiftUI
import AppKit

/// NDM 风格「下载弹窗」的焦点状态。
///
/// AppKit 窗口只创建一次（避免反复新建 NSHostingView 丢掉动画与用户拖动的
/// 位置），新任务到来时只更新这个可观察对象，SwiftUI 侧就能换到新任务。
@MainActor
@Observable
final class DownloadPopupFocus {
    var taskID: UUID?
}

/// 检测到新下载时浮出的紧凑窗口内容：实时速度概览、总进度、当前任务的
/// 分段进度，以及最近任务的快速切换。与完整主窗口互不包含，也不复用它的
/// 侧边栏 / 筛选 / 设置等界面。
struct DownloadPopupView: View {
    @Environment(DownloadStore.self) private var store
    @ObservedObject private var theme = MDMThemeStore.shared
    let focus: DownloadPopupFocus
    let onClose: () -> Void
    let onOpenMain: () -> Void
    /// 「链接」按钮复制后短暂变成「已复制」：只写剪贴板没有任何视觉反馈，
    /// 用户会以为按钮没反应。
    @State private var linkCopied = false

    static let width: CGFloat = 400
    static let height: CGFloat = 468
    static let minWidth: CGFloat = 360
    static let minHeight: CGFloat = 380

    var body: some View {
        VStack(spacing: 0) {
            header
            Divider()
            ScrollView(.vertical, showsIndicators: false) {
                VStack(alignment: .leading, spacing: 15) {
                    if store.tasks.isEmpty {
                        emptyState
                    } else {
                        speedOverview
                        overallProgress
                        focusCard
                        otherTasks
                    }
                }
                .padding(16)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            Divider()
            footer
        }
        .frame(minWidth: Self.minWidth, maxWidth: .infinity,
               minHeight: Self.minHeight, maxHeight: .infinity)
        .background { PopupSurface() }
        .foregroundStyle(theme.color(.text))
        .dynamicTypeSize(theme.dynamicTypeSize)
        .overlay {
            RoundedRectangle(cornerRadius: 16, style: .continuous)
                .stroke(.separator.opacity(0.55), lineWidth: 0.5)
        }
        .clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
    }

    // MARK: - Header (window is movable by its background)

    private var header: some View {
        HStack(spacing: 9) {
            HStack(spacing: 9) {
                Image(systemName: "arrow.down.circle.fill")
                    .font(theme.font(size: 16))
                    .foregroundStyle(Color.accentColor)
                VStack(alignment: .leading, spacing: 1) {
                    Text(MDMI18n.t("Siphon 下载")).font(theme.font(size: 12, weight: .semibold))
                    Text(headerSubtitle)
                        .font(theme.font(size: 10))
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
                Spacer(minLength: 6)
            }
            .overlay(WindowDragHandle())
            Button { onClose() } label: {
                Image(systemName: "xmark")
                    .font(theme.font(size: 11, weight: .semibold))
                    .foregroundStyle(.secondary)
                    .frame(width: 24, height: 24)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(MDMI18n.t("收起这个弹窗（下载继续进行）"))
        }
        .padding(.horizontal, 13)
        .frame(height: 46)
        .background(Color.primary.opacity(0.04))
    }

    private var headerSubtitle: String {
        let active = store.tasks.filter { $0.state == .active }.count
        let pending = store.tasks.filter { $0.state == .pending }.count
        if active > 0 { return "\(active) 个正在下载" + (pending > 0 ? " · \(pending) 个排队中" : "") }
        if pending > 0 { return "\(pending) 个排队中" }
        let done = store.tasks.filter { $0.state == .completed }.count
        return done > 0 ? "\(done) 个已完成" : "暂无进行中的任务"
    }

    // MARK: - 实时速度概览

    private var speedOverview: some View {
        let history = store.speedHistory
        let peak = history.max() ?? 0
        let average = history.isEmpty ? 0 : history.reduce(Int64(0), +) / Int64(history.count)
        let active = store.tasks.filter { $0.state == .active }.count
        return VStack(alignment: .leading, spacing: 7) {
            HStack(alignment: .bottom, spacing: 10) {
                VStack(alignment: .leading, spacing: 1) {
                    Text(MDMI18n.t("实时速度")).font(.caption).foregroundStyle(.secondary)
                    Text(Formatting.speed(store.aggregateSpeed))
                        .font(.system(size: theme.scaled(28), weight: .semibold, design: .rounded))
                        .monospacedDigit()
                        .lineLimit(1)
                        .minimumScaleFactor(0.65)
                        .contentTransition(.numericText())
                }
                Spacer(minLength: 4)
                PopupSparkline(samples: history)
                    .frame(width: 132, height: 40)
                    .allowsHitTesting(false)
            }
            HStack(spacing: 10) {
                Text(MDMI18n.t("峰值 %@", Formatting.speed(peak)))
                Text(MDMI18n.t("平均 %@", Formatting.speed(average)))
                Text(MDMI18n.t("%@ 个活动中", active))
            }
            .font(.caption2.monospacedDigit())
            .foregroundStyle(.tertiary)
            .lineLimit(1)
        }
    }

    // MARK: - 总进度（所有活动任务字节合计）

    private var overallProgress: some View {
        let active = store.tasks.filter { $0.state == .active || $0.state == .pending }
        let done = active.reduce(Int64(0)) { $0 + $1.progress.downloadedBytes }
        let total = active.reduce(Int64(0)) { $0 + $1.progress.totalBytes }
        let fraction = total > 0 ? min(1, Double(done) / Double(total)) : 0
        let speed = store.aggregateSpeed
        return VStack(alignment: .leading, spacing: 7) {
            HStack(alignment: .firstTextBaseline) {
                Text(MDMI18n.t("总进度")).font(.caption).foregroundStyle(.secondary)
                Spacer()
                Text(total > 0 ? Formatting.percent(fraction) : "大小未知")
                    .font(.system(size: theme.scaled(14), weight: .semibold, design: .rounded))
                    .monospacedDigit()
            }
            PopupProgressTrack(fraction: total > 0 ? fraction : nil)
                .allowsHitTesting(false)
            HStack(spacing: 8) {
                Text("\(Formatting.bytes(done)) / \(total > 0 ? Formatting.bytes(total) : "—")")
                Spacer()
                Text(total > 0 ? "剩余 \(Formatting.eta(downloaded: done, total: total, speed: speed))" : "正在获取文件大小")
            }
            .font(.caption2.monospacedDigit())
            .foregroundStyle(.tertiary)
            .lineLimit(1)
        }
        .padding(11)
        .background(Color.primary.opacity(0.055), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
    }

    // MARK: - 当前任务：总进度 + 分段进度

    @ViewBuilder
    private var focusCard: some View {
        if let task = focusTask {
            VStack(alignment: .leading, spacing: 9) {
                HStack(spacing: 7) {
                    Image(systemName: icon(for: task))
                        .font(theme.font(size: 13))
                        .foregroundStyle(tint(for: task))
                    Text(task.name)
                        .font(theme.font(size: 12, weight: .medium))
                        .lineLimit(1)
                        .truncationMode(.middle)
                    Spacer(minLength: 4)
                    Text(task.state.displayName)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(Color.primary.opacity(0.08), in: Capsule())
                }

                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    Text(Formatting.speed(task.progress.speedBytesPerSec))
                        .font(.system(size: theme.scaled(15), weight: .semibold, design: .rounded))
                        .monospacedDigit()
                    Text(Formatting.percent(task.progress.percent))
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.secondary)
                    Spacer()
                    Text("\(Formatting.bytes(task.progress.downloadedBytes)) / \(task.progress.totalBytes > 0 ? Formatting.bytes(task.progress.totalBytes) : "—")")
                        .font(.caption2.monospacedDigit())
                        .foregroundStyle(.tertiary)
                }

                PopupProgressTrack(fraction: task.progress.totalBytes > 0 ? task.progress.percent : nil)
                    .allowsHitTesting(false)

                Text(MDMI18n.t("分段进度")).font(.caption2).foregroundStyle(.secondary)
                PopupSegmentBar(taskID: task.id, connectionCount: task.connections)
                    .allowsHitTesting(false)

                if let error = task.errorDescription, !error.isEmpty {
                    Text(error)
                        .font(.caption2)
                        .foregroundStyle(.red)
                        .lineLimit(2)
                }
            }
            .padding(11)
            .background(Color.primary.opacity(0.055), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        }
    }

    // MARK: - 最近任务（点击切换焦点）

    @ViewBuilder
    private var otherTasks: some View {
        let recent = Array(store.tasks.suffix(6).reversed())
        if recent.count > 1 {
            VStack(alignment: .leading, spacing: 5) {
                Text(MDMI18n.t("最近任务")).font(.caption).foregroundStyle(.secondary)
                ForEach(recent) { task in
                    PopupTaskRow(task: task, isFocused: task.id == focusTask?.id) {
                        focus.taskID = task.id
                    }
                }
            }
        }
    }

    private var emptyState: some View {
        VStack(spacing: 10) {
            Image(systemName: "tray.and.arrow.down")
                .font(theme.font(size: 34))
                .foregroundStyle(.tertiary)
            Text(MDMI18n.t("还没有下载任务"))
                .font(.headline)
            Text(MDMI18n.t("浏览器接管、剪贴板链接或手动新建下载后，这里会立即显示速度、总进度和分段进度。"))
                .font(.caption)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .padding(24)
    }

    // MARK: - Footer

    private var footer: some View {
        HStack(spacing: 4) {
            PopupFooterButton(title: canPauseFocused ? "暂停" : "继续",
                              symbol: canPauseFocused ? "pause.fill" : "play.fill",
                              tint: canPauseFocused ? .orange : .green,
                              isEnabled: canPauseFocused || canResumeFocused) {
                toggleFocusedTask()
            }

            PopupFooterButton(title: hasRunning ? "全部暂停" : "全部继续",
                              symbol: hasRunning ? "pause.circle" : "play.circle",
                              tint: hasRunning ? .orange : .green,
                              isEnabled: hasRunning || hasResumable) {
                if hasRunning { store.pauseAll() } else { store.resumeAll() }
            }

            PopupFooterButton(title: "访达", symbol: "folder",
                              isEnabled: focusTask != nil) {
                revealFocusedTask()
            }

            PopupFooterButton(title: linkCopied ? "已复制" : "链接",
                              symbol: linkCopied ? "checkmark" : "link",
                              isEnabled: focusTask != nil) {
                copyFocusedLink()
            }

            Spacer(minLength: 2)

            PopupFooterButton(title: "主窗口", symbol: "arrow.up.right.square",
                              tint: .accentColor) {
                onOpenMain()
            }
        }
        .padding(.horizontal, 10)
        .frame(height: 44)
    }

    private var hasRunning: Bool {
        store.tasks.contains { $0.state == .active || $0.state == .pending }
    }

    private var hasResumable: Bool {
        store.tasks.contains { $0.state == .paused || $0.state == .error }
    }

    // MARK: - Derived state / actions

    private var focusTask: DownloadTask? {
        // A focus id that no longer resolves means the task was deleted. Do not
        // fall back to the last task: the 访达 / 链接 / 暂停 buttons would then
        // silently act on an unrelated download.
        if let id = focus.taskID {
            return store.tasks.first { $0.id == id }
        }
        return store.tasks.last { $0.state == .active } ?? store.tasks.last
    }

    private var canPauseFocused: Bool {
        guard let s = focusTask?.state else { return false }
        return s == .active || s == .pending
    }

    private var canResumeFocused: Bool {
        guard let s = focusTask?.state else { return false }
        return s == .paused || s == .error
    }

    private func toggleFocusedTask() {
        guard let task = focusTask else { return }
        if canPauseFocused { store.pause(task.id) } else { store.resume(task.id) }
    }

    private func copyFocusedLink() {
        guard let id = focusTask?.id, store.copyLinks([id]) > 0 else {
            NSSound.beep()
            return
        }
        linkCopied = true
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 1_200_000_000)
            linkCopied = false
        }
    }

    private func revealFocusedTask() {
        guard let task = focusTask else { return }
        let fm = FileManager.default
        // 未完成的任务只有 `<目标>.part`，成品路径还不存在；对不存在的路径
        // 调用 activateFileViewerSelecting 什么都不会发生，按钮看起来就像坏了。
        let part = URL(fileURLWithPath: task.destination.path + ".part")
        let existing = [task.destination, part].filter { fm.fileExists(atPath: $0.path) }
        if !existing.isEmpty {
            NSWorkspace.shared.activateFileViewerSelecting(existing)
            return
        }
        // 一点数据都还没有（或文件已被移走）时，至少把下载目录打开。
        let dir = task.destination.deletingLastPathComponent()
        if fm.fileExists(atPath: dir.path) {
            NSWorkspace.shared.open(dir)
        } else {
            NSSound.beep()
        }
    }

    private func icon(for task: DownloadTask) -> String {
        switch task.state {
        case .active: return "arrow.down.circle.fill"
        case .completed: return "checkmark.circle.fill"
        case .error: return "exclamationmark.circle.fill"
        case .paused: return "pause.circle.fill"
        default: return "clock.circle"
        }
    }

    private func tint(for task: DownloadTask) -> Color {
        switch task.state {
        case .active: return .accentColor
        case .completed: return .green
        case .error: return .red
        case .paused: return .orange
        default: return .secondary
        }
    }
}
