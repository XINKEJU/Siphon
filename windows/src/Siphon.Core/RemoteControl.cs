using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

public sealed record RemoteStatus(bool Running, string Url, bool Paired, string Fingerprint, string PairCode);

/// <summary>G08：已配对设备的公开信息（不含令牌）。</summary>
public sealed record PairedDeviceInfo(string Id, string Name, string PairedAt);

/// <summary>
/// D11：可选 LAN HTTPS 控制台。
///
/// 自签证书（CN=Siphon Remote，RSA 2048 / SHA256）持久化在 SiphonPaths.Root 并收紧 DACL；
/// 8 位数字配对码首次启动打印到控制台并写入 owner-only 文件；配对后签发 token，
/// 除 /api/pair 与首页外全部要求 Bearer token。Web 页面与 API 都在进程内实现，
/// 本地任务操作优先直连 DownloadManager，否则走 127.0.0.1:17801 的本地 API 回环。
/// </summary>
public sealed class RemoteControlServer : IAsyncDisposable
{
    // 17802 已被 MCP Server 占用（McpServer.DefaultPort），两者同端口会争抢监听：
    // 远程控制监听 0.0.0.0、MCP 监听 127.0.0.1，Windows 允许这种「通配 + 具体」共存，
    // 结果是本机访问 17802 可能落到明文 MCP 上，TLS 握手直接失败。默认错开到 17803。
    public const int DefaultPort = 17803;

    private const string CertificateFile = "remote-cert.pfx";
    private const string PairCodeFile = "remote-pair-code";
    private const string PairedDevicesFile = "remote-paired.json";
    private static readonly TimeSpan PairCodeTtl = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly HttpClient _loopbackHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly List<PairedDevice> _devices = new();
    private DownloadManager? _manager;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private X509Certificate2? _certificate;
    private string _fingerprint = "";
    private string _pairCode = "";
    private DateTimeOffset _pairExpires;
    private int _pairFailures;
    private int _port;
    private bool _running;
    private DateTimeOffset _lastHandshakeNote;

    /// <summary>CLI/服务共享的单例；宿主可调用 RegisterManager 注入当前进程的任务管理器。</summary>
    public static RemoteControlServer Shared { get; } = new();

    public RemoteControlServer(DownloadManager? manager = null)
    {
        _manager = manager;
        LoadDevices();
    }

    public void RegisterManager(DownloadManager manager) => _manager = manager;

    public RemoteStatus Status
    {
        get
        {
            lock (_gate)
            {
                return new RemoteStatus(
                    _running,
                    _running ? $"https://{GetLocalAddress()}:{_port}/" : "",
                    _devices.Count > 0,
                    _fingerprint,
                    _pairCode);
            }
        }
    }

