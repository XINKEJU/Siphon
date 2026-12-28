using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>单个 TSV 语言目录的解析结果。</summary>
public sealed record LocaleCatalog(
    string Language,
    string Name,
    string Status,
    IReadOnlyDictionary<string, string> Entries);

/// <summary>
/// E6：与 macOS <c>MDMI18n</c> 对齐的 TSV 国际化层。
/// 查找顺序为请求语言 → 英文 → 键名；所有公开操作都不抛异常。
/// FlowDirection 使用 WPF/WinUI 枚举的底层值：LeftToRight = 0，RightToLeft = 1，
/// 避免 Core 层引用具体 UI 框架。
/// </summary>
public sealed class Localization
{
    private const string DefaultLanguage = "en";
    private const string LanguageFile = "localization.json";
    private const string EnvironmentDirectory = "SIPHON_I18N_DIR";

    /// <summary>
    /// 共享实例；服务与 UI 默认使用它。
    /// 用 Lazy 而不是静态初始化器：构造函数会用到下面的 Aliases / RtlCodes，
    /// 而静态字段按声明顺序初始化，直接 new 会让它们还是 null（TypeInitializationException）。
    /// </summary>
    public static Localization Shared => SharedLazy.Value;

    private static readonly Lazy<Localization> SharedLazy = new(() => new Localization());

