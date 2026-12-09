using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SimpleChat.Networking;

internal sealed record LanInterface(IPAddress Address, int Prefix, int Index, bool HasGateway, bool Multicast)
{
    internal bool IsOnLink(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork || Prefix is <= 0 or > 32)
            return false;
        var bytes = address.GetAddressBytes();
        if (bytes[0] is 0 or 127 or >= 224) return false;
        var ip = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
        var mask = uint.MaxValue << (32 - Prefix);
        // /31 point-to-point links and /32 host routes have no broadcast address.
        return (ip & mask) == (local & mask) &&
            (Prefix >= 31 || ((ip & ~mask) != 0 && (ip & ~mask) != ~mask));
    }

    internal static LanInterface[] Enumerate()
    {
        var links = new List<LanInterface>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                    !nic.Supports(NetworkInterfaceComponent.IPv4))
                    continue;
                try
                {
                    var properties = nic.GetIPProperties();
                    var index = properties.GetIPv4Properties()?.Index;
                    if (index is null) continue;
                    var gateway = false;
                    try
                    {
                        gateway = properties.GatewayAddresses.Any(g =>
                            g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    }
                    catch (PlatformNotSupportedException) { /* gateway metadata is only a display preference */ }
                    foreach (var unicast in properties.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(unicast.Address))
                            links.Add(new(unicast.Address, unicast.PrefixLength, index.Value, gateway, nic.SupportsMulticast));
                    }
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
                { /* unavailable interface */ }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        { /* manual / loopback TCP still works */ }
        return links.OrderByDescending(link => link.HasGateway)
            .ThenBy(link => link.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .ThenBy(link => link.Index).ThenBy(link => link.Address.ToString(), StringComparer.Ordinal).ToArray();
    }

    internal static IPAddress SelectLocalAddress(LanInterface[] links, IPAddress? connected, IPAddress? mapped)
    {
        if (connected is not null && links.Any(l => l.Address.Equals(connected))) return connected;
        if (mapped is not null && links.Any(l => l.Address.Equals(mapped))) return mapped;
        var gateways = links.Where(l => l.HasGateway).ToArray();
        if (gateways.Length > 1)
        {
            // UDP Connect only asks the kernel which local address its route
            // would use. No datagram is sent and no outside host is contacted.
            try
            {
                using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                route.Connect(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 9));
                if (route.LocalEndPoint is IPEndPoint local && gateways.Any(l => l.Address.Equals(local.Address)))
                    return local.Address;
            }
            catch (SocketException) { }
        }
        return gateways.FirstOrDefault()?.Address ?? links.FirstOrDefault()?.Address ?? IPAddress.Loopback;
    }
}