    public async Task<RemoteStatus> StartAsync(
        int port = DefaultPort, string? pairCode = null, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), L10n.T("端口必须在 1-65535 之间"));
        }

        await StopAsync().ConfigureAwait(false);

        var certificate = LoadOrCreateCertificate();
        var fingerprint = Fingerprint(certificate);
        var code = BeginPairing(pairCode);
        var cts = new CancellationTokenSource();

        lock (_gate)
        {
            _certificate = certificate;
            _fingerprint = fingerprint;
            _port = port;
            _cts = cts;
        }

        var listener = new TcpListener(IPAddress.Any, port);
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _certificate = null;
                _cts = null;
                _pairCode = "";
            }
            throw new InvalidOperationException(L10n.T("HTTPS 端口 {0} 无法监听：{1}", port, ex.Message));
        }

        lock (_gate)
        {
            _listener = listener;
            _running = true;
        }

        var loop = Task.Run(() => AcceptLoopAsync(listener, certificate, cts.Token), CancellationToken.None);
        lock (_gate)
        {
            _loop = loop;
        }

        Console.WriteLine($"[Siphon Remote] HTTPS: https://{GetLocalAddress()}:{port}/");
        Console.WriteLine(L10n.T("[Siphon Remote] 配对码（{0:0} 分钟有效）: {1}", PairCodeTtl.TotalMinutes, code));
        Console.WriteLine(L10n.T("[Siphon Remote] 证书指纹 SHA-256: {0}", fingerprint));
        try
        {
            // 配对二维码：手机相机扫描后自动打开页面并提交配对码。
            var pairUrl = $"https://{GetLocalAddress()}:{port}/?code={code}";
            Console.WriteLine(QrEncoder.Encode(pairUrl).ToConsoleText());
        }
        catch
        {
            // 二维码渲染失败不影响控制台启动（配对码文本已在上方）。
        }

        SiphonLog.Info(L10n.T("[remote] 已启动 HTTPS 控制台，端口 {0}，配对码 {1}，指纹 {2}", port, code, fingerprint));
        return Status;
    }

    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            listener = _listener;
            cts = _cts;
            loop = _loop;
            _listener = null;
            _cts = null;
            _loop = null;
            _running = false;
            _pairCode = "";
        }

        cts?.Cancel();
        try { listener?.Stop(); } catch { /* 已停止 */ }
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch (Exception ex) { SiphonLog.Warn(L10n.T("[remote] 监听循环结束：{0}", ex.Message)); }
        }

        cts?.Dispose();
    }

    /// <summary>生成（或按参数固定）8 位数字配对码，并写入 owner-only 文件。</summary>
    public string BeginPairing(string? explicitCode = null)
    {
        string code;
        if (!string.IsNullOrWhiteSpace(explicitCode))
        {
            code = explicitCode.Trim();
            if (code.Length != 8 || !code.All(char.IsAsciiDigit))
            {
                throw new ArgumentException(L10n.T("pairCode 必须是 8 位数字"));
            }
        }
        else
        {
            var chars = new char[8];
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(0, 10));
            }
            code = new string(chars);
        }

        lock (_gate)
        {
            _pairCode = code;
            _pairExpires = DateTimeOffset.UtcNow.Add(PairCodeTtl);
            _pairFailures = 0;
        }

        SiphonPaths.EnsureCreated();
        var path = Path.Combine(SiphonPaths.Root, PairCodeFile);
        File.WriteAllText(path, $"{code}\n{_pairExpires:O}\n", new UTF8Encoding(false));
        LocalAuthToken.RestrictToCurrentUser(path);
        return code;
    }

    /// <summary>G11：手机推送配对链接（含 8 位短码），host 为空时用本机局域网地址。</summary>
    public string PairUrl(string? host = null)
    {
        int port;
        string code;
        lock (_gate) { port = _port; code = _pairCode; }
        return $"https://{host ?? GetLocalAddress()}:{(port > 0 ? port : DefaultPort)}/?code={code}";
    }

    /// <summary>G11：配对二维码 SVG（供配对页与设置窗口显示）。</summary>
    public string PairQrSvg(string? host = null) => QrEncoder.Encode(PairUrl(host)).ToSvg(2);

    private static string TryQrSvg(string url)
    {
        try
        {
            return QrEncoder.Encode(url).ToSvg(2);
        }
        catch
        {
            return "";
        }
    }

    // MARK: - certificate

    /// <summary>
    /// 证书加载用的存储标志。
    ///
    /// 实测坑：新建的证书直接用 <c>RSA.Create()</c> 的私钥是「ephemeral key」，
    /// Windows SslStream 会拒绝（日志「Authentication failed because the platform
    /// does not support ephemeral keys」），表现是 HTTPS 端口能监听但握手直接 EOF。
    /// 所以一律带 UserKeySet + PersistKeySet 重新加载（PFX 仍在本地文件，不依赖存储信任）。
    /// </summary>
    private const X509KeyStorageFlags CertificateKeyFlags =
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable;

    /// <summary>加载或创建自签证书；任何 PFX 损坏都明确报错，不静默重建覆盖。</summary>
    public static X509Certificate2 LoadOrCreateCertificate()
    {
        SiphonPaths.EnsureCreated();
        var path = Path.Combine(SiphonPaths.Root, CertificateFile);
        if (File.Exists(path))
        {
            try
            {
                return new X509Certificate2(path, (string?)null, CertificateKeyFlags);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(L10n.T("远端控制证书无法加载（{0}）：{1}", path, ex.Message));
            }
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Siphon Remote",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        using var generated = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        var bytes = generated.Export(X509ContentType.Pfx);
        File.WriteAllBytes(path, bytes);
        LocalAuthToken.RestrictToCurrentUser(path);

        // 关键：不要返回 generated —— 它的私钥是 ephemeral 的，SslStream 用不了。
        var certificate = new X509Certificate2(bytes, (string?)null, CertificateKeyFlags);
        SiphonLog.Info(L10n.T("[remote] 已创建自签证书，指纹 {0}", Fingerprint(certificate)));
        return certificate;
    }

    public static string Fingerprint(X509Certificate2 certificate)
    {
        var hash = SHA256.HashData(certificate.RawData);
        return string.Join(":", hash.Select(b => b.ToString("X2")));
    }

    // MARK: - HTTPS listener

    private async Task AcceptLoopAsync(
        TcpListener listener, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                SiphonLog.Warn(L10n.T("[remote] 接受连接失败：{0}", ex.Message));
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, certificate, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(
        TcpClient client, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            {
                using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(
                    certificate, clientCertificateRequired: false,
                    SslProtocols.Tls12 | SslProtocols.Tls13, checkCertificateRevocation: false)
                    .ConfigureAwait(false);

                var requestBytes = await ReadRequestAsync(ssl, cancellationToken).ConfigureAwait(false);
                var raw = Encoding.UTF8.GetString(requestBytes);
                var (response, _) = await DispatchAsync(raw, cancellationToken).ConfigureAwait(false);
                var payload = Encoding.UTF8.GetBytes(response);
                await ssl.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await ssl.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (AuthenticationException ex)
        {
            // 浏览器/端口扫描器直接用 http 连 https 端口、或客户端不信任自签证书而主动断开，
            // 都会走到这里。这是正常现象，不该每来一次就写一条 WARN（日志会被刷满）；
            // 但完全静默又会让「真配不上对」无从排查，所以限流成最多 10 分钟一条 INFO。
            NoteHandshakeAbort(ex.Message);
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("[remote] 处理连接失败：{0}", ex.Message));
        }
    }

    private void NoteHandshakeAbort(string message)
    {
        lock (_gate)
        {
            if (DateTimeOffset.UtcNow - _lastHandshakeNote < TimeSpan.FromMinutes(10))
            {
                return;
            }

            _lastHandshakeNote = DateTimeOffset.UtcNow;
        }

        SiphonLog.Info(L10n.T("[remote] 客户端未完成 TLS 握手（多为 HTTP 直连或证书未受信）：{0}", message));
    }

    private async Task<(string Response, string RequestPath)> DispatchAsync(
        string raw, CancellationToken cancellationToken)
    {
        var separator = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (separator < 0)
        {
            return (Http("400 Bad Request", "Bad request"), "");
        }

        var headerText = raw[..separator];
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var parts = lines.Length > 0 ? lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
        if (parts.Length < 2)
        {
            return (Http("400 Bad Request", "Bad request"), "");
        }

        var method = parts[0].ToUpperInvariant();
        var path = parts[1];
        var queryIndex = path.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = path[..queryIndex];
        }

        var headers = ParseHeaders(lines);
        if (!headers.TryGetValue("host", out var host) || string.IsNullOrWhiteSpace(host))
        {
            return (Http("403 Forbidden", "Missing Host"), path);
        }

        var body = raw[(separator + 4)..];

        if (path == "/api/pair" && method == "POST")
        {
            return (await HandlePairAsync(body, cancellationToken).ConfigureAwait(false), path);
        }

        if (path == "/" && method == "GET")
        {
            string fingerprint, code;
            int port;
            lock (_gate) { fingerprint = _fingerprint; code = _pairCode; port = _port; }
            // 用客户端实际访问的 Host 生成二维码/配对链接，手机扫本机局域网 IP 才不会指错地址。
            var pairUrl = $"https://{host}/?code={code}";
            var page = WebPage
                .Replace("__FINGERPRINT__", fingerprint)
                .Replace("__PAIR_CODE__", code)
                .Replace("__PAIR_URL__", pairUrl)
                .Replace("__QR__", TryQrSvg(pairUrl));
            return (Http("200 OK", page, "text/html; charset=utf-8"), path);
        }

        if (path.StartsWith("/api/", StringComparison.Ordinal))
        {
            var authorization = headers.TryGetValue("authorization", out var value) ? value : null;
            if (!VerifyToken(authorization))
            {
                return (Http("401 Unauthorized", "Unauthorized"), path);
            }
        }

        try
        {
            if (path == "/api/status" && method == "GET")
            {
                var status = Status;
                return (Json(new JsonObject
                {
                    ["ok"] = true,
                    ["name"] = "Siphon",
                    ["version"] = UpdateChecker.CurrentVersion,
                    ["running"] = status.Running,
                    ["paired"] = status.Paired,
                    ["fingerprint"] = status.Fingerprint
                }), path);
            }

            if (path == "/api/tasks" && method == "GET")
            {
                var tasks = await RemoteTasksAsync(cancellationToken).ConfigureAwait(false);
                return (Json(new JsonObject { ["ok"] = true, ["tasks"] = tasks }), path);
            }

            if (path == "/api/add" && method == "POST")
            {
                var url = Field(ParseObject(body), "url");
                if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
                {
                    return (Json(new JsonObject { ["ok"] = false, ["error"] = "missing or invalid url" }, 400), path);
                }

                var id = await RemoteAddAsync(url, cancellationToken).ConfigureAwait(false);
                return (Json(new JsonObject { ["ok"] = true, ["id"] = id }), path);
            }

            if (method == "POST" &&
                path is "/api/pause" or "/api/resume" or "/api/remove")
            {
                var id = Field(ParseObject(body), "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    return (Json(new JsonObject { ["ok"] = false, ["error"] = "missing id" }, 400), path);
                }

                var action = path["/api/".Length..];
                var ok = await RemoteTaskActionAsync(id, action, cancellationToken).ConfigureAwait(false);
                return (Json(new JsonObject { ["ok"] = ok }), path);
            }

            return (Http("404 Not Found", "Not found"), path);
        }
        catch (Exception ex)
        {
            SiphonLog.Exception(L10n.T("[remote] API 调用失败"), ex);
            return (Json(new JsonObject { ["ok"] = false, ["error"] = ex.Message }, 500), path);
        }
    }

    private async Task<string> HandlePairAsync(string body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonObject json;
        try
        {
            json = ParseObject(body);
        }
        catch (Exception ex)
        {
            return Json(new JsonObject { ["ok"] = false, ["error"] = ex.Message }, 400);
        }

        var code = Field(json, "code");
        string expected;
        DateTimeOffset expires;
        bool tooManyAttempts;
        lock (_gate)
        {
            expected = _pairCode;
            expires = _pairExpires;
            tooManyAttempts = _pairFailures >= 5;
            if (!tooManyAttempts &&
                (string.IsNullOrWhiteSpace(expected) || DateTimeOffset.UtcNow > expires ||
                 !LocalAuthToken.ConstantTimeEquals(code, expected)))
            {
                _pairFailures++;
                tooManyAttempts = _pairFailures >= 5;
            }
        }

        if (tooManyAttempts || string.IsNullOrWhiteSpace(expected) || DateTimeOffset.UtcNow > expires ||
            !LocalAuthToken.ConstantTimeEquals(code, expected))
        {
            return Json(new JsonObject { ["ok"] = false, ["error"] = L10n.T("配对码无效、已过期或尝试次数过多") }, 403);
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var device = new PairedDevice(
            Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(Field(json, "name")) ? "Remote device" : Field(json, "name"),
            token,
            DateTimeOffset.UtcNow.ToString("O"));

        lock (_gate)
        {
            _devices.Add(device);
            _pairCode = "";
            PersistDevices();
        }

        SiphonLog.Info(L10n.T("[remote] 设备已配对：{0}（{1}）", device.Name, device.Id));
        return Json(new JsonObject
        {
            ["ok"] = true,
            ["token"] = token,
            ["id"] = device.Id
        });
    }

    private bool VerifyToken(string? presented)
    {
        if (string.IsNullOrWhiteSpace(presented))
        {
            return false;
        }

        var token = presented.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? presented[7..].Trim()
            : presented.Trim();
        if (token.Length == 0)
        {
            return false;
        }

        lock (_gate)
        {
            foreach (var device in _devices)
            {
                if (LocalAuthToken.ConstantTimeEquals(token, device.Token))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // MARK: - task bridge

    private async Task<JsonArray> RemoteTasksAsync(CancellationToken cancellationToken)
    {
        var manager = _manager;
        if (manager is not null)
        {
            var array = new JsonArray();
            foreach (var task in manager.GetSnapshot())
            {
                array.Add(new JsonObject
                {
                    ["id"] = task.Id.ToString(),
                    ["name"] = task.Name,
                    ["url"] = task.Source,
                    ["state"] = task.State.ToString().ToLowerInvariant(),
                    ["downloaded"] = task.Downloaded,
                    ["total"] = task.Total
                });
            }

            return array;
        }

        var response = await LocalAsync(HttpMethod.Get, "/tasks", null, cancellationToken).ConfigureAwait(false);
        return response["tasks"] as JsonArray is { } remote
            ? (JsonArray)remote.DeepClone()
            : new JsonArray();
    }

    private async Task<string> RemoteAddAsync(string url, CancellationToken cancellationToken)
    {
        var manager = _manager;
        if (manager is not null)
        {
            return manager.Add(url).Id.ToString();
        }

        var response = await LocalAsync(HttpMethod.Post, "/add",
            new JsonObject { ["url"] = url }, cancellationToken).ConfigureAwait(false);
        return response["id"]?.ToString() ?? "";
    }

    private async Task<bool> RemoteTaskActionAsync(
        string id, string action, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return false;
        }

        var manager = _manager;
        if (manager is not null)
        {
            if (manager.Find(guid) is null)
            {
                return false;
            }

            switch (action)
            {
                case "pause": manager.Pause(guid); break;
                case "resume": manager.Resume(guid); break;
                case "remove": manager.Remove(guid); break;
                default: return false;
            }

            return true;
        }

        var response = await LocalAsync(HttpMethod.Post, "/act", new JsonObject
        {
            ["act"] = action,
            ["ids"] = new JsonArray(id)
        }, cancellationToken).ConfigureAwait(false);
        return response["ok"] is JsonValue value && value.TryGetValue<bool>(out var ok) && ok;
    }

    private async Task<JsonObject> LocalAsync(
        HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        var token = LocalAuthToken.ReadExisting()
            ?? throw new InvalidOperationException(L10n.T("本地 API 令牌不存在：请先启动 Siphon 主程序"));
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{LoopbackApiServer.DefaultPort}{path}");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _loopbackHttp.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(L10n.T("本地 API HTTP {0}：{1}", (int)response.StatusCode, text));
        }

        return JsonNode.Parse(text) as JsonObject
            ?? throw new InvalidOperationException(L10n.T("本地 API 返回不是 JSON 对象"));
    }

    // MARK: - persistence

    private sealed record PairedDevice(string Id, string Name, string Token, string PairedAt);

    /// <summary>G08：已配对设备的公开视图（不含 token，避免把凭据泄露到界面/日志）。</summary>
    public IReadOnlyList<PairedDeviceInfo> Devices
    {
        get
        {
            lock (_gate)
            {
                LoadDevices();
                return _devices
                    .Select(d => new PairedDeviceInfo(d.Id, d.Name, d.PairedAt))
                    .OrderByDescending(d => d.PairedAt, StringComparer.Ordinal)
                    .ToArray();
            }
        }
    }

    /// <summary>G08：吊销一台设备（或全部，id 为空）。返回移除数量。</summary>
    public int RevokeDevices(string? id = null)
    {
        lock (_gate)
        {
            LoadDevices();
            var removed = string.IsNullOrWhiteSpace(id)
                ? _devices.Count
                : _devices.RemoveAll(d => string.Equals(d.Id, id.Trim(), StringComparison.Ordinal));
            if (removed > 0)
            {
                PersistDevices();
                SiphonLog.Info(L10n.T("[remote] 已吊销 {0} 台配对设备", removed));
            }

            return removed;
        }
    }

    private void LoadDevices()
    {
        if (_devices.Count > 0 || !File.Exists(PairedPath))
        {
            return;
        }

        LocalAuthToken.RestrictToCurrentUser(PairedPath);
        try
        {
            if (JsonNode.Parse(File.ReadAllText(PairedPath)) is JsonArray array)
            {
                foreach (var element in array.OfType<JsonObject>())
                {
                    var token = Field(element, "token");
                    if (string.IsNullOrWhiteSpace(token))
                    {
                        continue;
                    }

                    _devices.Add(new PairedDevice(
                        Field(element, "id"), Field(element, "name"), token, Field(element, "pairedAt")));
                }
            }
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("[remote] 读取已配对设备失败：{0}", ex.Message));
        }
    }

    private string PairedPath => Path.Combine(SiphonPaths.Root, PairedDevicesFile);

    private void PersistDevices()
    {
        SiphonPaths.EnsureCreated();
        var array = new JsonArray();
        foreach (var device in _devices)
        {
            array.Add(new JsonObject
            {
                ["id"] = device.Id,
                ["name"] = device.Name,
                ["token"] = device.Token,
                ["pairedAt"] = device.PairedAt
            });
        }

        var temp = PairedPath + ".tmp";
        File.WriteAllText(temp, array.ToJsonString(), new UTF8Encoding(false));
        File.Move(temp, PairedPath, overwrite: true);
        LocalAuthToken.RestrictToCurrentUser(PairedPath);
    }

    // MARK: - HTTP helpers

    private static async Task<byte[]> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var temp = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(temp, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            buffer.Write(temp, 0, read);
            var length = (int)buffer.Length;
            var headerEnd = FindHeaderEnd(buffer.GetBuffer(), length);
            if (headerEnd >= 0)
            {
                var contentLength = 0;
                var header = Encoding.ASCII.GetString(buffer.GetBuffer(), 0, headerEnd);
                foreach (var line in header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    if (line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line[(colon + 1)..].Trim(), out var declared))
                    {
                        contentLength = declared;
                    }
                }

                if (contentLength is < 0 or > 1_000_000)
                {
                    throw new InvalidOperationException(L10n.T("HTTP 请求体过大或被拒绝"));
                }

                if (length - (headerEnd + 4) >= contentLength)
                {
                    return buffer.ToArray();
                }
            }

            if (buffer.Length > 1_100_000)
            {
                throw new InvalidOperationException(L10n.T("HTTP 请求过大"));
            }
        }
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static Dictionary<string, string> ParseHeaders(IReadOnlyList<string> lines)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                result[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        return result;
    }

    private static JsonObject ParseObject(string body)
        => JsonNode.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body) as JsonObject
           ?? throw new InvalidOperationException(L10n.T("请求体必须是 JSON 对象"));

    private static string Field(JsonObject node, string key)
        => node.TryGetPropertyValue(key, out var value) && value is not null ? value.ToString() : "";

    private static string Json(JsonObject payload, int status = 200)
        => Http($"{status} {(status == 200 ? "OK" : "Error")}", payload.ToJsonString());

    private static string Http(string status, string body, string contentType = "application/json")
    {
        var bytes = Encoding.UTF8.GetByteCount(body);
        return $"HTTP/1.1 {status}\r\n" +
               $"Content-Type: {contentType}\r\n" +
               $"Content-Length: {bytes}\r\n" +
               "Connection: close\r\n" +
               "Cache-Control: no-store\r\n" +
               "Strict-Transport-Security: max-age=31536000\r\n" +
               "X-Content-Type-Options: nosniff\r\n" +
               "X-Frame-Options: DENY\r\n" +
               "\r\n" + body;
    }

    private static string GetLocalAddress()
    {
        // 以前取 Dns.GetHostAddresses 的第一个 IPv4，结果常常是 VMware/Hyper-V 的
        // 仅主机网卡（192.168.x.1 之类）——那个地址手机/平板根本连不上。
        // 这里改成：优先挑「有默认网关」的网卡地址，虚拟网卡通常没有网关，自然排在后面。
        try
        {
            var candidates = new List<(int Rank, string Address)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var properties = nic.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !g.Address.Equals(IPAddress.Any));

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var text = unicast.Address.ToString();
                    if (text.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        continue; // 自动专用地址，连不上也没有意义。
                    }

                    candidates.Add((hasGateway ? 0 : 1, text));
                }
            }

            var best = candidates.OrderBy(c => c.Rank).Select(c => c.Address).FirstOrDefault();
            if (best is not null)
            {
                return best;
            }
        }
        catch
        {
            // 枚举网卡失败时退回下面的 DNS 方案。
        }

        try
        {
            foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    return address.ToString();
                }
            }
        }
        catch
        {
            // DNS 不可用时退回回环地址。
        }

        return "127.0.0.1";
    }

    private static string WebPage => """
        <!DOCTYPE html>
        <html lang="zh-CN">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>Siphon 手机推送</title>
          <style>
            :root{color-scheme:light dark}
            body{font-family:system-ui,-apple-system,sans-serif;margin:0;padding:16px;background:#f5f5f7;color:#1d1d1f;line-height:1.5}
            h1{font-size:20px;margin:0 0 4px}
            button{background:#0a84ff;color:#fff;border:0;border-radius:8px;padding:10px 16px;font-size:14px;cursor:pointer}
            button.sec{background:#e5e5ea;color:#1d1d1f}
            button:disabled{opacity:.5}
            input,textarea{width:100%;box-sizing:border-box;padding:10px;border:1px solid #d2d2d7;border-radius:8px;font-size:15px;font-family:inherit}
            textarea{min-height:110px;resize:vertical}
            .card{background:#fff;border-radius:12px;padding:14px;margin-bottom:12px;box-shadow:0 1px 3px rgba(0,0,0,.08)}
            .muted{color:#6e6e73;font-size:12px;overflow-wrap:anywhere}
            .row{display:flex;gap:8px;margin-top:10px;flex-wrap:wrap}
            .qr{width:160px;height:160px;flex:none}
            .qr svg{width:100%;height:100%;display:block;background:#fff;border:1px solid #e5e5ea;border-radius:8px}
            .pair{display:flex;gap:14px;align-items:flex-start;flex-wrap:wrap}
            .pair .fields{flex:1;min-width:180px}
            code{font-size:12px;overflow-wrap:anywhere}
            .ok{color:#248a3d;font-weight:600}
            .err{color:#c0342b}
            @media (prefers-color-scheme:dark){
              body{background:#1c1c1e;color:#f2f2f7}
              .card{background:#2c2c2e;box-shadow:none}
              button.sec{background:#3a3a3c;color:#f2f2f7}
              input,textarea{border-color:#3a3a3c;background:#1c1c1e;color:#f2f2f7}
            }
          </style>
        </head>
        <body>
          <h1>Siphon 手机推送</h1>
          <p class="muted">__LBL_INTRO__<code id="fp">__FINGERPRINT__</code></p>
          <div class="card" id="pairCard">
            <div class="pair">
              <div class="qr" id="qr">__QR__</div>
              <div class="fields">
                <p class="muted">扫码打开本页，或输入电脑屏幕上的 8 位配对码：</p>
                <input id="code" maxlength="8" inputmode="numeric" placeholder="__LBL_CODE__" value="__PAIR_CODE__">
                <div class="row">
                  <button id="pairBtn">配对并连接</button>
                  <button class="sec" id="copyBtn">复制配对链接</button>
                </div>
                <p class="muted" id="pairMsg">__PAIR_URL__</p>
              </div>
            </div>
            <p class="muted" style="margin-top:10px">首次访问自签 HTTPS 会提示证书不受信任，核对上方指纹后点「继续前往」即可。</p>
          </div>
          <div class="card">
            <p class="muted" id="conn">未连接</p>
            <textarea id="urls" placeholder="__LBL_URLS__"></textarea>
            <div class="row">
              <button id="pushBtn">推送到电脑</button>
              <button class="sec" id="clearBtn">清空</button>
            </div>
            <p class="muted" id="pushMsg"></p>
          </div>
          <div id="tasks"></div>
          <script>
            const FP = '__FINGERPRINT__';
            const PAIR_URL = '__PAIR_URL__';
            let token = localStorage.getItem('siphon-remote-token') || '';
            const pairCode = new URLSearchParams(location.search).get('code') || '__PAIR_CODE__';
            document.getElementById('code').value = pairCode;
            function esc(s){return String(s).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]))}
            function fmt(n){if(!n)return'0 B';const u=['B','KB','MB','GB'];let i=0;while(n>=1024&&i<u.length-1){n/=1024;i++}return n.toFixed(1)+' '+u[i]}
            async function pair(){
              const code = document.getElementById('code').value.trim();
              if(code.length !== 8){ document.getElementById('pairMsg').textContent='请输入 8 位配对码'; return; }
              try{
                const r=await fetch('/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},
                  body:JSON.stringify({code,name:navigator.userAgent.slice(0,40) || 'Mobile'})});
                const d=await r.json();
                if(d.ok && d.token){ token=d.token; localStorage.setItem('siphon-remote-token',token);
                  document.getElementById('pairCard').style.display='none';
                  document.getElementById('pairMsg').textContent='配对成功';
                }else{ document.getElementById('pairMsg').textContent='配对失败：'+(d.error || '配对码错误或已过期'); }
              }catch(e){ document.getElementById('pairMsg').textContent='配对失败：'+e.message }
              refresh();
            }
            document.getElementById('pairBtn').addEventListener('click',pair);
            document.getElementById('copyBtn').addEventListener('click',async()=>{
              try{ await navigator.clipboard.writeText(PAIR_URL); document.getElementById('pairMsg').textContent='配对链接已复制'; }
              catch(e){ document.getElementById('pairMsg').textContent='请手动复制：'+PAIR_URL }
            });
            function headers(){return {'Authorization':'Bearer '+token,'Content-Type':'application/json'}}
            async function push(){
              const raw=document.getElementById('urls').value;
              const urls=raw.split(/[\r\n\s]+/).map(s=>s.trim()).filter(s=>/^https?:\/\//i.test(s));
              if(!urls.length){ document.getElementById('pushMsg').textContent='没有找到 http(s) 链接'; return; }
              document.getElementById('pushBtn').disabled=true;
              let ok=0,fail=0;
              for(const url of urls){
                try{
                  const r=await fetch('/api/add',{method:'POST',headers:headers(),body:JSON.stringify({url})});
                  const d=await r.json();
                  if(d.ok)ok++; else fail++;
                }catch(e){fail++}
              }
              document.getElementById('pushMsg').textContent='已推送 '+ok+' 条'+(fail?'，失败 '+fail+' 条':'');
              if(ok)document.getElementById('urls').value='';
              document.getElementById('pushBtn').disabled=false;
              refresh();
            }
            document.getElementById('pushBtn').addEventListener('click',push);
            document.getElementById('clearBtn').addEventListener('click',()=>{document.getElementById('urls').value='';document.getElementById('pushMsg').textContent=''});
            async function act(a,id){await fetch('/api/'+a,{method:'POST',headers:headers(),body:JSON.stringify({id:id})});refresh()}
            async function refresh(){
              if(!token){ document.getElementById('conn').textContent='未连接（请先配对）'; return; }
              try{
                const r=await fetch('/api/tasks',{headers:headers()});
                if(!r.ok)throw new Error('配对已失效，请重新输入配对码');
                const d=await r.json();
                document.getElementById('conn').textContent='已连接 · 指纹 '+FP;
                const list=(d.tasks||[]).map(t=>'<div class="card"><strong>'+esc(t.name)+'</strong>'+
                  '<div class="muted">'+esc(t.state)+' · '+fmt(t.downloaded)+' / '+fmt(t.total)+'</div>'+
                  '<div class="row"><button class="sec" onclick="act(\'pause\',\''+esc(t.id)+'\')">暂停</button>'+
                  '<button class="sec" onclick="act(\'resume\',\''+esc(t.id)+'\')">继续</button>'+
                  '<button class="sec" onclick="act(\'remove\',\''+esc(t.id)+'\')">移除</button></div></div>').join('');
                document.getElementById('tasks').innerHTML=list;
              }catch(e){document.getElementById('conn').textContent='未连接：'+e.message}
            }
            if(token){ document.getElementById('pairCard').style.display='none'; }
            else if(new URLSearchParams(location.search).get('code')){ pair(); }
            setInterval(refresh,4000);refresh();
          </script>
        </body>
        </html>
        """.Replace("__LBL_INTRO__", L10n.T("在同一 Wi-Fi 下用手机扫码配对，即可把链接直接推到电脑下载。证书指纹 SHA-256："))
           .Replace("__LBL_CODE__", L10n.T("8 位配对码"))
           .Replace("__LBL_URLS__", L10n.T("粘贴一个或多个下载地址，每行一个（也支持分享文本里的链接）"));

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

