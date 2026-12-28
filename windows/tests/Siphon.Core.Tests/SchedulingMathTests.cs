namespace Siphon.Core.Tests;

/// <summary>
/// P0 第二层·调度数学：重试退避序列、EWMA 速度采样、任务进度投影。
/// 全部确定性（退避用固定 Random 驱动抖动）。
/// </summary>
public class SchedulingMathTests
{
    // ---- RetryPolicy：指数退避 ----

    [Fact]
    public void NominalDelay_DoublesEachAttemptThenCaps()
    {
        Assert.Equal(TimeSpan.FromSeconds(0.5), RetryPolicy.NominalDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(1), RetryPolicy.NominalDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(2), RetryPolicy.NominalDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(4), RetryPolicy.NominalDelay(3));
        // 0.5 * 2^6 = 32 > 30 封顶。
        Assert.Equal(TimeSpan.FromSeconds(30), RetryPolicy.NominalDelay(6));
        Assert.Equal(TimeSpan.FromSeconds(30), RetryPolicy.NominalDelay(40));
    }

    [Fact]
    public void NominalDelay_NegativeAttemptClampedToZero()
    {
        Assert.Equal(TimeSpan.FromSeconds(0.5), RetryPolicy.NominalDelay(-3));
    }

    [Fact]
    public void DelayFor_FixedRandomStaysInsideJitterBand()
    {
        var nominal = RetryPolicy.NominalDelay(2); // 2s
        var jitter = RetryPolicy.DefaultJitter;    // 0.15
        foreach (var seed in new[] { 1, 7, 42, 2026 })
        {
            var delay = RetryPolicy.DelayFor(2, random: new Random(seed));
            Assert.True(delay >= TimeSpan.FromSeconds(2 * (1 - jitter)) &&
                        delay <= TimeSpan.FromSeconds(2 * (1 + jitter)),
                $"seed={seed} 的退避 {delay.TotalSeconds:F3}s 超出 ±15% 抖动带");
        }
    }

    [Fact]
    public void DelayFor_ZeroJitterEqualsNominal()
    {
        Assert.Equal(RetryPolicy.NominalDelay(3), RetryPolicy.DelayFor(3, jitter: 0, random: new Random(1)));
    }

    [Fact]
    public void DelayFor_NeverBelowTenMilliseconds()
    {
        for (var i = 0; i < 50; i++)
        {
            Assert.True(RetryPolicy.DelayFor(0, random: new Random(i)) >= TimeSpan.FromMilliseconds(10));
        }
    }

    // ---- SpeedEstimator：EWMA 采样 ----

    [Fact]
    public void FirstSampleBecomesSpeed()
    {
        var estimator = new SpeedEstimator();
        var t = DateTimeOffset.UtcNow;
        estimator.AddSample(1000, t);
        Assert.Equal(1000, estimator.SpeedBytesPerSecond);
    }

    [Fact]
    public void EwmaBlendsSeventyFiveTwentyFive()
    {
        var estimator = new SpeedEstimator();
        var t = DateTimeOffset.UtcNow;
        estimator.AddSample(1000, t);
        estimator.AddSample(2000, t); // 同一时刻，不算陈旧：0.75*1000 + 0.25*2000 = 1250
        Assert.Equal(1250, estimator.SpeedBytesPerSecond);
    }

    [Fact]
    public void StaleSampleResetsInsteadOfBlending()
    {
        var estimator = new SpeedEstimator();
        var t = DateTimeOffset.UtcNow;
        estimator.AddSample(1000, t);
        estimator.AddSample(500, t.AddSeconds(6)); // > 5s 视为陈旧，直接取瞬时值
        Assert.Equal(500, estimator.SpeedBytesPerSecond);
    }

    [Fact]
    public void NegativeAndNaNratesAreIgnored()
    {
        var estimator = new SpeedEstimator();
        var t = DateTimeOffset.UtcNow;
        estimator.AddSample(1000, t);
        estimator.AddSample(-5, t);
        estimator.AddSample(double.NaN, t);
        Assert.Equal(1000, estimator.SpeedBytesPerSecond);
    }

