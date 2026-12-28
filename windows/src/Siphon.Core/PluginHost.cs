using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>D13：插件清单与运行状态。</summary>
public sealed record PluginInfo(
    string Name,
    string Version,
    string Entry,
    string Permissions,
    bool Enabled,
    string Error);

/// <summary>
/// D13：基于 Node.js 子进程的 JS 插件宿主。
///
/// 插件目录 %LOCALAPPDATA%\Siphon\plugins\&lt;name&gt;\ 包含 index.js 与
/// manifest.json（name/version/permissions/entry）。宿主用 stdio 上的 JSON-RPC
/// 双向通信：宿主调用插件方法，插件通过 siphon 对象调用 log/config.get/tasks.list/http.get。
/// 权限在加载时校验，未知权限直接拒绝；http.get 有 host 白名单；调用有超时，
/// 子进程崩溃/超时会重启一次后重试。找不到 node 时明确报错。
/// </summary>
public sealed class PluginHost
{
    private static readonly string[] AllowedPermissions =
        { "log", "config.get", "tasks.list", "http.get" };

    private readonly object _gate = new();
    private readonly Dictionary<string, PluginDefinition> _definitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _enabled = new(StringComparer.OrdinalIgnoreCase);
    private readonly DownloadManager? _manager;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private bool _loaded;

    public PluginHost(DownloadManager? manager = null) => _manager = manager;

