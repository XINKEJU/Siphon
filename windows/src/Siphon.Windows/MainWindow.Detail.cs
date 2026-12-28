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
}
