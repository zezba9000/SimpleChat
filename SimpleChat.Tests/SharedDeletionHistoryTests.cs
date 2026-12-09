using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Persistence;

namespace SimpleChat.Tests;

public sealed class SharedDeletionHistoryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatSharedDelete-");
    private string DatabasePath => Path.Combine(_root.FullName, "chat.db");

    [Theory]
    [InlineData(MessageDirection.Inbound, ChatMessageType.Text)]
    [InlineData(MessageDirection.Outbound, ChatMessageType.Image)]
    [InlineData(MessageDirection.Inbound, ChatMessageType.File)]
    public void LocalSharedDeleteRemovesEitherDirectionAndRemainsFinalAfterAcknowledgment(
        MessageDirection direction, ChatMessageType type)
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        history.Insert(Message("id", "peer", direction, type));
        Assert.True(history.DeleteForEveryone("id", "peer"));
        Assert.True(history.DeleteForEveryone("id", "peer"));
        Assert.Null(history.GetMessage("id", "peer"));
        Assert.Equal("id", history.GetNextPendingDeletion("peer"));
        Assert.True(history.MarkDeletionSynced("id", "peer"));
        Assert.False(history.MarkDeletionSynced("id", "peer"));
        Assert.True(history.DeleteForEveryone("id", "peer"));
        Assert.Null(history.GetNextPendingDeletion("peer"));
        Assert.True(history.HasReceived("id", "peer"));
        Assert.False(history.TryInsertReceived(Message("id", "peer", type: type)));
        Assert.Null(history.GetMessage("id", "peer"));
    }

    [Theory]
    [InlineData(ChatMessageType.Text)]
    [InlineData(ChatMessageType.Image)]
    [InlineData(ChatMessageType.File)]
    public void RemoteDeleteBeforeArrivalSuppressesReplaysButDoesNotEchoOrAffectOtherPeers(ChatMessageType type)
    {
        using (var original = new AppDatabase(DatabasePath))
        {
            var historyBeforeRestart = new MessageHistory(original);
            Assert.False(historyBeforeRestart.ApplyRemoteDeletion("same", "alice"));
            historyBeforeRestart.ClearAll();
        }

        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        Assert.True(history.HasReceived("same", "alice"));
        Assert.False(history.TryInsertReceived(Message("same", "alice", type: type)));
        Assert.False(history.ApplyRemoteDeletion("same", "alice"));
        Assert.Null(history.GetNextPendingDeletion("alice"));
        Assert.False(history.MarkDeletionSynced("same", "alice"));
        Assert.False(history.HasReceived("same", "bob"));
        Assert.True(history.TryInsertReceived(Message("same", "bob", type: type)));
        Assert.True(history.ApplyRemoteDeletion("same", "bob"));
        Assert.False(history.ApplyRemoteDeletion("same", "bob"));
        Assert.Empty(history.GetForPeer("bob"));
        Assert.Null(history.GetNextPendingDeletion("bob"));
    }

    [Fact]
    public void RemoteDeleteCancelsQueuedOutboundWithoutCreatingAnOutboundDeletion()
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        var pending = Message("queued", "peer", MessageDirection.Outbound, ChatMessageType.File);
        history.Enqueue(pending);
        Assert.True(history.ApplyRemoteDeletion("queued", "peer"));
        Assert.False(history.ApplyRemoteDeletion("queued", "peer"));
        Assert.Null(history.GetNextPending("peer"));
        Assert.Empty(history.GetPendingFiles());
        Assert.False(history.MarkSent("queued", "peer"));
        Assert.Null(history.GetNextPendingDeletion("peer"));
        Assert.Throws<InvalidOperationException>(() => history.Enqueue(pending));
        Assert.Throws<InvalidOperationException>(() => history.Insert(pending));
        Assert.False(history.TryInsertReceived(Message("queued", "peer", type: ChatMessageType.File)));
    }

    [Fact]
    public void RetriesCrossedDeletesAndPrivateClearsPreserveScopedFifoAcrossRestarts()
    {
        using (var db = new AppDatabase(DatabasePath))
        {
            var history = new MessageHistory(db);
            foreach (var (id, peer) in new[] { ("z", "a"), ("a", "a"), ("z", "b") })
                history.Enqueue(Message(id, peer, MessageDirection.Outbound));
            Assert.False(history.DeleteForEveryone("z", "stranger"));
            Assert.True(history.DeleteForEveryone("z", "a"));
            Assert.True(history.DeleteForEveryone("z", "b"));
            Assert.True(history.DeleteForEveryone("a", "a"));
            Assert.True(history.DeleteForEveryone("z", "a"));
            Assert.False(history.ApplyRemoteDeletion("z", "a"));
            Assert.False(history.MarkDeletionSynced("a", "b"));
            history.ClearForPeer("a");
            history.ClearAll();
        }

        using (var db = new AppDatabase(DatabasePath))
        {
            var history = new MessageHistory(db);
            Assert.Equal("z", history.GetNextPendingDeletion("a"));
            Assert.Equal("a", history.GetNextPendingDeletion("a", "z"));
            Assert.Null(history.GetNextPendingDeletion("b", "z"));
            Assert.Null(history.GetNextPendingDeletion("a", "a"));
            Assert.True(history.MarkDeletionSynced("z", "a"));
            Assert.Equal("a", history.GetNextPendingDeletion("a"));
            Assert.Equal("z", history.GetNextPendingDeletion("b"));
            Assert.True(history.MarkDeletionSynced("a", "a"));
        }

        using var reopened = new AppDatabase(DatabasePath);
        var afterRestart = new MessageHistory(reopened);
        Assert.Null(afterRestart.GetNextPendingDeletion("a"));
        Assert.Equal("z", afterRestart.GetNextPendingDeletion("b"));
        Assert.True(afterRestart.HasReceived("z", "a"));
        Assert.False(afterRestart.TryInsertReceived(Message("a", "a")));
        Assert.Empty(afterRestart.GetForPeer("a"));
    }

    [Fact]
    public void PrivateDeletionAndClearNeverQueueEvenWithExistingInboundReceipts()
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        history.Insert(Message("private", "peer"));
        history.Insert(Message("cleared", "peer", MessageDirection.Outbound));
        history.Insert(Message("cleared-all", "other"));
        Assert.True(history.DeleteMessage("private", "peer"));
        history.ClearForPeer("peer");
        history.ClearAll();
        Assert.False(history.DeleteForEveryone("private", "peer"));
        Assert.False(history.DeleteForEveryone("cleared", "peer"));
        Assert.False(history.DeleteForEveryone("cleared-all", "other"));
        Assert.False(history.DeleteForEveryone("unknown", "peer"));
        Assert.True(history.HasReceived("private", "peer"));
        Assert.True(history.HasReceived("cleared-all", "other"));
        Assert.False(history.HasReceived("cleared", "peer"));
        Assert.False(history.HasReceived("unknown", "peer"));
        Assert.Null(history.GetNextPendingDeletion("peer"));
        Assert.Null(history.GetNextPendingDeletion("other"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedMarkerWriteRollsBackPayloadRemoval(bool fromPeer)
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        history.Enqueue(Message("id", "peer", MessageDirection.Outbound));
        using var command = db.Connection.CreateCommand();
        command.CommandText =
            """
            CREATE TRIGGER reject_marker BEFORE INSERT ON shared_deletions
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;
            """;
        command.ExecuteNonQuery();
        bool Delete() => fromPeer ? history.ApplyRemoteDeletion("id", "peer") : history.DeleteForEveryone("id", "peer");
        Assert.Throws<SqliteException>(() => Delete());
        Assert.Equal("id", history.GetNextPending("peer")!.Id);
        Assert.False(history.HasReceived("id", "peer"));
        Assert.Null(history.GetNextPendingDeletion("peer"));

        command.CommandText = "DROP TRIGGER reject_marker";
        command.ExecuteNonQuery();
        Assert.True(Delete());
        Assert.Null(history.GetNextPending("peer"));
        Assert.True(history.HasReceived("id", "peer"));
    }

    [Fact]
    public void SharedClearIsAtomicAndDoesNotRequeueConfirmedMarkers()
    {
        using var db = new AppDatabase(DatabasePath);
        var history = new MessageHistory(db);
        foreach (var id in new[] { "confirmed", "hidden", "queued" })
            history.Enqueue(Message(id, "peer", MessageDirection.Outbound));
        history.DeleteForEveryone("confirmed", "peer");
        history.MarkDeletionSynced("confirmed", "peer");
        history.DeleteMessage("hidden", "peer");
        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER reject_clear BEFORE DELETE ON messages
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END
            """;
        cmd.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => history.ClearForEveryone("peer"));
        Assert.Equal("queued", history.GetNextPending("peer")!.Id);
        Assert.Null(history.GetNextPendingDeletion("peer"));
        cmd.CommandText = "DROP TRIGGER reject_clear";
        cmd.ExecuteNonQuery();
        history.ClearForEveryone("peer");
        Assert.Null(history.GetNextPending("peer"));
        Assert.True(history.MarkDeletionSynced("queued", "peer"));
        Assert.True(history.MarkDeletionSynced("hidden", "peer"));
        history.ClearForEveryone("peer");
        Assert.Null(history.GetNextPendingDeletion("peer"));
    }

    private static ChatMessage Message(string id, string peer, MessageDirection direction = MessageDirection.Inbound,
        ChatMessageType type = ChatMessageType.Text) =>
        new()
        {
            Id = id, PeerId = peer, Direction = direction, Type = type, Body = id,
            FilePath = type == ChatMessageType.File ? $"files/{id}" : null,
            CreatedUtc = DateTimeOffset.UtcNow
        };

    public void Dispose()
    {
        using var pool = new SqliteConnection($"Data Source={DatabasePath}");
        SqliteConnection.ClearPool(pool);
        _root.Delete(recursive: true);
    }
}
