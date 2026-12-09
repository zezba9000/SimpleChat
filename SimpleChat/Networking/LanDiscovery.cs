using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SimpleChat.Networking;

// A hint about a listening port, not a TCP authentication mechanism. The wire
// format has no host/address field, display name, or plaintext peer ID.
internal sealed class LanDiscovery(int groupPort = 49783, int ttl = 1, Func<LanInterface[]>? interfaces = null)
{
    private static readonly IPAddress Group = IPAddress.Parse("239.255.83.67");
    private static ReadOnlySpan<byte> Magic => "SC-LAN01"u8;
    private const int Size = 8 + 16 + 2 + 16;
    private readonly ConcurrentDictionary<string, string> _known = new();
    private readonly Func<LanInterface[]> _interfaces = interfaces ?? LanInterface.Enumerate;

    internal void Remember(string id) => _known[Key(id)] = id;
    internal void Forget(string id) => _known.TryRemove(Key(id), out _);
    internal bool Recognizes(string id) => _known.ContainsKey(Key(id));

    private static string Key(string id) => Convert.ToHexString(Fingerprint(id));
    private static byte[] Fingerprint(string id) => SHA256.HashData(Encoding.UTF8.GetBytes(id))[..16];

    internal static byte[] Announce(string id, IPAddress source, int port)
    {
        var packet = new byte[Size];
        Magic.CopyTo(packet);
        Fingerprint(id).CopyTo(packet, 8);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), checked((ushort)port));
        Tag(id, source, packet.AsSpan(0, 26)).CopyTo(packet, 26);
        return packet;
    }

    // Bind the hint to the observed source and port. Copying a beacon cannot
    // redirect a known peer's automatic TCP hello (which contains its ID/key)
    // to some other machine or port. IDs are shared with previously paired peers.
    private static byte[] Tag(string id, IPAddress source, ReadOnlySpan<byte> header)
    {
        Span<byte> data = stackalloc byte[30];
        header.CopyTo(data);
        source.GetAddressBytes().CopyTo(data[26..]);
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(id), data)[..16];
    }

    internal bool TryRead(ReadOnlySpan<byte> packet, IPAddress source, LanInterface link, out string? id, out int port)
    {
        id = null;
        port = 0;
        if (packet.Length != Size || !packet.StartsWith(Magic) || source.AddressFamily != AddressFamily.InterNetwork || !link.IsOnLink(source) ||
            !_known.TryGetValue(Convert.ToHexString(packet.Slice(8, 16)), out var known) ||
            !CryptographicOperations.FixedTimeEquals(packet[26..], Tag(known, source, packet[..26])))
            return false;
        port = BinaryPrimitives.ReadUInt16BigEndian(packet[24..]);
        id = known;
        return port != 0;
    }

    internal async Task RunAsync(string identity, int listenPort, Action<string, PeerRoute> found, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var links = _interfaces().Where(l => l.Multicast).ToArray();
                if (links.Length != 0)
                    await RunOnLinksAsync(links, identity, listenPort, found, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or NetworkInformationException
                                       or PlatformNotSupportedException)
            {
                // Multicast may be disabled, the port occupied, or Wi-Fi changing.
                // The independent saved-endpoint TCP retry loop remains available.
            }
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }

    private async Task RunOnLinksAsync(LanInterface[] links, string identity, int listenPort,
        Action<string, PeerRoute> found, CancellationToken ct)
    {
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.ExclusiveAddressUse = false;
        receiver.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
        receiver.Bind(new IPEndPoint(IPAddress.Any, groupPort));
        var joined = new List<LanInterface>();
        foreach (var link in links.DistinctBy(l => l.Index))
        {
            try
            {
                receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                    new MulticastOption(Group, link.Address));
                joined.AddRange(links.Where(l => l.Index == link.Index));
            }
            catch (SocketException) { /* other interfaces may work */ }
        }
        if (joined.Count == 0) return;

        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receive = ReceiveAsync(receiver, joined, found, cycle.Token);
        try
        {
            for (var round = 0; !receive.IsCompleted; round++)
            {
                if (!_known.IsEmpty)
                {
                    foreach (var link in joined)
                    {
                        try
                        {
                            using var sender = new UdpClient(new IPEndPoint(link.Address, 0));
                            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                                link.Address.GetAddressBytes());
                            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, ttl);
                            await sender.SendAsync(Announce(identity, link.Address, listenPort),
                                new IPEndPoint(Group, groupPort), ct).ConfigureAwait(false);
                        }
                        catch (SocketException) { /* do not abandon the other NICs */ }
                    }
                }
                // Short startup burst, then a single fixed-size beacon per link
                // every 20 seconds. Refresh memberships after DHCP / Wi-Fi changes.
                await Task.Delay(TimeSpan.FromSeconds(round < 2 ? 2 : 20), ct).ConfigureAwait(false);
                if (!links.SequenceEqual(_interfaces().Where(l => l.Multicast))) break;
            }
        }
        finally
        {
            await cycle.CancelAsync().ConfigureAwait(false);
            try { await receive.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    private async Task ReceiveAsync(Socket socket, List<LanInterface> links, Action<string, PeerRoute> found,
        CancellationToken ct)
    {
        var buffer = new byte[Size + 1];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveMessageFromResult result;
            try { result = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { continue; }
            if (result.ReceivedBytes != Size || result.SocketFlags.HasFlag(SocketFlags.Truncated) ||
                !Group.Equals(result.PacketInformation.Address)) continue;
            var source = ((IPEndPoint)result.RemoteEndPoint).Address;
            var link = links.FirstOrDefault(l => (l.Index == result.PacketInformation.Interface ||
                result.PacketInformation.Interface == 0) && l.IsOnLink(source));
            if (link is not null && TryRead(buffer.AsSpan(0, Size), source, link, out var id, out var port))
                found(id!, new PeerRoute(new IPEndPoint(source, port), link.Address));
        }
    }
}
