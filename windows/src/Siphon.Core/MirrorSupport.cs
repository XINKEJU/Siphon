using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>一个主机的健康快照。</summary>
public sealed record HostHealthSnapshot(
    string Host,
    int Successes,
    int Failures,
    double EwmaBytesPerSecond,
    int FailureStreak,
    bool InCooldown,
    DateTimeOffset UpdatedAt,
    string? LastError)
{
    public double ErrorRate => Successes + Failures == 0 ? 0d : (double)Failures / (Successes + Failures);
}

/// <summary>
/// 主机级健康度：成功/失败计数、EWMA 吞吐、错误率、连续失败熔断与冷却时间。
/// 持久化到 %LOCALAPPDATA%\Siphon\host_health.json；本机回环不参与统计。
/// </summary>
public sealed class HostHealthStore
{
    private static readonly Lazy<HostHealthStore> SharedLazy = new(() => new HostHealthStore());
    public static HostHealthStore Shared => SharedLazy.Value;

    private static readonly TimeSpan Ttl = TimeSpan.FromHours(24);
    private const int MaxEntries = 200;

    private readonly object _gate = new();
    private readonly string _file = Path.Combine(SiphonPaths.Root, "host_health.json");
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public HostHealthStore()
    {
        Load();
    }

    internal sealed class Entry
    {
        public int Successes { get; set; }
        public int Failures { get; set; }
        public double Ewma { get; set; }
        public int FailureStreak { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastFailureAt { get; set; } = DateTimeOffset.MinValue;
        public string? LastError { get; set; }
    }

    /// <summary>从 URL 取主机后上报一次结果。</summary>
    public void Report(string url, bool success, long bytes = 0, double durationSeconds = 0, string? error = null)
    {
        var host = HostFrom(url);
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException(L10n.T("无法从 URL 提取主机"), nameof(url));
        }

        if (success)
        {
            RecordSuccess(host, bytes, durationSeconds);
        }
        else
        {
            RecordFailure(host, error);
        }
    }

    public void RecordSuccess(string host, long bytes = 0, double durationSeconds = 0)
    {
        if (!Trackable(host))
        {
            return;
        }

        lock (_gate)
        {
            var entry = GetOrCreate(host);
            entry.Successes++;
            if (bytes > 0 && durationSeconds > 0.005)
            {
                var speed = bytes / durationSeconds;
                entry.Ewma = entry.Successes == 1 ? speed : entry.Ewma * 0.7 + speed * 0.3;
            }

            entry.FailureStreak = 0;
            entry.LastError = null;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            PruneLocked();
        }

        MaybeSave();
    }

    public void RecordFailure(string host, string? error = null)
    {
        if (!Trackable(host))
        {
            return;
        }

        lock (_gate)
        {
            var entry = GetOrCreate(host);
            entry.Failures++;
            entry.FailureStreak++;
            entry.LastError = string.IsNullOrWhiteSpace(error) ? null : error;
            entry.LastFailureAt = DateTimeOffset.UtcNow;
            entry.UpdatedAt = entry.LastFailureAt;
            PruneLocked();
        }

        MaybeSave();
    }

