using System.Globalization;
using ScottPlot.Plottables;
using TradingBot.Core;
using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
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
        var legacyLines = legacy.Plots[0].PlottableList.OfType<LinePlot>().Select(p => p.GetAxisLimits())
            .Select(p => (p.Left, p.Right, p.Bottom)).OrderBy(p => p.Bottom).ThenBy(p => p.Left).ToArray();
        var modernLines = modern.Where(p => p.Kind == "line").Select(p => (
            Left: DateTimeOffset.FromUnixTimeMilliseconds(p.Start).UtcDateTime.ToOADate(),
            Right: DateTimeOffset.FromUnixTimeMilliseconds(p.End).UtcDateTime.ToOADate(), Bottom: (double)p.Value))
            .OrderBy(p => p.Bottom).ThenBy(p => p.Left).ToArray();
        Assert.Equal(legacyLines, modernLines);
        var legacyMarkers = legacy.Plots[0].PlottableList.OfType<Marker>().Select(p => p.GetAxisLimits()).Select(p => (p.Left, p.Bottom)).OrderBy(p => p.Left).ToArray();
        var modernMarkers = modern.Where(p => p.Kind != "line").Select(p => (Left: DateTimeOffset.FromUnixTimeMilliseconds(p.Start).UtcDateTime.ToOADate(), Bottom: (double)p.Value)).OrderBy(p => p.Left).ToArray();
        Assert.Equal(legacyMarkers, modernMarkers);
        Assert.Equal(frame.Candles[1].Close, Assert.Single(modern, p => p.Kind == "exit").Value);
        Assert.DoesNotContain(modern, p => p.Value == 999m);
        var rewound = frame with { View = frame.View with { CurrentMarketState = frame.View.CurrentMarketState! with { Cursor = new(new(DesktopFixtures.Origin.AddMinutes(30)), 1) } } };
        Assert.DoesNotContain(FinancialChartProjection.Overlays(rewound, signalId), p => p.Kind == "exit");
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
