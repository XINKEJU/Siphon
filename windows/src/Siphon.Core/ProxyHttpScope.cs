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
///
/// 注意：设置 AsyncLocal 的那一步**必须**发生在调用方的上下文里。
/// AsyncLocal 的写入只向调用链下方流动，在 async 子方法里写入不会回传给调用方——
/// 早期版本把「解析代理 + 建客户端 + 写 AsyncLocal」整个放进一个 async 方法，
/// 结果日志写着「流式引擎使用代理」，实际请求全用默认连接池直连（回归 R05 抓到）。
/// 因此这里拆成两步：<see cref="ResolveAsync"/> 允许 async，<see cref="Enter"/> 是同步的。
/// </summary>
public static class ProxyHttpScope
{
    private static readonly AsyncLocal<HttpClient?> Current = new();

    /// <summary>当前作用域内的客户端；null 表示用各引擎自己的默认客户端。</summary>
    public static HttpClient? Active => Current.Value;

    /// <summary>按任务 URL 解析代理；解析失败退化为直连（不阻断下载）。</summary>
    public static async Task<ProxyDecision> ResolveAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GlobalProxy.ResolveAsync(url, null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return ProxyDecision.Direct;
        }
    }

    /// <summary>
    /// 进入下载作用域（同步，必须由引擎在自身上下文里调用）。
    /// 直连且未绑定网卡时返回空作用域，继续用默认连接池。
    /// </summary>
    public static Lease Enter(ProxyDecision decision)
    {
        var previous = Current.Value;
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
            SiphonLog.Info(L10n.T("流式引擎使用代理 {0}（来源 {1}）", decision.ProxyUrl, decision.Source));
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
