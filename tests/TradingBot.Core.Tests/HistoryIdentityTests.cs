using System.Globalization;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class HistoryIdentityTests
{
    [Fact]
    public void ProductSeriesKindIntervalAndInstrumentCannotCollide()
    {
        MarketSeriesKey native = HistoryFixtures.Series("1d");
        MarketSeriesKey[] alternatives = [HistoryFixtures.Series("1d", product: HistoryMarketProduct.Spot),
            HistoryFixtures.Series("1d", HistorySeriesKind.Derived), HistoryFixtures.Series("1h"), HistoryFixtures.Series("1d", instrument: "ETHUSDT")];
        Assert.All(alternatives, other => { Assert.NotEqual(native, other); Assert.NotEqual(native.Identity, other.Identity); });
        Assert.Throws<ArgumentException>(() => HistoryFixtures.Series(instrument: "btcusdt"));
        Assert.Throws<ArgumentException>(() => new MarketSeriesKey("BINANCE", native.Product, native.Instrument, native.Interval, native.SeriesKind, "unknown-calendar"));
    }

    [Fact]
    public void SameValueRevisionMergesProvenanceWithoutChangingEarlierSnapshot()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryBarRevision archive = HistoryFixtures.Bar(series, HistoryFixtures.Origin);
        HistoryBarRevision rest = HistoryFixtures.Bar(series, HistoryFixtures.Origin, artifact: "rest-fixture", unit: HistoryTimestampUnit.Microseconds);
        HistoryBarRevision merged = archive.MergeSources(rest);
        Assert.Equal(archive.RevisionHash, merged.RevisionHash);
        Assert.Equal(2, merged.Sources.Count);
        Assert.Single(archive.Sources);
        Assert.Equal(merged, rest.MergeSources(archive));
        Assert.Equal(merged, merged.MergeSources(archive));
        HistoryBarRevision conflict = HistoryFixtures.Bar(series, HistoryFixtures.Origin, new(100m, 110m, 90m, 106m, 1m, 100m, 2, 0.4m, 40m));
        Assert.NotEqual(archive.RevisionHash, conflict.RevisionHash);
        Assert.Throws<InvalidOperationException>(() => archive.MergeSources(conflict));
        Assert.Equal(105m, archive.Values.Close);
    }

    [Fact]
    public void RevisionHashIsScaleCultureIndependentAndIncludesNullableNativeFields()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryBarRevision original = HistoryFixtures.Bar(series, HistoryFixtures.Origin);
        HistoryBarValues scaled = new(100.00m, 110.0m, 90.000m, 105.0m, 1.00m, 100.00m, 2, 0.400m, 40.00m);
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.Equal(original.RevisionHash, HistoryFixtures.Bar(series, HistoryFixtures.Origin, scaled).RevisionHash);
        }
        finally { CultureInfo.CurrentCulture = before; }
        HistoryBarRevision unknown = HistoryFixtures.Bar(series, HistoryFixtures.Origin, HistoryFixtures.Values(quote: null, trades: null, takerBase: null, takerQuote: null));
        HistoryBarRevision zero = HistoryFixtures.Bar(series, HistoryFixtures.Origin, HistoryFixtures.Values(quote: 0m, trades: 0, takerBase: 0m, takerQuote: 0m));
        Assert.NotEqual(unknown.RevisionHash, zero.RevisionHash);
        Assert.NotEqual(original.RevisionHash, HistoryFixtures.Bar(series, HistoryFixtures.Origin, HistoryFixtures.Values(trades: 3)).RevisionHash);
        Assert.NotEqual(original.RevisionHash, HistoryFixtures.Bar(series, HistoryFixtures.Origin, HistoryFixtures.Values(takerBase: 0.5m)).RevisionHash);
    }

    [Fact]
    public void ImmutableRevisionRoundTripKeepsRawUnitsClocksAndExactDecimals()
    {
        HistoryBarRevision original = HistoryFixtures.Bar(HistoryFixtures.Series(product: HistoryMarketProduct.Spot), HistoryFixtures.Origin,
            new(100.12345678901234567890123456m, 110m, 90m, 105m, 1m, null, null, null, null), unit: HistoryTimestampUnit.Microseconds);
        string json = CoreJsonSerializer.Serialize(original);
        HistoryBarRevision restored = CoreJsonSerializer.Deserialize<HistoryBarRevision>(json);
        Assert.Equal(original, restored);
        Assert.Equal(original.RevisionHash, restored.RevisionHash);
        Assert.Null(restored.Values.TradeCount);
        Assert.Null(restored.Sources[0].ObservedAt);
        Assert.Equal(HistoryTimestampUnit.Microseconds, restored.Sources[0].RawInterval.Unit);
        Assert.Throws<JsonException>(() => CoreJsonSerializer.Deserialize<HistoryBarRevision>(json.Replace("\"low\":90", "\"low\":120", StringComparison.Ordinal)));
    }

    [Fact]
    public void RetrievalDoesNotInventObservedAvailabilityAndOpenBarsCannotEnterRevision()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryBarRevision archive = HistoryFixtures.Bar(series, HistoryFixtures.Origin);
        Assert.Null(archive.AvailableAt(HistoryAvailabilityMode.Observed));
        Assert.Equal(HistoryFixtures.Origin.AddHours(1), archive.AvailableAt(HistoryAvailabilityMode.Modeled));
        HistoryBarRevision earlyReceipt = HistoryFixtures.Bar(series, HistoryFixtures.Origin, observedAt: HistoryFixtures.Origin.AddHours(1).AddTicks(-1));
        Assert.Equal(HistoryFixtures.Origin.AddHours(1).AddTicks(-1), earlyReceipt.Sources[0].ObservedAt);
        Assert.Equal(HistoryFixtures.Origin.AddHours(1), earlyReceipt.AvailableAt(HistoryAvailabilityMode.Observed));
        Assert.Throws<ArgumentException>(() => HistoryFixtures.Bar(series, HistoryFixtures.Origin, modeledDelay: -TimeSpan.FromTicks(1)));
        HistorySourceReceipt forming = new(HistorySourceKind.WebSocket, "forming", new(HistoryFixtures.Origin.ToUnixTimeMilliseconds(),
            HistoryFixtures.Origin.AddMinutes(30).ToUnixTimeMilliseconds() - 1, HistoryTimestampUnit.Milliseconds), HistoryFixtures.Origin.AddHours(1), null, null, "unknown");
        Assert.Throws<ArgumentException>(() => new HistoryBarRevision(new(series, HistoryFixtures.Origin), HistoryFixtures.Values(), new([forming]), null));
    }
}
