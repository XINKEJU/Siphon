using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Siphon.Core;
using Siphon.Windows.Interop;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;

namespace Siphon.Windows;

/// <summary>
/// 下载小窗（对齐 macOS 的 <c>DownloadPopupView</c> / <c>DownloadPopupController</c>）。
///
/// 与主窗口互不包含：只展示实时速度、总进度、焦点任务（含分段进度）与最近任务切换，
/// 底部提供暂停/继续、全部暂停/继续、文件夹、复制链接与主窗口入口。
///
/// 两种展示方式：
/// - 托盘速览（peek）：鼠标离开 4 秒或窗口失焦后自动收起，不抢焦点；
/// - 常驻小窗：新任务自动弹出或用户主动打开；未固定时，全部任务进入终态 4 秒后自动收起，
///   固定后一直置顶，直到用户按 Esc / 点关闭。
///
/// 焦点：显示时用 SWP_NOACTIVATE，不打断用户正在输入的浏览器；用户点进来后窗口可以
/// 成为前台（这样空格 / Esc 才有效），但它是工具窗（WS_EX_TOOLWINDOW），不占任务栏按钮、
/// 也不出现在 Alt+Tab 里。
/// </summary>
public sealed partial class MiniWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const int WmGetMinMaxInfo = 0x0024;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly ObservableCollection<MiniTaskItem> _recent = new();
    private readonly List<double> _speedSamples = new();
    private readonly DispatcherTimer _peekTimer;
    private readonly DispatcherTimer _idleTimer;
    private readonly DispatcherTimer _linkTimer;

    private IReadOnlyList<DownloadTask> _tasks = Array.Empty<DownloadTask>();
    private Guid? _focusId;
    private string _recentSignature = "\u0000";
    private bool _peek;
    private bool _autoHideArmed;
    private bool _hasPlacement;
    private bool _isVisible;
    private WindowSubclass? _subclass;

    public MiniWindow()
    {
        InitializeComponent();

        Title = L10n.T("Siphon 下载小窗");
        ConfigureWindow();
        RecentList.ItemsSource = _recent;

        _peekTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _peekTimer.Tick += (_, _) => HideMini();

        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _idleTimer.Tick += (_, _) => HideMini();

        _linkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _linkTimer.Tick += (_, _) =>
        {
            _linkTimer.Stop();
            LinkLabel.Text = L10n.T("链接");
        };

        Activated += MiniWindow_Activated;
    }

    // ---- 对外回调（由主窗口接线到 DownloadManager / shell） ----

    public Action? OpenMainRequested { get; set; }
    public Action<Guid>? PauseRequested { get; set; }
    public Action<Guid>? ResumeRequested { get; set; }
    public Action? PauseAllRequested { get; set; }
    public Action? ResumeAllRequested { get; set; }
    public Action<Guid>? RevealRequested { get; set; }
    public Action<Guid>? CopyLinkRequested { get; set; }
    public Action<bool>? PinnedChanged { get; set; }
    public Action<(int X, int Y, int Width, int Height)>? PlacementChanged { get; set; }

    /// <summary>未固定时，全部任务进入终态后是否自动收起（对应 macOS 的 popupAutoHide）。</summary>
    public bool AutoHideWhenIdle { get; set; } = true;

    public bool Pinned { get; private set; }

    public bool IsMiniVisible => _isVisible;

    /// <summary>用户拖动 / 拉伸后的位置与尺寸（物理像素）。</summary>
    public (int X, int Y, int Width, int Height) GetPlacement()
    {
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        return (position.X, position.Y, size.Width, size.Height);
    }

    /// <summary>恢复上次的位置与尺寸；坐标落在工作区之外时忽略（显示器可能已经变了）。</summary>
    public void ApplyPlacement(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        try
        {
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var area = display.WorkArea;
            var inside = x + width > area.X && x < area.X + area.Width
                         && y + height > area.Y && y < area.Y + area.Height;
            if (!inside)
            {
                return;
            }

            _hasPlacement = true;
            AppWindow.Move(new PointInt32(x, y));
            AppWindow.Resize(new SizeInt32(width, height));
        }
        catch
        {
            // 窗口尚未就绪时忽略，下次显示再试。
        }
    }

    public void SetPinned(bool pinned)
    {
        Pinned = pinned;
        PinIcon.Glyph = pinned ? "\uE77A" : "\uE718";
        ToolTipService.SetToolTip(PinButton, pinned ? L10n.T("已固定：点击后恢复自动收起") : L10n.T("固定：固定后不会自动收起"));
        if (pinned)
        {
            _peekTimer.Stop();
            _idleTimer.Stop();
        }
    }

    /// <summary>指定焦点任务；传 null 时回退到「最后一个下载中的任务」。</summary>
    public void FocusTask(Guid? taskId)
    {
        _focusId = taskId;
        Render();
    }

    /// <summary>新任务弹出时调用：全部任务进入终态后自动收起。</summary>
    public void ArmAutoHide() => _autoHideArmed = true;

    /// <summary>用主窗口的最新快照刷新内容。</summary>
    public void Update(IReadOnlyList<DownloadTask> tasks)
    {
        _tasks = tasks;
        Render();
    }

    public void ShowMini(bool peek)
    {
        _peek = peek && !Pinned;
        _peekTimer.Stop();

        PositionWindow();

        // SWP_NOACTIVATE：显示时不抢当前应用焦点（浏览器里点下载不会被切走）。
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);

        _isVisible = true;
        Render();

        if (_peek)
        {
            _peekTimer.Start();
        }
    }

    public void HideMini()
    {
        _peekTimer.Stop();
        _idleTimer.Stop();
        if (!_isVisible)
        {
            return;
        }

        _isVisible = false;
        _autoHideArmed = false;
        PlacementChanged?.Invoke(GetPlacement());
        AppWindow.Hide();
    }

    // ---- 窗口外观与行为 ----

    private void ConfigureWindow()
    {
        WindowSizing.Apply(this, 360, 520);
        AppWindow.IsShownInSwitchers = false;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, style | WsExToolWindow);

        // Windows 11 圆角窗口（系统级，不需要自己画圆角底板）。
        try
        {
            var preference = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
        catch
        {
            // 旧系统没有这个属性，忽略。
        }

        // 最小尺寸约束：无边框窗口可拉伸，不加约束会被拉成一条缝。
        _subclass = new WindowSubclass(hwnd) { Handler = OnWindowMessage };
    }

    private bool OnWindowMessage(uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            try
            {
                var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                var scale = CurrentScale();
                info.MinTrackSize = new WinPoint
                {
                    X = (int)Math.Round(340 * scale),
                    Y = (int)Math.Round(380 * scale)
                };
                Marshal.StructureToPtr(info, lParam, false);
            }
            catch
            {
                // 读不到结构时保持系统默认约束。
            }
        }

        return false;
    }

    private double CurrentScale()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var dpi = GetDpiForWindow(hwnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    private void PositionWindow()
    {
        if (_hasPlacement)
        {
            return;
        }

        try
        {
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var area = display.WorkArea;
            var size = AppWindow.Size;
            AppWindow.Move(new PointInt32(
                area.X + area.Width - size.Width - 12,
                area.Y + area.Height - size.Height - 12));
        }
        catch
        {
            // 取不到工作区时保持系统默认位置。
        }
    }

    private void MiniWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        // 托盘速览是「看一眼就走」：失焦即收起。常驻小窗不这样做，否则点一下别处就没了。
        if (args.WindowActivationState == Microsoft.UI.Xaml.WindowActivationState.Deactivated && _peek)
        {
            HideMini();
        }
    }

    private void RootPanel_PointerEntered(object sender, PointerRoutedEventArgs e) => _peekTimer.Stop();

    private void RootPanel_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_peek && _isVisible)
        {
            _peekTimer.Start();
        }
    }

    private void RootPanel_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                HideMini();
                e.Handled = true;
                break;
            case VirtualKey.Space when e.OriginalSource is Grid:
                // 只有焦点在面板本体上时空格才切换任务，避免抢走按钮的键盘激活。
                ToggleFocus();
                e.Handled = true;
                break;
        }
    }

    private void DragArea_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(DragArea).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // 交给系统做窗口拖动：比自己算坐标稳，双击标题栏等系统行为也保持一致。
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ReleaseCapture();
        SendMessage(hwnd, WmNcLButtonDown, HtCaption, IntPtr.Zero);
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        SetPinned(!Pinned);
        PinnedChanged?.Invoke(Pinned);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => HideMini();

    private void OpenMain_Click(object sender, RoutedEventArgs e)
    {
        HideMini();
        OpenMainRequested?.Invoke();
    }

    private void ToggleFocus_Click(object sender, RoutedEventArgs e) => ToggleFocus();

    private void ToggleAll_Click(object sender, RoutedEventArgs e)
    {
        if (HasRunning)
        {
            PauseAllRequested?.Invoke();
        }
        else
        {
            ResumeAllRequested?.Invoke();
        }
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (FocusTaskSnapshot() is { } task)
        {
            RevealRequested?.Invoke(task.Id);
        }
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (FocusTaskSnapshot() is not { } task)
        {
            return;
        }

        CopyLinkRequested?.Invoke(task.Id);
        LinkLabel.Text = L10n.T("已复制");
        _linkTimer.Start();
    }

    private void RecentRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Guid id })
        {
            _focusId = id;
            Render();
        }
    }

    private void ToggleFocus()
    {
        if (FocusTaskSnapshot() is not { } task)
        {
            return;
        }

        if (CanPause(task))
        {
            PauseRequested?.Invoke(task.Id);
        }
        else if (CanResume(task))
        {
            ResumeRequested?.Invoke(task.Id);
        }
    }

    // ---- 内容渲染 ----

    private bool HasRunning => _tasks.Any(task => task.State is DownloadState.Downloading or DownloadState.Queued);

    private bool HasResumable => _tasks.Any(task => task.State is DownloadState.Stopped or DownloadState.Error);

    private static bool CanPause(DownloadTask task)
        => task.State is DownloadState.Downloading or DownloadState.Queued;

    private static bool CanResume(DownloadTask task)
        => task.State is DownloadState.Stopped or DownloadState.Error;

    private DownloadTask? FocusTaskSnapshot()
    {
        if (_focusId is { } id)
        {
            // 焦点 id 解析不到说明任务已被删除：不要静默换成别的任务，
            // 否则「文件夹 / 链接 / 暂停」会作用到一个不相干的下载上。
            return _tasks.FirstOrDefault(task => task.Id == id);
        }

        return _tasks.LastOrDefault(task => task.State == DownloadState.Downloading) ?? _tasks.LastOrDefault();
    }

    private void Render()
    {
        var active = _tasks.Where(task => task.State == DownloadState.Downloading).ToList();
        var queued = _tasks.Count(task => task.State == DownloadState.Queued);
        var done = _tasks.Count(task => task.State == DownloadState.Complete);

        HeaderSubtitle.Text = active.Count > 0
            ? L10n.T("{0} 个正在下载", active.Count) + (queued > 0 ? L10n.T(" · {0} 个排队中", queued) : string.Empty)
            : queued > 0
                ? L10n.T("{0} 个排队中", queued)
                : done > 0
                    ? L10n.T("{0} 个已完成", done)
                    : L10n.T("暂无进行中的任务");

        var empty = _tasks.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        SpeedBlock.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        OverallCard.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        FocusCard.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        var speed = active.Sum(task => task.Speed);
        _speedSamples.Add(speed);
        if (_speedSamples.Count > 40)
        {
            _speedSamples.RemoveAt(0);
        }

        if (!empty)
        {
            RenderSpeed(speed, active.Count);
            RenderOverall();
            RenderFocus();
            RenderRecent();
        }
        else
        {
            RecentBlock.Visibility = Visibility.Collapsed;
        }

        RenderFooter();

        // 新任务弹出后：全部任务进入终态 4 秒自动收起（固定时不收起）。
        if (_isVisible && _autoHideArmed && AutoHideWhenIdle && !Pinned && !_peek)
        {
            if (HasRunning)
            {
                _idleTimer.Stop();
            }
            else if (!_idleTimer.IsEnabled)
            {
                _idleTimer.Start();
            }
        }
        else
        {
            _idleTimer.Stop();
        }
    }

    private void RenderSpeed(double speed, int activeCount)
    {
        SpeedText.Text = $"{TaskNaming.FormatBytes((long)speed)}/s";

        var peak = _speedSamples.Count > 0 ? _speedSamples.Max() : 0;
        var average = _speedSamples.Count > 0 ? _speedSamples.Average() : 0;
        SpeedMeta.Text = L10n.T("峰值 {0}/s · 平均 {1}/s · {2} 个活动中", TaskNaming.FormatBytes((long)peak), TaskNaming.FormatBytes((long)average), activeCount);

        const double width = 148;
        const double height = 40;
        var points = new PointCollection();
        if (_speedSamples.Count > 1)
        {
            var max = Math.Max(1, _speedSamples.Max());
            var step = width / (_speedSamples.Count - 1);
            for (var i = 0; i < _speedSamples.Count; i++)
            {
                var x = i * step;
                var y = height - Math.Max(1, _speedSamples[i] / max * (height - 2));
                points.Add(new Point(x, y));
            }
        }

        SpeedLine.Points = points;

        var area = new PointCollection();
        foreach (var point in points)
        {
            area.Add(point);
        }

        if (points.Count > 1)
        {
            area.Add(new Point(width, height));
            area.Add(new Point(0, height));
        }

        SpeedArea.Points = area;
    }

    private void RenderOverall()
    {
        var pool = _tasks.Where(task => task.State is DownloadState.Downloading or DownloadState.Queued).ToList();
        if (pool.Count == 0)
        {
            // 没有活动任务时不要显示「大小未知 / 正在获取文件大小」，那会让人以为还在探测。
            OverallPercent.Text = "—";
            SetRatio(OverallFillColumn, OverallRestColumn, 0d);
            OverallBytes.Text = L10n.T("暂无进行中的任务");
            OverallEta.Text = string.Empty;
            return;
        }

        var downloaded = pool.Sum(task => task.Downloaded);
        var total = pool.Sum(task => Math.Max(task.Total, 0));
        var speed = pool.Where(task => task.State == DownloadState.Downloading).Sum(task => task.Speed);

        if (total > 0)
        {
            var fraction = Math.Clamp((double)downloaded / total, 0d, 1d);
            OverallPercent.Text = $"{fraction * 100:0}%";
            SetRatio(OverallFillColumn, OverallRestColumn, fraction);
            OverallBytes.Text = $"{TaskNaming.FormatBytes(downloaded)} / {TaskNaming.FormatBytes(total)}";
            OverallEta.Text = speed > 0
                ? L10n.T("剩余 {0}", FormatEta((total - downloaded) / speed))
                : L10n.T("等待数据");
        }
        else
        {
            OverallPercent.Text = L10n.T("大小未知");
            SetRatio(OverallFillColumn, OverallRestColumn, 0d);
            OverallBytes.Text = $"{TaskNaming.FormatBytes(downloaded)} / —";
            OverallEta.Text = L10n.T("正在获取文件大小");
        }
    }

    private void RenderFocus()
    {
        var task = FocusTaskSnapshot();
        if (task is null)
        {
            FocusName.Text = "—";
            FocusState.Text = "—";
            FocusSpeed.Text = "—";
            FocusPercent.Text = "—";
            FocusBytes.Text = "—";
            SetRatio(FocusFillColumn, FocusRestColumn, 0d);
            FocusError.Visibility = Visibility.Collapsed;
            SegmentMap.Children.Clear();
            SegmentMap.ColumnDefinitions.Clear();
            SegmentMeta.Text = L10n.T("该引擎不提供分段数据（单路或外部进程传输）");
            return;
        }

        FocusIcon.Glyph = GlyphFor(task.State);
        FocusName.Text = task.Name;
        FocusState.Text = StateText(task);
        FocusSpeed.Text = task.State == DownloadState.Downloading && task.Speed > 0
            ? $"{TaskNaming.FormatBytes((long)task.Speed)}/s"
            : "—";
        FocusPercent.Text = task.Total > 0 ? $"{task.ProgressPercent:0}%" : L10n.T("大小未知");
        FocusBytes.Text = $"{TaskNaming.FormatBytes(task.Downloaded)} / {(task.Total > 0 ? TaskNaming.FormatBytes(task.Total) : "—")}";
        SetRatio(FocusFillColumn, FocusRestColumn, task.Total > 0 ? Math.Clamp(task.ProgressPercent / 100d, 0d, 1d) : 0d);

        if (!string.IsNullOrWhiteSpace(task.Error))
        {
            FocusError.Text = task.Error;
            FocusError.Visibility = Visibility.Visible;
        }
        else
        {
            FocusError.Visibility = Visibility.Collapsed;
        }

        RenderSegments(task);
    }

    private void RenderSegments(DownloadTask task)
    {
        SegmentMap.ColumnDefinitions.Clear();
        SegmentMap.Children.Clear();

        var snapshot = SegmentTelemetry.Find(task.Source, task.Destination);
        var estimated = false;
        if (snapshot is null && task.Total > 0 && task.State == DownloadState.Complete
            && string.Equals(task.Engine, "segment-http", StringComparison.OrdinalIgnoreCase))
        {
            snapshot = SegmentTelemetry.Estimate(task.Source, task.Destination, task.Total);
            estimated = true;
        }

        if (snapshot is null || snapshot.Total <= 0)
        {
            SegmentMeta.Text = L10n.T("该引擎不提供分段数据（单路或外部进程传输）");
            return;
        }

        var slices = snapshot.Slices.Count > 0
            ? snapshot.Slices
            : EmptySlices(snapshot.Total, snapshot.PlannedSegments);

        var trackBrush = (Brush)Application.Current.Resources["SiphonDividerBrush"];
        var activeBrush = (Brush)Application.Current.Resources["SiphonAccentBrush"];
        var doneBrush = (Brush)Application.Current.Resources["SiphonSuccessBrush"];

        var completed = 0;
        var index = 0;
        foreach (var slice in slices)
        {
            var length = Math.Max(1d, slice.End - slice.Start + 1d);
            var ratio = Math.Clamp((slice.Cursor - slice.Start) / length, 0d, 1d);
            if (ratio >= 1d)
            {
                completed++;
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
            Grid.SetColumn(track, index++);
            SegmentMap.Children.Add(track);
        }

        var parts = new List<string>
        {
            L10n.T("分段 {0}", slices.Count),
            snapshot.Adaptive ? L10n.T("自适应") : L10n.T("手动"),
            L10n.T("{0} 段完成", completed)
        };
        if (estimated)
        {
            parts.Add(L10n.T("策略估算"));
        }

        SegmentMeta.Text = string.Join(" · ", parts);
    }

    private void RenderRecent()
    {
        var recent = _tasks.Reverse().Take(6).ToList();
        RecentBlock.Visibility = recent.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (recent.Count <= 1)
        {
            return;
        }

        var signature = string.Join(",", recent.Select(task => task.Id));
        var focus = FocusTaskSnapshot();
        var focusBrush = (Brush)Application.Current.Resources["SiphonAccentSoftBrush"];
        var clearBrush = (Brush)Application.Current.Resources["SiphonSurfaceBrush"];

        if (signature != _recentSignature)
        {
            _recentSignature = signature;
            _recent.Clear();
            foreach (var task in recent)
            {
                _recent.Add(new MiniTaskItem(task.Id));
            }
        }

        for (var i = 0; i < recent.Count; i++)
        {
            var task = recent[i];
            var item = _recent[i];
            item.Name = task.Name;
            item.Glyph = GlyphFor(task.State);
            item.Right = task.State == DownloadState.Downloading && task.Speed > 0
                ? $"{TaskNaming.FormatBytes((long)task.Speed)}/s"
                : task.Total > 0 ? $"{task.ProgressPercent:0}%" : "—";
            item.RowBackground = focus?.Id == task.Id ? focusBrush : clearBrush;
        }
    }

    private void RenderFooter()
    {
        var task = FocusTaskSnapshot();
        var canPause = task is not null && CanPause(task);
        var canResume = task is not null && CanResume(task);

        ToggleFocusButton.IsEnabled = canPause || canResume;
        ToggleFocusLabel.Text = canPause ? L10n.T("暂停") : L10n.T("继续");
        ToggleFocusIcon.Glyph = canPause ? "\uE769" : "\uE768";

        ToggleAllButton.IsEnabled = HasRunning || HasResumable;
        ToggleAllLabel.Text = HasRunning ? L10n.T("全部暂停") : L10n.T("全部继续");
        ToggleAllIcon.Glyph = HasRunning ? "\uE769" : "\uE768";

        RevealButton.IsEnabled = task is not null;
        LinkButton.IsEnabled = task is not null;
    }

    private static void SetRatio(ColumnDefinition fill, ColumnDefinition rest, double ratio)
    {
        var clamped = Math.Clamp(ratio, 0d, 1d);
        fill.Width = new GridLength(clamped, GridUnitType.Star);
        rest.Width = new GridLength(1d - clamped, GridUnitType.Star);
    }

    private static string GlyphFor(DownloadState state) => state switch
    {
        DownloadState.Downloading => "\uE896",
        DownloadState.Complete => "\uE930",
        DownloadState.Error => "\uE783",
        DownloadState.Stopped => "\uE769",
        _ => "\uE895"
    };

    private static string StateText(DownloadTask task) => task.State switch
    {
        DownloadState.Downloading => L10n.T("下载中"),
        DownloadState.Queued => L10n.T("排队中"),
        DownloadState.Stopped => L10n.T("已停止"),
        DownloadState.Complete => L10n.T("已完成"),
        DownloadState.Error => L10n.T("出错"),
        _ => L10n.T("未知")
    };

    private static string FormatEta(double seconds)
    {
        if (seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return "—";
        }

        var span = TimeSpan.FromSeconds(Math.Ceiling(seconds));
        if (span.TotalHours >= 1)
        {
            return L10n.T("{0} 小时 {1} 分", (int)span.TotalHours, span.Minutes);
        }

        if (span.TotalMinutes >= 1)
        {
            return L10n.T("{0} 分 {1} 秒", span.Minutes, span.Seconds);
        }

        return L10n.T("{0} 秒", span.Seconds);
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public WinPoint Reserved;
        public WinPoint MaxSize;
        public WinPoint MaxPosition;
        public WinPoint MinTrackSize;
        public WinPoint MaxTrackSize;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>最近任务行：只在任务集合变化时重建，其余时间原地更新，避免刷新把点击打断。</summary>
public sealed class MiniTaskItem : INotifyPropertyChanged
{
    private string _name = "";
    private string _right = "";
    private string _glyph = "\uE896";
    private Brush _rowBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public MiniTaskItem(Guid id) => Id = id;

    public Guid Id { get; }

    public string Name
    {
        get => _name;
        set => Set(ref _name, value, nameof(Name));
    }

    public string Right
    {
        get => _right;
        set => Set(ref _right, value, nameof(Right));
    }

    public string Glyph
    {
        get => _glyph;
        set => Set(ref _glyph, value, nameof(Glyph));
    }

    public Brush RowBackground
    {
        get => _rowBackground;
        set => Set(ref _rowBackground, value, nameof(RowBackground));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, string property)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}
