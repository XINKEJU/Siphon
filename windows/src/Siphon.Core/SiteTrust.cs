using System.Globalization;
using System.Security.Cryptography.X509Certificates;

namespace Siphon.Core;

/// <summary>
/// E22：站点自有证书。企业内网 / 自建服务常用自签证书，系统校验会直接失败。
/// 把站点记入信任表（host → SHA-256 证书指纹，留空表示信任该站点任意证书）后，
/// 原生 HTTP 引擎对命中的站点放行 TLS 校验；其他站点不受影响。
/// 配置来自 config.json 的 SiteTrustedCertificates，由 DownloadManager 在设置变更时 Apply。
/// </summary>
public static class SiteTrust
{
    private static readonly object Gate = new();
    private static Dictionary<string, string> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>把配置快照进内存；DownloadManager.Settings 每次配置变更时调用。</summary>
    public static void Apply(SiphonConfig config)
    {
        lock (Gate)
        {
            _entries = new Dictionary<string, string>(
                (config.SiteTrustedCertificates ?? new Dictionary<string, string>())
                    .Where(kv => !string.IsNullOrWhiteSpace(kv.Key)),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>任务的目标站点是否在信任表里（决定是否走带 TLS 回调的客户端）。</summary>
    public static bool HasEntry(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        lock (Gate)
        {
            return _entries.ContainsKey(host.Trim().ToLowerInvariant());
        }
    }

    /// <summary>
    /// HttpClientHandler 的 TLS 校验回调。系统校验通过时直接放行；失败时查信任表：
    /// host 命中且指纹匹配（或表项留空）才放行，避免把自签放行扩散到别的站点。
    /// </summary>
    public static bool Check(string? host, object? certificate, System.Net.Security.SslPolicyErrors errors)
    {
        if (errors == System.Net.Security.SslPolicyErrors.None)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(host) || certificate is not X509Certificate2 cert)
        {
            return false;
        }

        lock (Gate)
        {
            if (!_entries.TryGetValue(host.Trim().ToLowerInvariant(), out var expected))
            {
                return false;
            }

            var normalized = Normalize(expected);
            return normalized.Length == 0 ||
                   string.Equals(normalized, cert.Thumbprint, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string Normalize(string value) =>
        (value ?? "").Replace(":", "").Replace(" ", "").ToUpperInvariant();
}
