using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;

namespace SimpleChat.Tests;

public sealed class ForgetPeerNetworkingTests : IAsyncLifetime
{
    private const string Peer = "test-peer";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("SimpleChatForget-");
    private readonly AppDatabase _db;
    private readonly KnownPeerStore _peers;
    private readonly LanDiscovery _discovery = new(interfaces: () => []);
    private ConnectionManager _manager;
    private readonly LocalIdentity _identity;
    private readonly CancellationTokenSource _deadline = new(Timeout);
    private CancellationToken Ct => _deadline.Token;

    public ForgetPeerNetworkingTests()
    {
        _db = new(Path.Combine(_dir.FullName, "state.db"));
        _peers = new(_db);
        _identity = new LocalIdentityStore(_db).GetOrCreate();
        _manager = new(_peers, _identity, portMapper: null, _discovery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForgetClosesInFlightReconnectAndOnlyManualReinvitationPrompts(bool restart)
    {
        using var remote = Listen();
        Remember(((IPEndPoint)remote.LocalEndpoint).Port);
        await _manager.StartAsync();
        using var retry = await remote.AcceptTcpClientAsync(Ct);
        var (hello, cipher) = await ReadHello(retry);
        Assert.Equal(Peer, hello.ExpectedPeerId);

        var source = IPAddress.Parse("192.0.2.2");
        var link = new LanInterface(IPAddress.Parse("192.0.2.1"), 24, 1, true, true);
        var beacon = LanDiscovery.Announce(Peer, source, 50000);
        bool RecognizesBeacon() => _discovery.TryRead(beacon, source, link, out _, out _);
        Assert.True(RecognizesBeacon());
        await _manager.ForgetPeerAsync(Peer, DeleteLocal).WaitAsync(Ct);
        Assert.Null(await MessageFramer.ReadFrameAsync(retry.GetStream(), cipher, Ct));
        Assert.False(RecognizesBeacon());

        if (restart)
        {
            await _manager.DisposeAsync();
            _manager = new(_peers, _identity, portMapper: null, _discovery);
            await _manager.StartAsync();
        }
        var prompts = 0;
        _manager.IncomingConnection += (_, r) => { Interlocked.Increment(ref prompts); r.Decision.SetResult(true); };
        for (var i = 0; i < 2; i++)
        {
            using var auto = new TcpClient();
            var key = await SendHello(auto, _identity.PeerId);
            Assert.IsType<AuthDenyMessage>(await MessageFramer.ReadFrameAsync(auto.GetStream(), key, Ct));
            Assert.Null(await MessageFramer.ReadFrameAsync(auto.GetStream(), key, Ct));
        }
        Assert.Equal(0, prompts);
        Assert.False(_peers.IsKnown(Peer));
        using var manual = new TcpClient();
        var manualKey = await SendHello(manual, expected: null);
        Assert.IsType<AuthAcceptMessage>(await MessageFramer.ReadFrameAsync(manual.GetStream(), manualKey, Ct));
        Assert.Equal(1, prompts);
        Assert.True(_peers.IsKnown(Peer));
        Assert.True(RecognizesBeacon());
    }

    [Fact]
    public async Task ForgetCancelsAnUnansweredInboundInvitation()
    {
        await _manager.StartAsync();
        var prompted = new TaskCompletionSource<IncomingConnectionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        _manager.IncomingConnection += (_, r) => prompted.SetResult(r);
        using var remote = new TcpClient();
        var cipher = await SendHello(remote, expected: null);
        var request = await prompted.Task.WaitAsync(Ct);
        await _manager.ForgetPeerAsync(Peer, DeleteLocal).WaitAsync(Ct);
        request.Decision.TrySetResult(true);
        Assert.False(await request.Connection.Authentication.WaitAsync(Ct));
        Assert.Null(await MessageFramer.ReadFrameAsync(remote.GetStream(), cipher, Ct));
        Assert.False(_peers.IsKnown(Peer));
    }

    [Fact]
    public void ForgetDropsOnlyThatPeersLanHintsAndRejectedAddresses()
    {
        var routes = new ReconnectRoutes();
        var hint = new PeerRoute(IPEndPoint.Parse("192.0.2.1:50000"));
        var rejected = IPEndPoint.Parse("192.0.2.2:50000");
        routes.Observe(Peer, hint);
        routes.Reject(Peer, rejected);
        routes.Observe("other", hint);

        routes.Forget(Peer);
        Assert.False(routes.IsRejected(Peer, rejected));
        Assert.Empty(routes.Candidates(new KnownPeer { PeerId = Peer, DisplayName = Peer }));
        Assert.Equal(hint, Assert.Single(routes.Candidates(new KnownPeer { PeerId = "other", DisplayName = "Other" })));
    }

    [Fact]
    public async Task LateReplyCannotRecreatePeerButUnrelatedAndNewExplicitDialsWork()
    {
        Remember();
        using var remote = Listen();
        async Task<(PeerConnection Caller, TcpClient Socket, AesCipher Cipher)> Dial()
        {
            var connection = await _manager.ConnectAsync("127.0.0.1", ((IPEndPoint)remote.LocalEndpoint).Port, Ct);
            var socket = await remote.AcceptTcpClientAsync(Ct);
            var (hello, cipher) = await ReadHello(socket);
            Assert.Null(hello.ExpectedPeerId);
            return (connection, socket, cipher);
        }

        var stale = await Dial();
        using var staleSocket = stale.Socket;
        var unrelated = await Dial();
        using var unrelatedSocket = unrelated.Socket;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleting = Task.Run(() => _manager.ForgetPeerAsync(Peer, () =>
        {
            entered.SetResult();
            release.Wait(Ct);
            DeleteLocal();
        }));
        await entered.Task.WaitAsync(Ct);
        try
        {
            // A slow storage callback must not hold the networking lock.
            await Accept(unrelatedSocket, unrelated.Cipher, "another-peer");
            Assert.True(await unrelated.Caller.Authentication.WaitAsync(Ct));
        }
        finally { release.Set(); }
        await deleting.WaitAsync(Ct);
        await Accept(staleSocket, stale.Cipher, Peer);
        Assert.False(await stale.Caller.Authentication.WaitAsync(Ct));
        Assert.False(_peers.IsKnown(Peer));

        var fresh = await Dial();
        using var freshSocket = fresh.Socket;
        await Accept(freshSocket, fresh.Cipher, Peer);
        Assert.True(await fresh.Caller.Authentication.WaitAsync(Ct));
        Assert.True(_peers.IsKnown(Peer));
    }

    [Fact]
    public async Task DeleteCallbackWaitsForMessageAndDisconnectCallbacks()
    {
        Remember();
        await _manager.StartAsync();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<PeerConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        var disconnected = false;
        _manager.MessageReceived += (_, e) =>
        {
            entered.SetResult(e.Connection);
            finished = release.Wait(Timeout);
        };
        _manager.PeerDisconnected += (_, _) => disconnected = true;
        using var remote = new TcpClient();
        var cipher = await SendHello(remote, expected: null);
        Assert.IsType<AuthAcceptMessage>(await MessageFramer.ReadFrameAsync(remote.GetStream(), cipher, Ct));
        await MessageFramer.WriteFrameAsync(remote.GetStream(), new TextMessage { MessageId = "1", Text = "hello" }, cipher, Ct);
        var active = await entered.Task.WaitAsync(Ct);
        var deleting = _manager.ForgetPeerAsync(Peer, () =>
        {
            Assert.True(finished && disconnected);
            Assert.Null(_manager.GetConnection(Peer));
            DeleteLocal();
        });
        try
        {
            Assert.True(active.ClosedToken.IsCancellationRequested);
            Assert.False(deleting.IsCompleted);
            Assert.True(_peers.IsKnown(Peer));
        }
        finally { release.Set(); }
        await deleting.WaitAsync(Ct);
        Assert.False(_peers.IsKnown(Peer));
    }

    [Fact]
    public async Task ShutdownWaitsForAdmittedDeletionCallbacks()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _manager.ForgetPeerAsync(Peer, () =>
        {
            entered.SetResult();
            release.Wait(Ct);
            DeleteLocal();
        });
        await entered.Task.WaitAsync(Ct);
        var second = _manager.ForgetPeerAsync("other", () => new MessageHistory(_db).DeleteConversation("other"));
        var shutdown = _manager.DisposeAsync().AsTask();
        try
        {
            Assert.False(shutdown.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => _manager.ForgetPeerAsync("new", () => { }));
        }
        finally { release.Set(); }
        await shutdown.WaitAsync(Ct);
        Assert.True(_peers.WasForgotten(Peer) && _peers.WasForgotten("other"));
        await Task.WhenAll(first, second).WaitAsync(Ct);
    }

    private void Remember(int? port = null) => _peers.Upsert(new KnownPeer
    {
        PeerId = Peer, DisplayName = Peer, LastHost = "127.0.0.1", LastPort = port, CreatedUtc = DateTimeOffset.UtcNow
    });

    private void DeleteLocal() => new MessageHistory(_db).DeleteConversation(Peer);

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private async Task<(AuthHelloMessage, AesCipher)> ReadHello(TcpClient client)
    {
        var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(client.GetStream(), null, Ct));
        return (hello, new(Convert.FromBase64String(hello.SessionKeyBase64)));
    }

    private Task Accept(TcpClient socket, AesCipher cipher, string id) => MessageFramer.WriteFrameAsync(socket.GetStream(),
        new AuthAcceptMessage { PeerId = id, DisplayName = id, AppVersion = AppRelease.Version }, cipher, Ct);

    private async Task<AesCipher> SendHello(TcpClient client, string? expected)
    {
        await client.ConnectAsync(IPAddress.Loopback, _manager.LocalPort, Ct);
        var key = AesCipher.GenerateKey();
        await MessageFramer.WriteFrameAsync(client.GetStream(), new AuthHelloMessage
        {
            AppVersion = AppRelease.Version,
            PeerId = Peer, DisplayName = Peer, ExpectedPeerId = expected, SessionKeyBase64 = Convert.ToBase64String(key)
        }, null, Ct);
        return new(key);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _manager.DisposeAsync();
        _deadline.Dispose();
        SqliteConnection.ClearPool(_db.Connection);
        _db.Dispose();
        _dir.Delete(true);
    }
}