    /// <summary>与 Swift <c>rtlLanguages</c> 一致。</summary>
    private static readonly HashSet<string> RtlCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "he", "fa", "ur", "ug", "ps", "sd", "yi"
    };

    /// <summary>BCP-47 / 常见别名到仓库内 TSV 代码；键使用下划线规范化形式。</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh_cn"] = "zh-Hans",
        ["zh_hans"] = "zh-Hans",
        ["zh_hans_cn"] = "zh-Hans",
        ["zh_sg"] = "zh-Hans",
        ["zh_tw"] = "zh-Hant",
        ["zh_hk"] = "zh-Hant",
        ["zh_mo"] = "zh-Hant",
        ["zh_hant"] = "zh-Hant",
        ["pt_pt"] = "pt-BR",
        ["in"] = "id",
        ["iw"] = "he",
        ["ji"] = "yi"
    };

    private readonly object _gate = new();
    private State _state;

    public Localization()
    {
        var loaded = LoadState();
        var saved = ReadSavedLanguage();
        // 没有显式保存过语言时跟随系统界面语言（与 macOS 一致），
        // 否则中文系统上会出现「界面是中文、分类名是英文」的割裂感。
        var preferred = string.IsNullOrWhiteSpace(saved) ? SystemLanguage() : saved;
        var current = ResolveLanguage(preferred, loaded);

        // 解析不到对应目录时退回英文，避免整屏显示 category.all 这类资源键名。
        if (!loaded.Catalogs.ContainsKey(current))
        {
            current = loaded.Catalogs.ContainsKey(DefaultLanguage) ? DefaultLanguage : current;
        }

        _state = new State(loaded.Catalogs, loaded.Languages, current);
    }

    /// <summary>系统界面语言（BCP-47），取不到时用英文。</summary>
    private static string SystemLanguage()
    {
        try
        {
            var name = System.Globalization.CultureInfo.CurrentUICulture.Name;
            return string.IsNullOrWhiteSpace(name) ? DefaultLanguage : name;
        }
        catch
        {
            return DefaultLanguage;
        }
    }

    /// <summary>当前语言代码（已解析为目录中的实际代码）。</summary>
    public string Current
    {
        get { lock (_gate) return _state.Current; }
    }

    /// <summary>全部语言代码，按 manifest.tsv 顺序（若有）排列。</summary>
    public IReadOnlyList<string> Languages
    {
        get { lock (_gate) return _state.Languages; }
    }

    /// <summary>全部语言目录，按 <see cref="Languages"/> 顺序排列。</summary>
    public IReadOnlyList<LocaleCatalog> Catalogs
        => OrderedCatalogs(Snapshot());

    /// <summary>当前语言是否为从右到左布局。</summary>
    public bool IsRtl => IsRtlLanguage(Current);

    /// <summary>0 = LeftToRight，1 = RightToLeft；可直接映射到 WPF/WinUI 的 FlowDirection。</summary>
    public int FlowDirection => IsRtl ? 1 : 0;

    /// <summary>字符串形式的 FlowDirection，便于 JSON / 跨平台绑定。</summary>
    public string FlowDirectionName => IsRtl ? "RightToLeft" : "LeftToRight";

    /// <summary>语言是否为 RTL；支持带地区/脚本后缀的 BCP-47 标签。</summary>
    public bool IsRtlLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return false;
        }

        if (RtlCodes.Contains(language.Trim()))
        {
            return true;
        }

        var parts = NormalizeTag(language).Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (var n = parts.Length - 1; n >= 1; n--)
        {
            if (RtlCodes.Contains(string.Join('_', parts.Take(n))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>把 BCP-47 标签解析为目录中的实际语言代码；无匹配时返回原标签。</summary>
    public string ResolveLanguage(string? language)
        => ResolveLanguage(language, Snapshot());

    /// <summary>
    /// 重新扫描候选目录并解析全部 TSV。单个文件失败会被跳过，不影响其它语言。
    /// </summary>
    public IReadOnlyList<LocaleCatalog> LoadCatalog()
    {
        var next = LoadState();
        lock (_gate)
        {
            next = new State(next.Catalogs, next.Languages, ResolveLanguage(_state.Current, next));
            _state = next;
            return OrderedCatalogs(next);
        }
    }

    /// <summary>语言或 RTL 方向发生变化；UI 订阅后刷新 FlowDirection 与文案。</summary>
    public event EventHandler? Changed;

    /// <summary>切换当前语言（仅内存）；持久化请调用 <see cref="SaveLanguage"/>。</summary>
    public void SetLanguage(string language)
    {
        try
        {
            var current = Snapshot();
            var resolved = ResolveLanguage(language, current);
            lock (_gate)
            {
                if (string.Equals(_state.Current, resolved, StringComparison.Ordinal))
                {
                    return;
                }

                _state = new State(current.Catalogs, current.Languages, resolved);
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 失败时保持原语言。
        }
    }

    /// <summary>把当前语言写入 SiphonPaths.Root/localization.json（独立于 config.json）。</summary>
    public void SaveLanguage()
    {
        try
        {
            var language = Current;
            Directory.CreateDirectory(SiphonPaths.Root);
            var path = Path.Combine(SiphonPaths.Root, LanguageFile);
            var temp = path + ".tmp";
            File.WriteAllText(
                temp,
                Json.ToJson(new { language }),
                new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // 持久化失败不影响运行期语言。
        }
    }

    /// <summary>查询当前语言的文案；未命中回退英文，英文也未命中返回键名。</summary>
    public string Get(string key, params object?[] args)
        => GetForLanguage(Current, key, args);

    /// <summary>查询指定语言的文案，查找规则与 <see cref="Get"/> 相同。</summary>
    public string GetForLanguage(string? language, string key, params object?[] args)
    {
        if (string.IsNullOrEmpty(key))
        {
            return key ?? string.Empty;
        }

        try
        {
            // 未命中时回退 key 本身；key 即中文原文模板，仍需做参数格式化，
            // 否则未翻译键会以 {0} 字面量出现在界面上。
            if (!TryGet(language, key, out var value))
            {
                value = key;
            }

            if (args is null || args.Length == 0)
            {
                return value;
            }

            return string.Format(CultureInfo.CurrentCulture, value, args);
        }
        catch
        {
            // 格式串损坏或参数不匹配时不抛，返回键名。
            return key;
        }
    }

    /// <summary>查找文案，返回值是否存在（含英文回退命中）。</summary>
    public bool TryGet(string key, out string value)
        => TryGet(null, key, out value);

    /// <summary>查找指定语言的文案，返回值是否存在（含英文回退命中）。</summary>
    public bool TryGet(string? language, string key, out string value)
    {
        value = key ?? string.Empty;
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        try
        {
            var state = Snapshot();
            var code = ResolveLanguage(language ?? state.Current, state);
            if (state.Catalogs.TryGetValue(code, out var catalog)
                && catalog.Entries.TryGetValue(key, out var found))
            {
                value = found;
                return true;
            }

            if (state.Catalogs.TryGetValue(DefaultLanguage, out var english)
                && english.Entries.TryGetValue(key, out var fallback))
            {
                value = fallback;
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>候选目录（按优先级）：环境变量覆盖、数据目录、程序目录、开发目录。</summary>
    public static IEnumerable<string> CandidateDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var overrideDir = Environment.GetEnvironmentVariable(EnvironmentDirectory);
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            foreach (var part in overrideDir.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var full = SafeFullPath(part.Trim());
                if (full is not null && seen.Add(full))
                {
                    yield return full;
                }
            }
        }

        var fixedDirs = new[]
        {
            Path.Combine(SiphonPaths.Root, "i18n"),
            Path.Combine(AppContext.BaseDirectory, "Resources", "i18n")
        };
        foreach (var dir in fixedDirs)
        {
            var full = SafeFullPath(dir);
            if (full is not null && seen.Add(full))
            {
                yield return full;
            }
        }

        // 开发时：从程序目录 / 当前目录向上回溯，找 <repo>/windows/Resources/i18n。
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var probe = SafeFullPath(start);
            for (var depth = 0; depth < 8 && probe is not null; depth++)
            {
                foreach (var relative in new[]
                         {
                             Path.Combine("windows", "Resources", "i18n"),
                             Path.Combine("Resources", "i18n")
                         })
                {
                    var full = SafeFullPath(Path.Combine(probe, relative));
                    if (full is not null && seen.Add(full))
                    {
                        yield return full;
                    }
                }

                var parent = Directory.GetParent(probe);
                probe = parent?.FullName;
            }
        }
    }

    private static string? SafeFullPath(string path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private State Snapshot()
    {
        lock (_gate)
        {
            return _state;
        }
    }

    private static IReadOnlyList<LocaleCatalog> OrderedCatalogs(State state)
    {
        var result = new List<LocaleCatalog>(state.Languages.Count);
        foreach (var code in state.Languages)
        {
            if (state.Catalogs.TryGetValue(code, out var catalog))
            {
                result.Add(catalog);
            }
        }

        return result;
    }

    private static State LoadState()
    {
        var catalogs = new Dictionary<string, LocaleCatalog>(StringComparer.OrdinalIgnoreCase);
        var manifestOrder = ReadManifestOrder();

        try
        {
            foreach (var dir in CandidateDirectories())
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(dir, "*.tsv", SearchOption.TopDirectoryOnly)
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (name.Equals("manifest", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        var catalog = ParseCatalog(file, name);
                        // 先命中的目录优先（便于 SIPHON_I18N_DIR 覆盖）。
                        if (catalog is not null && !catalogs.ContainsKey(catalog.Language))
                        {
                            catalogs[catalog.Language] = catalog;
                        }
                    }
                    catch
                    {
                        // 单个 TSV 损坏不影响其它语言。
                    }
                }
            }
        }
        catch
        {
            // 目录枚举失败时返回已解析的部分。
        }

        var languages = new List<string>();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in manifestOrder.Concat(
                     catalogs.Keys.OrderBy(c => c, StringComparer.OrdinalIgnoreCase)))
        {
            if (catalogs.TryGetValue(code, out var catalog) && added.Add(catalog.Language))
            {
                languages.Add(catalog.Language);
            }
        }

        return new State(catalogs, languages, DefaultLanguage);
    }

    private static LocaleCatalog? ParseCatalog(string path, string fallbackCode)
    {
        var language = fallbackCode;
        var name = fallbackCode;
        var status = string.Empty;
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.TrimStart().StartsWith('#'))
            {
                ParseHeader(line.TrimStart()[1..], ref language, ref name, ref status);
                continue;
            }

            var fields = SplitTsvFields(line);
            if (fields.Count < 2)
            {
                continue;
            }

            var key = fields[0].Trim();
            if (key.Length > 0)
            {
                entries[key] = fields[1];
            }
        }

        return entries.Count == 0 ? null : new LocaleCatalog(language, name, status, entries);
    }

    private static void ParseHeader(string comment, ref string language, ref string name, ref string status)
    {
        var separator = comment.IndexOf('=');
        if (separator < 0)
        {
            return;
        }

        var key = comment[..separator].Trim();
        var value = Unquote(comment[(separator + 1)..].Trim());
        if (key.Equals("language", StringComparison.OrdinalIgnoreCase))
        {
            language = value;
        }
        else if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
        {
            name = value;
        }
        else if (key.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            status = value;
        }
    }

    /// <summary>按制表符切分，支持双引号包裹的字段（含制表符与逃逸双引号）。</summary>
    private static List<string> SplitTsvFields(string line)
    {
        var fields = new List<string>();
        var buffer = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    buffer.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (c == '\t' && !quoted)
            {
                fields.Add(buffer.ToString());
                buffer.Clear();
            }
            else
            {
                buffer.Append(c);
            }
        }

        fields.Add(buffer.ToString());
        return fields;
    }

    private static string Unquote(string value)
        => value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : value;

    private static List<string> ReadManifestOrder()
    {
        var result = new List<string>();
        try
        {
            foreach (var dir in CandidateDirectories())
            {
                var path = Path.Combine(dir, "manifest.tsv");
                if (!File.Exists(path))
                {
                    continue;
                }

                foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    var line = raw.TrimStart('\uFEFF');
                    if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
                    {
                        continue;
                    }

                    var fields = SplitTsvFields(line);
                    var code = fields.Count > 0 ? fields[0].Trim() : string.Empty;
                    if (code.Length == 0 || code.Equals("code", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    result.Add(code);
                }

                break;
            }
        }
        catch
        {
            // manifest 只影响排序，失败时按代码名排序。
        }

        return result;
    }

    private static string NormalizeTag(string tag)
    {
        var buffer = new StringBuilder(tag.Trim().Length);
        foreach (var c in tag.Trim())
        {
            buffer.Append(c is '-' or ' ' ? '_' : c);
        }

        return buffer.ToString().Trim('_');
    }

    private string ResolveLanguage(string? language, State state)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return state.Current;
        }

        string? Match(string candidate)
            => state.Catalogs.TryGetValue(candidate, out var catalog) ? catalog.Language : null;

        var raw = language.Trim();
        var exact = Match(raw);
        if (exact is not null)
        {
            return exact;
        }

        var canonical = NormalizeTag(raw);
        var match = Match(canonical);
        if (match is not null)
        {
            return match;
        }

        if (Aliases.TryGetValue(canonical, out var alias))
        {
            match = Match(alias);
            if (match is not null)
            {
                return match;
            }
        }

        var parts = canonical.Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (var n = parts.Length - 1; n >= 1; n--)
        {
            var prefix = string.Join('_', parts.Take(n));
            match = Match(prefix);
            if (match is not null)
            {
                return match;
            }

            if (Aliases.TryGetValue(prefix, out alias))
            {
                match = Match(alias);
                if (match is not null)
                {
                    return match;
                }
            }
        }

        return raw;
    }

    private static string? ReadSavedLanguage()
    {
        try
        {
            var path = Path.Combine(SiphonPaths.Root, LanguageFile);
            if (!File.Exists(path))
            {
                return null;
            }

            var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            return node is JsonObject obj
                   && obj.TryGetPropertyValue("language", out var value)
                   && value is not null
                ? value.GetValue<string>()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private sealed class State(
        Dictionary<string, LocaleCatalog> catalogs,
        List<string> languages,
        string current)
    {
        public Dictionary<string, LocaleCatalog> Catalogs { get; } = catalogs;
        public List<string> Languages { get; } = languages;
        public string Current { get; } = current;
    }
}

// MARK: - IFeatureService 服务

public sealed class LocaleListService : IFeatureService
{
    public string Name => "locale-list";
    public string Description => L10n.T("列出所有 TSV 语言目录（code / name / status / rtl）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var localization = Localization.Shared;
            var languages = new JsonArray();
            foreach (var catalog in localization.Catalogs)
            {
                languages.Add(new JsonObject
                {
                    ["code"] = catalog.Language,
                    ["name"] = catalog.Name,
                    ["status"] = catalog.Status,
                    ["rtl"] = localization.IsRtlLanguage(catalog.Language)
                });
            }

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["languages"] = languages;
                node["count"] = languages.Count;
                node["current"] = localization.Current;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

public sealed class LocaleTranslateService : IFeatureService
{
    public string Name => "locale-translate";
    public string Description => L10n.T("按语言查询文案，缺失键回退英文再回退键名");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var key = FeatureResult.String(args, "key");
            if (string.IsNullOrWhiteSpace(key))
            {
                return Task.FromResult(FeatureResult.Fail(L10n.T("缺少参数 key"), "MissingKey"));
            }

            var localization = Localization.Shared;
            var requested = FeatureResult.String(args, "language");
            var language = string.IsNullOrWhiteSpace(requested)
                ? localization.Current
                : localization.ResolveLanguage(requested);
            var formatArgs = ExtractArgs(args);
            var found = localization.TryGet(language, key, out _);
            var value = localization.GetForLanguage(language, key, formatArgs);

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["value"] = value;
                node["language"] = language;
                node["found"] = found;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }

    private static object[] ExtractArgs(JsonObject args)
    {
        if (!args.TryGetPropertyValue("args", out var node) || node is null)
        {
            return Array.Empty<object>();
        }

        if (node is JsonArray array)
        {
            var result = new object[array.Count];
            for (var i = 0; i < array.Count; i++)
            {
                result[i] = ToObject(array[i]);
            }

            return result;
        }

        return new[] { ToObject(node) };
    }

    private static object ToObject(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            try
            {
                if (value.TryGetValue<string>(out var text))
                {
                    return text;
                }

                if (value.TryGetValue<bool>(out var boolean))
                {
                    return boolean;
                }

                if (value.TryGetValue<long>(out var integer))
                {
                    return integer;
                }

                if (value.TryGetValue<double>(out var number))
                {
                    return number;
                }
            }
            catch
            {
                // 退回 JSON 文本表示。
            }
        }

        try
        {
            return node?.ToJsonString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

public sealed class LocaleSetService : IFeatureService
{
    public string Name => "locale-set";
    public string Description => L10n.T("切换当前界面语言并持久化到 localization.json");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var language = FeatureResult.String(args, "language");
            if (string.IsNullOrWhiteSpace(language))
            {
                return Task.FromResult(FeatureResult.Fail(L10n.T("缺少参数 language"), "MissingLanguage"));
            }

            var localization = Localization.Shared;
            localization.SetLanguage(language);
            localization.SaveLanguage();

            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["current"] = localization.Current;
                node["rtl"] = localization.IsRtl;
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}
