using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Siphon.Core;


public enum DnsRecordType
{
    A,
    AAAA
}


public enum DnsQueryMode
{
    Doh,
    Dot
}


public sealed record DnsAnswer(string Name, string Type, int Ttl, string Data);


public sealed record DnsQueryResult(IReadOnlyList<string> Addresses, IReadOnlyList<DnsAnswer> Answers);

/// <summary>
/// 最小 DNS 客户端：RFC8484 DoH（POST application/dns-message）与
/// DoT（853 端口 TLS + 2 字节长度前缀），解析 A / AAAA 应答。
/// </summary>


/// <summary>
/// 最小 DNS 客户端：RFC8484 DoH（POST application/dns-message）与
/// DoT（853 端口 TLS + 2 字节长度前缀），解析 A / AAAA 应答。
/// </summary>
public static class DnsResolver
{
    public const string DefaultDohEndpoint = "https://cloudflare-dns.com/dns-query";
    public const string DefaultDotEndpoint = "cloudflare-dns.com:853";

    private static readonly HttpClient DoHClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static async Task<DnsQueryResult> QueryAsync(
        string name,
        DnsRecordType type = DnsRecordType.A,
        DnsQueryMode mode = DnsQueryMode.Doh,
        string? endpoint = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/'))
        {
            throw new ArgumentException(L10n.T("域名无效"), nameof(name));
        }

        var query = BuildQuery(name.Trim().TrimEnd('.'), type);
        byte[] response = mode switch
        {
            DnsQueryMode.Doh => await QueryDohAsync(query, endpoint ?? DefaultDohEndpoint, cancellationToken).ConfigureAwait(false),
            DnsQueryMode.Dot => await QueryDotAsync(query, endpoint ?? DefaultDotEndpoint, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, L10n.T("仅支持 doh / dot"))
        };

        return ParseResponse(response, type);
    }

    private static byte[] BuildQuery(string name, DnsRecordType type)
    {
        var ascii = new IdnMapping().GetAscii(name);
        if (ascii.Length == 0 || ascii.Length > 253)
        {
            throw new ArgumentException(L10n.T("域名长度无效"), nameof(name));
        }

        using var stream = new MemoryStream();
        WriteUInt16(stream, Random.Shared.Next(0, ushort.MaxValue + 1)); // ID
        WriteUInt16(stream, 0x0100); // RD
        WriteUInt16(stream, 1); // QDCOUNT
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        foreach (var label in ascii.Split('.'))
        {
            if (label.Length is 0 or > 63)
            {
                throw new ArgumentException(L10n.T("域名标签长度无效"), nameof(name));
            }

            var bytes = Encoding.ASCII.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes, 0, bytes.Length);
        }

