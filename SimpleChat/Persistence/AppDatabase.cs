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
        try
        {
            _connection.Open();
            InitializeSchema();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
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
        using var transaction = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;

        // The original table used a globally unique id and a soft-delete flag.
        // SQLite can't change a primary key in place. Keep the rename, copy,
        // receipt backfill and removal atomic, including on an interrupted upgrade.
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('messages') WHERE name = 'deleted')";
        var migrateHistory = (long)cmd.ExecuteScalar()! != 0;
        if (migrateHistory)
        {
            cmd.CommandText = "ALTER TABLE messages RENAME TO legacy_messages";
            cmd.ExecuteNonQuery();
        }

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
                sequence INTEGER PRIMARY KEY,
                id TEXT NOT NULL,
                peer_id TEXT NOT NULL,
                direction INTEGER NOT NULL,
                type INTEGER NOT NULL,
                body TEXT NULL,
                file_path TEXT NULL,
                file_name TEXT NULL,
                created_utc TEXT NOT NULL,
                is_pending INTEGER NOT NULL DEFAULT 0 CHECK(is_pending = 0 OR (is_pending = 1 AND direction = 0)),
                UNIQUE(peer_id, id)
            );

            CREATE TABLE IF NOT EXISTS received_messages (
                peer_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                PRIMARY KEY(peer_id, message_id)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS hidden_outbound_ids (
                peer_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                PRIMARY KEY(peer_id, message_id)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS shared_deletions (
                sequence INTEGER PRIMARY KEY,
                peer_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                is_pending INTEGER NOT NULL CHECK(is_pending IN (0, 1)),
                UNIQUE(peer_id, message_id)
            );
            CREATE INDEX IF NOT EXISTS ix_shared_deletions_pending
            ON shared_deletions(peer_id, sequence) WHERE is_pending = 1;

            CREATE TABLE IF NOT EXISTS deleted_chat_inbox_files (
                path TEXT PRIMARY KEY NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS forgotten_peers (
                peer_id TEXT PRIMARY KEY NOT NULL
            ) WITHOUT ROWID;
            CREATE TRIGGER IF NOT EXISTS readmit_forgotten_peer
            AFTER INSERT ON known_peers
            BEGIN
                DELETE FROM forgotten_peers WHERE peer_id = NEW.peer_id;
            END;

            CREATE TABLE IF NOT EXISTS local_identity (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                peer_id TEXT NOT NULL,
                display_name TEXT NOT NULL,
                use_system_name INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS listener_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                port INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS voice_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                input_id TEXT,
                output_id TEXT
            );
            """;
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('local_identity') WHERE name = 'use_system_name')";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            // Earlier releases saved the account name as a literal. Move that default
            // to machine-name mode once, without reinterpreting later explicit overrides.
            cmd.CommandText = """
                ALTER TABLE local_identity ADD COLUMN use_system_name INTEGER NOT NULL DEFAULT 0;
                UPDATE local_identity SET use_system_name = 1
                WHERE display_name = $previousDefault OR trim(display_name) = '';
                """;
            cmd.Parameters.AddWithValue("$previousDefault", Environment.UserName);
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
        }

        if (migrateHistory)
        {
            cmd.CommandText =
                """
                INSERT INTO received_messages (peer_id, message_id)
                SELECT peer_id, id FROM legacy_messages WHERE direction = 1;

                INSERT INTO hidden_outbound_ids (peer_id, message_id)
                SELECT peer_id, id FROM legacy_messages WHERE direction = 0 AND deleted != 0;

                INSERT INTO messages (sequence, id, peer_id, direction, type, body, file_path, file_name, created_utc)
                SELECT rowid, id, peer_id, direction, type, body, file_path, file_name, created_utc
                FROM legacy_messages WHERE deleted = 0;

                DROP TABLE legacy_messages;
                """;
            cmd.ExecuteNonQuery();
        }

        // Old histories don't encode what a peer intentionally hid. Only offer
        // content delivered between versions that both track private deletions.
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('messages') WHERE name = 'can_offer')";
        if ((long)cmd.ExecuteScalar()! == 0)
        {
            cmd.CommandText = "ALTER TABLE messages ADD COLUMN can_offer INTEGER NOT NULL DEFAULT 0";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText =
            """
            CREATE INDEX IF NOT EXISTS ix_messages_peer ON messages(peer_id, created_utc);
            CREATE INDEX IF NOT EXISTS ix_messages_offer ON messages(peer_id, sequence) WHERE can_offer = 1 AND is_pending = 0;
            CREATE INDEX IF NOT EXISTS ix_confirmed_deletions ON shared_deletions(peer_id, sequence) WHERE is_pending = 0;
            CREATE INDEX IF NOT EXISTS ix_messages_outbox ON messages(peer_id, sequence) WHERE is_pending = 1;

            CREATE TRIGGER IF NOT EXISTS record_received_message
            AFTER INSERT ON messages WHEN NEW.direction = 1
            BEGIN
                INSERT INTO received_messages (peer_id, message_id) VALUES (NEW.peer_id, NEW.id);
            END;
            """;
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }

    public void Dispose() => WithConnection(db => db.Dispose());
}
