using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ExitDesktopUxEvidenceTests
{
    [Fact]
    public void LegacyModeledExitIsNotSourceCandleAndRejectedIsNeverAClosure()
    {
        var id = new string('b', 64);
        var t = new UtcTimestamp(DesktopFixtures.Origin);
        SignalExitScenarioData Data(string key, SignalExitScenarioState state, decimal? gross, string reason) =>
            new(SignalExitScenarioData.ComputeScenarioId(id, key, "v1"), id, key, "v1", Direction.Short,
                state, t, t, t, 1, "synthetic", 450, 450, null, 444.67m, t, t, gross, null, null, null, null, null, 0, state.ToString(), reason);
        var gross = (444.67m - 432.82m) / 444.67m * 100m;
        Assert.Equal(432.82m, decimal.Round(ExitPresentation.Exit(Data("trailing21", SignalExitScenarioState.Closed, gross, "stop"))!.Value, 2));
        var rejected = Data("fixed-target", SignalExitScenarioState.Rejected, gross, "invalid");
        Assert.Null(ExitPresentation.Exit(rejected));
        Assert.False(ExitPresentation.HasModeledEntry(rejected));
        Assert.Null(ExitPresentation.CommonEntry([rejected]));
        Assert.Null(ExitPresentation.Exit(Data("partial-and-trailing", SignalExitScenarioState.Closed, gross, "weighted")));
        Assert.NotNull(ExitPresentation.Exit(Data("trailing21", SignalExitScenarioState.Expired, gross, "declared-time-exit-next-open")));
        Assert.Null(ExitPresentation.Exit(Data("trailing21", SignalExitScenarioState.Expired, null, "unfilled")));
    }

    [Fact]
    public async Task IsolatedInspectorShowsDistinctSignalAndEntryAndUsesTheSelectedPolicy()
    {
        var frame = SignalInspectorTests.WithMarket(DesktopFixtures.Frame());
        var key = new string('b', 64);
        var signal = SignalInspectorTests.SignalCard(key, "Long", DesktopFixtures.Origin.ToString("O", CultureInfo.InvariantCulture), 95, 115)
            with
        { ReferencePrice = new("Closed", "synthetic", "v1", "bar:0", DesktopFixtures.Origin.ToString("O", CultureInfo.InvariantCulture), 99.5m) };
        var t = new UtcTimestamp(DesktopFixtures.Origin);
        var filled = new UtcTimestamp(t.Value.AddMinutes(30));
        var ended = new UtcTimestamp(t.Value.AddHours(2));
        SignalExitScenarioData Fixed(string name, decimal target, bool closed) => new(
            SignalExitScenarioData.ComputeScenarioId(key, name, "filled-signal-exits-v1"), key, name, "filled-signal-exits-v1", Direction.Long,
            closed ? SignalExitScenarioState.Closed : SignalExitScenarioState.Active, t, ended, ended, 2, "bar:3", 95, 95, target, 100, filled,
            closed ? ended : null, closed ? target - 100 : null, closed ? target - 100 - .12m : null, null, null, -0.4m, 1.3m, 1.5m,
            closed ? "Closed" : "Active", closed ? "fixed-target" : null, exitPrice: closed ? target : null,
            markPrice: closed ? null : 101, markedAt: closed ? null : ended, markGrossPercent: closed ? null : 1,
            reachedPercent: new([1]), unknownPercent: new([]));
        var tp1 = Fixed("fixed-tp-1pct", 101, true);
        var tp2 = Fixed("fixed-tp-2pct", 102, false);
        frame = frame with { View = frame.View with { Signals = [signal], ExitScenarios = [new("Closed", tp1), new("Active", tp2)] } };
        var prefs = new FinancialChartStateStore(Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "TrendBot-Exit-UX-Tests", Guid.NewGuid().ToString("N")));
        await using var vm = new TerminalViewModel(new TestReader((_, _) => Task.FromResult(frame)), new TestRuntime(),
            a => { a(); return Task.CompletedTask; }, new TestClock(frame.LastClosedAt!.Value), new TestLiveFeed(), TestJournalReader.WithFrames(frame), new TestHistoryService(), exitPreferences: prefs);
        await vm.RefreshAsync(TestContext.Current.CancellationToken);
        vm.SelectedSignal = Assert.Single(TerminalPresentation.Signals(frame)); vm.IsSignalInspectorOpen = true;
        Assert.Equal("99.50", vm.SelectedSignal.SignalPrice);
        Assert.Equal("100.00", vm.SelectedSignal.DisplayEntry);
        vm.SelectedExitPolicy = "fixed-tp-2pct";
        Assert.Equal("fixed-tp-2pct", prefs.Read("signal-exit-chart-v1")!.Value.GetProperty("policy").GetString());
        Assert.Contains("MTM: 1.00%", vm.SelectedExitSummary, StringComparison.Ordinal);
        Assert.Equal("Unknown", Assert.Single(vm.SignalInspector.Scenarios, row => row.Policy == "fixed-tp-2pct").Exit);
        Assert.Equal("101.00", Assert.Single(vm.SignalInspector.Scenarios, row => row.Policy == "fixed-tp-1pct").Exit);
        Assert.Equal(2, vm.SignalInspector.Scenarios.Count);

    }
}
