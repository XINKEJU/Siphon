using System.Globalization;

namespace Siphon.Core;

/// <summary>
/// UI 字面量本地化助手。key 即中文原文（与 macOS MDMI18n.t 同一口径）：
/// 中文目录按恒等映射命中原文，英文与机器语言目录读 ui-translations.tsv 的译文，
/// 全部未命中时回退 key 本身，行为与迁移前完全一致。
/// </summary>
public static class L10n
{
    /// <summary>查询当前语言文案；未命中回退英文，英文也未命中返回原文。</summary>
    public static string T(string key, params object?[] args)
        => Localization.Shared.Get(key, args);

    /// <summary>查询指定语言文案；未命中回退英文，英文也未命中返回原文。</summary>
    public static string TFor(string? language, string key, params object?[] args)
        => Localization.Shared.GetForLanguage(language, key, args);
}
