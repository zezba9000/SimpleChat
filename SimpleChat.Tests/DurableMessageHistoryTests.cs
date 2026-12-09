using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Persistence;

namespace SimpleChat.Tests;

public sealed class DurableMessageHistoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatOutbox-");
    private string DatabasePath => Path.Combine(_root.FullName, "chat.db");

    [Fact]
    public void UpgradePreservesHistoryWithoutQueuingItAndBackfillsScopedReceipts()
    {
        using (var original = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            original.Open();
            using var seed = original.CreateCommand();
            seed.CommandText =
                """
                CREATE TABLE messages (
                    id TEXT PRIMARY KEY NOT NULL,
                    peer_id TEXT NOT NULL,
                    direction INTEGER NOT NULL,
                    type INTEGER NOT NULL,
                    body TEXT NULL,
                    file_path TEXT NULL,
                    file_name TEXT NULL,
                    created_utc TEXT NOT NULL,
                    deleted INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX ix_messages_peer ON messages(peer_id, created_utc);
                INSERT INTO messages VALUES
                    ('old-out', 'p1', 0, 0, 'already sent', NULL, NULL, '2026-01-01T00:00:00.0000000Z', 0),
                    ('old-in', 'p1', 1, 2, 'file', 'received/file', 'file', '2026-01-02T00:00:00.0000000Z', 0),
                    ('removed', 'p1', 1, 1, 'data:image/png;base64,abc', NULL, NULL, '2026-01-03T00:00:00.0000000Z', 1),
                    ('hidden-out', 'p1', 0, 0, 'old private deletion', NULL, NULL, '2026-01-04T00:00:00.0000000Z', 1);
                CREATE TABLE local_identity (
                    id INTEGER PRIMARY KEY CHECK (id = 1), peer_id TEXT NOT NULL, display_name TEXT NOT NULL
                );
                INSERT INTO local_identity VALUES (1, 'local-id', 'Alice');
                """;
            seed.ExecuteNonQuery();
        }

        using (var db = new AppDatabase(DatabasePath))
        {
            var history = new MessageHistory(db);
            Assert.Equal("local-id", new LocalIdentityStore(db).GetOrCreate().PeerId);
            var rows = history.GetForPeer("p1");
            Assert.Equal(new[] { "old-out", "old-in" }, rows.Select(x => x.Id));
            Assert.All(rows, x => Assert.False(x.IsPending));
            Assert.Equal("already sent", rows[0].Body);
            Assert.Equal("received/file", rows[1].FilePath);
            Assert.Null(history.GetNextPending("p1"));
            Assert.False(history.HasReceived("old-out", "p1"));
            Assert.True(history.HasReceived("old-in", "p1"));
            Assert.False(history.TryInsertReceived(Incoming("removed", "p1")));
            Assert.True(history.DeleteMessage("old-in", "p1"));
        }

        using var reopened = new AppDatabase(DatabasePath);
        var afterRestart = new MessageHistory(reopened);
        Assert.False(afterRestart.TryInsertReceived(Incoming("old-in", "p1")));
        Assert.True(afterRestart.TryInsertReceived(Incoming("old-in", "p2")));
        Assert.Null(afterRestart.GetNextPending("p1"));
        Assert.Null(afterRestart.GetNextPendingDeletion("p1"));
        afterRestart.ClearForEveryone("p1");
        Assert.True(afterRestart.MarkDeletionSynced("hidden-out", "p1"));
        Assert.True(afterRestart.MarkDeletionSynced("removed", "p1"));
    }

    [Fact]
    public void QueueSurvivesRestartInInsertionOrderAndOnlyMatchingPendingRowsCanBeAcknowledged()
    {
        using (var db = new AppDatabase(DatabasePath))
        {
            var history = new MessageHistory(db);
            var first = Outgoing("shared-id", "p1", day: 2);
            history.Enqueue(first);
            Assert.True(first.IsPending);
            history.Enqueue(Outgoing("second", "p1", day: 1));
            history.Enqueue(Outgoing("shared-id", "p2"));
            history.Insert(Outgoing("sent", "p1"));
        }

        using (var db = new AppDatabase(DatabasePath))
        {
            var history = new MessageHistory(db);
            Assert.Equal("shared-id", history.GetNextPending("p1")!.Id);
            Assert.True(history.GetNextPending("p1")!.IsPending);
            Assert.False(history.MarkSent("shared-id", "stranger"));
            Assert.False(history.MarkSent("sent", "p1"));
            Assert.True(history.MarkSent("shared-id", "p1"));
            Assert.False(history.MarkSent("shared-id", "p1"));
            Assert.Equal("second", history.GetNextPending("p1")!.Id);
            Assert.Equal("shared-id", history.GetNextPending("p2")!.Id);
            Assert.True(history.DeleteMessage("second", "p1"));
            Assert.False(history.MarkSent("second", "p1"));
        }

        using var reopened = new AppDatabase(DatabasePath);
        var afterRestart = new MessageHistory(reopened);
        Assert.Null(afterRestart.GetNextPending("p1"));
        Assert.False(afterRestart.GetForPeer("p1").Single(x => x.Id == "shared-id").IsPending);
        Assert.Equal("shared-id", afterRestart.GetNextPending("p2")!.Id);
    }

    [Fact]
    public void CompletedInboundMessagesAreIdempotentAcrossDeleteClearAndRestart()
    {
        using (var db = new AppDatabase(DatabasePath))
        {
            var history = new MessageHistory(db);
            Assert.True(history.TryInsertReceived(Incoming("id", "p1", "original")));
            Assert.False(history.TryInsertReceived(Incoming("id", "p1", "replacement")));
            Assert.Equal("original", Assert.Single(history.GetForPeer("p1")).Body);
            Assert.False(history.HasReceived("id", "p2"));
            Assert.True(history.TryInsertReceived(Incoming("id", "p2")));
            Assert.False(history.DeleteMessage("id", "stranger"));
            Assert.True(history.DeleteMessage("id", "p1"));
            history.ClearForPeer("p2");
            history.Insert(Incoming("import", "p3"));
            history.ClearAll();
        }

        using var reopened = new AppDatabase(DatabasePath);
        var afterRestart = new MessageHistory(reopened);
        foreach (var (id, peer) in new[] { ("id", "p1"), ("id", "p2"), ("import", "p3") })
        {
            Assert.True(afterRestart.HasReceived(id, peer));
            Assert.False(afterRestart.TryInsertReceived(Incoming(id, peer)));
            Assert.Empty(afterRestart.GetForPeer(peer));
        }
        Assert.True(afterRestart.TryInsertReceived(Incoming("id", "p4")));
    }

    [Fact]
    public void PendingFilesSnapshotExcludesReceivedAndSentFilesAndSurvivesClear()
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        history.Enqueue(Outgoing("f1", "p1", ChatMessageType.File));
        history.Enqueue(Outgoing("sent-file", "p1", ChatMessageType.File));
        history.Enqueue(Outgoing("f2", "p2", ChatMessageType.File));
        history.Enqueue(Outgoing("not-file", "p2"));
        Assert.True(history.MarkSent("sent-file", "p1"));
        Assert.True(history.TryInsertReceived(Incoming("received-file", "p1", type: ChatMessageType.File)));

        var snapshot = history.GetPendingFiles();
        Assert.Equal(new[] { "f1", "f2" }, snapshot.Select(x => x.Id));
        Assert.Equal("staged/f1", Assert.Single(history.GetPendingFiles("p1")).FilePath);
        history.ClearForPeer("p1");
        Assert.Null(history.GetNextPending("p1"));
        Assert.Equal("f2", Assert.Single(history.GetPendingFiles()).Id);
        history.ClearAll();
        Assert.Null(history.GetNextPending("p2"));
        Assert.Empty(history.GetPendingFiles());
        Assert.Equal(new[] { "staged/f1", "staged/f2" }, snapshot.Select(x => x.FilePath));
    }

    [Fact]
    public void LocalOutboundIdIsNotProofOfReceipt()
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        history.Enqueue(Outgoing("same", "p1"));
        Assert.True(history.TryInsertReceived(Incoming("same", "p2")));
        Assert.Throws<SqliteException>(() => history.TryInsertReceived(Incoming("same", "p1")));
        Assert.False(history.HasReceived("same", "p1"));
        Assert.Equal("same", history.GetNextPending("p1")!.Id);
    }

    [Fact]
    public void InboundReceiptAndPayloadCommitTogether()
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        using var command = db.Connection.CreateCommand();
        command.CommandText =
            """
            CREATE TRIGGER reject_receipt BEFORE INSERT ON received_messages
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;
            """;
        command.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => history.TryInsertReceived(Incoming("retry", "p1")));
        Assert.Empty(history.GetForPeer("p1"));
        Assert.False(history.HasReceived("retry", "p1"));

        command.CommandText = "DROP TRIGGER reject_receipt";
        command.ExecuteNonQuery();
        Assert.True(history.TryInsertReceived(Incoming("retry", "p1")));
        Assert.True(history.HasReceived("retry", "p1"));
    }

    private static ChatMessage Outgoing(string id, string peer, ChatMessageType type = ChatMessageType.Text, int day = 1) =>
        new()
        {
            Id = id, PeerId = peer, Direction = MessageDirection.Outbound, Type = type, Body = id,
            FilePath = type == ChatMessageType.File ? $"staged/{id}" : null,
            CreatedUtc = new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero)
        };

    private static ChatMessage Incoming(string id, string peer, string? body = null, ChatMessageType type = ChatMessageType.Text) =>
        new()
        {
            Id = id, PeerId = peer, Direction = MessageDirection.Inbound, Type = type, Body = body,
            CreatedUtc = DateTimeOffset.UtcNow
        };

    public void Dispose()
    {
        using var pool = new SqliteConnection($"Data Source={DatabasePath}");
        SqliteConnection.ClearPool(pool);
        _root.Delete(recursive: true);
    }
}
