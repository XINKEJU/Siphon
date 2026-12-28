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
