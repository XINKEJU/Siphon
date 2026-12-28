using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>C5：Windows 空闲检测（GetLastInputInfo）。</summary>
public static class IdleMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    /// <summary>距最后一次键鼠输入的时间；调用失败返回零。</summary>
    public static TimeSpan GetIdleTime()
    {
        try
        {
            var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info))
            {
                return TimeSpan.Zero;
            }

            var now = GetTickCount();
            var elapsed = unchecked(now - info.dwTime);
            return TimeSpan.FromMilliseconds(Math.Min(elapsed, int.MaxValue));
        }
        catch
        {
            return TimeSpan.Zero;
        }
    }
}

/// <summary>G06：单个队列的配额快照。</summary>
public sealed record QueueQuotaStatus(string Queue, long LimitBytes, long UsedBytes, bool Exhausted);

/// <summary>C5/C6/C10/C12 的只读运行状态，供 Options 与本地接口展示。</summary>
public sealed class AutomationStatus
{
    public bool IdleLimitEnabled { get; set; }
    public bool IdleActive { get; set; }
    public double IdleSeconds { get; set; }
    public string IdleSpeedLimit { get; set; } = "";
    public long EffectiveSpeedLimitBytes { get; set; }

    public bool HourlyQuotaEnabled { get; set; }
    public string HourlyQuota { get; set; } = "";
    public long QuotaLimitBytes { get; set; }
    public long QuotaUsedBytes { get; set; }
    public string QuotaHour { get; set; } = "";
    public bool QuotaExhausted { get; set; }

    /// <summary>G06：每个队列自己的每小时配额用量。</summary>
    public List<QueueQuotaStatus> QueueQuotas { get; set; } = new();

    /// <summary>
    /// 空闲降速 + 每小时配额的人读摘要（P1 重构自 OptionsWindow.Net 的 AutomationSummary，
    /// 设置页与本地 REST 接口共用同一投影文案）。
    /// </summary>
    public string Describe()
    {
        var quota = HourlyQuotaEnabled
            ? $"{TaskNaming.FormatBytes(QuotaUsedBytes)} / {TaskNaming.FormatBytes(QuotaLimitBytes)}" +
              (QuotaExhausted ? L10n.T("（已用尽，已暂停）") : "")
            : L10n.T("已关闭");
        return L10n.T("空闲 {0:0} 秒 · 空闲降速：{1} · ", IdleSeconds, IdleActive ? L10n.T("已生效") : L10n.T("未触发")) +
               L10n.T("当前生效限速：{0}", EffectiveSpeedLimitBytes > 0 ? TaskNaming.FormatBytes(EffectiveSpeedLimitBytes) + "/s" : L10n.T("不限速")) + "\n" +
               L10n.T("本小时用量（{0}）：{1}", QuotaHour, quota);
    }

    public bool SchedulerEnabled { get; set; }
    public string SchedulerMode { get; set; } = "";
    public string SchedulerState { get; set; } = "";
    public string SchedulerNextEvent { get; set; } = "";
    public bool RtcWakeArmed { get; set; }
    public string RtcWakeState { get; set; } = "";
    public bool AutoRetryEnabled { get; set; }
    public int AutoRetryMax { get; set; }
    public int AutoRetryDelaySeconds { get; set; }

    public bool QueueRunning { get; set; }

    public string WebhookUrl { get; set; } = "";
    public bool WebhookOnComplete { get; set; }
    public bool WebhookOnError { get; set; }
}

/// <summary>C12：Webhook 发送结果。</summary>
public sealed record WebhookResult(bool Ok, int StatusCode, string? Error = null, bool Blocked = false)
{
    public static WebhookResult Failure(string error, bool blocked = false)
        => new(false, 0, error, blocked);
}

/// <summary>
/// C12：完成/失败 Webhook。JSON POST + HMAC-SHA256 签名。
/// 只允许 http/https，并在连接阶段校验解析后的 IP，拒绝环回、私网、链路本地与保留地址，
/// 从而避免把本地接口或内网服务当作 SSRF 跳板。
/// </summary>
public sealed class WebhookNotifier : IDisposable
{
    private readonly HttpClient _http;

