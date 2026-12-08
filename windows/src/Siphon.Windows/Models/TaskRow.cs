using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Siphon.Core;
using Siphon.Windows.Interop;
using Siphon.Windows.Services;
using Windows.UI;

namespace Siphon.Windows.Models;

/// <summary>
/// 14 列任务表的行视图模型。核心层 <see cref="DownloadTask"/> 是线程安全的纯数据，
/// 这里负责把快照格式化成界面文本并触发 PropertyChanged。
/// </summary>
public sealed class TaskRow : INotifyPropertyChanged
{
    private static readonly SolidColorBrush QueuedBrush = Frozen(148, 163, 184);
    private static readonly SolidColorBrush DownloadingBrush = Frozen(56, 189, 248);
    private static readonly SolidColorBrush StoppedBrush = Frozen(251, 191, 36);
    private static readonly SolidColorBrush CompleteBrush = Frozen(52, 211, 153);
    private static readonly SolidColorBrush ErrorBrush = Frozen(248, 113, 113);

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
    public string CategoryKey { get => _categoryKey; private set => Set(ref _categoryKey, value); }
    public string FileGlyph { get => _fileGlyph; private set => Set(ref _fileGlyph, value); }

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
        SizeText = task.Total > 0
            ? $"{TaskNaming.FormatBytes(task.Downloaded)} / {TaskNaming.FormatBytes(task.Total)}"
            : TaskNaming.FormatBytes(task.Downloaded);
        Status = task.State;
        StatusText = StatusTextOf(task.State);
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
        CategoryKey = TaskNaming.CategoryKey(task.Name, task.Category);
        FileGlyph = GlyphMap.ForExtension(task.Name, CategoryKey);
        Progress = task.ProgressPercent;
        SpeedBytesPerSecond = task.Speed;
        RequestThumbnail(task.Destination);

        Raise(nameof(StatusBrush));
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

    private static string StatusTextOf(DownloadState state) => state switch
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