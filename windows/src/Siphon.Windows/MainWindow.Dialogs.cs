using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Siphon.Core;
using Siphon.Windows.Interop;
using Siphon.Windows.Models;
using Siphon.Windows.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Siphon.Windows;
public sealed partial class MainWindow : Window{
    private void SpeedLimitPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || sender is not MenuFlyoutItem item)
        {
            return;
        }

        var value = item.Tag as string ?? "";
        _manager.SetSpeedLimit(value);
        UpdateSpeedLimitButton();
        CommandHint.Text = value.Length == 0 ? L10n.T("已取消全局限速") : L10n.T("全局限速已设为 {0}/s", value);
    }
    private async void SpeedLimitCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var box = new TextBox
        {
            Text = _manager.Config.SpeedLimit,
            PlaceholderText = L10n.T("例如 2M、512K；留空表示不限速")
        };
        var dialog = new ContentDialog
        {
            Title = L10n.T("自定义全局限速"),
            Content = box,
            PrimaryButtonText = L10n.T("应用"),
            CloseButtonText = L10n.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var value = box.Text.Trim();
        _manager.SetSpeedLimit(value);
        UpdateSpeedLimitButton();
        CommandHint.Text = value.Length == 0 ? L10n.T("已取消全局限速") : L10n.T("全局限速已设为 {0}/s", value);
    }
    private void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item || item.Tag is not string tag)
        {
            return;
        }

        ApplyTheme(tag switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        });
    }
    /// <summary>主题切换：主窗口与选项窗口共用；写入 config 并在重启后恢复。</summary>
    private void ApplyTheme(ElementTheme theme)
    {
        var mode = theme switch
        {
            ElementTheme.Light => "light",
            ElementTheme.Dark => "dark",
            _ => "system"
        };

        // SetTheme 会触发 ThemeChanged，由统一订阅封送到 UI 线程应用。
        _manager?.SetTheme(_manager.Config.ThemeId, mode, _manager.Config.UiScale);
    }
    /// <summary>Options 页回调：同时应用配色、组合缩放（UiScale × 动态字号）与行高 Metrics。</summary>
    private void ApplyThemeSelection(string themeId, string mode, double scale)
    {
        // E10：动态字号与界面缩放相乘，收敛到 1.0–2.0（与设置窗口共用同一算法）。
        var combined = AccessibilityFont.Combine(scale);
        ThemeManager.Apply(RootLayout, themeId, mode, combined);
        ApplyTitleBarColors(ThemeManager.ResolveDark(RootLayout, mode));
        ThemeLabel.Text = $"{ThemeManager.Find(themeId).DisplayName} · " + (mode switch
        {
            "light" => L10n.T("浅色"),
            "dark" => L10n.T("深色"),
            _ => L10n.T("跟随系统")
        });

        ApplyMetricsToControls();
    }
    /// <summary>E5：把行高 Metrics 应用到主导航项与任务列表行容器。</summary>
    private void ApplyMetricsToControls()
    {
        var navHeight = ThemeManager.GetMetric(RootLayout, ThemeManager.NavItemHeightKey,
            ThemeManager.NavItemHeightBase);
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            item.MinHeight = navHeight;
        }

        foreach (var item in _customNavItems.Values)
        {
            item.MinHeight = navHeight;
        }

        // 行容器 MinHeight 驱动整行高度（行模板改为 MinHeight，不写死 38）。
        var rowHeight = ThemeManager.GetMetric(RootLayout, ThemeManager.RowHeightKey,
            ThemeManager.RowHeightBase);
        var rowStyle = new Style(typeof(ListViewItem))
        {
            BasedOn = (Style)Application.Current.Resources["SiphonRowItemStyle"]
        };
        rowStyle.Setters.Add(new Microsoft.UI.Xaml.Setter(ListViewItem.MinHeightProperty, rowHeight));
        TaskList.ItemContainerStyle = rowStyle;
    }
    /// <summary>E8：主导航字形统一由 GlyphMap 提供（自定义分类节点在重建时设置）。</summary>
    private void ApplyGlyphs()
    {
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            item.Icon = new FontIcon { Glyph = GlyphMap.ForCategory(item.Tag as string) };
        }
    }

    // ------------------------------------------------------------------
    // E10：动态字号变化 → 重新应用组合缩放
    // ------------------------------------------------------------------
    private void OnAccessibilityFontChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _manager is null)
            {
                return;
            }

            ApplyThemeSelection(_manager.Config.ThemeId, _manager.Config.ThemeMode,
                _manager.Config.UiScale);
        });
    }

    // ------------------------------------------------------------------
    // C13：后台剪贴板监听（DispatcherTimer 1.5 秒轮询）
    // ------------------------------------------------------------------
    private async void OptionsButton_Click(object sender, RoutedEventArgs e)
    {
        await ShowOptionsDialogAsync();
    }
    private Task ShowOptionsDialogAsync(string? initialPage = null)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return Task.CompletedTask;
        }

        // A9：独立 Options 窗口，14 个页面；主题回调与主窗口共用。
        var window = new OptionsWindow(_manager, ApplyThemeSelection, ApplyUiSettingsChanged, initialPage, this);
        window.Activate();
        return Task.CompletedTask;
    }
    /// <summary>Options 直接写 config 后的通知：刷新自定义分类导航与剪贴板监听开关。</summary>
    private void ApplyUiSettingsChanged()
    {
        if (_closed || _manager is null)
        {
            return;
        }

        RefreshCustomNavItems();
        EnsureClipboardMonitor(_manager.Config.ClipboardMonitorEnabled);
        ApplyFilter();
    }
    private void SchedulerButton_Click(object sender, RoutedEventArgs e)
    {
        _ = ShowOptionsDialogAsync("scheduler");
    }

    // ------------------------------------------------------------------
    // A7 菜单动作 / A10 对话框 / A14 拖放与剪贴板
    // ------------------------------------------------------------------
    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            Header = L10n.T("查找"),
            Text = _query,
            PlaceholderText = L10n.T("任务名或 URL 片段"),
            Width = 440
        };

        var dialog = new ContentDialog
        {
            Title = L10n.T("查找任务"),
            Content = box,
            PrimaryButtonText = L10n.T("查找"),
            CloseButtonText = L10n.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _query = box.Text.Trim();
        if (!string.Equals(SearchBox.Text, _query, StringComparison.Ordinal))
        {
            SearchBox.Text = _query;
        }

        ApplyFilter();
        _findNextIndex = -1;
        CommandHint.Text = _query.Length == 0
            ? L10n.T("已清除查找条件")
            : L10n.T("查找：{0} · 匹配 {1} 个任务", _query, _visibleTasks.Count);
    }

    /// <summary>A4：独立 Find Next，按 _query 在可见任务里循环定位并滚动到命中行。</summary>
    private void FindNext_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_query))
        {
            Find_Click(sender, e);
            return;
        }

        var rows = _visibleTasks.ToList();
        if (rows.Count == 0)
        {
            CommandHint.Text = L10n.T("当前没有可查找的任务");
            return;
        }

        var start = _findNextIndex + 1;
        for (var offset = 0; offset < rows.Count; offset++)
        {
            var index = (start + offset) % rows.Count;
            var row = rows[index];
            if (row.FileName.Contains(_query, StringComparison.OrdinalIgnoreCase) ||
                row.Source.Contains(_query, StringComparison.OrdinalIgnoreCase))
            {
                _findNextIndex = index;
                TaskList.SelectedItem = row;
                TaskList.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
                CommandHint.Text = L10n.T("查找下一个：{0}/{1} · {2}", index + 1, rows.Count, row.FileName);
                return;
            }
        }

        CommandHint.Text = L10n.T("没有更多匹配「{0}」的任务", _query);
    }
    private async void Recent_Click(object sender, RoutedEventArgs e)
    {
        var recent = _allRows
            .OrderByDescending(row => row.Snapshot.CreatedAt)
            .Take(30)
            .ToList();

        if (recent.Count == 0)
        {
            await ShowMessageAsync(L10n.T("最近任务"), L10n.T("当前没有任务记录。"));
            return;
        }

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Height = 330 };
        foreach (var row in recent)
        {
            list.Items.Add($"{row.Snapshot.CreatedAt.ToLocalTime():MM-dd HH:mm} · {row.StatusText} · {row.FileName}");
        }

        list.SelectedIndex = 0;

        var dialog = new ContentDialog
        {
            Title = L10n.T("最近任务"),
            Content = list,
            PrimaryButtonText = L10n.T("定位"),
            CloseButtonText = L10n.T("关闭"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary
            || list.SelectedIndex < 0 || list.SelectedIndex >= recent.Count)
        {
            return;
        }

        var target = recent[list.SelectedIndex];
        if (!_visibleTasks.Contains(target))
        {
            _category = "all";
            NavView.SelectedItem = NavAll;
            _query = "";
            SearchBox.Text = "";
            ApplyFilter();
        }

        _selected = target;
        TaskList.SelectedItem = target;
        TaskList.ScrollIntoView(target);
        UpdateDetail();
        CommandHint.Text = L10n.T("已定位：{0}", target.FileName);
    }
    private static StackPanel CreateInfoList(IEnumerable<(string Label, string Value)> rows)
    {
        var panel = new StackPanel { Spacing = 6, Width = 580 };
        foreach (var (label, value) in rows)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var labelText = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Top
            };
            var valueText = new TextBlock
            {
                Text = string.IsNullOrEmpty(value) ? "—" : value,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(valueText, 1);
            grid.Children.Add(labelText);
            grid.Children.Add(valueText);
            panel.Children.Add(grid);
        }

        return panel;
    }
    private async void Properties_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var task = _selected.Snapshot;
        var rows = new List<(string, string)>
        {
            (L10n.T("任务 ID"), task.Id.ToString()),
            (L10n.T("文件名"), task.Name),
            (L10n.T("状态"), _selected.StatusText),
            (L10n.T("协议"), task.Protocol),
            (L10n.T("引擎"), task.Engine ?? L10n.T("待启动")),
            (L10n.T("来源"), task.Source),
            (L10n.T("保存路径"), task.Destination),
            (L10n.T("已下载"), $"{TaskNaming.FormatBytes(task.Downloaded)} / "
                        + (task.Total > 0 ? TaskNaming.FormatBytes(task.Total) : L10n.T("未知"))),
            (L10n.T("队列"), task.Queue),
            (L10n.T("优先级"), task.Priority.ToString()),
            (L10n.T("冲突策略"), task.ConflictPolicy),
            (L10n.T("添加时间"), task.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")),
            (L10n.T("完成时间"), task.CompletedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"),
            (L10n.T("上次尝试"), task.LastAttemptAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"),
            (L10n.T("校验和"), task.Checksum ?? "—"),
            (L10n.T("备注"), task.Note ?? "—"),
            (L10n.T("连接数 / 做种数"), task.Peers.ToString()),
            ("aria2 GID", task.EngineGid ?? "—"),
            (L10n.T("种子文件"), task.TorrentFile ?? "—"),
            (L10n.T("元链接文件"), task.MetalinkFile ?? "—"),
            (L10n.T("附加请求头"), task.Headers.Count == 0 ? "—" : string.Join(", ", task.Headers.Keys)),
            (L10n.T("代理"), string.IsNullOrWhiteSpace(task.Proxy) ? L10n.T("跟随全局") : task.Proxy!),
            (L10n.T("错误"), task.Error ?? "—")
        };

        // G14：单任务代理覆盖（原来只能在 CLI --proxy 或 REST /add 里设置）。
        var proxyBox = new TextBox
        {
            Header = L10n.T("本任务代理（留空 = 跟随全局）"),
            Text = task.Proxy ?? "",
            PlaceholderText = L10n.T("http://127.0.0.1:7890 或 socks5://127.0.0.1:1080"),
            Width = 460
        };
        var proxyHint = new TextBlock
        {
            Text = L10n.T("格式：http(s)://host:port 或 socks5://host:port；可带 用户名:口令@。改成直连请填 direct。"),
            FontSize = 11,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap
        };

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new ScrollViewer
        {
            Content = CreateInfoList(rows),
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        content.Children.Add(proxyBox);
        content.Children.Add(proxyHint);

        var dialog = new ContentDialog
        {
            Title = L10n.T("任务属性"),
            Content = content,
            PrimaryButtonText = L10n.T("保存代理"),
            CloseButtonText = L10n.T("关闭"),
            XamlRoot = RootLayout.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var error = _manager?.SetTaskProxy(task.Id, proxyBox.Text.Trim());
        if (error is not null)
        {
            CommandHint.Text = error;
            return;
        }

        var value = proxyBox.Text.Trim();
        CommandHint.Text = value.Length == 0
            ? L10n.T("已恢复为跟随全局代理")
            : L10n.T("已设置本任务代理：{0}", value);
        RefreshFromStore();
    }
    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var task = _selected.Snapshot;
        if (!File.Exists(task.Destination))
        {
            await ShowMessageAsync(L10n.T("校验文件哈希"), L10n.T("目标文件不存在，可能尚未完成或已被移动。"));
            return;
        }

        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 4 };
        var status = new TextBlock { Text = L10n.T("正在计算 MD5 / SHA-1 / SHA-256 / SHA-512…"), FontSize = 11 };
        var md5 = new TextBox { Header = "MD5", IsReadOnly = true };
        var sha1 = new TextBox { Header = "SHA-1", IsReadOnly = true };
        var sha256 = new TextBox { Header = "SHA-256", IsReadOnly = true };
        var sha512 = new TextBox { Header = "SHA-512", IsReadOnly = true };
        var compare = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

        var panel = new StackPanel { Spacing = 8, Width = 580 };
        panel.Children.Add(new TextBlock
        {
            Text = task.Destination,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.7
        });
        panel.Children.Add(progress);
        panel.Children.Add(status);
        panel.Children.Add(md5);
        panel.Children.Add(sha1);
        panel.Children.Add(sha256);
        panel.Children.Add(sha512);
        panel.Children.Add(compare);

        var dialog = new ContentDialog
        {
            Title = L10n.T("校验文件哈希"),
            Content = panel,
            CloseButtonText = L10n.T("关闭"),
            XamlRoot = RootLayout.XamlRoot
        };

        var cts = new CancellationTokenSource();
        dialog.Closed += (_, _) => cts.Cancel();
        var token = cts.Token;
        var reporter = new Progress<double>(value => progress.Value = value);
        var path = task.Destination;
        var expected = task.Checksum;

        _ = Task.Run(() =>
        {
            try
            {
                var result = ComputeHashes(path, token, reporter);
                DispatcherQueue.TryEnqueue(() =>
                {
                    md5.Text = result.Md5;
                    sha1.Text = result.Sha1;
                    sha256.Text = result.Sha256;
                    sha512.Text = result.Sha512;
                    progress.Value = 100;
                    status.Text = L10n.T("计算完成 · {0}", TaskNaming.FormatBytes(new FileInfo(path).Length));
                    compare.Text = CompareChecksum(expected, result);
                });
            }
            catch (OperationCanceledException)
            {
                // 对话框已关闭。
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() => status.Text = L10n.T("计算失败：{0}", ex.Message));
            }
        }, token);

        await dialog.ShowAsync();
    }
    private readonly record struct HashResult(string Md5, string Sha1, string Sha256, string Sha512);
    /// <summary>远程 ZIP 条目行（F5/F6）。</summary>
    private sealed record RemoteZipRow(string EntryPath, string Length, bool Supported)
    {
        public override string ToString() => $"{EntryPath}（{Length}）";
    }
    private static HashResult ComputeHashes(string path, CancellationToken token, IProgress<double> progress)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 20, FileOptions.SequentialScan);

        var total = stream.Length;
        var buffer = new byte[1 << 20];
        long read = 0;
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            var span = buffer.AsSpan(0, count);
            md5.AppendData(span);
            sha1.AppendData(span);
            sha256.AppendData(span);
            sha512.AppendData(span);
            read += count;
            if (total > 0)
            {
                progress.Report(read * 100d / total);
            }
        }

        return new HashResult(
            Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha512.GetHashAndReset()).ToLowerInvariant());
    }
    private static string CompareChecksum(string? expected, HashResult result)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return L10n.T("任务没有预设校验和；可复制上面的哈希值自行比对。");
        }

        var algorithm = "sha256";
        var value = expected.Trim();
        var colon = value.IndexOf(':');
        if (colon > 0)
        {
            algorithm = value[..colon].Trim().ToLowerInvariant();
            value = value[(colon + 1)..].Trim();
        }

        if (algorithm == "sha384")
        {
            return L10n.T("预设校验和为 SHA-384，本对话框暂未计算该算法。");
        }

        var actual = algorithm switch
        {
            "md5" => result.Md5,
            "sha1" => result.Sha1,
            "sha512" => result.Sha512,
            _ => result.Sha256
        };

        return string.Equals(actual, value.Replace(" ", "").ToLowerInvariant(), StringComparison.Ordinal)
            ? L10n.T("与任务预设校验和一致（{0}）。", algorithm.ToUpperInvariant())
            : L10n.T("与任务预设校验和不一致（{0}）。", algorithm.ToUpperInvariant());
    }
    private async void Columns_Click(object sender, RoutedEventArgs e)
    {
        var checks = new List<CheckBox>();
        var filters = new List<TextBox>();
        var panel = new StackPanel { Spacing = 4, Width = 520 };
        panel.Children.Add(new TextBlock
        {
            Text = L10n.T("勾选要显示的列；在右侧输入该列的过滤文本（留空表示不过滤）。"),
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap
        });
        for (var index = 0; index < ColumnNames.Length; index++)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var box = new CheckBox
            {
                IsChecked = _columns.IsVisible(index),
                Tag = index
            };
            Grid.SetColumn(box, 0);
            checks.Add(box);
            row.Children.Add(box);

            var label = new TextBlock { Text = ColumnNames[index], VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);

            var filter = new TextBox
            {
                Text = _columns.GetFilter(index),
                PlaceholderText = L10n.T("过滤…"),
                Tag = index,
                Height = 30
            };
            Grid.SetColumn(filter, 2);
            filters.Add(filter);
            row.Children.Add(filter);
            panel.Children.Add(row);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var reset = new Button { Content = L10n.T("重置列布局") };
        reset.Click += (_, _) =>
        {
            _columns.Reset();
            foreach (var box in checks)
            {
                box.IsChecked = true;
            }

            foreach (var filter in filters)
            {
                filter.Text = "";
            }

            CommandHint.Text = L10n.T("列宽、列序、显隐、过滤与排序已重置");
        };
        buttons.Children.Add(reset);
        var clearFilters = new Button { Content = L10n.T("清空列过滤") };
        clearFilters.Click += (_, _) =>
        {
            foreach (var filter in filters)
            {
                filter.Text = "";
            }
        };
        buttons.Children.Add(clearFilters);
        panel.Children.Add(buttons);

        var dialog = new ContentDialog
        {
            Title = L10n.T("列设置与过滤"),
            Content = panel,
            PrimaryButtonText = L10n.T("应用"),
            CloseButtonText = L10n.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        foreach (var box in checks)
        {
            if (box.Tag is int index)
            {
                _columns.SetVisible(index, box.IsChecked == true);
            }
        }

        foreach (var filter in filters)
        {
            if (filter.Tag is int index)
            {
                _columns.SetFilter(index, filter.Text);
            }
        }

        ApplyFilter();
        CommandHint.Text = L10n.T("列显示与过滤设置已保存");
    }

    private void ColumnFilterMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && int.TryParse(item.Tag?.ToString(), out var index))
        {
            ColumnFilter_Click(index);
        }
    }

    private void ClearColumnFilters_Click(object sender, RoutedEventArgs e)
    {
        _columns.ClearFilters();
        ApplyFilter();
    }

    /// <summary>A3：表头右键「过滤…」只编辑指定列的过滤文本。</summary>
    private async void ColumnFilter_Click(int index)
    {
        if (index < 0 || index >= ColumnNames.Length)
        {
            return;
        }

        var box = new TextBox
        {
            Text = _columns.GetFilter(index),
            PlaceholderText = L10n.T("按「{0}」过滤，留空清除", ColumnNames[index]),
            Width = 360
        };
        var dialog = new ContentDialog
        {
            Title = L10n.T("过滤：{0}", ColumnNames[index]),
            Content = box,
            PrimaryButtonText = L10n.T("应用"),
            CloseButtonText = L10n.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _columns.SetFilter(index, box.Text);
        ApplyFilter();
    }
    private void QuickLook_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var path = SiphonPaths.NormalizePath(_selected.Snapshot.Destination, "");
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            CommandHint.Text = L10n.T("文件尚未下载完成或已被移动");
            return;
        }

        var preview = new PreviewWindow(this);
        preview.ShowFor(path);
    }
    /// <summary>
    /// G12：边下边看。起一个本地 HTTP 预览服务指向正在写入的 .siphon-part，
    /// 用浏览器播放（支持 Range，所以播放器可以边下边拖）。
    /// </summary>
    private async void StreamPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var task = _selected.Snapshot;
        var part = task.Destination + NativeHttpEngine.PartSuffix;
        var path = File.Exists(part) ? part : task.Destination;
        if (!File.Exists(path))
        {
            CommandHint.Text = L10n.T("还没有可预览的数据（任务未开始，或文件已被移动）");
            return;
        }

        try
        {
            // 分片文件扩展名不以媒体格式结尾，MIME 要按最终目标名推断，否则浏览器会当二进制下载。
            var mime = PreviewServer.InferMime(task.Destination);
            var server = await PreviewServer.StartForFileAsync(path, mime);
            _previewServers.Add(server);
            Process.Start(new ProcessStartInfo { FileName = server.BaseUri, UseShellExecute = true });
            CommandHint.Text = L10n.T("预览服务已启动：{0}（完成前播放的是已下载部分）", server.BaseUri);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("预览失败：{0}", ex.Message);
        }
    }
    /// <summary>G12：停止所有由本窗口启动的预览服务。</summary>
    private async void StopPreviews_Click(object sender, RoutedEventArgs e)
    {
        if (_previewServers.Count == 0)
        {
            CommandHint.Text = L10n.T("当前没有运行中的预览服务");
            return;
        }

        var count = _previewServers.Count;
        foreach (var server in _previewServers)
        {
            try
            {
                await server.DisposeAsync();
            }
            catch
            {
                // 单个服务停止失败不影响其余。
            }
        }

        _previewServers.Clear();
        CommandHint.Text = L10n.T("已停止 {0} 个预览服务", count);
    }
    private void ProgressWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _selected is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        ShowProgressWindow(_selected.Id);
    }
    /// <summary>
    /// B1：每任务独立进度窗口（Dictionary&lt;Guid, Window&gt;）。
    /// 同一任务复用已有窗口（切到该任务），不同任务各开各的；托盘/列表双击也走这里。
    /// <paramref name="startMinimized"/> 只作用于新开的窗口（D14），已有窗口一律切到前台。
    /// </summary>
    private void ShowProgressWindow(Guid taskId, bool startMinimized = false)
    {
        if (_manager is null)
        {
            return;
        }

        if (_progressWindows.TryGetValue(taskId, out var existing))
        {
            existing.ShowFor(taskId);
            return;
        }

        var window = new TaskProgressWindow(_manager, taskId, this);
        window.Closed += (_, _) => _progressWindows.Remove(taskId);
        _progressWindows[taskId] = window;
        window.ShowFor(taskId, startMinimized);
    }

    /// <summary>D14：每个任务每次运行只自动开一次进度窗；用户关掉后不再重开。</summary>
    private readonly HashSet<Guid> _autoOpenedProgress = new();

    /// <summary>A18：播放/演示时暂缓的弹窗队列，按需创建。</summary>
    private PopupHold? _popupHold;

    /// <summary>D14：任务进入下载态时按设置自动打开进度窗（可选最小化启动）；A18：播放/演示时先排队。</summary>
    private void AutoOpenProgressWindows()
    {
        if (_manager is null || _closed || !_manager.Config.OpenProgressWindowOnStart)
        {
            return;
        }

        var minimized = _manager.Config.ProgressWindowStartMinimized;
        foreach (var snapshot in _manager.GetSnapshot())
        {
            if (snapshot.State == DownloadState.Downloading && !_autoOpenedProgress.Contains(snapshot.Id)
                && !_progressWindows.ContainsKey(snapshot.Id))
            {
                _autoOpenedProgress.Add(snapshot.Id);
                var id = snapshot.Id;
                (_popupHold ??= new PopupHold(DispatcherQueue)).ShowOrHold(() => ShowProgressWindow(id, minimized));
            }
        }
    }
    // P1：内置帮助文档（docs/*.md 离线渲染）。
    private void HelpDocs_Click(object sender, RoutedEventArgs e)
    {
        var window = new HelpWindow(this);
        window.Activate();
    }
    private async void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        string body =
            L10n.T("文件\n") +
            L10n.T("  Ctrl+N            添加 URL\n") +
            L10n.T("  Ctrl+O            添加种子 / 元链接\n") +
            L10n.T("  Ctrl+V            从剪贴板添加\n") +
            L10n.T("  Ctrl+Shift+O      设置\n") +
            L10n.T("  Ctrl+Q            退出 Siphon\n\n") +
            L10n.T("编辑\n") +
            L10n.T("  Ctrl+F            查找任务\n") +
            "  Ctrl+Shift+L      Link Grabber\n" +
            L10n.T("  Alt+Enter         任务属性\n") +
            L10n.T("  Ctrl+Delete       从列表移除\n") +
            L10n.T("  Shift+Delete      删除任务并送入回收站\n") +
            L10n.T("  Ctrl+Shift+Delete 清理已完成任务\n\n") +
            L10n.T("查看\n") +
            L10n.T("  Ctrl+Y            Quick Look 预览\n") +
            L10n.T("  Ctrl+D            任务进度窗口\n\n") +
            L10n.T("任务\n") +
            L10n.T("  Ctrl+R            继续\n") +
            L10n.T("  Ctrl+P            停止\n") +
            L10n.T("  Ctrl+Shift+R      继续全部\n") +
            L10n.T("  Ctrl+Shift+P      停止全部\n") +
            L10n.T("  Ctrl+E            启动队列\n") +
            L10n.T("  Ctrl+Shift+E      停止队列\n\n") +
            L10n.T("帮助\n") +
            L10n.T("  F1                快捷键与菜单\n\n") +
            L10n.T("提示：Delete / Ctrl+R 等快捷键在文本输入框获得焦点时会暂时让位给输入。\n") +
            L10n.T("菜单依次为：文件、编辑、查看、任务、帮助。");

        var dialog = new ContentDialog
        {
            Title = L10n.T("快捷键与菜单"),
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = body,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12
                },
                MaxHeight = 480
            },
            CloseButtonText = L10n.T("关闭"),
            XamlRoot = RootLayout.XamlRoot
        };

        await dialog.ShowAsync();
    }
    private async void About_Click(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "1.0.0";
        var text = $"Siphon for Windows {version}\n\n"
                   + L10n.T("数据目录：{0}", SiphonPaths.Root) + "\n"
                   + L10n.T("下载目录：{0}", _manager?.Config.DownloadDirectory ?? SiphonPaths.DefaultDownloadDirectory) + "\n"
                   + $"aria2c：{SiphonPaths.FindAria2() ?? L10n.T("未找到")}\n"
                   + L10n.T("本地接口：http://127.0.0.1:{0}", _server?.Port ?? 17801) + "\n"
                   + $"MCP Server：http://127.0.0.1:{_mcp?.Port ?? 17802}/mcp\n"
                   + L10n.T("令牌文件：{0}", SiphonPaths.TokenFile) + "\n\n"
                   + L10n.T("P0 下载内核 + 产品壳层（五组菜单、20 个快捷键、任务进度窗口、\n")
                   + L10n.T("属性/校验/列设置/最近任务/快捷键/Link Grabber 对话框、拖放与\n")
                   + L10n.T("剪贴板导入、回收站删除、来源 ADS 标记）。");

        await ShowMessageAsync(L10n.T("关于 Siphon"), text);
    }
}
