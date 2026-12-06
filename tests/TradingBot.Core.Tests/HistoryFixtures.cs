using TradingBot.Core.History;

namespace TradingBot.Core.Tests;

internal static class HistoryFixtures
{
    public static DateTimeOffset Origin { get; } = new(2024, 2, 1, 0, 0, 0, TimeSpan.Zero);
    public static string DatasetId { get; } = new('a', 64);
    public static MarketSeriesKey Series(string interval = "1h", HistorySeriesKind kind = HistorySeriesKind.Native,
        HistoryMarketProduct product = HistoryMarketProduct.UsdMPerpetual, string instrument = "BTCUSDT") =>
        new("BINANCE", product, instrument, new(interval), kind, BarInterval.CalendarVersion);

    public static HistoryBarValues Values(decimal volume = 1m, decimal? quote = 100m, long? trades = 2,
        decimal? takerBase = 0.4m, decimal? takerQuote = 40m) => new(100m, 110m, 90m, 105m, volume, quote, trades, takerBase, takerQuote);

    public static HistoryBarRevision Bar(MarketSeriesKey series, DateTimeOffset open, HistoryBarValues? values = null,
        string artifact = "archive-fixture", TimeSpan? modeledDelay = null, DateTimeOffset? observedAt = null,
        HistoryTimestampUnit unit = HistoryTimestampUnit.Milliseconds, bool unknownAvailability = false)
    {
        DateTimeOffset end = series.Interval.EndExclusive(open);
        long scale = unit == HistoryTimestampUnit.Microseconds ? 1000 : 1;
        HistoryRawInterval raw = new(checked(open.ToUnixTimeMilliseconds() * scale), checked(end.ToUnixTimeMilliseconds() * scale - 1), unit);
        HistorySourceReceipt receipt = new(HistorySourceKind.Archive, artifact, raw, end.AddDays(7), observedAt,
            unknownAvailability ? null : end + (modeledDelay ?? TimeSpan.Zero), "synthetic-close-model-v1");
        return new(new(series, open), values ?? Values(), new([receipt]), null);
    }

    public static HistoryAccessPolicy Policy(HistoryTimeRange range, params MarketSeriesKey[] series) =>
        new(series.Select(s => new HistoryAccessGrant(s, range)), []);

    public static HistorySlice Slice(MarketSeriesKey source, MarketSeriesKey target, HistoryTimeRange range,
        IEnumerable<HistoryBarObservation> bars, HistoryListingEvidence? listing = null,
        DateTimeOffset? asOf = null, HistoryAvailabilityMode mode = HistoryAvailabilityMode.Modeled) =>
        new(DatasetId, source, range, new(new(asOf ?? range.EndExclusiveUtc.AddDays(1)), long.MaxValue), mode,
            bars, Policy(range, source, target), listing);
}