    public HostHealthSnapshot? Get(string host)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(host, out var entry) ? Snapshot(host, entry, DateTimeOffset.UtcNow) : null;
        }
    }

    public IReadOnlyList<HostHealthSnapshot> List()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            PruneLocked();
            return _entries.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => Snapshot(p.Key, p.Value, now))
                .ToArray();
        }
    }

    /// <summary>
    /// 失败连击按 10 分钟衰减（对齐 macOS HostHealth 的学习衰减语义）：
    /// 距上次失败每过 10 分钟，连击数减 1，冷却与连接建议随之放宽。
    /// </summary>
    internal static int EffectiveFailureStreak(Entry entry, DateTimeOffset now)
    {
        if (entry.FailureStreak <= 0 || entry.LastFailureAt == DateTimeOffset.MinValue)
        {
            return entry.FailureStreak;
        }

        var decaySteps = (int)((now - entry.LastFailureAt).TotalMinutes / 10);
        return Math.Max(0, entry.FailureStreak - decaySteps);
    }

    /// <summary>失败连击达到 2 次进入冷却，指数退避到最多 5 分钟。</summary>
    public bool IsInCooldown(string host, DateTimeOffset? now = null)
    {
        if (!Trackable(host))
        {
            return false;
        }

        var moment = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!_entries.TryGetValue(host, out var entry))
            {
                return false;
            }

            return EffectiveFailureStreak(entry, moment) >= 2 && moment < CooldownUntil(entry);
        }
    }

    /// <summary>熔断时建议的连接数：连续失败越多，并发越低。</summary>
    public int SuggestedConnections(string host, int requested)
    {
        if (!Trackable(host))
        {
            return requested;
        }

        lock (_gate)
        {
            if (!_entries.TryGetValue(host, out var entry))
            {
                return requested;
            }

            var streak = EffectiveFailureStreak(entry, DateTimeOffset.UtcNow);
            if (streak >= 3)
            {
                return 1;
            }

            if (streak == 2)
            {
                return Math.Min(requested, 2);
            }

            if (entry.Successes >= 2 && entry.Ewma > 0 && entry.Ewma < 64 * 1024)
            {
                return Math.Min(requested, 2);
            }

            return requested;
        }
    }

    public double Penalty(string host)
    {
        if (!Trackable(host))
        {
            return 0d;
        }

        lock (_gate)
        {
            return _entries.TryGetValue(host, out var entry) && EffectiveFailureStreak(entry, DateTimeOffset.UtcNow) >= 2
                ? -EffectiveFailureStreak(entry, DateTimeOffset.UtcNow)
                : 0d;
        }
    }

    public void Reset(string? host = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                _entries.Clear();
            }
            else
            {
                _entries.Remove(host);
            }
        }

        SaveNow();
    }

    private Entry GetOrCreate(string host)
    {
        if (!_entries.TryGetValue(host, out var entry))
        {
            entry = new Entry();
            _entries[host] = entry;
        }

        return entry;
    }

    private static HostHealthSnapshot Snapshot(string host, Entry entry, DateTimeOffset now) => new(
        host,
        entry.Successes,
        entry.Failures,
        entry.Ewma,
        entry.FailureStreak,
        now < CooldownUntil(entry),
        entry.UpdatedAt,
        entry.LastError);

    private static DateTimeOffset CooldownUntil(Entry entry)
    {
        if (entry.FailureStreak < 2 || entry.LastFailureAt == DateTimeOffset.MinValue)
        {
            return DateTimeOffset.MinValue;
        }

        var seconds = Math.Min(300d, 15d * Math.Pow(2, Math.Min(entry.FailureStreak - 2, 5)));
        return entry.LastFailureAt.AddSeconds(seconds);
    }

    private static bool Trackable(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var value = host.Trim().Trim('[', ']').ToLowerInvariant();
        return value is not ("localhost" or "::1") && !value.StartsWith("127.", StringComparison.Ordinal);
    }

    private static string HostFrom(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return uri.Host;
        }

        return url.Trim();
    }

    private void PruneLocked()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var stale in _entries.Where(p => now - p.Value.UpdatedAt > Ttl).Select(p => p.Key).ToArray())
        {
            _entries.Remove(stale);
        }

        if (_entries.Count > MaxEntries)
        {
            foreach (var old in _entries.OrderByDescending(p => p.Value.UpdatedAt)
                         .Skip(MaxEntries).Select(p => p.Key).ToArray())
            {
                _entries.Remove(old);
            }
        }
    }

    private void MaybeSave()
    {
        lock (_gate)
        {
            if (DateTimeOffset.UtcNow - _lastSave < TimeSpan.FromSeconds(5))
            {
                return;
            }
        }

        SaveNow();
    }

    private void SaveNow()
    {
        Dictionary<string, Entry> snapshot;
        lock (_gate)
        {
            PruneLocked();
            snapshot = new Dictionary<string, Entry>(_entries, StringComparer.OrdinalIgnoreCase);
            _lastSave = DateTimeOffset.UtcNow;
        }

        try
        {
            Directory.CreateDirectory(SiphonPaths.Root);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, Json.Options), new UTF8Encoding(false));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] host health 持久化失败：{0}", ex.Message));
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_file))
            {
                return;
            }

            var saved = JsonSerializer.Deserialize<Dictionary<string, Entry>>(
                File.ReadAllText(_file, Encoding.UTF8), Json.Options);
            if (saved is null)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            lock (_gate)
            {
                foreach (var pair in saved)
                {
                    if (pair.Value is not null && now - pair.Value.UpdatedAt <= Ttl && Trackable(pair.Key))
                    {
                        _entries[pair.Key] = pair.Value;
                    }
                }

                PruneLocked();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] host health 读取失败：{0}", ex.Message));
        }
    }
}

