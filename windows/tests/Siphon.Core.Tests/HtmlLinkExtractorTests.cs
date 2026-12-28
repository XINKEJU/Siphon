using Siphon.Core;

namespace Siphon.Core.Tests;

/// <summary>MDM F1：HTML 页面链接抓取（href/src/srcset/meta refresh + 相对地址解析）。</summary>
public class HtmlLinkExtractorTests
{
    [Fact]
    public void Extract_BlankHtmlReturnsEmpty()
    {
        Assert.Empty(HtmlLinkExtractor.Extract("", "https://example.com/"));
        Assert.Empty(HtmlLinkExtractor.Extract("   ", "https://example.com/"));
    }

    [Fact]
    public void Extract_AbsoluteHrefAndSrc()
    {
        var html = """
            <a href="https://example.com/file.zip">下载</a>
            <img src="https://cdn.example.com/pic.png">
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Equal(2, links.Count);
        Assert.Contains("https://example.com/file.zip", links);
        Assert.Contains("https://cdn.example.com/pic.png", links);
    }

    [Fact]
    public void Extract_ResolvesRelativeAgainstBaseUrl()
    {
        var html = """
            <a href="files/a.zip">A</a>
            <img src="/img/b.png">
            <a href="../c.msi">C</a>
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/pages/index.html");
        Assert.Equal(3, links.Count);
        Assert.Contains("https://example.com/pages/files/a.zip", links);
        Assert.Contains("https://example.com/img/b.png", links);
        Assert.Contains("https://example.com/c.msi", links);
    }

    [Fact]
    public void Extract_BaseTagOverridesBaseUrl()
    {
        var html = """
            <base href="https://mirror.example.org/assets/">
            <a href="setup.exe">安装包</a>
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Single(links);
        Assert.Equal("https://mirror.example.org/assets/setup.exe", links[0]);
    }

    [Fact]
    public void Extract_MetaRefreshBothAttributeOrders()
    {
        var html = """
            <meta http-equiv="refresh" content="0;url=https://example.com/new.zip">
            <meta content="2; url='https://example.com/other.zip'" http-equiv="refresh">
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Equal(2, links.Count);
        Assert.Contains("https://example.com/new.zip", links);
        Assert.Contains("https://example.com/other.zip", links);
    }

    [Fact]
    public void Extract_SrcSetAddsEachCandidate()
    {
        var html = """
            <img srcset="https://cdn.example.com/a-480.png 480w, https://cdn.example.com/a-1080.png 1080w">
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Equal(2, links.Count);
        Assert.Contains("https://cdn.example.com/a-480.png", links);
        Assert.Contains("https://cdn.example.com/a-1080.png", links);
    }

    [Fact]
    public void Extract_DedupesIgnoringFragmentAndCase()
    {
        var html = """
            <a href="https://example.com/File.zip#top">一</a>
            <a href="https://example.com/file.zip">二</a>
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Single(links);
        Assert.Equal("https://example.com/File.zip", links[0]);
    }

    [Fact]
    public void Extract_FiltersNonDownloadableValues()
    {
        var html = """
            <a href="#section">锚点</a>
            <a href="javascript:void(0)">脚本</a>
            <a href="mailto:a@example.com">邮件</a>
            <a href="tel:+8613800000000">电话</a>
            <img src="data:image/png;base64,AAAA">
            <a href="blob:https://example.com/xyz">Blob</a>
            """;
        Assert.Empty(HtmlLinkExtractor.Extract(html, "https://example.com/"));
    }

    [Fact]
    public void Extract_SkipsScriptStyleAndComments()
    {
        var html = """
            <!-- <a href="https://example.com/in-comment.zip">注释里</a> -->
            <script>const url = "https://example.com/in-script.zip";</script>
            <style>body { background: url(https://example.com/in-style.png); }</style>
            <a href="https://example.com/real.zip">真实链接</a>
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Single(links);
        Assert.Equal("https://example.com/real.zip", links[0]);
    }

    [Fact]
    public void Extract_MagnetLinksPassThrough()
    {
        var html = """
            <a href="magnet:?xt=urn:btih:deadbeef&dn=ubuntu.iso">种子</a>
            """;
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Single(links);
        Assert.Equal("magnet:?xt=urn:btih:deadbeef&dn=ubuntu.iso", links[0]);
    }

    [Fact]
    public void Extract_FtpLinksPassThroughAndUnknownSchemesRejected()
    {
        var html = """
            <a href="ftp://files.example.com/data.iso">FTP</a>
            <a href="ftp://files.example.com/other.iso">FTP 重复去 fragment</a>
            """;
        // 第二条相对地址解析后仍是 ftp；两条 URL 不同，都会保留。
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Equal(2, links.Count);

        var weird = """<a href="some-scheme://host/file.zip">未知协议</a>""";
        Assert.Empty(HtmlLinkExtractor.Extract(weird, "https://example.com/"));
    }

    [Fact]
    public void Extract_WithoutBaseUrlDropsRelativeLinks()
    {
        var html = """<a href="files/a.zip">相对</a><a href="https://ok.example.com/x.zip">绝对</a>""";
        var links = HtmlLinkExtractor.Extract(html, "");
        Assert.Single(links);
        Assert.Equal("https://ok.example.com/x.zip", links[0]);
    }

    [Fact]
    public void Extract_DecodesHtmlEntities()
    {
        var html = """<a href="https://example.com/a&amp;b.zip?x=1&amp;y=2">实体</a>""";
        var links = HtmlLinkExtractor.Extract(html, "https://example.com/");
        Assert.Single(links);
        Assert.Equal("https://example.com/a&b.zip?x=1&y=2", links[0]);
    }

    [Fact]
    public void Extract_WithoutBaseUrlStillResolvesMetaRefreshAbsolute()
    {
        var html = """<meta http-equiv="refresh" content="0;url=https://example.com/go.zip">""";
        var links = HtmlLinkExtractor.Extract(html, null!);
        Assert.Single(links);
        Assert.Equal("https://example.com/go.zip", links[0]);
    }
}
