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
    private static MenuFlyoutItem ActionItem(string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = new FontIcon { Glyph = glyph, FontSize = 14 }
        };
        item.Click += (_, _) => action();
        return item;
    }
    private void CopySelectedLink()
    {
        var row = _selected;
        if (row is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var package = new DataPackage();
        package.SetText(row.Snapshot.Source);
        Clipboard.SetContent(package);
        CommandHint.Text = L10n.T("已复制：{0}", row.Snapshot.Source);
    }

    // ------------------------------------------------------------------
    // A16：移动/重命名（MDM Ctrl+M 口径）；A17：删除丢失任务。
    // ------------------------------------------------------------------

    private void MoveMenu_Click(object sender, RoutedEventArgs e) => MoveSelected();
    private void RenameMenu_Click(object sender, RoutedEventArgs e) => RenameSelected();
    private void RemoveMissingMenu_Click(object sender, RoutedEventArgs e) => RemoveMissing();
    private void RefreshAddressMenu_Click(object sender, RoutedEventArgs e) => RefreshSelectedAddress();
    private void SaveTorrentMenu_Click(object sender, RoutedEventArgs e) => SaveSelectedTorrent();
    private void BrowseZipMenu_Click(object sender, RoutedEventArgs e) => BrowseSelectedZip();

    /// <summary>H18：导出任务的 .torrent 文件（本地 .torrent 来源，或 aria2 bt-save-metadata 的产物）。</summary>
    private async void SaveSelectedTorrent()
    {
        if (_manager is null)
        {
            return;
        }

        var row = _selected;
        if (row is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var candidates = new List<string>();
        var stored = row.Snapshot.TorrentFile;
        if (!string.IsNullOrWhiteSpace(stored) && File.Exists(stored))
        {
            candidates.Add(stored);
        }

        var directory = Path.GetDirectoryName(row.Snapshot.Destination);
        if (directory is not null && Directory.Exists(directory))
        {
            // H18：磁力任务开启 bt-save-metadata 后，aria2 把元数据写在下载目录。
            var guess = Path.Combine(directory,
                Path.GetFileNameWithoutExtension(row.Snapshot.Destination) + ".torrent");
            if (File.Exists(guess))
            {
                candidates.Add(guess);
            }
        }

        if (candidates.Count == 0)
        {
            CommandHint.Text = L10n.T("该任务没有可导出的 .torrent（.torrent 来源或磁力任务需在元数据解析后）");
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = Path.GetFileNameWithoutExtension(row.Snapshot.Destination)
        };
        picker.FileTypeChoices.Add("Torrent", new List<string> { ".torrent" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker,
            WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            File.Copy(candidates[0], file.Path, overwrite: true);
            CommandHint.Text = L10n.T("已保存 .torrent：{0}", file.Path);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("保存失败：{0}", ex.Message);
        }
    }

    /// <summary>
    /// G5 一期：边下边看——对 zip 任务远程拉中央目录列出条目，
    /// 已落盘的条目可直接导出（STORED 原样、DEFLATED 解流）。
    /// </summary>
    private async void BrowseSelectedZip()
    {
        if (_manager is null)
        {
            return;
        }

        var row = _selected;
        if (row is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var task = row.Snapshot;
        if (task.Protocol is not ("http" or "https") || task.Total <= 0)
        {
            CommandHint.Text = L10n.T("浏览压缩包需要已知大小的 http(s) 任务");
            return;
        }

        IReadOnlyList<ZipEntryInfo> entries;
        try
        {
            entries = await ZipBrowseSupport.BrowseAsync(
                task.Source, task.Total, task.Headers, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("无法读取压缩包目录：{0}", ex.Message);
            return;
        }

        var partPath = task.Destination + NativeHttpEngine.PartSuffix;
        var partSize = File.Exists(partPath) ? new FileInfo(partPath).Length
            : File.Exists(task.Destination) ? new FileInfo(task.Destination).Length : 0;
        var ready = entries.Count(entry => entry.Downloaded(partSize));

        var list = new ListView { MaxHeight = 420, SelectionMode = ListViewSelectionMode.None };
        var rows = new List<(ZipEntryInfo Entry, CheckBox Box, TextBlock Status)>();
        foreach (var entry in entries)
        {
            var box = new CheckBox { IsEnabled = entry.Downloaded(partSize) };
            var status = new TextBlock
            {
                Text = entry.Downloaded(partSize)
                    ? L10n.T("可提取")
                    : L10n.T("未下载"),
                Opacity = entry.Downloaded(partSize) ? 1.0 : 0.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            var name = new TextBlock
            {
                Text = entry.Name,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var size = new TextBlock
            {
                Text = entry.UncompressedSize > 0 ? FormatBytes(entry.UncompressedSize) : "?",
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0)
            };
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            panel.Children.Add(box);
            panel.Children.Add(name);
            panel.Children.Add(size);
            panel.Children.Add(status);
            list.Items.Add(panel);
            rows.Add((entry, box, status));
        }

        var summary = new TextBlock
        {
            Text = L10n.T("共 {0} 项，已可提取 {1} 项（数据已落盘）", entries.Count, ready),
            Opacity = 0.8,
            Margin = new Thickness(0, 4, 0, 8)
        };
        var content = new StackPanel { Spacing = 0 };
        content.Children.Add(summary);
        content.Children.Add(list);

        var dialog = new ContentDialog
        {
            Title = L10n.T("浏览压缩包（边下边看）"),
            Content = content,
            PrimaryButtonText = L10n.T("导出所选…"),
            CloseButtonText = L10n.T("关闭"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var chosen = rows.Where(item => item.Box.IsChecked == true).Select(item => item.Entry).ToList();
        if (chosen.Count == 0)
        {
            CommandHint.Text = L10n.T("未选择要导出的条目");
            return;
        }

        var folder = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        WinRT.Interop.InitializeWithWindow.Initialize(folder,
            WinRT.Interop.WindowNative.GetWindowHandle(this));
        var target = await folder.PickSingleFolderAsync();
        if (target is null)
        {
            return;
        }

        var ok = 0;
        var failedMessages = new List<string>();
        foreach (var entry in chosen)
        {
            var safeName = entry.Name.Replace("..", "_").Replace(':', '_');
            var outFile = Path.Combine(target.Path, safeName.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                await ZipBrowseSupport.ExtractAsync(partPath, entry, outFile, CancellationToken.None)
                    .ConfigureAwait(true);
                ok++;
            }
            catch (Exception ex)
            {
                failedMessages.Add($"{entry.Name}: {ex.Message}");
            }
        }

        CommandHint.Text = failedMessages.Count == 0
            ? L10n.T("已导出 {0} 个条目到 {1}", ok, target.Path)
            : L10n.T("导出 {0} 个，失败 {1} 个：{2}", ok, failedMessages.Count, failedMessages[0]);
    }

    private static string FormatBytes(long bytes)
    {
        return bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
            >= 1L << 10 => $"{bytes / (double)(1L << 10):F1} KB",
            _ => $"{bytes} B"
        };
    }

    /// <summary>E21：签名链接过期后按 Origin 重新解析下载地址，成功即自动恢复任务。</summary>
    private async void RefreshSelectedAddress()
    {
        if (_manager is null)
        {
            return;
        }

        var rows = SelectedRows().Where(row => row.Snapshot.Protocol is "http" or "https").ToList();
        if (rows.Count == 0)
        {
            CommandHint.Text = L10n.T("请选择 http(s) 任务再刷新地址");
            return;
        }

        var errors = new List<string>();
        var refreshed = 0;
        foreach (var row in rows)
        {
            var error = await _manager.RefreshDownloadAddressAsync(row.Id);
            if (error is null)
            {
                refreshed++;
            }
            else
            {
                errors.Add($"{row.FileName}: {error}");
            }
        }

        CommandHint.Text = errors.Count == 0
            ? L10n.T("已刷新 {0} 个任务的下载地址", refreshed)
            : L10n.T("已刷新 {0} 个，{1} 个失败", refreshed, errors.Count) + " · " + errors[0];
        UpdateDetail();
    }

    /// <summary>A16：把选中任务移到新目录；逐个迁移，单个失败不阻断其余。</summary>
    private async void MoveSelected()
    {
        if (_manager is null)
        {
            return;
        }

        var rows = SelectedRows();
        if (rows.Count == 0)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker,
            WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return;
        }

        var errors = new List<string>();
        var moved = 0;
        await System.Threading.Tasks.Task.Run(() =>
        {
            foreach (var row in rows)
            {
                var error = _manager.MoveTask(row.Id, folder.Path);
                if (error is null)
                {
                    moved++;
                }
                else
                {
                    errors.Add($"{row.FileName}: {error}");
                }
            }
        });

        CommandHint.Text = errors.Count == 0
            ? L10n.T("已移动 {0} 个任务到 {1}", moved, folder.Path)
            : L10n.T("已移动 {0} 个，{1} 个失败", moved, errors.Count) + " · " + errors[0];
        UpdateDetail();
        UpdateCommandState();
    }

    /// <summary>A16：重命名单个任务的目标文件（同名已存在时由 Core 拒绝）。</summary>
    private async void RenameSelected()
    {
        if (_manager is null)
        {
            return;
        }

        var row = _selected;
        if (row is null)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var box = new TextBox { Text = row.FileName };
        var dialog = new ContentDialog
        {
            Title = L10n.T("重命名"),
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

        var newName = box.Text.Trim();
        if (newName.Length == 0 || string.Equals(newName, row.FileName, StringComparison.Ordinal))
        {
            return;
        }

        var error = await System.Threading.Tasks.Task.Run(() => _manager.RenameTask(row.Id, newName));
        if (error is not null)
        {
            CommandHint.Text = error;
            return;
        }

        CommandHint.Text = L10n.T("已重命名为：{0}", newName);
        UpdateDetail();
    }

    /// <summary>A17：删除所有「已完成但文件已不在盘上」的任务。</summary>
    private void RemoveMissing()
    {
        if (_manager is null)
        {
            return;
        }

        var ids = _allRows.Where(row => row.IsMissing).Select(row => row.Id).ToList();
        if (ids.Count == 0)
        {
            CommandHint.Text = L10n.T("没有文件丢失的任务");
            return;
        }

        foreach (var id in ids)
        {
            _manager.Remove(id);
        }

        CommandHint.Text = L10n.T("已删除 {0} 个文件丢失的任务", ids.Count);
    }
    private void Resume_Click(object sender, RoutedEventArgs e) => ResumeSelected();
    private void Stop_Click(object sender, RoutedEventArgs e) => StopSelected();
    private void Remove_Click(object sender, RoutedEventArgs e) => RemoveSelected();
    private void BatchResume_Click(object sender, RoutedEventArgs e) => ResumeSelected();
    private void BatchStop_Click(object sender, RoutedEventArgs e) => StopSelected();
    private void BatchRemove_Click(object sender, RoutedEventArgs e) => RemoveSelected();
    private void BatchSelectAll_Click(object sender, RoutedEventArgs e) => TaskList.SelectAll();
    private void BatchClear_Click(object sender, RoutedEventArgs e) => ClearSelection();
    /// <summary>工具栏与批量条共用：只作用于选中集合里「确实需要继续」的任务。</summary>
    private void ResumeSelected()
    {
        if (_manager is null)
        {
            return;
        }

        var rows = SelectedRows()
            .Where(row => row.Status is DownloadState.Stopped or DownloadState.Error).ToList();
        if (rows.Count == 0)
        {
            CommandHint.Text = L10n.T("没有可继续的任务");
            return;
        }

        foreach (var row in rows)
        {
            _manager.Resume(row.Id);
        }

        CommandHint.Text = rows.Count == 1
            ? L10n.T("继续：{0}", rows[0].FileName) : L10n.T("已继续 {0} 个任务", rows.Count);
    }
    private void StopSelected()
    {
        if (_manager is null)
        {
            return;
        }

        var rows = SelectedRows()
            .Where(row => row.Status is DownloadState.Downloading or DownloadState.Queued).ToList();
        if (rows.Count == 0)
        {
            CommandHint.Text = L10n.T("没有正在下载或排队的任务");
            return;
        }

        foreach (var row in rows)
        {
            _manager.Pause(row.Id);
        }

        CommandHint.Text = rows.Count == 1
            ? L10n.T("已停止：{0}", rows[0].FileName) : L10n.T("已停止 {0} 个任务", rows.Count);
    }
    private void StopAll_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.PauseAll();
        CommandHint.Text = L10n.T("已停止全部任务");
    }
    private void RemoveSelected()
    {
        if (IsTextInputFocused() || _manager is null)
        {
            return;
        }

        var rows = SelectedRows();
        if (rows.Count == 0)
        {
            CommandHint.Text = L10n.T("请先选择一个任务");
            return;
        }

        var ids = rows.Select(row => row.Id).ToList();
        var firstName = rows[0].FileName;
        foreach (var id in ids)
        {
            _manager.Remove(id);
        }

        _selected = null;
        TaskList.SelectedItem = null;
        CommandHint.Text = ids.Count == 1
            ? L10n.T("已从列表移除：{0}（已下载文件保留）", firstName)
            : L10n.T("已从列表移除 {0} 个任务（已下载文件保留）", ids.Count);
    }
    private void RemoveCompleted_Click(object sender, RoutedEventArgs e)
    {
        if (IsTextInputFocused())
        {
            return;
        }

        if (_manager is null)
        {
            return;
        }

        var count = _manager.RemoveCompleted();
        CommandHint.Text = L10n.T("已清理 {0} 个已完成任务", count);
    }
    private void StartQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.StartQueue();
        CommandHint.Text = L10n.T("队列已启动");
        UpdateCommandState();
    }
    private void StopQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.StopQueue();
        CommandHint.Text = L10n.T("队列已停止");
        UpdateCommandState();
    }
    /// <summary>工具栏上的队列切换按钮：按当前状态启动或停止队列。</summary>
    private void QueueToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        if (_manager.Config.QueueRunning)
        {
            _manager.StopQueue();
            CommandHint.Text = L10n.T("队列已停止");
        }
        else
        {
            _manager.StartQueue();
            CommandHint.Text = L10n.T("队列已启动");
        }

        UpdateCommandState();
    }
    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            return;
        }

        var path = SiphonPaths.NormalizePath(_selected.Snapshot.Destination, "");
        if (!File.Exists(path))
        {
            CommandHint.Text = L10n.T("文件尚未下载完成或已被移动");
            return;
        }

        if (!ShellLauncher.OpenPath(path, out var error))
        {
            CommandHint.Text = L10n.T("无法打开文件：{0}", error);
        }
    }
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => OpenSelectedFolder();
    private void OpenSelectedFolder()
    {
        if (_selected is null)
        {
            return;
        }

        if (!ShellLauncher.RevealInExplorer(_selected.Snapshot.Destination, out var error) &&
            !string.IsNullOrEmpty(error))
        {
            CommandHint.Text = L10n.T("无法打开文件夹：{0}", error);
        }
        else if (!string.IsNullOrEmpty(error))
        {
            CommandHint.Text = error;
        }
    }
    /// <summary>双击任务行：已完成的文件直接打开，未完成/目录打开每任务进度窗口。</summary>
    private void TaskList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // 双击列头、滚动条等空白处不算。
        var node = e.OriginalSource as DependencyObject;
        while (node is not null && node is not ListViewItem)
        {
            node = VisualTreeHelper.GetParent(node);
        }

        if (node is not ListViewItem || _selected is null)
        {
            return;
        }

        var task = _selected.Snapshot;
        if (task.State == DownloadState.Complete && !string.IsNullOrWhiteSpace(task.Destination))
        {
            var path = SiphonPaths.NormalizePath(task.Destination, "");
            if (File.Exists(path) || Directory.Exists(path))
            {
                if (!ShellLauncher.OpenPath(path, out var error) && !string.IsNullOrEmpty(error))
                {
                    CommandHint.Text = L10n.T("无法打开文件：{0}", error);
                }

                e.Handled = true;
                return;
            }
        }

        ProgressWindow_Click(this, new RoutedEventArgs());
        e.Handled = true;
    }
    private async void DeleteToRecycle_Click(object sender, RoutedEventArgs e)
    {
        if (IsTextInputFocused() || _manager is null || _selected is null)
        {
            if (_selected is null)
            {
                CommandHint.Text = L10n.T("请先选择一个任务");
            }

            return;
        }

        var task = _selected.Snapshot;
        var partPath = task.Destination + NativeHttpEngine.PartSuffix;
        var fileExists = File.Exists(task.Destination) || Directory.Exists(task.Destination);
        var partExists = File.Exists(partPath);

        var dialog = new ContentDialog
        {
            Title = L10n.T("删除任务并送入回收站"),
            Content = L10n.T("将任务“{0}”从列表移除，并把已下载内容送入回收站。", task.Name) + "\n\n"
                      + task.Destination
                      + (partExists ? $"\n{partPath}" : ""),
            PrimaryButtonText = L10n.T("送入回收站"),
            CloseButtonText = L10n.T("取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var failed = 0;
        if (fileExists && !ShellFileOperations.MoveToRecycleBin(task.Destination))
        {
            failed++;
        }

        if (partExists && !ShellFileOperations.MoveToRecycleBin(partPath))
        {
            failed++;
        }

        _manager.Remove(task.Id);
        _selected = null;
        CommandHint.Text = failed == 0
            ? L10n.T("已送入回收站并从列表移除：{0}", task.Name)
            : L10n.T("{0}：{1} 个路径未能送入回收站", task.Name, failed);
    }
    private void MenuResumeAll_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.ResumeAll();
        CommandHint.Text = L10n.T("已继续全部任务");
    }
    private void Priority_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _selected is null
            || sender is not MenuFlyoutItem { Tag: string tag } item
            || !int.TryParse(tag, out var priority))
        {
            return;
        }

        _manager.SetPriority(_selected.Id, priority);
        CommandHint.Text = L10n.T("优先级：{0} · {1}", item.Text, _selected.FileName);
    }
    /// <summary>小窗「文件夹」：成品还不存在时退回下载目录。</summary>
    private void RevealTask(Guid id)
    {
        var task = _manager?.GetSnapshot().FirstOrDefault(item => item.Id == id);
        if (task is null)
        {
            return;
        }

        if (!ShellLauncher.RevealInExplorer(task.Destination, out var error) &&
            !string.IsNullOrEmpty(error))
        {
            CommandHint.Text = L10n.T("无法打开文件夹：{0}", error);
        }
    }
    private void CopyTaskLink(Guid id)
    {
        var task = _manager?.GetSnapshot().FirstOrDefault(item => item.Id == id);
        if (task is null || string.IsNullOrWhiteSpace(task.Source))
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(task.Source);
        Clipboard.SetContent(package);
        CommandHint.Text = L10n.T("已复制：{0}", task.Source);
    }
}
