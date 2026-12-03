using System.Net;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class DesktopHistoryServiceTests
{
    [Theory]
    [InlineData("30m", 1440)]
    [InlineData("1h", 720)]
    public async Task InitialThirtyDaysHaveCompleteCoreWarmupAndNeverChangeAnalyticalDecisions(string timeframe, int expected)
    {
        using HistoryFixture fixture = new();
        await using var service = fixture.Service();
        DesktopFrame original = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: timeframe));
        DesktopFrame visual = await service.ReadAsync(original, TestContext.Current.CancellationToken);
        Assert.Equal(expected, visual.Candles.Count);
        Assert.Equal(0, visual.History!.MissingBars);
        Assert.Equal(600, visual.History.WarmupBars);
        Assert.All(visual.Overlays, point =>
        {
            Assert.NotNull(point.Features!.KemadMtr);
            Assert.NotNull(point.Features.AtrMtr);
            Assert.NotNull(point.ExitFeatures!.ObvHma22);
            Assert.NotNull(point.ExitFeatures.PlusDi60);
            Assert.NotEmpty(point.Donchian);
        });
        Assert.Same(original.Snapshot, visual.Snapshot);
        Assert.Same(original.View, visual.View);
        Assert.Equal(20, original.Candles.Count);
        Assert.InRange(fixture.Handler.LargestLimit, 1, 499);
        int requests = fixture.Handler.Requests;
        Assert.Same(visual, await service.ReadAsync(original, TestContext.Current.CancellationToken));
        Assert.Equal(requests, fixture.Handler.Requests);
    }

    [Fact]
    public async Task OlderPagesDeduplicateAndRepairAnInternalGapFromThePersistentCache()
    {
        using HistoryFixture fixture = new();
        fixture.Handler.Overlap = true;
        DesktopFrame source = DesktopFixtures.Frame();
        await using var service = fixture.Service();
        DesktopFrame first = await service.ReadAsync(source, TestContext.Current.CancellationToken);
        DesktopFrame older = await service.LoadOlderAsync(source, TestContext.Current.CancellationToken);
        Assert.True(older.Candles[0].OpenAt < first.Candles[0].OpenAt);
        Assert.Equal(first.Candles.Count + 499, older.Candles.Count);
        Assert.Equal(older.Candles.Count, older.Candles.Select(c => c.OpenAt).Distinct().Count());
        Assert.Equal(0, older.History!.MissingBars);
        Assert.False(older.History.Following);
        int requests = fixture.Handler.Requests;
        await using var reopened = fixture.Service();
        DesktopFrame restored = await reopened.ReadAsync(source, TestContext.Current.CancellationToken);
        Assert.Equal(first.Candles, restored.Candles);
        Assert.Equal(requests, fixture.Handler.Requests);
    }

    [Fact]
    public async Task MissingMiddleCandleIsFetchedWithoutReplacingAdjacentCachedValues()
    {
        using HistoryFixture fixture = new();
        long interval = 3_600_000;
        long end = fixture.Clock.GetUtcNow().ToUnixTimeMilliseconds() / interval * interval - interval;
        long start = end - 742 * interval;
        DesktopHistoryBar[] saved = Enumerable.Range(0, 743).Where(i => i != 350).Select(i =>
            new DesktopHistoryBar("BINANCE:USD-M-PERPETUAL", "BTCUSDT", "1h", "saved:" + i,
                start + i * interval, start + (i + 1) * interval, 100m, 102m, 98m, 101m, 9m, 900m, fixture.Clock.GetUtcNow())).ToArray();
        fixture.Cache.Put(saved, fixture.Clock.GetUtcNow(), TestContext.Current.CancellationToken);
        await using var service = fixture.Service(new(WarmupBars: 120, RequestSpacing: TimeSpan.Zero));
        DesktopFrame frame = await service.ReadAsync(DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "1h")), TestContext.Current.CancellationToken);
        Assert.Equal(0, frame.History!.MissingBars);
        Assert.Equal(720, frame.Candles.Count);
        Assert.Contains(frame.Candles, c => c.OpenAt.ToUnixTimeMilliseconds() == start + 350 * interval && c.Close != 101m);
        Assert.Contains(frame.Candles, c => c.EventId == "saved:349" && c.Close == 101m);
        Assert.Contains(frame.Candles, c => c.EventId == "saved:351" && c.Close == 101m);
    }

    [Fact]
    public async Task BoundedSlidingWindowCanContinuePagingOlderWithoutGrowingRam()
    {
        using HistoryFixture fixture = new();
        await using var service = fixture.Service(new(InitialDays: 1, WarmupBars: 120, MaximumVisibleBars: 500, RequestSpacing: TimeSpan.Zero));
        DesktopFrame source = DesktopFixtures.Frame();
        DesktopFrame first = await service.ReadAsync(source, TestContext.Current.CancellationToken);
        DesktopFrame older = await service.LoadOlderAsync(source, TestContext.Current.CancellationToken);
        DesktopFrame oldest = await service.LoadOlderAsync(source, TestContext.Current.CancellationToken);
        Assert.Equal(48, first.Candles.Count);
        Assert.Equal(500, older.Candles.Count);
        Assert.Equal(500, oldest.Candles.Count);
        Assert.True(oldest.Candles[0].OpenAt < older.Candles[0].OpenAt);
        Assert.True(oldest.Candles[^1].ClosedAt < first.Candles[^1].ClosedAt);
        DesktopFrame latest = await service.ReturnToLatestAsync(source, TestContext.Current.CancellationToken);
        Assert.Equal(first.Candles, latest.Candles);
        Assert.True(latest.History!.Following);
    }

    [Fact]
    public async Task WarmupAndOlderPagesNeverReadBeforeTheApprovedProfileSeed()
    {
        using HistoryFixture fixture = new();
        fixture.Clock.Advance(-TimeSpan.FromDays(29));
        await using var service = fixture.Service();
        DesktopFrame source = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "1h"));
        DesktopFrame recent = await service.ReadAsync(source, TestContext.Current.CancellationToken);
        Assert.Equal(720, recent.Candles.Count);
        Assert.Equal(24, recent.History!.WarmupBars);
        Assert.Contains("разрешённым seed", recent.History.Issue, StringComparison.Ordinal);
        Assert.Null(recent.Overlays[0].ExitFeatures!.PlusDi60);
        DesktopFrame older = await service.LoadOlderAsync(source, TestContext.Current.CancellationToken);
        Assert.Equal(DesktopFixtures.Origin, older.Candles[0].OpenAt);
        Assert.False(older.History!.CanLoadOlder);
        Assert.True(fixture.Handler.EarliestRequest >= DesktopFixtures.Origin.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(HttpStatusCode.UnavailableForLegalReasons)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task LegalBlocksAndRateLimitsDoNotHammerTheEndpointOrInventCandles(HttpStatusCode failure)
    {
        using HistoryFixture fixture = new();
        fixture.Handler.Failure = failure;
        await using var service = fixture.Service();
        DesktopFrame first = await service.ReadAsync(DesktopFixtures.Frame(), TestContext.Current.CancellationToken);
        DesktopFrame second = await service.ReadAsync(DesktopFixtures.Frame(), TestContext.Current.CancellationToken);
        Assert.Empty(first.Candles);
        Assert.Empty(second.Candles);
        Assert.True(second.History!.MissingBars > 0);
        Assert.NotNull(second.History.Issue);
        Assert.Equal(1, fixture.Handler.Requests);
    }

    [Fact]
    public async Task RequestBudgetLeavesExplicitUnknownGapsAndCancellationDoesNotContinueBackfill()
    {
        using HistoryFixture fixture = new();
        await using var service = fixture.Service(new(MaximumRequests: 1, RequestSpacing: TimeSpan.Zero));
        DesktopFrame partial = await service.ReadAsync(DesktopFixtures.Frame(), TestContext.Current.CancellationToken);
        Assert.Equal(1, fixture.Handler.Requests);
        Assert.True(partial.History!.MissingBars > 0);
        Assert.NotNull(partial.History.Issue);
        using CancellationTokenSource stop = new();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadOlderAsync(DesktopFixtures.Frame(), stop.Token));
        Assert.Equal(1, fixture.Handler.Requests);
    }
}
