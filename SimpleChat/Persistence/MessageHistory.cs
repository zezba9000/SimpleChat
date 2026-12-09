using Microsoft.Data.Sqlite;
using SimpleChat.Models;

namespace SimpleChat.Persistence;

public sealed class MessageHistory
{
    private const string Columns = "id, peer_id, direction, type, body, file_path, file_name, created_utc, is_pending";
    private readonly AppDatabase _db;

    public MessageHistory(AppDatabase db) => _db = db;

    // History imports and already-sent messages are never placed in the outbox.
    public void Insert(ChatMessage message) => WriteMessage(message, pending: false);

    public void Enqueue(ChatMessage message)
    {
        if (message.Direction != MessageDirection.Outbound)
            throw new ArgumentException("Only outbound messages can be queued.", nameof(message));
        WriteMessage(message, pending: true);
    }

    public bool TryInsertReceived(ChatMessage message)
    {
        if (message.Direction != MessageDirection.Inbound)
            throw new ArgumentException("Expected an inbound message.", nameof(message));
        return WriteMessage(message, pending: false, deduplicate: true);
    }

    private bool WriteMessage(ChatMessage message, bool pending, bool deduplicate = false) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText =
            $"""
            INSERT INTO messages ({Columns})
            SELECT $id, $peer, $dir, $type, $body, $path, $name, $created, $pending
            """;
        // The trigger records the receipt in the same statement as the payload.
        // Only a receipt makes this a duplicate: a collision with a local
        // outbound ID is a constraint error, not proof the sender can be ACKed.
        if (deduplicate)
            cmd.CommandText += "\nWHERE NOT EXISTS (SELECT 1 FROM received_messages WHERE peer_id = $peer AND message_id = $id)";
        cmd.Parameters.AddWithValue("$id", message.Id);
        cmd.Parameters.AddWithValue("$peer", message.PeerId);
        cmd.Parameters.AddWithValue("$dir", (int)message.Direction);
        cmd.Parameters.AddWithValue("$type", (int)message.Type);
        cmd.Parameters.AddWithValue("$body", (object?)message.Body ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$path", (object?)message.FilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", (object?)message.FileName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", message.CreatedUtc.UtcDateTime.ToString("O"));
        cmd.Parameters.AddWithValue("$pending", pending);
        if (cmd.ExecuteNonQuery() == 0)
            return false;
        message.IsPending = pending;
        return true;
    });

    public IReadOnlyList<ChatMessage> GetForPeer(string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM messages WHERE peer_id = $peer ORDER BY created_utc, sequence";
        cmd.Parameters.AddWithValue("$peer", peerId);
        return ReadList(cmd);
    });

    public ChatMessage? GetMessage(string messageId, string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM messages WHERE peer_id = $peer AND id = $id";
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.Parameters.AddWithValue("$id", messageId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMessage(reader) : null;
    });

    public ChatMessage? GetNextPending(string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM messages WHERE peer_id = $peer AND is_pending = 1 ORDER BY sequence LIMIT 1";
        cmd.Parameters.AddWithValue("$peer", peerId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMessage(reader) : null;
    });

    public bool MarkSent(string messageId, string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE messages SET is_pending = 0 WHERE peer_id = $peer AND id = $id AND is_pending = 1";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$peer", peerId);
        return cmd.ExecuteNonQuery() != 0;
    });

    public bool HasReceived(string messageId, string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM received_messages WHERE peer_id = $peer AND message_id = $id)";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$peer", peerId);
        return (long)cmd.ExecuteScalar()! != 0;
    });

    public IReadOnlyList<ChatMessage> GetPendingFiles(string? peerId = null) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM messages WHERE is_pending = 1 AND type = $file";
        cmd.Parameters.AddWithValue("$file", (int)ChatMessageType.File);
        if (peerId is not null)
        {
            cmd.CommandText += " AND peer_id = $peer";
            cmd.Parameters.AddWithValue("$peer", peerId);
        }
        cmd.CommandText += " ORDER BY sequence";
        return ReadList(cmd);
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

    private static List<ChatMessage> ReadList(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        var list = new List<ChatMessage>();
        while (reader.Read())
            list.Add(ReadMessage(reader));
        return list;
    }

    private static ChatMessage ReadMessage(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        PeerId = reader.GetString(1),
        Direction = (MessageDirection)reader.GetInt32(2),
        Type = (ChatMessageType)reader.GetInt32(3),
        Body = reader.IsDBNull(4) ? null : reader.GetString(4),
        FilePath = reader.IsDBNull(5) ? null : reader.GetString(5),
        FileName = reader.IsDBNull(6) ? null : reader.GetString(6),
        CreatedUtc = DateTimeOffset.Parse(reader.GetString(7)),
        IsPending = reader.GetBoolean(8)
    };
}
