using System.Text.Json;
using SimpleChat.Models;

namespace SimpleChat.Persistence;

public sealed partial class MessageHistory
{
    // Keyset paging reads only IDs, never the message bodies or attachments.
    internal (long Cursor, string[] Ids) GetOffer(string peerId, bool deletions, long after) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = (deletions
            ? "SELECT sequence, message_id FROM shared_deletions WHERE is_pending = 0"
            : "SELECT sequence, id FROM messages WHERE can_offer = 1 AND is_pending = 0")
            + " AND peer_id = $peer AND sequence > $after ORDER BY sequence LIMIT $limit";
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.Parameters.AddWithValue("$after", after);
        cmd.Parameters.AddWithValue("$limit", HistoryOffer.PageSize);
        using var reader = cmd.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) { after = reader.GetInt64(0); ids.Add(reader.GetString(1)); }
        return (after, ids.ToArray());
    });

    internal string[] MissingFromOffer(string peerId, HistoryOffer offer) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT value FROM json_each($ids) AS item
            WHERE NOT EXISTS (SELECT 1 FROM shared_deletions WHERE peer_id = $peer AND message_id = item.value)
            """;
        // A receipt without visible content means "deleted for me": never request it again.
        if (!offer.Deletions)
            cmd.CommandText += " AND NOT EXISTS (SELECT 1 FROM received_messages WHERE peer_id = $peer AND message_id = item.value)";
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(offer.Ids));
        cmd.Parameters.AddWithValue("$peer", peerId);
        using var reader = cmd.ExecuteReader();
        var missing = new List<string>();
        while (reader.Read()) missing.Add(reader.GetString(0));
        return missing.ToArray();
    });

    internal bool RequeueRequested(string peerId, string[] ids) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            UPDATE messages SET is_pending = 1 WHERE peer_id = $peer AND direction = 0 AND is_pending = 0
              AND can_offer = 1 AND id IN (SELECT value FROM json_each($ids))
            """;
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        return cmd.ExecuteNonQuery() != 0;
    });
}
