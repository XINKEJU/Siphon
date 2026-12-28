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
    private McpServer? _mcp;
    private ClickNLoadServer? _clickNLoad;
    private TrayIcon? _tray;
    private MiniWindow? _mini;
    private Interop.GlobalHotkey? _hotkey;
    private TaskbarProgress? _taskbar;
    private TaskbarThumbBar? _thumbBar;
    private WindowSubclass? _subclass;
    private readonly HashSet<Guid> _knownTaskIds = new();
    private bool _taskIdsSeeded;
    private ColumnLayout _columns = null!;

    // 状态栏速率走势：60 个 1 秒采样点，环形缓冲。
    private readonly double[] _speedHistory = new double[60];
    private int _speedHistoryIndex;
    private double _lastSpeed;
    private DispatcherTimer? _speedTimer;
    private TaskRow? _selected;
    private string _category = "all";
    private string _query = "";
    private bool _initialized;
    private bool _closed;
    private bool _hiddenToTray;
    private bool _exiting;
    private bool _notificationsReady;
    private bool _quitWhenIdle;
    private int _sortColumn = -1;
    private bool _sortDescending;
    private int _resizeColumn = -1;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private int _headerDragColumn = -1;
    private double _headerDragStartX;
    private bool _headerDragging;
    private bool _suppressHeaderTap;
    private readonly List<(LaunchRequest Request, bool Initial)> _pendingRequests = new();
    private readonly Dictionary<Guid, DownloadState> _lastStates = new();

    /// <summary>A8：最近一批完成任务的落盘路径；点击托盘气泡时在资源管理器中显示。</summary>
    private readonly List<string> _completedForReveal = new();

    /// <summary>14 列的逻辑列名，供列设置对话框使用。</summary>
    private static readonly string[] ColumnNames =
    {
        "文件名", "队列", "大小", "状态", "剩余时间", "传输速率", "上次尝试",
        "描述", "添加时间", "来源", "连接", "分享率", "上传速率", "保存到"
    };

    /// <summary>Link Grabber / 剪贴板导入使用的链接识别（含中文标点清理）。</summary>
    private static readonly Regex LinkPattern = new(
        @"(https?://[^\s""'<>，。、；：！？（）【】《》」』]+"
        + @"|ftp://[^\s""'<>，。、；：！？（）【】《》」』]+"
        + @"|sftp://[^\s""'<>，。、；：！？（）【】《》」』]+"
        + @"|magnet:\?[^\s""'<>，。、；：！？（）【】《》」』]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dictionary<Guid, TaskProgressWindow> _progressWindows = new();

    /// <summary>断网时被自动暂停的任务，恢复联网后逐个继续（C14）。</summary>
    private readonly HashSet<Guid> _networkPaused = new();
    private bool _networkOffline;

    // A4：自定义分类动态导航节点与上次构建签名。
    private readonly Dictionary<string, NavigationViewItem> _customNavItems = new(StringComparer.Ordinal);
    private string _customCategorySignature = "\u0000";

    // C3：队列子节点（macOS 分类树选中 Queues 后展开各命名队列）。
    private readonly Dictionary<string, NavigationViewItem> _queueNavItems = new(StringComparer.Ordinal);
    // G05：队列层级深度，用于导航缩进与刷新时保留前缀。
    private readonly Dictionary<string, int> _queueNavDepth = new(StringComparer.Ordinal);
    // G12：本窗口启动的预览服务，关闭窗口时统一回收。
    private readonly List<PreviewServer> _previewServers = new();
    private string _queueNavSignature = "\u0000";

    // C13：后台剪贴板监听。
    private DispatcherTimer? _clipboardTimer;
    private string _lastClipboardText = "";

    // C9：全部队列完成音效只播一次，直到出现新的未完成任务再复位。
    private bool _queueDonePlayed;

    public MainWindow()
    {
        InitializeComponent();

        Localization.Shared.Changed += OnLocaleChanged;
        ApplyLocale();

        // E10：动态字号（跟随系统 / 应用内微调），变化时按组合缩放重应用主题。
        AccessibilityFont.Load();
        AccessibilityFont.Changed += OnAccessibilityFontChanged;

        // E8：主导航字形统一走 GlyphMap。
        ApplyGlyphs();

        TrySetBackdrop();
        ConfigureWindow();

        _columns = (ColumnLayout)Application.Current.Resources["Columns"];
        _sortColumn = _columns.SortColumn;
        _sortDescending = _columns.SortDescending;
        InitializeColumnMenu();
        UpdateSortGlyphs();

        _taskbar = new TaskbarProgress(WinRT.Interop.WindowNative.GetWindowHandle(this));

        // 任务栏缩略图工具栏（继续全部 / 暂停全部 / 下载小窗）：按钮点击走 WM_COMMAND，
        // WinUI 3 不暴露 WndProc，所以需要子类化主窗口来接这条消息。
        var mainHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _thumbBar = new TaskbarThumbBar(mainHwnd);
        _subclass = new WindowSubclass(mainHwnd) { Handler = OnWindowMessage };

        AppWindow.Closing += AppWindow_Closing;
        CreateTrayIcon();

        TaskList.ItemsSource = _visibleTasks;

        RootLayout.Loaded += RootLayout_Loaded;
        // 窗口拉宽/收窄时重新评估详情栏：够宽且选中任务才展开，否则收成竖条把列宽让给表格。
        RootLayout.SizeChanged += (_, _) => ApplyDetailPaneAuto();
        Closed += MainWindow_Closed;
        NetworkChange.NetworkAvailabilityChanged += NetworkChange_NetworkAvailabilityChanged;
        _networkOffline = !NetworkInterface.GetIsNetworkAvailable();

        NavView.SelectedItem = NavAll;
        UpdateDetail();
        UpdateStatusBar();
    }

    private void TrySetBackdrop()
    {
        // E9：按配置应用材质（mica / acrylic / glass / solid），失败自动回退。
        MaterialManager.Apply(this, RootLayout, _manager?.Config.Material);
    }

    private void ConfigureWindow()
    {
        Title = "Siphon";

        // 任务栏按钮 / Alt+Tab / 任务视图的图标：WinUI 3 窗口类默认没有图标，
        // 不显式设置时任务栏显示的是 Windows 通用占位图形。
        Interop.WindowIcon.Apply(this);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        var titleBar = AppWindow.TitleBar;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        ApplyTitleBarColors(ThemeManager.ResolveDark(RootLayout, SiphonConfig.Load().ThemeMode));

        // 默认尺寸按 DIP 给（WindowSizing 会换算物理像素并夹进工作区）；
        // 有上次保存的矩形时优先恢复，详见 ApplyWindowPlacement。
        ApplyWindowPlacement();

        ApplyGlobalHotkeyConfig();
    }

    /// <summary>M3：按当前配置（重）注册全局热键；设置页改动手势后也会调用。失败只记日志，不阻塞。</summary>
    public void ApplyGlobalHotkeyConfig()
    {
        _hotkey?.Dispose();
        _hotkey = null;

        var config = SiphonConfig.Load();
        if (!config.GlobalHotkeyEnabled)
        {
            return;
        }

        _hotkey = new Interop.GlobalHotkey();
        _hotkey.Pressed += _ => DispatcherQueue.TryEnqueue(BringToFront);
        if (!_hotkey.Register(config.GlobalHotkeyGesture, out var error))
        {
            SiphonLog.Warn($"全局热键未启用：{error}");
            _hotkey.Dispose();
            _hotkey = null;
        }
    }

    /// <summary>
    /// 自定义标题栏（ExtendsContentIntoTitleBar）下，标题栏区域显示的是深色主题背景，
    /// 但系统绘制的「最小化 / 最大化 / 关闭」按钮默认跟随系统主题：系统浅色 + 应用深色时
    /// 三个按钮仍是黑色字形，落在深色标题栏上几乎看不见。这里按应用实际深浅显式配色。
    /// </summary>
    private void ApplyTitleBarColors(bool dark)
    {
        try
        {
            var titleBar = AppWindow.TitleBar;
            var foreground = dark
                ? global::Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                : global::Windows.UI.Color.FromArgb(0xFF, 0x1F, 0x29, 0x37);
            var inactive = dark
                ? global::Windows.UI.Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)
                : global::Windows.UI.Color.FromArgb(0x8C, 0x1F, 0x29, 0x37);
            var hover = dark
                ? global::Windows.UI.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)
                : global::Windows.UI.Color.FromArgb(0x14, 0x00, 0x00, 0x00);
            var pressed = dark
                ? global::Windows.UI.Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)
                : global::Windows.UI.Color.FromArgb(0x29, 0x00, 0x00, 0x00);

            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = foreground;
            titleBar.ButtonHoverForegroundColor = foreground;
            titleBar.ButtonPressedForegroundColor = foreground;
            titleBar.ButtonInactiveForegroundColor = inactive;
            titleBar.ButtonHoverBackgroundColor = hover;
            titleBar.ButtonPressedBackgroundColor = pressed;
        }
        catch
        {
            // 标题栏按钮配色失败不影响窗口其余功能。
        }
    }

    /// <summary>
    /// 恢复上次退出时的窗口位置/尺寸/最大化状态；没有记录或记录已失效
    /// （外接屏拔掉、分辨率改小）时退回默认尺寸并居中。
    /// </summary>
    private void ApplyWindowPlacement()
    {
        WindowSizing.SetMinimumSize(this, MinWindowWidthDips, MinWindowHeightDips);

        SiphonConfig saved;
        try
        {
            saved = SiphonConfig.Load();
        }
        catch
        {
            saved = new SiphonConfig();
        }

        if (saved.MainWindowWidth > 0 && saved.MainWindowHeight > 0)
        {
            // 存的是物理像素；换显示器后 DPI 可能不同，所以用当前缩放的八成作为下限。
            var scale = WindowSizing.ScaleOf(this);
            var minWidth = (int)Math.Round(MinWindowWidthDips * scale * 0.8);
            var minHeight = (int)Math.Round(MinWindowHeightDips * scale * 0.8);

            if (WindowSizing.RestoreBounds(this, saved.MainWindowX, saved.MainWindowY,
                    saved.MainWindowWidth, saved.MainWindowHeight, minWidth, minHeight))
            {
                if (saved.MainWindowMaximized && AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.Maximize();
                }

                return;
            }
        }

        WindowSizing.Apply(this, DefaultWindowWidthDips, DefaultWindowHeightDips);
    }

    /// <summary>把当前窗口矩形写进 config.json；收起到托盘与真正退出时各存一次。</summary>
    private void SaveWindowPlacement()
    {
        if (_manager is null || _closed)
        {
            return;
        }

        try
        {
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            {
                return;
            }

            var maximized = AppWindow.Presenter is OverlappedPresenter
            {
                State: OverlappedPresenterState.Maximized
            };

            var position = AppWindow.Position;
            var size = AppWindow.Size;
            if (size.Width <= 0 || size.Height <= 0)
            {
                return;
            }

            // 最大化时 AppWindow 报的是整屏矩形；写进去会把「还原后」的尺寸冲掉，
            // 所以只记最大化状态，保留上一次的普通窗口矩形。
            if (!maximized)
            {
                _manager.Config.MainWindowX = position.X;
                _manager.Config.MainWindowY = position.Y;
                _manager.Config.MainWindowWidth = size.Width;
                _manager.Config.MainWindowHeight = size.Height;
            }

            _manager.Config.MainWindowMaximized = maximized;
            _manager.Config.Save();
        }
        catch
        {
            // 记录窗口位置失败不应影响收起或退出。
        }
    }

    private void RootLayout_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        // 构造期句柄还没关联显示器，DPI 可能是 96；内容上屏后按真实缩放再校正一次最小尺寸。
        WindowSizing.SetMinimumSize(this, MinWindowWidthDips, MinWindowHeightDips);

        // 窗口已经上屏，可以把缩略图工具栏按钮挂到任务栏按钮上。
        _thumbBar?.EnsureButtons();

        try
        {
            _manager = new DownloadManager();
            _manager.Changed += Manager_Changed;
            _manager.ThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                ApplyThemeSelection(_manager.Config.ThemeId, _manager.Config.ThemeMode,
                    _manager.Config.UiScale);
                // E9：材质变更与主题共用同一条通知通道，切换后立即重挂背景。
                TrySetBackdrop();
            });
            _manager.Initialize();

            // E2/E5：重启后恢复上次选择的主题与界面缩放。
            ApplyThemeSelection(_manager.Config.ThemeId, _manager.Config.ThemeMode, _manager.Config.UiScale);

            // 左右面板的开合状态也跟随上次退出时保存的配置。
            ApplyPaneState();

            // C9：应用启动事件音效（配置了 .wav 播放配置，否则系统提示音）。
            EventSoundPlayer.Play(EventSoundPlayer.AppStartKey,
                _manager.Config.EventSounds, _manager.Config.EventSoundsEnabled,
                _manager.Config.EventSoundsDisabled);

            // C13：按配置启动后台剪贴板监听（窗口隐藏到托盘时仍在 UI 线程计时）。
            EnsureClipboardMonitor(_manager.Config.ClipboardMonitorEnabled);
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
            UiWatchdog.Current?.SetIpcStatus($"本地接口 127.0.0.1:{_server.Port} 运行中");
            CommandHint.Text = $"本地接口就绪 · 127.0.0.1:{_server.Port}";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"本地接口启动失败（端口 17801 可能被占用）：{ex.Message}";
        }

        try
        {
            _mcp = new McpServer(_manager);
            _mcp.Start();
        }
        catch (Exception ex)
        {
            SiphonLog.Exception("MCP Server 启动失败（端口 17802 可能被占用）", ex);
        }

        if (_manager.Config.ClickNLoadEnabled)
        {
            try
            {
                _clickNLoad = new ClickNLoadServer(_manager);
                _clickNLoad.Start();
            }
            catch (Exception ex)
            {
                SiphonLog.Exception("Click'n'Load 启动失败（端口 9666 可能被占用）", ex);
            }
        }

        RefreshFromStore();

        foreach (var (request, initial) in _pendingRequests.ToList())
        {
            ApplyLaunchRequestCore(request, initial);
        }

        _pendingRequests.Clear();

        // 启动后把焦点交给任务列表：方向键可直接选任务，Ctrl+B / Ctrl+Shift+B 等
        // 窗口级快捷键也才走得到加速器（焦点不在 XAML 树内时加速器不触发）。
        TaskList.Focus(FocusState.Programmatic);

        StatusEngine.Text = $"Siphon {UpdateChecker.CurrentVersion} · 本机引擎";
        StartSpeedGraph();
    }

    /// <summary>
    /// 状态栏的速率走势：每秒采样一次总速率，画最近 60 秒的折线。
    /// 参考 Motrix 仪表盘的活动图，用一条小曲线代替「有没有在动」的猜测。
    /// </summary>
    private void StartSpeedGraph()
    {
        if (_speedTimer is not null)
        {
            return;
        }

        _speedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _speedTimer.Tick += SpeedTimer_Tick;
        _speedTimer.Start();
    }

    private void SpeedTimer_Tick(object? sender, object e)
    {
        if (_closed)
        {
            _speedTimer?.Stop();
            return;
        }

        _speedHistory[_speedHistoryIndex] = _lastSpeed;
        _speedHistoryIndex = (_speedHistoryIndex + 1) % _speedHistory.Length;
        RenderSpeedGraph();
    }

    private void RenderSpeedGraph()
    {
        // 上限取历史峰值与 256 KB/s 的较大者：低速时曲线不会顶满，高速时按峰值归一。
        var peak = 0d;
        foreach (var value in _speedHistory)
        {
            if (value > peak)
            {
                peak = value;
            }
        }

        var scale = Math.Max(peak, 256d * 1024d);
        var points = new PointCollection();
        const double width = 71;
        const double height = 15;
        for (var i = 0; i < _speedHistory.Length; i++)
        {
            var value = _speedHistory[(_speedHistoryIndex + i) % _speedHistory.Length];
            var x = width * i / (_speedHistory.Length - 1);
            var y = height - height * Math.Min(value / scale, 1d);
            points.Add(new Point(x, y));
        }

        SpeedGraphLine.Points = points;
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

        DetectNewTasks(snapshots, seen);
        ApplyFilter();
        UpdateTaskbar(snapshots);
        UpdateTrayStatus(snapshots);
        NotifyCompletions(snapshots);
        UpdateCommandState();
    }

    /// <summary>
    /// 新任务出现时按偏好弹出下载小窗。
    /// 首次刷新是「恢复已有任务」，不能当成新下载弹一堆小窗，所以先播种一次已知集合。
    /// </summary>
    private void DetectNewTasks(IReadOnlyList<DownloadTask> snapshots, HashSet<Guid> seen)
    {
        if (!_taskIdsSeeded)
        {
            _taskIdsSeeded = true;
            foreach (var id in seen)
            {
                _knownTaskIds.Add(id);
            }

            return;
        }

        var added = snapshots.Where(task => !_knownTaskIds.Contains(task.Id)).ToList();
        _knownTaskIds.Clear();
        foreach (var id in seen)
        {
            _knownTaskIds.Add(id);
        }

        if (added.Count == 0 || _manager?.Config.MiniWindowOnDownload != true)
        {
            return;
        }

        ShowMiniWindow(added[^1].Id, peek: false, armAutoHide: true);
    }

    /// <summary>托盘悬停提示与下载面板的实时内容。</summary>
    private void UpdateTrayStatus(IReadOnlyList<DownloadTask> snapshots)
    {
        var active = snapshots.Where(task => task.State == DownloadState.Downloading).ToList();
        var waiting = snapshots.Count(task => task.State is DownloadState.Queued or DownloadState.Stopped);

        string tip;
        if (active.Count > 0)
        {
            var total = active.Sum(task => Math.Max(task.Total, task.Downloaded));
            var done = active.Sum(task => task.Downloaded);
            var percent = total > 0 ? done * 100d / total : 0;
            var speed = active.Sum(task => task.Speed);
            tip = $"Siphon · {active.Count} 个下载中 · {TaskNaming.FormatBytes((long)speed)}/s · {percent:0}%";
        }
        else if (waiting > 0)
        {
            tip = $"Siphon · {waiting} 个等待";
        }
        else
        {
            tip = "Siphon 下载";
        }

        _tray?.SetTooltip(tip);
        _mini?.Update(snapshots);
    }

    private void ApplyFilter()
    {
        var desired = _allRows.Where(MatchesFilter).ToList();
        var comparer = ComparerFor(_sortColumn);
        desired.Sort(comparer ?? ((a, b) => a.Snapshot.CreatedAt.CompareTo(b.Snapshot.CreatedAt)));
        if (comparer is not null && _sortDescending)
        {
            desired.Reverse();
        }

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
        UpdateEmptyState();
    }

    /// <summary>
    /// 空列表引导：没有任何任务时给「添加 URL / 从剪贴板添加」，
    /// 只是当前筛选没命中时给「清除搜索与筛选」。
    /// </summary>
    private void UpdateEmptyState()
    {
        var isEmpty = _visibleTasks.Count == 0;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (!isEmpty)
        {
            return;
        }

        var hasAny = _allRows.Count > 0;
        EmptyIcon.Glyph = hasAny ? "\uE721" : "\uE896";
        EmptyTitle.Text = hasAny ? "没有匹配的任务" : "还没有下载任务";
        EmptyHint.Text = hasAny
            ? "换个关键词，或者切回「全部下载」。"
            : "把链接或 .torrent 文件拖进窗口，也可以直接粘贴地址。";
        EmptyActions.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
        EmptyClearFilterButton.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>空状态里的「清除搜索与筛选」：清空搜索框并回到「全部下载」。</summary>
    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        if (SearchBox.Text.Length > 0)
        {
            SearchBox.Text = "";
        }

        _query = "";
        _category = "all";
        NavView.SelectedItem = NavAll;
        ApplyFilter();
    }

    /// <summary>各列的比较器；返回 null 表示保持默认的添加顺序。</summary>
    private static Comparison<TaskRow>? ComparerFor(int column) => column switch
    {
        0 => (a, b) => Tie(a, b, CompareText(a.FileName, b.FileName)),
        1 => (a, b) => Tie(a, b, CompareText(a.Queue, b.Queue)),
        2 => (a, b) => Tie(a, b, a.Snapshot.Total != b.Snapshot.Total
            ? a.Snapshot.Total.CompareTo(b.Snapshot.Total)
            : a.Snapshot.Downloaded.CompareTo(b.Snapshot.Downloaded)),
        3 => (a, b) => Tie(a, b, ((int)a.Snapshot.State).CompareTo((int)b.Snapshot.State)),
        4 => (a, b) => Tie(a, b, RemainingSeconds(a).CompareTo(RemainingSeconds(b))),
        5 => (a, b) => Tie(a, b, a.Snapshot.Speed.CompareTo(b.Snapshot.Speed)),
        6 => (a, b) => Tie(a, b, (a.Snapshot.LastAttemptAt?.Ticks ?? 0).CompareTo(b.Snapshot.LastAttemptAt?.Ticks ?? 0)),
        7 => (a, b) => Tie(a, b, CompareText(a.Description, b.Description)),
        8 => (a, b) => Tie(a, b, a.Snapshot.CreatedAt.CompareTo(b.Snapshot.CreatedAt)),
        9 => (a, b) => Tie(a, b, CompareText(a.Source, b.Source)),
        10 => (a, b) => Tie(a, b, a.Snapshot.Peers.CompareTo(b.Snapshot.Peers)),
        11 => (a, b) => Tie(a, b, CompareText(a.ShareRatio, b.ShareRatio)),
        12 => (a, b) => Tie(a, b, CompareText(a.UploadText, b.UploadText)),
        13 => (a, b) => Tie(a, b, CompareText(a.SaveTo, b.SaveTo)),
        _ => null
    };

    private static int CompareText(string left, string right) =>
        string.Compare(left, right, StringComparison.CurrentCultureIgnoreCase);

    private static int Tie(TaskRow a, TaskRow b, int result) =>
        result != 0 ? result : a.Snapshot.CreatedAt.CompareTo(b.Snapshot.CreatedAt);

    private static double RemainingSeconds(TaskRow row)
    {
        var task = row.Snapshot;
        if (task.State != DownloadState.Downloading || task.Speed <= 0 || task.Total <= task.Downloaded)
        {
            return double.MaxValue;
        }

        return (task.Total - task.Downloaded) / task.Speed;
    }

    private void ColumnHeader_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_suppressHeaderTap)
        {
            // 本次点击来自刚结束的列拖拽，不应再触发排序。
            _suppressHeaderTap = false;
            return;
        }

        if (sender is not FrameworkElement { Tag: string tag } || !int.TryParse(tag, out var column))
        {
            return;
        }

        if (_sortColumn == column)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = column;
            _sortDescending = false;
        }

        _columns.SetSort(_sortColumn, _sortDescending);
        UpdateSortGlyphs();
        ApplyFilter();
    }

    private void UpdateSortGlyphs()
    {
        for (var index = 0; index < ColumnLayout.ColumnCount; index++)
        {
            if (RootLayout.FindName($"SortGlyph{index}") is TextBlock glyph)
            {
                glyph.Text = index == _sortColumn ? (_sortDescending ? "\uE70D" : "\uE70E") : "";
            }
        }
    }

    private void InitializeColumnMenu()
    {
        if (HeaderGrid.ContextFlyout is not MenuFlyout flyout)
        {
            return;
        }

        foreach (var item in flyout.Items.OfType<ToggleMenuFlyoutItem>())
        {
            if (item.Tag is string tag && int.TryParse(tag, out var column))
            {
                item.IsChecked = _columns.IsVisible(column);
            }
        }
    }

    private void ColumnVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string tag } item && int.TryParse(tag, out var column))
        {
            _columns.SetVisible(column, item.IsChecked);
        }
    }

    private void Gripper_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } gripper
            || !int.TryParse(tag, out var column)
            || !_columns.IsVisible(column))
        {
            return;
        }

        _resizeColumn = column;
        _resizeStartX = e.GetCurrentPoint(RootLayout).Position.X;
        _resizeStartWidth = _columns.GetWidth(column);
        gripper.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Gripper_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_resizeColumn < 0)
        {
            return;
        }

        var current = e.GetCurrentPoint(RootLayout).Position.X;
        _columns.SetWidth(_resizeColumn, _resizeStartWidth + (current - _resizeStartX));
        e.Handled = true;
    }

    private void Gripper_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_resizeColumn < 0)
        {
            return;
        }

        _resizeColumn = -1;
        if (sender is UIElement element)
        {
            element.ReleasePointerCapture(e.Pointer);
        }

        _columns.Save();
        e.Handled = true;
    }

    /// <summary>表头按下：准备拖拽换列；点击排序仍由 Tapped 处理。</summary>
    private void Header_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } element || !int.TryParse(tag, out var column))
        {
            return;
        }

        _suppressHeaderTap = false;
        _headerDragColumn = column;
        _headerDragStartX = e.GetCurrentPoint(HeaderGrid).Position.X;
        _headerDragging = false;
        element.CapturePointer(e.Pointer);
    }

    /// <summary>水平移动超过阈值即进入换列模式，按指针位置计算目标槽位。</summary>
    private void Header_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_headerDragColumn < 0)
        {
            return;
        }

        var point = e.GetCurrentPoint(HeaderGrid);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (!_headerDragging && Math.Abs(point.Position.X - _headerDragStartX) < 6)
        {
            return;
        }

        _headerDragging = true;
        _columns.MoveTo(_headerDragColumn, _columns.SlotAtX(point.Position.X));
        e.Handled = true;
    }

    private void Header_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_headerDragColumn < 0)
        {
            return;
        }

        var dragged = _headerDragging;
        _headerDragColumn = -1;
        _headerDragging = false;

        if (dragged)
        {
            _suppressHeaderTap = true;
            _columns.Save();
        }

        if (sender is UIElement element)
        {
            element.ReleasePointerCapture(e.Pointer);
        }
    }

    /// <summary>把整体进度同步到任务栏按钮；没有未完成任务时清除进度条。</summary>
    private void UpdateTaskbar(IReadOnlyList<DownloadTask> snapshots)
    {
        // 缩略图工具栏按钮的可用性跟着队列状态走：没有可继续的任务时「继续全部」置灰。
        _thumbBar?.EnsureButtons();
        _thumbBar?.Update(
            snapshots.Any(task => task.State is DownloadState.Stopped or DownloadState.Error),
            snapshots.Any(task => task.State is DownloadState.Downloading or DownloadState.Queued));

        if (_taskbar is null)
        {
            return;
        }

        var incomplete = snapshots.Where(task => task.State != DownloadState.Complete).ToList();
        if (incomplete.Count == 0)
        {
            _taskbar.Set(0, 0, TaskbarProgressState.None);
            return;
        }

        if (incomplete.Any(task => task.State == DownloadState.Downloading))
        {
            var total = incomplete.Sum(task => Math.Max(task.Total, task.Downloaded));
            if (total <= 0)
            {
                _taskbar.Set(0, 0, TaskbarProgressState.Indeterminate);
                return;
            }

            _taskbar.Set(incomplete.Sum(task => task.Downloaded), total, TaskbarProgressState.Normal);
            return;
        }

        _taskbar.Set(0, 0, incomplete.Any(task => task.State == DownloadState.Error)
            ? TaskbarProgressState.Error
            : TaskbarProgressState.Paused);
    }

    /// <summary>任务完成/失败时给托盘气泡；首次加载不计入，避免启动狂刷。</summary>
    private void NotifyCompletions(IReadOnlyList<DownloadTask> snapshots)
    {
        if (!_notificationsReady)
        {
            _notificationsReady = true;
            foreach (var task in snapshots)
            {
                _lastStates[task.Id] = task.State;
            }

            return;
        }

        var completed = 0;
        var failed = 0;
        var completedNames = new List<string>();
        var completedDestinations = new List<string>();
        DownloadTask? lastCompleted = null;
        foreach (var task in snapshots)
        {
            _lastStates.TryGetValue(task.Id, out var previous);
            if (task.State == DownloadState.Complete && previous != DownloadState.Complete)
            {
                completed++;
                completedNames.Add(task.Name);
                if (!string.IsNullOrWhiteSpace(task.Destination))
                {
                    completedDestinations.Add(task.Destination);
                }

                lastCompleted = task;
                // A17：完成后写入来源 ADS 与 Zone.Identifier，资源管理器会显示“来自 Internet”。
                SourceTagging.Apply(task);
            }
            else if (task.State == DownloadState.Error && previous != DownloadState.Error)
            {
                failed++;
            }

            _lastStates[task.Id] = task.State;
        }

        foreach (var stale in _lastStates.Keys.Where(id => snapshots.All(task => task.Id != id)).ToList())
        {
            _lastStates.Remove(stale);
        }

        var notify = _manager?.Config.NotificationsEnabled ?? true;
        if (notify && completed > 0)
        {
            // A8：记住本批完成的文件；点击气泡 → 在资源管理器中显示全部。
            _completedForReveal.Clear();
            _completedForReveal.AddRange(completedDestinations);
            var preview = string.Join("、", completedNames.Take(3));
            _tray?.ShowNotification("Siphon 下载完成",
                (completed == 1
                    ? $"已完成：{preview}"
                    : $"已完成 {completed} 个任务：{preview}{(completed > 3 ? " 等" : "")}")
                + "\n点击气泡可在资源管理器中查看");
        }

        if (notify && failed > 0)
        {
            _tray?.ShowNotification("Siphon 下载失败", $"{failed} 个任务出错");
        }

        // C9：四事件音效 —— 完成 / 失败 / 全部队列完成。
        var sounds = (IReadOnlyDictionary<string, string>)(_manager?.Config.EventSounds ?? new Dictionary<string, string>());
        var soundsEnabled = _manager?.Config.EventSoundsEnabled ?? false;
        var soundsDisabled = _manager?.Config.EventSoundsDisabled ?? new List<string>();
        if (completed > 0)
        {
            EventSoundPlayer.Play(EventSoundPlayer.CompleteKey, sounds, soundsEnabled, soundsDisabled);
        }

        if (failed > 0)
        {
            EventSoundPlayer.Play(EventSoundPlayer.ErrorKey, sounds, soundsEnabled, soundsDisabled);
        }

        if (snapshots.Count > 0
            && snapshots.All(task => task.State is DownloadState.Complete or DownloadState.Error))
        {
            if (!_queueDonePlayed)
            {
                _queueDonePlayed = true;
                EventSoundPlayer.Play(EventSoundPlayer.QueueDoneKey, sounds, soundsEnabled, soundsDisabled);
            }
        }
        else
        {
            _queueDonePlayed = false;
        }

        if (completed > 0 && lastCompleted is not null)
        {
            // 状态刷新链是同步事件路径；完成动作可能含 10 秒倒计时确认，交给后台执行（内部自带异常捕获）。
            _ = RunCompletionActionAsync(lastCompleted);
        }

        if (_quitWhenIdle && snapshots.All(task => task.State is DownloadState.Complete or DownloadState.Error))
        {
            _quitWhenIdle = false;
            ExitFromTray();
        }
    }

    /// <summary>C8/C9：完成动作与事件音效；sleep/hibernate/shutdown 为真实实现并带倒计时确认。</summary>
    private async Task RunCompletionActionAsync(DownloadTask task)
    {
        try
        {
            if (_manager?.Config.CompletionSound == true)
            {
                SystemIntegration.Beep();
            }

            switch (_manager?.Config.CompletionAction)
            {
                case "openFile":
                    ShellLauncher.OpenPath(task.Destination, out _);
                    break;
                case "openFolder":
                    OpenFolderFor(task.Destination);
                    break;
                case "exit":
                    _quitWhenIdle = true;
                    break;
                case "sleep":
                case "hibernate":
                {
                    // J6：睡眠/休眠带 10 秒倒计时确认，倒计时内可取消，超时自动执行。
                    var label = _manager.Config.CompletionAction == "hibernate" ? "休眠" : "睡眠";
                    if (!await ConfirmWithCountdownAsync($"全部任务完成：{label}",
                            $"所有下载已结束，{label}将在倒计时结束后执行。", 10))
                    {
                        CommandHint.Text = $"{label}动作已取消";
                        break;
                    }

                    var request = _manager.Config.CompletionAction == "hibernate"
                        ? SystemIntegration.HibernateNow()
                        : SystemIntegration.SleepNow();
                    if (!request)
                    {
                        var reason = SystemIntegration.LastPowerError;
                        CommandHint.Text = string.IsNullOrEmpty(reason)
                            ? $"{label}请求未成功（可能被系统策略拒绝）"
                            : $"{label}请求未成功：{reason}";
                    }
                    else
                    {
                        CommandHint.Text = $"全部任务完成，系统已进入{label}";
                    }

                    break;
                }
                case "disconnect":
                    // J6：挂断——断开 RAS 拨号/VPN 连接（以太网/Wi-Fi 不属于 RAS，不干预）。
                    if (SystemIntegration.DisconnectRas())
                    {
                        CommandHint.Text = SystemIntegration.LastPowerError.Length == 0
                            ? "全部任务完成，已断开拨号/VPN 连接"
                            : SystemIntegration.LastPowerError;
                    }
                    else
                    {
                        CommandHint.Text = $"挂断失败：{SystemIntegration.LastPowerError}";
                    }

                    break;
                case "shutdown":
                    // C8/F10：30 秒宽限期关机，期间可用 shutdown /a 取消；叠加 10 秒倒计时确认。
                    if (!await ConfirmWithCountdownAsync("全部任务完成：关机",
                            "所有下载已结束，30 秒后关机（可运行 shutdown /a 取消）。", 10))
                    {
                        CommandHint.Text = "关机动作已取消";
                        break;
                    }

                    if (SystemIntegration.BeginShutdown())
                    {
                        CommandHint.Text = "全部任务完成：30 秒后关机，可运行 shutdown /a 取消";
                        _tray?.ShowNotification("Siphon 计划关机",
                            "全部任务完成，30 秒后关机；运行 shutdown /a 可取消。");
                    }
                    else
                    {
                        var reason = SystemIntegration.LastPowerError;
                        CommandHint.Text = string.IsNullOrEmpty(reason)
                            ? "关机计划启动失败（shutdown 命令不可用）"
                            : $"关机计划启动失败：{reason}";
                        _tray?.ShowNotification("Siphon 无法关机", reason);
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Exception("完成动作执行失败", ex);
        }
    }

    /// <summary>
    /// J6：倒计时确认框。默认按钮显示剩余秒数并每秒刷新，超时自动返回 true（执行），
    /// 「取消」或关闭窗口返回 false。用于睡眠/休眠/关机前给用户最后反悔的机会。
    /// </summary>
    private async Task<bool> ConfirmWithCountdownAsync(string title, string message, int seconds)
    {
        var confirm = new Button { Content = $"执行（{seconds}）" };
        var cancel = new Button { Content = "取消" };
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var panel = new StackPanel { Spacing = 14, Width = 380, Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Children = { cancel, confirm }
        });

        var dialog = new Window
        {
            Title = title,
            Content = new Grid
            {
                Padding = new Thickness(20, 16, 20, 16),
                Children = { panel }
            }
        };

        confirm.Click += (_, _) =>
        {
            result.TrySetResult(true);
            dialog.Close();
        };
        cancel.Click += (_, _) =>
        {
            result.TrySetResult(false);
            dialog.Close();
        };
        dialog.Closed += (_, _) => result.TrySetResult(false);

        var remaining = seconds;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            remaining--;
            if (remaining <= 0)
            {
                result.TrySetResult(true);
                dialog.Close();
                return;
            }

            confirm.Content = $"执行（{remaining}）";
        };
        timer.Start();

        dialog.Activate();
        return await result.Task;
    }

    private void OpenFolderFor(string path)
    {
        if (!ShellLauncher.RevealInExplorer(path, out var error))
        {
            SiphonLog.Warn($"打开文件夹失败：{error}");
        }
    }

    /// <summary>处理首个实例与管道转交的启动参数；引擎未就绪时先挂起。</summary>
    internal void ApplyLaunchRequest(LaunchRequest request, bool initial)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ApplyLaunchRequest(request, initial));
            return;
        }

        if (!_initialized)
        {
            _pendingRequests.Add((request, initial));
            return;
        }

        ApplyLaunchRequestCore(request, initial);
    }

    private void ApplyLaunchRequestCore(LaunchRequest request, bool initial)
    {
        var acted = false;

        foreach (var path in request.TorrentFiles)
        {
            AddTorrentFromPath(path);
            acted = true;
        }

        foreach (var path in request.MetalinkFiles)
        {
            AddMetalinkFromPath(path);
            acted = true;
        }

        foreach (var url in request.Urls)
        {
            AddUrlFromLaunch(url, request);
            acted = true;
        }

        if (request.PauseAll)
        {
            _manager?.PauseAll();
            acted = true;
        }

        if (request.ResumeAll)
        {
            _manager?.ResumeAll();
            acted = true;
        }

        if (request.StartQueue)
        {
            _manager?.StartQueue();
            acted = true;
        }

        if (request.Quit)
        {
            ExitFromTray();
            return;
        }

        if (request.ExitAfter)
        {
            _quitWhenIdle = true;
        }

        if (request.HideWindow || request.Silent || request.StartupHidden)
        {
            HideToTray();
        }
        else if (request.ShowWindow || request.ShowOptions || (!initial && !acted && !request.ShowPopup))
        {
            // 第二个进程直接双击启动（没有任何参数）时把窗口叫到前台。
            ShowFromTray();
        }

        if (request.ShowPopup)
        {
            ShowMiniWindow();
            acted = true;
        }

        if (request.ShowOptions)
        {
            _ = ShowOptionsDialogAsync();
        }
    }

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
        var categoryMatches = CategoryMatches(task);

        if (!categoryMatches)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(_query)
            && !task.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
            && !task.Source.Contains(_query, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// A4：分类匹配。custom:&lt;名称&gt; 的自定义分类按扩展名过滤；
    /// 内置分类保持原有口径。
    /// </summary>
    private bool CategoryMatches(DownloadTask task)
    {
        if (_category.StartsWith("custom:", StringComparison.Ordinal))
        {
            var name = _category["custom:".Length..];
            List<string>? extensions = null;
            if (_manager?.Config.CustomCategories.TryGetValue(name, out var configured) == true)
            {
                extensions = configured;
            }

            return MatchesExtensions(task.Name, extensions);
        }

        // C3：选中具体队列子节点时只显示该队列的任务（与 macOS selectedQueue 一致）。
        if (_category.StartsWith("queue:", StringComparison.Ordinal))
        {
            var queue = _category["queue:".Length..];
            return string.Equals(task.Queue, queue, StringComparison.OrdinalIgnoreCase);
        }

        return _category switch
        {
            "all" => true,
            "unfinished" => task.State is DownloadState.Queued or DownloadState.Downloading
                            or DownloadState.Stopped or DownloadState.Error,
            "finished" => task.State == DownloadState.Complete,
            "queues" => !string.IsNullOrWhiteSpace(task.Queue),
            _ => string.Equals(TaskNaming.CategoryKey(task.Name, task.Category), _category,
                StringComparison.OrdinalIgnoreCase)
        };
    }

    /// <summary>A4：文件名扩展名是否命中自定义分类的扩展名表（忽略大小写与点号）。</summary>
    private static bool MatchesExtensions(string fileName, List<string>? extensions)
    {
        if (extensions is null || extensions.Count == 0)
        {
            return false;
        }

        var ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        if (ext.Length == 0)
        {
            return false;
        }

        return extensions.Any(configured =>
            string.Equals(configured.Trim().TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase));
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

        var locale = Localization.Shared;
        NavAll.Content = locale.Get("category.all");
        NavUnfinished.Content = locale.Get("category.unfinished");
        NavFinished.Content = locale.Get("category.finished");
        NavQueues.Content = locale.Get("category.queues");

        NavGeneral.Content = locale.Get("category.general");
        NavCompressed.Content = locale.Get("category.compressed");
        NavDocuments.Content = locale.Get("category.documents");
        NavMusic.Content = locale.Get("category.music");
        NavPrograms.Content = locale.Get("category.programs");
        NavVideo.Content = locale.Get("category.video");
        NavTorrents.Content = locale.Get("category.torrents");

        // 计数走 InfoBadge（右侧胶囊），不再拼进标题 —— 原来「全部下载  ·  6」里的
        // 圆点会被当成分隔符，看不出那是数量。
        SetBadge(BadgeAll, _allRows.Count);
        SetBadge(BadgeUnfinished, unfinished);
        SetBadge(BadgeFinished, finished);
        SetBadge(BadgeQueues, queues);
        SetBadge(BadgeGeneral, CountCategory("general"));
        SetBadge(BadgeCompressed, CountCategory("compressed"));
        SetBadge(BadgeDocuments, CountCategory("documents"));
        SetBadge(BadgeMusic, CountCategory("music"));
        SetBadge(BadgePrograms, CountCategory("programs"));
        SetBadge(BadgeVideo, CountCategory("video"));
        SetBadge(BadgeTorrents, CountCategory("torrents"));

        var active = Count(t => t.State == DownloadState.Downloading);
        PaneSubtitle.Text = _allRows.Count == 0
            ? "本机引擎 · 实时更新"
            : $"{_allRows.Count} 个任务 · {active} 个下载中";

        RefreshCustomNavItems();
        RefreshQueueNavItems();
    }

    /// <summary>把计数写进 InfoBadge；为 0 时整个隐藏，避免一排「0」。</summary>
    private static void SetBadge(NavigationViewItem item, int count)
    {
        if (item.InfoBadge is not InfoBadge badge)
        {
            badge = new InfoBadge();
            item.InfoBadge = badge;
        }

        badge.Value = count;
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetBadge(InfoBadge badge, int count)
    {
        badge.Value = count;
        badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------
    // C3：队列子节点 —— 与 macOS MDMCategoryTreeView 一致，仅选中「队列」时展开，
    // 点击子节点按队列名过滤；tag 用 "queue:<名称>" 与自定义分类的 "custom:" 区分。
    // ------------------------------------------------------------------

    private void RefreshQueueNavItems()
    {
        var expanded = string.Equals(_category, "queues", StringComparison.Ordinal)
                       || _category.StartsWith("queue:", StringComparison.Ordinal);
        // G05：按父子关系展平，父在子前；深度决定缩进，父队列即使没有任务也显示。
        var tree = _manager?.GetQueueTree() ?? Array.Empty<(string Name, int Depth)>();
        var entries = tree.Where(entry => !string.IsNullOrWhiteSpace(entry.Name)).ToList();
        var signature = (expanded ? "1|" : "0|") +
                        string.Join("\n", entries.Select(entry => $"{entry.Depth}|{entry.Name}"));

        if (!string.Equals(signature, _queueNavSignature, StringComparison.Ordinal))
        {
            RebuildQueueNavItems(expanded ? entries : new List<(string Name, int Depth)>());
            _queueNavSignature = signature;
        }

        foreach (var (name, item) in _queueNavItems)
        {
            var count = _allRows.Count(row => string.Equals(row.Snapshot.Queue, name,
                StringComparison.OrdinalIgnoreCase));
            var depth = _queueNavDepth.TryGetValue(name, out var value) ? value : 0;
            item.Content = QueueNavLabel(name, depth);
            SetBadge(item, count);
        }
    }

    /// <summary>G05：子队列在导航里缩进显示；父队列加前缀区分分组。</summary>
    private static string QueueNavLabel(string name, int depth)
        => depth <= 0 ? name : $"{new string(' ', depth * 2)}{name}";

    private void RebuildQueueNavItems(IReadOnlyList<(string Name, int Depth)> entries)
    {
        foreach (var item in _queueNavItems.Values)
        {
            NavView.MenuItems.Remove(item);
        }

        _queueNavItems.Clear();

        // 队列子节点插在「队列」根节点之后。
        var insertIndex = NavView.MenuItems.IndexOf(NavQueues);
        insertIndex = insertIndex >= 0 ? insertIndex + 1 : NavView.MenuItems.Count;
        var minHeight = ThemeManager.GetMetric(RootLayout, ThemeManager.NavItemHeightKey,
            ThemeManager.NavItemHeightBase);

        foreach (var (name, depth) in entries)
        {
            var nav = new NavigationViewItem
            {
                Content = QueueNavLabel(name, depth),
                Tag = "queue:" + name,
                MinHeight = minHeight,
                Style = (Style)Application.Current.Resources["SiphonNavItemStyle"]
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                nav, depth > 0 ? $"队列 {name}（第 {depth + 1} 层）" : $"队列 {name}");
            // G05：子队列用「文件夹」字形，和顶层队列区分开。
            nav.Icon = new FontIcon { Glyph = depth > 0 ? "\uE8B7" : GlyphMap.ForCategory("queue") };
            NavView.MenuItems.Insert(insertIndex++, nav);
            _queueNavItems[name] = nav;
            _queueNavDepth[name] = depth;
        }

        // 选中的队列子节点已消失时回到「队列」根节点。
        if (_category.StartsWith("queue:", StringComparison.Ordinal) &&
            !_queueNavItems.ContainsKey(_category["queue:".Length..]))
        {
            _category = "queues";
            NavView.SelectedItem = NavQueues;
        }
    }

    // ------------------------------------------------------------------
    // A4：自定义分类导航节点（写于 Options，导航侧按配置动态生成 + 计数）
    // ------------------------------------------------------------------

    private void RefreshCustomNavItems()
    {
        var categories = _manager?.Config.CustomCategories;
        var signature = categories is null || categories.Count == 0
            ? ""
            : string.Join("\n", categories.Keys.OrderBy(key => key, StringComparer.Ordinal)
                .Select(key => key + "=" + string.Join(",", categories[key])));

        if (!string.Equals(signature, _customCategorySignature, StringComparison.Ordinal))
        {
            RebuildCustomNavItems(categories);
            _customCategorySignature = signature;
        }

        foreach (var (name, item) in _customNavItems)
        {
            var count = _allRows.Count(row => MatchesExtensions(row.Snapshot.Name,
                categories is not null && categories.TryGetValue(name, out var list) ? list : null));
            item.Content = name;
            SetBadge(item, count);
        }
    }

    private void RebuildCustomNavItems(Dictionary<string, List<string>>? categories)
    {
        var insertIndex = NavView.MenuItems.IndexOf(NavTorrents);
        insertIndex = insertIndex >= 0 ? insertIndex + 1 : NavView.MenuItems.Count;

        foreach (var item in _customNavItems.Values)
        {
            NavView.MenuItems.Remove(item);
        }

        _customNavItems.Clear();

        if (categories is null || categories.Count == 0)
        {
            // 当前选中的自定义分类被删除时回到「全部」。
            if (_category.StartsWith("custom:", StringComparison.Ordinal))
            {
                _category = "all";
                NavView.SelectedItem = NavAll;
            }

            return;
        }

        var minHeight = ThemeManager.GetMetric(RootLayout, ThemeManager.NavItemHeightKey,
            ThemeManager.NavItemHeightBase);
        foreach (var name in categories.Keys.OrderBy(key => key, StringComparer.CurrentCulture))
        {
            var nav = new NavigationViewItem
            {
                Content = name,
                Tag = "custom:" + name,
                MinHeight = minHeight,
                Style = (Style)Application.Current.Resources["SiphonNavItemStyle"]
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(nav, $"分类 {name}");
            nav.Icon = new FontIcon { Glyph = GlyphMap.ForCategory(name) };
            NavView.MenuItems.Insert(insertIndex++, nav);
            _customNavItems[name] = nav;
        }
    }

    /// <summary>E6：应用当前语言与 RTL 方向，语言切换时由 Localization.Changed 触发。</summary>
    public void ApplyLocale()
    {
        var locale = Localization.Shared;
        RootLayout.FlowDirection = locale.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        UpdateNavCounts();
    }

    private void OnLocaleChanged(object? sender, EventArgs e)
    {
        if (DispatcherQueue?.HasThreadAccess == true)
        {
            ApplyLocale();
        }
        else
        {
            DispatcherQueue?.TryEnqueue(ApplyLocale);
        }
    }

    // ── 左右面板折叠 ────────────────────────────────────────────────────────

    /// <summary>详情检查器是否展开；折叠后列宽收到 44 DIP 竖条。</summary>
    private bool _detailPaneOpen = true;

    /// <summary>用户期望的详情栏开合（写进 config）；自适应只在这个基础上临时收放。</summary>
    private bool _detailUserOpen = true;

    /// <summary>用户手动切换过详情栏后，本次会话不再自动干预。</summary>
    private bool _detailAuto = true;

    private const double DetailPaneExpandedWidth = 300;
    private const double DetailPaneRailWidth = 44;

    /// <summary>窗口至少这么宽（DIP）才在选中任务时自动展开详情栏。</summary>
    private const double DetailAutoOpenWidth = 1440;

    /// <summary>
    /// 主窗口默认尺寸（DIP）。原来是工作区的 92%×90%，在 2560×1600 这类屏幕上
    /// 接近满屏，任务只有几行时下半屏全是空白。1280×800 够放 14 列表格，也不会撑满。
    /// </summary>
    private const int DefaultWindowWidthDips = 1280;

    private const int DefaultWindowHeightDips = 800;

    /// <summary>窗口最小尺寸（DIP）：再窄导航与详情栏就会把表格挤到没法用。</summary>
    private const int MinWindowWidthDips = 980;

    private const int MinWindowHeightDips = 620;

    private void ToggleNavPane_Click(object sender, RoutedEventArgs e)
        => NavView.IsPaneOpen = !NavView.IsPaneOpen;

    private void ToggleNavPaneAccelerator_Invoked(KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
    }

    /// <summary>导航栏开合（汉堡按钮、Ctrl+B、菜单勾选都汇总到这里）→ 回写配置。</summary>
    private void NavView_PaneToggled(NavigationView sender, object args)
    {
        ToggleNavPaneItem.IsChecked = sender.IsPaneOpen;
        SavePaneState();
    }

    private void ToggleDetailPane_Click(object sender, RoutedEventArgs e)
        => ToggleDetailPane();

    private void ToggleDetailPaneAccelerator_Invoked(KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ToggleDetailPane();
    }

    /// <summary>用户手动切换详情栏：之后不再自适应，按用户的选择固定。</summary>
    private void ToggleDetailPane()
    {
        _detailAuto = false;
        _detailUserOpen = !_detailPaneOpen;
        SetDetailPaneOpen(_detailUserOpen);
    }

    private void SetDetailPaneOpen(bool open, bool persist = true)
    {
        _detailPaneOpen = open;
        DetailColumn.Width = new GridLength(open ? DetailPaneExpandedWidth : DetailPaneRailWidth);
        DetailFull.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DetailRail.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        ToggleDetailPaneItem.IsChecked = open;
        if (persist)
        {
            SavePaneState();
        }
    }

    /// <summary>
    /// 自适应：没有选中任务时详情栏只显示「未选择任务」占位，右侧一整列 300 DIP 都是空的；
    /// 窗口不够宽时展开详情还会把 14 列表格挤到只剩一半列宽。
    /// 所以只有「选中了任务 + 窗口够宽」才展开，其余情况收成竖条；用户手动切换过则不干预。
    /// </summary>
    private void ApplyDetailPaneAuto(bool force = false)
    {
        if (!_detailAuto || _manager is null)
        {
            return;
        }

        var wideEnough = RootLayout.ActualWidth <= 0 || RootLayout.ActualWidth >= DetailAutoOpenWidth;
        var desired = _detailUserOpen && _selected is not null && wideEnough;
        if (force || desired != _detailPaneOpen)
        {
            SetDetailPaneOpen(desired, persist: false);
        }
    }

    /// <summary>两个面板的开合状态都存进 config.json，重启后保持。</summary>
    private void SavePaneState()
    {
        if (_manager is null)
        {
            return;
        }

        _manager.Config.NavPaneOpen = NavView.IsPaneOpen;
        // 存用户期望值而不是自适应后的临时状态，否则「未选中时自动收起」会被记成用户偏好。
        _manager.Config.DetailPaneOpen = _detailUserOpen;
        _manager.Config.Save();
    }

    private void ApplyPaneState()
    {
        if (_manager is null)
        {
            return;
        }

        NavView.IsPaneOpen = _manager.Config.NavPaneOpen;
        ToggleNavPaneItem.IsChecked = NavView.IsPaneOpen;
        _detailUserOpen = _manager.Config.DetailPaneOpen;
        _detailAuto = true;
        ApplyDetailPaneAuto(force: true);
    }

    private void UpdateDetail()
    {
        ApplyDetailPaneAuto();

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
        // Speed 与 EtaSeconds 都来自 Core 的 EWMA 估计器：这里直接展示，不再用瞬时速度重算。
        DetailEta.Text = FormatEta(task.EtaSeconds);
        DetailAverage.Text = task.Speed > 0
            ? TaskNaming.FormatBytes((long)task.Speed) + "/s · 平滑" : "—";
        DetailQueue.Text = task.Queue;
        DetailAdded.Text = task.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        DetailSaveTo.Text = Path.GetDirectoryName(task.Destination) ?? "—";
        RenderSegmentMap(task);

        var segmentNote = SegmentCard.Visibility == Visibility.Visible
            ? $" · {SegmentCountText.Text}" : "";
        DetailHint.Text = task.State == DownloadState.Error && !string.IsNullOrWhiteSpace(task.Error)
            ? $"错误：{task.Error}"
            : $"引擎：{task.Engine ?? "待启动"}{segmentNote} · {TaskNaming.FormatBytes(task.Downloaded)}";

        // A6：详情页加载本地文件缩略图（失败时保留扩展名图标）；先复位避免显示上一任务的旧图。
        DetailThumb.Source = null;
        DetailThumb.Visibility = Visibility.Collapsed;
        DetailGlyph.Visibility = Visibility.Visible;
        _ = LoadDetailThumbnailAsync(task.Destination);
    }

    private static string FormatEta(double? seconds)
    {
        if (seconds is null or <= 0 || double.IsNaN(seconds.Value) || double.IsInfinity(seconds.Value))
        {
            return "—";
        }

        var span = TimeSpan.FromSeconds(Math.Ceiling(seconds.Value));
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        }

        return span.TotalMinutes >= 1 ? $"{span.Minutes}m {span.Seconds}s" : $"{span.Seconds}s";
    }

    /// <summary>
    /// 分段图（借鉴 AB Download Manager 的分块进度视图）：每格宽度按该段字节区间长度比例
    /// 分配，填充比例按已落盘 cursor 计算。work-stealing 抢占后会多出格子，因此这里每次
    /// 都按 Core 发布的最新切片重建，能直接看到"慢段被拆分"的过程。
    /// </summary>
    private void RenderSegmentMap(DownloadTask task)
    {
        SegmentMap.ColumnDefinitions.Clear();
        SegmentMap.Children.Clear();

        var snapshot = SegmentTelemetry.Find(task.Source, task.Destination);
        var estimated = false;
        if (snapshot is null && task.Total > 0 && task.State == DownloadState.Complete
            && string.Equals(task.Engine, "segment-http", StringComparison.OrdinalIgnoreCase))
        {
            // 重启后实时分段数据不在内存里了，用同一套 SegmentAdvisor 策略补一份估算视图。
            snapshot = SegmentTelemetry.Estimate(task.Source, task.Destination, task.Total);
            estimated = true;
        }

        if (snapshot is null || snapshot.Total <= 0)
        {
            SegmentCard.Visibility = Visibility.Collapsed;
            return;
        }

        SegmentCard.Visibility = Visibility.Visible;
        var slices = snapshot.Slices.Count > 0
            ? snapshot.Slices
            : EmptySlices(snapshot.Total, snapshot.PlannedSegments);

        var trackBrush = (Brush)Application.Current.Resources["SiphonDividerBrush"];
        var activeBrush = (Brush)Application.Current.Resources["SiphonAccentBrush"];
        var doneBrush = (Brush)Application.Current.Resources["SiphonSuccessBrush"];

        var completed = 0;
        var running = 0;
        var index = 0;
        foreach (var slice in slices)
        {
            var length = Math.Max(1d, slice.End - slice.Start + 1d);
            var ratio = Math.Clamp((slice.Cursor - slice.Start) / length, 0d, 1d);
            if (ratio >= 1d)
            {
                completed++;
            }
            else if (ratio > 0d)
            {
                running++;
            }

            SegmentMap.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(length, GridUnitType.Star)
            });

            var inner = new Grid();
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d - ratio, GridUnitType.Star) });
            var fill = new Border
            {
                Background = ratio >= 1d ? doneBrush : activeBrush,
                CornerRadius = new CornerRadius(2)
            };
            Grid.SetColumn(fill, 0);
            inner.Children.Add(fill);

            var track = new Border
            {
                Margin = new Thickness(1, 0, 1, 0),
                CornerRadius = new CornerRadius(3),
                Background = trackBrush,
                Child = inner
            };
            ToolTipService.SetToolTip(track,
                $"段 {index + 1}：{TaskNaming.FormatBytes(slice.Start)}–{TaskNaming.FormatBytes(slice.End)} · {ratio:P0}");
            Grid.SetColumn(track, index++);
            SegmentMap.Children.Add(track);
        }

        var mode = snapshot.Adaptive ? "自适应" : "手动";
        var parts = new List<string> { $"{slices.Count} 段", mode + "分段" };
        if (snapshot.Completed)
        {
            parts.Add("已完成");
        }
        else
        {
            parts.Add($"{completed} 段完成");
            if (running > 0)
            {
                parts.Add($"{running} 段传输中");
            }
        }

        if (estimated)
        {
            parts.Add("策略估算");
        }

        SegmentCountText.Text = string.Join(" · ", parts);
        var reason = string.IsNullOrWhiteSpace(snapshot.Reason)
            ? "按文件大小、CPU 核数与历史吞吐自动决定段数。"
            : $"分段依据：{snapshot.Reason}";
        SegmentReason.Text = estimated
            ? $"{reason}（重启后实时分段数据已清空，此处按当前策略估算）"
            : reason;
    }

    /// <summary>引擎刚下发计划、还没有切片时，用均匀空段占位，避免卡片闪一下空白。</summary>
    private static IReadOnlyList<SegmentSlice> EmptySlices(long total, int count)
    {
        var n = Math.Clamp(count, 1, 64);
        var chunk = total / n;
        var slices = new List<SegmentSlice>(n);
        long cursor = 0;
        for (var i = 0; i < n; i++)
        {
            var end = i == n - 1 ? total - 1 : Math.Min(cursor + chunk - 1, total - 1);
            if (end < cursor)
            {
                break;
            }

            slices.Add(new SegmentSlice(cursor, end, cursor));
            cursor = end + 1;
        }

        return slices;
    }

    private async Task LoadDetailThumbnailAsync(string path)
    {
        var pixels = await ThumbnailFactory.GetThumbnailPixelsAsync(path);
        ImageSource? image = null;
        if (pixels is not null)
        {
            // WriteableBitmap 有线程亲和性；GetThumbnailPixelsAsync 的续体已在 UI 线程。
            image = ThumbnailFactory.ToImageSource(pixels);
        }

        if (_closed)
        {
            return;
        }

        void Apply()
        {
            // 选择已经切换到其他任务时丢弃过期的缩略图。
            if (_selected is null || !string.Equals(_selected.Snapshot.Destination, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            DetailThumb.Source = image;
            DetailThumb.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
            DetailGlyph.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Apply);
        }
    }

    private void UpdateStatusBar()
    {
        int active;
        int waiting;
        double speed;

        if (_manager is null)
        {
            active = _allRows.Count(row => row.Snapshot.State == DownloadState.Downloading);
            waiting = _allRows.Count(row => row.Snapshot.State is DownloadState.Queued or DownloadState.Stopped);
            speed = _allRows.Where(row => row.Snapshot.State == DownloadState.Downloading)
                .Sum(row => row.Snapshot.Speed);
        }
        else
        {
            (active, speed, waiting) = _manager.GetTotals();
        }

        StatusActive.Text = $"{active} 个下载中";
        StatusSpeed.Text = $"{speed / (1024d * 1024d):0.0} MB/s";
        StatusQueued.Text = $"{waiting} 个等待";
        _lastSpeed = speed;

        var queues = _allRows.Select(row => row.Snapshot.Queue)
            .Where(queue => !string.IsNullOrWhiteSpace(queue))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        StatusQueues.Text = $"{queues} 个队列";

        StatusDisk.Text = FreeSpaceText();
        StatusNet.Text = NetworkInterface.GetIsNetworkAvailable()
            ? "网络正常"
            : "网络离线";

        // C11：有活动下载时阻止系统自动休眠。
        SystemIntegration.KeepAwake(active > 0);
        UpdateSpeedLimitButton();
    }

    /// <summary>状态栏限速档位显示：直接读 Core 的生效值，与设置窗口保持一致。</summary>
    private void UpdateSpeedLimitButton()
    {
        if (_manager is null)
        {
            return;
        }

        var limit = _manager.Config.SpeedLimit;
        var bytes = SiphonConfig.ParseSpeedLimit(limit);
        SpeedLimitButton.Content = bytes > 0
            ? $"限速 {TaskNaming.FormatBytes(bytes)}/s" : "不限速";
        ToolTipService.SetToolTip(SpeedLimitButton, bytes > 0
            ? $"当前全局限速 {TaskNaming.FormatBytes(bytes)}/s，点击切换档位"
            : "当前不限速，点击设置全局限速");
    }

    private void SpeedLimitPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || sender is not MenuFlyoutItem item)
        {
            return;
        }

        var value = item.Tag as string ?? "";
        _manager.SetSpeedLimit(value);
        UpdateSpeedLimitButton();
        CommandHint.Text = value.Length == 0 ? "已取消全局限速" : $"全局限速已设为 {value}/s";
    }

    private async void SpeedLimitCustom_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var box = new TextBox
        {
            Text = _manager.Config.SpeedLimit,
            PlaceholderText = "例如 2M、512K；留空表示不限速"
        };
        var dialog = new ContentDialog
        {
            Title = "自定义全局限速",
            Content = box,
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        var value = box.Text.Trim();
        _manager.SetSpeedLimit(value);
        UpdateSpeedLimitButton();
        CommandHint.Text = value.Length == 0 ? "已取消全局限速" : $"全局限速已设为 {value}/s";
    }

    /// <summary>
    /// C14：断网时自动暂停正在下载的任务；网络恢复后只继续此前被自动暂停的任务。
    /// 事件来自后台线程，必须封送到 UI 线程再操作调度器。
    /// </summary>
    private void NetworkChange_NetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_manager is null)
            {
                return;
            }

            if (!e.IsAvailable)
            {
                if (_networkOffline)
                {
                    return;
                }

                _networkOffline = true;
                _networkPaused.Clear();
                foreach (var task in _manager.GetSnapshot())
                {
                    if (task.State == DownloadState.Downloading)
                    {
                        _networkPaused.Add(task.Id);
                    }
                }

                if (_networkPaused.Count > 0)
                {
                    _manager.PauseAll();
                    CommandHint.Text = $"网络已断开：已自动暂停 {_networkPaused.Count} 个任务";
                    SiphonLog.Warn($"网络断开，自动暂停 {_networkPaused.Count} 个任务");
                }

                return;
            }

            if (!_networkOffline)
            {
                return;
            }

            _networkOffline = false;
            if (_networkPaused.Count == 0)
            {
                CommandHint.Text = "网络已恢复";
                return;
            }

            var resumed = 0;
            foreach (var id in _networkPaused)
            {
                _manager.Resume(id);
                resumed++;
            }

            _networkPaused.Clear();
            CommandHint.Text = $"网络已恢复：继续 {resumed} 个任务";
            SiphonLog.Info($"网络恢复，继续 {resumed} 个任务");
        });
    }

    /// <summary>默认下载目录所在磁盘的剩余空间；取不到时显示占位符。</summary>
    private static string FreeSpaceText()
    {
        try
        {
            var root = Path.GetPathRoot(SiphonPaths.DefaultDownloadDirectory);
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    return $"磁盘 {TaskNaming.FormatBytes(drive.AvailableFreeSpace)} 可用";
                }
            }
        }
        catch
        {
            // 磁盘信息不可用时退回占位符。
        }

        return "磁盘 —";
    }

    private void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item || item.Tag is not string tag)
        {
            return;
        }

        ApplyTheme(tag switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        });
    }

    /// <summary>主题切换：主窗口与选项窗口共用；写入 config 并在重启后恢复。</summary>
    private void ApplyTheme(ElementTheme theme)
    {
        var mode = theme switch
        {
            ElementTheme.Light => "light",
            ElementTheme.Dark => "dark",
            _ => "system"
        };

        // SetTheme 会触发 ThemeChanged，由统一订阅封送到 UI 线程应用。
        _manager?.SetTheme(_manager.Config.ThemeId, mode, _manager.Config.UiScale);
    }

    /// <summary>Options 页回调：同时应用配色、组合缩放（UiScale × 动态字号）与行高 Metrics。</summary>
    private void ApplyThemeSelection(string themeId, string mode, double scale)
    {
        // E10：动态字号与界面缩放相乘，收敛到 1.0–2.0（与设置窗口共用同一算法）。
        var combined = AccessibilityFont.Combine(scale);
        ThemeManager.Apply(RootLayout, themeId, mode, combined);
        ApplyTitleBarColors(ThemeManager.ResolveDark(RootLayout, mode));
        ThemeLabel.Text = $"{ThemeManager.Find(themeId).DisplayName} · " + (mode switch
        {
            "light" => "浅色",
            "dark" => "深色",
            _ => "跟随系统"
        });

        ApplyMetricsToControls();
    }

    /// <summary>E5：把行高 Metrics 应用到主导航项与任务列表行容器。</summary>
    private void ApplyMetricsToControls()
    {
        var navHeight = ThemeManager.GetMetric(RootLayout, ThemeManager.NavItemHeightKey,
            ThemeManager.NavItemHeightBase);
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            item.MinHeight = navHeight;
        }

        foreach (var item in _customNavItems.Values)
        {
            item.MinHeight = navHeight;
        }

        // 行容器 MinHeight 驱动整行高度（行模板改为 MinHeight，不写死 38）。
        var rowHeight = ThemeManager.GetMetric(RootLayout, ThemeManager.RowHeightKey,
            ThemeManager.RowHeightBase);
        var rowStyle = new Style(typeof(ListViewItem))
        {
            BasedOn = (Style)Application.Current.Resources["SiphonRowItemStyle"]
        };
        rowStyle.Setters.Add(new Microsoft.UI.Xaml.Setter(ListViewItem.MinHeightProperty, rowHeight));
        TaskList.ItemContainerStyle = rowStyle;
    }

    /// <summary>E8：主导航字形统一由 GlyphMap 提供（自定义分类节点在重建时设置）。</summary>
    private void ApplyGlyphs()
    {
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            item.Icon = new FontIcon { Glyph = GlyphMap.ForCategory(item.Tag as string) };
        }
    }

    // ------------------------------------------------------------------
    // E10：动态字号变化 → 重新应用组合缩放
    // ------------------------------------------------------------------

    private void OnAccessibilityFontChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _manager is null)
            {
                return;
            }

            ApplyThemeSelection(_manager.Config.ThemeId, _manager.Config.ThemeMode,
                _manager.Config.UiScale);
        });
    }

    // ------------------------------------------------------------------
    // C13：后台剪贴板监听（DispatcherTimer 1.5 秒轮询）
    // ------------------------------------------------------------------

    private void EnsureClipboardMonitor(bool enabled)
    {
        if (enabled)
        {
            if (_clipboardTimer is null)
            {
                _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                _clipboardTimer.Tick += ClipboardTimer_Tick;
            }

            // 启动时先清空上次内容，让当前剪贴板参与一次比对而不是立即触发。
            _lastClipboardText = "";
            _clipboardTimer.Start();
        }
        else
        {
            _clipboardTimer?.Stop();
        }
    }

    private async void ClipboardTimer_Tick(object? sender, object e)
    {
        if (_closed || _manager is null || _clipboardTimer is null || !_clipboardTimer.IsEnabled)
        {
            return;
        }

        var text = await ReadClipboardTextAsync();
        if (_closed || string.Equals(text, _lastClipboardText, StringComparison.Ordinal))
        {
            return;
        }

        _lastClipboardText = text;
        var links = ExtractLinks(text);
        if (links.Count == 0)
        {
            return;
        }

        if (_manager.Config.ClipboardAutoAdd)
        {
            AddLinks(links, "剪贴板自动添加");
        }
        else
        {
            _tray?.ShowNotification("Siphon 剪贴板",
                links.Count == 1
                    ? "剪贴板发现 1 个可下载链接，可用 Link Grabber 导入"
                    : $"剪贴板发现 {links.Count} 个可下载链接，可用 Link Grabber 导入");
        }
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
        UpdateCommandState();
        UpdateBatchBar();
    }

    /// <summary>
    /// 当前选中的任务行。改成多选后，工具栏、右键菜单与批量条都走这一份选中集合，
    /// 不会出现「列表高亮了三行、动作只作用于一行」的错位。
    /// </summary>
    private IReadOnlyList<TaskRow> SelectedRows()
    {
        var rows = TaskList.SelectedItems.OfType<TaskRow>().ToList();
        if (rows.Count == 0 && _selected is not null)
        {
            rows.Add(_selected);
        }

        return rows;
    }

    /// <summary>借鉴 gopeed 的批量选择构建器：选中 2 项以上才浮出批量条，不占常驻高度。</summary>
    private void UpdateBatchBar()
    {
        var count = TaskList.SelectedItems.Count;
        BatchBar.Visibility = count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        BatchCount.Text = $"已选 {count} 项";
    }

    /// <summary>
    /// 行右键菜单（借鉴 AB Download Manager / Motrix 的上下文操作）：右键未选中的行时
    /// 先把它切成唯一选中项，避免「右键 A、动作却落在 B」的多选陷阱；
    /// 已经多选时保留整个集合，菜单动作批量生效。
    /// </summary>
    private void TaskList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var node = e.OriginalSource as DependencyObject;
        while (node is not null && node is not ListViewItem)
        {
            node = VisualTreeHelper.GetParent(node);
        }

        if (node is ListViewItem { Content: TaskRow row } && !TaskList.SelectedItems.Contains(row))
        {
            TaskList.SelectedItem = row;
        }

        var menu = new MenuFlyout();
        menu.Items.Add(ActionItem("继续", "\uE768", ResumeSelected));
        menu.Items.Add(ActionItem("停止", "\uE769", StopSelected));
        menu.Items.Add(ActionItem("删除", "\uE74D", RemoveSelected));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ActionItem("复制下载地址", "\uE8C8", CopySelectedLink));
        menu.Items.Add(ActionItem("打开所在文件夹", "\uE838", OpenSelectedFolder));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ActionItem("全选", "\uE8B3", () => TaskList.SelectAll()));
        menu.Items.Add(ActionItem("取消选择", "\uE8E6", ClearSelection));

        menu.ShowAt(TaskList, e.GetPosition(TaskList));
        e.Handled = true;
    }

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

    private void ClearSelection()
    {
        TaskList.SelectedItem = null;
        _selected = null;
        UpdateDetail();
        UpdateCommandState();
        UpdateBatchBar();
    }

    private void CopySelectedLink()
    {
        var row = _selected;
        if (row is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        var package = new DataPackage();
        package.SetText(row.Snapshot.Source);
        Clipboard.SetContent(package);
        CommandHint.Text = $"已复制：{row.Snapshot.Source}";
    }

    /// <summary>
    /// 按当前选中集合与任务集合刷新工具栏按钮的可用状态。
    /// 之前这些按钮永远是启用的，点了只会往底部状态栏写一行 11px 灰字，
    /// 看起来就是「点了没反应」；把不可用的按钮直接置灰，用户一眼能看出为什么。
    /// </summary>
    private void UpdateCommandState()
    {
        if (_manager is null)
        {
            return;
        }

        var selected = SelectedRows();
        var rows = _rowMap.Values;

        ResumeButton.IsEnabled = selected.Any(row =>
            row.Status is DownloadState.Stopped or DownloadState.Error);
        StopButton.IsEnabled = selected.Any(row =>
            row.Status is DownloadState.Downloading or DownloadState.Queued);
        RemoveButton.IsEnabled = selected.Count > 0;

        StopAllButton.IsEnabled = rows.Any(row =>
            row.Status is DownloadState.Downloading or DownloadState.Queued);
        RemoveCompletedButton.IsEnabled = rows.Any(row => row.Status == DownloadState.Complete);

        var queueRunning = _manager.Config.QueueRunning;
        // 队列启停是一个切换按钮：运行中显示「停止队列」，已停止显示「启动队列」。
        QueueToggleIcon.Glyph = queueRunning ? "\uE769" : "\uE768";
        QueueToggleLabel.Text = queueRunning ? "停止队列" : "启动队列";
        ToolTipService.SetToolTip(QueueToggleButton, queueRunning
            ? "停止队列：暂停队列调度，已在下载的任务不受影响"
            : "启动队列：恢复队列调度，让排队中的任务开始下载");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(QueueToggleButton,
            queueRunning ? "停止队列" : "启动队列");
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
            CommandHint.Text = "没有可继续的任务";
            return;
        }

        foreach (var row in rows)
        {
            _manager.Resume(row.Id);
        }

        CommandHint.Text = rows.Count == 1
            ? $"继续：{rows[0].FileName}" : $"已继续 {rows.Count} 个任务";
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
            CommandHint.Text = "没有正在下载或排队的任务";
            return;
        }

        foreach (var row in rows)
        {
            _manager.Pause(row.Id);
        }

        CommandHint.Text = rows.Count == 1
            ? $"已停止：{rows[0].FileName}" : $"已停止 {rows.Count} 个任务";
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

    private void RemoveSelected()
    {
        if (IsTextInputFocused() || _manager is null)
        {
            return;
        }

        var rows = SelectedRows();
        if (rows.Count == 0)
        {
            CommandHint.Text = "请先选择一个任务";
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
            ? $"已从列表移除：{firstName}（已下载文件保留）"
            : $"已从列表移除 {ids.Count} 个任务（已下载文件保留）";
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
        UpdateCommandState();
    }

    private void StopQueue_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.StopQueue();
        CommandHint.Text = "队列已停止";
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
            CommandHint.Text = "队列已停止";
        }
        else
        {
            _manager.StartQueue();
            CommandHint.Text = "队列已启动";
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
            CommandHint.Text = "文件尚未下载完成或已被移动";
            return;
        }

        if (!ShellLauncher.OpenPath(path, out var error))
        {
            CommandHint.Text = $"无法打开文件：{error}";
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
            CommandHint.Text = $"无法打开文件夹：{error}";
        }
        else if (!string.IsNullOrEmpty(error))
        {
            CommandHint.Text = error;
        }
    }

    private async void OptionsButton_Click(object sender, RoutedEventArgs e)
    {
        await ShowOptionsDialogAsync();
    }

    private Task ShowOptionsDialogAsync(string? initialPage = null)
    {
        if (_manager is null)
        {
            CommandHint.Text = "引擎尚未就绪";
            return Task.CompletedTask;
        }

        // A9：独立 Options 窗口，14 个页面；主题回调与主窗口共用。
        var window = new OptionsWindow(_manager, ApplyThemeSelection, ApplyUiSettingsChanged, initialPage, this);
        window.Activate();
        return Task.CompletedTask;
    }

    /// <summary>Options 直接写 config 后的通知：刷新自定义分类导航与剪贴板监听开关。</summary>
    private void ApplyUiSettingsChanged()
    {
        if (_closed || _manager is null)
        {
            return;
        }

        RefreshCustomNavItems();
        EnsureClipboardMonitor(_manager.Config.ClipboardMonitorEnabled);
        ApplyFilter();
    }

    private void SchedulerButton_Click(object sender, RoutedEventArgs e)
    {
        _ = ShowOptionsDialogAsync("scheduler");
    }

    // ------------------------------------------------------------------
    // A7 菜单动作 / A10 对话框 / A14 拖放与剪贴板
    // ------------------------------------------------------------------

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

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "知道了",
            XamlRoot = RootLayout.XamlRoot
        };

        await dialog.ShowAsync();
    }

    private static async Task<string> ReadClipboardTextAsync()
    {
        try
        {
            var view = Clipboard.GetContent();
            return view.Contains(StandardDataFormats.Text) ? await view.GetTextAsync() : "";
        }
        catch
        {
            return "";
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

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            Header = "查找",
            Text = _query,
            PlaceholderText = "任务名或 URL 片段",
            Width = 440
        };

        var dialog = new ContentDialog
        {
            Title = "查找任务",
            Content = box,
            PrimaryButtonText = "查找",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        _query = box.Text.Trim();
        if (!string.Equals(SearchBox.Text, _query, StringComparison.Ordinal))
        {
            SearchBox.Text = _query;
        }

        ApplyFilter();
        CommandHint.Text = _query.Length == 0
            ? "已清除查找条件"
            : $"查找：{_query} · 匹配 {_visibleTasks.Count} 个任务";
    }

    private async void Recent_Click(object sender, RoutedEventArgs e)
    {
        var recent = _allRows
            .OrderByDescending(row => row.Snapshot.CreatedAt)
            .Take(30)
            .ToList();

        if (recent.Count == 0)
        {
            await ShowMessageAsync("最近任务", "当前没有任务记录。");
            return;
        }

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Height = 330 };
        foreach (var row in recent)
        {
            list.Items.Add($"{row.Snapshot.CreatedAt.ToLocalTime():MM-dd HH:mm} · {row.StatusText} · {row.FileName}");
        }

        list.SelectedIndex = 0;

        var dialog = new ContentDialog
        {
            Title = "最近任务",
            Content = list,
            PrimaryButtonText = "定位",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary
            || list.SelectedIndex < 0 || list.SelectedIndex >= recent.Count)
        {
            return;
        }

        var target = recent[list.SelectedIndex];
        if (!_visibleTasks.Contains(target))
        {
            _category = "all";
            NavView.SelectedItem = NavAll;
            _query = "";
            SearchBox.Text = "";
            ApplyFilter();
        }

        _selected = target;
        TaskList.SelectedItem = target;
        TaskList.ScrollIntoView(target);
        UpdateDetail();
        CommandHint.Text = $"已定位：{target.FileName}";
    }

    private static StackPanel CreateInfoList(IEnumerable<(string Label, string Value)> rows)
    {
        var panel = new StackPanel { Spacing = 6, Width = 580 };
        foreach (var (label, value) in rows)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var labelText = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Top
            };
            var valueText = new TextBlock
            {
                Text = string.IsNullOrEmpty(value) ? "—" : value,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(valueText, 1);
            grid.Children.Add(labelText);
            grid.Children.Add(valueText);
            panel.Children.Add(grid);
        }

        return panel;
    }

    private async void Properties_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        var task = _selected.Snapshot;
        var rows = new List<(string, string)>
        {
            ("任务 ID", task.Id.ToString()),
            ("文件名", task.Name),
            ("状态", _selected.StatusText),
            ("协议", task.Protocol),
            ("引擎", task.Engine ?? "待启动"),
            ("来源", task.Source),
            ("保存路径", task.Destination),
            ("已下载", $"{TaskNaming.FormatBytes(task.Downloaded)} / "
                        + (task.Total > 0 ? TaskNaming.FormatBytes(task.Total) : "未知")),
            ("队列", task.Queue),
            ("优先级", task.Priority.ToString()),
            ("冲突策略", task.ConflictPolicy),
            ("添加时间", task.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")),
            ("完成时间", task.CompletedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"),
            ("上次尝试", task.LastAttemptAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—"),
            ("校验和", task.Checksum ?? "—"),
            ("备注", task.Note ?? "—"),
            ("连接数 / 做种数", task.Peers.ToString()),
            ("aria2 GID", task.EngineGid ?? "—"),
            ("种子文件", task.TorrentFile ?? "—"),
            ("元链接文件", task.MetalinkFile ?? "—"),
            ("附加请求头", task.Headers.Count == 0 ? "—" : string.Join(", ", task.Headers.Keys)),
            ("代理", string.IsNullOrWhiteSpace(task.Proxy) ? "跟随全局" : task.Proxy!),
            ("错误", task.Error ?? "—")
        };

        // G14：单任务代理覆盖（原来只能在 CLI --proxy 或 REST /add 里设置）。
        var proxyBox = new TextBox
        {
            Header = "本任务代理（留空 = 跟随全局）",
            Text = task.Proxy ?? "",
            PlaceholderText = "http://127.0.0.1:7890 或 socks5://127.0.0.1:1080",
            Width = 460
        };
        var proxyHint = new TextBlock
        {
            Text = "格式：http(s)://host:port 或 socks5://host:port；可带 用户名:口令@。改成直连请填 direct。",
            FontSize = 11,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap
        };

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new ScrollViewer
        {
            Content = CreateInfoList(rows),
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        content.Children.Add(proxyBox);
        content.Children.Add(proxyHint);

        var dialog = new ContentDialog
        {
            Title = "任务属性",
            Content = content,
            PrimaryButtonText = "保存代理",
            CloseButtonText = "关闭",
            XamlRoot = RootLayout.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var error = _manager?.SetTaskProxy(task.Id, proxyBox.Text.Trim());
        if (error is not null)
        {
            CommandHint.Text = error;
            return;
        }

        var value = proxyBox.Text.Trim();
        CommandHint.Text = value.Length == 0
            ? "已恢复为跟随全局代理"
            : $"已设置本任务代理：{value}";
        RefreshFromStore();
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        var task = _selected.Snapshot;
        if (!File.Exists(task.Destination))
        {
            await ShowMessageAsync("校验文件哈希", "目标文件不存在，可能尚未完成或已被移动。");
            return;
        }

        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 4 };
        var status = new TextBlock { Text = "正在计算 MD5 / SHA-1 / SHA-256 / SHA-512…", FontSize = 11 };
        var md5 = new TextBox { Header = "MD5", IsReadOnly = true };
        var sha1 = new TextBox { Header = "SHA-1", IsReadOnly = true };
        var sha256 = new TextBox { Header = "SHA-256", IsReadOnly = true };
        var sha512 = new TextBox { Header = "SHA-512", IsReadOnly = true };
        var compare = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };

        var panel = new StackPanel { Spacing = 8, Width = 580 };
        panel.Children.Add(new TextBlock
        {
            Text = task.Destination,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Opacity = 0.7
        });
        panel.Children.Add(progress);
        panel.Children.Add(status);
        panel.Children.Add(md5);
        panel.Children.Add(sha1);
        panel.Children.Add(sha256);
        panel.Children.Add(sha512);
        panel.Children.Add(compare);

        var dialog = new ContentDialog
        {
            Title = "校验文件哈希",
            Content = panel,
            CloseButtonText = "关闭",
            XamlRoot = RootLayout.XamlRoot
        };

        var cts = new CancellationTokenSource();
        dialog.Closed += (_, _) => cts.Cancel();
        var token = cts.Token;
        var reporter = new Progress<double>(value => progress.Value = value);
        var path = task.Destination;
        var expected = task.Checksum;

        _ = Task.Run(() =>
        {
            try
            {
                var result = ComputeHashes(path, token, reporter);
                DispatcherQueue.TryEnqueue(() =>
                {
                    md5.Text = result.Md5;
                    sha1.Text = result.Sha1;
                    sha256.Text = result.Sha256;
                    sha512.Text = result.Sha512;
                    progress.Value = 100;
                    status.Text = $"计算完成 · {TaskNaming.FormatBytes(new FileInfo(path).Length)}";
                    compare.Text = CompareChecksum(expected, result);
                });
            }
            catch (OperationCanceledException)
            {
                // 对话框已关闭。
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() => status.Text = $"计算失败：{ex.Message}");
            }
        }, token);

        await dialog.ShowAsync();
    }

    private readonly record struct HashResult(string Md5, string Sha1, string Sha256, string Sha512);

    /// <summary>远程 ZIP 条目行（F5/F6）。</summary>
    private sealed record RemoteZipRow(string EntryPath, string Length, bool Supported)
    {
        public override string ToString() => $"{EntryPath}（{Length}）";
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

    private static HashResult ComputeHashes(string path, CancellationToken token, IProgress<double> progress)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 20, FileOptions.SequentialScan);

        var total = stream.Length;
        var buffer = new byte[1 << 20];
        long read = 0;
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            var span = buffer.AsSpan(0, count);
            md5.AppendData(span);
            sha1.AppendData(span);
            sha256.AppendData(span);
            sha512.AppendData(span);
            read += count;
            if (total > 0)
            {
                progress.Report(read * 100d / total);
            }
        }

        return new HashResult(
            Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha512.GetHashAndReset()).ToLowerInvariant());
    }

    private static string CompareChecksum(string? expected, HashResult result)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return "任务没有预设校验和；可复制上面的哈希值自行比对。";
        }

        var algorithm = "sha256";
        var value = expected.Trim();
        var colon = value.IndexOf(':');
        if (colon > 0)
        {
            algorithm = value[..colon].Trim().ToLowerInvariant();
            value = value[(colon + 1)..].Trim();
        }

        if (algorithm == "sha384")
        {
            return "预设校验和为 SHA-384，本对话框暂未计算该算法。";
        }

        var actual = algorithm switch
        {
            "md5" => result.Md5,
            "sha1" => result.Sha1,
            "sha512" => result.Sha512,
            _ => result.Sha256
        };

        return string.Equals(actual, value.Replace(" ", "").ToLowerInvariant(), StringComparison.Ordinal)
            ? $"与任务预设校验和一致（{algorithm.ToUpperInvariant()}）。"
            : $"与任务预设校验和不一致（{algorithm.ToUpperInvariant()}）。";
    }

    private async void Columns_Click(object sender, RoutedEventArgs e)
    {
        var checks = new List<CheckBox>();
        var panel = new StackPanel { Spacing = 4, Width = 420 };
        for (var index = 0; index < ColumnNames.Length; index++)
        {
            var box = new CheckBox
            {
                Content = ColumnNames[index],
                IsChecked = _columns.IsVisible(index),
                Tag = index
            };
            checks.Add(box);
            panel.Children.Add(box);
        }

        var reset = new Button { Content = "重置列布局", Margin = new Thickness(0, 8, 0, 0) };
        reset.Click += (_, _) =>
        {
            _columns.Reset();
            foreach (var box in checks)
            {
                box.IsChecked = true;
            }

            CommandHint.Text = "列宽、列序、显隐与排序已重置";
        };
        panel.Children.Add(reset);

        var dialog = new ContentDialog
        {
            Title = "列设置",
            Content = panel,
            PrimaryButtonText = "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootLayout.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        foreach (var box in checks)
        {
            if (box.Tag is int index)
            {
                _columns.SetVisible(index, box.IsChecked == true);
            }
        }

        CommandHint.Text = "列显示设置已保存";
    }

    private void QuickLook_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        var path = SiphonPaths.NormalizePath(_selected.Snapshot.Destination, "");
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            CommandHint.Text = "文件尚未下载完成或已被移动";
            return;
        }

        var preview = new PreviewWindow(this);
        preview.ShowFor(path);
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
                    CommandHint.Text = $"无法打开文件：{error}";
                }

                e.Handled = true;
                return;
            }
        }

        ProgressWindow_Click(this, new RoutedEventArgs());
        e.Handled = true;
    }

    /// <summary>
    /// G12：边下边看。起一个本地 HTTP 预览服务指向正在写入的 .siphon-part，
    /// 用浏览器播放（支持 Range，所以播放器可以边下边拖）。
    /// </summary>
    private async void StreamPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        var task = _selected.Snapshot;
        var part = task.Destination + NativeHttpEngine.PartSuffix;
        var path = File.Exists(part) ? part : task.Destination;
        if (!File.Exists(path))
        {
            CommandHint.Text = "还没有可预览的数据（任务未开始，或文件已被移动）";
            return;
        }

        try
        {
            // 分片文件扩展名不以媒体格式结尾，MIME 要按最终目标名推断，否则浏览器会当二进制下载。
            var mime = PreviewServer.InferMime(task.Destination);
            var server = await PreviewServer.StartForFileAsync(path, mime);
            _previewServers.Add(server);
            Process.Start(new ProcessStartInfo { FileName = server.BaseUri, UseShellExecute = true });
            CommandHint.Text = $"预览服务已启动：{server.BaseUri}（完成前播放的是已下载部分）";
        }
        catch (Exception ex)
        {
            CommandHint.Text = $"预览失败：{ex.Message}";
        }
    }

    /// <summary>G12：停止所有由本窗口启动的预览服务。</summary>
    private async void StopPreviews_Click(object sender, RoutedEventArgs e)
    {
        if (_previewServers.Count == 0)
        {
            CommandHint.Text = "当前没有运行中的预览服务";
            return;
        }

        var count = _previewServers.Count;
        foreach (var server in _previewServers)
        {
            try
            {
                await server.DisposeAsync();
            }
            catch
            {
                // 单个服务停止失败不影响其余。
            }
        }

        _previewServers.Clear();
        CommandHint.Text = $"已停止 {count} 个预览服务";
    }

    private void ProgressWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _selected is null)
        {
            CommandHint.Text = "请先选择一个任务";
            return;
        }

        ShowProgressWindow(_selected.Id);
    }

    /// <summary>
    /// B1：每任务独立进度窗口（Dictionary&lt;Guid, Window&gt;）。
    /// 同一任务复用已有窗口（切到该任务），不同任务各开各的；托盘/列表双击也走这里。
    /// </summary>
    private void ShowProgressWindow(Guid taskId)
    {
        if (_manager is null)
        {
            return;
        }

        if (_progressWindows.TryGetValue(taskId, out var existing))
        {
            existing.ShowFor(taskId);
            return;
        }

        var window = new TaskProgressWindow(_manager, taskId, this);
        window.Closed += (_, _) => _progressWindows.Remove(taskId);
        _progressWindows[taskId] = window;
        window.ShowFor(taskId);
    }

    private async void DeleteToRecycle_Click(object sender, RoutedEventArgs e)
    {
        if (IsTextInputFocused() || _manager is null || _selected is null)
        {
            if (_selected is null)
            {
                CommandHint.Text = "请先选择一个任务";
            }

            return;
        }

        var task = _selected.Snapshot;
        var partPath = task.Destination + NativeHttpEngine.PartSuffix;
        var fileExists = File.Exists(task.Destination) || Directory.Exists(task.Destination);
        var partExists = File.Exists(partPath);

        var dialog = new ContentDialog
        {
            Title = "删除任务并送入回收站",
            Content = $"将任务“{task.Name}”从列表移除，并把已下载内容送入回收站。\n\n"
                      + task.Destination
                      + (partExists ? $"\n{partPath}" : ""),
            PrimaryButtonText = "送入回收站",
            CloseButtonText = "取消",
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
            ? $"已送入回收站并从列表移除：{task.Name}"
            : $"{task.Name}：{failed} 个路径未能送入回收站";
    }

    private void MenuResumeAll_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        _manager.ResumeAll();
        CommandHint.Text = "已继续全部任务";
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
        CommandHint.Text = $"优先级：{item.Text} · {_selected.FileName}";
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => ExitFromTray();

    // P1：内置帮助文档（docs/*.md 离线渲染）。
    private void HelpDocs_Click(object sender, RoutedEventArgs e)
    {
        var window = new HelpWindow(this);
        window.Activate();
    }

    private async void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        const string body =
            "文件\n" +
            "  Ctrl+N            添加 URL\n" +
            "  Ctrl+O            添加种子 / 元链接\n" +
            "  Ctrl+V            从剪贴板添加\n" +
            "  Ctrl+Shift+O      设置\n" +
            "  Ctrl+Q            退出 Siphon\n\n" +
            "编辑\n" +
            "  Ctrl+F            查找任务\n" +
            "  Ctrl+Shift+L      Link Grabber\n" +
            "  Alt+Enter         任务属性\n" +
            "  Ctrl+Delete       从列表移除\n" +
            "  Shift+Delete      删除任务并送入回收站\n" +
            "  Ctrl+Shift+Delete 清理已完成任务\n\n" +
            "查看\n" +
            "  Ctrl+Y            Quick Look 预览\n" +
            "  Ctrl+D            任务进度窗口\n\n" +
            "任务\n" +
            "  Ctrl+R            继续\n" +
            "  Ctrl+P            停止\n" +
            "  Ctrl+Shift+R      继续全部\n" +
            "  Ctrl+Shift+P      停止全部\n" +
            "  Ctrl+E            启动队列\n" +
            "  Ctrl+Shift+E      停止队列\n\n" +
            "帮助\n" +
            "  F1                快捷键与菜单\n\n" +
            "提示：Delete / Ctrl+R 等快捷键在文本输入框获得焦点时会暂时让位给输入。\n" +
            "菜单依次为：文件、编辑、查看、任务、帮助。";

        var dialog = new ContentDialog
        {
            Title = "快捷键与菜单",
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = body,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12
                },
                MaxHeight = 480
            },
            CloseButtonText = "关闭",
            XamlRoot = RootLayout.XamlRoot
        };

        await dialog.ShowAsync();
    }

    private async void About_Click(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "1.0.0";
        var text = $"Siphon for Windows {version}\n\n"
                   + $"数据目录：{SiphonPaths.Root}\n"
                   + $"下载目录：{_manager?.Config.DownloadDirectory ?? SiphonPaths.DefaultDownloadDirectory}\n"
                   + $"aria2c：{SiphonPaths.FindAria2() ?? "未找到"}\n"
                   + $"本地接口：http://127.0.0.1:{_server?.Port ?? 17801}\n"
                   + $"MCP Server：http://127.0.0.1:{_mcp?.Port ?? 17802}/mcp\n"
                   + $"令牌文件：{SiphonPaths.TokenFile}\n\n"
                   + "P0 下载内核 + 产品壳层（五组菜单、20 个快捷键、任务进度窗口、\n"
                   + "属性/校验/列设置/最近任务/快捷键/Link Grabber 对话框、拖放与\n"
                   + "剪贴板导入、回收站删除、来源 ADS 标记）。";

        await ShowMessageAsync("关于 Siphon", text);
    }

    /// <summary>A8：点击完成气泡 → 打开最近完成文件所在目录；多个目录时逐个打开（上限 3 个）。</summary>
    private void RevealCompletedBatch()
    {
        if (_completedForReveal.Count == 0)
        {
            return;
        }

        var directories = _completedForReveal
            .Select(path => Path.GetDirectoryName(path) ?? path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        foreach (var directory in directories)
        {
            // 选中该目录里最近完成的第一个文件；没有具体文件时直接打开目录。
            var file = _completedForReveal.FirstOrDefault(path =>
                string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase));
            if (file is not null && Interop.ShellLauncher.RevealInExplorer(file, out _))
            {
                continue;
            }

            Interop.ShellLauncher.OpenPath(directory, out _);
        }

        CommandHint.Text = $"已在资源管理器中显示 {Math.Min(_completedForReveal.Count, 3)} 个完成的文件";
        _completedForReveal.Clear();
    }

    private void CreateTrayIcon()
    {
        try
        {
            _tray = new TrayIcon(
                showWindow: ShowFromTray,
                toggleWindow: ToggleFromTray,
                showPanel: ShowTrayPanel,
                pauseAll: () => _manager?.PauseAll(),
                resumeAll: () => _manager?.ResumeAll(),
                exit: ExitFromTray,
                isWindowVisible: () => !_hiddenToTray,
                isStartupEnabled: () => StartupRegistration.IsEnabled,
                toggleStartup: () =>
                {
                    var enable = !StartupRegistration.IsEnabled;
                    StartupRegistration.SetEnabled(enable);
                    CommandHint.Text = enable ? "已开启开机启动" : "已关闭开机启动";
                },
                getSpeedLimit: () => _manager?.Config.SpeedLimit ?? "",
                setSpeedLimit: limit =>
                {
                    _manager?.SetSpeedLimit(limit);
                    CommandHint.Text = string.IsNullOrEmpty(limit)
                        ? "已切换为不限速"
                        : $"已限速到 {(limit == "1M" ? "1 MB/s" : "256 KB/s")}";
                });
            _tray.Show();
            _tray.BalloonClicked += RevealCompletedBatch;
        }
        catch (Exception ex)
        {
            _tray?.Dispose();
            _tray = null;
            CommandHint.Text = $"托盘图标初始化失败：{ex.Message}";
        }
    }

    /// <summary>托盘左键：速览小窗（鼠标离开 4 秒或失焦后自动收起）。</summary>
    private void ShowTrayPanel() => ShowMiniWindow(peek: true);

    private void EnsureMiniWindow()
    {
        if (_mini is not null || _manager is null)
        {
            return;
        }

        var config = _manager.Config;
        _mini = new MiniWindow
        {
            OpenMainRequested = ShowFromTray,
            PauseRequested = id => _manager?.Pause(id),
            ResumeRequested = id => _manager?.Resume(id),
            PauseAllRequested = () => _manager?.PauseAll(),
            ResumeAllRequested = () => _manager?.ResumeAll(),
            RevealRequested = RevealTask,
            CopyLinkRequested = CopyTaskLink,
            AutoHideWhenIdle = config.MiniWindowAutoHide,
            PinnedChanged = pinned =>
            {
                if (_manager is null)
                {
                    return;
                }

                _manager.Config.MiniWindowPinned = pinned;
                _manager.Config.Save();
            },
            PlacementChanged = placement =>
            {
                if (_manager is null)
                {
                    return;
                }

                _manager.Config.MiniWindowX = placement.X;
                _manager.Config.MiniWindowY = placement.Y;
                _manager.Config.MiniWindowWidth = placement.Width;
                _manager.Config.MiniWindowHeight = placement.Height;
                _manager.Config.Save();
            }
        };

        _mini.SetPinned(config.MiniWindowPinned);
        if (config.MiniWindowWidth > 0 && config.MiniWindowHeight > 0)
        {
            _mini.ApplyPlacement(
                config.MiniWindowX, config.MiniWindowY,
                config.MiniWindowWidth, config.MiniWindowHeight);
        }

        _mini.Update(_manager.GetSnapshot());
    }

    /// <summary>打开下载小窗；peek=true 时是托盘速览，否则常驻。</summary>
    private void ShowMiniWindow(Guid? focus = null, bool peek = false, bool armAutoHide = false)
    {
        if (_manager is null)
        {
            return;
        }

        EnsureMiniWindow();
        if (_mini is null)
        {
            return;
        }

        _mini.AutoHideWhenIdle = _manager.Config.MiniWindowAutoHide;
        if (focus is { } id)
        {
            _mini.FocusTask(id);
        }

        _mini.Update(_manager.GetSnapshot());
        if (armAutoHide)
        {
            _mini.ArmAutoHide();
        }

        _mini.ShowMini(peek);

        if (_manager.Config.MiniWindowActivate && !peek)
        {
            ShowFromTray();
        }
    }

    private void ToggleMiniWindow()
    {
        if (_mini is { IsMiniVisible: true })
        {
            _mini.HideMini();
            return;
        }

        ShowMiniWindow();
    }

    private void MiniWindowButton_Click(object sender, RoutedEventArgs e) => ToggleMiniWindow();

    private void MiniWindowMenu_Click(object sender, RoutedEventArgs e) => ToggleMiniWindow();

    private void MiniWindowAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ToggleMiniWindow();
        args.Handled = true;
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
            CommandHint.Text = $"无法打开文件夹：{error}";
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
        CommandHint.Text = $"已复制：{task.Source}";
    }

    private const int WmCommand = 0x0111;

    /// <summary>接收任务栏缩略图工具栏按钮的点击。</summary>
    private bool OnWindowMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg != WmCommand || !TaskbarThumbBar.TryGetCommand(wParam, out var command))
        {
            return false;
        }

        switch (command)
        {
            case TaskbarThumbBar.CommandResumeAll:
                _manager?.ResumeAll();
                CommandHint.Text = "已继续全部任务";
                break;
            case TaskbarThumbBar.CommandPauseAll:
                _manager?.PauseAll();
                CommandHint.Text = "已暂停全部任务";
                break;
            case TaskbarThumbBar.CommandMini:
                ToggleMiniWindow();
                break;
        }

        return true;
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

        // 收起前记一次窗口矩形：之后可能直接退出进程，不再有别的时机可存。
        SaveWindowPlacement();

        _hiddenToTray = true;
        AppWindow.Hide();
    }

    /// <summary>
    /// 把窗口拉回前台。第二个实例转交命令行、或用户再次双击图标时调用：
    /// 关闭按钮只是收起到托盘，窗口可能是隐藏或最小化的，需要先恢复再激活。
    /// </summary>
    internal void BringToFront() => ShowFromTray();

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
            SaveWindowPlacement();
            return;
        }

        // 关闭按钮只收起窗口，下载与本地接口继续在后台运行；真正退出走托盘菜单。
        args.Cancel = true;
        HideToTray();
    }

    private async void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _closed = true;

        NetworkChange.NetworkAvailabilityChanged -= NetworkChange_NetworkAvailabilityChanged;
        Localization.Shared.Changed -= OnLocaleChanged;
        AccessibilityFont.Changed -= OnAccessibilityFontChanged;
        SystemIntegration.KeepAwake(false);

        // C13：窗口关闭即停止剪贴板轮询。
        _clipboardTimer?.Stop();
        _clipboardTimer = null;

        // 状态栏速率走势的采样计时器。
        _speedTimer?.Stop();
        _speedTimer = null;

        // A6：释放缩略图缓存。
        ThumbnailFactory.ClearCache();

        _tray?.Dispose();
        _tray = null;

        _hotkey?.Dispose();
        _hotkey = null;

        _mini?.Close();
        _mini = null;

        // B1：主窗口退出时关闭所有独立任务进度窗口。
        foreach (var progress in _progressWindows.Values.ToList())
        {
            progress.Close();
        }

        _progressWindows.Clear();

        _thumbBar?.Dispose();
        _thumbBar = null;

        _subclass?.Dispose();
        _subclass = null;

        _server?.Stop();
        _server?.Dispose();
        _server = null;

        _mcp?.Stop();
        _mcp?.Dispose();
        _mcp = null;

        _clickNLoad?.Stop();
        _clickNLoad?.Dispose();
        _clickNLoad = null;

        if (_manager is not null)
        {
            _manager.Changed -= Manager_Changed;
            await _manager.DisposeAsync();
            _manager = null;
        }
    }
}