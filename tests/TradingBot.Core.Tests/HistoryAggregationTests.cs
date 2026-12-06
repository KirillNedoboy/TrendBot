using TradingBot.Core;
using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class HistoryAggregationTests
{
    [Fact]
    public void HourlyAggregationPreservesOhlcvFieldsLineageAndDelayedAvailability()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        HistoryBarValues[] values = [new(100m, 110m, 90m, 101m, 0.1m, 10.1m, 2, 0.05m, 5m),
            new(101m, 120m, 95m, 111m, 0.2m, 20.2m, 3, 0.1m, 10m),
            new(111m, 115m, 80m, 90m, 0.3m, 30.3m, 4, 0.15m, 15m),
            new(90m, 105m, 85m, 99m, 0.4m, 40.4m, 5, 0.2m, 20m)];
        HistoryBarObservation[] rows = values.Select((v, i) => new HistoryBarObservation(HistoryFixtures.Bar(source, range.StartUtc.AddHours(i), v,
            modeledDelay: i == 1 ? TimeSpan.FromHours(3) : null), i + 1)).ToArray();
        HistorySlice slice = HistoryFixtures.Slice(source, target, range, rows.Reverse());
        HistoryBarRevision bar = Assert.IsType<HistoryBarRevision>(HistoryAggregation.Aggregate(slice, target, range.StartUtc).Bar);
        Assert.Equal(new HistoryBarValues(100m, 120m, 80m, 99m, 1m, 101m, 14, 0.5m, 50m), bar.Values);
        Assert.Equal(range.EndExclusiveUtc.AddHours(1), bar.AvailableAt(HistoryAvailabilityMode.Modeled));
        Assert.Null(bar.AvailableAt(HistoryAvailabilityMode.Observed));
        Assert.Equal(rows.Select(static r => r.Revision.RevisionHash), bar.Derivation!.Parents.Select(static r => r.RevisionHash));
        Assert.Equal(HistoryFixtures.DatasetId, bar.Derivation.ParentDatasetId);
        Assert.False(bar.PartialListingPeriod);
        Assert.Equal(bar, CoreJsonSerializer.Deserialize<HistoryBarRevision>(CoreJsonSerializer.Serialize(bar)));
        HistoryBarRevision ordered = Assert.IsType<HistoryBarRevision>(HistoryAggregation.Aggregate(HistoryFixtures.Slice(source, target, range, rows), target, range.StartUtc).Bar);
        Assert.Equal(bar.RevisionHash, ordered.RevisionHash);
    }

    [Fact]
    public void MissingChildDoesNotGenerateSyntheticAggregateOrZeroVolumes()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        HistoryBarObservation[] rows = [new(HistoryFixtures.Bar(source, range.StartUtc), 1), new(HistoryFixtures.Bar(source, range.StartUtc.AddHours(2)), 2), new(HistoryFixtures.Bar(source, range.StartUtc.AddHours(3)), 3)];
        HistoryAggregationResult result = HistoryAggregation.Aggregate(HistoryFixtures.Slice(source, target, range, rows), target, range.StartUtc);
        Assert.Null(result.Bar);
        Assert.Equal(HistoryCoverageState.Partial, result.ParentCoverage.State);
        Assert.Equal(new HistoryTimeRange(range.StartUtc.AddHours(1), range.StartUtc.AddHours(2)), Assert.Single(result.ParentCoverage.Issues).Range);
        Assert.Null(HistoryAggregation.Aggregate(HistoryFixtures.Slice(source, target, range, []), target, range.StartUtc).Bar);
    }

    [Theory]
    [InlineData("1w", 2024, 12, 30, 48)]
    [InlineData("1M", 2024, 2, 1, 24)]
    public void ProvenPartialFirstCalendarPeriodKeepsItsOwnQualityFlag(string interval, int year, int month, int day, int absentHours)
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series(interval, HistorySeriesKind.Derived);
        DateTimeOffset open = new(year, month, day, 0, 0, 0, TimeSpan.Zero);
        HistoryTimeRange range = new(open, target.Interval.EndExclusive(open));
        DateTimeOffset first = open.AddHours(absentHours);
        HistoryListingEvidence listing = new(source, first, "synthetic-first-candle");
        HistoryBarObservation[] rows = Enumerable.Range(0, (int)(range.EndExclusiveUtc - first).TotalHours)
            .Select(i => new HistoryBarObservation(HistoryFixtures.Bar(source, first.AddHours(i)), i + 1)).ToArray();
        HistoryBarRevision bar = Assert.IsType<HistoryBarRevision>(HistoryAggregation.Aggregate(HistoryFixtures.Slice(source, target, range, rows, listing), target, open).Bar);
        Assert.True(bar.PartialListingPeriod);
        Assert.Equal(first, bar.Derivation!.Parents[0].OpenUtc);
        Assert.Equal(rows.Length, bar.Values.Volume);
        Assert.Equal(range.EndExclusiveUtc, bar.AvailableAt(HistoryAvailabilityMode.Modeled));
        Assert.Null(HistoryAggregation.Aggregate(HistoryFixtures.Slice(source, target, range, rows), target, open).Bar);
    }

    [Fact]
    public void UnknownOptionalFieldPropagatesInsteadOfBecomingZero()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        HistoryBarObservation[] rows = Enumerable.Range(0, 4).Select(i => new HistoryBarObservation(HistoryFixtures.Bar(source, range.StartUtc.AddHours(i),
            i == 1 ? HistoryFixtures.Values(quote: null, trades: null, takerBase: null, takerQuote: null) : null), i + 1)).ToArray();
        HistoryBarRevision bar = Assert.IsType<HistoryBarRevision>(HistoryAggregation.Aggregate(HistoryFixtures.Slice(source, target, range, rows), target, range.StartUtc).Bar);
        Assert.Equal(4m, bar.Values.Volume);
        Assert.Null(bar.Values.QuoteVolume); Assert.Null(bar.Values.TradeCount);
        Assert.Null(bar.Values.TakerBuyBaseVolume); Assert.Null(bar.Values.TakerBuyQuoteVolume);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NumericOverflowFailsRatherThanPublishingWrappedAggregate(bool volumeOverflow)
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        HistoryBarValues huge = HistoryFixtures.Values(volume: volumeOverflow ? decimal.MaxValue : 1m, trades: volumeOverflow ? 1 : long.MaxValue);
        HistoryBarObservation[] rows = Enumerable.Range(0, 4).Select(i => new HistoryBarObservation(HistoryFixtures.Bar(source, range.StartUtc.AddHours(i), huge), i + 1)).ToArray();
        HistorySlice slice = HistoryFixtures.Slice(source, target, range, rows);
        Assert.Throws<OverflowException>(() => HistoryAggregation.Aggregate(slice, target, range.StartUtc));
    }

    [Fact]
    public void TargetCloseAndParentClockAreBothRequiredAndMarketsNeverMix()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        HistoryBarObservation[] rows = Enumerable.Range(0, 4).Select(i => new HistoryBarObservation(HistoryFixtures.Bar(source, range.StartUtc.AddHours(i)), i + 1)).ToArray();
        HistorySlice early = HistoryFixtures.Slice(source, target, range, rows, asOf: range.EndExclusiveUtc.AddTicks(-1));
        Assert.Null(HistoryAggregation.Aggregate(early, target, range.StartUtc).Bar);
        HistorySlice boundary = HistoryFixtures.Slice(source, target, range, rows, asOf: range.EndExclusiveUtc);
        Assert.NotNull(HistoryAggregation.Aggregate(boundary, target, range.StartUtc).Bar);
        MarketSeriesKey spotTarget = HistoryFixtures.Series("4h", HistorySeriesKind.Derived, HistoryMarketProduct.Spot);
        HistorySlice mixed = new(HistoryFixtures.DatasetId, source, range, boundary.Cut, boundary.AvailabilityMode, rows, HistoryFixtures.Policy(range, source, spotTarget));
        Assert.Throws<ArgumentException>(() => HistoryAggregation.Aggregate(mixed, spotTarget, range.StartUtc));
    }

    [Fact]
    public void FullLeapDayRetainsKnownZeroVolumeAndTradeCount()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("1d", HistorySeriesKind.Derived);
        DateTimeOffset open = new(2024, 2, 29, 0, 0, 0, TimeSpan.Zero);
        HistoryTimeRange range = new(open, open.AddDays(1));
        HistoryBarValues zero = HistoryFixtures.Values(volume: 0m, quote: 0m, trades: 0, takerBase: 0m, takerQuote: 0m);
        HistoryBarObservation[] rows = Enumerable.Range(0, 24)
            .Select(i => new HistoryBarObservation(HistoryFixtures.Bar(source, open.AddHours(i), zero), i + 1)).ToArray();
        HistoryBarRevision bar = Assert.IsType<HistoryBarRevision>(HistoryAggregation.Aggregate(
            HistoryFixtures.Slice(source, target, range, rows), target, open).Bar);
        Assert.Equal(0m, bar.Values.Volume);
        Assert.Equal(0m, bar.Values.QuoteVolume);
        Assert.Equal(0L, bar.Values.TradeCount);
        Assert.Equal(new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero), bar.EndExclusiveUtc);
        Assert.Equal(24, bar.Derivation!.Parents.Count);
    }

    [Fact]
    public void DerivationCannotForgeMissingPrefixOrReuseDatasetSequence()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        DateTimeOffset open = HistoryFixtures.Origin;
        HistoryParentRevision[] parents = Enumerable.Range(1, 3).Select(i =>
            new HistoryParentRevision(open.AddHours(i), new string('b', 64), i, open.AddHours(i + 1))).ToArray();
        HistoryDerivation incomplete = new(HistoryFixtures.DatasetId, source, new(parents),
            HistoryAggregation.Version, HistoryAvailabilityMode.Modeled, null);
        Assert.Throws<ArgumentException>(() => new HistoryBarRevision(new(target, open),
            HistoryFixtures.Values(), new([]), incomplete));
        HistoryParentRevision duplicateSequence = new(parents[1].OpenUtc, parents[1].RevisionHash,
            parents[0].StableSequence, parents[1].AvailableAt);
        Assert.Throws<ArgumentException>(() => new HistoryDerivation(HistoryFixtures.DatasetId, source,
            new([parents[0], duplicateSequence, parents[2]]), HistoryAggregation.Version, HistoryAvailabilityMode.Modeled, null));
    }
}
