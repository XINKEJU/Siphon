using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Siphon.Core;

/// <summary>H14 — RSS 订阅规则：源管理 + 标题正则 + 上限 + 轮询入队。</summary>
public sealed class RssFeed
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>标题正则；空表示全部条目。支持 (?&lt;ep&gt;\d+) 命名组提取集数（仅用于展示）。</summary>
    public string Pattern { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>单次检查最多入队的新条目数（防某次规则放宽后灌爆队列）。</summary>
    public int MaxPerCheck { get; set; } = 5;
    /// <summary>保存子目录；空时用 Name。</summary>
    public string Subdirectory { get; set; } = "";
    public DateTimeOffset LastCheckUtc { get; set; } = DateTimeOffset.MinValue;
    public string? LastError { get; set; }
    public int TotalAdded { get; set; }
    public HashSet<string> Seen { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>订阅源持久化（rss-feeds.json，原子写）。</summary>
public sealed class RssFeedStore
{
    private static readonly object Gate = new();
    private static readonly string Path = System.IO.Path.Combine(SiphonPaths.Root, "rss-feeds.json");
    private static List<RssFeed>? _cache;

    public static List<RssFeed> Load()
    {
        lock (Gate)
        {
            if (_cache is not null)
            {
                return _cache.Select(Clone).ToList();
            }

            try
            {
                if (File.Exists(Path))
                {
                    var json = JsonNode.Parse(File.ReadAllText(Path, Encoding.UTF8));
                    if (json?["feeds"] is JsonArray array)
                    {
                        _cache = array.OfType<JsonObject>()
                            .Select(node => new RssFeed
                            {
                                Id = node["id"]?.ToString() ?? Guid.NewGuid().ToString("N"),
                                Name = node["name"]?.ToString() ?? "",
                                Url = node["url"]?.ToString() ?? "",
                                Pattern = node["pattern"]?.ToString() ?? "",
                                Enabled = node["enabled"]?.GetValue<bool>() ?? true,
                                MaxPerCheck = node["maxPerCheck"]?.GetValue<int>() ?? 5,
                                Subdirectory = node["subdirectory"]?.ToString() ?? "",
                                LastCheckUtc = DateTimeOffset.TryParse(node["lastCheckUtc"]?.ToString(), out var utc)
                                    ? utc : DateTimeOffset.MinValue,
                                LastError = node["lastError"]?.ToString(),
                                TotalAdded = node["totalAdded"]?.GetValue<int>() ?? 0,
                                Seen = new HashSet<string>(
                                    (node["seen"] as JsonArray)?.Select(n => n?.ToString() ?? "") ?? [],
                                    StringComparer.Ordinal)
                            })
                            .ToList();
                    }
                }
            }
            catch
            {
                // 损坏文件视为空配置，下次保存覆盖。
            }

            _cache ??= [];
            return _cache.Select(Clone).ToList();
        }
    }

    public static void Save(IReadOnlyList<RssFeed> feeds)
    {
        lock (Gate)
        {
            var array = new JsonArray();
            foreach (var feed in feeds)
            {
                array.Add(new JsonObject
                {
                    ["id"] = feed.Id,
                    ["name"] = feed.Name,
                    ["url"] = feed.Url,
                    ["pattern"] = feed.Pattern,
                    ["enabled"] = feed.Enabled,
                    ["maxPerCheck"] = feed.MaxPerCheck,
                    ["subdirectory"] = feed.Subdirectory,
                    ["lastCheckUtc"] = feed.LastCheckUtc.ToString("O"),
                    ["lastError"] = feed.LastError,
                    ["totalAdded"] = feed.TotalAdded,
                    ["seen"] = new JsonArray(feed.Seen.Take(1000).Select(n => JsonValue.Create(n)).ToArray())
                });
            }

            var temp = Path + ".tmp";
            File.WriteAllText(temp, new JsonObject { ["feeds"] = array }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temp, Path, overwrite: true);
            _cache = feeds.Select(Clone).ToList();
        }
    }

    private static RssFeed Clone(RssFeed feed) => new()
    {
        Id = feed.Id,
        Name = feed.Name,
        Url = feed.Url,
        Pattern = feed.Pattern,
        Enabled = feed.Enabled,
        MaxPerCheck = feed.MaxPerCheck,
        Subdirectory = feed.Subdirectory,
        LastCheckUtc = feed.LastCheckUtc,
        LastError = feed.LastError,
        TotalAdded = feed.TotalAdded,
        Seen = new HashSet<string>(feed.Seen, StringComparer.Ordinal)
    };
}

/// <summary>RSS/Atom 解析与匹配（纯函数部分）。</summary>
public sealed record RssItem(string Title, string Link, string Key);

public static class RssParser
{
    /// <summary>解析 RSS 2.0 / Atom。优先 enclosure 与 magnet 链接。</summary>
    public static List<RssItem> Parse(string xml)
    {
        var items = new List<RssItem>();
        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(L10n.T("订阅源不是有效 XML：") + ex.Message);
        }

        // RSS 2.0：channel/item。
        foreach (var item in document.Descendants().Where(e => e.Name.LocalName == "item"))
        {
            var title = WebText(item.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value);
            var enclosure = item.Elements().FirstOrDefault(e => e.Name.LocalName == "enclosure")?
                .Attribute("url")?.Value;
            var link = WebText(item.Elements().FirstOrDefault(e => e.Name.LocalName == "link")?.Value);
            var guid = WebText(item.Elements().FirstOrDefault(e => e.Name.LocalName == "guid")?.Value);
            var url = PreferUrl(enclosure, link, title);
            if (string.IsNullOrEmpty(url))
            {
                continue;
            }

            items.Add(new RssItem(title ?? "", url, guid ?? url));
        }

        // Atom：feed/entry。
        foreach (var entry in document.Descendants().Where(e => e.Name.LocalName == "entry"))
        {
            var title = WebText(entry.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value);
            var link = entry.Elements().Where(e => e.Name.LocalName == "link")
                .Select(e => e.Attribute("href")?.Value)
                .FirstOrDefault(href => !string.IsNullOrWhiteSpace(href));
            var id = WebText(entry.Elements().FirstOrDefault(e => e.Name.LocalName == "id")?.Value);
            var url = PreferUrl(null, link, title);
            if (string.IsNullOrEmpty(url))
            {
                continue;
            }

            items.Add(new RssItem(title ?? "", url, id ?? url));
        }

        return items;
    }

    /// <summary>标题匹配。pattern 为空匹配全部；非法正则按字面量处理。</summary>
    public static bool Matches(string title, string pattern, out string? episode)
    {
        episode = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return true;
        }

        Match match;
        try
        {
            match = Regex.Match(title, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            return title.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }

        if (!match.Success)
        {
            return false;
        }

        episode = match.Groups["ep"].Success ? match.Groups["ep"].Value : null;
        return true;
    }

    private static string? PreferUrl(string? enclosure, string? link, string? title)
    {
        if (!string.IsNullOrWhiteSpace(enclosure))
        {
            return enclosure;
        }

        if (!string.IsNullOrWhiteSpace(link))
        {
            return link;
        }

        // 标题内嵌 magnet 时直接用（某些种子站标题即磁力）。
        return title?.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) == true ? title : null;
    }

    private static string? WebText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : System.Net.WebUtility.HtmlDecode(value).Trim();
}

