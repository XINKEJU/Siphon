using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>
/// D12：Click'n'Load 2 接收端（127.0.0.1:9666）。
///
/// 协议：浏览器扩展 POST application/x-www-form-urlencoded，字段 data 为
/// Base64(AES-128-CBC(PKCS7))；密钥为 SHA256(口令) 前 16 字节，IV 与密钥相同。
/// 为兼容旧实现，解密失败时会再用 MD5(口令) 尝试一次。
/// 解密后的明文支持：
///   urls=&lt;URL 编码的换行分隔列表&gt;&amp;comment=...
///   或纯文本（每行一个链接）
///   或 {"urls":[...]} JSON
/// 服务只绑定回环地址并校验 Host，避免被局域网访问。
/// </summary>
public sealed class ClickNLoadServer : IDisposable
{
    public const int DefaultPort = 9666;

    private readonly DownloadManager _manager;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;
    private bool _disposed;

    public ClickNLoadServer(DownloadManager manager, int port = DefaultPort)
    {
        _manager = manager;
        Port = port;
        _listener = new TcpListener(IPAddress.Loopback, port);
        EnsurePassword();
        Current = this;
    }

    /// <summary>供 Options 页启停当前实例；同一进程只允许一个 CNL 接收端。</summary>
    public static ClickNLoadServer? Current { get; private set; }

    public int Port { get; }

    public string Password => _manager.Config.ClickNLoadPassword;

    public bool IsRunning => _acceptTask is { IsCompleted: false };

    /// <summary>首次启动生成随机口令并持久化；用户可在选项页修改。</summary>
    public string EnsurePassword()
    {
        if (string.IsNullOrWhiteSpace(_manager.Config.ClickNLoadPassword))
        {
            _manager.Config.ClickNLoadPassword = Convert.ToHexString(
                RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            _manager.Config.Save();
        }

        return _manager.Config.ClickNLoadPassword;
    }

    public void Start()
    {
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        SiphonLog.Info(L10n.T("Click'n'Load 2 已监听 127.0.0.1:{0}", Port));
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

                var (status, body) = Handle(request);
                await WriteResponseAsync(stream, status, body, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务停止。
            }
            catch (Exception ex)
            {
                SiphonLog.Exception(L10n.T("Click'n'Load 请求失败"), ex);
            }
        }
    }

    private (string Status, string Body) Handle(HttpRequest request)
    {
        if (!IsLocalHost(request.Headers))
        {
            return ("403 Forbidden", Error("invalid_host"));
        }

        if (request.Method == "GET" && request.Path is "/" or "/ping" or "/health")
        {
            return ("200 OK", Json.ToJson(new
            {
                ok = true,
                app = "Siphon Click'n'Load",
                port = Port,
                encryption = "AES-128-CBC / SHA256(password)[0..16] / IV=key"
            }));
        }

        if (request.Method != "POST")
        {
            return ("405 Method Not Allowed", Error("method_not_allowed"));
        }

        var form = ParseForm(request.Body);
        if (!form.TryGetValue("data", out var encrypted) || string.IsNullOrWhiteSpace(encrypted))
        {
            return ("400 Bad Request", Error("missing_data"));
        }

        string plaintext;
        try
        {
            plaintext = Decrypt(encrypted);
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("Click'n'Load 解密失败：{0}", ex.Message));
            return ("400 Bad Request", Error("decrypt_failed"));
        }

        var links = ExtractLinks(plaintext);
        if (links.Count == 0)
        {
            return ("400 Bad Request", Error("no_links"));
        }

        var added = new List<string>();
        var skipped = 0;
        var failed = 0;
        foreach (var link in links)
        {
            try
            {
                var task = _manager.Add(link);
                added.Add(task.Id.ToString());
            }
            catch (NotSupportedException)
            {
                skipped++;
            }
            catch (Exception ex)
            {
                failed++;
                SiphonLog.Warn(L10n.T("Click'n'Load 添加失败（{0}）：{1}", link, ex.Message));
            }
        }

