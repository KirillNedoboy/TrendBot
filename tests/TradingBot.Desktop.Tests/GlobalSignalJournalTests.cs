using System.Globalization;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class GlobalSignalJournalTests
{
    [Fact]
    public async Task ChartSelectionCannotHideSignalsFromOtherStreamsAndFiltersAreIndependent()
    {
        TestJournalReader journal = new();
        journal.Set(State(Stream("BTCUSDT", "30m", 'a', "DonchianFlowBreakout"),
            Stream("ETHUSDT", "30m", 'b', "FailedBreakoutReclaim"), Stream("XRPUSDT", "1h", 'c', "DonchianFlowBreakout")));
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Dispatch, TimeProvider.System,
            new TestLiveFeed(), journal, new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        string[] ids = model.Signals.Select(s => s.SignalId).ToArray();
        model.SelectedSymbol = "XRPUSDT"; model.SelectedTimeframe = "1h";
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ids, model.Signals.Select(s => s.SignalId));
        Assert.Equal(3, model.VisibleSignals.Count);
        model.SignalSymbol = "BTCUSDT";
        Assert.Equal(new string('a', 64), Assert.Single(model.VisibleSignals).SignalId);
        model.SignalSymbol = "Все"; model.SignalTimeframe = "30m"; model.SignalStrategy = "Failed Breakout Reclaim";
        Assert.Equal(new string('b', 64), Assert.Single(model.VisibleSignals).SignalId);
        model.SignalStatus = "Completed";
        Assert.Empty(model.VisibleSignals);
        Assert.Equal(3, model.Signals.Count);
        Assert.Equal("XRPUSDT", model.SelectedSymbol);
    }

    [Fact]
    public async Task ScopeChangeNeverLeaksThePreviousExperimentsSignalsAndLiveWsDoesNotHideRuntimeFailure()
    {
        TestJournalReader journal = new();
        journal.Set(State(Stream("XRPUSDT", "1h", 'c', "DonchianFlowBreakout")));
        TestRuntime runtime = new() { Status = new("Stopped") };
        await using TerminalViewModel model = new(new TestReader(), runtime, Dispatch, TimeProvider.System,
            new TestLiveFeed(), journal, new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Single(model.Signals);
        Assert.True(model.HasAnalyticalWarning);
        Assert.Contains("НЕ означают", model.AnalyticalWarning, StringComparison.Ordinal);
        model.SelectedScope = 1;
        Assert.Empty(model.Signals);
        Assert.Empty(model.VisibleSignals);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Empty(model.Signals);
        Assert.Equal(0, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
    }

    [Fact]
    public async Task DuplicateIdentitiesAreVisibleAsAnIntegrityProblemRatherThanDuplicateEntryRows()
    {
        TestJournalReader journal = new();
        DesktopStreamJournal stream = Stream("BTCUSDT", "30m", 'a', "DonchianFlowBreakout");
        journal.Set(State(stream, stream));
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Dispatch, TimeProvider.System,
            new TestLiveFeed(), journal, new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Single(model.Signals);
        Assert.Contains("несогласованных связей", model.SignalSummary, StringComparison.Ordinal);
    }

    private static DesktopJournalState State(params DesktopStreamJournal[] streams) => new(DesktopScope.Experiment, streams, [], DesktopFixtures.Origin, null);
    private static DesktopStreamJournal Stream(string symbol, string timeframe, char identity, string family)
    {
        DesktopFrame frame = DesktopFixtures.Frame(DesktopFixtures.Selection(symbol, timeframe));
        string at = DesktopFixtures.Origin.ToString("o", CultureInfo.InvariantCulture), hash = new(identity, 64);
        SignalOnlyInputReferenceView input = new("Setup", timeframe, "fixture", "v1", "source", hash, at, at, 1);
        SignalOnlySignalCard card = new(hash, hash, hash, symbol, "BINANCE", "Long", family, timeframe,
            "fixture-profile", "fixture-family", "Confirmed", "Saved", "Experimental", "Unknown",
            new(timeframe, at, at), at, new(at, 1), null, new("anchor", input),
            new("Closed", "fixture", "v1", "source", at, 100m), new("Ready", "v1", "v1", 14, 1m, 90m, 110m, 120m, null),
            [input], [], new(hash, "Active", "alert", at, at, null, null), null, null, null, null);
        return new(frame.Selection, frame.Snapshot, frame.View with { Signals = [card] }, null, null, null);
    }
    private static Task Dispatch(Action action) { action(); return Task.CompletedTask; }
}
