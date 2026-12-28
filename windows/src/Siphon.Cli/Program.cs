using System.Text;
using System.Text.Json.Nodes;
using Siphon.Core;

namespace Siphon.Cli;

/// <summary>
/// Siphon 命令行：只通过 127.0.0.1:17801 操作应用，从不直接读写 tasks.json。
/// 退出码：0 成功、1 用法错误、2 无法连接、3 API 错误、4 鉴权失败。
/// </summary>
internal static class Program
{
    private const string Endpoint = "http://127.0.0.1:17801";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static string Token =>
        Environment.GetEnvironmentVariable("SIPHON_TOKEN") is { Length: > 0 } env
            ? env
            : LocalAuthToken.ReadExisting() ?? "";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        try
        {
            switch (args[0])
            {
                case "add": await Add(args[1..]); break;
                case "list": await List(args[1..]); break;
                case "get":
                case "info": await ShowTask(args[1..]); break;
                case "status": await Status(); break;
                case "pause":
                case "stop": await Action("pause", args[1..]); break;
                case "resume":
                case "start": await Action("resume", args[1..]); break;
                case "priority": await Priority(args[1..]); break;
                case "pause-all": await Simple("pause-all"); break;
                case "resume-all": await Simple("resume-all"); break;
                case "remove-completed": await Simple("remove-completed"); break;
                case "remove":
                case "delete": await Action("remove", args[1..]); break;
                case "queues": await PrintJson("/queues"); break;
                case "config": await PrintJson("/config"); break;
                case "config-set": await ConfigSet(args[1..]); break;
                case "start-queue":
                case "queue-start": await Queue("start_queue", args[1..]); break;
                case "stop-queue":
                case "queue-stop": await Queue("stop_queue", args[1..]); break;
                case "torrents": await PrintJson("/torrents"); break;
                case "torrent-info": await PrintJson($"/torrents/{RequireId(args[1..])}"); break;
                case "torrent-select": await TorrentSelect(args[1..]); break;
                case "torrent-rename": await TorrentRename(args[1..]); break;
                case "torrent-recheck": await TorrentRecheck(args[1..]); break;
                case "torrent-seed": await TorrentSeed(args[1..]); break;
                case "video-info": await VideoInfo(args[1..]); break;
                case "gallery-add":
                case "gallery": await GalleryAdd(args[1..]); break;
                case "gallery-check": await GalleryCheck(args[1..]); break;
                case "serve":
                case "headless": return await Serve(args[1..]);
                case "theme-import": ThemeImport(args[1..]); break;
                case "feature": await Feature(args[1..]); break;
                case "features": await Features(args[1..]); break;
                case "api-status": await PrintJson("/ping"); break;
                case "schema": await Schema(); break;
                case "--version":
                case "-v": Console.WriteLine("Siphon CLI 0.6.4-windows"); break;
                case "--help":
                case "-h": PrintUsage(); break;
                default:
                    Console.Error.WriteLine($"Unknown command: {args[0]}");
                    PrintUsage();
                    return 1;
            }

            return 0;
        }
        catch (CliException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return ex.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 3;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Siphon CLI — 从终端管理下载任务

            用法: siphon <command> [options]

            命令:
              add <url> [--name <name>] [--dir <path>] [--category <cat>] [--queue <q>]
                        [--later] [--checksum <alg:hex>] [--engine native|aria2]
              list [--state <state>] [--queue <q>] [--category <cat>] [--query <text>] [--json]
              get <id> | info <id>
              status
              pause <id> | stop <id>
              resume <id> | start <id>
              priority <id> <n>
              pause-all | resume-all
              remove <id> | delete <id>
              remove-completed
              start-queue | stop-queue
              queues | config | config-set [--global-concurrent N] [--speed-limit BYTES|""]
                                         [--dir PATH] [--conflict-policy POLICY]
              torrents | torrent-info <id>
              torrent-select <id> <index...>
              torrent-rename <id> <index> <new-path>   (aria2 后端不支持时返回 upstream_failure)
              torrent-recheck <id>                       (按 aria2 check-integrity 触发重新校验)
              torrent-seed <id> [--seed-ratio N] [--seed-minutes N] [--upload-limit BYTES]
              video-info <url> [--quality auto|1080p|720p|480p|audio]
              gallery-add <url> [--dir <path>] [--category <cat>] [--queue <q>] [--later]
                                   用 gallery-dl 引擎抓取图库（gallery | gallery-add 均可）
              gallery-check [--local]
                                   探测 yt-dlp / gallery-dl 的路径、版本与来源
              serve | headless [--no-mcp] [--no-click-n-load]
                                   headless 服务器模式：无界面常驻，本地 API (17801)
                                   与完整下载引擎在 CLI 进程内运行；Ctrl+C 优雅退出
              theme-import <file>  导入 role map / Base16 / pywal 主题
              features             列出全部已实现的 macOS 对齐功能
              feature <name> [key=value ... | '{json}'] [--local]
                                   调用功能；默认经本地 API 在应用进程执行，
                                   --local 则在 CLI 进程内执行（纯计算类功能）
              api-status | schema | --version

            环境变量:
              SIPHON_TOKEN   本地 API 令牌（默认读取 %LOCALAPPDATA%\Siphon\local-api-token）
            """);
    }

    private static async Task Add(string[] args)
    {
        if (args.Length == 0)
        {
            throw new CliException(1, "missing url");
        }

        var payload = new JsonObject { ["url"] = args[0] };
        var rest = args[1..];
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--name" when i + 1 < rest.Length: payload["name"] = rest[++i]; break;
                case "--dir" when i + 1 < rest.Length: payload["dir"] = rest[++i]; break;
                case "--category" when i + 1 < rest.Length: payload["category"] = rest[++i]; break;
                case "--queue" when i + 1 < rest.Length: payload["queue"] = rest[++i]; break;
                case "--checksum" when i + 1 < rest.Length: payload["checksum"] = rest[++i]; break;
                case "--engine" when i + 1 < rest.Length: payload["engine"] = rest[++i]; break;
                case "--proxy" when i + 1 < rest.Length: payload["proxy"] = rest[++i]; break;
                case "--later": payload["later"] = true; break;
            }
        }

        var result = await Post("/add", payload);
        var id = result["id"]?.ToString();
        Console.WriteLine(string.IsNullOrEmpty(id) ? "ok: added" : $"ok: added {id}");
    }

    private static async Task List(string[] args)
    {
        var query = new List<string>();
        var jsonOutput = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--state" when i + 1 < args.Length: query.Add($"state={Uri.EscapeDataString(args[++i])}"); break;
                case "--queue" when i + 1 < args.Length: query.Add($"queue={Uri.EscapeDataString(args[++i])}"); break;
                case "--category" when i + 1 < args.Length: query.Add($"category={Uri.EscapeDataString(args[++i])}"); break;
                case "--query" when i + 1 < args.Length: query.Add($"query={Uri.EscapeDataString(args[++i])}"); break;
                case "--json": jsonOutput = true; break;
            }
        }

        var path = query.Count == 0 ? "/tasks" : "/tasks?" + string.Join("&", query);
        var result = await Get(path);

        if (jsonOutput)
        {
            Console.WriteLine(Json.ToJson(result, indented: true));
            return;
        }

        if (result["tasks"] is not JsonArray tasks || tasks.Count == 0)
        {
            Console.WriteLine("no tasks");
            return;
        }

        foreach (var node in tasks)
        {
            if (node is null)
            {
                continue;
            }

            var id = node["id"]?.ToString() ?? "";
            var name = node["name"]?.ToString() ?? "";
            var state = node["state"]?.ToString() ?? "";
            var downloaded = node["downloaded"]?.GetValue<long>() ?? 0;
            var total = node["total"]?.GetValue<long>() ?? 0;
            Console.WriteLine($"{id} [{state}] {name} ({TaskNaming.FormatBytes(downloaded)}/{TaskNaming.FormatBytes(total)})");
        }
    }

    private static async Task ShowTask(string[] args)
    {
        var id = RequireId(args);
        Console.WriteLine(Json.ToJson(await Get($"/tasks/{id}"), indented: true));
    }

    private static async Task Status()
    {
        var result = await Get("/tasks");
        var tasks = result["tasks"] as JsonArray ?? new JsonArray();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        foreach (var node in tasks)
        {
            if (node is null)
            {
                continue;
            }

            var state = node["state"]?.ToString() ?? "unknown";
            counts[state] = counts.GetValueOrDefault(state) + 1;
            total += node["total"]?.GetValue<long>() ?? 0;
        }

        JsonNode? ping = null;
        try
        {
            ping = await Get("/ping");
        }
        catch (CliException)
        {
            // 状态命令在应用未启动时仍给出可读信息。
        }

        Console.WriteLine($"app: {ping?["app"]?.ToString() ?? "Siphon"}");
        Console.WriteLine($"tasks: {tasks.Count}  total: {TaskNaming.FormatBytes(total)}");
        foreach (var key in counts.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            Console.WriteLine($"  {key}: {counts[key]}");
        }
    }

    private static async Task Action(string name, string[] args)
    {
        var id = RequireId(args);
        await Post($"/{name}", new JsonObject { ["id"] = id });
        Console.WriteLine("ok");
    }

    private static async Task Simple(string path)
    {
        await Post($"/{path}", new JsonObject());
        Console.WriteLine("ok");
    }

    private static async Task Priority(string[] args)
    {
        var id = RequireId(args);
        if (args.Length < 2 || !int.TryParse(args[1], out var priority))
        {
            throw new CliException(1, "missing priority");
        }

        await Post("/priority", new JsonObject { ["id"] = id, ["priority"] = priority });
        Console.WriteLine("ok");
    }

    private static async Task ConfigSet(string[] args)
    {
        var payload = new JsonObject();
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--global-concurrent" when i + 1 < args.Length && int.TryParse(args[++i], out var n):
                    payload["globalConcurrent"] = n;
                    break;
                case "--speed-limit" when i + 1 < args.Length:
                    payload["speedLimit"] = args[++i];
                    break;
                case "--dir" when i + 1 < args.Length:
                    payload["downloadDirectory"] = args[++i];
                    break;
                case "--conflict-policy" when i + 1 < args.Length:
                    payload["conflictPolicy"] = args[++i];
                    break;
                default:
                    throw new CliException(1, $"unknown option {args[i]}");
            }
        }

        if (payload.Count == 0)
        {
            throw new CliException(1, "nothing to set");
        }

        Console.WriteLine(Json.ToJson(await Post("/config", payload), indented: true));
    }

    private static async Task Queue(string action, string[] args)
    {
        var payload = new JsonObject { ["action"] = action };
        if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
        {
            payload["name"] = args[0];
        }

        await Post("/queue", payload);
        Console.WriteLine("ok");
    }

    private static async Task TorrentSelect(string[] args)
    {
        var id = RequireId(args);
        var indexes = args[1..].Select(a => int.TryParse(a, out var n) ? n : (int?)null).Where(n => n is not null)
            .Select(n => (int)n!).ToList();
        if (indexes.Count == 0)
        {
            throw new CliException(1, "missing file indexes");
        }

        var payload = new JsonObject
        {
            ["id"] = id,
            ["indexes"] = new JsonArray(indexes.Select(i => (JsonNode)i).ToArray())
        };
        await Post("/torrent/select", payload);
        Console.WriteLine("ok");
    }

    private static async Task TorrentRename(string[] args)
    {
        var id = RequireId(args);
        if (args.Length < 3 || !int.TryParse(args[1], out var index))
        {
            throw new CliException(1, "use torrent-rename <id> <index> <new-path>");
        }

        await Post("/torrent/rename", new JsonObject
        {
            ["id"] = id,
            ["index"] = index,
            ["newPath"] = args[2]
        });
        Console.WriteLine("ok");
    }

    private static async Task TorrentRecheck(string[] args)
    {
        var id = RequireId(args);
        await Post("/torrent/recheck", new JsonObject { ["id"] = id });
        Console.WriteLine("ok");
    }

    private static async Task TorrentSeed(string[] args)
    {
        var id = RequireId(args);
        var payload = new JsonObject { ["id"] = id };
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--seed-ratio" when i + 1 < args.Length:
                    payload["seedRatio"] = double.TryParse(args[++i], out var ratio) ? ratio : 0; break;
                case "--seed-minutes" when i + 1 < args.Length:
                    payload["seedMinutes"] = int.TryParse(args[++i], out var minutes) ? minutes : 0; break;
                case "--upload-limit" when i + 1 < args.Length:
                    payload["uploadBytesPerSec"] = long.TryParse(args[++i], out var limit) ? limit : 0; break;
            }
        }

        Console.WriteLine(Json.ToJson(await Post("/torrent/seeding", payload), indented: true));
    }

    private static async Task VideoInfo(string[] args)
    {
        if (args.Length == 0)
        {
            throw new CliException(1, "missing url");
        }

        var payload = new JsonObject { ["url"] = args[0] };
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--quality" && i + 1 < args.Length)
            {
                payload["quality"] = args[++i];
            }
        }

        Console.WriteLine(Json.ToJson(await Post("/video/info", payload), indented: true));
    }

    private static async Task GalleryAdd(string[] args)
    {
        if (args.Length == 0)
        {
            throw new CliException(1, "missing url");
        }

        var payload = new JsonObject { ["url"] = args[0], ["engine"] = "gallery-dl" };
        var rest = args[1..];
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--dir" when i + 1 < rest.Length: payload["dir"] = rest[++i]; break;
                case "--category" when i + 1 < rest.Length: payload["category"] = rest[++i]; break;
                case "--queue" when i + 1 < rest.Length: payload["queue"] = rest[++i]; break;
                case "--later": payload["later"] = true; break;
            }
        }

        var result = await Post("/add", payload);
        var id = result["id"]?.ToString();
        Console.WriteLine(string.IsNullOrEmpty(id) ? "ok: gallery task added" : $"ok: gallery task {id}");
    }

    private static async Task GalleryCheck(string[] args)
    {
        var local = args.Contains("--local");
        JsonNode result;
        if (local)
        {
            result = await FeatureRegistry.InvokeAsync("external-tools", new JsonObject());
        }
        else
        {
            result = await Post("/feature/external-tools", new JsonObject());
        }

        var tools = result["tools"];
        foreach (var name in new[] { "yt-dlp", "gallery-dl" })
        {
            var node = tools?[name];
            if (node is null)
            {
                Console.WriteLine($"{name}: unknown");
                continue;
            }

            var found = node["found"]?.GetValue<bool>() ?? false;
            if (!found)
            {
                Console.WriteLine($"{name}: not found ({node["error"]?.ToString() ?? "未安装"})");
                continue;
            }

            Console.WriteLine($"{name}: {node["path"]} [{node["source"]}] {node["version"]}");
        }
    }

    /// <summary>
    /// L7：headless 服务器模式。无 WinUI 依赖——在 CLI 进程内组装与主窗口相同的
    /// DownloadManager + 本地 REST/MCP/Click'n'Load 服务，供服务器与自动化场景常驻。
    /// </summary>
    private static async Task<int> Serve(string[] args)
    {
        var noMcp = args.Contains("--no-mcp");
        var noClickNLoad = args.Contains("--no-click-n-load");

        var manager = new DownloadManager();
        Console.WriteLine($"Siphon headless · 数据目录 {SiphonPaths.Root}");
        try
        {
            manager.Initialize();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"引擎初始化失败：{ex.Message}");
            return 3;
        }

        using var server = new LoopbackApiServer(manager);
        server.Start();

        using McpServer? mcp = noMcp ? null : new McpServer(manager);
        mcp?.Start();

        ClickNLoadServer? clickNLoad = null;
        if (!noClickNLoad && manager.Config.ClickNLoadEnabled)
        {
            clickNLoad = new ClickNLoadServer(manager);
            clickNLoad.Start();
        }

        Console.WriteLine($"本地接口 127.0.0.1:{server.Port} · MCP{(!noMcp ? "" : " 已禁用")}"
                          + (clickNLoad is not null ? " · Click'n'Load 9666" : ""));
        Console.WriteLine("Ctrl+C 退出（任务状态自动保存）。");

        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            exit.TrySetResult();
        };

        await exit.Task.ConfigureAwait(false);
        Console.WriteLine("正在退出…");
        await manager.DisposeAsync().ConfigureAwait(false);
        clickNLoad?.Dispose();
        return 0;
    }

    private static async Task Schema()
    {
        var result = await Get("/schema");
        Console.WriteLine(Json.ToJson(result, indented: true));
    }

    private static async Task PrintJson(string path)
    {
        Console.WriteLine(Json.ToJson(await Get(path), indented: true));
    }

    private static string RequireId(string[] args)
    {
        if (args.Length == 0 || string.IsNullOrWhiteSpace(args[0]))
        {
            throw new CliException(1, "missing task id");
        }

        return args[0];
    }

    private static Task<JsonNode> Get(string path) => Send(HttpMethod.Get, path, null);

    private static Task<JsonNode> Post(string path, JsonNode body) => Send(HttpMethod.Post, path, body);

    private static void ThemeImport(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            throw new CliException(1, "missing theme file");
        }

        var palette = CustomThemeStore.Import(args[0]);
        Console.WriteLine(Json.ToJson(palette, indented: true));
    }

    private static async Task Features(string[] args)
    {
        if (args.Length == 0 || args[0] == "--local")
        {
            foreach (var service in FeatureRegistry.All)
            {
                Console.WriteLine($"{service.Name,-24} {service.Description}");
            }

            Console.WriteLine($"共 {FeatureRegistry.All.Count} 项功能");
            return;
        }

        await PrintJson("/features");
    }

    private static async Task Feature(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            await Features(new[] { "--local" });
            return;
        }

        var local = args.Contains("--local");
        var name = args[0];
        var payload = ParseFeatureArgs(args.Where(a => a != "--local").Skip(1).ToArray());

        JsonNode result;
        if (local)
        {
            result = await FeatureRegistry.InvokeAsync(name, payload);
        }
        else
        {
            result = await Post($"/feature/{Uri.EscapeDataString(name)}", payload);
        }

        Console.WriteLine(Json.ToJson(result, indented: true));
        if (result["ok"]?.GetValue<bool>() == false)
        {
            throw new CliException(3, result["error"]?.ToString() ?? "feature failed");
        }
    }

    private static JsonObject ParseFeatureArgs(string[] args)
    {
        if (args.Length == 0)
        {
            return new JsonObject();
        }

        var joined = string.Join(' ', args).Trim();
        if (joined.StartsWith('{'))
        {
            return JsonNode.Parse(joined) as JsonObject
                   ?? throw new CliException(1, "feature json must be an object");
        }

        var payload = new JsonObject();
        foreach (var item in args)
        {
            var separator = item.IndexOf('=');
            if (separator <= 0)
            {
                throw new CliException(1, $"invalid argument: {item}（应使用 key=value 或 JSON 对象）");
            }

            var key = item[..separator];
            var value = item[(separator + 1)..];
            payload[key] = bool.TryParse(value, out var boolean) ? JsonValue.Create(boolean)
                : long.TryParse(value, out var number) ? JsonValue.Create(number)
                : JsonValue.Create(value);
        }

        return payload;
    }

    private static async Task<JsonNode> Send(HttpMethod method, string path, JsonNode? body)
    {
        using var request = new HttpRequestMessage(method, Endpoint + path);
        if (!string.IsNullOrEmpty(Token))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(Json.Options), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request);
        }
        catch (Exception)
        {
            throw new CliException(2, "cannot connect to Siphon. Is the app running?");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            if ((int)response.StatusCode == 401)
            {
                throw new CliException(4, "unauthorized. Set SIPHON_TOKEN or check the token file.");
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(text);
            }
            catch
            {
                throw new CliException(3, "invalid response");
            }

            if (!response.IsSuccessStatusCode)
            {
                var message = node?["error"]?.ToString() ?? node?["note"]?.ToString()
                              ?? $"HTTP {(int)response.StatusCode}";
                var code = node?["code"]?.ToString();
                throw new CliException(3, code is null ? message : $"{code}: {message}");
            }

            return node ?? new JsonObject();
        }
    }

    private sealed class CliException : Exception
    {
        public CliException(int exitCode, string message) : base(message)
        {
            ExitCode = exitCode;
        }

        public int ExitCode { get; }
    }
}