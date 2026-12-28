using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace Siphon.Core;


/// <summary>
/// 增量哈希累加器：统一封装 IncrementalHash 与 CRC32，供单流/分段引擎共用，
/// 与 macOS ChecksumVerifier 的算法口径一致。
/// </summary>
public sealed class HashAccumulator : IDisposable
{
    private readonly string _algorithm;
    private readonly IncrementalHash? _hash;
    private uint _crc = 0xFFFF_FFFF;

    private HashAccumulator(string algorithm, IncrementalHash? hash)
    {
        _algorithm = algorithm;
        _hash = hash;
    }

    public static HashAccumulator Create(string algorithm)
    {
        if (string.Equals(algorithm, "crc32", StringComparison.OrdinalIgnoreCase))
        {
            return new HashAccumulator("crc32", null);
        }

        var name = algorithm.ToLowerInvariant() switch
        {
            "md5" => HashAlgorithmName.MD5,
            "sha1" => HashAlgorithmName.SHA1,
            "sha384" => HashAlgorithmName.SHA384,
            "sha512" => HashAlgorithmName.SHA512,
            "sha256" => HashAlgorithmName.SHA256,
            _ => throw new NotSupportedException(L10n.T("不支持的校验算法：{0}", algorithm))
        };

        return new HashAccumulator(algorithm, IncrementalHash.CreateHash(name));
    }

    public void AppendData(byte[] buffer, int offset, int count)
    {
        if (_hash is not null)
        {
            _hash.AppendData(buffer, offset, count);
            return;
        }

        for (var i = offset; i < offset + count; i++)
        {
            _crc ^= buffer[i];
            for (var bit = 0; bit < 8; bit++)
            {
                _crc = (_crc & 1) != 0 ? (0xEDB8_8320u ^ (_crc >> 1)) : (_crc >> 1);
            }
        }
    }

    public byte[] GetHashAndReset()
    {
        if (_hash is not null)
        {
            return _hash.GetHashAndReset();
        }

        var value = _crc ^ 0xFFFF_FFFF;
        _crc = 0xFFFF_FFFF;
        return new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    }

    public void Dispose() => _hash?.Dispose();
}

/// <summary>
/// 与 macOS ChecksumVerifier 同口径的全文件校验器：支持 crc32 / md5 / sha1 /
/// sha256 / sha384 / sha512，接受 "algorithm:hex" 或裸 hex（默认 sha256）。
/// 分段引擎与单流引擎共用，避免各写一套算法口径。
/// </summary>


/// <summary>
/// 与 macOS ChecksumVerifier 同口径的全文件校验器：支持 crc32 / md5 / sha1 /
/// sha256 / sha384 / sha512，接受 "algorithm:hex" 或裸 hex（默认 sha256）。
/// 分段引擎与单流引擎共用，避免各写一套算法口径。
/// </summary>
public static class ChecksumVerifier
{
    public static (string Algorithm, string Expected) Normalize(string spec)
        => NativeHttpEngine.ParseChecksumPublic(spec);

    /// <summary>按算法对字节流做增量哈希；CRC32 用 IEEE 802.3（ZIP/HTTP Digest 变体）。</summary>
    public static byte[] Compute(Stream stream, string algorithm)
    {
        if (string.Equals(algorithm, "crc32", StringComparison.OrdinalIgnoreCase))
        {
            uint crc = 0xFFFF_FFFF;
            var buffer = new byte[1 << 20];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    crc = Crc32Step(crc, buffer[i]);
                }
            }

            crc ^= 0xFFFF_FFFF;
            return new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc }; // 大端 4 字节
        }

        var name = algorithm.ToLowerInvariant() switch
        {
            "md5" => HashAlgorithmName.MD5,
            "sha1" => HashAlgorithmName.SHA1,
            "sha384" => HashAlgorithmName.SHA384,
            "sha512" => HashAlgorithmName.SHA512,
            _ => HashAlgorithmName.SHA256
        };
        using var hasher = IncrementalHash.CreateHash(name);
        var hashBuffer = new byte[1 << 20];
        int n;
        while ((n = stream.Read(hashBuffer, 0, hashBuffer.Length)) > 0)
        {
            hasher.AppendData(hashBuffer, 0, n);
        }

        return hasher.GetHashAndReset();
    }

    public static string VerifyAndDescribe(string spec, string path)
    {
        var (algorithm, expected) = Normalize(spec);
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(Compute(stream, algorithm)).ToLowerInvariant();
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
            ? L10n.T("校验通过（{0}）", algorithm)
            : throw new ChecksumMismatchException(L10n.T("校验和不匹配（{0}）：期望 {1}，实际 {2}", algorithm, expected, actual));
    }

    private static uint Crc32Step(uint crc, byte value)
    {
        crc ^= value;
        for (var i = 0; i < 8; i++)
        {
            crc = (crc & 1) != 0 ? (0xEDB8_8320u ^ (crc >> 1)) : (crc >> 1);
        }

        return crc;
    }
}

