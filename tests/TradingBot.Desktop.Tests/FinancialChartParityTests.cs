using System.Globalization;
using ScottPlot.Plottables;
using TradingBot.Core;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class FinancialChartParityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryLegacyIndicatorUsesIdenticalValuesIncludingWarmupAndGapReset(bool gap)
    {
        var history = HistoryChartProjectionTests.Bars(220).Where((_, i) => !gap || i != 110).ToArray();
        ScreenerBar[] input = history.Select((b, i) => new ScreenerBar("parity",
            new Bar("bar:" + i, new("BTCUSDT"), new(b.EndExclusiveUtc), new(b.OpenUtc), new(b.EndExclusiveUtc),
                new(b.Values.Open), new(b.Values.High), new(b.Values.Low), new(b.Values.Close), new(b.Values.Volume)),
            b.Values.QuoteVolume!.Value, new(b.AvailableAt), new(b.AvailableAt), i + 1L)).ToArray();
        ClosedIndicatorHistory core = NativeClosedIndicatorHistory.CalculateVisual(new(input, null), DesktopFixtures.Profile("1h"), new(input[^1].CloseTime, input.Length));
        var features = core.Features.ToDictionary(p => p.SourceEventId);
        var exits = core.Exits.ToDictionary(p => p.SourceEventId);
        var channels = core.Channels.ToDictionary(p => p.SourceEventId);
        DesktopFrame frame = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "1h")) with
        {
            Candles = input.Select(b => new DesktopCandle(b.Bar.EventId, b.Bar.OpenTime.Value, b.CloseTime.Value,
                b.Bar.Open.Value, b.Bar.High.Value, b.Bar.Low.Value, b.Close.Value, b.Bar.Volume.Value, b.AvailabilityTime.Value, b.StableSequence)).ToArray(),
            Overlays = input.Select(b => new SavedOverlayPoint(b.Bar.EventId, b.CloseTime.Value,
                features.GetValueOrDefault(b.Bar.EventId), exits.GetValueOrDefault(b.Bar.EventId),
                channels.GetValueOrDefault(b.Bar.EventId)?.Channels ?? new([]))).ToArray()
        };
        using TerminalChartDocument legacy = new();
        legacy.Update(frame, new HashSet<string> { "donchian", "kemad", "pivot" }, null, true);
        var modern = FinancialChartProjection.Bars(frame);
        Dictionary<string, string> keys = new()
        {
            ["KEMAD/MTR center · diagnostic"] = "kemad",
            ["KEMAD/MTR upper · diagnostic"] = "kemadUpper",
            ["KEMAD/MTR lower · diagnostic"] = "kemadLower",
            ["Confirmed HL2 Pivot SuperTrend · alternative exit"] = "pivot",
            ["OBV OHLC4"] = "obv",
            ["HMA22 [11/22/4]"] = "hma",
            ["DI+ 60"] = "plusDi",
            ["DI− 60"] = "minusDi",
            ["ATR8"] = "atr",
            ["MTR8"] = "mtr",
            ["ATR/MTR · right axis"] = "atrMtr"
        };
        foreach (int period in new[] { 13, 21, 55, 89 })
        {
            keys[$"Donchian {period} upper"] = $"d{period}Upper";
            keys[$"Donchian {period} lower"] = $"d{period}Lower";
        }
        foreach (Scatter series in legacy.Plots.SelectMany(p => p.PlottableList).OfType<Scatter>())
        {
            string key = keys[series.LegendText];
            var points = series.Data.GetScatterPoints();
            Assert.Equal(modern.Length, points.Count);
            for (int i = 0; i < modern.Length; i++)
            {
                decimal? value = modern[i].Core[key];
                Assert.Equal(value is { } number ? (double)number : double.NaN, points[i].Y);
                Assert.Equal(frame.Candles[i].ClosedAt.UtcDateTime.ToOADate(), points[i].X);
                Assert.Equal(frame.Candles[i].OpenAt.ToUnixTimeMilliseconds(), modern[i].Timestamp);
            }
        }
        Assert.Null(modern[0].Core["kemad"]);
        Assert.Equal(core.Features[^1].KemadMtr!.Center, modern[^1].Core["kemad"]);
        Assert.Contains("ATR/MTR · right axis", legacy.Plots[4].PlottableList.OfType<Scatter>().Select(s => s.LegendText));
        if (gap) Assert.Null(modern[110].Core["kemad"]);
    }

    [Fact]
    public void ZonesTradeLevelsAndEventMarkersKeepLegacyPricesAndCausalTimes()
    {
        DesktopFrame frame = WithMarket(DesktopFixtures.Frame());
        string signalId = new('b', 64), at = DesktopFixtures.Origin.ToString("o", CultureInfo.InvariantCulture);
        SignalOnlyInputReferenceView input = new("Setup", "30m", "fixture", "v1", "bar:0", new('c', 64), at, at, 1);
        SignalOnlySignalCard signal = new(signalId, signalId, signalId, "BTCUSDT", "BINANCE", "Long", "DonchianFlowBreakout", "30m",
            "frozen", "frozen", "Confirmed", "Saved", "Experimental", "Unknown", new("30m", at, at), at, new(at, 1), null,
            new("anchor", input), new("Closed", "fixture", "v1", "bar:0", at, 100m), new("Ready", "v1", "v1", 14, 1m, 90m, 110m, 120m, null),
            [input], [], null, null, null, null, null);
        SignalExitScenarioData exit = DesktopFixtures.Scenario("fixed-target", true);
        SignalScenarioPolicySet policies = new(1, new(1, "expiry", TimeSpan.FromDays(1)), new(1, "rearm", TimeSpan.Zero, true), new(1, "invalidate", true, true));
        SignalScenarioEvent completed = SignalScenarioEvent.CreateExitScenarioEvent(SignalScenarioEventKind.ExitScenarioCompleted,
            new('d', 64), SignalScenarioInput.Observe(frame.Selection.StreamId, "bar:1", exit.UpdatedAt, exit.AvailabilityTime, 2), exit, policies);
        frame = frame with
        {
            View = frame.View with { Signals = [signal], ExitScenarios = [new("Closed", exit)] },
            Snapshot = frame.Snapshot with { ScenarioEvents = new([completed]) }
        };
        using TerminalChartDocument legacy = new();
        legacy.Update(frame, new HashSet<string> { "structure", "htf", "levels", "events" }, signalId, true);
        FinancialOverlay[] modern = FinancialChartProjection.Overlays(frame, signalId);
        DateTimeOffset visualEnd = frame.Candles.Where(c => c.ClosedAt <= frame.CapturedAt && c.AvailableAt <= frame.CapturedAt)
            .Max(c => c.OpenAt);
        var legacyLines = legacy.Plots[0].PlottableList.OfType<LinePlot>()
            .Where(p => p.LegendText?.Contains("stop", StringComparison.OrdinalIgnoreCase) != true)
            .Select(p => p.GetAxisLimits()).Select(p => (p.Left, Right: Math.Min(p.Right, visualEnd.UtcDateTime.ToOADate()), p.Bottom))
            .OrderBy(p => p.Bottom).ThenBy(p => p.Left).ToArray();
        var modernLines = modern.Where(p => p.Kind == "line" && !p.Id.StartsWith("signal-current-stop-", StringComparison.Ordinal))
            .Select(p => (
                Left: DateTimeOffset.FromUnixTimeMilliseconds(p.Start).UtcDateTime.ToOADate(),
                Right: DateTimeOffset.FromUnixTimeMilliseconds(p.End).UtcDateTime.ToOADate(), Bottom: (double)p.Value))
            .OrderBy(p => p.Bottom).ThenBy(p => p.Left).ToArray();
        Assert.Equal(legacyLines, modernLines);
        var legacyMarkers = legacy.Plots[0].PlottableList.OfType<Marker>().Select(p => p.GetAxisLimits())
            .Select(p => (p.Left, p.Bottom)).OrderBy(p => p.Left).ToArray();
        var modernMarkers = modern.Where(p => p.Kind is "entry" or "exit")
            .Select(p => (Left: DateTimeOffset.FromUnixTimeMilliseconds(p.Start).UtcDateTime.ToOADate(), Bottom: (double)p.Value))
            .OrderBy(p => p.Left).ToArray();
        Assert.Equal(legacyMarkers, modernMarkers);
        Assert.Equal(frame.Candles[1].Close, Assert.Single(modern, p => p.Kind == "exit").Value);
        Assert.DoesNotContain(modern, p => p.Value == 999m);
        var rewound = frame with { View = frame.View with { CurrentMarketState = frame.View.CurrentMarketState! with { Cursor = new(new(DesktopFixtures.Origin.AddMinutes(30)), 1) } } };
        FinancialOverlay[] rewoundOverlays = FinancialChartProjection.Overlays(rewound, signalId);
        Assert.DoesNotContain(rewoundOverlays, p => p.Kind == "exit");
        Assert.DoesNotContain(rewoundOverlays, p => p.Id.StartsWith("signal-current-stop-", StringComparison.Ordinal));
        DateTimeOffset chartEnd = rewound.Candles.Where(c => c.ClosedAt <= rewound.CapturedAt && c.AvailableAt <= rewound.CapturedAt)
            .Max(c => c.OpenAt);
        Assert.All(rewoundOverlays, p => Assert.True(DateTimeOffset.FromUnixTimeMilliseconds(p.End) <= chartEnd));
    }
    [Theory]
    [InlineData("Long", 95, 110, "Short", 113, 83)]
    [InlineData("Short", 105, 90, "Long", 87, 117)]
    public void SelectedSignalOverlayUsesDirectionalRiskAndRewardZones(string direction, int stop, int target,
        string otherDirection, int otherStop, int otherTarget)
    {
        DesktopFrame frame = WithMarket(DesktopFixtures.Frame());
        string at = DesktopFixtures.Origin.ToString("o", CultureInfo.InvariantCulture);
        SignalOnlySignalCard selected = SignalCard(new('b', 64), direction, at, stop, target);
        SignalOnlySignalCard other = SignalCard(new('e', 64), otherDirection, at, otherStop, otherTarget);
        frame = frame with { View = frame.View with { Signals = [selected, other] } };

        FinancialOverlay[] overlays = FinancialChartProjection.Overlays(frame, selected.SignalId);
        FinancialOverlay risk = Assert.Single(overlays, item => item.Id == "signal-risk-zone");
        FinancialOverlay reward = Assert.Single(overlays, item => item.Id == "signal-reward-zone");
        DateTimeOffset chartEnd = frame.Candles.Where(c => c.ClosedAt <= frame.CapturedAt && c.AvailableAt <= frame.CapturedAt)
            .Max(c => c.OpenAt);
        Assert.Equal(chartEnd.ToUnixTimeMilliseconds(), risk.End);
        Assert.Equal(chartEnd.ToUnixTimeMilliseconds(), reward.End);
        Assert.Equal((decimal?)Math.Min(100, stop), risk.Lower);
        Assert.Equal((decimal?)Math.Max(100, stop), risk.Upper);
        Assert.Equal((decimal?)Math.Min(100, target), reward.Lower);
        Assert.Equal((decimal?)Math.Max(100, target), reward.Upper);
        Assert.Contains(direction.ToUpperInvariant(), risk.Label, StringComparison.Ordinal);
        Assert.DoesNotContain(overlays.Where(item => item.Layer == "signal"),
            item => item.Value == (decimal)otherStop || item.Value == (decimal)otherTarget);

        FinancialOverlay[] switched = FinancialChartProjection.Overlays(frame, other.SignalId);
        Assert.Equal((decimal?)Math.Min(100, otherStop), Assert.Single(switched, item => item.Id == "signal-risk-zone").Lower);
        Assert.Equal((decimal?)Math.Min(100, otherTarget), Assert.Single(switched, item => item.Id == "signal-reward-zone").Lower);
    }
    [Fact]
    public void TrailingStopOverlayUsesOnlyCausallyAvailableJournalEvents()
    {
        DesktopFrame frame = WithMarket(DesktopFixtures.Frame());
        string signalId = new('b', 64), at = DesktopFixtures.Origin.ToString("o", CultureInfo.InvariantCulture);
        SignalOnlySignalCard signal = SignalCard(signalId, "Long", at, 90m, 110m);
        SignalExitScenarioData trailing = DesktopFixtures.Scenario("fixed-target", false);
        SignalScenarioPolicySet policies = new(1, new(1, "expiry", TimeSpan.FromDays(1)),
            new(1, "rearm", TimeSpan.Zero, true), new(1, "invalidate", true, true));
        SignalScenarioEvent update = SignalScenarioEvent.CreateExitScenarioEvent(SignalScenarioEventKind.ExitScenarioUpdated,
            new('d', 64), SignalScenarioInput.Observe(frame.Selection.StreamId, "bar:1", trailing.UpdatedAt,
                trailing.AvailabilityTime, trailing.StableSequence), trailing, policies, "trailing-stop-adjusted");
        frame = frame with
        {
            View = frame.View with { Signals = [signal] },
            Snapshot = frame.Snapshot with { ScenarioEvents = new([update]) }
        };

        FinancialOverlay stop = Assert.Single(FinancialChartProjection.Overlays(frame, signalId),
            overlay => overlay.Id.StartsWith("signal-current-stop-", StringComparison.Ordinal));
        Assert.Equal(trailing.AvailabilityTime.Value.ToUnixTimeMilliseconds(), stop.Start);
        Assert.Equal(frame.Candles.Where(c => c.ClosedAt <= frame.CapturedAt && c.AvailableAt <= frame.CapturedAt)
            .Max(c => c.OpenAt).ToUnixTimeMilliseconds(), stop.End);
        Assert.Equal(95m, stop.Value);
    }

    [Fact]
    public async Task SelectedSignalInspectorUsesSavedMarketLevelsAndLifecycleOnly()
    {
        DesktopFrame frame = WithMarket(DesktopFixtures.Frame());
        string signalId = new('b', 64), at = DesktopFixtures.Origin.ToString("O", CultureInfo.InvariantCulture);
        SignalOnlySignalCard signal = SignalCard(signalId, "Long", at, 90m, 120m) with { Venue = "BINANCE_USDM" };
        SignalExitScenarioData trailing = DesktopFixtures.Scenario("trailing21", false);
        SignalScenarioPolicySet policies = new(1, new(1, "expiry", TimeSpan.FromDays(1)),
            new(1, "rearm", TimeSpan.Zero, true), new(1, "invalidate", true, true));
        SignalScenarioEvent update = SignalScenarioEvent.CreateExitScenarioEvent(SignalScenarioEventKind.ExitScenarioUpdated,
            new('d', 64), SignalScenarioInput.Observe(frame.Selection.StreamId, "bar:1", trailing.UpdatedAt,
                trailing.AvailabilityTime, trailing.StableSequence), trailing, policies, "trailing-stop-adjusted");
        frame = frame with
        {
            View = frame.View with { Signals = [signal] },
            Snapshot = frame.Snapshot with { ScenarioEvents = new([update]) }
        };
        TestReader reader = new((_, _) => Task.FromResult(frame));
        await using TerminalViewModel model = new(reader, new TestRuntime(), action =>
        {
            action();
            return Task.CompletedTask;
        }, new TestClock(frame.LastClosedAt!.Value), new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);

        model.SelectedSignal = Assert.Single(TerminalPresentation.Signals(frame));
        Assert.Contains("BINANCE_USDM", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("Entry 100", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("Initial SL 90", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("TP1 120", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("R:R geometry 2.00", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("SL history", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("Current SL 95", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("MFE 20", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("MAE -2", model.SignalInspectorText, StringComparison.Ordinal);
        Assert.True(model.SignalInspector.HasSignal);
        Assert.Equal("100.00", model.SignalInspector.Entry);
        Assert.Equal("90.00", model.SignalInspector.InitialStop);
        Assert.Equal("120.00", model.SignalInspector.Tp1);
        Assert.Equal("2.00", model.SignalInspector.RiskReward);
        Assert.Equal(signalId, model.SignalInspector.SignalId);
        Assert.Single(model.SignalInspector.Scenarios);
        Assert.Equal("95.00", model.SignalInspector.Scenarios[0].CurrentStop);
        Assert.NotEmpty(model.SignalInspector.Lifecycle);
    }



    private static SignalOnlySignalCard SignalCard(string signalId, string direction, string at, decimal stop, decimal target)
    {
        SignalOnlyInputReferenceView input = new("Setup", "30m", "fixture", "v1", "bar:0", new('c', 64), at, at, 1);
        decimal secondTarget = direction == "Long" ? target + 10m : target - 10m;
        return new(signalId, signalId, signalId, "BTCUSDT", "BINANCE", direction, "DonchianFlowBreakout", "30m",
            "frozen", "frozen", "Confirmed", "Saved", "Experimental", "Unknown", new("30m", at, at), at, new(at, 1), null,
            new("anchor", input), new("Closed", "fixture", "v1", "bar:0", at, 100m),
            new("Ready", "v1", "v1", 14, 1m, stop, target, secondTarget, null), [input], [], null, null, null, null, null);
    }

    private static DesktopFrame WithMarket(DesktopFrame frame)
    {
        DateTimeOffset cut = frame.LastClosedAt!.Value;
        StructuralZone Zone(string id, string timeframe, decimal price, DateTimeOffset available) => new(id, "fixture", "v1", timeframe,
            PriceContextLevelRole.Support, price, price - 1, price + 1, new(DesktopFixtures.Origin), new(available), new(available), 1, new(available), 1, true, "frozen");
        MarketRegimeSnapshot Regime(string timeframe) => MarketRegimeSnapshot.Initial(new("BTCUSDT"), timeframe, new("fixture", 5, 2));
        SignalJournalMarketState market = new(new("BTCUSDT"), new(new(cut), 20), "30m", "1h", StructuralDirection.Up, StructuralDirection.Up,
            new([Zone("local", "30m", 95m, DesktopFixtures.Origin), Zone("future", "30m", 999m, cut.AddHours(1))]),
            new([Zone("higher", "1h", 105m, DesktopFixtures.Origin.AddHours(1))]), new([]), Regime("30m"), Regime("1h"), null);
        return frame with { View = frame.View with { CurrentMarketState = market } };
    }
}
