using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

public sealed class Aria2Exception : Exception
{
    public Aria2Exception(string message) : base(message)
    {
    }
}

/// <summary>
/// aria2c 子进程引导：动态回环端口 + 随机 RPC secret + 优雅关闭。
/// 以独立进程运行（不链接 libaria2）既避开 GPL 传染，也让 aria2 自己负责协议成熟度。
/// </summary>
public sealed class Aria2Bootstrap : IAsyncDisposable
{
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private Process? _process;
    private string? _secret;
    private int _port;

    public bool IsRunning => _process is { HasExited: false };

    public Aria2RpcClient? Client { get; private set; }

    public string? BinaryPath { get; private set; }

    /// <summary>全局下载限速（字节/秒，0 表示不限速）；由 DownloadManager 在配置变化时更新。</summary>
    public long MaxOverallDownloadLimitBytes { get; set; }

    /// <summary>H6：全局上传限速（字节/秒，0 表示不限速）；运行时通过 changeGlobalOption 热改。</summary>
    public long MaxOverallUploadLimitBytes { get; set; }

    /// <summary>H10：新种子任务默认顺序下载（stream-piece-selector=inorder）。</summary>
    public bool SequentialDownload { get; set; }

    /// <summary>H13：BT 安全开关（DHT / LSD / PEX）；启动参数生效，改动后下次启动 aria2 生效。</summary>
    public bool EnableDht { get; set; } = true;
    public bool EnableLsd { get; set; } = true;
    public bool EnablePex { get; set; } = true;

    /// <summary>aria2 --max-tries，由 0.6.0 的可配置重试策略注入。</summary>
    public int MaxTries { get; set; } = 5;

    /// <summary>aria2 --retry-wait，由 0.6.0 的可配置重试策略注入。</summary>
    public int RetryWaitSeconds { get; set; } = 5;

    public async Task<Aria2RpcClient> EnsureStartedAsync(CancellationToken cancellationToken = default)
    {
        if (Client is not null && IsRunning)
        {
            return Client;
        }

        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Client is not null && IsRunning)
            {
                return Client;
            }

            StopInternal();

            BinaryPath = SiphonPaths.FindAria2();
            if (BinaryPath is null)
            {
                throw new Aria2Exception(
                    L10n.T("未找到 aria2c.exe。请把 aria2 放入 windows/tools/aria2/ 或安装到 PATH 后重试。"));
            }

            _secret = ReadOrCreateSecret();
            _port = GetFreeLoopbackPort();

            SiphonPaths.EnsureCreated();
            var args = BuildArguments(_port, _secret);

