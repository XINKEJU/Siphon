using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Siphon.Core;
using Windows.Graphics;
using Windows.UI;
using Path = System.IO.Path;

namespace Siphon.Windows;

/// <summary>
/// A8 每任务进度窗口：概览 / 分段 / 连接三个 tab。
/// 数据全部来自 <see cref="DownloadManager"/> 的真实任务快照，不伪造连接表。
/// </summary>
public sealed partial class TaskProgressWindow : Window
{
    private static readonly SolidColorBrush FilledBrush = new(Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush EmptyBrush = new(Color.FromArgb(0x33, 0x94, 0xA3, 0xB8));

    private static readonly string[] OverviewLabels =
    {
        "传输速率", "已下载", "总大小", "剩余时间", "引擎", "协议",
        "队列", "优先级", "添加时间", "完成时间", "校验和", "连接 / 做种数"
    };

    private static readonly string[] ConnectionLabels =
    {
        "引擎", "协议", "主机", "当前连接 / 做种数", "附加请求头", "原始来源"
    };

    private readonly DownloadManager _manager;
    private readonly DispatcherTimer _timer;
    private readonly List<TextBlock> _overviewValues = new();
    private readonly List<TextBlock> _connectionValues = new();
    private readonly List<Rectangle> _segmentCells = new();

    private Guid _taskId;
    private DownloadTask? _current;
    private int _tick;

    public TaskProgressWindow(DownloadManager manager, Guid taskId, Window? owner = null)
    {
        _manager = manager;
        _taskId = taskId;

        InitializeComponent();
        Title = "Siphon 任务进度";
        Siphon.Windows.Interop.WindowSizing.Apply(this, 740, 580, owner);

        BuildInfoRows(OverviewInfo, OverviewLabels, _overviewValues);
        BuildInfoRows(ConnectionInfo, ConnectionLabels, _connectionValues);
        BuildSegments();
        BuildPiecesGrid();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();

        Refresh();
        Closed += (_, _) => _timer.Stop();
    }

    public void ShowFor(Guid taskId)
    {
        _taskId = taskId;
        Refresh();
        AppWindow.Show();
        Activate();
    }

    private static void BuildInfoRows(Panel host, IReadOnlyList<string> labels, List<TextBlock> values)
    {
        foreach (var label in labels)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var labelText = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center
            };
            var valueText = new TextBlock
            {
                Text = "—",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(valueText, 1);
            grid.Children.Add(labelText);
            grid.Children.Add(valueText);
            host.Children.Add(grid);
            values.Add(valueText);
        }
    }

