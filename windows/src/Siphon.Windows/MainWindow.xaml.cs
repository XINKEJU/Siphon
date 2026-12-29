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
    private readonly ConflictQueue _conflictQueue = new();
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
    /// <summary>A4：Find Next 在可见任务中的上次命中索引。</summary>
    private int _findNextIndex = -1;
    /// <summary>A8：最近一批完成任务的落盘路径；点击托盘气泡时在资源管理器中显示。</summary>
    private readonly List<string> _completedForReveal = new();
    /// <summary>18 列的逻辑列名，供列设置对话框使用（14-17 为 A2 对齐 MDM 追加）。</summary>
    private static readonly string[] ColumnNames =
    {
        L10n.T("文件名"), L10n.T("队列"), L10n.T("大小"), L10n.T("状态"), L10n.T("剩余时间"), L10n.T("传输速率"), L10n.T("上次尝试"),
        L10n.T("描述"), L10n.T("添加时间"), L10n.T("来源"), L10n.T("连接"), L10n.T("分享率"), L10n.T("上传速率"), L10n.T("保存到"),
        L10n.T("序号"), L10n.T("下载用时"), L10n.T("平均速度"), L10n.T("种子数")
    };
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
            SiphonLog.Warn(L10n.T("全局热键未启用：{0}", error));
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

            // G13：bootstrap 清单后台刷新（TTL 1 天、经全局代理、失败静默，不阻塞启动）。
            _ = Task.Run(() => BootstrapLists.RefreshAsync(false, CancellationToken.None));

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
            CommandHint.Text = L10n.T("引擎初始化失败：{0}", ex.Message);
            return;
        }

        try
        {
            _server = new LoopbackApiServer(_manager);
            _server.Start();
            UiWatchdog.Current?.SetIpcStatus(L10n.T("本地接口 127.0.0.1:{0} 运行中", _server.Port));
            CommandHint.Text = L10n.T("本地接口就绪 · 127.0.0.1:{0}", _server.Port);
        }
        catch (Exception ex)
        {
            CommandHint.Text = L10n.T("本地接口启动失败（端口 17801 可能被占用）：{0}", ex.Message);
        }

        try
        {
            _mcp = new McpServer(_manager);
            _mcp.Start();
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("MCP Server 启动失败（端口 17802 可能被占用）"), ex);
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
                SiphonLog.Exception(L10n.T("Click'n'Load 启动失败（端口 9666 可能被占用）"), ex);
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

        StatusEngine.Text = L10n.T("Siphon {0} · 本机引擎", UpdateChecker.CurrentVersion);
        StartSpeedGraph();
    }
    private void Manager_Changed(object? sender, EventArgs e)
    {
        if (_closed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(RefreshFromStore);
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
                    CommandHint.Text = L10n.T("网络已断开：已自动暂停 {0} 个任务", _networkPaused.Count);
                    SiphonLog.Warn(L10n.T("网络断开，自动暂停 {0} 个任务", _networkPaused.Count));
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
                CommandHint.Text = L10n.T("网络已恢复");
                return;
            }

            var resumed = 0;
            foreach (var id in _networkPaused)
            {
                _manager.Resume(id);
                resumed++;
            }

            _networkPaused.Clear();
            CommandHint.Text = L10n.T("网络已恢复：继续 {0} 个任务", resumed);
            SiphonLog.Info(L10n.T("网络恢复，继续 {0} 个任务", resumed));
        });
    }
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
            AddLinks(links, L10n.T("剪贴板自动添加"));
        }
        else
        {
            _tray?.ShowNotification(L10n.T("Siphon 剪贴板"),
                links.Count == 1
                    ? L10n.T("剪贴板发现 1 个可下载链接，可用 Link Grabber 导入")
                    : L10n.T("剪贴板发现 {0} 个可下载链接，可用 Link Grabber 导入", links.Count));
        }
    }
    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = L10n.T("知道了"),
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