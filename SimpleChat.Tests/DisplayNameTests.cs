using System.Text.Json;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;

namespace SimpleChat.Tests;

public sealed class DisplayNameTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpgradePreservesPeerIdAndDistinguishesTheOldDefaultFromACustomName(bool wasDefault)
    {
        var dir = Directory.CreateTempSubdirectory("SimpleChatNames-");
        var path = Path.Combine(dir.FullName, "profile.db");
        using var connection = new SqliteConnection($"Data Source={path}");
        try
        {
            connection.Open();
            using (var seed = connection.CreateCommand())
            {
                seed.CommandText = """
                    CREATE TABLE local_identity (id INTEGER PRIMARY KEY, peer_id TEXT NOT NULL, display_name TEXT NOT NULL);
                    INSERT INTO local_identity VALUES (1, 'same-id', $name);
                    """;
                seed.Parameters.AddWithValue("$name", wasDefault ? Environment.UserName : "My old nickname");
                seed.ExecuteNonQuery();
            }
            connection.Close();
            using (var db = new AppDatabase(path))
            {
                var store = new LocalIdentityStore(db);
                var identity = store.GetOrCreate();
                Assert.Equal("same-id", identity.PeerId);
                Assert.Equal(wasDefault ? Environment.MachineName : "My old nickname", identity.DisplayName);
                Assert.Equal(wasDefault ? null : "My old nickname", identity.CustomDisplayName);
                // Explicitly choosing the login name now is distinct from the old default.
                store.UpdateDisplayName(Environment.UserName);
            }
            using (var db = new AppDatabase(path))
            {
                var store = new LocalIdentityStore(db);
                var identity = store.GetOrCreate();
                Assert.Equal(Environment.UserName, identity.CustomDisplayName);
                store.UpdateDisplayName("   ");
                Assert.Null(identity.CustomDisplayName);
                Assert.Equal(Environment.MachineName, identity.DisplayName);
            }
            using (var db = new AppDatabase(path))
            {
                var identity = new LocalIdentityStore(db).GetOrCreate();
                Assert.Equal("same-id", identity.PeerId);
                Assert.Null(identity.CustomDisplayName);
                Assert.Equal(Environment.MachineName, identity.DisplayName);
            }
        }
        finally
        {
            connection.Close();
            SqliteConnection.ClearPool(connection);
            dir.Delete(true);
        }
    }

    [Fact]
    public void InvalidEditOrFailedWriteDoesNotReplaceTheAdvertisedName()
    {
        using var db = new AppDatabase(":memory:");
        var store = new LocalIdentityStore(db);
        var identity = store.GetOrCreate();
        Assert.Equal(Environment.MachineName, identity.DisplayName);
        Assert.Null(identity.CustomDisplayName);
        store.UpdateDisplayName("   🌱 Alex   ");
        foreach (var invalid in new[] { new string('x', 129), "Alice\nBob", "Al\0ice", "\ud800" })
            Assert.Throws<ArgumentException>(() => store.UpdateDisplayName(invalid));
        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = "PRAGMA query_only = ON";
        cmd.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => store.UpdateDisplayName("Failed write"));
        Assert.Equal("🌱 Alex", identity.DisplayName);
    }

    [Theory]
    [InlineData("AuthHello")]
    [InlineData("AuthAccept")]
    public void BothRemoteHandshakeNamesAreBoundedWithoutSplittingUnicode(string type)
    {
        var boundary = new string('a', 127) + "🌱";
        string Decode(string name)
        {
            var json = JsonSerializer.Serialize(new { type, displayName = name, peerId = "id", sessionKeyBase64 = "" });
            return JsonSerializer.Deserialize<ProtocolMessage>(json, MessageFramer.JsonOptions) switch
            {
                AuthHelloMessage hello => hello.DisplayName,
                AuthAcceptMessage accept => accept.DisplayName,
                _ => throw new InvalidOperationException()
            };
        }
        Assert.Equal(boundary, Decode(boundary + "extra"));
        Assert.Equal("Unnamed peer", Decode("  "));
        Assert.Equal("A B", Decode("A\nB"));
    }
}
