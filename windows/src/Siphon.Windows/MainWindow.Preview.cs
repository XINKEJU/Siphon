using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Siphon.Core;

namespace Siphon.Windows;

/// <summary>
/// A5：预览窗格（Alt+P 切换）。图片显示原位缩略图，其他类型显示图标 +
/// 大小 / 进度 / 分类 / 来源，随选中任务实时刷新。
/// </summary>
public sealed partial class MainWindow
{
    private bool _previewPaneOpen;
    private const double PreviewPaneExpandedWidth = 260;

    private void TogglePreviewPane_Click(object sender, RoutedEventArgs e) => TogglePreviewPane();
    private void TogglePreviewPaneAccelerator_Invoked(KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        TogglePreviewPane();
    }

    private void TogglePreviewPane()
    {
        _previewPaneOpen = !_previewPaneOpen;
        PreviewColumn.Width = new GridLength(_previewPaneOpen ? PreviewPaneExpandedWidth : 0);
        PreviewPane.Visibility = _previewPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        TogglePreviewPaneItem.IsChecked = _previewPaneOpen;
        if (_previewPaneOpen)
        {
            UpdatePreviewPane();
        }
    }

    private void UpdatePreviewPane()
    {
        if (!_previewPaneOpen)
        {
            return;
        }

        var row = _selected;
        if (row is null)
        {
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewGlyph.Visibility = Visibility.Collapsed;
            PreviewFileName.Text = L10n.T("未选择任务");
            PreviewMeta.Text = "";
            PreviewSource.Text = "";
            return;
        }

        var task = row.Snapshot;
        PreviewFileName.Text = row.FileName;
        PreviewMeta.Text = $"{row.StatusText} · {row.SizeText} · {row.Queue} · {row.CategoryKey}"
                           + $"{(task.Destination.Length > 0 ? L10n.T("\n保存位置：") + task.Destination : "")}";
        PreviewSource.Text = task.Source;

        var thumb = row.Thumbnail;
        if (thumb is not null)
        {
            PreviewImage.Source = thumb;
            PreviewImage.Visibility = Visibility.Visible;
            PreviewGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewGlyph.Visibility = Visibility.Visible;
        }
    }
}