/// <summary>一个镜像候选，可带权重与观测延迟（毫秒）。</summary>
public sealed record MirrorCandidate(string Url, double Weight = 1d, double? LatencyMs = null);

/// <summary>
/// 按健康度、吞吐 EWMA、延迟与权重对镜像排序，输出首选 + 故障转移候选。
/// 不稳定因素（失败/冷却）拥有远高于权重的惩罚，确保故障节点排到最后。
/// </summary>
public sealed class MirrorSelector
{
    private readonly HostHealthStore _health;
    private readonly object _gate = new();
    private readonly Dictionary<string, UrlStat> _stats = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    public MirrorSelector(HostHealthStore? health = null) => _health = health ?? HostHealthStore.Shared;

    private sealed class UrlStat
    {
        public double Ewma;
        public int Failures;
        public DateTimeOffset UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void RecordSuccess(string url, long bytes, double durationSeconds)
    {
        // 成功次数必须无条件记账：早期版本在 bytes/耗时不足时整体 return，
        // 导致小文件或极快传输永远进不了健康度表（CDN 排序因此拿不到正向样本）。
        // 速度只在样本足够时才更新。
        var measurable = bytes > 0 && durationSeconds > 0.005;
        var speed = measurable ? bytes / durationSeconds : 0d;

        lock (_gate)
        {
            var stat = GetOrCreate(url);
            if (measurable)
            {
                stat.Ewma = stat.UpdatedAt == DateTimeOffset.MinValue ? speed : stat.Ewma * 0.7 + speed * 0.3;
            }

            stat.Failures = 0;
            stat.UpdatedAt = DateTimeOffset.UtcNow;
        }

        _health.RecordSuccess(HostFrom(url), measurable ? bytes : 0, measurable ? durationSeconds : 0);
    }

    public void RecordFailure(string url, string? error = null)
    {
        lock (_gate)
        {
            var stat = GetOrCreate(url);
            stat.Failures++;
            stat.UpdatedAt = DateTimeOffset.UtcNow;
        }

        _health.RecordFailure(HostFrom(url), error);
    }

    private UrlStat GetOrCreate(string url)
    {
        if (!_stats.TryGetValue(url, out var stat))
        {
            stat = new UrlStat();
            _stats[url] = stat;
        }

        return stat;
    }

    /// <summary>候选列表，最佳优先；相同分数保持输入顺序（稳定排序）。</summary>
    public IReadOnlyList<string> Ranked(
        IEnumerable<string> urls,
        IReadOnlyDictionary<string, double>? weights = null,
        IReadOnlyDictionary<string, double>? latenciesMs = null)
    {
        var input = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).ToArray();
        var now = DateTimeOffset.UtcNow;
        return input
            .Select((url, index) => (url, index, score: Score(url,
                weights is not null && weights.TryGetValue(url, out var w) ? w : 1d,
                latenciesMs is not null && latenciesMs.TryGetValue(url, out var l) ? l : (double?)null, now)))
            .OrderByDescending(x => x.score)
            .ThenBy(x => x.index)
            .Select(x => x.url)
            .ToArray();
    }

    public string? Select(
        IEnumerable<string> urls,
        IReadOnlyDictionary<string, double>? weights = null,
        IReadOnlyDictionary<string, double>? latenciesMs = null)
        => Ranked(urls, weights, latenciesMs).FirstOrDefault();

