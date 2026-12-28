using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Siphon.Core;


/// <summary>PAC FindProxyForURL 的一条结果指令。Kind 为小写：direct / proxy / http / https / socks。</summary>
public sealed record PacDecision(string Kind, string? Host, int Port, string Raw)
{
    public bool IsDirect => string.Equals(Kind, "direct", StringComparison.OrdinalIgnoreCase);
    public bool IsProxy => !IsDirect && !string.Equals(Kind, "unknown", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// PAC（Proxy Auto-Config）解析器：优先用 Node.js 执行真实的 FindProxyForURL，
/// Node 不可用时退到内置的 JavaScript 子集解释器（不是无脑 DIRECT）。
/// </summary>


/// <summary>
/// PAC（Proxy Auto-Config）解析器：优先用 Node.js 执行真实的 FindProxyForURL，
/// Node 不可用时退到内置的 JavaScript 子集解释器（不是无脑 DIRECT）。
/// </summary>
public sealed class PacResolver
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly string _script;
    private readonly TimeSpan _timeout;
    private readonly string? _nodePath;

    public PacResolver(string script, TimeSpan? timeout = null, string? nodePath = null)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            throw new ArgumentException(L10n.T("PAC 脚本内容不能为空"), nameof(script));
        }

        _script = script;
        _timeout = timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
        _nodePath = nodePath;
    }

    /// <summary>从本地脚本文件加载。</summary>
    public static PacResolver FromFile(string path, TimeSpan? timeout = null, string? nodePath = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException(L10n.T("PAC 脚本文件不存在"), path);
        }

        return new PacResolver(File.ReadAllText(path, Encoding.UTF8), timeout, nodePath);
    }

    /// <summary>Node.js 是否可用（带 node --version 探测，结果缓存）。</summary>
    public bool NodeAvailable => !string.IsNullOrWhiteSpace(NodePath);

    public string NodePath => !string.IsNullOrWhiteSpace(_nodePath) ? _nodePath : NodeProbe.Value.Path;

    public string NodeVersion => NodeProbe.Value.Version;

    private static readonly Lazy<(string Path, string Version)> NodeProbe = new(DetectNode);

    private static (string Path, string Version) DetectNode()
    {
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("SIPHON_NODE_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(configured.Trim());
        }

        candidates.Add("node");
        candidates.Add("node.exe");
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(dir.Trim(), "node.exe"));
            candidates.Add(Path.Combine(dir.Trim(), "node"));
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var psi = new ProcessStartInfo(candidate, "--version")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var process = Process.Start(psi);
                if (process is null)
                {
                    continue;
                }

                var output = process.StandardOutput.ReadToEnd().Trim();
                if (!process.WaitForExit(3000))
                {
                    process.Kill(entireProcessTree: true);
                    continue;
                }

                if (process.ExitCode == 0 && output.StartsWith('v') &&
                    Version.TryParse(output[1..].Split('-')[0], out var version))
                {
                    return (candidate, "v" + version);
                }
            }
            catch
            {
                // 换下一个候选路径；最终统一报明确错误。
            }
        }

        return (string.Empty, string.Empty);
    }

    /// <summary>解析 URL，返回第一个有效指令；脚本无有效结果时抛异常（绝不静默 DIRECT）。</summary>
    public async Task<PacDecision> ResolveAsync(string url, string host, CancellationToken cancellationToken = default)
    {
        var all = await ResolveAllAsync(url, host, cancellationToken).ConfigureAwait(false);
        return all[0];
    }

    /// <summary>解析 URL，返回全部有序指令（故障转移链）。</summary>
    public async Task<IReadOnlyList<PacDecision>> ResolveAllAsync(string url, string host, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException(L10n.T("url 不能为空"), nameof(url));
        }

        var effectiveHost = string.IsNullOrWhiteSpace(host) ? HostFromUrl(url) : host.Trim();
        if (string.IsNullOrWhiteSpace(effectiveHost))
        {
            throw new ArgumentException(L10n.T("无法从 URL 推断 host，请显式传入 host"), nameof(host));
        }

        var raw = NodeAvailable
            ? await RunNodeAsync(url, effectiveHost, cancellationToken).ConfigureAwait(false)
            : PacMiniRuntime.Run(_script, url, effectiveHost);

        var decisions = Parse(raw);
        if (decisions.Count == 0)
        {
            throw new InvalidOperationException(L10n.T("PAC 脚本未返回有效代理指令（原始值：{0}）", Trim(raw, 200)));
        }

        return decisions;
    }

    private static string HostFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        return uri.Host;
    }

    private async Task<string> RunNodeAsync(string url, string host, CancellationToken cancellationToken)
    {
        var node = NodePath;
        if (string.IsNullOrWhiteSpace(node))
        {
            throw new InvalidOperationException(L10n.T("未找到 Node.js；请安装 Node 或设置 SIPHON_NODE_PATH"));
        }

        var temp = Path.Combine(Path.GetTempPath(), $"siphon-pac-{Guid.NewGuid():N}.js");
        var wrapper = new StringBuilder();
        wrapper.AppendLine(PacHelpersJavascript);
        wrapper.AppendLine(_script);
        wrapper.AppendLine("(function () {");
        wrapper.AppendLine("  if (typeof FindProxyForURL !== 'function') { process.stdout.write('__SIPHON_NO_FIND__'); return; }");
        wrapper.AppendLine("  var u = JSON.parse(Buffer.from(process.argv[2], 'base64').toString('utf8'));");
        wrapper.AppendLine("  var h = JSON.parse(Buffer.from(process.argv[3], 'base64').toString('utf8'));");
        wrapper.AppendLine("  try { process.stdout.write(String(FindProxyForURL(u, h))); }");
        wrapper.AppendLine("  catch (e) { process.stderr.write(String((e && e.stack) || e)); process.exitCode = 2; }");
        wrapper.AppendLine("})();");
        File.WriteAllText(temp, wrapper.ToString(), new UTF8Encoding(false));

        var psi = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(temp);
        psi.ArgumentList.Add(EncodeArg(url));
        psi.ArgumentList.Add(EncodeArg(host));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);
        using var process = new Process { StartInfo = psi };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(L10n.T("无法启动 Node.js 进程：{0}", node));
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(L10n.T("PAC 脚本执行失败：{0}", Trim(stderr, 400)));
            }

            if (stdout.Contains("__SIPHON_NO_FIND__", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(L10n.T("PAC 脚本没有定义 FindProxyForURL(url, host)"));
            }

            return stdout;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException(L10n.T("PAC 脚本执行超过 {0:0.#} 秒", _timeout.TotalSeconds));
        }
        finally
        {
            TryKill(process);
            try
            {
                File.Delete(temp);
            }
            catch
            {
                // 临时文件删除失败不影响结果。
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程可能已经退出。
        }
    }

    private static string EncodeArg(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)));

    private static string Trim(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    private const string PacHelpersJavascript = """
        function isPlainHostName(host) { return String(host).indexOf('.') < 0; }
        function dnsDomainIs(host, domain) {
            var h = String(host).toLowerCase(), d = String(domain).toLowerCase();
            return h === d || h.lastIndexOf('.' + d) === h.length - d.length - 1;
        }
        function localHostOrDomainIs(host, hostdom) { return String(host) === String(hostdom) || dnsDomainIs(host, hostdom); }
        function isResolvable() { return false; }
        function isResolvableEx() { return false; }
        function dnsResolve(host) { return String(host); }
        function dnsResolveEx(host) { return String(host); }
        function myIpAddress() { return '127.0.0.1'; }
        function myIpAddressEx() { return '::1'; }
        function clientIPAddress() { return myIpAddress(); }
        function weekdayRange() { return false; }
        function dateRange() { return false; }
        function timeRange() { return false; }
        function shExpMatch(str, pattern) {
            var re = '^' + String(pattern).replace(/[.+^${}()|[\]\\]/g, '\\$&')
                .replace(/\*/g, '.*').replace(/\?/g, '.') + '$';
            return new RegExp(re, 'i').test(String(str));
        }
        function isInNet(host, pattern, mask) {
            function ip(s) { var p = String(s).split('.'); return p.length === 4 ? p.map(Number) : null; }
            var h = ip(host), m = ip(pattern), k = ip(mask);
            if (!h || !m || !k) return false;
            for (var i = 0; i < 4; i++) if ((h[i] & k[i]) !== (m[i] & k[i])) return false;
            return true;
        }
        """;

    /// <summary>把 PAC 返回的 "PROXY a:1; DIRECT" 拆成有序指令，未知 token 跳过。</summary>
    public static IReadOnlyList<PacDecision> Parse(string raw)
    {
        var result = new List<PacDecision>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                continue;
            }

            var keyword = tokens[0].ToUpperInvariant();
            if (keyword == "DIRECT" || keyword == "FAIL")
            {
                result.Add(new PacDecision(keyword == "DIRECT" ? "direct" : "unknown", null, 0, part));
                continue;
            }

            if (tokens.Length < 2)
            {
                continue;
            }

            var kind = keyword switch
            {
                "PROXY" => "proxy",
                "HTTP" => "http",
                "HTTPS" => "https",
                "SOCKS" or "SOCKS4" or "SOCKS5" => "socks",
                _ => null
            };
            if (kind is null)
            {
                continue;
            }

            if (TrySplitHostPort(tokens[1], out var host, out var port))
            {
                result.Add(new PacDecision(kind, host, port, part));
            }
        }

        return result;
    }

    private static bool TrySplitHostPort(string text, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var value = text.Trim();
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close < 0 || close + 1 >= value.Length || value[close + 1] != ':')
            {
                return false;
            }

            host = value[1..close];
            return int.TryParse(value[(close + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
        }

        var colon = value.LastIndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        host = value[..colon];
        return int.TryParse(value[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
               && port is > 0 and <= 65535;
    }
}

/// <summary>
/// 无 Node.js 时使用的极简 PAC 解释器：支持 if/else/return/var、常见比较/逻辑运算、
/// shExpMatch / dnsDomainIs / isInNet / isPlainHostName 等 PAC 标准辅助函数。
/// 它只解释 PAC 常用的 JavaScript 子集；语法不支持时抛异常，而不是假装成功。
/// </summary>


public sealed class PacResolveService : IFeatureService
{
    public string Name => "pac-resolve";
    public string Description => L10n.T("加载 PAC 脚本并解析 URL 的代理决策（Node.js 执行，缺失时用内置解释器）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var url = FeatureResult.String(args, "url");
        var host = FeatureResult.String(args, "host");
        var scriptText = FeatureResult.String(args, "script");
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(url))
        {
            return FeatureResult.Fail(L10n.T("url 不能为空"));
        }

        if (string.IsNullOrWhiteSpace(scriptText) && string.IsNullOrWhiteSpace(path))
        {
            return FeatureResult.Fail(L10n.T("必须提供 script（脚本内容）或 path（脚本文件路径）"));
        }

        try
        {
            var script = scriptText;
            if (string.IsNullOrWhiteSpace(script))
            {
                script = File.ReadAllText(path, Encoding.UTF8);
            }

            var timeoutMs = FeatureResult.Int(args, "timeoutMs", 0);
            var timeout = timeoutMs > 0 ? TimeSpan.FromMilliseconds(timeoutMs) : PacResolver.DefaultTimeout;
            var resolver = new PacResolver(script, timeout);
            var decisions = await resolver.ResolveAllAsync(url, host, cancellationToken).ConfigureAwait(false);
            var decision = decisions[0];
            var all = new JsonArray();
            foreach (var item in decisions)
            {
                all.Add(new JsonObject
                {
                    ["kind"] = item.Kind,
                    ["host"] = item.Host,
                    ["port"] = item.Port,
                    ["raw"] = item.Raw
                });
            }

            return FeatureResult.Ok(node =>
            {
                node["kind"] = decision.Kind;
                node["host"] = decision.Host;
                node["port"] = decision.Port;
                node["raw"] = decision.Raw;
                node["engine"] = resolver.NodeAvailable ? "node" : "builtin";
                node["directives"] = all;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

