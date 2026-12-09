namespace SimpleChat.Persistence;

public sealed class LocalIdentity
{
    public required string PeerId { get; init; }
    public required string DisplayName { get; set; }
}

public sealed class LocalIdentityStore
{
    private readonly AppDatabase _db;

    public LocalIdentityStore(AppDatabase db) => _db = db;

    public LocalIdentity GetOrCreate(string? preferredDisplayName = null) => _db.WithConnection(db =>
    {
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT peer_id, display_name FROM local_identity WHERE id = 1";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return new LocalIdentity
                {
                    PeerId = reader.GetString(0),
                    DisplayName = reader.GetString(1)
                };
            }
        }

        var identity = new LocalIdentity
        {
            PeerId = Guid.NewGuid().ToString("N"),
            DisplayName = preferredDisplayName ?? Environment.UserName
        };

        using var insert = db.CreateCommand();
        insert.CommandText =
            """
            INSERT INTO local_identity (id, peer_id, display_name)
            VALUES (1, $id, $name)
            """;
        insert.Parameters.AddWithValue("$id", identity.PeerId);
        insert.Parameters.AddWithValue("$name", identity.DisplayName);
        insert.ExecuteNonQuery();
        return identity;
    });

    public void UpdateDisplayName(string displayName) => _db.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE local_identity SET display_name = $name WHERE id = 1";
        cmd.Parameters.AddWithValue("$name", displayName);
        cmd.ExecuteNonQuery();
    });
}
