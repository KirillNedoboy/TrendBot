using TradingBot.Core;
using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class HistoryAccessPolicyTests
{
    [Fact]
    public void NoGrantIsNotPermissionAndAdjacentGrantsCannotHideHoles()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddDays(3));
        HistoryAccessPolicy empty = new([], []);
        Assert.False(empty.IsAllowed(series, range));
        Assert.Throws<InvalidOperationException>(() => empty.RequireAllowed(series, range));
        HistoryAccessPolicy hole = new([new(series, new(range.StartUtc, range.StartUtc.AddDays(1))), new(series, new(range.StartUtc.AddDays(2), range.EndExclusiveUtc))], []);
        Assert.False(hole.IsAllowed(series, range));
        HistoryAccessPolicy contiguous = new([new(series, new(range.StartUtc.AddDays(1), range.EndExclusiveUtc)), new(series, new(range.StartUtc, range.StartUtc.AddDays(1)))], []);
        Assert.True(contiguous.IsAllowed(series, range));
        Assert.False(contiguous.IsAllowed(HistoryFixtures.Series(product: HistoryMarketProduct.Spot), range));
    }

    [Theory]
    [InlineData("1h", HistorySeriesKind.Native)]
    [InlineData("1d", HistorySeriesKind.Native)]
    [InlineData("1w", HistorySeriesKind.Derived)]
    [InlineData("1M", HistorySeriesKind.Derived)]
    public void ExclusionWinsAcrossBootstrapWarmupAggregationAndDatasetNames(string interval, HistorySeriesKind kind)
    {
        MarketSeriesKey series = HistoryFixtures.Series(interval, kind);
        HistoryTimeRange grant = new(new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        HistoryTimeRange protectedRange = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddDays(1));
        HistoryAccessPolicy policy = new([new(series, grant)], [new(series.Venue, series.Product, series.Instrument, protectedRange, "reserved-confirmation")]);
        Assert.False(policy.IsAllowed(series, protectedRange));
        Assert.True(policy.IsAllowed(series, new(protectedRange.EndExclusiveUtc, protectedRange.EndExclusiveUtc.AddDays(1))));
        Assert.False(policy.IsAllowed(series, new(protectedRange.StartUtc.AddTicks(-1), protectedRange.StartUtc.AddTicks(1))));
        HistoryTimeRange sliceRange = new(series.Interval.Floor(protectedRange.StartUtc), series.Interval.EndExclusive(series.Interval.Floor(protectedRange.StartUtc)));
        Assert.Throws<InvalidOperationException>(() => new HistorySlice(new string('b', 64), series, sliceRange,
            new(new(grant.EndExclusiveUtc), 1), HistoryAvailabilityMode.Modeled, [], policy));
    }

    [Fact]
    public void AuthorizingTargetDoesNotAuthorizeItsWarmupOrParentRead()
    {
        MarketSeriesKey source = HistoryFixtures.Series(), target = HistoryFixtures.Series("4h", HistorySeriesKind.Derived);
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        HistoryAccessPolicy targetOnly = HistoryFixtures.Policy(range, target);
        Assert.Throws<InvalidOperationException>(() => new HistorySlice(HistoryFixtures.DatasetId, source, range, new(new(range.EndExclusiveUtc), 4), HistoryAvailabilityMode.Modeled, [], targetOnly));
        HistoryAccessPolicy sourceOnly = HistoryFixtures.Policy(range, source);
        HistorySlice slice = new(HistoryFixtures.DatasetId, source, range, new(new(range.EndExclusiveUtc), 4), HistoryAvailabilityMode.Modeled, [], sourceOnly);
        Assert.Throws<InvalidOperationException>(() => HistoryAggregation.Aggregate(slice, target, range.StartUtc));
        Assert.False(sourceOnly.IsAllowed(source, new(range.StartUtc.AddHours(-1), range.EndExclusiveUtc)));
    }

    [Fact]
    public void PolicySnapshotsInputsAndCanonicalizesGrantOrderWithoutChangingDecisions()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(4));
        List<HistoryAccessGrant> grants = [new(series, range)];
        List<HistoryAccessExclusion> exclusions = [];
        HistoryAccessPolicy original = new(grants, exclusions);
        grants.Clear(); exclusions.Add(new(series.Venue, series.Product, series.Instrument, range, "later-change"));
        Assert.True(original.IsAllowed(series, range));
        Assert.Equal(original.Identity, new HistoryAccessPolicy([new(series, range), new(series, range)], []).Identity);
        Assert.False(new HistoryAccessPolicy([], []).IsAllowed(series, range));
    }

    [Fact]
    public void DeniedRangeDoesNotEnumerateForbiddenInputs()
    {
        MarketSeriesKey series = HistoryFixtures.Series();
        HistoryTimeRange range = new(HistoryFixtures.Origin, HistoryFixtures.Origin.AddHours(1));
        bool enumerated = false;
        Assert.Throws<InvalidOperationException>(() => new HistorySlice(HistoryFixtures.DatasetId,
            series, range, new(new(range.EndExclusiveUtc), 1), HistoryAvailabilityMode.Modeled,
            ForbiddenRows(), new([], [])));
        Assert.False(enumerated);
        Assert.Throws<ArgumentException>(() => new HistoryAccessPolicy([null!], []));
        Assert.Throws<ArgumentException>(() => new HistoryAccessPolicy([], [null!]));

        IEnumerable<HistoryBarObservation> ForbiddenRows()
        {
            enumerated = true;
            yield return new(HistoryFixtures.Bar(series, range.StartUtc), 1);
        }
    }
}
