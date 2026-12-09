using System.Net;
using System.Net.Sockets;
using SimpleChat.Models;

namespace SimpleChat.Networking;

internal sealed record PeerRoute(IPEndPoint Remote, IPAddress? LocalAddress = null);

// Accessed under ConnectionManager's gate. Hints never change saved state;
// only an authenticated socket can update the known-peer record in SQLite.
internal sealed class ReconnectRoutes
{
    private const int MaxHints = 4;
    private readonly Dictionary<string, List<(PeerRoute Route, long Seen)>> _hints = new();
    private readonly Dictionary<string, List<IPEndPoint>> _rejected = new();

    internal bool Observe(string id, PeerRoute route)
    {
        if (!_hints.TryGetValue(id, out var hints)) _hints[id] = hints = [];
        var now = Environment.TickCount64;
        hints.RemoveAll(r => now - r.Seen > 90_000);
        var existing = hints.FindIndex(r => r.Route == route);
        if (existing >= 0)
        {
            hints[existing] = (route, now);
            return false;
        }
        if (hints.Count == MaxHints) hints.RemoveAt(0);
        hints.Add((route, now));
        return true;
    }

    internal void Reject(string id, IPEndPoint endpoint)
    {
        // A stale endpoint can now belong to another person. Stop dialing
        // that endpoint, not the identity's newly discovered LAN address.
        if (!_rejected.TryGetValue(id, out var rejected)) _rejected[id] = rejected = [];
        if (rejected.Contains(endpoint)) return;
        if (rejected.Count == 2 * MaxHints) rejected.RemoveAt(0);
        rejected.Add(endpoint);
    }

    internal void Connected(string id) => _rejected.Remove(id);

    internal void Forget(string id)
    {
        _hints.Remove(id);
        _rejected.Remove(id);
    }

    internal bool IsRejected(string id, IPEndPoint endpoint) =>
        _rejected.TryGetValue(id, out var rejected) && rejected.Contains(endpoint);

    internal PeerRoute[] Candidates(KnownPeer peer)
    {
        List<PeerRoute> routes = [];
        if (_hints.TryGetValue(peer.PeerId, out var hints))
            routes.AddRange(hints.Where(r => Environment.TickCount64 - r.Seen <= 90_000)
                .OrderByDescending(r => r.Seen).Select(r => r.Route));
        if (peer.LastPort is > 0 and <= 65535 && IPAddress.TryParse(peer.LastHost, out var ip) && IsIndividualAddress(ip))
        {
            var saved = new IPEndPoint(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip, peer.LastPort.Value);
            // A saved endpoint uses the OS routing table even if a hinted
            // interface was valid when observed but has since disconnected.
            routes.Add(new(saved));
        }
        if (_rejected.TryGetValue(peer.PeerId, out var rejected))
            routes.RemoveAll(route => rejected.Contains(route.Remote));
        return routes.ToArray();
    }

    private static bool IsIndividualAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? address.GetAddressBytes()[0] is > 0 and < 224
            : !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6Multicast;
    }
}
