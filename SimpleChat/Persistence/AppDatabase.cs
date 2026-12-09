using Microsoft.Data.Sqlite;

namespace SimpleChat.Persistence;

public sealed class AppDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();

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

    // SQLite commands/readers on a single connection must not overlap between
    // the UI, the reconnect worker, and socket receive loops.
    internal T WithConnection<T>(Func<SqliteConnection, T> operation)
    {
        lock (_gate)
            return operation(_connection);
    }

    internal void WithConnection(Action<SqliteConnection> operation)
    {
        lock (_gate)
            operation(_connection);
    }

    internal int GetListenPort() => WithConnection(db =>
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT port FROM listener_settings WHERE id = 1";
        return command.ExecuteScalar() is long port and > 0 and <= 65535 ? (int)port : 0;
    });

    internal void SaveListenPort(int port) => WithConnection(db =>
    {
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO listener_settings (id, port) VALUES (1, $port)";
        command.Parameters.AddWithValue("$port", port);
        command.ExecuteNonQuery();
    });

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

            CREATE TABLE IF NOT EXISTS listener_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                port INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_messages_peer ON messages(peer_id, created_utc);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => WithConnection(db => db.Dispose());
}
