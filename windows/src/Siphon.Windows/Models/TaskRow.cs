using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Siphon.Core;
using Siphon.Windows.Interop;
using Siphon.Windows.Services;
using Windows.UI;

namespace Siphon.Windows.Models;

/// <summary>
/// 18 列任务表的行视图模型。核心层 <see cref="DownloadTask"/> 是线程安全的纯数据，
/// 这里负责把快照格式化成界面文本并触发 PropertyChanged。
/// </summary>
public sealed class TaskRow : INotifyPropertyChanged
{
    private static readonly SolidColorBrush QueuedBrush = Frozen(148, 163, 184);
    private static readonly SolidColorBrush DownloadingBrush = Frozen(56, 189, 248);
    private static readonly SolidColorBrush StoppedBrush = Frozen(251, 191, 36);
    private static readonly SolidColorBrush CompleteBrush = Frozen(52, 211, 153);
    private static readonly SolidColorBrush ErrorBrush = Frozen(248, 113, 113);

    /// <summary>
    /// 文件类型配色：同色系的浅底 + 实色字形，一行扫过去就能分出视频/音乐/压缩包，
    /// 不用读文件名。做法参考 AB Download Manager 的分类图标。
    /// </summary>
    private static readonly Dictionary<string, (SolidColorBrush Tile, SolidColorBrush Glyph)> Palettes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["video"] = Palette(139, 92, 246),
            ["music"] = Palette(236, 72, 153),
            ["image"] = Palette(217, 70, 239),
            ["documents"] = Palette(59, 130, 246),
            ["compressed"] = Palette(245, 158, 11),
            ["programs"] = Palette(16, 185, 129),
            ["torrents"] = Palette(6, 182, 212),
            ["general"] = Palette(100, 116, 139)
        };

    private static (SolidColorBrush Tile, SolidColorBrush Glyph) Palette(byte r, byte g, byte b) =>
        (new SolidColorBrush(Color.FromArgb(0x26, r, g, b)),
         new SolidColorBrush(Color.FromArgb(0xFF, r, g, b)));

    private string _fileName = "";
    private string _queue = "";
    private string _sizeText = "";
    private string _statusText = "";
    private string _timeLeft = "";
    private string _rateText = "";
    private string _lastTry = "";
    private string _description = "";
    private string _added = "";
    private string _source = "";
    private string _peers = "";
    private string _shareRatio = "";
    private string _uploadText = "";
    private string _saveTo = "";
    private string _indexText = "";
    private string _elapsedText = "";
    private string _avgSpeedText = "";
    private string _seedersText = "";
    private bool _isMissing;
    private string _categoryKey = "general";
    private string _fileGlyph = GlyphMap.DefaultFile;
    private ImageSource? _thumbnail;
    private double _progress;
    private double _speedBytesPerSecond;
    private DownloadState _state;

    /// <summary>A6：异步加载缩略图用的 UI 线程上下文（构造在 UI 线程上）。</summary>
    private readonly System.Threading.SynchronizationContext? _uiContext;

    /// <summary>当前缩略图请求对应的路径；Destination 变化后重新加载。</summary>
    private string _thumbnailPath = "";

    public TaskRow(DownloadTask task)
    {
        Id = task.Id;
        Snapshot = task.Clone();
        _uiContext = System.Threading.SynchronizationContext.Current;
        Apply(task);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid Id { get; }

    public DownloadTask Snapshot { get; private set; }

    public string FileName { get => _fileName; private set => Set(ref _fileName, value); }
    public string Queue { get => _queue; private set => Set(ref _queue, value); }
    public string SizeText { get => _sizeText; private set => Set(ref _sizeText, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public DownloadState Status { get => _state; private set => Set(ref _state, value); }
    public Brush StatusBrush => Status switch
    {
        DownloadState.Queued => QueuedBrush,
        DownloadState.Downloading => DownloadingBrush,
        DownloadState.Stopped => StoppedBrush,
        DownloadState.Complete => CompleteBrush,
        DownloadState.Error => ErrorBrush,
        _ => QueuedBrush
    };

    public string TimeLeft { get => _timeLeft; private set => Set(ref _timeLeft, value); }
    public string RateText { get => _rateText; private set => Set(ref _rateText, value); }
    public string LastTry { get => _lastTry; private set => Set(ref _lastTry, value); }
    public string Description { get => _description; private set => Set(ref _description, value); }
    public string Added { get => _added; private set => Set(ref _added, value); }
    public string Source { get => _source; private set => Set(ref _source, value); }
    public string Peers { get => _peers; private set => Set(ref _peers, value); }
    public string ShareRatio { get => _shareRatio; private set => Set(ref _shareRatio, value); }
    public string UploadText { get => _uploadText; private set => Set(ref _uploadText, value); }
    public string SaveTo { get => _saveTo; private set => Set(ref _saveTo, value); }

    /// <summary>A2 序号：可见行的显示顺序（1 起），由列表排序后回写，不随任务快照变化。</summary>
    public string IndexText { get => _indexText; set => Set(ref _indexText, value); }
    public string ElapsedText { get => _elapsedText; private set => Set(ref _elapsedText, value); }
    public string AvgSpeedText { get => _avgSpeedText; private set => Set(ref _avgSpeedText, value); }
    public string SeedersText { get => _seedersText; private set => Set(ref _seedersText, value); }

    /// <summary>
    /// A17：任务已完成但目标文件/目录已不在盘上（被外部删除或移动）。
    /// 随任务快照刷新时检查；置灰显示，「删除丢失任务」一键清理。
    /// </summary>
    public bool IsMissing
    {
        get => _isMissing;
        private set
        {
            if (_isMissing == value)
            {
                return;
            }

            _isMissing = value;
            Raise(nameof(IsMissing));
            Raise(nameof(RowOpacity));
        }
    }

    /// <summary>A17：丢失行整体压暗，正常行不透明。</summary>
    public double RowOpacity => IsMissing ? 0.45 : 1.0;
    public string CategoryKey { get => _categoryKey; private set => Set(ref _categoryKey, value); }
    public string FileGlyph { get => _fileGlyph; private set => Set(ref _fileGlyph, value); }

    /// <summary>文件类型图标的浅色底块。</summary>
    public SolidColorBrush TileBrush => PaletteFor(CategoryKey).Tile;

    /// <summary>文件类型图标的实色字形。</summary>
    public SolidColorBrush GlyphBrush => PaletteFor(CategoryKey).Glyph;

    private static (SolidColorBrush Tile, SolidColorBrush Glyph) PaletteFor(string categoryKey) =>
        Palettes.TryGetValue(categoryKey, out var palette) ? palette : Palettes["general"];

    /// <summary>A6：目标文件的 shell 缩略图；null 时列表回退到扩展名字形图标。</summary>
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            _thumbnail = value;
            Raise(nameof(Thumbnail));
            Raise(nameof(ThumbVisible));
            Raise(nameof(GlyphVisible));
        }
    }

    public bool ThumbVisible => Thumbnail is not null;
    public bool GlyphVisible => Thumbnail is null;

    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public double SpeedBytesPerSecond { get => _speedBytesPerSecond; private set => Set(ref _speedBytesPerSecond, value); }

    public void Apply(DownloadTask task)
    {
        Snapshot = task.Clone();

        FileName = task.Name;
        Queue = task.Queue;
        // 「19.5 / 90 MB」：单位只写一次，90 DIP 宽的大小列也放得下；
        // 原来写「19.5 MB / 90 MB」会被截成「19.5 MB / 90…」。
        SizeText = SizePairText(task.Downloaded, task.Total);
        Status = task.State;
        StatusText = StatusTextOf(task);
        TimeLeft = RemainingText(task);
        RateText = task.Speed > 0 ? TaskNaming.FormatBytes((long)task.Speed) + "/s" : "—";
        LastTry = task.LastAttemptAt?.ToLocalTime().ToString("MM-dd HH:mm") ?? "—";
        Description = string.IsNullOrWhiteSpace(task.Note) ? "—" : task.Note!;
        Added = task.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm");
        Source = task.Source;
        Peers = task.State == DownloadState.Downloading && task.Peers > 0 ? task.Peers.ToString() : "—";
        ShareRatio = "—";
        UploadText = "—";
        SaveTo = Path.GetDirectoryName(task.Destination) ?? "—";
        ElapsedText = ElapsedSeconds > 0 ? FormatDuration(ElapsedSeconds) : "—";
        AvgSpeedText = AverageBytesPerSecond > 0 ? TaskNaming.FormatBytes((long)AverageBytesPerSecond) + "/s" : "—";
        SeedersText = task.State == DownloadState.Downloading && task.Seeders > 0 ? task.Seeders.ToString() : "—";
        IsMissing = task.State == DownloadState.Complete
            && !File.Exists(task.Destination)
            && !Directory.Exists(task.Destination);
        CategoryKey = TaskNaming.CategoryKey(task.Name, task.Category);
        FileGlyph = GlyphMap.ForExtension(task.Name, CategoryKey);
        Progress = task.ProgressPercent;
        SpeedBytesPerSecond = task.Speed;
        RequestThumbnail(task.Destination);

        Raise(nameof(StatusBrush));
        Raise(nameof(TileBrush));
        Raise(nameof(GlyphBrush));
    }

    /// <summary>下载量与总量的紧凑写法：两者按总量的量级取同一个单位。</summary>
    private static string SizePairText(long downloaded, long total)
    {
        if (total <= 0)
        {
            return TaskNaming.FormatBytes(downloaded);
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double scaled = total;
        var index = 0;
        while (scaled >= 1024 && index < units.Length - 1)
        {
            scaled /= 1024;
            index++;
        }

        var done = downloaded / Math.Pow(1024, index);
        return $"{done:0.#} / {scaled:0.#} {units[index]}";
    }

    /// <summary>A6：目标路径变化后异步刷新缩略图；结果封送回 UI 线程。</summary>
    private void RequestThumbnail(string destination)
    {
        if (string.Equals(_thumbnailPath, destination, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _thumbnailPath = destination;
        Thumbnail = null;
        if (string.IsNullOrWhiteSpace(destination) || _uiContext is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var pixels = await ThumbnailFactory.GetThumbnailPixelsAsync(destination);
            _uiContext.Post(_ =>
            {
                // 期间路径又被改过（目标变更）就丢弃这张旧图。
                if (string.Equals(_thumbnailPath, destination, StringComparison.OrdinalIgnoreCase))
                {
                    // WriteableBitmap 有线程亲和性，必须在 UI 线程创建。
                    Thumbnail = pixels is null ? null : ThumbnailFactory.ToImageSource(pixels);
                }
            }, null);
        });
    }

    /// <summary>
    /// 状态列文案：下载中/已停止时带上百分比，和 AB Download Manager 的
    /// 「39% Downloading」同一个思路 —— 不用再去看右下角的进度条。
    /// </summary>
    /// <summary>
    /// A2 下载用时（秒）：LastAttemptAt 是最近一次开始下载的时间点；
    /// 进行中按当前时间推进（随快照刷新持续更新），完成按完成时间点结算。
    /// 没有独立的 StartedAt 累计口径（暂停会重置计时），与 MDM 的单次运行用时语义一致。
    /// </summary>
    public double ElapsedSeconds
    {
        get
        {
            var task = Snapshot;
            if (task.LastAttemptAt is not { } start)
            {
                return 0;
            }

            var end = task.State == DownloadState.Downloading
                ? DateTimeOffset.Now
                : (task.CompletedAt ?? task.LastAttemptAt).Value;
            return Math.Max(0, (end - start).TotalSeconds);
        }
    }

    /// <summary>A2 平均速度：已下载字节除以单次运行用时。</summary>
    public double AverageBytesPerSecond => ElapsedSeconds > 0 ? Snapshot.Downloaded / ElapsedSeconds : 0;

    /// <summary>时长写法与剩余时间列一致：1h 5m / 5m 30s / 30s。</summary>
    private static string FormatDuration(double seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        }

        return span.TotalMinutes >= 1 ? $"{span.Minutes}m {span.Seconds}s" : $"{span.Seconds}s";
    }

    private static string StatusTextOf(DownloadTask task) => task.State switch
    {
        DownloadState.Downloading => L10n.T("下载中 {0:0}%", task.ProgressPercent),
        DownloadState.Stopped when task.Total > 0 => L10n.T("已停止 {0:0}%", task.ProgressPercent),
        DownloadState.Queued => L10n.T("排队中"),
        DownloadState.Complete => L10n.T("已完成"),
        DownloadState.Error => L10n.T("错误"),
        _ => L10n.T("未知")
    };

    private static string RemainingText(DownloadTask task)
    {
        if (task.State != DownloadState.Downloading || task.Total <= task.Downloaded)
        {
            return "—";
        }

        // 优先采用 Core 的 EWMA 速度估计（2 秒半衰期平滑）算出的 ETA：瞬时速度抖动时
        // 列表里的"剩余时间"不会来回跳。引擎刚启动还没产生估计时回退到瞬时值。
        var seconds = task.EtaSeconds is > 0
            ? (long)Math.Ceiling(task.EtaSeconds.Value)
            : task.Speed > 0 ? (long)((task.Total - task.Downloaded) / task.Speed) : 0;
        if (seconds <= 0)
        {
            return "—";
        }

        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        }

        return span.TotalMinutes >= 1 ? $"{span.Minutes}m {span.Seconds}s" : $"{span.Seconds}s";
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
        => new(Color.FromArgb(255, r, g, b));

    private void Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        Raise(name);
    }

    private void Raise(string? name)
    {
        if (name is not null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>供 UI Automation / 调试器显示的稳定文本。</summary>
    public override string ToString() => FileName;
}