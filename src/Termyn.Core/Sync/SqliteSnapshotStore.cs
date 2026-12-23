using Microsoft.Data.Sqlite;
using Termyn.Core.Model;

namespace Termyn.Core.Sync;

/// <summary>
/// SQLite-backed <see cref="ISnapshotStore"/>. Resources are stored as raw JSON blobs keyed by
/// type + id, the sync token lives in <c>meta</c>, and the durable command outbox is an ordered
/// table.
/// </summary>
/// <remarks>
/// The database runs in WAL mode, so it is accompanied on disk by <c>-wal</c> and <c>-shm</c>
/// sidecar files holding recent writes. <see cref="Purge"/> and <see cref="Dispose"/> checkpoint
/// and truncate the log so cached task data does not linger beside a deleted database, and
/// <see cref="Purge"/> compacts the file so purged rows are not left readable in freed pages.
/// The database itself is not encrypted.
/// </remarks>
public sealed class SqliteSnapshotStore : ISnapshotStore
{
    private const string SyncTokenKey = "sync_token";

    /// <summary>What the sync token covers: see <see cref="Coverage"/>.</summary>
    private const string SyncCoverageKey = "sync_coverage";

    /// <summary>
    /// The shape of the tables this build writes, kept in <c>PRAGMA user_version</c>.
    /// </summary>
    /// <remarks>
    /// So a later build that changes a table can tell an older file from its own and bring it up to
    /// date, rather than finding out from "no such column" at startup. Raise it with each change and
    /// add the step to <see cref="Migrate"/>. A file from a newer build than this one can't be read
    /// with any confidence and is set aside like a corrupt one.
    ///
    /// 0 is a file from before versions were kept, or a new one. 1 is the tables below, which is
    /// what 0 meant too once its outbox had <c>no_verdict</c>.
    /// </remarks>
    private const int SchemaVersion = 1;

    private readonly string _path;
    private SqliteConnection _conn;

    /// <summary>The transaction a batch is holding open, or null outside one.</summary>
    private SqliteTransaction? _batch;

    /// <summary>
    /// The two SQLite codes that mean the file will never be readable, whatever we do.
    /// </summary>
    /// <remarks>
    /// Narrow on purpose. Most of what SQLite refuses with is temporary — busy, locked, read-only,
    /// or the "unable to open" you get when something else has the file — and none of those is a
    /// reason to throw a cache away. Doing so would lose the outbox to a problem that was about to
    /// resolve itself, which is a worse failure than the one being recovered from.
    /// </remarks>
    private const int Corrupt = 11;       // SQLITE_CORRUPT — "database disk image is malformed"
    private const int NotADatabase = 26;  // SQLITE_NOTADB  — "file is not a database"

    /// <summary>The suffix a cache that couldn't be opened is kept under.</summary>
    /// <remarks>
    /// Kept rather than deleted, because a file that stopped the app starting is the only evidence
    /// of why it did. One copy, overwritten: a growing pile of them in somebody's cache directory
    /// would be a second problem.
    /// </remarks>
    private const string SetAsideSuffix = ".corrupt";

    /// <summary>The sidecars SQLite keeps beside the database in WAL mode.</summary>
    private static readonly string[] Sidecars = ["", "-wal", "-shm"];

    /// <summary>
    /// True when the cache on disk couldn't be opened and this one was started from nothing.
    /// </summary>
    /// <remarks>
    /// Worth saying out loud rather than recovering quietly: the outbox lives in the same file, so
    /// anything queued and not yet sent went with it. Everything else comes back on the first sync.
    /// </remarks>
    /// <remarks>
    /// Set by the constructor, or later by <see cref="Load"/> when the file opened but a page of it
    /// turned out unreadable — so ask after loading.
    /// </remarks>
    public bool Rebuilt { get; private set; }

    public SqliteSnapshotStore(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _path = databasePath;

        try
        {
            _conn = Open(databasePath);
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            // A cache is a cache: everything in it can be fetched again, and the one thing that
            // can't — the outbox — is already lost with the file. Refusing to start is the worst of
            // the answers available, and it is the one that leaves somebody hunting for a file they
            // have to be told is safe to delete.
            SetAside(databasePath);

            _conn = Open(databasePath);
            Rebuilt = true;
        }
    }

