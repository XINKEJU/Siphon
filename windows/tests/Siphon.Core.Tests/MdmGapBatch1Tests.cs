namespace Siphon.Core.Tests;

/// <summary>
/// MDM 差距补齐·第一批：G9 仅字幕 / G10 音轨语言 / L12 MCP download_video / L13 resume --checksum。
/// 全部是纯逻辑，或队列保持停止（QueueRunning=false）的真实 DownloadManager——无网络、无引擎启动。
/// </summary>
public class MdmGapBatch1Tests
{
    private static string Join(List<string> args) => string.Join(' ', args);

    // ---- G9：仅字幕 ----

    [Fact]
    public void SubsOnly_AddsSkipDownloadAndDefaultsToAllLanguages()
    {
        var text = Join(YtDlpOptionsBuilder.BuildArguments(new YtDlpTaskOptions { SubsOnly = true }));
        Assert.Contains("--write-subs", text);
        Assert.Contains("--sub-langs all", text);
        Assert.Contains("--skip-download", text);
    }

    [Fact]
    public void SubsOnly_RespectsChosenLanguageAndDropsEmbedSectionsLive()
    {
        var text = Join(YtDlpOptionsBuilder.BuildArguments(new YtDlpTaskOptions
        {
            SubsOnly = true,
            SubsLang = "en,zh-Hans",
            EmbedSubs = true,
            SectionStart = "10",
            SectionEnd = "20",
            Live = true
        }));
        Assert.Contains("--sub-langs en,zh-Hans", text);
        Assert.DoesNotContain("--embed-subs", text);
        Assert.DoesNotContain("--download-sections", text);
        Assert.DoesNotContain("--live-from-start", text);
    }

    [Fact]
    public void RegularDownload_NeverAddsSkipDownload()
    {
        var text = Join(YtDlpOptionsBuilder.BuildArguments(new YtDlpTaskOptions { SubsLang = "en", EmbedSubs = true }));
        Assert.DoesNotContain("--skip-download", text);
        Assert.Contains("--embed-subs", text);
    }

    [Fact]
    public void SubsOnlyAndAudioLanguage_RoundTripThroughJson()
    {
        var back = YtDlpTaskOptions.FromJson(new YtDlpTaskOptions { SubsOnly = true, SubsLang = "en", AudioLang = "ja" }.ToJson());
        Assert.NotNull(back);
        Assert.True(back!.SubsOnly);
        Assert.Equal("en", back.SubsLang);
        Assert.Equal("ja", back.AudioLang);
    }

    // ---- G10：音轨语言 ----

    [Fact]
    public void AudioLanguage_PrefersTrackThenFallsBackToAnyAudio()
    {
        Assert.Equal(
            "bestvideo[height<=1080]+bestaudio[language~='^(zh)(-.*)?']/bestvideo[height<=1080]+bestaudio/best[height<=1080]",
            YtDlpOptionsBuilder.FormatSelector("1080p", "zh"));
    }

    [Fact]
    public void AudioLanguage_BestQualityStillApplies()
    {
        var format = YtDlpOptionsBuilder.FormatSelector(null, "en");
        Assert.NotNull(format);
        Assert.Contains("bestaudio[language~='^(en)(-.*)?']", format!);
        Assert.Contains("/bestvideo+bestaudio/best", format!);
    }

    [Fact]
    public void NoAudioLanguage_KeepsLegacySelector()
    {
        Assert.Null(YtDlpOptionsBuilder.FormatSelector("best"));
        Assert.Null(YtDlpOptionsBuilder.FormatSelector(null));
        Assert.Equal("bestvideo[height<=720]+bestaudio/best[height<=720]", YtDlpOptionsBuilder.FormatSelector("720p"));
        Assert.Equal(YtDlpOptionsBuilder.FormatSelector("720p"), YtDlpOptionsBuilder.FormatSelector("720p", null));
    }

