using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Siphon.Core;
using Siphon.Windows.Interop;
using Siphon.Windows.Models;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace Siphon.Windows;

/// <summary>
/// 主窗口：真实任务表 + 分类导航 + 工具栏动作 + 详情检查器 + 状态栏。
/// 数据来自 <see cref="DownloadManager"/>（与 REST 网关、CLI 共用同一份状态）。
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly ObservableCollection<TaskRow> _visibleTasks = new();
    private readonly List<TaskRow> _allRows = new();
    private readonly Dictionary<Guid, TaskRow> _rowMap = new();

    private DownloadManager? _manager;
    private LoopbackApiServer? _server;
    private TrayIcon? _tray;
    private TaskRow? _selected;
    private string _category = "all";
    private string _query = "";
    private bool _initialized;
    private bool _closed;
    private bool _hiddenToTray;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();

        TrySetBackdrop();
        ConfigureWindow();

        AppWindow.Closing += AppWindow_Closing;
        CreateTrayIcon();

        TaskList.ItemsSource = _visibleTasks;

        RootLayout.Loaded += RootLayout_Loaded;
        Closed += MainWindow_Closed;

        NavView.SelectedItem = NavAll;
        UpdateDetail();
        UpdateStatusBar();
    }

    private void TrySetBackdrop()
    {
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            try
            {
                SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            catch
            {
                // 不支持系统背景材质时保留普通窗口背景。
            }
        }
    }

    private void ConfigureWindow()
    {
        Title = "Siphon";

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        var titleBar = AppWindow.TitleBar;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        // MoveAndResize 使用物理像素：按工作区的比例取尺寸，避免把 DIP 当成像素。
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var width = (int)(display.WorkArea.Width * 0.92);
        var height = (int)(display.WorkArea.Height * 0.90);
        var x = display.WorkArea.X + (display.WorkArea.Width - width) / 2;
        var y = display.WorkArea.Y + (display.WorkArea.Height - height) / 2;
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    private void RootLayout_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        try
        {
            _manager = new DownloadManager();
            _manager.Changed += Manager_Changed;
            _manager.Initialize();
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"引擎初始化失败：{ex.Message}";
            return;
        }

        try
        {
            _server = new LoopbackApiServer(_manager);
            _server.Start();
            CommandHint.Text = $"本地接口就绪 · 127.0.0.1:{_server.Port} · 令牌已写入 %LOCALAPPDATA%\\Siphon\\local-api-token";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"本地接口启动失败（端口 17801 可能被占用）：{ex.Message}";
        }

        RefreshFromStore();
    }

    private void Manager_Changed(object? sender, EventArgs e)
    {
        if (_closed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(RefreshFromStore);
    }

    private void RefreshFromStore()
    {
        if (_manager is null)
        {
            return;
        }

        var snapshots = _manager.GetSnapshot();
        var seen = new HashSet<Guid>(snapshots.Count);

        foreach (var snapshot in snapshots)
        {
            seen.Add(snapshot.Id);
            if (_rowMap.TryGetValue(snapshot.Id, out var existing))
            {
                existing.Apply(snapshot);
            }
            else
            {
                var row = new TaskRow(snapshot);
                _rowMap[snapshot.Id] = row;
                _allRows.Add(row);
            }
        }

        foreach (var staleId in _rowMap.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            var row = _rowMap[staleId];
            _rowMap.Remove(staleId);
            _allRows.Remove(row);
            if (_selected?.Id == staleId)
            {
                _selected = null;
            }
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var desired = _allRows.Where(MatchesFilter).OrderBy(row => row.Snapshot.CreatedAt).ToList();

        if (!SameSequence(desired))
        {
            _visibleTasks.Clear();
            foreach (var row in desired)
            {
                _visibleTasks.Add(row);
            }
        }

        if (_selected is null || !_visibleTasks.Contains(_selected))
        {
            _selected = _visibleTasks.FirstOrDefault();
        }

        if (!ReferenceEquals(TaskList.SelectedItem, _selected))
        {
            TaskList.SelectedItem = _selected;
        }

        UpdateDetail();
        UpdateNavCounts();
        UpdateStatusBar();
    }

    private bool SameSequence(IReadOnlyList<TaskRow> desired)
    {
        if (desired.Count != _visibleTasks.Count)
        {
            return false;
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (!ReferenceEquals(desired[i], _visibleTasks[i]))
            {
                return false;
            }
        }

        return true;
    }

    private bool MatchesFilter(TaskRow row)
    {
        var task = row.Snapshot;
        var categoryMatches = _category switch
        {
            "all" => true,
            "unfinished" => task.State is DownloadState.Queued or DownloadState.Downloading
                            or DownloadState.Stopped or DownloadState.Error,
            "finished" => task.State == DownloadState.Complete,
            "queues" => !string.IsNullOrWhiteSpace(task.Queue),
            _ => string.Equals(TaskNaming.CategoryKey(task.Name, task.Category), _category,
                StringComparison.OrdinalIgnoreCase)
        };

        if (!categoryMatches)
        {
            return false;
        }

        if (string.IsNullOrEmpty(_query))
        {
            return true;
        }

        return task.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
               || task.Source.Contains(_query, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateNavCounts()
    {
        int Count(Func<DownloadTask, bool> predicate) => _allRows.Count(row => predicate(row.Snapshot));
        int CountCategory(string key) => _allRows.Count(row =>
            string.Equals(TaskNaming.CategoryKey(row.Snapshot.Name, row.Snapshot.Category), key,
                StringComparison.OrdinalIgnoreCase));

        var unfinished = Count(t => t.State is DownloadState.Queued or DownloadState.Downloading
            or DownloadState.Stopped or DownloadState.Error);
        var finished = Count(t => t.State == DownloadState.Complete);
        var queues = _allRows.Select(row => row.Snapshot.Queue).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        NavAll.Content = $"全部下载  ·  {_allRows.Count}";
        NavUnfinished.Content = $"未完成  ·  {unfinished}";
        NavFinished.Content = $"已完成  ·  {finished}";
        NavQueues.Content = $"队列  ·  {queues}";

        NavGeneral.Content = $"常规  ·  {CountCategory("general")}";
        NavCompressed.Content = $"压缩包  ·  {CountCategory("compressed")}";
        NavDocuments.Content = $"文档  ·  {CountCategory("documents")}";
        NavMusic.Content = $"音乐  ·  {CountCategory("music")}";
        NavPrograms.Content = $"软件  ·  {CountCategory("programs")}";
        NavVideo.Content = $"视频  ·  {CountCategory("video")}";
        NavTorrents.Content = $"种子  ·  {CountCategory("torrents")}";
    }

    private void UpdateDetail()
    {
        if (_selected is null)
        {
            DetailEmpty.Visibility = Visibility.Visible;
            DetailContent.Visibility = Visibility.Collapsed;
            return;
        }

        var task = _selected.Snapshot;
        DetailEmpty.Visibility = Visibility.Collapsed;
        DetailContent.Visibility = Visibility.Visible;

        DetailGlyph.Glyph = _selected.FileGlyph;
        DetailFileName.Text = task.Name;
        DetailSource.Text = task.Source;
        DetailProgress.Value = task.ProgressPercent;
        DetailProgress.Foreground = _selected.StatusBrush;
        DetailStatus.Text = _selected.StatusText;
        DetailStatus.Foreground = _selected.StatusBrush;
        DetailPercent.Text = $"{task.ProgressPercent:0}%";
        DetailSize.Text = task.Total > 0
            ? $"{TaskNaming.FormatBytes(task.Downloaded)} / {TaskNaming.FormatBytes(task.Total)}"
            : TaskNaming.FormatBytes(task.Downloaded);
        DetailRate.Text = task.Speed > 0 ? TaskNaming.FormatBytes((long)task.Speed) + "/s" : "—";
        DetailQueue.Text = task.Queue;
        DetailAdded.Text = task.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        DetailSaveTo.Text = Path.GetDirectoryName(task.Destination) ?? "—";

        DetailHint.Text = task.State == DownloadState.Error && !string.IsNullOrWhiteSpace(task.Error)
            ? $"错误：{task.Error}"
            : $"引擎：{task.Engine ?? "待启动"} · {TaskNaming.FormatBytes(task.Downloaded)}";
    }

    private void UpdateStatusBar()
    {
        if (_manager is null)
        {
            var rowsActive = _allRows.Count(row => row.Snapshot.State == DownloadState.Downloading);
            var rowsWaiting = _allRows.Count(row => row.Snapshot.State is DownloadState.Queued or DownloadState.Stopped);
            var rowsSpeed = _allRows.Where(row => row.Snapshot.State == DownloadState.Downloading)
                .Sum(row => row.Snapshot.Speed) / (1024d * 1024d);

            StatusActive.Text = $"{rowsActive} 个下载中";
            StatusSpeed.Text = $"{rowsSpeed:0.0} MB/s";
            StatusQueued.Text = $"{rowsWaiting} 个等待";
            return;
        }

        var (active, speed, waiting) = _manager.GetTotals();
        StatusActive.Text = $"{active} 个下载中";
        StatusSpeed.Text = $"{speed / (1024d * 1024d):0.0} MB/s";
        StatusQueued.Text = $"{waiting} 个等待";
    }

    private void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item || item.Tag is not string tag)
        {
            return;
        }

        RootLayout.RequestedTheme = tag switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        ThemeLabel.Text = item.Text;
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem { Tag: string tag })
        {
            _category = tag;
            ApplyFilter();
        }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        _query = sender.Text.Trim();
        ApplyFilter();
    }

    private void TaskListHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        TaskList.Width = Math.Max(0, e.NewSize.Width);
    }

    private void TaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selected = TaskList.SelectedItem as TaskRow;
        UpdateDetail();
    }

    private async void AddUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return;
        }

        var urlBox = new TextBox
        {
            Header = "下载地址",
            PlaceholderText = "https://example.com/file.zip 或 magnet:?xt=…"
        };
        var nameBox = new TextBox
        {
            Header = "文件名（可选）",
            PlaceholderText = "留空则从 URL 推导"
        };
        var dirBox = new TextBox
        {
            Header = "保存目录（可选）",
            Text = _manager.Config.DownloadDirectory
        };

        var panel = new StackPanel { Spacing = 8, Width = 420 };
        panel.Children.Add(urlBox);
        panel.Children.Add(nameBox);
        panel.Children.Add(dirBox);

        var dialog = new ContentDialog
        {
            Title = "添加下载",
            Content = panel,
            PrimaryButtonText = "开始下载",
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
            var task = _manager.AddTorrent(bytes, file.Name);
            CommandHint.Text = $"已添加种子：{task.Name}（aria2）";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"添加种子失败：{ex.Message}";
        }
    }

    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        _manager.Resume(_selected.Id);
        CommandHint.Text = $"继续：{_selected.FileName}";
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        _manager.Pause(_selected.Id);
        CommandHint.Text = $"已停止：{_selected.FileName}";
    }

    private void StopAll_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.PauseAll();
        CommandHint.Text = "已停止全部任务";
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        var name = _selected.FileName;
        _manager.Remove(_selected.Id);
        _selected = null;
        CommandHint.Text = $"已从列表移除：{name}（已下载文件保留）";
    }

    private void RemoveCompleted_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var count = _manager.RemoveCompleted();
        CommandHint.Text = $"已清理 {count} 个已完成任务";
    }

    private void StartQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.StartQueue();
        CommandHint.Text = "队列已启动";
    }

    private void StopQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.StopQueue();
        CommandHint.Text = "队列已停止";
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            return;
        }

        var path = _selected.Snapshot.Destination;
        if (!File.Exists(path))
        {
            CommandHint.Text = "文件尚未下载完成或已被移动";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"无法打开文件：{ex.Message}";
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            return;
        }

        var path = _selected.Snapshot.Destination;
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
            }
            else
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directory}\""));
                }
            }
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"无法打开文件夹：{ex.Message}";
        }
    }

    private async void OptionsButton_Click(object sender, RoutedEventArgs e)
    {
        var aria2 = SiphonPaths.FindAria2() ?? "未找到（BT/Magnet 暂不可用）";
        var dialog = new ContentDialog
        {
            Title = "选项与本地接口",
            Content = "P0 链路已接入：原生 HTTP 下载、aria2 引擎、浏览器网关与 CLI。\n\n"
                      + $"下载目录：{_manager?.Config.DownloadDirectory ?? SiphonPaths.DefaultDownloadDirectory}\n"
                      + $"并发数：{_manager?.Config.GlobalConcurrent ?? 4}\n"
                      + $"aria2c：{aria2}\n"
                      + $"令牌文件：{SiphonPaths.TokenFile}\n"
                      + "本地接口：http://127.0.0.1:17801\n\n"
                      + "Options 的 13 个配置页仍待后续阶段移植。",
            CloseButtonText = "知道了",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootLayout.XamlRoot
        };

        await dialog.ShowAsync();
    }

    private void SchedulerButton_Click(object sender, RoutedEventArgs e)
    {
        CommandHint.Text = "调度器对话框将在后续阶段接入";
    }

    private void CreateTrayIcon()
    {
        try
        {
            _tray = new TrayIcon(
                showWindow: ShowFromTray,
                toggleWindow: ToggleFromTray,
                pauseAll: () => _manager?.PauseAll(),
                resumeAll: () => _manager?.ResumeAll(),
                exit: ExitFromTray,
                isWindowVisible: () => !_hiddenToTray);
            _tray.Show();
        }
        catch (Exception ex)
        {
            _tray?.Dispose();
            _tray = null;
            CommandHint.Text = $"托盘图标初始化失败：{ex.Message}";
        }
    }

    private void ToggleFromTray()
    {
        if (_hiddenToTray)
        {
            ShowFromTray();
        }
        else
        {
            HideToTray();
        }
    }

    private void HideToTray()
    {
        if (_hiddenToTray)
        {
            return;
        }

        _hiddenToTray = true;
        AppWindow.Hide();
    }

    private void ShowFromTray()
    {
        _hiddenToTray = false;
        AppWindow.Show();

        if (AppWindow.Presenter is OverlappedPresenter presenter
            && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }

        Activate();
        TrayIcon.BringToForeground(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    private void ExitFromTray()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        _tray?.Dispose();
        _tray = null;
        Close();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting)
        {
            return;
        }

        // 关闭按钮只收起窗口，下载与本地接口继续在后台运行；真正退出走托盘菜单。
        args.Cancel = true;
        HideToTray();
    }

    private async void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _closed = true;

        _tray?.Dispose();
        _tray = null;

        _server?.Stop();
        _server?.Dispose();
        _server = null;

        if (_manager is not null)
        {
            _manager.Changed -= Manager_Changed;
            await _manager.DisposeAsync();
            _manager = null;
        }
    }
}