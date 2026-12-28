using System.Security.Cryptography;
using System.Text;

namespace Siphon.Core;

/// <summary>URL 协议识别、文件名推导、落盘路径防冲突与校验和验证。</summary>
public static class TaskNaming
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    public static string DetectProtocol(string source)
    {
        var raw = source.Trim();
        if (raw.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return "magnet";
        }

        if (raw.StartsWith("ed2k:", StringComparison.OrdinalIgnoreCase))
        {
            return "ed2k";
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return raw.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) ? "torrent" : "https";
        }

        var path = uri.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".torrent"))
        {
            return "torrent";
        }

        if (path.EndsWith(".metalink") || path.EndsWith(".meta4"))
        {
            return "metalink";
        }

        if (path.EndsWith(".m3u8"))
        {
            return "hls";
        }

        if (path.EndsWith(".mpd"))
        {
            return "dash";
        }

        return uri.Scheme.ToLowerInvariant() switch
        {
            "http" => "http",
            "https" => "https",
            "ftp" => "ftp",
            "sftp" => "sftp",
            "magnet" => "magnet",
            _ => uri.Scheme.ToLowerInvariant()
        };
    }

    public static bool RequiresAria2(string protocol, string source)
        => protocol is "magnet" or "torrent" or "metalink" or "sftp"
           || source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);

    public static string InferName(string source)
    {
        var raw = source.Trim();
        if (raw.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            var dn = ExtractMagnetParameter(raw, "dn");
            if (!string.IsNullOrWhiteSpace(dn))
            {
                return SanitizeFileName(dn.Replace('+', ' '));
            }

            return "magnet-download";
        }

        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            var last = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(last) && last != "/")
            {
                return SanitizeFileName(last);
            }

            return SanitizeFileName(uri.Host);
        }

        var fallback = Path.GetFileName(raw);
        return string.IsNullOrWhiteSpace(fallback) ? "download" : SanitizeFileName(fallback);
    }

    public static string SanitizeFileName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(InvalidChars.Contains(ch) ? '_' : ch);
        }

        var result = builder.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(result))
        {
            result = "download";
        }

        return result.Length > 180 ? result[..180] : result;
    }

    /// <summary>若目标已存在则追加 " (n)"，与 macOS 版 rename 冲突策略一致。</summary>
    public static string UniquePath(string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate) && !File.Exists(candidate + ".siphon-part"))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; i < 10000; i++)
        {
            var next = Path.Combine(directory, $"{stem} ({i}){ext}");
            if (!File.Exists(next) && !File.Exists(next + ".siphon-part"))
            {
                return next;
            }
        }

        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    /// <summary>左侧分类树使用的分类键；用户显式指定时优先。</summary>
    public static string CategoryKey(string fileName, string? explicitCategory)
    {
        if (!string.IsNullOrWhiteSpace(explicitCategory))
        {
            return explicitCategory.Trim().ToLowerInvariant();
        }

        var ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "zip" or "rar" or "7z" or "tar" or "gz" or "bz2" or "xz" or "zst" or "iso" => "compressed",
            "pdf" or "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx" or "txt" or "md"
                or "epub" or "mobi" or "rtf" or "csv" or "odt" => "documents",
            "mp3" or "flac" or "wav" or "aac" or "m4a" or "ogg" or "wma" or "ape" => "music",
            "mp4" or "mkv" or "avi" or "mov" or "wmv" or "flv" or "webm" or "m4v" or "mpg" or "mpeg"
                or "ts" => "video",
            "exe" or "msi" or "msix" or "appx" or "apk" or "deb" or "rpm" => "programs",
            "torrent" => "torrents",
            _ => "general"
        };
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return $"{value:0.#} {units[index]}";
    }

    /// <summary>验证下载文件的校验和。格式 "sha256:hex" 或裸 hex（默认 SHA-256）。</summary>
    public static void VerifyChecksum(string filePath, string checksum)
    {
        var spec = checksum.Trim();
        if (spec.Length == 0)
        {
            return;
        }

        var algorithm = "sha256";
        var expected = spec;
        var colon = spec.IndexOf(':');
        if (colon > 0)
        {
            algorithm = spec[..colon].Trim().ToLowerInvariant();
            expected = spec[(colon + 1)..].Trim();
        }

        using var stream = File.OpenRead(filePath);
        byte[] actual = algorithm switch
        {
            "md5" => MD5.HashData(stream),
            "sha1" => SHA1.HashData(stream),
            "sha256" => SHA256.HashData(stream),
            "sha384" => SHA384.HashData(stream),
            "sha512" => SHA512.HashData(stream),
            _ => throw new NotSupportedException(L10n.T("不支持的校验算法：{0}", algorithm))
        };

        var actualHex = Convert.ToHexString(actual).ToLowerInvariant();
        if (!string.Equals(actualHex, expected.Replace(" ", "").ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new InvalidDataException(L10n.T("校验和不匹配（{0}）", algorithm));
        }
    }

    private static string? ExtractMagnetParameter(string raw, string key)
    {
        var queryStart = raw.IndexOf('?');
        if (queryStart < 0)
        {
            return null;
        }

        foreach (var pair in raw[(queryStart + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            if (string.Equals(pair[..eq], key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }
}