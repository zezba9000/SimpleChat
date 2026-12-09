using System.Text.Json;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;

namespace SimpleChat.Persistence;

public sealed partial class MessageHistory
{
    private const string Columns = "id, peer_id, direction, type, body, file_path, file_name, created_utc, is_pending";
    private const string HasSharedDeletion = "EXISTS (SELECT 1 FROM shared_deletions WHERE peer_id = $peer AND message_id = $id)";
    private const string HasReceipt = "EXISTS (SELECT 1 FROM received_messages WHERE peer_id = $peer AND message_id = $id)";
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
            WHERE NOT {HasSharedDeletion}
            """;
        // A shared deletion suppresses either direction. A private receipt
        // suppresses inbound replays only; an unrelated ID collision still fails.
        if (deduplicate)
            cmd.CommandText += $" AND NOT {HasReceipt}";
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
        {
            if (deduplicate)
                return false;
            throw new InvalidOperationException("Cannot restore a message deleted for everyone.");
        }
        message.IsPending = pending;
        return true;
    });

    public IReadOnlyList<ChatMessage> GetForPeer(string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        // A replay can arrive later than newer messages. Use a shared tie-breaker,
        // not each database's local insertion sequence, for the visible timeline.
        cmd.CommandText = $"SELECT {Columns} FROM messages WHERE peer_id = $peer ORDER BY created_utc, id";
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

    public bool MarkSent(string messageId, string peerId, bool canOffer = false) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE messages SET is_pending = 0, can_offer = MAX(can_offer, $offer) WHERE peer_id = $peer AND id = $id AND is_pending = 1";
        cmd.Parameters.AddWithValue("$offer", canOffer);
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$peer", peerId);
        return cmd.ExecuteNonQuery() != 0;
    });

    public bool HasReceived(string messageId, string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {HasReceipt} OR {HasSharedDeletion}";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$peer", peerId);
        return (long)cmd.ExecuteScalar()! != 0;
    });

    public IReadOnlyList<ChatMessage> GetPendingFiles(string? peerId = null) => GetFiles(peerId, pendingOnly: true);

    public IReadOnlyList<ChatMessage> GetFiles(string? peerId = null, bool pendingOnly = false) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM messages WHERE type = $file";
        if (pendingOnly)
            cmd.CommandText += " AND is_pending = 1";
        cmd.Parameters.AddWithValue("$file", (int)ChatMessageType.File);
        if (peerId is not null)
        {
            cmd.CommandText += " AND peer_id = $peer";
            cmd.Parameters.AddWithValue("$peer", peerId);
        }
        cmd.CommandText += " ORDER BY sequence";
        return ReadList(cmd);
    });

    public bool DeleteForEveryone(string messageId, string peerId) =>
        DeleteShared(messageId, peerId, fromPeer: false);

    public bool ApplyRemoteDeletion(string messageId, string peerId) =>
        DeleteShared(messageId, peerId, fromPeer: true);

    private bool DeleteShared(string messageId, string peerId, bool fromPeer) => _db.WithConnection(db =>
    {
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.CommandText = "DELETE FROM messages WHERE peer_id = $peer AND id = $id";
        bool removed = cmd.ExecuteNonQuery() != 0;
        bool result = removed;
        if (removed || fromPeer)
        {
            // A remote delete may precede the payload or cross our pending delete.
            // Leave an existing marker (including its pending state and order) alone.
            cmd.CommandText =
                """
                INSERT INTO shared_deletions (peer_id, message_id, is_pending) VALUES ($peer, $id, $pending)
                ON CONFLICT(peer_id, message_id) DO NOTHING
                """;
            cmd.Parameters.AddWithValue("$pending", !fromPeer);
            cmd.ExecuteNonQuery();
        }
        else
        {
            // A local retry succeeds for an existing marker, never for a private
            // deletion or an arbitrary ID. It must not requeue an ACKed deletion.
            cmd.CommandText = $"SELECT {HasSharedDeletion}";
            result = (long)cmd.ExecuteScalar()! != 0;
        }
        transaction.Commit();
        return result;
    });

    public string? GetNextPendingDeletion(string peerId) => GetNextPendingDeletion(peerId, afterId: null);

    // For peers without delete receipts, a connection can walk the FIFO once
    // without removing its pending entries. A new connection starts at the front.
    internal string? GetNextPendingDeletion(string peerId, string? afterId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT message_id FROM shared_deletions WHERE peer_id = $peer AND is_pending = 1";
        cmd.Parameters.AddWithValue("$peer", peerId);
        if (afterId is not null)
        {
            cmd.CommandText += " AND sequence > (SELECT sequence FROM shared_deletions WHERE peer_id = $peer AND message_id = $after)";
            cmd.Parameters.AddWithValue("$after", afterId);
        }
        cmd.CommandText += " ORDER BY sequence LIMIT 1";
        return (string?)cmd.ExecuteScalar();
    });

    public bool MarkDeletionSynced(string messageId, string peerId) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE shared_deletions SET is_pending = 0 WHERE peer_id = $peer AND message_id = $id AND is_pending = 1";
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.Parameters.AddWithValue("$id", messageId);
        return cmd.ExecuteNonQuery() != 0;
    });

    public bool DeleteMessage(string messageId, string peerId)
    {
        ArgumentNullException.ThrowIfNull(messageId);
        ArgumentNullException.ThrowIfNull(peerId);
        return RemovePrivately(peerId, messageId) != 0;
    }

    public void ClearAll() => RemovePrivately(null, null);
    public void ClearForPeer(string peerId)
    {
        ArgumentNullException.ThrowIfNull(peerId);
        RemovePrivately(peerId, null);
    }

    internal IReadOnlyList<ChatMessage> DeleteConversation(string peerId) => _db.WithConnection(db =>
    {
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.Parameters.AddWithValue("$file", (int)ChatMessageType.File);
        cmd.Parameters.AddWithValue("$outbound", (int)MessageDirection.Outbound);
        cmd.Parameters.AddWithValue("$inbound", (int)MessageDirection.Inbound);
        cmd.CommandText = $"SELECT {Columns} FROM messages WHERE peer_id = $peer AND type = $file AND direction = $outbound";
        var snapshots = ReadList(cmd);

        // Forget the address and all payloads together. Keep receipt IDs so a
        // later invitation cannot restore the peer's old messages via sync.
        // A shared deletion requested before this action still stands.
        cmd.CommandText = """
            INSERT OR IGNORE INTO deleted_chat_inbox_files(path)
            SELECT file_path FROM messages WHERE peer_id = $peer AND type = $file
                AND direction = $inbound AND file_path IS NOT NULL
                AND file_path NOT IN (SELECT file_path FROM messages
                    WHERE peer_id <> $peer AND file_path IS NOT NULL);
            DELETE FROM messages WHERE peer_id = $peer;
            DELETE FROM hidden_outbound_ids WHERE peer_id = $peer;
            DELETE FROM known_peers WHERE peer_id = $peer;
            INSERT OR IGNORE INTO forgotten_peers(peer_id) VALUES ($peer);
            """;
        cmd.ExecuteNonQuery();
        transaction.Commit();
        return snapshots;
    });

    // The outbox can identify its own abandoned snapshots at startup. Inbox
    // files need an explicit record if the app stops between commit and unlink.
    internal List<string> GetDeletedChatInboxFiles() => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT path FROM deleted_chat_inbox_files";
        using var reader = cmd.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths;
    });

    internal void CompleteInboxCleanup(List<string> paths) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM deleted_chat_inbox_files WHERE path IN (SELECT value FROM json_each($paths))";
        cmd.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(paths));
        cmd.ExecuteNonQuery();
    });

    private int RemovePrivately(string? peerId, string? messageId) => _db.WithConnection(db =>
    {
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        var scope = "";
        if (peerId is not null)
        {
            scope = " AND peer_id = $peer";
            cmd.Parameters.AddWithValue("$peer", peerId);
        }
        if (messageId is not null)
        {
            scope += " AND id = $id";
            cmd.Parameters.AddWithValue("$id", messageId);
        }
        // Received IDs already survive in received_messages. Retain the same
        // knowledge for outbound copies, without retaining content or sharing
        // anything unless the user later explicitly clears for everyone.
        cmd.CommandText = "INSERT INTO hidden_outbound_ids (peer_id, message_id) "
            + "SELECT peer_id, id FROM messages WHERE direction = 0" + scope + " ON CONFLICT DO NOTHING";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "DELETE FROM messages WHERE 1" + scope;
        var removed = cmd.ExecuteNonQuery();
        transaction.Commit();
        return removed;
    });

    public void ClearForEveryone(string peerId) => _db.WithConnection(db =>
    {
        using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$peer", peerId);
        // Snapshot identities, not timestamps: a new message can arrive later
        // with an older timestamp. Never queue a blanket purge on reconnect.
        cmd.CommandText = """
            INSERT INTO shared_deletions (peer_id, message_id, is_pending)
            SELECT peer_id, id, 1 FROM messages WHERE peer_id = $peer
            UNION ALL
            SELECT peer_id, message_id, 1 FROM received_messages WHERE peer_id = $peer
            UNION ALL
            SELECT peer_id, message_id, 1 FROM hidden_outbound_ids WHERE peer_id = $peer
            ON CONFLICT(peer_id, message_id) DO NOTHING;
            DELETE FROM messages WHERE peer_id = $peer;
            DELETE FROM hidden_outbound_ids WHERE peer_id = $peer;
            """;
        cmd.ExecuteNonQuery();
        transaction.Commit();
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