    /// <summary>Whether a failure means the file will never be readable, rather than not just now.</summary>
    private static bool Unreadable(Exception ex)
        => ex is SchemaTooNewException
           || (ex is SqliteException sqlite && (sqlite.SqliteErrorCode & 0xFF) is Corrupt or NotADatabase);

    /// <summary>A cache written by a newer build, whose tables this one can't vouch for.</summary>
    private sealed class SchemaTooNewException(long version)
        : Exception($"The cache is at schema version {version}, newer than this build's {SchemaVersion}.");

    /// <summary>
    /// Puts the file aside and starts an empty one in its place, for a corrupt page found after it
    /// had opened.
    /// </summary>
    private void Rebuild()
    {
        // Or the handle stays on the file, and nothing can move it out of the way.
        _conn.Dispose();
        SetAside(_path);

        _conn = Open(_path);
        Rebuilt = true;
    }

    /// <summary>Opens the database and puts the schema in it, disposing the connection if it can't.</summary>
    private static SqliteConnection Open(string databasePath)
    {
        // Pooling off: the store holds one long-lived connection, so pooling adds nothing and keeping
        // it off releases the file handle promptly on Dispose.
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString();

        var conn = new SqliteConnection(connectionString);
        try
        {
            conn.Open();
            Execute(conn, "PRAGMA journal_mode=WAL;");
            // Overwrite deleted content rather than leaving it readable in freed pages, so purging a
            // previous account's tasks actually removes them.
            Execute(conn, "PRAGMA secure_delete=ON;");
            Migrate(conn);

            return conn;
        }
        catch
        {
            // Or the handle stays on the file, and nothing can move it out of the way.
            conn.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Brings the tables up to <see cref="SchemaVersion"/>, all at once or not at all.
    /// </summary>
    /// <remarks>
    /// The tables are made in their current shape first, which is all a new file needs. A step for
    /// an older one only adds what it lacks — a column added with a default, say — so the outbox
    /// it holds comes through rather than being lost with a rebuild.
    /// </remarks>
    /// <exception cref="SchemaTooNewException">The file is from a newer build.</exception>
    private static void Migrate(SqliteConnection conn)
    {
        var version = Convert.ToInt64(Scalar(conn, "PRAGMA user_version;"), System.Globalization.CultureInfo.InvariantCulture);
        if (version > SchemaVersion)
            throw new SchemaTooNewException(version);

        using var tx = conn.BeginTransaction();

        Execute(conn, """
            CREATE TABLE IF NOT EXISTS resources (type TEXT NOT NULL, id TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY (type, id));
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS outbox (seq INTEGER PRIMARY KEY AUTOINCREMENT, uuid TEXT NOT NULL, type TEXT NOT NULL, temp_id TEXT, args TEXT NOT NULL, prior TEXT, attempts INTEGER NOT NULL, no_verdict INTEGER NOT NULL DEFAULT 0, state INTEGER NOT NULL, last_error TEXT);
            CREATE TABLE IF NOT EXISTS deferred_deletes (type TEXT NOT NULL, id TEXT NOT NULL, PRIMARY KEY (type, id));
            CREATE INDEX IF NOT EXISTS outbox_by_uuid ON outbox (uuid);
            """, tx);

        // The index is made here rather than in a step, since it's made the same way for a file of
        // any age and an older build reads past it. Without it, each command taken off the queue
        // by uuid read the whole queue, and undoing a batch of a thousand read it a thousand times.

        // Unversioned files from before the outbox counted rounds without a verdict.
        if (version < 1 && !HasColumn(conn, tx, "outbox", "no_verdict"))
            Execute(conn, "ALTER TABLE outbox ADD COLUMN no_verdict INTEGER NOT NULL DEFAULT 0;", tx);

        if (version != SchemaVersion)
            Execute(conn, $"PRAGMA user_version = {SchemaVersion};", tx);

        tx.Commit();
    }

    private static bool HasColumn(SqliteConnection conn, SqliteTransaction tx, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name = $column";
        cmd.Parameters.AddWithValue("$table", table);
        cmd.Parameters.AddWithValue("$column", column);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Moves a cache that couldn't be opened out of the way, sidecars and all.
    /// </summary>
    /// <remarks>
    /// A file that can't be moved is swallowed rather than thrown, because this runs on the way to
    /// starting the app and the whole point of it is that a bad cache doesn't stop that happening.
    /// If the move fails then the open that follows fails too, and that is what gets reported —
    /// which is why only the two failures a locked or unwritable file produces are caught here, and
    /// anything else still comes out.
    /// </remarks>
    private static void SetAside(string databasePath)
    {
        foreach (var sidecar in Sidecars)
        {
            var from = databasePath + sidecar;
            if (!File.Exists(from))
                continue;

            try
            {
                File.Move(from, databasePath + SetAsideSuffix + sidecar, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing to be done about it here, and the retry will say so.
            }
        }
    }

    /// <remarks>
    /// A page found corrupt while reading is the same as a file that wouldn't open: the file is set
    /// aside and an empty cache comes back, with <see cref="Rebuilt"/> saying so. The scan is the
    /// first thing to touch most of the file, so without this a bad page past the schema stopped
    /// the app starting every time.
    /// </remarks>
    public StoredSnapshot Load()
    {
        try
        {
            return Read();
        }
        catch (SqliteException ex) when (Unreadable(ex))
        {
            Rebuild();
            return new StoredSnapshot();
        }
    }

    private StoredSnapshot Read()
    {
        var resources = new List<StoredResource>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT type, id, json FROM resources";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                resources.Add(new StoredResource(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        var outbox = new List<OutboxCommand>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT seq, uuid, type, temp_id, args, prior, attempts, no_verdict, state, last_error FROM outbox ORDER BY seq";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                outbox.Add(new OutboxCommand
                {
                    Seq = reader.GetInt64(0),
                    Uuid = reader.GetString(1),
                    Type = reader.GetString(2),
                    TempId = reader.IsDBNull(3) ? null : reader.GetString(3),
                    ArgsJson = reader.GetString(4),
                    PriorJson = reader.IsDBNull(5) ? null : reader.GetString(5),
                    Attempts = reader.GetInt32(6),
                    NoVerdictRounds = reader.GetInt32(7),
                    State = (OutboxState)reader.GetInt32(8),
                    LastError = reader.IsDBNull(9) ? null : reader.GetString(9),
                });
            }
        }

        var deferred = new List<ResourceKey>();
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT type, id FROM deferred_deletes";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                deferred.Add(new ResourceKey(reader.GetString(0), reader.GetString(1)));
        }

        return new StoredSnapshot
        {
            SyncToken = ReadSyncToken(),
            Resources = resources,
            Outbox = outbox,
            DeferredDeletes = deferred,
        };
    }

    /// <summary>Replaces the stored set of deletions waiting on a local write, inside a sync's transaction.</summary>
    private void SaveDeferredDeletes(IReadOnlyList<ResourceKey> keys, SqliteTransaction tx)
    {
        using (var clear = _conn.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM deferred_deletes";
            clear.ExecuteNonQuery();
        }

        foreach (var key in keys)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO deferred_deletes (type, id) VALUES ($type, $id) ON CONFLICT(type, id) DO NOTHING";
            cmd.Parameters.AddWithValue("$type", key.Type);
            cmd.Parameters.AddWithValue("$id", key.Id);
            cmd.ExecuteNonQuery();
        }
    }

