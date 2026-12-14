using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class SignalNetHoldingEvaluatorTests
{
    private static readonly DateTimeOffset BaseTime = new(2024, 3, 1, 6, 0, 0, TimeSpan.Zero);

    private static ResearchSymbolFilters FineFilters() => new(0.0001m, 0.001m, 0.001m, 5m);
    private static ResearchSizingPolicy StandardSizing() => new(10_000m, 0.01m, 5_000m);

    private static ResearchExecutionCostProfile TakerProfile(decimal stress = 1.0m) => new(
        "vip0-taker-v1",
        makerFeeBps: 2m,
        takerFeeBps: 5m,
        halfSpreadBps: 2m,
        new ResearchVolatilitySlippageModel(1m, 0.10m),
        ResearchLiquidityRole.Taker,
        ResearchLiquidityRole.Taker,
        ResearchLiquidityRole.Taker,
        stress);

    private static ResearchFundingSeries VerifiedEmptyMarchFunding() =>
        new("BTCUSDT", new(["2024-03"]), new([]));

    private static ResearchHoldingPolicy Holding(ResearchHoldingExit exit, int hours = 24) =>
        new("net-v2-" + exit, exit, TimeSpan.FromHours(hours), 0.5m, null);

    [Theory]
    [InlineData(Direction.Long, 95, 110)]
    [InlineData(Direction.Short, 105, 90)]
    public void IntrabarCollisionResolvesToStopUnderPessimisticPolicyAndStaysAmbiguousUnderLegacy(
        Direction direction, decimal stop, decimal target)
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 115m, 85m, 102m)
        ];
        decimal?[] atrs = [2m, 5m];
        UtcTimestamp confirmedAt = bars[0].CloseTime;

        ResearchNetHoldingOutcome pessimistic = SignalNetHoldingEvaluator.Evaluate(
            direction, confirmedAt, stop, target, bars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), FineFilters(), StandardSizing(), VerifiedEmptyMarchFunding(),
            IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal(ResearchNetOutcomeState.Closed, pessimistic.State);
        Assert.True(pessimistic.IntrabarCollisionOccurred);
        Assert.Equal("intrabar-collision-resolved-pessimistic-stop", pessimistic.Reason);
        Assert.True(pessimistic.NetQuotePnl < 0m);
        Assert.True(pessimistic.NetRMultiple < 0m);

        ResearchNetHoldingOutcome ambiguous = SignalNetHoldingEvaluator.Evaluate(
            direction, confirmedAt, stop, target, bars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), FineFilters(), StandardSizing(), VerifiedEmptyMarchFunding(),
            IntrabarCollisionPolicy.AmbiguousUnknown);

        Assert.Equal(ResearchNetOutcomeState.Ambiguous, ambiguous.State);
        Assert.True(ambiguous.IntrabarCollisionOccurred);
        Assert.Null(ambiguous.NetQuotePnl);
    }

    [Fact]
    public void ExitUsesPriorClosedBarCausalAtrNotEntryAtrAndNotUnclosedTriggerBarAtr()
    {
        // bar 0 (decision bar): ATR = 1.0 -> entry slippage on bar 1 open uses ATR = 1.0
        // bar 1 (entry bar): ATR = 4.0 -> closes before bar 2 starts
        // bar 2 (exit bar): hits SL 95; ATR = 99.0 on bar 2 MUST NOT be leaked into exit slippage!
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 102m, 98m, 101m),
            Bar(2, 101m, 101m, 94m, 96m)
        ];
        decimal?[] atrsWithLowBar2 = [1m, 4m, 1m];
        decimal?[] atrsWithHugeBar2 = [1m, 4m, 99m];
        decimal?[] atrsWithDifferentBar1 = [1m, 8m, 1m];

        ResearchNetHoldingOutcome runA = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 120m, bars, atrsWithLowBar2,
            Holding(ResearchHoldingExit.FixedTarget), TakerProfile(), FineFilters(), StandardSizing(),
            VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);

        ResearchNetHoldingOutcome runB = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 120m, bars, atrsWithHugeBar2,
            Holding(ResearchHoldingExit.FixedTarget), TakerProfile(), FineFilters(), StandardSizing(),
            VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);

        ResearchNetHoldingOutcome runC = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 120m, bars, atrsWithDifferentBar1,
            Holding(ResearchHoldingExit.FixedTarget), TakerProfile(), FineFilters(), StandardSizing(),
            VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal(ResearchNetOutcomeState.Closed, runA.State);
        // Changing bar 2 (trigger bar) ATR has ZERO effect (no lookahead)
        Assert.Equal(runA.Costs.Slippage, runB.Costs.Slippage);
        Assert.Equal(runA.NetQuotePnl, runB.NetQuotePnl);
        // Changing bar 1 (last closed bar before exit) ATR strictly increases exit slippage (not stuck on entry ATR)
        Assert.True(runC.Costs.Slippage > runA.Costs.Slippage);
        Assert.True(runC.NetQuotePnl < runA.NetQuotePnl);
    }

    [Fact]
    public void ExactNetPnlIdentityFeesOnActualEntryAndExitNotionalAndStressMultipliers()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 112m, 99m, 110m)
        ];
        decimal?[] atrs = [2m, 2m];

        ResearchNetHoldingOutcome base10 = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(1.0m), FineFilters(), StandardSizing(), VerifiedEmptyMarchFunding(),
            IntrabarCollisionPolicy.PessimisticStopFirst);

        ResearchNetHoldingOutcome stress15 = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(1.5m), FineFilters(), StandardSizing(), VerifiedEmptyMarchFunding(),
            IntrabarCollisionPolicy.PessimisticStopFirst);

        ResearchNetHoldingOutcome stress20 = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(2.0m), FineFilters(), StandardSizing(), VerifiedEmptyMarchFunding(),
            IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal(ResearchNetOutcomeState.Closed, base10.State);
        Assert.NotNull(base10.EnteredAtUtc);
        Assert.NotNull(base10.ExitedAtUtc);
        Assert.NotNull(base10.EntryNotional);
        Assert.NotNull(base10.NetQuotePnl);
        Assert.NotNull(base10.NetReturnOnNotional);
        Assert.NotNull(base10.NetRMultiple);

        // Exact algebraic accounting identity
        Assert.Equal(base10.GrossQuotePnl!.Value - base10.Costs.Total, base10.NetQuotePnl!.Value);
        Assert.Equal(base10.NetQuotePnl.Value / base10.EntryNotional!.Value, base10.NetReturnOnNotional!.Value);
        decimal expectedRisk = Math.Abs(base10.EntryFillPrice!.Value - base10.InitialQuantizedStop!.Value) * base10.Quantity!.Value;
        Assert.Equal(base10.NetQuotePnl.Value / expectedRisk, base10.NetRMultiple!.Value);

        // Fees are computed separately on entry notional and exit notional (5 bps each)
        decimal expectedEntryFee = base10.Quantity.Value * base10.EntryFillPrice.Value * 0.0005m;
        Assert.True(base10.Costs.Fees > expectedEntryFee * 2m); // exit notional > entry notional on winning long

        // Stress 1.5x and 2.0x monotonically reduce Net PnL while fee rate stays 1.0x
        Assert.True(base10.NetQuotePnl > stress15.NetQuotePnl);
        Assert.True(stress15.NetQuotePnl > stress20.NetQuotePnl);
        Assert.True(stress20.Costs.Spread > stress15.Costs.Spread);
        Assert.True(stress15.Costs.Spread > base10.Costs.Spread);
        Assert.True(stress20.Costs.Slippage > stress15.Costs.Slippage);
        Assert.True(stress15.Costs.Slippage > base10.Costs.Slippage);
    }

    [Theory]
    [InlineData(Direction.Long, 95, 110, 110, 110.5)]
    [InlineData(Direction.Short, 105, 90, 90, 89.5)]
    public void MakerTargetRequiresStrictThroughAndPaysZeroSpreadAndZeroSlippage(
        Direction direction, decimal stop, decimal target, decimal exactTouchExtreme, decimal strictThroughExtreme)
    {
        bool isLong = direction == Direction.Long;
        ScreenerBar[] touchOnlyBars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, isLong ? exactTouchExtreme : 101m, isLong ? 99m : exactTouchExtreme, 100m)
        ];
        ScreenerBar[] throughBars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, isLong ? strictThroughExtreme : 101m, isLong ? 99m : strictThroughExtreme, 100m)
        ];
        decimal?[] atrs = [1m, 1m];

        ResearchExecutionCostProfile makerTargetProfile = new(
            "vip0-maker-tp-v1", 2m, 5m, 2m, new ResearchVolatilitySlippageModel(1m, 0.1m),
            ResearchLiquidityRole.Taker, ResearchLiquidityRole.Maker, ResearchLiquidityRole.Taker);

        // Exact touch does NOT fill Maker limit target -> Censored at end of data
        ResearchNetHoldingOutcome touchResult = SignalNetHoldingEvaluator.Evaluate(
            direction, touchOnlyBars[0].CloseTime, stop, target, touchOnlyBars, atrs,
            Holding(ResearchHoldingExit.FixedTarget), makerTargetProfile, FineFilters(),
            StandardSizing(), VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);
        Assert.Equal(ResearchNetOutcomeState.Censored, touchResult.State);

        // Strict-through fills Maker target with 0 exit spread & 0 exit slippage, and 2 bps exit fee
        ResearchNetHoldingOutcome throughResult = SignalNetHoldingEvaluator.Evaluate(
            direction, throughBars[0].CloseTime, stop, target, throughBars, atrs,
            Holding(ResearchHoldingExit.FixedTarget), makerTargetProfile, FineFilters(),
            StandardSizing(), VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);
        Assert.Equal(ResearchNetOutcomeState.Closed, throughResult.State);

        // Compare against Taker target on touch-only bar: Taker DOES fill on exact touch
        ResearchNetHoldingOutcome takerTouchResult = SignalNetHoldingEvaluator.Evaluate(
            direction, touchOnlyBars[0].CloseTime, stop, target, touchOnlyBars, atrs,
            Holding(ResearchHoldingExit.FixedTarget), TakerProfile(), FineFilters(),
            StandardSizing(), VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);
        Assert.Equal(ResearchNetOutcomeState.Closed, takerTouchResult.State);

        // Maker target has strictly lower total costs than Taker target on identical throughBars
        ResearchNetHoldingOutcome takerThrough = SignalNetHoldingEvaluator.Evaluate(
            direction, throughBars[0].CloseTime, stop, target, throughBars, atrs,
            Holding(ResearchHoldingExit.FixedTarget), TakerProfile(), FineFilters(),
            StandardSizing(), VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);
        Assert.True(throughResult.Costs.Fees < takerThrough.Costs.Fees);
        Assert.True(throughResult.Costs.Spread < takerThrough.Costs.Spread);
        Assert.True(throughResult.Costs.Slippage < takerThrough.Costs.Slippage);
    }

    [Fact]
    public void FundingAccruesOnCloseProxyWithJitterBoundaryAndFailsClosedOnMissingCoverage()
    {
        // Bar 0: [06:00, 07:00), close = 100
        // Bar 1: [07:00, 08:00), open = 100, close = 105 (entered at 07:00)
        // Bar 2: [08:00, 09:00), open = 105, hits target 110 (exited at 09:00)
        // Funding events with Binance ms jitter:
        // - 06:59:59.999 -> normalized 07:00:00 (== enteredAt -> EXCLUDED by enteredAt < fundingTime)
        // - 08:00:00.001 -> normalized 08:00:00 (in (07:00, 09:00] -> INCLUDED, accrued on bar 1 close = 105!)
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 106m, 99m, 105m),
            Bar(2, 105m, 112m, 104m, 111m)
        ];
        decimal?[] atrs = [1m, 1m, 1m];

        long rawAtEntry = new DateTimeOffset(2024, 3, 1, 6, 59, 59, 999, TimeSpan.Zero).ToUnixTimeMilliseconds();
        long rawDuringHold = new DateTimeOffset(2024, 3, 1, 8, 0, 0, 1, TimeSpan.Zero).ToUnixTimeMilliseconds();
        ResearchFundingSeries funding = new("BTCUSDT", new(["2024-03"]), new([
            ResearchFundingRateObservation.Create("BTCUSDT", rawAtEntry, 1, 0.01m),
            ResearchFundingRateObservation.Create("BTCUSDT", rawDuringHold, 1, 0.001m)
        ]));

        ResearchNetHoldingOutcome longResult = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 90m, 110m, bars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), FineFilters(), StandardSizing(), funding, IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal(ResearchNetOutcomeState.Closed, longResult.State);
        Assert.Equal(1, longResult.FundingEventsApplied);
        Assert.Equal(ResearchFundingSeries.AccrualBasis, longResult.FundingAccrualBasis);
        // Must use bar 1 close (105), NOT entry price (100)!
        decimal expectedLongFunding = longResult.Quantity!.Value * 105m * 0.001m;
        Assert.Equal(expectedLongFunding, longResult.Costs.Funding);

        // Short receives positive funding (negative funding cost = rebate)
        ScreenerBar[] shortBars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 101m, 94m, 95m),
            Bar(2, 95m, 96m, 88m, 89m)
        ];
        ResearchNetHoldingOutcome shortResult = SignalNetHoldingEvaluator.Evaluate(
            Direction.Short, shortBars[0].CloseTime, 110m, 90m, shortBars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), FineFilters(), StandardSizing(), funding, IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal(ResearchNetOutcomeState.Closed, shortResult.State);
        Assert.Equal(1, shortResult.FundingEventsApplied);
        decimal expectedShortFunding = -shortResult.Quantity!.Value * 95m * 0.001m;
        Assert.Equal(expectedShortFunding, shortResult.Costs.Funding);

        // Missing funding coverage -> strictly Unknown, never 0
        ResearchFundingSeries missingMonth = new("BTCUSDT", new(["2024-02"]), new([]));
        ResearchNetHoldingOutcome uncovered = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 90m, 110m, bars, atrs, Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), FineFilters(), StandardSizing(), missingMonth, IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal(ResearchNetOutcomeState.Unknown, uncovered.State);
        Assert.Equal("funding-coverage-unknown", uncovered.Reason);
        Assert.Null(uncovered.NetQuotePnl);
    }

    [Fact]
    public void MissingFiltersOrAtrOrBelowMinNotionalFailsClosed()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 112m, 99m, 110m)
        ];

        // Missing symbol filters -> Unknown
        ResearchNetHoldingOutcome noFilters = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, [1m, 1m], Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), null, StandardSizing(), VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);
        Assert.Equal(ResearchNetOutcomeState.Unknown, noFilters.State);
        Assert.Equal("venue-filters-unavailable", noFilters.Reason);

        // Missing causal ATR -> Unknown
        ResearchNetHoldingOutcome noAtr = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, [null, 1m], Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), FineFilters(), StandardSizing(), VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);
        Assert.Equal(ResearchNetOutcomeState.Unknown, noAtr.State);
        Assert.Equal("entry-causal-atr-unavailable", noAtr.Reason);

        // Below minNotional -> Rejected
        ResearchSymbolFilters hugeMinNotional = new(0.01m, 0.01m, 0.01m, 100_000m);
        ResearchNetHoldingOutcome tooSmall = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 110m, bars, [1m, 1m], Holding(ResearchHoldingExit.FixedTarget),
            TakerProfile(), hugeMinNotional, StandardSizing(), VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);
        Assert.Equal(ResearchNetOutcomeState.Rejected, tooSmall.State);
        Assert.Equal("quantity-or-notional-below-venue-minimum", tooSmall.Reason);
    }

    [Fact]
    public void StopSizingBudgetsExitSpreadAndSlippageSoActualStopLossStaysWithinRiskCap()
    {
        // Decision bar 0 ATR = 2.0, bar 1 ATR = 2.0 (constant ATR across entry and stop exit)
        // Entry near 100, initial stop = 95, 0.5% risk of 10,000 USDT = 50 USDT cap.
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 101m, 99m, 100m),
            Bar(1, 100m, 101m, 99m, 100m),
            Bar(2, 100m, 100.5m, 94m, 94.5m)
        ];
        decimal?[] atrs = [2m, 2m, 2m];
        ResearchSizingPolicy halfPercentSizing = new(10_000m, 0.005m, 5_000m);

        ResearchNetHoldingOutcome stopped = SignalNetHoldingEvaluator.Evaluate(
            Direction.Long, bars[0].CloseTime, 95m, 120m, bars, atrs,
            Holding(ResearchHoldingExit.FixedTarget), TakerProfile(1.0m), FineFilters(),
            halfPercentSizing, VerifiedEmptyMarchFunding(), IntrabarCollisionPolicy.PessimisticStopFirst);

        Assert.Equal(ResearchNetOutcomeState.Closed, stopped.State);
        Assert.True(stopped.NetQuotePnl < 0m);
        // With stop spread + slippage budgeted in sizing, worst-case 1.0x stop-out stays strictly <= 50.00 USDT!
        Assert.True(stopped.NetQuotePnl >= -50.00m,
            $"Expected stop loss >= -50.00 USDT, observed {stopped.NetQuotePnl:0.####} USDT.");
    }

    private static ScreenerBar Bar(int index, decimal open, decimal high, decimal low, decimal close)
    {
        UtcTimestamp start = new(BaseTime.AddHours(index));
        UtcTimestamp end = new(start.Value.AddHours(1));
        Bar bar = new($"net-bar-{index}", new("BTCUSDT"), end, start, end, new(open), new(high), new(low), new(close), new(10m));
        return new("fixture", bar, 1000m, end, end, index + 1);
    }
}
