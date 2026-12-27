using System.Globalization;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class UnifiedJournalTests
{
    private static readonly DateTimeOffset Now = DesktopFixtures.Origin.AddDays(2);

    [Fact]
    public async Task SelectionFeedbackCannotRebuildOptionSourcesOrClearFilters()
    {
        var journal = new TestJournalReader();
        await using var model = new TerminalViewModel(new TestReader(), new TestRuntime(), Dispatch, new TestClock(Now),
            new TestLiveFeed(), journal, new TestHistoryService(), attachReadOnly: true, candidateReader: new Candidates());
        int optionChanges = 0;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(model.SignalModes) or nameof(model.SignalSymbols) or nameof(model.SignalStrategies) or nameof(model.SignalVariants))
            {
                optionChanges++;
                Assert.InRange(optionChanges, 1, 4);
                model.SignalMode = null!;
                model.SignalSymbol = null!;
                model.SignalStrategy = null!;
                model.SignalTimeframe = null!;
                model.SignalStatus = null!;
                model.SignalSample = null!;
            }
        };
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        var options = model.SignalModes;
        model.SignalMode = "Prizrak-Startup-v1";
        Assert.Same(options, model.SignalModes);
        Assert.Equal("Prizrak-Startup-v1", model.SignalMode);
        Assert.Equal("Все", model.SignalSymbol);
        Assert.InRange(optionChanges, 1, 4);
    }

    [Fact]
    public void CandidateIdentityPreservesModeAndSideWithoutInventingExecution()
    {
        var directory = Directory.CreateTempSubdirectory("trendbot-unified-candidates-");
        try
        {
            string folder = Path.Combine(directory.FullName, "artifacts", "strategy-proposal-observer-v1");
            Directory.CreateDirectory(folder);
            object Hit(string strategy, string side) => new
            {
                strategy,
                variant = "level-retest",
                symbol = "LINKUSDT",
                timeframe = "4H",
                side,
                anchorUtc = Now.AddHours(-8),
                closeUtc = Now.AddHours(-4),
                availableUtc = Now.AddHours(-4).AddSeconds(1),
                reference = 100m,
                stop = (decimal?)null
            };
            string path = Path.Combine(folder, "candidates.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                version = 1,
                candidates = new[]
                { Hit("Prizrak", "long"), Hit("Prizrak", "short"), Hit("Prizrak-Startup-v1", "long") }
            }));
            byte[] original = File.ReadAllBytes(path);
            var first = ProposalStatusView.ReadHistory(directory.FullName, Now);
            var second = ProposalStatusView.ReadHistory(directory.FullName, Now);
            Assert.Equal(3, first.Rows.Count);
            Assert.Equal(3, first.Rows.Select(r => r.SignalId).Distinct().Count());
            Assert.Equal(first.Rows.Select(r => r.SignalId), second.Rows.Select(r => r.SignalId));
            Assert.All(first.Rows, row =>
            {
                Assert.True(row.IsCandidate);
                Assert.StartsWith("candidate:", row.SignalId);
                Assert.Equal("Unknown", row.Entry);
                Assert.Equal("Unknown", row.Stop);
                Assert.Equal("Unknown", row.Target);
                Assert.Contains("Unknown", row.Sample);
            });
            Assert.Equal(2, first.Rows.Select(r => r.Mode).Distinct().Count());
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnifiedFiltersKeepCandidatesOutOfSignalAndTradeCountsAndThrottleReads()
    {
        var journal = new TestJournalReader();
        journal.Set(new(DesktopScope.Local, [HourlyStream(DesktopFixtures.Scenario("fixed-target", true))], [], Now, null));
        var clock = new TestClock(Now);
        var reader = new Candidates();
        await using var model = new TerminalViewModel(new TestReader(), new TestRuntime(), Dispatch, clock,
            new TestLiveFeed(), journal, new TestHistoryService(), attachReadOnly: true, candidateReader: reader);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Single(model.Signals);
        Assert.Equal(3, model.VisibleUnifiedSignals.Count);
        Assert.Single(model.ModelTrades);
        Assert.Contains("Сохранённых сценариев 1 · альтернатив 1 · открытых основных моделей 0", model.OverviewModelCounts);
        Assert.All(model.ModelTrades, t => Assert.DoesNotContain("candidate:", t.SignalId));
        Assert.Contains("LINKUSDT", model.SignalSymbols);
        model.SignalKind = "Кандидат";
        model.SignalMode = "Prizrak-Startup-v1";
        model.SelectedSignal = Assert.Single(model.VisibleUnifiedSignals);
        Assert.Equal("BTCUSDT", model.SelectedSymbol);
        Assert.Empty(model.SignalInspector.Scenarios);
        Assert.Contains("подтверждённого Signal ID", model.SignalLifecycle);
        model.SignalVariant = "ema-pullback";
        Assert.Empty(model.VisibleUnifiedSignals);
        clock.Advance(TimeSpan.FromSeconds(5));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, reader.Calls);
        clock.Advance(TimeSpan.FromSeconds(10));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, reader.Calls);
        model.TradeView = "Основная модель";
        Assert.Empty(model.VisibleModelTrades);
        model.TradeView = "Альтернативные сценарии";
        model.TradeState = "Завершённые";
        Assert.Single(model.VisibleModelTrades);
        Assert.Equal(1, model.SignalStatisticRows.Sum(r => r.Signals));
        Assert.Equal(2, model.SignalStatisticRows.Sum(r => r.Candidates));
    }

    [Fact]
    public void EconomicStatisticsNeverPoolDifferentModesSourcesOrOrigins()
    {
        var first = new ExitModelObservation("A", "BTCUSDT", "Donchian", "LONG", "Live", "TP", Now, 100, 90,
            "Closed", Now.AddHours(1), 1, .9m, 1, -1, [], [], false)
        { Mode = "strict", Source = "Binance", FamilyVariant = "original" };
        var records = new[] { first, first with { Mode = "startup" }, first with { Source = "OKX" },
            first with { Origin = "Replay" }, first with { FamilyVariant = "other", Reached = [1] } };
        var result = ExitModelStatistics.Calculate(records, new("Все", "Все", "Все", "Все", "Все", null, Now.AddDays(1)));
        Assert.Equal(5, result.Count);
        Assert.All(result, row => { Assert.Equal(1, row.Entries); Assert.Equal(1, row.Closed); });
        Assert.All(result.Where(r => r.FamilyVariant == "original"), row => Assert.Equal("—", row.Level1));
    }

    [Fact]
    public void RecoveryOriginIsConsistentBetweenTradeAndStatisticsWithoutInferringLiveFills()
    {
        var scenario = DesktopFixtures.Scenario("fixed-target", true);
        var stream = HourlyStream(scenario);
        var entry = new SignalOnlyEntryEvaluationView("DonchianFlowBreakout", "Long", "Confirmed", scenario.SignalId, true, [], null);
        var diagnostic = new SignalOnlyDiagnosticView("fixture", "confirmed", "bar", new string('a', 64), [], null, null, null, [entry]);
        stream = stream with { View = stream.View with { Diagnostics = [diagnostic] } };
        var journal = new DesktopJournalState(DesktopScope.Local, [stream], [], Now, null);
        Assert.Equal("Recovery", Assert.Single(ExitModelJournalProjection.Read(journal, Now)).Origin);
        Assert.Equal("Recovery", Assert.Single(ModelTradeProjection.Read(journal, Now)).Origin);
        stream = stream with { View = stream.View with { Diagnostics = [diagnostic with { EntryEvaluations = [entry with { IsRecovery = false }] }] } };
        journal = journal with { Streams = [stream] };
        Assert.Equal("Unknown", Assert.Single(ExitModelJournalProjection.Read(journal, Now)).Origin);
        Assert.Equal("Unknown", Assert.Single(ModelTradeProjection.Read(journal, Now)).Origin);
    }

    [Fact]
    public void SavedHourlyEconomicsAndLegacyExitBasisAreReusedWithoutMultiplyingDuplicates()
    {
        var stream = HourlyStream(DesktopFixtures.Scenario("fixed-target", true));
        stream = stream with { View = stream.View with { ExitScenarios = [.. stream.View.ExitScenarios, .. stream.View.ExitScenarios] } };
        var row = Assert.Single(ModelTradeProjection.Read(new(DesktopScope.Local, [stream], [], Now, null), Now));
        Assert.True(row.IsAlternative);
        Assert.Equal("100", row.Entry);
        Assert.Equal("120", row.Exit);
        Assert.Equal("19.0000%", row.Net);
        Assert.Equal("1.9", row.R);
        Assert.Equal("-2.0000%", row.Mae);
        Assert.Equal("20.0000%", row.Mfe);
        Assert.Equal("Legacy: восстановлена из gross", row.ExitBasis);
        Assert.Equal("fixture-profile", row.Mode);
        Assert.Empty(ModelTradeProjection.Read(new(DesktopScope.Local, [stream], [], Now, null), DesktopFixtures.Origin));
    }

    [Fact]
    public void FourHourFutureExitAndAlternativeNeverLeakIntoEarlierCutAndUnfilledHasNoPrice()
    {
        var start = DesktopFixtures.Origin;
        var s = new FourHourSignal(new string('a', 64), "BTCUSDT", FourHourStrategies.Retest, "long", start,
            start.AddHours(4), 100, 90, 98, "Closed", start.AddHours(1), start.AddHours(6), 120, 20, 19, "stop",
            [new(start, 90), new(start.AddHours(5), 98)])
        { AvailableUtc = start, ObservedUtc = start, Origin = "History" };
        var pending = s with
        {
            SignalId = new string('c', 64),
            State = "Expired",
            EntryUtc = null,
            ExitUtc = null,
            ExitPrice = null,
            GrossPercent = null,
            NetPercent = null,
            Reason = "unfilled",
            Stops = []
        };
        var a = new FourHourExitAlternative(s.SignalId, "fixed-tp-1pct", "Closed", "History", 100, 90, 101,
            start.AddHours(1), start.AddHours(2), 101, null, null, null, 1, .9m, .09m, 1, -1, 1, "tp", [1], [])
        { AvailableAt = start.AddHours(7) };
        var series = new FourHourSeries("BTCUSDT", "ready", null, start.AddHours(8), "neutral", "neutral", [], [s, pending])
        { ExitAlternatives = [a] };
        var journal = DesktopJournalState.Empty(DesktopScope.Local) with
        { FourHour = new(1, start.AddHours(8), "running", "okx", "none", [series]) };
        var early = ModelTradeProjection.Read(journal, start.AddHours(3));
        var open = Assert.Single(early, r => r.SignalId == s.SignalId);
        Assert.Equal("Открытые", open.State);
        Assert.Equal("Unknown", open.Exit);
        Assert.Equal("Unknown", open.Net);
        Assert.Equal("90", open.CurrentStop);
        Assert.DoesNotContain(early, r => r.IsAlternative);
        var complete = ModelTradeProjection.Read(journal, start.AddHours(8));
        Assert.Equal(3, complete.Count);
        var unfilled = Assert.Single(complete, r => r.SignalId == pending.SignalId);
        Assert.Equal("Неисполненные", unfilled.State);
        Assert.Equal("Unknown", unfilled.Entry);
        Assert.Equal("Unknown", unfilled.Exit);
        var original = Assert.Single(complete, r => r.SignalId == s.SignalId && !r.IsAlternative);
        Assert.Equal("120", original.Exit);
        Assert.Equal("1.9", original.R);
        Assert.Equal("Unknown", original.Mae);
    }

    internal static DesktopStreamJournal HourlyStream(SignalExitScenarioData scenario)
    {
        var selection = DesktopFixtures.Selection(timeframe: "1h", scope: DesktopScope.Local);
        var frame = DesktopFixtures.Frame(selection);
        string at = DesktopFixtures.Origin.ToString("o", CultureInfo.InvariantCulture), hash = scenario.SignalId;
        SignalOnlyInputReferenceView input = new("Setup", "1h", "fixture", "v1", "source", hash, at, at, 1);
        SignalOnlySignalCard card = new(hash, hash, hash, "BTCUSDT", "BINANCE", "Long", "DonchianFlowBreakout", "1h",
            "fixture-profile", "fixture-family", "Confirmed", "Saved", "Experimental", "Unknown", new("1h", at, at),
            at, new(at, 1), null, new("anchor", input), new("Closed", "fixture", "v1", "source", at, 100m),
            new("Ready", "v1", "v1", 14, 1m, 90m, 120m, null, null), [input], [], null, null, null, null, null);
        return new(selection, frame.Snapshot, frame.View with { Signals = [card], ExitScenarios = [new(scenario.State.ToString(), scenario)] },
            Now, null, null);
    }

    private sealed class Candidates : IDesktopCandidateReader
    {
        public int Calls { get; private set; }
        public Task<CandidateReadResult> ReadAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            Calls++;
            SignalRow Row(string mode, string variant) => new("candidate:" + mode, "saved", "Prizrak C 1+3+4", "LONG",
                "Unknown", "Unknown", "Unknown", "Кандидат")
            { Symbol = "LINKUSDT", Timeframe = "4h", Mode = mode, Variant = variant, EntityKind = "Кандидат", IsCandidate = true };
            return Task.FromResult(new CandidateReadResult([Row("Prizrak", "ema-pullback"), Row("Prizrak-Startup-v1", "level-retest")], "fixture"));
        }
    }

    private static Task Dispatch(Action action) { action(); return Task.CompletedTask; }
}
