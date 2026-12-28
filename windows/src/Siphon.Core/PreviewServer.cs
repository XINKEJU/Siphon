using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

public readonly record struct PreviewByteRange(long Start, long End, bool Invalid);

/// <summary>
/// 本机回环预览服务：只暴露一个已注册文件，支持 Range（206 / Content-Range / Accept-Ranges）、
/// HEAD、MIME 推断与 token/Host 防护，且不允许任何形式的路径穿越。
/// </summary>
public sealed class PreviewServer : IAsyncDisposable
{
    private static readonly object RegistryGate = new();
    private static readonly Dictionary<string, PreviewServer> ActiveServers = new(StringComparer.Ordinal);

    private readonly string _file;
    private readonly string _mime;
    private readonly string _token;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _port;

    public PreviewServer(string path, string? mime = null, int port = 0, string? token = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException(L10n.T("预览文件不存在"), path);
        }

        _file = Path.GetFullPath(path);
        _mime = string.IsNullOrWhiteSpace(mime) ? InferMime(_file) : mime.Trim();
        _token = string.IsNullOrWhiteSpace(token) ? RandomToken() : token;
        _port = port;
    }

    public string Token => _token;
    public int Port => _port;
    public string FilePath => _file;
    public string Mime => _mime;
    public bool IsRunning => _listener?.IsListening == true;

    /// <summary>http://127.0.0.1:{port}/preview/{token}</summary>
    public string BaseUri => $"http://127.0.0.1:{_port}/preview/{_token}";

    public static string RandomToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>长度无关、逐字节累加的比较，避免按前缀猜 token。</summary>
    public static bool ConstantTimeEqual(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        if (a.Length != b.Length)
        {
            return false;
        }

        var diff = 0;
        for (var i = 0; i < a.Length; i++)
        {
            diff |= a[i] ^ b[i];
        }

        return diff == 0;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return;
        }

        var port = _port > 0 ? _port : FindFreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            listener.Close();
            throw new InvalidOperationException(L10n.T("预览服务无法在 127.0.0.1:{0} 启动：{1}", port, ex.Message), ex);
        }

        _listener = listener;
        _port = port;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        cts?.Cancel();
        var listener = _listener;
        _listener = null;
        try
        {
            listener?.Stop();
        }
        catch
        {
            // 已停止时忽略。
        }

        listener?.Close();
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // 接受循环因监听器关闭而退出，属正常情况。
            }
        }

        _loop = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    public static async Task<PreviewServer> StartForFileAsync(
        string path, string? mime = null, CancellationToken cancellationToken = default)
    {
        var server = new PreviewServer(path, mime);
        await server.StartAsync(cancellationToken).ConfigureAwait(false);
        lock (RegistryGate)
        {
            ActiveServers[server.Token] = server;
        }

        return server;
    }

    /// <summary>按 URL 或 token 停止已注册的预览服务。</summary>
    public static async Task<bool> StopByKeyAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        PreviewServer? server;
        lock (RegistryGate)
        {
            server = ActiveServers.Values.FirstOrDefault(s =>
                ConstantTimeEqual(s.Token, key) ||
                string.Equals(s.BaseUri, key, StringComparison.Ordinal) ||
                s.BaseUri.Contains(key, StringComparison.Ordinal));
            if (server is not null)
            {
                ActiveServers.Remove(server.Token);
            }
        }

        if (server is null)
        {
            return false;
        }

        await server.StopAsync().ConfigureAwait(false);
        return true;
    }

    private static int FindFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var listener = _listener;
            if (listener is null || !listener.IsListening)
            {
                return;
            }

            HttpListenerContext context;
            Task<HttpListenerContext> pending = listener.GetContextAsync();
            try
            {
                context = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // WaitAsync 取消后，底层 GetContextAsync 仍会因监听器被 Dispose 而抛
                // ObjectDisposedException。不显式观察这个任务，它就会变成
                // 「未观察的任务异常」在日志里刷一条 ERROR。
                ObserveQuietly(pending);
                return;
            }

            _ = Task.Run(() => HandleAsync(context), CancellationToken.None);
        }
    }

    private static void ObserveQuietly(Task task)
    {
        task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            var request = context.Request;
            var response = context.Response;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["Accept-Ranges"] = "bytes";

            if (request.HttpMethod is not ("GET" or "HEAD"))
            {
                await SendErrorAsync(response, 405, "method not allowed").ConfigureAwait(false);
                return;
            }

            var host = request.Headers["Host"] ?? request.Url?.Host ?? "";
            if (!IsLoopbackHost(host))
            {
                await SendErrorAsync(response, 403, "invalid host").ConfigureAwait(false);
                return;
            }

            // 唯一允许的 URL 路径：/preview/<token>。其它路径一律 404，杜绝目录穿越。
            var path = request.Url?.AbsolutePath ?? "";
            var expectedPath = "/preview/" + _token;
            if (!string.Equals(path, expectedPath, StringComparison.Ordinal))
            {
                await SendErrorAsync(response, 404, "unknown preview").ConfigureAwait(false);
                return;
            }

            var queryToken = request.QueryString["token"];
            if (!string.IsNullOrWhiteSpace(queryToken) && !ConstantTimeEqual(queryToken, _token))
            {
                await SendErrorAsync(response, 403, "invalid token").ConfigureAwait(false);
                return;
            }

            if (!File.Exists(_file))
            {
                await SendErrorAsync(response, 404, "preview file missing").ConfigureAwait(false);
                return;
            }

            var total = new FileInfo(_file).Length;
            var rangeHeader = request.Headers["Range"];
            var range = ParseRange(rangeHeader, total);
            if (range.Invalid || range.Start >= total || range.End < range.Start)
            {
                response.Headers["Content-Range"] = $"bytes */{total.ToString(CultureInfo.InvariantCulture)}";
                await SendErrorAsync(response, 416, "range not satisfiable", keepHeaders: true).ConfigureAwait(false);
                return;
            }

            var length = range.End - range.Start + 1;
            response.StatusCode = rangeHeader is null ? 200 : 206;
            response.ContentType = _mime;
            response.ContentLength64 = length;
            response.Headers["Accept-Ranges"] = "bytes";
            if (rangeHeader is not null)
            {
                response.Headers["Content-Range"] =
                    $"bytes {range.Start.ToString(CultureInfo.InvariantCulture)}-{range.End.ToString(CultureInfo.InvariantCulture)}/{total.ToString(CultureInfo.InvariantCulture)}";
            }

            if (request.HttpMethod == "HEAD")
            {
                return;
            }

            using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Seek(range.Start, SeekOrigin.Begin);
            var buffer = new byte[64 * 1024];
            var remaining = length;
            while (remaining > 0 && response.OutputStream.CanWrite)
            {
                var wanted = (int)Math.Min(buffer.Length, remaining);
                var read = await stream.ReadAsync(buffer.AsMemory(0, wanted)).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await response.OutputStream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                remaining -= read;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 预览请求处理失败：{0}", ex.Message));
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch
            {
                // 客户端可能已断开，或响应已经关闭。
            }
        }
    }

    private static async Task SendErrorAsync(HttpListenerResponse response, int status, string message, bool keepHeaders = false)
    {
        var body = Encoding.UTF8.GetBytes(message);
        response.StatusCode = status;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength64 = body.Length;
        if (!keepHeaders)
        {
            response.Headers["Accept-Ranges"] = "bytes";
        }

        await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
    }

    private static bool IsLoopbackHost(string value)
    {
        var host = HostWithoutPort(value);
        return host is "127.0.0.1" or "localhost" or "::1";
    }

    private static string HostWithoutPort(string value)
    {
        var text = value.Trim().ToLowerInvariant();
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            return close > 0 ? text[1..close] : text;
        }

        var colon = text.LastIndexOf(':');
        return colon > 0 && text.IndexOf(':') == colon ? text[..colon] : text;
    }

    /// <summary>解析单个 bytes= 范围；无 Range 返回整个文件，非法/多段返回 Invalid。</summary>
    public static PreviewByteRange ParseRange(string? raw, long total)
    {
        var value = raw?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return new PreviewByteRange(0, Math.Max(0, total - 1), false);
        }

        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return new PreviewByteRange(0, -1, true);
        }

        var spec = value[6..];
        if (spec.Contains(',') || total <= 0)
        {
            return new PreviewByteRange(0, -1, true);
        }

        var dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return new PreviewByteRange(0, -1, true);
        }

        var left = spec[..dash].Trim();
        var right = spec[(dash + 1)..].Trim();
        if (left.Length == 0)
        {
            if (!long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0)
            {
                return new PreviewByteRange(0, -1, true);
            }

            var start = Math.Max(0, total - suffix);
            return new PreviewByteRange(start, total - 1, false);
        }

        if (!long.TryParse(left, NumberStyles.Integer, CultureInfo.InvariantCulture, out var begin) || begin < 0)
        {
            return new PreviewByteRange(0, -1, true);
        }

        long end;
        if (right.Length == 0)
        {
            end = total - 1;
        }
        else if (long.TryParse(right, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
        {
            end = Math.Min(parsed, total - 1);
        }
        else
        {
            return new PreviewByteRange(0, -1, true);
        }

        return begin >= total || end < begin
            ? new PreviewByteRange(begin, end, true)
            : new PreviewByteRange(begin, end, false);
    }

    public static string InferMime(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".m4v" or ".mov" => "video/mp4",
            ".mkv" => "video/x-matroska",
            ".webm" => "video/webm",
            ".ts" or ".m2ts" => "video/mp2t",
            ".mp3" => "audio/mpeg",
            ".m4a" or ".aac" => "audio/aac",
            ".flac" => "audio/flac",
            ".ogg" or ".oga" => "audio/ogg",
            ".wav" => "audio/wav",
            ".pdf" => "application/pdf",
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".txt" => "text/plain; charset=utf-8",
            ".json" => "application/json",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
    }
}

// MARK: - IFeatureService 服务

public sealed class PreviewStartService : IFeatureService
{
    public string Name => "preview-start";
    public string Description => L10n.T("启动仅暴露单一文件的本机回环预览服务，返回可 Range 访问的 URL");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return FeatureResult.Fail(L10n.T("path 不能为空"));
        }

        try
        {
            var server = await PreviewServer.StartForFileAsync(
                path, FeatureResult.String(args, "mime"), cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["url"] = server.BaseUri;
                node["token"] = server.Token;
                node["mime"] = server.Mime;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class PreviewStopService : IFeatureService
{
    public string Name => "preview-stop";
    public string Description => L10n.T("按 URL 或 token 停止预览服务");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var key = FeatureResult.String(args, "url");
        if (string.IsNullOrWhiteSpace(key))
        {
            key = FeatureResult.String(args, "token");
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            return FeatureResult.Fail(L10n.T("需要 url 或 token 参数"));
        }

        try
        {
            var stopped = await PreviewServer.StopByKeyAsync(key).ConfigureAwait(false);
            return FeatureResult.Ok(node => node["stopped"] = stopped);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
