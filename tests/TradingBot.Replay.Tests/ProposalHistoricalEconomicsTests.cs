using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ProposalHistoricalEconomicsTests
{
    private static readonly InstrumentId Symbol = new("BTC-USDT-SWAP");
    private static readonly DateTimeOffset Epoch = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static UtcTimestamp T(double h) => new(Epoch.AddHours(h));
    private static EconomicBarObservation Bar(int h, decimal open, decimal high, decimal low, decimal close) =>
        new("b" + h, Symbol, T(h), T(h + 1), T(h + 1), h, new(open), new(high), new(low), new(close));
    private static EconomicReplayPolicy Policy(bool complete = true) => new("test-only", "shared", "v1",
        new(10000m, "USDT"), new(10000m, "USDT"), 1, new(10000m, "USDT"), new(10000m, "USDT"),
        new(new(0.1m), new(0.01m), new(0.01m), new(1m, "USDT")),
        new("explicit", EconomicSpreadSource.ScenarioAssumption, 1m, 0.5m, 0.001m, 0.002m),
        complete ? new(EconomicFundingMode.RequireObserved, T(0), T(10)) : new(EconomicFundingMode.RequireObserved),
        EconomicSameTimestampOrdering.ExitsBeforeEntries);
    private static ProposalHistoricalOrder Market() => new("root:A", "accepted", Symbol, Direction.Long,
        T(0), 100m, 95m, 110m, EconomicExitManagement.Fixed, null, TimeSpan.FromHours(2));

    [Fact]
    public void CommonCandidateYieldsReconciledModelTradeWithRiskAndFunding()
    {
        EconomicBarObservation[] bars = [Bar(0, 100, 999, 1, 100), Bar(1, 100, 103, 98, 101), Bar(2, 101, 112, 100, 109)];
        var funding = new EconomicFundingObservation("settled", Symbol, T(1.5), T(1.5), 999, 0.01m, new(100m));
        var got = ProposalHistoricalEconomics.Evaluate(Market(), bars, Policy(), 7.39m, [funding]);
        Assert.Equal("Closed", got.Disposition);
        var p = Assert.IsType<ModeledEconomicPositionResult>(got.Position);
        Assert.Equal(T(1), p.EnteredAt);
        Assert.Equal(T(3), p.ExitedAt);
        Assert.Equal(1m, p.ModeledQuantity.Value);
        Assert.Equal(10m, p.GrossPnl);
        Assert.Equal(6.58m, p.ModeledNet.Amount);
        Assert.Equal(0.42m, p.Costs.Fees);
        Assert.Equal(1m, p.Costs.Spread);
        Assert.Equal(1m, p.Costs.AdverseSlippage);
        Assert.Equal(1m, p.Costs.Funding);
        Assert.Equal(p.GrossPnl - p.Costs.Total, p.ModeledNet.Amount);
        Assert.Equal(6.58m / 6m, got.NetR);
        Assert.Equal(-0.5m, got.MaeR);
        Assert.Equal(8m / 6m, got.MfeR);
        Assert.True(got.MaximumMarkToMarketDrawdown > 0m);
        Assert.Equal(EconomicValueState.Unknown, p.ActualHistoricalNet.State);
        Assert.Equal(2, p.Fills.Count);
        Assert.Equal(6.58m, got.Marks[^1].Equity.Amount - 10000m);
    }

    [Fact]
    public void PassiveStrictThroughSeparatesExpiredFromMissingAndMarketCannotUseDecisionOpen()
    {
        var order = Market() with { LimitPrice = 99m, EntryTtl = TimeSpan.FromHours(1) };
        var a = ProposalHistoricalEconomics.Evaluate(order, [Bar(0, 100, 105, 99, 100)], Policy(), 100m, []);
        Assert.Equal("NoFill", a.Disposition);
        Assert.Null(a.Position);
        Assert.Null(a.NetR);
        Assert.Equal("Unknown", ProposalHistoricalEconomics.Evaluate(order, [], Policy(), 100m, []).Disposition);
        var market = order with { LimitPrice = null };
        Assert.Equal("Unknown", ProposalHistoricalEconomics.Evaluate(market, [Bar(0, 100, 105, 99, 100)],
            Policy(), 100m, []).Disposition);
    }

    [Fact]
    public void ShortUsesOppositeCostSideAndPositiveFundingRateCreditsTheShort()
    {
        var order = Market() with { Direction = Direction.Short, Stop = 105m, Target = 90m, Variant = "failed" };
        var bars = new[] { Bar(0, 100, 120, 80, 100), Bar(1, 100, 101, 98, 99), Bar(2, 99, 101, 89, 90) };
        var settlement = new EconomicFundingObservation("settled", Symbol, T(1.5), T(1.5), 3, 0.01m, new(100m));
        var got = ProposalHistoricalEconomics.Evaluate(order, bars, Policy(), 7.41m, [settlement]);
        Assert.Equal("Closed", got.Disposition);
        var p = got.Position!;
        Assert.Equal(1m, p.ModeledQuantity.Value);
        Assert.Equal(10m, p.GrossPnl);
        Assert.Equal(-1m, p.Costs.Funding);
        Assert.Equal(8.62m, p.ModeledNet.Amount);
        Assert.Equal(6m, got.InitialPriceRisk);
        Assert.Equal(8.62m / 7.41m, got.BudgetR);
    }

    [Fact]
    public void NativeRatchetTakesEffectAtTheFollowingOpenNotEarlierInThePriorBar()
    {
        var bars = new[] { Bar(0, 100, 102, 98, 100), Bar(1, 100, 102, 98, 100), Bar(2, 100, 102, 98, 100),
            Bar(3, 100, 121, 98, 120), Bar(4, 110, 112, 108, 111) };
        var order = Market() with
        {
            Target = null,
            AdaptiveFrames = new Dictionary<DateTimeOffset, ProposalHistoricalExitFrame>
            {
                [T(4).Value] = new(T(4), 120m, new(Direction.Long, 1, 115m, 2m, true, true, null, null))
            }
        };
        var got = ProposalHistoricalEconomics.Evaluate(order, bars, Policy(), 100m, []);
        Assert.Equal("gap-stop-open", got.Reason);
        Assert.Equal(T(4), got.Position!.ExitedAt);
        Assert.Equal(115m, Assert.Single(got.Position.StopAmendments).NextStop);
        Assert.Equal(110m, got.Position.Fills[^1].ReferencePrice.Value);
    }

    [Fact]
    public void MakerEntryBarCannotEarnAnEarlierTargetButCanCrossProtectiveStop()
    {
        var order = Market() with { LimitPrice = 99m, EntryTtl = TimeSpan.FromHours(1) };
        var result = ProposalHistoricalEconomics.Evaluate(order, [Bar(0, 100, 120, 94, 105)], Policy(), 100m, []);
        Assert.Equal("Closed", result.Disposition);
        Assert.Equal("Stop", result.Reason);
        Assert.Equal(EconomicOrderType.Limit, result.Position!.Fills[0].OrderType);
        Assert.Equal(EconomicLiquidity.Maker, result.Position.Fills[0].Liquidity);
        Assert.Equal(T(1), result.Position.EnteredAt);
        Assert.Equal(T(1), result.Position.ExitedAt);
        Assert.True(result.Position.GrossPnl < 0);
        Assert.Equal(0m, result.MfeR);
    }

    [Fact]
    public void ClosedPositionWithUnknownFundingRetainsGrossOnly()
    {
        var bars = new[] { Bar(0, 100, 101, 99, 100), Bar(1, 100, 112, 98, 110) };
        var p = ProposalHistoricalEconomics.Evaluate(Market(), bars, Policy(false), 100m);
        Assert.Equal("Closed", p.Disposition);
        Assert.True(p.Position!.GrossPnl > 0m);
        Assert.Null(p.Position.ModeledNet.Amount);
        Assert.Null(p.NetR);
        Assert.Null(p.MaximumMarkToMarketDrawdown);
    }

    [Fact]
    public void FundingCannotBeInferredInsidePassiveFillOrIntrabarExit()
    {
        var bars = new[] { Bar(0, 100, 106, 98, 101), Bar(1, 101, 112, 100, 109) };
        var limit = Market() with { LimitPrice = 99m, EntryTtl = TimeSpan.FromHours(1) };
        foreach (double hour in new[] { 0.5, 1.5 })
        {
            var s = new EconomicFundingObservation("settled", Symbol, T(hour), T(hour), 0, 0.01m, new(100m));
            var got = ProposalHistoricalEconomics.Evaluate(limit, bars, Policy(), 100m, [s]);
            Assert.Equal("Closed", got.Disposition);
            Assert.NotNull(got.Position!.GrossPnl);
            Assert.Null(got.Position.ModeledNet.Amount);
            Assert.Null(got.NetR);
        }
    }

    [Fact]
    public void DeferredFundingIsUnknownOnlyWhenRelevantToTheHolding()
    {
        var bars = new[] { Bar(0, 100, 101, 99, 100), Bar(1, 100, 104, 98, 102),
            Bar(2, 111, 112, 100, 110), Bar(3, 110, 111, 109, 110) };
        var lateOutside = new EconomicFundingObservation("out", Symbol, T(2.5), T(6), 0, 0.01m, new(100m));
        var lateInside = new EconomicFundingObservation("in", Symbol, T(1.5), T(6), 1, 0.01m, new(100m));
        var known = ProposalHistoricalEconomics.Evaluate(Market(), bars, Policy(), 7.39m, [lateOutside]);
        Assert.Equal(T(2), known.Position!.ExitedAt);
        Assert.Equal(7.58m, known.Position.ModeledNet.Amount);
        var unknown = ProposalHistoricalEconomics.Evaluate(Market(), bars, Policy(), 7.39m, [lateInside]);
        Assert.Null(unknown.Position!.ModeledNet.Amount);
        Assert.Equal(10m, unknown.Position.GrossPnl);
    }

    [Fact]
    public void GapExitBeforeSettlementAndQuantityCapIsAppliedBeforeVenueFloor()
    {
        var bars = new[] { Bar(0, 100, 101, 99, 100), Bar(1, 100, 104, 99, 101), Bar(2, 92, 108, 90, 102) };
        var eventInsideAfterGap = new EconomicFundingObservation("after", Symbol, T(2.25), T(2.25), 0, 0.04m, new(100m));
        var p = ProposalHistoricalEconomics.Evaluate(Market(), bars, Policy(), 100000m, [eventInsideAfterGap]);
        Assert.Equal("Closed", p.Disposition);
        Assert.Equal("gap-stop-open", p.Reason);
        Assert.Equal(T(2), p.Position!.ExitedAt);
        Assert.Equal(0m, p.Position.Costs.Funding);
        Assert.InRange(p.Position.ModeledQuantity.Value, 1m, 99m);
        Assert.NotNull(p.Position.ModeledNet.Amount);
    }

    [Fact]
    public void NativeHourlyTrailingNeverInterpretsMinuteBarsAsHourly()
    {
        var minute = new EconomicBarObservation("minute", Symbol, T(0), new(Epoch.AddMinutes(1)),
            new(Epoch.AddMinutes(1)), 0, new(100), new(102), new(99), new(101));
        var p = ProposalHistoricalEconomics.Evaluate(Market() with { Exit = EconomicExitManagement.Trailing21 },
            [minute], Policy(), 7.39m, []);
        Assert.Equal("Unknown", p.Disposition);
        Assert.Equal("native-management-clock-requires-hourly-bars", p.Reason);
    }

    [Fact]
    public void NativeFourHourRegimeExitReusesCausalFrameAndNextOpeningPrice()
    {
        var initial = Market() with
        {
            Target = null,
            ReferenceEntry = 100m,
            AdaptiveFrames = new Dictionary<DateTimeOffset, ProposalHistoricalExitFrame>
            {
                [T(4).Value] = new(T(4), 100m, new(Direction.Short, 1, 100m, 2m, false, false, null, null))
            }
        };
        var bars = Enumerable.Range(0, 6).Select(i => Bar(i, i == 4 ? 104m : 100m, 106, 98, 100)).ToArray();
        var p = ProposalHistoricalEconomics.Evaluate(initial, bars, Policy(), 100m, []);
        Assert.Equal("Closed", p.Disposition);
        Assert.Equal("adaptive-regime-next-open", p.Reason);
        Assert.Equal(T(4), p.Position!.ExitedAt);
        Assert.Equal(104m, p.Position.Fills[^1].ReferencePrice.Value);
        var missing = ProposalHistoricalEconomics.Evaluate(initial with
        { AdaptiveFrames = new Dictionary<DateTimeOffset, ProposalHistoricalExitFrame>() }, bars, Policy(), 100m, []);
        Assert.Equal("Unknown", missing.Disposition);
        Assert.Equal("missing-or-late-adaptive-frame", missing.Reason);
        Assert.Null(missing.NetR);
    }

    [Fact]
    public void PessimisticCollisionUsesStopAndCensoringDoesNotBecomeZeroPnl()
    {
        var b0 = Bar(0, 100, 101, 99, 100);
        var both = ProposalHistoricalEconomics.Evaluate(Market(), [b0, Bar(1, 100, 120, 80, 108)], Policy(), 100m, []);
        Assert.Equal("Closed", both.Disposition);
        Assert.Equal(EconomicFillRole.Stop, both.Position!.Fills[^1].Role);
        Assert.True(both.Position.ModeledNet.Amount < 0m);
        var gap = ProposalHistoricalEconomics.Evaluate(Market(), [b0, Bar(1, 100, 103, 98, 102),
            Bar(3, 101, 120, 80, 108)], Policy(), 100m, []);
        Assert.Equal("Unknown", gap.Disposition);
        Assert.Null(gap.Position!.ModeledNet.Amount);
    }

    [Fact]
    public void TimeExitUsesNextEligibleOpenAndPreservesOriginalPublicReplayContract()
    {
        var b0 = Bar(0, 100, 101, 99, 100);
        var b1 = Bar(1, 100, 101, 99, 100);
        var b2 = Bar(2, 104, 120, 80, 100);
        var got = ProposalHistoricalEconomics.Evaluate(Market() with { MaximumHold = TimeSpan.FromHours(1) },
            [b0, b1, b2], Policy(), 100m, []);
        Assert.Equal("declared-time-exit-next-open", got.Reason);
        Assert.Equal(T(2), got.Position!.ExitedAt);
        Assert.Equal(104m, got.Position.Fills[^1].ReferencePrice.Value);
        var market = new EconomicExecutionPolicy(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, TimeSpan.Zero);
        var query = new EconomicPositionRequest("outside-adapter", Symbol, Direction.Long, T(0), 0, new(1m),
            new(100m), new(95m), new(110m), market, market, market, new("fixed", EconomicExitManagement.Fixed));
        var legacy = ModeledEconomicReplayCoordinator.Replay(Policy(), [query], [b0, b1, b2], TestContext.Current.CancellationToken);
        Assert.Equal(EconomicPositionState.Ambiguous, legacy.Positions.Single().State);
    }
}

