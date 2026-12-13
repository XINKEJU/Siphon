import SwiftUI

/// 七个工作日的多选胶囊。
///
/// 通用页的「定时下载时段」与队列页的「生效星期」是同一个控件：空集表示
/// 「每天」，与 `ScheduleWindow.daysOfWeek` / `DownloadQueue.daysOfWeek` 的
/// 存储语义一致。之前两页各写了一遍同样的 `Toggle` 阵列，间距和尺寸还不一样。
struct SettingsWeekdayChips: View {
    /// 1 = 周日 … 7 = 周六。空集 = 每天。
    @Binding var days: Set<Int>

    private static let names = ["日", "一", "二", "三", "四", "五", "六"]

    var body: some View {
        HStack(spacing: 6) {
            ForEach(0..<7, id: \.self) { index in
                let day = index + 1
                let isOn = days.isEmpty || days.contains(day)
                Toggle(Self.names[index], isOn: Binding(
                    get: { isOn },
                    set: { flag in
                        var next = days.isEmpty ? Set(1...7) : days
                        if flag { next.insert(day) } else { next.remove(day) }
                        // 全选存空集，保持「每天」的默认语义。
                        days = next.count == 7 ? [] : next
                    }))
                .toggleStyle(.button)
                .controlSize(.small)
            }
            Text(days.isEmpty ? MDMI18n.t("每天") : "")
                .font(.caption)
                .foregroundStyle(.secondary)
            Spacer(minLength: 0)
        }
    }
}
