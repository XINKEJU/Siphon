using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Siphon.Core;
using Siphon.Windows.Controls;
using Siphon.Windows.Interop;
using Siphon.Windows.Services;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace Siphon.Windows;

/// <summary>
/// A9 Options：16 个页面。只放置真实生效的设置；
/// 尚未实现的能力按页面明确列出，不用假控件冒充。
/// </summary>
public sealed partial class OptionsWindow : Window
{
    private readonly DownloadManager _manager;
    private readonly Action<string, string, double> _applyTheme;
    private readonly Action? _settingsSaved;
    private bool _tokenRevealed;
    public OptionsWindow(DownloadManager manager, Action<string, string, double> applyTheme,
        Action? settingsSaved = null, string? initialPage = null, Window? owner = null)
    {
        _manager = manager;
        _applyTheme = applyTheme;
        _settingsSaved = settingsSaved;

        InitializeComponent();
        Title = L10n.T("Siphon 设置");
        // 14 个页面 + 卡片式内容，按 DIP 精确设定尺寸（避免高 DPI 下被折小），
        // 并居中到主窗口、夹进工作区——否则默认落在 (0,0)，标题栏被顶部任务栏盖住，拖不动。
        Siphon.Windows.Interop.WindowSizing.Apply(this, 900, 700, owner);

        // E10：设置窗口与主窗口统一使用「界面缩放 × 动态字号」的组合缩放，
        // 避免设置页看起来正常、主界面却大一圈的不一致。
        ThemeManager.Apply(RootGrid, manager.Config.ThemeId, manager.Config.ThemeMode,
            AccessibilityFont.Combine(manager.Config.UiScale));
        // E9：设置窗口也跟随材质，切换时能当场看到效果。
        MaterialManager.Apply(this, RootGrid, manager.Config.Material);

        var initial = string.IsNullOrWhiteSpace(initialPage)
            ? null
            : Nav.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, initialPage, StringComparison.Ordinal));
        Nav.SelectedItem = (object?)initial ?? Nav.MenuItems[0];
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    /// <summary>保存 Core config 中 UI 直接维护的字段并通知主窗口刷新。</summary>
    private void SaveConfig()
    {
        // SaveNow() 只落盘任务列表，不会写 config.json；配置必须显式 Config.Save()，
        // 否则设置页改的并发/限速/通知等选项重启后全部还原。
        _manager.SaveNow();
        _manager.Config.Save();
        _settingsSaved?.Invoke();
    }
    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer is not NavigationViewItem { Tag: string tag })
        {
            return;
        }

        PagePanel.Children.Clear();
        switch (tag)
        {
            case "general":
                BuildGeneralPage();
                break;
            case "network":
                BuildNetworkPage();
                break;
            case "queue":
                BuildQueuePage();
                break;
            case "appearance":
                BuildAppearancePage();
                break;
            case "regional":
                BuildRegionalPage();
                break;
            case "rss":
                BuildRssPage();
                break;
            case "notifications":
                BuildNotificationsPage();
                break;
            case "actions":
                BuildActionsPage();
                break;
            case "scheduler":
                BuildSchedulerPage();
                break;
            case "browser":
                BuildBrowserPage();
                break;
            case "remote":
                BuildRemotePage();
                break;
            case "plugins":
                BuildPluginsPage();
                break;
            case "filetypes":
                BuildFileTypesPage();
                break;
            case "debrid":
                BuildDebridPage();
                break;
            case "archives":
                BuildArchivesPage();
                break;
            case "sites":
                BuildSitesPage();
                break;
            case "api":
                BuildApiPage();
                break;
            case "cli":
                BuildCliPage();
                break;
            case "proxy":
                BuildProxyPage();
                break;
            case "advanced":
                BuildAdvancedPage();
                break;
            case "about":
                BuildAboutPage();
                break;
        }
    }

    // ------------------------------------------------------------------
    // 页面构建辅助
    // ------------------------------------------------------------------
    private void AddHeader(string title, string description)
    {
        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        header.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 11,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap
        });
        PagePanel.Children.Add(header);
    }
    private Border Card(params UIElement[] content)
    {
        var stack = new StackPanel { Spacing = 10 };
        foreach (var element in content)
        {
            stack.Children.Add(element);
        }

        return new Border
        {
            Style = (Style)Application.Current.Resources["SiphonCardBorderStyle"],
            Child = stack
        };
    }
    private static StackPanel Field(string label, FrameworkElement control, string? hint = null)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        // E10：给 Options 输入控件补 UIA Name，读屏软件读的是界面文案。
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, label);
        stack.Children.Add(control);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            stack.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Opacity = 0.65,
                TextWrapping = TextWrapping.Wrap
            });
        }

        return stack;
    }
    private void AddNotImplemented(params string[] items)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock
        {
            Text = L10n.T("尚未实现（不会用假控件冒充）"),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        foreach (var item in items)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "• " + item,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8
            });
        }

        PagePanel.Children.Add(Card(stack));
    }
    private static TextBlock InfoLine(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };

    // ------------------------------------------------------------------
    // 1. 常规
    // ------------------------------------------------------------------
}
