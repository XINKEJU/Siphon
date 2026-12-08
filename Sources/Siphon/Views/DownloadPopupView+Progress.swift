import SwiftUI
import AppKit

struct IndeterminateSlide: ViewModifier {
    let containerWidth: CGFloat
    @State private var atEnd = false

    func body(content: Content) -> some View {
        content
            .offset(x: atEnd ? containerWidth * 0.78 : 0)
            .animation(.easeInOut(duration: 1.2).repeatForever(autoreverses: true), value: atEnd)
            .onAppear { atEnd = true }
    }
}

// MARK: - 分段进度（每 0.5 秒从引擎拉一次真实快照）

struct PopupSegmentBar: View {
    @Environment(DownloadStore.self) private var store
    let taskID: UUID
    let connectionCount: Int

    var body: some View {
        TimelineView(.periodic(from: .now, by: 0.5)) { _ in
            let segments = Array(store.segmentSnapshot(for: taskID).filter(\.knownEnd).prefix(64))
            if segments.isEmpty {
                HStack(spacing: 5) {
                    Image(systemName: "minus.circle").font(.caption2)
                    Text("该引擎不提供分段数据（单路或外部进程传输）")
                }
                .font(.caption2)
                .foregroundStyle(.tertiary)
                .frame(height: 16, alignment: .leading)
            } else {
                let total = max(1, segments.reduce(0) { $0 + Double($1.span) })
                let finished = segments.filter { $0.fraction >= 0.999 }.count
                VStack(alignment: .leading, spacing: 5) {
                    GeometryReader { geo in
                        HStack(spacing: 1.5) {
                            ForEach(segments) { s in
                                let width = max(2, geo.size.width * Double(s.span) / total - 1.5)
                                ZStack(alignment: .leading) {
                                    Capsule().fill(Color.secondary.opacity(0.16))
                                    Capsule().fill(Color.accentColor)
                                        .frame(width: width * s.fraction)
                                }
                                .frame(width: width)
                            }
                        }
                    }
                    .frame(height: 11)
                    HStack(spacing: 9) {
                        Text("分段 \(segments.count)")
                        Text("已完成 \(finished)")
                        Spacer()
                        Text("连接 \(connectionCount)")
                    }
                    .font(.caption2.monospacedDigit())
                    .foregroundStyle(.tertiary)
                }
            }
        }
        .frame(minHeight: 16)
    }
}

// MARK: - 最近任务行

struct PopupTaskRow: View {
    let task: DownloadTask
    let isFocused: Bool
    let onSelect: () -> Void
    @ObservedObject private var theme = MDMThemeStore.shared

    var body: some View {
        Button(action: onSelect) {
            HStack(spacing: 8) {
                Image(systemName: task.state == .active ? "arrow.down.circle.fill"
                      : task.state == .completed ? "checkmark.circle.fill" : "circle")
                    .font(theme.font(size: 11))
                    .foregroundStyle(isFocused ? Color.accentColor : .secondary)
                Text(task.name)
                    .font(.caption)
                    .lineLimit(1)
                    .truncationMode(.middle)
                    .foregroundStyle(isFocused ? .primary : .secondary)
                Spacer(minLength: 4)
                Text(task.state == .active
                     ? Formatting.speed(task.progress.speedBytesPerSec)
                     : Formatting.percent(task.progress.percent))
                    .font(.caption2.monospacedDigit())
                    .foregroundStyle(.tertiary)
                    .lineLimit(1)
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .background {
                if isFocused {
                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                        .fill(Color.accentColor.opacity(0.10))
                }
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }
}
