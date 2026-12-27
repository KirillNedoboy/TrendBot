using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TradingBot.Core;

namespace TradingBot.Infrastructure;

public sealed record FourHourSqliteSnapshot(
    FourHourBook Book,
    string JournalSha256,
    FourHourExitCompanion? Companion,
    UnifiedVariantBook? Variants);

/// <summary>
/// Incremental WAL-backed SQLite store for 4H strategy streams, filled-exit alternatives,
/// and unified non-legacy variant model trades. Replaces rewriting ~8 MB JSON sidecars on every tick.
/// </summary>
public sealed class SqliteFourHourJournalStore : IDisposable
{
    public const string FileName = "four-hour-journal.sqlite";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly SqliteConnection _connection;

    private SqliteFourHourJournalStore(SqliteConnection connection)
    {
        _connection = connection;
    }

    public static SqliteFourHourJournalStore OpenWriter(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        string full = Path.GetFullPath(databasePath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false,
            DefaultTimeout = 5
        };
        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            using SqliteCommand pragma = connection.CreateCommand();
            pragma.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA busy_timeout=5000;
                PRAGMA foreign_keys=ON;
                """;
            pragma.ExecuteNonQuery();

            using SqliteCommand schema = connection.CreateCommand();
            schema.CommandText = """
                CREATE TABLE IF NOT EXISTS four_hour_meta (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    version INTEGER NOT NULL,
                    updated_utc TEXT NOT NULL,
                    state TEXT NOT NULL,
                    market_data TEXT NOT NULL,
                    execution TEXT NOT NULL,
                    journal_sha256 TEXT NOT NULL,
                    companion_rows_sha256 TEXT NOT NULL,
                    variant_trades_sha256 TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS four_hour_streams (
                    symbol TEXT PRIMARY KEY,
                    last_sequence INTEGER NOT NULL,
                    state TEXT NOT NULL,
                    stream_json TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS four_hour_exit_alternatives (
                    signal_id TEXT NOT NULL,
                    model TEXT NOT NULL,
                    symbol TEXT NOT NULL,
                    row_json TEXT NOT NULL,
                    PRIMARY KEY (signal_id, model)
                );
                CREATE INDEX IF NOT EXISTS ix_four_hour_exit_symbol ON four_hour_exit_alternatives(symbol);
                CREATE TABLE IF NOT EXISTS unified_variant_trades (
                    signal_id TEXT PRIMARY KEY,
                    symbol TEXT NOT NULL,
                    decision_utc TEXT NOT NULL,
                    variant TEXT NOT NULL,
                    trade_json TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_unified_variant_symbol ON unified_variant_trades(symbol);
                """;
            schema.ExecuteNonQuery();
            return new SqliteFourHourJournalStore(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static SqliteFourHourJournalStore OpenReadOnly(string databasePath, int timeoutSeconds = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutSeconds);
        string full = Path.GetFullPath(databasePath);
        if (!File.Exists(full)) throw new FileNotFoundException("Four-hour SQLite journal not found.", full);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Default,
            Pooling = false,
            DefaultTimeout = timeoutSeconds
        };
        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            using SqliteCommand pragma = connection.CreateCommand();
            pragma.CommandText = $"PRAGMA busy_timeout={checked(timeoutSeconds * 1000)};";
            pragma.ExecuteNonQuery();
            return new SqliteFourHourJournalStore(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public (string JournalSha256, string CompanionRowsSha256, string VariantTradesSha256)? ReadMetaHashes()
    {
        using SqliteCommand cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT journal_sha256, companion_rows_sha256, variant_trades_sha256
            FROM four_hour_meta WHERE id = 1;
            """;
        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return (reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    public void SaveIncremental(
        FourHourBook book,
        string journalSha256,
        IReadOnlySet<string> changedSymbols,
        FourHourExitCompanion? companion,
        UnifiedVariantBook? variants)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentException.ThrowIfNullOrWhiteSpace(journalSha256);
        ArgumentNullException.ThrowIfNull(changedSymbols);

        using SqliteTransaction tx = _connection.BeginTransaction();
        bool hasMeta;
        using (SqliteCommand check = _connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(1) FROM four_hour_meta WHERE id = 1;";
            hasMeta = Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }

        bool fullWrite = !hasMeta;
        Dictionary<string, string> signalSymbolById = new(StringComparer.Ordinal);
        foreach (FourHourSeries stream in book.Streams)
        {
            foreach (FourHourSignal signal in stream.Signals)
            {
                signalSymbolById[signal.SignalId] = stream.Symbol;
            }
        }

        var targets = book.Streams
            .Where(s => fullWrite || changedSymbols.Contains(s.Symbol))
            .ToArray();

        if (targets.Length > 0)
        {
            using SqliteCommand upsertStream = _connection.CreateCommand();
            upsertStream.Transaction = tx;
            upsertStream.CommandText = """
                INSERT INTO four_hour_streams (symbol, last_sequence, state, stream_json)
                VALUES ($symbol, $seq, $state, $json)
                ON CONFLICT(symbol) DO UPDATE SET
                    last_sequence = excluded.last_sequence,
                    state = excluded.state,
                    stream_json = excluded.stream_json;
                """;
            SqliteParameter pSym = upsertStream.Parameters.Add("$symbol", SqliteType.Text);
            SqliteParameter pSeq = upsertStream.Parameters.Add("$seq", SqliteType.Integer);
            SqliteParameter pState = upsertStream.Parameters.Add("$state", SqliteType.Text);
            SqliteParameter pJson = upsertStream.Parameters.Add("$json", SqliteType.Text);

            using SqliteCommand deleteAlt = _connection.CreateCommand();
            deleteAlt.Transaction = tx;
            deleteAlt.CommandText = "DELETE FROM four_hour_exit_alternatives WHERE symbol = $symbol;";
            SqliteParameter pDelAltSym = deleteAlt.Parameters.Add("$symbol", SqliteType.Text);

            using SqliteCommand insertAlt = _connection.CreateCommand();
            insertAlt.Transaction = tx;
            insertAlt.CommandText = """
                INSERT INTO four_hour_exit_alternatives (signal_id, model, symbol, row_json)
                VALUES ($signalId, $model, $symbol, $json);
                """;
            SqliteParameter pAltSig = insertAlt.Parameters.Add("$signalId", SqliteType.Text);
            SqliteParameter pAltModel = insertAlt.Parameters.Add("$model", SqliteType.Text);
            SqliteParameter pAltSym = insertAlt.Parameters.Add("$symbol", SqliteType.Text);
            SqliteParameter pAltJson = insertAlt.Parameters.Add("$json", SqliteType.Text);

            using SqliteCommand deleteVar = _connection.CreateCommand();
            deleteVar.Transaction = tx;
            deleteVar.CommandText = "DELETE FROM unified_variant_trades WHERE symbol = $symbol;";
            SqliteParameter pDelVarSym = deleteVar.Parameters.Add("$symbol", SqliteType.Text);

            using SqliteCommand insertVar = _connection.CreateCommand();
            insertVar.Transaction = tx;
            insertVar.CommandText = """
                INSERT INTO unified_variant_trades (signal_id, symbol, decision_utc, variant, trade_json)
                VALUES ($signalId, $symbol, $decisionUtc, $variant, $json);
                """;
            SqliteParameter pVarSig = insertVar.Parameters.Add("$signalId", SqliteType.Text);
            SqliteParameter pVarSym = insertVar.Parameters.Add("$symbol", SqliteType.Text);
            SqliteParameter pVarDec = insertVar.Parameters.Add("$decisionUtc", SqliteType.Text);
            SqliteParameter pVarName = insertVar.Parameters.Add("$variant", SqliteType.Text);
            SqliteParameter pVarJson = insertVar.Parameters.Add("$json", SqliteType.Text);

            ILookup<string, FourHourExitAlternative>? altBySymbol = companion?.Rows
                .Where(r => signalSymbolById.ContainsKey(r.SignalId))
                .ToLookup(r => signalSymbolById[r.SignalId], StringComparer.Ordinal);
            ILookup<string, UnifiedVariantTrade>? varBySymbol = variants?.Trades
                .ToLookup(static t => t.Symbol, StringComparer.Ordinal);

            foreach (FourHourSeries stream in targets)
            {
                pSym.Value = stream.Symbol;
                pSeq.Value = stream.LastSequence;
                pState.Value = stream.State;
                pJson.Value = JsonSerializer.Serialize(stream, Json);
                upsertStream.ExecuteNonQuery();

                if (companion is not null)
                {
                    pDelAltSym.Value = stream.Symbol;
                    deleteAlt.ExecuteNonQuery();
                    if (altBySymbol is not null)
                    {
                        foreach (FourHourExitAlternative row in altBySymbol[stream.Symbol])
                        {
                            pAltSig.Value = row.SignalId;
                            pAltModel.Value = row.Model;
                            pAltSym.Value = stream.Symbol;
                            pAltJson.Value = JsonSerializer.Serialize(row, Json);
                            insertAlt.ExecuteNonQuery();
                        }
                    }
                }

                if (variants is not null)
                {
                    pDelVarSym.Value = stream.Symbol;
                    deleteVar.ExecuteNonQuery();
                    if (varBySymbol is not null)
                    {
                        foreach (UnifiedVariantTrade trade in varBySymbol[stream.Symbol])
                        {
                            pVarSig.Value = trade.SignalId;
                            pVarSym.Value = trade.Symbol;
                            pVarDec.Value = trade.DecisionUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                            pVarName.Value = trade.Variant;
                            pVarJson.Value = JsonSerializer.Serialize(trade, Json);
                            insertVar.ExecuteNonQuery();
                        }
                    }
                }
            }
        }

        using (SqliteCommand upsertMeta = _connection.CreateCommand())
        {
            upsertMeta.Transaction = tx;
            upsertMeta.CommandText = """
                INSERT INTO four_hour_meta (
                    id, version, updated_utc, state, market_data, execution,
                    journal_sha256, companion_rows_sha256, variant_trades_sha256
                )
                VALUES (1, $version, $updatedUtc, $state, $marketData, $execution, $jSha, $cSha, $vSha)
                ON CONFLICT(id) DO UPDATE SET
                    version = excluded.version,
                    updated_utc = excluded.updated_utc,
                    state = excluded.state,
                    market_data = excluded.market_data,
                    execution = excluded.execution,
                    journal_sha256 = excluded.journal_sha256,
                    companion_rows_sha256 = excluded.companion_rows_sha256,
                    variant_trades_sha256 = excluded.variant_trades_sha256;
                """;
            upsertMeta.Parameters.AddWithValue("$version", book.Version);
            upsertMeta.Parameters.AddWithValue("$updatedUtc", book.UpdatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            upsertMeta.Parameters.AddWithValue("$state", book.State);
            upsertMeta.Parameters.AddWithValue("$marketData", book.MarketData);
            upsertMeta.Parameters.AddWithValue("$execution", book.Execution);
            upsertMeta.Parameters.AddWithValue("$jSha", journalSha256);
            upsertMeta.Parameters.AddWithValue("$cSha", companion?.RowsSha256 ?? string.Empty);
            upsertMeta.Parameters.AddWithValue("$vSha", variants?.TradesSha256 ?? string.Empty);
            upsertMeta.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public FourHourSqliteSnapshot? ReadSnapshot()
    {
        using SqliteTransaction tx = _connection.BeginTransaction(deferred: true);
        int version;
        DateTimeOffset updatedUtc;
        string state, marketData, execution, journalSha, companionSha, variantSha;

        using (SqliteCommand metaCmd = _connection.CreateCommand())
        {
            metaCmd.Transaction = tx;
            metaCmd.CommandText = """
                SELECT version, updated_utc, state, market_data, execution,
                       journal_sha256, companion_rows_sha256, variant_trades_sha256
                FROM four_hour_meta WHERE id = 1;
                """;
            using SqliteDataReader reader = metaCmd.ExecuteReader();
            if (!reader.Read()) return null;
            version = reader.GetInt32(0);
            updatedUtc = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            state = reader.GetString(2);
            marketData = reader.GetString(3);
            execution = reader.GetString(4);
            journalSha = reader.GetString(5);
            companionSha = reader.GetString(6);
            variantSha = reader.GetString(7);
        }

        List<FourHourSeries> streams = [];
        using (SqliteCommand streamCmd = _connection.CreateCommand())
        {
            streamCmd.Transaction = tx;
            streamCmd.CommandText = "SELECT stream_json FROM four_hour_streams ORDER BY rowid;";
            using SqliteDataReader reader = streamCmd.ExecuteReader();
            while (reader.Read())
            {
                var item = JsonSerializer.Deserialize<FourHourSeries>(reader.GetString(0), Json)
                    ?? throw new InvalidDataException("Invalid four-hour stream row.");
                streams.Add(item);
            }
        }

        var book = new FourHourBook(version, updatedUtc, state, marketData, execution, streams);

        FourHourExitCompanion? companion = null;
        if (!string.IsNullOrEmpty(companionSha))
        {
            List<FourHourExitAlternative> rows = [];
            using SqliteCommand altCmd = _connection.CreateCommand();
            altCmd.Transaction = tx;
            altCmd.CommandText = "SELECT row_json FROM four_hour_exit_alternatives ORDER BY rowid;";
            using SqliteDataReader reader = altCmd.ExecuteReader();
            while (reader.Read())
            {
                var item = JsonSerializer.Deserialize<FourHourExitAlternative>(reader.GetString(0), Json)
                    ?? throw new InvalidDataException("Invalid four-hour exit alternative row.");
                rows.Add(item);
            }

            companion = new FourHourExitCompanion(1, journalSha, rows) { RowsSha256 = companionSha };
        }

        UnifiedVariantBook? variants = null;
        if (!string.IsNullOrEmpty(variantSha))
        {
            List<UnifiedVariantTrade> trades = [];
            using SqliteCommand varCmd = _connection.CreateCommand();
            varCmd.Transaction = tx;
            varCmd.CommandText = "SELECT trade_json FROM unified_variant_trades ORDER BY decision_utc, symbol, variant, signal_id;";
            using SqliteDataReader reader = varCmd.ExecuteReader();
            while (reader.Read())
            {
                var item = JsonSerializer.Deserialize<UnifiedVariantTrade>(reader.GetString(0), Json)
                    ?? throw new InvalidDataException("Invalid unified variant trade row.");
                trades.Add(item);
            }

            variants = new UnifiedVariantBook(1, journalSha, updatedUtc, trades) { TradesSha256 = variantSha };
        }

        return new FourHourSqliteSnapshot(book, journalSha, companion, variants);
    }

    public void Dispose() => _connection.Dispose();
}
