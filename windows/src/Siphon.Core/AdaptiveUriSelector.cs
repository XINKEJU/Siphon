using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Siphon.Core;

/// <summary>一次 URI 选择结果；Exploratory=true 表示这是「探测未测镜像」而非按已知速度择优。</summary>
public sealed record UriSelection(string Url, bool Exploratory, string Reason);

/// <summary>镜像的历史速度观测，按 host 归集（对齐 aria2 ServerStat 的 host + protocol 维度）。</summary>
public sealed class UriStat
{
    public double SingleConnectionAvgSpeed { get; set; }
    public double MultiConnectionAvgSpeed { get; set; }
    public int Counter { get; set; }
    public DateTimeOffset LastUpdated { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTimeOffset LastTimeoutAt { get; set; }
}

/// <summary>
/// 自适应 URI 选择器（借鉴 aria2 <c>src/AdaptiveURISelector.cc</c>）。
///
/// 纯「按分数排序、永远选第一名」的贪心策略有两个毛病：没测过的镜像永远得不到机会，
/// 以及所有连接一窝蜂压到当时最快的那个节点上。aria2 的做法是探索/利用平衡：
/// 至少先探测 3 个镜像；随后在「最优速度的 25% 容差」集合内随机选；很久没复测的镜像
/// 按 2^counter 天重新探测；当所有 URI 都以超时告终时把 timeout 倍增再重试。
/// </summary>
public sealed class AdaptiveUriSelector
{
    private const int MinTestedServers = 3;
    private const double BestMirrorTolerance = 0.25d;
    private const double MaxTimeoutSeconds = 60d;
    private const double FallbackLowestSpeedLimit = 4d * 1024d;
    private static readonly TimeSpan StatsTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan SaveThrottle = TimeSpan.FromSeconds(5);

    private static readonly Lazy<AdaptiveUriSelector> SharedLazy = new(() =>
    {
        var selector = new AdaptiveUriSelector();
        selector.Load();
        return selector;
    });

    public static AdaptiveUriSelector Shared => SharedLazy.Value;

    private readonly object _gate = new();
    private readonly Dictionary<string, UriStat> _stats = new(StringComparer.OrdinalIgnoreCase);
    // 本轮已经发过的 URI（对齐 aria2 select() 里从 remainingUris 队列移除已选项），
    // 保证探索阶段不会把三条连接全压到同一个未测镜像上。
    private readonly HashSet<string> _issued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _now;
    private readonly Random _random;
    private readonly string _file = Path.Combine(SiphonPaths.Root, "uri_stats.json");
    private int _connections = 1;
    private int _toEvaluate;
    private int _split;
    private double _timeoutSeconds = 30d;
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public AdaptiveUriSelector(Func<DateTimeOffset>? now = null, Random? random = null, int split = 1)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _random = random ?? Random.Shared;
        BeginDownload(split);
    }

    /// <summary>每个下载任务开始时重置连接计数与「待评估」预算。</summary>
    public void BeginDownload(int split)
    {
        lock (_gate)
        {
            _split = Math.Max(1, split);
            _connections = 1;
            _toEvaluate = Math.Max(0, _split - 1);
            _timeoutSeconds = 30d;
            _issued.Clear();
        }
    }

    public double TimeoutSeconds
    {
        get { lock (_gate) { return _timeoutSeconds; } }
    }