    /// <summary>插件根目录；SIPHON_PLUGINS_DIR 可覆盖（用于离线自测）。</summary>
    public string PluginsDirectory
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("SIPHON_PLUGINS_DIR");
            return string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(SiphonPaths.Root, "plugins")
                : Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom));
        }
    }

    private string StatePath => Path.Combine(PluginsDirectory, "plugins-state.json");

    public IReadOnlyList<PluginInfo> List()
    {
        EnsureLoaded();
        lock (_gate)
        {
            return _definitions.Values
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new PluginInfo(
                    p.Name, p.Version, p.Entry,
                    string.Join(",", p.Permissions),
                    IsEnabled(p.Name),
                    ""))
                .ToList();
        }
    }

    /// <summary>
    /// G13：插件是否在注册表里（目录里存在，或状态文件里记过）。
    /// 启停接口要先问这一句，否则拼错名字也会「成功」写进 plugins-state.json，
    /// 让调用方以为设置生效了。
    /// </summary>
    public bool Knows(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        EnsureLoaded();
        lock (_gate)
        {
            // 只看真实存在的插件目录。状态文件里可能有早已删掉的旧名字，
            // 拿它当「存在」会让拼错的名字也「设置成功」。
            return _definitions.ContainsKey(name);
        }
    }

    /// <summary>扫描目录、校验 manifest/权限；失败项保留在 results 中并带 error。</summary>
    public IReadOnlyList<PluginInfo> Reload()
    {
        var results = new List<PluginInfo>();
        var loaded = new Dictionary<string, PluginDefinition>(StringComparer.OrdinalIgnoreCase);
        LoadState();

        var root = PluginsDirectory;
        if (Directory.Exists(root))
        {
            foreach (var directory in Directory.EnumerateDirectories(root).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var manifestPath = Path.Combine(directory, "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    results.Add(new PluginInfo(Path.GetFileName(directory), "—", "", "", false, L10n.T("缺少 manifest.json")));
                    continue;
                }

                try
                {
                    var manifest = ParseManifest(manifestPath, directory);
                    var enabled = IsEnabled(manifest.Name);
                    bool IsAllowedPermission(string permission)
                        => AllowedPermissions.Contains(permission, StringComparer.OrdinalIgnoreCase) ||
                           permission.StartsWith("http:", StringComparison.OrdinalIgnoreCase);
                    if (manifest.Permissions.Any(p => !IsAllowedPermission(p)))
                    {
                        var unknown = string.Join(",",
                            manifest.Permissions.Where(p => !IsAllowedPermission(p)));
                        results.Add(new PluginInfo(manifest.Name, manifest.Version, manifest.Entry,
                            string.Join(",", manifest.Permissions), enabled, L10n.T("权限不受支持：{0}", unknown)));
                        SiphonLog.Warn(L10n.T("[plugin] {0} 请求不支持的权限：{1}", manifest.Name, unknown));
                        continue;
                    }

                    loaded[manifest.Name] = manifest;
                    results.Add(new PluginInfo(manifest.Name, manifest.Version, manifest.Entry,
                        string.Join(",", manifest.Permissions), enabled, ""));
                }
                catch (Exception ex)
                {
                    results.Add(new PluginInfo(Path.GetFileName(directory), "—", "", "", false, ex.Message));
                }
            }
        }

        lock (_gate)
        {
            _definitions.Clear();
            foreach (var pair in loaded)
            {
                _definitions[pair.Key] = pair.Value;
            }
            _loaded = true;
        }

        return results;
    }

    public void SetEnabled(string name, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException(L10n.T("name 不能为空"));
        }

        LoadState();
        lock (_gate)
        {
            _enabled[name] = enabled;
            SaveState();
        }

        Reload();
    }

    /// <summary>调用插件导出的方法；子进程崩溃或超时会重启一次并重试。</summary>
    public async Task<JsonNode?> CallAsync(
        string name,
        string method,
        JsonObject? parameters = null,
        int timeoutMilliseconds = 10000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(method))
        {
            throw new ArgumentException(L10n.T("name 与 method 不能为空"));
        }

        EnsureLoaded();
        PluginDefinition definition;
        lock (_gate)
        {
            if (!_definitions.TryGetValue(name, out definition!))
            {
                throw new InvalidOperationException(L10n.T("插件不存在或加载失败：{0}（可用 plugin-list 查看 error）", name));
            }
        }

        if (!IsEnabled(name))
        {
            throw new InvalidOperationException(L10n.T("插件 {0} 已禁用", name));
        }

        var node = FindNode()
            ?? throw new InvalidOperationException(L10n.T("unavailable: 未找到 node.exe（需要 Node.js 22 或兼容版本并加入 PATH）"));
        var bootstrap = WriteBootstrap();

        Exception? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await InvokeOnceAsync(
                    node, bootstrap, definition, name, method, parameters,
                    timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = new TimeoutException(L10n.T("插件 {0}.{1} 调用超时（{2} ms）", name, method, timeoutMilliseconds));
                SiphonLog.Warn(L10n.T("[plugin] {0}，重启子进程重试", lastError.Message));
            }
            catch (PluginProcessException ex)
            {
                lastError = ex;
                SiphonLog.Warn(L10n.T("[plugin] 插件 {0} 子进程异常：{1}，重启重试", name, ex.Message));
            }
        }

        throw lastError ?? new InvalidOperationException(L10n.T("插件调用失败"));
    }

    private async Task<JsonNode?> InvokeOnceAsync(
        string node,
        string bootstrap,
        PluginDefinition definition,
        string pluginName,
        string method,
        JsonObject? parameters,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(bootstrap);
        psi.ArgumentList.Add(definition.Entry);

        using var process = new Process { StartInfo = psi };
        var pending = new ConcurrentDictionary<string, TaskCompletionSource<JsonObject>>();
        var stdinGate = new object();
        var stderr = new StringBuilder();
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (stderr) { stderr.AppendLine(e.Data); }
            }
        };
        process.Exited += (_, _) => exited.TrySetResult(true);
        process.EnableRaisingEvents = true;

        var fatal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, e) =>
            HandleOutputLine(e.Data, pluginName, definition, process, stdinGate, pending, fatal);

        try
        {
            if (!process.Start())
            {
                throw new PluginProcessException(L10n.T("无法启动 Node.js 子进程"));
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var callId = "1";
            var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[callId] = completion;
            var request = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["role"] = "host",
                ["id"] = callId,
                ["method"] = "call",
                ["params"] = new JsonObject
                {
                    ["method"] = method,
                    ["params"] = parameters ?? new JsonObject()
                }
            };
            lock (stdinGate)
            {
                process.StandardInput.WriteLine(request.ToJsonString());
                process.StandardInput.Flush();
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, timeoutMilliseconds)));
            var finished = await Task.WhenAny(
                    completion.Task, fatal.Task, exited.Task,
                    Task.Delay(Timeout.Infinite, linked.Token))
                .ConfigureAwait(false);
            if (finished == fatal.Task)
            {
                throw new PluginProcessException(await fatal.Task.ConfigureAwait(false));
            }

            if (finished != completion.Task)
            {
                throw new OperationCanceledException(L10n.T("插件进程未按时返回结果"));
            }

            var response = await completion.Task.ConfigureAwait(false);
            if (response["error"] is JsonObject error)
            {
                throw new PluginProcessException(Value(error, "message"));
            }

            return response["result"]?.DeepClone();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PluginProcessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new PluginProcessException(L10n.T("插件子进程失败：{0}", ex.Message));
        }
        finally
        {
            try { process.StandardInput.Close(); } catch { /* 已退出 */ }
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch { /* 已退出 */ }
            string errors;
            lock (stderr) { errors = stderr.ToString().Trim(); }
            if (errors.Length > 0)
            {
                SiphonLog.Warn($"[plugin:{pluginName}] stderr: {errors}");
            }
        }
    }

    private void HandleOutputLine(
        string? line,
        string pluginName,
        PluginDefinition definition,
        Process process,
        object stdinGate,
        ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> pending,
        TaskCompletionSource<string> fatal)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        JsonObject message;
        try
        {
            message = JsonNode.Parse(line) as JsonObject
                ?? throw new InvalidOperationException(L10n.T("不是 JSON 对象"));
        }
        catch (Exception ex)
        {
            SiphonLog.Warn(L10n.T("[plugin:{0}] 忽略非法输出：{1}", pluginName, ex.Message));
            return;
        }

        var role = Value(message, "role");
        var id = Value(message, "id");
        var hasResult = message["result"] is not null || message["error"] is not null;

        // 宿主请求的响应。
        if (role == "host" && hasResult)
        {
            if (pending.TryRemove(id, out var tcs))
            {
                tcs.TrySetResult(message);
            }
            return;
        }

        // 插件脚本加载失败等致命错误。
        if (role == "plugin" && hasResult && string.IsNullOrWhiteSpace(id) && message["error"] is JsonObject error)
        {
            fatal.TrySetResult(Value(error, "message"));
            return;
        }

        // 插件发起的桥接调用。
        if (role == "plugin" && !string.IsNullOrWhiteSpace(Value(message, "method")))
        {
            _ = Task.Run(async () =>
            {
                JsonObject response;
                try
                {
                    var result = await HandleBridgeAsync(pluginName, definition, message).ConfigureAwait(false);
                    response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["role"] = "plugin",
                        ["id"] = id,
                        ["result"] = result
                    };
                }
                catch (Exception ex)
                {
                    response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["role"] = "plugin",
                        ["id"] = id,
                        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = ex.Message }
                    };
                }

                lock (stdinGate)
                {
                    try
                    {
                        process.StandardInput.WriteLine(response.ToJsonString());
                        process.StandardInput.Flush();
                    }
                    catch
                    {
                        // 子进程已退出，响应无需送达。
                    }
                }
            });
        }
    }

    private async Task<JsonNode?> HandleBridgeAsync(
        string pluginName, PluginDefinition definition, JsonObject message)
    {
        var method = Value(message, "method");
        var parameters = message["params"] as JsonObject ?? new JsonObject();
        if (!definition.Permissions.Any(p => string.Equals(p, method, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(L10n.T("插件 {0} 未声明权限 {1}", pluginName, method));
        }

        switch (method)
        {
            case "log":
                SiphonLog.Info($"[plugin:{pluginName}] {Value(parameters, "message")}");
                return true;

            case "config.get":
                var key = Value(parameters, "key");
                var config = _manager?.Config ?? SiphonConfig.Load();
                if (string.IsNullOrWhiteSpace(key))
                {
                    return JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(config));
                }

                var property = typeof(SiphonConfig).GetProperties()
                    .FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                                         ToCamelCase(p.Name) == key);
                return property?.GetValue(config)?.ToString() ?? "";

            case "tasks.list":
                if (_manager is not null)
                {
                    var tasks = new JsonArray();
                    foreach (var task in _manager.GetSnapshot())
                    {
                        tasks.Add(new JsonObject
                        {
                            ["id"] = task.Id.ToString(),
                            ["name"] = task.Name,
                            ["url"] = task.Source,
                            ["state"] = task.State.ToString().ToLowerInvariant(),
                            ["downloaded"] = task.Downloaded,
                            ["total"] = task.Total
                        });
                    }

                    return tasks;
                }

                var localToken = LocalAuthToken.ReadExisting()
                    ?? throw new InvalidOperationException(L10n.T("本地 API 令牌不存在，无法执行 tasks.list"));
                using (var request = new HttpRequestMessage(
                           HttpMethod.Get, $"http://127.0.0.1:{LoopbackApiServer.DefaultPort}/tasks"))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + localToken);
                    using var response = await _http.SendAsync(request).ConfigureAwait(false);
                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException(L10n.T("本地 API HTTP {0}：{1}", (int)response.StatusCode, text));
                    }

                    var node = JsonNode.Parse(text) as JsonObject;
                    return node?["tasks"]?.DeepClone() ?? new JsonArray();
                }

            case "http.get":
                var url = Value(parameters, "url");
                return await HttpGetAsync(pluginName, definition, url).ConfigureAwait(false);

            default:
                throw new InvalidOperationException(L10n.T("未知桥接方法：{0}", method));
        }
    }

    private async Task<JsonObject> HttpGetAsync(
        string pluginName, PluginDefinition definition, string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException(L10n.T("http.get 只接受无凭据的 HTTPS URL"));
        }

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configured = Environment.GetEnvironmentVariable("SIPHON_PLUGIN_HTTP_ALLOWLIST") ?? "";
        foreach (var host in configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            allowed.Add(host);
        }

        foreach (var permission in definition.Permissions)
        {
            if (permission.StartsWith("http:", StringComparison.OrdinalIgnoreCase))
            {
                var host = permission["http:".Length..].Trim();
                if (host.Length > 0)
                {
                    allowed.Add(host);
                }
            }
        }

        var hostName = uri.Host.ToLowerInvariant();
        if (!allowed.Any(a => hostName.Equals(a, StringComparison.OrdinalIgnoreCase) ||
                              hostName.EndsWith("." + a.TrimStart('.'), StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                L10n.T("插件 {0} 访问 {1} 被白名单拒绝（设置 SIPHON_PLUGIN_HTTP_ALLOWLIST 或在 permissions 中声明 http:host）", pluginName, hostName));
        }

        using var response = await _http.GetAsync(uri).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (text.Length > 1_000_000)
        {
            throw new InvalidOperationException(L10n.T("http.get 响应超过 1 MB"));
        }

        return new JsonObject
        {
            ["status"] = (int)response.StatusCode,
            ["body"] = text
        };
    }

    // MARK: - manifest / state / node

    private static PluginDefinition ParseManifest(string manifestPath, string directory)
    {
        if (new FileInfo(manifestPath).Length > 1 << 20)
        {
            throw new InvalidOperationException(L10n.T("manifest.json 超过 1 MiB"));
        }

        JsonObject json;
        try
        {
            json = JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject
                ?? throw new InvalidOperationException(L10n.T("manifest.json 不是 JSON 对象"));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(L10n.T("manifest.json 解析失败：") + ex.Message);
        }

        var name = Value(json, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException(L10n.T("manifest.json 缺少 name"));
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
        {
            throw new InvalidOperationException(L10n.T("插件 name 含非法路径字符"));
        }

        var version = string.IsNullOrWhiteSpace(Value(json, "version")) ? "1.0" : Value(json, "version");
        var entry = string.IsNullOrWhiteSpace(Value(json, "entry")) ? "index.js" : Value(json, "entry");
        var root = Path.GetFullPath(directory);
        var entryPath = Path.GetFullPath(Path.Combine(root, entry));
        if (!entryPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(entryPath))
        {
            throw new InvalidOperationException(L10n.T("entry 越界或文件不存在：{0}", entry));
        }

        if (new FileInfo(entryPath).Length > 1 << 20)
        {
            throw new InvalidOperationException(L10n.T("插件脚本超过 1 MiB"));
        }

        var permissions = new List<string>();
        if (json["permissions"] is JsonArray array)
        {
            foreach (var node in array)
            {
                var value = node?.ToString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    permissions.Add(value.Trim());
                }
            }
        }

        return new PluginDefinition(name, version, entryPath, permissions);
    }

    private sealed record PluginDefinition(string Name, string Version, string Entry, IReadOnlyList<string> Permissions);

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded)
            {
                return;
            }
        }

        Reload();
    }

    private void LoadState()
    {
        lock (_gate)
        {
            _enabled.Clear();
            if (!File.Exists(StatePath))
            {
                return;
            }

            LocalAuthToken.RestrictToCurrentUser(StatePath);
            try
            {
                if (JsonNode.Parse(File.ReadAllText(StatePath)) is JsonObject obj)
                {
                    foreach (var pair in obj)
                    {
                        if (bool.TryParse(pair.Value?.ToString(), out var enabled))
                        {
                            _enabled[pair.Key] = enabled;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                SiphonLog.Warn(L10n.T("[plugin] 读取启用状态失败：{0}", ex.Message));
            }
        }
    }

    private void SaveState()
    {
        Directory.CreateDirectory(PluginsDirectory);
        var obj = new JsonObject();
        foreach (var pair in _enabled)
        {
            obj[pair.Key] = pair.Value;
        }

        var temp = StatePath + ".tmp";
        File.WriteAllText(temp, obj.ToJsonString(), new UTF8Encoding(false));
        File.Move(temp, StatePath, overwrite: true);
        LocalAuthToken.RestrictToCurrentUser(StatePath);
    }

    private bool IsEnabled(string name)
    {
        lock (_gate)
        {
            return !_enabled.TryGetValue(name, out var enabled) || enabled;
        }
    }

    public static string? FindNode()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var exe in new[] { "node.exe", "node" })
            {
                var candidate = Path.Combine(part.Trim().Trim('"'), exe);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var fallback = Path.Combine(programFiles, "nodejs", "node.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    private static string WriteBootstrap()
    {
        var path = Path.Combine(Path.GetTempPath(), "siphon-plugin-bridge-v1.js");
        File.WriteAllText(path, BootstrapJs, new UTF8Encoding(false));
        return path;
    }

    private static string Value(JsonObject? node, string key)
        => node is not null && node.TryGetPropertyValue(key, out var value) && value is not null
            ? value.ToString()
            : "";

    private static string ToCamelCase(string name)
        => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];

    /// <summary>Node.js 端桥接脚本：双向换行分隔 JSON-RPC。</summary>
    private const string BootstrapJs = """
        'use strict';
        const entry = process.argv[2];
        let seq = 1;
        const pending = new Map();
        function send(o) {
          try { process.stdout.write(JSON.stringify(o) + '\n'); } catch (e) {}
        }
        function request(method, params) {
          return new Promise(function (resolve, reject) {
            const id = 'p' + (seq++);
            pending.set(id, { resolve: resolve, reject: reject });
            send({ jsonrpc: '2.0', role: 'plugin', id: id, method: method, params: params || {} });
          });
        }
        global.siphon = {
          log: function () {
            return request('log', { message: Array.prototype.slice.call(arguments).map(String).join(' ') });
          },
          config: { get: function (key) { return request('config.get', { key: key || '' }); } },
          tasks: { list: function () { return request('tasks.list', {}); } },
          http: { get: function (url) { return request('http.get', { url: url }); } }
        };
        let plugin = null;
        try { plugin = require(entry); }
        catch (e) {
          send({ jsonrpc: '2.0', role: 'plugin', id: null,
                 error: { code: -32603, message: '加载插件失败: ' + (e && e.message || e) } });
          process.exit(1);
        }
        let buffer = '';
        process.stdin.setEncoding('utf8');
        process.stdin.on('data', function (chunk) {
          buffer += chunk;
          let idx;
          while ((idx = buffer.indexOf('\n')) >= 0) {
            const line = buffer.slice(0, idx).trim();
            buffer = buffer.slice(idx + 1);
            if (!line) continue;
            let msg;
            try { msg = JSON.parse(line); } catch (e) { continue; }
            onMessage(msg);
          }
        });
        process.stdin.on('end', function () { process.exit(0); });
        function onMessage(msg) {
          if (!msg) return;
          const isResponse = Object.prototype.hasOwnProperty.call(msg, 'result') ||
                             Object.prototype.hasOwnProperty.call(msg, 'error');
          if (msg.role === 'plugin' && isResponse) {
            const item = pending.get(String(msg.id));
            if (item) {
              pending.delete(String(msg.id));
              if (msg.error) item.reject(new Error(msg.error.message || 'bridge error'));
              else item.resolve(msg.result);
            }
            return;
          }
          if (msg.role !== 'host' || !msg.method) return;
          handleHost(msg).then(function (result) {
            send({ jsonrpc: '2.0', role: 'host', id: msg.id,
                   result: result === undefined ? null : result });
          }).catch(function (e) {
            send({ jsonrpc: '2.0', role: 'host', id: msg.id,
                   error: { code: -32000, message: String(e && e.message || e) } });
          });
        }
        async function handleHost(msg) {
          const params = msg.params || {};
          if (msg.method === 'shutdown') { process.exit(0); }
          if (msg.method !== 'call') throw new Error('未知的宿主方法: ' + msg.method);
          const name = params.method;
          if (typeof name !== 'string') throw new Error('缺少插件方法名');
          const fn = plugin[name];
          if (typeof fn !== 'function') throw new Error('插件未导出方法: ' + name);
          return await fn(params.params || {});
        }
        """;

    private sealed class PluginProcessException : Exception
    {
        public PluginProcessException(string message) : base(message) { }
    }
}

// MARK: - IFeatureService 服务

public sealed class PluginListService : IFeatureService
{
    public string Name => "plugin-list";
    public string Description => L10n.T("列出 plugins 目录中的插件、版本、权限与启用状态");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var plugins = new JsonArray();
            foreach (var plugin in new PluginHost().Reload())
            {
                plugins.Add(new JsonObject
                {
                    ["name"] = plugin.Name,
                    ["version"] = plugin.Version,
                    ["entry"] = plugin.Entry,
                    ["permissions"] = plugin.Permissions,
                    ["enabled"] = plugin.Enabled,
                    ["error"] = plugin.Error
                });
            }

            return Task.FromResult(FeatureResult.Ok(node => node["plugins"] = plugins));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

public sealed class PluginCallService : IFeatureService
{
    public string Name => "plugin-call";
    public string Description => L10n.T("通过 Node.js 子进程调用插件方法（JSON-RPC over stdio）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var name = FeatureResult.String(args, "name");
        var method = FeatureResult.String(args, "method");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(method))
        {
            return FeatureResult.Fail(L10n.T("name 与 method 不能为空"));
        }

        try
        {
            var timeout = FeatureResult.Int(args, "timeoutMs", 10000);
            var result = await new PluginHost().CallAsync(
                name,
                method,
                args["params"] as JsonObject ?? new JsonObject(),
                timeout,
                cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node => node["result"] = result);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class PluginInstallService : IFeatureService
{
    public string Name => "plugin-install";
    public string Description => L10n.T("把本地插件目录复制到 %LOCALAPPDATA%\\Siphon\\plugins");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("插件目录不存在：path")));
        }

        try
        {
            var host = new PluginHost();
            var source = Path.GetFullPath(path);
            var manifest = Path.Combine(source, "manifest.json");
            if (!File.Exists(manifest))
            {
                return Task.FromResult(FeatureResult.Fail(L10n.T("源目录缺少 manifest.json")));
            }

            var name = Value(JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject, "name");
            var version = Value(JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject, "version");
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return Task.FromResult(FeatureResult.Fail(L10n.T("manifest.json 中的 name 无效")));
            }

            if (string.IsNullOrWhiteSpace(version))
            {
                version = "1.0";
            }

            var target = Path.Combine(host.PluginsDirectory, name);
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var destination = Path.GetFullPath(Path.Combine(target, relative));
                if (!destination.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(FeatureResult.Fail(L10n.T("插件文件越界：{0}", relative)));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }

            host.Reload();
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["name"] = name;
                node["version"] = version;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }

    private static string Value(JsonObject? node, string key)
        => node is not null && node.TryGetPropertyValue(key, out var value) && value is not null
            ? value.ToString()
            : "";
}

public sealed class PluginEnableService : IFeatureService
{
    public string Name => "plugin-enable";
    public string Description => L10n.T("启用或禁用指定插件（状态持久化到 plugins-state.json）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var name = FeatureResult.String(args, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("name 不能为空")));
        }

        if (!args.TryGetPropertyValue("enabled", out var enabledNode) ||
            !bool.TryParse(enabledNode?.ToString(), out var enabled))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("enabled 必须是布尔值")));
        }

        try
        {
            var host = new PluginHost();
            if (!host.Knows(name))
            {
                return Task.FromResult(FeatureResult.Fail(
                    L10n.T("插件「{0}」不存在（先确认 %LOCALAPPDATA%\\Siphon\\plugins 下有该目录）", name),
                    "plugin_not_found"));
            }

            host.SetEnabled(name, enabled);
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["name"] = name;
                node["enabled"] = enabled;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}
