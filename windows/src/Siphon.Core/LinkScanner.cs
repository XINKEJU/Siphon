using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// 自由文本中的可下载链接识别与 URL 语义描述（Link Grabber / 剪贴板导入 / 添加对话框共用）。
/// P1 重构自 MainWindow.Adding.cs 的纯逻辑下沉：只做字符串处理，不依赖任何 UI 框架。
/// </summary>
public static class LinkScanner
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>Link Grabber / 剪贴板导入使用的链接识别（http/https/ftp/sftp/magnet）。</summary>
    private static readonly Regex LinkPattern = new(
        @"(https?://[^\s""'<>，。、；：！？（）【】《》」』]+"
        + @"|ftp://[^\s""'<>，。、；：！？（）【】《》」』]+"
        + @"|sftp://[^\s""'<>，。、；：！？（）【】《》」』]+"
        + @"|magnet:\?[^\s""'<>，。、；：！？（）【】《》」』]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    /// <summary>识别后修剪链接尾部的中英文标点。</summary>
    private static readonly char[] LinkTrimChars =
    {
        '。', '，', '、', '；', '：', '！', '？', '）', '】', '》', '」', '』',
        '"', '\'', '>', ']', ')', ',', '.', ';', ':', '!'
    };

    /// <summary>
    /// 从自由文本中提取可下载链接：按正则识别、修剪尾部标点、按长度与忽略大小写去重。
    /// </summary>
    public static List<string> ExtractLinks(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (Match match in LinkPattern.Matches(text))
        {
            var link = match.Value.Trim().TrimEnd(LinkTrimChars);
            if (link.Length > 8 && !result.Contains(link, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(link);
            }
        }

        return result;
    }

    /// <summary>添加对话框底部的识别结果：链接类型 + 推断出的文件名。</summary>
    public static string DescribeUrl(string url)
    {
        if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return L10n.T("识别为 磁力链接 · 任务名会在拿到元数据后确定。");
        }

        if (url.StartsWith("ed2k://", StringComparison.OrdinalIgnoreCase))
        {
            return L10n.T("识别为 ed2k 链接 · 文件名由链接携带。");
        }

        if (url.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase))
        {
            return L10n.T("识别为 FTP 下载。");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return L10n.T("地址格式可能不完整，仍可尝试开始下载。");
        }

        var name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(name))
        {
            return L10n.T("未能从地址推断文件名，将按服务器返回的名字保存。");
        }

        var label = TaskNaming.CategoryKey(name, null) switch
        {
            "video" => L10n.T("视频"),
            "music" => L10n.T("音乐"),
            "documents" => L10n.T("文档"),
            "compressed" => L10n.T("压缩包"),
            "programs" => L10n.T("软件"),
            "torrents" => L10n.T("种子"),
            _ => L10n.T("文件")
        };

        return L10n.T("识别为 {0} · 保存为 {1}", label, name);
    }
}
