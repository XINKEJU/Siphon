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
    private void BuildNetworkPage()
    {
        AddHeader(L10n.T("网络与限速"), L10n.T("限速会同时作用于原生 HTTP 引擎与 aria2（changeGlobalOption）。"));

        var limitBox = new TextBox
        {
            Text = _manager.Config.SpeedLimit,
            PlaceholderText = L10n.T("留空或 0 表示不限速")
        };

        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (text, value) in new[] { (L10n.T("不限速"), ""), ("1 MB/s", "1M"), ("512 KB/s", "512K"), ("256 KB/s", "256K") })
        {
            var button = new Button { Content = text };
            button.Click += (_, _) =>
            {
                limitBox.Text = value;
                StatusText.Text = value.Length == 0 ? L10n.T("已切换为不限速") : L10n.T("已限速到 {0}", text);
                _manager.SetSpeedLimit(value);
            };
            presets.Children.Add(button);
        }

        var apply = new Button { Content = L10n.T("应用限速"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        apply.Click += (_, _) =>
        {
            _manager.SetSpeedLimit(limitBox.Text.Trim());
            StatusText.Text = string.IsNullOrWhiteSpace(limitBox.Text)
                ? L10n.T("已切换为不限速")
                : L10n.T("已应用限速：{0}", limitBox.Text.Trim());
        };

        var idleToggle = new ToggleSwitch
        {
            Header = L10n.T("空闲时自动降速（C5）"),
            IsOn = _manager.Config.IdleLimitEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var idleLimitBox = new TextBox
        {
            Text = _manager.Config.IdleSpeedLimit,
            PlaceholderText = L10n.T("例如 256K")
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
            Header = L10n.T("每小时下载配额（C6）"),
            IsOn = _manager.Config.HourlyQuotaEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var quotaBox = new TextBox
        {
            Text = _manager.Config.HourlyQuota,
            PlaceholderText = L10n.T("例如 2G；达到后暂停到下一个整点")
        };

        var statusLine = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = _manager.GetAutomationStatus().Describe()
        };

        var applyAutomation = new Button
        {
            Content = L10n.T("应用自动化设置"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyAutomation.Click += (_, _) =>
        {
            _manager.SetSpeedLimit(limitBox.Text.Trim());
            _manager.SetIdleLimit(idleToggle.IsOn, idleLimitBox.Text.Trim(),
                double.IsNaN(idleMinutes.Value) ? 5 : (int)idleMinutes.Value);
            _manager.SetHourlyQuota(quotaToggle.IsOn, quotaBox.Text.Trim());
            statusLine.Text = _manager.GetAutomationStatus().Describe();
            StatusText.Text = L10n.T("网络、空闲限速与每小时配额已保存并生效");
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("速度上限"), limitBox, L10n.T("支持 1048576 / 1M / 512K / 0。")),
            presets,
            apply,
            InfoLine(L10n.T("提示：aria2 正在运行时通过 RPC 立即调整；未运行时下次启动带上 --max-overall-download-limit。"))));

        PagePanel.Children.Add(Card(
            idleToggle,
            Field(L10n.T("空闲限速"), idleLimitBox),
            Field(L10n.T("判定空闲所需分钟数"), idleMinutes, L10n.T("使用 GetLastInputInfo 统计键鼠无输入时长。")),
            quotaToggle,
            Field(L10n.T("每小时配额"), quotaBox, L10n.T("按任务实际新增字节累计；超限后暂停活动任务，下一个整点自动恢复。")),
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
            PlaceholderText = L10n.T("留空=同内网"),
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
                mapList.Children.Add(InfoLine(L10n.T("当前没有端口映射。")));
                mapStatus.Text = PortMapper.Shared.LastError ?? "";
                return;
            }

            foreach (var mapping in mappings)
            {
                var remove = new Button { Content = L10n.T("删除"), FontSize = 11 };
                var proto = mapping.Protocol;
                var externalPort = mapping.ExternalPort;
                remove.Click += async (_, _) =>
                {
                    try
                    {
                        var ok = await PortMapper.Shared.UnmapAsync(proto, externalPort);
                        StatusText.Text = ok ? L10n.T("端口映射已删除") : L10n.T("网关拒绝删除（映射可能已过期）");
                    }
                    catch (Exception ex)
                    {
                        StatusText.Text = L10n.T("删除失败：{0}", ex.Message);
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

        var mapAdd = new Button { Content = L10n.T("添加映射") };
        mapAdd.Click += async (_, _) =>
        {
            if (double.IsNaN(mapInternal.Value) || mapInternal.Value <= 0)
            {
                mapStatus.Text = L10n.T("先填内网端口");
                return;
            }

            mapAdd.IsEnabled = false;
            mapStatus.Text = L10n.T("正在向网关申请映射…");
            try
            {
                var protocol = mapProtocol.SelectedIndex == 1 ? "udp" : "tcp";
                var internalPort = (int)mapInternal.Value;
                int? externalPort = double.IsNaN(mapExternal.Value) || mapExternal.Value <= 0
                    ? null
                    : (int)mapExternal.Value;
                var mapping = await PortMapper.Shared.MapAsync(protocol, internalPort, externalPort);
                mapStatus.Text = L10n.T("已映射：{0} · 外网 {1}:{2}", mapping.Method, mapping.ExternalIp, mapping.ExternalPort);
                StatusText.Text = L10n.T("端口映射已添加");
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
            Field(L10n.T("协议"), mapProtocol),
            Field(L10n.T("内网端口"), mapInternal, L10n.T("BT 做种默认监听 6881。")),
            Field(L10n.T("外网端口"), mapExternal),
            mapAdd,
            mapList,
            mapStatus,
            InfoLine(L10n.T("先试 NAT-PMP（UDP 5351），再试 UPnP IGD；没有可用网关时明确报错，不会伪造成功。")),
            InfoLine(L10n.T("映射只对当前路由器有效，租期 2 小时；重启后请重新添加。"))));

        // ---------------- H6 / H10 / H13 / E16：BT 与全局上传 ----------------
        var uploadBox = new TextBox
        {
            Text = _manager.Config.GlobalUploadLimit,
            PlaceholderText = L10n.T("留空或 0 表示不限上传")
        };
        var uploadApply = new Button { Content = L10n.T("应用上传限速") };
        uploadApply.Click += (_, _) =>
        {
            _manager.SetGlobalUploadLimit(uploadBox.Text.Trim());
            StatusText.Text = string.IsNullOrWhiteSpace(uploadBox.Text)
                ? L10n.T("已切换为不限上传")
                : L10n.T("已应用上传限速：{0}", uploadBox.Text.Trim());
        };

        var sequentialToggle = new ToggleSwitch
        {
            Header = L10n.T("新种子任务顺序下载（H10）"),
            IsOn = _manager.Config.SequentialDownload,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        sequentialToggle.Toggled += (_, _) => _manager.SetSequentialDownload(sequentialToggle.IsOn);

        var dhtToggle = new ToggleSwitch
        {
            Header = "DHT",
            IsOn = _manager.Config.BtDhtEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var lsdToggle = new ToggleSwitch
        {
            Header = L10n.T("LSD（本地节点发现）"),
            IsOn = _manager.Config.BtLsdEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var pexToggle = new ToggleSwitch
        {
            Header = L10n.T("PEX（节点交换）"),
            IsOn = _manager.Config.BtPexEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var btApply = new Button { Content = L10n.T("应用 BT 安全开关") };
        btApply.Click += (_, _) =>
        {
            _manager.SetBtSecurity(dhtToggle.IsOn, lsdToggle.IsOn, pexToggle.IsOn);
            StatusText.Text = L10n.T("BT 安全开关已保存；改动在 aria2 下次启动时生效");
        };

        var uaToggle = new ToggleSwitch
        {
            Header = L10n.T("新建任务使用默认浏览器 User-Agent（E16）"),
            IsOn = _manager.Config.DefaultBrowserUserAgent,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        uaToggle.Toggled += (_, _) => _manager.SetDefaultBrowserUserAgent(uaToggle.IsOn);

        // ---------------- H9：公共 tracker 注入 ----------------
        var publicTrackerToggle = new ToggleSwitch
        {
            Header = L10n.T("注入公共 tracker（H9）"),
            IsOn = _manager.Config.PublicTrackersEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var customTrackersBox = new TextBox
        {
            Header = L10n.T("补充 tracker（逗号 / 换行分隔）"),
            Text = _manager.Config.PublicTrackersCustom,
            PlaceholderText = L10n.T("udp://tracker.example.com:6969/announce"),
            Height = 72,
            AcceptsReturn = true
        };
        var trackersApply = new Button { Content = L10n.T("应用 tracker 设置") };
        trackersApply.Click += (_, _) =>
        {
            _manager.SetPublicTrackers(publicTrackerToggle.IsOn, customTrackersBox.Text);
            StatusText.Text = L10n.T("tracker 设置已保存；对之后添加的 BT / 磁力任务生效。");
        };

        // ---------------- H15：监视文件夹 ----------------
        var watchBox = new TextBox
        {
            Header = L10n.T("监视文件夹（H15，每行一个）"),
            Text = string.Join("\r\n", _manager.Config.WatchDirectories),
            PlaceholderText = L10n.T("目录里出现新的 .torrent 文件即自动入队"),
            Height = 90,
            AcceptsReturn = true
        };
        var watchApply = new Button { Content = L10n.T("应用监视文件夹") };
        watchApply.Click += (_, _) =>
        {
            var directories = watchBox.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(dir => dir.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _manager.SetWatchDirectories(directories);
            StatusText.Text = directories.Count == 0
                ? L10n.T("监视文件夹已清空")
                : L10n.T("已监视 {0} 个文件夹；新出现的 .torrent 会自动入队", directories.Count);
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("全局上传限速"), uploadBox, L10n.T("只作用于 aria2 / BT 做种（max-overall-upload-limit）；aria2 运行中立即生效。")),
            uploadApply,
            sequentialToggle,
            InfoLine(L10n.T("顺序下载按分片顺序连续落盘，边下边看更流畅；对机械硬盘可能略微增加碎片。")),
            dhtToggle,
            lsdToggle,
            pexToggle,
            btApply,
            InfoLine(L10n.T("DHT / LSD / PEX 通过 aria2 启动参数生效，改动后需重启 aria2（重启应用即可）。")),
            uaToggle,
            publicTrackerToggle,
            customTrackersBox,
            trackersApply,
            watchBox,
            watchApply,
            InfoLine(L10n.T("监视文件夹改动立即生效；已存在的 .torrent 不会重复入队。"))));

        RefreshMappings();
    }

    // ------------------------------------------------------------------
    // 3. 队列
    // ------------------------------------------------------------------
    // 「文件类型」的分组目录已下沉 Core（BrowserCaptureTypes.Groups），
    // 白名单全集 Default 由同一份分组平铺生成——单一事实来源，无需再校验一致性。
    private void BuildFileTypesPage()
    {
        AddHeader(L10n.T("文件类型"), L10n.T("这里决定哪些下载会自动交给 Siphon。改动立即生效，不需要重启浏览器。"));

        // 白名单为空表示不限制，等价于「全部接管」；这与扩展握手读到的语义一致。
        var configured = _manager.Config.CaptureExtensions;
        var enabled = new HashSet<string>(
            configured.Count == 0 ? BrowserCaptureTypes.Default : configured.Select(BrowserCaptureTypes.Normalize),
            StringComparer.OrdinalIgnoreCase);
        var repainters = new List<Action>();

        var status = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };

        void RefreshStatus()
        {
            var current = _manager.Config.CaptureExtensions;
            status.Text = current.Count == 0
                ? L10n.T("未设置白名单：{0} 种类型全部接管。", BrowserCaptureTypes.Default.Length)
                : enabled.Count == 0
                    ? L10n.T("白名单为空即不限制；取消勾选不会关闭接管，只会缩小范围。")
                    : L10n.T("已接管 {0} 种类型。", enabled.Count);
        }

        List<string> CurrentExtensions()
        {
            var known = BrowserCaptureTypes.Default.Where(enabled.Contains).ToList();
            if (known.Count == BrowserCaptureTypes.Default.Length && enabled.Count == known.Count)
            {
                return new List<string>();
            }

            var extras = enabled.Except(BrowserCaptureTypes.Default, StringComparer.OrdinalIgnoreCase)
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
                    chip, $"{type}：{(on ? L10n.T("已接管，点击取消") : L10n.T("未接管，点击加入"))}");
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
        foreach (var group in BrowserCaptureTypes.Groups)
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
            Text = L10n.T("自定义"),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = 0.75
        });
        extrasSection.Children.Add(extrasFlow);
        groups.Children.Add(extrasSection);

        void ShowExtras()
        {
            var extras = enabled.Except(BrowserCaptureTypes.Default, StringComparer.OrdinalIgnoreCase)
                .OrderBy(type => type, StringComparer.OrdinalIgnoreCase)
                .ToList();
            extrasFlow.Children.Clear();
            foreach (var type in extras)
            {
                extrasFlow.Children.Add(MakeChip(type));
            }

            extrasSection.Visibility = extras.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        var newType = new TextBox { PlaceholderText = L10n.T("添加类型，例如 ISO"), Width = 200 };
        var addType = new Button { Content = L10n.T("添加") };
        void AddType()
        {
            var type = BrowserCaptureTypes.Normalize(newType.Text);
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

        var allOn = new Button { Content = L10n.T("全部接管") };
        allOn.Click += (_, _) =>
        {
            enabled.Clear();
            foreach (var type in BrowserCaptureTypes.Default)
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
            InfoLine(L10n.T("点标签切换是否接管；白名单为空时等于不限制。扩展读取 /rules 握手，改完无需重启浏览器。"))));

        // 排除站点与最小体积：与 macOS 同一页维护，扩展页不再重复。
        var sitesBox = new TextBox
        {
            AcceptsReturn = true,
            Height = 96,
            TextWrapping = TextWrapping.Wrap,
            Text = string.Join(Environment.NewLine, _manager.Config.ExcludedSites),
            PlaceholderText = L10n.T("每行一个域名后缀，例如 example.com")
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
            Content = L10n.T("应用接管规则"),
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
            StatusText.Text = L10n.T("接管规则已保存：{0} 种类型 · ", _manager.Config.CaptureExtensions.Count)
                              + L10n.T("{0} 个排除站点 · ", _manager.Config.ExcludedSites.Count)
                              + L10n.T("{0} KB 起", bytes / 1024);
        };

        PagePanel.Children.Add(Card(
            new TextBlock { Text = L10n.T("排除站点"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            sitesBox,
            Field(L10n.T("最小体积（KB，0 表示不限制）"), minBox),
            applyRules,
            InfoLine(L10n.T("命中排除站点时网关返回 403 site_excluded，扩展不会把下载交过来。"))));
    }

    // ------------------------------------------------------------------
    // 网盘解锁（Debrid / C20 · I1）
    // ------------------------------------------------------------------
    private void BuildDebridPage()
    {
        AddHeader(L10n.T("网盘解锁（Debrid）"),
            L10n.T("保存 API Key 后可查询账户状态；开启自动解锁后，磁力任务开始时会先用网盘换成直链再下载。") +
            L10n.T("Key 保存在 %LOCALAPPDATA%\\Siphon\\debrid-keys.json（仅当前用户可读写）。"));

        var autoToggle = new ToggleSwitch
        {
            Header = L10n.T("磁力任务自动解锁（I1）"),
            IsOn = _manager.Config.DebridAutoUnlock,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var applyToggle = new Button { Content = L10n.T("应用") };
        applyToggle.Click += (_, _) =>
        {
            _manager.SetDebridAutoUnlock(autoToggle.IsOn);
            StatusText.Text = autoToggle.IsOn ? L10n.T("已开启磁力自动解锁") : L10n.T("已关闭磁力自动解锁");
        };

        PagePanel.Children.Add(Card(autoToggle, applyToggle,
            InfoLine(L10n.T("对每个已配置 Key 的提供商依次尝试，第一个成功即采纳；") +
                     L10n.T("全部失败或未配置 Key 时按原磁力链接继续，不会阻塞任务。"))));

        var service = new DebridService();
        foreach (var provider in DebridService.Providers)
        {
            var keyBox = new PasswordBox
            {
                PlaceholderText = L10n.T("粘贴 {0} 的 API Key", provider.DisplayName)
            };
            var saved = DebridService.ReadKey(provider.Id);
            if (!string.IsNullOrWhiteSpace(saved))
            {
                keyBox.Password = saved;
            }

            var hint = InfoLine(saved is null ? L10n.T("未配置 Key") : L10n.T("已保存 Key"));
            var save = new Button { Content = L10n.T("保存") };
            var remove = new Button { Content = L10n.T("删除") };
            var test = new Button
            {
                Content = L10n.T("测试账户"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };

            save.Click += (_, _) =>
            {
                try
                {
                    service.SetKey(provider.Id, keyBox.Password.Trim());
                    hint.Text = L10n.T("已保存 Key");
                    StatusText.Text = L10n.T("{0} Key 已保存", provider.DisplayName);
                }
                catch (Exception ex)
                {
                    hint.Text = L10n.T("保存失败：") + ex.Message;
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

                    hint.Text = ok ? L10n.T("已删除 Key") : L10n.T("本来就没有保存 Key");
                    StatusText.Text = L10n.T("{0} Key 已删除", provider.DisplayName);
                }
                catch (Exception ex)
                {
                    hint.Text = L10n.T("删除失败：") + ex.Message;
                }
            };
            test.Click += async (_, _) =>
            {
                test.IsEnabled = false;
                hint.Text = L10n.T("正在查询账户状态…");
                try
                {
                    var account = await service.StatusAsync(provider.Id, null, CancellationToken.None);
                    hint.Text = L10n.T("账户 {0} · {1}", account.Username, account.IsPremium ? "Premium" : L10n.T("免费")) +
                                (string.IsNullOrWhiteSpace(account.Expires) ? "" : L10n.T(" · 到期 {0}", account.Expires));
                    StatusText.Text = L10n.T("{0} 账户查询成功", provider.DisplayName);
                }
                catch (Exception ex)
                {
                    hint.Text = L10n.T("查询失败：") + ex.Message;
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
                Field("API Key", keyBox, L10n.T("注册 / 获取 Key：{0}", provider.SignupUrl)),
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
        var refreshTransfers = new Button { Content = L10n.T("刷新列表") };
        refreshTransfers.Click += async (_, _) =>
        {
            refreshTransfers.IsEnabled = false;
            transfersList.Items.Clear();
            transfersStatus.Text = L10n.T("正在获取…");
            try
            {
                var providerId = transfersProvider.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "";
                var node = await service.ListAsync(providerId, null, CancellationToken.None);
                if (node is not JsonArray array || array.Count == 0)
                {
                    transfersStatus.Text = L10n.T("该账户当前没有任何种子 / transfer。");
                    return;
                }

                foreach (var item in array.OfType<JsonObject>())
                {
                    var name = item["filename"]?.ToString() ?? item["name"]?.ToString()
                        ?? item["title"]?.ToString() ?? L10n.T("(未命名)");
                    var progress = item["progress"]?.ToString() ?? item["percent"]?.ToString() ?? "";
                    var state = item["status"]?.ToString() ?? "";
                    transfersList.Items.Add(new ComboBoxItem
                    {
                        Content = $"{name}{(progress.Length > 0 ? $"  ·  {progress}%" : "")}" +
                                  (state.Length > 0 ? $"  ·  {state}" : "")
                    });
                }

                transfersStatus.Text = L10n.T("共 {0} 项（仅展示，管理请在对应服务商网页操作）。", array.Count);
            }
            catch (Exception ex)
            {
                transfersStatus.Text = L10n.T("获取失败：") + ex.Message;
            }
            finally
            {
                refreshTransfers.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("查看账户任务"), transfersProvider),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { refreshTransfers } },
            transfersList,
            transfersStatus,
            InfoLine(L10n.T("字段按服务商返回格式自动适配（filename/name/title、progress、status）；没有 Key 或未生效时会明确报错。"))));
    }

    // ------------------------------------------------------------------
    // 归档（D11）
    // ------------------------------------------------------------------
    private void BuildArchivesPage()
    {
        AddHeader(L10n.T("归档"),
            L10n.T("zip / tar / 7z / rar 的解压、校验与修复。zip 与 tar 用内置实现；") +
            L10n.T("7z 与 rar 需要 7z.exe（留空则从 PATH 与 Program Files 自动查找）。"));

        var autoToggle = new ToggleSwitch
        {
            Header = L10n.T("下载完成后自动解压（D11）"),
            IsOn = _manager.Config.AutoExtractArchives,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var passwordBox = new TextBox
        {
            Text = _manager.Config.ArchivePassword,
            PlaceholderText = L10n.T("归档密码（无密码可留空）")
        };
        var passwordListBox = new TextBox
        {
            AcceptsReturn = true,
            Height = 96,
            Text = string.Join(Environment.NewLine, _manager.Config.ArchivePasswords),
            PlaceholderText = L10n.T("密码列表，每行一个；解压或校验遇密码错误时按顺序自动尝试")
        };
        var sevenZipBox = new TextBox
        {
            Text = _manager.Config.SevenZipPath,
            PlaceholderText = L10n.T("7z.exe 路径，留空自动查找")
        };
        var apply = new Button
        {
            Content = L10n.T("应用设置"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        apply.Click += (_, _) =>
        {
            _manager.SetArchiveSettings(autoToggle.IsOn, passwordBox.Text, sevenZipBox.Text.Trim(),
                passwordListBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            StatusText.Text = L10n.T("归档设置已保存并生效");
        };

        var sevenZip = ArchiveManager.Resolve7z();
        PagePanel.Children.Add(Card(
            autoToggle,
            Field(L10n.T("归档密码"), passwordBox),
            Field(L10n.T("归档密码列表"), passwordListBox),
            Field(L10n.T("7z 路径"), sevenZipBox),
            apply,
            InfoLine(sevenZip is null
                ? L10n.T("未找到 7z.exe：7z / rar 解压与校验会明确报错。")
                : L10n.T("检测到 7z：{0}", sevenZip)),
            InfoLine(L10n.T("自动解压会把归档解压到同名子目录（例如 pack.7z → pack\\）；失败只记日志，不影响任务状态。"))));

        // ---------------- 归档工具：校验 / 解压 / 修复 ----------------
        var pathBox = new TextBox { PlaceholderText = L10n.T("归档完整路径，例如 D:\\Downloads\\pack.7z") };
        var toolPassword = new TextBox { PlaceholderText = L10n.T("归档密码（可留空）") };
        var toolStatus = InfoLine("");

        async Task<string?> ToolTargetAsync()
        {
            var path = pathBox.Text.Trim();
            if (path.Length == 0 || !File.Exists(path))
            {
                toolStatus.Text = L10n.T("文件不存在，请先填写完整路径。");
                return null;
            }

            return path;
        }

        var testButton = new Button { Content = L10n.T("校验完整性") };
        testButton.Click += async (_, _) =>
        {
            var path = await ToolTargetAsync();
            if (path is null)
            {
                return;
            }

            testButton.IsEnabled = false;
            toolStatus.Text = L10n.T("正在校验…");
            try
            {
                var report = await ArchiveManager.TestAsync(path,
                    string.IsNullOrWhiteSpace(toolPassword.Text) ? null : toolPassword.Text);
                toolStatus.Text = report.Ok
                    ? L10n.T("校验通过：{0} 项全部完好。", report.Passed.Count)
                    : L10n.T("校验失败：{0} 项损坏 —— ", report.Errors.Count) + string.Join("; ", report.Errors.Take(3));
            }
            catch (Exception ex)
            {
                toolStatus.Text = L10n.T("校验出错：") + ex.Message;
            }
            finally
            {
                testButton.IsEnabled = true;
            }
        };

        var extractButton = new Button { Content = L10n.T("解压到同名子目录") };
        extractButton.Click += async (_, _) =>
        {
            var path = await ToolTargetAsync();
            if (path is null)
            {
                return;
            }

            extractButton.IsEnabled = false;
            toolStatus.Text = L10n.T("正在解压…");
            try
            {
                var output = Path.Combine(
                    Path.GetDirectoryName(path) ?? ".",
                    ArchiveManager.OutputDirectoryName(path));
                var written = await ArchiveManager.ExtractAsync(path, output,
                    string.IsNullOrWhiteSpace(toolPassword.Text) ? null : toolPassword.Text);
                toolStatus.Text = L10n.T("已解压 {0} 个文件到 {1}", written.Count, output);
            }
            catch (Exception ex)
            {
                toolStatus.Text = L10n.T("解压失败：") + ex.Message;
            }
            finally
            {
                extractButton.IsEnabled = true;
            }
        };

        var repairButton = new Button { Content = L10n.T("修复归档") };
        repairButton.Click += async (_, _) =>
        {
            var path = await ToolTargetAsync();
            if (path is null)
            {
                return;
            }

            repairButton.IsEnabled = false;
            toolStatus.Text = L10n.T("正在修复…");
            try
            {
                var output = Path.Combine(
                    Path.GetDirectoryName(path) ?? ".",
                    Path.GetFileNameWithoutExtension(path) + ".repair");
                var destination = await ArchiveManager.RepairAsync(path, output,
                    string.IsNullOrWhiteSpace(toolPassword.Text) ? null : toolPassword.Text);
                toolStatus.Text = L10n.T("已重建完好归档：{0}", destination);
            }
            catch (Exception ex)
            {
                toolStatus.Text = L10n.T("修复失败：") + ex.Message;
            }
            finally
            {
                repairButton.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            new TextBlock
            {
                Text = L10n.T("归档工具"),
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            },
            Field(L10n.T("归档路径"), pathBox),
            Field(L10n.T("密码"), toolPassword),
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
        AddHeader(L10n.T("站点登录"),
            L10n.T("为需要 HTTP Basic 认证的站点保存凭据。下载请求命中主机时自动附加 Authorization 头") +
            L10n.T("（原生引擎逐请求附带，aria2 任务通过 http-user / http-passwd 下发）。") +
            L10n.T("存储在 %LOCALAPPDATA%\\Siphon\\site-logins.json（仅当前用户可读写）。"));

        var hostBox = new TextBox { PlaceholderText = L10n.T("例如 example.com 或 *.example.com") };
        var userBox = new TextBox { PlaceholderText = L10n.T("用户名") };
        var passBox = new PasswordBox { PlaceholderText = L10n.T("密码") };
        var listPanel = new StackPanel { Spacing = 6 };
        var listStatus = InfoLine("");

        void RefreshList()
        {
            listPanel.Children.Clear();
            var logins = SiteLogins.All();
            if (logins.Count == 0)
            {
                listPanel.Children.Add(InfoLine(L10n.T("还没有保存任何站点登录。")));
                return;
            }

            foreach (var login in logins)
            {
                var remove = new Button { Content = L10n.T("删除"), FontSize = 11 };
                var host = login.Host;
                remove.Click += (_, _) =>
                {
                    SiteLogins.Remove(host);
                    StatusText.Text = L10n.T("已删除站点登录：{0}", host);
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
                                   (string.IsNullOrEmpty(login.Password) ? L10n.T("（无密码）") : ""),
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
            Content = L10n.T("保存登录"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        add.Click += (_, _) =>
        {
            try
            {
                var normalized = SiteLogins.Set(hostBox.Text, userBox.Text.Trim(), passBox.Password);
                StatusText.Text = L10n.T("已保存站点登录：{0}", normalized);
                hostBox.Text = "";
                userBox.Text = "";
                passBox.Password = "";
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("保存失败：") + ex.Message;
                return;
            }

            RefreshList();
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("主机"), hostBox, L10n.T("支持 *.example.com 通配子域。")),
            Field(L10n.T("用户名"), userBox),
            Field(L10n.T("密码"), passBox),
            add,
            listPanel,
            InfoLine(L10n.T("下一次下载请求即生效（凭据表按文件修改时间自动刷新），无需重启应用。"))));

        RefreshList();
    }
    private void BuildBrowserPage()
    {
        AddHeader(L10n.T("浏览器扩展"), L10n.T("本地网关与 Click'n'Load 2 均只监听回环地址；扩展本体复用 macos/Resources/BrowserExtension（Chromium / Firefox MV3）。"));

        var cnlToggle = new ToggleSwitch
        {
            Header = L10n.T("Click'n'Load 2 接收端（127.0.0.1:9666）"),
            IsOn = _manager.Config.ClickNLoadEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var passwordBox = new TextBox
        {
            Text = _manager.Config.ClickNLoadPassword,
            PlaceholderText = L10n.T("解密口令")
        };
        var cnlStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = ClickNLoadServer.Current is null
                ? L10n.T("接收端未启动")
                : L10n.T("接收端运行中 · 端口 {0}", ClickNLoadServer.Current.Port)
        };

        var applyCnl = new Button
        {
            Content = L10n.T("应用 Click'n'Load 设置"),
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
                    ? L10n.T("接收端运行中 · 端口 {0}", server?.Port ?? 9666)
                    : L10n.T("接收端已停止");
                StatusText.Text = L10n.T("Click'n'Load 设置已保存");
            }
            catch (Exception ex)
            {
                cnlStatus.Text = L10n.T("启动失败：{0}", ex.Message);
                StatusText.Text = L10n.T("Click'n'Load 启动失败");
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

        var reregister = new Button { Content = L10n.T("重新注册浏览器接管") };
        reregister.Click += (_, _) =>
        {
            NativeMessagingRegistrar.EnsureRegistered();
            var changed = BrowserExtensionInstaller.Prepare();
            nmStatus.Text = NativeMessagingRegistrar.Describe() + Environment.NewLine + Environment.NewLine +
                            BrowserExtensionInstaller.Describe();
            StatusText.Text = changed.Count > 0
                ? L10n.T("已重新注册；扩展目录有更新，请在浏览器扩展页点一次「重新加载」")
                : L10n.T("已重新注册浏览器接管");
        };

        var openExtensionFolder = new Button { Content = L10n.T("打开扩展目录") };
        openExtensionFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(BrowserExtensionInstaller.ChromiumDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe",
                    $"\"{BrowserExtensionInstaller.ChromiumDirectory}\""));
                StatusText.Text = L10n.T("已打开扩展目录");
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("打开扩展目录失败：{0}", ex.Message);
            }
        };

        var copyExtensionPath = new Button { Content = L10n.T("复制扩展目录路径") };
        copyExtensionPath.Click += (_, _) =>
        {
            try
            {
                var package = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(BrowserExtensionInstaller.ChromiumDirectory);
                global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                StatusText.Text = L10n.T("已复制扩展目录路径");
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("复制失败：{0}", ex.Message);
            }
        };

        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("网关端口：127.0.0.1:17801（Bearer 令牌）")),
            InfoLine(L10n.T("令牌文件：{0}", SiphonPaths.TokenFile)),
            InfoLine(L10n.T("Native Messaging 目录：{0}", SiphonPaths.NativeMessagingDir)),
            nmStatus,
            InfoLine(L10n.T("安装扩展：Chrome / Edge 打开扩展页 → 开启「开发者模式」→「加载已解压的扩展程序」→ 选上面的扩展目录；") +
                     L10n.T("Firefox 打开 about:debugging → 临时载入附加组件 → 选 Firefox 目录或 .xpi。")),
            reregister,
            openExtensionFolder,
            copyExtensionPath));


        PagePanel.Children.Add(Card(
            cnlToggle,
            Field(L10n.T("Click'n'Load 口令"), passwordBox,
                L10n.T("AES-128-CBC；密钥 = SHA256(口令) 前 16 字节，IV = 密钥。兼容旧实现时会再尝试 MD5(口令)。")),
            applyCnl,
            cnlStatus,
            InfoLine(L10n.T("扩展侧：与 macOS 共用 macos/Resources/BrowserExtension（Manifest V3，含 downloads 接管、Native Messaging、媒体嗅探）。")),
            InfoLine(L10n.T("未加密的明文 POST 会被拒绝；跨站页面不知道口令就无法注入任务。"))));
    }

    // ------------------------------------------------------------------
    // 8b. 远程控制（G08）
    // ------------------------------------------------------------------
    private void BuildRemotePage()
    {
        AddHeader(L10n.T("远程控制"),
            L10n.T("在 LAN 内用浏览器控制 Siphon（D11）。自签证书 + 8 位配对码；配对成功后签发 Bearer 令牌。"));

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
        var qrHolder = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var qrUrlText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11, IsTextSelectionEnabled = true };

        void Refresh()
        {
            var current = server.Status;
            stateText.Text = current.Running
                ? L10n.T("运行中：{0}", current.Url)
                : L10n.T("未启动。开启后仅监听局域网，配对码 5 分钟内有效。");
            urlText.Text = current.Running ? current.Url : "";
            var devices = server.Devices;
            deviceList.Children.Clear();
            if (devices.Count == 0)
            {
                deviceList.Children.Add(InfoLine(L10n.T("还没有已配对设备。")));
            }
            else
            {
                foreach (var device in devices)
                {
                    var remove = new Button { Content = L10n.T("吊销"), FontSize = 11 };
                    var id = device.Id;
                    remove.Click += (_, _) =>
                    {
                        var removed = server.RevokeDevices(id);
                        StatusText.Text = removed > 0 ? L10n.T("已吊销该设备") : L10n.T("设备已不在列表中");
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
                ? L10n.T("配对码（5 分钟内有效）：{0}", current.PairCode)
                : current.Running
                    ? L10n.T("配对码已过期，点「重新生成配对码」。")
                    : "";
            fingerText.Text = current.Fingerprint.Length > 0 ? L10n.T("证书指纹：{0}", current.Fingerprint) : "";

            qrHolder.Children.Clear();
            qrUrlText.Text = "";
            if (current.Running && !string.IsNullOrEmpty(current.PairCode))
            {
                var pairUrl = current.Url.TrimEnd('/') + "/?code=" + current.PairCode;
                try
                {
                    qrHolder.Children.Add(BuildQrView(QrEncoder.Encode(pairUrl)));
                    qrHolder.Children.Add(new TextBlock
                    {
                        Text = L10n.T("手机相机扫描后自动打开页面并提交配对码。"),
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 320,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    qrUrlText.Text = pairUrl;
                }
                catch
                {
                    // 二维码渲染失败时保持只有文本配对码可用。
                }
            }
        }

        var toggle = new ToggleSwitch { Header = L10n.T("启用远程控制"), IsOn = status.Running };
        toggle.Toggled += async (_, _) =>
        {
            try
            {
                if (toggle.IsOn)
                {
                    server.RegisterManager(_manager);
                    var value = double.IsNaN(portBox.Value) ? RemoteControlServer.DefaultPort : (int)portBox.Value;
                    var started = await server.StartAsync(value);
                    StatusText.Text = L10n.T("远程控制已启动：{0}", started.Url);
                }
                else
                {
                    await server.StopAsync();
                    StatusText.Text = L10n.T("远程控制已停止");
                }
            }
            catch (Exception ex)
            {
                toggle.IsOn = server.Status.Running;
                StatusText.Text = L10n.T("远程控制失败：{0}", ex.Message);
            }

            Refresh();
        };

        var regenerate = new Button { Content = L10n.T("重新生成配对码") };
        regenerate.Click += (_, _) =>
        {
            if (!server.Status.Running)
            {
                StatusText.Text = L10n.T("先启用远程控制");
                return;
            }

            var code = server.BeginPairing();
            StatusText.Text = L10n.T("新配对码：{0}（5 分钟有效）", code);
            Refresh();
        };

        var openInBrowser = new Button { Content = L10n.T("在浏览器打开") };
        openInBrowser.Click += (_, _) =>
        {
            var url = server.Status.Url;
            if (string.IsNullOrEmpty(url))
            {
                StatusText.Text = L10n.T("先启用远程控制");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("打开失败：{0}", ex.Message);
            }
        };

        var revokeAll = new Button { Content = L10n.T("吊销全部设备") };
        revokeAll.Click += (_, _) =>
        {
            var removed = server.RevokeDevices();
            StatusText.Text = removed > 0 ? L10n.T("已吊销 {0} 台设备", removed) : L10n.T("没有可吊销的设备");
            Refresh();
        };

        PagePanel.Children.Add(Card(
            toggle,
            Field(L10n.T("端口"), portBox),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { regenerate, openInBrowser, revokeAll }
            },
            stateText,
            urlText,
            pairText,
            qrHolder,
            qrUrlText,
            fingerText));

        PagePanel.Children.Add(Card(
            new TextBlock { Text = L10n.T("已配对设备"), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
            deviceList,
            InfoLine(L10n.T("令牌保存在 paired.json（仅当前用户可读）；吊销后该设备的请求立即 401。"))));

        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("自签证书首次访问时浏览器会警告「不安全」，这是预期的：接受后即受指纹保护。")),
            InfoLine(L10n.T("远程控制台与本地 REST 共用同一套任务操作，不额外开放端口。")),
            InfoLine(L10n.T("也可以用 CLI 启动：siphon feature remote-start --port 17803"))));

        Refresh();
    }

    /// <summary>L6：把 QR 矩阵渲染成 WinUI 网格（深色模块 = 黑色格子，白底保证可扫）。</summary>
    private static FrameworkElement BuildQrView(QrCodeMatrix matrix, double moduleSize = 6)
    {
        var grid = new Grid
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        for (var i = 0; i < matrix.Size; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(moduleSize) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(moduleSize) });
        }

        var dark = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black);
        for (var y = 0; y < matrix.Size; y++)
        {
            for (var x = 0; x < matrix.Size; x++)
            {
                if (!matrix.GetModule(x, y))
                {
                    continue;
                }

                var cell = new Border { Background = dark };
                Grid.SetRow(cell, y);
                Grid.SetColumn(cell, x);
                grid.Children.Add(cell);
            }
        }

        return grid;
    }

    // ------------------------------------------------------------------
    // 8c. 插件（G13）
    // ------------------------------------------------------------------
}
