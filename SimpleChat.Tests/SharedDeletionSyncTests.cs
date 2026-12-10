using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class SharedDeletionSyncTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatDeleteSync-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));
    private CancellationToken Ct => _deadline.Token;
    private string Db(string name) => Path.Combine(_root.FullName, name, "chat.db");

    private ChatAppService Open(string name)
    {
        var app = new ChatAppService(Db(name), enablePortMapping: false, enableLanDiscovery: false);
        app.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
        return app;
    }

    // Alternate senders; don't disconnect until each copy and its ordinary receipt are durable.
    private async Task<(string Alice, string Bob, string[] Ids)> SeedAsync(params string[] bodies)
    {
        await using var a = Open("alice");
        await using var b = Open("bob");
        await Task.WhenAll(a.StartAsync(Ct), b.StartAsync(Ct));
        await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, Ct);
        await Until(() => a.Connections.GetConnection(b.Identity.PeerId) != null);
        var ids = new string[bodies.Length];
        for (var i = 0; i < bodies.Length; i++)
        {
            var (sender, receiver) = i % 2 == 0 ? (a, b) : (b, a);
            var peer = receiver.Identity.PeerId;
            await sender.SendTextAsync(peer, bodies[i]);
            var id = Assert.Single(sender.History.GetForPeer(peer), m => m.Body == bodies[i]).Id;
            await Until(() => sender.History.GetMessage(id, peer) is { IsPending: false } &&
                receiver.History.GetMessage(id, sender.Identity.PeerId)?.Body == bodies[i]);
            ids[i] = id;
        }
        return (a.Identity.PeerId, b.Identity.PeerId, ids);
    }

    [Fact]
    public async Task EachPeerDrainsSharedDeletesBeforeItsQueuedTextsOnRestart()
    {
        var (alice, bob, ids) = await SeedAsync("A deletes own", "A deletes received",
            "B deletes received", "B deletes own", "keep");
        await using (var a = Open("alice"))
        await using (var b = Open("bob"))
        {
            // Both networks are stopped. Queue ordinary messages *before* the deletions.
            await a.SendTextAsync(bob, "A1");
            await b.SendTextAsync(alice, "B1");
            await a.SendTextAsync(bob, "A2");
            await b.SendTextAsync(alice, "B2");
            for (var i = 0; i < 4; i++)
            {
                var (app, peer) = i < 2 ? (a, bob) : (b, alice);
                await app.DeleteMessageAsync(ids[i], peer, forPeer: true);
                Assert.Null(app.History.GetMessage(ids[i], peer));
                Assert.NotNull((i < 2 ? b : a).History.GetMessage(ids[i], app.Identity.PeerId));
            }
        }

        await using var left = Open("alice");
        await using var right = Open("bob");
        static ConcurrentQueue<string> Incoming(ChatAppService app)
        {
            var trace = new ConcurrentQueue<string>();
            app.Connections.MessageReceived += (_, e) =>
            {
                if (e.Message is DeleteMessage d) trace.Enqueue(d.MessageId);
                if (e.Message is TextMessage t) trace.Enqueue(t.Text);
            };
            return trace;
        }
        var atAlice = Incoming(left);
        var atBob = Incoming(right);
        await Task.WhenAll(left.StartAsync(Ct), right.StartAsync(Ct)); // only persisted reconnect routes
        await Until(() => atAlice.Count >= 4 && atBob.Count >= 4 &&
            left.History.GetNextPending(bob) == null && right.History.GetNextPending(alice) == null &&
            left.History.GetNextPendingDeletion(bob) == null && right.History.GetNextPendingDeletion(alice) == null);
        foreach (var (received, deletes, texts) in new[]
                 { (atAlice.ToArray(), ids[2..4], new[] { "B1", "B2" }), (atBob.ToArray(), ids[..2], new[] { "A1", "A2" }) })
        {
            Assert.Equal(deletes.Order(), received.Take(2).Order());
            Assert.Equal(texts, received.Skip(2));
        }
        foreach (var history in new[] { left.History.GetForPeer(bob), right.History.GetForPeer(alice) })
            Assert.Equal(new[] { "A1", "A2", "B1", "B2", "keep" }, history.Select(m => m.Body).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateDeleteAndClearNeverErasePeerCopiesOrCancelAnExplicitSharedDelete(bool clearAll)
    {
        var (alice, bob, ids) = await SeedAsync("shared", "private delete", "private clear");
        await using (var a = Open("alice"))
        {
            await a.DeleteMessageAsync(ids[0], bob, forPeer: true);
            await a.DeleteMessageAsync(ids[1], bob, forPeer: false);
            a.ClearHistory(clearAll ? null : bob);
            Assert.Empty(a.History.GetForPeer(bob));
            await a.SendTextAsync(bob, "after clear");
        }
        await using var left = Open("alice");
        await using var right = Open("bob");
        await Task.WhenAll(left.StartAsync(Ct), right.StartAsync(Ct));
        await Until(() => left.History.GetNextPending(bob) == null && left.History.GetNextPendingDeletion(bob) == null);
        Assert.Equal("after clear", Assert.Single(left.History.GetForPeer(bob)).Body);
        Assert.Equal(new[] { "after clear", "private clear", "private delete" },
            right.History.GetForPeer(alice).Select(m => m.Body).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OfflineSharedClearSurvivesRestartAndOnlyDeletesKnownIdsInThisChat()
    {
        var (alice, bob, ids) = await SeedAsync("hidden outbound", "hidden inbound", "privately cleared outbound");
        await using (var a = Open("alice"))
        await using (var b = Open("bob"))
        {
            await a.DeleteMessageAsync(ids[0], bob, forPeer: false);
            await a.DeleteMessageAsync(ids[1], bob, forPeer: false);
            a.ClearHistory(bob);
            Assert.Null(a.History.GetNextPendingDeletion(bob));
            await b.SendTextAsync(alice, "never delivered before clear");
        }

        await using (var a = Open("alice"))
        {
            a.History.Insert(new ChatMessage { Id = ids[0], PeerId = "other", Body = "unrelated" });
            await a.SendTextAsync(bob, "pending at clear");
            a.ClearHistory(bob, forEveryone: true);
            Assert.Empty(a.History.GetForPeer(bob));
            Assert.NotNull(a.History.GetNextPendingDeletion(bob));
            Assert.Null(a.History.GetNextPendingDeletion("other"));
            // Future is defined by this snapshot, not by unsynchronized clocks.
            a.History.Enqueue(new ChatMessage { Id = "new", PeerId = bob, Body = "new but backdated",
                Direction = MessageDirection.Outbound, Type = ChatMessageType.Text, CreatedUtc = DateTimeOffset.UnixEpoch });
        }

        await using var left = Open("alice");
        await using var right = Open("bob");
        Assert.All(ids, id => Assert.NotNull(right.History.GetMessage(id, alice)));
        await Task.WhenAll(left.StartAsync(Ct), right.StartAsync(Ct));
        await Until(() => left.History.GetNextPendingDeletion(bob) is null && left.History.GetNextPending(bob) is null
            && right.History.GetNextPending(alice) is null);
        foreach (var rows in new[] { left.History.GetForPeer(bob), right.History.GetForPeer(alice) })
            Assert.Equal(new[] { "new but backdated", "never delivered before clear" }, rows.Select(m => m.Body));
        Assert.Equal("unrelated", left.History.GetMessage(ids[0], "other")!.Body);
    }

    [Fact]
    public async Task ReconnectReacknowledgesDurablyRemovedMessageWhenSenderFailedToCommitItsReceipt()
    {
        var (alice, bob, ids) = await SeedAsync("delete once");
        var id = Assert.Single(ids);
        await using var a = Open("alice");
        await using var b = Open("bob");
        await a.DeleteMessageAsync(id, bob, forPeer: true);
        await a.SendTextAsync(bob, "deliver after retry");
        ExecuteSql("""
            CREATE TRIGGER fail_delete_receipt BEFORE UPDATE OF is_pending ON shared_deletions
            BEGIN SELECT RAISE(ABORT, 'storage failure'); END
            """);
        var remoteEvents = new ConcurrentQueue<string>();
        var confirmations = new ConcurrentQueue<string>();
        b.MessageDeleted += (_, deleted) => remoteEvents.Enqueue(deleted);
        a.Connections.MessageReceived += (_, e) =>
        {
            if (e.Message is DeleteReceiptMessage d) confirmations.Enqueue(d.MessageId);
        };
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.PeerDisconnected += (_, _) => lost.TrySetResult();
        await Task.WhenAll(a.StartAsync(Ct), b.StartAsync(Ct));
        await lost.Task.WaitAsync(Ct);
        Assert.Contains(id, confirmations);
        Assert.Null(b.History.GetMessage(id, alice));
        Assert.Equal(id, a.History.GetNextPendingDeletion(bob));
        ExecuteSql("DROP TRIGGER fail_delete_receipt");

        await Until(() => confirmations.Count >= 2 && a.History.GetNextPendingDeletion(bob) == null &&
            a.History.GetNextPending(bob) == null);
        Assert.All(confirmations, acknowledged => Assert.Equal(id, acknowledged));
        Assert.Equal(id, Assert.Single(remoteEvents)); // the retry was acknowledged, not displayed as another deletion
        Assert.Equal("deliver after retry", Assert.Single(b.History.GetForPeer(alice)).Body);
    }

    [Fact]
    public async Task LostDeleteReceiptRetriesSameIdAndIgnoresWrongDuplicateAndOrdinaryReceipts()
    {
        const string peer = "wire";
        await using var app = Open("alice");
        await app.StartAsync(Ct);
        string id;
        using (var first = await DialAsync(app, peer))
        {
            await app.SendTextAsync(peer, "to be deleted");
            id = (await first.Read<TextMessage>()).MessageId;
            await first.Send(new MessageReceipt { MessageId = id });
            await Until(() => app.History.GetNextPending(peer) == null);
        }
        await Until(() => app.Connections.GetConnection(peer) == null);
        await app.SendTextAsync(peer, "waiting behind delete");
        await app.DeleteMessageAsync(id, peer, forPeer: true);

        using (var lost = await DialAsync(app, peer))
        {
            Assert.Equal(id, (await lost.Read<DeleteMessage>()).MessageId);
            await lost.Send(new MessageReceipt { MessageId = id }); // right ID, wrong kind
            await lost.Send(new DeleteReceiptMessage { MessageId = "unrelated" });
            await lost.Barrier();
            Assert.Equal(id, app.History.GetNextPendingDeletion(peer));
        } // Commit/receipt at the other end is unknown.
        await Until(() => app.Connections.GetConnection(peer) == null);
        using var retry = await DialAsync(app, peer);
        Assert.Equal(id, (await retry.Read<DeleteMessage>()).MessageId);
        await retry.Send(new DeleteReceiptMessage { MessageId = id });
        var next = await retry.Read<TextMessage>();
        Assert.Equal("waiting behind delete", next.Text);
        await retry.Send(new DeleteReceiptMessage { MessageId = id }); // duplicate
        await retry.Send(new DeleteReceiptMessage { MessageId = next.MessageId }); // not an ordinary receipt
        await retry.Barrier();
        Assert.Null(app.History.GetNextPendingDeletion(peer));
        Assert.Equal(next.MessageId, app.History.GetNextPending(peer)!.Id);
        await retry.Send(new MessageReceipt { MessageId = next.MessageId });
        await Until(() => app.History.GetNextPending(peer) == null);
    }

    [Fact]
    public async Task FailedRemoteCommitSendsNoReceiptAndReplayAfterRestartCannotResurrectDeletedText()
    {
        const string peer = "source";
        var original = new TextMessage { MessageId = "delivered", Text = "original", CreatedUtc = DateTimeOffset.UtcNow };
        var late = new TextMessage { MessageId = "delayed", Text = "late delivery", CreatedUtc = DateTimeOffset.UtcNow };
        var id = original.MessageId;
        await using (var app = Open("alice"))
        {
            await app.StartAsync(Ct);
            using (var first = await DialAsync(app, peer, ordinaryReceipts: false))
            {
                await first.Send(original);
                await first.Barrier();
                Assert.NotNull(app.History.GetMessage(id, peer));
                ExecuteSql("CREATE TRIGGER fail_delete BEFORE DELETE ON messages BEGIN SELECT RAISE(ABORT, 'storage failure'); END");
                // Send both in one write: a disconnect or a pong is permitted, a deletion receipt isn't.
                var frames = MessageFramer.Encode(new DeleteMessage { MessageId = id }, first.Key)
                    .Concat(MessageFramer.Encode(new PingMessage(), first.Key)).ToArray();
                await first.Stream.WriteAsync(frames, Ct);
                ProtocolMessage? reply;
                try { reply = await MessageFramer.ReadFrameAsync(first.Stream, first.Key, Ct); }
                catch (IOException e) when (e.InnerException is SocketException) { reply = null; }
                Assert.True(reply is null or PongMessage, $"Unexpected response to failed delete: {reply?.GetType().Name}");
                Assert.NotNull(app.History.GetMessage(id, peer));
            }
            await Until(() => app.Connections.GetConnection(peer) == null);
            ExecuteSql("DROP TRIGGER fail_delete");
            using var retry = await DialAsync(app, peer, ordinaryReceipts: false);
            for (var i = 0; i < 2; i++)
            {
                await retry.Send(new DeleteMessage { MessageId = id });
                Assert.Equal(id, (await retry.Read<DeleteReceiptMessage>()).MessageId);
                Assert.Null(app.History.GetMessage(id, peer));
            }
            // This delete overtakes its payload: no ordinary inbound receipt exists to suppress it.
            await retry.Send(new DeleteMessage { MessageId = late.MessageId });
            Assert.Equal(late.MessageId, (await retry.Read<DeleteReceiptMessage>()).MessageId);
        }
        await using var reopened = Open("alice");
        var added = new ConcurrentQueue<ChatMessage>();
        reopened.MessageAdded += (_, m) => added.Enqueue(m);
        await reopened.StartAsync(Ct);
        using var replay = await DialAsync(reopened, peer);
        foreach (var stale in new[] { original, late })
        {
            await replay.Send(stale);
            Assert.Equal(stale.MessageId, (await replay.Read<MessageReceipt>()).MessageId);
        }
        await replay.Barrier();
        Assert.Empty(added);
        Assert.Empty(reopened.History.GetForPeer(peer));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteIsSentOncePerSessionUntilPeerAdvertisesDeleteReceipts(bool ordinaryReceipts)
    {
        const string peer = "receiver";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var app = Open("alice"); // manual outbound only, no automatic redials
        async Task<WirePeer> Accept(bool supportsDeleteReceipts = false)
        {
            await app.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, Ct);
            var client = await listener.AcceptTcpClientAsync(Ct);
            var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(client.GetStream(), null, Ct));
            Assert.True(hello.SupportsDeleteReceipts);
            var wire = new WirePeer(client, new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64)), Ct);
            if (supportsDeleteReceipts)
                await wire.Send(new AuthAcceptMessage
                    { PeerId = peer, DisplayName = peer, AppVersion = AppRelease.Version, SupportsDeleteReceipts = true });
            else
            {
                // Omit the optional delete-receipt capability entirely.
                var json = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "AuthAccept", peerId = peer, displayName = peer,
                    appVersion = AppRelease.Version, supportsReceipts = ordinaryReceipts
                });
                var payload = wire.Key.Encrypt(json);
                var frame = new byte[4 + payload.Length];
                BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length);
                payload.CopyTo(frame, 4);
                await wire.Stream.WriteAsync(frame, Ct);
            }
            await Until(() => app.Connections.GetConnection(peer) != null);
            return wire;
        }
        async Task<string> SendText(WirePeer wire, string body)
        {
            await app.SendTextAsync(peer, body);
            var text = await wire.Read<TextMessage>();
            Assert.Equal(body, text.Text);
            if (ordinaryReceipts) await wire.Send(new MessageReceipt { MessageId = text.MessageId });
            await Until(() => app.History.GetNextPending(peer) == null);
            return text.MessageId;
        }

        string id;
        using (var seed = await Accept()) id = await SendText(seed, "remove me");
        await Until(() => app.Connections.GetConnection(peer) == null);
        await app.DeleteMessageAsync(id, peer, forPeer: true);
        for (var i = 0; i < 2; i++)
        {
            using (var session = await Accept())
            {
                Assert.Equal(id, (await session.Read<DeleteMessage>()).MessageId);
                var other = await SendText(session, $"still usable {i}"); // wakes the outbox again
                await session.Send(new DeleteMessage { MessageId = other });
                await session.Barrier(); // An unnegotiated delete receipt would precede the pong.
                Assert.Null(app.History.GetMessage(other, peer));
                Assert.Equal(id, app.History.GetNextPendingDeletion(peer));
            }
            await Until(() => app.Connections.GetConnection(peer) == null);
        }
        using var withReceipts = await Accept(supportsDeleteReceipts: true);
        Assert.Equal(id, (await withReceipts.Read<DeleteMessage>()).MessageId);
        await withReceipts.Send(new DeleteReceiptMessage { MessageId = id });
        await Until(() => app.History.GetNextPendingDeletion(peer) == null);
    }

    private async Task<WirePeer> DialAsync(ChatAppService app, string peer, bool ordinaryReceipts = true)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, app.Connections.LocalPort, Ct);
        var key = AesCipher.GenerateKey();
        var wire = new WirePeer(client, new AesCipher(key), Ct);
        await MessageFramer.WriteFrameAsync(wire.Stream, new AuthHelloMessage
        {
            AppVersion = AppRelease.Version,
            PeerId = peer, DisplayName = peer, SessionKeyBase64 = Convert.ToBase64String(key),
            SupportsReceipts = ordinaryReceipts, SupportsDeleteReceipts = true
        }, null, Ct);
        Assert.True((await wire.Read<AuthAcceptMessage>()).SupportsDeleteReceipts);
        await Until(() => app.Connections.GetConnection(peer) != null);
        return wire;
    }

    private sealed class WirePeer(TcpClient client, AesCipher key, CancellationToken ct) : IDisposable
    {
        public AesCipher Key => key;
        public NetworkStream Stream => client.GetStream();
        public Task Send(ProtocolMessage message) => MessageFramer.WriteFrameAsync(Stream, message, Key, ct);
        public async Task<T> Read<T>() where T : ProtocolMessage =>
            Assert.IsType<T>(await MessageFramer.ReadFrameAsync(Stream, Key, ct));
        public async Task Barrier()
        {
            await Send(new PingMessage { TimestampUtcTicks = 42 });
            Assert.Equal(42, (await Read<PongMessage>()).TimestampUtcTicks);
        }
        public void Dispose() => client.Dispose();
    }

    private void ExecuteSql(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Db("alice")}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private async Task Until(Func<bool> ready)
    {
        while (!ready()) await Task.Delay(10, Ct);
    }

    public void Dispose()
    {
        _deadline.Dispose();
        foreach (var path in _root.GetFiles("chat.db", SearchOption.AllDirectories))
        {
            using var db = new SqliteConnection($"Data Source={path.FullName}");
            SqliteConnection.ClearPool(db);
        }
        _root.Delete(recursive: true);
    }
}
