using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Siphon.Core;

public sealed record PortMapping(string Protocol, int InternalPort, int ExternalPort, string Method, string? ExternalIp);

/// <summary>
/// NAT 端口映射：先试 NAT-PMP（RFC 6886，UDP 5351），再试 UPnP IGD（SSDP M-SEARCH + SOAP）。
/// 没有可用网关/IGD 时抛出包含两种协议失败原因的异常，绝不返回伪造成功。
/// </summary>
public sealed class PortMapper
{
    private static readonly Lazy<PortMapper> SharedLazy = new(() => new PortMapper());
    public static PortMapper Shared => SharedLazy.Value;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly IPAddress SsdpMulticast = IPAddress.Parse("239.255.255.250");
    private const int SsdpPort = 1900;
    private const int NatPmpPort = 5351;

    private readonly object _gate = new();
    private readonly string _file = Path.Combine(SiphonPaths.Root, "port-mappings.json");
    private readonly List<PortMapping> _mappings = new();

    public PortMapper()
    {
        Load();
    }

    public string? LastError { get; private set; }

    public IReadOnlyList<PortMapping> Mappings
    {
        get
        {
            lock (_gate)
            {
                return _mappings.ToArray();
            }
        }
    }

    public async Task<PortMapping> MapAsync(
        string protocol,
        int internalPort,
        int? externalPort = null,
        int lifetimeSeconds = 7200,
        CancellationToken cancellationToken = default)
    {
        var proto = NormalizeProtocol(protocol);
        if (internalPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(internalPort), internalPort, L10n.T("端口必须在 1-65535 之间"));
        }

