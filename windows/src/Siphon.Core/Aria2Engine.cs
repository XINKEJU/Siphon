using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// aria2 引擎：负责 addUri / addTorrent，并轮询 tellStatus 把进度回填到任务。
/// 暂停通过取消轮询 + aria2.forcePause 实现，恢复时优先 unpause 原 GID。
/// </summary>
public sealed class Aria2Engine : IDownloadEngine
{
    private readonly Aria2Bootstrap _bootstrap;

    public Aria2Engine(Aria2Bootstrap bootstrap)
    {
        _bootstrap = bootstrap;
    }

    public string Name => "aria2";

    public bool CanHandle(DownloadTask task) => true;

    public async Task RunAsync(DownloadTask task, IProgress<TransferProgress> progress,
        CancellationToken cancellationToken)
    {
        var client = await _bootstrap.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);

        string? gid = task.EngineGid;
        if (!string.IsNullOrWhiteSpace(gid))
        {
            try
            {
                await client.UnpauseAsync(gid, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // GID 已失效（应用重启 / aria2 重启），重新添加。
                gid = null;
            }
        }

        if (string.IsNullOrWhiteSpace(gid))
        {
            gid = await AddAsync(task, client, _bootstrap.SequentialDownload, cancellationToken)
                .ConfigureAwait(false);
        }

        task.EngineGid = gid;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                JsonNode? status;
                try
                {
                    status = await client.TellStatusAsync(gid!, cancellationToken).ConfigureAwait(false);
                }
                catch (Aria2Exception ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    // GID 丢失时重新添加一次，避免任务永远卡住。
                    task.EngineGid = null;
                    gid = await AddAsync(task, client, _bootstrap.SequentialDownload, cancellationToken)
                        .ConfigureAwait(false);
                    task.EngineGid = gid;
                    continue;
                }

                if (status is null)
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var state = GetString(status, "status");
                var downloaded = GetLong(status, "completedLength");
                var total = GetLong(status, "totalLength");
                var speed = GetDouble(status, "downloadSpeed");
                var peers = (int)GetLong(status, "connections");

                task.Downloaded = downloaded;
                if (total > 0)
                {
                    task.Total = total;
                }

                task.Peers = peers;
                // A2：BT 任务的做种数；HTTP 任务 numSeeders 恒为 0。
                task.Seeders = (int)GetLong(status, "numSeeders");
                progress.Report(new TransferProgress(downloaded, task.Total, speed, peers));
                ApplyFiles(task, status);

                // .torrent / .metalink 的"元数据下载"会先完成并派生真正的内容 GID。
                // 继续跟踪 followedBy，避免任务被误判为完成而 aria2 仍在后台下载。
                if (status["followedBy"] is JsonArray followed && followed.Count > 0)
                {
                    var nextGid = followed[0]?.ToString();
                    if (!string.IsNullOrWhiteSpace(nextGid) &&
                        !string.Equals(nextGid, gid, StringComparison.Ordinal))
                    {
                        gid = nextGid;
                        task.EngineGid = gid;
                        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                switch (state)
                {
                    case "complete":
                        if (task.Total <= 0)
                        {
                            task.Total = downloaded;
                        }

                        return;
                    case "active" when total > 0 && downloaded >= total:
                        // BT 完成后 aria2 仍会处于 active（做种）；P0 以字节完整作为完成。
                        task.Total = total;
                        return;
                    case "error":
                        throw new Aria2Exception(string.IsNullOrWhiteSpace(GetString(status, "errorMessage"))
                            ? L10n.T("aria2 下载失败")
                            : GetString(status, "errorMessage")!);
                    case "removed":
                        throw new Aria2Exception(L10n.T("任务已在 aria2 中被移除"));
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户暂停：让 aria2 保留 GID 与部分文件，恢复时可以 unpause。
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await client.PauseAsync(gid!, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // aria2 已退出或 GID 已完成。
            }

            throw;
        }
    }

    /// <summary>
    /// 按任务代理 → aria2 选项值。空串表示显式绕过代理；null 表示继承全局设置。
    /// system / auto_detect 也视为继承：由 GlobalProxy 统一决定走系统代理还是手动代理。
    /// </summary>
    internal static string? Aria2ProxyOverride(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value is "direct")
        {
            return "";
        }

        if (value is "system" or "auto_detect")
        {
            return null;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" or "socks" or "socks4" or "socks5" &&
            !string.IsNullOrEmpty(uri.Host))
        {
            return value;
        }

        var parts = value.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[1], out var port) && port is > 0 and <= 65535 &&
            !string.IsNullOrWhiteSpace(parts[0]))
        {
            return $"http://{value}";
        }

