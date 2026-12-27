using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class SignalInspectorTests
{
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
        }, new TestClock(frame.LastClosedAt!.Value), new TestLiveFeed(), TestJournalReader.WithFrames(frame), new TestHistoryService());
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



    internal static SignalOnlySignalCard SignalCard(string signalId, string direction, string at, decimal stop, decimal target)
    {
        SignalOnlyInputReferenceView input = new("Setup", "30m", "fixture", "v1", "bar:0", new('c', 64), at, at, 1);
        decimal secondTarget = direction == "Long" ? target + 10m : target - 10m;
        return new(signalId, signalId, signalId, "BTCUSDT", "BINANCE", direction, "DonchianFlowBreakout", "30m",
            "frozen", "frozen", "Confirmed", "Saved", "Experimental", "Unknown", new("30m", at, at), at, new(at, 1), null,
            new("anchor", input), new("Closed", "fixture", "v1", "bar:0", at, 100m),
            new("Ready", "v1", "v1", 14, 1m, stop, target, secondTarget, null), [input], [], null, null, null, null, null);
    }

    internal static DesktopFrame WithMarket(DesktopFrame frame, long sequence = 20)
    {
        DateTimeOffset cut = frame.LastClosedAt!.Value;
        StructuralZone Zone(string id, string timeframe, decimal price, DateTimeOffset available) => new(id, "fixture", "v1", timeframe,
            PriceContextLevelRole.Support, price, price - 1, price + 1, new(DesktopFixtures.Origin), new(available), new(available), 1, new(available), 1, true, "frozen");
        MarketRegimeSnapshot Regime(string timeframe) => MarketRegimeSnapshot.Initial(new("BTCUSDT"), timeframe, new("fixture", 5, 2));
        SignalJournalMarketState market = new(new("BTCUSDT"), new(new(cut), sequence), "30m", "1h", StructuralDirection.Up, StructuralDirection.Up,
            new([Zone("local", "30m", 95m, DesktopFixtures.Origin), Zone("future", "30m", 999m, cut.AddHours(1))]),
            new([Zone("higher", "1h", 105m, DesktopFixtures.Origin.AddHours(1))]), new([]), Regime("30m"), Regime("1h"), null);
        return frame with { View = frame.View with { CurrentMarketState = market } };
    }
}
