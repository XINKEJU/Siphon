using System.Text;

namespace Siphon.Core;

/// <summary>一个 .ef2 块里的下载：地址，以及块里声明的来源信息与文件名。</summary>
public sealed record Ef2Entry(
    string Url,
    string? FileName,
    string? Referer,
    string? Cookie,
    string? UserAgent);

/// <summary>
/// E24：.ef2 下载列表（IDM 式文本交换格式）的解析与导出。块以单独一行 <code>&lt;</code> 开始、
/// 单独一行 <code>&gt;</code> 结束，块内第一个地址行是下载地址，其后可跟
/// <code>filename:</code> / <code>referer:</code> / <code>cookie:</code> / <code>User-Agent:</code>。
/// 行尾兼容 CRLF 与 LF，开头允许 BOM。
/// </summary>
public static class Ef2List
{
    private static readonly char[] FolderSeparators = { '/', '\\' };

    public static bool LooksLikeEf2(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (lines[i].TrimEnd('\r') == "<")
            {
                // 块的第一行必须是个地址，否则只是普通文本里的一个尖括号。
                var first = lines[i + 1].TrimEnd('\r').Trim();
                if (first.Length > 0 && Uri.TryCreate(first, UriKind.Absolute, out var uri)
                    && (uri.Scheme == "http" || uri.Scheme == "https" || uri.Scheme == "ftp" || uri.Scheme == "ftps"))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>解析全部块；不是 .ef2 文本时返回空列表。</summary>
    public static IReadOnlyList<Ef2Entry> Parse(string? text)
    {
        var entries = new List<Ef2Entry>();
        if (string.IsNullOrEmpty(text))
        {
            return entries;
        }

        var lines = text.Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            if (lines[i].TrimEnd('\r') != "<")
            {
                i++;
                continue;
            }

            string? url = null, fileName = null, referer = null, cookie = null, userAgent = null;
            for (i = i + 1; i < lines.Length && lines[i].TrimEnd('\r') != ">"; i++)
            {
                var line = lines[i].TrimEnd('\r').Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (url is null)
                {
                    url = line;
                    continue;
                }

                var colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                var key = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                switch (key.ToLowerInvariant())
                {
                    case "filename": fileName = SingleFileName(value); break;
                    case "referer": referer = value; break;
                    case "cookie": cookie = value; break;
                    case "user-agent": userAgent = value; break;
                }
            }

            // 跳过块尾的 ">"（没有块尾时到文件末尾为止，容错处理被截断的列表）。
            i++;
            if (url is { Length: > 0 } && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                entries.Add(new Ef2Entry(url, fileName, referer, cookie, userAgent));
            }
        }

        return entries;
    }

    /// <summary>
    /// 导出为 .ef2 文本。只写有值的行，块内顺序固定：地址、referer、cookie、User-Agent、filename。
    /// </summary>
    public static string Export(IEnumerable<Ef2Entry> entries)
    {
        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Url))
            {
                continue;
            }

            builder.Append("<\r\n").Append(entry.Url.Trim()).Append("\r\n");
            Append(builder, "referer: ", entry.Referer);
            Append(builder, "cookie: ", entry.Cookie);
            Append(builder, "User-Agent: ", entry.UserAgent);
            Append(builder, "filename: ", entry.FileName);
            builder.Append(">\r\n");
        }

        return builder.ToString();
    }

    private static void Append(StringBuilder builder, string prefix, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            builder.Append(prefix).Append(value.Trim()).Append("\r\n");
        }
    }

    /// <summary>
    /// 列表里显式给的文件名：去掉任何目录部分（/、\、盘符）与非法字符，保留扩展名；
    /// 清理后只剩点或空白时视为没给（交给引擎从地址推断）。
    /// </summary>
    internal static string? SingleFileName(string raw)
    {
        var trimmed = raw.Trim();
        var lastSeparator = trimmed.LastIndexOfAny(FolderSeparators);
        var tail = (lastSeparator >= 0 ? trimmed[(lastSeparator + 1)..] : trimmed).Trim();
        tail = tail.Replace(':', ' ');
        if (tail.Length >= 2 && tail[1] == ' ')
        {
            tail = tail[2..];
        }

        var sanitized = TaskNaming.SanitizeFileName(tail);
        return string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or ".." ? null : sanitized;
    }
}
