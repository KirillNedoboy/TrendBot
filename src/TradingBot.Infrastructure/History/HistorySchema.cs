using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TradingBot.Core;

namespace TradingBot.Infrastructure.History;

internal static class HistoryCodec
{
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static void RequireHash(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (hash.Length != 64 || hash.Any(static c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Expected a lowercase SHA-256 identity.", nameof(hash));
    }
    internal static string Encode<T>(T value, int maximumBytes)
    {
        string body = CoreJsonSerializer.Serialize(value);
        RequireSize(body, maximumBytes);
        return body;
    }
    internal static T Decode<T>(string body, string hash, int maximumBytes)
    {
        RequireSize(body, maximumBytes);
        if (Hash(body) != hash) throw new InvalidDataException("History payload checksum mismatch.");
        return CoreJsonSerializer.Deserialize<T>(body);
    }
    internal static void RequireSize(string body, int maximumBytes)
    {
        if (Encoding.UTF8.GetByteCount(body) > maximumBytes) throw new InvalidDataException("History payload exceeds the configured byte budget.");
    }
}

internal static class HistorySchema
{
    internal const int Version = 3;
    private const int ApplicationId = 0x54424D49;
    // These are a separate owned database, never migrations of signal journals or the Desktop cache.
    private static readonly string[] Statements =
    [
        "CREATE TABLE history_meta (id INTEGER PRIMARY KEY CHECK(id=1), owner TEXT NOT NULL, generation INTEGER NOT NULL CHECK(generation>=0)) STRICT",
        "CREATE TABLE history_series (id TEXT PRIMARY KEY, body TEXT NOT NULL) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_revisions (series TEXT NOT NULL, open INTEGER NOT NULL, revision TEXT NOT NULL, body TEXT NOT NULL, checksum TEXT NOT NULL, PRIMARY KEY(series,open,revision), FOREIGN KEY(series) REFERENCES history_series(id)) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_sources (series TEXT NOT NULL, open INTEGER NOT NULL, revision TEXT NOT NULL, source TEXT NOT NULL, body TEXT NOT NULL, checksum TEXT NOT NULL, PRIMARY KEY(series,open,revision,source), FOREIGN KEY(series,open,revision) REFERENCES history_revisions(series,open,revision)) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_accepted (series TEXT NOT NULL, open INTEGER NOT NULL, revision TEXT NOT NULL, PRIMARY KEY(series,open), FOREIGN KEY(series,open,revision) REFERENCES history_revisions(series,open,revision)) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_checkpoints (scope TEXT PRIMARY KEY, version INTEGER NOT NULL CHECK(version>0), cursor TEXT NOT NULL, commit_id TEXT NOT NULL) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_commits (id TEXT PRIMARY KEY, request_hash TEXT NOT NULL, body TEXT NOT NULL, checksum TEXT NOT NULL) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_coverage (id TEXT PRIMARY KEY, series TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL, generation INTEGER NOT NULL, body TEXT NOT NULL, checksum TEXT NOT NULL, FOREIGN KEY(series) REFERENCES history_series(id)) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_resolutions (id TEXT PRIMARY KEY, series TEXT NOT NULL, open INTEGER NOT NULL, previous TEXT NOT NULL, accepted TEXT NOT NULL, reason TEXT NOT NULL, generation INTEGER NOT NULL, FOREIGN KEY(series,open,accepted) REFERENCES history_revisions(series,open,revision)) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_snapshots (id TEXT PRIMARY KEY, series TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL, body TEXT NOT NULL, FOREIGN KEY(series) REFERENCES history_series(id)) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_snapshot_pins (dataset TEXT NOT NULL, series TEXT NOT NULL, open INTEGER NOT NULL, revision TEXT NOT NULL, PRIMARY KEY(dataset,series,open), FOREIGN KEY(dataset) REFERENCES history_snapshots(id), FOREIGN KEY(series,open,revision) REFERENCES history_revisions(series,open,revision)) STRICT, WITHOUT ROWID",
        "CREATE TABLE history_snapshot_dependencies (dataset TEXT NOT NULL, parent TEXT NOT NULL, PRIMARY KEY(dataset,parent), FOREIGN KEY(dataset) REFERENCES history_snapshots(id), FOREIGN KEY(parent) REFERENCES history_snapshots(id)) STRICT, WITHOUT ROWID"
    ];
    private static readonly string[] ArchiveStatements =
    [
        "CREATE TABLE history_archive_receipts (id TEXT PRIMARY KEY, key_id TEXT NOT NULL, series TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL, checked INTEGER NOT NULL, state TEXT NOT NULL, hash TEXT, body TEXT NOT NULL, checksum TEXT NOT NULL, FOREIGN KEY(series) REFERENCES history_series(id)) STRICT, WITHOUT ROWID",
        "CREATE INDEX history_archive_content ON history_archive_receipts(key_id,hash,checked,id)",
        "CREATE TABLE history_archive_latest (key_id TEXT PRIMARY KEY, receipt TEXT NOT NULL, FOREIGN KEY(receipt) REFERENCES history_archive_receipts(id)) STRICT, WITHOUT ROWID"
    ];
    private static readonly string[] ResolutionStatements =
    [
        "CREATE TABLE history_resolution_evidence (id TEXT PRIMARY KEY, body TEXT NOT NULL, checksum TEXT NOT NULL, FOREIGN KEY(id) REFERENCES history_resolutions(id)) STRICT, WITHOUT ROWID"
    ];

    internal static SqliteConnection Open(HistoryPaths paths, bool writable, bool initialize = false, bool validate = false, bool verifyIntegrity = true)
    {
        paths.ValidateManagedFiles();
        if (File.Exists(paths.Database) && new FileInfo(paths.Database).Length > paths.Options.MaximumDatabaseBytes)
            throw new IOException("History database exceeds its byte budget.");
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = paths.Database,
            Mode = initialize ? SqliteOpenMode.ReadWriteCreate : writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA foreign_keys=ON");
            long version = ScalarLong(connection, null, "PRAGMA user_version");
            if (version == 0 && initialize)
            {
                if (ScalarLong(connection, null, "SELECT count(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%'") != 0
                    || ScalarLong(connection, null, "PRAGMA application_id") != 0)
                    throw new InvalidDataException("Foreign databases cannot be adopted as History.");
                long initialPages = paths.Options.MaximumDatabaseBytes / ScalarLong(connection, null, "PRAGMA page_size");
                _ = ScalarLong(connection, null, $"PRAGMA max_page_count={initialPages.ToString(CultureInfo.InvariantCulture)}");
                using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
                foreach (string statement in Statements.Concat(ArchiveStatements).Concat(ResolutionStatements)) Execute(connection, transaction, statement);
                Execute(connection, transaction, "INSERT INTO history_meta VALUES(1,$owner,0)", ("$owner", paths.Owner));
                Execute(connection, transaction, $"PRAGMA application_id={ApplicationId.ToString(CultureInfo.InvariantCulture)}; PRAGMA user_version={Version.ToString(CultureInfo.InvariantCulture)}");
                transaction.Commit();
            }
            if (version == 1 && initialize)
            {
                Validate(connection, paths.Owner);
                long pageSize = ScalarLong(connection, null, "PRAGMA page_size");
                long pages = paths.Options.MaximumDatabaseBytes / pageSize;
                if (ScalarLong(connection, null, "PRAGMA page_count") > pages) throw new IOException("History migration exceeds its page budget.");
                _ = ScalarLong(connection, null, $"PRAGMA max_page_count={pages.ToString(CultureInfo.InvariantCulture)}");
                using SqliteTransaction migration = connection.BeginTransaction(deferred: false);
                foreach (string statement in ArchiveStatements) Execute(connection, migration, statement);
                Execute(connection, migration, "PRAGMA user_version=2");
                migration.Commit();
                version = 2;
            }
            if (version == 2 && initialize)
            {
                Validate(connection, paths.Owner);
                using SqliteTransaction migration = connection.BeginTransaction(deferred: false);
                foreach (string statement in ResolutionStatements) Execute(connection, migration, statement);
                Execute(connection, migration, $"PRAGMA user_version={Version.ToString(CultureInfo.InvariantCulture)}");
                migration.Commit();
                version = Version;
            }
            if (initialize || validate) Validate(connection, paths.Owner, verifyIntegrity);
            else
            {
                if (version is not (1 or 2 or Version) || ScalarLong(connection, null, "PRAGMA application_id") != ApplicationId)
                    throw new InvalidDataException("Foreign or unsupported History schema version.");
                using SqliteCommand owner = Command(connection, null, "SELECT owner FROM history_meta WHERE id=1");
                if (!string.Equals(owner.ExecuteScalar() as string, paths.Owner, StringComparison.Ordinal))
                    throw new InvalidDataException("History database does not belong to this root.");
            }
            if (writable)
            {
                long pageSize = ScalarLong(connection, null, "PRAGMA page_size");
                long pages = paths.Options.MaximumDatabaseBytes / pageSize;
                if (ScalarLong(connection, null, "PRAGMA page_count") > pages) throw new IOException("History database exceeds its page budget.");
                if (ScalarLong(connection, null, $"PRAGMA max_page_count={pages.ToString(CultureInfo.InvariantCulture)}") != pages)
                    throw new IOException("History page budget could not be applied.");
                using SqliteCommand journal = Command(connection, null, "PRAGMA journal_mode=WAL");
                if (!string.Equals(journal.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("History requires WAL-compatible storage.");
                Execute(connection, null, "PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=32; PRAGMA temp_store=MEMORY; PRAGMA cache_spill=OFF");
            }
            else Execute(connection, null, "PRAGMA query_only=ON");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    internal static void Validate(SqliteConnection connection, string owner, bool verifyIntegrity = true)
    {
        long version = ScalarLong(connection, null, "PRAGMA user_version");
        if (ScalarLong(connection, null, "PRAGMA application_id") != ApplicationId || version is not (1 or 2 or Version))
            throw new InvalidDataException("Foreign or unsupported History schema version.");
        using SqliteCommand schema = Command(connection, null, "SELECT sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY name");
        using SqliteDataReader reader = schema.ExecuteReader();
        List<string> actual = [];
        while (reader.Read()) actual.Add(reader.GetString(0));
        IEnumerable<string> expected = version == 1 ? Statements : Statements.Concat(ArchiveStatements);
        if (version == Version) expected = expected.Concat(ResolutionStatements);
        if (!actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("History schema differs from its versioned contract.");
        reader.Close();
        using SqliteCommand identity = Command(connection, null, "SELECT owner FROM history_meta WHERE id=1");
        if (!string.Equals(identity.ExecuteScalar() as string, owner, StringComparison.Ordinal))
            throw new InvalidDataException("History database does not belong to this root.");
        if (!verifyIntegrity) return;
        using SqliteCommand integrity = Command(connection, null, "PRAGMA quick_check");
        if (!string.Equals(integrity.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
            throw new InvalidDataException("History SQLite integrity check failed.");
        if (ScalarLong(connection, null, "SELECT count(*) FROM pragma_foreign_key_check") != 0)
            throw new InvalidDataException("History foreign-key integrity check failed.");
    }

    internal static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction; command.CommandText = sql;
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
    internal static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using SqliteCommand command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }
    internal static long ScalarLong(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using SqliteCommand command = Command(connection, transaction, sql, parameters);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
