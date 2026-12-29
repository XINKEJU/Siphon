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
            CommandHint.Text = L10n.T("已添加：{0}", task.Name);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("添加失败：{0}", ex.Message);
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
            CommandHint.Text = L10n.T("已添加种子：{0}", task.Name);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("添加种子失败：{0}", ex.Message);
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
            CommandHint.Text = L10n.T("已添加元链接：{0}", task.Name);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("添加元链接失败：{0}", ex.Message);
        }
    }
    private async void AddUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        // 参考 AB Download Manager 的添加对话框：地址行内嵌「粘贴」、目录行内嵌「浏览…」，
        // 底部实时显示识别出的文件名与类型，不用点开始才知道会存成什么。
        var urlBox = new TextBox
        {
            Header = L10n.T("下载地址"),
            PlaceholderText = L10n.T("https://example.com/file.zip 或 magnet:?xt=…")
        };

        var pasteButton = new Button
        {
            Content = L10n.T("粘贴"),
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
            Header = L10n.T("文件名（可选）"),
            PlaceholderText = L10n.T("留空则从地址推导")
        };
        var dirBox = new TextBox
        {
            Header = L10n.T("保存目录"),
            Text = _manager.Config.DownloadDirectory
        };

        var browseButton = new Button
        {
            Content = L10n.T("浏览…"),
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
            Text = L10n.T("支持 HTTP/HTTPS、FTP、magnet、.torrent 与 ed2k 链接；批量序列 {001..010} / {a,b,c}。")
        };

        var panel = new StackPanel { Spacing = 10, Width = 460 };
        panel.Children.Add(urlRow);
        panel.Children.Add(nameBox);
        panel.Children.Add(dirRow);
        panel.Children.Add(hint);

        var dialog = new ContentDialog
        {
            Title = L10n.T("添加下载"),
            Content = panel,
            PrimaryButtonText = L10n.T("开始下载"),
            CloseButtonText = L10n.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = RootLayout.XamlRoot
        };

        void UpdateHint()
        {
            var url = urlBox.Text.Trim();
            dialog.IsPrimaryButtonEnabled = url.Length > 0;
            hint.Text = url.Length == 0
                ? L10n.T("支持 HTTP/HTTPS、FTP、magnet、.torrent 与 ed2k 链接。")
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
            CommandHint.Text = L10n.T("未添加：URL 为空");
            return;
        }

        try
        {
            // A6：支持 {001..010} / {1..10..2} / {a,b,c} 批量序列展开（上限 1000）。
            var urls = BatchSequence.Expand(url);
            var explicitName = string.IsNullOrWhiteSpace(nameBox.Text) ? null : nameBox.Text.Trim();
            var dir = string.IsNullOrWhiteSpace(dirBox.Text) ? null : dirBox.Text.Trim();
            var added = 0;
            _conflictQueue.ResetBulkPolicy();
            foreach (var candidate in urls)
            {
                if (await AddOneWithConflictAsync(candidate, new AddOptions
                    {
                        Name = urls.Count == 1 ? explicitName : null,
                        Directory = dir
                    }))
                {
                    added++;
                }
            }

            CommandHint.Text = added == 1
                ? L10n.T("已添加：{0}", _manager.GetSnapshot().LastOrDefault()?.Name ?? url)
                : L10n.T("已按批量序列添加 {0} 个任务", added);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("添加失败：{0}", ex.Message);
        }
    }
    private async void AddTorrent_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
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
                ? L10n.T("已添加元链接：{0}（aria2.addMetalink）", task.Name)
                : L10n.T("已添加种子：{0}（aria2）", task.Name);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("添加种子失败：{0}", ex.Message);
        }
    }
    /// <summary>添加对话框底部的识别结果提示（逻辑在 Core 的 LinkScanner）。</summary>
    private static string DescribeUrl(string url) => LinkScanner.DescribeUrl(url);
    /// <summary>自由文本中的链接提取（逻辑在 Core 的 LinkScanner）。</summary>
    private static List<string> ExtractLinks(string text) => LinkScanner.ExtractLinks(text);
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
    private async void AddLinks(IReadOnlyCollection<string> links, string prefix)
    {
        if (_manager is null || links.Count == 0)
        {
            return;
        }

        var added = 0;
        var errors = new List<string>();
        _conflictQueue.ResetBulkPolicy();
        foreach (var link in links)
        {
            try
            {
                if (await AddOneWithConflictAsync(link, new AddOptions()))
                {
                    added++;
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        var suffix = errors.Count > 0 ? L10n.T("，{0} 个失败：{1}", errors.Count, errors[0]) : "";
        CommandHint.Text = L10n.T("{0} {1} 个任务{2}", prefix, added, suffix);
    }

    /// <summary>G9：按磁盘实况逐条裁决名称冲突（覆盖 / 重命名 / 跳过 / 全选策略）。</summary>
    private static string InferNameForConflict(string url, AddOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Name))
        {
            return TaskNaming.SanitizeFileName(options.Name.Trim());
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "download";
        }

        var leaf = Uri.UnescapeDataString(uri.LocalPath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        return TaskNaming.SanitizeFileName(string.IsNullOrWhiteSpace(leaf) ? uri.Host + ".download" : leaf);
    }

    private async Task<bool> AddOneWithConflictAsync(string url, AddOptions options)
    {
        if (_manager is null)
        {
            return false;
        }

        if (!string.Equals(_manager.Config.ConflictPolicy, "ask", StringComparison.OrdinalIgnoreCase))
        {
            _manager.Add(url, options);
            return true;
        }

        var directory = SiphonPaths.NormalizePath(
            options.Directory ?? _manager.Config.DownloadDirectory, _manager.Config.DownloadDirectory);
        var name = InferNameForConflict(url, options);
        var hit = _conflictQueue.Enqueue(directory, name, "ask");
        if (hit is not null)
        {
            var decision = await AskConflictAsync(hit);
            if (decision == ConflictResolution.Skip)
            {
                return false;
            }

            options.ConflictPolicy = hit.ConflictPolicyFor(decision);
        }

        _manager.Add(url, options);
        return true;
    }

    private async Task<ConflictResolution> AskConflictAsync(ConflictHit hit)
    {
        if (_conflictQueue.NextDecision() is { } bulk)
        {
            return bulk;
        }

        var detail = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = L10n.T("目标已存在：{0}", hit.Candidate) + "\n"
                + L10n.T("现有文件：{0}（{1}，{2}）", hit.ExistingPath,
                    hit.IsDirectory ? L10n.T("文件夹") : TaskNaming.FormatBytes(hit.Size),
                    hit.ModifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
        };
        var applyAll = new CheckBox { Content = L10n.T("应用到本次全部冲突") };
        var panel = new StackPanel { Spacing = 10, Children = { detail, applyAll } };
        var dialog = new ContentDialog
        {
            Title = L10n.T("文件名冲突"),
            Content = panel,
            PrimaryButtonText = L10n.T("覆盖"),
            SecondaryButtonText = L10n.T("重命名"),
            CloseButtonText = L10n.T("跳过"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };
        var result = await dialog.ShowAsync();
        var decision = result == ContentDialogResult.Primary
            ? ConflictResolution.Overwrite
            : result == ContentDialogResult.Secondary
                ? ConflictResolution.Rename
                : ConflictResolution.Skip;
        _conflictQueue.Decide(decision, applyAll.IsChecked == true);
        return decision;
    }
    private bool AddLinksFromText(string text, string prefix)
    {
        // E24：.ef2 列表（IDM 式文本交换格式）自带文件名、referer、cookie 与 UA——按块导入，
        // 而不是把块里的地址行当普通链接丢掉这些信息。
        if (Ef2List.LooksLikeEf2(text))
        {
            AddEf2Entries(Ef2List.Parse(text), prefix);
            return true;
        }

        var links = ExtractLinks(text);
        if (links.Count == 0)
        {
            CommandHint.Text = L10n.T("未在文本中找到可下载链接（http/https/ftp/sftp/magnet）");
            return false;
        }

        AddLinks(links, prefix);
        return true;
    }
    private void AddEf2Entries(IReadOnlyList<Ef2Entry> entries, string prefix)
    {
        if (_manager is null)
        {
            return;
        }

        var added = 0;
        var errors = new List<string>();
        foreach (var entry in entries)
        {
            try
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(entry.Referer))
                {
                    headers["Referer"] = entry.Referer;
                }

                if (!string.IsNullOrWhiteSpace(entry.Cookie))
                {
                    headers["Cookie"] = entry.Cookie;
                }

                if (!string.IsNullOrWhiteSpace(entry.UserAgent))
                {
                    headers["User-Agent"] = entry.UserAgent;
                }

                _manager.Add(entry.Url, new AddOptions { Name = entry.FileName, Headers = headers });
                added++;
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (added == 0)
        {
            CommandHint.Text = L10n.T("未在文本中找到可下载链接（http/https/ftp/sftp/magnet）");
            return;
        }

        var suffix = errors.Count > 0 ? L10n.T("，{0} 个失败：{1}", errors.Count, errors[0]) : "";
        CommandHint.Text = L10n.T("{0} {1} 个任务{2}", prefix, added, suffix);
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
            e.DragUIOverride.Caption = L10n.T("添加到 Siphon");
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
            DropTitle.Text = L10n.T("松开以添加种子文件");
            DropSubtitle.Text = L10n.T("支持 .torrent / .metalink / .meta4，可一次拖入多个文件。");
        }
        else if (view.Contains(StandardDataFormats.Text))
        {
            DropTitle.Text = L10n.T("松开以添加链接");
            DropSubtitle.Text = L10n.T("自动识别文本里的 HTTP/HTTPS、FTP、magnet 与 ed2k 链接。");
        }
        else
        {
            DropTitle.Text = L10n.T("松开以添加下载");
            DropSubtitle.Text = L10n.T("支持链接、magnet 与 .torrent / .metalink 文件。");
        }
    }
    private async void RootLayout_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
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
                        CommandHint.Text = L10n.T("暂不支持拖入文件夹：{0}", item.Name);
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
                    else if (extension is ".ef2" or ".txt" or ".htm" or ".html" or ".csv")
                    {
                        // E24：地址列表文件（IDM .ef2 块或每行一个地址的文本）拖入即导入。
                        try
                        {
                            var text = File.ReadAllText(file.Path);
                            acted = AddLinksFromText(text, L10n.T("已从 {0} 导入", file.Name));
                        }
                        catch (Exception ex)
                        {
                            CommandHint.Text = L10n.T("列表文件读取失败：{0}", ex.Message);
                        }
                    }
                    else
                    {
                        CommandHint.Text = L10n.T("拖入的文件不是 .torrent / .metalink：{0}", file.Name);
                    }
                }
            }

            if (!acted && e.DataView.Contains(StandardDataFormats.Text))
            {
                var text = await e.DataView.GetTextAsync();
                acted = AddLinksFromText(text, L10n.T("已从拖放的文本添加"));
            }
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("拖放失败：{0}", ex.Message);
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
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        var text = await ReadClipboardTextAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            CommandHint.Text = L10n.T("剪贴板中没有文本");
            return;
        }

        AddLinksFromText(text, L10n.T("已从剪贴板添加"));
    }
    private async void LinkGrabber_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        var text = await ReadClipboardTextAsync();
        var links = ExtractLinks(text);

        var hintText = new TextBlock
        {
            Text = links.Count == 0
                ? L10n.T("剪贴板中没有链接；可粘贴网页地址抓取页面中的下载链接。")
                : L10n.T("从剪贴板提取到 {0} 个链接，默认全选：", links.Count),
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
        var filterBox = new TextBox { PlaceholderText = L10n.T("过滤（URL 含此关键字才显示）"), Width = 470 };
        var groupSummary = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var subfolderBox = new TextBox { PlaceholderText = L10n.T("保存到子目录（可空）"), Width = 300 };

        string GroupSummaryText()
        {
            var byDomain = links
                .Where(link => Uri.TryCreate(link, UriKind.Absolute, out var uri))
                .GroupBy(link => new Uri(link).Host, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(group => group.Count())
                .Take(4)
                .Select(group => $"{group.Key}×{group.Count()}");
            return L10n.T("按域名：") + string.Join("，", byDomain);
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
                ? L10n.T("从剪贴板提取到 {0} 个链接，默认全选：", links.Count)
                : L10n.T("过滤后 {0} / {1} 个链接。", list.Items.Count, links.Count);
        };

        // F1：网页链接抓取——粘贴页面 URL，用 HtmlLinkExtractor 解析 href / src / meta refresh。
        var urlBox = new TextBox
        {
            PlaceholderText = L10n.T("粘贴网页 URL（http/https），抓取页面中的链接"),
            Width = 470
        };
        var fetchButton = new Button { Content = L10n.T("抓取网页链接") };
        fetchButton.Click += async (_, _) =>
        {
            if (!Uri.TryCreate(urlBox.Text.Trim(), UriKind.Absolute, out var pageUri) ||
                pageUri.Scheme is not ("http" or "https"))
            {
                hintText.Text = L10n.T("请输入有效的 http/https 网页地址。");
                return;
            }

            fetchButton.IsEnabled = false;
            hintText.Text = L10n.T("正在抓取网页…");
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
                    ? L10n.T("网页中没有解析到链接。")
                    : L10n.T("网页解析到 {0} 个链接，新增 {1} 个，共 {2} 个。", found.Count, added, list.Items.Count);
            }
            catch (Exception ex)
            {
                hintText.Text = L10n.T("抓取失败：") + ex.Message;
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
            PrimaryButtonText = L10n.T("添加选中"),
            CloseButtonText = L10n.T("取消"),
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
            CommandHint.Text = L10n.T("Link Grabber：没有选择链接");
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

            CommandHint.Text = L10n.T("Link Grabber 已添加 {0} 个任务到 {1}", added, subfolder);
            return;
        }

        AddLinks(selected, L10n.T("Link Grabber 已添加"));
    }
    /// <summary>
    /// F2/F3/F4 包抓取：Hugging Face 仓库 / GitHub release / Index-of / FTP 目录 →
    /// 列清单 → 勾选 → 批量入队（相对路径映射为子目录；SHA-256 随任务校验）。
    /// </summary>
    private async void PackageGrab_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        var kindBox = new ComboBox { Width = 220, SelectedIndex = 0 };
        kindBox.Items.Add(new ComboBoxItem { Content = L10n.T("Hugging Face 仓库") });
        kindBox.Items.Add(new ComboBoxItem { Content = "GitHub Release" });
        kindBox.Items.Add(new ComboBoxItem { Content = L10n.T("Index-of 目录页") });
        kindBox.Items.Add(new ComboBoxItem { Content = L10n.T("FTP 目录") });

        var targetBox = new TextBox { PlaceholderText = L10n.T("仓库（org/name 或 URL）"), Width = 330 };
        void OnKindChanged()
        {
            targetBox.PlaceholderText = kindBox.SelectedIndex switch
            {
                0 => L10n.T("仓库 org/name（可加 datasets/ 前缀）"),
                1 => L10n.T("仓库 owner/name"),
                2 => L10n.T("目录页地址（http/https）"),
                _ => L10n.T("目录地址（ftp/ftps）")
            };
        }

        kindBox.SelectionChanged += (_, _) => OnKindChanged();

        var extraBox = new TextBox { PlaceholderText = L10n.T("revision / tag（可空，HF 默认 main，GitHub 默认 latest）"), Width = 330 };
        var includeBox = new TextBox { PlaceholderText = L10n.T("文件名过滤（通配，分号分隔；可空）"), Width = 330 };

        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 300, Visibility = Visibility.Collapsed };
        var subfolderBox = new TextBox { PlaceholderText = L10n.T("保存到子目录（可空；文件相对路径会保留）"), Width = 330 };

        PackageListing? listing = null;
        var listButton = new Button { Content = L10n.T("列清单") };
        listButton.Click += async (_, _) =>
        {
            listButton.IsEnabled = false;
            list.Items.Clear();
            list.Visibility = Visibility.Collapsed;
            status.Text = L10n.T("正在获取清单…");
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
                    ? L10n.T("已截断到前 {0} 条（超过上限 {1}）。", listing.Entries.Count, PackageGrabber.MaxEntries)
                    : L10n.T("共 {0} 个文件。", listing.Entries.Count);
            }
            catch (Exception ex)
            {
                status.Text = L10n.T("列清单失败：") + ex.Message;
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
            Title = L10n.T("包抓取"),
            Content = panel,
            PrimaryButtonText = L10n.T("添加选中"),
            CloseButtonText = L10n.T("取消"),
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
            CommandHint.Text = L10n.T("包抓取：没有选择文件");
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
            ? L10n.T("，{0} 个带 SHA-256 校验", selected.Count(entry => !string.IsNullOrEmpty(entry.Sha256)))
            : "";
            CommandHint.Text = errors.Count > 0
                ? L10n.T("包抓取：{0} 个已入队，{1} 个失败：{2}", added, errors.Count, errors[0])
                : L10n.T("包抓取：{0} 个文件已入队{1}", added, checksumNote);
    }
    /// <summary>G3：播放列表 / 频道选集——yt-dlp flat 枚举 → 勾选/范围 → 逐条入队。</summary>
    /// <summary>
    /// G2/G4/G9/G10：视频选项下载——画质档位、字幕、音轨语言、仅字幕、章节/片段、直播录制，
    /// 选项随任务存 JSON，由 yt-dlp 引擎展开为命令行参数。
    /// </summary>
    private async void VideoOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        var urlBox = new TextBox { PlaceholderText = L10n.T("视频页地址（走 yt-dlp 引擎）"), Width = 420 };

        var qualityBox = new ComboBox { Width = 160, Header = L10n.T("画质档位"), SelectedIndex = 1 };
        foreach (var (label, value) in new[]
                 {
                     (L10n.T("最佳"), "best"), ("4K（2160p）", "2160p"), ("2K（1440p）", "1440p"),
                     ("1080p", "1080p"), ("720p", "720p"), ("480p", "480p")
                 })
        {
            qualityBox.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        var subsBox = new ComboBox { Width = 160, Header = L10n.T("字幕"), SelectedIndex = 0 };
        foreach (var (label, value) in new[]
                 {
                     (L10n.T("不下载"), ""), (L10n.T("全部语言"), "all"), (L10n.T("简体中文"), "zh-Hans,zh-CN"),
                     (L10n.T("简中+英文"), "zh-Hans,zh-CN,en"), (L10n.T("自定义…"), "__custom__")
                 })
        {
            subsBox.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        var subsCustom = new TextBox { PlaceholderText = L10n.T("语言码（逗号分隔，如 zh-Hans,en）"), Width = 220, Visibility = Visibility.Collapsed };
        subsBox.SelectionChanged += (_, _) =>
            subsCustom.Visibility = (subsBox.SelectedItem as ComboBoxItem)?.Tag as string == "__custom__"
                ? Visibility.Visible
                : Visibility.Collapsed;
        var embedSubs = new CheckBox { Content = L10n.T("字幕嵌入视频（需 ffmpeg）"), VerticalAlignment = VerticalAlignment.Center };

        // G10：音轨语言——有该语言音轨时优先，没有回退任意音轨。
        var audioBox = new ComboBox { Width = 160, Header = L10n.T("音轨语言"), SelectedIndex = 0 };
        foreach (var (label, value) in new[]
                 {
                     (L10n.T("不限定"), ""), (L10n.T("简体中文"), "zh"), (L10n.T("英语"), "en"),
                     (L10n.T("日语"), "ja"), (L10n.T("韩语"), "ko"), (L10n.T("自定义…"), "__custom__")
                 })
        {
            audioBox.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        var audioCustom = new TextBox { PlaceholderText = L10n.T("语言码（如 de）"), Width = 160, Visibility = Visibility.Collapsed };
        audioBox.SelectionChanged += (_, _) =>
            audioCustom.Visibility = (audioBox.SelectedItem as ComboBoxItem)?.Tag as string == "__custom__"
                ? Visibility.Visible
                : Visibility.Collapsed;

        // G9：只下字幕，不下载视频本体。
        var subsOnly = new CheckBox { Content = L10n.T("仅下载字幕（不下载视频）"), VerticalAlignment = VerticalAlignment.Center };

        var chaptersBox = new TextBox { PlaceholderText = L10n.T("章节关键字（逗号分隔，可空）") };
        var startBox = new TextBox { PlaceholderText = L10n.T("片段起点（如 00:01:30 或 90，可空）"), Width = 260 };
        var endBox = new TextBox { PlaceholderText = L10n.T("片段终点（同上，可空）"), Width = 260 };
        var liveBox = new CheckBox { Content = L10n.T("直播录制（--hls-use-mpegts，live-from-start）") };

        var panel = new StackPanel { Spacing = 10, Width = 580 };
        panel.Children.Add(urlBox);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { qualityBox, subsBox, embedSubs }
        });
        panel.Children.Add(subsCustom);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { audioBox, audioCustom, subsOnly }
        });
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
            Title = L10n.T("视频选项下载"),
            Content = panel,
            PrimaryButtonText = L10n.T("添加任务"),
            CloseButtonText = L10n.T("取消"),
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
            CommandHint.Text = L10n.T("视频选项：地址为空");
            return;
        }

        var subsTag = (subsBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var subsLang = subsTag == "__custom__" ? subsCustom.Text.Trim() : subsTag;
        var audioTag = (audioBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var audioLang = audioTag == "__custom__" ? audioCustom.Text.Trim() : audioTag;
        var options = new YtDlpTaskOptions
        {
            Quality = (qualityBox.SelectedItem as ComboBoxItem)?.Tag as string,
            SubsLang = subsLang.Length > 0 ? subsLang : null,
            SubsOnly = subsOnly.IsChecked == true,
            AudioLang = audioLang.Length > 0 ? audioLang : null,
            EmbedSubs = embedSubs.IsChecked == true && subsLang.Length > 0 && subsOnly.IsChecked != true,
            Chapters = chaptersBox.Text.Trim() is { Length: > 0 } chapters ? chapters : null,
            SectionStart = startBox.Text.Trim() is { Length: > 0 } start ? start : null,
            SectionEnd = endBox.Text.Trim() is { Length: > 0 } end ? end : null,
            Live = liveBox.IsChecked == true && subsOnly.IsChecked != true
        };

        try
        {
            _manager.Add(url, new AddOptions
            {
                Engine = "ytdlp",
                Note = L10n.T("视频选项下载"),
                YtDlpOptions = options.ToJson()
            });
            CommandHint.Text = options.SubsOnly
                ? L10n.T("视频选项任务已添加（仅字幕）")
                : options.Live
                    ? L10n.T("视频选项任务已添加（直播录制模式）")
                    : L10n.T("视频选项任务已添加（{0}{1}{2}{3}）", options.Quality ?? L10n.T("最佳"),
                        options.SubsLang is not null ? L10n.T(" · 带字幕") : "",
                        options.AudioLang is not null ? L10n.T(" · 音轨 {0}", options.AudioLang) : "",
                        options.Chapters is not null ? L10n.T(" · 章节") : "");
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("添加失败：") + ex.Message;
        }
    }
    private async void Playlist_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        var urlBox = new TextBox { PlaceholderText = L10n.T("播放列表 / 频道地址"), Width = 420 };
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var parseButton = new Button { Content = L10n.T("解析列表") };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 300, Visibility = Visibility.Collapsed };

        IReadOnlyList<PlaylistEntry>? entries = null;
        parseButton.Click += async (_, _) =>
        {
            parseButton.IsEnabled = false;
            status.Text = L10n.T("正在枚举播放列表（不下载媒体）…");
            list.Items.Clear();
            list.Visibility = Visibility.Collapsed;
            try
            {
                // m3u/m3u8/pls/xspf 文本播放列表直接解析（本地文件或 http 文本），
                // 其余地址走 yt-dlp --flat-playlist 在线枚举。
                var input = urlBox.Text.Trim();
                entries = PlaylistSupport.LooksLikeTextPlaylist(input)
                    ? await PlaylistSupport.ListTextPlaylistAsync(input)
                    : await PlaylistSupport.ListOnlineAsync(input);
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

                status.Text = L10n.T("共 {0} 项{1}。", entries.Count, entries.Count >= PlaylistSupport.MaxEntries ? L10n.T("（已截断到 {0}）", PlaylistSupport.MaxEntries) : "");
            }
            catch (Exception ex)
            {
                status.Text = L10n.T("解析失败：") + ex.Message;
            }
            finally
            {
                parseButton.IsEnabled = true;
            }
        };

        var fromBox = new NumberBox { Header = L10n.T("起始序号"), Value = 1, Minimum = 1, Width = 110 };
        var toBox = new NumberBox { Header = L10n.T("结束序号（0=末尾）"), Value = 0, Minimum = 0, Width = 150 };
        var applyRange = new Button { Content = L10n.T("按范围选择") };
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

            status.Text = L10n.T("已按范围选择 {0} 项。", list.SelectedItems.Count);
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
            Title = L10n.T("播放列表选集"),
            Content = panel,
            PrimaryButtonText = L10n.T("添加选中"),
            CloseButtonText = L10n.T("取消"),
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
            CommandHint.Text = L10n.T("播放列表：没有选择条目");
            return;
        }

        AddLinks(selected!, L10n.T("播放列表已添加"));
    }
    /// <summary>G7：图库抓取——gallery-dl -g 枚举直链 → 勾选 → 入队。</summary>
    private async void Gallery_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        var urlBox = new TextBox { PlaceholderText = L10n.T("图库 / 相册地址"), Width = 420 };
        var rangeBox = new TextBox { PlaceholderText = L10n.T("范围（gallery-dl --range 语法，如 1-30；可空）"), Width = 300 };
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var listButton = new Button { Content = L10n.T("列图片") };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 300, Visibility = Visibility.Collapsed };

        listButton.Click += async (_, _) =>
        {
            listButton.IsEnabled = false;
            status.Text = L10n.T("正在枚举图库…");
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

                status.Text = L10n.T("共 {0} 个直链。", urls.Count);
            }
            catch (Exception ex)
            {
                status.Text = L10n.T("枚举失败：") + ex.Message;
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
            Title = L10n.T("图库抓取"),
            Content = panel,
            PrimaryButtonText = L10n.T("添加选中"),
            CloseButtonText = L10n.T("取消"),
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
            CommandHint.Text = L10n.T("图库抓取：没有选择图片");
            return;
        }

        AddLinks(selected, L10n.T("图库已添加"));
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
            Header = L10n.T("ZIP 地址（HTTP/HTTPS）"),
            PlaceholderText = "https://example.com/archive.zip",
            Width = 480
        };
        var listButton = new Button { Content = L10n.T("列条目"), Margin = new Thickness(0, 4, 0, 0) };
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 320, Visibility = Visibility.Collapsed };

        var destBox = new TextBox
        {
            Header = L10n.T("解压到（留空 = 下载目录\\ZIP 名）"),
            Text = "",
            PlaceholderText = _manager.Config.DownloadDirectory,
            Width = 480
        };
        var browse = new Button { Content = L10n.T("浏览…"), VerticalAlignment = VerticalAlignment.Bottom };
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
            Title = L10n.T("远程 ZIP"),
            Content = panel,
            PrimaryButtonText = L10n.T("下载所选"),
            PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"],
            IsPrimaryButtonEnabled = false,
            CloseButtonText = L10n.T("关闭"),
            XamlRoot = RootLayout.XamlRoot
        };

        var loadCts = new CancellationTokenSource();
        dialog.Closed += (_, _) => loadCts.Cancel();

        listButton.Click += async (_, _) =>
        {
            var url = urlBox.Text.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                status.Text = L10n.T("请输入合法的 http/https 地址。");
                return;
            }

            listButton.IsEnabled = false;
            status.Text = L10n.T("正在用 Range 读取中央目录（不下载整包）…");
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
                status.Text = L10n.T("共 {0} 个条目（归档 {1}）；", archive.Entries.Count, TaskNaming.FormatBytes(archive.Size))
                              + L10n.T("勾选要下载的条目后点「下载所选」。不支持的压缩方法条目已标出。");
                dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;
            }
            catch (Exception ex)
            {
                status.Text = L10n.T("读取失败：") + ex.Message;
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
                status.Text = L10n.T("请勾选至少一个支持的条目。");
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

                    status.Text = L10n.T("正在提取 {0}/{1}：{2}", ++done, entries.Count, wanted);
                    await reader.ExtractAsync(entry, dest, extractCts.Token);
                }

                status.Text = L10n.T("完成：{0} 个条目已写入 {1}", entries.Count, dest);
                await Task.Delay(400, CancellationToken.None);
                dialog.Hide();
            }
            catch (OperationCanceledException)
            {
                // 对话框已关闭。
            }
            catch (Exception ex)
            {
                status.Text = L10n.T("提取失败：") + ex.Message;
                dialog.IsPrimaryButtonEnabled = true;
            }
        };

        await dialog.ShowAsync();
    }

    /// <summary>
    /// G7：B 站深度包——分 P / 合集批量入队、弹幕（ASS/XML）落盘、
    /// 片段截取（复用 yt-dlp --download-sections + ffmpeg --ffmpeg-location）。
    /// </summary>
    private async void BiliPack_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = L10n.T("引擎尚未就绪");
            return;
        }

        var urlBox = new TextBox { Header = L10n.T("B 站视频 / 合集地址"), PlaceholderText = "https://www.bilibili.com/video/BV…", Width = 460 };
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var parseButton = new Button { Content = L10n.T("解析分 P") };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, Height = 260, Visibility = Visibility.Collapsed };
        var startBox = new TextBox { PlaceholderText = L10n.T("片段起点（如 00:01:30，可空）"), Width = 200 };
        var endBox = new TextBox { PlaceholderText = L10n.T("片段终点（可空）"), Width = 200 };
        var danmakuBox = new ComboBox { Header = L10n.T("弹幕"), Width = 160, SelectedIndex = 0 };
        danmakuBox.Items.Add(new ComboBoxItem { Content = L10n.T("不下载"), Tag = "" });
        danmakuBox.Items.Add(new ComboBoxItem { Content = "ASS", Tag = "ass" });
        danmakuBox.Items.Add(new ComboBoxItem { Content = "XML", Tag = "xml" });

        var panel = new StackPanel { Spacing = 8, Width = 520 };
        panel.Children.Add(urlBox);
        panel.Children.Add(parseButton);
        panel.Children.Add(status);
        panel.Children.Add(list);
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { startBox, endBox, danmakuBox }
        });

        var dialog = new ContentDialog
        {
            Title = L10n.T("B 站分 P / 弹幕 / 片段"),
            Content = panel,
            PrimaryButtonText = L10n.T("添加选中"),
            CloseButtonText = L10n.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = RootLayout.XamlRoot
        };

        IReadOnlyList<BiliPage>? pages = null;
        string bvid = "";
        parseButton.Click += async (_, _) =>
        {
            bvid = BilibiliDeepPack.TryParseBvid(urlBox.Text.Trim()) ?? "";
            if (bvid.Length == 0)
            {
                status.Text = L10n.T("未在地址中找到 BV 号（如 BV1xx411c7mD）");
                return;
            }

            parseButton.IsEnabled = false;
            status.Text = L10n.T("正在解析分 P…");
            list.Items.Clear();
            list.Visibility = Visibility.Collapsed;
            try
            {
                var (title, found) = await BilibiliDeepPack.Shared.FetchViewAsync(bvid);
                pages = found;
                foreach (var page in found)
                {
                    var label = $"P{page.Page:00} · {page.Part}"
                        + (page.Duration > 0 ? $"  ({TimeSpan.FromSeconds(page.Duration):hh\\:mm\\:ss})" : "");
                    list.Items.Add(new ComboBoxItem { Content = label, Tag = page });
                }

                list.Visibility = Visibility.Visible;
                if (found.Count <= 100)
                {
                    list.SelectAll();
                }

                status.Text = L10n.T("《{0}》共 {1} 个分 P，勾选后添加。", title, found.Count);
                dialog.IsPrimaryButtonEnabled = found.Count > 0;
            }
            catch (Exception ex)
            {
                status.Text = L10n.T("解析失败：{0}", ex.Message);
            }
            finally
            {
                parseButton.IsEnabled = true;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || pages is null)
        {
            return;
        }

        var selected = list.SelectedItems.OfType<ComboBoxItem>()
            .Select(item => item.Tag as BiliPage).OfType<BiliPage>().ToList();
        if (selected.Count == 0)
        {
            CommandHint.Text = L10n.T("B 站分 P：没有选择条目");
            return;
        }

        var start = startBox.Text.Trim() is { Length: > 0 } s ? s : null;
        var end = endBox.Text.Trim() is { Length: > 0 } t ? t : null;
        var danmakuFormat = (danmakuBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var yt = start is not null || end is not null
            ? new YtDlpTaskOptions { SectionStart = start, SectionEnd = end }.ToJson()
            : null;
        var added = 0;
        var danmakuCount = 0;
        foreach (var page in selected)
        {
            try
            {
                _manager.Add(page.Url(bvid), new AddOptions
                {
                    Name = TaskNaming.SanitizeFileName($"{bvid} P{page.Page:00} {page.Part}"),
                    Engine = "ytdlp",
                    Category = L10n.T("视频"),
                    YtDlpOptions = yt,
                    Note = L10n.T("B 站分 P")
                });
                added++;
                if (danmakuFormat.Length > 0)
                {
                    var dest = Path.Combine(_manager.Config.DownloadDirectory,
                        TaskNaming.SanitizeFileName($"{bvid} P{page.Page:00} {page.Part}") + ".mp4");
                    await BilibiliDeepPack.Shared.FetchDanmakuAsync(page.Cid, dest, danmakuFormat);
                    danmakuCount++;
                }
            }
            catch (Exception ex)
            {
                CommandHint.Text = L10n.T("B 站分 P 添加失败：{0}", ex.Message);
            }
        }

        CommandHint.Text = L10n.T("B 站已添加 {0} 个分 P{1}", added,
            danmakuCount > 0 ? L10n.T("，弹幕 {0} 个", danmakuCount) : "");
    }
}
