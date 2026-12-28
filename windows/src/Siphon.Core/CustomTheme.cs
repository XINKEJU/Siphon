using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siphon.Core;

/// <summary>E3：导入后的自定义主题（role map / Base16 / pywal 统一归一化）。</summary>
public sealed record CustomThemePalette(
    string Name,
    string Format,
    string Source,
    string Background,
    string Accent,
    IReadOnlyDictionary<string, string> Roles);

/// <summary>
/// 自定义主题导入：接受三种输入，输出同一份归一化 role map 写入数据目录。
/// 1) role map JSON：{"background":"#151922","accent":"#38BDF8","roles":{...}}
/// 2) Base16：JSON {"palette":{"base00":...}} 或 YAML base00: '#...' 行
/// 3) pywal colors.json：{"special":{"background":...},"colors":{"color12":...}}
/// </summary>
public static class CustomThemeStore
{
    public const string Id = "custom";
    public static string FilePath => Path.Combine(SiphonPaths.Root, "custom-theme.json");

    private static readonly Dictionary<string, string> RoleAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["background"] = "SiphonSurfaceBrush",
        ["surface"] = "SiphonSurfaceBrush",
        ["surfacealt"] = "SiphonSurfaceAltBrush",
        ["alt"] = "SiphonSurfaceAltBrush",
        ["elevated"] = "SiphonElevatedBrush",
        ["border"] = "SiphonBorderBrush",
        ["divider"] = "SiphonDividerBrush",
        ["text"] = "SiphonTextPrimaryBrush",
        ["foreground"] = "SiphonTextPrimaryBrush",
        ["textprimary"] = "SiphonTextPrimaryBrush",
        ["textsecondary"] = "SiphonTextSecondaryBrush",
        ["texttertiary"] = "SiphonTextTertiaryBrush",
        ["accent"] = "SiphonAccentBrush",
        ["success"] = "SiphonSuccessBrush",
        ["warning"] = "SiphonWarningBrush",
        ["error"] = "SiphonErrorBrush",
        ["selection"] = "SiphonSelectionBrush",
        // E1：macOS 22 个 MDMRole 原名 → Windows Brush，导入 macOS 主题时零翻译。
        ["listbackground"] = "MDMRoleListBackgroundBrush",
        ["listrow"] = "MDMRoleListRowBrush",
        ["listrowalternate"] = "MDMRoleListRowAlternateBrush",
        ["listrowhot"] = "MDMRoleListRowHotBrush",
        ["selectionfocus"] = "MDMRoleSelectionFocusBrush",
        ["caption"] = "MDMRoleCaptionBrush",
        ["secondarytext"] = "MDMRoleSecondaryTextBrush",
        ["buttonhot"] = "MDMRoleButtonHotBrush",
        ["buttonpressed"] = "MDMRoleButtonPressedBrush",
        ["defaultbuttonborder"] = "MDMRoleDefaultButtonBorderBrush",
        ["meterfill"] = "MDMRoleMeterFillBrush",
        ["progressbar"] = "MDMRoleProgressBarBrush",
        ["tabpage"] = "MDMRoleTabPageBrush",
        ["groupline"] = "MDMRoleGroupLineBrush",
        ["fieldborder"] = "MDMRoleFieldBorderBrush",
        ["surfaceraised"] = "MDMRoleSurfaceRaisedBrush"
    };

    public static CustomThemePalette? Load()
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(FilePath));
            return node is JsonObject obj ? FromStored(obj) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Remove()
    {
        if (File.Exists(FilePath))
        {
            File.Delete(FilePath);
        }
    }

    public static CustomThemePalette Import(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new FileNotFoundException(L10n.T("主题文件不存在"), sourcePath);
        }

        var source = Path.GetFullPath(sourcePath);
        var text = File.ReadAllText(source);
        var palette = Parse(text, source);

        SiphonPaths.EnsureCreated();
        var stored = new JsonObject
        {
            ["name"] = palette.Name,
            ["format"] = palette.Format,
            ["source"] = palette.Source,
            ["background"] = palette.Background,
            ["accent"] = palette.Accent,
            ["roles"] = ToJson(palette.Roles)
        };

        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, stored.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, FilePath, overwrite: true);
        return palette;
    }

    public static CustomThemePalette Parse(string text, string source = "")
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FormatException(L10n.T("主题文件为空"));
        }

        JsonObject? obj = null;
        try
        {
            obj = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            // YAML/Base16 走下面的行解析。
        }

        if (obj is not null)
        {
            if (obj["special"] is JsonObject special && obj["colors"] is JsonObject colors)
            {
                return FromPywal(obj, special, colors, source);
            }

            if (obj["palette"] is JsonObject palette)
            {
                var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in palette)
                {
                    if (pair.Value is not null)
                    {
                        entries[pair.Key] = pair.Value.GetValue<string>();
                    }
                }

                return FromBase16(entries, obj["name"]?.GetValue<string>(), "base16-json", source);
            }

            return FromRoleMap(obj, source);
        }

        var yaml = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//"))
            {
                continue;
            }

            var colon = trimmed.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = trimmed[..colon].Trim().Trim('"', '\'');
            if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^base[0-9a-fA-F]{2}$"))
            {
                continue;
            }

            var value = trimmed[(colon + 1)..].Trim().Trim('"', '\'').Split('#') switch
            {
                var parts when parts.Length > 1 && parts[0].Length == 0 => "#" + parts[1],
                var parts => parts[0]
            };
            yaml[key] = value;
        }

        if (yaml.Count == 0)
        {
            throw new FormatException(L10n.T("无法识别的主题格式；支持 role map JSON、Base16（JSON/YAML）与 pywal colors.json"));
        }

        return FromBase16(yaml, null, "base16-yaml", source);
    }

    private static CustomThemePalette FromRoleMap(JsonObject obj, string source)
    {
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj["roles"] is JsonObject explicitRoles)
        {
            AddRoles(roles, explicitRoles);
        }

        AddRoles(roles, obj);

        if (!roles.TryGetValue("SiphonSurfaceBrush", out var background) ||
            !roles.TryGetValue("SiphonAccentBrush", out var accent))
        {
            throw new FormatException(L10n.T("role map 至少需要 background(surface) 与 accent 两个颜色"));
        }

        return new CustomThemePalette(
            obj["name"]?.GetValue<string>() ?? "Custom",
            "role-map",
            source,
            background,
            accent,
            roles);
    }

    private static CustomThemePalette FromBase16(IReadOnlyDictionary<string, string> p, string? name, string format, string source)
    {
        string? Get(params string[] keys)
        {
            foreach (var key in keys)
            {
                if (p.TryGetValue(key, out var value) && Normalize(value) is { } color)
                {
                    return color;
                }
            }

            return null;
        }

        var background = Get("base00") ?? throw new FormatException(L10n.T("Base16 缺少 base00 背景色"));
        var accent = Get("base0D", "base0d") ?? Get("base0C", "base0c") ?? background;
        var roles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SiphonSurfaceBrush"] = background,
            ["SiphonSurfaceAltBrush"] = Get("base01") ?? background,
            ["SiphonElevatedBrush"] = Get("base02") ?? background,
            ["SiphonBorderBrush"] = Get("base03") ?? background,
            ["SiphonDividerBrush"] = Get("base02") ?? background,
            ["SiphonTextPrimaryBrush"] = Get("base05") ?? "#F5F7FA",
            ["SiphonTextSecondaryBrush"] = Get("base04") ?? "#9BA6B8",
            ["SiphonTextTertiaryBrush"] = Get("base03") ?? "#6F7B8C",
            ["SiphonAccentBrush"] = accent,
            ["SiphonSuccessBrush"] = Get("base0B", "base0b") ?? "#34D399",
            ["SiphonWarningBrush"] = Get("base0A", "base0a") ?? "#FBBF24",
            ["SiphonErrorBrush"] = Get("base08") ?? "#F87171"
        };

        return new CustomThemePalette(name ?? "Base16", format, source, background, accent, roles);
    }

    private static CustomThemePalette FromPywal(JsonObject obj, JsonObject special, JsonObject colors, string source)
    {
        var background = ColorOf(special["background"]) ?? throw new FormatException(L10n.T("pywal 缺少 special.background"));
        var foreground = ColorOf(special["foreground"]) ?? "#F5F7FA";
        string? Color(string key) => colors[key] is JsonNode node ? ColorOf(node) : null;

        var accent = Color("color12") ?? Color("color4") ?? background;
        var roles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SiphonSurfaceBrush"] = background,
            ["SiphonSurfaceAltBrush"] = Color("color1") ?? background,
            ["SiphonElevatedBrush"] = Color("color2") ?? background,
            ["SiphonBorderBrush"] = Color("color3") ?? background,
            ["SiphonDividerBrush"] = Color("color2") ?? background,
            ["SiphonTextPrimaryBrush"] = foreground,
            ["SiphonTextSecondaryBrush"] = Color("color14") ?? foreground,
            ["SiphonTextTertiaryBrush"] = Color("color8") ?? foreground,
            ["SiphonAccentBrush"] = accent,
            ["SiphonSuccessBrush"] = Color("color10") ?? "#34D399",
            ["SiphonWarningBrush"] = Color("color11") ?? "#FBBF24",
            ["SiphonErrorBrush"] = Color("color9") ?? "#F87171"
        };

        return new CustomThemePalette("pywal", "pywal", source, background, accent, roles);
    }

    private static CustomThemePalette FromStored(JsonObject obj)
    {
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj["roles"] is JsonObject stored)
        {
            foreach (var pair in stored)
            {
                if (pair.Value is not null && Normalize(pair.Value.GetValue<string>()) is { } color)
                {
                    roles[pair.Key] = color;
                }
            }
        }

        return new CustomThemePalette(
            obj["name"]?.GetValue<string>() ?? "Custom",
            obj["format"]?.GetValue<string>() ?? "role-map",
            obj["source"]?.GetValue<string>() ?? "",
            Normalize(obj["background"]?.GetValue<string>() ?? "") ?? "#151922",
            Normalize(obj["accent"]?.GetValue<string>() ?? "") ?? "#38BDF8",
            roles);
    }

    private static void AddRoles(Dictionary<string, string> target, JsonObject obj)
    {
        foreach (var pair in obj)
        {
            if (pair.Value is null)
            {
                continue;
            }

            var color = pair.Value is JsonObject variant
                ? Normalize(variant["dark"]?.GetValue<string>() ?? variant["light"]?.GetValue<string>() ?? "")
                : ColorOf(pair.Value);
            if (color is null)
            {
                continue;
            }

            var key = RoleAliases.TryGetValue(pair.Key, out var alias) ? alias : pair.Key;
            if (key.StartsWith("Siphon", StringComparison.Ordinal) || RoleAliases.ContainsKey(pair.Key))
            {
                target[key] = color;
            }
        }
    }

    private static string? ColorOf(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => Normalize(obj["dark"]?.GetValue<string>() ?? obj["light"]?.GetValue<string>() ?? ""),
        _ => Normalize(node.GetValue<string>())
    };

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().Trim('"', '\'');
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 8 && trimmed.All(Uri.IsHexDigit))
        {
            // #AARRGGBB 中忽略 alpha，按不透明色处理。
            trimmed = trimmed[2..];
        }

        if (trimmed.Length != 6 || !trimmed.All(Uri.IsHexDigit))
        {
            return null;
        }

        return "#" + trimmed.ToUpperInvariant();
    }

    private static JsonObject ToJson(IReadOnlyDictionary<string, string> roles)
    {
        var obj = new JsonObject();
        foreach (var pair in roles)
        {
            obj[pair.Key] = pair.Value;
        }

        return obj;
    }
}