    [Fact]
    public void Decay_HalfLifeDoubling()
    {
        var estimator = new SpeedEstimator();
        var t = DateTimeOffset.UtcNow;
        estimator.AddSample(1000, t);
        estimator.Decay(TimeSpan.FromSeconds(3), halfLifeSeconds: 3);
        Assert.Equal(500, estimator.SpeedBytesPerSecond);
    }

    [Fact]
    public void Decay_LongIdleCollapsesToZero()
    {
        var estimator = new SpeedEstimator();
        var t = DateTimeOffset.UtcNow;
        estimator.AddSample(1000, t);
        estimator.Decay(TimeSpan.FromSeconds(300), halfLifeSeconds: 3);
        Assert.Equal(0, estimator.SpeedBytesPerSecond);
    }

    [Fact]
    public void Decay_ZeroSpeedStaysZero()
    {
        var estimator = new SpeedEstimator();
        estimator.Decay(TimeSpan.FromSeconds(10));
        Assert.Equal(0, estimator.SpeedBytesPerSecond);
    }

    [Fact]
    public void Eta_KnownSpeedAndTotalComputesSeconds()
    {
        var estimator = new SpeedEstimator();
        estimator.AddSample(1000, DateTimeOffset.UtcNow);
        Assert.Equal(1.0, estimator.EtaSeconds(500, 1500)); // 剩 1000 字节 / 1000 B/s
    }

    [Fact]
    public void Eta_CompletedReturnsZeroEvenWithoutSpeed()
    {
        var estimator = new SpeedEstimator();
        Assert.Equal(0d, estimator.EtaSeconds(1500, 1500));
    }

    [Fact]
    public void Eta_UnknownSpeedOrTotalReturnsNull()
    {
        var estimator = new SpeedEstimator();
        Assert.Null(estimator.EtaSeconds(500, 1500)); // 速度未知
        estimator.AddSample(1000, DateTimeOffset.UtcNow);
        Assert.Null(estimator.EtaSeconds(500, 0));    // 总量未知
    }

    [Fact]
    public void Reset_ClearsSpeed()
    {
        var estimator = new SpeedEstimator();
        estimator.AddSample(1000, DateTimeOffset.UtcNow);
        estimator.Reset();
        Assert.Equal(0, estimator.SpeedBytesPerSecond);
    }

    // ---- DownloadTask：进度投影与克隆隔离 ----

    [Fact]
    public void ProgressPercent_ClampsAtHundred()
    {
        var task = new DownloadTask { Total = 200, Downloaded = 50 };
        Assert.Equal(25, task.ProgressPercent);
        task.Downloaded = 250;
        Assert.Equal(100, task.ProgressPercent);
    }

    [Fact]
    public void ProgressPercent_UnknownTotalIsZeroUnlessComplete()
    {
        var task = new DownloadTask { Total = 0, Downloaded = 500 };
        Assert.Equal(0, task.ProgressPercent);
        task.State = DownloadState.Complete;
        Assert.Equal(100, task.ProgressPercent);
    }

    [Fact]
    public void IsComplete_OnlyForCompleteState()
    {
        var task = new DownloadTask();
        Assert.False(task.IsComplete);
        task.State = DownloadState.Complete;
        Assert.True(task.IsComplete);
    }

    [Fact]
    public void Clone_IsIndependent()
    {
        var task = new DownloadTask
        {
            Name = "a.zip",
            Downloaded = 10,
            Total = 100,
            Headers = { ["X-Test"] = "1" },
            Mirrors = { "https://mirror.example/a.zip" }
        };
        var clone = task.Clone();
        clone.Name = "b.zip";
        clone.Downloaded = 999;
        clone.Headers["Y-Test"] = "2";
        clone.Mirrors.Add("https://mirror2.example/a.zip");

        Assert.Equal("a.zip", task.Name);
        Assert.Equal(10, task.Downloaded);
        Assert.False(task.Headers.ContainsKey("Y-Test"));
        Assert.Single(task.Mirrors);
    }
}
