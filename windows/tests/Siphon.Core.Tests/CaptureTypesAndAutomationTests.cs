using Siphon.Core;

namespace Siphon.Core.Tests;

/// <summary>P1 下沉的 BrowserCaptureTypes（分组目录单一事实来源 + 归一化）。</summary>
public class BrowserCaptureTypesTests
{
    [Fact]
    public void Default_IsFlattenedFromGroups()
    {
        var flattened = BrowserCaptureTypes.Groups
            .SelectMany(group => group.Types)
            .ToArray();
        Assert.Equal(
            string.Join(",", flattened),
            string.Join(",", BrowserCaptureTypes.Default));
    }

    [Fact]
    public void Default_HasNoDuplicatesAndAllUppercase()
    {
        var set = new HashSet<string>(BrowserCaptureTypes.Default, StringComparer.Ordinal);
        Assert.Equal(BrowserCaptureTypes.Default.Length, set.Count);
        Assert.All(BrowserCaptureTypes.Default, t => Assert.Equal(t.ToUpperInvariant(), t));
    }

    [Fact]
    public void Default_ContainsRepresentativeTypesPerGroup()
    {
        // 每组抽查代表类型，防止平铺生成时整组丢失。
        Assert.Contains("ZIP", BrowserCaptureTypes.Default);
        Assert.Contains("PDF", BrowserCaptureTypes.Default);
        Assert.Contains("EXE", BrowserCaptureTypes.Default);
        Assert.Contains("ISO", BrowserCaptureTypes.Default);
        Assert.Contains("MP4", BrowserCaptureTypes.Default);
        Assert.Contains("TORRENT", BrowserCaptureTypes.Default);
        Assert.Contains("GGUF", BrowserCaptureTypes.Default);
    }

    [Fact]
    public void Groups_TitlesAreStable()
    {
        Assert.Equal(
            "压缩包|文档与电子书|安装包与镜像|音视频|其他",
            string.Join("|", BrowserCaptureTypes.Groups.Select(g => g.Title)));
    }

    [Fact]
    public void Normalize_TrimsDotsAndUppercases()
    {
        Assert.Equal("ZIP", BrowserCaptureTypes.Normalize("zip"));
        Assert.Equal("MP4", BrowserCaptureTypes.Normalize(".mp4"));
        Assert.Equal("MKV", BrowserCaptureTypes.Normalize("。mkv"));
        Assert.Equal("ISO", BrowserCaptureTypes.Normalize("  iso  "));
        Assert.Equal("", BrowserCaptureTypes.Normalize(null));
        Assert.Equal("", BrowserCaptureTypes.Normalize(""));
    }
}

/// <summary>P1 下沉的 AutomationStatus.Describe（文案投影纯逻辑）。</summary>
public class AutomationDescribeTests
{
    private static AutomationStatus Status() => new()
    {
        IdleSeconds = 123.4,
        IdleActive = true,
        EffectiveSpeedLimitBytes = 1024 * 512,
        HourlyQuotaEnabled = true,
        QuotaUsedBytes = 3 * 1024 * 1024,
        QuotaLimitBytes = 2 * 1024 * 1024 * 1024L,
        QuotaExhausted = false,
        QuotaHour = "14:00-15:00"
    };

    [Fact]
    public void Describe_QuotaEnabledShowsUsedOverLimit()
    {
        var text = Status().Describe();
        Assert.Contains("空闲 123 秒", text);
        Assert.Contains("空闲降速：已生效", text);
        Assert.Contains("512 KB/s", text); // FormatBytes(524288) + "/s"
        Assert.Contains("本小时用量（14:00-15:00）：3 MB / 2 GB", text);
    }

    [Fact]
    public void Describe_QuotaDisabledShowsClosed()
    {
        var status = Status();
        status.HourlyQuotaEnabled = false;
        Assert.Contains("本小时用量（14:00-15:00）：已关闭", status.Describe());
    }

    [Fact]
    public void Describe_QuotaExhaustedSuffix()
    {
        var status = Status();
        status.QuotaExhausted = true;
        Assert.Contains("3 MB / 2 GB（已用尽，已暂停）", status.Describe());
    }

    [Fact]
    public void Describe_IdleNotActiveAndNoSpeedLimit()
    {
        var status = Status();
        status.IdleActive = false;
        status.EffectiveSpeedLimitBytes = 0;
        var text = status.Describe();
        Assert.Contains("空闲降速：未触发", text);
        Assert.Contains("当前生效限速：不限速", text);
    }
}
