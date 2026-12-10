using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class ChatRemovalTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatRemove-");
    private ChatAppService Open(string profile = "local") =>
        new(Path.Combine(_root.FullName, profile, "chat.db"), enablePortMapping: false, enableLanDiscovery: false);

    [Fact]
    public async Task OfflineRemovalIsAtomicAndOnlyUnlinksThisChatsManagedCopies()
    {
        const string peer = "remove", other = "keep";
        var source = Path.Combine(_root.FullName, "original.bin");
        await File.WriteAllBytesAsync(source, [4, 5, 6]);
        var db = Path.Combine(_root.FullName, "local", "chat.db");
        await using (var app = Open())
        {
            foreach (var id in new[] { peer, other })
            {
                app.Peers.Upsert(new KnownPeer { PeerId = id, DisplayName = id });
                await app.SendTextAsync(id, "queued text");
                await app.SendFileAsync(id, source);
            }
            var snapshot = app.History.GetFiles(peer).Single().FilePath!;
            var untouched = app.History.GetFiles(other).Single().FilePath!;
            var inbox = Path.Combine(_root.FullName, "local", "files", "received.bin");
            File.Copy(source, inbox);
            app.History.Insert(new ChatMessage { Id = "received", PeerId = peer,
                Direction = MessageDirection.Inbound, Type = ChatMessageType.File, FilePath = inbox });

            using var storage = new SqliteConnection($"Data Source={db}");
            storage.Open();
            using var fail = storage.CreateCommand();
            fail.CommandText = "CREATE TRIGGER reject_forget BEFORE DELETE ON known_peers BEGIN SELECT RAISE(ABORT, 'disk error'); END";
            fail.ExecuteNonQuery();
            await Assert.ThrowsAsync<SqliteException>(() => app.DeleteChatAsync(peer));
            Assert.True(app.Peers.IsKnown(peer));
            Assert.Equal(3, app.History.GetForPeer(peer).Count);
            Assert.True(File.Exists(snapshot) && File.Exists(inbox));
            Assert.Empty(app.History.GetDeletedChatInboxFiles());
            fail.CommandText = "DROP TRIGGER reject_forget";
            fail.ExecuteNonQuery();

            await app.DeleteChatAsync(peer);
            Assert.False(File.Exists(snapshot));
            Assert.False(File.Exists(inbox));
            Assert.True(File.Exists(untouched));
            Assert.True(File.Exists(source));
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.SendTextAsync(peer, "stale composer"));
            await app.DeleteChatAsync(peer); // Retrying is harmless.
        }

        await using var reopened = Open();
        Assert.Equal(other, Assert.Single(reopened.Peers.GetAll()).PeerId);
        Assert.Empty(reopened.History.GetForPeer(peer));
        Assert.Null(reopened.History.GetNextPending(peer));
        Assert.Null(reopened.History.GetNextPendingDeletion(peer));
        Assert.Equal(2, reopened.History.GetForPeer(other).Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SendTextAsync(peer, "stale send after restart"));

        // The other person's app still knows this device and may redial on startup.
        // Only a new invitation, not their background retry, should open a dialog.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var prompts = 0;
        reopened.IncomingConnection += (_, r) => { Interlocked.Increment(ref prompts); r.Decision.TrySetResult(true); };
        await reopened.StartAsync(ct);
        using var retry = new TcpClient();
        await retry.ConnectAsync(IPAddress.Loopback, reopened.Connections.LocalPort, ct);
        var key = AesCipher.GenerateKey();
        await MessageFramer.WriteFrameAsync(retry.GetStream(), new AuthHelloMessage
        {
            AppVersion = AppRelease.Version,
            PeerId = peer, DisplayName = peer, SessionKeyBase64 = Convert.ToBase64String(key),
            ExpectedPeerId = reopened.Identity.PeerId
        }, null, ct);
        Assert.IsType<AuthDenyMessage>(await MessageFramer.ReadFrameAsync(retry.GetStream(), new AesCipher(key), ct));
        Assert.Equal(0, Volatile.Read(ref prompts));
        Assert.False(reopened.Peers.IsKnown(peer));
    }

    [Fact]
    public async Task RestartFinishesFileCleanupIfAppStoppedAfterDatabaseCommit()
    {
        var inbox = Path.Combine(_root.FullName, "local", "files", "attachment.dat");
        var download = Path.Combine(_root.FullName, "export.dat");
        await using (var app = Open())
        {
            foreach (var path in new[] { inbox, download })
            {
                await File.WriteAllTextAsync(path, "download");
                app.History.Insert(new ChatMessage { Id = Path.GetFileName(path), PeerId = "peer",
                    Direction = MessageDirection.Inbound, Type = ChatMessageType.File, FilePath = path });
            }
            app.History.DeleteConversation("peer"); // Simulate exit before filesystem cleanup.
            Assert.True(File.Exists(inbox));
        }
        await using var reopened = Open();
        Assert.False(File.Exists(inbox));
        Assert.True(File.Exists(download));
        Assert.Empty(reopened.History.GetDeletedChatInboxFiles());
    }

    [Fact]
    public async Task DeletingOnlineLeavesRemoteChatAloneAndExplicitReinviteDoesNotRestoreOldMessages()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await using var alice = Open("alice");
        await using var bob = Open("bob");
        var a = alice.Identity.PeerId;
        var b = bob.Identity.PeerId;
        var invitations = 0;
        bob.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
        alice.IncomingConnection += (_, r) =>
        {
            if (r.Hello.ExpectedPeerId is null) Interlocked.Increment(ref invitations);
            r.Decision.TrySetResult(r.Hello.ExpectedPeerId is null);
        };
        async Task Until(Func<bool> done)
        {
            while (!done()) await Task.Delay(10, ct);
        }

        await Task.WhenAll(alice.StartAsync(ct), bob.StartAsync(ct));
        var first = await alice.Connections.ConnectAsync("127.0.0.1", bob.Connections.LocalPort, ct);
        Assert.True(await first.Authentication.WaitAsync(ct));
        await bob.SendTextAsync(a, "old message");
        await Until(() => alice.History.GetForPeer(b).Count == 1 && bob.History.GetNextPending(a) is null);
        await alice.DeleteChatAsync(b).WaitAsync(ct);
        await Until(() => bob.Connections.GetConnection(a) is null);
        Assert.False(alice.Peers.IsKnown(b));
        Assert.Empty(alice.History.GetForPeer(b));
        Assert.True(bob.Peers.IsKnown(a));
        Assert.Equal("old message", Assert.Single(bob.History.GetForPeer(a)).Body);

        var invited = await bob.Connections.ConnectAsync("127.0.0.1", alice.Connections.LocalPort, ct);
        Assert.True(await invited.Authentication.WaitAsync(ct));
        Assert.Equal(1, Volatile.Read(ref invitations));
        await bob.SendTextAsync(a, "new message");
        await Until(() => bob.History.GetNextPending(a) is null);
        Assert.Equal("new message", Assert.Single(alice.History.GetForPeer(b)).Body);
        await alice.SendTextAsync(b, "welcome back");
        await Until(() => bob.History.GetForPeer(a).Count == 3);
    }

    public void Dispose()
    {
        foreach (var file in _root.GetFiles("chat.db", SearchOption.AllDirectories))
        {
            using var pool = new SqliteConnection($"Data Source={file.FullName}");
            SqliteConnection.ClearPool(pool);
        }
        _root.Delete(true);
    }
}