    public void SaveSync(IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes, string syncToken, IReadOnlyList<ResourceKey>? deferredDeletes = null)
    {
        using var write = Begin();
        var tx = write.Transaction;
        foreach (var u in upserts)
            UpsertResource(u.Type, u.Id, u.Json, tx);
        foreach (var d in deletes)
            DeleteResource(d.Type, d.Id, tx);
        SetSyncToken(syncToken, tx);
        if (deferredDeletes is not null)
            SaveDeferredDeletes(deferredDeletes, tx);
        write.Commit();
    }

    /// <remarks>
    /// A transaction on the connection, held open until the batch is committed. Every write goes in
    /// it meanwhile, since a connection with one open takes nothing outside it.
    /// </remarks>
    public IStoreBatch BeginBatch()
    {
        if (_batch is not null) throw new InvalidOperationException("A batch is already open on this store.");

        _batch = _conn.BeginTransaction();
        return new Batch(this, _batch);
    }

    /// <summary>The batch <see cref="BeginBatch"/> hands out.</summary>
    /// <remarks>
    /// It holds its own transaction and only ever acts on that, so one committed late or disposed
    /// twice can't commit or roll back a batch opened after it. The transaction refuses a second
    /// commit, or one after it's been rolled back.
    /// </remarks>
    private sealed class Batch(SqliteSnapshotStore store, SqliteTransaction transaction) : IStoreBatch
    {
        public void Commit()
        {
            transaction.Commit();
            Close();
        }

