using Microsoft.Data.Sqlite;
using SimpleChat.Models;

namespace SimpleChat.Persistence;

public sealed class MessageHistory
{
    private readonly AppDatabase _db;

    public MessageHistory(AppDatabase db) => _db = db;

    public void Insert(ChatMessage message) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO messages (id, peer_id, direction, type, body, file_path, file_name, created_utc, deleted)
            VALUES ($id, $peer, $dir, $type, $body, $path, $name, $created, 0)
            """;
        cmd.Parameters.AddWithValue("$id", message.Id);
        cmd.Parameters.AddWithValue("$peer", message.PeerId);
        cmd.Parameters.AddWithValue("$dir", (int)message.Direction);
        cmd.Parameters.AddWithValue("$type", (int)message.Type);
        cmd.Parameters.AddWithValue("$body", (object?)message.Body ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", (object?)message.FilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", (object?)message.FileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", message.CreatedUtc.UtcDateTime.ToString("O"));
        cmd.ExecuteNonQuery();
    });

    public IReadOnlyList<ChatMessage> GetForPeer(string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            """
            SELECT id, peer_id, direction, type, body, file_path, file_name, created_utc
            FROM messages
            WHERE peer_id = $peer AND deleted = 0
            ORDER BY created_utc ASC
            """;
        cmd.Parameters.AddWithValue("$peer", peerId);
        using var reader = cmd.ExecuteReader();
        var list = new List<ChatMessage>();
        while (reader.Read())
            list.Add(ReadMessage(reader));
        return list;
    });

    public bool DeleteMessage(string messageId, string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM messages WHERE id = $id AND peer_id = $peer";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$peer", peerId);
        return cmd.ExecuteNonQuery() != 0;
    });

    public void ClearAll() => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM messages";
        cmd.ExecuteNonQuery();
    });

    public void ClearForPeer(string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM messages WHERE peer_id = $peer";
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.ExecuteNonQuery();
    });

    private static ChatMessage ReadMessage(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        PeerId = reader.GetString(1),
        Direction = (MessageDirection)reader.GetInt32(2),
        Type = (ChatMessageType)reader.GetInt32(3),
        Body = reader.IsDBNull(4) ? null : reader.GetString(4),
        FilePath = reader.IsDBNull(5) ? null : reader.GetString(5),
        FileName = reader.IsDBNull(6) ? null : reader.GetString(6),
        CreatedUtc = DateTimeOffset.Parse(reader.GetString(7))
    };
}