            var startInfo = new ProcessStartInfo
            {
                FileName = BinaryPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(BinaryPath) ?? SiphonPaths.Root
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            if (!process.Start())
            {
                throw new Aria2Exception(L10n.T("aria2c 启动失败"));
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;

            var deadline = DateTime.UtcNow.AddSeconds(8);
            Aria2RpcClient? client = null;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (process.HasExited)
                {
                    throw new Aria2Exception(L10n.T("aria2c 启动后立即退出（退出码 {0}）", process.ExitCode));
                }

                try
                {
                    var candidate = new Aria2RpcClient(_port, _secret);
                    await candidate.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                    client = candidate;
                    break;
                }
                catch (Exception)
                {
                    await Task.Delay(120, cancellationToken).ConfigureAwait(false);
                }
            }

            if (client is null)
            {
                StopInternal();
                throw new Aria2Exception(L10n.T("aria2c 未能在 8 秒内绑定 RPC 端口"));
            }

            Client = client;

            // 恢复上次会话中的下载后立即全部暂停，等 Siphon 逐个认领 GID 再开始。
            try
            {
                await client.ForcePauseAllAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 没有可恢复的会话时会话为空，这里失败不影响新任务。
            }

            return client;
        }
        finally
        {
            _startGate.Release();
        }
    }

    private static string LowerBool(bool value) => value ? "true" : "false";

    private List<string> BuildArguments(int port, string secret)
    {
        var args = new List<string>
        {
            "--enable-rpc",
            "--rpc-listen-all=false",
            $"--rpc-listen-port={port}",
            $"--rpc-secret={secret}",
            "--rpc-max-request-size=50M",
            "--no-conf=true",
            "--continue=true",
            "--max-concurrent-downloads=8",
            "--max-connection-per-server=8",
            "--split=8",
            "--min-split-size=1M",
            $"--max-tries={Math.Clamp(MaxTries, 1, 100)}",
            $"--retry-wait={Math.Clamp(RetryWaitSeconds, 0, 600)}",
            "--async-dns=true",
            "--remote-time=true",
            "--conditional-get=true",
            "--file-allocation=none",
            "--bt-detach-seed-only=true",
            "--seed-time=0",
            "--bt-remove-unselected-file=true",
            $"--bt-enable-lpd={LowerBool(EnableLsd)}",
            $"--enable-dht={LowerBool(EnableDht)}",
            $"--enable-dht6={LowerBool(EnableDht)}",
            $"--enable-peer-exchange={LowerBool(EnablePex)}",
            "--bt-max-peers=100",
            "--content-disposition-default-utf8=true",
            "--peer-agent=Transmission/3.00",
            "--peer-id-prefix=-TR3000-",
            "--dir", SiphonPaths.DefaultDownloadDirectory,
            $"--save-session={SiphonPaths.Aria2SessionFile}",
            "--save-session-interval=30",
            "--auto-save-interval=30"
        };

        if (MaxOverallDownloadLimitBytes > 0)
        {
            args.Add($"--max-overall-download-limit={MaxOverallDownloadLimitBytes}");
        }

        if (MaxOverallUploadLimitBytes > 0)
        {
            args.Add($"--max-overall-upload-limit={MaxOverallUploadLimitBytes}");
        }

        // 会话文件存在时恢复未完成任务；GID 会随会话一起恢复，便于重启后认领。
        if (File.Exists(SiphonPaths.Aria2SessionFile) &&
            new FileInfo(SiphonPaths.Aria2SessionFile).Length > 0)
        {
            args.Add($"--input-file={SiphonPaths.Aria2SessionFile}");
        }

        return args;
    }

    /// <summary>向 aria2 发 shutdown 并等待进程退出；失败则强制结束。</summary>
    public async Task StopAsync()
    {
        var client = Client;
        var process = _process;
        if (client is not null && process is { HasExited: false })
        {
            try
            {
                await client.ShutdownAsync().ConfigureAwait(false);
            }
            catch
            {
                // RPC 已不可用时走下面的强制结束。
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                TryKill(process);
            }
        }
        else if (process is { HasExited: false })
        {
            TryKill(process);
        }

        StopInternal();
    }

    private void StopInternal()
    {
        if (_process is { HasExited: false })
        {
            TryKill(_process);
        }

        _process?.Dispose();
        _process = null;
        Client = null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程已退出。
        }
    }

    private static int GetFreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static string ReadOrCreateSecret()
    {
        SiphonPaths.EnsureCreated();
        try
        {
            if (File.Exists(SiphonPaths.Aria2SecretFile))
            {
                var existing = File.ReadAllText(SiphonPaths.Aria2SecretFile).Trim();
                if (existing.Length > 0)
                {
                    LocalAuthToken.RestrictToCurrentUser(SiphonPaths.Aria2SecretFile);
                    return existing;
                }
            }
        }
        catch
        {
            // 读取失败时重新生成。
        }

        var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))
            .ToLowerInvariant();
        File.WriteAllText(SiphonPaths.Aria2SecretFile, secret, new UTF8Encoding(false));
        try
        {
            File.SetAttributes(SiphonPaths.Aria2SecretFile, FileAttributes.Hidden);
        }
        catch
        {
        }

        LocalAuthToken.RestrictToCurrentUser(SiphonPaths.Aria2SecretFile);

        return secret;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _startGate.Dispose();
    }
}

/// <summary>aria2 JSON-RPC 2.0 客户端。每个调用自动带 token:&lt;secret&gt; 作为首个参数。</summary>
public sealed class Aria2RpcClient
{
    private readonly HttpClient _http;
    private readonly string _secret;
    private readonly Uri _endpoint;
    private int _id;

    public Aria2RpcClient(int port, string secret)
    {
        _secret = secret;
        _endpoint = new Uri($"http://127.0.0.1:{port}/jsonrpc");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<string> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        var result = await CallAsync("aria2.getVersion", Array.Empty<object>(), cancellationToken)
            .ConfigureAwait(false);
        return result?["version"]?.GetValue<string>() ?? "";
    }

