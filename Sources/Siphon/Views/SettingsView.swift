import SwiftUI

/// Settings scene (⌘,). macOS convention: tabs/panes, no "Save" button — changes
/// apply immediately, destructive actions are clearly separated. Each tab lives
/// in its own file; this struct only assembles the TabView.
struct SettingsView: View {
    @State private var selectedTab = 0
    @ObservedObject private var theme = MDMThemeStore.shared
    @ObservedObject private var experience = SettingsExperience.shared

    var body: some View {
        VStack(spacing: 0) {
            TabView(selection: $selectedTab) {
                GeneralSettingsView().tabItem { Label("通用", systemImage: "gear") }.tag(0)
                BrowserExtensionSettingsView()
                    .tabItem { Label("浏览器扩展", systemImage: "puzzlepiece.extension") }.tag(1)
                SpeedSettingsView().tabItem { Label("速度", systemImage: "speedometer") }.tag(2)
                SettingsQueuesView().tabItem { Label("队列", systemImage: "list.bullet.rectangle") }.tag(3)
                if experience.advanced {
                    IntegrationSettingsView().tabItem { Label("集成", systemImage: "link") }.tag(4)
                    GatewaySettingsView().tabItem { Label("协议网关", systemImage: "network") }.tag(5)
                }
                AboutSettingsView().tabItem { Label("关于", systemImage: "info.circle") }.tag(6)
            }
            Divider()
            HStack(spacing: 8) {
                Text(experience.advanced ? "已显示完整技术参数" : "简洁模式：隐藏技术参数")
                    .font(.caption2).foregroundStyle(.tertiary)
                Spacer()
                Picker("设置详略", selection: $experience.advanced) {
                    Text("简洁").tag(false)
                    Text("高级").tag(true)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .frame(width: 132)
                .help("简洁：只显示常用说明；高级：显示完整技术参数")
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 8)
        }
        .frame(width: 560, height: 480)
        .dynamicTypeSize(theme.dynamicTypeSize)
        .padding()
        .background(theme.color(.surface))
        .foregroundStyle(theme.color(.text))
        .environment(\.settingsAdvanced, experience.advanced)
        .onChange(of: experience.advanced) { _, advanced in
            if !advanced && (selectedTab == 4 || selectedTab == 5) { selectedTab = 0 }
        }
    }
}
