using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalShadowParityTests
{
    [Fact]
    public async Task ShadowParityCliMatchesRealSqliteJournalAndFailsClosedOnDivergence()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "trendbot-stage4-parity-" + Guid.NewGuid().ToString("N"));
        string journalPath = Path.Combine(tempRoot, "signal-journal.sqlite");
        string obsMatchPath = Path.Combine(tempRoot, "observations-match.json");
        string obsDivergePath = Path.Combine(tempRoot, "observations-diverge.json");
        string outPassDir = Path.Combine(tempRoot, "out-pass");
        string outFailDir = Path.Combine(tempRoot, "out-fail");

        try
        {
            Directory.CreateDirectory(tempRoot);
            UtcTimestamp openUtc = new(new DateTimeOffset(2025, 1, 15, 1, 30, 0, TimeSpan.Zero));
            UtcTimestamp closeUtc = new(new DateTimeOffset(2025, 1, 15, 2, 0, 0, TimeSpan.Zero));
            UtcTimestamp ctxUtc = new(new DateTimeOffset(2025, 1, 15, 1, 0, 0, TimeSpan.Zero));

            // Commit one real FailedBreakoutReclaim 30m signal with explicit SL/TP into a real SQLite signal journal
            SignalIdentity identity = SignalIdentity.Create(
                new InstrumentId("BTCUSDT"), "BINANCE_USDM", "30m", Direction.Long,
                SetupType.FailedBreakoutReclaim, "reclaim-30m-v1", "failed-breakout-reclaim-v1", "anchor-30m");
            SignalProvenance provenance = SignalProvenance.Create(
                "reclaim-30m-v1", new string('a', 64),
                new CausalEventCursor(closeUtc, 10),
                new CausalEventCursor(ctxUtc, 5),
                [
                    new SignalInputReference("binance-public", "native-kline-v1", "anchor-30m", new string('c', 64), SignalInputRole.Setup, "30m", closeUtc, closeUtc, 10),
                    new SignalInputReference("binance-public", "native-kline-v1", "context-1h", new string('d', 64), SignalInputRole.HigherTimeframe, "1h", ctxUtc, ctxUtc, 5)
                ]);
            SignalEvidenceRecord evidence = SignalEvidenceRecord.Create(
                identity, provenance, SignalEvidenceState.Complete, ["ok"]);
            SignalPriceLevels levels = new(
                SignalPriceLevels.CurrentFormatVersion,
                "levels-v1",
                SignalPriceLevelPolicy.CurrentFormulaVersion,
                atrPeriodBars: 14,
                new SignalPriceLevelParameters(SetupType.FailedBreakoutReclaim, 2m, 0.1m, 1m, 3m),
                timeframe: "30m",
                Direction.Long,
                sourceEventId: "anchor-30m",
                referencePrice: 100_000m,
                signalBarExtreme: 98_100m,
                atr: 1_000m,
                SignalPriceLevelsState.Ready,
                stopLoss: 98_000m,
                takeProfit1: 102_000m,
                takeProfit2: 106_000m,
                unknownReason: null);
            SignalRecord signal = SignalRecord.Create(
                identity, evidence, SignalAssessmentState.ConfirmedOnClosedBar,
                new SignalBarInterval(openUtc, closeUtc), closeUtc,
                new SignalReferencePrice("binance-public", "native-kline-v1", "anchor-30m", closeUtc, new Price(100_000m)),
                priceLevels: levels);

            SignalScenarioPolicySet scenarioPolicies = new(
                1,
                new SignalScenarioExpiryPolicy(1, "exp-v1", TimeSpan.FromHours(48)),
                new SignalScenarioRearmPolicy(1, "rearm-v1", TimeSpan.Zero, true, true),
                new SignalScenarioInvalidationPolicy(1, "inv-v1", true, true));
            SignalScenarioProjectionEngine engine = new(scenarioPolicies);
            SignalScenarioAnchor anchor = new(SignalScenarioAnchor.CurrentFormatVersion, identity, openUtc, 9);
            SignalScenarioInput scenarioInput = SignalScenarioInput.Confirm("stream-btc-30m", "bar-1", anchor, closeUtc, closeUtc, 10);
            SignalScenarioProjectionTransition transition = engine.Apply(engine.CreateInitialSnapshot(), scenarioInput);

            using (SqliteSignalJournalStore store = SqliteSignalJournalStore.Open(journalPath))
            {
                store.Append(new SignalJournalCommit(
                    "stream-btc-30m", 0, 1, "bar-1", new string('1', 64),
                    closeUtc, closeUtc, 10, scenarioInput.InputHash,
                    transition.NextSnapshot, transition.EmittedEvents, signal, evidence));
            }

            // Case 1: Matching replay observation -> CLI returns 0 and writes PASS report
            SignalResearchObservation matchingObs = new(
                "clean-2025-q1", "oos", "BTCUSDT", "30m", "1h", "H1", SetupType.FailedBreakoutReclaim, Direction.Long,
                "H1:BTCUSDT:30m:Long:anchor", false, openUtc, closeUtc, MarketRegime.TrendUp, StructuralDirection.Up,
                100_000m, 98_000m, 106_000m, TradePlanState.Ready, new(["ablation-lane-a-only"]),
                0.8m, 1.0m, 0.2m, new([]), new([]));
            await File.WriteAllTextAsync(obsMatchPath,
                CoreJsonSerializer.Serialize(new ImmutableValueList<SignalResearchObservation>([matchingObs])),
                TestContext.Current.CancellationToken);

            using StringWriter stdout1 = new();
            using StringWriter stderr1 = new();
            int exitPass = await SignalOnlyCommand.RunAsync(
                [
                    "signal-only", "shadow-parity",
                    "--journal", journalPath,
                    "--replay-observations", obsMatchPath,
                    "--start", "2025-01-15T00:00:00Z",
                    "--end", "2025-01-15T06:00:00Z",
                    "--output", outPassDir
                ],
                stdout1, stderr1, TestContext.Current.CancellationToken);

            Assert.Equal(0, exitPass);
            Assert.Contains("shadow-parity PASS", stdout1.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(outPassDir, "shadow-parity-report.json")));
            Assert.True(File.Exists(Path.Combine(outPassDir, "shadow-parity-summary.md")));

            using (JsonDocument passDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outPassDir, "shadow-parity-report.json"), TestContext.Current.CancellationToken)))
            {
                Assert.Equal("PARITY_VERIFIED_NO_EXECUTION_AUTHORITY", passDoc.RootElement.GetProperty("verdictText").GetString());
                Assert.False(passDoc.RootElement.GetProperty("automaticExecutionAllowed").GetBoolean());
                Assert.Equal(1, passDoc.RootElement.GetProperty("matchedSignalCount").GetInt32());
            }

            // Case 2: Replay SL diverges by 500 USDT (~51 bps > 1 bps) -> CLI fails closed with exit code 1!
            SignalResearchObservation divergentObs = matchingObs with { StopLoss = 97_500m };
            await File.WriteAllTextAsync(obsDivergePath,
                CoreJsonSerializer.Serialize(new ImmutableValueList<SignalResearchObservation>([divergentObs])),
                TestContext.Current.CancellationToken);

            using StringWriter stdout2 = new();
            using StringWriter stderr2 = new();
            int exitFail = await SignalOnlyCommand.RunAsync(
                [
                    "signal-only", "shadow-parity",
                    "--journal", journalPath,
                    "--replay-observations", obsDivergePath,
                    "--start", "2025-01-15T00:00:00Z",
                    "--end", "2025-01-15T06:00:00Z",
                    "--output", outFailDir
                ],
                stdout2, stderr2, TestContext.Current.CancellationToken);

            Assert.Equal(1, exitFail);
            Assert.Contains("PARITY_FAILED_DIVERGENCE_EXCEEDED", stderr2.ToString(), StringComparison.Ordinal);
            using JsonDocument failDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outFailDir, "shadow-parity-report.json"), TestContext.Current.CancellationToken));
            Assert.Equal(1, failDoc.RootElement.GetProperty("stopLossMismatchCount").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, true);
            }
        }
    }
}