    public double Score(string url, double weight = 1d, double? latencyMs = null, DateTimeOffset? now = null)
    {
        var host = HostFrom(url);
        var score = 0d;
        if (_health.IsInCooldown(host))
        {
            score -= 1_000_000_000d;
        }

        score += _health.Penalty(host) * 1_000_000d;
        var health = _health.Get(host);
        if (health is not null)
        {
            score -= health.ErrorRate * 100_000d;
            // 主机级吞吐必须在这里就参与打分：只放在下面的「URL 级统计」分支里，
            // 换进程（_stats 为空）后健康度就完全不起作用，新进程永远按输入顺序选第一个。
            score += Math.Min(health.EwmaBytesPerSecond, 100_000_000d) / 200d;
            // 已验证可用（有成功样本）的主机应当排在同为未知的候选前面。
            score += Math.Min(health.Successes, 50) * 100d;
        }

        lock (_gate)
        {
            if (!_stats.TryGetValue(url, out var stat) || now.GetValueOrDefault(DateTimeOffset.UtcNow) - stat.UpdatedAt > Ttl)
            {
                return score + Math.Log(Math.Max(weight, 0.01)) * 1_000d - (latencyMs ?? 0d) / 10d;
            }

            score -= stat.Failures * 10_000d;
            score += Math.Min(stat.Ewma, 100_000_000d) / 100d;
        }

        return score + Math.Log(Math.Max(weight, 0.01)) * 1_000d - (latencyMs ?? 0d) / 10d;
    }

    private static string HostFrom(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
}

/// <summary>
/// 下载引擎装饰器：把一次真实传输的成功/失败（含吞吐、耗时）上报给主机健康与镜像选择器。
/// 取消是用户主动行为，不计入失败。
/// </summary>
public sealed class MirrorHttpEngine : IDownloadEngine
{
    private readonly IDownloadEngine _inner;
    private readonly HostHealthStore _health;
    private readonly MirrorSelector _selector;

    public MirrorHttpEngine(IDownloadEngine inner, HostHealthStore? health = null, MirrorSelector? selector = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _health = health ?? HostHealthStore.Shared;
        _selector = selector ?? new MirrorSelector(_health);
    }

    // B14：装饰器保持内层名字，界面/API 显示的引擎仍与真实实现一致。
    public string Name => _inner.Name;

    public bool CanHandle(DownloadTask task) => _inner.CanHandle(task);

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        var url = task.Source;
        var watch = Stopwatch.StartNew();
        try
        {
            await _inner.RunAsync(task, progress, cancellationToken).ConfigureAwait(false);
            watch.Stop();
            var bytes = task.Total > 0 ? task.Total : SafeFileSize(task.Destination);
            _selector.RecordSuccess(url, bytes, watch.Elapsed.TotalSeconds);
            // 借鉴 aria2：把每次真实吞吐喂给自适应选择器，供后续任务做探索/利用决策。
            AdaptiveUriSelector.Shared.NoteSuccess(url, bytes, watch.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            watch.Stop();
            _selector.RecordFailure(url, ex.Message);
            AdaptiveUriSelector.Shared.NoteFailure(url, IsTimeout(ex));
            throw;
        }
    }

    private static bool IsTimeout(Exception ex)
        => ex is TimeoutException or TaskCanceledException ||
           ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
           ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);

    private static long SafeFileSize(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }
}

// MARK: - IFeatureService 服务

