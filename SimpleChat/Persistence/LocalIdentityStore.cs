using SimpleChat.Models;

namespace SimpleChat.Persistence;

public sealed class LocalIdentity
{
    public required string PeerId { get; init; }
    private volatile string? _customDisplayName;
    public string? CustomDisplayName { get => _customDisplayName; internal set => _customDisplayName = value; }
    public string DisplayName => CustomDisplayName ?? DisplayNames.SystemName;
}

public sealed class LocalIdentityStore
{
    private readonly AppDatabase _db;
    private LocalIdentity? _identity;

    public LocalIdentityStore(AppDatabase db) => _db = db;

    public LocalIdentity GetOrCreate(string? preferredDisplayName = null) => _db.WithConnection(db =>
    {
        if (_identity is not null) return _identity;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT peer_id, display_name, use_system_name FROM local_identity WHERE id = 1";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return _identity = new LocalIdentity
                {
                    PeerId = reader.GetString(0),
                    CustomDisplayName = reader.GetBoolean(2) ? null : DisplayNames.Bounded(reader.GetString(1))
                };
            }
        }

        var identity = new LocalIdentity
        {
            PeerId = Guid.NewGuid().ToString("N"),
            CustomDisplayName = DisplayNames.Custom(preferredDisplayName)
        };

        using var insert = db.CreateCommand();
        insert.CommandText =
            """
            INSERT INTO local_identity (id, peer_id, display_name, use_system_name)
            VALUES (1, $id, $name, $system)
            """;
        insert.Parameters.AddWithValue("$id", identity.PeerId);
        insert.Parameters.AddWithValue("$name", identity.DisplayName);
        insert.Parameters.AddWithValue("$system", identity.CustomDisplayName is null);
        insert.ExecuteNonQuery();
        return _identity = identity;
    });

    public void UpdateDisplayName(string? displayName) => _db.WithConnection(db =>
    {
        var custom = DisplayNames.Custom(displayName);
        var identity = GetOrCreate();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE local_identity SET display_name = $name, use_system_name = $system WHERE id = 1";
        cmd.Parameters.AddWithValue("$name", custom ?? DisplayNames.SystemName);
        cmd.Parameters.AddWithValue("$system", custom is null);
        cmd.ExecuteNonQuery();
        // Existing connection managers use this same identity for subsequent handshakes.
        identity.CustomDisplayName = custom;
    });
}