/// <summary>轮询执行器：检查到期订阅源并入队。由 DownloadManager.AutomationTick 驱动。</summary>
public sealed class RssManager
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(15);

    private readonly DownloadManager _manager;
    private readonly Lazy<HttpClient> _http = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(20),
        DefaultRequestHeaders = { { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Siphon RSS" } }
    });

    public RssManager(DownloadManager manager)
    {
        _manager = manager;
    }

    /// <summary>检查全部启用的源（force 时忽略 15 分钟间隔）；返回 <para>新增</para>条目数。</summary>
    public async Task<int> CheckAllAsync(bool force, CancellationToken cancellationToken = default)
    {
        var feeds = RssFeedStore.Load();
        var added = 0;
        foreach (var feed in feeds)
        {
            if (!feed.Enabled || (!force && feed.LastCheckUtc != DateTimeOffset.MinValue &&
                    DateTimeOffset.UtcNow - feed.LastCheckUtc < PollInterval))
            {
                continue;
            }

            added += await CheckFeedAsync(feed, cancellationToken).ConfigureAwait(false);
        }

        return added;
    }

    public async Task<int> CheckFeedAsync(RssFeed feed, CancellationToken cancellationToken = default)
    {
        var feeds = RssFeedStore.Load();
        // 用存储里的实例替换调用方传入的对象，保证 LastError/Seen 等状态写回磁盘。
        var stored = feeds.FirstOrDefault(candidate => string.Equals(candidate.Id, feed.Id, StringComparison.Ordinal));
        var state = stored ?? feed;
        state.LastCheckUtc = DateTimeOffset.UtcNow;
        var accepted = 0;
        try
        {
            using var response = await _http.Value.GetAsync(feed.Url, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[1024 * 1024];
            var read = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            var xml = new string(buffer, 0, read);

            var items = RssParser.Parse(xml);
            var fresh = items.Where(item => !state.Seen.Contains(item.Key)).ToList();
            foreach (var item in fresh)
            {
                state.Seen.Add(item.Key);
                if (state.Seen.Count > 1000)
                {
                    state.Seen.Remove(state.Seen.First());
                }

                if (!RssParser.Matches(item.Title, state.Pattern, out _))
                {
                    continue;
                }

                if (accepted >= Math.Clamp(state.MaxPerCheck, 1, 50))
                {
                    continue;
                }

                var directory = SiphonPaths.NormalizePath(
                    System.IO.Path.Combine(_manager.Config.DownloadDirectory,
                        string.IsNullOrWhiteSpace(state.Subdirectory) ? state.Name : state.Subdirectory),
                    _manager.Config.DownloadDirectory);
                _manager.Add(item.Link, new AddOptions
                {
                    Name = string.IsNullOrWhiteSpace(item.Title) ? null : item.Title,
                    Directory = directory,
                    Note = "RSS:" + state.Name
                });
                accepted++;
            }

            state.LastError = null;
            state.TotalAdded += accepted;
            SiphonLog.Info(accepted > 0
                ? L10n.T("RSS「{0}」新增 {1} 个任务（共 {2} 条新条目）", state.Name, accepted, fresh.Count)
                : L10n.T("RSS「{0}」检查完成，无新匹配", state.Name));
        }
        catch (Exception ex)
        {
            state.LastError = ex.Message;
            SiphonLog.Warn(L10n.T("RSS「{0}」检查失败：{1}", state.Name, ex.Message));
        }

        RssFeedStore.Save(feeds);
        return accepted;
    }
}

