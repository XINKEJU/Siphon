using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>m3u/m3u8、pls、xspf 播放列表导入。</summary>
public sealed record PlaylistEntry(string Url, string? Name, double? Duration);


public static class PlaylistImporter
{
    public static IReadOnlyList<PlaylistEntry> Parse(string content, string? fileName = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<PlaylistEntry>();
        }

        var text = content.Trim();
        if (text.StartsWith("[playlist]", StringComparison.OrdinalIgnoreCase))
        {
            return ParsePls(text);
        }

        if (text.StartsWith('<'))
        {
            return ParseXspf(text);
        }

        if (text.StartsWith('[') || text.StartsWith('{'))
        {
            return ParseJson(text);
        }

        return ParseM3u(content, fileName);
    }

    private static IReadOnlyList<PlaylistEntry> ParseM3u(string content, string? baseName)
    {
        var entries = new List<PlaylistEntry>();
        string? pendingName = null;
        double? pendingDuration = null;

        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                var comma = line.IndexOf(',');
                var info = comma >= 0 ? line[8..comma] : line[8..];
                if (double.TryParse(info, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration))
                {
                    pendingDuration = duration;
                }

                pendingName = comma >= 0 && comma + 1 < line.Length ? line[(comma + 1)..].Trim() : null;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            if (Uri.TryCreate(line, UriKind.Absolute, out var absolute))
            {
                entries.Add(new PlaylistEntry(absolute.AbsoluteUri, pendingName, pendingDuration));
            }
            else if (!string.IsNullOrWhiteSpace(baseName) && Uri.TryCreate(baseName, UriKind.Absolute, out var baseUri)
                     && Uri.TryCreate(baseUri, line, out var relative))
            {
                entries.Add(new PlaylistEntry(relative.AbsoluteUri, pendingName, pendingDuration));
            }

            pendingName = null;
            pendingDuration = null;
        }

        return entries;
    }

    private static IReadOnlyList<PlaylistEntry> ParsePls(string text)
    {
        var files = new Dictionary<int, string>();
        var titles = new Dictionary<int, string>();
        var lengths = new Dictionary<int, double>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim().ToLowerInvariant();
            var value = line[(separator + 1)..].Trim();
            if (key.StartsWith("file", StringComparison.Ordinal) && int.TryParse(key[4..], out var fileIndex))
            {
                files[fileIndex] = value;
            }
            else if (key.StartsWith("title", StringComparison.Ordinal) && int.TryParse(key[5..], out var titleIndex))
            {
                titles[titleIndex] = value;
            }
            else if (key.StartsWith("length", StringComparison.Ordinal) && int.TryParse(key[6..], out var lengthIndex)
                     && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var length))
            {
                lengths[lengthIndex] = length;
            }
        }

        return files.Keys.OrderBy(k => k)
            .Where(k => Uri.TryCreate(files[k], UriKind.Absolute, out _))
            .Select(k => new PlaylistEntry(files[k], titles.GetValueOrDefault(k), lengths.GetValueOrDefault(k, -1) >= 0 ? lengths.GetValueOrDefault(k) : null))
            .ToArray();
    }

    private static IReadOnlyList<PlaylistEntry> ParseXspf(string text)
    {
        var document = XDocument.Parse(text);
        var entries = new List<PlaylistEntry>();
        foreach (var track in document.Descendants().Where(e => e.Name.LocalName == "track"))
        {
            var location = track.Descendants().FirstOrDefault(e => e.Name.LocalName == "location")?.Value.Trim();
            if (string.IsNullOrEmpty(location) || !Uri.TryCreate(location, UriKind.Absolute, out _))
            {
                continue;
            }

            var title = track.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value.Trim();
            var durationText = track.Descendants().FirstOrDefault(e => e.Name.LocalName == "duration")?.Value.Trim();
            double? duration = null;
            if (double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var milliseconds))
            {
                duration = milliseconds / 1000d;
            }

            entries.Add(new PlaylistEntry(location, string.IsNullOrEmpty(title) ? null : title, duration));
        }

        if (entries.Count == 0)
        {
            // ASX / WPL 兜底。
            foreach (var element in document.Descendants())
            {
                string? url = null;
                if (element.Name.LocalName == "ref") url = element.Attribute("href")?.Value;
                else if (element.Name.LocalName == "media") url = element.Attribute("src")?.Value;
                if (!string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out _))
                {
                    entries.Add(new PlaylistEntry(url, null, null));
                }
            }
        }

        return entries;
    }

    private static IReadOnlyList<PlaylistEntry> ParseJson(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            var urls = new List<string>();
            if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (item is JsonValue value && value.TryGetValue<string>(out var url)) urls.Add(url);
                    else if (item is JsonObject obj && obj["url"] is JsonValue nested && nested.TryGetValue<string>(out var nestedUrl)) urls.Add(nestedUrl);
                }
            }
            else if (node is JsonObject root && root["urls"] is JsonArray list)
            {
                foreach (var item in list)
                {
                    if (item is JsonValue value && value.TryGetValue<string>(out var url)) urls.Add(url);
                }
            }

            return urls.Where(url => Uri.TryCreate(url, UriKind.Absolute, out _))
                .Select(url => new PlaylistEntry(url, null, null)).ToArray();
        }
        catch (JsonException)
        {
            return Array.Empty<PlaylistEntry>();
        }
    }
}

/// <summary>ipfs://CID/path 与 ipns://name/path 到可配置网关的解析。</summary>


public sealed class PlaylistParseService : IFeatureService
{
    public string Name => "playlist-parse";
    public string Description => L10n.T("解析 m3u/m3u8、pls、xspf 播放列表为条目列表");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var path = FeatureResult.String(args, "path");
            var fileName = FeatureResult.String(args, "fileName");
            string content;
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (!File.Exists(path))
                {
                    return Task.FromResult(FeatureResult.Fail(L10n.T("播放列表文件不存在")));
                }

                content = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = Path.GetFileName(path);
                }
            }
            else
            {
                content = FeatureResult.String(args, "content");
            }

            var entries = PlaylistImporter.Parse(content, fileName);
            var array = new JsonArray();
            foreach (var entry in entries)
            {
                array.Add(new JsonObject
                {
                    ["url"] = entry.Url,
                    ["name"] = entry.Name,
                    ["duration"] = entry.Duration.HasValue ? JsonValue.Create(entry.Duration.Value) : null
                });
            }

            return Task.FromResult(FeatureResult.Ok(node => node["entries"] = array));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

