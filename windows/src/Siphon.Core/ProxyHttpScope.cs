using System.Net.Http;

namespace Siphon.Core;

/// <summary>
/// G02：HLS / DASH 引擎内部有大量静态辅助方法（<c>DownloadSegmentAsync</c>、
/// <c>GetStringAsync</c>、<c>DashSupportHttpClient.*</c>），客户端是 <c>static readonly</c> 字段，
/// 没法逐调用传参。原来这两个引擎只吃出站绑定、完全绕过代理。
///
/// 这里用 <see cref="AsyncLocal{T}"/> 在引擎入口压入一个「按任务 URL 解析过代理」的客户端，
/// 静态字段改成 <c>ProxyHttpScope.Active ?? 默认客户端</c>。作用域退出时释放客户端，
/// 避免带代理的连接池被后续任务复用（那会让直连任务也走代理）。
/// </summary>
public static class ProxyHttpScope
{
    private static readonly AsyncLocal<HttpClient?> Current = new();

    /// <summary>当前作用域内的客户端；null 表示用各引擎自己的默认客户端。</summary>
    public static HttpClient? Active => Current.Value;

    /// <summary>
    /// 进入下载作用域：解析代理 → 建客户端 → 压入 AsyncLocal。
    /// 直连且未绑定网卡时返回空作用域（不建客户端，继续用默认连接池）。
    /// </summary>
    public static async Task<Lease> EnterAsync(string url, CancellationToken cancellationToken = default)
    {
        var previous = Current.Value;

        ProxyDecision decision;
        try
        {
            decision = await GlobalProxy.ResolveAsync(url, null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 代理解析失败不该让下载失败，退化为直连。
            decision = ProxyDecision.Direct;
        }

        var webProxy = SystemProxy.CreateWebProxy(decision.ProxyUrl);
        if (webProxy is null && !OutboundBinding.IsActive)
        {
            return new Lease(null, previous);
        }

        var handler = OutboundBinding.CreateHandler(webProxy);
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        Current.Value = client;
        if (webProxy is not null)
        {
            SiphonLog.Info($"流式引擎使用代理 {decision.ProxyUrl}（来源 {decision.Source}）");
        }

        return new Lease(client, previous);
    }

    /// <summary>作用域句柄：Dispose 时还原上一个客户端并释放本次新建的客户端。</summary>
    public sealed class Lease : IDisposable
    {
        private readonly HttpClient? _client;
        private readonly HttpClient? _previous;
        private bool _disposed;

        internal Lease(HttpClient? client, HttpClient? previous)
        {
            _client = client;
            _previous = previous;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Current.Value = _previous;
            _client?.Dispose();
        }
    }
}
