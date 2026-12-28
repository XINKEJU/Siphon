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


public sealed record NetworkInterfaceInfo(
    string Name,
    string Description,
    string Status,
    bool IsLoopback,
    IReadOnlyList<string> Addresses);

/// <summary>枚举网卡与本地 IP，并按指定本地地址创建已绑定 Socket。</summary>


/// <summary>枚举网卡与本地 IP，并按指定本地地址创建已绑定 Socket。</summary>
public static class NetworkInterfaces
{
    public static IReadOnlyList<NetworkInterfaceInfo> Enumerate()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Select(nic =>
            {
                var addresses = nic.GetIPProperties().UnicastAddresses
                    .Select(info => info.Address.ToString())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                return new NetworkInterfaceInfo(
                    nic.Name,
                    nic.Description,
                    nic.OperationalStatus.ToString(),
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback,
                    addresses);
            })
            .ToArray();
    }

    /// <summary>创建绑定到 local:port 的 Socket（port=0 表示由系统分配）。</summary>
    public static Socket CreateBoundSocket(
        IPAddress local,
        SocketType socketType = SocketType.Stream,
        ProtocolType protocolType = ProtocolType.Tcp,
        int port = 0,
        bool reuseAddress = false)
    {
        ArgumentNullException.ThrowIfNull(local);
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, L10n.T("端口必须在 0-65535 之间"));
        }

        var socket = new Socket(local.AddressFamily, socketType, protocolType);
        try
        {
            if (reuseAddress)
            {
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }

            socket.Bind(new IPEndPoint(local, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

// MARK: - IFeatureService 服务


public sealed class NetworkInterfacesService : IFeatureService
{
    public string Name => "network-interfaces";
    public string Description => L10n.T("枚举本机网卡、状态与本地 IP 地址");

    public Task<JsonObject> InvokeAsync(JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var array = new JsonArray();
            foreach (var nic in NetworkInterfaces.Enumerate())
            {
                var addresses = new JsonArray();
                foreach (var address in nic.Addresses)
                {
                    addresses.Add(address);
                }

                array.Add(new JsonObject
                {
                    ["name"] = nic.Name,
                    ["description"] = nic.Description,
                    ["status"] = nic.Status,
                    ["isLoopback"] = nic.IsLoopback,
                    ["addresses"] = addresses
                });
            }

            return Task.FromResult(FeatureResult.Ok(node => node["interfaces"] = array));
        }
        catch (Exception ex)
        {
            return Task.FromResult(FeatureResult.FromException(ex));
        }
    }
}

/// <summary>0.6.0：检视按任务代理值如何翻译到 aria2 / 原生引擎。</summary>

