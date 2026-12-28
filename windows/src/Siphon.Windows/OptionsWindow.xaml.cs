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
        Title = "Siphon 设置";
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
            Text = "尚未实现（不会用假控件冒充）",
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

    private void BuildGeneralPage()
    {
        AddHeader("常规", "下载目录、并发数与文件名冲突策略会立即写入 config.json 并生效。");

        var directoryBox = new TextBox { Text = _manager.Config.DownloadDirectory };
        var browse = new Button { Content = "浏览…", HorizontalAlignment = HorizontalAlignment.Left };
        browse.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                directoryBox.Text = folder.Path;
            }
        };

        var concurrent = new NumberBox
        {
            Value = _manager.Config.GlobalConcurrent,
            Minimum = 1,
            Maximum = 32,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 160
        };

        var policy = new ComboBox { Width = 220 };
        policy.Items.Add(new ComboBoxItem { Content = "自动重命名（追加 (n)）", Tag = "rename" });
        policy.Items.Add(new ComboBoxItem { Content = "覆盖已有文件", Tag = "overwrite" });
        policy.Items.Add(new ComboBoxItem { Content = "跳过已存在目标", Tag = "skip" });
        policy.SelectedIndex = _manager.Config.ConflictPolicy switch
        {
            "overwrite" => 1,
            "skip" => 2,
            _ => 0
        };

        var autoCategorize = new CheckBox
        {
            Content = "完成后按文件类型自动归档到下载目录下的分类子目录",
            IsChecked = _manager.Config.AutoCategorize
        };

        var segmentDownload = new CheckBox
        {
            Content = "多段并发下载（B2，对齐 macOS）：新 HTTP(S) 任务使用分段引擎；断点续传/限速请用单流引擎",
            IsChecked = _manager.Config.SegmentDownloadEnabled
        };

        // 分段引擎同时连接数：段数只是切分上限，真正并行的是这个值。
        // 旧实现硬编码 4，多核机器上大文件吃不满带宽；默认 8，E11 解锁至 128。
        var segmentConcurrency = new NumberBox
        {
            Value = _manager.Config.SegmentConcurrency,
            Minimum = 1,
            Maximum = 128,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 160
        };

        var apply = new Button { Content = "应用常规设置", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            _manager.SetDownloadDirectory(directoryBox.Text.Trim());
            _manager.SetGlobalConcurrent(double.IsNaN(concurrent.Value) ? 4 : (int)concurrent.Value);
            if (policy.SelectedItem is ComboBoxItem { Tag: string tag })
            {
                _manager.SetConflictPolicy(tag);
            }

            _manager.SetAutoCategorize(autoCategorize.IsChecked == true);
            _manager.SetSegmentDownload(segmentDownload.IsChecked == true);
            _manager.SetSegmentConcurrency(double.IsNaN(segmentConcurrency.Value) ? 8 : (int)segmentConcurrency.Value);
            StatusText.Text = "常规设置已保存并生效";
        };

        PagePanel.Children.Add(Card(
            Field("默认下载目录", directoryBox),
            browse,
            Field("同时下载数", concurrent, "1–32；调度器会按该上限启动排队任务。"),
            Field("文件名冲突策略", policy),
            autoCategorize,
            segmentDownload,
            Field("分段同时连接数", segmentConcurrency, "1–32，默认 8；段数是切分上限，真正并行的是这里。服务端单 IP 限速时开太多不会更快。"),
            apply,
            InfoLine($"当前下载目录：{_manager.Config.DownloadDirectory}")));

        BuildRetryCard();
        BuildGlobalHotkeyCard();
        BuildCustomCategoriesCard();
        BuildMiniWindowCard();
    }

    // ------------------------------------------------------------------
    // D4：自动重试（Core 的 SetAutoRetry 已生效，此前没有 UI 入口）
    // ------------------------------------------------------------------

    private void BuildRetryCard()
    {
        var enabled = new CheckBox
        {
            Content = "下载失败后自动重试",
            IsChecked = _manager.Config.AutoRetryEnabled
        };

        var maxRetries = new NumberBox
        {
            Value = _manager.Config.AutoRetryMax,
            Minimum = 1,
            Maximum = 20,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 140
        };

        var delay = new NumberBox
        {
            Value = _manager.Config.AutoRetryDelaySeconds,
            Minimum = 1,
            Maximum = 3600,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 140
        };

        var apply = new Button { Content = "应用重试设置", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            _manager.SetAutoRetry(
                enabled.IsChecked == true,
                double.IsNaN(maxRetries.Value) ? 3 : (int)maxRetries.Value,
                double.IsNaN(delay.Value) ? 5 : (int)delay.Value);
            StatusText.Text = "重试设置已保存并生效";
        };

        PagePanel.Children.Add(Card(
            enabled,
            Field("最大重试次数", maxRetries, "1–20 次（aria2 侧 MaxTries 同步生效）。"),
            Field("重试间隔（秒）", delay, "1–3600 秒，aria2 retry-wait 同步生效。"),
            apply));
    }

    // ------------------------------------------------------------------
    // M3：全局热键（默认 Ctrl+Alt+S，与「关于」页口径一致）
    // ------------------------------------------------------------------

    private void BuildGlobalHotkeyCard()
    {
        var enabled = new CheckBox
        {
            Content = "启用全局热键（任意界面唤起 Siphon 主窗口）",
            IsChecked = _manager.Config.GlobalHotkeyEnabled
        };

        var gesture = new TextBox
        {
            Text = _manager.Config.GlobalHotkeyGesture,
            Width = 200,
            PlaceholderText = "Ctrl+Alt+S"
        };

        var apply = new Button { Content = "应用热键", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            _manager.Config.GlobalHotkeyEnabled = enabled.IsChecked == true;
            _manager.Config.GlobalHotkeyGesture = gesture.Text.Trim();
            SaveConfig();
            App.Active?.ApplyGlobalHotkeyConfig();
            StatusText.Text = "热键设置已保存并即时生效";
        };

        PagePanel.Children.Add(Card(
            enabled,
            Field("热键手势", gesture, "修饰键（Ctrl/Alt/Shift/Win）+ 单个主键，如 Ctrl+Alt+S、Win+Shift+D；被占用时会明确报错。"),
            apply,
            InfoLine("热键注册失败（被其他程序占用等）只记录日志，不影响应用启动。")));
    }

    // ------------------------------------------------------------------
    // A11：下载小窗（对齐 macOS 的 popupOnDownload / popupActivate / popupAutoHide）
    // ------------------------------------------------------------------

    private void BuildMiniWindowCard()
    {
        ToggleSwitch Switch(bool value, Action<bool> apply)
        {
            var toggle = new ToggleSwitch { IsOn = value };
            toggle.Toggled += (_, _) =>
            {
                apply(toggle.IsOn);
                SaveConfig();
            };
            return toggle;
        }

        var onDownload = Switch(_manager.Config.MiniWindowOnDownload,
            value => _manager.Config.MiniWindowOnDownload = value);
        var activate = Switch(_manager.Config.MiniWindowActivate,
            value => _manager.Config.MiniWindowActivate = value);
        var autoHide = Switch(_manager.Config.MiniWindowAutoHide,
            value => _manager.Config.MiniWindowAutoHide = value);
        var pinned = Switch(_manager.Config.MiniWindowPinned,
            value => _manager.Config.MiniWindowPinned = value);

        PagePanel.Children.Add(Card(
            new TextBlock
            {
                Text = "下载小窗",
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            },
            InfoLine("悬浮小窗显示实时速度、总进度与分段进度。入口：工具栏「小窗」、Ctrl+Shift+D、"
                     + "托盘左键速览、任务栏缩略图工具栏按钮、siphon://popup。"),
            Field("新任务出现时自动弹出", onDownload),
            Field("弹出时把主窗口带到前台", activate, "关闭时不会打断正在输入的浏览器。"),
            Field("全部任务结束后自动收起", autoHide, "小窗被固定时不生效。"),
            Field("固定小窗（不自动收起）", pinned)));
    }

    // ------------------------------------------------------------------
    // A4：自定义分类管理（名称 + 逗号分隔扩展名，写入 config.CustomCategories）
    // ------------------------------------------------------------------

    private void BuildCustomCategoriesCard()
    {
        var nameBox = new TextBox
        {
            Width = 180,
            PlaceholderText = "分类名，如 学习资料"
        };
        var extsBox = new TextBox
        {
            Width = 250,
            PlaceholderText = "扩展名，逗号分隔：pdf, djvu, epub"
        };

        var listPanel = new StackPanel { Spacing = 4 };
        void RebuildList()
        {
            listPanel.Children.Clear();
            if (_manager.Config.CustomCategories.Count == 0)
            {
                listPanel.Children.Add(InfoLine("还没有自定义分类；主窗口导航会按这里的配置动态生成。"));
                return;
            }

            foreach (var name in _manager.Config.CustomCategories.Keys
                .OrderBy(key => key, StringComparer.CurrentCulture))
            {
                var extensions = string.Join(", ", _manager.Config.CustomCategories[name]);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new TextBlock
                {
                    Text = $"{name}（{extensions}）",
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var delete = new Button { Content = "删除" };
                delete.Click += (_, _) =>
                {
                    _manager.Config.CustomCategories.Remove(name);
                    SaveConfig();
                    RebuildList();
                    StatusText.Text = $"已删除自定义分类：{name}";
                };
                row.Children.Add(delete);
                listPanel.Children.Add(row);
            }
        }

        var add = new Button
        {
            Content = "添加分类",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        add.Click += (_, _) =>
        {
            var name = nameBox.Text.Trim();
            var extensions = extsBox.Text
                .Split(',', '，', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(ext => ext.Length > 0)
                .Select(ext => ext.StartsWith('.') ? ext : "." + ext)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (name.Length == 0 || extensions.Count == 0)
            {
                StatusText.Text = "添加失败：需要分类名与至少一个扩展名";
                return;
            }

            _manager.Config.CustomCategories[name] = extensions;
            SaveConfig();
            RebuildList();
            nameBox.Text = "";
            extsBox.Text = "";
            StatusText.Text = $"已保存自定义分类：{name}（{string.Join(", ", extensions)}）";
        };

        RebuildList();

        PagePanel.Children.Add(Card(
            Field("分类名", nameBox),
            Field("扩展名", extsBox, "保存后主窗口导航会出现「分类名 · 数量」节点，点击按扩展名过滤任务列表。"),
            add,
            listPanel));
    }

    // ------------------------------------------------------------------
    // 2. 网络与限速
    // ------------------------------------------------------------------

    private void BuildNetworkPage()
    {
        AddHeader("网络与限速", "限速会同时作用于原生 HTTP 引擎与 aria2（changeGlobalOption）。");

        var limitBox = new TextBox
        {
            Text = _manager.Config.SpeedLimit,
            PlaceholderText = "留空或 0 表示不限速"
        };

        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (text, value) in new[] { ("不限速", ""), ("1 MB/s", "1M"), ("512 KB/s", "512K"), ("256 KB/s", "256K") })
        {
            var button = new Button { Content = text };
            button.Click += (_, _) =>
            {
                limitBox.Text = value;
                StatusText.Text = value.Length == 0 ? "已切换为不限速" : $"已限速到 {text}";
                _manager.SetSpeedLimit(value);
            };
            presets.Children.Add(button);
        }

        var apply = new Button { Content = "应用限速", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            _manager.SetSpeedLimit(limitBox.Text.Trim());
            StatusText.Text = string.IsNullOrWhiteSpace(limitBox.Text)
                ? "已切换为不限速"
                : $"已应用限速：{limitBox.Text.Trim()}";
        };

        var idleToggle = new ToggleSwitch
        {
            Header = "空闲时自动降速（C5）",
            IsOn = _manager.Config.IdleLimitEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var idleLimitBox = new TextBox
        {
            Text = _manager.Config.IdleSpeedLimit,
            PlaceholderText = "例如 256K"
        };
        var idleMinutes = new NumberBox
        {
            Value = _manager.Config.IdleThresholdMinutes,
            Minimum = 1,
            Maximum = 1440,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 160
        };

        var quotaToggle = new ToggleSwitch
        {
            Header = "每小时下载配额（C6）",
            IsOn = _manager.Config.HourlyQuotaEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var quotaBox = new TextBox
        {
            Text = _manager.Config.HourlyQuota,
            PlaceholderText = "例如 2G；达到后暂停到下一个整点"
        };

        var statusLine = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = AutomationSummary()
        };

        var applyAutomation = new Button
        {
            Content = "应用自动化设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyAutomation.Click += (_, _) =>
        {
            _manager.SetSpeedLimit(limitBox.Text.Trim());
            _manager.SetIdleLimit(idleToggle.IsOn, idleLimitBox.Text.Trim(),
                double.IsNaN(idleMinutes.Value) ? 5 : (int)idleMinutes.Value);
            _manager.SetHourlyQuota(quotaToggle.IsOn, quotaBox.Text.Trim());
            statusLine.Text = AutomationSummary();
            StatusText.Text = "网络、空闲限速与每小时配额已保存并生效";
        };

        PagePanel.Children.Add(Card(
            Field("速度上限", limitBox, "支持 1048576 / 1M / 512K / 0。"),
            presets,
            apply,
            InfoLine("提示：aria2 正在运行时通过 RPC 立即调整；未运行时下次启动带上 --max-overall-download-limit。")));

        PagePanel.Children.Add(Card(
            idleToggle,
            Field("空闲限速", idleLimitBox),
            Field("判定空闲所需分钟数", idleMinutes, "使用 GetLastInputInfo 统计键鼠无输入时长。"),
            quotaToggle,
            Field("每小时配额", quotaBox, "按任务实际新增字节累计；超限后暂停活动任务，下一个整点自动恢复。"),
            applyAutomation,
            statusLine));

        // ---------------- G11：端口映射（NAT-PMP / UPnP） ----------------
        var mapProtocol = new ComboBox { Width = 100 };
        mapProtocol.Items.Add("TCP");
        mapProtocol.Items.Add("UDP");
        mapProtocol.SelectedIndex = 0;

        var mapInternal = new NumberBox
        {
            Minimum = 1,
            Maximum = 65535,
            Value = 6881,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 120
        };

        var mapExternal = new NumberBox
        {
            Minimum = 1,
            Maximum = 65535,
            PlaceholderText = "留空=同内网",
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 130
        };

        var mapList = new StackPanel { Spacing = 4 };
        var mapStatus = InfoLine("");

        void RefreshMappings()
        {
            mapList.Children.Clear();
            var mappings = PortMapper.Shared.Mappings;
            if (mappings.Count == 0)
            {
                mapList.Children.Add(InfoLine("当前没有端口映射。"));
                mapStatus.Text = PortMapper.Shared.LastError ?? "";
                return;
            }

            foreach (var mapping in mappings)
            {
                var remove = new Button { Content = "删除", FontSize = 11 };
                var proto = mapping.Protocol;
                var externalPort = mapping.ExternalPort;
                remove.Click += async (_, _) =>
                {
                    try
                    {
                        var ok = await PortMapper.Shared.UnmapAsync(proto, externalPort);
                        StatusText.Text = ok ? "端口映射已删除" : "网关拒绝删除（映射可能已过期）";
                    }
                    catch (Exception ex)
                    {
                        StatusText.Text = $"删除失败：{ex.Message}";
                    }

                    RefreshMappings();
                };

                mapList.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"{mapping.Protocol.ToUpperInvariant()} {mapping.ExternalPort} → " +
                                   $"{mapping.InternalPort}（{mapping.Method}" +
                                   (string.IsNullOrEmpty(mapping.ExternalIp) ? "）" : $" · {mapping.ExternalIp}）"),
                            FontSize = 12,
                            VerticalAlignment = VerticalAlignment.Center
                        },
                        remove
                    }
                });
            }

            mapStatus.Text = "";
        }

        var mapAdd = new Button { Content = "添加映射" };
        mapAdd.Click += async (_, _) =>
        {
            if (double.IsNaN(mapInternal.Value) || mapInternal.Value <= 0)
            {
                mapStatus.Text = "先填内网端口";
                return;
            }

            mapAdd.IsEnabled = false;
            mapStatus.Text = "正在向网关申请映射…";
            try
            {
                var protocol = mapProtocol.SelectedIndex == 1 ? "udp" : "tcp";
                var internalPort = (int)mapInternal.Value;
                int? externalPort = double.IsNaN(mapExternal.Value) || mapExternal.Value <= 0
                    ? null
                    : (int)mapExternal.Value;
                var mapping = await PortMapper.Shared.MapAsync(protocol, internalPort, externalPort);
                mapStatus.Text = $"已映射：{mapping.Method} · 外网 {mapping.ExternalIp}:{mapping.ExternalPort}";
                StatusText.Text = "端口映射已添加";
            }
            catch (Exception ex)
            {
                mapStatus.Text = ex.Message;
            }
            finally
            {
                mapAdd.IsEnabled = true;
                RefreshMappings();
            }
        };

        PagePanel.Children.Add(Card(
            Field("协议", mapProtocol),
            Field("内网端口", mapInternal, "BT 做种默认监听 6881。"),
            Field("外网端口", mapExternal),
            mapAdd,
            mapList,
            mapStatus,
            InfoLine("先试 NAT-PMP（UDP 5351），再试 UPnP IGD；没有可用网关时明确报错，不会伪造成功。"),
            InfoLine("映射只对当前路由器有效，租期 2 小时；重启后请重新添加。")));

        // ---------------- H6 / H10 / H13 / E16：BT 与全局上传 ----------------
        var uploadBox = new TextBox
        {
            Text = _manager.Config.GlobalUploadLimit,
            PlaceholderText = "留空或 0 表示不限上传"
        };
        var uploadApply = new Button { Content = "应用上传限速" };
        uploadApply.Click += (_, _) =>
        {
            _manager.SetGlobalUploadLimit(uploadBox.Text.Trim());
            StatusText.Text = string.IsNullOrWhiteSpace(uploadBox.Text)
                ? "已切换为不限上传"
                : $"已应用上传限速：{uploadBox.Text.Trim()}";
        };

        var sequentialToggle = new ToggleSwitch
        {
            Header = "新种子任务顺序下载（H10）",
            IsOn = _manager.Config.SequentialDownload,
            OnContent = "开启",
            OffContent = "关闭"
        };
        sequentialToggle.Toggled += (_, _) => _manager.SetSequentialDownload(sequentialToggle.IsOn);

        var dhtToggle = new ToggleSwitch
        {
            Header = "DHT",
            IsOn = _manager.Config.BtDhtEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var lsdToggle = new ToggleSwitch
        {
            Header = "LSD（本地节点发现）",
            IsOn = _manager.Config.BtLsdEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var pexToggle = new ToggleSwitch
        {
            Header = "PEX（节点交换）",
            IsOn = _manager.Config.BtPexEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var btApply = new Button { Content = "应用 BT 安全开关" };
        btApply.Click += (_, _) =>
        {
            _manager.SetBtSecurity(dhtToggle.IsOn, lsdToggle.IsOn, pexToggle.IsOn);
            StatusText.Text = "BT 安全开关已保存；改动在 aria2 下次启动时生效";
        };

        var uaToggle = new ToggleSwitch
        {
            Header = "新建任务使用默认浏览器 User-Agent（E16）",
            IsOn = _manager.Config.DefaultBrowserUserAgent,
            OnContent = "开启",
            OffContent = "关闭"
        };
        uaToggle.Toggled += (_, _) => _manager.SetDefaultBrowserUserAgent(uaToggle.IsOn);

        PagePanel.Children.Add(Card(
            Field("全局上传限速", uploadBox, "只作用于 aria2 / BT 做种（max-overall-upload-limit）；aria2 运行中立即生效。"),
            uploadApply,
            sequentialToggle,
            InfoLine("顺序下载按分片顺序连续落盘，边下边看更流畅；对机械硬盘可能略微增加碎片。"),
            dhtToggle,
            lsdToggle,
            pexToggle,
            btApply,
            InfoLine("DHT / LSD / PEX 通过 aria2 启动参数生效，改动后需重启 aria2（重启应用即可）。"),
            uaToggle));

        RefreshMappings();
    }

    private string AutomationSummary()
    {
        var status = _manager.GetAutomationStatus();
        var quota = status.HourlyQuotaEnabled
            ? $"{TaskNaming.FormatBytes(status.QuotaUsedBytes)} / {TaskNaming.FormatBytes(status.QuotaLimitBytes)}" +
              (status.QuotaExhausted ? "（已用尽，已暂停）" : "")
            : "已关闭";
        return $"空闲 {status.IdleSeconds:0} 秒 · 空闲降速：{(status.IdleActive ? "已生效" : "未触发")} · " +
               $"当前生效限速：{(status.EffectiveSpeedLimitBytes > 0 ? TaskNaming.FormatBytes(status.EffectiveSpeedLimitBytes) + "/s" : "不限速")}\n" +
               $"本小时用量（{status.QuotaHour}）：{quota}";
    }

    // ------------------------------------------------------------------
    // 3. 队列
    // ------------------------------------------------------------------

    private void BuildQueuePage()
    {
        AddHeader("队列", "队列开关立即启停全部排队任务；每个队列可设父队列（层级）、并发模式、上限、时段窗口与独立每小时配额（C3/G05/G06）。");

        var toggle = new ToggleSwitch
        {
            Header = "队列运行中",
            IsOn = _manager.QueueRunning
        };
        toggle.Toggled += (_, _) =>
        {
            if (toggle.IsOn)
            {
                _manager.StartQueue();
            }
            else
            {
                _manager.StopQueue();
            }

            StatusText.Text = toggle.IsOn ? "队列已启动" : "队列已停止";
        };

        PagePanel.Children.Add(Card(toggle));

        var policyList = new StackPanel { Spacing = 12 };
        var refresh = new Button { Content = "刷新队列" };

        void RebuildPolicies()
        {
            policyList.Children.Clear();
            var queues = _manager.GetQueues();
            if (queues.Count == 0)
            {
                policyList.Children.Add(InfoLine("当前没有任务队列；有任务后这里会出现每个队列的调度设置。"));
                return;
            }

            foreach (var queue in queues)
            {
                _manager.Config.QueuePolicies.TryGetValue(queue, out var existing);

                var depth = QueueTree.DepthOf(_manager.Config, queue);
                var parent = QueueTree.ParentOf(_manager.Config, queue) ?? "";

                var modeBox = new ComboBox { Width = 120 };
                modeBox.Items.Add(new ComboBoxItem { Content = "并行", Tag = "parallel" });
                modeBox.Items.Add(new ComboBoxItem { Content = "顺序", Tag = "sequential" });
                modeBox.SelectedIndex =
                    string.Equals(existing?.Mode, "sequential", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

                var maxBox = new NumberBox
                {
                    Minimum = 0,
                    Maximum = 32,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                    Value = existing?.MaxConcurrent ?? 0,
                    Width = 110
                };
                var startBox = new TextBox
                {
                    Text = existing?.WindowStart ?? "",
                    PlaceholderText = "HH:mm",
                    Width = 84
                };
                var stopBox = new TextBox
                {
                    Text = existing?.WindowStop ?? "",
                    PlaceholderText = "HH:mm",
                    Width = 84
                };

                // G06：每队列独立的每小时配额，留空表示不限。
                var quotaBox = new TextBox
                {
                    Text = existing?.HourlyQuota ?? "",
                    PlaceholderText = "留空=不限，如 1G",
                    Width = 130
                };

                // G05：父队列下拉；「（顶层）」表示上提为根队列。
                var parentBox = new ComboBox { Width = 130 };
                parentBox.Items.Add(new ComboBoxItem { Content = "（顶层）", Tag = "" });
                foreach (var candidate in queues.Where(q =>
                             !string.Equals(q, queue, StringComparison.OrdinalIgnoreCase) &&
                             // 不能选自己的后代会成环（QueueTree.Normalize 会拒，但这里先不给选项）。
                             !IsDescendant(queue, q)))
                {
                    parentBox.Items.Add(new ComboBoxItem { Content = candidate, Tag = candidate });
                }

                parentBox.SelectedIndex = 0;
                for (var index = 1; index < parentBox.Items.Count; index++)
                {
                    if (parentBox.Items[index] is ComboBoxItem { Tag: string tag } &&
                        string.Equals(tag, parent, StringComparison.OrdinalIgnoreCase))
                    {
                        parentBox.SelectedIndex = index;
                        break;
                    }
                }

                var save = new Button
                {
                    Content = "保存",
                    VerticalAlignment = VerticalAlignment.Center,
                    Style = (Style)Application.Current.Resources["AccentButtonStyle"]
                };
                var queueName = queue;
                save.Click += (_, _) =>
                {
                    var quotaText = quotaBox.Text.Trim();
                    if (quotaText.Length > 0 && SiphonConfig.ParseSpeedLimit(quotaText) <= 0)
                    {
                        StatusText.Text = $"队列「{queueName}」配额「{quotaText}」无法识别，示例：1G / 500M / 0";
                        return;
                    }

                    var policy = new QueuePolicy
                    {
                        Mode = modeBox.SelectedItem is ComboBoxItem { Tag: string picked } ? picked : "parallel",
                        MaxConcurrent = double.IsNaN(maxBox.Value) ? 0 : (int)maxBox.Value,
                        WindowStart = startBox.Text.Trim(),
                        WindowStop = stopBox.Text.Trim(),
                        HourlyQuota = quotaText,
                        WindowActive = existing?.WindowActive ?? true
                    };

                    var selectedParent = parentBox.SelectedItem is ComboBoxItem { Tag: string parentTag } ? parentTag : "";
                    _manager.SetQueuePolicy(queueName, policy, selectedParent);
                    SaveConfig();
                    var modeLabel = modeBox.SelectedItem is ComboBoxItem { Content: string text } ? text : "并行";
                    var quotaLabel = quotaText.Length > 0 ? $"，配额 {quotaText}/小时" : "";
                    StatusText.Text = $"队列「{queueName}」策略已保存：{modeLabel}{quotaLabel}";
                    RebuildPolicies();
                };

                policyList.Children.Add(new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = depth > 0
                                ? $"{new string('·', depth * 2)} {queue}（{QueueTree.DisplayPath(_manager.Config, queue)}）"
                                : queue,
                            FontSize = 13,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children =
                            {
                                Field("父队列", parentBox),
                                Field("模式", modeBox),
                                Field("最大并发（0=跟随全局）", maxBox),
                                Field("时段开始", startBox),
                                Field("时段结束", stopBox),
                                Field("每小时配额", quotaBox),
                                save
                            }
                        }
                    }
                });
            }
        }

        refresh.Click += (_, _) =>
        {
            RebuildPolicies();
            StatusText.Text = "队列列表已刷新";
        };

        RebuildPolicies();
        PagePanel.Children.Add(Card(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { refresh }
            },
            policyList,
            InfoLine("顺序模式一次只放行一个任务；最大并发为 0 时跟随全局单任务数。时段留空表示不限制，支持跨午夜（如 22:00–06:00）。")));

        // G06：队列配额用量（只列配置了配额的队列）。
        var quotas = _manager.GetAutomationStatus().QueueQuotas;
        if (quotas.Count > 0)
        {
            var lines = new StackPanel { Spacing = 4 };
            foreach (var quota in quotas)
            {
                lines.Children.Add(new TextBlock
                {
                    Text = $"{quota.Queue}：{TaskNaming.FormatBytes(quota.UsedBytes)} / " +
                           $"{TaskNaming.FormatBytes(quota.LimitBytes)}" +
                           (quota.Exhausted ? "（已用尽，本队列已暂停）" : ""),
                    FontSize = 12,
                    Opacity = 0.85
                });
            }

            PagePanel.Children.Add(Card(
                new TextBlock
                {
                    Text = "队列配额用量（本小时）",
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                },
                lines,
                InfoLine("超限后只暂停该队列的任务，其他队列照常下载；整点自动恢复。")));
        }
    }

    /// <summary>G05：candidate 是否是 ancestor 的后代；父队列下拉用它排除会成环的选项。</summary>
    private bool IsDescendant(string ancestor, string candidate)
    {
        var cursor = candidate;
        for (var guard = 0; guard < 64; guard++)
        {
            var parent = QueueTree.ParentOf(_manager.Config, cursor);
            if (parent is null)
            {
                return false;
            }

            if (string.Equals(parent, ancestor, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            cursor = parent;
        }

        return false;
    }

    // ------------------------------------------------------------------
    // 4. 外观
    // ------------------------------------------------------------------

    private void BuildAppearancePage()
    {
        AddHeader("外观", "10 套内置配色与 100–200% 缩放；选择后立即生效并写入 config.json。");

        var mode = new RadioButtons { Header = "明暗模式" };
        mode.Items.Add("跟随系统");
        mode.Items.Add("浅色");
        mode.Items.Add("深色");
        mode.SelectedIndex = _manager.Config.ThemeMode switch
        {
            "light" => 1,
            "dark" => 2,
            _ => 0
        };

        var palette = new ComboBox { Width = 260, Header = "主题配色" };
        foreach (var theme in ThemeManager.Themes)
        {
            palette.Items.Add(new ComboBoxItem { Content = theme.DisplayName, Tag = theme.Id });
        }

        palette.SelectedIndex = Math.Max(0, ThemeManager.Themes.ToList()
            .FindIndex(theme => string.Equals(theme.Id, _manager.Config.ThemeId,
                StringComparison.OrdinalIgnoreCase)));

        // E9：窗口材质。macOS 的 Liquid Glass 无 Windows 等价 API，这里给最接近的四种。
        var material = new ComboBox { Width = 260, Header = "窗口材质" };
        foreach (var (tag, label) in new[]
                 {
                     ("mica", "云母（Mica，默认）"),
                     ("acrylic", "亚克力（Acrylic）"),
                     ("glass", "玻璃（近似 Liquid Glass）"),
                     ("solid", "纯色（Solid，省电）")
                 })
        {
            material.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        }

        material.SelectedIndex = MaterialManager.Normalize(_manager.Config.Material) switch
        {
            "acrylic" => 1,
            "glass" => 2,
            "solid" => 3,
            _ => 0
        };
        material.SelectionChanged += (_, _) =>
        {
            if (material.SelectedItem is ComboBoxItem { Tag: string picked })
            {
                _manager.SetMaterial(picked);
                MaterialManager.Apply(this, RootGrid, picked);
            }
        };

        var zoom = new Slider
        {
            Header = "界面缩放",
            Minimum = 1.0,
            Maximum = 2.0,
            StepFrequency = 0.1,
            Value = Math.Clamp(_manager.Config.UiScale, 1.0, 2.0),
            Width = 320
        };
        var zoomText = new TextBlock
        {
            Text = $"{zoom.Value * 100:0}%",
            FontSize = 12,
            Opacity = 0.75
        };
        zoom.ValueChanged += (_, _) => zoomText.Text = $"{zoom.Value * 100:0}%";

        var apply = new Button
        {
            Content = "应用外观设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        apply.Click += (_, _) =>
        {
            var themeId = palette.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "siphon";
            var modeId = mode.SelectedIndex switch
            {
                1 => "light",
                2 => "dark",
                _ => "system"
            };
            var scale = Math.Clamp(zoom.Value, 1.0, 2.0);

            _manager.SetTheme(themeId, modeId, scale);
            ThemeManager.Apply(RootGrid, themeId, modeId, AccessibilityFont.Combine(scale));
            _applyTheme(themeId, modeId, scale);
            StatusText.Text = $"外观已应用：{ThemeManager.Find(themeId).DisplayName} · {zoomText.Text}";
        };

        var customActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var importTheme = new Button { Content = "导入自定义主题（JSON / Base16 / pywal）…" };
        importTheme.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker();
            foreach (var ext in new[] { ".json", ".yaml", ".yml", ".txt" })
            {
                picker.FileTypeFilter.Add(ext);
            }

            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            try
            {
                var imported = CustomThemeStore.Import(file.Path);
                var themeId = CustomThemeStore.Id;
                var modeId = mode.SelectedIndex switch { 1 => "light", 2 => "dark", _ => "system" };
                var scale = Math.Clamp(zoom.Value, 1.0, 2.0);
                palette.SelectedItem = palette.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => Equals(item.Tag as string, themeId));
                _manager.SetTheme(themeId, modeId, scale);
                ThemeManager.Apply(RootGrid, themeId, modeId, AccessibilityFont.Combine(scale));
                _applyTheme(themeId, modeId, scale);
                StatusText.Text = $"已导入自定义主题：{imported.Name}（{imported.Format}）";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"导入失败：{ex.Message}";
            }
        };

        var removeTheme = new Button { Content = "移除自定义主题" };
        removeTheme.Click += (_, _) =>
        {
            CustomThemeStore.Remove();
            var themeId = "siphon";
            var modeId = mode.SelectedIndex switch { 1 => "light", 2 => "dark", _ => "system" };
            var scale = Math.Clamp(zoom.Value, 1.0, 2.0);
            palette.SelectedItem = palette.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag as string, themeId));
            _manager.SetTheme(themeId, modeId, scale);
            ThemeManager.Apply(RootGrid, themeId, modeId, AccessibilityFont.Combine(scale));
            _applyTheme(themeId, modeId, scale);
            StatusText.Text = "已移除自定义主题，恢复 Siphon 默认配色";
        };
        customActions.Children.Add(importTheme);
        customActions.Children.Add(removeTheme);

        // E6：92 个 TSV 语言目录（含英文回退），选择后立即切换 FlowDirection 并持久化。
        var locale = Localization.Shared;
        var language = new ComboBox { Width = 260, Header = "界面语言（含 RTL）" };
        foreach (var catalog in locale.Catalogs)
        {
            language.Items.Add(new ComboBoxItem
            {
                Content = $"{catalog.Name} ({catalog.Language})",
                Tag = catalog.Language
            });
        }

        language.SelectedItem = language.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag as string, locale.Current));
        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedItem is not ComboBoxItem { Tag: string code })
            {
                return;
            }

            locale.SetLanguage(code);
            locale.SaveLanguage();
            RootGrid.FlowDirection = locale.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            StatusText.Text = $"界面语言：{locale.Current}{(locale.IsRtl ? "（RTL）" : "")}";
        };

        PagePanel.Children.Add(Card(mode, palette, material, zoom, zoomText, apply, customActions, language));

        BuildDynamicFontCard(mode, palette, zoom);
    }

    // ------------------------------------------------------------------
    // D10：区域与语言——独立页（外观页也保留语言切换）；RTL 预览与方向状态一目了然
    // ------------------------------------------------------------------

    private void BuildRegionalPage()
    {
        AddHeader("区域与语言", "92 个 TSV 语言目录（对齐 macOS MDMI18n）；切换立即生效并持久化到 localization.json。");

        var locale = Localization.Shared;

        var language = new ComboBox { Width = 260, Header = "界面语言" };
        foreach (var code in locale.Languages)
        {
            language.Items.Add(new ComboBoxItem { Content = code, Tag = code });
        }

        language.SelectedItem = language.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, locale.Current, StringComparison.OrdinalIgnoreCase));

        var rtlPreview = new TextBlock
        {
            Text = "RTL 预览 Sample · المعاينة — 0123456789",
            FontSize = 14,
            Padding = new Thickness(10, 6, 10, 6)
        };
        var rtlCard = new Border
        {
            Child = rtlPreview,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1)
        };

        var directionText = new TextBlock { FontSize = 12, Opacity = 0.8 };
        var refreshDirection = new Action(() =>
        {
            var rtl = locale.IsRtl;
            rtlCard.FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            directionText.Text = $"当前语言 {locale.Current} · 布局方向 {(rtl ? "RightToLeft（从右到左）" : "LeftToRight")} · 目录 {locale.Languages.Count} 个";
        });
        refreshDirection();

        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedItem is ComboBoxItem { Tag: string code })
            {
                locale.SetLanguage(code);
                locale.SaveLanguage();
                refreshDirection();
                StatusText.Text = $"界面语言已切换：{locale.Current}{(locale.IsRtl ? "（RTL）" : "")}";
            }
        };

        PagePanel.Children.Add(Card(
            language,
            Field("方向预览", rtlCard, "切换 RTL 语言（如 ar、he、fa）时整窗布局随之镜像。"),
            directionText,
            InfoLine("界面缩放（50%–200%）与动态字号在「外观」页调整，两者与语言独立组合。"),
            InfoLine("缺失键会回退英文基线；翻译文件与 macOS 共享同一份 manifest.tsv。")));
    }

    // ------------------------------------------------------------------
    // H14：RSS 订阅——源管理 + 标题正则 + 每次上限；「立即检查」真实入队
    // ------------------------------------------------------------------

    private void BuildRssPage()
    {
        AddHeader("RSS 订阅", "订阅源每 15 分钟自动轮询；新条目按标题正则过滤后入队，任务备注标记 RSS 来源。");

        var feeds = RssFeedStore.Load();
        var feedList = new ListView { Height = 240, SelectionMode = ListViewSelectionMode.Single };
        var statusText = new TextBlock { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };

        var nameBox = new TextBox { Header = "名称", Width = 200 };
        var urlBox = new TextBox { Header = "订阅地址", Width = 320 };
        var patternBox = new TextBox { Header = "标题正则（可空=全部）", Width = 240 };
        var maxBox = new NumberBox { Header = "每次上限", Width = 100, Value = 5, Minimum = 1, Maximum = 50 };
        var subfolderBox = new TextBox { Header = "子目录（可空=用名称）", Width = 200 };

        void RefreshList()
        {
            feedList.Items.Clear();
            foreach (var feed in RssFeedStore.Load())
            {
                var summary = $"{(feed.Enabled ? "☑" : "☐")} {feed.Name}  ·  已入队 {feed.TotalAdded}" +
                              (feed.LastError is null ? "" : $"  ·  上次错误：{feed.LastError}");
                feedList.Items.Add(new ComboBoxItem { Content = summary, Tag = feed });
            }
        }

        RefreshList();

        var addButton = new Button { Content = "添加订阅" };
        addButton.Click += (_, _) =>
        {
            var name = nameBox.Text.Trim();
            var url = urlBox.Text.Trim();
            if (name.Length == 0 || url.Length == 0)
            {
                statusText.Text = "名称与订阅地址不能为空。";
                return;
            }

            var feeds2 = RssFeedStore.Load();
            feeds2.Add(new RssFeed
            {
                Name = name,
                Url = url,
                Pattern = patternBox.Text.Trim(),
                MaxPerCheck = (int)Math.Clamp(maxBox.Value, 1, 50),
                Subdirectory = subfolderBox.Text.Trim()
            });
            RssFeedStore.Save(feeds2);
            nameBox.Text = urlBox.Text = patternBox.Text = subfolderBox.Text = "";
            RefreshList();
            statusText.Text = $"已添加订阅「{name}」；下个轮询周期或手动检查时生效。";
        };

        var removeButton = new Button { Content = "移除选中" };
        removeButton.Click += (_, _) =>
        {
            if (feedList.SelectedItem is not ComboBoxItem { Tag: RssFeed feed })
            {
                statusText.Text = "请先在列表中选择一个订阅源。";
                return;
            }

            var feeds2 = RssFeedStore.Load();
            feeds2.RemoveAll(candidate => string.Equals(candidate.Id, feed.Id, StringComparison.Ordinal));
            RssFeedStore.Save(feeds2);
            RefreshList();
            statusText.Text = $"已移除「{feed.Name}」。";
        };

        var toggleButton = new Button { Content = "启用/停用选中" };
        toggleButton.Click += (_, _) =>
        {
            if (feedList.SelectedItem is not ComboBoxItem { Tag: RssFeed feed })
            {
                statusText.Text = "请先在列表中选择一个订阅源。";
                return;
            }

            var feeds2 = RssFeedStore.Load();
            var target = feeds2.FirstOrDefault(candidate => string.Equals(candidate.Id, feed.Id, StringComparison.Ordinal));
            if (target is not null)
            {
                target.Enabled = !target.Enabled;
                RssFeedStore.Save(feeds2);
                RefreshList();
                statusText.Text = $"「{target.Name}」已{(target.Enabled ? "启用" : "停用")}。";
            }
        };

        var checkButton = new Button { Content = "立即检查全部" };
        checkButton.Click += async (_, _) =>
        {
            checkButton.IsEnabled = false;
            statusText.Text = "正在检查订阅源…";
            try
            {
                var added = await RssService.ManagerProvider()?.CheckAllAsync(force: true)!;
                RefreshList();
                statusText.Text = added > 0 ? $"检查完成：新增 {added} 个任务。" : "检查完成：没有新的匹配条目。";
            }
            catch (Exception ex)
            {
                statusText.Text = "检查失败：" + (ex.InnerException?.Message ?? ex.Message);
            }
            finally
            {
                checkButton.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            Field("新订阅源", nameBox),
            Field("", urlBox),
            Field("", patternBox),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Children = { maxBox, subfolderBox, addButton }
            },
            InfoLine("正则可用 (?<ep>\\d+) 提取集数；非法正则会按普通关键字匹配。")));

        PagePanel.Children.Add(Card(
            Field("订阅源列表", feedList),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { checkButton, toggleButton, removeButton }
            },
            statusText,
            InfoLine("入队的任务保存在订阅源的子目录下，备注以 RSS:名称 标记；已见条目不会重复入队。")));
    }

    // ------------------------------------------------------------------
    // E10：动态字号（跟随系统 / 独立微调），与界面缩放组合生效
    // ------------------------------------------------------------------

    private void BuildDynamicFontCard(RadioButtons mode, ComboBox palette, Slider zoom)
    {
        // 打开页面时刷新系统文本缩放，保证展示的是当前系统值。
        AccessibilityFont.RefreshSystemScale();

        var follow = new ToggleSwitch
        {
            Header = "跟随系统动态字号（Windows 设置 → 辅助功能 → 文本大小）",
            IsOn = AccessibilityFont.FollowSystem,
            OnContent = "跟随系统",
            OffContent = "使用下面的微调值"
        };

        var overrideSlider = new Slider
        {
            Header = "独立字号微调",
            Minimum = 1.0,
            Maximum = 2.0,
            StepFrequency = 0.05,
            Value = AccessibilityFont.OverrideScale,
            Width = 320
        };
        var overrideText = new TextBlock
        {
            Text = $"{overrideSlider.Value * 100:0}%",
            FontSize = 12,
            Opacity = 0.75
        };
        overrideSlider.ValueChanged += (_, _) => overrideText.Text = $"{overrideSlider.Value * 100:0}%";

        var systemLine = InfoLine($"系统文本缩放当前值：{AccessibilityFont.SystemTextScale * 100:0}%；" +
                                  "变化会实时应用（UISettings.TextScaleFactorChanged）。");

        var apply = new Button
        {
            Content = "应用动态字号",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        apply.Click += (_, _) =>
        {
            AccessibilityFont.FollowSystem = follow.IsOn;
            AccessibilityFont.OverrideScale = Math.Clamp(overrideSlider.Value, 1.0, 2.0);

            // 重新走 ApplyThemeSelection：组合缩放 = UiScale × 动态字号。
            var themeId = palette.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : _manager.Config.ThemeId;
            var modeId = mode.SelectedIndex switch { 1 => "light", 2 => "dark", _ => "system" };
            var scale = Math.Clamp(zoom.Value, 1.0, 2.0);
            // 先写进同一份 Config，再由 SetTheme 内部的 Config.Save() 一并落盘到 config.json。
            AccessibilityFont.SaveTo(_manager.Config);
            _manager.SetTheme(themeId, modeId, scale);
            _applyTheme(themeId, modeId, scale);

            StatusText.Text = follow.IsOn
                ? $"动态字号：跟随系统（{AccessibilityFont.SystemTextScale * 100:0}%）× 界面缩放（已写入 config.json）"
                : $"动态字号：独立微调 {AccessibilityFont.OverrideScale * 100:0}% × 界面缩放（已写入 config.json）";
        };

        PagePanel.Children.Add(Card(follow, overrideSlider, overrideText, apply, systemLine));
    }

    // ------------------------------------------------------------------
    // 5. 通知
    // ------------------------------------------------------------------

    private void BuildNotificationsPage()
    {
        AddHeader("通知", "托盘气泡、四事件音效（C9）与后台剪贴板监听（C13）均真实生效。");

        var toggle = new ToggleSwitch
        {
            Header = "下载完成 / 失败气泡",
            IsOn = _manager.Config.NotificationsEnabled
        };
        toggle.Toggled += (_, _) =>
        {
            _manager.SetNotificationsEnabled(toggle.IsOn);
            StatusText.Text = toggle.IsOn ? "已开启下载气泡通知" : "已关闭下载气泡通知";
        };

        PagePanel.Children.Add(Card(toggle));

        var webhookUrl = new TextBox
        {
            Text = _manager.Config.WebhookUrl,
            PlaceholderText = "https://example.com/siphon-hook"
        };
        var webhookSecret = new PasswordBox
        {
            Password = _manager.Config.WebhookSecret,
            PlaceholderText = "HMAC-SHA256 密钥（可选）"
        };
        var onComplete = new CheckBox
        {
            Content = "任务完成时发送",
            IsChecked = _manager.Config.WebhookOnComplete
        };
        var onError = new CheckBox
        {
            Content = "任务失败时发送",
            IsChecked = _manager.Config.WebhookOnError
        };
        var webhookResult = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = string.IsNullOrWhiteSpace(_manager.Config.WebhookUrl) ? "Webhook 未启用" : "Webhook 已配置"
        };

        var saveWebhook = new Button
        {
            Content = "保存 Webhook",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        saveWebhook.Click += (_, _) =>
        {
            _manager.SetWebhook(webhookUrl.Text.Trim(), webhookSecret.Password,
                onComplete.IsChecked == true, onError.IsChecked == true);
            webhookResult.Text = string.IsNullOrWhiteSpace(webhookUrl.Text) ? "Webhook 未启用" : "Webhook 已保存";
            StatusText.Text = "Webhook 设置已保存";
        };

        var testWebhook = new Button { Content = "发送测试事件" };
        testWebhook.Click += async (_, _) =>
        {
            var result = await _manager.SendTestWebhookAsync(webhookUrl.Text.Trim(), webhookSecret.Password);
            webhookResult.Text = result.Ok
                ? $"测试成功：HTTP {result.StatusCode}"
                : $"测试失败：{(result.Blocked ? "目标被 SSRF 防护拒绝 · " : "")}{result.Error}";
            StatusText.Text = result.Ok ? "Webhook 测试事件已送达" : "Webhook 测试失败";
        };

        PagePanel.Children.Add(Card(
            Field("Webhook 地址", webhookUrl, "仅允许 http/https 公网地址；环回、私网、链路本地目标会被拒绝（C12）。"),
            Field("签名密钥", webhookSecret, "请求体签名放在 X-Siphon-Signature: sha256=<hex>。"),
            onComplete,
            onError,
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { saveWebhook, testWebhook }
            },
            webhookResult));

        // ------------------------------------------------------------------
        // C9：四套事件音效
        // ------------------------------------------------------------------

        var soundsToggle = new ToggleSwitch
        {
            Header = "启用事件音效（未配置 .wav 或关闭时使用可区分的系统提示音）",
            IsOn = _manager.Config.EventSoundsEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        soundsToggle.Toggled += (_, _) =>
        {
            _manager.Config.EventSoundsEnabled = soundsToggle.IsOn;
            SaveConfig();
            StatusText.Text = soundsToggle.IsOn ? "已启用事件音效" : "已停用事件音效（回退系统提示音）";
        };

        var soundRows = new StackPanel { Spacing = 10 };
        foreach (var key in EventSoundPlayer.Keys)
        {
            var box = new TextBox
            {
                Width = 330,
                Text = _manager.Config.EventSounds.TryGetValue(key, out var saved) ? saved : "",
                PlaceholderText = "wav 文件完整路径，留空用系统提示音"
            };

            var browse = new Button { Content = "选择…" };
            browse.Click += async (_, _) =>
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".wav");
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(this));
                var file = await picker.PickSingleFileAsync();
                if (file is not null)
                {
                    box.Text = file.Path;
                    _manager.Config.EventSounds[key] = file.Path;
                    SaveConfig();
                    StatusText.Text = $"{EventSoundPlayer.DisplayName(key)} 音效已保存";
                }
            };

            var test = new Button { Content = "测试" };
            test.Click += (_, _) =>
            {
                StatusText.Text = $"{EventSoundPlayer.DisplayName(key)}：{EventSoundPlayer.Test(key, box.Text.Trim())}";
            };

            var saveRow = new Button
            {
                Content = "保存",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };
            saveRow.Click += (_, _) =>
            {
                _manager.Config.EventSounds[key] = box.Text.Trim();
                SaveConfig();
                StatusText.Text = $"{EventSoundPlayer.DisplayName(key)} 音效路径已保存";
            };

            // D9：逐事件独立开关（对齐 macOS TaskPolicy 的 SoundEvent 逐事件开关）。
            var enabledRow = new CheckBox
            {
                Content = "启用",
                IsChecked = !_manager.Config.EventSoundsDisabled.Contains(key, StringComparer.OrdinalIgnoreCase),
                VerticalAlignment = VerticalAlignment.Center
            };
            enabledRow.Click += (_, _) =>
            {
                var list = _manager.Config.EventSoundsDisabled;
                if (enabledRow.IsChecked == true)
                {
                    list.RemoveAll(item => string.Equals(item, key, StringComparison.OrdinalIgnoreCase));
                }
                else if (!list.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(key);
                }

                SaveConfig();
                StatusText.Text = enabledRow.IsChecked == true
                    ? $"{EventSoundPlayer.DisplayName(key)} 音效已启用"
                    : $"{EventSoundPlayer.DisplayName(key)} 音效已单独关闭";
            };

            soundRows.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = EventSoundPlayer.DisplayName(key),
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Width = 92
                    },
                    enabledRow,
                    box,
                    browse,
                    test,
                    saveRow
                }
            });
        }

        PagePanel.Children.Add(Card(
            soundsToggle,
            soundRows,
            InfoLine("触发点：任务完成、任务失败、全部队列完成、应用启动；每个事件可单独关闭（关闭后回退系统提示音）；播放失败会自动回退系统提示音。")));

        // ------------------------------------------------------------------
        // C13：后台剪贴板监听
        // ------------------------------------------------------------------

        var clipToggle = new ToggleSwitch
        {
            Header = "后台剪贴板监听（每 1.5 秒检测链接变化）",
            IsOn = _manager.Config.ClipboardMonitorEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var clipAutoAdd = new CheckBox
        {
            Content = "自动添加发现的链接（关闭时仅弹托盘提示）",
            IsChecked = _manager.Config.ClipboardAutoAdd
        };
        var clipApply = new Button
        {
            Content = "应用剪贴板监听设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        clipApply.Click += (_, _) =>
        {
            _manager.Config.ClipboardMonitorEnabled = clipToggle.IsOn;
            _manager.Config.ClipboardAutoAdd = clipAutoAdd.IsChecked == true;
            SaveConfig();
            StatusText.Text = clipToggle.IsOn
                ? (clipAutoAdd.IsChecked == true ? "剪贴板监听已开启：发现链接将自动添加" : "剪贴板监听已开启：发现链接将弹托盘提示")
                : "剪贴板监听已关闭";
        };

        PagePanel.Children.Add(Card(
            clipToggle,
            clipAutoAdd,
            clipApply,
            InfoLine("识别 http/https/ftp/sftp/magnet 链接；主窗口关闭时监听随之停止。")));
    }

    // ------------------------------------------------------------------
    // 6. 完成动作
    // ------------------------------------------------------------------

    private void BuildActionsPage()
    {
        AddHeader("完成动作", "打开 / 退出 / 睡眠 / 关机均真实生效；关机为 30 秒延迟，可 shutdown /a 取消。");

        var action = new ComboBox { Width = 260 };
        action.Items.Add(new ComboBoxItem { Content = "无操作", Tag = "none" });
        action.Items.Add(new ComboBoxItem { Content = "打开下载的文件", Tag = "openFile" });
        action.Items.Add(new ComboBoxItem { Content = "打开所在文件夹", Tag = "openFolder" });
        action.Items.Add(new ComboBoxItem { Content = "完成后退出 Siphon", Tag = "exit" });
        action.Items.Add(new ComboBoxItem { Content = "完成后睡眠（10 秒倒计时确认）", Tag = "sleep" });
        action.Items.Add(new ComboBoxItem { Content = "完成后休眠（10 秒倒计时确认）", Tag = "hibernate" });
        action.Items.Add(new ComboBoxItem { Content = "完成后挂断拨号/VPN（J6）", Tag = "disconnect" });
        action.Items.Add(new ComboBoxItem { Content = "完成后关机（倒计时 + 30 秒延迟）", Tag = "shutdown" });
        action.SelectedIndex = _manager.Config.CompletionAction switch
        {
            "openFile" => 1,
            "openFolder" => 2,
            "exit" => 3,
            "sleep" => 4,
            "hibernate" => 5,
            "disconnect" => 6,
            "shutdown" => 7,
            _ => 0
        };

        var sound = new CheckBox
        {
            Content = "完成时播放系统提示音",
            IsChecked = _manager.Config.CompletionSound
        };

        var apply = new Button { Content = "应用完成动作", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            if (action.SelectedItem is ComboBoxItem { Tag: string tag })
            {
                _manager.SetCompletionAction(tag);
            }

            _manager.SetCompletionSound(sound.IsChecked == true);
            StatusText.Text = "完成动作已保存";
        };

        PagePanel.Children.Add(Card(
            Field("完成后的动作", action, "睡眠使用 PowrProf SetSuspendState；关机执行 shutdown /s /t 30，运行 shutdown /a 可取消。"),
            sound,
            apply,
            InfoLine("提示音使用系统 MessageBeep；退出动作会在所有任务结束后生效。"),
            InfoLine(SystemIntegration.IsElevated
                ? "F10 权限：当前已提权（管理员），睡眠/关机通常不受限制。"
                : "F10 权限：当前为标准用户；睡眠/关机会先尝试启用 SeShutdownPrivilege，若被组策略禁用则会在提示中给出具体错误码。")));
    }

    // ------------------------------------------------------------------
    // 7. 调度器
    // ------------------------------------------------------------------

    private void BuildSchedulerPage()
    {
        AddHeader("调度器", "C10：每日时间窗口、一次性开始或启动时启动队列；判定由后台每秒执行，唤醒后会补判定。");

        var enable = new ToggleSwitch
        {
            Header = "启用调度器",
            IsOn = _manager.Config.SchedulerEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };

        var mode = new ComboBox { Width = 240 };
        mode.Items.Add(new ComboBoxItem { Content = "每日时间窗口", Tag = "daily" });
        mode.Items.Add(new ComboBoxItem { Content = "一次性开始", Tag = "once" });
        mode.Items.Add(new ComboBoxItem { Content = "启动时开始队列", Tag = "startup" });
        mode.SelectedIndex = _manager.Config.SchedulerMode switch
        {
            "once" => 1,
            "startup" => 2,
            _ => 0
        };

        var startBox = new TextBox { Text = _manager.Config.SchedulerStartTime, PlaceholderText = "01:00" };
        var stopBox = new TextBox { Text = _manager.Config.SchedulerStopTime, PlaceholderText = "07:00" };
        var onceBox = new TextBox
        {
            Text = _manager.Config.SchedulerOnceAt,
            PlaceholderText = "2026-12-06 01:00"
        };

        var stateLine = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = SchedulerSummary()
        };

        var apply = new Button
        {
            Content = "应用调度器设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        apply.Click += (_, _) =>
        {
            var selectedMode = mode.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "daily";
            _manager.SetScheduler(enable.IsOn, selectedMode, startBox.Text.Trim(),
                stopBox.Text.Trim(), onceBox.Text.Trim());
            stateLine.Text = SchedulerSummary();
            StatusText.Text = enable.IsOn ? "调度器设置已保存" : "调度器已关闭，队列状态保持不变";
        };

        PagePanel.Children.Add(Card(
            enable,
            Field("调度模式", mode),
            Field("每日开始时间", startBox, "HH:mm；可与停止时间跨午夜（例如 22:00–06:00）。"),
            Field("每日停止时间", stopBox),
            Field("一次性开始时间", onceBox, "仅“一次性开始”模式使用，格式 yyyy-MM-dd HH:mm。"),
            apply,
            stateLine));

        var startNow = new Button { Content = "立即启动队列" };
        startNow.Click += (_, _) =>
        {
            _manager.StartQueue();
            stateLine.Text = SchedulerSummary();
            StatusText.Text = "队列已启动（手动）";
        };
        var stopNow = new Button { Content = "立即停止队列", Margin = new Thickness(8, 0, 0, 0) };
        stopNow.Click += (_, _) =>
        {
            _manager.StopQueue();
            stateLine.Text = SchedulerSummary();
            StatusText.Text = "队列已停止（手动）";
        };

        PagePanel.Children.Add(Card(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { startNow, stopNow }
            },
            InfoLine("手动启停不会改变调度器配置；每日窗口内手动停止后不会在同一次窗口内被重新启动。")));

        // C10：失败自动重试。后端 SetAutoRetry 早已就绪，此前没有任何界面入口。
        var retryToggle = new ToggleSwitch
        {
            Header = "下载失败自动重试（仅传输类错误）",
            IsOn = _manager.Config.AutoRetryEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var retryMax = new NumberBox
        {
            Minimum = 1,
            Maximum = 20,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = _manager.Config.AutoRetryMax,
            Width = 140
        };
        var retryDelay = new NumberBox
        {
            Minimum = 0,
            Maximum = 600,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = _manager.Config.AutoRetryDelaySeconds,
            Width = 140
        };
        var applyRetry = new Button
        {
            Content = "应用重试设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyRetry.Click += (_, _) =>
        {
            _manager.SetAutoRetry(
                retryToggle.IsOn,
                double.IsNaN(retryMax.Value) ? 3 : (int)retryMax.Value,
                double.IsNaN(retryDelay.Value) ? 15 : (int)retryDelay.Value);
            StatusText.Text = retryToggle.IsOn
                ? $"自动重试已开启：最多 {(int)retryMax.Value} 次，每次间隔 {(int)retryDelay.Value} 秒"
                : "自动重试已关闭";
        };

        PagePanel.Children.Add(Card(
            retryToggle,
            Field("最大重试次数", retryMax),
            Field("每次重试前等待（秒）", retryDelay),
            applyRetry,
            InfoLine("404 / 403 / 证书错误等非传输类错误不会重试；片段续传失败会从断点继续。")));
    }

    private string SchedulerSummary()
    {
        var status = _manager.GetAutomationStatus();
        return $"队列：{(status.QueueRunning ? "运行中" : "已停止")}\n" +
               $"调度器：{(status.SchedulerEnabled ? status.SchedulerMode : "已关闭")}\n" +
               $"状态：{status.SchedulerState}\n" +
               $"下一次：{(string.IsNullOrWhiteSpace(status.SchedulerNextEvent) ? "—" : status.SchedulerNextEvent)}\n" +
               $"本地时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}";
    }

    // ------------------------------------------------------------------
    // 8. 浏览器扩展
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // 8. 文件类型（对齐 macOS 文件类型页）
    // ------------------------------------------------------------------

    /// <summary>
    /// 与 macOS 文件类型页同一份分组目录：标签网格按「文件到底是什么」分组，
    /// 而不是把 60 多个扩展名挤成一行空格分隔文本。
    /// </summary>
    private static readonly (string Title, string[] Types)[] CaptureCatalog =
    {
        ("压缩包", new[] { "ZIP", "RAR", "7Z", "TAR", "GZ", "BZ2", "XZ", "TGZ", "TBZ2", "LZ", "LZMA" }),
        ("文档与电子书", new[]
        {
            "PDF", "DOC", "DOCX", "XLS", "XLSX", "PPT", "PPTX", "ODT", "ODS", "ODP", "RTF",
            "EPUB", "MOBI", "AZW", "AZW3", "DJVU"
        }),
        ("安装包与镜像", new[]
        {
            "EXE", "MSI", "DMG", "PKG", "DEB", "RPM", "APK", "IPA", "APPIMAGE",
            "ISO", "IMG", "VMDK", "VDI", "VHD"
        }),
        ("音视频", new[]
        {
            "MP3", "M4A", "AAC", "FLAC", "OGG", "WAV", "WMA", "OPUS", "AIFF", "APE",
            "MP4", "M4V", "MKV", "WEBM", "AVI", "MOV", "FLV", "WMV",
            "MPG", "MPEG", "3GP", "3G2", "TS", "M2TS", "VOB", "OGV"
        }),
        ("其他", new[] { "TORRENT", "GGUF", "SAFETENSORS", "ONNX", "GLB", "STL", "OBJ", "FBX" })
    };

    private static string[] CaptureCanonical => CaptureCatalog.SelectMany(group => group.Types).ToArray();

    static OptionsWindow()
    {
        // 设置页目录与 /rules 握手返回的默认白名单必须完全一致，否则用户在界面里
        // 看到的「全部接管」和扩展实际拿到的白名单会不一致。
        var catalog = CaptureCanonical;
        var wire = BrowserCaptureTypes.Default;
        if (!catalog.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(wire.OrderBy(t => t, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "CaptureCatalog 与 BrowserCaptureTypes.Default 不一致，请同步两处类型表。");
        }
    }

    private static string NormalizeType(string value)
        => (value ?? "").Trim().TrimStart('.', '。').ToUpperInvariant();

    private void BuildFileTypesPage()
    {
        AddHeader("文件类型", "这里决定哪些下载会自动交给 Siphon。改动立即生效，不需要重启浏览器。");

        // 白名单为空表示不限制，等价于「全部接管」；这与扩展握手读到的语义一致。
        var configured = _manager.Config.CaptureExtensions;
        var enabled = new HashSet<string>(
            configured.Count == 0 ? CaptureCanonical : configured.Select(NormalizeType),
            StringComparer.OrdinalIgnoreCase);
        var repainters = new List<Action>();

        var status = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };

        void RefreshStatus()
        {
            var current = _manager.Config.CaptureExtensions;
            status.Text = current.Count == 0
                ? $"未设置白名单：{CaptureCanonical.Length} 种类型全部接管。"
                : enabled.Count == 0
                    ? "白名单为空即不限制；取消勾选不会关闭接管，只会缩小范围。"
                    : $"已接管 {enabled.Count} 种类型。";
        }

        List<string> CurrentExtensions()
        {
            var known = CaptureCanonical.Where(enabled.Contains).ToList();
            if (known.Count == CaptureCanonical.Length && enabled.Count == known.Count)
            {
                return new List<string>();
            }

            var extras = enabled.Except(CaptureCanonical, StringComparer.OrdinalIgnoreCase)
                .OrderBy(type => type, StringComparer.OrdinalIgnoreCase);
            return known.Concat(extras).ToList();
        }

        void Persist()
        {
            _manager.SetCaptureRules(CurrentExtensions(), null, _manager.Config.CaptureMinSize);
            RefreshStatus();
        }

        Button MakeChip(string type)
        {
            var check = new FontIcon { Glyph = "\uE73E", FontSize = 9 };
            var label = new TextBlock
            {
                Text = type,
                FontSize = 12,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas")
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            row.Children.Add(check);
            row.Children.Add(label);

            var chip = new Button
            {
                Content = row,
                Padding = new Thickness(8, 3, 8, 3),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1)
            };

            void Paint()
            {
                var on = enabled.Contains(type);
                check.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                chip.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
                    on ? "SiphonAccentSoftBrush" : "SiphonSurfaceAltBrush"];
                chip.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
                    on ? "SiphonAccentBrush" : "SiphonBorderBrush"];
                chip.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
                    on ? "SiphonAccentBrush" : "SiphonTextSecondaryBrush"];
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                    chip, $"{type}：{(on ? "已接管，点击取消" : "未接管，点击加入")}");
            }

            chip.Click += (_, _) =>
            {
                if (!enabled.Remove(type))
                {
                    enabled.Add(type);
                }

                Persist();
                Paint();
            };

            Paint();
            repainters.Add(Paint);
            return chip;
        }

        var groups = new StackPanel { Spacing = 10 };
        foreach (var group in CaptureCatalog)
        {
            var flow = new ChipFlowPanel();
            foreach (var type in group.Types)
            {
                flow.Children.Add(MakeChip(type));
            }

            var block = new StackPanel { Spacing = 6 };
            block.Children.Add(new TextBlock
            {
                Text = group.Title,
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Opacity = 0.75
            });
            block.Children.Add(flow);
            groups.Children.Add(block);
        }

        // 用户自定义的类型（不在内置目录里）单独一组，保持可撤销。
        var extrasFlow = new ChipFlowPanel();
        var extrasSection = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        extrasSection.Children.Add(new TextBlock
        {
            Text = "自定义",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = 0.75
        });
        extrasSection.Children.Add(extrasFlow);
        groups.Children.Add(extrasSection);

        void ShowExtras()
        {
            var extras = enabled.Except(CaptureCanonical, StringComparer.OrdinalIgnoreCase)
                .OrderBy(type => type, StringComparer.OrdinalIgnoreCase)
                .ToList();
            extrasFlow.Children.Clear();
            foreach (var type in extras)
            {
                extrasFlow.Children.Add(MakeChip(type));
            }

            extrasSection.Visibility = extras.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        var newType = new TextBox { PlaceholderText = "添加类型，例如 ISO", Width = 200 };
        var addType = new Button { Content = "添加" };
        void AddType()
        {
            var type = NormalizeType(newType.Text);
            if (type.Length == 0 || type.Contains(' '))
            {
                return;
            }

            enabled.Add(type);
            newType.Text = "";
            Persist();
            ShowExtras();
            foreach (var repaint in repainters)
            {
                repaint();
            }
        }

        addType.Click += (_, _) => AddType();
        newType.KeyDown += (_, e) =>
        {
            if (e.Key == global::Windows.System.VirtualKey.Enter)
            {
                AddType();
                e.Handled = true;
            }
        };

        var allOn = new Button { Content = "全部接管" };
        allOn.Click += (_, _) =>
        {
            enabled.Clear();
            foreach (var type in CaptureCanonical)
            {
                enabled.Add(type);
            }

            Persist();
            ShowExtras();
            foreach (var repaint in repainters)
            {
                repaint();
            }
        };

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        toolbar.Children.Add(allOn);
        toolbar.Children.Add(newType);
        toolbar.Children.Add(addType);

        RefreshStatus();
        ShowExtras();

        PagePanel.Children.Add(Card(
            status,
            toolbar,
            groups,
            InfoLine("点标签切换是否接管；白名单为空时等于不限制。扩展读取 /rules 握手，改完无需重启浏览器。")));

        // 排除站点与最小体积：与 macOS 同一页维护，扩展页不再重复。
        var sitesBox = new TextBox
        {
            AcceptsReturn = true,
            Height = 96,
            TextWrapping = TextWrapping.Wrap,
            Text = string.Join(Environment.NewLine, _manager.Config.ExcludedSites),
            PlaceholderText = "每行一个域名后缀，例如 example.com"
        };
        var minBox = new NumberBox
        {
            Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = Math.Max(0, _manager.Config.CaptureMinSize) / 1024.0,
            Width = 160
        };
        var applyRules = new Button
        {
            Content = "应用接管规则",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyRules.Click += (_, _) =>
        {
            var sites = sitesBox.Text
                .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(site => site.Trim())
                .Where(site => site.Length > 0)
                .ToList();
            var bytes = double.IsNaN(minBox.Value) ? 0 : (long)Math.Max(0, minBox.Value) * 1024;
            _manager.SetCaptureRules(CurrentExtensions(), sites, bytes);
            RefreshStatus();
            StatusText.Text = $"接管规则已保存：{_manager.Config.CaptureExtensions.Count} 种类型 · "
                              + $"{_manager.Config.ExcludedSites.Count} 个排除站点 · "
                              + $"{bytes / 1024} KB 起";
        };

        PagePanel.Children.Add(Card(
            new TextBlock { Text = "排除站点", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            sitesBox,
            Field("最小体积（KB，0 表示不限制）", minBox),
            applyRules,
            InfoLine("命中排除站点时网关返回 403 site_excluded，扩展不会把下载交过来。")));
    }

    // ------------------------------------------------------------------
    // 网盘解锁（Debrid / C20 · I1）
    // ------------------------------------------------------------------

    private void BuildDebridPage()
    {
        AddHeader("网盘解锁（Debrid）",
            "保存 API Key 后可查询账户状态；开启自动解锁后，磁力任务开始时会先用网盘换成直链再下载。" +
            "Key 保存在 %LOCALAPPDATA%\\Siphon\\debrid-keys.json（仅当前用户可读写）。");

        var autoToggle = new ToggleSwitch
        {
            Header = "磁力任务自动解锁（I1）",
            IsOn = _manager.Config.DebridAutoUnlock,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var applyToggle = new Button { Content = "应用" };
        applyToggle.Click += (_, _) =>
        {
            _manager.SetDebridAutoUnlock(autoToggle.IsOn);
            StatusText.Text = autoToggle.IsOn ? "已开启磁力自动解锁" : "已关闭磁力自动解锁";
        };

        PagePanel.Children.Add(Card(autoToggle, applyToggle,
            InfoLine("对每个已配置 Key 的提供商依次尝试，第一个成功即采纳；" +
                     "全部失败或未配置 Key 时按原磁力链接继续，不会阻塞任务。")));

        var service = new DebridService();
        foreach (var provider in DebridService.Providers)
        {
            var keyBox = new PasswordBox
            {
                PlaceholderText = $"粘贴 {provider.DisplayName} 的 API Key"
            };
            var saved = DebridService.ReadKey(provider.Id);
            if (!string.IsNullOrWhiteSpace(saved))
            {
                keyBox.Password = saved;
            }

            var hint = InfoLine(saved is null ? "未配置 Key" : "已保存 Key");
            var save = new Button { Content = "保存" };
            var remove = new Button { Content = "删除" };
            var test = new Button
            {
                Content = "测试账户",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };

            save.Click += (_, _) =>
            {
                try
                {
                    service.SetKey(provider.Id, keyBox.Password.Trim());
                    hint.Text = "已保存 Key";
                    StatusText.Text = $"{provider.DisplayName} Key 已保存";
                }
                catch (Exception ex)
                {
                    hint.Text = "保存失败：" + ex.Message;
                }
            };
            remove.Click += (_, _) =>
            {
                try
                {
                    var ok = service.RemoveKey(provider.Id);
                    if (ok)
                    {
                        keyBox.Password = "";
                    }

                    hint.Text = ok ? "已删除 Key" : "本来就没有保存 Key";
                    StatusText.Text = $"{provider.DisplayName} Key 已删除";
                }
                catch (Exception ex)
                {
                    hint.Text = "删除失败：" + ex.Message;
                }
            };
            test.Click += async (_, _) =>
            {
                test.IsEnabled = false;
                hint.Text = "正在查询账户状态…";
                try
                {
                    var account = await service.StatusAsync(provider.Id, null, CancellationToken.None);
                    hint.Text = $"账户 {account.Username} · {(account.IsPremium ? "Premium" : "免费")}" +
                                (string.IsNullOrWhiteSpace(account.Expires) ? "" : $" · 到期 {account.Expires}");
                    StatusText.Text = $"{provider.DisplayName} 账户查询成功";
                }
                catch (Exception ex)
                {
                    hint.Text = "查询失败：" + ex.Message;
                }
                finally
                {
                    test.IsEnabled = true;
                }
            };

            PagePanel.Children.Add(Card(
                new TextBlock
                {
                    Text = provider.DisplayName,
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                },
                Field("API Key", keyBox, $"注册 / 获取 Key：{provider.SignupUrl}"),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, remove, test } },
                hint));
        }

        // I3：各家 torrents / transfers 列表。
        var transfersProvider = new ComboBox { Width = 220 };
        foreach (var provider in DebridService.Providers)
        {
            transfersProvider.Items.Add(new ComboBoxItem { Content = provider.DisplayName, Tag = provider.Id });
        }

        transfersProvider.SelectedIndex = 0;
        var transfersList = new ListView { Height = 220 };
        var transfersStatus = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var refreshTransfers = new Button { Content = "刷新列表" };
        refreshTransfers.Click += async (_, _) =>
        {
            refreshTransfers.IsEnabled = false;
            transfersList.Items.Clear();
            transfersStatus.Text = "正在获取…";
            try
            {
                var providerId = transfersProvider.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "";
                var node = await service.ListAsync(providerId, null, CancellationToken.None);
                if (node is not JsonArray array || array.Count == 0)
                {
                    transfersStatus.Text = "该账户当前没有任何种子 / transfer。";
                    return;
                }

                foreach (var item in array.OfType<JsonObject>())
                {
                    var name = item["filename"]?.ToString() ?? item["name"]?.ToString()
                        ?? item["title"]?.ToString() ?? "(未命名)";
                    var progress = item["progress"]?.ToString() ?? item["percent"]?.ToString() ?? "";
                    var state = item["status"]?.ToString() ?? "";
                    transfersList.Items.Add(new ComboBoxItem
                    {
                        Content = $"{name}{(progress.Length > 0 ? $"  ·  {progress}%" : "")}" +
                                  (state.Length > 0 ? $"  ·  {state}" : "")
                    });
                }

                transfersStatus.Text = $"共 {array.Count} 项（仅展示，管理请在对应服务商网页操作）。";
            }
            catch (Exception ex)
            {
                transfersStatus.Text = "获取失败：" + ex.Message;
            }
            finally
            {
                refreshTransfers.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            Field("查看账户任务", transfersProvider),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { refreshTransfers } },
            transfersList,
            transfersStatus,
            InfoLine("字段按服务商返回格式自动适配（filename/name/title、progress、status）；没有 Key 或未生效时会明确报错。")));
    }

    // ------------------------------------------------------------------
    // 归档（D11）
    // ------------------------------------------------------------------

    private void BuildArchivesPage()
    {
        AddHeader("归档",
            "zip / tar / 7z / rar 的解压、校验与修复。zip 与 tar 用内置实现；" +
            "7z 与 rar 需要 7z.exe（留空则从 PATH 与 Program Files 自动查找）。");

        var autoToggle = new ToggleSwitch
        {
            Header = "下载完成后自动解压（D11）",
            IsOn = _manager.Config.AutoExtractArchives,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var passwordBox = new TextBox
        {
            Text = _manager.Config.ArchivePassword,
            PlaceholderText = "归档密码（无密码可留空）"
        };
        var sevenZipBox = new TextBox
        {
            Text = _manager.Config.SevenZipPath,
            PlaceholderText = "7z.exe 路径，留空自动查找"
        };
        var apply = new Button
        {
            Content = "应用设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        apply.Click += (_, _) =>
        {
            _manager.SetArchiveSettings(autoToggle.IsOn, passwordBox.Text, sevenZipBox.Text.Trim());
            StatusText.Text = "归档设置已保存并生效";
        };

        var sevenZip = ArchiveManager.Resolve7z();
        PagePanel.Children.Add(Card(
            autoToggle,
            Field("归档密码", passwordBox),
            Field("7z 路径", sevenZipBox),
            apply,
            InfoLine(sevenZip is null
                ? "未找到 7z.exe：7z / rar 解压与校验会明确报错。"
                : $"检测到 7z：{sevenZip}"),
            InfoLine("自动解压会把归档解压到同名子目录（例如 pack.7z → pack\\）；失败只记日志，不影响任务状态。")));

        // ---------------- 归档工具：校验 / 解压 / 修复 ----------------
        var pathBox = new TextBox { PlaceholderText = "归档完整路径，例如 D:\\Downloads\\pack.7z" };
        var toolPassword = new TextBox { PlaceholderText = "归档密码（可留空）" };
        var toolStatus = InfoLine("");

        async Task<string?> ToolTargetAsync()
        {
            var path = pathBox.Text.Trim();
            if (path.Length == 0 || !File.Exists(path))
            {
                toolStatus.Text = "文件不存在，请先填写完整路径。";
                return null;
            }

            return path;
        }

        var testButton = new Button { Content = "校验完整性" };
        testButton.Click += async (_, _) =>
        {
            var path = await ToolTargetAsync();
            if (path is null)
            {
                return;
            }

            testButton.IsEnabled = false;
            toolStatus.Text = "正在校验…";
            try
            {
                var report = await ArchiveManager.TestAsync(path,
                    string.IsNullOrWhiteSpace(toolPassword.Text) ? null : toolPassword.Text);
                toolStatus.Text = report.Ok
                    ? $"校验通过：{report.Passed.Count} 项全部完好。"
                    : $"校验失败：{report.Errors.Count} 项损坏 —— " + string.Join("; ", report.Errors.Take(3));
            }
            catch (Exception ex)
            {
                toolStatus.Text = "校验出错：" + ex.Message;
            }
            finally
            {
                testButton.IsEnabled = true;
            }
        };

        var extractButton = new Button { Content = "解压到同名子目录" };
        extractButton.Click += async (_, _) =>
        {
            var path = await ToolTargetAsync();
            if (path is null)
            {
                return;
            }

            extractButton.IsEnabled = false;
            toolStatus.Text = "正在解压…";
            try
            {
                var output = Path.Combine(
                    Path.GetDirectoryName(path) ?? ".",
                    ArchiveManager.OutputDirectoryName(path));
                var written = await ArchiveManager.ExtractAsync(path, output,
                    string.IsNullOrWhiteSpace(toolPassword.Text) ? null : toolPassword.Text);
                toolStatus.Text = $"已解压 {written.Count} 个文件到 {output}";
            }
            catch (Exception ex)
            {
                toolStatus.Text = "解压失败：" + ex.Message;
            }
            finally
            {
                extractButton.IsEnabled = true;
            }
        };

        var repairButton = new Button { Content = "修复归档" };
        repairButton.Click += async (_, _) =>
        {
            var path = await ToolTargetAsync();
            if (path is null)
            {
                return;
            }

            repairButton.IsEnabled = false;
            toolStatus.Text = "正在修复…";
            try
            {
                var output = Path.Combine(
                    Path.GetDirectoryName(path) ?? ".",
                    Path.GetFileNameWithoutExtension(path) + ".repair");
                var destination = await ArchiveManager.RepairAsync(path, output,
                    string.IsNullOrWhiteSpace(toolPassword.Text) ? null : toolPassword.Text);
                toolStatus.Text = $"已重建完好归档：{destination}";
            }
            catch (Exception ex)
            {
                toolStatus.Text = "修复失败：" + ex.Message;
            }
            finally
            {
                repairButton.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            new TextBlock
            {
                Text = "归档工具",
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            },
            Field("归档路径", pathBox),
            Field("密码", toolPassword),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { testButton, extractButton, repairButton }
            },
            toolStatus));
    }

    // ------------------------------------------------------------------
    // 站点登录（D7）
    // ------------------------------------------------------------------

    private void BuildSitesPage()
    {
        AddHeader("站点登录",
            "为需要 HTTP Basic 认证的站点保存凭据。下载请求命中主机时自动附加 Authorization 头" +
            "（原生引擎逐请求附带，aria2 任务通过 http-user / http-passwd 下发）。" +
            "存储在 %LOCALAPPDATA%\\Siphon\\site-logins.json（仅当前用户可读写）。");

        var hostBox = new TextBox { PlaceholderText = "例如 example.com 或 *.example.com" };
        var userBox = new TextBox { PlaceholderText = "用户名" };
        var passBox = new PasswordBox { PlaceholderText = "密码" };
        var listPanel = new StackPanel { Spacing = 6 };
        var listStatus = InfoLine("");

        void RefreshList()
        {
            listPanel.Children.Clear();
            var logins = SiteLogins.All();
            if (logins.Count == 0)
            {
                listPanel.Children.Add(InfoLine("还没有保存任何站点登录。"));
                return;
            }

            foreach (var login in logins)
            {
                var remove = new Button { Content = "删除", FontSize = 11 };
                var host = login.Host;
                remove.Click += (_, _) =>
                {
                    SiteLogins.Remove(host);
                    StatusText.Text = $"已删除站点登录：{host}";
                    RefreshList();
                };

                listPanel.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"{login.Host} · {login.Username}" +
                                   (string.IsNullOrEmpty(login.Password) ? "（无密码）" : ""),
                            FontSize = 12,
                            VerticalAlignment = VerticalAlignment.Center
                        },
                        remove
                    }
                });
            }
        }

        var add = new Button
        {
            Content = "保存登录",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        add.Click += (_, _) =>
        {
            try
            {
                var normalized = SiteLogins.Set(hostBox.Text, userBox.Text.Trim(), passBox.Password);
                StatusText.Text = $"已保存站点登录：{normalized}";
                hostBox.Text = "";
                userBox.Text = "";
                passBox.Password = "";
            }
            catch (Exception ex)
            {
                StatusText.Text = "保存失败：" + ex.Message;
                return;
            }

            RefreshList();
        };

        PagePanel.Children.Add(Card(
            Field("主机", hostBox, "支持 *.example.com 通配子域。"),
            Field("用户名", userBox),
            Field("密码", passBox),
            add,
            listPanel,
            InfoLine("下一次下载请求即生效（凭据表按文件修改时间自动刷新），无需重启应用。")));

        RefreshList();
    }

    private void BuildBrowserPage()
    {
        AddHeader("浏览器扩展", "本地网关与 Click'n'Load 2 均只监听回环地址；扩展本体位于 windows/browser-extension。");

        var cnlToggle = new ToggleSwitch
        {
            Header = "Click'n'Load 2 接收端（127.0.0.1:9666）",
            IsOn = _manager.Config.ClickNLoadEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var passwordBox = new TextBox
        {
            Text = _manager.Config.ClickNLoadPassword,
            PlaceholderText = "解密口令"
        };
        var cnlStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = ClickNLoadServer.Current is null
                ? "接收端未启动"
                : $"接收端运行中 · 端口 {ClickNLoadServer.Current.Port}"
        };

        var applyCnl = new Button
        {
            Content = "应用 Click'n'Load 设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyCnl.Click += (_, _) =>
        {
            _manager.SetClickNLoad(cnlToggle.IsOn, passwordBox.Text.Trim());
            var server = ClickNLoadServer.Current;
            try
            {
                if (cnlToggle.IsOn)
                {
                    server ??= new ClickNLoadServer(_manager);
                    if (!server.IsRunning)
                    {
                        server.Start();
                    }
                }
                else if (server is not null && server.IsRunning)
                {
                    server.Stop();
                }

                cnlStatus.Text = cnlToggle.IsOn
                    ? $"接收端运行中 · 端口 {server?.Port ?? 9666}"
                    : "接收端已停止";
                StatusText.Text = "Click'n'Load 设置已保存";
            }
            catch (Exception ex)
            {
                cnlStatus.Text = $"启动失败：{ex.Message}";
                StatusText.Text = "Click'n'Load 启动失败";
            }
        };

        var nmStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Text = NativeMessagingRegistrar.Describe() + Environment.NewLine + Environment.NewLine +
                   BrowserExtensionInstaller.Describe()
        };

        var reregister = new Button { Content = "重新注册浏览器接管" };
        reregister.Click += (_, _) =>
        {
            NativeMessagingRegistrar.EnsureRegistered();
            var changed = BrowserExtensionInstaller.Prepare();
            nmStatus.Text = NativeMessagingRegistrar.Describe() + Environment.NewLine + Environment.NewLine +
                            BrowserExtensionInstaller.Describe();
            StatusText.Text = changed.Count > 0
                ? "已重新注册；扩展目录有更新，请在浏览器扩展页点一次「重新加载」"
                : "已重新注册浏览器接管";
        };

        var openExtensionFolder = new Button { Content = "打开扩展目录" };
        openExtensionFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(BrowserExtensionInstaller.ChromiumDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe",
                    $"\"{BrowserExtensionInstaller.ChromiumDirectory}\""));
                StatusText.Text = "已打开扩展目录";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"打开扩展目录失败：{ex.Message}";
            }
        };

        var copyExtensionPath = new Button { Content = "复制扩展目录路径" };
        copyExtensionPath.Click += (_, _) =>
        {
            try
            {
                var package = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(BrowserExtensionInstaller.ChromiumDirectory);
                global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                StatusText.Text = "已复制扩展目录路径";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"复制失败：{ex.Message}";
            }
        };

        PagePanel.Children.Add(Card(
            InfoLine("网关端口：127.0.0.1:17801（Bearer 令牌）"),
            InfoLine($"令牌文件：{SiphonPaths.TokenFile}"),
            InfoLine($"Native Messaging 目录：{SiphonPaths.NativeMessagingDir}"),
            nmStatus,
            InfoLine("安装扩展：Chrome / Edge 打开扩展页 → 开启「开发者模式」→「加载已解压的扩展程序」→ 选上面的扩展目录；" +
                     "Firefox 打开 about:debugging → 临时载入附加组件 → 选 Firefox 目录或 .xpi。"),
            reregister,
            openExtensionFolder,
            copyExtensionPath));


        PagePanel.Children.Add(Card(
            cnlToggle,
            Field("Click'n'Load 口令", passwordBox,
                "AES-128-CBC；密钥 = SHA256(口令) 前 16 字节，IV = 密钥。兼容旧实现时会再尝试 MD5(口令)。"),
            applyCnl,
            cnlStatus,
            InfoLine("扩展侧：与 macOS 共用 macos/Resources/BrowserExtension（Manifest V3，含 downloads 接管、Native Messaging、媒体嗅探）。"),
            InfoLine("未加密的明文 POST 会被拒绝；跨站页面不知道口令就无法注入任务。")));
    }

    // ------------------------------------------------------------------
    // 8b. 远程控制（G08）
    // ------------------------------------------------------------------

    private void BuildRemotePage()
    {
        AddHeader("远程控制",
            "在 LAN 内用浏览器控制 Siphon（D11）。自签证书 + 8 位配对码；配对成功后签发 Bearer 令牌。");

        var server = RemoteControlServer.Shared;
        var status = server.Status;

        // 已在运行时跟随实际端口，避免「页面显示 17803、实际跑在 18000」的错觉。
        var initialPort = RemoteControlServer.DefaultPort;
        if (status.Running && Uri.TryCreate(status.Url, UriKind.Absolute, out var runningUri))
        {
            initialPort = runningUri.Port;
        }

        var portBox = new NumberBox
        {
            Minimum = 1024,
            Maximum = 65535,
            Value = initialPort,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 140
        };

        var stateText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var urlText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true };
        var pairText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            IsTextSelectionEnabled = true,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        var fingerText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, IsTextSelectionEnabled = true };

        var deviceList = new StackPanel { Spacing = 6 };

        void Refresh()
        {
            var current = server.Status;
            stateText.Text = current.Running
                ? $"运行中：{current.Url}"
                : "未启动。开启后仅监听局域网，配对码 5 分钟内有效。";
            urlText.Text = current.Running ? current.Url : "";
            var devices = server.Devices;
            deviceList.Children.Clear();
            if (devices.Count == 0)
            {
                deviceList.Children.Add(InfoLine("还没有已配对设备。"));
            }
            else
            {
                foreach (var device in devices)
                {
                    var remove = new Button { Content = "吊销", FontSize = 11 };
                    var id = device.Id;
                    remove.Click += (_, _) =>
                    {
                        var removed = server.RevokeDevices(id);
                        StatusText.Text = removed > 0 ? "已吊销该设备" : "设备已不在列表中";
                        Refresh();
                    };

                    deviceList.Children.Add(new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = $"{device.Name}（{device.PairedAt}）",
                                FontSize = 12,
                                VerticalAlignment = VerticalAlignment.Center
                            },
                            remove
                        }
                    });
                }
            }

            pairText.Text = current.Running && !string.IsNullOrEmpty(current.PairCode)
                ? $"配对码（5 分钟内有效）：{current.PairCode}"
                : current.Running
                    ? "配对码已过期，点「重新生成配对码」。"
                    : "";
            fingerText.Text = current.Fingerprint.Length > 0 ? $"证书指纹：{current.Fingerprint}" : "";
        }

        var toggle = new ToggleSwitch { Header = "启用远程控制", IsOn = status.Running };
        toggle.Toggled += async (_, _) =>
        {
            try
            {
                if (toggle.IsOn)
                {
                    server.RegisterManager(_manager);
                    var value = double.IsNaN(portBox.Value) ? RemoteControlServer.DefaultPort : (int)portBox.Value;
                    var started = await server.StartAsync(value);
                    StatusText.Text = $"远程控制已启动：{started.Url}";
                }
                else
                {
                    await server.StopAsync();
                    StatusText.Text = "远程控制已停止";
                }
            }
            catch (Exception ex)
            {
                toggle.IsOn = server.Status.Running;
                StatusText.Text = $"远程控制失败：{ex.Message}";
            }

            Refresh();
        };

        var regenerate = new Button { Content = "重新生成配对码" };
        regenerate.Click += (_, _) =>
        {
            if (!server.Status.Running)
            {
                StatusText.Text = "先启用远程控制";
                return;
            }

            var code = server.BeginPairing();
            StatusText.Text = $"新配对码：{code}（5 分钟有效）";
            Refresh();
        };

        var openInBrowser = new Button { Content = "在浏览器打开" };
        openInBrowser.Click += (_, _) =>
        {
            var url = server.Status.Url;
            if (string.IsNullOrEmpty(url))
            {
                StatusText.Text = "先启用远程控制";
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                StatusText.Text = $"打开失败：{ex.Message}";
            }
        };

        var revokeAll = new Button { Content = "吊销全部设备" };
        revokeAll.Click += (_, _) =>
        {
            var removed = server.RevokeDevices();
            StatusText.Text = removed > 0 ? $"已吊销 {removed} 台设备" : "没有可吊销的设备";
            Refresh();
        };

        PagePanel.Children.Add(Card(
            toggle,
            Field("端口", portBox),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { regenerate, openInBrowser, revokeAll }
            },
            stateText,
            urlText,
            pairText,
            fingerText));

        PagePanel.Children.Add(Card(
            new TextBlock { Text = "已配对设备", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            deviceList,
            InfoLine("令牌保存在 paired.json（仅当前用户可读）；吊销后该设备的请求立即 401。")));

        PagePanel.Children.Add(Card(
            InfoLine("自签证书首次访问时浏览器会警告「不安全」，这是预期的：接受后即受指纹保护。"),
            InfoLine("远程控制台与本地 REST 共用同一套任务操作，不额外开放端口。"),
            InfoLine("也可以用 CLI 启动：siphon feature remote-start --port 17803")));

        Refresh();
    }

    // ------------------------------------------------------------------
    // 8c. 插件（G13）
    // ------------------------------------------------------------------

    private void BuildPluginsPage()
    {
        AddHeader("插件",
            "Node.js 子进程插件（D13）。插件放在 plugins 目录，清单声明权限；调用走 stdio JSON-RPC。");

        var host = new PluginHost(_manager);
        var list = new StackPanel { Spacing = 10 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

        void Refresh()
        {
            list.Children.Clear();
            IReadOnlyList<PluginInfo> plugins;
            try
            {
                plugins = host.Reload();
            }
            catch (Exception ex)
            {
                list.Children.Add(InfoLine($"读取插件失败：{ex.Message}"));
                return;
            }

            if (plugins.Count == 0)
            {
                list.Children.Add(InfoLine("plugins 目录里还没有插件。"));
                return;
            }

            foreach (var plugin in plugins)
            {
                var enable = new ToggleSwitch { IsOn = plugin.Enabled, OnContent = "启用", OffContent = "禁用" };
                var name = plugin.Name;
                enable.Toggled += (_, _) =>
                {
                    try
                    {
                        host.SetEnabled(name, enable.IsOn);
                        StatusText.Text = $"插件「{name}」已{(enable.IsOn ? "启用" : "禁用")}";
                    }
                    catch (Exception ex)
                    {
                        StatusText.Text = $"切换失败：{ex.Message}";
                    }
                };

                list.Children.Add(new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"{plugin.Name} {plugin.Version}",
                            FontSize = 13,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                        },
                        new TextBlock
                        {
                            Text = $"入口 {plugin.Entry} · 权限 {plugin.Permissions}",
                            FontSize = 11,
                            Opacity = 0.7
                        },
                        plugin.Error.Length > 0
                            ? new TextBlock
                            {
                                Text = $"错误：{plugin.Error}",
                                FontSize = 11,
                                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SiphonErrorBrush"],
                                TextWrapping = TextWrapping.Wrap
                            }
                            : new TextBlock { Text = "", FontSize = 1 },
                        enable
                    }
                });
            }
        }

        var reload = new Button { Content = "重新加载插件" };
        reload.Click += (_, _) =>
        {
            Refresh();
            StatusText.Text = $"已重新加载 {host.List().Count} 个插件";
        };

        var openFolder = new Button { Content = "打开插件目录" };
        openFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(host.PluginsDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{host.PluginsDirectory}\""));
            }
            catch (Exception ex)
            {
                StatusText.Text = $"打开失败：{ex.Message}";
            }
        };

        PagePanel.Children.Add(Card(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { reload, openFolder }
            },
            list,
            status,
            InfoLine($"插件目录：{host.PluginsDirectory}"),
            InfoLine("权限白名单：log / config.get / tasks.list / http.get；未知权限在加载时直接拒绝。"),
            InfoLine("需要 Node.js：找不到 node 时加载会报错而不是静默跳过。")));

        Refresh();
    }


    // ------------------------------------------------------------------
    // 9. 本地接口
    // ------------------------------------------------------------------

    private void BuildApiPage()
    {
        AddHeader("本地接口", "回环地址 + Bearer 令牌；令牌文件已收紧为仅当前用户可读。");

        var token = LocalAuthToken.Current();
        var masked = MaskToken(token);
        var tokenText = new TextBlock
        {
            Text = masked,
            FontSize = 12,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap
        };

        var reveal = new Button { Content = "显示令牌" };
        reveal.Click += (_, _) =>
        {
            _tokenRevealed = !_tokenRevealed;
            tokenText.Text = _tokenRevealed ? token : MaskToken(token);
            reveal.Content = _tokenRevealed ? "隐藏令牌" : "显示令牌";
        };

        var rotate = new Button { Content = "重新生成令牌" };
        rotate.Click += (_, _) =>
        {
            var next = LocalAuthToken.Rotate();
            token = next;
            tokenText.Text = _tokenRevealed ? next : MaskToken(next);
            StatusText.Text = "本地接口令牌已轮换；浏览器扩展需要重新读取令牌";
        };

        PagePanel.Children.Add(Card(
            InfoLine("GET /ping 无需鉴权；其余端点需要 Authorization: Bearer <token>。"),
            InfoLine("绑定：127.0.0.1:17801（仅回环，校验 Host 防 DNS rebinding）"),
            InfoLine("MCP Server：http://127.0.0.1:17802/mcp（JSON-RPC，同一令牌；GET /mcp/card 查看服务器卡片）"),
            Field("当前令牌", tokenText),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { reveal, rotate }
            }));
    }

    private static string MaskToken(string token) =>
        token.Length <= 12 ? new string('•', token.Length) : $"{token[..8]}…{new string('•', 12)}";

    // ------------------------------------------------------------------
    // 10. 命令行
    // ------------------------------------------------------------------

    private void BuildCliPage()
    {
        AddHeader("命令行", "CLI 与 UI / REST 共用同一份任务状态；会自动读取本地令牌。");

        var cliPath = FindCli();
        if (cliPath is null)
        {
            PagePanel.Children.Add(Card(InfoLine("未找到 Siphon.Cli.exe；请先构建 windows/src/Siphon.Cli。")));
        }
        else
        {
            PagePanel.Children.Add(Card(InfoLine($"CLI 路径：{cliPath}")));
        }

        PagePanel.Children.Add(Card(
            InfoLine("siphon add \"https://example.com/file.zip\" --name file.zip"),
            InfoLine("siphon list"),
            InfoLine("siphon status"),
            InfoLine("siphon pause <id> / siphon resume <id>"),
            InfoLine("siphon config / siphon config-set speedLimit 1M"),
            InfoLine("siphon schema"),
            InfoLine("退出码：0 成功 / 1 用法错误 / 2 未找到 / 3 服务端拒绝 / 4 鉴权失败")));

        PagePanel.Children.Add(Card(
            InfoLine("siphon torrents / torrent-info / torrent-select / torrent-rename / torrent-recheck / torrent-seed"),
            InfoLine("siphon video-info <url>（yt-dlp -J 解析标题、时长、可选格式）"),
            InfoLine("siphon feature <能力名> · siphon features list（网络绑定、代理、远程控制、端口映射、插件、DNS、镜像健康度等）"),
            InfoLine("siphon config / config-set speedLimit 1M · siphon schema · siphon theme-import <theme.json>"),
            InfoLine("退出码：0 成功 / 1 用法错误 / 2 未找到 / 3 服务端拒绝 / 4 鉴权失败")));
    }

    private static string? FindCli()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Siphon.Cli.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "Siphon.Cli", "bin", "Debug", "net8.0", "Siphon.Cli.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "Siphon.Cli", "bin", "Release", "net8.0", "Siphon.Cli.exe"))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    // ------------------------------------------------------------------
    // 11. 代理与 DNS
    // ------------------------------------------------------------------

    private void BuildProxyPage()
    {
        AddHeader("代理与 DNS",
            "全局代理支持直连、系统代理与手动 HTTP / SOCKS5；规则按域名或 URL 覆盖全局，PAC 与 WPAD 会自动求值。" +
            "所有设置写入 config.json，对之后添加的任务立即生效。");

        var config = _manager.Config;
        var currentMode = ProxyModeExtensions.Parse(config.ProxyMode);

        // ---------------- 手动代理字段（模式为「手动」时可编辑） ----------------
        var manualType = new ComboBox { Width = 150 };
        manualType.Items.Add(new ComboBoxItem { Content = "HTTP / HTTPS", Tag = "http" });
        manualType.Items.Add(new ComboBoxItem { Content = "SOCKS5", Tag = "socks" });

        var hostBox = new TextBox { Width = 220, PlaceholderText = "127.0.0.1" };
        var portBox = new NumberBox
        {
            Width = 110,
            Minimum = 1,
            Maximum = 65535,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = 8080
        };
        var userBox = new TextBox { Width = 150, PlaceholderText = "用户名（可选）" };
        var passBox = new PasswordBox { Width = 150, PlaceholderText = "口令（可选）" };
        var bypassBox = new TextBox
        {
            Text = config.ProxyBypass,
            PlaceholderText = "<local>;*.internal.example.com;10.*"
        };

        var scheme = "http";
        var initialHost = "";
        var initialPort = 8080;
        var initialUser = "";
        var initialPass = "";
        if (Uri.TryCreate(config.ProxyUrl, UriKind.Absolute, out var savedProxy))
        {
            scheme = savedProxy.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? "socks" : "http";
            initialHost = savedProxy.Host;
            if (!savedProxy.IsDefaultPort)
            {
                initialPort = savedProxy.Port;
            }

            if (!string.IsNullOrEmpty(savedProxy.UserInfo))
            {
                var split = savedProxy.UserInfo.IndexOf(':');
                initialUser = split < 0 ? savedProxy.UserInfo : savedProxy.UserInfo[..split];
                initialPass = split < 0 ? "" : savedProxy.UserInfo[(split + 1)..];
            }
        }

        manualType.SelectedIndex = scheme == "socks" ? 1 : 0;
        hostBox.Text = initialHost;
        portBox.Value = initialPort;
        userBox.Text = Uri.UnescapeDataString(initialUser);
        passBox.Password = Uri.UnescapeDataString(initialPass);

        var manualPanel = new StackPanel { Spacing = 10 };
        manualPanel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                Field("类型", manualType),
                Field("主机", hostBox),
                Field("端口", portBox)
            }
        });
        manualPanel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                Field("用户名", userBox, "留空表示代理不需要认证"),
                Field("口令", passBox)
            }
        });
        manualPanel.Children.Add(Field("绕过列表", bypassBox,
            "分号或逗号分隔；<local> 表示无点号的内网主机，支持 * 与 ? 通配符。对系统代理与手动代理都生效。"));

        // ---------------- 模式选择 ----------------
        var modeCombo = new ComboBox { Width = 260 };
        modeCombo.Items.Add(new ComboBoxItem { Content = "直连（不使用代理）", Tag = "direct" });
        modeCombo.Items.Add(new ComboBoxItem { Content = "使用系统代理（含 PAC / WPAD）", Tag = "system" });
        modeCombo.Items.Add(new ComboBoxItem { Content = "手动代理（HTTP / SOCKS5）", Tag = "manual" });
        modeCombo.SelectedIndex = currentMode switch
        {
            ProxyMode.System => 1,
            ProxyMode.Manual => 2,
            _ => 0
        };

        var applyStatus = InfoLine("");
        void SyncManualEnabled()
        {
            var isManual = modeCombo.SelectedItem is ComboBoxItem { Tag: "manual" };
            manualPanel.Opacity = isManual ? 1 : 0.5;
            manualPanel.IsHitTestVisible = isManual;
        }

        SyncManualEnabled();
        modeCombo.SelectionChanged += (_, _) => SyncManualEnabled();

        var apply = new Button { Content = "应用代理设置", HorizontalAlignment = HorizontalAlignment.Left };
        apply.Click += (_, _) =>
        {
            var modeId = modeCombo.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "direct";
            var manualUrl = "";
            if (modeId == "manual")
            {
                var typeId = manualType.SelectedItem is ComboBoxItem { Tag: string typeTag } ? typeTag : "http";
                var host = hostBox.Text.Trim();
                var port = double.IsNaN(portBox.Value) ? 0 : (int)portBox.Value;
                if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
                {
                    applyStatus.Text = "手动代理需要填写主机与有效端口（1–65535）。";
                    return;
                }

                var auth = string.IsNullOrWhiteSpace(userBox.Text)
                    ? ""
                    : $"{Uri.EscapeDataString(userBox.Text.Trim())}:{Uri.EscapeDataString(passBox.Password)}@";
                manualUrl = $"{(typeId == "socks" ? "socks5" : "http")}://{auth}{host}:{port}";
            }

            var normalized = _manager.SetProxy(modeId, manualUrl, bypassBox.Text);
            _settingsSaved?.Invoke();
            applyStatus.Text = modeId == "manual" && normalized is null
                ? "已保存，但代理地址无法识别，请检查主机与端口。"
                : "已保存到 config.json — " + GlobalProxy.Current.Describe();
        };

        PagePanel.Children.Add(Card(
            Field("代理模式", modeCombo),
            manualPanel,
            apply,
            applyStatus,
            InfoLine("「使用系统代理」读取 Windows「Internet 选项」的静态代理、PAC 脚本与 WPAD 自动探测，按目标 URL 求值。"),
            InfoLine("SOCKS5 对 HTTP(S) 下载（多段 / 单流 / HLS / DASH 引擎）、curl 与 yt-dlp / gallery-dl 全部生效；" +
                     "aria2 的 BT / 磁力 / Metalink 只支持 HTTP 代理，在 SOCKS5 模式下会明确报错而不是悄悄直连。"),
            InfoLine("代理认证（用户名/口令）会以 Proxy-Authorization 发送；HTTP 与 SOCKS5 都支持。")));

        // ---------------- 系统代理探测 ----------------
        var detectStatus = InfoLine("");
        void RefreshDetect(bool force)
        {
            var info = SystemProxy.Detect(force);
            var lines = new List<string> { info.Summary };
            if (info.Enabled)
            {
                lines.Add($"自动检测（WPAD）：{(info.AutoDetect ? "是" : "否")}");
                lines.Add($"PAC 脚本：{(string.IsNullOrWhiteSpace(info.AutoConfigUrl) ? "无" : info.AutoConfigUrl)}");
                var normalized = SystemProxy.NormalizeProxyServer(info.ProxyServer);
                lines.Add($"代理服务器：{(string.IsNullOrWhiteSpace(info.ProxyServer) ? "无" : info.ProxyServer)}" +
                          (normalized is null ? "" : $"（归一化 {normalized}）"));
                lines.Add($"绕过列表：{(string.IsNullOrWhiteSpace(info.Bypass) ? "无" : info.Bypass)}");
            }

            if (info.Error is not null)
            {
                lines.Add("错误：" + info.Error);
            }

            lines.Add($"来源：{info.Source}；探测时间 {DateTime.Now:HH:mm:ss}");
            detectStatus.Text = string.Join("\n", lines);
        }

        RefreshDetect(force: false);

        var refreshDetect = new Button { Content = "重新探测" };
        refreshDetect.Click += (_, _) =>
        {
            SystemProxy.Invalidate();
            RefreshDetect(force: true);
        };

        var useDetected = new Button { Content = "填入手动代理", Margin = new Thickness(8, 0, 0, 0) };
        useDetected.Click += (_, _) =>
        {
            var info = SystemProxy.Detect(force: true);
            var normalized = SystemProxy.NormalizeProxyServer(info.ProxyServer);
            if (normalized is null)
            {
                detectStatus.Text = !string.IsNullOrWhiteSpace(info.AutoConfigUrl) || info.AutoDetect
                    ? "系统使用 PAC / 自动检测，无法静态填入手动代理；请把模式设为「使用系统代理」。"
                    : "系统没有可用的静态代理，请先在 Windows「Internet 选项」里配置。";
                return;
            }

            if (Uri.TryCreate(normalized, UriKind.Absolute, out var proxyUri))
            {
                manualType.SelectedIndex = proxyUri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                hostBox.Text = proxyUri.Host;
                portBox.Value = proxyUri.IsDefaultPort ? 8080 : proxyUri.Port;
                userBox.Text = "";
                passBox.Password = "";
                if (!string.IsNullOrWhiteSpace(info.Bypass))
                {
                    bypassBox.Text = info.Bypass;
                }

                modeCombo.SelectedIndex = 2;
                SyncManualEnabled();
                detectStatus.Text = $"已填入 {normalized}；点「应用代理设置」保存。";
            }
        };

        PagePanel.Children.Add(Card(
            detectStatus,
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { refreshDetect, useDetected }
            }));

        // ---------------- 按域名 / URL 的代理规则 ----------------
        var rulesPanel = new StackPanel { Spacing = 4 };
        var ruleStatus = InfoLine("");
        void RefreshRules()
        {
            rulesPanel.Children.Clear();
            IReadOnlyList<ProxyRule> rules;
            try
            {
                rules = ProxyRouter.Shared.Rules;
            }
            catch (Exception ex)
            {
                rulesPanel.Children.Add(InfoLine("读取 proxy-rules.json 失败：" + ex.Message));
                return;
            }

            if (rules.Count == 0)
            {
                rulesPanel.Children.Add(InfoLine("还没有规则；未命中的主机走上面的全局模式。"));
                return;
            }

            foreach (var rule in rules)
            {
                var target = rule.Kind == "direct"
                    ? "直连"
                    : $"{rule.Kind.ToUpperInvariant()} {rule.Host}:{rule.Port}";
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center
                };
                row.Children.Add(new TextBlock
                {
                    Text = $"{rule.Pattern} → {target}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
                var remove = new Button { Content = "删除", FontSize = 12 };
                var pattern = rule.Pattern;
                remove.Click += (_, _) =>
                {
                    ProxyRouter.Shared.RemoveRule(pattern);
                    RefreshRules();
                    ruleStatus.Text = $"已删除规则 {pattern}。";
                };
                row.Children.Add(remove);
                rulesPanel.Children.Add(row);
            }
        }

        RefreshRules();

        var rulePattern = new TextBox { Width = 220, PlaceholderText = "*.example.com 或 https://host/path" };
        var ruleKind = new ComboBox { Width = 110 };
        ruleKind.Items.Add(new ComboBoxItem { Content = "HTTP", Tag = "http" });
        ruleKind.Items.Add(new ComboBoxItem { Content = "SOCKS", Tag = "socks" });
        ruleKind.Items.Add(new ComboBoxItem { Content = "直连", Tag = "direct" });
        ruleKind.SelectedIndex = 0;
        var ruleHost = new TextBox { Width = 160, PlaceholderText = "127.0.0.1" };
        var rulePort = new NumberBox
        {
            Width = 100,
            Minimum = 1,
            Maximum = 65535,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = 8080
        };
        var addRule = new Button { Content = "添加规则" };
        addRule.Click += (_, _) =>
        {
            var pattern = rulePattern.Text.Trim();
            if (string.IsNullOrWhiteSpace(pattern))
            {
                ruleStatus.Text = "规则需要匹配模式（域名或 URL，支持 * 与 ?）。";
                return;
            }

            var kind = ruleKind.SelectedItem is ComboBoxItem { Tag: string kindTag } ? kindTag : "http";
            var host = kind == "direct" ? "" : ruleHost.Text.Trim();
            var port = kind == "direct" ? 0 : (int)(double.IsNaN(rulePort.Value) ? 0 : rulePort.Value);
            if (kind != "direct" && (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535))
            {
                ruleStatus.Text = "HTTP / SOCKS 规则需要主机与有效端口。";
                return;
            }

            try
            {
                ProxyRouter.Shared.AddRule(new ProxyRule(pattern, kind, host, port, 0));
                RefreshRules();
                ruleStatus.Text = $"已添加：{pattern} → {(kind == "direct" ? "直连" : $"{kind.ToUpperInvariant()} {host}:{port}")}";
            }
            catch (Exception ex)
            {
                ruleStatus.Text = "添加失败：" + ex.Message;
            }
        };

        PagePanel.Children.Add(Card(
            InfoLine("规则按优先级匹配完整 URL 或主机名；命中即覆盖全局代理，回环地址永远直连。规则保存在 proxy-rules.json。"),
            rulesPanel,
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    Field("匹配", rulePattern),
                    Field("类型", ruleKind),
                    Field("主机", ruleHost),
                    Field("端口", rulePort)
                }
            },
            addRule,
            ruleStatus));

        // ---------------- 下载解析用的 DNS（G07） ----------------
        var routingMode = new ComboBox { Width = 170 };
        routingMode.Items.Add(new ComboBoxItem { Content = "系统 DNS", Tag = "system" });
        routingMode.Items.Add(new ComboBoxItem { Content = "DoH（HTTPS）", Tag = "doh" });
        routingMode.Items.Add(new ComboBoxItem { Content = "DoT（853）", Tag = "dot" });
        routingMode.SelectedIndex = _manager.Config.DnsMode switch
        {
            "doh" => 1,
            "dot" => 2,
            _ => 0
        };

        var routingEndpoint = new TextBox
        {
            Width = 300,
            Text = _manager.Config.DnsEndpoint,
            PlaceholderText = _manager.Config.DnsMode == "dot"
                ? DnsResolver.DefaultDotEndpoint
                : DnsResolver.DefaultDohEndpoint
        };

        var routingFallback = new ToggleSwitch
        {
            IsOn = _manager.Config.DnsFallbackToSystem,
            OnContent = "失败回退系统 DNS",
            OffContent = "失败直接报错"
        };

        var routingStatus = InfoLine(DnsRouting.Describe());

        routingMode.SelectionChanged += (_, _) =>
        {
            routingEndpoint.PlaceholderText = routingMode.SelectedIndex == 2
                ? DnsResolver.DefaultDotEndpoint
                : DnsResolver.DefaultDohEndpoint;
        };

        var applyRouting = new Button
        {
            Content = "保存并应用",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyRouting.Click += (_, _) =>
        {
            var mode = routingMode.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "system";
            var error = _manager.SetDns(mode, routingEndpoint.Text, routingFallback.IsOn);
            if (error is not null)
            {
                routingStatus.Text = error;
                return;
            }

            routingStatus.Text = DnsRouting.Describe();
            StatusText.Text = "DNS 设置已应用：新建立的连接会按它解析";
        };

        PagePanel.Children.Add(Card(
            Field("下载使用的 DNS", routingMode,
                "非「系统 DNS」时，下载引擎在建立 TCP 前先按 DoH/DoT 解析 A/AAAA，再连 IP。"),
            Field("Endpoint", routingEndpoint, "DoH 填 https:// 地址；DoT 填 host 或 host:853；留空用默认端点。"),
            routingFallback,
            applyRouting,
            routingStatus,
            InfoLine("解析结果缓存 5 分钟；回退开启时，自定义 DNS 解析失败会自动改用系统解析，不会让下载直接失败。")));

        // ---------------- DNS 查询（DoH / DoT） ----------------
        var dnsName = new TextBox { Width = 220, PlaceholderText = "example.com" };
        var dnsType = new ComboBox { Width = 110 };
        dnsType.Items.Add("A（IPv4）");
        dnsType.Items.Add("AAAA（IPv6）");
        dnsType.SelectedIndex = 0;
        var dnsMode = new ComboBox { Width = 150 };
        dnsMode.Items.Add("DoH（HTTPS）");
        dnsMode.Items.Add("DoT（853）");
        dnsMode.SelectedIndex = 0;
        var dnsEndpoint = new TextBox
        {
            Width = 300,
            PlaceholderText = $"留空用默认：{DnsResolver.DefaultDohEndpoint}"
        };
        var dnsResult = InfoLine("");
        var dnsQuery = new Button { Content = "查询" };

        dnsMode.SelectionChanged += (_, _) =>
        {
            dnsEndpoint.PlaceholderText = dnsMode.SelectedIndex == 1
                ? $"留空用默认：{DnsResolver.DefaultDotEndpoint}"
                : $"留空用默认：{DnsResolver.DefaultDohEndpoint}";
        };

        dnsQuery.Click += async (_, _) =>
        {
            var name = dnsName.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                dnsResult.Text = "请输入域名。";
                return;
            }

            dnsQuery.IsEnabled = false;
            dnsResult.Text = "查询中…";
            try
            {
                var type = dnsType.SelectedIndex == 1 ? DnsRecordType.AAAA : DnsRecordType.A;
                var mode = dnsMode.SelectedIndex == 1 ? DnsQueryMode.Dot : DnsQueryMode.Doh;
                var endpoint = string.IsNullOrWhiteSpace(dnsEndpoint.Text) ? null : dnsEndpoint.Text.Trim();
                var answer = await DnsResolver.QueryAsync(name, type, mode, endpoint);
                var lines = new List<string>
                {
                    $"{name}  {type}  共 {answer.Answers.Count} 条应答"
                };
                lines.AddRange(answer.Addresses.Count == 0
                    ? new[] { "没有匹配的地址记录。" }
                    : answer.Addresses.Select(address => "• " + address));
                dnsResult.Text = string.Join("\n", lines);
            }
            catch (Exception ex)
            {
                dnsResult.Text = "查询失败：" + ex.Message;
            }
            finally
            {
                dnsQuery.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children =
                {
                    Field("域名", dnsName),
                    Field("记录", dnsType),
                    Field("协议", dnsMode),
                    Field("Endpoint", dnsEndpoint)
                }
            },
            dnsQuery,
            dnsResult,
            InfoLine("DoH 走 RFC 8484 POST；DoT 走 853 端口 TLS。这条只用于诊断与连通性验证，上面那张卡才是真正生效的解析设置。")));

        // ---------------- 出站网卡绑定（B13） ----------------
        var bindBox = new ComboBox { Width = 420 };
        bindBox.Items.Add(new ComboBoxItem
        {
            Content = "系统默认路由（由操作系统选网卡）",
            Tag = ""
        });

        var interfaces = OutboundBinding.ListInterfaces();
        foreach (var nic in interfaces)
        {
            bindBox.Items.Add(new ComboBoxItem
            {
                Content = $"{nic.Name} · {nic.Address}（{nic.Family}{(nic.IsUp ? "" : "，未连接")}）",
                Tag = nic.Address
            });
        }

        var currentBind = OutboundBinding.Configured;
        bindBox.SelectedIndex = 0;
        if (currentBind.Length > 0)
        {
            for (var i = 1; i < bindBox.Items.Count; i++)
            {
                if (bindBox.Items[i] is ComboBoxItem { Tag: string tag } &&
                    string.Equals(tag, currentBind, StringComparison.OrdinalIgnoreCase))
                {
                    bindBox.SelectedIndex = i;
                    break;
                }
            }
        }

        var bindStatus = InfoLine(OutboundBinding.Describe());
        var probeTarget = new TextBox { Width = 190, Text = "www.microsoft.com:443" };
        var bindApply = new Button { Content = "应用绑定" };
        var bindProbe = new Button { Content = "自检" };

        bindApply.Click += (_, _) =>
        {
            var value = bindBox.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "";
            var error = _manager.SetOutboundInterface(value);
            bindStatus.Text = error ?? OutboundBinding.Describe();
            StatusText.Text = error is null
                ? (value.Length == 0 ? "已恢复系统默认路由" : $"已绑定出站地址 {OutboundBinding.Address}")
                : error;
        };

        bindProbe.Click += async (_, _) =>
        {
            var raw = probeTarget.Text.Trim();
            var host = raw;
            var port = 443;
            var separator = raw.LastIndexOf(':');
            if (separator > 0 &&
                int.TryParse(raw[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort))
            {
                host = raw[..separator];
                port = parsedPort;
            }

            if (host.Length == 0 || port is <= 0 or > 65535)
            {
                bindStatus.Text = "目标格式应为 host:port，例如 www.microsoft.com:443";
                return;
            }

            bindProbe.IsEnabled = false;
            bindStatus.Text = "自检中…";
            try
            {
                var probe = await OutboundBinding.ProbeAsync(host, port, CancellationToken.None);
                bindStatus.Text = probe.Success
                    ? $"自检成功：{probe.Target} 使用本地端点 {probe.LocalEndPoint}（{probe.ElapsedMs:0} ms）"
                    : $"自检失败：{probe.Error}";
                bindStatus.Text += "\n" + OutboundBinding.Describe();
            }
            finally
            {
                bindProbe.IsEnabled = true;
            }
        };

        var nicPanel = new StackPanel { Spacing = 3 };
        try
        {
            foreach (var nic in NetworkInterfaces.Enumerate())
            {
                var addresses = nic.Addresses.Count == 0 ? "无地址" : string.Join(", ", nic.Addresses);
                nicPanel.Children.Add(InfoLine(
                    $"• {nic.Name}（{nic.Description}）— {nic.Status}" + (nic.IsLoopback ? "，回环" : "") + $"；{addresses}"));
            }
        }
        catch (Exception ex)
        {
            nicPanel.Children.Add(InfoLine("枚举网卡失败：" + ex.Message));
        }

        var bindRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bindRow.Children.Add(bindBox);
        bindRow.Children.Add(bindApply);
        bindRow.Children.Add(probeTarget);
        bindRow.Children.Add(bindProbe);

        PagePanel.Children.Add(Card(
            bindRow,
            bindStatus,
            InfoLine("绑定的是一次连接的源地址：多段/单流/流式引擎、aria2（--interface）、curl（--interface）、"
                     + "yt-dlp（--source-address）都会带上它；回环与内网同样遵守。"
                     + "未绑定时完全走系统默认路由，行为与旧版本一致。"),
            nicPanel));

        // ---------------- 主机健康度与镜像故障转移（B14） ----------------
        var mirrorToggle = new ToggleSwitch
        {
            Header = "多镜像故障转移",
            IsOn = _manager.Config.MirrorFailoverEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        var mirrorTimeout = new TextBox
        {
            Width = 90,
            Text = _manager.Config.MirrorAttemptTimeoutSeconds.ToString(CultureInfo.InvariantCulture)
        };
        var mirrorApply = new Button { Content = "保存镜像策略" };
        var mirrorStatus = InfoLine("");
        var healthPanel = new StackPanel { Spacing = 2 };
        var healthSummary = InfoLine("");
        var healthRefresh = new Button { Content = "刷新健康度" };
        var healthReset = new Button { Content = "重置全部" };

        void RefreshHealth()
        {
            healthPanel.Children.Clear();
            IReadOnlyList<HostHealthSnapshot> hosts;
            try
            {
                hosts = HostHealthStore.Shared.List();
            }
            catch (Exception ex)
            {
                healthPanel.Children.Add(InfoLine("读取健康度失败：" + ex.Message));
                healthSummary.Text = "";
                return;
            }

            if (hosts.Count == 0)
            {
                healthPanel.Children.Add(InfoLine("还没有真实传输记录。任务下载成功或失败后，这里会出现按主机聚合的速度与错误率。"));
                healthSummary.Text = "0 个主机";
                return;
            }

            foreach (var host in hosts
                         .OrderByDescending(h => h.Successes + h.Failures)
                         .Take(12))
            {
                var flag = host.InCooldown ? "· 冷却中" : "";
                healthPanel.Children.Add(InfoLine(
                    $"• {host.Host} — 成功 {host.Successes} / 失败 {host.Failures}"
                    + $"，错误率 {host.ErrorRate * 100:0.0}%"
                    + $"，平均 {TaskNaming.FormatBytes((long)host.EwmaBytesPerSecond)}/s {flag}"
                    + (string.IsNullOrWhiteSpace(host.LastError) ? "" : $"\n  最近错误：{host.LastError}")));
            }

            healthSummary.Text = $"{hosts.Count} 个主机"
                                 + (hosts.Any(h => h.InCooldown) ? "，部分处于冷却" : "");
        }

        healthRefresh.Click += (_, _) => RefreshHealth();
        healthReset.Click += (_, _) =>
        {
            HostHealthStore.Shared.Reset(null);
            RefreshHealth();
            StatusText.Text = "已重置主机健康度与冷却状态";
        };
        mirrorApply.Click += (_, _) =>
        {
            var seconds = int.TryParse(mirrorTimeout.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : 30;
            _manager.SetMirrorFailover(mirrorToggle.IsOn, seconds);
            mirrorTimeout.Text = _manager.Config.MirrorAttemptTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            mirrorStatus.Text = _manager.Config.MirrorFailoverEnabled
                ? $"已保存：故障转移开启，单镜像超时 {_manager.Config.MirrorAttemptTimeoutSeconds}s"
                : "已保存：故障转移关闭（有镜像的任务也会直接用主地址）";
        };

        RefreshHealth();

        var mirrorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        mirrorRow.Children.Add(Field("单镜像超时（秒）", mirrorTimeout));
        mirrorRow.Children.Add(mirrorApply);

        var healthRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        healthRow.Children.Add(healthRefresh);
        healthRow.Children.Add(healthReset);

        PagePanel.Children.Add(Card(
            mirrorToggle,
            mirrorRow,
            mirrorStatus,
            InfoLine("有镜像的任务（本地接口 /add 的 mirrors 或 CLI --mirror）会按主机健康度排序后逐个尝试，"
                     + "单个镜像超时或报错就换下一个；全部失败才把最后一次的真实错误交给调度器。"),
            healthRow,
            healthSummary,
            healthPanel));
    }

    // ------------------------------------------------------------------
    // 12. 高级
    // ------------------------------------------------------------------

    private void BuildAdvancedPage()
    {
        AddHeader("高级", "数据目录、运行路径、外部工具、完整性守卫与更新通道。");

        var openData = new Button { Content = "打开数据目录" };
        openData.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SiphonPaths.Root}\""));
            }
            catch
            {
                // 忽略资源管理器启动失败。
            }
        };

        var openLogs = new Button { Content = "打开日志目录", Margin = new Thickness(8, 0, 0, 0) };
        openLogs.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SiphonPaths.LogsDir}\""));
            }
            catch
            {
                // 忽略资源管理器启动失败。
            }
        };

        var watchdog = UiWatchdog.Current;
        var watchdogText = watchdog is null
            ? "未启动"
            : $"{watchdog.Status}；上次心跳 {watchdog.LastBeat:HH:mm:ss}；" +
              $"上次冻结 {(watchdog.LastStall is { } stall ? stall.ToString("yyyy-MM-dd HH:mm:ss") : "无")}";

        PagePanel.Children.Add(Card(
            InfoLine($"数据目录：{SiphonPaths.Root}{(SiphonPaths.IsPortable ? "（便携模式：数据随程序目录走，整目录拷走即迁移）" : "")}"),
            InfoLine($"任务文件：{SiphonPaths.TasksFile}"),
            InfoLine($"配置文件：{SiphonPaths.ConfigFile}"),
            InfoLine($"日志文件：{SiphonLog.FilePath}（2 MB 轮转）"),
            InfoLine($"aria2c：{SiphonPaths.FindAria2() ?? "未找到"}"),
            InfoLine($"任务数量：{_manager.GetSnapshot().Count}"),
            InfoLine($"UI 冻结看门狗（C15）：{watchdogText}"),
            InfoLine("冻结超过 30 秒会写入 logs/siphon.log 与 logs/freeze-*.txt（线程/句柄/IPC 状态，不生成转储）。"),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { openData, openLogs }
            }));

        var ytDlpPath = new TextBox
        {
            Header = "yt-dlp 可执行文件",
            Text = _manager.Config.YtDlpPath,
            PlaceholderText = "留空时在 PATH 中查找，例如 C:\\tools\\yt-dlp.exe"
        };
        var galleryDlPath = new TextBox
        {
            Header = "gallery-dl 可执行文件",
            Text = _manager.Config.GalleryDlPath,
            PlaceholderText = "留空时在 PATH 中查找"
        };
        var toolStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = DescribeTool("yt-dlp", _manager.Config.YtDlpPath) + "\n" +
                   DescribeTool("gallery-dl", _manager.Config.GalleryDlPath)
        };
        var applyTools = new Button
        {
            Content = "保存并检测工具路径",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyTools.Click += (_, _) =>
        {
            _manager.SetExternalTools(ytDlpPath.Text.Trim(), galleryDlPath.Text.Trim());
            toolStatus.Text = DescribeTool("yt-dlp", _manager.Config.YtDlpPath) + "\n" +
                              DescribeTool("gallery-dl", _manager.Config.GalleryDlPath);
            StatusText.Text = "外部工具路径已保存";
        };

        PagePanel.Children.Add(Card(
            ytDlpPath,
            galleryDlPath,
            applyTools,
            toolStatus,
            InfoLine("检测只确认可执行文件存在；添加任务时把 engine 设为 ytdlp / gallery-dl 才会真实调用。"),
            InfoLine("浏览器式 TLS 指纹（反爬重试）：yt-dlp 下载或枚举被 403/429/挑战页拒绝时，自动借本机 yt-dlp 自带的 " +
                     "curl_cffi 桥接（--impersonate）换浏览器指纹重试一次；未安装 yt-dlp 或无桥接时按原始错误上报，不掩盖原因。" +
                     "直链引擎不内置 curl-impersonate（与 macOS 同决策）；用 siphon feature tls-fingerprint 可查询本机桥接状态。")));

        // B15/F3：磁盘守卫、尺寸策略与 sidecar 元数据。三项后端均已消费，此前无界面入口。
        var guardBox = new NumberBox
        {
            Minimum = 0,
            Maximum = 1024 * 1024,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Value = _manager.Config.MinFreeDiskBytes / (1024.0 * 1024.0),
            Width = 160
        };
        var sizePolicy = new ComboBox { Width = 200 };
        sizePolicy.Items.Add(new ComboBoxItem { Content = "仅提示（warn）", Tag = "warn" });
        sizePolicy.Items.Add(new ComboBoxItem { Content = "忽略（ignore）", Tag = "ignore" });
        sizePolicy.Items.Add(new ComboBoxItem { Content = "判定失败（fail）", Tag = "fail" });
        sizePolicy.SelectedIndex = _manager.Config.SizeMismatchPolicy switch
        {
            "ignore" => 1,
            "fail" => 2,
            _ => 0
        };
        var sidecar = new ToggleSwitch
        {
            Header = "写入 .siphon.json 元数据 sidecar（URL / 时间 / 校验和）",
            IsOn = _manager.Config.SidecarMetadataEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };

        // G09：站点分享页 → 直链解析的总开关。
        var siteResolve = new ToggleSwitch
        {
            Header = "站点分享页自动解析直链（Google Drive / Mediafire / Rapidgator / Dropbox / OneDrive）",
            IsOn = _manager.Config.ResolveSiteLinks,
            OnContent = "开启",
            OffContent = "关闭"
        };

        var applyIntegrity = new Button
        {
            Content = "应用完整性设置",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyIntegrity.Click += (_, _) =>
        {
            _manager.Config.MinFreeDiskBytes = double.IsNaN(guardBox.Value)
                ? 0
                : (long)Math.Max(0, guardBox.Value) * 1024 * 1024;
            _manager.Config.SizeMismatchPolicy =
                sizePolicy.SelectedItem is ComboBoxItem { Tag: string policy } ? policy : "warn";
            _manager.Config.SidecarMetadataEnabled = sidecar.IsOn;
            _manager.Config.ResolveSiteLinks = siteResolve.IsOn;
            SaveConfig();
            StatusText.Text = "完整性设置已保存";
        };

        PagePanel.Children.Add(Card(
            Field("下载前最小剩余空间（MB，0=不检查）", guardBox,
                "目标盘低于该值时拒绝启动任务（B15）；对分段与 DASH 引擎同样生效。"),
            Field("尺寸不符策略", sizePolicy,
                "实际字节数与服务器声明不符时的行为（B15）。"),
            sidecar,
            siteResolve,
            applyIntegrity,
            InfoLine("引擎在启动任务时读取最新的 config.json，保存后对新任务立即生效。"),
            InfoLine("站点解析只对上面五个站点生效，失败会保留原地址继续下载，普通直链完全不受影响。")));
    }

    private static string DescribeTool(string name, string configured)
    {
        var (path, error) = ExternalToolEngine.LocateTool(name, configured);
        return path is not null
            ? $"{name}：已找到 {path}"
            : $"{name}：未找到 — {error}";
    }

    // ------------------------------------------------------------------
    // 13. 关于
    // ------------------------------------------------------------------

    private void BuildAboutPage()
    {
        AddHeader("关于 Siphon", "作者、版本与更新来源。");

        // 作者区：问题反馈与新版本发布都在 GitHub 上。
        var authorRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        authorRow.Children.Add(new FontIcon { Glyph = "\uE77B", FontSize = 16 });
        authorRow.Children.Add(new TextBlock { Text = "XINKEJU", FontSize = 14 });
        authorRow.Children.Add(new HyperlinkButton
        {
            Content = "github.com/XINKEJU",
            NavigateUri = new Uri("https://github.com/XINKEJU/Siphon"),
            Padding = new Thickness(0)
        });

        PagePanel.Children.Add(Card(
            authorRow,
            InfoLine("问题反馈与新版本发布都在 GitHub 上。"),
            new TextBlock
            {
                Text = "许可证：MIT。aria2 以独立进程调用，不随本应用分发。",
                FontSize = 11,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap
            }));

        // 软件更新：默认从 GitHub Releases 取最新版本，限流时回落 Atom。
        var checker = new UpdateChecker();
        var status = new TextBlock { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
        var notes = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 8,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
            IsTextSelectionEnabled = true
        };
        var releaseLink = new HyperlinkButton { Content = "在 GitHub 查看这次发布", Padding = new Thickness(0) };
        releaseLink.Visibility = Visibility.Collapsed;

        var checkButton = new Button { Content = "检查更新" };
        var installButton = new Button { Content = "下载并安装", Visibility = Visibility.Collapsed };
        var currentLine = new TextBlock
        {
            Text = $"当前版本 {UpdateChecker.CurrentVersion}",
            FontSize = 12,
            Opacity = 0.7
        };

        var checkRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        checkRow.Children.Add(checkButton);
        checkRow.Children.Add(currentLine);
        checkRow.Children.Add(installButton);

        checkButton.Click += async (_, _) =>
        {
            checkButton.IsEnabled = false;
            status.Text = "检查中…";
            notes.Visibility = Visibility.Collapsed;
            releaseLink.Visibility = Visibility.Collapsed;
            installButton.Visibility = Visibility.Collapsed;
            try
            {
                var result = await checker.CheckCurrentAsync(CancellationToken.None);
                status.Text = result.Eligible
                    ? $"发现新版本 {result.Latest}"
                    : $"已是最新版本（{result.Current}）";
                if (!string.IsNullOrWhiteSpace(result.Notes))
                {
                    notes.Text = result.Notes;
                    notes.Visibility = Visibility.Visible;
                }

                if (!string.IsNullOrWhiteSpace(result.PageUrl) &&
                    Uri.TryCreate(result.PageUrl, UriKind.Absolute, out var page))
                {
                    releaseLink.NavigateUri = page;
                    releaseLink.Visibility = Visibility.Visible;
                }

                // 只有拿到可校验资产才提供自动安装；Atom 兜底只能打开发布页。
                installButton.Visibility = result.Eligible ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                status.Text = "检查失败：" + ex.Message;
            }
            finally
            {
                checkButton.IsEnabled = true;
            }
        };

        installButton.Click += async (_, _) =>
        {
            installButton.IsEnabled = false;
            status.Text = "下载并校验更新包…";
            try
            {
                var result = await checker.InstallCurrentAsync(dryRun: false, CancellationToken.None);
                status.Text = $"已校验并启动替换脚本：{result.Path}";
            }
            catch (Exception ex)
            {
                status.Text = "安装失败：" + ex.Message;
            }
            finally
            {
                installButton.IsEnabled = true;
            }
        };

        var autoCheck = new ToggleSwitch
        {
            Header = "启动时自动检查更新",
            IsOn = _manager.Config.UpdateAutoCheckEnabled,
            OnContent = "开启",
            OffContent = "关闭"
        };
        autoCheck.Toggled += (_, _) =>
        {
            _manager.Config.UpdateAutoCheckEnabled = autoCheck.IsOn;
            SaveConfig();
        };

        var sourceBox = new ComboBox { Width = 260, Header = "更新来源" };
        sourceBox.Items.Add(new ComboBoxItem { Content = "GitHub Releases", Tag = UpdateSource.GitHub });
        sourceBox.Items.Add(new ComboBoxItem { Content = "自定义 JSON 更新源", Tag = UpdateSource.Feed });
        sourceBox.Items.Add(new ComboBoxItem { Content = "不检查", Tag = UpdateSource.Disabled });
        var currentSource = checker.ResolveSource();
        sourceBox.SelectedIndex = currentSource switch
        {
            UpdateSource.Feed => 1,
            UpdateSource.Disabled => 2,
            _ => 0
        };

        var feedBox = new TextBox
        {
            Text = checker.ResolveFeedUrl(),
            PlaceholderText = "HTTPS 更新源 JSON",
            Visibility = currentSource == UpdateSource.Feed ? Visibility.Visible : Visibility.Collapsed
        };
        var feedHint = new TextBlock
        {
            Text = "自定义更新源必须提供完整 SHA-256 与 Ed25519 签名，否则拒绝安装。",
            FontSize = 11,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            Visibility = feedBox.Visibility
        };

        sourceBox.SelectionChanged += (_, _) =>
        {
            var source = sourceBox.SelectedItem is ComboBoxItem { Tag: UpdateSource value }
                ? value
                : UpdateSource.GitHub;
            checker.SetSource(source);
            feedBox.Visibility = source == UpdateSource.Feed ? Visibility.Visible : Visibility.Collapsed;
            feedHint.Visibility = feedBox.Visibility;
            StatusText.Text = source switch
            {
                UpdateSource.GitHub => $"更新来源已设为 GitHub Releases（{UpdateChecker.GitHubRepo}）",
                UpdateSource.Feed => "更新来源已设为自定义 JSON 更新源",
                _ => "已关闭更新检查"
            };
        };

        var saveFeed = new Button { Content = "保存更新源" };
        saveFeed.Click += (_, _) =>
        {
            checker.SetFeedUrl(feedBox.Text);
            StatusText.Text = string.IsNullOrWhiteSpace(feedBox.Text)
                ? "自定义更新源已清空"
                : "自定义更新源已保存";
        };

        var sourceRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sourceRow.Children.Add(feedBox);
        sourceRow.Children.Add(saveFeed);

        PagePanel.Children.Add(Card(
            checkRow,
            status,
            notes,
            releaseLink,
            autoCheck,
            sourceBox,
            sourceRow,
            feedHint,
            new TextBlock
            {
                Text = $"默认从 {UpdateChecker.GitHubRepo} 的 Releases 取最新版本；REST 接口限流（60 次/小时）时"
                       + "自动回落 Atom，只提示版本并打开发布页。安装前校验资产 SHA-256，校验失败即取消。",
                FontSize = 11,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap
            }));

        // 更新历史与回滚（后端自带 .bak 备份与等待退出的回滚脚本）。
        var historyPanel = new StackPanel { Spacing = 2 };
        var historyStatus = InfoLine("");
        var historyRefresh = new Button { Content = "刷新历史" };
        var rollbackButton = new Button { Content = "回滚到上一版" };

        void RefreshHistory()
        {
            historyPanel.Children.Clear();
            IReadOnlyList<UpdateRecord> records;
            try
            {
                records = checker.ListHistory();
            }
            catch (Exception ex)
            {
                historyPanel.Children.Add(InfoLine("读取更新历史失败：" + ex.Message));
                return;
            }

            if (records.Count == 0)
            {
                historyPanel.Children.Add(InfoLine(
                    "还没有自动更新记录。手动覆盖安装不会写入这里；只有通过「下载并安装」完成的自更新会留下备份与可回滚记录。"));
                return;
            }

            foreach (var record in records.OrderByDescending(r => r.InstalledAt).Take(6))
            {
                var backupState = File.Exists(record.Backup) ? "备份可用" : "备份缺失";
                historyPanel.Children.Add(InfoLine(
                    $"• {record.Version} — {record.Status}，{record.InstalledAt}，{backupState}"
                    + (string.IsNullOrWhiteSpace(record.Asset) ? "" : $"，{record.Asset}")));
            }
        }

        historyRefresh.Click += (_, _) => RefreshHistory();
        rollbackButton.Click += (_, _) =>
        {
            rollbackButton.IsEnabled = false;
            try
            {
                var record = checker.Rollback();
                historyStatus.Text = record.Status.StartsWith("rollback-scheduled", StringComparison.Ordinal)
                    ? $"已生成回滚脚本，Siphon 退出后替换为 {record.Version}（{record.Status}）"
                    : $"已回滚到 {record.Version}；重启 Siphon 后生效";
                RefreshHistory();
            }
            catch (Exception ex)
            {
                historyStatus.Text = "回滚失败：" + ex.Message;
            }
            finally
            {
                rollbackButton.IsEnabled = true;
            }
        };

        RefreshHistory();

        var historyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        historyRow.Children.Add(historyRefresh);
        historyRow.Children.Add(rollbackButton);

        PagePanel.Children.Add(Card(
            historyRow,
            historyStatus,
            historyPanel,
            InfoLine("自更新在替换前会把当前可执行文件备份为 .bak；回滚优先直接覆盖，正在运行时改为等待本进程退出的回滚脚本。")));

        var version = UpdateChecker.CurrentVersion;
        PagePanel.Children.Add(Card(
            InfoLine($"版本：{version}"),
            InfoLine($"运行环境：{Environment.OSVersion.VersionString} · .NET {Environment.Version}"),
            InfoLine("下载引擎：原生 HTTP（单流 + 可选多段并发）+ aria2 + curl + 流式（HLS/DASH）+ 外部工具（yt-dlp/gallery-dl）"),
            InfoLine("协议：http / https / ftp / ftps / sftp / smb / tftp / rtsp / magnet / torrent / metalink / ed2k"),
            InfoLine("本地接口：127.0.0.1:17801 · MCP：127.0.0.1:17802/mcp · 单实例命名管道 · siphon:// 控制链接"),
            InfoLine("托盘：Shell_NotifyIcon · 任务栏进度 · 全局热键 Ctrl+Alt+S"),
            InfoLine("产品壳层：五组菜单 + 20 快捷键 + 每任务进度窗口 + Options 16 页")));

        AddNotImplemented(
            "DRM 解密（需 CDM；与 macOS 同级，遇到 ContentProtection / SAMPLE-AES 明确拒绝而不是产出坏文件）",
            "Liquid Glass 的折射与透镜效果（Windows 无等价 API，glass 材质做亚克力 + 高光近似）");
    }
}
