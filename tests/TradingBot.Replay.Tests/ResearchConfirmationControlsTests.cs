using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchConfirmationControlsTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset EndTrain = Start.AddDays(10);
    private static readonly DateTimeOffset Eval = Start.AddDays(12);
    private static readonly ConfirmationControlStratum Long = new("TEST-USDT-SWAP", Direction.Long, ConfirmationRegime.Aligned);
    private static readonly string Seed = new('0', 64);
    private static readonly string Parent = new('1', 64);

    [Fact]
    public void ThinningMatchesProtocolHashAndExactRationalThreshold()
    {
        var rows = Enumerable.Range(2, 4).Select((x, i) => Train(x, true, i < 2, i < 2 ? 1 : null)).ToArray();
        var eventual = new ConfirmationControlEvent(Parent, Long, Eval, true);
        var half = Fit(rows).Thin(eventual, Seed);
        Assert.Equal(0xaa84dac649001fecUL, half.Draw);
        Assert.False(half.Retained);
        var threeQuarters = Fit([.. rows[..3], rows[3] with { Mask13Intent = true, RawConfirmationLag = 1 }])
            .Thin(eventual, Seed);
        Assert.True(threeQuarters.Retained);
        Assert.Equal(half.Draw, threeQuarters.Draw);
        Assert.Equal(half, Fit(rows.Reverse().ToArray()).Thin(eventual, Seed));
        Assert.False(Fit(rows).Thin(eventual with { ImmediateControlEligible = false }, Seed).Retained);
    }

    [Fact]
    public void FitRejectsFutureLateDuplicateAndInconsistentLabels()
    {
        var row = Train(2, true, false, null);
        Assert.Throws<ArgumentException>(() => Fit([row, row]));
        Assert.Throws<ArgumentException>(() => Fit([row]).Thin(new(Parent, Long, Eval, true), Parent));
        Assert.Throws<ArgumentException>(() => Fit([row with { HorizonEnd = EndTrain, LabelsAvailableAt = EndTrain }]));
        Assert.Throws<ArgumentException>(() => Fit([row with { LabelsAvailableAt = EndTrain.AddTicks(1) }]));
        Assert.Throws<ArgumentException>(() => Fit([row with { Mask13Intent = true }]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Fit([row])
            .Thin(new(Parent, Long, Eval.AddTicks(-1), true), Seed));
    }

    [Fact]
    public void AdequatelySupportedImpossibleRateIsNotClippedOrPooled()
    {
        var fit = Fit([Train(2, true, true, 1), Train(3, false, true, 1)]);
        var decision = fit.Thin(new(Parent, Long, Eval, true), Seed);
        Assert.Equal(ConfirmationControlStatus.Unreachable, decision.Status);
        Assert.Null(decision.Retained);
        Assert.Null(decision.Draw);
        Assert.Equal(ConfirmationPool.Exact, decision.Fit!.Pool);
    }

    [Fact]
    public void FallbackRequiresOwnSideAndUnknownIsNotNeutral()
    {
        var fit = Fit([Train(2, true, false, null), Train(3, true, true, 1)]);
        var otherInstrument = Long with { Instrument = "NEW-USDT-SWAP" };
        Assert.Equal(ConfirmationPool.Side, fit.Thin(new(Parent, otherInstrument, Eval, true), Seed).Fit!.Pool);
        Assert.Equal(ConfirmationControlStatus.MissingSupport,
            fit.MatchDelay(new(Parent, Long with { Side = Direction.Short }, Eval, true), Seed).Status);
        Assert.Equal(ConfirmationControlStatus.UnknownRegime,
            fit.MatchDelay(new(Parent, Long with { Regime = ConfirmationRegime.Unknown }, Eval, true), Seed).Status);
    }

    [Fact]
    public void DelayPlanIsFrozenAndReplacementWinsAtChosenCut()
    {
        var fit = Fit([Train(2, true, false, 2), Train(3, false, false, 2)]);
        var plan = fit.MatchDelay(new(Parent, Long, Eval, false), Seed);
        Assert.Equal(2, plan.TargetLag);
        Assert.Equal(ConfirmationControlStatus.Deterministic, plan.Status);
        var start = new ConfirmationDelayProgress(ConfirmationDelayState.Waiting, 0);
        Assert.Throws<ArgumentException>(() => ResearchConfirmationControls.Advance(plan, start, new(2, false, false, true)));
        var first = ResearchConfirmationControls.Advance(plan, start, new(1, false, false, false));
        Assert.Equal(ConfirmationDelayState.Waiting, first.State);
        Assert.Equal(ConfirmationDelayState.Replaced,
            ResearchConfirmationControls.Advance(plan, first, new(2, true, true, true)).State);
        Assert.Equal(ConfirmationDelayState.Cancelled,
            ResearchConfirmationControls.Advance(plan, first, new(2, false, true, true)).State);
        Assert.Equal(ConfirmationDelayState.Eligible,
            ResearchConfirmationControls.Advance(plan, first, new(2, false, false, true)).State);
        Assert.Equal(ConfirmationDelayState.Filtered,
            ResearchConfirmationControls.Advance(plan, first, new(2, false, false, false)).State);
        Assert.Equal(plan, fit.MatchDelay(new(Parent, Long, Eval, true), Seed));
    }

    [Fact]
    public void NoRawTriggerMassProducesWithheldNotAnArbitraryMaximumDelay()
    {
        var plan = Fit([Train(2, true, false, null)]).MatchDelay(new(Parent, Long, Eval, true), Seed);
        Assert.Equal(ConfirmationDelayState.Withheld, plan.InitialState);
        Assert.Null(plan.TargetLag);
        Assert.Throws<ArgumentException>(() => ResearchConfirmationControls.Advance(plan,
            new(ConfirmationDelayState.Withheld, 0), new(1, false, false, true)));
    }

    private static ResearchConfirmationControls Fit(IReadOnlyList<ConfirmationTrainingEvent> rows) =>
        ResearchConfirmationControls.Freeze(rows, EndTrain, Eval, 1, 1, 0, [Seed]);

    private static ConfirmationTrainingEvent Train(int id, bool arm9, bool arm13, int? lag) =>
        new(new((char)('0' + id), 64), Long, Start, Start.AddDays(1), Start.AddDays(2), arm9, arm13, lag);
}
