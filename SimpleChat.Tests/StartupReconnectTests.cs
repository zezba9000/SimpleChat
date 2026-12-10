using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;

namespace SimpleChat.Tests;

public sealed class StartupReconnectTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    [Theory]
    [InlineData("127.0.0.1", 50000)]
    [InlineData("192.168.3.2", 50000)]
    [InlineData("::ffff:172.24.0.1", 50000)]
    [InlineData("203.0.113.42", 51000)]
    public void InboundUsesPortForObservedRoute(string address, int expected)
    {
        var hello = new AuthHelloMessage
        {
            AppVersion = AppRelease.Version,
            PeerId = "id", DisplayName = "name", SessionKeyBase64 = "", ListenPort = 50000, PublicPort = 51000
        };
        Assert.Equal(expected, hello.ReconnectPortFor(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartingEitherPartyReconnectsWithoutPrompt(bool restartOriginalCaller)
    {
        await using var a = new Node();
        await using var b = new Node();
        await PairAsync(a, b);
        var (restarting, online) = restartOriginalCaller ? (a, b) : (b, a);
        var port = restarting.Manager.LocalPort;
        var peerId = restarting.Id;

        // Isolate this direction: the still-running peer cannot dial back.
        // In particular, the original acceptor must be able to redial the caller.
        online.Remember(peerId, 0);
        await restarting.StopAsync();
        await Until(() => online.Disconnects == 1);
        restarting.Open();
        await restarting.Manager.StartAsync();
        await Until(() => restarting.Connects == 1 && online.Connects == 2);

        Assert.Equal(port, restarting.Manager.LocalPort);
        Assert.Equal(peerId, restarting.Id);
        Assert.Equal(0, restarting.Prompts);
        Assert.False(restarting.Manager.GetConnection(online.Id)!.IsInbound);
        Assert.Equal(port, online.Peers.GetById(peerId)!.LastPort);
        await ExchangeTextAsync(restarting, online);
    }

    [Fact]
    public async Task StillRunningPeerRedialsWhenOnlyTheRestartedPeerIsReachable()
    {
        await using var caller = new Node();
        await using var host = new Node();
        await PairAsync(caller, host);
        await host.StopAsync();
        await Until(() => caller.Disconnects == 1);
        host.Open();
        // A known peer behind a firewall may have no usable return endpoint.
        host.Remember(caller.Id, 0);
        await host.Manager.StartAsync();
        await Until(() => host.Connects == 1 && caller.Connects == 2);
        Assert.True(host.Manager.GetConnection(caller.Id)!.IsInbound);
        Assert.Equal(0, host.Prompts);
        await ExchangeTextAsync(caller, host);
    }

    [Fact]
    public async Task BothStartTogetherAndDuplicateDialDoesNotDropActiveChat()
    {
        await using var a = new Node();
        await using var b = new Node();
        await PairAsync(a, b);
        await Task.WhenAll(a.StopAsync(), b.StopAsync());
        a.Open();
        b.Open();
        await Task.WhenAll(a.Manager.StartAsync(), b.Manager.StartAsync());
        await Until(() => a.Connects == 1 && b.Connects == 1);

        var original = a.Manager.GetConnection(b.Id);
        // Force a second handshake on the same pair; it must not replace the first.
        using var duplicate = await SendHelloAsync(b.Manager.LocalPort, a.Id);
        using var ct = new CancellationTokenSource(Timeout);
        Assert.Null(await MessageFramer.ReadFrameAsync(duplicate.Client.GetStream(), duplicate.Cipher, ct.Token));
        Assert.Same(original, a.Manager.GetConnection(b.Id));
        Assert.Single(b.Manager.ActiveConnections);
        Assert.Equal((1, 0, 0), (a.Connects, a.Disconnects, a.Prompts));
        Assert.Equal((1, 0, 0), (b.Connects, b.Disconnects, b.Prompts));
        await ExchangeTextAsync(a, b);
    }

    [Fact]
    public async Task SavedEndpointRetriesWhenFirstAttemptPrecedesPeerStartup()
    {
        await using var a = new Node();
        await using var b = new Node();
        await b.Manager.StartAsync();
        var port = b.Manager.LocalPort;
        a.Remember(b.Id, port);
        await b.StopAsync();
        b.Open();
        // Observe and close the first attempt at the one saved endpoint, then
        // start the real peer there. B has no saved route back to A.
        using var offline = StartLoopback(port);
        await a.Manager.StartAsync();
        using var ct = new CancellationTokenSource(Timeout);
        using (var first = await offline.AcceptTcpClientAsync(ct.Token))
        {
            Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(first.GetStream(), null, ct.Token));
            first.LingerState = new LingerOption(true, 0); // Fake offline service releases the test port immediately.
        }
        offline.Stop();
        await b.Manager.StartAsync();
        Assert.Equal(port, b.Manager.LocalPort);
        await Until(() => a.Connects == 1 && b.Connects == 1);
        Assert.False(a.Manager.GetConnection(b.Id)!.IsInbound);
        await ExchangeTextAsync(a, b);
    }

    [Fact]
    public async Task ReusedEndpointCannotRegisterDifferentIdentity()
    {
        await using var a = new Node();
        using var server = StartLoopback(0);
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        const string expected = "remembered-client";
        a.Remember(expected, port);
        using var ct = new CancellationTokenSource(Timeout);
        await a.Manager.StartAsync();
        using (var wrong = await server.AcceptTcpClientAsync(ct.Token))
        {
            var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(wrong.GetStream(), null, ct.Token));
            Assert.Equal(expected, hello.ExpectedPeerId);
            var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
            // The responder ignores ExpectedPeerId; the caller must check AuthAccept itself.
            await MessageFramer.WriteFrameAsync(wrong.GetStream(),
                new AuthAcceptMessage { PeerId = "different", DisplayName = "Other", AppVersion = AppRelease.Version }, cipher, ct.Token);
            Assert.Null(await MessageFramer.ReadFrameAsync(wrong.GetStream(), cipher, ct.Token));
        }
        Assert.Equal(expected, Assert.Single(a.Peers.GetAll()).PeerId);
        Assert.Empty(a.Manager.ActiveConnections);
        Assert.Equal((0, 0), (a.Connects, a.Disconnects));
        // A confirmed different identity is not a transient network failure.
        using var nextRound = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.AcceptTcpClientAsync(nextRound.Token).AsTask());
    }

    [Fact]
    public async Task ShutdownCancelsPendingHandshakeAndRetryWorker()
    {
        await using var a = new Node();
        using var server = StartLoopback(0);
        a.Remember("silent", ((IPEndPoint)server.LocalEndpoint).Port);
        using var ct = new CancellationTokenSource(Timeout);
        await a.Manager.StartAsync();
        using var silent = await server.AcceptTcpClientAsync(ct.Token);
        await MessageFramer.ReadFrameAsync(silent.GetStream(), null, ct.Token);
        await a.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(await MessageFramer.ReadFrameAsync(silent.GetStream(), null, ct.Token));
    }

    [Fact]
    public async Task InboundWithoutAdvertisedPortsNeverStoresSourcePortOrErasesExistingEndpoint()
    {
        await using var a = new Node();
        await a.Manager.StartAsync();
        using var saved = StartLoopback(0);
        var savedPort = ((IPEndPoint)saved.LocalEndpoint).Port;
        using var ct = new CancellationTokenSource(Timeout);
        foreach (var id in new[] { "new-peer", "known-peer" })
        {
            if (id == "known-peer")
                a.Remember(id, savedPort);
            using (var peer = await SendHelloAsync(a.Manager.LocalPort, id))
            {
                Assert.IsType<AuthAcceptMessage>(await MessageFramer.ReadFrameAsync(peer.Client.GetStream(), peer.Cipher, ct.Token));
                await Until(() => a.Manager.GetConnection(id) is not null);
                var stored = a.Peers.GetById(id)!;
                Assert.Equal(id == "known-peer" ? savedPort : (int?)null, stored.LastPort);
                Assert.Equal(id == "known-peer" ? "127.0.0.1" : null, stored.LastHost);
            }
            await Until(() => a.Manager.GetConnection(id) is null);
        }
    }

    [Fact]
    public async Task UnavailableSavedListenPortFallsBackAndPersistsNewPort()
    {
        await using var a = new Node();
        await a.Manager.StartAsync();
        var occupied = a.Manager.LocalPort;
        await a.StopAsync();
        using var otherService = StartLoopback(occupied);
        a.Open();
        await a.Manager.StartAsync();
        var replacement = a.Manager.LocalPort;
        Assert.NotEqual(occupied, replacement);
        await a.StopAsync();
        otherService.Stop();
        a.Open();
        await a.Manager.StartAsync();
        Assert.Equal(replacement, a.Manager.LocalPort);
    }

    private static async Task PairAsync(Node a, Node b)
    {
        await Task.WhenAll(a.Manager.StartAsync(), b.Manager.StartAsync());
        await a.Manager.ConnectAsync("127.0.0.1", b.Manager.LocalPort);
        await Until(() => a.Connects == 1 && b.Connects == 1);
        Assert.Equal(1, b.Prompts);
        Assert.Equal(a.Manager.LocalPort, b.Peers.GetById(a.Id)!.LastPort);
        Assert.Equal(b.Manager.LocalPort, a.Peers.GetById(b.Id)!.LastPort);
    }

    private static async Task ExchangeTextAsync(Node from, Node to)
    {
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        to.Manager.MessageReceived += (_, args) =>
        {
            if (args.Connection.RemotePeerId == from.Id && args.Message is TextMessage message)
                received.TrySetResult(message.Text);
        };
        await from.Manager.GetConnection(to.Id)!.SendAsync(new TextMessage { MessageId = "id", Text = "hello again" });
        Assert.Equal("hello again", await received.Task.WaitAsync(Timeout));
    }

    private static TcpListener StartLoopback(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    private static async Task<TestSocket> SendHelloAsync(int port, string id)
    {
        var client = new TcpClient();
        using var ct = new CancellationTokenSource(Timeout);
        await client.ConnectAsync(IPAddress.Loopback, port, ct.Token);
        var key = AesCipher.GenerateKey();
        await MessageFramer.WriteFrameAsync(client.GetStream(), new AuthHelloMessage
        {
            AppVersion = AppRelease.Version,
            PeerId = id, DisplayName = id, SessionKeyBase64 = Convert.ToBase64String(key)
        }, null, ct.Token);
        return new TestSocket(client, new AesCipher(key));
    }

    private sealed record TestSocket(TcpClient Client, AesCipher Cipher) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    private static async Task Until(Func<bool> ready)
    {
        using var ct = new CancellationTokenSource(Timeout);
        while (!ready())
            await Task.Delay(10, ct.Token);
    }

    private sealed class Node : IAsyncDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"SimpleChat-{Guid.NewGuid():N}");
        private AppDatabase? _db;
        public KnownPeerStore Peers { get; private set; } = null!;
        public ConnectionManager Manager { get; private set; } = null!;
        public string Id { get; private set; } = "";
        public int Connects, Disconnects, Prompts;

        public Node() => Open();

        public void Open()
        {
            _db = new AppDatabase(Path.Combine(_dir, "state.db"));
            Peers = new KnownPeerStore(_db);
            var identity = new LocalIdentityStore(_db).GetOrCreate();
            Id = identity.PeerId;
            // These verify the saved-TCP-endpoint fallback even on networks
            // that block multicast. LAN discovery has separate integration tests.
            Manager = new ConnectionManager(Peers, identity, enablePortMapping: false, enableLanDiscovery: false);
            Connects = Disconnects = Prompts = 0;
            Manager.IncomingConnection += (_, request) =>
            {
                Interlocked.Increment(ref Prompts);
                request.Decision.TrySetResult(true);
            };
            Manager.PeerConnected += (_, _) => Interlocked.Increment(ref Connects);
            Manager.PeerDisconnected += (_, _) => Interlocked.Increment(ref Disconnects);
        }

        public void Remember(string id, int port) => Peers.Upsert(new KnownPeer
        {
            PeerId = id, DisplayName = id, LastHost = "127.0.0.1", LastPort = port, CreatedUtc = DateTimeOffset.UtcNow
        });

        public async Task StopAsync()
        {
            if (_db is null)
                return;
            await Manager.DisposeAsync();
            SqliteConnection.ClearPool(_db.Connection);
            _db.Dispose();
            _db = null;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            Directory.Delete(_dir, recursive: true);
        }
    }
}
