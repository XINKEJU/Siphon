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
    private void BuildAppearancePage()
    {
        AddHeader(L10n.T("外观"), L10n.T("10 套内置配色与 100–200% 缩放；选择后立即生效并写入 config.json。"));

        var mode = new RadioButtons { Header = L10n.T("明暗模式") };
        mode.Items.Add(L10n.T("跟随系统"));
        mode.Items.Add(L10n.T("浅色"));
        mode.Items.Add(L10n.T("深色"));
        mode.SelectedIndex = _manager.Config.ThemeMode switch
        {
            "light" => 1,
            "dark" => 2,
            _ => 0
        };

        var palette = new ComboBox { Width = 260, Header = L10n.T("主题配色") };
        foreach (var theme in ThemeManager.Themes)
        {
            palette.Items.Add(new ComboBoxItem { Content = theme.DisplayName, Tag = theme.Id });
        }

        palette.SelectedIndex = Math.Max(0, ThemeManager.Themes.ToList()
            .FindIndex(theme => string.Equals(theme.Id, _manager.Config.ThemeId,
                StringComparison.OrdinalIgnoreCase)));

        // E9：窗口材质。macOS 的 Liquid Glass 无 Windows 等价 API，这里给最接近的四种。
        var material = new ComboBox { Width = 260, Header = L10n.T("窗口材质") };
        foreach (var (tag, label) in new[]
                 {
                     ("mica", L10n.T("云母（Mica，默认）")),
                     ("acrylic", L10n.T("亚克力（Acrylic）")),
                     ("glass", L10n.T("玻璃（近似 Liquid Glass）")),
                     ("solid", L10n.T("纯色（Solid，省电）"))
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
            Header = L10n.T("界面缩放"),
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
            Content = L10n.T("应用外观设置"),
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
            StatusText.Text = L10n.T("外观已应用：{0} · {1}", ThemeManager.Find(themeId).DisplayName, zoomText.Text);
        };

        var customActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var importTheme = new Button { Content = L10n.T("导入自定义主题（JSON / Base16 / pywal）…") };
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
                StatusText.Text = L10n.T("已导入自定义主题：{0}（{1}）", imported.Name, imported.Format);
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("导入失败：{0}", ex.Message);
            }
        };

        var removeTheme = new Button { Content = L10n.T("移除自定义主题") };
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
            StatusText.Text = L10n.T("已移除自定义主题，恢复 Siphon 默认配色");
        };
        customActions.Children.Add(importTheme);
        customActions.Children.Add(removeTheme);

        // E6：92 个 TSV 语言目录（含英文回退），选择后立即切换 FlowDirection 并持久化。
        var locale = Localization.Shared;
        var language = new ComboBox { Width = 260, Header = L10n.T("界面语言（含 RTL）") };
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
            StatusText.Text = L10n.T("界面语言：{0}", locale.Current) + (locale.IsRtl ? L10n.T("（RTL）") : "");
        };

        PagePanel.Children.Add(Card(mode, palette, material, zoom, zoomText, apply, customActions, language,
            InfoLine(L10n.T("系统动画设置（M13）：{0}",
                Services.MotionPrefs.SystemAnimationsEnabled
                    ? L10n.T("已开启；框架过渡与自绘动效正常播放。")
                    : L10n.T("已关闭；框架过渡自动停用，自绘动效将被跳过。")))));

        BuildDynamicFontCard(mode, palette, zoom);
    }

    // ------------------------------------------------------------------
    // D10：区域与语言——独立页（外观页也保留语言切换）；RTL 预览与方向状态一目了然
    // ------------------------------------------------------------------
    private void BuildRegionalPage()
    {
        AddHeader(L10n.T("区域与语言"), L10n.T("92 个 TSV 语言目录（对齐 macOS MDMI18n）；切换立即生效并持久化到 localization.json。"));

        var locale = Localization.Shared;

        var language = new ComboBox { Width = 260, Header = L10n.T("界面语言") };
        foreach (var code in locale.Languages)
        {
            language.Items.Add(new ComboBoxItem { Content = code, Tag = code });
        }

        language.SelectedItem = language.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, locale.Current, StringComparison.OrdinalIgnoreCase));

        var rtlPreview = new TextBlock
        {
            Text = L10n.T("RTL 预览 Sample · المعاينة — 0123456789"),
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
            directionText.Text = L10n.T("当前语言 {0} · 布局方向 {1} · 目录 {2} 个", locale.Current, rtl ? L10n.T("RightToLeft（从右到左）") : "LeftToRight", locale.Languages.Count);
        });
        refreshDirection();

        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedItem is ComboBoxItem { Tag: string code })
            {
                locale.SetLanguage(code);
                locale.SaveLanguage();
                refreshDirection();
                StatusText.Text = L10n.T("界面语言已切换：{0}", locale.Current) + (locale.IsRtl ? L10n.T("（RTL）") : "");
            }
        };

        PagePanel.Children.Add(Card(
            language,
            Field(L10n.T("方向预览"), rtlCard, L10n.T("切换 RTL 语言（如 ar、he、fa）时整窗布局随之镜像。")),
            directionText,
            InfoLine(L10n.T("界面缩放（50%–200%）与动态字号在「外观」页调整，两者与语言独立组合。")),
            InfoLine(L10n.T("缺失键会回退英文基线；翻译文件与 macOS 共享同一份 manifest.tsv。"))));
    }

    // ------------------------------------------------------------------
    // H14：RSS 订阅——源管理 + 标题正则 + 每次上限；「立即检查」真实入队
    // ------------------------------------------------------------------
    private void BuildRssPage()
    {
        AddHeader(L10n.T("RSS 订阅"), L10n.T("订阅源每 15 分钟自动轮询；新条目按标题正则过滤后入队，任务备注标记 RSS 来源。"));

        var feeds = RssFeedStore.Load();
        var feedList = new ListView { Height = 240, SelectionMode = ListViewSelectionMode.Single };
        var statusText = new TextBlock { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };

        var nameBox = new TextBox { Header = L10n.T("名称"), Width = 200 };
        var urlBox = new TextBox { Header = L10n.T("订阅地址"), Width = 320 };
        var patternBox = new TextBox { Header = L10n.T("标题正则（可空=全部）"), Width = 240 };
        var maxBox = new NumberBox { Header = L10n.T("每次上限"), Width = 100, Value = 5, Minimum = 1, Maximum = 50 };
        var subfolderBox = new TextBox { Header = L10n.T("子目录（可空=用名称）"), Width = 200 };

        void RefreshList()
        {
            feedList.Items.Clear();
            foreach (var feed in RssFeedStore.Load())
            {
                var summary = L10n.T("{0} {1}  ·  已入队 {2}", feed.Enabled ? "☑" : "☐", feed.Name, feed.TotalAdded) +
                              (feed.LastError is null ? "" : L10n.T("  ·  上次错误：{0}", feed.LastError));
                feedList.Items.Add(new ComboBoxItem { Content = summary, Tag = feed });
            }
        }

        RefreshList();

        var addButton = new Button { Content = L10n.T("添加订阅") };
        addButton.Click += (_, _) =>
        {
            var name = nameBox.Text.Trim();
            var url = urlBox.Text.Trim();
            if (name.Length == 0 || url.Length == 0)
            {
                statusText.Text = L10n.T("名称与订阅地址不能为空。");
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
            statusText.Text = L10n.T("已添加订阅「{0}」；下个轮询周期或手动检查时生效。", name);
        };

        var removeButton = new Button { Content = L10n.T("移除选中") };
        removeButton.Click += (_, _) =>
        {
            if (feedList.SelectedItem is not ComboBoxItem { Tag: RssFeed feed })
            {
                statusText.Text = L10n.T("请先在列表中选择一个订阅源。");
                return;
            }

            var feeds2 = RssFeedStore.Load();
            feeds2.RemoveAll(candidate => string.Equals(candidate.Id, feed.Id, StringComparison.Ordinal));
            RssFeedStore.Save(feeds2);
            RefreshList();
            statusText.Text = L10n.T("已移除「{0}」。", feed.Name);
        };

        var toggleButton = new Button { Content = L10n.T("启用/停用选中") };
        toggleButton.Click += (_, _) =>
        {
            if (feedList.SelectedItem is not ComboBoxItem { Tag: RssFeed feed })
            {
                statusText.Text = L10n.T("请先在列表中选择一个订阅源。");
                return;
            }

            var feeds2 = RssFeedStore.Load();
            var target = feeds2.FirstOrDefault(candidate => string.Equals(candidate.Id, feed.Id, StringComparison.Ordinal));
            if (target is not null)
            {
                target.Enabled = !target.Enabled;
                RssFeedStore.Save(feeds2);
                RefreshList();
                statusText.Text = L10n.T("「{0}」已{1}。", target.Name, target.Enabled ? L10n.T("启用") : L10n.T("停用"));
            }
        };

        var checkButton = new Button { Content = L10n.T("立即检查全部") };
        checkButton.Click += async (_, _) =>
        {
            checkButton.IsEnabled = false;
            statusText.Text = L10n.T("正在检查订阅源…");
            try
            {
                var added = await RssService.ManagerProvider()?.CheckAllAsync(force: true)!;
                RefreshList();
                statusText.Text = added > 0 ? L10n.T("检查完成：新增 {0} 个任务。", added) : L10n.T("检查完成：没有新的匹配条目。");
            }
            catch (Exception ex)
            {
                statusText.Text = L10n.T("检查失败：") + (ex.InnerException?.Message ?? ex.Message);
            }
            finally
            {
                checkButton.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("新订阅源"), nameBox),
            Field("", urlBox),
            Field("", patternBox),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Children = { maxBox, subfolderBox, addButton }
            },
            InfoLine(L10n.T("正则可用 (?<ep>\\d+) 提取集数；非法正则会按普通关键字匹配。"))));

        PagePanel.Children.Add(Card(
            Field(L10n.T("订阅源列表"), feedList),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { checkButton, toggleButton, removeButton }
            },
            statusText,
            InfoLine(L10n.T("入队的任务保存在订阅源的子目录下，备注以 RSS:名称 标记；已见条目不会重复入队。"))));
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
            Header = L10n.T("跟随系统动态字号（Windows 设置 → 辅助功能 → 文本大小）"),
            IsOn = AccessibilityFont.FollowSystem,
            OnContent = L10n.T("跟随系统"),
            OffContent = L10n.T("使用下面的微调值")
        };

        var overrideSlider = new Slider
        {
            Header = L10n.T("独立字号微调"),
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

        var systemLine = InfoLine(L10n.T("系统文本缩放当前值：{0:0}%；", AccessibilityFont.SystemTextScale * 100) +
                                  L10n.T("变化会实时应用（UISettings.TextScaleFactorChanged）。"));

        var apply = new Button
        {
            Content = L10n.T("应用动态字号"),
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
                ? L10n.T("动态字号：跟随系统（{0:0}%）× 界面缩放（已写入 config.json）", AccessibilityFont.SystemTextScale * 100)
                : L10n.T("动态字号：独立微调 {0:0}% × 界面缩放（已写入 config.json）", AccessibilityFont.OverrideScale * 100);
        };

        PagePanel.Children.Add(Card(follow, overrideSlider, overrideText, apply, systemLine));
    }

    // ------------------------------------------------------------------
    // 5. 通知
    // ------------------------------------------------------------------
    private void BuildNotificationsPage()
    {
        AddHeader(L10n.T("通知"), L10n.T("托盘气泡、四事件音效（C9）与后台剪贴板监听（C13）均真实生效。"));

        var toggle = new ToggleSwitch
        {
            Header = L10n.T("下载完成 / 失败气泡"),
            IsOn = _manager.Config.NotificationsEnabled
        };
        toggle.Toggled += (_, _) =>
        {
            _manager.SetNotificationsEnabled(toggle.IsOn);
            StatusText.Text = toggle.IsOn ? L10n.T("已开启下载气泡通知") : L10n.T("已关闭下载气泡通知");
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
            PlaceholderText = L10n.T("HMAC-SHA256 密钥（可选）")
        };
        var onComplete = new CheckBox
        {
            Content = L10n.T("任务完成时发送"),
            IsChecked = _manager.Config.WebhookOnComplete
        };
        var onError = new CheckBox
        {
            Content = L10n.T("任务失败时发送"),
            IsChecked = _manager.Config.WebhookOnError
        };
        var webhookResult = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = string.IsNullOrWhiteSpace(_manager.Config.WebhookUrl) ? L10n.T("Webhook 未启用") : L10n.T("Webhook 已配置")
        };

        var saveWebhook = new Button
        {
            Content = L10n.T("保存 Webhook"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        saveWebhook.Click += (_, _) =>
        {
            _manager.SetWebhook(webhookUrl.Text.Trim(), webhookSecret.Password,
                onComplete.IsChecked == true, onError.IsChecked == true);
            webhookResult.Text = string.IsNullOrWhiteSpace(webhookUrl.Text) ? L10n.T("Webhook 未启用") : L10n.T("Webhook 已保存");
            StatusText.Text = L10n.T("Webhook 设置已保存");
        };

        var testWebhook = new Button { Content = L10n.T("发送测试事件") };
        testWebhook.Click += async (_, _) =>
        {
            var result = await _manager.SendTestWebhookAsync(webhookUrl.Text.Trim(), webhookSecret.Password);
            webhookResult.Text = result.Ok
                ? L10n.T("测试成功：HTTP {0}", result.StatusCode)
                : L10n.T("测试失败：{0}{1}", result.Blocked ? L10n.T("目标被 SSRF 防护拒绝 · ") : "", result.Error);
            StatusText.Text = result.Ok ? L10n.T("Webhook 测试事件已送达") : L10n.T("Webhook 测试失败");
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("Webhook 地址"), webhookUrl, L10n.T("仅允许 http/https 公网地址；环回、私网、链路本地目标会被拒绝（C12）。")),
            Field(L10n.T("签名密钥"), webhookSecret, L10n.T("请求体签名放在 X-Siphon-Signature: sha256=<hex>。")),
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
            Header = L10n.T("启用事件音效（未配置 .wav 或关闭时使用可区分的系统提示音）"),
            IsOn = _manager.Config.EventSoundsEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        soundsToggle.Toggled += (_, _) =>
        {
            _manager.Config.EventSoundsEnabled = soundsToggle.IsOn;
            SaveConfig();
            StatusText.Text = soundsToggle.IsOn ? L10n.T("已启用事件音效") : L10n.T("已停用事件音效（回退系统提示音）");
        };

        var soundRows = new StackPanel { Spacing = 10 };
        foreach (var key in EventSoundPlayer.Keys)
        {
            var box = new TextBox
            {
                Width = 330,
                Text = _manager.Config.EventSounds.TryGetValue(key, out var saved) ? saved : "",
                PlaceholderText = L10n.T("wav 文件完整路径，留空用系统提示音")
            };

            var browse = new Button { Content = L10n.T("选择…") };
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
                    StatusText.Text = L10n.T("{0} 音效已保存", EventSoundPlayer.DisplayName(key));
                }
            };

            var test = new Button { Content = L10n.T("测试") };
            test.Click += (_, _) =>
            {
                StatusText.Text = $"{EventSoundPlayer.DisplayName(key)}：{EventSoundPlayer.Test(key, box.Text.Trim())}";
            };

            var saveRow = new Button
            {
                Content = L10n.T("保存"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };
            saveRow.Click += (_, _) =>
            {
                _manager.Config.EventSounds[key] = box.Text.Trim();
                SaveConfig();
                StatusText.Text = L10n.T("{0} 音效路径已保存", EventSoundPlayer.DisplayName(key));
            };

            // D9：逐事件独立开关（对齐 macOS TaskPolicy 的 SoundEvent 逐事件开关）。
            var enabledRow = new CheckBox
            {
                Content = L10n.T("启用"),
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
                    ? L10n.T("{0} 音效已启用", EventSoundPlayer.DisplayName(key))
                    : L10n.T("{0} 音效已单独关闭", EventSoundPlayer.DisplayName(key));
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
            InfoLine(L10n.T("触发点：任务完成、任务失败、全部队列完成、应用启动；每个事件可单独关闭（关闭后回退系统提示音）；播放失败会自动回退系统提示音。"))));

        // ------------------------------------------------------------------
        // C13：后台剪贴板监听
        // ------------------------------------------------------------------

        var clipToggle = new ToggleSwitch
        {
            Header = L10n.T("后台剪贴板监听（每 1.5 秒检测链接变化）"),
            IsOn = _manager.Config.ClipboardMonitorEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        var clipAutoAdd = new CheckBox
        {
            Content = L10n.T("自动添加发现的链接（关闭时仅弹托盘提示）"),
            IsChecked = _manager.Config.ClipboardAutoAdd
        };
        var clipApply = new Button
        {
            Content = L10n.T("应用剪贴板监听设置"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        clipApply.Click += (_, _) =>
        {
            _manager.Config.ClipboardMonitorEnabled = clipToggle.IsOn;
            _manager.Config.ClipboardAutoAdd = clipAutoAdd.IsChecked == true;
            SaveConfig();
            StatusText.Text = clipToggle.IsOn
                ? (clipAutoAdd.IsChecked == true ? L10n.T("剪贴板监听已开启：发现链接将自动添加") : L10n.T("剪贴板监听已开启：发现链接将弹托盘提示"))
                : L10n.T("剪贴板监听已关闭");
        };

        PagePanel.Children.Add(Card(
            clipToggle,
            clipAutoAdd,
            clipApply,
            InfoLine(L10n.T("识别 http/https/ftp/sftp/magnet 链接；主窗口关闭时监听随之停止。"))));
    }

    // ------------------------------------------------------------------
    // 6. 完成动作
    // ------------------------------------------------------------------
}
