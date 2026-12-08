using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Storage;

namespace Siphon.Windows;

/// <summary>
/// A15 Quick Look 预览窗：图片与纯文本在应用内直接显示，其他类型引导用默认应用打开。
/// 不做缓存，每次都读取磁盘上的真实文件。
/// </summary>
public sealed partial class PreviewWindow : Window
{
    private const long MaxTextBytes = 512 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico", ".tif", ".tiff"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".json", ".xml", ".csv", ".tsv", ".ini", ".cfg", ".conf",
        ".yaml", ".yml", ".html", ".htm", ".css", ".js", ".ts", ".cs", ".py", ".ps1",
        ".bat", ".cmd", ".sh", ".c", ".h", ".cpp", ".hpp", ".java", ".sql", ".toml", ".srt", ".nfo"
    };

    private string? _path;
    private readonly Window? _owner;

    public PreviewWindow(Window? owner = null)
    {
        _owner = owner;
        InitializeComponent();
        Title = "Siphon 预览";
        ConfigureWindow();
    }

    public async void ShowFor(string path)
    {
        _path = path;
        FileNameText.Text = Path.GetFileName(path);
        PathText.Text = path;

        if (Directory.Exists(path))
        {
            ShowUnsupported("这是文件夹，无法在应用内预览。");
            Activate();
            return;
        }

        var extension = Path.GetExtension(path);
        if (ImageExtensions.Contains(extension))
        {
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                using var stream = await file.OpenReadAsync();
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                PreviewImage.Source = bitmap;
                PreviewImage.Visibility = Visibility.Visible;
                PreviewText.Visibility = Visibility.Collapsed;
                UnsupportedPanel.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                ShowUnsupported($"图片加载失败：{ex.Message}");
            }
        }
        else if (TextExtensions.Contains(extension))
        {
            try
            {
                PreviewText.Text = await ReadTextAsync(path);
                PreviewText.Visibility = Visibility.Visible;
                PreviewImage.Visibility = Visibility.Collapsed;
                UnsupportedPanel.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                ShowUnsupported($"文本读取失败：{ex.Message}");
            }
        }
        else
        {
            ShowUnsupported($"「{extension}」类型暂不支持应用内预览。可点击右上角“用默认应用打开”。");
        }

        Activate();
    }

    private static async Task<string> ReadTextAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = (int)Math.Min(stream.Length, MaxTextBytes);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read, length - read));
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        if (stream.Length > MaxTextBytes)
        {
            text += $"\n\n… 文件较大，仅显示前 {MaxTextBytes / 1024} KB。";
        }

        return text;
    }

    private void ShowUnsupported(string message)
    {
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewText.Visibility = Visibility.Collapsed;
        UnsupportedText.Text = message;
        UnsupportedPanel.Visibility = Visibility.Visible;
    }

    private void ConfigureWindow()
    {
        Siphon.Windows.Interop.WindowSizing.Apply(this, 760, 600, _owner);
    }

    private void OpenDefault_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_path))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = _path, UseShellExecute = true });
        }
        catch
        {
            // 没有关联程序时保持预览窗。
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
