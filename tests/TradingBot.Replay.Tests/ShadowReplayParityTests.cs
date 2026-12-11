using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ShadowReplayParityTests
{
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = new(2025, 1, 16, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExactMatchAcrossSignalsLevelsAndLaneBCVetoesPassesWithNoExecutionAuthority()
    {
        UtcTimestamp t1 = new(Start.AddHours(2));
        UtcTimestamp t2 = new(Start.AddHours(6));
        ShadowParitySignalRecord[] shadow =
        [
            new("shadow-live", "BTCUSDT", "1h", SetupType.DonchianFlowBreakout, Direction.Long, t1, 95000m, 105000m, false, new(["lane-bc-passed"]), "sig-1"),
            new("shadow-live", "ETHUSDT", "30m", SetupType.FailedBreakoutReclaim, Direction.Short, t2, null, null, true, new(["lane-bc-veto"]), "diag-2")
        ];
        ShadowParitySignalRecord[] replay =
        [
            new("quality-replay", "BTCUSDT", "1h", SetupType.DonchianFlowBreakout, Direction.Long, t1, 95000.5m, 104999.5m, false, new(["ablation-lane-bc-passed"]), "opp-1"),
            new("quality-replay", "ETHUSDT", "30m", SetupType.FailedBreakoutReclaim, Direction.Short, t2, null, null, true, new(["ablation-lane-bc-rejected"]), "opp-2")
        ];

        ShadowParityReport report = ShadowReplayParityEvaluator.Compare(
            Start, End, shadow, replay, new ShadowParityThresholds(maxSignalMismatchFraction: 0.0, maxPriceLevelDivergenceBps: 1.0m, maxLaneBCVetoMismatchFraction: 0.0));

        Assert.Equal(ShadowParityVerdict.Pass, report.Verdict);
        Assert.Equal("PARITY_VERIFIED_NO_EXECUTION_AUTHORITY", report.VerdictText);
        Assert.False(report.AutomaticExecutionAllowed);
        Assert.Equal(2, report.MatchedSignalCount);
        Assert.Equal(0, report.MissingInReplayCount);
        Assert.Equal(0, report.MissingInShadowCount);
        Assert.Equal(0, report.StopLossMismatchCount);
        Assert.Equal(0, report.TakeProfitMismatchCount);
        Assert.Equal(0, report.LaneBCMismatchCount);
        Assert.Empty(report.Mismatches);
        Assert.Empty(report.FailedChecks);
    }

    [Fact]
    public void EmptyIntervalFailsClosedByDefault()
    {
        ShadowParityReport report = ShadowReplayParityEvaluator.Compare(
            Start, End, [], [], new ShadowParityThresholds());

        Assert.Equal(ShadowParityVerdict.FailEmptyInterval, report.Verdict);
        Assert.Equal("PARITY_FAILED_EMPTY_INTERVAL", report.VerdictText);
        Assert.False(report.AutomaticExecutionAllowed);
        Assert.Contains("empty-parity-interval-zero-signals-cannot-pass", report.FailedChecks);
    }

    [Fact]
    public void MissingSignalInReplayOrShadowFailsClosed()
    {
        UtcTimestamp t1 = new(Start.AddHours(2));
        UtcTimestamp t2 = new(Start.AddHours(4));
        ShadowParitySignalRecord[] shadow =
        [
            new("shadow-live", "BTCUSDT", "1h", SetupType.DonchianFlowBreakout, Direction.Long, t1, 95000m, 105000m, false, new([]))
        ];
        ShadowParitySignalRecord[] replay =
        [
            new("quality-replay", "BTCUSDT", "1h", SetupType.DonchianFlowBreakout, Direction.Long, t1, 95000m, 105000m, false, new([])),
            new("quality-replay", "SOLUSDT", "1h", SetupType.DonchianFlowBreakout, Direction.Long, t2, 180m, 220m, false, new([]))
        ];

        ShadowParityReport report = ShadowReplayParityEvaluator.Compare(
            Start, End, shadow, replay, new ShadowParityThresholds(maxSignalMismatchFraction: 0.0));

        Assert.Equal(ShadowParityVerdict.FailDivergenceExceeded, report.Verdict);
        Assert.Equal(1, report.MatchedSignalCount);
        Assert.Equal(1, report.MissingInShadowCount);
        Assert.Equal(0.5, report.SignalMismatchFraction);
        Assert.Contains(report.Mismatches, m => m.Kind == ShadowParityMismatchKind.MissingInShadow && m.Symbol == "SOLUSDT");
    }

    [Fact]
    public void StopLossOrTakeProfitDivergenceAboveThresholdFailsClosed()
    {
        UtcTimestamp t1 = new(Start.AddHours(3));
        ShadowParitySignalRecord[] shadow =
        [
            new("shadow-live", "BTCUSDT", "1h", SetupType.DonchianFlowBreakout, Direction.Long, t1, 100000m, 110000m, false, new([]))
        ];
        // SL differs by 100 / 100000 = 10 bps > 1.0 bps threshold!
        ShadowParitySignalRecord[] replay =
        [
            new("quality-replay", "BTCUSDT", "1h", SetupType.DonchianFlowBreakout, Direction.Long, t1, 99900m, 110000m, false, new([]))
        ];

        ShadowParityReport report = ShadowReplayParityEvaluator.Compare(
            Start, End, shadow, replay, new ShadowParityThresholds(maxPriceLevelDivergenceBps: 1.0m));

        Assert.Equal(ShadowParityVerdict.FailDivergenceExceeded, report.Verdict);
        Assert.Equal(1, report.StopLossMismatchCount);
        Assert.Equal(10m, report.MaxObservedStopLossBps);
        Assert.Equal(0, report.TakeProfitMismatchCount);
        Assert.Contains(report.Mismatches, m => m.Kind == ShadowParityMismatchKind.StopLossDivergence);
    }

    [Fact]
    public void LaneBCVetoDisagreementFailsClosed()
    {
        UtcTimestamp t1 = new(Start.AddHours(5));
        ShadowParitySignalRecord[] shadow =
        [
            new("shadow-live", "ETHUSDT", "30m", SetupType.FailedBreakoutReclaim, Direction.Long, t1, 3000m, 3200m, true, new(["lane-bc-veto"]))
        ];
        ShadowParitySignalRecord[] replay =
        [
            new("quality-replay", "ETHUSDT", "30m", SetupType.FailedBreakoutReclaim, Direction.Long, t1, 3000m, 3200m, false, new(["ablation-lane-bc-passed"]))
        ];

        ShadowParityReport report = ShadowReplayParityEvaluator.Compare(
            Start, End, shadow, replay, new ShadowParityThresholds(maxLaneBCVetoMismatchFraction: 0.0));

        Assert.Equal(ShadowParityVerdict.FailDivergenceExceeded, report.Verdict);
        Assert.Equal(1, report.LaneBCMismatchCount);
        Assert.Equal(1.0, report.LaneBCVetoMismatchFraction);
        Assert.Contains(report.Mismatches, m => m.Kind == ShadowParityMismatchKind.LaneBCVetoDivergence);
    }
}
