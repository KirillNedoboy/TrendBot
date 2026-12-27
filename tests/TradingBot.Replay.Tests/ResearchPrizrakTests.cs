using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchPrizrakTests
{
    private const int Seed = 100;
    private static readonly ResearchPrizrakPolicy Research = new(Pressure: ResearchPrizrakPressure.Disabled,
        ApplyDailyEntryGate: false, ApplyAsymmetricEntryGate: false);

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void DistinguishesLevelEmaAndOverlapWithoutDoubleCounting(Direction side)
    {
        foreach (ResearchPrizrakReturn expected in new[] { ResearchPrizrakReturn.Level, ResearchPrizrakReturn.Ema, ResearchPrizrakReturn.Both })
        {
            ScreenerBar[] bars = Path(side, expected);
            ScreenerBar[] daily = Daily(side);
            var noDelay = Research with { RequirePriceConfirmation = false, RequireVolumeConfirmation = false };
            ResearchPrizrakRetest retest = Assert.Single(ResearchPrizrak.Evaluate(bars[..(Seed + 2)], daily, 0.01m, noDelay).Retests);
            Assert.Equal(expected, retest.Class);
            Assert.Equal(Seed, retest.BreakoutIndex);
            Assert.Equal(Seed + 1, retest.RetestIndex);
            Assert.Equal(side, retest.Side);
            Assert.Equal(side == Direction.Long ? 112m : 88m, retest.PriorExtreme);
            Assert.True(retest.PriorExcursionAtr > 0m);
            foreach (var arm in new[] { ResearchPrizrakReturn.Level, ResearchPrizrakReturn.Ema, ResearchPrizrakReturn.Both })
            {
                var result = ResearchPrizrak.Evaluate(bars[..(Seed + 2)], daily, 0.01m, noDelay with { EligibleReturns = arm });
                Assert.Equal((arm & expected) != 0 ? 1 : 0, result.Decisions.Count);
            }
        }
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 3)]
    [InlineData(true, true, 4)]
    public void FactorialArmsCommitOnFirstEligibleAvailableClose(bool price, bool volume, int cut)
    {
        var bars = Path(Direction.Long, ResearchPrizrakReturn.Level);
        var policy = Research with { RequirePriceConfirmation = price, RequireVolumeConfirmation = volume };
        var daily = Daily(Direction.Long);
        var decision = Assert.Single(ResearchPrizrak.Evaluate(bars, daily, 0.01m, policy).Decisions);
        Assert.Equal(Seed + cut, decision.DecisionIndex);
        Assert.Equal(bars[Seed + cut].CloseTime.Value, decision.KnownUtc);
        Assert.Empty(ResearchPrizrak.Evaluate(bars[..(Seed + cut)], daily, 0.01m, policy).Decisions);
        Assert.Equal(decision, Assert.Single(ResearchPrizrak.Evaluate(bars[..(Seed + cut + 1)], daily, 0.01m, policy).Decisions));
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void ExternalSeedUsesExplicitLevelAndIgnoresAnUnmarkedNativeBreakout(Direction side)
    {
        var bars = Path(side, ResearchPrizrakReturn.Level);
        var daily = Daily(side);
        Assert.Empty(ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research, []).Retests);
        var input = new ResearchPrizrakBreakout(Seed, bars[Seed].CloseTime.Value, side,
            side == Direction.Long ? 101m : 99m, side == Direction.Long ? 112m : 88m);
        var native = ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research);
        var hybrid = ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research, [input]);
        Assert.Equal(native.Decisions, hybrid.Decisions);
        Assert.Single(hybrid.Decisions);
        Assert.Throws<ArgumentException>(() => ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research,
            [input with { KnownUtc = input.KnownUtc.AddTicks(1) }]));
        Assert.Throws<ArgumentException>(() => ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research,
            [input with { Extreme = input.Extreme + 1m }]));
        Assert.Throws<ArgumentException>(() => ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research, [input, input]));
    }

    [Fact]
    public void ProtectiveTouchBeforeConfirmationRejectsEvenWhenPriceAndVolumePass()
    {
        var bars = Path(Direction.Long, ResearchPrizrakReturn.Level);
        bars[Seed + 4] = Candle(Seed + 4, 102m, 108m, 99m, 107m, 20m);
        var result = ResearchPrizrak.Evaluate(bars, Daily(Direction.Long), 0.01m, Research);
        Assert.Single(result.Retests);
        Assert.Empty(result.Decisions);
    }

    [Fact]
    public void IndependentlyConfigurableStructuralInvalidationDoesNotMoveTheAgeBoundary()
    {
        var bars = Path(Direction.Long, ResearchPrizrakReturn.Ema);
        var daily = Daily(Direction.Long);
        Assert.Equal(ResearchPrizrakReturn.Ema,
            Assert.Single(ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research).Retests).Class);
        Assert.Empty(ResearchPrizrak.Evaluate(bars, daily, 0.01m,
            Research with { InvalidateOnCloseThroughLevel = true }).Retests);
    }

    [Fact]
    public void ExitAsymmetryAndTrailingStartDoNotChangeTheInitialStop()
    {
        ResearchSymbolFilters filters = new(0.01m, 0.001m, 0.001m, 1m);
        PrizrakCFrame frame = new(Direction.Long, 1, 100m, 2m, true, true, 102m, 110m);
        Assert.Equal(90m, ResearchPrizrak.NextStop(Direction.Long, 90m, 110m, 109m, frame, filters,
            ResearchPrizrakTrail.AfterClosedBars, true, 2, 3, false));
        Assert.Equal(105m, ResearchPrizrak.NextStop(Direction.Long, 90m, 110m, 109m, frame, filters,
            ResearchPrizrakTrail.AfterClosedBars, true, 3, 3, false));
        Assert.Equal(106m, ResearchPrizrak.NextStop(Direction.Long, 90m, 110m, 109m, frame, filters,
            ResearchPrizrakTrail.Immediate, false, 3, 0, false));
        Assert.Equal(90m, ResearchPrizrak.NextStop(Direction.Long, 90m, 110m, 109m, frame, filters,
            ResearchPrizrakTrail.AfterNewPivot, true, 3, 0, false));
        Assert.Equal(101.70m, ResearchPrizrak.NextStop(Direction.Long, 90m, 110m, 109m, frame, filters,
            ResearchPrizrakTrail.AfterNewPivot, true, 3, 0, true));
        Assert.Equal(90m, ResearchPrizrak.NextStop(Direction.Long, 90m, 110m, 109m, frame, filters,
            ResearchPrizrakTrail.InitialStopOnly, true, 3, 0, true));
        Assert.Equal(93m, ResearchPrizrak.NextStop(Direction.Short, 110m, 90m, 91m, frame, filters,
            ResearchPrizrakTrail.Immediate, true, 3, 0, false));
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void OriginalPressureMatchesExistingRawHybridOnTheDistinguishingFixture(Direction side)
    {
        var bars = Path(side, ResearchPrizrakReturn.Level)[..(Seed + 2)];
        var daily = Daily(side);
        var original = Assert.Single(PrizrakResearch.Evaluate(bars, daily, 0.01m), signal => signal.Variant == PrizrakVariant.Hybrid);
        var candidate = Assert.Single(ResearchPrizrak.Evaluate(bars, daily, 0.01m,
            Research with { Pressure = ResearchPrizrakPressure.Original }).Retests);
        Assert.Equal(original.BarIndex, candidate.RetestIndex);
        Assert.Equal(original.Direction, candidate.Side);
        Assert.Equal(original.Target, candidate.PriorExtreme);
    }

    [Fact]
    public void LateSetupAvailabilityRejectsRatherThanBackdates()
    {
        var bars = Path(Direction.Long, ResearchPrizrakReturn.Level);
        ScreenerBar candle = bars[Seed + 1];
        UtcTimestamp late = new(candle.CloseTime.Value.AddTicks(1));
        bars[Seed + 1] = new(candle.SourceId, candle.Bar, candle.QuoteVolume, late, late, candle.StableSequence);
        Assert.Throws<ArgumentException>(() => ResearchPrizrak.Evaluate(bars, Daily(Direction.Long), 0.01m, Research));
    }

    [Fact]
    public void RetestAfterASecondBreakoutDoesNotMoveTheOriginalAnchorUnlessExplicitlyEnabled()
    {
        var bars = Path(Direction.Long, ResearchPrizrakReturn.Level);
        bars[Seed + 1] = Candle(Seed + 1, 108m, 110m, 107m, 109m, 10m);
        bars[Seed + 2] = Candle(Seed + 2, 110m, 114m, 108m, 113m, 10m);
        bars[Seed + 3] = Candle(Seed + 3, 112m, 113m, 111.8m, 112.5m, 10m);
        var daily = Daily(Direction.Long);
        Assert.Empty(ResearchPrizrak.Evaluate(bars, daily, 0.01m, Research).Retests);
        var refreshed = Assert.Single(ResearchPrizrak.Evaluate(bars, daily, 0.01m,
            Research with { ReplaceOnNewBreakout = true }).Retests);
        Assert.Equal(Seed + 2, refreshed.BreakoutIndex);
        Assert.Equal(112m, refreshed.Level);
        Assert.Equal(114m, refreshed.PriorExtreme);
    }

    [Fact]
    public void ConfirmationExpiresBeforeFourthClose()
    {
        var bars = Path(Direction.Long, ResearchPrizrakReturn.Level);
        bars[Seed + 4] = Candle(Seed + 4, 104m, 105m, 103m, 104m, 10m);
        ScreenerBar[] extended = [.. bars, Candle(Seed + 5, 104m, 110m, 102m, 108m, 40m)];
        var result = ResearchPrizrak.Evaluate(extended, Daily(Direction.Long), 0.01m, Research);
        Assert.Single(result.Retests);
        Assert.Empty(result.Decisions);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void ActualDonchianAcceptedEventFeedsPrizrakAsOfItsClosedSeed(Direction side)
    {
        var bars = Path(side, ResearchPrizrakReturn.Level);
        var daily = Daily(side);
        var decision = Assert.Single(StrategyProposalHybrids.DonchianPrizrak(bars, daily, 0.01m, Research).Decisions);
        Assert.Equal(side, decision.Retest.Side);
        Assert.Equal(Seed, decision.Retest.BreakoutIndex);
        Assert.Equal(Seed + 1, decision.Retest.RetestIndex);
        Assert.Equal(Seed + 4, decision.DecisionIndex);
        Assert.Empty(StrategyProposalHybrids.DonchianPrizrak(bars[..^1], daily, 0.01m, Research).Decisions);
    }

    private static ScreenerBar[] Path(Direction side, ResearchPrizrakReturn kind) =>
        Enumerable.Range(0, Seed + 5).Select(i =>
        {
            (decimal o, decimal h, decimal l, decimal c, decimal v) = i switch
            {
                Seed => (100m, 112m, 100m, 110m, 10m),
                Seed + 1 when kind == ResearchPrizrakReturn.Ema => (100.45m, 100.98m, 100.25m, 100.95m, 10m),
                Seed + 1 when kind == ResearchPrizrakReturn.Both => (101m, 105m, 99.8m, 104m, 10m),
                Seed + 1 => (101m, 105m, 100.8m, 104m, 10m),
                Seed + 2 => (104m, 107m, 103m, 106m, 10m),
                Seed + 3 => (104m, 105m, 102m, 104m, 20m),
                Seed + 4 => (104m, 108m, 103m, 107m, 20m),
                _ => (100m, 101m, 99m, 100m, 10m),
            };
            return side == Direction.Long ? Candle(i, o, h, l, c, v)
                : Candle(i, 200m - o, 200m - l, 200m - h, 200m - c, v);
        }).ToArray();

    private static ScreenerBar[] Daily(Direction side) => Enumerable.Range(0, 18)
        .Select(i => side == Direction.Long
            ? Candle(i, 100m + i, 101m + i, i == 10 ? 90m : 99m + i, 100m + i, 10m, 24)
            : Candle(i, 100m - i, i == 10 ? 110m : 101m - i, 99m - i, 100m - i, 10m, 24)).ToArray();

    private static ScreenerBar Candle(int index, decimal open, decimal high, decimal low, decimal close,
        decimal volume, int hours = 4)
    {
        UtcTimestamp start = new(DateTimeOffset.UnixEpoch.AddHours(index * hours));
        UtcTimestamp end = new(start.Value.AddHours(hours));
        Bar bar = new($"prizrak-{hours}-{index}", new("TESTUSDT"), end, start, end,
            new(open), new(high), new(low), new(close), new(volume));
        return new("synthetic", bar, volume * close, end, end, index + 1);
    }
}

