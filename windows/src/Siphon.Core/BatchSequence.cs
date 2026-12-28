using System.Text;
using System.Text.RegularExpressions;

namespace Siphon.Core;

/// <summary>
/// A6：批量序列生成器（对齐 macOS BatchBuilder）：
/// <c>{001..010}</c> / <c>{1..10..2}</c> 数字序列、<c>{a,b,c}</c> 枚举，
/// 支持模板中多个占位符的笛卡尔积，最多展开 1000 条防止误操作刷屏。
/// </summary>
public static class BatchSequence
{
    public const int MaxUrls = 1000;

    private static readonly Regex Pattern = new(@"\{([^{}]+)\}", RegexOptions.Compiled);

    public static bool HasTemplate(string text) => Pattern.IsMatch(text);

    public static IReadOnlyList<string> Expand(string template)
    {
        if (string.IsNullOrWhiteSpace(template) || !HasTemplate(template))
        {
            return string.IsNullOrWhiteSpace(template)
                ? Array.Empty<string>()
                : new[] { template.Trim() };
        }

        var results = new List<string> { template.Trim() };
        foreach (Match match in Pattern.Matches(template.Trim()))
        {
            var options = ExpandToken(match.Groups[1].Value);
            if (options.Count == 0)
            {
                continue;
            }

            var next = new List<string>();
            foreach (var current in results)
            {
                foreach (var option in options)
                {
                    next.Add(current.Replace(match.Value, option, StringComparison.Ordinal));
                    if (next.Count > MaxUrls)
                    {
                        throw new ArgumentException(L10n.T("批量序列展开超过 {0} 条上限", MaxUrls));
                    }
                }
            }

            results = next;
        }

        return results;
    }

    private static IReadOnlyList<string> ExpandToken(string token)
    {
        var range = token.Split("..");
        if (range.Length is 2 or 3 &&
            int.TryParse(range[0], out var start) && int.TryParse(range[1], out var end))
        {
            var step = range.Length == 3 && int.TryParse(range[2], out var parsedStep) && parsedStep != 0
                ? parsedStep
                : end >= start ? 1 : -1;
            var width = range[0].TrimStart('0').Length != range[0].Length ? range[0].Length : 0;
            var values = new List<string>();
            for (var value = start; step > 0 ? value <= end : value >= end; value += step)
            {
                values.Add(width > 0 ? value.ToString($"D{width}") : value.ToString());
                if (values.Count > MaxUrls)
                {
                    throw new ArgumentException(L10n.T("批量序列展开超过 {0} 条上限", MaxUrls));
                }
            }

            return values;
        }

        var choices = token.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return choices;
    }
}
