using System.Net;
using System.Security.Cryptography;

namespace Siphon.Core;

/// <summary>
/// G5：外部工具（yt-dlp / gallery-dl）一键安装。
/// 与 macOS 一样只从官方 GitHub Releases 拉取，并要求「下载资产 + 官方校验文件」
/// 双方 SHA-256 一致后才落盘；任何一步失败都明确报错，不伪造成功。
/// 安装目标固定为数据目录 tools/，安装成功后由调用方写回配置路径。
/// </summary>
public static class ExternalToolInstaller
{
    public sealed record ToolSpec(
        string Key,
        string FileName,
        string AssetUrl,
        string ChecksumUrl,
        string ChecksumKind);

    public sealed record InstallResult(string Key, string Path, string Sha256);

    public static IReadOnlyList<ToolSpec> Specs { get; } = new[]
    {
        // yt-dlp 官方发布随附 SHA2-256SUMS（「哈希  文件名」逐行清单）。
        new ToolSpec(
            "yt-dlp", "yt-dlp.exe",
            "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
            "https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS",
            "sums"),
        // gallery-dl 官方发布随附 gallery-dl.exe.sha256（单行裸哈希）。
        new ToolSpec(
            "gallery-dl", "gallery-dl.exe",
            "https://github.com/mikf/gallery-dl/releases/latest/download/gallery-dl.exe",
            "https://github.com/mikf/gallery-dl/releases/latest/download/gallery-dl.exe.sha256",
            "single"),
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>安装单个工具。返回安装路径；失败抛 InvalidOperationException。</summary>
    public static async Task<InstallResult> InstallAsync(ToolSpec spec, CancellationToken cancellationToken)
    {
        var dir = Path.Combine(SiphonPaths.Root, "tools");
        Directory.CreateDirectory(dir);
        var finalPath = Path.Combine(dir, spec.FileName);

        var assetUrl = RequireTrusted(spec.AssetUrl, L10n.T("资产"));
        var checksumUrl = RequireTrusted(spec.ChecksumUrl, L10n.T("校验文件"));

        var asset = await DownloadAsync(assetUrl, cancellationToken).ConfigureAwait(false);
        var checksumSource = await DownloadAsync(checksumUrl, cancellationToken).ConfigureAwait(false);
        var expected = ExtractExpectedHash(checksumSource, spec, assetUrl);
        if (expected is null)
        {
            throw new InvalidOperationException(L10n.T("校验文件中找不到 {0} 的哈希，拒绝安装", spec.FileName));
        }

        var actual = Convert.ToHexString(SHA256.HashData(asset)).ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                L10n.T("SHA-256 校验失败：期望 {0}，实际 {1}，已丢弃下载内容", expected, actual));
        }

        // 原子落盘：先写临时文件再替换，失败不留半截可执行文件。
        var tempPath = finalPath + ".download";
        await File.WriteAllBytesAsync(tempPath, asset, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, finalPath, overwrite: true);

        return new InstallResult(spec.Key, finalPath, actual);
    }

    private static Uri RequireTrusted(string raw, string what)
        => UpdateChecker.TrustedUrl(raw)
           ?? throw new InvalidOperationException(L10n.T("{0}地址未通过安全策略：{1}", what, raw));

    private static async Task<byte[]> DownloadAsync(Uri url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Siphon/1.0");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(L10n.T("下载失败：{0} 返回 HTTP {1}", url, (int)response.StatusCode));
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string? ExtractExpectedHash(byte[] checksumSource, ToolSpec spec, Uri assetUrl)
    {
        var text = System.Text.Encoding.UTF8.GetString(checksumSource);
        if (spec.ChecksumKind == "single")
        {
            var token = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            return IsHex64(token) ? token : null;
        }

        // SHA2-256SUMS 形如「<hash>  yt-dlp.exe」或带路径「<hash>  ./yt-dlp.exe」；只匹配末段文件名。
        var name = UriUnescape(assetUrl);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && IsHex64(parts[0]) &&
                string.Equals(parts[^1].TrimStart('.', '/'), name, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }

        return null;
    }

    private static string UriUnescape(Uri url)
        => System.Uri.UnescapeDataString(url.AbsolutePath.Split('/').LastOrDefault() ?? "");

    private static bool IsHex64(string? value)
        => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