    /// <summary>为一条新连接挑一个镜像。</summary>
    public UriSelection? Select(IReadOnlyList<string> urls, int concurrent = 0)
    {
        var candidates = urls.Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        var moment = _now();
        lock (_gate)
        {
            var numPieces = _split;
            var limit = Math.Min(numPieces, concurrent > 0 ? concurrent : numPieces);
            if (numPieces > 0)
            {
                _connections++;
            }

            var reserved = numPieces > 0 && _connections > limit;
            var selectBest = numPieces == 0 || reserved;
            var tested = candidates.Count(u => _stats.ContainsKey(HostFrom(u)));

            // 探索只在「本轮还没发过」的候选里挑；全发过一轮后允许复用（故障重试）。
            var pool = candidates.Where(u => !_issued.Contains(u)).ToArray();
            if (pool.Length == 0)
            {
                pool = candidates;
            }

            UriSelection? result = null;

            // 1) 至少把 3 个镜像测一遍，优先返回完全没测过的。
            if (tested < MinTestedServers)
            {
                var untested = pool.FirstOrDefault(u => !_stats.ContainsKey(HostFrom(u)))
                               ?? candidates.FirstOrDefault(u => !_stats.ContainsKey(HostFrom(u)));
                if (untested is not null)
                {
                    _toEvaluate--;
                    result = new UriSelection(untested, true, L10n.T("第 {0} 个镜像尚未探测，先试它", tested + 1));
                }
            }

            // 2) 补充连接：还有评估预算时继续找未测或久未复测的镜像。
            if (result is null && !selectBest && _connections > 1 && _toEvaluate > 0)
            {
                _toEvaluate--;
                var untested = pool.FirstOrDefault(u => !_stats.ContainsKey(HostFrom(u)));
                if (untested is not null)
                {
                    result = new UriSelection(untested, true, L10n.T("补充连接探测未测镜像"));
                }
                else
                {
                    var retest = pool.FirstOrDefault(u => NeedsRetest(u, moment));
                    if (retest is not null)
                    {
                        result = new UriSelection(retest, true, L10n.T("镜像久未复测，重新采样速度"));
                    }
                }
            }

            // 3) 利用：在最优速度 25% 容差集合内随机选，避免全压单一节点。
            result ??= BestMirror(candidates);
            _issued.Add(result.Url);
            return result;
        }
    }

    private UriSelection BestMirror(IReadOnlyList<string> urls)
    {
        var max = urls.Max(MaxSpeed);
        if (max <= 0)
        {
            // 没有任何速度数据时给一个确定但非固定的起点。
            var pick = urls[_random.Next(urls.Count)];
            return new UriSelection(pick, true, L10n.T("暂无速度观测，随机起步"));
        }

        var threshold = max - max * BestMirrorTolerance;
        var bests = urls.Where(u => MaxSpeed(u) > threshold).ToArray();
        if (bests.Length < 2)
        {
            var best = urls.OrderByDescending(MaxSpeed).First();
            return new UriSelection(best, false, L10n.T("最优镜像 {0:0.#} KB/s，其余至少慢 25%", max / 1024d));
        }

        var chosen = bests[_random.Next(bests.Length)];
        return new UriSelection(chosen, false,
            L10n.T("在 {0} 个镜像（{1:0.#}–{2:0.#} KB/s）内随机选", bests.Length, threshold / 1024d, max / 1024d));
    }

    private bool NeedsRetest(string url, DateTimeOffset now)
    {
        if (!_stats.TryGetValue(HostFrom(url), out var stat))
        {
            return true;
        }

        if (stat.Counter > 8)
        {
            return false;
        }

        // aria2：2^counter 天后重新探测。
        var days = Math.Pow(2d, stat.Counter);
        return now - stat.LastUpdated > TimeSpan.FromDays(days);
    }

    private double MaxSpeed(string url)
        => _stats.TryGetValue(HostFrom(url), out var stat)
            ? Math.Max(stat.SingleConnectionAvgSpeed, stat.MultiConnectionAvgSpeed)
            : 0d;

    /// <summary>上报一次成功传输，更新 EWMA 速度（与 HostHealthStore 同口径 0.7/0.3）。</summary>
    public void NoteSuccess(string url, long bytes, double durationSeconds, bool multiConnection = false)
    {
        if (bytes <= 0 || durationSeconds <= 0.05d)
        {
            return;
        }

        var speed = bytes / durationSeconds;
        var moment = _now();
        lock (_gate)
        {
            var stat = GetOrCreate(url);
            if (multiConnection)
            {
                stat.MultiConnectionAvgSpeed = stat.MultiConnectionAvgSpeed <= 0
                    ? speed : stat.MultiConnectionAvgSpeed * 0.7d + speed * 0.3d;
            }
            else
            {
                stat.SingleConnectionAvgSpeed = stat.SingleConnectionAvgSpeed <= 0
                    ? speed : stat.SingleConnectionAvgSpeed * 0.7d + speed * 0.3d;
            }

            stat.Counter++;
            stat.LastUpdated = moment;
            PruneLocked(moment);
        }

        MaybeSave(moment);
    }