    public async Task ShutdownAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await CallAsync("aria2.shutdown", Array.Empty<object>(), timeout.Token).ConfigureAwait(false);
    }

    public Task<JsonNode?> AddUriAsync(string uri, IReadOnlyDictionary<string, string> options,
        CancellationToken cancellationToken)
        => AddUriAsync(new[] { uri }, options, cancellationToken);

    /// <summary>
    /// G04：一次提交多个 URI。aria2 会在同一任务内按顺序尝试（主地址失败自动换镜像），
    /// 这与 native/segment 的 <see cref="MirrorFailoverEngine"/> 语义一致，且不产生额外任务。
    /// </summary>
    public Task<JsonNode?> AddUriAsync(IReadOnlyList<string> uris, IReadOnlyDictionary<string, string> options,
        CancellationToken cancellationToken)
        => CallAsync("aria2.addUri", new object[] { uris.ToArray(), options }, cancellationToken);

    public Task<JsonNode?> AddTorrentAsync(byte[] torrent, IReadOnlyDictionary<string, string> options,
        CancellationToken cancellationToken)
        => CallAsync("aria2.addTorrent", new object[] { Convert.ToBase64String(torrent), options }, cancellationToken);

    public Task PauseAsync(string gid, CancellationToken cancellationToken = default)
        => CallAsync("aria2.forcePause", new object[] { gid }, cancellationToken);

    public Task UnpauseAsync(string gid, CancellationToken cancellationToken = default)
        => CallAsync("aria2.unpause", new object[] { gid }, cancellationToken);

    public Task RemoveAsync(string gid, CancellationToken cancellationToken = default)
        => CallAsync("aria2.forceRemove", new object[] { gid }, cancellationToken);

    public Task ForcePauseAllAsync(CancellationToken cancellationToken = default)
        => CallAsync("aria2.forcePauseAll", Array.Empty<object>(), cancellationToken);

    /// <summary>运行中调整全局选项（目前用于限速）。</summary>
    public Task ChangeGlobalOptionAsync(IReadOnlyDictionary<string, string> options,
        CancellationToken cancellationToken = default)
        => CallAsync("aria2.changeGlobalOption", new object[] { options }, cancellationToken);

    /// <summary>运行中调整单个任务选项（做种比例/时间、上传限速等）。</summary>
    public Task ChangeOptionAsync(string gid, IReadOnlyDictionary<string, string> options,
        CancellationToken cancellationToken = default)
        => CallAsync("aria2.changeOption", new object[] { gid, options }, cancellationToken);

    /// <summary>选择要下载的种子文件序号（1 起）。</summary>
    public Task ChangeFileSelectionAsync(string gid, IEnumerable<int> indexes,
        CancellationToken cancellationToken = default)
        => ChangeOptionAsync(gid, new Dictionary<string, string> { ["select-file"] = string.Join(",", indexes) },
            cancellationToken);

    public Task<JsonNode?> AddMetalinkAsync(byte[] metalink, IReadOnlyDictionary<string, string> options,
        CancellationToken cancellationToken)
        => CallAsync("aria2.addMetalink", new object[] { Convert.ToBase64String(metalink), options },
            cancellationToken);

    public async Task<JsonNode?> TellStatusAsync(string gid, CancellationToken cancellationToken)
    {
        return await CallAsync("aria2.tellStatus", new object[] { gid }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonNode?> CallAsync(string method, object[] parameters, CancellationToken cancellationToken)
    {
        var fullParams = new List<object>();
        if (!string.IsNullOrEmpty(_secret))
        {
            fullParams.Add("token:" + _secret);
        }

        fullParams.AddRange(parameters);

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Interlocked.Increment(ref _id),
            ["method"] = method,
            ["params"] = JsonSerializer.SerializeToNode(fullParams, Json.Options)
        };

        using var content = new StringContent(payload.ToJsonString(Json.Options), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(_endpoint, content, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new Aria2Exception($"aria2 RPC HTTP {(int)response.StatusCode}：{Truncate(text)}");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new Aria2Exception(L10n.T("aria2 RPC 返回无法解析：{0}", Truncate(text)));
        }

        if (node?["error"] is { } error)
        {
            var message = error["message"]?.GetValue<string>() ?? "unknown";
            throw new Aria2Exception(L10n.T("aria2 RPC 错误：{0}", message));
        }

        return node?["result"];
    }

    private static string Truncate(string text)
        => text.Length <= 300 ? text : text[..300] + "…";
}