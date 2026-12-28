using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// H17：种子内文件搜索。空查询 = 全部；<code>/…/</code> = 正则；含 <code>*</code> 或 <code>?</code> = 通配
/// （只匹配文件名）；其余 = 路径子串。全部不区分大小写；非法正则按"不匹配"处理而不是抛出。
/// </summary>
public static class TorrentFileFilter
{
    private static readonly TimeSpan RegexBudget = TimeSpan.FromMilliseconds(250);
    private static readonly char[] Wildcards = { '*', '?' };

    public static bool Matches(string? query, string path)
    {
        var text = query?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (text.Length > 2 && text[0] == '/' && text[^1] == '/')
        {
            return TryRegex(path, text[1..^1]);
        }

        if (text.IndexOfAny(Wildcards) >= 0)
        {
            var name = Path.GetFileName(path);
            return TryRegex(name, "^" + Regex.Escape(text).Replace(@"\*", ".*").Replace(@"\?", ".") + "$");
        }

        return path.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    public static IEnumerable<T> Apply<T>(string? query, IEnumerable<T> items, Func<T, string> pathOf) =>
        items.Where(item => Matches(query, pathOf(item)));

    private static bool TryRegex(string input, string pattern)
    {
        try
        {
            return Regex.IsMatch(input, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexBudget);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