    public void NoteFailure(string url, bool timeout = false)
    {
        var moment = _now();
        lock (_gate)
        {
            var stat = GetOrCreate(url);
            stat.Counter++;
            stat.LastUpdated = moment;
            if (timeout)
            {
                stat.LastTimeoutAt = moment;
            }

            // 失败把速度观测打折，避免坏节点靠历史高分长期霸榜。
            stat.SingleConnectionAvgSpeed *= 0.5d;
            stat.MultiConnectionAvgSpeed *= 0.5d;
            PruneLocked(moment);
        }

        MaybeSave(moment);
    }

    /// <summary>
    /// aria2 mayRetryWithIncreasedTimeout：URI 全部耗尽且只剩一条连接时，把 timeout 翻倍
    /// （上限 60s）并把此前超时的 URI 放回候选，用更宽松的阈值再试一轮。
    /// </summary>
    public double MayRetryWithIncreasedTimeout(IEnumerable<string> timedOutUrls)
    {
        lock (_gate)
        {
            if (_connections > 2 || _timeoutSeconds >= MaxTimeoutSeconds)
            {
                return _timeoutSeconds;
            }

            _timeoutSeconds = Math.Min(MaxTimeoutSeconds, _timeoutSeconds * 2);
            foreach (var url in timedOutUrls)
            {
                if (_stats.TryGetValue(HostFrom(url), out var stat))
                {
                    stat.LastTimeoutAt = DateTimeOffset.MinValue;
                }
            }

            return _timeoutSeconds;
        }
    }

    /// <summary>
    /// aria2 adjustLowestSpeedLimit：配置的最低速度阈值若逼近已知最大速度，会把健康的慢连接
    /// 误杀；按 max/4 自动下调，无任何观测时降到 4 KB/s。
    /// </summary>
    public double AdjustLowestSpeedLimit(double configured, IEnumerable<string> urls)
    {
        if (configured <= 0)
        {
            return configured;
        }

        lock (_gate)
        {
            var max = urls.Select(MaxSpeed).DefaultIfEmpty(0d).Max();
            if (max > 0 && configured > max / 4d)
            {
                return max / 4d;
            }

            return max == 0 && configured > FallbackLowestSpeedLimit
                ? FallbackLowestSpeedLimit
                : configured;
        }
    }

    public IReadOnlyDictionary<string, UriStat> Snapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, UriStat>(_stats, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Restore(IReadOnlyDictionary<string, UriStat>? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        lock (_gate)
        {
            _stats.Clear();
            foreach (var pair in snapshot)
            {
                _stats[pair.Key] = pair.Value;
            }
        }
    }

    private UriStat GetOrCreate(string url)
    {
        var host = HostFrom(url);
        if (!_stats.TryGetValue(host, out var stat))
        {
            stat = new UriStat { LastUpdated = _now() };
            _stats[host] = stat;
        }

        return stat;
    }

    private void PruneLocked(DateTimeOffset now)
    {
        foreach (var stale in _stats.Where(p => now - p.Value.LastUpdated > StatsTtl).Select(p => p.Key).ToArray())
        {
            _stats.Remove(stale);
        }
    }

    private static string HostFrom(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? $"{uri.Scheme}://{uri.Host}"
            : url.Trim();

    /// <summary>持久化到 %LOCALAPPDATA%\Siphon\uri_stats.json（与 host_health.json 并列）。</summary>
    public void Save()
    {
        Dictionary<string, UriStat> snapshot;
        lock (_gate)
        {
            snapshot = new Dictionary<string, UriStat>(_stats, StringComparer.OrdinalIgnoreCase);
            _lastSave = _now();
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
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] URI 速度观测持久化失败：{0}", ex.Message));
        }
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(_file))
            {
                return;
            }

            var saved = JsonSerializer.Deserialize<Dictionary<string, UriStat>>(
                File.ReadAllText(_file, Encoding.UTF8), Json.Options);
            Restore(saved);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] URI 速度观测读取失败：{0}", ex.Message));
        }
    }

    private void MaybeSave(DateTimeOffset moment)
    {
        if (moment - _lastSave < SaveThrottle)
        {
            return;
        }

        Save();
    }
}

