using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class OfflineDeliveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatOutbox-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));
    private CancellationToken Ct => _deadline.Token;
    private ChatAppService Open(string profile) =>
        new(Path.Combine(_root.FullName, profile, "chat.db"), enablePortMapping: false, enableLanDiscovery: false);

    [Fact]
    public async Task QueuedTextImageAndFileSurviveRestartAndArriveInOrder()
    {
        string peerId, senderId;
        var source = Path.Combine(_root.FullName, "document.bin");
        var data = new byte[150_541];
        new Random(7).NextBytes(data);
        await File.WriteAllBytesAsync(source, data, Ct);
        await using (var a = Open("a"))
        {
            senderId = a.Identity.PeerId;
            await a.StartAsync(Ct);
            await using (var b = Open("b"))
            {
                peerId = b.Identity.PeerId;
                b.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
                await b.StartAsync(Ct);
                await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, Ct);
                await Until(() => a.Connections.GetConnection(peerId) != null && b.Connections.GetConnection(senderId) != null);
            }
            await Until(() => a.Connections.GetConnection(peerId) == null);
            await a.SendTextAsync(peerId, "please review");
            await a.SendImageAsync(peerId, [5, 6, 7], "image/png");
            await a.SendFileAsync(peerId, source, Ct);
            File.Delete(source); // Delivery must use the snapshot the sender selected.
            Assert.All(a.History.GetForPeer(peerId), m => Assert.True(m.IsPending));
        }

        await using var receiver = Open("b");
        var arrivals = new System.Collections.Concurrent.ConcurrentQueue<ChatMessage>();
        receiver.MessageAdded += (_, m) => arrivals.Enqueue(m);
        await receiver.StartAsync(Ct);
        await using var sender = Open("a");
        var expected = sender.History.GetForPeer(peerId);
        Assert.Equal(3, expected.Count);
        await sender.StartAsync(Ct); // no manual connection on restart
        await Until(() => sender.Connections.GetConnection(peerId) != null);
        await Until(() => arrivals.Count == 3);
        await Until(() => sender.History.GetForPeer(peerId).All(m => !m.IsPending));
        Assert.Equal(expected.Select(m => m.Id), arrivals.Select(m => m.Id));
        var received = receiver.History.GetForPeer(senderId);
        Assert.Equal(expected[0].Body, received[0].Body);
        Assert.Equal(expected[1].Body, received[1].Body);
        Assert.Equal(data, await File.ReadAllBytesAsync(received[2].FilePath!, Ct));
        foreach (var (app, peer) in new[] { (sender, peerId), (receiver, senderId) })
        {
            using var image = app.OpenAttachment(expected[1].Id, peer);
            using var exported = new MemoryStream();
            await image.CopyToAsync(exported, Ct);
            Assert.Equal(new byte[] { 5, 6, 7 }, exported.ToArray());
            using var file = app.OpenAttachment(expected[2].Id, peer);
            Assert.IsType<FileStream>(file); // Export does not buffer a whole file.
            exported.SetLength(0);
            await file.CopyToAsync(exported, Ct);
            Assert.Equal(data, exported.ToArray());
        }
    }

    [Fact]
    public async Task ReconnectRepairsAcknowledgedHistoryAfterPeerRollbackButHonorsItsPrivateDelete()
    {
        string alice, bob, sharedDelete, privateDelete, fileId;
        var db = Path.Combine(_root.FullName, "b", "chat.db");
        var checkpoint = Path.Combine(_root.FullName, "checkpoint.db");
        static void Backup(string from, string to)
        {
            using var source = new SqliteConnection($"Data Source={from};Pooling=false");
            using var destination = new SqliteConnection($"Data Source={to};Pooling=false");
            source.Open(); destination.Open();
            source.BackupDatabase(destination);
        }

        await using (var a = Open("a"))
        await using (var b = Open("b"))
        {
            alice = a.Identity.PeerId; bob = b.Identity.PeerId;
            b.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
            await Task.WhenAll(a.StartAsync(Ct), b.StartAsync(Ct));
            await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, Ct);
            await a.SendTextAsync(bob, "shared delete after checkpoint");
            await a.SendTextAsync(bob, "private delete before checkpoint");
            await Until(() => a.History.GetNextPending(bob) is null && b.History.GetForPeer(alice).Count == 2);
            var ids = b.History.GetForPeer(alice);
            (sharedDelete, privateDelete) = (ids[0].Id, ids[1].Id);
            await b.DeleteMessageAsync(privateDelete, alice, forPeer: false);
            Backup(db, checkpoint);

            await a.DeleteMessageAsync(sharedDelete, bob, forPeer: true);
            var path = Path.Combine(_root.FullName, "after.txt");
            await File.WriteAllTextAsync(path, "retained attachment", Ct);
            await a.SendFileAsync(bob, path, Ct);
            File.Delete(path);
            await Until(() => a.History.GetNextPendingDeletion(bob) is null && a.History.GetNextPending(bob) is null);
            var file = Assert.Single(b.History.GetForPeer(alice));
            fileId = file.Id;
            File.Delete(file.FilePath!); // The checkpoint predates this transfer.
        }
        Backup(checkpoint, db);
        await using var sender = Open("a");
        await using var receiver = Open("b");
        Assert.Null(sender.History.GetNextPendingDeletion(bob));
        Assert.Null(sender.History.GetNextPending(bob)); // Nothing is queued on either side.
        Assert.Equal(sharedDelete, Assert.Single(receiver.History.GetForPeer(alice)).Id);
        await Task.WhenAll(sender.StartAsync(Ct), receiver.StartAsync(Ct));
        await Until(() => receiver.History.GetMessage(sharedDelete, alice) is null &&
            receiver.History.GetMessage(fileId, alice) is not null && sender.History.GetNextPending(bob) is null);
        Assert.Equal(fileId, Assert.Single(receiver.History.GetForPeer(alice)).Id);
        Assert.NotNull(sender.History.GetMessage(privateDelete, bob)); // Private delete was neither propagated nor resurrected.
        using var reader = new StreamReader(receiver.OpenAttachment(fileId, alice));
        Assert.Equal("retained attachment", await reader.ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task DisconnectBeforeReceiptRetriesSameIdAndWaitsForCorrectConfirmation()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var sender = Open("a");
        var peerId = Guid.NewGuid().ToString("N");
        async Task<(TcpClient, AesCipher)> AcceptAsync()
        {
            await sender.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, Ct);
            var client = await listener.AcceptTcpClientAsync(Ct);
            var stream = client.GetStream();
            var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, Ct));
            Assert.True(hello.SupportsReceipts);
            var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
            await MessageFramer.WriteFrameAsync(stream, new AuthAcceptMessage
            {
                PeerId = peerId, DisplayName = "Test receiver",
                AppVersion = AppRelease.Version, SupportsReceipts = true
            }, cipher, Ct);
            await Until(() => sender.Connections.GetConnection(peerId) != null);
            return (client, cipher);
        }
        var (first, key) = await AcceptAsync();
        string id;
        using (first)
        {
            await sender.SendTextAsync(peerId, "send once");
            var sent = Assert.IsType<TextMessage>(await MessageFramer.ReadFrameAsync(first.GetStream(), key, Ct));
            id = sent.MessageId;
            Assert.True(Assert.Single(sender.History.GetForPeer(peerId)).IsPending);
        }
        await Until(() => sender.Connections.GetConnection(peerId) == null);
        var (second, key2) = await AcceptAsync();
        using (second)
        {
            var sent = Assert.IsType<TextMessage>(await MessageFramer.ReadFrameAsync(second.GetStream(), key2, Ct));
            Assert.Equal(id, sent.MessageId);
            var stream = second.GetStream();
            await MessageFramer.WriteFrameAsync(stream, new MessageReceipt { MessageId = "other" }, key2, Ct);
            await MessageFramer.WriteFrameAsync(stream, new PingMessage(), key2, Ct);
            Assert.IsType<PongMessage>(await MessageFramer.ReadFrameAsync(stream, key2, Ct));
            Assert.True(Assert.Single(sender.History.GetForPeer(peerId)).IsPending);
            await MessageFramer.WriteFrameAsync(stream, new MessageReceipt { MessageId = id }, key2, Ct);
            await Until(() => !Assert.Single(sender.History.GetForPeer(peerId)).IsPending);
        }
    }

    [Fact]
    public async Task ReceiptCommitFailureReconnectsAndReplaysWithoutDuplicatingTheMessage()
    {
        await using var a = Open("a");
        await using var b = Open("b");
        b.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
        await Task.WhenAll(a.StartAsync(Ct), b.StartAsync(Ct));
        await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, Ct);
        await Until(() => a.Connections.GetConnection(b.Identity.PeerId) != null);

        using var storage = new SqliteConnection($"Data Source={Path.Combine(_root.FullName, "a", "chat.db")}");
        storage.Open();
        using var cmd = storage.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER hold_receipt BEFORE UPDATE OF is_pending ON messages
            BEGIN SELECT RAISE(ABORT, 'disk write failed'); END
            """;
        cmd.ExecuteNonQuery();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.PeerDisconnected += (_, _) => lost.TrySetResult();
        await a.SendTextAsync(b.Identity.PeerId, "store it once");
        await lost.Task.WaitAsync(Ct);
        var firstCopy = Assert.Single(b.History.GetForPeer(a.Identity.PeerId));
        Assert.True(a.History.GetMessage(firstCopy.Id, b.Identity.PeerId)!.IsPending);

        cmd.CommandText = "DROP TRIGGER hold_receipt";
        cmd.ExecuteNonQuery();
        // The peer also queues a reply: both receive loops must keep handling
        // receipts even when both senders have their own unconfirmed message.
        await b.SendTextAsync(a.Identity.PeerId, "got it");
        await Until(() => a.History.GetForPeer(b.Identity.PeerId) is { Count: 2 } left && left.All(m => !m.IsPending)
            && b.History.GetForPeer(a.Identity.PeerId) is { Count: 2 } right && right.All(m => !m.IsPending));
        Assert.Equal(firstCopy.Id, Assert.Single(b.History.GetForPeer(a.Identity.PeerId), m => m.Direction == MessageDirection.Inbound).Id);
    }

    [Fact]
    public async Task InterruptedFileRestartsCleanlyAndReplayDoesNotDuplicateOrResurrectIt()
    {
        await using var b = Open("b");
        b.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
        await b.StartAsync(Ct);
        var senderId = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid().ToString("N");
        async Task<(TcpClient, AesCipher)> Dial()
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, b.Connections.LocalPort, Ct);
            var key = AesCipher.GenerateKey();
            var cipher = new AesCipher(key);
            await MessageFramer.WriteFrameAsync(client.GetStream(), new AuthHelloMessage
            {
                PeerId = senderId, DisplayName = "Source", SessionKeyBase64 = Convert.ToBase64String(key),
                AppVersion = AppRelease.Version, SupportsReceipts = true
            }, null, Ct);
            var accept = Assert.IsType<AuthAcceptMessage>(await MessageFramer.ReadFrameAsync(client.GetStream(), cipher, Ct));
            Assert.True(accept.SupportsReceipts);
            return (client, cipher);
        }
        FileStartMessage Start(string transfer) => new()
        {
            MessageId = id, TransferId = transfer, FileName = "attachment.dat", FileSize = 3, CreatedUtc = DateTimeOffset.UtcNow
        };
        var (first, key1) = await Dial();
        using (first)
        {
            var stream = first.GetStream();
            await MessageFramer.WriteFrameAsync(stream, Start("partial"), key1, Ct);
            await MessageFramer.WriteFrameAsync(stream, new FileChunkMessage { TransferId = "partial", DataBase64 = "AQ==" }, key1, Ct);
            await MessageFramer.WriteFrameAsync(stream, new PingMessage(), key1, Ct);
            Assert.IsType<PongMessage>(await MessageFramer.ReadFrameAsync(stream, key1, Ct));
        }
        var files = Path.Combine(_root.FullName, "b", "files");
        await Until(() => b.Connections.GetConnection(senderId) == null && !Directory.EnumerateFiles(files).Any());
        var (second, key2) = await Dial();
        using (second)
        {
            var stream = second.GetStream();
            async Task Deliver(string transfer)
            {
                await MessageFramer.WriteFrameAsync(stream, Start(transfer), key2, Ct);
                await MessageFramer.WriteFrameAsync(stream, new FileChunkMessage
                { TransferId = transfer, DataBase64 = "AQID" }, key2, Ct);
                await MessageFramer.WriteFrameAsync(stream, new FileEndMessage { TransferId = transfer }, key2, Ct);
                Assert.Equal(id, Assert.IsType<MessageReceipt>(await MessageFramer.ReadFrameAsync(stream, key2, Ct)).MessageId);
            }
            await Deliver("first-full");
            await Deliver("lost-ack-retry");
            var file = Assert.Single(b.History.GetForPeer(senderId));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(file.FilePath!, Ct));
            Assert.Single(Directory.GetFiles(files));
            await b.DeleteMessageAsync(id, senderId, forPeer: false);
            await Deliver("late-retry");
            Assert.Empty(b.History.GetForPeer(senderId));
        }
    }

    [Fact]
    public async Task ReopenReclaimsAbandonedSnapshotsButKeepsPendingAndDeliveredFiles()
    {
        var source = Path.Combine(_root.FullName, "picture.dat");
        await File.WriteAllBytesAsync(source, [1, 2, 3], Ct);
        const string peer = "peer";
        string keep;
        var dir = Path.Combine(_root.FullName, "a", "outbox");
        await using (var app = Open("a"))
        {
            for (var i = 0; i < 3; i++)
                await app.SendFileAsync(peer, source, Ct);
            var queued = app.History.GetForPeer(peer);
            keep = queued[0].Id;
            // Deleted rows leave orphans after a crash; delivered rows keep their file.
            Assert.True(app.History.DeleteMessage(queued[1].Id, peer));
            Assert.True(app.History.MarkSent(queued[2].Id, peer));
            Assert.Equal(3, Directory.GetFiles(dir).Length);
        }
        var files = Path.Combine(_root.FullName, "a", "files");
        var partial = Path.Combine(files, $"{Guid.NewGuid():N}.part");
        var completed = Path.Combine(files, $"{Guid.NewGuid():N}_notes.part");
        await File.WriteAllBytesAsync(partial, [4], Ct);
        await File.WriteAllBytesAsync(completed, [5], Ct);
        await using var reopened = Open("a");
        Assert.False(File.Exists(partial));
        Assert.True(File.Exists(completed));
        Assert.Equal(2, Directory.GetFiles(dir).Length);
        Assert.Equal(keep, reopened.History.GetNextPending(peer)!.Id);
        foreach (var snapshot in Directory.GetFiles(dir))
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(snapshot, Ct));
    }

    [Fact]
    public async Task CancelAndClearRemoveUnsentFilesButNotOriginals()
    {
        await using var app = Open("a");
        var peerId = Guid.NewGuid().ToString("N");
        var original = Path.Combine(_root.FullName, "note.txt");
        await File.WriteAllTextAsync(original, "original", Ct);
        await app.SendFileAsync(peerId, original, Ct);
        var message = Assert.Single(app.History.GetForPeer(peerId));
        await app.DeleteMessageAsync(message.Id, peerId, forPeer: false);
        Assert.Empty(app.History.GetForPeer(peerId));
        await app.SendFileAsync(peerId, original, Ct);
        app.ClearHistory(peerId);
        Assert.Empty(app.History.GetForPeer(peerId));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root.FullName, "a", "outbox")));
        Assert.Equal("original", await File.ReadAllTextAsync(original, Ct));
    }

    private async Task Until(Func<bool> ready)
    {
        while (!ready())
            await Task.Delay(10, Ct);
    }

    public void Dispose()
    {
        _deadline.Dispose();
        foreach (var db in _root.GetFiles("chat.db", SearchOption.AllDirectories))
        {
            using var pool = new SqliteConnection($"Data Source={db.FullName}");
            SqliteConnection.ClearPool(pool);
        }
        _root.Delete(true);
    }
}
