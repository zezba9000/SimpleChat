using Microsoft.Data.Sqlite;
using SimpleChat.Models;

namespace SimpleChat.Persistence;

public sealed class KnownPeerStore
{
    private readonly AppDatabase _db;

    public KnownPeerStore(AppDatabase db) => _db = db;

    internal AppDatabase Database => _db;

    public KnownPeer? GetById(string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            """
            SELECT peer_id, display_name, last_host, last_port, created_utc
            FROM known_peers WHERE peer_id = $id
            """;
        cmd.Parameters.AddWithValue("$id", peerId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadPeer(reader) : null;
    });

    public bool IsKnown(string peerId) => GetById(peerId) is not null;

    internal bool WasForgotten(string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM forgotten_peers WHERE peer_id = $id)";
        cmd.Parameters.AddWithValue("$id", peerId);
        return (long)cmd.ExecuteScalar()! != 0;
    });

    public IReadOnlyList<KnownPeer> GetAll() => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            """
            SELECT peer_id, display_name, last_host, last_port, created_utc
            FROM known_peers ORDER BY display_name COLLATE NOCASE
            """;
        using var reader = cmd.ExecuteReader();
        var list = new List<KnownPeer>();
        while (reader.Read())
            list.Add(ReadPeer(reader));
        return list;
    });

    public void Upsert(KnownPeer peer) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO known_peers (peer_id, display_name, last_host, last_port, created_utc)
            VALUES ($id, $name, $host, $port, $created)
            ON CONFLICT(peer_id) DO UPDATE SET
                display_name = excluded.display_name,
                last_host = COALESCE(excluded.last_host, known_peers.last_host),
                last_port = COALESCE(excluded.last_port, known_peers.last_port)
            """;
        cmd.Parameters.AddWithValue("$id", peer.PeerId);
        cmd.Parameters.AddWithValue("$name", DisplayNames.ForPeer(peer.DisplayName));
        cmd.Parameters.AddWithValue("$host", (object?)peer.LastHost ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$port", (object?)peer.LastPort ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", peer.CreatedUtc.UtcDateTime.ToString("O"));
        cmd.ExecuteNonQuery();
    });

    private static KnownPeer ReadPeer(SqliteDataReader reader) => new()
    {
        PeerId = reader.GetString(0),
        DisplayName = DisplayNames.ForPeer(reader.GetString(1)),
        LastHost = reader.IsDBNull(2) ? null : reader.GetString(2),
        LastPort = reader.IsDBNull(3) ? null : reader.GetInt32(3),
        CreatedUtc = DateTimeOffset.Parse(reader.GetString(4))
    };
}
