using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class RevisedSignalSetupTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(SetupType.FlowAtrRecovery, Direction.Long)]
    [InlineData(SetupType.FlowStochasticRecovery, Direction.Long)]
    [InlineData(SetupType.FlowRsiRecovery, Direction.Long)]
    [InlineData(SetupType.FlowAtrRecovery, Direction.Short)]
    [InlineData(SetupType.FlowStochasticRecovery, Direction.Short)]
    [InlineData(SetupType.FlowRsiRecovery, Direction.Short)]
    public void RecoveryNeedsStructuralReactionAndIntactHtfAndSurvivesRestart(SetupType family, Direction direction)
    {
        var (local, higher, state) = Fixture(family, direction);
        RevisedSetupInput recovered = new(local, higher, 50m, null, new([]));
        RevisedSetupEvaluation observed = RevisedSignalSetupEvaluator.Apply(state, recovered, state.Policy);
        RevisedSetupCandidate candidate = Assert.Single(observed.Candidates);
        Assert.Equal(state.Patterns[0].DetectedBar, candidate.DetectedBar);
        Assert.Equal(state.Patterns[0].Level, candidate.Invalidation);
        Assert.False(candidate.AutomaticExecutionAllowed);
        RevisedSetupSnapshot restored = CoreJsonSerializer.Deserialize<RevisedSetupSnapshot>(CoreJsonSerializer.Serialize(state));
        Assert.Equal(CoreJsonSerializer.Serialize(observed), CoreJsonSerializer.Serialize(RevisedSignalSetupEvaluator.Apply(restored, recovered, state.Policy)));
        Assert.Equal(SignalScenarioTransitionStatus.Duplicate,
            RevisedSignalSetupEvaluator.Apply(observed.Snapshot, recovered, state.Policy).Status);
        decimal extreme = direction == Direction.Long ? 10m : 90m;
        Assert.Empty(RevisedSignalSetupEvaluator.Apply(state, recovered with { WaveValue = extreme }, state.Policy).Candidates);
        Assert.Empty(RevisedSignalSetupEvaluator.Apply(state, recovered with { Higher = higher with { Direction = direction == Direction.Long ? StructuralDirection.Down : StructuralDirection.Up } }, state.Policy).Candidates);
        Assert.Empty(RevisedSignalSetupEvaluator.Apply(state, recovered with { Higher = higher with { ActiveZones = new([]) } }, state.Policy).Candidates);
        Assert.Empty(RevisedSignalSetupEvaluator.Apply(state, recovered with { QualityReasons = new(["observed-gap"]) }, state.Policy).Candidates);
    }

    [Fact]
    public void GapResetsPendingAndConflictingDuplicateDoesNotMutateIt()
    {
        var (local, higher, state) = Fixture(SetupType.FlowAtrRecovery, Direction.Long);
        RevisedSetupInput input = new(local, higher, 50m, null, new([]));
        RevisedSetupEvaluation gap = RevisedSignalSetupEvaluator.Apply(state with { LastClosedAt = new(Start.AddDays(-1)) }, input, state.Policy);
        Assert.Empty(gap.Candidates);
        Assert.Contains("pattern-history-gap-resets-pending", gap.Diagnostics);
        RevisedSetupEvaluation applied = RevisedSignalSetupEvaluator.Apply(state, input, state.Policy);
        RevisedSetupEvaluation conflict = RevisedSignalSetupEvaluator.Apply(applied.Snapshot, input with { WaveValue = 51m }, state.Policy);
        Assert.Equal(SignalScenarioTransitionStatus.IdentityConflict, conflict.Status);
        Assert.Equal(applied.Snapshot, conflict.Snapshot);
    }

    [Fact]
    public void DonchianHtfResearchRecordIsVersionedAndDoesNotReplaceLegacyProvenance()
    {
        var (local, higher, state) = Fixture(SetupType.DonchianFlowBreakout, Direction.Long, "30m");
        StructuralZone zone = state.Patterns[0].Level;
        RevisedSetupCandidate candidate = new("donchian-htf-research-v1", SetupType.DonchianFlowBreakout, Direction.Long,
            state.Patterns[0].DetectedBar, local.Timeline.Frames[^1].Bar, zone, zone, "fixture-confirmation");
        var result = RevisedSignalRecordFactory.Create(candidate, local, higher, new string('a', 64));
        Assert.Equal(SignalProvenance.HtfDonchianFormatVersion, result.Evidence.Provenance.FormatVersion);
        Assert.Contains(result.Evidence.Provenance.InputReferences, input => input.Role == SignalInputRole.HigherTimeframe);
        result.Evidence.ValidateFor(result.Signal.Identity);
        Assert.Equal(result.Signal.RecordHash, CoreJsonSerializer.Deserialize<SignalRecord>(CoreJsonSerializer.Serialize(result.Signal)).RecordHash);
        Assert.Throws<ArgumentException>(() => SignalProvenance.CreateWithHtfDonchian("fixture", new string('a', 64), local.Timeline.Cursor,
            local.Timeline.Cursor, result.Evidence.Provenance.InputReferences.Where(input => input.Role == SignalInputRole.Setup)));
    }

    private static (MarketStructureEvidence Local, MarketStructureEvidence Higher, RevisedSetupSnapshot State) Fixture(
        SetupType family, Direction direction, string timeframe = "15m")
    {
        int minutes = timeframe == "30m" ? 30 : 15;
        ScreenerBar[] bars = Enumerable.Range(0, 36).Select(i => Bar(i, minutes, direction)).ToArray();
        ScreenerBar[] htf = Enumerable.Range(0, 9).Select(i => Bar(i, 60, direction)).ToArray();
        CausalEventCursor cut = new(bars[^1].CloseTime, 1000);
        PriceContextFeatureConfiguration config = new(timeframe, "1h", new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 1, 2, PriceContextMovingAverageKind.Ema, 1, null, null, null);
        PriceContextFeatureInput input = new("fixture", new("TESTUSDT"), timeframe, bars[0].Bar.OpenTime, bars,
            "1h", htf[0].Bar.OpenTime, htf, []);
        MarketStructureEvidence local = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, false));
        MarketStructureEvidence higher = MarketStructureEvaluator.Evaluate(PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, true));
        decimal price = direction == Direction.Long ? 99m : 101m;
        StructuralZone zone = new("confirmed-anchor", "fixture", "fixture", timeframe,
            direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance,
            price, price - 0.5m, price + 0.5m, bars[0].Bar.OpenTime, bars[1].CloseTime, bars[1].CloseTime, 2,
            bars[1].CloseTime, 2, true, "closed-structural-break");
        local = local with
        {
            Timeline = local.Timeline with
            {
                State = PriceContextFeatureState.Ready,
                Frames = new(local.Timeline.Frames.Select(frame => frame with { CertainBefore = true }))
            },
            Atr = 2m,
            ActiveZones = new([zone])
        };
        higher = higher with
        {
            Timeline = higher.Timeline with { State = PriceContextFeatureState.Ready },
            Direction = direction == Direction.Long ? StructuralDirection.Up : StructuralDirection.Down,
            ActiveZones = new([zone with { Timeframe = "1h" }])
        };
        ImmutableValueList<string> tf = new([timeframe]);
        SignalResearchStrategyPolicy research = new(1, "fixture", tf, tf, tf, tf, tf, tf, tf, tf, 96, 14, 3, 30m, 70m, 2m, 14);
        RevisedSetupPolicy policy = new("fixture-revised", family, research, 0.1m, RevisedContextMode.TrendAligned, RevisedFlowMode.TrendPullback, null);
        RevisedSetupSnapshot state = RevisedSetupSnapshot.Initial(new("TESTUSDT"), timeframe, policy) with
        {
            Steps = 10,
            Cursor = new(bars[^2].CloseTime, bars[^2].StableSequence),
            LastClosedAt = bars[^1].Bar.OpenTime,
            Patterns = new([new(direction, RevisedPatternPhase.AwaitingRecovery, bars[^2], bars[^2], zone, zone, 10)])
        };
        return (local, higher, state);
    }

    private static ScreenerBar Bar(int index, int minutes, Direction direction)
    {
        UtcTimestamp open = new(Start.AddMinutes(index * minutes)), close = new(open.Value.AddMinutes(minutes));
        bool longSide = direction == Direction.Long;
        Bar bar = new($"fixture-{minutes}-{index}", new("TESTUSDT"), close, open, close,
            new(100m), new(102m), new(98m), new(longSide ? 101m : 99m), new(1m));
        return new("fixture", bar, 100m, close, close, index + 1);
    }
}
