using Siphon.Core;

namespace Siphon.Core.Tests;

/// <summary>P1 下沉的 LinkScanner：自由文本链接提取 + URL 语义描述。</summary>
public class LinkScannerTests
{
    // ---------- ExtractLinks ----------

    [Fact]
    public void ExtractLinks_BlankReturnsEmpty()
    {
        Assert.Empty(LinkScanner.ExtractLinks(""));
        Assert.Empty(LinkScanner.ExtractLinks("   "));
        Assert.Empty(LinkScanner.ExtractLinks(null!));
        Assert.Empty(LinkScanner.ExtractLinks("这里没有任何链接，只是一段中文。"));
    }

    [Fact]
    public void ExtractLinks_SingleHttpLink()
    {
        var links = LinkScanner.ExtractLinks("下载地址：https://example.com/file.zip 请查收");
        Assert.Single(links);
        Assert.Equal("https://example.com/file.zip", links[0]);
    }

    [Fact]
    public void ExtractLinks_TrimsTrailingPunctuation()
    {
        // 中文标点。
        var link = LinkScanner.ExtractLinks("https://example.com/a.zip。");
        Assert.Single(link);
        Assert.Equal("https://example.com/a.zip", link[0]);
        link = LinkScanner.ExtractLinks("https://example.com/a.zip）");
        Assert.Single(link);
        Assert.Equal("https://example.com/a.zip", link[0]);
        // 英文标点与引号。
        link = LinkScanner.ExtractLinks("https://example.com/a.zip,");
        Assert.Single(link);
        Assert.Equal("https://example.com/a.zip", link[0]);
        link = LinkScanner.ExtractLinks("\"https://example.com/a.zip\"");
        Assert.Single(link);
        Assert.Equal("https://example.com/a.zip", link[0]);
    }

    [Fact]
    public void ExtractLinks_DoesNotTrimPathPunctuationInside()
    {
        // 只有尾部标点会被修剪，中间的合法字符保留。
        var links = LinkScanner.ExtractLinks("https://example.com/file(1).zip");
        Assert.Single(links);
        Assert.Equal("https://example.com/file(1).zip", links[0]);
    }

    [Fact]
    public void ExtractLinks_AllFourProtocols()
    {
        var text = "http://a.example.com/x.zip https://b.example.com/y.zip "
                 + "ftp://c.example.com/z.iso sftp://d.example.com/w.tar magnet:?xt=urn:btih:abcdef1234567890";
        var links = LinkScanner.ExtractLinks(text);
        Assert.Equal(5, links.Count);
        Assert.Contains("magnet:?xt=urn:btih:abcdef1234567890", links);
        Assert.Contains("sftp://d.example.com/w.tar", links);
    }

    [Fact]
    public void ExtractLinks_DedupesCaseInsensitively()
    {
        var links = LinkScanner.ExtractLinks("https://Example.com/A.zip https://example.com/a.zip");
        Assert.Single(links);
    }

    [Fact]
    public void ExtractLinks_RejectsTooShortMatches()
    {
        // "http://a" 是 8 个字符，长度阈值 >8 会拒绝。
        Assert.Empty(LinkScanner.ExtractLinks("http://a "));
        Assert.Empty(LinkScanner.ExtractLinks("ftp://ab"));
    }

    [Fact]
    public void ExtractLinks_MultipleLinksKeepOrderAndDedupe()
    {
        var links = LinkScanner.ExtractLinks(
            "https://a.com/first.zip；https://b.com/second.zip，https://a.com/first.zip");
        Assert.Equal(2, links.Count);
        Assert.Equal("https://a.com/first.zip", links[0]);
        Assert.Equal("https://b.com/second.zip", links[1]);
    }

    // ---------- DescribeUrl ----------

    [Fact]
    public void DescribeUrl_Magnet()
    {
        var text = LinkScanner.DescribeUrl("magnet:?xt=urn:btih:deadbeef");
        Assert.Contains("磁力链接", text);
    }

    [Fact]
    public void DescribeUrl_Ed2k()
    {
        var text = LinkScanner.DescribeUrl("ed2k://|file|movie.mp4|1024|abcd|/");
        Assert.Contains("ed2k", text);
    }

    [Fact]
    public void DescribeUrl_Ftp()
    {
        Assert.Contains("FTP", LinkScanner.DescribeUrl("ftp://files.example.com/data.iso"));
    }

    [Fact]
    public void DescribeUrl_UnparsableStillDownloadable()
    {
        var text = LinkScanner.DescribeUrl("not a url");
        Assert.Contains("仍可尝试", text);
    }

    [Fact]
    public void DescribeUrl_NoFileNameInPath()
    {
        var text = LinkScanner.DescribeUrl("https://example.com/");
        Assert.Contains("按服务器返回的名字", text);
    }

    [Fact]
    public void DescribeUrl_VideoExtension()
    {
        var text = LinkScanner.DescribeUrl("https://cdn.example.com/movie%20night.mkv");
        Assert.Contains("视频", text);
        // URL 解码后的文件名会出现在提示里。
        Assert.Contains("movie night.mkv", text);
    }

    [Fact]
    public void DescribeUrl_CompressedExtension()
    {
        var text = LinkScanner.DescribeUrl("https://example.com/setup.exe");
        Assert.Contains("软件", text);
        Assert.Contains("setup.exe", text);
    }

    [Fact]
    public void DescribeUrl_TorrentExtension()
    {
        var text = LinkScanner.DescribeUrl("https://example.com/ubuntu.torrent");
        Assert.Contains("种子", text);
    }

    [Fact]
    public void DescribeUrl_UnknownExtensionFallsBackToFile()
    {
        var text = LinkScanner.DescribeUrl("https://example.com/thing.xyz");
        Assert.Contains("文件", text);
    }
}