    [Fact]
    public void AudioLanguage_CustomFormatExpressionPassesThrough()
    {
        const string custom = "bv*[vcodec^=av01]+ba";
        Assert.Equal(custom, YtDlpOptionsBuilder.FormatSelector(custom, "zh"));
    }

    [Fact]
    public void NormalizeLanguage_StripsUnsafeCharactersAndTakesFirstCode()
    {
        Assert.Equal("zh-Hans", YtDlpOptionsBuilder.NormalizeLanguage("zh-Hans,zh-CN"));
        Assert.Equal("pt", YtDlpOptionsBuilder.NormalizeLanguage("pt']"));
        Assert.Null(YtDlpOptionsBuilder.NormalizeLanguage("   "));
        Assert.Null(YtDlpOptionsBuilder.NormalizeLanguage("中文"));
        Assert.Null(YtDlpOptionsBuilder.NormalizeLanguage("this-language-code-is-far-too-long"));
    }

    [Fact]
    public void BuildArguments_EmitsAudioAwareFormatSelector()
    {
        var text = Join(YtDlpOptionsBuilder.BuildArguments(new YtDlpTaskOptions { Quality = "720p", AudioLang = "ja" }));
        Assert.Contains("-f bestvideo[height<=720]+bestaudio[language~='^(ja)(-.*)?']", text);
    }

    // ---- L12：MCP download_video ----

    [Fact]
    public void McpToolNames_IncludeDownloadVideo()
    {
        Assert.Equal(8, McpServer.ToolNames.Length);
        Assert.True(McpServer.ToolNames.Contains("download_video"));
    }

    // ---- F12：.torrent 链接作为普通文件下载 ----

    [Fact]
    public void TorrentLink_DefaultsToTorrentProtocol_UnlessSaveAsFilesIsOn()
    {
        const string link = "https://example.com/ubuntu.torrent";
        WithManager((manager, config) =>
        {
            Assert.Equal("torrent", manager.Add(link).Protocol);

            config.SaveTorrentLinksAsFiles = true;
            var asFile = manager.Add(link);
            Assert.Equal("https", asFile.Protocol);
            Assert.Equal("ubuntu.torrent", asFile.Name);

            // 显式指定引擎 / magnet: / 本地文件不受开关影响。
            Assert.Equal("torrent", manager.Add(link, new AddOptions { Engine = "aria2" }).Protocol);
            Assert.Equal("magnet", manager.Add("magnet:?xt=urn:btih:abc").Protocol);
        });
    }

    private static void WithManager(Action<DownloadManager, SiphonConfig> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "siphon-batch1-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new SiphonConfig
        {
            QueueRunning = false,
            NotificationsEnabled = false,
            DownloadDirectory = Path.Combine(root, "downloads")
        };
        var manager = new DownloadManager(config, new TaskStore(Path.Combine(root, "tasks.json")));
        try
        {
            body(manager, config);
        }
        finally
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // ---- L13：resume --checksum ----

    [Fact]
    public void Resume_WithChecksum_OverridesThenKeepsThenClears()
    {
        var root = Path.Combine(Path.GetTempPath(), "siphon-batch1-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new SiphonConfig
        {
            QueueRunning = false,
            NotificationsEnabled = false,
            DownloadDirectory = Path.Combine(root, "downloads")
        };
        var manager = new DownloadManager(config, new TaskStore(Path.Combine(root, "tasks.json")));
        try
        {
            var task = manager.Add("https://example.com/a.bin");

            manager.Pause(task.Id);
            manager.Resume(task.Id, "sha256:abc");
            var after = manager.Find(task.Id);
            Assert.NotNull(after);
            Assert.Equal("sha256:abc", after!.Checksum);
            Assert.Equal(DownloadState.Queued, after.State);

            manager.Pause(task.Id);
            manager.Resume(task.Id);
            Assert.Equal("sha256:abc", manager.Find(task.Id)!.Checksum);

            manager.Pause(task.Id);
            manager.Resume(task.Id, "");
            Assert.Null(manager.Find(task.Id)!.Checksum);
        }
        finally
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
