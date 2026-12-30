using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class DesktopAuditDefectRegressionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("desktop-audit-");
    private static readonly DateTimeOffset Close = DesktopFixtures.Origin;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string FourHourDir => Path.Combine(
        DesktopPaths.Workspace(_root.FullName, DesktopScope.Local),
        "artifacts", "trendbot-four-hour-local");

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Close.AddSeconds(5);
    }

    public DesktopAuditDefectRegressionTests()
    {
        foreach (var scope in new[] { DesktopScope.Local, DesktopScope.Experiment })
        {
            string dir = DesktopPaths.StateDirectory(_root.FullName, scope);
            Directory.CreateDirectory(dir);
            using var store = SqliteSignalJournalStore.Open(Path.Combine(dir, "signal-journal.sqlite"));
        }
    }

    private static FourHourBook BuildValidFourHourBook()
    {
        var symbols = new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT", "XRPUSDT", "BNBUSDT" };
        var candle = new FourHourCandle(Close.AddHours(-4), Close, Close, 100m, 110m, 95m, 105m, 70m);
        var streams = symbols.Select(s => new FourHourSeries(s, "ready", null, Close, "watch", "watch", [candle], [])
        {
            LastSequence = 4,
            PrefixHash = new string('A', 64)
        }).ToArray();
        return new(1, Close, "running", "okx", "none", streams);
    }

    private static UnifiedVariantBook BuildValidVariantBook(string journalSha256)
    {
        var trade = new UnifiedVariantTrade(
            new string('A', 64), "SOLUSDT", "VolatilityCompression", "accepted-close-breakout", "1h",
            "Long", "Market", "fixed-target", "Live", "Closed",
            Close.AddHours(-4), Close.AddHours(-3), Close.AddHours(-3), Close.AddHours(1),
            100m, 95m, 95m, 115m,
            Close.AddHours(-3), Close.AddHours(-1), 115m,
            15m, 14.8m, 2.96m, -1m, 16m, 2m,
            "target-hit", [new FourHourStop(Close.AddHours(-4), 95m)], []);
        return UnifiedVariantBook.Create(journalSha256, Close, [trade]);
    }

    private void Publish(FourHourBook book, UnifiedVariantBook? variants = null, string? badVariantsJson = null)
    {
        Directory.CreateDirectory(FourHourDir);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(book, Json);
        File.WriteAllBytes(Path.Combine(FourHourDir, "journal.json"), bytes);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        if (badVariantsJson is not null)
        {
            File.WriteAllText(Path.Combine(FourHourDir, UnifiedVariantBook.FileName), badVariantsJson);
        }
        else if (variants is not null)
        {
            var bound = UnifiedVariantBook.Create(sha, Close, variants.Trades);
            File.WriteAllBytes(Path.Combine(FourHourDir, UnifiedVariantBook.FileName), JsonSerializer.SerializeToUtf8Bytes(bound, Json));
        }
        FourHourHeartbeat status = new(1, 1, book.UpdatedUtc, "running", "none", sha, null);
        File.WriteAllBytes(Path.Combine(FourHourDir, "status.json"), JsonSerializer.SerializeToUtf8Bytes(status, Json));
    }

    private static SignalExitScenarioData MakeScenario(
        string signalId,
        string policyKey,
        SignalExitScenarioState state,
        DateTimeOffset created,
        DateTimeOffset updated,
        decimal? entry,
        DateTimeOffset? enteredAt,
        DateTimeOffset? exitedAt,
        decimal initialStop,
        decimal currentStop,
        decimal? target,
        decimal? grossPct = null,
        decimal? netPct = null,
        decimal? exitPrice = null,
        decimal? markGrossPct = null,
        string? terminalReason = null)
    {
        const string version = "frozen-v1";
        string scenarioId = SignalExitScenarioData.ComputeScenarioId(signalId, policyKey, version);
        return new SignalExitScenarioData(
            scenarioId, signalId, policyKey, version, Direction.Long, state,
            new(created), new(updated), new(updated), 2, "bar:1",
            initialStop, currentStop, target, entry,
            enteredAt.HasValue ? new(enteredAt.Value) : null,
            exitedAt.HasValue ? new(exitedAt.Value) : null,
            grossPct, netPct, netPct, netPct,
            -2m, 20m,
            exitedAt.HasValue && enteredAt.HasValue ? (decimal)(exitedAt.Value - enteredAt.Value).TotalHours : null,
            state == SignalExitScenarioState.Closed ? "ModeledClosed" : state.ToString(),
            terminalReason,
            exitPrice: exitPrice,
            markGrossPercent: markGrossPct);
    }

    [Fact]
    public void VenueDisplayShowsOkxWhenClosedCandleVenueIsOkx()
    {
        Assert.Equal("OKX", TerminalPresentation.DisplayVenue("BINANCE_USDM", DesktopMarket.OkxVenue));
        Assert.Equal("OKX", TerminalPresentation.DisplayVenue("BINANCE", "okx"));
        Assert.Equal("BINANCE_USDM", TerminalPresentation.DisplayVenue("BINANCE_USDM", null));
    }

    [Fact]
    public async Task FourHourBookReaderPreservesCachedVariantsOnCorruptUpdateWithWarning()
    {
        using DesktopJournalReader reader = new(_root.FullName, new FixedClock());
        var book = BuildValidFourHourBook();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(book, Json);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        Publish(book, BuildValidVariantBook(sha));

        var good = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Assert.NotNull(good.VariantModels);
        Assert.Null(good.FourHourError);

        // Corrupt the variants companion file (triggers reload because timestamp/length changes).
        Publish(book, badVariantsJson: "{broken-json");
        var degraded = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Assert.Same(good.VariantModels, degraded.VariantModels);
        Assert.NotNull(degraded.FourHourError);

        // Second poll with unchanged corrupt file must KEEP the stale warning visible.
        var degradedSecond = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Assert.Same(good.VariantModels, degradedSecond.VariantModels);
        Assert.NotNull(degradedSecond.FourHourError);

        // Restoring a valid variants file clears the stale warning immediately.
        Publish(book, BuildValidVariantBook(sha));
        var recovered = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Assert.NotNull(recovered.VariantModels);
        Assert.Null(recovered.FourHourError);
    }

    [Fact]
    public async Task FourHourBookReaderClearsCachedVariantsWhenNewBookHasNoVariantFile()
    {
        using DesktopJournalReader reader = new(_root.FullName, new FixedClock());
        var book1 = BuildValidFourHourBook();
        byte[] bytes1 = JsonSerializer.SerializeToUtf8Bytes(book1, Json);
        string sha1 = Convert.ToHexString(SHA256.HashData(bytes1));
        Publish(book1, BuildValidVariantBook(sha1));

        var first = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Assert.NotNull(first.VariantModels);
        Assert.Null(first.FourHourError);

        // Publish a newer confirmed FourHourBook with NO variant companion file present.
        File.Delete(Path.Combine(FourHourDir, UnifiedVariantBook.FileName));
        var book2 = book1 with { UpdatedUtc = Close.AddSeconds(2) };
        Publish(book2);

        var second = await reader.ReadAsync(DesktopScope.Local, TestContext.Current.CancellationToken);
        Assert.Null(second.VariantModels);
        Assert.Null(second.FourHourError);
    }

    [Fact]
    public void OverlayUsesSelectPolicyOverRejectedFixedTargetAndUsesExitedAt()
    {
        DesktopFrame frame = SignalInspectorTests.WithMarket(DesktopFixtures.Frame());
        string signalId = new('e', 64);
        string at = Close.ToString("O", CultureInfo.InvariantCulture);
        SignalOnlySignalCard card = SignalInspectorTests.SignalCard(signalId, "Long", at, 90m, 120m);
        DateTimeOffset entered = Close;
        DateTimeOffset exited = Close.AddHours(2);
        DateTimeOffset updated = Close.AddHours(9); // intentionally much later than ExitedAt!

        SignalExitScenarioData rejectedFixed = MakeScenario(
            signalId, "fixed-target", SignalExitScenarioState.Rejected,
            Close, Close, null, null, Close, 90m, 90m, null,
            terminalReason: "fixed-structural-target-unavailable");
        SignalExitScenarioData trailingClosed = MakeScenario(
            signalId, "trailing21", SignalExitScenarioState.Closed,
            entered, updated, 100m, entered, exited, 90m, 104m, null,
            grossPct: 4m, netPct: 3.9m, exitPrice: 104m, terminalReason: "trailing-stop-hit");

        SignalOnlyExitScenarioView[] scenarioViews =
        [
            new(rejectedFixed.State.ToString(), rejectedFixed),
            new(trailingClosed.State.ToString(), trailingClosed)
        ];
        DesktopJournalState journal = new(
            DesktopScope.Experiment,
            [new DesktopStreamJournal(frame.Selection, frame.Snapshot, frame.View with { Signals = [card], ExitScenarios = scenarioViews }, Close, null, null)],
            [], Close, null);

        SignalRow row = new(signalId, DisplayText.Utc(Close), "Donchian", "Long", "100", "90", "—", "Closed")
        {
            Symbol = frame.Selection.Symbol,
            Timeframe = frame.Selection.Timeframe,
            DecisionAt = Close
        };

        ChartSignalOverlay? overlay = TerminalViewModel.BuildSignalOverlay(row, null, journal);
        Assert.NotNull(overlay);
        Assert.Equal("trailing21", overlay.PolicyLabel);
        Assert.Equal(exited, overlay.ExitUtc);
    }

    [Fact]
    public async Task VariantTradeInspectorComputesRiskRewardAndLabelsUnrecordedAlternativeStopHistory()
    {
        DesktopFrame frame = SignalInspectorTests.WithMarket(DesktopFixtures.Frame(DesktopFixtures.Selection(scope: DesktopScope.Local)));
        FourHourBook book = BuildValidFourHourBook();
        byte[] bookBytes = JsonSerializer.SerializeToUtf8Bytes(book, Json);
        string bookSha = Convert.ToHexString(SHA256.HashData(bookBytes));

        string tradeId = new('B', 64);
        var alt = new FourHourExitAlternative(
            tradeId, "fixed-tp-2pct", "Closed", "History",
            100m, 95m, 102m, Close, Close.AddHours(1), 102m,
            null, null, null, 2m, 1.9m, 0.38m, 2.1m, -0.5m, 1m, "tp", [1, 2], [])
        {
            AvailableAt = Close
        };
        var trade = new UnifiedVariantTrade(
            tradeId, "SOLUSDT", "VolatilityCompression", "accepted-close-breakout", "1h",
            "Long", "Market", "fixed-target", "Live", "Closed",
            Close, Close, Close, Close.AddHours(4),
            100m, 95m, 95m, 115m,
            Close, Close.AddHours(2), 115m,
            15m, 14.8m, 2.96m, -1m, 16m, 2m,
            "target-hit", [new FourHourStop(Close, 95m)], [alt]);
        var variantBook = UnifiedVariantBook.Create(bookSha, Close, [trade]);

        var journalReader = new TestJournalReader();
        journalReader.Set(new DesktopJournalState(DesktopScope.Local, [], [], Close, null)
        {
            FourHour = book,
            VariantModels = variantBook
        });

        TestReader reader = new((_, _) => Task.FromResult(frame));
        await using TerminalViewModel vm = new(
            reader, new TestRuntime(),
            action => { action(); return Task.CompletedTask; },
            new TestClock(Close), new TestLiveFeed(),
            journalReader, new TestHistoryService());
        vm.SelectedScope = 1; // DesktopScope.Local
        await vm.RefreshAsync(TestContext.Current.CancellationToken);

        vm.SelectedSignal = Assert.Single(vm.Signals, s => s.VariantTrade is not null);

        Assert.Equal("3.00", vm.SignalInspector.RiskReward);
        Assert.Contains("Live (наблюдение)", vm.SignalInspector.StatusMessage, StringComparison.Ordinal);
        var altRow = vm.SignalInspector.Scenarios.Single(s => s.Policy == "fixed-tp-2pct");
        Assert.Contains("история SL не ведётся", altRow.Outcome, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoreInspectorExplainsUnavailableFixedTargetAndRaisesOnScenarioSelectionChange()
    {
        DesktopFrame frame = SignalInspectorTests.WithMarket(DesktopFixtures.Frame());
        string signalId = new('f', 64);
        string at = Close.ToString("O", CultureInfo.InvariantCulture);
        SignalOnlySignalCard card = SignalInspectorTests.SignalCard(signalId, "Long", at, 90m, 120m) with
        {
            Venue = "BINANCE_USDM",
            PriceLevels = new("Ready", "v1", "v1", 14, 1m, 90m, null, null, null)
        };
        SignalExitScenarioData rejectedFixed = MakeScenario(
            signalId, "fixed-target", SignalExitScenarioState.Rejected,
            Close, Close, null, null, Close, 90m, 90m, null,
            terminalReason: "fixed-structural-target-unavailable");
        SignalExitScenarioData trailing = MakeScenario(
            signalId, "trailing21", SignalExitScenarioState.Active,
            Close, Close.AddHours(1), 100m, Close, null, 90m, 95m, null,
            markGrossPct: 2.5m);
        frame = frame with
        {
            View = frame.View with
            {
                Signals = [card],
                ExitScenarios =
                [
                    new(rejectedFixed.State.ToString(), rejectedFixed),
                    new(trailing.State.ToString(), trailing)
                ]
            }
        };

        TestReader reader = new((_, _) => Task.FromResult(frame));
        await using TerminalViewModel vm = new(
            reader, new TestRuntime(),
            action => { action(); return Task.CompletedTask; },
            new TestClock(Close), new TestLiveFeed(),
            TestJournalReader.WithFrames(frame), new TestHistoryService());
        await vm.RefreshAsync(TestContext.Current.CancellationToken);

        vm.SelectedSignal = Assert.Single(TerminalPresentation.Signals(frame));
        Assert.Contains("Фиксированный структурный TP недоступен", vm.SignalInspectorText, StringComparison.Ordinal);
        Assert.Contains("Mark (нереал.)", vm.SignalInspectorText, StringComparison.Ordinal);

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.SelectedInspectorScenario = vm.SignalInspector.Scenarios.First(s => s.Policy == "trailing21");

        Assert.Contains(nameof(TerminalViewModel.SignalInspector), raised);
        Assert.Contains(nameof(TerminalViewModel.SignalInspectorText), raised);
        Assert.Contains(nameof(TerminalViewModel.SignalInspectorDetailsText), raised);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