        return null;
    }

    /// <summary>
    /// 任务没有显式代理时，按全局设置解析（规则 → 手动 / 系统，PAC 需要按 URL 求值）。
    /// </summary>
    private static async Task<string?> ResolveProxyAsync(DownloadTask task, CancellationToken cancellationToken)
    {
        var explicitValue = Aria2ProxyOverride(task.Proxy);
        if (explicitValue is not null)
        {
            return explicitValue;
        }

        var isHttp = Uri.TryCreate(task.Source, UriKind.Absolute, out var uri) &&
                     uri.Scheme is "http" or "https";
        var decision = isHttp
            ? await GlobalProxy.ResolveAsync(task.Source, uri!.Host, cancellationToken).ConfigureAwait(false)
            : GlobalProxy.ResolveStatic(task.Source);

        // aria2 的 --all-proxy 只接受 http:// 代理，socks5:// 会直接报
        // "unrecognized proxy format" 让任务失败；这里提前给出可操作的错误，
        // 而不是把代理悄悄丢掉导致直连（那会泄露真实 IP）。
        if (decision.ProxyUrl is { } proxy && proxy.StartsWith("socks", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                L10n.T("aria2 引擎不支持 SOCKS 代理：BT / 磁力 / Metalink 只能走 HTTP 代理。") +
                L10n.T("请把全局代理改成 HTTP，或为该任务单独设置 direct。"));
        }

        return decision.ProxyUrl;
    }

    /// <summary>0.6.0 BT 做种：按 GID 调整单任务选项，绝不修改全局设置。</summary>
    public async Task SetTaskOptionAsync(DownloadTask task, string key, string value,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(task.EngineGid))
        {
            throw new InvalidOperationException(L10n.T("任务尚未获得 aria2 GID，无法调整做种参数"));
        }

        var client = await _bootstrap.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        await client.ChangeOptionAsync(task.EngineGid,
            new Dictionary<string, string> { [key] = value }, cancellationToken).ConfigureAwait(false);
    }

    public Task SetSeedRatioAsync(DownloadTask task, double? ratio, CancellationToken cancellationToken = default)
        => SetTaskOptionAsync(task, "seed-ratio",
            (ratio ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken);

    public Task SetSeedTimeAsync(DownloadTask task, int? minutes, CancellationToken cancellationToken = default)
        => SetTaskOptionAsync(task, "seed-time", (minutes ?? 0).ToString(), cancellationToken);

    public Task SetUploadLimitAsync(DownloadTask task, long? bytesPerSec, CancellationToken cancellationToken = default)
        => SetTaskOptionAsync(task, "max-upload-limit", (bytesPerSec ?? 0).ToString(), cancellationToken);

    private static async Task<string> AddAsync(DownloadTask task, Aria2RpcClient client, bool sequential,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(task.Destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = SiphonPaths.DefaultDownloadDirectory;
        }

        Directory.CreateDirectory(directory);

        var options = new Dictionary<string, string>
        {
            ["dir"] = directory
        };

        var isTorrent = task.Protocol is "torrent" or "bittorrent";
        var isMetalink = task.Protocol is "metalink";

        if (!isTorrent && !isMetalink)
        {
            options["out"] = Path.GetFileName(task.Destination);
        }

        // .torrent URL 交给 aria2 跟随；本地 .torrent 走下面的 addTorrent。
        if (isTorrent)
        {
            options["follow-torrent"] = "true";
        }

        // .metalink URL 交给 aria2 跟随，避免被当作普通文件下载。
        if (isMetalink)
        {
            options["follow-metalink"] = "true";
        }

        if (string.Equals(task.ConflictPolicy, "overwrite", StringComparison.OrdinalIgnoreCase))
        {
            options["allow-overwrite"] = "true";
            options["auto-file-renaming"] = "false";
        }
        else
        {
            options["auto-file-renaming"] = "true";
        }

        if (task.Headers.TryGetValue("Referer", out var referer) && !string.IsNullOrWhiteSpace(referer))
        {
            options["referer"] = referer;
        }

        if (task.Headers.TryGetValue("User-Agent", out var userAgent) && !string.IsNullOrWhiteSpace(userAgent))
        {
            options["user-agent"] = userAgent;
        }

        // H10：顺序下载只对种子任务生效；magnet 由 aria2 跟随解析后同样按该选项执行。
        if (sequential && task.Protocol is "torrent" or "bittorrent" or "magnet")
        {
            options["stream-piece-selector"] = "inorder";
        }

        // H9：公共 tracker 注入（默认列表 + 用户补充），BT / 磁力任务生效。
        if (task.Protocol is "torrent" or "bittorrent" or "magnet")
        {
            var trackers = PublicTrackers.BtTrackerValue();
            if (!string.IsNullOrWhiteSpace(trackers))
            {
                options["bt-tracker"] = trackers;
            }

            // H18：磁力任务把 aria2 解析出的元数据存成 .torrent，供「保存 .torrent…」导出。
            if (task.Protocol == "magnet")
            {
                options["bt-save-metadata"] = "true";
            }
        }

        // D7：来源主机在站点登录表里时，给 aria2 任务带上 HTTP Basic 认证。
        if (Uri.TryCreate(task.Source, UriKind.Absolute, out var siteUri) &&
            SiteLogins.Find(siteUri.Host) is { } login)
        {
            options["http-user"] = login.Username;
            options["http-passwd"] = login.Password;
        }

        // 0.6.0：siphon.* 是交接控制键，aria2 会静默接受未知选项，必须翻译后剥离。
        // 任务显式 direct 时传空串，覆盖可能存在的全局代理；继承时按全局设置解析。
        var proxy = await ResolveProxyAsync(task, cancellationToken).ConfigureAwait(false);
        if (proxy is not null)
        {
            options["all-proxy"] = proxy;
            options["http-proxy"] = proxy;
            options["https-proxy"] = proxy;
        }

        // B13：aria2 的 --interface 同时支持网卡名与地址，这里统一传地址。
        if (OutboundBinding.Aria2Interface is { } boundInterface)
        {
            options["interface"] = boundInterface;
        }

        JsonNode? result;
        if (!string.IsNullOrWhiteSpace(task.TorrentFile) && File.Exists(task.TorrentFile))
        {
            var bytes = await File.ReadAllBytesAsync(task.TorrentFile, cancellationToken).ConfigureAwait(false);
            result = await client.AddTorrentAsync(bytes, options, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(task.MetalinkFile) && File.Exists(task.MetalinkFile))
        {
            // 本地 .metalink 必须走 addMetalink，否则会被当作种子解析失败。
            var bytes = await File.ReadAllBytesAsync(task.MetalinkFile, cancellationToken).ConfigureAwait(false);
            result = await client.AddMetalinkAsync(bytes, options, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // G04：aria2 支持同一任务带多个 URI，由它在内部自行回退（等价于多 CDN 故障转移）。
            // 只传主地址时行为与旧版本一致；镜像按健康度排过序，主地址仍为首选。
            var uris = MirrorFailoverEngine.RankCandidates(task);
            if (uris.Count > 1)
            {
                // 回归脚本据此断言「多 URI 真的进了 aria2」，而不仅是候选列表非空。
                SiphonLog.Info(L10n.T("[aria2] 单任务提交 {0} 个 URI（主地址 + {1} 个镜像）", uris.Count, uris.Count - 1));
            }

            result = await client.AddUriAsync(uris, options, cancellationToken)
                .ConfigureAwait(false);
        }

        // addUri / addTorrent 返回单个 GID；addMetalink 返回每个文件一个 GID 的数组。
        var gid = result switch
        {
            JsonArray array when array.Count > 0 => array[0]?.GetValue<string>(),
            JsonValue value => value.GetValue<string>(),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(gid))
        {
            throw new Aria2Exception(L10n.T("aria2 未返回 GID"));
        }

        return gid;
    }

    /// <summary>
    /// 从 tellStatus.files 回填真实落盘路径：单文件任务可以直接“打开文件”，
    /// 多文件种子/元链接则把目录作为保存位置。这样 URL .torrent / .metalink
    /// 不再停留在“下载了一个描述文件”的错误认知上。
    /// </summary>
    private static void ApplyFiles(DownloadTask task, JsonNode status)
    {
        if (status["files"] is not JsonArray files || files.Count == 0)
        {
            return;
        }

        var paths = new List<string>();
        foreach (var file in files)
        {
            var path = file?["path"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(path))
            {
                paths.Add(path);
            }
        }

        if (paths.Count == 0)
        {
            return;
        }

        if (paths.Count == 1)
        {
            task.Destination = paths[0];
            task.Name = Path.GetFileName(paths[0]);
        }
        else
        {
            var first = paths[0];
            var directory = Path.GetDirectoryName(first);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                task.Destination = directory;
            }
        }
    }

    private static string? GetString(JsonNode node, string name)
    {
        var value = node[name];
        return value is null ? null : value.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? value.GetValue<string>()
            : value.ToString();
    }

    private static long GetLong(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return 0;
        }

        if (value.GetValueKind() == System.Text.Json.JsonValueKind.String)
        {
            return long.TryParse(value.GetValue<string>(), out var parsed) ? parsed : 0;
        }

        return value.GetValue<long>();
    }

    private static double GetDouble(JsonNode node, string name)
    {
        var value = node[name];
        if (value is null)
        {
            return 0;
        }

        if (value.GetValueKind() == System.Text.Json.JsonValueKind.String)
        {
            return double.TryParse(value.GetValue<string>(), out var parsed) ? parsed : 0;
        }

        return value.GetValue<double>();
    }
}