    private void BuildSegments()
    {
        for (var row = 0; row < 8; row++)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            for (var column = 0; column < 8; column++)
            {
                var cell = new Rectangle
                {
                    Width = 46,
                    Height = 18,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = EmptyBrush
                };
                _segmentCells.Add(cell);
                line.Children.Add(cell);
            }

            SegmentsStack.Children.Add(line);
        }
    }

    private async void ApplySeeding_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            SeedingHintText.Text = "请先选择一个任务。";
            return;
        }

        if (_current.Protocol is not ("torrent" or "bittorrent"))
        {
            SeedingHintText.Text = "只有 BT 任务支持做种参数。";
            return;
        }

        double? ratio = double.TryParse(SeedRatioBox.Text, out var r) ? r : null;
        int? minutes = int.TryParse(SeedMinutesBox.Text, out var m) ? m : null;
        long? upload = long.TryParse(UploadLimitBox.Text, out var u) ? u : null;
        if (ratio is null && minutes is null && upload is null)
        {
            SeedingHintText.Text = "请至少填写一个参数。";
            return;
        }

        try
        {
            await _manager.SetTorrentSeedingAsync(_current.Id, ratio, minutes, upload);
            SeedingHintText.Text = "已按任务写入 aria2。";
        }
        catch (Exception ex)
        {
            SeedingHintText.Text = "应用失败：" + ex.Message;
        }
    }

    private sealed record TorrentFileRow(int Index, string FilePath, long Length, bool Selected)
    {
        public override string ToString() =>
            $"{Index}. {Path.GetFileName(FilePath)}（{TaskNaming.FormatBytes(Length)}）" +
            (Selected ? " · 已选中" : "");
    }

    private async void LoadFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            FilesInfoText.Text = "请先选择一个任务。";
            return;
        }

        LoadFilesButton.IsEnabled = false;
        try
        {
            var files = await _manager.GetTorrentFilesAsync(_current.Id);
            FilesList.Items.Clear();
            foreach (var file in files)
            {
                FilesList.Items.Add(new TorrentFileRow(
                    Convert.ToInt32(file["index"]),
                    file["path"]?.ToString() ?? "",
                    Convert.ToInt64(file["length"]),
                    string.Equals(file["selected"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase)));
            }

            FilesInfoText.Text = files.Count == 0
                ? "aria2 中没有该任务的文件列表（任务可能尚未启动，或 GID 已失效）。"
                : $"共 {files.Count} 个文件；勾选要保留下载的文件后点「应用所选」。";
        }
        catch (Exception ex)
        {
            FilesInfoText.Text = "加载失败：" + ex.Message;
        }
        finally
        {
            LoadFilesButton.IsEnabled = true;
        }
    }

    private async void ApplyFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            FilesInfoText.Text = "请先选择一个任务。";
            return;
        }

        var indexes = FilesList.SelectedItems.OfType<TorrentFileRow>()
            .Select(file => file.Index)
            .ToList();
        if (indexes.Count == 0)
        {
            FilesInfoText.Text = "请先勾选至少一个文件。";
            return;
        }

        ApplyFilesButton.IsEnabled = false;
        try
        {
            await _manager.SelectTorrentFilesAsync(_current.Id, indexes);
            FilesInfoText.Text = $"已应用：保留 {indexes.Count} 个文件的下载。";
        }
        catch (Exception ex)
        {
            FilesInfoText.Text = "应用失败：" + ex.Message;
        }
        finally
        {
            ApplyFilesButton.IsEnabled = true;
        }
    }

    private sealed record PeerRow(string Peer, string Client, string Country, string Rtt, string Down, string Up);

    /// <summary>从 aria2 的 peer 字段（ip:port）剥离端口；IPv6 带方括号取括号内，多冒号原样保留。</summary>
    private static string IpOfPeer(string peer)
    {
        peer = peer.Trim();
        if (peer.StartsWith('['))
        {
            var end = peer.IndexOf(']');
            return end > 1 ? peer[1..end] : peer;
        }

        if (peer.Count(c => c == ':') == 1)
        {
            var idx = peer.LastIndexOf(':');
            if (idx > 0 && peer[(idx + 1)..].All(char.IsDigit))
            {
                return peer[..idx];
            }
        }

        return peer;
    }
    private sealed record TrackerRow(string Url, string Status, string Seeds, string Leeches);

    /// <summary>B7：分片位图单元格。每个 UI 格聚合若干真实分片，≥50% 完成视为填充。</summary>
    private List<Rectangle> _pieceCells = new();

    private void BuildPiecesGrid()
    {
        // 预置 16 列 × 8 行 = 128 格；真实分片数超过 128 时按区间聚合。
        for (var row = 0; row < 8; row++)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            for (var column = 0; column < 16; column++)
            {
                var cell = new Rectangle
                {
                    Width = 22,
                    Height = 12,
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = EmptyBrush
                };
                _pieceCells.Add(cell);
                line.Children.Add(cell);
            }

            PiecesStack.Children.Add(line);
        }
    }

    private async void RefreshTorrentDetail()
    {
        var task = _current;
        if (task is null)
        {
            return;
        }

        var isAria2 = string.Equals(task.Engine, "aria2", StringComparison.OrdinalIgnoreCase);
        var isTorrent = task.Protocol is "torrent" or "bittorrent" or "magnet";

        // Peers / Trackers：仅 aria2 + BT 任务；每 4 秒（8 个 tick）刷新一次。
        if (isAria2 && isTorrent)
        {
            try
            {
                var peers = await _manager.GetTorrentPeersAsync(task.Id);

                // B3：geo 国家与 RTT 异步预热，本次刷新先用已有缓存，解析完成后下个 tick 显示。
                var remoteIps = peers
                    .Select(p => IpOfPeer(p["peer"]?.ToString() ?? ""))
                    .Where(ip => ip.Length > 0)
                    .ToList();
                PeerGeoStore.WarmAsync(remoteIps);
                PeerRttStore.WarmAsync(remoteIps);

                PeersList.Items.Clear();
                foreach (var peer in peers)
                {
                    var peerAddress = peer["peer"]?.ToString() ?? "";
                    var ip = IpOfPeer(peerAddress);
                    PeersList.Items.Add(new PeerRow(
                        peerAddress,
                        peer["client"]?.ToString() ?? "",
                        PeerGeoStore.CachedCountry(ip) is { Length: > 0 } country ? country : "未知",
                        PeerRttStore.CachedRtt(ip),
                        TaskNaming.FormatBytes(Convert.ToInt64(peer["downloadSpeed"])) + "/s",
                        TaskNaming.FormatBytes(Convert.ToInt64(peer["uploadSpeed"])) + "/s"));
                }

                PeersInfoText.Text = peers.Count == 0
                    ? "aria2 暂未报告任何连接（可能尚未解析出 peer）。"
                    : $"共 {peers.Count} 个连接（每 4 秒刷新）。";

                var trackers = await _manager.GetTorrentTrackersAsync(task.Id);
                TrackersList.Items.Clear();
                foreach (var tracker in trackers)
                {
                    TrackersList.Items.Add(new TrackerRow(
                        tracker["url"]?.ToString() ?? "",
                        tracker["status"]?.ToString() ?? "",
                        tracker["seeds"]?.ToString() ?? "0",
                        tracker["leeches"]?.ToString() ?? "0"));
                }

                TrackersInfoText.Text = trackers.Count == 0
                    ? "tracker 列表为空（magnet 可能尚未解析完成）。"
                    : $"共 {trackers.Count} 个 tracker。";
            }
            catch (Exception ex)
            {
                PeersInfoText.Text = "Peers 加载失败：" + ex.Message;
            }

            // 分片位图。
            try
            {
                var pieces = await _manager.GetTorrentBitfieldAsync(task.Id);
                if (pieces is null)
                {
                    PiecesInfoText.Text = "aria2 暂未报告分片位图（任务未启动或 GID 已失效）。";
                }
                else
                {
                    PiecesInfoText.Text = $"共 {pieces.Length} 个分片，已完成 {pieces.Count(p => p)} 个。";
                    var cellCount = _pieceCells.Count;
                    var groupSize = Math.Max(1, (int)Math.Ceiling(pieces.Length / (double)cellCount));
                    for (var i = 0; i < cellCount; i++)
                    {
                        var start = i * groupSize;
                        if (start >= pieces.Length)
                        {
                            _pieceCells[i].Fill = EmptyBrush;
                            continue;
                        }

                        var done = 0;
                        var total = 0;
                        for (var p = start; p < Math.Min(start + groupSize, pieces.Length); p++)
                        {
                            total++;
                            if (pieces[p])
                            {
                                done++;
                            }
                        }

                        _pieceCells[i].Fill = done >= total / 2.0 ? FilledBrush : EmptyBrush;
                    }
                }
            }
            catch
            {
                // 位图失败不阻塞其他 tab。
            }
        }
        else
        {
            PeersInfoText.Text = isTorrent
                ? "Peers 明细只有 aria2 引擎的 BT 任务可用。"
                : "非 BT 任务没有 Peers / Trackers / 分片数据。";
            TrackersInfoText.Text = PeersInfoText.Text;
            PiecesInfoText.Text = PeersInfoText.Text;
        }

        // 事件流：每 4 秒重读 JSONL。
        EventsStack.Children.Clear();
        var events = TaskEventLog.ReadRecent(_taskId, 30);
        if (events.Count == 0)
        {
            EventsStack.Children.Add(new TextBlock
            {
                Text = "暂无事件记录。",
                Style = (Style)Application.Current.Resources["SiphonCaptionTextStyle"]
            });
        }
        else
        {
            foreach (var (ts, kind, message) in events)
            {
                EventsStack.Children.Add(new TextBlock
                {
                    Text = $"{ts}  [{kind}]  {message}",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
            }
        }
    }

    private void Refresh()
    {
        var task = _manager.Find(_taskId);
        if (task is null)
        {
            _current = null;
            TaskNameText.Text = "任务已从列表移除";
            TaskStatusText.Text = "关闭窗口即可";
            SegmentInfoText.Text = "任务不存在，无法显示分段。";
            return;
        }

        _current = task;

        TaskNameText.Text = task.Name;
        TaskStatusText.Text = $"{StateText(task.State)} · {task.ProgressPercent:0}% · "
                              + $"{(task.Speed > 0 ? TaskNaming.FormatBytes((long)task.Speed) + "/s" : "—")}";

        OverviewProgress.Value = task.ProgressPercent;
        OverviewStatus.Text = StateText(task.State);
        OverviewPercent.Text = $"{task.ProgressPercent:0}%";

        var remaining = RemainingText(task);
        var values = new[]
        {
            task.Speed > 0 ? TaskNaming.FormatBytes((long)task.Speed) + "/s" : "—",
            TaskNaming.FormatBytes(task.Downloaded),
            task.Total > 0 ? TaskNaming.FormatBytes(task.Total) : "未知",
            remaining,
            task.Engine ?? "待启动",
            task.Protocol,
            task.Queue,
            task.Priority.ToString(),
            task.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            task.CompletedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—",
            task.Checksum ?? "—",
            task.Peers.ToString()
        };

        for (var i = 0; i < _overviewValues.Count && i < values.Length; i++)
        {
            _overviewValues[i].Text = values[i];
        }

        // 分段：按真实百分比点亮 64 个格子。
        var filled = (int)Math.Round(Math.Clamp(task.ProgressPercent, 0, 100) / 100d * _segmentCells.Count);
        for (var i = 0; i < _segmentCells.Count; i++)
        {
            _segmentCells[i].Fill = i < filled ? FilledBrush : EmptyBrush;
        }

        var isAria2 = string.Equals(task.Engine, "aria2", StringComparison.OrdinalIgnoreCase);
        SegmentInfoText.Text = isAria2
            ? $"aria2 引擎：分段与并发由 aria2 托管，界面按整体进度显示；当前报告 {task.Peers} 个连接 / 做种。"
            : $"原生 HTTP 引擎：单流 Range 下载，共 1 个活动段；已下载 {TaskNaming.FormatBytes(task.Downloaded)}。";

        var host = task.Source;
        if (Uri.TryCreate(task.Source, UriKind.Absolute, out var uri))
        {
            host = uri.Host;
        }

        var connectionValues = new[]
        {
            task.Engine ?? "待启动",
            task.Protocol,
            string.IsNullOrWhiteSpace(host) ? "—" : host,
            task.Peers > 0
                ? $"{task.Peers}（{(isAria2 ? "aria2 connections" : "原生引擎不提供")}）"
                : isAria2 ? "0（aria2 未报告连接）" : "1（原生单连接）",
            task.Headers.Count == 0 ? "—" : string.Join(", ", task.Headers.Keys),
            task.Source
        };

        for (var i = 0; i < _connectionValues.Count && i < connectionValues.Length; i++)
        {
            _connectionValues[i].Text = connectionValues[i];
        }

        PathText.Text = task.Destination;

        _tick++;
        if (_tick % 8 == 1)
        {
            RefreshTorrentDetail();
        }
    }

    private static string StateText(DownloadState state) => state switch
    {
        DownloadState.Queued => "排队中",
        DownloadState.Downloading => "下载中",
        DownloadState.Stopped => "已停止",
        DownloadState.Complete => "已完成",
        DownloadState.Error => "错误",
        _ => "未知"
    };

    private static string RemainingText(DownloadTask task)
    {
        if (task.State != DownloadState.Downloading || task.Speed <= 0 || task.Total <= task.Downloaded)
        {
            return "—";
        }

        var seconds = (long)((task.Total - task.Downloaded) / task.Speed);
        if (seconds <= 0)
        {
            return "—";
        }

        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h {span.Minutes}m"
            : span.TotalMinutes >= 1 ? $"{span.Minutes}m {span.Seconds}s" : $"{span.Seconds}s";
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var path = _current?.Destination;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        Interop.ShellLauncher.OpenPath(path, out _);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = _current?.Destination;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        Interop.ShellLauncher.RevealInExplorer(path, out _);
    }
}
