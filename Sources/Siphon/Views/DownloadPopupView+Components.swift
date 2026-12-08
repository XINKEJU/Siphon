import SwiftUI
import AppKit

// MARK: - 标题栏拖拽区

/// 只有标题栏可以拖动窗口，内容区不再被窗口拖动抢事件。
struct WindowDragHandle: NSViewRepresentable {
    func makeNSView(context: Context) -> NSView { DragView() }
    func updateNSView(_ nsView: NSView, context: Context) {}

    private final class DragView: NSView {
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override func mouseDown(with event: NSEvent) {
            window?.performDrag(with: event)
        }
    }
}

// MARK: - 底部按钮

/// 小窗底部按钮：默认无底，悬停才出现浅色底；禁用时保留 35% 的状态色，
/// 让人一眼看出「这里有个动作，只是现在不能用」。
struct PopupFooterButton: View {
    let title: String
    let symbol: String
    var tint: Color = .secondary
    var isEnabled: Bool = true
    let action: () -> Void

    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            HStack(spacing: 4) {
                Image(systemName: symbol)
                    .font(.system(size: 10, weight: .medium))
                Text(title)
                    .font(.system(size: 11, weight: .medium))
                    .lineLimit(1)
            }
            .foregroundStyle(isEnabled ? tint : tint.opacity(0.35))
            .padding(.horizontal, 7)
            .padding(.vertical, 5)
            .background(hovering && isEnabled ? Color.primary.opacity(0.07) : Color.clear,
                        in: RoundedRectangle(cornerRadius: 5, style: .continuous))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(!isEnabled)
        .onHover { hovering = $0 }
    }
}

// MARK: - 弹窗底色（实心，不透明）

/// 弹窗底板：**完全不透明**，不再使用 `.bar` / 系统材质视图这类效果，
/// 否则桌面和浏览器会透过来，看起来像一块悬空的毛玻璃。
/// 只用系统语义色，浅色与深色模式自动跟随；顶部的轻微渐变叠在不透明底色之上，
/// 最终合成结果仍然 100% 不透明，只用来给标题栏一点层次。
struct PopupSurface: View {
    @ObservedObject private var theme = MDMThemeStore.shared

    var body: some View {
        theme.color(.surface)
            .overlay(alignment: .top) {
                LinearGradient(colors: [Color.primary.opacity(0.05), .clear],
                               startPoint: .top, endPoint: .bottom)
                    .frame(height: 140)
                    .allowsHitTesting(false)
            }
    }
}

// MARK: - 速度曲线

struct PopupSparkline: View {
    let samples: [Int64]

    var body: some View {
        Canvas { ctx, size in
            guard samples.count > 1 else { return }
            let peak = max(samples.max() ?? 1, Int64(1))
            let w = size.width
            let h = size.height
            let step = w / CGFloat(samples.count - 1)
            var line = Path()
            for (i, v) in samples.enumerated() {
                let x = CGFloat(i) * step
                let y = h - max(1, CGFloat(v) / CGFloat(peak) * (h - 2))
                if i == 0 { line.move(to: CGPoint(x: x, y: y)) }
                else { line.addLine(to: CGPoint(x: x, y: y)) }
            }
            var area = line
            area.addLine(to: CGPoint(x: w, y: h))
            area.addLine(to: CGPoint(x: 0, y: h))
            area.closeSubpath()
            let gradient = Gradient(colors: [Color.accentColor.opacity(0.28),
                                             Color.accentColor.opacity(0)])
            ctx.fill(area, with: .linearGradient(gradient,
                                                 startPoint: CGPoint(x: 0, y: 0),
                                                 endPoint: CGPoint(x: 0, y: h)))
            ctx.stroke(line, with: .color(.accentColor), lineWidth: 1.5)
        }
    }
}

// MARK: - 总进度条（未知大小时显示流动条纹）

struct PopupProgressTrack: View {
    let fraction: Double?   // nil = indeterminate

    var body: some View {
        GeometryReader { geo in
            ZStack(alignment: .leading) {
                Capsule().fill(Color.secondary.opacity(0.16))
                if let fraction {
                    Capsule()
                        .fill(Color.accentColor)
                        .frame(width: max(0, geo.size.width * min(1, max(0, fraction))))
                        .animation(.easeInOut(duration: 0.35), value: fraction)
                } else {
                    Capsule()
                        .fill(Color.accentColor.opacity(0.55))
                        .frame(width: geo.size.width * 0.22)
                        .modifier(IndeterminateSlide(containerWidth: geo.size.width))
                }
            }
        }
        .frame(height: 8)
    }
}
