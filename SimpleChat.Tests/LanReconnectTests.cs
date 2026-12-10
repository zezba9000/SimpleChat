using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Reign;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;
using Xunit.Abstractions;

namespace SimpleChat.Tests;

public sealed class LanReconnectTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task IdleTcpSessionsProbeForLostPeers()
    {
        using var listener = Listen(0);
        using var caller = new TcpClient();
        using var ct = new CancellationTokenSource(Timeout);
        await caller.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct.Token);
        using var accepted = await listener.AcceptTcpClientAsync(ct.Token);
        await using var connection = new PeerConnection(accepted, isInbound: true);
        Assert.NotEqual(0, (int)accepted.Client.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
    }

    [Fact]
    public async Task AcceptAndSavedPeerRetryWorkWhileBothRouterMappingsArePending()
    {
        await using var a = new Profile();
        await using var b = new Profile();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bMapping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aMapping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PortMapper DelayedMapper(TaskCompletionSource started) => new(async (port, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new OpenedNATDevice(null!, IPAddress.Loopback, IPAddress.Parse("203.0.113.8"),
                new IPEndPoint(IPAddress.Loopback, 1), false, false, port);
        });

        await b.Open(DelayedMapper(bMapping)).StartAsync().WaitAsync(Timeout);
        await bMapping.Task.WaitAsync(Timeout);
        a.Remember(b.Id, IPAddress.Loopback, b.Manager.LocalPort);
        using var blockedDiscovery = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
        blockedDiscovery.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        var udpPort = ((IPEndPoint)blockedDiscovery.Client.LocalEndPoint!).Port;
        var manager = a.Open(DelayedMapper(aMapping), new LanDiscovery(udpPort, ttl: 0));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.PortMappingChanged += (_, _) => changed.TrySetResult();
        await manager.StartAsync().WaitAsync(Timeout);
        await aMapping.Task.WaitAsync(Timeout);
        var connections = await Task.WhenAll(a.Connected.Task, b.Connected.Task).WaitAsync(Timeout);
        Assert.False(connections[0].IsInbound);
        Assert.True(connections[1].IsInbound);
        Assert.Equal(1, b.Prompts); // Unknown callers still require consent during NAT discovery.
        Assert.Null(manager.ExternalEndpoint);
        Assert.False(changed.Task.IsCompleted);
        release.SetResult();
        await changed.Task.WaitAsync(Timeout);
        Assert.Equal($"203.0.113.8:{manager.LocalPort}", manager.ExternalEndpoint);
    }

    [Fact]
    public void DiscoveryOnlyUsesKnownIdentitiesAndObservedOnLinkSource()
    {
        var link = new LanInterface(IPAddress.Parse("192.0.2.7"), 24, 1, true, true);
        var source = IPAddress.Parse("192.0.2.33");
        var discovery = new LanDiscovery();
        const string known = "known-client";
        discovery.Remember(known);
        var good = LanDiscovery.Announce(known, source, 53000);
        Assert.True(discovery.TryRead(good, source, link, out var peer, out var port));
        Assert.Equal((known, 53000), (peer, port));
        Assert.False(discovery.TryRead(good, IPAddress.Parse("192.0.2.34"), link, out _, out _));
        foreach (var ip in new[] { "192.0.2.0", "192.0.2.255", "198.51.100.1", "127.0.0.1", "239.255.83.67" })
        {
            var other = IPAddress.Parse(ip);
            Assert.False(discovery.TryRead(LanDiscovery.Announce(known, other, 53000), other, link, out _, out _));
        }
        Assert.False(discovery.TryRead(LanDiscovery.Announce("unpaired", source, 53000), source, link, out _, out _));
        Assert.False(discovery.TryRead(good.Concat(new byte[] { 0 }).ToArray(), source, link, out _, out _));
        var altered = (byte[])good.Clone();
        altered[25] ^= 1;
        Assert.False(discovery.TryRead(altered, source, link, out _, out _));
        // The interface used by a working TCP route wins over enumeration order.
        var otherLink = new LanInterface(IPAddress.Parse("10.0.0.7"), 24, 2, false, true);
        Assert.Equal(link.Address, LanInterface.SelectLocalAddress([otherLink, link], null, null));
        Assert.Equal(otherLink.Address, LanInterface.SelectLocalAddress([link, otherLink], otherLink.Address, link.Address));
    }

    [Fact]
    public void RejectedAddressDoesNotSuppressNewRouteOrOverwriteSavedRecord()
    {
        var routes = new ReconnectRoutes();
        var peer = new KnownPeer { PeerId = "known", DisplayName = "Known", LastHost = "192.0.2.10", LastPort = 50000 };
        var old = Assert.Single(routes.Candidates(peer));
        routes.Reject(peer.PeerId, old.Remote);
        Assert.Empty(routes.Candidates(peer));
        var current = new PeerRoute(IPEndPoint.Parse("192.0.2.25:50009"), IPAddress.Parse("192.0.2.12"));
        Assert.True(routes.Observe(peer.PeerId, current));
        Assert.Equal(current, Assert.Single(routes.Candidates(peer)));
        var noSavedAddress = new KnownPeer { PeerId = peer.PeerId, DisplayName = peer.DisplayName };
        Assert.Equal(current, Assert.Single(routes.Candidates(noSavedAddress)));
        Assert.Equal(("192.0.2.10", (int?)50000), (peer.LastHost, peer.LastPort));
        routes.Reject(peer.PeerId, current.Remote);
        Assert.False(routes.Observe(peer.PeerId, current)); // repeated beacon cannot force another failed handshake
        Assert.Empty(routes.Candidates(peer));
    }

    [LanFact]
    public async Task HostOnlyMulticastRecoversRestartedProfilesWithStaleHostsAndOccupiedListenPorts()
    {
        var link = LanInterface.Enumerate().First(l => l.Multicast);
        var ip = link.Address;
        await using var a = new Profile();
        await using var b = new Profile();
        await Task.WhenAll(a.Open().StartAsync(), b.Open().StartAsync());
        await a.Manager.ConnectAsync(ip.ToString(), b.Manager.LocalPort);
        await Task.WhenAll(a.Connected.Task, b.Connected.Task).WaitAsync(Timeout);
        Assert.Equal(1, b.Prompts);
        var aPort = a.Manager.LocalPort;
        var bPort = b.Manager.LocalPort;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Manager.PeerDisconnected += (_, _) => disconnected.TrySetResult();
        await a.StopAsync();
        // B is the passive closer: TIME_WAIT belongs to the caller's ephemeral
        // port, so we can deterministically occupy both listen ports on Unix too.
        await disconnected.Task.WaitAsync(Timeout);
        await b.StopAsync();
        using var occupiedA = Listen(aPort);
        using var occupiedB = Listen(bPort);

        // Real SQLite profiles, but the prior address/port no longer works in
        // either direction. Only loopback and our own adapter are ever dialed.
        // TTL 0 uses the real multicast stack without sending onto the network.
        using var chooseGroupPort = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        var groupPort = ((IPEndPoint)chooseGroupPort.Client.LocalEndPoint!).Port;
        chooseGroupPort.Close();
        var am = a.Open(discovery: new LanDiscovery(groupPort, ttl: 0, () => [link]));
        var bm = b.Open(discovery: new LanDiscovery(groupPort, ttl: 0, () => [link]));
        a.Remember(b.Id, IPAddress.Loopback, bPort);
        b.Remember(a.Id, IPAddress.Loopback, aPort);
        using var ct = new CancellationTokenSource(Timeout);
        await am.StartAsync(ct.Token);
        // Prove the original A→B route was rejected for an identity mismatch,
        // not just temporarily offline. This must not suppress a new route to B.
        using (var wrong = await occupiedB.AcceptTcpClientAsync(ct.Token))
        {
            var stream = wrong.GetStream();
            var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, ct.Token));
            Assert.Equal(b.Id, hello.ExpectedPeerId);
            var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
            await MessageFramer.WriteFrameAsync(stream,
                new AuthAcceptMessage { PeerId = "other", DisplayName = "Other", AppVersion = AppRelease.Version }, cipher, ct.Token);
            Assert.Null(await MessageFramer.ReadFrameAsync(stream, cipher, ct.Token));
            Assert.Null(am.GetConnection(b.Id));
            Assert.Equal("127.0.0.1", a.Peers.GetById(b.Id)!.LastHost);
        }
        await bm.StartAsync(ct.Token);
        // Both prior ports stay occupied until the verified session is active.
        var connections = await Task.WhenAll(a.Connected.Task, b.Connected.Task).WaitAsync(ct.Token);
        foreach (var connection in connections)
        {
            var observed = connection.RemoteEndPoint!.Address;
            Assert.Equal(ip, observed.IsIPv4MappedToIPv6 ? observed.MapToIPv4() : observed);
        }
        Assert.NotEqual(aPort, am.LocalPort);
        Assert.NotEqual(bPort, bm.LocalPort);
        Assert.Equal($"{ip}:{am.LocalPort}", am.LocalEndpoint);
        Assert.Equal(0, a.Prompts + b.Prompts);
        Assert.Single(am.ActiveConnections);
        Assert.Single(bm.ActiveConnections);
        Assert.Equal(am.LocalPort, b.Peers.GetById(a.Id)!.LastPort);
        Assert.Equal(bm.LocalPort, a.Peers.GetById(b.Id)!.LastPort);
        Assert.Equal(ip, IPAddress.Parse(a.Peers.GetById(b.Id)!.LastHost!).MapToIPv4());
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bm.MessageReceived += (_, args) =>
        {
            if (args.Message is TextMessage message) received.TrySetResult(message.Text);
        };
        await connections[0].SendAsync(new TextMessage { MessageId = "test", Text = "back on LAN" }, ct.Token);
        Assert.Equal("back on LAN", await received.Task.WaitAsync(ct.Token));
        output.WriteLine($"Verified two profiles over {ip}; restored listen ports {aPort}→{am.LocalPort}, {bPort}→{bm.LocalPort}.");
    }

    private sealed class LanFactAttribute : FactAttribute
    {
        public LanFactAttribute()
        {
            if (!LanInterface.Enumerate().Any(l => l.Multicast))
                Skip = "Requires a non-loopback, multicast-capable IPv4 interface.";
        }
    }

    private static TcpListener Listen(int port)
    {
        var listener = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    private sealed class Profile : IAsyncDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("SimpleChatLan-");
        private AppDatabase? _db;
        private LocalIdentity _identity = null!;
        internal KnownPeerStore Peers { get; private set; } = null!;
        internal ConnectionManager Manager { get; private set; } = null!;
        internal string Id => _identity.PeerId;
        internal TaskCompletionSource<PeerConnection> Connected { get; private set; } = null!;
        internal int Prompts;

        internal Profile() => Load();
        private void Load()
        {
            _db = new AppDatabase(Path.Combine(_dir.FullName, "state.db"));
            Peers = new KnownPeerStore(_db);
            _identity = new LocalIdentityStore(_db).GetOrCreate();
        }

        internal ConnectionManager Open(PortMapper? mapper = null, LanDiscovery? discovery = null)
        {
            if (_db is null) Load();
            Manager = new(Peers, _identity, mapper, discovery);
            Connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Prompts = 0;
            Manager.PeerConnected += (_, peer) => Connected.TrySetResult(peer);
            Manager.IncomingConnection += (_, request) =>
            {
                Interlocked.Increment(ref Prompts);
                request.Decision.TrySetResult(true);
            };
            return Manager;
        }

        internal void Remember(string id, IPAddress ip, int port) => Peers.Upsert(new KnownPeer
        {
            PeerId = id, DisplayName = id, LastHost = ip.ToString(), LastPort = port, CreatedUtc = DateTimeOffset.UtcNow
        });

        internal async Task StopAsync()
        {
            if (_db is null) return;
            if (Manager is not null) await Manager.DisposeAsync();
            SqliteConnection.ClearPool(_db.Connection);
            _db.Dispose();
            _db = null;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _dir.Delete(true);
        }
    }
}
