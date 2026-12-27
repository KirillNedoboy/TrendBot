using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Independent, append-only by candidate identity. The observer lease supplies the
    // single writer; SQLite commits all members of one accepted batch or none.
    internal static class CandidateArchive
    {
        internal const string FileName = "research-candidates-v1.sqlite";
        private const int AppId = 0x54424341;
        private const int MaxRecord = 16_384;
        internal const string UnobservedPrefix = "unknown-before-archive";
        internal sealed record Archived(ProposalHit Hit, string Origin);

        internal static void Store(string directory, IReadOnlyList<ProposalHit> batch, string origin)
        {
            if (batch.Count == 0) return;
            if (batch.Count > CandidateJournal.Capacity || origin is not ("retained-v1-page" or "observer"))
                throw new InvalidDataException("Invalid archive batch.");
            using var db = Open(directory, create: true);
            using var tx = db.BeginTransaction();
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO candidates(k,ct,s,tf,st,v,a,side,p,o) VALUES ($k,$ct,$s,$tf,$st,$v,$a,$side,$p,$o) ON CONFLICT(k) DO NOTHING";
            foreach (var n in new[] { "$k", "$s", "$tf", "$st", "$v", "$o" })
                insert.Parameters.Add(n, SqliteType.Text);
            foreach (var n in new[] { "$ct", "$a", "$side" }) insert.Parameters.Add(n, SqliteType.Integer);
            insert.Parameters.Add("$p", SqliteType.Blob);
            using var lookup = db.CreateCommand();
            lookup.Transaction = tx;
            lookup.CommandText = "SELECT p FROM candidates WHERE k=$k";
            lookup.Parameters.Add("$k", SqliteType.Text);
            foreach (var hit in batch)
            {
                if (!CandidateJournal.IsValid(hit)) throw new InvalidDataException("Invalid archive candidate.");
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(hit, Json);
                if (payload.Length > MaxRecord) throw new InvalidDataException("Archive candidate too large.");
                string key = Key(hit);
                insert.Parameters["$k"].Value = key;
                insert.Parameters["$ct"].Value = hit.CloseUtc.UtcTicks;
                insert.Parameters["$s"].Value = hit.Symbol;
                insert.Parameters["$tf"].Value = hit.Timeframe;
                insert.Parameters["$st"].Value = hit.Strategy;
                insert.Parameters["$v"].Value = hit.Variant;
                insert.Parameters["$a"].Value = hit.AnchorUtc.UtcTicks;
                insert.Parameters["$side"].Value = (int)hit.Side;
                insert.Parameters["$p"].Value = payload;
                insert.Parameters["$o"].Value = origin;
                if (insert.ExecuteNonQuery() != 0) continue;
                lookup.Parameters["$k"].Value = key;
                if (lookup.ExecuteScalar() is not byte[] old || Decode(key, old) != hit)
                    throw new InvalidDataException("Conflicting immutable research candidate; batch rejected.");
            }
            tx.Commit();
        }

        // Streaming, not capped by the UI. Never creates a DB for a read.
        internal static IEnumerable<Archived> Read(string directory, bool recentOnly = false)
        {
            if (!Exists(directory)) yield break;
            using var db = Open(directory, create: false);
            using var q = db.CreateCommand();
            q.CommandText = "SELECT k,p,o FROM candidates ORDER BY ct DESC,s,tf,st,v,a,side" +
                (recentOnly ? $" LIMIT {CandidateJournal.Capacity}" : "");
            using var r = q.ExecuteReader();
            while (r.Read())
                yield return new(Decode(r.GetString(0), (byte[])r[1]), r.GetString(2));
        }

        private static string Key(ProposalHit h) =>
            // IsValid excludes the separator from all text fields; UTC ticks
            // match DateTimeOffset's comparison, independent of local timezone.
            FormattableString.Invariant($"{h.Strategy}|{h.Variant}|{h.Symbol}|{h.Timeframe}|{h.AnchorUtc.UtcTicks}|{h.CloseUtc.UtcTicks}|{(int)h.Side}");

        private static ProposalHit Decode(string key, byte[] payload)
        {
            if (payload.Length is 0 or > MaxRecord || JsonSerializer.Deserialize<ProposalHit>(payload, Json) is not { } hit
                || !CandidateJournal.IsValid(hit) || Key(hit) != key)
                throw new InvalidDataException("Invalid research archive record.");
            return hit;
        }

        private static bool Exists(string directory) => CheckRegular(Path.Combine(directory, FileName));

        private static bool CheckRegular(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new InvalidDataException("Research archive path is not a regular file.");
                return true;
            }
            catch (FileNotFoundException) { return false; }
        }

        // A crash while constructing an empty archive must not leave an ambiguous
        // zero-byte archive at its authoritative name. Unpublished unique pending
        // files are never opened or deleted by a restart.
        private static void Initialize(string path)
        {
            string stage = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = stage,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString()))
            {
                db.Open();
                using var c = db.CreateCommand();
                c.CommandText = $"""
                        BEGIN IMMEDIATE;
                        PRAGMA application_id={AppId};
                        PRAGMA user_version=1;
                        CREATE TABLE candidates(k TEXT PRIMARY KEY,ct INTEGER NOT NULL,s TEXT NOT NULL,tf TEXT NOT NULL,st TEXT NOT NULL,v TEXT NOT NULL,a INTEGER NOT NULL,side INTEGER NOT NULL,p BLOB NOT NULL CHECK(length(p) BETWEEN 1 AND {MaxRecord}),o TEXT NOT NULL CHECK(o IN ('retained-v1-page','observer'))) WITHOUT ROWID;
                        CREATE INDEX candidate_recent ON candidates(ct DESC,s,tf,st,v,a,side);
                        CREATE TABLE coverage(prefix TEXT NOT NULL);
                        INSERT INTO coverage VALUES('{UnobservedPrefix}');
                        COMMIT;
                        """;
                c.ExecuteNonQuery();
            }
            File.Move(stage, path, overwrite: false);
        }

        private static SqliteConnection Open(string directory, bool create)
        {
            string path = Path.Combine(directory, FileName);
            bool exists = CheckRegular(path);
            foreach (string suffix in new[] { "-journal", "-wal", "-shm" })
                if (CheckRegular(path + suffix) && !exists)
                    throw new InvalidDataException("Unowned archive sidecar.");
            if (!exists && create) Initialize(path);
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = create ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 3
            }.ToString());
            try
            {
                db.Open();
                using var c = db.CreateCommand();
                c.CommandText = "PRAGMA application_id";
                if ((long)c.ExecuteScalar()! != AppId) throw new InvalidDataException("Unrecognized research archive: preserved.");
                c.CommandText = "PRAGMA user_version";
                if ((long)c.ExecuteScalar()! != 1L) throw new InvalidDataException("Unsupported research archive version.");
                return db;
            }
            catch { db.Dispose(); throw; }
        }
    }
}
