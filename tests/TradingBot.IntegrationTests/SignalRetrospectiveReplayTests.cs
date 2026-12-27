using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalRetrospectiveReplayTests
{
    [Fact]
    public void FrozenNativeReplayRetainsBaselineAndConservativeNextOpenAmbiguity()
    {
        string repo = TestRepositoryPaths.FindRoot();
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(repo, "configs/signal-only.donchian-flow.example.json"));
        SignalQualityStudyPolicy quality = CoreJsonSerializer.Deserialize<SignalQualityStudyPolicy>(File.ReadAllText(Path.Combine(repo, "configs/signal-quality.shadow.example.json")));
        DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        List<(int Hours, int Duration, int Index)> schedule = [];
        for (int i = 0; i < 160; i++) schedule.Add((i, 1, i));
        for (int i = 0; i < 40; i++) schedule.Add((i * 4, 4, i));
        List<ScreenerBar> setup = [], higher = [];
        List<ReplayEnvelope> events = [];
        foreach (var point in schedule.OrderBy(point => point.Hours + point.Duration).ThenByDescending(point => point.Duration))
        {
            UtcTimestamp open = new(start.AddHours(point.Hours)), close = new(open.Value.AddHours(point.Duration));
            bool signal = point.Duration == 1 && point.Index == 155;
            Bar bar = new($"fixture:{point.Duration}:{point.Index}", new("BTCUSDT"), close, open, close,
                new(100m), new(signal ? 104m : 102m), new(98m), new(101m), new(signal ? 3m : 1m));
            ScreenerBar item = new("official-binance-archive", bar, 100m, close, close, events.Count + 1);
            (point.Duration == 1 ? setup : higher).Add(item);
            events.Add(new("fixture", new(bar, close, close, item.StableSequence, new(close.Value.AddMilliseconds(-1)))));
        }
        FrozenResearchManifest manifest = FrozenResearchManifest.Create("fixture", "fixture", "synthetic-native-fixture",
            ["BTCUSDT"], [], events, "fixture", [new("fixture", "explicit")], [new("fixture", "explicit")],
            "no-orders", "OHLC-reference-not-fills", ["same-bar-order-unknown"]);
        SignalStudyManifest study = SignalStudyManifest.Create("fixture",
            Enum.GetValues<SignalStudyInputKind>().Select(kind => SignalStudyHashDeclaration.Unknown(kind, "synthetic-fixture-not-OOS-evidence")),
            Enum.GetValues<SignalStudyCriterionKind>().Select(kind => SignalStudyCriterionDeclaration.Unknown(kind, "synthetic-fixture")),
            SignalStudyTemporalSplitPlan.Unknown("fixture"), SignalStudyTrialRegistry.Unknown("fixture"));
        SignalResearchPeriod period = new("fixture", setup[155].CloseTime.Value, setup[155].CloseTime.Value.AddDays(6));
        SignalRetrospectiveRequest request = new("signal-retrospective-v1", Path.Combine(repo, "configs/signal-only.flow-25.example.json"),
            Path.Combine(repo, "configs/signal-quality.shadow.example.json"), Path.Combine(repo, "configs/signal-only.donchian-flow.example.json"),
            7, 1, 96, 525, 10000, new("fixture-shadow", 14, 2), new([period]));
        ImmutableValueList<SignalResearchTrial> trials = new(SignalRetrospectiveProtocol.Trials(baseline.ResearchStrategies!, baseline.PriceLevelsPolicy!, donchian.DonchianFlowPolicy!.BodyFloor)
            .Where(trial => trial.Family == SetupType.DonchianFlowBreakout && (trial.Baseline || trial.Version == "donchian-structural-space-v1")));
        string directory = Path.Combine(Path.GetTempPath(), "trendbot-replay-" + Guid.NewGuid().ToString("N"));
        List<SignalResearchObservation> records = [];
        try
        {
            SignalRetrospectiveCommand.ReplayCell(new(period, "BTCUSDT", "1h", new(setup), new(higher), new(events), manifest, study),
                request, baseline, quality, trials, directory, records, TestContext.Current.CancellationToken);
            SignalResearchObservation observed = Assert.Single(records, row => row.Trial == "baseline-DonchianFlowBreakout-v1");
            Assert.Equal(setup[155].ClosedValueAvailableAt, observed.ConfirmedAt);
            Assert.Equal(101m, observed.EntryReference);
            Assert.Equal(98m, observed.StopLoss);
            Assert.Equal(102m, observed.TakeProfit);
            ResearchHoldingOutcome outcome = Assert.Single(observed.HoldingOutcomes, item => item.PolicyVersion == "ohlc-reference-FixedTarget-v1");
            Assert.Equal(100m, outcome.Entry);
            Assert.Equal(ResearchHoldingState.Ambiguous, outcome.State);
            Assert.Null(outcome.GrossPriceReturnPercent);
            Assert.Null(outcome.NetPriceReturnPercent);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
