using Microsoft.Data.Sqlite;

namespace SimpleChat.Persistence;

public sealed class AppDatabase : IDisposable
{
    private readonly SqliteConnection _connection;

    public AppDatabase(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        _connection = new SqliteConnection($"Data Source={databasePath}");
        _connection.Open();
        InitializeSchema();
    }

    public static string DefaultDatabasePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SimpleChat",
            "simplechat.db");

    public SqliteConnection Connection => _connection;

    private void InitializeSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS known_peers (
                peer_id TEXT PRIMARY KEY NOT NULL,
                display_name TEXT NOT NULL,
                last_host TEXT NULL,
                last_port INTEGER NULL,
                created_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS messages (
                id TEXT PRIMARY KEY NOT NULL,
                peer_id TEXT NOT NULL,
                direction INTEGER NOT NULL,
                type INTEGER NOT NULL,
                body TEXT NULL,
                file_path TEXT NULL,
                file_name TEXT NULL,
                created_utc TEXT NOT NULL,
                deleted INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS local_identity (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                peer_id TEXT NOT NULL,
                display_name TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_messages_peer ON messages(peer_id, created_utc);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _connection.Dispose();
}
