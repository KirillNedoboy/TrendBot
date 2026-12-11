using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TradingBot.Infrastructure;

public sealed record DesktopHistoryBar(string Venue, string Symbol, string Timeframe, string EventId,
    long OpenMilliseconds, long CloseMilliseconds, decimal Open, decimal High, decimal Low,
    decimal Close, decimal Volume, decimal QuoteVolume, DateTimeOffset ObservedAt);

/// <summary>Disposable public display history, never an analytical journal or frozen dataset.</summary>
public sealed class SqliteDesktopHistoryCache
{
    private readonly string _path;
    private readonly int _maximumRows;
    private readonly int _maximumStreamRows;
    private readonly long _maximumBytes;
    public const long DefaultMaximumBytes = 128L * 1024 * 1024;

    public SqliteDesktopHistoryCache(string path, int maximumRows = 100_000,
        int maximumStreamRows = 20_000, long maximumBytes = DefaultMaximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumStreamRows);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1024L * 1024);
        _path = Path.GetFullPath(path);
        _maximumRows = maximumRows;
        _maximumStreamRows = maximumStreamRows;
        _maximumBytes = maximumBytes;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        long version = (long)command.ExecuteScalar()!;
        if (version is not (0 or 1)) throw new InvalidDataException("Unsupported Desktop history cache.");
        command.CommandText = "PRAGMA page_size;";
        long pageSize = (long)command.ExecuteScalar()!;
        command.CommandText = $"PRAGMA max_page_count={maximumBytes / pageSize}; PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=256; PRAGMA journal_size_limit=4194304;";
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS desktop_history (
                venue TEXT NOT NULL, symbol TEXT NOT NULL, timeframe TEXT NOT NULL,
                open_ms INTEGER NOT NULL, close_ms INTEGER NOT NULL, event_id TEXT NOT NULL,
                open_price TEXT NOT NULL, high_price TEXT NOT NULL, low_price TEXT NOT NULL,
                close_price TEXT NOT NULL, volume TEXT NOT NULL, quote_volume TEXT NOT NULL,
                observed_ticks INTEGER NOT NULL, accessed_ticks INTEGER NOT NULL,
                PRIMARY KEY (venue, symbol, timeframe, open_ms)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS desktop_history_eviction ON desktop_history(accessed_ticks);
            CREATE TABLE IF NOT EXISTS desktop_history_revision (id INTEGER PRIMARY KEY CHECK(id=1), revision INTEGER NOT NULL);
            INSERT OR IGNORE INTO desktop_history_revision VALUES(1,0);
            PRAGMA user_version=1;
            """;
        command.ExecuteNonQuery();
    }

    public long Revision
    {
        get
        {
            using SqliteConnection connection = Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT revision FROM desktop_history_revision WHERE id=1;";
            return (long)command.ExecuteScalar()!;
        }
    }

    public IReadOnlyList<DesktopHistoryBar> Read(string venue, string symbol, string timeframe,
        long from, long through, DateTimeOffset accessedAt, CancellationToken cancellationToken)
    {
        using SqliteConnection connection = Open();
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT event_id,open_ms,close_ms,open_price,high_price,low_price,close_price,volume,quote_volume,observed_ticks
            FROM desktop_history WHERE venue=$venue AND symbol=$symbol AND timeframe=$tf AND open_ms BETWEEN $from AND $through
            ORDER BY open_ms LIMIT $limit;
            """;
        AddKey(command, venue, symbol, timeframe);
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$through", through);
        command.Parameters.AddWithValue("$limit", _maximumStreamRows);
        List<DesktopHistoryBar> bars = [];
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                bars.Add(new(venue, symbol, timeframe, reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2),
                    Number(reader, 3), Number(reader, 4), Number(reader, 5), Number(reader, 6),
                    Number(reader, 7), Number(reader, 8), new DateTimeOffset(reader.GetInt64(9), TimeSpan.Zero)));
            }
        }
        command.CommandText = """
            UPDATE desktop_history SET accessed_ticks=$accessed WHERE venue=$venue AND symbol=$symbol AND timeframe=$tf
            AND open_ms BETWEEN $from AND $through;
            """;
        command.Parameters.AddWithValue("$accessed", accessedAt.UtcTicks);
        command.ExecuteNonQuery();
        transaction.Commit();
        return bars;
    }

    public void Put(IReadOnlyList<DesktopHistoryBar> bars, DateTimeOffset accessedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Count == 0) return;
        using SqliteConnection connection = Open();
        using SqliteTransaction transaction = connection.BeginTransaction();
        int changed = 0;
        foreach (DesktopHistoryBar bar in bars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Validate(bar);
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO desktop_history VALUES($venue,$symbol,$tf,$open,$closed,$event,$o,$h,$l,$c,$v,$q,$observed,$accessed)
                ON CONFLICT(venue,symbol,timeframe,open_ms) DO UPDATE SET
                    close_ms=excluded.close_ms,event_id=excluded.event_id,open_price=excluded.open_price,
                    high_price=excluded.high_price,low_price=excluded.low_price,close_price=excluded.close_price,
                    volume=excluded.volume,quote_volume=excluded.quote_volume,observed_ticks=excluded.observed_ticks,
                    accessed_ticks=excluded.accessed_ticks
                WHERE close_ms<>excluded.close_ms OR open_price<>excluded.open_price OR high_price<>excluded.high_price
                    OR low_price<>excluded.low_price OR close_price<>excluded.close_price OR volume<>excluded.volume
                    OR quote_volume<>excluded.quote_volume;
                """;
            AddKey(command, bar.Venue, bar.Symbol, bar.Timeframe);
            command.Parameters.AddWithValue("$open", bar.OpenMilliseconds);
            command.Parameters.AddWithValue("$closed", bar.CloseMilliseconds);
            command.Parameters.AddWithValue("$event", bar.EventId);
            command.Parameters.AddWithValue("$o", Text(bar.Open));
            command.Parameters.AddWithValue("$h", Text(bar.High));
            command.Parameters.AddWithValue("$l", Text(bar.Low));
            command.Parameters.AddWithValue("$c", Text(bar.Close));
            command.Parameters.AddWithValue("$v", Text(bar.Volume));
            command.Parameters.AddWithValue("$q", Text(bar.QuoteVolume));
            command.Parameters.AddWithValue("$observed", bar.ObservedAt.UtcTicks);
            command.Parameters.AddWithValue("$accessed", accessedAt.UtcTicks);
            changed += command.ExecuteNonQuery();
        }
        foreach (var key in bars.Select(b => (b.Venue, b.Symbol, b.Timeframe)).Distinct())
            Evict(connection, transaction, key.Venue, key.Symbol, key.Timeframe, _maximumStreamRows);
        Evict(connection, transaction, null, null, null, _maximumRows);
        if (changed != 0)
        {
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE desktop_history_revision SET revision=revision+1 WHERE id=1;";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void Evict(SqliteConnection connection, SqliteTransaction transaction,
        string? venue, string? symbol, string? timeframe, int maximum)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        string filter = venue is null ? "" : " WHERE venue=$venue AND symbol=$symbol AND timeframe=$tf";
        command.CommandText = $"""
            DELETE FROM desktop_history WHERE (venue,symbol,timeframe,open_ms) IN (
                SELECT venue,symbol,timeframe,open_ms FROM desktop_history{filter}
                ORDER BY accessed_ticks,open_ms LIMIT MAX(0,(SELECT COUNT(*) FROM desktop_history{filter})-$maximum));
            """;
        if (venue is not null) AddKey(command, venue, symbol!, timeframe!);
        command.Parameters.AddWithValue("$maximum", maximum);
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        { DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 1, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA page_size;";
            long pageSize = (long)command.ExecuteScalar()!;
            command.CommandText = $"PRAGMA max_page_count={_maximumBytes / pageSize};";
            command.ExecuteScalar();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static void AddKey(SqliteCommand command, string venue, string symbol, string timeframe)
    {
        command.Parameters.AddWithValue("$venue", venue);
        command.Parameters.AddWithValue("$symbol", symbol);
        command.Parameters.AddWithValue("$tf", timeframe);
    }
    private static void Validate(DesktopHistoryBar bar)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bar.Venue);
        ArgumentException.ThrowIfNullOrWhiteSpace(bar.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(bar.EventId);
        long interval = bar.Timeframe switch
        {
            "30m" => 1_800_000L,
            "1h" => 3_600_000L,
            "4h" => 14_400_000L,
            "1d" => 86_400_000L,
            _ => throw new InvalidDataException("Unsupported native Desktop timeframe.")
        };
        if (bar.OpenMilliseconds < 0 || bar.OpenMilliseconds % interval != 0 || bar.CloseMilliseconds != bar.OpenMilliseconds + interval
            || bar.Low <= 0m || bar.High < bar.Low || bar.Open < bar.Low || bar.Open > bar.High
            || bar.Close < bar.Low || bar.Close > bar.High || bar.Volume < 0m || bar.QuoteVolume < 0m)
            throw new InvalidDataException("Invalid native closed Desktop candle.");
    }
    private static decimal Number(SqliteDataReader reader, int index) => decimal.Parse(reader.GetString(index), CultureInfo.InvariantCulture);
    private static string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
