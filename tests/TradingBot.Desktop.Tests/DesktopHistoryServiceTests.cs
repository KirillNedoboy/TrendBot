using System.Globalization;
using System.Net;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Exchange.Binance;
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

    [Fact]
    public async Task ThirtyMinuteChartStillLoadsFullHistoryWhenOnlyOneHourProfileIsConfigured()
    {
        using HistoryFixture fixture = new();
        File.WriteAllText(Path.Combine(fixture.Root, "signal-only.experimental-local.example.json"), JsonSerializer.Serialize(new
        {
            profile = JsonSerializer.Deserialize<JsonElement>(CoreJsonSerializer.Serialize(DesktopFixtures.Profile("1h"))),
            additionalProfiles = Array.Empty<object>()
        }));
        await using var service = fixture.Service();
        DesktopFrame original = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "30m"));
        DesktopFrame visual = await service.ReadAsync(original, TestContext.Current.CancellationToken);
        Assert.Equal(1440, visual.Candles.Count);
        Assert.Equal(0, visual.History!.MissingBars);
        Assert.Equal(600, visual.History.WarmupBars);
        Assert.NotNull(visual.Overlays[^1].Features!.KemadMtr);
        Assert.NotEmpty(visual.Overlays[^1].Donchian);
    }

    [Theory]
    [InlineData("4h", 180, true)]
    [InlineData("1d", 30, false)]
    public async Task HigherTimeframeMarketChartsLoadCleanlyForAllInstruments(string timeframe, int expectedBars, bool expectsDonchian)
    {
        using HistoryFixture fixture = new();
        await using var service = fixture.Service();
        DesktopFrame visual = await service.ReadAsync(
            DesktopFixtures.Frame(DesktopFixtures.Selection("ETHUSDT", timeframe)), TestContext.Current.CancellationToken);
        Assert.Equal(expectedBars, visual.Candles.Count);
        Assert.Equal(0, visual.History!.MissingBars);
        if (expectsDonchian) Assert.NotEmpty(visual.Overlays[^1].Donchian);
        else Assert.Empty(visual.Overlays[^1].Donchian);
    }

    [Fact]
    public async Task LocalOkxWorkspaceLoadsCompleteThirtyMinuteHistoryEvenWhenBinanceReturns451()
    {
        using HistoryFixture fixture = new();
        fixture.Handler.Failure = HttpStatusCode.UnavailableForLegalReasons;
        string localWorkspace = DesktopPaths.Workspace(fixture.Root, DesktopScope.Local);
        string localState = DesktopPaths.StateDirectory(fixture.Root, DesktopScope.Local);
        Directory.CreateDirectory(localState);
        File.WriteAllText(Path.Combine(localWorkspace, "signal-only.experimental-local.example.json"), JsonSerializer.Serialize(new
        {
            profile = JsonSerializer.Deserialize<JsonElement>(CoreJsonSerializer.Serialize(DesktopFixtures.Profile("1h"))),
            additionalProfiles = Array.Empty<object>()
        }));
        File.WriteAllText(Path.Combine(localState, "launch.json"), """{"marketData":"okx"}""");

        using OkxFixtureHandler okxHandler = new();
        using HttpClient okxHttp = new(okxHandler);
        OkxDesktopKlineClient okx = new(okxHttp, fixture.Clock, new Uri("https://okx.fixture.test"));
        await using DesktopHistoryService service = new(fixture.Root, fixture.Cache,
            new BinancePublicRestClient(fixture.Http, new BinanceRestOptions(new Uri("https://fixture.test")), fixture.Clock),
            fixture.Clock, new(InitialDays: 2, WarmupBars: 120, RequestSpacing: TimeSpan.Zero), okx);

        DesktopFrame local = await service.ReadAsync(
            DesktopFixtures.Frame(new("BTCUSDT", "30m", DesktopScope.Local)), TestContext.Current.CancellationToken);
        Assert.Equal(96, local.Candles.Count);
        Assert.Equal(0, local.History!.MissingBars);
        Assert.Equal(120, local.History.WarmupBars);
        Assert.True(okxHandler.Requests > 0);
        Assert.Equal(0, fixture.Handler.Requests);
        Assert.Empty(fixture.Cache.Read(DesktopHistoryService.Venue, "BTCUSDT", "30m", 0, long.MaxValue,
            fixture.Clock.GetUtcNow(), TestContext.Current.CancellationToken));

        DesktopFrame experiment = await service.ReadAsync(
            DesktopFixtures.Frame(new("BTCUSDT", "30m", DesktopScope.Experiment)), TestContext.Current.CancellationToken);
        Assert.Empty(experiment.Candles);
        Assert.True(experiment.History!.MissingBars > 0);
        Assert.Equal(1, fixture.Handler.Requests);
    }

    private sealed class OkxFixtureHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            Dictionary<string, string> query = request.RequestUri!.Query.TrimStart('?').Split('&')
                .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            long interval = query["bar"] == "30m" ? 1_800_000L : 3_600_000L;
            int limit = int.Parse(query["limit"], CultureInfo.InvariantCulture);
            long after = long.Parse(query["after"], CultureInfo.InvariantCulture);
            long latest = (after - 1L) / interval * interval;
            List<string[]> rows = [];
            for (int i = 0; i < limit; i++)
            {
                long open = latest - i * interval;
                if (open < 0) break;
                decimal price = 100m + open / interval % 37 / 10m;
                rows.Add([
                    open.ToString(CultureInfo.InvariantCulture),
                    price.ToString(CultureInfo.InvariantCulture),
                    (price + 2m).ToString(CultureInfo.InvariantCulture),
                    (price - 2m).ToString(CultureInfo.InvariantCulture),
                    (price + .5m).ToString(CultureInfo.InvariantCulture),
                    "102.5",
                    "10.25",
                    (price * 10.25m).ToString(CultureInfo.InvariantCulture),
                    "1"
                ]);
            }
            string json = JsonSerializer.Serialize(new { code = "0", msg = "", data = rows });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
