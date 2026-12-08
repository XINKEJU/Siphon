using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Siphon.Core;
using Windows.Foundation;
using Windows.Graphics;

namespace Siphon.Windows;

/// <summary>
/// A11 托盘下载浮窗：无边框、置顶、不获取焦点（WS_EX_NOACTIVATE）、不占任务栏按钮。
/// 展示活动任务与最近 40 次采样的速度曲线；鼠标离开后 4 秒自动收起。
/// </summary>
public sealed partial class DownloadPanelWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly ObservableCollection<PanelItem> _items = new();
    private readonly List<double> _speedSamples = new();
    private readonly DispatcherTimer _hideTimer;

    public DownloadPanelWindow()
    {
        InitializeComponent();

        Title = "Siphon 下载面板";
        ConfigureWindow();
        TaskList.ItemsSource = _items;
        Activated += Panel_Activated;

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _hideTimer.Tick += (_, _) => HidePanel();
    }

    public Action? OpenMainRequested { get; set; }
    public Action? PauseAllRequested { get; set; }
    public Action? ResumeAllRequested { get; set; }

    public bool IsPanelVisible { get; private set; }

    /// <summary>用主窗口的最新快照刷新面板内容。</summary>
    public void Update(IReadOnlyList<DownloadTask> tasks)
    {
        var active = tasks.Where(task => task.State == DownloadState.Downloading)
            .OrderBy(task => task.CreatedAt)
            .ToList();

        _items.Clear();
        foreach (var task in active)
        {
            _items.Add(new PanelItem(
                task.Name,
                $"{task.ProgressPercent:0}%",
                task.Speed > 0 ? $"{TaskNaming.FormatBytes((long)task.Speed)}/s" : "等待数据…"));
        }

        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var speed = active.Sum(task => task.Speed);
        SummaryText.Text = active.Count == 0
            ? "当前没有下载任务"
            : $"{active.Count} 个下载中 · {TaskNaming.FormatBytes((long)speed)}/s";

        _speedSamples.Add(speed);
        if (_speedSamples.Count > 40)
        {
            _speedSamples.RemoveAt(0);
        }

        UpdateSparkline();
    }

    private void UpdateSparkline()
    {
        var points = new PointCollection();
        if (_speedSamples.Count > 0)
        {
            const double width = 320;
            const double height = 28;
            var max = Math.Max(1, _speedSamples.Max());
            var step = _speedSamples.Count <= 1 ? 0 : width / (_speedSamples.Count - 1);
            for (var i = 0; i < _speedSamples.Count; i++)
            {
                var x = i * step;
                var y = height - _speedSamples[i] / max * height;
                points.Add(new Point(x, y));
            }
        }

        SpeedSpark.Points = points;
    }

    public void ShowPanel()
    {
        PositionNearTray();

        // WS_EX_NOACTIVATE + SWP_NOACTIVATE：显示浮窗时不抢当前应用焦点。
        // 不用 AppWindow.Show()，因为它内部会激活窗口。
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        IsPanelVisible = true;
        RestartHideTimer();
    }

    public void HidePanel()
    {
        _hideTimer.Stop();
        if (!IsPanelVisible)
        {
            return;
        }

        AppWindow.Hide();
        IsPanelVisible = false;
    }

    private void RestartHideTimer()
    {
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void ConfigureWindow()
    {
        Siphon.Windows.Interop.WindowSizing.Apply(this, 360, 460);
        AppWindow.IsShownInSwitchers = false;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        // 工具窗 + 不激活：不出现在 Alt+Tab，也不抢焦点。
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    private void RootPanel_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => _hideTimer.Stop();

    private void RootPanel_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (IsPanelVisible)
        {
            RestartHideTimer();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    private void PositionNearTray()
    {
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var area = display.WorkArea;
        var size = AppWindow.Size;
        var x = area.X + area.Width - size.Width - 12;
        var y = area.Y + area.Height - size.Height - 12;
        AppWindow.Move(new PointInt32(x, y));
    }

    private void Panel_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            HidePanel();
        }
    }

    private void TaskList_ItemClick(object sender, ItemClickEventArgs e)
    {
        HidePanel();
        OpenMainRequested?.Invoke();
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e)
    {
        HidePanel();
        OpenMainRequested?.Invoke();
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e) => PauseAllRequested?.Invoke();

    private void ResumeAll_Click(object sender, RoutedEventArgs e) => ResumeAllRequested?.Invoke();
}

/// <summary>托盘面板的一行：任务名 + 百分比 + 速度。</summary>
public sealed class PanelItem
{
    public PanelItem(string name, string percent, string speed)
    {
        Name = name;
        Percent = percent;
        Speed = speed;
    }

    public string Name { get; }
    public string Percent { get; }
    public string Speed { get; }
}
