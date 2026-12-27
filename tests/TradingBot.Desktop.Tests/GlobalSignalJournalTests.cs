using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class GlobalSignalJournalTests
{
    [Fact]
    public async Task LocalJournalKeepsOneSignalPerDecisionAndSeparatesAlternateExitsAndSamples()
    {
        TestJournalReader journal = new();
        DesktopStreamJournal donchian = LocalStream('b', "DonchianFlowBreakout");
        var control = DesktopFixtures.Scenario("fixed-target", true);
        var alternative = DesktopFixtures.Scenario("trailing21", true);
        donchian = donchian with
        {
            View = donchian.View with
            {
                ExitScenarios = [new("Closed", alternative), new("Closed", control), new("Closed", control)]
            }
        };
        DateTimeOffset now = DesktopFixtures.Origin.AddHours(24);
        journal.Set(LocalState(now, Signal('d', 4, 8, 2m) with { Origin = "History" },
            Signal('e', 8, 10, -3m) with { Strategy = FourHourStrategies.Retest, Origin = "Recovery" }) with
        { Streams = [donchian, LocalStream('c', "VolatilityCompressionExpansion")] });
        await using TerminalViewModel model = LocalModel(journal, new TestClock(now));
        await model.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, model.StrategyOverview.Count);
        Assert.Equal(4, model.Signals.Count);
        Assert.Equal(4, model.Performance.Take(4).Select(s => s.Family).Distinct().Count());
        Assert.All(model.Performance.Take(4), s => Assert.Equal("Наблюдения", s.Sample));
        Assert.All(model.Performance.Where(s => s.Family == "Donchian"), s =>
        {
            Assert.Equal(1, s.Completed);
            Assert.Equal(19m, s.NetPoints);
            Assert.Equal(0m, s.DrawdownPoints);
        });
        Assert.Equal(2, model.Performance.Count(s => s.Family == "Donchian"));
        Assert.All(model.Performance.Skip(1).Take(3), s =>
        {
            Assert.Equal(0, s.Completed);
            Assert.Null(s.NetPoints);
            Assert.Null(s.DrawdownPoints);
        });
        Assert.Equal(2m, Assert.Single(model.Performance, s => s.Sample == "История").NetPoints);
        Assert.Equal(3m, Assert.Single(model.Performance, s => s.Sample == "Восстановление").DrawdownPoints);
        Assert.Contains("входы Telegram Ack 0/2", model.SignalSummary, StringComparison.Ordinal);
        model.SignalTimeframe = "4h";
        model.SignalSample = "История";
        model.SignalStrategy = FourHourStrategies.Prizrak;
        Assert.Equal("—", Assert.Single(model.VisibleSignals).Delivery);
        model.SignalStatus = "Active";
        Assert.Empty(model.VisibleSignals);
        model.SelectedScope = 0;
        Assert.Empty(model.Performance);
        Assert.Empty(model.StrategyOverview);
        Assert.Empty(model.Signals);
        Assert.DoesNotContain("4h", model.SignalTimeframes);
        Assert.Equal("Все", model.SignalSample);
    }

    [Fact]
    public async Task DrawdownFollowsExitTimeThenIdFromZeroAndOmitsUnfilledLimits()
    {
        TestJournalReader journal = new();
        DateTimeOffset now = DesktopFixtures.Origin.AddHours(32);
        var expired = Signal('f', 24, 26, 0m) with
        {
            State = "Expired",
            EntryUtc = null,
            ExitUtc = null,
            ExitPrice = null,
            NetPercent = null,
            GrossPercent = null
        };
        journal.Set(LocalState(now, Signal('d', 12, 21, -4m), Signal('b', 4, 16, 10m), Signal('a', 8, 16, -2m),
            Signal('c', 16, 18, -1m), expired, Signal('e', 4, 11, -7m) with { Strategy = FourHourStrategies.Retest }));
        await using TerminalViewModel model = LocalModel(journal, new TestClock(now));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        var row = Assert.Single(model.Performance, s => s.Family == FourHourStrategies.Prizrak);
        Assert.Equal(5, row.Signals);
        Assert.Equal(4, row.Completed);
        Assert.Equal(3m, row.NetPoints);
        Assert.Equal(5m, row.DrawdownPoints);
        Assert.Equal(7m, Assert.Single(model.Performance, s => s.Family == FourHourStrategies.Retest).DrawdownPoints);
    }

    [Fact]
    public async Task ClockAndHeartbeatRefreshWithoutHourlyJournalChangesAndNeverLeakLaterResults()
    {
        TestJournalReader journal = new();
        DateTimeOffset at = DesktopFixtures.Origin.AddHours(8);
        var clock = new TestClock(at);
        var state = LocalState(at.AddHours(4), Signal('a', 4, 12, 3m),
            Signal('b', 8, 11, 2m) with { Origin = "History", ObservedUtc = at.AddHours(1) });
        journal.Set(state);
        await using TerminalViewModel model = LocalModel(journal, clock);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(Assert.Single(model.Signals).FourHour!.ExitUtc);
        Assert.All(model.Performance, row => Assert.Null(row.NetPoints));
        clock.Advance(TimeSpan.FromHours(4));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, model.Signals.Count);
        Assert.Equal(3m, Assert.Single(model.Performance, s => s.Sample == "Наблюдения" && s.Completed > 0).NetPoints);

        var open = Signal('c', 8, 12, 1m) with
        {
            State = "Active",
            ExitUtc = null,
            ExitPrice = null,
            NetPercent = null,
            GrossPercent = null
        };
        clock.Advance(TimeSpan.FromSeconds(1));
        state = LocalState(clock.GetUtcNow(), open);
        journal.Set(state);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Active", Assert.Single(model.Signals).StatusKey);
        journal.Set(state with { FourHourError = "Поток остановлен" });
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Unknown", Assert.Single(model.Signals).StatusKey);
        journal.Set(state);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Active", Assert.Single(model.Signals).StatusKey);
        clock.Advance(TimeSpan.FromHours(1));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Unknown", Assert.Single(model.Signals).StatusKey);
        Assert.Contains("устарели", Assert.Single(model.StreamHealth).State, StringComparison.Ordinal);
    }

    private static TerminalViewModel LocalModel(TestJournalReader journal, TestClock clock) =>
        new(new TestReader(), new TestRuntime(), Dispatch, clock, new TestLiveFeed(), journal, new TestHistoryService())
        { SelectedScope = 1 };

    private static DesktopStreamJournal LocalStream(char id, string family)
    {
        var stream = Stream("BTCUSDT", "1h", id, family);
        return stream with { Selection = stream.Selection with { Scope = DesktopScope.Local } };
    }

    private static DesktopJournalState LocalState(DateTimeOffset now, params FourHourSignal[] signals)
    {
        DateTimeOffset last = now.AddTicks(-now.UtcTicks % TimeSpan.TicksPerHour);
        FourHourSeries stream = new("BTCUSDT", "ready", null, last, "neutral", "neutral", [], signals);
        return new(DesktopScope.Local, [], [], now, null) { FourHour = new(1, now, "running", "okx", "none", [stream]) };
    }

    private static FourHourSignal Signal(char id, int decisionHour, int exitHour, decimal net)
    {
        DateTimeOffset decision = DesktopFixtures.Origin.AddHours(decisionHour);
        return new(new string(id, 64), "BTCUSDT", FourHourStrategies.Prizrak, "Long", decision, decision.AddHours(1), 100m, 90m, 90m,
            "Closed", decision.AddHours(1), DesktopFixtures.Origin.AddHours(exitHour), 100m + net, net, net, null, [new(decision, 90m)])
        { Origin = "Live", AvailableUtc = decision, ObservedUtc = decision };
    }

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
