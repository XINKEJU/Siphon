using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
namespace Siphon.Core;
public sealed partial class LoopbackApiServer : IDisposable{
    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var temp = new byte[8192];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(temp.AsMemory(0, temp.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            buffer.Write(temp, 0, read);
            if (buffer.Length > 8 * 1024 * 1024)
            {
                return null;
            }

            headerEnd = FindHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
        }

        var raw = buffer.GetBuffer();
        var headerText = Encoding.UTF8.GetString(raw, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            return null;
        }

        var method = requestLine[0];
        var target = requestLine[1];
        var path = target;
        var query = "";
        var queryIndex = target.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = target[..queryIndex];
            query = target[(queryIndex + 1)..];
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var lengthText))
        {
            int.TryParse(lengthText, out contentLength);
        }

        if (contentLength < 0 || contentLength > 16 * 1024 * 1024)
        {
            return null;
        }

        var bodyStart = headerEnd + 4;
        var body = new byte[contentLength];
        var available = (int)buffer.Length - bodyStart;
        var copied = Math.Min(available, contentLength);
        if (copied > 0)
        {
            Array.Copy(raw, bodyStart, body, 0, copied);
        }

        while (copied < contentLength)
        {
            var read = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), cancellationToken)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            copied += read;
        }

        return new HttpRequest(method, path, query, headers, body);
    }
    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }
    private static string? GetIdempotencyKey(HttpRequest request)
    {
        if (request.Method != "POST" || request.Path is not ("/add" or "/browser/add"))
        {
            return null;
        }

        return request.Headers.TryGetValue("Idempotency-Key", out var key) &&
               !string.IsNullOrWhiteSpace(key)
            ? key.Trim()
            : null;
    }
    private static string Fingerprint(HttpRequest request)
        => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(request.Path + "\n" + Convert.ToBase64String(request.Body))));
    private void StoreIdempotency(string key, string fingerprint, (string Status, string Body) result)
    {
        _idempotency[key] = new IdempotencyEntry(
            fingerprint, result.Status, result.Body,
            DateTimeOffset.UtcNow.AddMinutes(IdempotencyTtlMinutes));

        if (_idempotency.Count <= IdempotencyMaxEntries)
        {
            return;
        }

        foreach (var old in _idempotency
                     .OrderBy(pair => pair.Value.Expires)
                     .Take(_idempotency.Count - IdempotencyMaxEntries))
        {
            _idempotency.TryRemove(old.Key, out _);
        }
    }
    private async Task HandleEventsAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = "HTTP/1.1 200 OK\r\n"
                     + "Content-Type: text/event-stream; charset=utf-8\r\n"
                     + "Cache-Control: no-cache\r\n"
                     + "Connection: keep-alive\r\n"
                     + "X-Accel-Buffering: no\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        EventHandler onChange = (_, _) =>
        {
            var payload = Json.ToJson(new
            {
                ok = true,
                tasks = _manager.GetSnapshot().Select(TaskSummary).ToList()
            });
            channel.Writer.TryWrite($"event: tasks\r\ndata: {payload}\r\n\r\n");
        };
        _manager.Changed += onChange;

        try
        {
            await WriteSseFrameAsync(stream, "event: ready\r\ndata: {\"ok\":true}\r\n\r\n", cancellationToken)
                .ConfigureAwait(false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            while (!linked.IsCancellationRequested)
            {
                var read = channel.Reader.WaitToReadAsync(linked.Token).AsTask();
                var heartbeat = Task.Delay(TimeSpan.FromSeconds(15), linked.Token);
                var winner = await Task.WhenAny(read, heartbeat).ConfigureAwait(false);
                if (winner == heartbeat)
                {
                    await WriteSseFrameAsync(stream, ": ping\r\n\r\n", linked.Token).ConfigureAwait(false);
                    continue;
                }

                if (!await read.ConfigureAwait(false))
                {
                    break;
                }

                while (channel.Reader.TryRead(out var frame))
                {
                    await WriteSseFrameAsync(stream, frame, linked.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开或服务停止。
        }
        catch (IOException)
        {
            // 客户端断开。
        }
        finally
        {
            _manager.Changed -= onChange;
            channel.Writer.TryComplete();
        }
    }
    private static async Task WriteSseFrameAsync(NetworkStream stream, string frame,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
    private static async Task WriteResponseAsync(NetworkStream stream, string status, string body,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var header = $"HTTP/1.1 {status}\r\n"
                     + "Content-Type: application/json; charset=utf-8\r\n"
                     + $"Content-Length: {payload.Length}\r\n"
                     + "Cache-Control: no-store\r\n"
                     + "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
