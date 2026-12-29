namespace Siphon.Core.Tests;

/// <summary>
/// H17：种子内文件搜索的模式——空查询、路径子串、文件名通配、/…/ 正则。
/// </summary>
public class TorrentFileFilterTests
{
    private static readonly string[] Files =
    {
        "Season 1/S01E01.mkv", "Season 1/S01E02.MKV", "Season 1/subs/s01e01.zh.srt", "README.txt", "cover.jpg"
    };

    private static string[] Search(string? query) =>
        TorrentFileFilter.Apply(query, Files, f => f).ToArray();

    [Fact]
    public void EmptyQuery_ReturnsEverything()
    {
        Assert.Equal(5, Search(null).Length);
        Assert.Equal(5, Search("").Length);
        Assert.Equal(5, Search("   ").Length);
    }

    [Fact]
    public void PlainText_MatchesPathSubstringCaseInsensitively()
    {
        Assert.Equal(2, Search("s01e01").Length);
        Assert.Equal(3, Search("season 1/").Length);
        Assert.Equal(1, Search("README").Length);
    }

    [Fact]
    public void Wildcard_MatchesFileNameOnly()
    {
        Assert.Equal(2, Search("*.mkv").Length);
        Assert.Equal(1, Search("*e02*").Length);
        // 通配只看文件名，所以目录名里的 "season" 不应命中任何文件。
        Assert.Equal(0, Search("season*").Length);
        Assert.Equal(1, Search("s01e01.*.srt").Length);
        Assert.Equal(0, Search("s01e0?.srt").Length); // 没有形如 s01e0X.srt 的文件名
    }

    [Fact]
    public void Regex_MatchesWholePath()
    {
        Assert.Equal(1, Search("/\\.srt$/").Length);
        Assert.Equal(2, Search("/^season 1\\/s01e0[12]/").Length);
        Assert.Equal(1, Search("/\\.(jpg|png)$/").Length);
    }

    [Fact]
    public void InvalidRegex_MatchesNothingInsteadOfThrowing()
    {
        Assert.Equal(0, Search("/([unclosed/").Length);
    }

    [Fact]
    public void SpecialRegexCharactersInPlainText_AreLiteral()
    {
        // 不带定界斜杠的普通文本不做正则解释，所以 "(" 不会抛，只会字面匹配。
        Assert.Equal(0, Search("(").Length);
        Assert.Equal(1, Search("s01e01.zh").Length);
    }
}
