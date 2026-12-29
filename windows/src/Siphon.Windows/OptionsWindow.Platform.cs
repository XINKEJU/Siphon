using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Siphon.Core;
using Siphon.Windows.Controls;
using Siphon.Windows.Interop;
using Siphon.Windows.Services;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
namespace Siphon.Windows;
public sealed partial class OptionsWindow : Window{
    private void BuildPluginsPage()
    {
        AddHeader(L10n.T("插件"),
            L10n.T("Node.js 子进程插件（D13）。插件放在 plugins 目录，清单声明权限；调用走 stdio JSON-RPC。"));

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
                list.Children.Add(InfoLine(L10n.T("读取插件失败：{0}", ex.Message)));
                return;
            }

            if (plugins.Count == 0)
            {
                list.Children.Add(InfoLine(L10n.T("plugins 目录里还没有插件。")));
                return;
            }

            foreach (var plugin in plugins)
            {
                var enable = new ToggleSwitch { IsOn = plugin.Enabled, OnContent = L10n.T("启用"), OffContent = L10n.T("禁用") };
                var name = plugin.Name;
                enable.Toggled += (_, _) =>
                {
                    try
                    {
                        host.SetEnabled(name, enable.IsOn);
                        StatusText.Text = L10n.T("插件「{0}」已{1}", name, enable.IsOn ? L10n.T("启用") : L10n.T("禁用"));
                    }
                    catch (Exception ex)
                    {
                        StatusText.Text = L10n.T("切换失败：{0}", ex.Message);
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
                            Text = L10n.T("入口 {0} · 权限 {1}", plugin.Entry, plugin.Permissions),
                            FontSize = 11,
                            Opacity = 0.7
                        },
                        plugin.Error.Length > 0
                            ? new TextBlock
                            {
                                Text = L10n.T("错误：{0}", plugin.Error),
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

        var reload = new Button { Content = L10n.T("重新加载插件") };
        reload.Click += (_, _) =>
        {
            Refresh();
            StatusText.Text = L10n.T("已重新加载 {0} 个插件", host.List().Count);
        };

        var openFolder = new Button { Content = L10n.T("打开插件目录") };
        openFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(host.PluginsDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{host.PluginsDirectory}\""));
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("打开失败：{0}", ex.Message);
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
            InfoLine(L10n.T("插件目录：{0}", host.PluginsDirectory)),
            InfoLine(L10n.T("权限白名单：log / config.get / tasks.list / http.get；未知权限在加载时直接拒绝。")),
            InfoLine(L10n.T("需要 Node.js：找不到 node 时加载会报错而不是静默跳过。"))));

