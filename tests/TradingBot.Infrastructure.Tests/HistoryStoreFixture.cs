using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;

namespace TradingBot.Infrastructure.Tests;

internal sealed class HistoryStoreFixture : IDisposable
{
    internal string Workspace { get; }
    internal string Repository { get; }
    internal HistoryStorageOptions Options { get; }
    internal static DateTimeOffset Origin { get; } = new(2024, 2, 1, 0, 0, 0, TimeSpan.Zero);
    internal static MarketSeriesKey Series { get; } = Market();
    internal static HistoryTimeRange Window { get; } = new(Origin, Origin.AddHours(24));
    internal static HistoryAccessPolicy Policy { get; } = new([new(Series, Window)], []);
    internal static CausalEventCursor Cut { get; } = new(new(Window.EndExclusiveUtc.AddDays(1)), long.MaxValue);

    internal HistoryStoreFixture()
    {
        Workspace = Path.Combine(Path.GetTempPath(), "trendbot-history-" + Guid.NewGuid().ToString("N"));
        Repository = Path.Combine(Workspace, "repository");
        Directory.CreateDirectory(Repository);
        Options = Configuration("history");
    }

    internal HistoryStorageOptions Configuration(string name, long databaseBytes = 4 * 1024 * 1024,
        long reserve = 0, int batch = 64, int page = 16, int snapshot = 128, int sources = 8, int recordBytes = 65536,
        int snapshotBytes = 1024 * 1024) => new(Path.Combine(Workspace, name), Repository, databaseBytes, reserve,
            batch, page, snapshot, sources, recordBytes, snapshotBytes);

    internal static MarketSeriesKey Market(HistoryMarketProduct product = HistoryMarketProduct.UsdMPerpetual,
        string interval = "1h", HistorySeriesKind kind = HistorySeriesKind.Native) => new("BINANCE", product, "BTCUSDT", new(interval), kind, BarInterval.CalendarVersion);

    internal static HistoryBarRevision Bar(int hour = 0, decimal close = 105m, string artifact = "synthetic-archive",
        MarketSeriesKey? series = null, DateTimeOffset? availableAt = null)
    {
        series ??= Series;
        DateTimeOffset open = Origin.AddHours(hour), end = series.Interval.EndExclusive(open);
        HistoryRawInterval raw = new(checked(open.ToUnixTimeMilliseconds() * 1000), checked(end.ToUnixTimeMilliseconds() * 1000 - 1), HistoryTimestampUnit.Microseconds);
        HistorySourceReceipt source = new(HistorySourceKind.Archive, artifact, raw, end.AddDays(1), availableAt ?? end,
            availableAt ?? end, "synthetic-close-v1");
        return new(new(series, open), new(100.00000000000000000000000001m, 120m, 90m, close,
            0.00000000000000000000000001m, null, null, null, null), new([source]), null);
    }

    internal static string Id(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static HistoryWriteBatch Batch(string id, long version = 0, IEnumerable<HistoryBarRevision>? bars = null,
        MarketSeriesKey? series = null, HistoryTimeRange? range = null, string scope = "synthetic-import") => new(Id(id), scope, version,
            "cursor-" + (version + 1).ToString(CultureInfo.InvariantCulture), series ?? Series, range ?? Window,
            new(bars ?? [Bar()]), null);

    internal static SqliteConnection Raw(string path)
    {
        SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ToString());
        connection.Open(); return connection;
    }
    internal static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = connection.CreateCommand(); command.CommandText = sql; command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
    internal static long Count(string path, string table)
    {
        using SqliteConnection connection = Raw(path);
        using SqliteCommand command = connection.CreateCommand(); command.CommandText = "SELECT count(*) FROM " + table;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
    public void Dispose() => Directory.Delete(Workspace, recursive: true);
}