public sealed class MirrorHealthService : IFeatureService
{
    public string Name => "mirror-health";
    public string Description => L10n.T("上报 / 列出 / 重置主机健康度与冷却状态");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "list").ToLowerInvariant();
        var url = FeatureResult.String(args, "url");
        try
        {
            var store = HostHealthStore.Shared;
            switch (action)
            {
                case "report":
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        return Task.FromResult(FeatureResult.Fail(L10n.T("report 需要 url 参数")));
                    }

                    store.Report(
                        url,
                        FeatureResult.Bool(args, "success", true),
                        FeatureResult.Int(args, "bytes"),
                        FeatureResult.Int(args, "durationMs") / 1000d,
                        FeatureResult.String(args, "error"));
                    break;
                case "list":
                    break;
                case "reset":
                    store.Reset(string.IsNullOrWhiteSpace(url) ? null : url);
                    break;
                default:
                    return Task.FromResult(FeatureResult.Fail(L10n.T("未知 action：{0}", action)));
            }

            var hosts = new JsonArray();
            foreach (var entry in store.List())
            {
                hosts.Add(new JsonObject
                {
                    ["host"] = entry.Host,
                    ["successes"] = entry.Successes,
                    ["failures"] = entry.Failures,
                    ["errorRate"] = Math.Round(entry.ErrorRate, 4),
                    ["ewmaBytesPerSecond"] = Math.Round(entry.EwmaBytesPerSecond, 1),
                    ["failureStreak"] = entry.FailureStreak,
                    ["cooldown"] = entry.InCooldown,
                    ["updatedAt"] = entry.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                    ["lastError"] = entry.LastError
                });
            }

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["hosts"] = hosts;
                node["count"] = hosts.Count;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

public sealed class MirrorSelectService : IFeatureService
{
    public string Name => "mirror-select";
    public string Description => L10n.T("按健康度、吞吐、延迟与权重对镜像排序，返回首选与故障转移候选");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var urls = ReadStrings(args, "urls");
            if (urls.Count == 0)
            {
                return Task.FromResult(FeatureResult.Fail(L10n.T("urls 不能为空")));
            }

            // mode=adaptive：aria2 的探索/利用策略（至少探测 3 个镜像、最优 25% 容差内
            // 随机选、久未复测的镜像重新采样），并给出超时与最低速度阈值的自适应建议。
            if (string.Equals(FeatureResult.String(args, "mode", "ranked"), "adaptive",
                    StringComparison.OrdinalIgnoreCase))
            {
                var split = Math.Max(1, FeatureResult.Int(args, "split", 1));
                var concurrent = Math.Max(1, FeatureResult.Int(args, "concurrent", split));
                var adaptive = new AdaptiveUriSelector(split: split);
                adaptive.Restore(AdaptiveUriSelector.Shared.Snapshot());
                var pick = adaptive.Select(urls, concurrent);
                var configured = FeatureResult.Int(args, "lowestSpeedLimit", 0);
                var adjusted = adaptive.AdjustLowestSpeedLimit(configured, urls);
                return Task.FromResult(FeatureResult.Ok(node =>
                {
                    node["selected"] = pick?.Url ?? "";
                    node["exploratory"] = pick?.Exploratory ?? false;
                    node["reason"] = pick?.Reason ?? "";
                    node["timeoutSeconds"] = adaptive.TimeoutSeconds;
                    node["lowestSpeedLimit"] = adjusted;
                    node["lowestSpeedLimitAdjusted"] = configured > 0 && adjusted < configured;
                }));
            }

            var weights = ReadDoubles(args, "weights");
            var latencies = ReadDoubles(args, "latencies");
            var selector = new MirrorSelector();
            var ranked = selector.Ranked(urls, weights, latencies);
            var candidates = new JsonArray();
            foreach (var url in ranked)
            {
                candidates.Add(url);
            }

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["selected"] = ranked[0];
                node["candidates"] = candidates;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }

    internal static List<string> ReadStrings(JsonObject args, string key)
    {
        var result = new List<string>();
        if (!args.TryGetPropertyValue(key, out var node) || node is not JsonArray array)
        {
            return result;
        }

        foreach (var item in array)
        {
            if (item is not null)
            {
                result.Add(item.GetValue<string>());
            }
        }

        return result;
    }

    private static Dictionary<string, double> ReadDoubles(JsonObject args, string key)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (!args.TryGetPropertyValue(key, out var node) || node is not JsonObject obj)
        {
            return result;
        }

        foreach (var pair in obj)
        {
            if (double.TryParse(pair.Value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                result[pair.Key] = value;
            }
        }

        return result;
    }
}
