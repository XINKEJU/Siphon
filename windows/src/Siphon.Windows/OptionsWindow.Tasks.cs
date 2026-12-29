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
public sealed partial class OptionsWindow : Window{
    private void BuildGeneralPage()
    {
        AddHeader(L10n.T("常规"), L10n.T("下载目录、并发数与文件名冲突策略会立即写入 config.json 并生效。"));

        var directoryBox = new TextBox { Text = _manager.Config.DownloadDirectory };
        var browse = new Button { Content = L10n.T("浏览…"), HorizontalAlignment = HorizontalAlignment.Left };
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
        policy.Items.Add(new ComboBoxItem { Content = L10n.T("自动重命名（追加 (n)）"), Tag = "rename" });
        policy.Items.Add(new ComboBoxItem { Content = L10n.T("覆盖已有文件"), Tag = "overwrite" });
        policy.Items.Add(new ComboBoxItem { Content = L10n.T("跳过已存在目标"), Tag = "skip" });
        policy.Items.Add(new ComboBoxItem { Content = L10n.T("冲突时逐个询问（G9）"), Tag = "ask" });
        policy.SelectedIndex = _manager.Config.ConflictPolicy switch
        {
            "overwrite" => 1,
            "skip" => 2,
            "ask" => 3,
            _ => 0
        };

        var autoCategorize = new CheckBox
        {
            Content = L10n.T("完成后按文件类型自动归档到下载目录下的分类子目录"),
            IsChecked = _manager.Config.AutoCategorize
        };

        var segmentDownload = new CheckBox
        {
            Content = L10n.T("多段并发下载（B2，对齐 macOS）：新 HTTP(S) 任务使用分段引擎；断点续传/限速请用单流引擎"),
            IsChecked = _manager.Config.SegmentDownloadEnabled
        };

        // F12：.torrent 链接默认交给 BT 引擎取元数据；打开后就像 MDM 一样把 .torrent 文件本身下回来。
        var saveTorrentLinks = new CheckBox
        {
            Content = L10n.T("把 .torrent 链接作为普通文件下载（不交给 BT 引擎）"),
            IsChecked = _manager.Config.SaveTorrentLinksAsFiles
        };

        // D14：进度窗口的自动打开与最小化启动。
        var openProgressOnStart = new CheckBox
        {
            Content = L10n.T("任务开始下载时自动打开进度窗口"),
            IsChecked = _manager.Config.OpenProgressWindowOnStart
        };
        var progressStartMinimized = new CheckBox
        {
            Content = L10n.T("自动打开的进度窗口最小化启动，不抢前台"),
            IsChecked = _manager.Config.ProgressWindowStartMinimized,
            Margin = new Thickness(24, 0, 0, 0)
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

        var apply = new Button { Content = L10n.T("应用常规设置"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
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
            _manager.SetSaveTorrentLinksAsFiles(saveTorrentLinks.IsChecked == true);
            _manager.SetProgressWindowBehavior(openProgressOnStart.IsChecked == true, progressStartMinimized.IsChecked == true);
            StatusText.Text = L10n.T("常规设置已保存并生效");
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("默认下载目录"), directoryBox),
            browse,
            Field(L10n.T("同时下载数"), concurrent, L10n.T("1–32；调度器会按该上限启动排队任务。")),
            Field(L10n.T("文件名冲突策略"), policy),
            autoCategorize,
            segmentDownload,
            saveTorrentLinks,
            openProgressOnStart,
            progressStartMinimized,
            Field(L10n.T("分段同时连接数"), segmentConcurrency, L10n.T("1–32，默认 8；段数是切分上限，真正并行的是这里。服务端单 IP 限速时开太多不会更快。")),
            apply,
            InfoLine(L10n.T("当前下载目录：{0}", _manager.Config.DownloadDirectory))));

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
            Content = L10n.T("下载失败后自动重试"),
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

        var apply = new Button { Content = L10n.T("应用重试设置"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            _manager.SetAutoRetry(
                enabled.IsChecked == true,
                double.IsNaN(maxRetries.Value) ? 3 : (int)maxRetries.Value,
                double.IsNaN(delay.Value) ? 5 : (int)delay.Value);
            StatusText.Text = L10n.T("重试设置已保存并生效");
        };

        PagePanel.Children.Add(Card(
            enabled,
            Field(L10n.T("最大重试次数"), maxRetries, L10n.T("1–20 次（aria2 侧 MaxTries 同步生效）。")),
            Field(L10n.T("重试间隔（秒）"), delay, L10n.T("1–3600 秒，aria2 retry-wait 同步生效。")),
            apply));
    }

    // ------------------------------------------------------------------
    // M3：全局热键（默认 Ctrl+Alt+S，与「关于」页口径一致）
    // ------------------------------------------------------------------
    private void BuildGlobalHotkeyCard()
    {
        var enabled = new CheckBox
        {
            Content = L10n.T("启用全局热键（任意界面唤起 Siphon 主窗口）"),
            IsChecked = _manager.Config.GlobalHotkeyEnabled
        };

        var gesture = new TextBox
        {
            Text = _manager.Config.GlobalHotkeyGesture,
            Width = 200,
            PlaceholderText = "Ctrl+Alt+S"
        };

        var apply = new Button { Content = L10n.T("应用热键"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            _manager.Config.GlobalHotkeyEnabled = enabled.IsChecked == true;
            _manager.Config.GlobalHotkeyGesture = gesture.Text.Trim();
            SaveConfig();
            App.Active?.ApplyGlobalHotkeyConfig();
            StatusText.Text = L10n.T("热键设置已保存并即时生效");
        };

        PagePanel.Children.Add(Card(
            enabled,
            Field(L10n.T("热键手势"), gesture, L10n.T("修饰键（Ctrl/Alt/Shift/Win）+ 单个主键，如 Ctrl+Alt+S、Win+Shift+D；被占用时会明确报错。")),
            apply,
            InfoLine(L10n.T("热键注册失败（被其他程序占用等）只记录日志，不影响应用启动。"))));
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
                Text = L10n.T("下载小窗"),
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            },
            InfoLine(L10n.T("悬浮小窗显示实时速度、总进度与分段进度。入口：工具栏「小窗」、Ctrl+Shift+D、")
                     + L10n.T("托盘左键速览、任务栏缩略图工具栏按钮、siphon://popup。")),
            Field(L10n.T("新任务出现时自动弹出"), onDownload),
            Field(L10n.T("弹出时把主窗口带到前台"), activate, L10n.T("关闭时不会打断正在输入的浏览器。")),
            Field(L10n.T("全部任务结束后自动收起"), autoHide, L10n.T("小窗被固定时不生效。")),
            Field(L10n.T("固定小窗（不自动收起）"), pinned)));
    }

    // ------------------------------------------------------------------
    // A4：自定义分类管理（名称 + 逗号分隔扩展名，写入 config.CustomCategories）
    // ------------------------------------------------------------------
    private void BuildCustomCategoriesCard()
    {
        var nameBox = new TextBox
        {
            Width = 180,
            PlaceholderText = L10n.T("分类名，如 学习资料")
        };
        var extsBox = new TextBox
        {
            Width = 250,
            PlaceholderText = L10n.T("扩展名，逗号分隔：pdf, djvu, epub")
        };

        var listPanel = new StackPanel { Spacing = 4 };
        void RebuildList()
        {
            listPanel.Children.Clear();
            if (_manager.Config.CustomCategories.Count == 0)
            {
                listPanel.Children.Add(InfoLine(L10n.T("还没有自定义分类；主窗口导航会按这里的配置动态生成。")));
                return;
            }

            foreach (var name in _manager.Config.CustomCategories.Keys
                .OrderBy(key => key, StringComparer.CurrentCulture))
            {
                var extensions = string.Join(", ", _manager.Config.CustomCategories[name]);
                _manager.Config.CustomCategorySites.TryGetValue(name, out var savedSites);
                var sites = string.Join(", ", savedSites ?? new List<string>());
                var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = $"{name}（{extensions}）",
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(label, 0);
                row.Children.Add(label);

                // C2：每分类独立保存目录（留空表示跟随全局下载目录）。
                var dirBox = new TextBox
                {
                    Text = _manager.Config.CategoryDirectories.TryGetValue(name, out var saved) ? saved : "",
                    PlaceholderText = L10n.T("分类独立保存目录（留空跟随全局）"),
                    Height = 30,
                    Width = 230
                };
                dirBox.LostFocus += (_, _) =>
                {
                    _manager.SetCategoryDirectory(name, dirBox.Text.Trim());
                };
                Grid.SetColumn(dirBox, 1);
                row.Children.Add(dirBox);

                // C6：分类限定站点（域名后缀逗号分隔；留空表示来源不限）。
                var sitesBox = new TextBox
                {
                    Text = sites,
                    PlaceholderText = L10n.T("限定站点，逗号分隔（留空不限）"),
                    Height = 30,
                    Width = 190
                };
                Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(sitesBox,
                    L10n.T("来源主机需命中域名后缀之一（github.com 含其子域）；magnet/本地文件不算命中。"));
                sitesBox.LostFocus += (_, _) =>
                {
                    var list = sitesBox.Text
                        .Split(',', '，', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(site => site.Trim().TrimStart('.'))
                        .Where(site => site.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    _manager.Config.CustomCategorySites[name] = list;
                    SaveConfig();
                };
                Grid.SetColumn(sitesBox, 2);
                row.Children.Add(sitesBox);

                var browse = new Button { Content = L10n.T("浏览…") };
                browse.Click += async (_, _) =>
                {
                    var picker = new FolderPicker();
                    picker.FileTypeFilter.Add("*");
                    WinRT.Interop.InitializeWithWindow.Initialize(picker,
                        WinRT.Interop.WindowNative.GetWindowHandle(this));
                    var folder = await picker.PickSingleFolderAsync();
                    if (folder is not null)
                    {
                        dirBox.Text = folder.Path;
                        _manager.SetCategoryDirectory(name, folder.Path);
                    }
                };
                Grid.SetColumn(browse, 3);
                row.Children.Add(browse);

                var delete = new Button { Content = L10n.T("删除") };
                delete.Click += (_, _) =>
                {
                    // C1：删除分类时把归属任务迁回通用分类，磁盘文件不动。
                    var migrated = _manager.MigrateCategory(name);
                    _manager.Config.CustomCategories.Remove(name);
                    _manager.Config.CategoryDirectories.Remove(name);
                    _manager.Config.CustomCategorySites.Remove(name);
                    SaveConfig();
                    RebuildList();
                    StatusText.Text = L10n.T("已删除自定义分类：{0}（{1} 个任务已迁回通用分类）", name, migrated);
                };
                Grid.SetColumn(delete, 4);
                row.Children.Add(delete);
                listPanel.Children.Add(row);
            }
        }

        var add = new Button
        {
            Content = L10n.T("添加分类"),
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
                StatusText.Text = L10n.T("添加失败：需要分类名与至少一个扩展名");
                return;
            }

            _manager.Config.CustomCategories[name] = extensions;
            SaveConfig();
            RebuildList();
            nameBox.Text = "";
            extsBox.Text = "";
            StatusText.Text = L10n.T("已保存自定义分类：{0}（{1}）", name, string.Join(", ", extensions));
        };

        RebuildList();

        PagePanel.Children.Add(Card(
            Field(L10n.T("分类名"), nameBox),
            Field(L10n.T("扩展名"), extsBox, L10n.T("保存后主窗口导航会出现「分类名 · 数量」节点，点击按扩展名过滤任务列表。")),
            add,
            listPanel));
    }

    // ------------------------------------------------------------------
    // 2. 网络与限速
    // ------------------------------------------------------------------
    private void BuildQueuePage()
    {
        AddHeader(L10n.T("队列"), L10n.T("队列开关立即启停全部排队任务；每个队列可设父队列（层级）、并发模式、上限、时段窗口与独立每小时配额（C3/G05/G06）。"));

        var toggle = new ToggleSwitch
        {
            Header = L10n.T("队列运行中"),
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

            StatusText.Text = toggle.IsOn ? L10n.T("队列已启动") : L10n.T("队列已停止");
        };

        PagePanel.Children.Add(Card(toggle));

        var policyList = new StackPanel { Spacing = 12 };
        var refresh = new Button { Content = L10n.T("刷新队列") };

        void RebuildPolicies()
        {
            policyList.Children.Clear();
            var queues = _manager.GetQueues();
            if (queues.Count == 0)
            {
                policyList.Children.Add(InfoLine(L10n.T("当前没有任务队列；有任务后这里会出现每个队列的调度设置。")));
                return;
            }

            foreach (var queue in queues)
            {
                _manager.Config.QueuePolicies.TryGetValue(queue, out var existing);

                var depth = QueueTree.DepthOf(_manager.Config, queue);
                var parent = QueueTree.ParentOf(_manager.Config, queue) ?? "";

                var modeBox = new ComboBox { Width = 120 };
                modeBox.Items.Add(new ComboBoxItem { Content = L10n.T("并行"), Tag = "parallel" });
                modeBox.Items.Add(new ComboBoxItem { Content = L10n.T("顺序"), Tag = "sequential" });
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
                    PlaceholderText = L10n.T("留空=不限，如 1G"),
                    Width = 130
                };

                // G05：父队列下拉；「（顶层）」表示上提为根队列。
                var parentBox = new ComboBox { Width = 130 };
                parentBox.Items.Add(new ComboBoxItem { Content = L10n.T("（顶层）"), Tag = "" });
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
                    Content = L10n.T("保存"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Style = (Style)Application.Current.Resources["AccentButtonStyle"]
                };
                var queueName = queue;
                save.Click += (_, _) =>
                {
                    var quotaText = quotaBox.Text.Trim();
                    if (quotaText.Length > 0 && SiphonConfig.ParseSpeedLimit(quotaText) <= 0)
                    {
                        StatusText.Text = L10n.T("队列「{0}」配额「{1}」无法识别，示例：1G / 500M / 0", queueName, quotaText);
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
                    var modeLabel = modeBox.SelectedItem is ComboBoxItem { Content: string text } ? text : L10n.T("并行");
                    var quotaLabel = quotaText.Length > 0 ? L10n.T("，配额 {0}/小时", quotaText) : "";
                    StatusText.Text = L10n.T("队列「{0}」策略已保存：{1}{2}", queueName, modeLabel, quotaLabel);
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
                                Field(L10n.T("父队列"), parentBox),
                                Field(L10n.T("模式"), modeBox),
                                Field(L10n.T("最大并发（0=跟随全局）"), maxBox),
                                Field(L10n.T("时段开始"), startBox),
                                Field(L10n.T("时段结束"), stopBox),
                                Field(L10n.T("每小时配额"), quotaBox),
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
            StatusText.Text = L10n.T("队列列表已刷新");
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
            InfoLine(L10n.T("顺序模式一次只放行一个任务；最大并发为 0 时跟随全局单任务数。时段留空表示不限制，支持跨午夜（如 22:00–06:00）。"))));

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
                           (quota.Exhausted ? L10n.T("（已用尽，本队列已暂停）") : ""),
                    FontSize = 12,
                    Opacity = 0.85
                });
            }

            PagePanel.Children.Add(Card(
                new TextBlock
                {
                    Text = L10n.T("队列配额用量（本小时）"),
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                },
                lines,
                InfoLine(L10n.T("超限后只暂停该队列的任务，其他队列照常下载；整点自动恢复。"))));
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
    private void BuildActionsPage()
    {
        AddHeader(L10n.T("完成动作"), L10n.T("打开 / 退出 / 睡眠 / 关机均真实生效；关机为 30 秒延迟，可 shutdown /a 取消。"));

        var action = new ComboBox { Width = 260 };
        action.Items.Add(new ComboBoxItem { Content = L10n.T("无操作"), Tag = "none" });
        action.Items.Add(new ComboBoxItem { Content = L10n.T("打开下载的文件"), Tag = "openFile" });
        action.Items.Add(new ComboBoxItem { Content = L10n.T("打开所在文件夹"), Tag = "openFolder" });
        action.Items.Add(new ComboBoxItem { Content = L10n.T("完成后退出 Siphon"), Tag = "exit" });
        action.Items.Add(new ComboBoxItem { Content = L10n.T("完成后睡眠（10 秒倒计时确认）"), Tag = "sleep" });
        action.Items.Add(new ComboBoxItem { Content = L10n.T("完成后休眠（10 秒倒计时确认）"), Tag = "hibernate" });
        action.Items.Add(new ComboBoxItem { Content = L10n.T("完成后挂断拨号/VPN（J6）"), Tag = "disconnect" });
        action.Items.Add(new ComboBoxItem { Content = L10n.T("完成后关机（倒计时 + 30 秒延迟）"), Tag = "shutdown" });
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
            Content = L10n.T("完成时播放系统提示音"),
            IsChecked = _manager.Config.CompletionSound
        };

        var apply = new Button { Content = L10n.T("应用完成动作"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            if (action.SelectedItem is ComboBoxItem { Tag: string tag })
            {
                _manager.SetCompletionAction(tag);
            }

            _manager.SetCompletionSound(sound.IsChecked == true);
            StatusText.Text = L10n.T("完成动作已保存");
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("完成后的动作"), action, L10n.T("睡眠使用 PowrProf SetSuspendState；关机执行 shutdown /s /t 30，运行 shutdown /a 可取消。")),
            sound,
            apply,
            InfoLine(L10n.T("提示音使用系统 MessageBeep；退出动作会在所有任务结束后生效。")),
            InfoLine(SystemIntegration.IsElevated
                ? L10n.T("F10 权限：当前已提权（管理员），睡眠/关机通常不受限制。")
                : L10n.T("F10 权限：当前为标准用户；睡眠/关机会先尝试启用 SeShutdownPrivilege，若被组策略禁用则会在提示中给出具体错误码。"))));
    }

    // ------------------------------------------------------------------
    // 7. 调度器
    // ------------------------------------------------------------------
    private void BuildSchedulerPage()
    {
        AddHeader(L10n.T("调度器"), L10n.T("C10：每日时间窗口、一次性开始或启动时启动队列；判定由后台每秒执行，唤醒后会补判定。"));

        var enable = new ToggleSwitch
        {
            Header = L10n.T("启用调度器"),
            IsOn = _manager.Config.SchedulerEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };

        var mode = new ComboBox { Width = 240 };
        mode.Items.Add(new ComboBoxItem { Content = L10n.T("每日时间窗口"), Tag = "daily" });
        mode.Items.Add(new ComboBoxItem { Content = L10n.T("一次性开始"), Tag = "once" });
        mode.Items.Add(new ComboBoxItem { Content = L10n.T("启动时开始队列"), Tag = "startup" });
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
            Content = L10n.T("应用调度器设置"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        apply.Click += (_, _) =>
        {
            var selectedMode = mode.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "daily";
            _manager.SetScheduler(enable.IsOn, selectedMode, startBox.Text.Trim(),
                stopBox.Text.Trim(), onceBox.Text.Trim());
            stateLine.Text = SchedulerSummary();
            StatusText.Text = enable.IsOn ? L10n.T("调度器设置已保存") : L10n.T("调度器已关闭，队列状态保持不变");
        };

        PagePanel.Children.Add(Card(
            enable,
            Field(L10n.T("调度模式"), mode),
            Field(L10n.T("每日开始时间"), startBox, L10n.T("HH:mm；可与停止时间跨午夜（例如 22:00–06:00）。")),
            Field(L10n.T("每日停止时间"), stopBox),
            Field(L10n.T("一次性开始时间"), onceBox, L10n.T("仅“一次性开始”模式使用，格式 yyyy-MM-dd HH:mm。")),
            apply,
            stateLine));

        var startNow = new Button { Content = L10n.T("立即启动队列") };
        startNow.Click += (_, _) =>
        {
            _manager.StartQueue();
            stateLine.Text = SchedulerSummary();
            StatusText.Text = L10n.T("队列已启动（手动）");
        };
        var stopNow = new Button { Content = L10n.T("立即停止队列"), Margin = new Thickness(8, 0, 0, 0) };
        stopNow.Click += (_, _) =>
        {
            _manager.StopQueue();
            stateLine.Text = SchedulerSummary();
            StatusText.Text = L10n.T("队列已停止（手动）");
        };

        PagePanel.Children.Add(Card(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { startNow, stopNow }
            },
            InfoLine(L10n.T("手动启停不会改变调度器配置；每日窗口内手动停止后不会在同一次窗口内被重新启动。"))));

        // C10：失败自动重试。后端 SetAutoRetry 早已就绪，此前没有任何界面入口。
        var retryToggle = new ToggleSwitch
        {
            Header = L10n.T("下载失败自动重试（仅传输类错误）"),
            IsOn = _manager.Config.AutoRetryEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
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
            Content = L10n.T("应用重试设置"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyRetry.Click += (_, _) =>
        {
            _manager.SetAutoRetry(
                retryToggle.IsOn,
                double.IsNaN(retryMax.Value) ? 3 : (int)retryMax.Value,
                double.IsNaN(retryDelay.Value) ? 15 : (int)retryDelay.Value);
            StatusText.Text = retryToggle.IsOn
                ? L10n.T("自动重试已开启：最多 {0} 次，每次间隔 {1} 秒", (int)retryMax.Value, (int)retryDelay.Value)
                : L10n.T("自动重试已关闭");
        };

        PagePanel.Children.Add(Card(
            retryToggle,
            Field(L10n.T("最大重试次数"), retryMax),
            Field(L10n.T("每次重试前等待（秒）"), retryDelay),
            applyRetry,
            InfoLine(L10n.T("404 / 403 / 证书错误等非传输类错误不会重试；片段续传失败会从断点继续。"))));
    }
    private string SchedulerSummary()
    {
        var status = _manager.GetAutomationStatus();
        return L10n.T("队列：{0}", status.QueueRunning ? L10n.T("运行中") : L10n.T("已停止")) + "\n" +
               L10n.T("调度器：{0}", status.SchedulerEnabled ? status.SchedulerMode : L10n.T("已关闭")) + "\n" +
               L10n.T("状态：{0}", status.SchedulerState) + "\n" +
               L10n.T("下一次：{0}", string.IsNullOrWhiteSpace(status.SchedulerNextEvent) ? "—" : status.SchedulerNextEvent) + "\n" +
               L10n.T("本地时间：{0:yyyy-MM-dd HH:mm:ss zzz}", DateTimeOffset.Now);
    }

    // ------------------------------------------------------------------
    // 8. 浏览器扩展
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // 8. 文件类型（对齐 macOS 文件类型页）
    // ------------------------------------------------------------------
}
