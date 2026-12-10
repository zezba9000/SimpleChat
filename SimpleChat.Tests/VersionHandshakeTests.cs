using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class VersionHandshakeTests : IAsyncLifetime
{
    private const string Peer = "remote-peer";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("SimpleChatVersion-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
    private CancellationToken Ct => _deadline.Token;
    private readonly ChatAppService _app;
    private int _prompts, _connections;

    public VersionHandshakeTests()
    {
        _app = new(Path.Combine(_dir.FullName, "chat.db"), enablePortMapping: false, enableLanDiscovery: false);
        _app.IncomingConnection += (_, r) => { Interlocked.Increment(ref _prompts); r.Decision.TrySetResult(true); };
        _app.PeerConnected += (_, _) => Interlocked.Increment(ref _connections);
    }

    public enum BadVersion { Omitted, Null, Malformed, OtherPatch }

    [Theory]
    [InlineData(BadVersion.Omitted, false)]
    [InlineData(BadVersion.Null, false)]
    [InlineData(BadVersion.Malformed, false)]
    [InlineData(BadVersion.OtherPatch, false)]
    [InlineData(BadVersion.OtherPatch, true)]
    public async Task IncompatibleHelloIsDeniedBeforePromptOrPersistence(BadVersion version, bool known)
    {
        if (known) Remember(); // No saved route; a rejected Hello must not supply one.
        await _app.StartAsync(Ct);
        using var remote = new TcpClient();
        await remote.ConnectAsync(IPAddress.Loopback, _app.Connections.LocalPort, Ct);
        var key = AesCipher.GenerateKey();
        var cipher = new AesCipher(key);
        await WriteBadVersion(remote, Hello(key), version, cipher: null);

        var deny = Assert.IsType<AuthDenyMessage>(await Read(remote, cipher));
        Assert.True(deny.VersionMismatch);
        Assert.Equal(AppRelease.Version, deny.AppVersion);
        Assert.Null(await Read(remote, cipher));
        Assert.Equal(0, _prompts);
        Assert.Equal(0, _connections);
        Assert.Empty(_app.Connections.ActiveConnections);
        if (known)
        {
            var stored = Assert.Single(_app.Peers.GetAll());
            Assert.Equal((Peer, "Saved name"), (stored.PeerId, stored.DisplayName));
            Assert.Null(stored.LastHost);
            Assert.Null(stored.LastPort);
        }
        else Assert.Empty(_app.Peers.GetAll());
    }

    [Theory]
    [InlineData(BadVersion.Omitted, false)]
    [InlineData(BadVersion.Null, false)]
    [InlineData(BadVersion.Malformed, false)]
    [InlineData(BadVersion.OtherPatch, false)]
    [InlineData(BadVersion.OtherPatch, true)]
    public async Task IncompatibleReplyNeverActivatesOrFlushesHistory(BadVersion version, bool typedDeny)
    {
        using var listener = Listen();
        await _app.SendTextAsync(Peer, "do not sync");
        var pending = Assert.Single(_app.History.GetForPeer(Peer));
        var caller = await _app.Connections.ConnectAsync("127.0.0.1", Port(listener), Ct);
        using var remote = await listener.AcceptTcpClientAsync(Ct);
        var cipher = await ReadHello(remote, expectedPeer: null);

        if (typedDeny)
            await Write(remote, VersionDeny(), cipher);
        else
            await WriteBadVersion(remote, Accept(), version, cipher);

        Assert.False(await caller.Authentication.WaitAsync(Ct));
        Assert.False(string.IsNullOrWhiteSpace(caller.AuthenticationFailure));
        Assert.False(caller.IsAuthenticated);
        Assert.Equal(0, _connections);
        Assert.Empty(_app.Connections.ActiveConnections);
        Assert.Empty(_app.Peers.GetAll());
        var next = await Read(remote, cipher);
        if (next is AuthDenyMessage) next = await Read(remote, cipher);
        Assert.Null(next); // No text, inventory, or other session traffic before EOF.
        Assert.Equal(pending.Id, _app.History.GetNextPending(Peer)?.Id);
    }

    [Fact]
    public async Task MatchingHelloPromptsAndReturnsTheLocalReleaseInAccept()
    {
        var release = typeof(ChatAppService).Assembly.GetName().Version!.ToString(3);
        Assert.Equal(release, AppRelease.Version);
        await _app.StartAsync(Ct);
        using var remote = new TcpClient();
        await remote.ConnectAsync(IPAddress.Loopback, _app.Connections.LocalPort, Ct);
        var key = AesCipher.GenerateKey();
        var cipher = new AesCipher(key);
        await Write(remote, Hello(key), cipher: null);

        var accept = Assert.IsType<AuthAcceptMessage>(await Read(remote, cipher));
        Assert.Equal(release, accept.AppVersion);
        Assert.Equal(_app.Identity.PeerId, accept.PeerId);
        await Write(remote, new PingMessage(), cipher);
        Assert.IsType<PongMessage>(await Read(remote, cipher));
        Assert.Equal(1, _prompts);
        Assert.Equal(1, _connections);
        Assert.True(_app.Peers.IsKnown(Peer));
    }

    [Fact]
    public async Task KnownInboundPeerRefreshesItsNameAndGetsOurCurrentNameWithoutAPrompt()
    {
        Remember();
        await _app.StartAsync(Ct);
        await _app.SetDisplayNameAsync("Renamed receiver");
        using var remote = new TcpClient();
        await remote.ConnectAsync(IPAddress.Loopback, _app.Connections.LocalPort, Ct);
        var key = AesCipher.GenerateKey();
        var cipher = new AesCipher(key);
        await Write(remote, Hello(key), cipher: null);
        var reply = Assert.IsType<AuthAcceptMessage>(await Read(remote, cipher));
        Assert.Equal("Renamed receiver", reply.DisplayName);
        Assert.Equal(_app.Identity.PeerId, reply.PeerId);
        await Write(remote, new PingMessage(), cipher);
        Assert.IsType<PongMessage>(await Read(remote, cipher));
        var saved = Assert.Single(_app.Peers.GetAll());
        Assert.Equal((Peer, "New name"), (saved.PeerId, saved.DisplayName));
        Assert.Equal(saved.DisplayName, _app.Connections.GetConnection(Peer)?.RemoteDisplayName);
        Assert.Equal(0, _prompts);
    }

    [Fact]
    public async Task KnownPeerRetryAtSameEndpointAfterUpgradeDeliversQueuedText()
    {
        using var listener = Listen();
        Remember(Port(listener));
        await _app.SendTextAsync(Peer, "send after upgrade");
        var queued = Assert.Single(_app.History.GetForPeer(Peer));
        await _app.StartAsync(Ct);
        using (var old = await listener.AcceptTcpClientAsync(Ct))
        {
            var cipher = await ReadHello(old, expectedPeer: Peer);
            await Write(old, VersionDeny(), cipher);
            Assert.Null(await Read(old, cipher));
        }
        Assert.Equal(0, _connections);
        Assert.Equal(queued.Id, _app.History.GetNextPending(Peer)?.Id);

        // Same running app and listener: only the release in the peer's reply changes.
        using var upgraded = await listener.AcceptTcpClientAsync(Ct);
        var newCipher = await ReadHello(upgraded, expectedPeer: Peer);
        await Write(upgraded, Accept(), newCipher);
        var delivered = Assert.IsType<TextMessage>(await Read(upgraded, newCipher));
        Assert.Equal((queued.Id, queued.Body), (delivered.MessageId, delivered.Text));
        var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.MessageSent += (_, receipt) => sent.TrySetResult(receipt.MessageId);
        await Write(upgraded, new MessageReceipt { MessageId = delivered.MessageId }, newCipher);
        Assert.Equal(queued.Id, await sent.Task.WaitAsync(Ct));
        Assert.Null(_app.History.GetNextPending(Peer));
        Assert.Equal(1, _connections);
        Assert.Equal(0, _prompts);
    }

    private void Remember(int? port = null) => _app.Peers.Upsert(new KnownPeer
    {
        PeerId = Peer, DisplayName = "Saved name", LastHost = port.HasValue ? "127.0.0.1" : null,
        LastPort = port, CreatedUtc = DateTimeOffset.UtcNow
    });

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static AuthHelloMessage Hello(byte[] key) => new()
    {
        PeerId = Peer, DisplayName = "New name", ListenPort = 50001,
        SessionKeyBase64 = Convert.ToBase64String(key), AppVersion = AppRelease.Version
    };

    private static AuthAcceptMessage Accept() => new()
    {
        PeerId = Peer, DisplayName = "New name", AppVersion = AppRelease.Version,
        SupportsReceipts = true, SupportsHistorySync = true
    };

    private static string DifferentPatch()
    {
        var release = Version.Parse(AppRelease.Version);
        return $"{release.Major}.{release.Minor}.{(release.Build == 0 ? 1 : 0)}";
    }

    private static AuthDenyMessage VersionDeny() => new() { VersionMismatch = true, AppVersion = DifferentPatch() };

    private async Task<AesCipher> ReadHello(TcpClient remote, string? expectedPeer)
    {
        var hello = Assert.IsType<AuthHelloMessage>(await Read(remote, cipher: null));
        Assert.Equal(AppRelease.Version, hello.AppVersion);
        Assert.Equal(expectedPeer, hello.ExpectedPeerId);
        return new(Convert.FromBase64String(hello.SessionKeyBase64));
    }

    private Task<ProtocolMessage?> Read(TcpClient remote, AesCipher? cipher) =>
        MessageFramer.ReadFrameAsync(remote.GetStream(), cipher, Ct);

    private Task Write(TcpClient remote, ProtocolMessage message, AesCipher? cipher) =>
        MessageFramer.WriteFrameAsync(remote.GetStream(), message, cipher, Ct);

    // Omit the JSON member itself for an old peer. Setting the current DTO to
    // null would only exercise the explicit-null case, not a legacy wire frame.
    private async Task WriteBadVersion(TcpClient remote, ProtocolMessage message, BadVersion version, AesCipher? cipher)
    {
        var json = JsonSerializer.SerializeToNode(message, MessageFramer.JsonOptions)!.AsObject();
        if (version == BadVersion.Omitted)
            Assert.True(json.Remove("appVersion"));
        else
            json["appVersion"] = version switch
            {
                BadVersion.Null => null, BadVersion.Malformed => "not-a-release", BadVersion.OtherPatch => DifferentPatch(),
                _ => throw new ArgumentOutOfRangeException(nameof(version))
            };
        var payload = JsonSerializer.SerializeToUtf8Bytes(json);
        if (cipher is not null) payload = cipher.Encrypt(payload);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await remote.GetStream().WriteAsync(header, Ct);
        await remote.GetStream().WriteAsync(payload, Ct);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        using var pool = new SqliteConnection($"Data Source={Path.Combine(_dir.FullName, "chat.db")}");
        SqliteConnection.ClearPool(pool);
        _dir.Delete(true);
        _deadline.Dispose();
    }
}