        var external = externalPort ?? internalPort;
        if (external is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(externalPort), externalPort, L10n.T("端口必须在 1-65535 之间"));
        }

        var ttl = Math.Clamp(lifetimeSeconds <= 0 ? 7200 : lifetimeSeconds, 1, int.MaxValue);
        var failures = new List<string>();

        try
        {
            var ip = await NatPmpMapAsync(proto, internalPort, external, ttl, cancellationToken).ConfigureAwait(false);
            return Register(new PortMapping(proto, internalPort, external, "nat-pmp", ip));
        }
        catch (Exception ex)
        {
            failures.Add("NAT-PMP：" + ex.Message);
        }

        try
        {
            var ip = await UpnpMapAsync(proto, internalPort, external, ttl, cancellationToken).ConfigureAwait(false);
            return Register(new PortMapping(proto, internalPort, external, "upnp", ip));
        }
        catch (Exception ex)
        {
            failures.Add("UPnP：" + ex.Message);
        }

        LastError = L10n.T("未发现可用的 NAT 网关（NAT-PMP / UPnP 均失败）：") + string.Join(" ", failures);
        throw new InvalidOperationException(LastError);
    }

    public async Task<bool> UnmapAsync(string protocol, int externalPort, CancellationToken cancellationToken = default)
    {
        var proto = NormalizeProtocol(protocol);
        if (externalPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(externalPort), externalPort, L10n.T("端口必须在 1-65535 之间"));
        }

        int internalPort;
        lock (_gate)
        {
            internalPort = _mappings.FirstOrDefault(m => m.Protocol == proto && m.ExternalPort == externalPort)?.InternalPort
                           ?? externalPort;
        }

        var removed = false;
        try
        {
            removed |= await NatPmpUnmapAsync(proto, internalPort, externalPort, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 换下一种协议继续尝试。
        }

        try
        {
            removed |= await UpnpUnmapAsync(proto, externalPort, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 两种协议都失败时返回 false。
        }

        if (removed)
        {
            lock (_gate)
            {
                _mappings.RemoveAll(m => m.Protocol == proto && m.ExternalPort == externalPort);
            }

            Save();
        }

        return removed;
    }

    private static string NormalizeProtocol(string protocol)
        => (protocol ?? "").Trim().ToLowerInvariant() switch
        {
            "tcp" => "tcp",
            "udp" => "udp",
            _ => throw new ArgumentException(L10n.T("protocol 仅支持 tcp 或 udp"), nameof(protocol))
        };

    private PortMapping Register(PortMapping mapping)
    {
        lock (_gate)
        {
            _mappings.RemoveAll(m => m.Protocol == mapping.Protocol && m.ExternalPort == mapping.ExternalPort);
            _mappings.Add(mapping);
            LastError = null;
        }

        Save();
        return mapping;
    }

    // MARK: - 网关发现

    private static IPAddress? DefaultGateway()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var gateway in nic.GetIPProperties().GatewayAddresses)
            {
                if (gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(gateway.Address))
                {
                    return gateway.Address;
                }
            }
        }

        return null;
    }

    private static IPAddress? LocalIPv4()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(unicast.Address) &&
                    !IPAddress.Any.Equals(unicast.Address))
                {
                    return unicast.Address;
                }
            }
        }

        return null;
    }

    // MARK: - NAT-PMP (RFC 6886)

    private static async Task<string> NatPmpMapAsync(
        string protocol, int internalPort, int externalPort, int lifetime, CancellationToken cancellationToken)
    {
        var gateway = DefaultGateway() ?? throw new InvalidOperationException(L10n.T("找不到默认网关"));
        var opcode = protocol == "udp" ? 1 : 2;
        var request = new byte[12];
        request[0] = 0;
        request[1] = (byte)opcode;
        request[4] = (byte)(internalPort >> 8);
        request[5] = (byte)internalPort;
        request[6] = (byte)(externalPort >> 8);
        request[7] = (byte)externalPort;
        WriteUInt32(request, 8, (uint)lifetime);

        var response = await NatPmpExchangeAsync(gateway, request, cancellationToken).ConfigureAwait(false);
        if (response.Length < 16 || response[0] != 0 || response[1] != (byte)(128 + opcode))
        {
            throw new InvalidOperationException(L10n.T("NAT-PMP 网关无有效响应或协议版本不支持"));
        }

        var code = (response[2] << 8) | response[3];
        if (code != 0)
        {
            throw new InvalidOperationException(L10n.T("NAT-PMP 拒绝映射（result code {0}）", code));
        }

        return FormatIp(response, 8);
    }

    private static async Task<bool> NatPmpUnmapAsync(
        string protocol, int internalPort, int externalPort, CancellationToken cancellationToken)
    {
        var gateway = DefaultGateway() ?? throw new InvalidOperationException(L10n.T("找不到默认网关"));
        var opcode = protocol == "udp" ? 1 : 2;
        var request = new byte[12];
        request[0] = 0;
        request[1] = (byte)opcode;
        request[4] = (byte)(internalPort >> 8);
        request[5] = (byte)internalPort;
        request[6] = (byte)(externalPort >> 8);
        request[7] = (byte)externalPort;
        // lifetime = 0 表示删除指定映射（RFC 6886）。
        var response = await NatPmpExchangeAsync(gateway, request, cancellationToken).ConfigureAwait(false);
        return response.Length >= 16 && response[0] == 0 && response[1] == (byte)(128 + opcode) &&
               ((response[2] << 8) | response[3]) == 0;
    }

    private static async Task<byte[]> NatPmpExchangeAsync(IPAddress gateway, byte[] request, CancellationToken cancellationToken)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        udp.Client.ReceiveTimeout = 3000;
        await udp.SendAsync(request, request.Length, new IPEndPoint(gateway, NatPmpPort)).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var reply = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
        return reply.Buffer;
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static string FormatIp(byte[] buffer, int offset)
        => $"{buffer[offset]}.{buffer[offset + 1]}.{buffer[offset + 2]}.{buffer[offset + 3]}";

    // MARK: - UPnP IGD (SSDP + SOAP)

    private sealed record UpnpService(Uri ControlUrl, string ServiceType);

    private static async Task<UpnpService> DiscoverUpnpAsync(CancellationToken cancellationToken)
    {
        var message =
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            "MX: 2\r\n" +
            "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n" +
            "\r\n";
        var payload = Encoding.ASCII.GetBytes(message);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        await udp.SendAsync(payload, payload.Length, new IPEndPoint(SsdpMulticast, SsdpPort)).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));

        while (true)
        {
            var reply = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(reply.Buffer);
            var location = ExtractHeader(text, "LOCATION");
            if (string.IsNullOrWhiteSpace(location) || !Uri.TryCreate(location, UriKind.Absolute, out var locationUri))
            {
                continue;
            }

            try
            {
                var xml = await Http.GetStringAsync(locationUri, cancellationToken).ConfigureAwait(false);
                var service = ParseService(locationUri, xml);
                if (service is not null)
                {
                    return service;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(L10n.T("UPnP 设备描述读取失败：{0}", ex.Message), ex);
            }
        }
    }

    private static string? ExtractHeader(string text, string name)
    {
        foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && string.Equals(line[..colon].Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }

    private static UpnpService? ParseService(Uri baseUri, string xml)
    {
        var document = XDocument.Parse(xml);
        foreach (var service in document.Descendants().Where(e => e.Name.LocalName == "service"))
        {
            var type = service.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value.Trim() ?? "";
            var control = service.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value.Trim() ?? "";
            if (!type.Contains("WANIPConnection:1", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("WANPPPConnection:1", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(control))
            {
                continue;
            }

            var controlUri = Uri.TryCreate(control, UriKind.Absolute, out var absolute)
                ? absolute
                : new Uri(baseUri, control);
            return new UpnpService(controlUri, type);
        }

        return null;
    }

    private static async Task<string> UpnpMapAsync(
        string protocol, int internalPort, int externalPort, int lifetime, CancellationToken cancellationToken)
    {
        var service = await DiscoverUpnpAsync(cancellationToken).ConfigureAwait(false);
        var client = LocalIPv4()?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(client))
        {
            throw new InvalidOperationException(L10n.T("无法确定用于 UPnP 映射的本机 IPv4 地址"));
        }

        var response = await SoapPostAsync(service, "AddPortMapping", new[]
        {
            ("NewRemoteHost", ""),
            ("NewExternalPort", externalPort.ToString(CultureInfo.InvariantCulture)),
            ("NewProtocol", protocol.ToUpperInvariant()),
            ("NewInternalPort", internalPort.ToString(CultureInfo.InvariantCulture)),
            ("NewInternalClient", client),
            ("NewEnabled", "1"),
            ("NewPortMappingDescription", "Siphon"),
            ("NewLeaseDuration", lifetime.ToString(CultureInfo.InvariantCulture))
        }, cancellationToken).ConfigureAwait(false);

        var ip = ExtractXmlValue(response, "NewExternalIPAddress");
        if (string.IsNullOrWhiteSpace(ip))
        {
            try
            {
                var info = await SoapPostAsync(service, "GetExternalIPAddress",
                    Array.Empty<(string, string)>(), cancellationToken).ConfigureAwait(false);
                ip = ExtractXmlValue(info, "NewExternalIPAddress");
            }
            catch
            {
                // 映射本身已成功，外部 IP 查询失败不影响端口映射结果。
            }
        }

        return ip ?? "";
    }

    private static async Task<bool> UpnpUnmapAsync(string protocol, int externalPort, CancellationToken cancellationToken)
    {
        var service = await DiscoverUpnpAsync(cancellationToken).ConfigureAwait(false);
        await SoapPostAsync(service, "DeletePortMapping", new[]
        {
            ("NewRemoteHost", ""),
            ("NewExternalPort", externalPort.ToString(CultureInfo.InvariantCulture)),
            ("NewProtocol", protocol.ToUpperInvariant())
        }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<string> SoapPostAsync(
        UpnpService service, string action, IReadOnlyList<(string Name, string Value)> arguments,
        CancellationToken cancellationToken)
    {
        XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
        XNamespace urn = service.ServiceType;
        var body = new XElement(soap + "Body",
            new XElement(urn + action,
                arguments.Select(a => new XElement(urn + a.Name, a.Value))));
        var envelope = new XElement(soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "s", soap.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "u", urn.NamespaceName),
            new XAttribute(soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            body);

        using var request = new HttpRequestMessage(HttpMethod.Post, service.ControlUrl)
        {
            Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml")
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{service.ServiceType}#{action}\"");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || text.Contains("<fault", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                L10n.T("UPnP {0} 失败（HTTP {1}）：{2}", action, (int)response.StatusCode, Trim(text, 240)));
        }

        return text;
    }

    private static string? ExtractXmlValue(string xml, string elementName)
    {
        try
        {
            return XDocument.Parse(xml).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == elementName)?.Value.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string Trim(string text, int max)
    {
        var value = text.Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    // MARK: - 持久化

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(SiphonPaths.Root);
            List<PortMapping> snapshot;
            lock (_gate)
            {
                snapshot = _mappings.ToList();
            }

            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, Json.Options), new UTF8Encoding(false));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 端口映射持久化失败：{0}", ex.Message));
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_file))
            {
                return;
            }

            var saved = JsonSerializer.Deserialize<List<PortMapping>>(
                File.ReadAllText(_file, Encoding.UTF8), Json.Options);
            if (saved is null)
            {
                return;
            }

            lock (_gate)
            {
                _mappings.AddRange(saved);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(L10n.T("[Siphon] 端口映射读取失败：{0}", ex.Message));
        }
    }
}

