using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
namespace Siphon.Core;
public sealed partial class LoopbackApiServer : IDisposable{
    private object ConfigPayload() => new
    {
        ok = true,
        globalConcurrent = _manager.Config.GlobalConcurrent,
        speedLimit = _manager.Config.SpeedLimit,
        downloadDirectory = _manager.Config.DownloadDirectory,
        conflictPolicy = _manager.Config.ConflictPolicy,
        queueRunning = _manager.Config.QueueRunning,
        idleLimitEnabled = _manager.Config.IdleLimitEnabled,
        idleLimit = _manager.Config.IdleSpeedLimit,
        idleThresholdMinutes = _manager.Config.IdleThresholdMinutes,
        hourlyQuotaEnabled = _manager.Config.HourlyQuotaEnabled,
        hourlyQuota = _manager.Config.HourlyQuota,
        schedulerEnabled = _manager.Config.SchedulerEnabled,
        schedulerMode = _manager.Config.SchedulerMode,
        schedulerStart = _manager.Config.SchedulerStartTime,
        schedulerStop = _manager.Config.SchedulerStopTime,
        schedulerOnceAt = _manager.Config.SchedulerOnceAt,
        webhookUrl = _manager.Config.WebhookUrl,
        webhookOnComplete = _manager.Config.WebhookOnComplete,
        webhookOnError = _manager.Config.WebhookOnError,
        clickNLoadEnabled = _manager.Config.ClickNLoadEnabled,
        ytDlpPath = _manager.Config.YtDlpPath,
        galleryDlPath = _manager.Config.GalleryDlPath,
        // 2026-12-11：把 B13/新 G07/G09 的设置也暴露出来，避免 REST 看不到实际生效值。
        proxyMode = _manager.Config.ProxyMode,
        proxyUrl = _manager.Config.ProxyUrl,
        proxyBypass = _manager.Config.ProxyBypass,
        proxyPacUrl = _manager.Config.ProxyPacUrl,
        outboundInterface = _manager.Config.OutboundInterface,
        dnsMode = _manager.Config.DnsMode,
        dnsEndpoint = _manager.Config.DnsEndpoint,
        dnsFallbackToSystem = _manager.Config.DnsFallbackToSystem,
        dnsStatus = DnsRouting.Describe(),
        resolveSiteLinks = _manager.Config.ResolveSiteLinks,
        saveTorrentLinksAsFiles = _manager.Config.SaveTorrentLinksAsFiles,
        openProgressWindowOnStart = _manager.Config.OpenProgressWindowOnStart,
        progressWindowStartMinimized = _manager.Config.ProgressWindowStartMinimized,
        mirrorFailoverEnabled = _manager.Config.MirrorFailoverEnabled,
        mirrorAttemptTimeoutSeconds = _manager.Config.MirrorAttemptTimeoutSeconds,
        // 队列层级与策略：回归脚本靠它做「改动前快照 → 结束后精确还原」。
        // 键名与 POST /config 接受的形状保持一致，快照才能原样写回。
        queueParents = _manager.Config.QueueParents,
        queuePolicies = _manager.Config.QueuePolicies.ToDictionary(
            pair => pair.Key,
            pair => new
            {
                mode = pair.Value.Mode,
                maxConcurrent = pair.Value.MaxConcurrent,
                windowStart = pair.Value.WindowStart,
                windowStop = pair.Value.WindowStop,
                hourlyQuota = pair.Value.HourlyQuota
            })
    };
    private static object TaskSummary(DownloadTask task) => new
    {
        id = task.Id.ToString(),
        name = task.Name,
        url = task.Source,
        state = StateText(task.State),
        priority = task.Priority,
        downloaded = task.Downloaded,
        total = task.Total,
        speed = Math.Round(task.Speed),
        etaSeconds = task.EtaSeconds.HasValue ? Math.Round(task.EtaSeconds.Value, 1) : (double?)null,
        queue = task.Queue
    };
    private static object TaskDetail(DownloadTask task) => new
    {
        id = task.Id.ToString(),
        name = task.Name,
        url = task.Source,
        state = StateText(task.State),
        queue = task.Queue,
        priority = task.Priority,
        destination = task.Destination,
        downloaded = task.Downloaded,
        total = task.Total,
        speed = Math.Round(task.Speed),
        etaSeconds = task.EtaSeconds.HasValue ? Math.Round(task.EtaSeconds.Value, 1) : (double?)null,
        peers = task.Peers,
        error = task.Error ?? "",
        engine = task.Engine ?? "",
        gid = task.EngineGid ?? "",
        proxy = MaskProxy(task.Proxy),
        mirrors = task.Mirrors.ToArray(),
        createdAt = task.CreatedAt.ToString("O"),
        completedAt = task.CompletedAt?.ToString("O")
    };
    /// <summary>回环 API 只给本机进程看，但口令没有暴露的必要，统一打码。</summary>
    private static string MaskProxy(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
        {
            return "";
        }

        return Uri.TryCreate(proxy, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? proxy.Replace(uri.UserInfo, "***:***", StringComparison.Ordinal)
            : proxy;
    }
    /// <summary>用户可见五态投影：removed 与 paused 同投影为 stopped（state-machine.v1.md）。</summary>
    public static string StateText(DownloadState state) => TaskStateContract.ToUserVisible(state);
    private static bool IsTorrentProtocol(string protocol)
        => protocol is "torrent" or "bittorrent" or "magnet";
    private static (string Status, string Body) Ok(object payload)
        => ("200 OK", Json.ToJson(payload));
    private static string Error(string code, string message)
        => Json.ToJson(new { ok = false, code, error = message });
    /// <summary>视频浮钮按 why 区分失败原因，普通 Error 的 code 字段它读不到。</summary>
    private static string BrowserVideoFailure(string why, string error)
        => Json.ToJson(new { ok = false, why, error });
    private static bool IsHttpUrl(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
           uri.Scheme is "http" or "https";
    /// <summary>yt-dlp 结果里挑一个可下载直链；优先合并流，其次 mp4，再退第一个。</summary>
    private static string? FirstPlayableUrl(JsonObject? info)
    {
        if (info is null)
        {
            return null;
        }

        if (IsHttpUrl(GetString(info, "directUrl")))
        {
            return GetString(info, "directUrl")!.Trim();
        }

        if (info["formats"] is not JsonArray formats)
        {
            return null;
        }

        string? fallback = null;
        foreach (var element in formats)
        {
            if (element is not JsonObject format || !IsHttpUrl(GetString(format, "url")))
            {
                continue;
            }

            var address = GetString(format, "url")!.Trim();
            if (string.Equals(GetString(format, "ext"), "mp4", StringComparison.OrdinalIgnoreCase))
            {
                return address;
            }
            fallback ??= address;
        }
        return fallback;
    }
}