        SiphonLog.Info(L10n.T("Click'n'Load：收到 {0} 个链接，添加 {1}，跳过 {2}，失败 {3}", links.Count, added.Count, skipped, failed));
        return ("200 OK", Json.ToJson(new
        {
            ok = true,
            received = links.Count,
            added = added.Count,
            skipped,
            failed,
            ids = added
        }));
    }

    private string Decrypt(string data)
    {
        var cipher = Convert.FromBase64String(Uri.UnescapeDataString(data.Trim()));
        var password = Password;

        var candidates = new List<byte[]>
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(password)).AsSpan(0, 16).ToArray()
        };

        try
        {
            candidates.Add(MD5.HashData(Encoding.UTF8.GetBytes(password)));
        }
        catch
        {
            // 忽略。
        }

        InvalidDataException? last = null;
        foreach (var key in candidates)
        {
            try
            {
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = key;
                aes.IV = key;
                using var decryptor = aes.CreateDecryptor();
                var plain = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception ex)
            {
                last = new InvalidDataException(L10n.T("口令不匹配或数据损坏"), ex);
            }
        }

        throw last ?? new InvalidDataException(L10n.T("解密失败"));
    }

    private static List<string> ExtractLinks(string plaintext)
    {
        var raw = (plaintext ?? "").Trim();
        var result = new List<string>();

        if (raw.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonObject json)
                {
                    if (json["urls"] is JsonArray array)
                    {
                        foreach (var item in array)
                        {
                            AddLink(result, item?.ToString() ?? "");
                        }
                    }
                    else if (json["url"] is { } single)
                    {
                        AddLink(result, single.ToString());
                    }
                }

                return result;
            }
            catch
            {
                // 退回文本解析。
            }
        }

        var fromQuery = ExtractUrlsParameter(raw);
        var source = fromQuery ?? raw;
        foreach (var line in source.Split('\n'))
        {
            AddLink(result, line);
        }

        return result;
    }

    private static string? ExtractUrlsParameter(string raw)
    {
        if (!raw.Contains("urls=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0 || !pair[..eq].Equals("urls", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }

        return null;
    }

    private static void AddLink(List<string> result, string value)
    {
        var link = (value ?? "").Trim().TrimEnd('\r');
        if (link.Length < 8)
        {
            return;
        }

        if (!link.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !link.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !link.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) &&
            !link.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) &&
            !link.StartsWith("ed2k:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!result.Contains(link, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(link);
        }
    }

    private static Dictionary<string, string> ParseForm(byte[] body)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (body.Length == 0)
        {
            return result;
        }

        var text = Encoding.UTF8.GetString(body);
        foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            try
            {
                var key = Uri.UnescapeDataString(pair[..eq]);
                var value = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                result[key] = value;
            }
            catch
            {
                // 跳过非法转义。
            }
        }

        return result;
    }

    private static bool IsLocalHost(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Host", out var host) || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var name = host.Trim().ToLowerInvariant();
        if (name.StartsWith('['))
        {
            var end = name.IndexOf(']');
            name = end > 0 ? name[..(end + 1)] : name;
        }
        else
        {
            var colon = name.IndexOf(':');
            if (colon >= 0)
            {
                name = name[..colon];
            }
        }

        return name is "127.0.0.1" or "localhost" or "[::1]" or "::1";
    }

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var temp = new byte[4096];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(temp.AsMemory(0, temp.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            buffer.Write(temp, 0, read);
            if (buffer.Length > 2 * 1024 * 1024)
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
        var queryIndex = target.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = target[..queryIndex];
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        var contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var lengthText))
        {
            int.TryParse(lengthText, out contentLength);
        }

        if (contentLength < 0 || contentLength > 1024 * 1024)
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

        return new HttpRequest(method, path, headers, body);
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' &&
                buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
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

    private static string Error(string code) => Json.ToJson(new { ok = false, error = code });

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _cts.Dispose();
        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }
    }

    private sealed record HttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        byte[] Body);
}