// MARK: - IFeatureService 服务

public sealed class PortmapAddService : IFeatureService
{
    public string Name => "portmap-add";
    public string Description => L10n.T("通过 NAT-PMP 或 UPnP 添加端口映射（无路由器时明确失败）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var protocol = FeatureResult.String(args, "protocol", "tcp");
        var internalPort = FeatureResult.Int(args, "internalPort");
        var externalPort = FeatureResult.Int(args, "externalPort", 0);
        var lifetime = FeatureResult.Int(args, "lifetime", 7200);
        try
        {
            var mapping = await PortMapper.Shared.MapAsync(
                protocol, internalPort, externalPort > 0 ? externalPort : null, lifetime, cancellationToken)
                .ConfigureAwait(false);
            return FeatureResult.Ok(node =>
            {
                node["protocol"] = mapping.Protocol;
                node["internalPort"] = mapping.InternalPort;
                node["externalPort"] = mapping.ExternalPort;
                node["method"] = mapping.Method;
                node["externalIp"] = mapping.ExternalIp;
            });
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}

public sealed class PortmapRemoveService : IFeatureService
{
    public string Name => "portmap-remove";
    public string Description => L10n.T("删除已添加的端口映射（NAT-PMP / UPnP）");

    public async Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var protocol = FeatureResult.String(args, "protocol", "tcp");
        var externalPort = FeatureResult.Int(args, "externalPort");
        if (externalPort <= 0)
        {
            return FeatureResult.Fail(L10n.T("externalPort 必须大于 0"));
        }

        try
        {
            var removed = await PortMapper.Shared.UnmapAsync(protocol, externalPort, cancellationToken).ConfigureAwait(false);
            return FeatureResult.Ok(node => node["removed"] = removed);
        }
        catch (Exception ex)
        {
            return FeatureResult.FromException(ex);
        }
    }
}
