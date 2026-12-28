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
    private void MenuExit_Click(object sender, RoutedEventArgs e) => ExitFromTray();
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
                    CommandHint.Text = enable ? L10n.T("已开启开机启动") : L10n.T("已关闭开机启动");
                },
                getSpeedLimit: () => _manager?.Config.SpeedLimit ?? "",
                setSpeedLimit: limit =>
                {
                    _manager?.SetSpeedLimit(limit);
                    CommandHint.Text = string.IsNullOrEmpty(limit)
                        ? L10n.T("已切换为不限速")
                        : L10n.T("已限速到 {0}", limit == "1M" ? L10n.T("1 MB/s") : L10n.T("256 KB/s"));
                });
            _tray.Show();
            _tray.BalloonClicked += RevealCompletedBatch;
        }
        catch (Exception ex)
        {
            _tray?.Dispose();
            _tray = null;
            CommandHint.Text = L10n.T("托盘图标初始化失败：{0}", ex.Message);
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
                CommandHint.Text = L10n.T("已继续全部任务");
                break;
            case TaskbarThumbBar.CommandPauseAll:
                _manager?.PauseAll();
                CommandHint.Text = L10n.T("已暂停全部任务");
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
}
