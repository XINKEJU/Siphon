using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Siphon.Core;

/// <summary>
/// HTTP 资源强校验器（借鉴 gopeed <c>fetcher.go / extractIfRangeValidator</c> 与
/// HyperDM <c>chunk_manager.ProgressState.matches_remote</c>）。
///
/// 断点续传最大的隐患不是「连不上」，而是「URL 没变但服务端换了文件」：旧 part 的前 N 字节
/// 属于 A 版本，新请求从第 N 字节返回 B 版本，拼出来的文件静默损坏且校验和恰好可能对不上
/// 却为时已晚。RFC 7233 的 If-Range 正是为此设计 —— 只有强 ETag（或足够旧的
/// Last-Modified）匹配时服务端才允许返回 206。
/// </summary>
public sealed record ResumeValidator(string Value, string Kind, string? ETag, string? LastModified)
{
    public bool IsStrongETag => string.Equals(Kind, "etag", StringComparison.Ordinal);

    public static ResumeValidator? From(string? value, string? kind, string? etag, string? lastModified)
        => string.IsNullOrWhiteSpace(value)
            ? null
            : new ResumeValidator(value, kind ?? "etag", etag, lastModified);
}

/// <summary>续传决策：可以接着下 / 必须从头下 / 服务端无校验信息、沿用旧的长度续传。</summary>
public enum ResumeDecision
{
    Resume,
    Restart,
    Unverifiable
}

public static class ResumeValidation
{
    /// <summary>
    /// RFC 7232 强 ETag：以引号包裹，内部只允许 0x21、0x23–0x7E 或 ≥0x80 的字符。
    /// 弱 ETag（W/"…"）与畸形值一律拒绝；gopeed 的关键细节是「弱 ETag 存在时不能回退到
    /// Last-Modified」，否则会把一个本不安全的日期校验当成强校验。
    /// </summary>
    public static bool IsStrongETag(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 2 || value[0] != '"' || value[^1] != '"')
        {
            return false;
        }

        for (var i = 1; i < value.Length - 1; i++)
        {
            var b = value[i];
            if (b == 0x21 || (b >= 0x23 && b <= 0x7e) || b >= 0x80)
            {
                continue;
            }

            return false;
        }

        return true;
    }

    /// <summary>从响应头提取可用于 If-Range 的强校验器。</summary>
    public static ResumeValidator? Extract(HttpResponseMessage response)
        => Extract(Header(response, "ETag"), Header(response, "Last-Modified"), Header(response, "Date"));

    /// <summary>
    /// 纯函数版本，便于测试。优先级：强 ETag &gt; Last-Modified（要求同时有 Date 且
    /// Date − Last-Modified ≥ 1 秒，避免服务端把「刚刚」当成过期时间导致永远误判）。
    /// </summary>
    public static ResumeValidator? Extract(string? etag, string? lastModified, string? date)
    {
        var tag = etag?.Trim();
        if (!string.IsNullOrEmpty(tag))
        {
            return IsStrongETag(tag)
                ? new ResumeValidator(tag, "etag", tag, null)
                : null;
        }

        var modified = lastModified?.Trim();
        var responded = date?.Trim();
        if (string.IsNullOrEmpty(modified) || string.IsNullOrEmpty(responded))
        {
            return null;
        }

        if (!TryParseHttpDate(modified!, out var modifiedAt) ||
            !TryParseHttpDate(responded!, out var respondedAt) ||
            (respondedAt - modifiedAt).TotalSeconds < 1)
        {
            return null;
        }

        return new ResumeValidator(modified!, "last-modified", null, modified);
    }

    /// <summary>
    /// 判断已有 part 能否续传。即使服务端忽略 If-Range 仍返回 206，也会比对响应里的
    /// ETag/Last-Modified，不一致时强制 Restart，避免拼出混合版本的文件。
    /// </summary>
    public static ResumeDecision Decide(ResumeValidator? saved, HttpResponseMessage response, bool hasPartialFile)
    {
        if (!hasPartialFile)
        {
            return ResumeDecision.Restart;
        }

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return ResumeDecision.Restart;
        }

        var current = Extract(response);
        if (saved is null && current is null)
        {
            // 双方都没有校验信息：保持旧行为（按已下载长度续传），不制造回归。
            return ResumeDecision.Unverifiable;
        }

        if (saved is null || current is null ||
            !string.Equals(saved.Value, current.Value, StringComparison.Ordinal))
        {
            return ResumeDecision.Restart;
        }

        return ResumeDecision.Resume;
    }

    /// <summary>给续传请求加上 If-Range；无校验器时不动请求。</summary>
    public static void ApplyIfRange(HttpRequestMessage request, ResumeValidator? validator)
    {
        if (validator is not null && !request.Headers.Contains("If-Range"))
        {
            request.Headers.TryAddWithoutValidation("If-Range", validator.Value);
        }
    }

    private static string? Header(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values))
        {
            return values.FirstOrDefault();
        }

        return response.Content?.Headers is { } content && content.TryGetValues(name, out var contentValues)
            ? contentValues.FirstOrDefault()
            : null;
    }

    private static bool TryParseHttpDate(string text, out DateTimeOffset value)
        => DateTimeOffset.TryParseExact(text,
            new[] { "r", "ddd, dd MMM yyyy HH:mm:ss 'GMT'", "dddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy" },
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out value);
}

/// <summary>续传状态 sidecar（&lt;目标文件&gt;.siphon-resume.json），原子写、容错读。</summary>
public sealed class ResumeStateStore
{
    public const string Suffix = ".siphon-resume.json";

    public sealed record State(string Url, long Total, long Length, ResumeValidator? Validator);

    private sealed class Record
    {
        public string Url { get; set; } = "";
        public long Total { get; set; }
        public long Length { get; set; }
        public string? Validator { get; set; }
        public string? Kind { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
    }

    public static string PathFor(string destination) => destination + Suffix;

    /// <summary>读取并校验 URL 匹配；损坏或 URL 变化都视为无状态。</summary>
    public static State? Load(string destination, string url)
    {
        try
        {
            var path = PathFor(destination);
            if (!File.Exists(path))
            {
                return null;
            }

            var record = JsonSerializer.Deserialize<Record>(File.ReadAllText(path, Encoding.UTF8), Json.Options);
            if (record is null || !string.Equals(record.Url, url, StringComparison.Ordinal))
            {
                return null;
            }

            return new State(record.Url, record.Total, record.Length,
                ResumeValidator.From(record.Validator, record.Kind, record.ETag, record.LastModified));
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string destination, string url, long total, long length, ResumeValidator? validator)
    {
        try
        {
            var record = new Record
            {
                Url = url,
                Total = total,
                Length = length,
                Validator = validator?.Value,
                Kind = validator?.Kind,
                ETag = validator?.ETag,
                LastModified = validator?.LastModified
            };
            var path = PathFor(destination);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(record, Json.Options), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 续传状态写入失败：{0}", ex.Message));
        }
    }

    public static void Delete(string destination)
    {
        try
        {
            var path = PathFor(destination);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }
}