/// <summary>校验和不匹配的专用异常，供调度器记录 checksumFailed 守卫。</summary>
public sealed class ChecksumMismatchException : Exception
{
    public ChecksumMismatchException(string message) : base(message) { }
}

/// <summary>
/// B15：完整性支持——RFC 3230 Want-Digest/Digest 校验、磁盘空间守卫与尺寸策略。
/// 所有失败路径都给出明确错误，绝不静默放行。
/// </summary>


/// <summary>
/// B15：完整性支持——RFC 3230 Want-Digest/Digest 校验、磁盘空间守卫与尺寸策略。
/// 所有失败路径都给出明确错误，绝不静默放行。
/// </summary>
public static class IntegritySupport
{
    /// <summary>
    /// 按 RFC 3230 校验 <c>Digest</c>/<c>Want-Digest</c> 头：支持 sha-256 / sha-1 / md5 的
    /// base64 编码，多个算法以逗号或分号分隔，全部逐一校验，任一不匹配即失败。
    /// 校验前把可寻址流复位到起点，校验后恢复原位置；不可寻址流会被消费（单遍哈希）。
    /// digestHeader 为空时视为无校验要求，直接通过。
    /// </summary>
    public static (bool Ok, string? Error) TryVerifyWantDigest(string? digestHeader, Stream content)
    {
        if (string.IsNullOrWhiteSpace(digestHeader))
        {
            return (true, null);
        }

        var entries = ParseDigestHeader(digestHeader);
        if (entries.Count == 0)
        {
            return (false, L10n.T("Digest 头无法解析出任何 algorithm=value 条目"));
        }

        var hashers = new List<(string Algorithm, IncrementalHash Hash, string Expected)>(entries.Count);
        foreach (var (algorithm, expected) in entries)
        {
            var name = algorithm switch
            {
                "sha-256" or "sha256" => HashAlgorithmName.SHA256,
                "sha-1" or "sha1" => HashAlgorithmName.SHA1,
                "md5" => HashAlgorithmName.MD5,
                _ => default
            };
            if (name == default)
            {
                foreach (var (_, hasher, _) in hashers)
                {
                    hasher.Dispose();
                }

                return (false, L10n.T("不支持的 Digest 算法：{0}（仅支持 sha-256 / sha-1 / md5）", algorithm));
            }

            hashers.Add((algorithm, IncrementalHash.CreateHash(name), expected));
        }

        long? restorePosition = content.CanSeek ? content.Position : null;
        try
        {
            if (restorePosition is not null && restorePosition.Value != 0)
            {
                content.Seek(0, SeekOrigin.Begin);
            }

            var buffer = new byte[128 * 1024];
            int read;
            while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
            {
                foreach (var (_, hasher, _) in hashers)
                {
                    hasher.AppendData(buffer, 0, read);
                }
            }
        }
        finally
        {
            if (restorePosition is not null)
            {
                content.Seek(restorePosition.Value, SeekOrigin.Begin);
            }
        }

        try
        {
            foreach (var (algorithm, hasher, expected) in hashers)
            {
                var actual = Convert.ToBase64String(hasher.GetHashAndReset());
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    return (false, L10n.T("Digest 校验失败：{0} 期望 {1}，实际 {2}", algorithm, expected, actual));
                }
            }

            return (true, null);
        }
        finally
        {
            foreach (var (_, hasher, _) in hashers)
            {
                hasher.Dispose();
            }
        }
    }

    /// <summary>TryVerifyWantDigest 的异步版本，避免下载流程中阻塞线程池。</summary>
    public static async Task<(bool Ok, string? Error)> TryVerifyWantDigestAsync(
        string? digestHeader, Stream content, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(digestHeader))
        {
            return (true, null);
        }

        var entries = ParseDigestHeader(digestHeader);
        if (entries.Count == 0)
        {
            return (false, L10n.T("Digest 头无法解析出任何 algorithm=value 条目"));
        }

        var hashers = new List<(string Algorithm, HashAccumulator Hash, string Expected)>(entries.Count);
        foreach (var (algorithm, expected) in entries)
        {
            var normalized = algorithm.ToLowerInvariant() switch
            {
                "sha-256" or "sha256" => "sha256",
                "sha-1" or "sha1" => "sha1",
                "md5" => "md5",
                "crc32" or "crc-32" => "crc32",
                _ => ""
            };
            if (normalized.Length == 0)
            {
                foreach (var (_, hasher, _) in hashers) hasher.Dispose();
                return (false, L10n.T("不支持的 Digest 算法：{0}", algorithm));
            }

            hashers.Add((algorithm, HashAccumulator.Create(normalized), expected));
        }

        var buffer = new byte[128 * 1024];
        try
        {
            int read;
            while ((read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                       .ConfigureAwait(false)) > 0)
            {
                foreach (var (_, hasher, _) in hashers)
                {
                    hasher.AppendData(buffer, 0, read);
                }
            }
        }
        finally
        {
            foreach (var (_, hasher, _) in hashers) hasher.Dispose();
        }

        foreach (var (algorithm, hasher, expected) in hashers)
        {
            var actualHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            var expectedHex = expected.Trim().Replace("\"", "").ToLowerInvariant();
            var expectedBytes = expectedHex.StartsWith("sha-256=", StringComparison.OrdinalIgnoreCase)
                ? expectedHex["sha-256=".Length..]
                : expectedHex;
            if (!string.Equals(actualHex, expectedBytes, StringComparison.OrdinalIgnoreCase))
            {
                return (false, L10n.T("Digest 校验失败：{0} 期望 {1}，实际 {2}", algorithm, expectedBytes, actualHex));
            }
        }

        return (true, null);
    }

    private static List<(string Algorithm, string Expected)> ParseDigestHeader(string header)
    {
        var result = new List<(string, string)>();
        foreach (var rawToken in header.Split(new[] { ',', ';', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = rawToken.Trim().Trim('"');
            var equals = token.IndexOf('=');
            if (equals <= 0 || equals == token.Length - 1)
            {
                continue;
            }

            var algorithm = token[..equals].Trim().Trim('"').ToLowerInvariant();
            var expected = token[(equals + 1)..].Trim().Trim('"').Replace(" ", "");
            if (algorithm.Length > 0 && expected.Length > 0 && IsBase64(expected))
            {
                result.Add((algorithm, expected));
            }
        }

        return result;
    }

    private static bool IsBase64(string value)
    {
        try
        {
            Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>磁盘空间守卫失败时抛出；服务层据此返回 code="insufficient_disk"。</summary>


public sealed class IntegrityDigestService : IFeatureService
{
    public string Name => "integrity-digest";
    public string Description => L10n.T("计算文件摘要（crc32/sha256/sha1/md5/sha384/sha512），返回十六进制与 base64");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return FeatureResult.Fail(L10n.T("path 不能为空"));
        }

        if (!File.Exists(path))
        {
            return FeatureResult.Fail(L10n.T("文件不存在：{0}", path));
        }

        var algorithm = FeatureResult.String(args, "algorithm", "sha256").Trim().ToLowerInvariant();
        var isCrc32 = algorithm is "crc32" or "crc-32";
        var name = algorithm switch
        {
            "sha-256" or "sha256" or "sha256-96" or "sha" => HashAlgorithmName.SHA256,
            "sha-1" or "sha1" => HashAlgorithmName.SHA1,
            "md5" => HashAlgorithmName.MD5,
            "sha-384" or "sha384" => HashAlgorithmName.SHA384,
            "sha-512" or "sha512" => HashAlgorithmName.SHA512,
            _ when isCrc32 => HashAlgorithmName.SHA256, // CRC32 走独立分支，此处仅为占位。
            _ => default
        };
        if (name == default && !isCrc32)
        {
            return FeatureResult.Fail(L10n.T("不支持的摘要算法：{0}（支持 crc32/sha256/sha1/md5/sha384/sha512）", algorithm));
        }

        try
        {
            await using var stream = File.OpenRead(path);
            stream.Seek(0, SeekOrigin.Begin);
            var hash = isCrc32
                ? ChecksumVerifier.Compute(stream, "crc32")
                : await ComputeHashAsync(stream, name, cancellationToken).ConfigureAwait(false);
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            var base64 = Convert.ToBase64String(hash);
            return FeatureResult.Ok(node =>
            {
                node["algorithm"] = algorithm;
                node["digest"] = hex;
                node["base64"] = base64;
                node["bytes"] = stream.Length;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }

    private static async Task<byte[]> ComputeHashAsync(Stream stream, HashAlgorithmName name,
        CancellationToken cancellationToken)
    {
        stream.Seek(0, SeekOrigin.Begin);
        using var hasher = IncrementalHash.CreateHash(name);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
        }

        return hasher.GetHashAndReset();
    }
}


/// <summary>
/// 对齐 macOS ChecksumVerifier.verify：按 "algorithm:hex" 或裸 hex 校验整份文件，
/// 支持 crc32 / md5 / sha1 / sha256 / sha384 / sha512。
/// </summary>
public sealed class ChecksumVerifyService : IFeatureService
{
    public string Name => "checksum-verify";
    public string Description => L10n.T("按 macOS 口径校验文件（crc32/md5/sha1/sha256/sha384/sha512，spec=algorithm:hex）");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var path = FeatureResult.String(args, "path");
        var spec = FeatureResult.String(args, "spec");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(spec))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("path 与 spec 不能为空")));
        }

        if (!File.Exists(path))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("文件不存在：{0}", path)));
        }

        try
        {
            var (algorithm, expected) = ChecksumVerifier.Normalize(spec);
            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(ChecksumVerifier.Compute(stream, algorithm)).ToLowerInvariant();
            var ok = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(FeatureResult.Ok(node =>
            {
                node["ok"] = ok;
                node["algorithm"] = algorithm;
                node["expected"] = expected;
                node["actual"] = actual;
                if (!ok)
                {
                    node["code"] = "checksum_mismatch";
                    node["error"] = L10n.T("校验和不匹配（{0}）：期望 {1}，实际 {2}", algorithm, expected, actual);
                }
            }));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

