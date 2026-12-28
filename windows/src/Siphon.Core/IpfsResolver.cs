using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Siphon.Core;


/// <summary>ipfs://CID/path 与 ipns://name/path 到可配置网关的解析。</summary>
public static class IpfsResolver
{
    public const string DefaultIpfsGateway = "https://ipfs.io/ipfs/";
    public const string DefaultIpnsGateway = "https://ipfs.io/ipns/";

    public static bool TryResolve(string uri, string? gateway, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        var value = uri.Trim();
        var isIpns = value.StartsWith("ipns://", StringComparison.OrdinalIgnoreCase);
        var isIpfs = value.StartsWith("ipfs://", StringComparison.OrdinalIgnoreCase);
        if (!isIpfs && !isIpns)
        {
            return false;
        }

        var path = value[(isIpfs ? "ipfs://".Length : "ipns://".Length)..].TrimStart('/').TrimEnd('/');
        if (path.Length == 0)
        {
            return false;
        }

        var baseGateway = string.IsNullOrWhiteSpace(gateway)
            ? (isIpns ? DefaultIpnsGateway : DefaultIpfsGateway)
            : gateway!.Trim();
        var kind = isIpns ? "ipns/" : "ipfs/";
        if (!baseGateway.EndsWith('/'))
        {
            baseGateway += "/";
        }

        if (!baseGateway.EndsWith(kind, StringComparison.OrdinalIgnoreCase))
        {
            baseGateway += kind;
        }

        url = baseGateway + path;
        return Uri.TryCreate(url, UriKind.Absolute, out _);
    }

    public static string Resolve(string uri, string? gateway = null)
    {
        if (!TryResolve(uri, gateway, out var url))
        {
            throw new FormatException(L10n.T("无效的 IPFS/IPNS URI：{0}", uri));
        }

        return url;
    }
}

// MARK: - IFeatureService 服务


public sealed class IpfsResolveService : IFeatureService
{
    public string Name => "ipfs-resolve";
    public string Description => L10n.T("把 ipfs:// 与 ipns:// 链接转换为网关 URL");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var uri = FeatureResult.String(args, "uri");
        var gateway = args.TryGetPropertyValue("gateway", out var gatewayNode) ? gatewayNode?.GetValue<string>() : null;
        if (!IpfsResolver.TryResolve(uri, gateway, out var resolved))
        {
            return Task.FromResult(FeatureResult.Fail(L10n.T("无效的 IPFS/IPNS URI")));
        }

        return Task.FromResult(FeatureResult.Ok(node => node["url"] = resolved));
    }
}

