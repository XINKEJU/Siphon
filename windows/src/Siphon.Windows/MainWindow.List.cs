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
    private void RefreshFromStore()
    {
        if (_manager is null)
        {
            return;
        }

        var snapshots = _manager.GetSnapshot();
        var seen = new HashSet<Guid>(snapshots.Count);

        // D14：先于列表刷新处理自动打开，窗口开关只依赖任务状态，不依赖行对象。
        AutoOpenProgressWindows();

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

        // A18：用户正在播放或演示时，下载小窗先排队，状态解除后再弹。
        (_popupHold ??= new PopupHold(DispatcherQueue))
            .ShowOrHold(() => ShowMiniWindow(added[^1].Id, peek: false, armAutoHide: true));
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
            tip = L10n.T("Siphon · {0} 个下载中 · {1}/s · {2:0}%", active.Count, TaskNaming.FormatBytes((long)speed), percent);
        }
        else if (waiting > 0)
        {
            tip = L10n.T("Siphon · {0} 个等待", waiting);
        }
        else
        {
            tip = L10n.T("Siphon 下载");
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

        // A2 序号列：排序确定显示顺序后回写 1..N；Set 内部去重，顺序不变时不会刷 UI。
        for (var i = 0; i < desired.Count; i++)
        {
            desired[i].IndexText = (i + 1).ToString();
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
        EmptyTitle.Text = hasAny ? L10n.T("没有匹配的任务") : L10n.T("还没有下载任务");
        EmptyHint.Text = hasAny
            ? L10n.T("换个关键词，或者切回「全部下载」。")
            : L10n.T("把链接或 .torrent 文件拖进窗口，也可以直接粘贴地址。");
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
        14 => (a, b) => Tie(a, b, DisplayIndex(a).CompareTo(DisplayIndex(b))),
        15 => (a, b) => Tie(a, b, a.ElapsedSeconds.CompareTo(b.ElapsedSeconds)),
        16 => (a, b) => Tie(a, b, a.AverageBytesPerSecond.CompareTo(b.AverageBytesPerSecond)),
        17 => (a, b) => Tie(a, b, a.Snapshot.Seeders.CompareTo(b.Snapshot.Seeders)),
        _ => null
    };
    private static int CompareText(string left, string right) =>
        string.Compare(left, right, StringComparison.CurrentCultureIgnoreCase);
    private static int Tie(TaskRow a, TaskRow b, int result) =>
        result != 0 ? result : a.Snapshot.CreatedAt.CompareTo(b.Snapshot.CreatedAt);
    /// <summary>序号列的当前显示序号；未回写时按 0 处理，避免文本比较把 "10" 排在 "2" 前。</summary>
    private static int DisplayIndex(TaskRow row) =>
        int.TryParse(row.IndexText, out var number) ? number : 0;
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

        // A2/A3：18 列逐列过滤，全部命中的列取交集，文本随 ui-state.json 持久化。
        if (_columns.HasAnyFilter)
        {
            for (var index = 0; index < ColumnLayout.ColumnCount; index++)
            {
                var filter = _columns.GetFilter(index);
                if (string.IsNullOrWhiteSpace(filter))
                {
                    continue;
                }

                var value = ColumnText(row, index);
                if (!value.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static string ColumnText(TaskRow row, int column) => column switch
    {
        0 => row.FileName,
        1 => row.Queue,
        2 => row.SizeText,
        3 => row.StatusText,
        4 => row.TimeLeft,
        5 => row.RateText,
        6 => row.LastTry,
        7 => row.Description,
        8 => row.Added,
        9 => row.Source,
        10 => row.Peers,
        11 => row.ShareRatio,
        12 => row.UploadText,
        13 => row.SaveTo,
        14 => row.IndexText,
        15 => row.ElapsedText,
        16 => row.AvgSpeedText,
        17 => row.SeedersText,
        _ => ""
    };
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

            if (!MatchesExtensions(task.Name, extensions))
            {
                return false;
            }

            // C6：分类可限定站点——来源主机需命中域名后缀之一；列表为空表示不限。
            List<string>? sites = null;
            if (_manager?.Config.CustomCategorySites.TryGetValue(name, out var siteList) == true)
            {
                sites = siteList;
            }

            return MatchesSites(task.Source, sites);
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

    /// <summary>
    /// C6：任务来源主机是否命中分类的站点限定（域名后缀匹配，"github.com" 覆盖其子域）。
    /// 站点列表为空表示不限定；无法解析的来源（magnet、本地文件）在不限站点时通过，
    /// 有限定时不通过。
    /// </summary>
    private static bool MatchesSites(string source, List<string>? sites)
    {
        if (sites is null || sites.Count == 0)
        {
            return true;
        }

        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        return sites.Any(site =>
        {
            var domain = site.Trim().TrimStart('.').ToLowerInvariant();
            return domain.Length > 0 &&
                   (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal));
        });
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
            ? L10n.T("本机引擎 · 实时更新")
            : L10n.T("{0} 个任务 · {1} 个下载中", _allRows.Count, active);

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
                nav, depth > 0 ? L10n.T("队列 {0}（第 {1} 层）", name, depth + 1) : L10n.T("队列 {0}", name));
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
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(nav, L10n.T("分类 {0}", name));
            nav.Icon = new FontIcon { Glyph = GlyphMap.ForCategory(name) };
            NavView.MenuItems.Insert(insertIndex++, nav);
            _customNavItems[name] = nav;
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
        UpdatePreviewPane();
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
        BatchCount.Text = L10n.T("已选 {0} 项", count);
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

        TaskRow? tappedRow = null;
        if (node is ListViewItem { Content: TaskRow tapped } && !TaskList.SelectedItems.Contains(tapped))
        {
            TaskList.SelectedItem = tapped;
        }

        if (node is ListViewItem { Content: TaskRow content })
        {
            tappedRow = content;
        }

        var menu = new MenuFlyout();
        menu.Items.Add(ActionItem(L10n.T("继续"), "\uE768", ResumeSelected));
        menu.Items.Add(ActionItem(L10n.T("停止"), "\uE769", StopSelected));
        menu.Items.Add(ActionItem(L10n.T("移动…"), "\uE8DE", MoveSelected));
        menu.Items.Add(ActionItem(L10n.T("重命名…"), "\uE8AC", RenameSelected));
        menu.Items.Add(ActionItem(L10n.T("删除"), "\uE74D", RemoveSelected));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ActionItem(L10n.T("复制下载地址"), "\uE8C8", CopySelectedLink));
        menu.Items.Add(ActionItem(L10n.T("刷新下载地址"), "\uE72C", RefreshSelectedAddress));
        menu.Items.Add(ActionItem(L10n.T("浏览压缩包…"), "\uE8B7", BrowseSelectedZip));
        if (tappedRow?.Snapshot.TorrentFile is not null ||
            TaskNaming.DetectProtocol(tappedRow?.Snapshot.Source ?? "") is "torrent" or "magnet")
        {
            menu.Items.Add(ActionItem(L10n.T("保存 .torrent…"), "\uE8C5", SaveSelectedTorrent));
        }
        menu.Items.Add(ActionItem(L10n.T("打开所在文件夹"), "\uE838", OpenSelectedFolder));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ActionItem(L10n.T("全选"), "\uE8B3", () => TaskList.SelectAll()));
        menu.Items.Add(ActionItem(L10n.T("取消选择"), "\uE8E6", ClearSelection));
        var missing = _allRows.Count(row => row.IsMissing);
        if (missing > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(ActionItem(L10n.T("删除丢失任务（{0}）", missing), "\uE74D", RemoveMissing));
        }

        menu.ShowAt(TaskList, e.GetPosition(TaskList));
        e.Handled = true;
    }
    private void ClearSelection()
    {
        TaskList.SelectedItem = null;
        _selected = null;
        UpdateDetail();
        UpdateCommandState();
        UpdateBatchBar();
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
        QueueToggleLabel.Text = queueRunning ? L10n.T("停止队列") : L10n.T("启动队列");
        ToolTipService.SetToolTip(QueueToggleButton, queueRunning
            ? L10n.T("停止队列：暂停队列调度，已在下载的任务不受影响")
            : L10n.T("启动队列：恢复队列调度，让排队中的任务开始下载"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(QueueToggleButton,
            queueRunning ? L10n.T("停止队列") : L10n.T("启动队列"));
    }
}