    public WebhookNotifier()
    {
        // 测试端点与正式事件共用这一套连接校验，避免出现“测试放行、正式拒绝”的绕过。
        _http = new HttpClient(CreateHandler()) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static SocketsHttpHandler CreateHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            // 不用系统代理：否则 ConnectCallback 看到的是代理地址，SSRF 校验会失效。
            // Webhook 的安全性优先于跟随系统代理。
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;

                var addresses = IPAddress.TryParse(host, out var literal)
                    ? new[] { literal }
                    : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

                if (addresses.Length == 0)
                {
                    throw new SocketException((int)SocketError.HostNotFound);
                }

                // 任一解析结果落在受限网段就整体拒绝，防止 DNS 轮询绕过。
                foreach (var address in addresses)
                {
                    if (!IsPublicAddress(address))
                    {
                        throw new InvalidOperationException(L10n.T("Webhook 目标地址被拒绝：{0}", address));
                    }
                }

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addresses[0], port, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    public async Task<WebhookResult> SendAsync(string url, string? secret, string eventName,
        DownloadTask task, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri))
        {
            return WebhookResult.Failure(L10n.T("Webhook 地址不是合法 URL"));
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            return WebhookResult.Failure(L10n.T("Webhook 只支持 http/https，当前为 {0}", uri.Scheme));
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return WebhookResult.Failure(L10n.T("Webhook 地址不允许携带用户名/密码"));
        }

        if (uri.IsLoopback || IsRestrictedHostName(uri.Host))
        {
            return WebhookResult.Failure(L10n.T("Webhook 目标被拒绝（回环/本地地址）"), blocked: true);
        }

        var payload = BuildPayload(eventName, task);
        var body = payload.ToJsonString(Json.Options);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Siphon-Event", eventName);
        request.Headers.TryAddWithoutValidation("User-Agent", "Siphon/0.6.4 (Windows)");
        request.Headers.TryAddWithoutValidation("X-Siphon-Signature",
            "sha256=" + Sign(body, secret ?? ""));

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                SiphonLog.Warn(L10n.T("Webhook 返回 HTTP {0}（{1}）", (int)response.StatusCode, eventName));
                return new WebhookResult(false, (int)response.StatusCode,
                    $"HTTP {(int)response.StatusCode}");
            }

            SiphonLog.Info(L10n.T("Webhook 已发送：{0} → {1}", eventName, uri.Host));
            return new WebhookResult(true, (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("Webhook 发送失败（{0}）", eventName), ex);
            var blocked = ex is InvalidOperationException &&
                          ex.Message.Contains(L10n.T("Webhook 目标地址被拒绝"), StringComparison.Ordinal);
            return WebhookResult.Failure(ex.Message, blocked);
        }
    }

    private static JsonObject BuildPayload(string eventName, DownloadTask task) => new()
    {
        ["event"] = eventName,
        ["timestamp"] = DateTimeOffset.Now.ToString("O"),
        ["app"] = "Siphon",
        ["task"] = new JsonObject
        {
            ["id"] = task.Id.ToString(),
            ["name"] = task.Name,
            ["url"] = task.Source,
            ["state"] = task.State.ToString().ToLowerInvariant(),
            ["destination"] = task.Destination,
            ["downloaded"] = task.Downloaded,
            ["total"] = task.Total,
            ["error"] = task.Error ?? "",
            ["completedAt"] = task.CompletedAt?.ToString("O") ?? ""
        }
    };

    private static string Sign(string body, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
    }

    private static bool IsRestrictedHostName(string host)
    {
        var name = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        return name is "localhost" or "localhost.localdomain" or "ip6-localhost" or "ip6-loopback"
            or "0.0.0.0" or "[::]" or "::";
    }

    /// <summary>RFC 1918/RFC 4193/RFC 6598 与各类保留地址均视为非公网。</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None) ||
                address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return false;
            }

            var bytes = address.GetAddressBytes();
            // fc00::/7（唯一本地地址）
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return false;
            }

            // 2001:db8::/32 文档地址
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8)
            {
                return false;
            }

            return true;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var octets = address.GetAddressBytes();
        if (octets[0] == 0 || octets[0] == 10 || octets[0] == 127)
        {
            return false;
        }

        if (octets[0] == 169 && octets[1] == 254)
        {
            return false; // 链路本地
        }

        if (octets[0] == 172 && octets[1] is >= 16 and <= 31)
        {
            return false;
        }

        if (octets[0] == 192 && octets[1] == 168)
        {
            return false;
        }

        if (octets[0] == 100 && octets[1] is >= 64 and <= 127)
        {
            return false; // CGNAT 100.64/10
        }

        if (octets[0] == 192 && octets[1] == 0 && octets[2] == 0)
        {
            return false; // 192.0.0.0/24 保留
        }

        if (octets[0] == 198 && octets[1] is 18 or 19)
        {
            return false; // 基准测试网段
        }

        if (octets[0] >= 224)
        {
            return false; // 组播/保留
        }

        return true;
    }

    public void Dispose()
    {
        _http.Dispose();
        GC.SuppressFinalize(this);
    }
}
