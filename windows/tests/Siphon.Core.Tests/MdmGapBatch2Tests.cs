using Siphon.Core;

namespace Siphon.Core.Tests;

/// <summary>
/// 「遗留差距项」批次（A16/A17/C6/D13/E21/E22/E23/E24/E25/G12/H9/H15/H17/H18/H19/
/// K11/L11/M13/O11/O12/P3/P5）的核心逻辑单测。UI 与安装器部分不在此覆盖。
/// </summary>
public static class MdmGapBatch2Tests
{
    [Fact]
    public static void VideoPageDetector_TikTokShortLinks_ArePages()
    {
        Assert.True(VideoPageDetector.IsPage("https://www.tiktok.com/@user/video/7300000000000000000"));
        Assert.True(VideoPageDetector.IsPage("https://www.tiktok.com/t/AbCdEfG/"));
        Assert.True(VideoPageDetector.IsPage("https://vm.tiktok.com/ZMabcdef/"));
        Assert.True(VideoPageDetector.IsPage("https://vt.tiktok.com/ZS6abc/"));
    }

    [Fact]
    public static void VideoPageDetector_FacebookAndTumblr_ArePages()
    {
        Assert.True(VideoPageDetector.IsPage("https://www.facebook.com/watch/?v=123456789"));
        Assert.True(VideoPageDetector.IsPage("https://www.facebook.com/reel/998877665544"));
        Assert.True(VideoPageDetector.IsPage("https://www.facebook.com/share/r/AbCdEf/"));
        Assert.True(VideoPageDetector.IsPage("https://fb.watch/xYzAbCdE/"));
        Assert.True(VideoPageDetector.IsPage("https://someblog.tumblr.com/post/700000000000"));
        // 媒体文件服务器本身是文件，不是页面。
        Assert.False(VideoPageDetector.IsPage("https://va.media.tumblr.com/tumblr_xyz123.mp4"));
    }

    [Fact]
    public static void VideoPageDetector_PlainFiles_AreNotPages()
    {
        Assert.False(VideoPageDetector.IsPage("https://example.com/files/archive.zip"));
        Assert.False(VideoPageDetector.IsPage("https://example.com/"));
        Assert.False(VideoPageDetector.IsPage("not a url"));
        Assert.False(VideoPageDetector.IsPage(""));
    }

    [Fact]
    public static void SiteRule_SuffixMatch_AndApply()
    {
        var rule = new SiteRule
        {
            Site = "github.com",
            UserAgent = "CorpAgent/1.0",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Referer"] = "https://github.com/",
                ["X-Extra"] = "1"
            },
            Proxy = "http://127.0.0.1:8080"
        };

        Assert.True(rule.Matches("https://github.com/x/repo/releases/download/v1/a.zip"));
        Assert.True(rule.Matches("https://api.github.com/repos/a/b/releases"));
        Assert.False(rule.Matches("https://github.com.evil.example.com/file.zip"));
        Assert.False(rule.Matches("magnet:?xt=urn:btih:abc"));

        var task = new DownloadTask { Source = "https://github.com/a.zip" };
        task.Headers["Referer"] = "https://keep.me/";
        Assert.True(SiteRuleSet.Apply(task, rule));
        Assert.Equal("CorpAgent/1.0", task.Headers["User-Agent"]);
        // 任务已有同名头时不覆盖。
        Assert.Equal("https://keep.me/", task.Headers["Referer"]);
        Assert.Equal("1", task.Headers["X-Extra"]);
        Assert.Equal("http://127.0.0.1:8080", task.Proxy);
    }

    [Fact]
    public static void SiteRuleSet_MatchReturnsFirstHit()
    {
        var rules = new List<SiteRule>
        {
            new() { Site = "example.org" },
            new() { Site = "example.com" }
        };
        Assert.Equal("example.com", SiteRuleSet.Match(rules, "https://www.example.com/f.bin")?.Site);
        Assert.Null(SiteRuleSet.Match(rules, "https://other.net/f.bin"));
    }

    [Fact]
    public static void SiteTrust_EmptyThumbprint_TrustsAnyCertForHost()
    {
        SiphonConfig config = new();
        config.SiteTrustedCertificates["nas.corp.local"] = "";
        config.SiteTrustedCertificates["strict.corp.local"] = "00112233445566778899AABBCCDDEEFF00112233";
        SiteTrust.Apply(config);

        Assert.True(SiteTrust.HasEntry("nas.corp.local"));
        Assert.False(SiteTrust.HasEntry("other.local"));

        var cert = SelfSignedCert("nas.corp.local");
        var errors = System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors;
        // 空指纹 = 信任该站任意证书。
        Assert.True(SiteTrust.Check("nas.corp.local", cert, errors));
        // 其他站点不受影响。
        Assert.False(SiteTrust.Check("other.local", cert, errors));
        // 系统校验通过时无条件放行。
        Assert.True(SiteTrust.Check("unknown.local", cert, System.Net.Security.SslPolicyErrors.None));
        // 指纹记录的站点只放行匹配指纹。
        Assert.False(SiteTrust.Check("strict.corp.local", cert, errors));
    }

    [Fact]
    public static void PublicTrackers_DefaultList_AndDisabled()
    {
        var config = new SiphonConfig { PublicTrackersEnabled = true, PublicTrackersCustom = "udp://custom.example:6969/announce" };
        PublicTrackers.Apply(config);
        var value = PublicTrackers.BtTrackerValue();
        Assert.True(value.Contains("tracker.opentrackr.org", StringComparison.Ordinal));
        Assert.True(value.Contains("udp://custom.example:6969/announce", StringComparison.Ordinal));

        config.PublicTrackersEnabled = false;
        PublicTrackers.Apply(config);
        Assert.Equal("", PublicTrackers.BtTrackerValue());

        // 恢复默认（避免影响其他用例）。
        PublicTrackers.Apply(new SiphonConfig());
    }

    [Fact]
    public static void Ef2List_Filename_SanitizesFolderParts()
    {
        Assert.Equal("clip.mp4", Ef2List.SingleFileName("C:\\Users\\dl\\Downloads\\clip.mp4"));
        Assert.Equal("clip.mp4", Ef2List.SingleFileName("/var/tmp/clip.mp4"));
        // 仅点号的非法名会被清洗成兜底名，而不会被原样使用。
        Assert.True(Ef2List.SingleFileName("...") is not "...");
    }

    [Fact]
    public static void TaskRecord_PostData_RoundTrips()
    {
        var task = new DownloadTask
        {
            Source = "https://example.com/download.php",
            Name = "file.bin",
            PostData = "link=abc&submit=Download"
        };
        var record = TaskRecord.FromTask(task);
        Assert.Equal("link=abc&submit=Download", record.PostData);
        var restored = record.ToTask();
        Assert.Equal("link=abc&submit=Download", restored.PostData);
    }

    [Fact]
    public static void CrashReporter_WritesReportAndModuleIndex()
    {
        var path = CrashReporter.WriteReport("test-report", new InvalidOperationException("boom"));
        Assert.True(path is not null && File.Exists(path));
        var text = File.ReadAllText(path!);
        Assert.True(text.Contains("test-report", StringComparison.Ordinal));
        Assert.True(text.Contains("InvalidOperationException", StringComparison.Ordinal));

        var directory = Path.GetDirectoryName(path)!;
        var stamp = Path.GetFileNameWithoutExtension(path!)["crash-".Length..];
        var modules = Path.Combine(directory, $"crash-{stamp}.modules.txt");
        Assert.True(File.Exists(modules));
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 SelfSignedCert(string host)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            $"CN={host}", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
    }
}