/// <summary>RSS feature（CLI / REST）：rss action=list|add|remove|set|check。</summary>
public sealed class RssService : IFeatureService
{
    /// <summary>DownloadManager 构造时注入；CLI 直连时为 null（check 报错提示需要应用在跑）。</summary>
    public static Func<RssManager?> ManagerProvider { get; set; } = () => null;

    public string Name => "rss";
    public string Description => L10n.T("RSS 订阅规则：list/add/remove/set/check（标题正则 + 每次上限 + 子目录）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = FeatureResult.String(args, "action", "list");
        var feeds = RssFeedStore.Load();
        try
        {
            switch (action)
            {
                case "list":
                {
                    var array = new JsonArray();
                    foreach (var feed in feeds)
                    {
                        array.Add(new JsonObject
                        {
                            ["id"] = feed.Id,
                            ["name"] = feed.Name,
                            ["url"] = feed.Url,
                            ["pattern"] = feed.Pattern,
                            ["enabled"] = feed.Enabled,
                            ["maxPerCheck"] = feed.MaxPerCheck,
                            ["totalAdded"] = feed.TotalAdded,
                            ["lastCheckUtc"] = feed.LastCheckUtc == DateTimeOffset.MinValue
                                ? null : feed.LastCheckUtc.ToString("O"),
                            ["lastError"] = feed.LastError
                        });
                    }

                    return FeatureResult.Ok(node => node["feeds"] = array);
                }
                case "add":
                {
                    var name = FeatureResult.String(args, "name");
                    var url = FeatureResult.String(args, "url");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                    {
                        return FeatureResult.Fail(L10n.T("name 与 url 不能为空"));
                    }

                    feeds.Add(new RssFeed
                    {
                        Name = name,
                        Url = url,
                        Pattern = FeatureResult.String(args, "pattern"),
                        MaxPerCheck = FeatureResult.Int(args, "maxPerCheck", 5),
                        Subdirectory = FeatureResult.String(args, "subdirectory")
                    });
                    RssFeedStore.Save(feeds);
                    return FeatureResult.Ok();
                }
                case "remove":
                {
                    var id = FeatureResult.String(args, "id");
                    var removed = feeds.RemoveAll(feed => string.Equals(feed.Id, id, StringComparison.Ordinal)
                        || string.Equals(feed.Name, id, StringComparison.Ordinal)) > 0;
                    if (!removed)
                    {
                        return FeatureResult.Fail(L10n.T("没有找到订阅源：{0}", id));
                    }

                    RssFeedStore.Save(feeds);
                    return FeatureResult.Ok();
                }
                case "set":
                {
                    var id = FeatureResult.String(args, "id");
                    var feed = feeds.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal)
                        || string.Equals(candidate.Name, id, StringComparison.Ordinal));
                    if (feed is null)
                    {
                        return FeatureResult.Fail(L10n.T("没有找到订阅源：{0}", id));
                    }

                    if (args.ContainsKey("pattern"))
                    {
                        feed.Pattern = args["pattern"]?.ToString() ?? "";
                    }

                    if (args.ContainsKey("enabled"))
                    {
                        feed.Enabled = FeatureResult.Bool(args, "enabled", feed.Enabled);
                    }

                    if (args.ContainsKey("maxPerCheck"))
                    {
                        feed.MaxPerCheck = FeatureResult.Int(args, "maxPerCheck", feed.MaxPerCheck);
                    }

                    RssFeedStore.Save(feeds);
                    return FeatureResult.Ok();
                }
                case "check":
                {
                    var manager = ManagerProvider();
                    if (manager is null)
                    {
                        return FeatureResult.Fail(L10n.T("需要连接运行中的应用（rss 检查会真实入队）"));
                    }

                    var added = await manager.CheckAllAsync(
                        FeatureResult.Bool(args, "force", true), cancellationToken).ConfigureAwait(false);
                    return FeatureResult.Ok(node => node["added"] = added);
                }
                default:
                    return FeatureResult.Fail(L10n.T("未知 action：{0}（list / add / remove / set / check）", action));
            }
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
