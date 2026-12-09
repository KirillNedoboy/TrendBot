using TradingBot.Core.History;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class HistoryWorkspaceTests
{
    private static readonly DateTimeOffset First = new(2017, 8, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Last = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] NativeIntervals = ["1h", "1d"];

    [Fact]
    public async Task AllSynchronizesTheSelectedTimeframeWithItsExplicitCalendarOverview()
    {
        Source source = new(); using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.Spot, "1h", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        await model.RangeAsync("All", TestContext.Current.CancellationToken);
        Assert.Equal("1M", model.Series.Interval.Code); Assert.Equal(HistorySeriesKind.Derived, model.Series.SeriesKind);
        Assert.Equal("1M", model.RequestedInterval); Assert.Equal(112, model.Bars.Length);
        Assert.True(source.Requests[^1].MaximumBars <= 512);
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.UsdMPerpetual, "1d", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        Assert.Equal(HistoryMarketProduct.UsdMPerpetual, model.Series.Product); Assert.Equal(HistorySeriesKind.Native, model.Series.SeriesKind);
        Assert.Equal("1d", model.Series.Interval.Code);
    }

    [Fact]
    public async Task CalendarOverviewDistinguishesTheLoadingClearFromItsCompletedFrame()
    {
        Source source = new() { BlockRequest = 2 };
        using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.LatestAsync(TestContext.Current.CancellationToken);
        List<(bool Loading, int Bars, string Interval)> frames = [];
        model.ChartChanged += _ => frames.Add((model.Busy, model.Bars.Length, model.Series.Interval.Code));
        Task overview = model.RangeAsync("All", TestContext.Current.CancellationToken);
        await source.Blocked.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal((true, 0, "1M"), Assert.Single(frames));
        source.Release.TrySetResult();
        await overview;
        Assert.Equal(new[] { (true, 0, "1M"), (false, 112, "1M") }, frames);
        Assert.True(model.Ready);
    }

    [Fact]
    public async Task OlderPagesKeepUtcIdentitiesAndBoundMemoryBeyond720WithoutDuplicates()
    {
        Source source = new(); using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.LatestAsync(TestContext.Current.CancellationToken);
        DateTimeOffset anchor = model.Bars[0].OpenUtc;
        await model.OlderAsync(TestContext.Current.CancellationToken);
        Assert.Contains(model.Bars, b => b.OpenUtc == anchor);
        Assert.Equal(512, model.Bars.Length);
        for (int i = 0; i < 6; i++) await model.OlderAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1024, model.Bars.Length); Assert.Equal(1024, model.Bars.Select(b => b.OpenUtc).Distinct().Count());
        Assert.True(model.VisibleRange!.StartUtc < anchor);
    }

    [Fact]
    public async Task SelectionCancelsOldReadAndLateResultCannotReplaceNewProduct()
    {
        Source source = new() { BlockFirst = true }; using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        Task old = model.SelectAsync("BTCUSDT", HistoryMarketProduct.Spot, "1h", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        await source.Blocked.Task.WaitAsync(TestContext.Current.CancellationToken);
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.UsdMPerpetual, "1h", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        HistoryReadBar[] accepted = model.Bars;
        source.Release.TrySetResult(); await old;
        Assert.Same(accepted, model.Bars); Assert.Equal(HistoryMarketProduct.UsdMPerpetual, model.Series.Product);
        Assert.True(source.FirstToken.IsCancellationRequested); Assert.False(model.Busy);
    }

    [Fact]
    public async Task SeekRewindStepAndPauseExposeOnlyTheCommittedCausalPrefix()
    {
        Source source = new(); using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.LatestAsync(TestContext.Current.CancellationToken);
        DateTimeOffset target = Last.AddDays(-10);
        await model.SeekAsync(target, TestContext.Current.CancellationToken);
        Assert.Equal(HistoryReplayState.Paused, model.ReplayState);
        Assert.All(model.Bars, b => Assert.True(b.EndExclusiveUtc <= target && b.AvailableAt <= target));
        await model.StepAsync(backwards: true, TestContext.Current.CancellationToken);
        Assert.Equal(target.AddHours(-1), model.CutUtc);
        Assert.All(model.Bars, b => Assert.True(b.EndExclusiveUtc <= model.CutUtc));
        await model.StepAsync(token: TestContext.Current.CancellationToken); Assert.Equal(target, model.CutUtc);
        Task playback = model.PlayAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        model.Pause(); await playback;
        Assert.Equal(HistoryReplayState.Paused, model.ReplayState);
        DateTimeOffset paused = model.CutUtc;
        Assert.All(model.Bars, b => Assert.True(b.EndExclusiveUtc <= paused));
    }
    [Fact]
    public async Task RepeatedReplayCutProjectsTheSameCausalBarsAndEvidence()
    {
        using HistoryWorkspaceViewModel model = new(new Source(), [Catalog()]);
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.Spot, "1h", HistoryAvailabilityMode.Modeled,
            TestContext.Current.CancellationToken);
        await model.SeekAsync(Last.AddDays(-20), TestContext.Current.CancellationToken);
        DateTimeOffset cut = model.CutUtc;

        HistoryChartData first = HistoryChartProjection.Project(model.Bars, model.Series, cut, DesktopFixtures.Profile("1h"));
        HistoryChartData second = HistoryChartProjection.Project(model.Bars, model.Series, cut, DesktopFixtures.Profile("1h"));

        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(first), System.Text.Json.JsonSerializer.Serialize(second));
        Assert.All(first.Bars, bar => Assert.True(bar.Timestamp < cut.ToUnixTimeMilliseconds()));
        Assert.All(first.Overlays, overlay =>
        {
            Assert.True(overlay.Start <= cut.ToUnixTimeMilliseconds());
            Assert.True(overlay.End <= cut.ToUnixTimeMilliseconds());
        });
        Assert.DoesNotContain(first.Overlays, overlay => overlay.Layer == "signal");
    }


    [Fact]
    public async Task PauseDuringAnInFlightFrameFinishesThatCutWithoutAdvancingOrLeavingAnEmptyChart()
    {
        Source source = new() { BlockRequest = 3 }; using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.LatestAsync(TestContext.Current.CancellationToken);
        DateTimeOffset initial = Last.AddDays(-20);
        await model.SeekAsync(initial, TestContext.Current.CancellationToken);
        Task playback = model.PlayAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        await source.Blocked.Task.WaitAsync(TestContext.Current.CancellationToken);
        model.Pause();
        DateTimeOffset paused = model.CutUtc;
        Assert.Equal(HistoryReplayState.Paused, model.ReplayState);
        Assert.False(source.FirstToken.IsCancellationRequested);
        source.Release.TrySetResult(); await playback;
        Assert.Equal(initial.AddHours(1), paused); Assert.Equal(paused, model.CutUtc);
        Assert.Equal(paused, model.Bars[^1].EndExclusiveUtc);
        Assert.All(model.Bars, b => Assert.True(b.EndExclusiveUtc <= paused && b.AvailableAt <= paused));
        Assert.False(model.Busy); Assert.Equal(3, source.Requests.Count);
    }

    [Fact]
    public async Task NonCausalChildResponseIsRejectedAndRewindClearsPreviouslyVisibleFuture()
    {
        Source source = new(); using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.LatestAsync(TestContext.Current.CancellationToken);
        source.ReturnFuture = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => model.SeekAsync(Last.AddDays(-20), TestContext.Current.CancellationToken));
        Assert.Empty(model.Bars); Assert.False(model.Busy);
    }

    [Fact]
    public async Task ReturningAfterAnInterruptedSeekKeepsTheCutAndRejectsLateHiddenResults()
    {
        Source source = new() { BlockRequest = 2 }; using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.Spot, "1h", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        DateTimeOffset cut = Last.AddDays(-20);
        Task interrupted = model.SeekAsync(cut, TestContext.Current.CancellationToken);
        await source.Blocked.Task.WaitAsync(TestContext.Current.CancellationToken);
        model.Suspend();
        Assert.True(source.FirstToken.IsCancellationRequested); Assert.False(model.Busy);
        Assert.Equal(cut, model.CutUtc); Assert.Empty(model.Bars);
        await model.ReloadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(cut, model.Bars[^1].EndExclusiveUtc);
        Assert.All(model.Bars, bar => Assert.True(bar.EndExclusiveUtc <= cut && bar.AvailableAt <= cut));
        HistoryReadBar[] accepted = model.Bars;
        source.Release.TrySetResult(); await interrupted;
        Assert.Same(accepted, model.Bars); Assert.Equal(HistoryReplayState.Paused, model.ReplayState);
    }

    [Fact]
    public async Task LeavingTheWorkspacePausesPlaybackWithoutReturningToTheMarketTail()
    {
        Source source = new(); using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.Spot, "1h", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        await model.SeekAsync(Last.AddDays(-20), TestContext.Current.CancellationToken);
        Task playback = model.PlayAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        model.Suspend();
        DateTimeOffset paused = model.CutUtc; HistoryReadBar[] saved = model.Bars;
        await playback;
        Assert.Equal(HistoryReplayState.Paused, model.ReplayState); Assert.Equal(paused, model.CutUtc);
        Assert.True(paused < Last); Assert.Same(saved, model.Bars);
        Assert.All(model.Bars, bar => Assert.True(bar.EndExclusiveUtc <= paused));
    }

    [Fact]
    public async Task FirstDateNewerPagesAndTimeframeSwitchKeepTheHistoricalAnchor()
    {
        Source source = new(); using HistoryWorkspaceViewModel model = new(source, [Catalog()]);
        await model.LatestAsync(TestContext.Current.CancellationToken);
        await model.FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal(First, model.Bars[0].OpenUtc);
        DateTimeOffset next = model.Bars[^1].EndExclusiveUtc;
        await model.NewerAsync(TestContext.Current.CancellationToken);
        Assert.Equal(next, model.Bars[0].OpenUtc);
        DateTimeOffset anchor = model.VisibleRange!.EndExclusiveUtc;
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.Spot, "4h", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        Assert.Equal(new BarInterval("4h").Floor(anchor), model.VisibleRange!.EndExclusiveUtc);
        Assert.Equal("4h", model.RequestedInterval);
        await model.SeekAsync(Last.AddDays(-20), TestContext.Current.CancellationToken);
        DateTimeOffset cut = model.CutUtc;
        await model.SelectAsync("BTCUSDT", HistoryMarketProduct.Spot, "1h", HistoryAvailabilityMode.Modeled, TestContext.Current.CancellationToken);
        Assert.Equal(cut, model.CutUtc); Assert.Equal(HistoryReplayState.Paused, model.ReplayState);
        Assert.All(model.Bars, b => Assert.True(b.EndExclusiveUtc <= cut && b.AvailableAt <= cut));
    }

    private sealed class Source : IHistoryQueryClient
    {
        internal List<HistoryReadRequest> Requests { get; } = [];
        internal bool BlockFirst { get; init; }
        internal int? BlockRequest { get; init; }
        internal bool ReturnFuture { get; set; }
        internal CancellationToken FirstToken { get; private set; }
        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<HistoryReadResponse> QueryAsync(string catalogPath, HistoryReadRequest request, CancellationToken token)
        {
            Requests.Add(request);
            if (BlockFirst && Requests.Count == 1 || Requests.Count == BlockRequest) { FirstToken = token; Blocked.TrySetResult(); await Release.Task; }
            List<HistoryReadBar> bars = [];
            for (DateTimeOffset open = request.Range.StartUtc; open < request.Range.EndExclusiveUtc && bars.Count < request.MaximumBars;
                open = request.Series.Interval.EndExclusive(open))
            {
                DateTimeOffset end = request.Series.Interval.EndExclusive(open);
                bars.Add(new(open, end, new(100, 120, 90, 105, 2, 210, 7, 1, 105), end, new string('a', 64), null));
            }
            if (ReturnFuture) bars.Add(new(request.AsOfUtc, request.AsOfUtc.AddHours(1), new(100, 120, 90, 105, 2, 210, 7, 1, 105),
                request.AsOfUtc.AddHours(1), new string('b', 64), null));
            return new("history-read-v1", request.ExpectedCatalogId!, new string('c', 64), request.Series, request.Range, request.AsOfUtc,
                request.AvailabilityMode, "immutable-pinned/" + request.AvailabilityMode, bars.ToArray(), null, [], []);
        }
    }
    private static HistoryLibraryCatalog Catalog()
    {
        HistoryLibrarySeries[] series = (from product in new[] { HistoryMarketProduct.Spot, HistoryMarketProduct.UsdMPerpetual }
                                         from code in NativeIntervals
                                         select new HistoryLibrarySeries(new("BINANCE", product, "BTCUSDT", new(code), HistorySeriesKind.Native,
                                             BarInterval.CalendarVersion), First, new string('a', 64), Last, 100000, 99999, new string('b', 64),
                                             HistoryCoverageState.Partial, [])).ToArray();
        return new("history-library-v1", new string('c', 64), Path.Combine(Path.GetTempPath(), "synthetic-history"),
            Path.GetTempPath(), 8 * 1024 * 1024, 0, Last, [], [], series, "Partial", []);
    }
}