        Refresh();
    }


    // ------------------------------------------------------------------
    // 9. 本地接口
    // ------------------------------------------------------------------
    private void BuildApiPage()
    {
        AddHeader(L10n.T("本地接口"), L10n.T("回环地址 + Bearer 令牌；令牌文件已收紧为仅当前用户可读。"));

        var token = LocalAuthToken.Current();
        var masked = MaskToken(token);
        var tokenText = new TextBlock
        {
            Text = masked,
            FontSize = 12,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap
        };

        var reveal = new Button { Content = L10n.T("显示令牌") };
        reveal.Click += (_, _) =>
        {
            _tokenRevealed = !_tokenRevealed;
            tokenText.Text = _tokenRevealed ? token : MaskToken(token);
            reveal.Content = _tokenRevealed ? L10n.T("隐藏令牌") : L10n.T("显示令牌");
        };

        var rotate = new Button { Content = L10n.T("重新生成令牌") };
        rotate.Click += (_, _) =>
        {
            var next = LocalAuthToken.Rotate();
            token = next;
            tokenText.Text = _tokenRevealed ? next : MaskToken(next);
            StatusText.Text = L10n.T("本地接口令牌已轮换；浏览器扩展需要重新读取令牌");
        };

        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("GET /ping 无需鉴权；其余端点需要 Authorization: Bearer <token>。")),
            InfoLine(L10n.T("绑定：127.0.0.1:17801（仅回环，校验 Host 防 DNS rebinding）")),
            InfoLine(L10n.T("MCP Server：http://127.0.0.1:17802/mcp（JSON-RPC，同一令牌；GET /mcp/card 查看服务器卡片）")),
            Field(L10n.T("当前令牌"), tokenText),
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
        AddHeader(L10n.T("命令行"), L10n.T("CLI 与 UI / REST 共用同一份任务状态；会自动读取本地令牌。"));

        var cliPath = FindCli();
        if (cliPath is null)
        {
            PagePanel.Children.Add(Card(InfoLine(L10n.T("未找到 Siphon.Cli.exe；请先构建 windows/src/Siphon.Cli。"))));
        }
        else
        {
            PagePanel.Children.Add(Card(InfoLine(L10n.T("CLI 路径：{0}", cliPath))));
        }

        PagePanel.Children.Add(Card(
            InfoLine("siphon add \"https://example.com/file.zip\" --name file.zip"),
            InfoLine("siphon list"),
            InfoLine("siphon status"),
            InfoLine("siphon pause <id> / siphon resume <id>"),
            InfoLine("siphon config / siphon config-set speedLimit 1M"),
            InfoLine("siphon schema"),
            InfoLine(L10n.T("退出码：0 成功 / 1 用法错误 / 2 未找到 / 3 服务端拒绝 / 4 鉴权失败"))));

        PagePanel.Children.Add(Card(
            InfoLine("siphon torrents / torrent-info / torrent-select / torrent-recheck / torrent-seed"),
            InfoLine(L10n.T("siphon video-info <url>（yt-dlp -J 解析标题、时长、可选格式）")),
            InfoLine(L10n.T("siphon feature <能力名> · siphon features list（网络绑定、代理、远程控制、端口映射、插件、DNS、镜像健康度等）")),
            InfoLine("siphon config / config-set speedLimit 1M · siphon schema · siphon theme-import <theme.json>"),
            InfoLine(L10n.T("退出码：0 成功 / 1 用法错误 / 2 未找到 / 3 服务端拒绝 / 4 鉴权失败"))));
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
    /// <summary>D13：把导入的设置逐属性回填运行中的 Config 实例并落盘（Config 为 get-only 不能整体替换）。</summary>
    private void ApplyImportedSettings(SiphonConfig imported)
    {
        var config = _manager.Config;
        foreach (var property in typeof(SiphonConfig).GetProperties(
                     System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!property.CanRead || !property.CanWrite ||
                property.GetCustomAttributes(false).Any(attr => attr is System.Text.Json.Serialization.JsonIgnoreAttribute))
            {
                continue;
            }

            property.SetValue(config, property.GetValue(imported));
        }

        config.Save();
    }

    private void BuildAdvancedPage()
    {
        AddHeader(L10n.T("高级"), L10n.T("数据目录、运行路径、外部工具、完整性守卫与更新通道。"));

        var openData = new Button { Content = L10n.T("打开数据目录") };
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

        var openLogs = new Button { Content = L10n.T("打开日志目录"), Margin = new Thickness(8, 0, 0, 0) };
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
            ? L10n.T("未启动")
            : L10n.T("{0}；上次心跳 {1:HH:mm:ss}；", watchdog.Status, watchdog.LastBeat) +
              L10n.T("上次冻结 {0}", watchdog.LastStall is { } stall ? stall.ToString("yyyy-MM-dd HH:mm:ss") : L10n.T("无"));

        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("数据目录：{0}", SiphonPaths.Root) + (SiphonPaths.IsPortable ? L10n.T("（便携模式：数据随程序目录走，整目录拷走即迁移）") : "")),
            InfoLine(L10n.T("任务文件：{0}", SiphonPaths.TasksFile)),
            InfoLine(L10n.T("配置文件：{0}", SiphonPaths.ConfigFile)),
            InfoLine(L10n.T("日志文件：{0}（2 MB 轮转）", SiphonLog.FilePath)),
            InfoLine($"aria2c：{SiphonPaths.FindAria2() ?? L10n.T("未找到")}"),
            InfoLine(JsRuntimeProbe.Describe()),
            InfoLine(L10n.T("任务数量：{0}", _manager.GetSnapshot().Count)),
            InfoLine(L10n.T("UI 冻结看门狗（C15）：{0}", watchdogText)),
            InfoLine(L10n.T("冻结超过 30 秒会写入 logs/siphon.log 与 logs/freeze-*.txt（线程/句柄/IPC 状态，不生成转储）。")),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { openData, openLogs }
            }));

        // D13：设置导出/导入（MDM settingsio 口径）——config.json 全量导出为 JSON，
        // 导入后逐属性回填运行中的配置实例（Config 为 get-only，不能整体替换）。
        var exportSettings = new Button { Content = L10n.T("导出设置…") };
        exportSettings.Click += async (_, _) =>
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "siphon-settings"
            };
            picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            try
            {
                await FileIO.WriteTextAsync(file, JsonSerializer.Serialize(_manager.Config, Json.Options));
                StatusText.Text = L10n.T("设置已导出：{0}", file.Path);
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("导出失败：{0}", ex.Message);
            }
        };

        var importSettings = new Button { Content = L10n.T("导入设置…"), Margin = new Thickness(8, 0, 0, 0) };
        importSettings.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            try
            {
                var text = await FileIO.ReadTextAsync(file);
                var imported = JsonSerializer.Deserialize<SiphonConfig>(text, Json.Options);
                if (imported is null)
                {
                    StatusText.Text = L10n.T("导入失败：文件不是有效的 Siphon 设置");
                    return;
                }

                ApplyImportedSettings(imported);
                StatusText.Text = L10n.T("设置已导入；引擎与代理等部分设置需要重启应用后完全生效。");
            }
            catch (Exception ex)
            {
                StatusText.Text = L10n.T("导入失败：{0}", ex.Message);
            }
        };

        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("设置导出/导入（D13）：导出 config.json 全部设置；导入会覆盖当前设置并落盘。")),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { exportSettings, importSettings }
            }));

        var ytDlpPath = new TextBox
        {
            Header = L10n.T("yt-dlp 可执行文件"),
            Text = _manager.Config.YtDlpPath,
            PlaceholderText = L10n.T("留空时在 PATH 中查找，例如 C:\\tools\\yt-dlp.exe")
        };
        var galleryDlPath = new TextBox
        {
            Header = L10n.T("gallery-dl 可执行文件"),
            Text = _manager.Config.GalleryDlPath,
            PlaceholderText = L10n.T("留空时在 PATH 中查找")
        };
        var ipfsGateway = new TextBox
        {
            Header = L10n.T("IPFS 网关"),
            Text = _manager.Config.IpfsGateway,
            PlaceholderText = L10n.T("留空时用默认公共网关，例如 http://127.0.0.1:8080")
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
            Content = L10n.T("保存并检测工具路径"),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyTools.Click += (_, _) =>
        {
            _manager.SetExternalTools(ytDlpPath.Text.Trim(), galleryDlPath.Text.Trim());
            _manager.SetIpfsGateway(ipfsGateway.Text.Trim());
            toolStatus.Text = DescribeTool("yt-dlp", _manager.Config.YtDlpPath) + "\n" +
                              DescribeTool("gallery-dl", _manager.Config.GalleryDlPath);
            StatusText.Text = L10n.T("外部工具路径已保存");
        };

        // G5：一键安装官方发布版，资产与官方校验文件双重 SHA-256 校验后才落盘。
        var installTools = new Button { Content = L10n.T("一键安装官方版（SHA-256 校验）") };
        installTools.Click += async (_, _) =>
        {
            installTools.IsEnabled = false;
            applyTools.IsEnabled = false;
            try
            {
                foreach (var spec in ExternalToolInstaller.Specs)
                {
                    toolStatus.Text = L10n.T("正在安装 {0}（下载 + 校验 SHA-256）…", spec.Key);
                    StatusText.Text = L10n.T("正在安装 {0}…", spec.Key);
                    try
                    {
                        var result = await ExternalToolInstaller.InstallAsync(spec, CancellationToken.None);
                        if (spec.Key == "yt-dlp")
                        {
                            ytDlpPath.Text = result.Path;
                        }
                        else
                        {
                            galleryDlPath.Text = result.Path;
                        }

                        toolStatus.Text = L10n.T("已安装并校验 {0}：{1}", spec.Key, result.Path);
                        StatusText.Text = L10n.T("{0} 安装成功（SHA-256 校验通过）", spec.Key);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        toolStatus.Text = L10n.T("{0} 安装失败：{1}", spec.Key, ex.Message);
                        StatusText.Text = L10n.T("{0} 安装失败（未写入任何路径）", spec.Key);
                    }
                }

                _manager.SetExternalTools(ytDlpPath.Text.Trim(), galleryDlPath.Text.Trim());
                toolStatus.Text = DescribeTool("yt-dlp", _manager.Config.YtDlpPath) + "\n" +
                                  DescribeTool("gallery-dl", _manager.Config.GalleryDlPath);
            }
            finally
            {
                installTools.IsEnabled = true;
                applyTools.IsEnabled = true;
            }
        };

        PagePanel.Children.Add(Card(
            ytDlpPath,
            galleryDlPath,
            ipfsGateway,
            applyTools,
            installTools,
            toolStatus,
            InfoLine(L10n.T("检测只确认可执行文件存在；添加任务时把 engine 设为 ytdlp / gallery-dl 才会真实调用。")),
            InfoLine(L10n.T("浏览器式 TLS 指纹（反爬重试）：yt-dlp 下载或枚举被 403/429/挑战页拒绝时，自动借本机 yt-dlp 自带的 ") +
                     L10n.T("curl_cffi 桥接（--impersonate）换浏览器指纹重试一次；未安装 yt-dlp 或无桥接时按原始错误上报，不掩盖原因。") +
                     L10n.T("直链引擎不内置 curl-impersonate（与 macOS 同决策）；用 siphon feature tls-fingerprint 可查询本机桥接状态。"))));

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
        sizePolicy.Items.Add(new ComboBoxItem { Content = L10n.T("仅提示（warn）"), Tag = "warn" });
        sizePolicy.Items.Add(new ComboBoxItem { Content = L10n.T("忽略（ignore）"), Tag = "ignore" });
        sizePolicy.Items.Add(new ComboBoxItem { Content = L10n.T("判定失败（fail）"), Tag = "fail" });
        sizePolicy.SelectedIndex = _manager.Config.SizeMismatchPolicy switch
        {
            "ignore" => 1,
            "fail" => 2,
            _ => 0
        };
        var sidecar = new ToggleSwitch
        {
            Header = L10n.T("写入 .siphon.json 元数据 sidecar（URL / 时间 / 校验和）"),
            IsOn = _manager.Config.SidecarMetadataEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };

        // G09：站点分享页 → 直链解析的总开关。
        var siteResolve = new ToggleSwitch
        {
            Header = L10n.T("站点分享页自动解析直链（Google Drive / Mediafire / Rapidgator / Dropbox / OneDrive）"),
            IsOn = _manager.Config.ResolveSiteLinks,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };

        var applyIntegrity = new Button
        {
            Content = L10n.T("应用完整性设置"),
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
            StatusText.Text = L10n.T("完整性设置已保存");
        };

        PagePanel.Children.Add(Card(
            Field(L10n.T("下载前最小剩余空间（MB，0=不检查）"), guardBox,
                L10n.T("目标盘低于该值时拒绝启动任务（B15）；对分段与 DASH 引擎同样生效。")),
            Field(L10n.T("尺寸不符策略"), sizePolicy,
                L10n.T("实际字节数与服务器声明不符时的行为（B15）。")),
            sidecar,
            siteResolve,
            applyIntegrity,
            InfoLine(L10n.T("引擎在启动任务时读取最新的 config.json，保存后对新任务立即生效。")),
            InfoLine(L10n.T("站点解析只对上面五个站点生效，失败会保留原地址继续下载，普通直链完全不受影响。"))));
    }
    private static string DescribeTool(string name, string configured)
    {
        var (path, error) = ExternalToolEngine.LocateTool(name, configured);
        return path is not null
            ? L10n.T("{0}：已找到 {1}", name, path)
            : L10n.T("{0}：未找到 — {1}", name, error);
    }

    // ------------------------------------------------------------------
    // 13. 关于
    // ------------------------------------------------------------------
    private void BuildAboutPage()
    {
        AddHeader(L10n.T("关于 Siphon"), L10n.T("作者、版本与更新来源。"));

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
            InfoLine(L10n.T("问题反馈与新版本发布都在 GitHub 上。")),
            new TextBlock
            {
                Text = L10n.T("许可证：MIT。aria2 以独立进程调用，不随本应用分发。"),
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
        var releaseLink = new HyperlinkButton { Content = L10n.T("在 GitHub 查看这次发布"), Padding = new Thickness(0) };
        releaseLink.Visibility = Visibility.Collapsed;

        var checkButton = new Button { Content = L10n.T("检查更新") };
        var installButton = new Button { Content = L10n.T("下载并安装"), Visibility = Visibility.Collapsed };
        var currentLine = new TextBlock
        {
            Text = L10n.T("当前版本 {0}", UpdateChecker.CurrentVersion),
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
            status.Text = L10n.T("检查中…");
            notes.Visibility = Visibility.Collapsed;
            releaseLink.Visibility = Visibility.Collapsed;
            installButton.Visibility = Visibility.Collapsed;
            try
            {
                var result = await checker.CheckCurrentAsync(CancellationToken.None);
                status.Text = result.Eligible
                    ? L10n.T("发现新版本 {0}", result.Latest)
                    : L10n.T("已是最新版本（{0}）", result.Current);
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
                status.Text = L10n.T("检查失败：") + ex.Message;
            }
            finally
            {
                checkButton.IsEnabled = true;
            }
        };

        installButton.Click += async (_, _) =>
        {
            installButton.IsEnabled = false;
            status.Text = L10n.T("下载并校验更新包…");
            try
            {
                var result = await checker.InstallCurrentAsync(dryRun: false, CancellationToken.None);
                status.Text = L10n.T("已校验并启动替换脚本：{0}", result.Path);
            }
            catch (Exception ex)
            {
                status.Text = L10n.T("安装失败：") + ex.Message;
            }
            finally
            {
                installButton.IsEnabled = true;
            }
        };

        var autoCheck = new ToggleSwitch
        {
            Header = L10n.T("启动时自动检查更新"),
            IsOn = _manager.Config.UpdateAutoCheckEnabled,
            OnContent = L10n.T("开启"),
            OffContent = L10n.T("关闭")
        };
        autoCheck.Toggled += (_, _) =>
        {
            _manager.Config.UpdateAutoCheckEnabled = autoCheck.IsOn;
            SaveConfig();
        };

        var sourceBox = new ComboBox { Width = 260, Header = L10n.T("更新来源") };
        sourceBox.Items.Add(new ComboBoxItem { Content = "GitHub Releases", Tag = UpdateSource.GitHub });
        sourceBox.Items.Add(new ComboBoxItem { Content = L10n.T("自定义 JSON 更新源"), Tag = UpdateSource.Feed });
        sourceBox.Items.Add(new ComboBoxItem { Content = L10n.T("不检查"), Tag = UpdateSource.Disabled });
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
            PlaceholderText = L10n.T("HTTPS 更新源 JSON"),
            Visibility = currentSource == UpdateSource.Feed ? Visibility.Visible : Visibility.Collapsed
        };
        var feedHint = new TextBlock
        {
            Text = L10n.T("自定义更新源必须提供完整 SHA-256 与 Ed25519 签名，否则拒绝安装。"),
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
                UpdateSource.GitHub => L10n.T("更新来源已设为 GitHub Releases（{0}）", UpdateChecker.GitHubRepo),
                UpdateSource.Feed => L10n.T("更新来源已设为自定义 JSON 更新源"),
                _ => L10n.T("已关闭更新检查")
            };
        };

        var saveFeed = new Button { Content = L10n.T("保存更新源") };
        saveFeed.Click += (_, _) =>
        {
            checker.SetFeedUrl(feedBox.Text);
            StatusText.Text = string.IsNullOrWhiteSpace(feedBox.Text)
                ? L10n.T("自定义更新源已清空")
                : L10n.T("自定义更新源已保存");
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
                Text = L10n.T("默认从 {0} 的 Releases 取最新版本；REST 接口限流（60 次/小时）时", UpdateChecker.GitHubRepo)
                       + L10n.T("自动回落 Atom，只提示版本并打开发布页。安装前校验资产 SHA-256，校验失败即取消。"),
                FontSize = 11,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap
            }));

        // 更新历史与回滚（后端自带 .bak 备份与等待退出的回滚脚本）。
        var historyPanel = new StackPanel { Spacing = 2 };
        var historyStatus = InfoLine("");
        var historyRefresh = new Button { Content = L10n.T("刷新历史") };
        var rollbackButton = new Button { Content = L10n.T("回滚到上一版") };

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
                historyPanel.Children.Add(InfoLine(L10n.T("读取更新历史失败：") + ex.Message));
                return;
            }

            if (records.Count == 0)
            {
                historyPanel.Children.Add(InfoLine(
                    L10n.T("还没有自动更新记录。手动覆盖安装不会写入这里；只有通过「下载并安装」完成的自更新会留下备份与可回滚记录。")));
                return;
            }

            foreach (var record in records.OrderByDescending(r => r.InstalledAt).Take(6))
            {
                var backupState = File.Exists(record.Backup) ? L10n.T("备份可用") : L10n.T("备份缺失");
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
                    ? L10n.T("已生成回滚脚本，Siphon 退出后替换为 {0}（{1}）", record.Version, record.Status)
                    : L10n.T("已回滚到 {0}；重启 Siphon 后生效", record.Version);
                RefreshHistory();
            }
            catch (Exception ex)
            {
                historyStatus.Text = L10n.T("回滚失败：") + ex.Message;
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
            InfoLine(L10n.T("自更新在替换前会把当前可执行文件备份为 .bak；回滚优先直接覆盖，正在运行时改为等待本进程退出的回滚脚本。"))));

        // G11：手机推送链接到 PC（Android 端暂不做的轻替代）——HTTPS 自签 + 8 位短码 + 二维码配对页。
        var remoteStatus = InfoLine("");
        var remoteToggle = new Button { Content = L10n.T("启动手机推送") };
        var remoteCopy = new Button { Content = L10n.T("复制配对链接"), IsEnabled = false };
        var qrCanvas = new Canvas
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            Visibility = Visibility.Collapsed
        };
        void RefreshRemote()
        {
            var status = RemoteControlServer.Shared.Status;
            remoteToggle.Content = status.Running ? L10n.T("停止手机推送") : L10n.T("启动手机推送");
            remoteCopy.IsEnabled = status.Running;
            qrCanvas.Children.Clear();
            if (status.Running)
            {
                remoteStatus.Text = L10n.T("配对码：{0} · 地址：{1}", status.PairCode, status.Url)
                    + "\n" + L10n.T("证书指纹：{0}", status.Fingerprint);
                try
                {
                    DrawQr(qrCanvas, QrEncoder.Encode(RemoteControlServer.Shared.PairUrl()));
                    qrCanvas.Visibility = Visibility.Visible;
                }
                catch
                {
                    qrCanvas.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                remoteStatus.Text = L10n.T("未启动：手机与电脑在同一 Wi-Fi 下扫码配对后，即可把链接推送到 PC 下载。");
                qrCanvas.Visibility = Visibility.Collapsed;
            }
        }
        remoteToggle.Click += async (_, _) =>
        {
            remoteToggle.IsEnabled = false;
            try
            {
                if (RemoteControlServer.Shared.Status.Running)
                {
                    await RemoteControlServer.Shared.StopAsync();
                }
                else
                {
                    await RemoteControlServer.Shared.StartAsync();
                }
            }
            catch (Exception ex)
            {
                remoteStatus.Text = L10n.T("手机推送启动失败：{0}", ex.Message);
            }
            finally
            {
                remoteToggle.IsEnabled = true;
                RefreshRemote();
            }
        };
        remoteCopy.Click += (_, _) =>
        {
            var url = RemoteControlServer.Shared.PairUrl();
            var package = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(url);
            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            remoteStatus.Text = L10n.T("配对链接已复制：{0}", url);
        };
        RefreshRemote();

        var remoteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        remoteRow.Children.Add(remoteToggle);
        remoteRow.Children.Add(remoteCopy);
        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("手机推送链接到 PC（G11）：扫码打开配对页，输入 8 位短码后粘贴链接即可批量推送；自签证书首次访问需核对指纹后继续。")),
            remoteRow,
            qrCanvas,
            remoteStatus));

        // G13：bootstrap 清单订阅与可写目录自更新状态。
        var bootstrapBox = new TextBox
        {
            Header = L10n.T("Bootstrap 清单订阅（每行 名称=https://...）"),
            AcceptsReturn = true,
            Height = 88,
            Text = string.Join("\n", _manager.Config.BootstrapUrls)
        };
        var bootstrapApply = new Button { Content = L10n.T("应用并刷新清单") };
        var bootstrapStatus = InfoLine("");
        void RefreshBootstrapStatus()
        {
            var lines = BootstrapLists.List().Select(s =>
                $"{s.Name}：{(s.Cached ? L10n.T("已缓存 {0} 条", s.Entries) : L10n.T("未缓存（使用内置快照）"))}");
            bootstrapStatus.Text = string.Join("\n", lines)
                + "\n" + L10n.T("程序内自更新：{0}", UpdateChecker.CanSelfUpdate()
                    ? L10n.T("当前安装目录可写，支持应用内自替换")
                    : L10n.T("当前安装目录不可写，请使用 MSI 安装包升级"));
        }
        bootstrapApply.Click += async (_, _) =>
        {
            bootstrapApply.IsEnabled = false;
            bootstrapStatus.Text = L10n.T("正在后台刷新 bootstrap 清单…");
            try
            {
                var entries = bootstrapBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                _manager.SetBootstrapUrls(entries);
                await BootstrapLists.RefreshAsync(true);
                RefreshBootstrapStatus();
            }
            catch (Exception ex)
            {
                bootstrapStatus.Text = L10n.T("刷新失败：{0}", ex.Message);
            }
            finally
            {
                bootstrapApply.IsEnabled = true;
            }
        };
        RefreshBootstrapStatus();
        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("Bootstrap 清单由应用经代理后台拉取并缓存（TTL 1 天），引擎只读本地缓存；离线或失败时回落到内置快照，不阻塞启动与下载。")),
            bootstrapBox,
            bootstrapApply,
            bootstrapStatus));

        var version = UpdateChecker.CurrentVersion;
        PagePanel.Children.Add(Card(
            InfoLine(L10n.T("版本：{0}", version)),
            InfoLine(L10n.T("运行环境：{0} · .NET {1}", Environment.OSVersion.VersionString, Environment.Version)),
            InfoLine(L10n.T("下载引擎：原生 HTTP（单流 + 可选多段并发）+ aria2 + curl + 流式（HLS/DASH）+ 外部工具（yt-dlp/gallery-dl）")),
            InfoLine(L10n.T("协议：http / https / ftp / ftps / sftp / smb / tftp / rtsp / magnet / torrent / metalink / ed2k")),
            InfoLine(L10n.T("本地接口：127.0.0.1:17801 · MCP：127.0.0.1:17802/mcp · 单实例命名管道 · siphon:// 控制链接")),
            InfoLine(L10n.T("托盘：Shell_NotifyIcon · 任务栏进度 · 全局热键 Ctrl+Alt+S")),
            InfoLine(L10n.T("产品壳层：五组菜单 + 20 快捷键 + 每任务进度窗口 + Options 12 页核心 + Windows 扩展页"))));

        AddNotImplemented(
            L10n.T("DRM 解密（需 CDM；与 macOS 同级，遇到 ContentProtection / SAMPLE-AES 明确拒绝而不是产出坏文件）"),
            L10n.T("Liquid Glass 的折射与透镜效果（Windows 无等价 API，glass 材质做亚克力 + 高光近似）"));
    }

    /// <summary>G11：把二维码矩阵绘制到 Canvas（WinUI 无内置 SVG 控件）。</summary>
    private static void DrawQr(Canvas canvas, QrCodeMatrix matrix)
    {
        const int scale = 4;
        const int border = 4;
        var brush = new SolidColorBrush(Microsoft.UI.Colors.Black);
        canvas.Width = matrix.Size * scale + border * 2;
        canvas.Height = matrix.Size * scale + border * 2;
        for (var y = 0; y < matrix.Size; y++)
        {
            for (var x = 0; x < matrix.Size; x++)
            {
                if (!matrix.GetModule(x, y))
                {
                    continue;
                }

                var rect = new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    Width = scale,
                    Height = scale,
                    Fill = brush
                };
                Canvas.SetLeft(rect, border + x * scale);
                Canvas.SetTop(rect, border + y * scale);
                canvas.Children.Add(rect);
            }
        }
    }
}
