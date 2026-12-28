using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Siphon.Core;

/// <summary>
/// 本地回环控制接口（默认 127.0.0.1:17801）。
///
/// 用 TcpListener 手写最小 HTTP/1.1，而不是 HttpListener：
/// HttpListener 在 Windows 上默认需要 URL ACL，非管理员运行会 503。
///
/// 安全模型与 macOS 版一致：
/// - 只绑定 127.0.0.1；
/// - 校验 Host，拒绝 DNS rebinding；
/// - 除 GET /ping 外都要 Bearer token；
/// - 不返回 CORS 头，网页无法读取响应。
/// </summary>
public sealed partial class LoopbackApiServer : IDisposable
{
    public const int DefaultPort = 17801;
    private readonly DownloadManager _manager;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, IdempotencyEntry> _idempotency = new(StringComparer.Ordinal);
    private Task? _acceptTask;
    private bool _disposed;
    private const int IdempotencyTtlMinutes = 60;
    private const int IdempotencyMaxEntries = 512;
    public LoopbackApiServer(DownloadManager manager, int port = DefaultPort)
    {
        _manager = manager;
        Port = port;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }
    public int Port { get; }
    public bool IsRunning => _acceptTask is { IsCompleted: false };
    public void Start()
    {
        // 启动即发布令牌文件，浏览器网关 / CLI 才能在不接触网络的情况下拿到它。
        _ = LocalAuthToken.Current();
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }
    public void Stop()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch
        {
            // 已停止。
        }

        try
        {
            _acceptTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 取消导致的异常忽略。
        }
    }
    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }
    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                // SSE 是长连接，不能走普通的 Content-Length 响应路径。
                if (request.Method == "GET" && request.Path == "/events")
                {
                    if (!IsLocalHost(request.Headers))
                    {
                        await WriteResponseAsync(stream, "403 Forbidden", Error("invalid_host", "invalid host"),
                            cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (!request.Headers.TryGetValue("Authorization", out var sseAuth) ||
                        !LocalAuthToken.Verify(sseAuth))
                    {
                        await WriteResponseAsync(stream, "401 Unauthorized",
                            Error("unauthorized", "missing or invalid token"), cancellationToken)
                            .ConfigureAwait(false);
                        return;
                    }

                    await HandleEventsAsync(stream, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var (status, body) = await DispatchAsync(request, cancellationToken).ConfigureAwait(false);
                await WriteResponseAsync(stream, status, body, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务停止。
            }
            catch (Exception ex)
            {
                try
                {
                    using var stream = client.GetStream();
                    await WriteResponseAsync(stream, "500 Internal Server Error",
                        Error("internal_error", ex.Message), CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 客户端已断开。
                }
            }
        }
    }
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _cts.Dispose();
    }
    private sealed record HttpRequest(
        string Method,
        string Path,
        string Query,
        Dictionary<string, string> Headers,
        byte[] Body);
    private sealed record IdempotencyEntry(
        string Fingerprint,
        string Status,
        string Body,
        DateTimeOffset Expires);
}