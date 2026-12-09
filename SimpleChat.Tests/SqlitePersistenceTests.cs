using SimpleChat.Models;
using SimpleChat.Persistence;

namespace SimpleChat.Tests;

public class SqlitePersistenceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly AppDatabase _db;

    public SqlitePersistenceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "SimpleChatTests", Guid.NewGuid().ToString("N"), "test.db");
        _db = new AppDatabase(_dbPath);
    }

    [Fact]
    public void KnownPeerStore_UpsertAndLookup()
    {
        var store = new KnownPeerStore(_db);
        store.Upsert(new KnownPeer
        {
            PeerId = "p1",
            DisplayName = "Bob",
            LastHost = "1.2.3.4",
            LastPort = 5000,
            CreatedUtc = DateTimeOffset.UtcNow
        });

        var peer = store.GetById("p1");
        Assert.NotNull(peer);
        Assert.Equal("Bob", peer.DisplayName);
        Assert.True(store.IsKnown("p1"));
        Assert.False(store.IsKnown("missing"));
    }

    [Fact]
    public void MessageHistory_InsertLoadDeleteClear()
    {
        var history = new MessageHistory(_db);
        history.Insert(new ChatMessage
        {
            Id = "m1",
            PeerId = "p1",
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Text,
            Body = "hi",
            CreatedUtc = DateTimeOffset.UtcNow
        });
        history.Insert(new ChatMessage
        {
            Id = "m2",
            PeerId = "p1",
            Direction = MessageDirection.Inbound,
            Type = ChatMessageType.Text,
            Body = "hello",
            CreatedUtc = DateTimeOffset.UtcNow
        });

        Assert.Equal(2, history.GetForPeer("p1").Count);

        Assert.False(history.DeleteMessage("m1", "another-peer"));
        Assert.True(history.DeleteMessage("m1", "p1"));
        Assert.Single(history.GetForPeer("p1"));

        history.ClearAll();
        Assert.Empty(history.GetForPeer("p1"));
    }

    [Fact]
    public void LocalIdentity_PersistsAcrossInstances()
    {
        var identity = new LocalIdentityStore(_db).GetOrCreate("Tester");
        _db.Dispose();

        using var db2 = new AppDatabase(_dbPath);
        var again = new LocalIdentityStore(db2).GetOrCreate();
        Assert.Equal(identity.PeerId, again.PeerId);
        Assert.Equal("Tester", again.DisplayName);
    }

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            var dir = Path.GetDirectoryName(_dbPath);
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best effort cleanup
        }
    }
}
