using TradingBot.Core;
using TradingBot.Desktop.Controls;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class TradingViewChartTests
{
    [Fact]
    public void AggregateBuildsFourHourAndDailyOhlcvBuckets()
    {
        DateTimeOffset start = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        ChartCandle[] hourly = Enumerable.Range(0, 24)
            .Select(i => new ChartCandle(
                start.AddHours(i),
                start.AddHours(i + 1),
                Open: 100m + i,
                High: 105m + i,
                Low: 95m + i,
                Close: 102m + i,
                Volume: 10m + i))
            .ToArray();

        IReadOnlyList<ChartCandle> fourHour = LocalCandleStore.Aggregate(hourly, TimeSpan.FromHours(4));
        Assert.Equal(6, fourHour.Count);
        Assert.Equal(100m, fourHour[0].Open);
        Assert.Equal(108m, fourHour[0].High);
        Assert.Equal(95m, fourHour[0].Low);
        Assert.Equal(105m, fourHour[0].Close);
        Assert.Equal(46m, fourHour[0].Volume);

        IReadOnlyList<ChartCandle> daily = LocalCandleStore.Aggregate(hourly, TimeSpan.FromDays(1));
        ChartCandle day = Assert.Single(daily);
        Assert.Equal(100m, day.Open);
        Assert.Equal(128m, day.High);
        Assert.Equal(95m, day.Low);
        Assert.Equal(125m, day.Close);
        Assert.Equal(hourly.Sum(static c => c.Volume), day.Volume);
    }

    [Fact]
    public async Task LocalCandleStoreReturnsEmptyGracefullyWhenDatabaseMissing()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "trendbot-chart-missing-" + Guid.NewGuid().ToString("N"));
        try
        {
            using LocalCandleStore store = new(tempRoot);
            IReadOnlyList<ChartCandle> candles = await store.ReadCandlesAsync(
                DesktopScope.Local, "BTCUSDT", "1h", null, TestContext.Current.CancellationToken);
            Assert.Empty(candles);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void TradingViewChartLayoutCentersSignalAndIncludesOverlayLevels()
    {
        DateTimeOffset start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        ChartCandle[] candles = Enumerable.Range(0, 200)
            .Select(i => new ChartCandle(start.AddHours(i), start.AddHours(i + 1), 100m, 102m, 98m, 101m, 50m))
            .ToArray();

        ChartViewport vp = TradingViewChartLayout.AutoFit(candles.Length, focusIndex: 120, exitIndex: 140);
        Assert.InRange(120, vp.StartIndex, vp.StartIndex + vp.VisibleCount - 1);
        Assert.InRange(140, vp.StartIndex, vp.StartIndex + vp.VisibleCount - 1);

        ChartSignalOverlay overlay = new(
            "sig-1", "SOLUSDT", "1h", "Donchian", "Long", "Active",
            start.AddHours(120), start.AddHours(120), 100m, 100m,
            InitialStop: 90m, CurrentStop: 94m, Tp1: 120m, Tp2: 135m,
            ExitUtc: null, ExitPrice: null, NetPercent: null,
            PolicyLabel: "fixed-target", StatusText: "Active",
            StopSteps: [new(start.AddHours(120), 90m), new(start.AddHours(125), 94m)]);

        ChartPriceRange range = TradingViewChartLayout.ComputePriceRange(candles, vp, overlay);
        Assert.True(range.MinPrice < 90m);
        Assert.True(range.MaxPrice > 135m);

        Assert.Equal("65432.1", TradingViewChartLayout.FormatPrice(65432.12m));
        Assert.Equal("12.35", TradingViewChartLayout.FormatPrice(12.345m));
        Assert.Equal("0.1235", TradingViewChartLayout.FormatPrice(0.12345m));
        Assert.Equal("0.04832", TradingViewChartLayout.FormatPrice(0.048321m));
    }

    [Fact]
    public void HasMovedStopIgnoresDuplicateInitialStopsAndDetectsRealTrailing()
    {
        DateTimeOffset dec = new(2026, 12, 27, 3, 0, 0, TimeSpan.Zero);
        ChartSignalOverlay flat = new(
            "s-flat", "SOLUSDT", "1h", "Donchian", "Short", "Active",
            dec, dec, 59.51m, 59.52m, InitialStop: 60.44m, CurrentStop: 60.44m, Tp1: 57.88m, Tp2: null,
            ExitUtc: null, ExitPrice: null, NetPercent: null, PolicyLabel: "fixed-target", StatusText: "Active",
            StopSteps: [new(dec, 60.44m), new(dec.AddHours(1), 60.44m), new(dec.AddHours(2), 60.44m)]);
        Assert.False(TradingViewChartLayout.HasMovedStop(flat));

        ChartSignalOverlay trailed = flat with
        {
            CurrentStop = 60.10m,
            StopSteps = [new(dec, 60.44m), new(dec.AddHours(2), 60.10m)]
        };
        Assert.True(TradingViewChartLayout.HasMovedStop(trailed));
    }

    [Fact]
    public void AutoFitProvidesRightSidePaddingForRecentActiveSignal()
    {
        int count = 120;
        int recentFocus = count - 3;
        ChartViewport vp = TradingViewChartLayout.AutoFit(count, recentFocus, exitIndex: null);
        Assert.InRange(recentFocus, vp.StartIndex, vp.StartIndex + vp.VisibleCount - 1);
        Assert.True(vp.StartIndex + vp.VisibleCount > count);
    }

    [Fact]
    public void ComputeOverlaySpanHidesOffScreenTradesAndClampsPartialSpans()
    {
        Assert.Null(TradingViewChartLayout.ComputeOverlaySpan(-120, -20, 800));
        Assert.Null(TradingViewChartLayout.ComputeOverlaySpan(850, 950, 800));
        Assert.Null(TradingViewChartLayout.ComputeOverlaySpan(850, null, 800));

        var partialLeft = TradingViewChartLayout.ComputeOverlaySpan(-50, 120, 800);
        Assert.NotNull(partialLeft);
        Assert.Equal(0, partialLeft.Value.X1);
        Assert.Equal(120, partialLeft.Value.X2);

        var active = TradingViewChartLayout.ComputeOverlaySpan(300, null, 800);
        Assert.NotNull(active);
        Assert.Equal(300, active.Value.X1);
        Assert.Equal(800, active.Value.X2);
    }

    [Fact]
    public void TimeAtSlotExtrapolatesFutureTimestampsInRightPadding()
    {
        DateTimeOffset start = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
        ChartCandle[] candles =
        [
            new(start, start.AddHours(1), 100m, 101m, 99m, 100m, 10m),
            new(start.AddHours(1), start.AddHours(2), 100m, 102m, 99m, 101m, 12m),
            new(start.AddHours(2), start.AddHours(3), 101m, 103m, 100m, 102m, 15m)
        ];

        Assert.Equal(start.AddHours(1), TradingViewChartLayout.TimeAtSlot(candles, 1));
        Assert.Equal(start.AddHours(5), TradingViewChartLayout.TimeAtSlot(candles, 5));
        Assert.Equal(start, TradingViewChartLayout.TimeAtSlot(candles, -2));
    }

    [Fact]
    public void BuildSignalOverlaySupportsVariantTradeAndAlternativeScenarioSwitching()
    {
        DateTimeOffset dec = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        FourHourExitAlternative alt2Pct = new(
            "var-1", "fixed-tp-2pct", "Closed", "History",
            100m, 95m, 102m, dec,
            dec.AddHours(4), 102m, dec.AddHours(4), 102m, null,
            2.0m, 1.8m, 0.36m, 2.2m, 0.2m,
            4m, "tp-hit", [1, 2], [])
        { AvailableAt = dec.AddHours(4) };

        UnifiedVariantTrade trade = new(
            "var-1", "SOLUSDT", "Donchian", "accepted-close-breakout", "1h", "Long",
            "market-next-open", "trailing21", "Live", "Active",
            dec, dec, dec, dec.AddHours(1), 100m, 95m, 97m, null,
            dec, null, null, null, null, null, null, null, null, "open",
            [new(dec, 95m), new(dec.AddHours(2), 97m)],
            [alt2Pct]);

        SignalRow row = new("var-1", "26.12 12:00:00", "Donchian", "Long", "100", "95", "—", "Active")
        {
            Symbol = "SOLUSDT",
            Timeframe = "1h",
            Variant = "accepted-close-breakout",
            VariantTrade = trade,
            DecisionAt = dec
        };

        DesktopJournalState emptyJournal = DesktopJournalState.Empty(DesktopScope.Local);

        ChartSignalOverlay? primary = TerminalViewModel.BuildSignalOverlay(row, null, emptyJournal);
        Assert.NotNull(primary);
        Assert.Equal("trailing21", primary.PolicyLabel);
        Assert.Equal(100m, primary.EntryPrice);
        Assert.Equal(95m, primary.InitialStop);
        Assert.Equal(97m, primary.CurrentStop);
        Assert.Equal(2, primary.StopSteps.Count);
        Assert.Null(primary.Tp1);

        SignalInspectorScenarioRow altScenario = new("fixed-tp-2pct", "95", "95", "102", "2.2%", "0.2%", "tp-hit");
        ChartSignalOverlay? switched = TerminalViewModel.BuildSignalOverlay(row, altScenario, emptyJournal);
        Assert.NotNull(switched);
        Assert.Equal("fixed-tp-2pct", switched.PolicyLabel);
        Assert.Equal(102m, switched.Tp1);
        Assert.Equal(102m, switched.ExitPrice);
        Assert.Equal(1.8m, switched.NetPercent);
        Assert.Equal("Closed", switched.State);
    }

    [Fact]
    public void BuildSignalOverlaySupportsFourHourSignalAndTrailingStops()
    {
        DateTimeOffset dec = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
        FourHourSignal fh = new(
            "fh-1", "BTCUSDT", FourHourStrategies.Prizrak, "Short",
            dec, dec.AddHours(1), 50000m, 51500m, 50500m, "Closed",
            dec, dec.AddHours(10), 50550m, -1.1m, -1.25m, "intrabar-stop",
            [new(dec, 51500m), new(dec.AddHours(4), 50500m)])
        { Origin = "Live", AvailableUtc = dec, ObservedUtc = dec };
        FourHourSeries series = new("BTCUSDT", "ready", null, dec.AddHours(12), "idle", "idle", [], [fh])
        { LastSequence = 100, PrefixHash = "hash" };
        FourHourBook book = new(1, dec.AddHours(12), "running", "okx", "none", [series]);
        DesktopJournalState journal = DesktopJournalState.Empty(DesktopScope.Local) with { FourHour = book };

        SignalRow row = new("fh-1", "20.12 08:00:00", FourHourStrategies.Prizrak, "Short", "50000", "51500", "—", "Closed")
        {
            Symbol = "BTCUSDT",
            Timeframe = "4h",
            FourHour = fh,
            DecisionAt = dec
        };

        ChartSignalOverlay? overlay = TerminalViewModel.BuildSignalOverlay(row, null, journal);
        Assert.NotNull(overlay);
        Assert.Equal(50000m, overlay.EntryPrice);
        Assert.Equal(51500m, overlay.InitialStop);
        Assert.Equal(50500m, overlay.CurrentStop);
        Assert.Equal(50550m, overlay.ExitPrice);
        Assert.Equal(-1.25m, overlay.NetPercent);
        Assert.Equal(2, overlay.StopSteps.Count);
    }

    [Fact]
    public void BuildSignalOverlayFindsCoreHourlySignalAcrossStreams()
    {
        DesktopSelection selection = DesktopFixtures.Selection("BTCUSDT", "30m", DesktopScope.Local);
        DesktopFrame frame = DesktopFixtures.Frame(selection);
        string signalId = new('b', 64);
        string at = DesktopFixtures.Origin.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        SignalOnlySignalCard signal = SignalInspectorTests.SignalCard(signalId, "Long", at, 90m, 120m);
        SignalExitScenarioData scenario = DesktopFixtures.Scenario("fixed-target", closed: true);
        frame = frame with
        {
            View = frame.View with
            {
                Signals = [signal],
                ExitScenarios = [new("Closed", scenario)]
            }
        };
        DesktopStreamJournal stream = new(selection, frame.Snapshot, frame.View, frame.LastClosedAt, null, null);
        DesktopJournalState journal = new(DesktopScope.Local, [stream], [], DesktopFixtures.Origin, null);
        SignalRow row = TerminalPresentation.Signals(frame)[0];

        ChartSignalOverlay? overlay = TerminalViewModel.BuildSignalOverlay(row, null, journal);
        Assert.NotNull(overlay);
        Assert.Equal(signalId, overlay.SignalId);
        Assert.Equal("BTCUSDT", overlay.Symbol);
        Assert.Equal("30m", overlay.Timeframe);
        Assert.Equal(100m, overlay.EntryPrice);
        Assert.Equal(90m, overlay.InitialStop);
        Assert.Equal(120m, overlay.Tp1);
        Assert.Equal(130m, overlay.Tp2);
    }

    [Fact]
    public void LayoutPriceBadgesPreservesMonotonicPriceOrderAndSeparatesClusters()
    {
        // Reproduces SHORT LTCUSDT order (high price -> low price): 42.72, SL 42.20, Entry 41.65, TP 40.24
        double[] desired = [100.0, 110.0, 120.0, 220.0];
        double[] placed = TradingViewChartLayout.LayoutPriceBadges(desired, plotHeight: 300.0, badgeHeight: 17.0, minGap: 1.0);

        Assert.Equal(4, placed.Length);
        Assert.True(placed[0] < placed[1]);
        Assert.True(placed[1] < placed[2]);
        Assert.True(placed[2] < placed[3]);
        Assert.True(placed[1] - placed[0] >= 18.0 - 1e-6);
        Assert.True(placed[2] - placed[1] >= 18.0 - 1e-6);
        Assert.Equal(220.0, placed[3], precision: 6);
        // Cluster centered symmetrically around mean (110.0)
        Assert.Equal(110.0, placed[1], precision: 6);
    }

    [Fact]
    public async Task SignalInspectorDetailsTextAvoidsDuplicateHeadlineAndLifecycleForVariantAndCoreSignals()
    {
        DesktopFrame frame = SignalInspectorTests.WithMarket(DesktopFixtures.Frame());
        string signalId = new('e', 64);
        string at = DesktopFixtures.Origin.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        SignalOnlySignalCard coreSignal = SignalInspectorTests.SignalCard(signalId, "Long", at, 90m, 120m) with { Venue = "BINANCE_USDM" };
        SignalExitScenarioData trailing = DesktopFixtures.Scenario("trailing21", false);
        SignalScenarioPolicySet policies = new(1, new(1, "expiry", TimeSpan.FromDays(1)),
            new(1, "rearm", TimeSpan.Zero, true), new(1, "invalidate", true, true));
        SignalScenarioEvent update = SignalScenarioEvent.CreateExitScenarioEvent(SignalScenarioEventKind.ExitScenarioUpdated,
            new('f', 64), SignalScenarioInput.Observe(frame.Selection.StreamId, "bar:1", trailing.UpdatedAt,
                trailing.AvailabilityTime, trailing.StableSequence), trailing, policies, "trailing-stop-adjusted");
        frame = frame with
        {
            View = frame.View with { Signals = [coreSignal] },
            Snapshot = frame.Snapshot with { ScenarioEvents = new([update]) }
        };
        TestReader reader = new((_, _) => Task.FromResult(frame));
        await using TerminalViewModel model = new(reader, new TestRuntime(), action =>
        {
            action();
            return Task.CompletedTask;
        }, new TestClock(frame.LastClosedAt!.Value), new TestLiveFeed(), TestJournalReader.WithFrames(frame), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);

        // Core signal keeps full SignalInspectorText
        model.SelectedSignal = Assert.Single(TerminalPresentation.Signals(frame));
        Assert.Equal(model.SignalInspectorText, model.SignalInspectorDetailsText);

        // Variant signal shows only lifecycle (no duplicated Headline / StatusMessage)
        DateTimeOffset dec = DesktopFixtures.Origin;
        UnifiedVariantTrade trade = new(
            "var-dup-check", "TRXUSDT", "Donchian", "accepted-close-breakout", "1h", "Long",
            "market-next-open", "trailing21", "Live", "Active",
            dec, dec, dec, dec.AddHours(1), 0.28715m, 0.28566m, 0.28566m, null,
            dec, null, null, null, null, null, null, null, null, "open",
            [new(dec, 0.28566m)], []);
        SignalRow variantRow = new("var-dup-check", "27.12 10:00:00", "Donchian", "Long", "0.28715", "0.28566", "—", "Active")
        {
            Symbol = "TRXUSDT",
            Timeframe = "1h",
            Variant = "accepted-close-breakout",
            VariantTrade = trade,
            DecisionAt = dec
        };

        model.SelectedSignal = variantRow;
        Assert.Equal(model.SignalLifecycle, model.SignalInspectorDetailsText);
        Assert.DoesNotContain(model.SignalInspector.Headline, model.SignalInspectorDetailsText, StringComparison.Ordinal);
        Assert.DoesNotContain(model.SignalInspector.StatusMessage, model.SignalInspectorDetailsText, StringComparison.Ordinal);
        Assert.Contains("начальный SL", model.SignalInspectorDetailsText, StringComparison.Ordinal);
    }
}