/// <summary>
/// 多镜像下载：把 aria2 的「自适应选择 → 失败切换 → 超时倍增重试」真正闭环到传输层，
/// 而不只是给出一个排序结果。urls 里可以放同一文件的多个镜像/CDN 节点。
/// </summary>
public sealed class MirrorDownloadService : IFeatureService
{
    public string Name => "mirror-download";
    public string Description => L10n.T("按自适应 URI 选择挑选镜像下载，失败自动切换，超时后倍增 timeout 重试");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var urls = MirrorSelectService.ReadStrings(args, "urls");
        var dest = FeatureResult.String(args, "dest");
        if (urls.Count == 0 || string.IsNullOrWhiteSpace(dest))
        {
            return FeatureResult.Fail(L10n.T("urls 与 dest 不能为空"));
        }

        var split = Math.Max(1, FeatureResult.Int(args, "split", 1));
        var selector = new AdaptiveUriSelector(split: split);
        selector.Restore(AdaptiveUriSelector.Shared.Snapshot());
        var shared = AdaptiveUriSelector.Shared;
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<string>();
        var timedOut = new List<string>();
        var maxAttempts = Math.Min(urls.Count, 8);
        var timeout = selector.TimeoutSeconds;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var pick = selector.Select(urls, split);
            var url = pick?.Url ?? urls.FirstOrDefault(u => !tried.Contains(u));
            if (string.IsNullOrEmpty(url))
            {
                break;
            }

            // 选择器把同一个候选又给回来时，强制换一个没试过的镜像。
            if (!tried.Add(url))
            {
                url = urls.FirstOrDefault(u => !tried.Contains(u));
                if (url is null)
                {
                    break;
                }

                tried.Add(url);
            }

            var task = new DownloadTask
            {
                Source = url,
                Destination = dest,
                Name = TaskNaming.InferName(url),
                ConflictPolicy = FeatureResult.String(args, "conflictPolicy", "rename")
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(timeout));
            var watch = Stopwatch.StartNew();
            try
            {
                var engine = new NativeHttpEngine();
                await engine.RunAsync(task, new Progress<TransferProgress>(static _ => { }), cts.Token)
                    .ConfigureAwait(false);
                watch.Stop();
                var bytes = File.Exists(task.Destination) ? new FileInfo(task.Destination).Length : 0;
                shared.NoteSuccess(url, bytes, watch.Elapsed.TotalSeconds);
                shared.Save();
                return FeatureResult.Ok(node =>
                {
                    node["selected"] = url;
                    node["exploratory"] = pick?.Exploratory ?? false;
                    node["reason"] = pick?.Reason ?? "";
                    node["bytes"] = bytes;
                    node["finalPath"] = task.Destination;
                    node["attempts"] = attempt + 1;
                    node["timeoutSeconds"] = timeout;
                });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                watch.Stop();
                timedOut.Add(url);
                shared.NoteFailure(url, timeout: true);
                failures.Add(L10n.T("超时 {0:0.#}s：{1}", timeout, url));
                CleanupPart(task.Destination);
                // 全部候选都超时后放宽阈值再试一轮（aria2 mayRetryWithIncreasedTimeout）。
                timeout = selector.MayRetryWithIncreasedTimeout(timedOut);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                watch.Stop();
                shared.NoteFailure(url, IsTimeout(ex));
                failures.Add($"{ex.Message}：{url}");
                CleanupPart(task.Destination);
            }
        }

        shared.Save();
        return FeatureResult.Fail(L10n.T("所有镜像均失败：{0}", string.Join(" | ", failures)), "mirrors_exhausted");
    }

    private static bool IsTimeout(Exception ex)
        => ex is TimeoutException or TaskCanceledException ||
           ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
           ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);

    private static void CleanupPart(string destination)
    {
        try
        {
            var part = destination + NativeHttpEngine.PartSuffix;
            if (File.Exists(part))
            {
                File.Delete(part);
            }
        }
        catch
        {
            // 清理失败不影响切换下一个镜像。
        }
    }
}
