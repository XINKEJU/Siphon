using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Siphon.Core;

/// <summary>
/// G10：站点解析包清单（windows/features/&lt;pack&gt;/manifest.json）。
/// 约定每个 pack 独立成目录，声明覆盖的域名、首选引擎与 yt-dlp 选项；
/// 不做插件市场（ADR 0043 后置），只做可目录化扩展的站点解析包。
/// </summary>
public sealed record SitePackManifest(
    string Name,
    string Version,
    IReadOnlyList<string> Domains,
    string? Engine = null,
    string? YtDlpOptionsJson = null,
    string? Category = null,
    string? Description = null,
    string? Path = null)
{
    /// <summary>域名后缀匹配；"bilibili.com" 同时命中 www.bilibili.com 与 m.bilibili.com。</summary>
    public bool Matches(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        return Domains.Any(domain =>
        {
            var d = domain.Trim().TrimStart('.').ToLowerInvariant();
            return d.Length > 0 && (host == d || host.EndsWith("." + d, StringComparison.Ordinal));
        });
    }
}

/// <summary>
/// G10：站点解析包注册表。启动时从 features 目录（安装目录或开发树）加载，
/// 加载失败的包被跳过而不影响其它包；内置快照在没有外部包时兜底。
/// </summary>
public sealed class SitePackRegistry
{
    private readonly List<SitePackManifest> _packs = new();
    private readonly object _gate = new();

    public static SitePackRegistry Shared { get; } = new();

    public IReadOnlyList<SitePackManifest> Packs
    {
        get { lock (_gate) { return _packs.ToArray(); } }
    }

    public SitePackRegistry() => Reload();

    /// <summary>扫描 features 目录并重建注册表；返回加载到的包。</summary>
    public IReadOnlyList<SitePackManifest> Reload(string? directory = null)
    {
        var dir = ResolveDirectory(directory);
        var loaded = new List<SitePackManifest>();
        if (Directory.Exists(dir))
        {
            foreach (var manifestPath in Directory.EnumerateFiles(dir, "manifest.json", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var pack = Parse(File.ReadAllText(manifestPath), Path.GetDirectoryName(manifestPath));
                    if (pack is not null)
                    {
                        loaded.Add(pack);
                    }
                }
                catch (Exception ex)
                {
                    SiphonLog.Warn(L10n.T("站点解析包 {0} 加载失败：{1}", manifestPath, ex.Message));
                }
            }
        }

        // 更具体的域名优先（b23.tv / bilibili.com 的排序不影响后缀匹配，但便于展示）。
        loaded.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        lock (_gate)
        {
            _packs.Clear();
            _packs.AddRange(loaded);
        }

        return loaded.AsReadOnly();
    }

    /// <summary>按 URL 找命中的第一个 pack（最具体域名优先）。</summary>
    public SitePackManifest? Match(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        lock (_gate)
        {
            return _packs.Where(p => p.Matches(source))
                .OrderByDescending(p => p.Domains.Max(d => d.Length))
                .FirstOrDefault();
        }
    }

    /// <summary>把命中的包设定应用到新建任务：只补空缺，不覆盖用户显式选项。</summary>
    public static bool Apply(DownloadTask task, SitePackManifest? pack)
    {
        if (pack is null)
        {
            return false;
        }

        var changed = false;
        if (task.PreferredEngine is null && !string.IsNullOrWhiteSpace(pack.Engine))
        {
            task.PreferredEngine = pack.Engine.Trim();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(task.YtDlpOptions) && !string.IsNullOrWhiteSpace(pack.YtDlpOptionsJson))
        {
            task.YtDlpOptions = pack.YtDlpOptionsJson.Trim();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(task.Category) && !string.IsNullOrWhiteSpace(pack.Category))
        {
            task.Category = pack.Category.Trim();
            changed = true;
        }

        return changed;
    }

    /// <summary>解析 manifest.json；缺字段时按约定给默认值。</summary>
    public static SitePackManifest? Parse(string json, string? path = null)
    {
        var node = JsonNode.Parse(json) as JsonObject;
        if (node is null)
        {
            return null;
        }

        var name = Value(node, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var domains = new List<string>();
        if (node["domains"] is JsonArray array)
        {
            foreach (var item in array)
            {
                var text = item?.GetValue<string>()?.Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    domains.Add(text);
                }
            }
        }

        if (domains.Count == 0)
        {
            return null;
        }

        var options = node["ytDlpOptions"];
        return new SitePackManifest(
            name.Trim(),
            Value(node, "version") ?? "1.0",
            domains,
            Value(node, "engine"),
            options is null ? null : options.ToJsonString(),
            Value(node, "category"),
            Value(node, "description"),
            path);
    }

    private static string? Value(JsonObject node, string key)
        => node.TryGetPropertyValue(key, out var value) && value is not null
            ? value.GetValue<string>()
            : null;

    /// <summary>安装目录下 features/，开发树里 windows/features/。</summary>
    public static string ResolveDirectory(string? explicitDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            return Environment.ExpandEnvironmentVariables(explicitDir.Trim());
        }

        var baseDir = Path.Combine(AppContext.BaseDirectory, "features");
        if (Directory.Exists(baseDir))
        {
            return baseDir;
        }

        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "windows", "features");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            var direct = Path.Combine(current.FullName, "features");
            if (Directory.Exists(direct) && File.Exists(Path.Combine(direct, "bilibili", "manifest.json")))
            {
                return direct;
            }

            current = current.Parent;
        }

        return baseDir;
    }
}

/// <summary>feature site-packs：列出/重载/匹配站点解析包，供 CLI 与 REST 使用。</summary>
public sealed class SitePacksService : IFeatureService
{
    public string Name => "site-packs";
    public string Description => L10n.T("G10：列出、重载或匹配站点解析包（windows/features/ 目录约定）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var action = (FeatureResult.String(args, "action") ?? "list").Trim().ToLowerInvariant();
        var registry = SitePackRegistry.Shared;
        if (action == "reload")
        {
            registry.Reload(FeatureResult.String(args, "directory"));
        }

        var array = new JsonArray();
        foreach (var pack in registry.Packs)
        {
            array.Add(new JsonObject
            {
                ["name"] = pack.Name,
                ["version"] = pack.Version,
                ["domains"] = new JsonArray(pack.Domains.Select(d => (JsonNode)d).ToArray()),
                ["engine"] = pack.Engine,
                ["category"] = pack.Category,
                ["description"] = pack.Description
            });
        }

        var result = new JsonObject
        {
            ["ok"] = true,
            ["directory"] = SitePackRegistry.ResolveDirectory(),
            ["packs"] = array
        };
        if (action == "match")
        {
            var url = FeatureResult.String(args, "url") ?? "";
            var hit = registry.Match(url);
            result["match"] = hit?.Name;
        }

        return Task.FromResult(result);
    }
}