        /// <remarks>
        /// Rolls back anything not committed. Disposing the transaction does that, and knows to
        /// leave alone one SQLite has already rolled back itself, as it does on a full disk.
        /// </remarks>
        public void Dispose()
        {
            Close();
            transaction.Dispose();
        }

        /// <summary>Lets the store's writes go back to making their own transactions.</summary>
        private void Close()
        {
            if (store._batch == transaction) store._batch = null;
        }
    }

    /// <summary>
    /// The transaction a write goes in: an open batch's, left for the batch to commit, or one of
    /// its own.
    /// </summary>
    private Write Begin() => _batch is { } open ? new Write(open, owned: false) : new Write(_conn.BeginTransaction(), owned: true);

    /// <summary>A transaction a write is made in, committed and disposed only when the write began it.</summary>
    private readonly struct Write(SqliteTransaction transaction, bool owned) : IDisposable
    {
        public SqliteTransaction Transaction => transaction;

        public void Commit()
        {
            if (owned) transaction.Commit();
        }

        public void Dispose()
        {
            if (owned) transaction.Dispose();
        }
    }

    public long ApplyLocalWrite(OutboxCommand command, IReadOnlyList<StoredResource> upserts, IReadOnlyList<ResourceKey> deletes)
    {
        using var write = Begin();
        var tx = write.Transaction;

        foreach (var u in upserts)
            UpsertResource(u.Type, u.Id, u.Json, tx);
        foreach (var d in deletes)
            DeleteResource(d.Type, d.Id, tx);

        using (var cmd = _conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO outbox (uuid, type, temp_id, args, prior, attempts, no_verdict, state, last_error)
                VALUES ($uuid, $type, $temp, $args, $prior, $attempts, $noVerdict, $state, $error)
                """;
            cmd.Parameters.AddWithValue("$uuid", command.Uuid);
            cmd.Parameters.AddWithValue("$type", command.Type);
            cmd.Parameters.AddWithValue("$temp", (object?)command.TempId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$args", command.ArgsJson);
            cmd.Parameters.AddWithValue("$prior", (object?)command.PriorJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$attempts", command.Attempts);
            cmd.Parameters.AddWithValue("$noVerdict", command.NoVerdictRounds);
            cmd.Parameters.AddWithValue("$state", (int)command.State);
            cmd.Parameters.AddWithValue("$error", (object?)command.LastError ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        using (var query = _conn.CreateCommand())
        {
            query.Transaction = tx;
            query.CommandText = "SELECT last_insert_rowid()";
            command.Seq = (long)(query.ExecuteScalar() ?? 0L);
        }

        write.Commit();
        return command.Seq;
    }

    public void PutResource(string type, string id, string json) => UpsertResource(type, id, json, _batch);

    public void DeleteResource(string type, string id) => DeleteResource(type, id, _batch);

    public void RenameResource(string type, string oldId, string newId)
    {
        using var write = Begin();
        var tx = write.Transaction;

        string? json;
        using (var read = _conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT json FROM resources WHERE type = $type AND id = $old";
            read.Parameters.AddWithValue("$type", type);
            read.Parameters.AddWithValue("$old", oldId);
            json = read.ExecuteScalar() as string;
        }

        if (json is not null)
        {
            // Delete-then-upsert rather than UPDATE: the new id may already exist, which would
            // violate the primary key and abort the sync mid-reconcile.
            DeleteResource(type, oldId, tx);
            UpsertResource(type, newId, json, tx);
        }

        write.Commit();
    }

    public void UpdateCommand(OutboxCommand command)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = _batch;
        cmd.CommandText = "UPDATE outbox SET args = $args, prior = $prior, attempts = $attempts, no_verdict = $noVerdict, state = $state, last_error = $error WHERE seq = $seq";
        cmd.Parameters.AddWithValue("$args", command.ArgsJson);
        cmd.Parameters.AddWithValue("$prior", (object?)command.PriorJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$attempts", command.Attempts);
        cmd.Parameters.AddWithValue("$noVerdict", command.NoVerdictRounds);
        cmd.Parameters.AddWithValue("$state", (int)command.State);
        cmd.Parameters.AddWithValue("$error", (object?)command.LastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$seq", command.Seq);
        cmd.ExecuteNonQuery();
    }

    public void DeleteCommands(IReadOnlyList<string> uuids)
    {
        if (uuids.Count == 0)
            return;
        using var write = Begin();
        foreach (var uuid in uuids)
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = write.Transaction;
            cmd.CommandText = "DELETE FROM outbox WHERE uuid = $uuid";
            cmd.Parameters.AddWithValue("$uuid", uuid);
            cmd.ExecuteNonQuery();
        }
        write.Commit();
    }

    public void Purge()
    {
        using (var tx = _conn.BeginTransaction())
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM resources; DELETE FROM outbox; DELETE FROM meta; DELETE FROM deferred_deletes;";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        // Compact outside the transaction so freed pages are released rather than reused in place.
        Execute("VACUUM;");
        Checkpoint();
    }

    public void Dispose()
    {
        try
        {
            Checkpoint();
        }
        catch (SqliteException)
        {
            // Best effort: a failed checkpoint must not prevent the connection from closing.
        }
        _conn.Dispose();
    }

    private void Checkpoint() => Execute("PRAGMA wal_checkpoint(TRUNCATE);");

    private void UpsertResource(string type, string id, string json, SqliteTransaction? tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO resources (type, id, json) VALUES ($type, $id, $json) ON CONFLICT(type, id) DO UPDATE SET json = excluded.json";
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.ExecuteNonQuery();
    }

    private void DeleteResource(string type, string id, SqliteTransaction? tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM resources WHERE type = $type AND id = $id";
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The token to sync from, or "*" for everything when the one stored doesn't cover all this
    /// build asks for.
    /// </summary>
    private string ReadSyncToken()
        => ReadMeta(SyncTokenKey) is { } token && ReadMeta(SyncCoverageKey) == Coverage(token) ? token : "*";

    private void SetSyncToken(string token, SqliteTransaction tx)
    {
        SetMeta(SyncTokenKey, token, tx);
        SetMeta(SyncCoverageKey, Coverage(token), tx);
    }

    /// <summary>
    /// The types a token was saved for, along with the token itself.
    /// </summary>
    /// <remarks>
    /// A sync from a token returns only what's changed since, so a type first asked for later would
    /// never arrive with it: the things already there haven't changed. The token goes in too, since
    /// a build from before this was kept saves a new one and leaves this as it was.
    /// </remarks>
    /// <param name="token">The token</param>
    /// <returns>What to store beside it, and to compare with what's stored</returns>
    private static string Coverage(string token)
        => $"{token} {string.Join(',', ResourceType.All.Order(StringComparer.Ordinal))}";

    private string? ReadMeta(string key)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    private void SetMeta(string key, string value, SqliteTransaction tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.ExecuteNonQuery();
    }

    private void Execute(string sql) => Execute(_conn, sql);

    private static void Execute(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
