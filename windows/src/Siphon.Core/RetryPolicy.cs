namespace Siphon.Core;

/// <summary>
/// 传输重试策略（借鉴 HyperDM <c>downloader.py</c> 的 <c>backoff_base * 2^(attempt-1)</c>）。
/// 固定/线性退避在服务端短暂抖动时会在同一瞬间把所有分段一起打回去，形成重试风暴；
/// 指数退避 + 抖动让各连接的重试时刻自然散开。
/// </summary>
public static class RetryPolicy
{
    public const double DefaultBaseSeconds = 0.5d;
    public const double DefaultCapSeconds = 30d;
    public const double DefaultJitter = 0.15d;

    /// <summary>
    /// 第 <paramref name="attempt"/> 次重试（0 起）应等待的时间。
    /// 指数增长到 cap 后封顶，再乘 ±jitter 的随机因子；可用固定 Random 做确定性测试。
    /// </summary>
    public static TimeSpan DelayFor(int attempt, double baseSeconds = DefaultBaseSeconds,
        double capSeconds = DefaultCapSeconds, double jitter = DefaultJitter, Random? random = null)
    {
        var exponent = Math.Min(Math.Max(attempt, 0), 32);
        var exponential = Math.Max(0.01d, baseSeconds) * Math.Pow(2d, exponent);
        var bounded = Math.Min(Math.Max(0.01d, capSeconds), exponential);
        var rng = random ?? Random.Shared;
        var factor = 1d + (rng.NextDouble() * 2d - 1d) * Math.Clamp(jitter, 0d, 1d);
        return TimeSpan.FromSeconds(Math.Max(0.01d, bounded * factor));
    }

    /// <summary>不带抖动的标称序列，便于日志与测试断言。</summary>
    public static TimeSpan NominalDelay(int attempt, double baseSeconds = DefaultBaseSeconds,
        double capSeconds = DefaultCapSeconds)
        => TimeSpan.FromSeconds(Math.Min(Math.Max(0.01d, capSeconds),
            Math.Max(0.01d, baseSeconds) * Math.Pow(2d, Math.Min(Math.Max(attempt, 0), 32))));
}

/// <summary>
/// 速度采样器（借鉴 HyperDM 的 <c>speed = 0.75*speed + 0.25*inst</c> EWMA）。
/// 瞬时 delta/秒在 200ms 采样窗口里抖动极大，直接显示会「跳数」；EWMA 后既能跟得上
/// 真实变化，又能据此算出稳定的 ETA。
/// </summary>
public sealed class SpeedEstimator
{
    private const double Smoothing = 0.25d;
    private double _speed;
    private DateTimeOffset _lastSample = DateTimeOffset.MinValue;

    public double SpeedBytesPerSecond => _speed;

    /// <summary>加入一次瞬时速度采样（字节/秒）。</summary>
    public void AddSample(double instantaneousBytesPerSecond, DateTimeOffset? now = null)
    {
        if (double.IsNaN(instantaneousBytesPerSecond) || instantaneousBytesPerSecond < 0)
        {
            return;
        }

        var moment = now ?? DateTimeOffset.UtcNow;
        var stale = _lastSample != DateTimeOffset.MinValue && moment - _lastSample > TimeSpan.FromSeconds(5);
        _speed = _speed <= 0 || stale
            ? instantaneousBytesPerSecond
            : _speed * (1d - Smoothing) + instantaneousBytesPerSecond * Smoothing;
        _lastSample = moment;
    }

    /// <summary>停滞时让速度自然衰减，避免暂停/卡顿后 ETA 还显示一个过期的乐观值。</summary>
    public void Decay(TimeSpan idle, double halfLifeSeconds = 3d)
    {
        if (_speed <= 0 || idle <= TimeSpan.Zero)
        {
            return;
        }

        _speed *= Math.Pow(0.5d, idle.TotalSeconds / Math.Max(0.1d, halfLifeSeconds));
        if (_speed < 1d)
        {
            _speed = 0;
        }
    }

    /// <summary>剩余秒数；速度未知或总量未知时返回 null，已完成返回 0。</summary>
    public double? EtaSeconds(long downloaded, long total)
    {
        if (total > 0 && downloaded >= total)
        {
            return 0d;
        }

        return _speed > 0 && total > 0 ? Math.Max(0d, (total - downloaded) / _speed) : null;
    }

    public void Reset()
    {
        _speed = 0;
        _lastSample = DateTimeOffset.MinValue;
    }
}
