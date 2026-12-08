namespace Siphon.Windows.Services;

/// <summary>
/// E8：分类 / 角色 → Fluent Icons 字形统一映射表。
/// 主导航、任务行、详情页都从这里取字形，不再各自散落硬编码。
/// </summary>
public static class GlyphMap
{
    public const string DefaultFile = "\uE896";        // File
    public const string DefaultFolder = "\uE8B7";      // Folder

    private static readonly Dictionary<string, string> Categories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["all"] = "\uE8A9",           // ViewAll：全部下载
        ["unfinished"] = "\uE898",    // CheckMark 之外的进行中：Sync
        ["finished"] = "\uE930",      // Completed
        ["queues"] = "\uE8FD",        // Process / 队列
        ["general"] = "\uE8A5",       // Document：常规
        ["video"] = "\uE8B2",         // Video
        ["music"] = "\uE8D6",         // MusicInfo
        ["image"] = "\uEB9F",         // Photo2：图片
        ["documents"] = "\uE8A5",     // Document：文档
        ["archive"] = "\uE7B8",       // ZipFolder：压缩包
        ["compressed"] = "\uE7B8",    // ZipFolder
        ["program"] = "\uE7B8",       // Archive 兼容：软件
        ["programs"] = "\uE77B",      // CommandPrompt / 终端：软件
        ["torrents"] = "\uE896",      // File：种子
        ["torrent"] = "\uE896",
        ["magnet"] = "\uE946",        // Puzzle / 磁力
        ["download"] = "\uE896",      // Download
        ["queue"] = "\uE8FD",
        ["settings"] = "\uE713",      // Setting
        ["search"] = "\uE721",        // Search
        ["folder"] = "\uE8B7"         // Folder
    };

    /// <summary>按分类键取字形；未识别的分类回退到常规文件字形。</summary>
    public static string ForCategory(string? categoryKey)
    {
        if (string.IsNullOrWhiteSpace(categoryKey))
        {
            return DefaultFile;
        }

        return Categories.TryGetValue(categoryKey, out var glyph) ? glyph : DefaultFile;
    }

    /// <summary>按扩展名取字形；与 TaskNaming.CategoryKey 的分类口径一致。</summary>
    public static string ForExtension(string? fileName, string? categoryKey = null)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "mp4" or "mkv" or "avi" or "mov" or "wmv" or "flv" or "webm" => "\uE8B2",   // Video
            "mp3" or "flac" or "wav" or "aac" or "m4a" or "ogg" or "wma" => "\uE8D6",   // MusicInfo
            "jpg" or "jpeg" or "png" or "gif" or "bmp" or "webp" or "svg" => "\uEB9F",  // Photo2
            "zip" or "rar" or "7z" or "tar" or "gz" or "xz" or "iso" => "\uE7B8",       // ZipFolder
            "pdf" or "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx"
                or "txt" or "md" => "\uE8A5",                                            // Document
            "exe" or "msi" or "msix" or "appx" => "\uE77B",                              // CommandPrompt
            "torrent" => "\uE896",                                                       // File
            _ => ForCategory(categoryKey)
        };
    }
}
