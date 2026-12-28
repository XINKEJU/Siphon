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
    private void AddUrlFromLaunch(string url, LaunchRequest request)
    {
        if (_manager is null)
        {
            return;
        }

        try
        {
            var task = _manager.Add(url, new AddOptions
            {
                Name = string.IsNullOrWhiteSpace(request.FileName) ? null : request.FileName,
                Directory = string.IsNullOrWhiteSpace(request.Directory) ? null : request.Directory,
                Later = request.AddOnly
            });
            CommandHint.Text = $"已添加：{task.Name}";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"添加失败：{ex.Message}";
        }
    }
    private void AddTorrentFromPath(string path)
    {
        if (_manager is null)
        {
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            var task = _manager.AddTorrent(bytes, Path.GetFileName(path));
            CommandHint.Text = $"已添加种子：{task.Name}";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"添加种子失败：{ex.Message}";
        }
    }
    private void AddMetalinkFromPath(string path)
    {
        if (_manager is null)
        {
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            var task = _manager.AddMetalink(bytes, Path.GetFileName(path));
            CommandHint.Text = $"已添加元链接：{task.Name}";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"添加元链接失败：{ex.Message}";
        }
    }
    private async void AddUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        // 参考 AB Download Manager 的添加对话框：地址行内嵌「粘贴」、目录行内嵌「浏览…」，
        // 底部实时显示识别出的文件名与类型，不用点开始才知道会存成什么。
        var urlBox = new TextBox
        {
            Header = "下载地址",
            PlaceholderText = "https://example.com/file.zip 或 magnet:?xt=…"
        };

        var pasteButton = new Button
        {
            Content = "粘贴",
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        pasteButton.Click += async (_, _) =>
        {
            var text = (await ReadClipboardTextAsync()).Trim();
            if (text.Length > 0)
            {
                urlBox.Text = text;
            }
        };

        var urlRow = new Grid { ColumnSpacing = 8 };
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        urlRow.Children.Add(urlBox);
        Grid.SetColumn(pasteButton, 1);
        urlRow.Children.Add(pasteButton);

        var nameBox = new TextBox
        {
            Header = "文件名（可选）",
            PlaceholderText = "留空则从地址推导"
        };
        var dirBox = new TextBox
        {
            Header = "保存目录",
            Text = _manager.Config.DownloadDirectory
        };

        var browseButton = new Button
        {
            Content = "浏览…",
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        browseButton.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                dirBox.Text = folder.Path;
            }
        };

        var dirRow = new Grid { ColumnSpacing = 8 };
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dirRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dirRow.Children.Add(dirBox);
        Grid.SetColumn(browseButton, 1);
        dirRow.Children.Add(browseButton);

        var hint = new TextBlock
        {
            Style = (Style)Application.Current.Resources["SiphonCaptionTextStyle"],
            TextWrapping = TextWrapping.Wrap,
            Text = "支持 HTTP/HTTPS、FTP、magnet、.torrent 与 ed2k 链接。"
        };

        var panel = new StackPanel { Spacing = 10, Width = 460 };
        panel.Children.Add(urlRow);
        panel.Children.Add(nameBox);
        panel.Children.Add(dirRow);
        panel.Children.Add(hint);

        var dialog = new ContentDialog
        {
            Title = "添加下载",
            Content = panel,
            PrimaryButtonText = "开始下载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = RootLayout.XamlRoot
        };

        void UpdateHint()
        {
            var url = urlBox.Text.Trim();
            dialog.IsPrimaryButtonEnabled = url.Length > 0;
            hint.Text = url.Length == 0
                ? "支持 HTTP/HTTPS、FTP、magnet、.torrent 与 ed2k 链接。"
                : DescribeUrl(url);
        }

        urlBox.TextChanged += (_, _) => UpdateHint();
        UpdateHint();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var url = urlBox.Text.Trim();
        if (url.Length == 0)
        {
            CommandHint.Text = "未添加：URL 为空";
            return;
        }

        try
        {
            var task = _manager.Add(url, new AddOptions
            {
                Name = string.IsNullOrWhiteSpace(nameBox.Text) ? null : nameBox.Text.Trim(),
                Directory = string.IsNullOrWhiteSpace(dirBox.Text) ? null : dirBox.Text.Trim()
            });
            CommandHint.Text = $"已添加：{task.Name}";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"添加失败：{ex.Message}";
        }
    }
    private async void AddTorrent_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeFilter.Add(".torrent");
        picker.FileTypeFilter.Add(".metalink");
        picker.FileTypeFilter.Add(".meta4");

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var isMetalink = Path.GetExtension(file.Name).ToLowerInvariant() is ".metalink" or ".meta4";
            var task = isMetalink
                ? _manager.AddMetalink(bytes, file.Name)
                : _manager.AddTorrent(bytes, file.Name);
            CommandHint.Text = isMetalink
                ? $"已添加元链接：{task.Name}（aria2.addMetalink）"
                : $"已添加种子：{task.Name}（aria2）";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"添加种子失败：{ex.Message}";
        }
    }
    private static readonly char[] LinkTrimChars =
    {
        '。', '，', '、', '；', '：', '！', '？', '）', '】', '》', '」', '』',
        '"', '\'', '>', ']', ')', ',', '.', ';', ':', '!'
    };
    private bool IsTextInputFocused()
    {
        try
        {
            return FocusManager.GetFocusedElement(RootLayout.XamlRoot)
                is TextBox or AutoSuggestBox or PasswordBox;
        }
        catch
        {
            return false;
        }
    }
    /// <summary>添加对话框底部的识别结果：链接类型 + 推断出的文件名。</summary>
    private static string DescribeUrl(string url)
    {
        if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return "识别为 磁力链接 · 任务名会在拿到元数据后确定。";
        }

        if (url.StartsWith("ed2k://", StringComparison.OrdinalIgnoreCase))
        {
            return "识别为 ed2k 链接 · 文件名由链接携带。";
        }

        if (url.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase))
        {
            return "识别为 FTP 下载。";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "地址格式可能不完整，仍可尝试开始下载。";
        }

        var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(name))
        {
            return "未能从地址推断文件名，将按服务器返回的名字保存。";
        }

        var label = TaskNaming.CategoryKey(name, null) switch
        {
            "video" => "视频",
            "music" => "音乐",
            "documents" => "文档",
            "compressed" => "压缩包",
            "programs" => "软件",
            "torrents" => "种子",
            _ => "文件"
        };

        return $"识别为 {label} · 保存为 {name}";
    }
    private static List<string> ExtractLinks(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (Match match in LinkPattern.Matches(text))
        {
            var link = match.Value.Trim().TrimEnd(LinkTrimChars);
            if (link.Length > 8 && !result.Contains(link, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(link);
            }
        }

        return result;
    }
    private void AddLinks(IReadOnlyCollection<string> links, string prefix)
    {
        if (_manager is null || links.Count == 0)
        {
            return;
        }

        var added = 0;
        var errors = new List<string>();
        foreach (var link in links)
        {
            try
            {
                _manager.Add(link);
                added++;
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        var suffix = errors.Count > 0 ? $"，{errors.Count} 个失败：{errors[0]}" : "";
        CommandHint.Text = $"{prefix} {added} 个任务{suffix}";
    }
    private bool AddLinksFromText(string text, string prefix)
    {
        var links = ExtractLinks(text);
        if (links.Count == 0)
        {
            CommandHint.Text = "未在文本中找到可下载链接（http/https/ftp/sftp/magnet）";
            return false;
        }

        AddLinks(links, prefix);
        return true;
    }
    private void RootLayout_DragEnter(object sender, DragEventArgs e)
        => ShowDropOverlay(e.DataView);
    private void RootLayout_DragLeave(object sender, DragEventArgs e)
        => DropOverlay.Visibility = Visibility.Collapsed;
    private void RootLayout_DragOver(object sender, DragEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        if (e.DataView.Contains(StandardDataFormats.StorageItems)
            || e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "添加到 Siphon";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
            ShowDropOverlay(e.DataView);
        }
    }
    /// <summary>
    /// 拖放高亮层（借鉴 Motrix 的 DropZone）：按拖入内容给出不同的落点文案，
    /// 让用户知道松开后会发生什么，而不是只看到系统自带的拖拽小图标。
    /// </summary>
    private void ShowDropOverlay(DataPackageView view)
    {
        if (_manager is null)
        {
            return;
        }

        DropOverlay.Visibility = Visibility.Visible;
        if (view.Contains(StandardDataFormats.StorageItems))
        {
            DropTitle.Text = "松开以添加种子文件";
            DropSubtitle.Text = "支持 .torrent / .metalink / .meta4，可一次拖入多个文件。";
        }
        else if (view.Contains(StandardDataFormats.Text))
        {
            DropTitle.Text = "松开以添加链接";
            DropSubtitle.Text = "自动识别文本里的 HTTP/HTTPS、FTP、magnet 与 ed2k 链接。";
        }
        else
        {
            DropTitle.Text = "松开以添加下载";
            DropSubtitle.Text = "支持链接、magnet 与 .torrent / .metalink 文件。";
        }
    }
    private async void RootLayout_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var acted = false;
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                foreach (var item in items)
                {
                    if (item is not StorageFile file)
                    {
                        CommandHint.Text = $"暂不支持拖入文件夹：{item.Name}";
                        continue;
                    }

                    var extension = Path.GetExtension(file.Name).ToLowerInvariant();
                    if (extension == ".torrent")
                    {
                        AddTorrentFromPath(file.Path);
                        acted = true;
                    }
                    else if (extension is ".metalink" or ".meta4")
                    {
                        AddMetalinkFromPath(file.Path);
                        acted = true;
                    }
                    else
                    {
                        CommandHint.Text = $"拖入的文件不是 .torrent / .metalink：{file.Name}";
                    }
                }
            }

            if (!acted && e.DataView.Contains(StandardDataFormats.Text))
            {
                var text = await e.DataView.GetTextAsync();
                acted = AddLinksFromText(text, "已从拖放的文本添加");
            }
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"拖放失败：{ex.Message}";
        }

        if (!acted)
        {
            // 没有可添加内容时保留上面更具体的原因。
        }
    }
    private async void PasteFromClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var text = await ReadClipboardTextAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            CommandHint.Text = "剪贴板中没有文本";
            return;
        }

        AddLinksFromText(text, "已从剪贴板添加");
    }
    private async void LinkGrabber_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var text = await ReadClipboardTextAsync();
        var links = ExtractLinks(text);

        var hintText = new TextBlock
        {
            Text = links.Count == 0
                ? "剪贴板中没有链接；可粘贴网页地址抓取页面中的下载链接。"
                : $"从剪贴板提取到 {links.Count} 个链接，默认全选：",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };

        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Multiple,
            Height = 340
        };
        foreach (var link in links)
        {
            list.Items.Add(link);
        }

        if (links.Count > 0)
        {
            list.SelectAll();
        }

        // F10：按关键字过滤 + 按域名/扩展名分组统计 + 保存到子目录。
        var filterBox = new TextBox { PlaceholderText = "过滤（URL 含此关键字才显示）", Width = 470 };
        var groupSummary = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var subfolderBox = new TextBox { PlaceholderText = "保存到子目录（可空）", Width = 300 };

        string GroupSummaryText()
        {
            var byDomain = links
                .Where(link => Uri.TryCreate(link, UriKind.Absolute, out var uri))
                .GroupBy(link => new Uri(link).Host, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count())
                .Take(4)
                .Select(group => $"{group.Key}×{group.Count()}");
            return "按域名：" + string.Join("，", byDomain);
        }

        groupSummary.Text = links.Count == 0 ? "" : GroupSummaryText();

        filterBox.TextChanged += (_, _) =>
        {
            var keyword = filterBox.Text.Trim();
            list.Items.Clear();
            foreach (var link in links.Where(link =>
                         keyword.Length == 0 || link.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            {
                list.Items.Add(link);
            }

            if (keyword.Length == 0 && links.Count > 0)
            {
                list.SelectAll();
            }

            hintText.Text = keyword.Length == 0
                ? $"从剪贴板提取到 {links.Count} 个链接，默认全选："
                : $"过滤后 {list.Items.Count} / {links.Count} 个链接。";
        };

        // F1：网页链接抓取——粘贴页面 URL，用 HtmlLinkExtractor 解析 href / src / meta refresh。
        var urlBox = new TextBox
        {
            PlaceholderText = "粘贴网页 URL（http/https），抓取页面中的链接",
            Width = 470
        };
        var fetchButton = new Button { Content = "抓取网页链接" };
        fetchButton.Click += async (_, _) =>
        {
            if (!Uri.TryCreate(urlBox.Text.Trim(), UriKind.Absolute, out var pageUri) ||
                pageUri.Scheme is not ("http" or "https"))
            {
                hintText.Text = "请输入有效的 http/https 网页地址。";
                return;
            }

            fetchButton.IsEnabled = false;
            hintText.Text = "正在抓取网页…";
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Siphon");
                using var response = await client.GetAsync(pageUri, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                using var content = new MemoryStream();
                await (await response.Content.ReadAsStreamAsync()).CopyToAsync(content);
                var html = System.Text.Encoding.UTF8.GetString(content.ToArray(), 0,
                    (int)Math.Min(content.Length, 2 * 1024 * 1024));
                var baseUrl = response.RequestMessage?.RequestUri?.ToString() ?? pageUri.ToString();
                var found = HtmlLinkExtractor.Extract(html, baseUrl);
                var existing = new HashSet<string>(list.Items.OfType<string>(), StringComparer.Ordinal);
                var added = 0;
                foreach (var link in found)
                {
                    if (existing.Add(link))
                    {
                        list.Items.Add(link);
                        added++;
                    }
                }

                hintText.Text = found.Count == 0
                    ? "网页中没有解析到链接。"
                    : $"网页解析到 {found.Count} 个链接，新增 {added} 个，共 {list.Items.Count} 个。";
            }
            catch (Exception ex)
            {
                hintText.Text = "抓取失败：" + ex.Message;
            }
            finally
            {
                fetchButton.IsEnabled = true;
            }
        };

        var panel = new StackPanel { Spacing = 8, Width = 580 };
        panel.Children.Add(hintText);
        panel.Children.Add(list);
        panel.Children.Add(filterBox);
        panel.Children.Add(groupSummary);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { urlBox, fetchButton, subfolderBox }
        });

        var dialog = new ContentDialog
        {
            Title = "Link Grabber",
            Content = panel,
            PrimaryButtonText = "添加选中",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var selected = list.SelectedItems.OfType<string>().ToList();
        if (selected.Count == 0)
        {
            CommandHint.Text = "Link Grabber：没有选择链接";
            return;
        }

        // F10：可指定保存子目录。
        var subfolder = subfolderBox.Text.Trim();
        if (subfolder.Length > 0 && _manager is not null)
        {
            var directory = SiphonPaths.NormalizePath(
                Path.Combine(_manager.Config.DownloadDirectory, subfolder), _manager.Config.DownloadDirectory);
            var added = 0;
            foreach (var link in selected)
            {
                try
                {
                    _manager.Add(link, new AddOptions { Directory = directory });
                    added++;
                }
                catch
                {
                    // 单条失败不中断整批。
                }
            }

            CommandHint.Text = $"Link Grabber 已添加 {added} 个任务到 {subfolder}";
            return;
        }

        AddLinks(selected, "Link Grabber 已添加");
    }
    /// <summary>
    /// F2/F3/F4 包抓取：Hugging Face 仓库 / GitHub release / Index-of / FTP 目录 →
    /// 列清单 → 勾选 → 批量入队（相对路径映射为子目录；SHA-256 随任务校验）。
    /// </summary>
    private async void PackageGrab_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var kindBox = new ComboBox { Width = 220, SelectedIndex = 0 };
        kindBox.Items.Add(new ComboBoxItem { Content = "Hugging Face 仓库" });
        kindBox.Items.Add(new ComboBoxItem { Content = "GitHub Release" });
        kindBox.Items.Add(new ComboBoxItem { Content = "Index-of 目录页" });
        kindBox.Items.Add(new ComboBoxItem { Content = "FTP 目录" });

        var targetBox = new TextBox { PlaceholderText = "仓库（org/name 或 URL）", Width = 330 };
        void OnKindChanged()
        {
            targetBox.PlaceholderText = kindBox.SelectedIndex switch
            {
                0 => "仓库 org/name（可加 datasets/ 前缀）",
                1 => "仓库 owner/name",
                2 => "目录页地址（http/https）",
                _ => "目录地址（ftp/ftps）"
            };
        }

        kindBox.SelectionChanged += (_, _) => OnKindChanged();

        var extraBox = new TextBox { PlaceholderText = "revision / tag（可空，HF 默认 main，GitHub 默认 latest）", Width = 330 };
        var includeBox = new TextBox { PlaceholderText = "文件名过滤（通配，分号分隔；可空）", Width = 330 };

        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 300, Visibility = Visibility.Collapsed };
        var subfolderBox = new TextBox { PlaceholderText = "保存到子目录（可空；文件相对路径会保留）", Width = 330 };

        PackageListing? listing = null;
        var listButton = new Button { Content = "列清单" };
        listButton.Click += async (_, _) =>
        {
            listButton.IsEnabled = false;
            list.Items.Clear();
            list.Visibility = Visibility.Collapsed;
            status.Text = "正在获取清单…";
            try
            {
                var kind = kindBox.SelectedIndex;
                listing = kind switch
                {
                    0 => await PackageGrabber.ListHuggingFaceAsync(targetBox.Text.Trim(),
                        extraBox.Text.Trim() is { Length: > 0 } rev ? rev : null,
                        includeBox.Text.Trim() is { Length: > 0 } inc ? inc : null),
                    1 => await PackageGrabber.ListGitHubReleaseAsync(targetBox.Text.Trim(),
                        extraBox.Text.Trim() is { Length: > 0 } tag ? tag : null,
                        includeBox.Text.Trim() is { Length: > 0 } inc2 ? inc2 : null),
                    2 => await PackageGrabber.ListIndexAsync(targetBox.Text.Trim(),
                        includeBox.Text.Trim() is { Length: > 0 } inc3 ? inc3 : null),
                    _ => await PackageGrabber.ListFtpAsync(targetBox.Text.Trim(),
                        includeBox.Text.Trim() is { Length: > 0 } inc4 ? inc4 : null)
                };

                foreach (var entry in listing.Entries)
                {
                    list.Items.Add(entry);
                }

                list.Visibility = Visibility.Visible;
                if (listing.Entries.Count <= 3000)
                {
                    list.SelectAll();
                }

                status.Text = listing.Truncated
                    ? $"已截断到前 {listing.Entries.Count} 条（超过上限 {PackageGrabber.MaxEntries}）。"
                    : $"共 {listing.Entries.Count} 个文件。";
            }
            catch (Exception ex)
            {
                status.Text = "列清单失败：" + ex.Message;
            }
            finally
            {
                listButton.IsEnabled = true;
            }
        };

        var panel = new StackPanel { Spacing = 8, Width = 580 };
        panel.Children.Add(kindBox);
        panel.Children.Add(targetBox);
        panel.Children.Add(extraBox);
        panel.Children.Add(includeBox);
        panel.Children.Add(listButton);
        panel.Children.Add(status);
        panel.Children.Add(list);
        panel.Children.Add(subfolderBox);

        var dialog = new ContentDialog
        {
            Title = "包抓取",
            Content = panel,
            PrimaryButtonText = "添加选中",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || listing is null)
        {
            return;
        }

        var selected = list.SelectedItems.OfType<PackageEntry>().ToList();
        if (selected.Count == 0)
        {
            CommandHint.Text = "包抓取：没有选择文件";
            return;
        }

        var subfolder = subfolderBox.Text.Trim();
        var added = 0;
        var errors = new List<string>();
        foreach (var entry in selected)
        {
            try
            {
                var relative = entry.Path.Replace('/', Path.DirectorySeparatorChar);
                var relativeDirectory = Path.GetDirectoryName(relative);
                var directory = string.IsNullOrEmpty(subfolder) && string.IsNullOrEmpty(relativeDirectory)
                    ? null
                    : SiphonPaths.NormalizePath(
                        Path.Combine(_manager.Config.DownloadDirectory,
                            subfolder, relativeDirectory ?? string.Empty),
                        _manager.Config.DownloadDirectory);

                var options = new AddOptions { Directory = directory };
                if (!string.IsNullOrEmpty(entry.Sha256))
                {
                    options.Checksum = "sha256:" + entry.Sha256;
                }

                _manager.Add(entry.Url, options);
                added++;
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        var checksumNote = selected.Any(entry => !string.IsNullOrEmpty(entry.Sha256))
            ? $"，{selected.Count(entry => !string.IsNullOrEmpty(entry.Sha256))} 个带 SHA-256 校验"
            : "";
            CommandHint.Text = errors.Count > 0
                ? $"包抓取：{added} 个已入队，{errors.Count} 个失败：{errors[0]}"
                : $"包抓取：{added} 个文件已入队{checksumNote}";
    }
    /// <summary>G3：播放列表 / 频道选集——yt-dlp flat 枚举 → 勾选/范围 → 逐条入队。</summary>
    /// <summary>
    /// G2/G4：视频选项下载——画质档位、字幕、章节/片段、直播录制，
    /// 选项随任务存 JSON，由 yt-dlp 引擎展开为命令行参数。
    /// </summary>
    private async void VideoOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var urlBox = new TextBox { PlaceholderText = "视频页地址（走 yt-dlp 引擎）", Width = 420 };

        var qualityBox = new ComboBox { Width = 160, Header = "画质档位", SelectedIndex = 1 };
        foreach (var (label, value) in new[]
                 {
                     ("最佳", "best"), ("4K（2160p）", "2160p"), ("2K（1440p）", "1440p"),
                     ("1080p", "1080p"), ("720p", "720p"), ("480p", "480p")
                 })
        {
            qualityBox.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        var subsBox = new ComboBox { Width = 160, Header = "字幕", SelectedIndex = 0 };
        foreach (var (label, value) in new[]
                 {
                     ("不下载", ""), ("全部语言", "all"), ("简体中文", "zh-Hans,zh-CN"),
                     ("简中+英文", "zh-Hans,zh-CN,en"), ("自定义…", "__custom__")
                 })
        {
            subsBox.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        var subsCustom = new TextBox { PlaceholderText = "语言码（逗号分隔，如 zh-Hans,en）", Width = 220, Visibility = Visibility.Collapsed };
        subsBox.SelectionChanged += (_, _) =>
            subsCustom.Visibility = (subsBox.SelectedItem as ComboBoxItem)?.Tag as string == "__custom__"
                ? Visibility.Visible
                : Visibility.Collapsed;
        var embedSubs = new CheckBox { Content = "字幕嵌入视频（需 ffmpeg）", VerticalAlignment = VerticalAlignment.Center };

        var chaptersBox = new TextBox { PlaceholderText = "章节关键字（逗号分隔，可空）" };
        var startBox = new TextBox { PlaceholderText = "片段起点（如 00:01:30 或 90，可空）", Width = 260 };
        var endBox = new TextBox { PlaceholderText = "片段终点（同上，可空）", Width = 260 };
        var liveBox = new CheckBox { Content = "直播录制（--hls-use-mpegts，live-from-start）" };

        var panel = new StackPanel { Spacing = 10, Width = 580 };
        panel.Children.Add(urlBox);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { qualityBox, subsBox, embedSubs }
        });
        panel.Children.Add(subsCustom);
        panel.Children.Add(chaptersBox);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { startBox, endBox }
        });
        panel.Children.Add(liveBox);

        var dialog = new ContentDialog
        {
            Title = "视频选项下载",
            Content = panel,
            PrimaryButtonText = "添加任务",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var url = urlBox.Text.Trim();
        if (url.Length == 0)
        {
            CommandHint.Text = "视频选项：地址为空";
            return;
        }

        var subsTag = (subsBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var subsLang = subsTag == "__custom__" ? subsCustom.Text.Trim() : subsTag;
        var options = new YtDlpTaskOptions
        {
            Quality = (qualityBox.SelectedItem as ComboBoxItem)?.Tag as string,
            SubsLang = subsLang.Length > 0 ? subsLang : null,
            EmbedSubs = embedSubs.IsChecked == true && subsLang.Length > 0,
            Chapters = chaptersBox.Text.Trim() is { Length: > 0 } chapters ? chapters : null,
            SectionStart = startBox.Text.Trim() is { Length: > 0 } start ? start : null,
            SectionEnd = endBox.Text.Trim() is { Length: > 0 } end ? end : null,
            Live = liveBox.IsChecked == true
        };

        try
        {
            _manager.Add(url, new AddOptions
            {
                Engine = "ytdlp",
                Note = "视频选项下载",
                YtDlpOptions = options.ToJson()
            });
            CommandHint.Text = options.Live
                ? "视频选项任务已添加（直播录制模式）"
                : $"视频选项任务已添加（{options.Quality ?? "最佳"}{(options.SubsLang is not null ? " · 带字幕" : "")}{(options.Chapters is not null ? " · 章节" : "")}）";
        }
        catch (Exception ex)
        {
            CommandHint.Text = "添加失败：" + ex.Message;
        }
    }
    private async void Playlist_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var urlBox = new TextBox { PlaceholderText = "播放列表 / 频道地址", Width = 420 };
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var parseButton = new Button { Content = "解析列表" };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 300, Visibility = Visibility.Collapsed };

        IReadOnlyList<PlaylistEntry>? entries = null;
        parseButton.Click += async (_, _) =>
        {
            parseButton.IsEnabled = false;
            status.Text = "正在枚举播放列表（不下载媒体）…";
            list.Items.Clear();
            list.Visibility = Visibility.Collapsed;
            try
            {
                entries = await PlaylistSupport.ListOnlineAsync(urlBox.Text.Trim());
                foreach (var entry in entries)
                {
                    var line = entry.Duration is { } duration
                        ? $"{entry.Name}  ·  {TimeSpan.FromSeconds(duration):hh\\:mm\\:ss}"
                        : entry.Name;
                    list.Items.Add(new ComboBoxItem { Content = line, Tag = entry.Url });
                }

                list.Visibility = Visibility.Visible;
                if (entries.Count <= 200)
                {
                    list.SelectAll();
                }

                status.Text = $"共 {entries.Count} 项{(entries.Count >= PlaylistSupport.MaxEntries ? $"（已截断到 {PlaylistSupport.MaxEntries}）" : "")}。";
            }
            catch (Exception ex)
            {
                status.Text = "解析失败：" + ex.Message;
            }
            finally
            {
                parseButton.IsEnabled = true;
            }
        };

        var fromBox = new NumberBox { Header = "起始序号", Value = 1, Minimum = 1, Width = 110 };
        var toBox = new NumberBox { Header = "结束序号（0=末尾）", Value = 0, Minimum = 0, Width = 150 };
        var applyRange = new Button { Content = "按范围选择" };
        applyRange.Click += (_, _) =>
        {
            if (entries is null)
            {
                return;
            }

            list.SelectedItems.Clear();
            var from = (int)Math.Clamp(fromBox.Value, 1, entries.Count);
            var to = toBox.Value <= 0 ? entries.Count : (int)Math.Clamp(toBox.Value, 1, entries.Count);
            for (var i = from; i <= Math.Min(to, list.Items.Count); i++)
            {
                list.SelectedItems.Add(list.Items[i - 1]);
            }

            status.Text = $"已按范围选择 {list.SelectedItems.Count} 项。";
        };

        var panel = new StackPanel { Spacing = 8, Width = 580 };
        panel.Children.Add(urlBox);
        panel.Children.Add(parseButton);
        panel.Children.Add(status);
        panel.Children.Add(list);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { fromBox, toBox, applyRange }
        });

        var dialog = new ContentDialog
        {
            Title = "播放列表选集",
            Content = panel,
            PrimaryButtonText = "添加选中",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var selected = list.SelectedItems.OfType<ComboBoxItem>()
            .Select(item => item.Tag as string).Where(url => url is not null).ToList();
        if (selected.Count == 0)
        {
            CommandHint.Text = "播放列表：没有选择条目";
            return;
        }

        AddLinks(selected!, "播放列表已添加");
    }
    /// <summary>G7：图库抓取——gallery-dl -g 枚举直链 → 勾选 → 入队。</summary>
    private async void Gallery_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var urlBox = new TextBox { PlaceholderText = "图库 / 相册地址", Width = 420 };
        var rangeBox = new TextBox { PlaceholderText = "范围（gallery-dl --range 语法，如 1-30；可空）", Width = 300 };
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var listButton = new Button { Content = "列图片" };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 300, Visibility = Visibility.Collapsed };

        listButton.Click += async (_, _) =>
        {
            listButton.IsEnabled = false;
            status.Text = "正在枚举图库…";
            list.Items.Clear();
            list.Visibility = Visibility.Collapsed;
            try
            {
                var urls = await PlaylistSupport.ListGalleryUrlsAsync(urlBox.Text.Trim(),
                    rangeBox.Text.Trim() is { Length: > 0 } range ? range : null);
                foreach (var url in urls)
                {
                    list.Items.Add(url);
                }

                list.Visibility = Visibility.Visible;
                if (urls.Count <= 100)
                {
                    list.SelectAll();
                }

                status.Text = $"共 {urls.Count} 个直链。";
            }
            catch (Exception ex)
            {
                status.Text = "枚举失败：" + ex.Message;
            }
            finally
            {
                listButton.IsEnabled = true;
            }
        };

        var panel = new StackPanel { Spacing = 8, Width = 580 };
        panel.Children.Add(urlBox);
        panel.Children.Add(rangeBox);
        panel.Children.Add(listButton);
        panel.Children.Add(status);
        panel.Children.Add(list);

        var dialog = new ContentDialog
        {
            Title = "图库抓取",
            Content = panel,
            PrimaryButtonText = "添加选中",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var selected = list.SelectedItems.OfType<string>().ToList();
        if (selected.Count == 0)
        {
            CommandHint.Text = "图库抓取：没有选择图片";
            return;
        }

        AddLinks(selected, "图库已添加");
    }
    /// <summary>
    /// G10/F5/F6：远端 ZIP。用 HTTP Range 读中央目录列条目（不下载整包），
    /// 多选条目后批量解压到目标目录（逐条 CRC32 校验 + 防 zip slip）。
    /// </summary>
    private async void RemoteZip_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var urlBox = new TextBox
        {
            Header = "ZIP 地址（HTTP/HTTPS）",
            PlaceholderText = "https://example.com/archive.zip",
            Width = 480
        };
        var listButton = new Button { Content = "列条目", Margin = new Thickness(0, 4, 0, 0) };
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 320, Visibility = Visibility.Collapsed };

        var destBox = new TextBox
        {
            Header = "解压到（留空 = 下载目录\\ZIP 名）",
            Text = "",
            PlaceholderText = _manager.Config.DownloadDirectory,
            Width = 480
        };
        var browse = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
        browse.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                destBox.Text = folder.Path;
            }
        };

        var destRow = new Grid { ColumnSpacing = 8 };
        destRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        destRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        destRow.Children.Add(destBox);
        Grid.SetColumn(browse, 1);
        destRow.Children.Add(browse);

        var panel = new StackPanel { Spacing = 8, Width = 560 };
        panel.Children.Add(urlBox);
        panel.Children.Add(listButton);
        panel.Children.Add(destRow);
        panel.Children.Add(status);
        panel.Children.Add(list);

        var dialog = new ContentDialog
        {
            Title = "远程 ZIP",
            Content = panel,
            PrimaryButtonText = "下载所选",
            PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"],
            IsPrimaryButtonEnabled = false,
            CloseButtonText = "关闭",
            XamlRoot = RootLayout.XamlRoot
        };

        var loadCts = new CancellationTokenSource();
        dialog.Closed += (_, _) => loadCts.Cancel();

        listButton.Click += async (_, _) =>
        {
            var url = urlBox.Text.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                status.Text = "请输入合法的 http/https 地址。";
                return;
            }

            listButton.IsEnabled = false;
            status.Text = "正在用 Range 读取中央目录（不下载整包）…";
            try
            {
                var archive = await RemoteZipReader.OpenAsync(url, null, loadCts.Token);
                list.Items.Clear();
                foreach (var entry in archive.Entries)
                {
                    list.Items.Add(new RemoteZipRow(
                        entry.Path,
                        TaskNaming.FormatBytes(entry.UncompressedSize),
                        entry.IsSupported));
                }

                list.Visibility = Visibility.Visible;
                status.Text = $"共 {archive.Entries.Count} 个条目（归档 {TaskNaming.FormatBytes(archive.Size)}）；"
                              + "勾选要下载的条目后点「下载所选」。不支持的压缩方法条目已标出。";
                dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
            }
            catch (Exception ex)
            {
                status.Text = "读取失败：" + ex.Message;
            }
            finally
            {
                listButton.IsEnabled = true;
            }
        };

        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;

        var extractCts = new CancellationTokenSource();
        dialog.Closed += (_, _) => extractCts.Cancel();

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var url = urlBox.Text.Trim();
            var entries = list.SelectedItems.OfType<RemoteZipRow>()
                .Where(row => row.Supported)
                .Select(row => row.EntryPath)
                .ToList();
            if (entries.Count == 0)
            {
                args.Cancel = true;
                status.Text = "请勾选至少一个支持的条目。";
                return;
            }

            var target = destBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(target))
            {
                var zipName = Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                    ? Path.GetFileName(parsed.LocalPath)
                    : "";
                if (string.IsNullOrWhiteSpace(zipName))
                {
                    zipName = "remote-zip";
                }

                if (zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    zipName = zipName[..^4];
                }

                target = Path.Combine(_manager.Config.DownloadDirectory, zipName);
            }

            var dest = SiphonPaths.NormalizePath(target, _manager.Config.DownloadDirectory);
            Directory.CreateDirectory(dest);

            args.Cancel = true; // 提取完成后再手动关闭
            dialog.IsPrimaryButtonEnabled = false;
            try
            {
                var reader = new RemoteZipReader(url);
                var archive = await RemoteZipReader.OpenAsync(url, null, extractCts.Token);
                var done = 0;
                foreach (var wanted in entries)
                {
                    extractCts.Token.ThrowIfCancellationRequested();
                    var entry = archive.Entries.FirstOrDefault(e2 => string.Equals(e2.Path, wanted, StringComparison.Ordinal));
                    if (entry is null)
                    {
                        continue;
                    }

                    status.Text = $"正在提取 {++done}/{entries.Count}：{wanted}";
                    await reader.ExtractAsync(entry, dest, extractCts.Token);
                }

                status.Text = $"完成：{entries.Count} 个条目已写入 {dest}";
                await Task.Delay(400, CancellationToken.None);
                dialog.Hide();
            }
            catch (OperationCanceledException)
            {
                // 对话框已关闭。
            }
            catch (Exception ex)
            {
                status.Text = "提取失败：" + ex.Message;
                dialog.IsPrimaryButtonEnabled = true;
            }
        };

        await dialog.ShowAsync();
    }
}