        stream.WriteByte(0);
        WriteUInt16(stream, type == DnsRecordType.A ? 1 : 28);
        WriteUInt16(stream, 1); // IN
        return stream.ToArray();
    }

    private static void WriteUInt16(Stream stream, int value)
    {
        stream.WriteByte((byte)((value >> 8) & 0xFF));
        stream.WriteByte((byte)(value & 0xFF));
    }

    private static async Task<byte[]> QueryDohAsync(byte[] query, string endpoint, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException(L10n.T("DoH endpoint 必须是 http(s) URL"), nameof(endpoint));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new ByteArrayContent(query)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
        using var response = await DoHClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode is < 200 or >= 300)
        {
            throw new InvalidOperationException(L10n.T("DoH 查询失败：HTTP {0}", (int)response.StatusCode));
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> QueryDotAsync(byte[] query, string endpoint, CancellationToken cancellationToken)
    {
        var (host, port) = SplitHostPort(endpoint, 853);
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException(L10n.T("DoT endpoint 必须是 host 或 host:port"), nameof(endpoint));
        }

        using var client = new TcpClient();
        client.SendTimeout = 10_000;
        client.ReceiveTimeout = 10_000;
        await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);

        // RFC 8310：SNI 必须是域名。直接给 IP 时若把 IP 当 TargetHost，.NET 会把 IP 字面量
        // 塞进 SNI，Cloudflare 等 DoT 服务会直接断开（表现为 EOF）。所以 IP 场景不发 SNI，
        // 改为校验证书链 + 证书 SAN 里确实包含这个 IP。
        var isIpLiteral = IPAddress.TryParse(host, out var ipAddress);
        var validation = isIpLiteral
            ? new RemoteCertificateValidationCallback((_, certificate, chain, errors) =>
                ValidateIpCertificate(certificate, chain, errors, ipAddress!))
            : null;

        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = isIpLiteral ? "" : host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = validation
        }, cancellationToken).ConfigureAwait(false);

        var framed = new byte[query.Length + 2];
        framed[0] = (byte)(query.Length >> 8);
        framed[1] = (byte)query.Length;
        Buffer.BlockCopy(query, 0, framed, 2, query.Length);
        await tls.WriteAsync(framed, cancellationToken).ConfigureAwait(false);

        var prefix = new byte[2];
        await ReadExactlyAsync(tls, prefix, cancellationToken).ConfigureAwait(false);
        var length = (prefix[0] << 8) | prefix[1];
        if (length is < 12 or > 65535)
        {
            throw new InvalidOperationException(L10n.T("DoT 响应长度异常：{0}", length));
        }

        var payload = new byte[length];
        await ReadExactlyAsync(tls, payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    /// <summary>
    /// IP 直连时的证书校验：不发 SNI 就一定会有名字不匹配，所以忽略 NameMismatch，
    /// 但仍要求证书链可信，且证书 SAN 里确实列出这个 IP（防止任意可信证书冒充）。
    /// </summary>
    private static bool ValidateIpCertificate(X509Certificate? certificate, X509Chain? chain,
        SslPolicyErrors errors, IPAddress expected)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return false;
        }

        var chainErrors = errors & ~SslPolicyErrors.RemoteCertificateNameMismatch;
        if (chainErrors != SslPolicyErrors.None)
        {
            return false;
        }

        try
        {
            using var cert = new X509Certificate2(certificate);
            foreach (var extension in cert.Extensions)
            {
                if (extension is X509SubjectAlternativeNameExtension san)
                {
                    foreach (var address in san.EnumerateIPAddresses())
                    {
                        if (address.Equals(expected))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static (string Host, int Port) SplitHostPort(string endpoint, int defaultPort)
    {
        var value = endpoint.Trim();
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close > 0 && close + 1 < value.Length && value[close + 1] == ':' &&
                int.TryParse(value[(close + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p6))
            {
                return (value[1..close], p6);
            }

            return (value.Trim('[', ']'), defaultPort);
        }

        var colon = value.LastIndexOf(':');
        if (colon > 0 && int.TryParse(value[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
        {
            return (value[..colon], port);
        }

        return (value, defaultPort);
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                throw new EndOfStreamException(L10n.T("DNS 连接在响应完成前关闭"));
            }

            read += count;
        }
    }

    private static DnsQueryResult ParseResponse(byte[] data, DnsRecordType wanted)
    {
        if (data.Length < 12)
        {
            throw new InvalidDataException(L10n.T("DNS 响应过短"));
        }

        var rcode = data[3] & 0x0F;
        if (rcode != 0)
        {
            throw new InvalidOperationException(L10n.T("DNS 服务器返回错误码 {0}", rcode));
        }

        var questions = ReadUInt16(data, 4);
        var answers = ReadUInt16(data, 6);
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            offset = SkipName(data, offset);
            offset += 4;
            if (offset > data.Length)
            {
                throw new InvalidDataException(L10n.T("DNS 问题段损坏"));
            }
        }

        var addresses = new List<string>();
        var records = new List<DnsAnswer>();
        var wantedType = wanted == DnsRecordType.A ? 1 : 28;
        for (var i = 0; i < answers; i++)
        {
            var owner = ReadName(data, ref offset);
            if (offset + 10 > data.Length)
            {
                throw new InvalidDataException(L10n.T("DNS 回答段损坏"));
            }

            var type = ReadUInt16(data, offset);
            var ttl = (int)ReadUInt32(data, offset + 4);
            var length = ReadUInt16(data, offset + 8);
            offset += 10;
            if (offset + length > data.Length)
            {
                throw new InvalidDataException(L10n.T("DNS 记录长度越界"));
            }

            var rdata = data.AsSpan(offset, length).ToArray();
            offset += length;
            var typeName = type switch
            {
                1 => "A",
                28 => "AAAA",
                5 => "CNAME",
                2 => "NS",
                15 => "MX",
                _ => type.ToString(CultureInfo.InvariantCulture)
            };
            var nameOffset = 0;
            var text = type switch
            {
                1 when length == 4 => new IPAddress(rdata).ToString(),
                28 when length == 16 => new IPAddress(rdata).ToString(),
                5 or 2 => ReadName(rdata, ref nameOffset),
                _ => Convert.ToHexString(rdata).ToLowerInvariant()
            };
            records.Add(new DnsAnswer(owner, typeName, ttl, text));
            if (type == wantedType && !string.IsNullOrWhiteSpace(text))
            {
                addresses.Add(text);
            }
        }

        return new DnsQueryResult(
            addresses.Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToArray(),
            records);
    }

    private static int ReadUInt16(byte[] data, int offset)
        => (data[offset] << 8) | data[offset + 1];

    private static uint ReadUInt32(byte[] data, int offset)
        => ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) |
           ((uint)data[offset + 2] << 8) | data[offset + 3];

    private static int SkipName(byte[] data, int offset)
    {
        var jumps = 0;
        while (offset < data.Length)
        {
            var length = data[offset];
            if (length == 0)
            {
                return offset + 1;
            }

            if ((length & 0xC0) == 0xC0)
            {
                return offset + 2;
            }

            offset += length + 1;
            if (++jumps > 128)
            {
                throw new InvalidDataException(L10n.T("DNS 名称压缩链过深"));
            }
        }

        throw new InvalidDataException(L10n.T("DNS 名称段损坏"));
    }

    private static string ReadName(byte[] data, ref int offset)
    {
        var sb = new StringBuilder();
        var position = offset;
        var jumped = false;
        var jumps = 0;
        while (position < data.Length)
        {
            var length = data[position];
            if (length == 0)
            {
                if (!jumped)
                {
                    offset = position + 1;
                }

                break;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= data.Length)
                {
                    throw new InvalidDataException(L10n.T("DNS 名称指针损坏"));
                }

                var pointer = ((length & 0x3F) << 8) | data[position + 1];
                if (pointer >= data.Length || ++jumps > 128)
                {
                    throw new InvalidDataException(L10n.T("DNS 名称指针越界"));
                }

                if (!jumped)
                {
                    offset = position + 2;
                }

                position = pointer;
                jumped = true;
                continue;
            }

            if (position + length + 1 > data.Length)
            {
                throw new InvalidDataException(L10n.T("DNS 名称标签越界"));
            }

            sb.Append(Encoding.ASCII.GetString(data, position + 1, length)).Append('.');
            position += length + 1;
        }

        return sb.Length == 0 ? "." : sb.ToString(0, sb.Length - 1);
    }
}


public sealed class DnsQueryService : IFeatureService
{
    public string Name => "dns-query";
    public string Description => L10n.T("通过 DoH 或 DoT 查询 A / AAAA 记录");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var name = FeatureResult.String(args, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return FeatureResult.Fail(L10n.T("name 不能为空"));
        }

        var typeText = FeatureResult.String(args, "type", "A").ToUpperInvariant();
        var modeText = FeatureResult.String(args, "mode", "doh").ToLowerInvariant();
        if (typeText is not ("A" or "AAAA"))
        {
            return FeatureResult.Fail(L10n.T("type 仅支持 A 或 AAAA"));
        }

        if (modeText is not ("doh" or "dot"))
        {
            return FeatureResult.Fail(L10n.T("mode 仅支持 doh 或 dot"));
        }

        try
        {
            var endpoint = FeatureResult.String(args, "endpoint");
            var result = await DnsResolver.QueryAsync(
                name,
                typeText == "A" ? DnsRecordType.A : DnsRecordType.AAAA,
                modeText == "doh" ? DnsQueryMode.Doh : DnsQueryMode.Dot,
                string.IsNullOrWhiteSpace(endpoint) ? null : endpoint,
                cancellationToken).ConfigureAwait(false);
            var addresses = new JsonArray();
            foreach (var address in result.Addresses)
            {
                addresses.Add(address);
            }

            var answers = new JsonArray();
            foreach (var answer in result.Answers)
            {
                answers.Add(new JsonObject
                {
                    ["name"] = answer.Name,
                    ["type"] = answer.Type,
                    ["ttl"] = answer.Ttl,
                    ["data"] = answer.Data
                });
            }

            return FeatureResult.Ok(node =>
            {
                node["addresses"] = addresses;
                node["answers"] = answers;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