// MARK: - IFeatureService 服务

public sealed class RemoteStartService : IFeatureService
{
    public string Name => "remote-start";
    public string Description => L10n.T("启动 HTTPS 远程控制服务（自签证书 + 8 位配对码）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var port = FeatureResult.Int(args, "port", RemoteControlServer.DefaultPort);
            var code = FeatureResult.String(args, "pairCode");
            var status = await RemoteControlServer.Shared.StartAsync(
                port, string.IsNullOrWhiteSpace(code) ? null : code, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["url"] = status.Url;
                node["fingerprint"] = status.Fingerprint;
                node["pairCode"] = status.PairCode;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class RemoteStopService : IFeatureService
{
    public string Name => "remote-stop";
    public string Description => L10n.T("停止 HTTPS 远程控制服务");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            await RemoteControlServer.Shared.StopAsync().ConfigureAwait(false);
            return FeatureResult.Ok(node => node["stopped"] = true);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class RemoteStatusService : IFeatureService
{
    public string Name => "remote-status";
    public string Description => L10n.T("查询 HTTPS 远程控制服务运行状态");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var status = RemoteControlServer.Shared.Status;
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["running"] = status.Running;
                node["url"] = status.Url;
                node["paired"] = status.Paired;
                node["fingerprint"] = status.Fingerprint;
                node["pairCode"] = status.PairCode;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

/// <summary>G11：手机推送链接到 PC 的配对信息（短码、二维码 SVG、配对链接）。</summary>
public sealed class RemoteQrService : IFeatureService
{
    public string Name => "remote-qr";
    public string Description => L10n.T("G11：获取手机推送配对页的短码、链接与二维码 SVG");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var server = RemoteControlServer.Shared;
            var status = server.Status;
            if (!status.Running)
            {
                var port = FeatureResult.Int(args, "port", RemoteControlServer.DefaultPort);
                status = await server.StartAsync(port, null, cancellationToken).ConfigureAwait(false);
            }

            var host = FeatureResult.String(args, "host");
            var pairUrl = server.PairUrl(host);
            return FeatureResult.Ok(node =>
            {
                node["url"] = status.Url;
                node["pairUrl"] = pairUrl;
                node["pairCode"] = status.PairCode;
                node["fingerprint"] = status.Fingerprint;
                node["qrSvg"] = server.PairQrSvg(host);
                node["qrText"] = QrEncoder.Encode(pairUrl).ToConsoleText();
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
