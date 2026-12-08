namespace Siphon.Windows.Interop;

/// <summary>
/// 启动请求：兼容 IDM 的单字母开关（/d /p /f /a /n /s /exit /startup）与 siphon:// 控制链接。
/// 与 macOS 版 AppDelegate 的解析规则保持一致，`/` 与 `-` 前缀等价。
/// </summary>
internal sealed class LaunchRequest
{
    public List<string> Urls { get; } = new();
    public List<string> TorrentFiles { get; } = new();
    public List<string> MetalinkFiles { get; } = new();

    public string? Directory { get; set; }
    public string? FileName { get; set; }

    /// <summary>/a：只加入列表，不立即开始。</summary>
    public bool AddOnly { get; set; }

    /// <summary>/n：静默启动，不显示主窗口。</summary>
    public bool Silent { get; set; }

    /// <summary>/s：启动主队列。</summary>
    public bool StartQueue { get; set; }

    /// <summary>/exit：任务完成后退出。</summary>
    public bool ExitAfter { get; set; }

    /// <summary>/startup：开机启动，静默进入托盘。</summary>
    public bool StartupHidden { get; set; }

    public bool ShowWindow { get; set; }
    public bool HideWindow { get; set; }
    public bool ShowOptions { get; set; }

    /// <summary>siphon://popup：只打开下载小窗，不把主窗口叫到前台。</summary>
    public bool ShowPopup { get; set; }

    public bool PauseAll { get; set; }
    public bool ResumeAll { get; set; }
    public bool Quit { get; set; }

    public bool HasActions =>
        Urls.Count > 0 || TorrentFiles.Count > 0 || MetalinkFiles.Count > 0 || StartQueue || ExitAfter || StartupHidden
        || ShowWindow || HideWindow || ShowOptions || ShowPopup || PauseAll || ResumeAll || Quit || Silent;

    public static LaunchRequest Parse(IReadOnlyList<string> args)
    {
        var request = new LaunchRequest();

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i] ?? "";
            if (token.Length == 0)
            {
                continue;
            }

            var lower = token.ToLowerInvariant();

            if (lower.StartsWith("siphon:", StringComparison.Ordinal))
            {
                ParseSiphonUri(token, request);
                continue;
            }

            switch (lower)
            {
                case "/d":
                case "-d":
                case "--url":
                    if (i + 1 < args.Count)
                    {
                        AddUrl(args[++i], request);
                    }

                    continue;
                case "/p":
                case "-p":
                case "--dir":
                    if (i + 1 < args.Count)
                    {
                        request.Directory = args[++i];
                    }

                    continue;
                case "/f":
                case "-f":
                case "--filename":
                    if (i + 1 < args.Count)
                    {
                        request.FileName = args[++i];
                    }

                    continue;
                case "/a":
                case "-a":
                    request.AddOnly = true;
                    continue;
                case "/n":
                case "-n":
                case "--silent":
                    request.Silent = true;
                    continue;
                case "/s":
                case "-s":
                    request.StartQueue = true;
                    continue;
                case "/exit":
                case "-exit":
                case "--exit":
                    request.ExitAfter = true;
                    continue;
                case "/startup":
                case "-startup":
                case "--startup":
                    request.StartupHidden = true;
                    continue;
            }

            // 裸 URL / magnet: / ed2k: / 种子文件路径。
            AddUrl(token, request);
        }

        return request;
    }

    private static void AddUrl(string token, LaunchRequest request)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        if (token.Contains("://", StringComparison.Ordinal)
            || token.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)
            || token.StartsWith("ed2k:", StringComparison.OrdinalIgnoreCase))
        {
            request.Urls.Add(token);
            return;
        }

        if (File.Exists(token))
        {
            var extension = Path.GetExtension(token);
            if (extension.Equals(".torrent", StringComparison.OrdinalIgnoreCase))
            {
                request.TorrentFiles.Add(token);
                return;
            }

            if (extension.Equals(".metalink", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".meta4", StringComparison.OrdinalIgnoreCase))
            {
                request.MetalinkFiles.Add(token);
                return;
            }
        }
    }

    private static void ParseSiphonUri(string uriText, LaunchRequest request)
    {
        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
        {
            request.ShowWindow = true;
            return;
        }

        var host = uri.Host.ToLowerInvariant();
        var query = ParseQuery(uri.Query);

        switch (host)
        {
            case "add":
                if (query.TryGetValue("url", out var url) && !string.IsNullOrWhiteSpace(url))
                {
                    request.Urls.Add(url);
                }

                if (query.TryGetValue("name", out var name) && !string.IsNullOrWhiteSpace(name))
                {
                    request.FileName = name;
                }

                if (query.TryGetValue("dir", out var dir) && !string.IsNullOrWhiteSpace(dir))
                {
                    request.Directory = dir;
                }

                break;
            case "pause":
                request.PauseAll = true;
                break;
            case "resume":
                request.ResumeAll = true;
                break;
            case "popup":
                request.ShowPopup = true;
                break;
            case "show":
                request.ShowWindow = true;
                break;
            case "hide":
                request.HideWindow = true;
                break;
            case "options":
            case "settings":
                request.ShowWindow = true;
                request.ShowOptions = true;
                break;
            case "quit":
            case "exit":
                request.Quit = true;
                break;
            default:
                request.ShowWindow = true;
                break;
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            if (index <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..index]);
            var value = Uri.UnescapeDataString(pair[(index + 1)..]);
            result[key] = value;
        }

        return result;
    }
}