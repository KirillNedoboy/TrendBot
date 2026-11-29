using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ModeledEconomicReplayTests
{
    private static readonly InstrumentId Instrument = new("BTCUSDT");
    private static readonly DateTimeOffset BaseTime =
        new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MarketScenarioAttributesKnownCostsAndLeavesActualNetUnknown()
    {
        EconomicReplayPolicy policy = Policy(1m, 0.5m, 0m, 0.002m);
        EconomicPositionRequest request = Request(Direction.Long, "long", 1m, 100m, 95m, 110m,
            Market(), Market(), Market(), 1);
        ModeledEconomicReplayResult result = Replay(policy, [request],
        [
            Trade("entry", 1, 100m, 1m),
            Trade("target", 2, 110m, 1m)
        ]);

        ModeledEconomicPositionResult position = Assert.Single(result.Positions);
        Assert.Equal(EconomicPositionState.Closed, position.State);
        Assert.Equal(10m, position.GrossPnl);
        Assert.Equal(0.42m, position.Costs.Fees);
        Assert.Equal(1m, position.Costs.Spread);
        Assert.Equal(1m, position.Costs.AdverseSlippage);
        Assert.Equal(7.58m, position.ModeledNet.Amount);
        Assert.Equal(1007.58m, result.FinalEquity.Amount);
        Assert.Equal(EconomicValueState.Unknown, position.ActualHistoricalNet.State);
        Assert.Equal(EconomicValueState.Unknown, result.ActualHistoricalNet.State);
        Assert.False(result.AutomaticExecutionAllowed);
    }

    [Theory]
    [InlineData(Direction.Long, 1.1, -0.1)]
    [InlineData(Direction.Short, -1.1, 2.1)]
    public void FundingUsesDirectionSignAndExcludesEntryBoundary(Direction direction,
        decimal expectedFunding, decimal expectedNet)
    {
        EconomicReplayPolicy policy = Policy(0m, 0m, 0m, 0m);
        EconomicPositionRequest request = direction == Direction.Long
            ? Request(direction, "long", 1m, 100m, 95m, 101m, Market(), Market(), Market(), 1)
            : Request(direction, "short", 1m, 100m, 105m, 99m, Market(), Market(), Market(), 1);
        ModeledEconomicReplayResult result = Replay(policy, [request],
        [
            Trade("entry", 1, 100m, 1m),
            Funding("entry-boundary", 1, 0.01m, 110m, 2),
            Funding("held", 2, 0.01m, 110m, 3),
            Trade("exit", 3, direction == Direction.Long ? 101m : 99m, 1m, sequence: 4)
        ]);

        ModeledEconomicPositionResult position = Assert.Single(result.Positions);
        EconomicLedgerEntry funding = Assert.Single(result.Ledger, item => item.Kind == EconomicLedgerEntryKind.Funding);
        Assert.Equal(expectedFunding, funding.Costs.Funding);
        Assert.Equal(expectedNet, position.ModeledNet.Amount);
    }

    [Fact]
    public void MakerLimitRequiresBookAndFillsPartialsWithoutMarketCosts()
    {
        EconomicReplayPolicy policy = Policy(1m, 0.5m, 0.001m, 0.002m);
        EconomicPositionRequest request = Request(Direction.Long, "maker", 1m, 99m, 95m, 101m,
            Limit(99m, EconomicLiquidity.Maker, 0.5m), Market(), Market(), 1);
        ModeledEconomicReplayResult result = Replay(policy, [request],
        [
            Trade("partial-1", 1, 99m, 1m, 98.9m, 99.1m),
            Trade("partial-2", 2, 99m, 1m, 98.9m, 99.1m),
            Trade("target", 3, 101m, 1m)
        ]);

        ModeledEconomicPositionResult position = Assert.Single(result.Positions);
        Assert.Equal(EconomicPositionState.Closed, position.State);
        Assert.Equal([0.5m, 0.5m], position.Fills.Where(fill => fill.Role == EconomicFillRole.Entry)
            .Select(fill => fill.Quantity.Value));
        Assert.All(position.Fills.Where(fill => fill.Role == EconomicFillRole.Entry), fill =>
        {
            Assert.Equal(EconomicLiquidity.Maker, fill.Liquidity);
            Assert.Equal(0m, fill.SpreadCost.Amount);
            Assert.Equal(0m, fill.AdverseSlippageCost.Amount);
        });
        Assert.Equal(0.099m, position.Costs.Fees - position.Fills[^1].Fee.Amount);
        Assert.Equal(EconomicOrderType.Market, position.Fills[^1].OrderType);
        Assert.Equal(EconomicLiquidity.Taker, position.Fills[^1].Liquidity);
    }

    [Fact]
    public void MarketableLimitCannotBeLabeledMaker()
    {
        EconomicReplayPolicy policy = Policy(1m, 0m, 0m, 0m);
        EconomicPositionRequest request = Request(Direction.Long, "bad-maker", 1m, 101m, 95m, 110m,
            Limit(101m, EconomicLiquidity.Maker, 1m), Market(), Market(), 1);
        ModeledEconomicReplayResult result = Replay(policy, [request],
            [Trade("crossed", 1, 100m, 1m, 99.5m, 100.5m)]);

        ModeledEconomicPositionResult position = Assert.Single(result.Positions);
        Assert.Equal(EconomicPositionState.Rejected, position.State);
        Assert.Contains("marketable-limit", position.Reason, StringComparison.Ordinal);
        Assert.Empty(position.Fills);
    }

    [Theory]
    [InlineData(Direction.Long, 100, 104, 95, 104)]
    [InlineData(Direction.Short, 100, 96, 105, 96)]
    public void LongAndShortUseMirroredSignedPriceEconomics(Direction direction,
        decimal entry, decimal exit, decimal stop, decimal target)
    {
        EconomicReplayPolicy policy = Policy(0.4m, 0.2m, 0m, 0m);
        EconomicPositionRequest request = Request(direction, "mirror", 1m, entry, stop, target,
            Market(), Market(), Market(), 1);
        ModeledEconomicReplayResult result = Replay(policy, [request],
        [Trade("entry", 1, entry, 1m), Trade("exit", 2, exit, 1m)]);

        ModeledEconomicPositionResult position = Assert.Single(result.Positions);
        Assert.Equal(EconomicPositionState.Closed, position.State);
        Assert.Equal(4m, position.GrossPnl);
        Assert.Equal(3.2m, position.ModeledNet.Amount);
    }

    [Fact]
    public void TickRoundingAndQuantityFloorAreConservativeAndMinNotionalIsExplicit()
    {
        EconomicReplayPolicy policy = Policy(0m, 0m, 0m, 0m,
            new EconomicInstrumentRules(new Price(0.5m), new Quantity(0.25m),
                new Quantity(0.25m), new Money(1m, "USDT")));
        EconomicPositionRequest request = Request(Direction.Long, "rounded", 1.37m, 100.13m, 95.2m, 110.7m,
            Market(), Market(), Market(), 1);
        ModeledEconomicReplayResult result = Replay(policy, [request],
            [Trade("entry", 1, 100.13m, 1m), Trade("exit", 2, 110.7m, 1m)]);

        ModeledEconomicPositionResult position = Assert.Single(result.Positions);
        Assert.Equal(1.25m, position.RequestedQuantity.Value);
        Assert.Equal(1.25m, position.ModeledQuantity.Value);
        Assert.Equal(100.5m, position.Fills[0].ExecutionPrice.Value);
        Assert.Equal(110.5m, position.Fills[^1].ExecutionPrice.Value);
    }

    [Fact]
    public void PortfolioCapsRejectConcurrentEntryAndThenBlockAfterDrawdown()
    {
        EconomicReplayPolicy concurrentPolicy = Policy(0m, 0m, 0m, 0m,
            maximumConcurrentPositions: 1);
        EconomicPositionRequest first = Request(Direction.Long, "first", 1m, 100m, 90m, 120m,
            Market(), Market(), Market(), 1);
        EconomicPositionRequest second = Request(Direction.Short, "second", 1m, 100m, 110m, 90m,
            Market(), Market(), Market(), 2, decisionMinute: 2);
        ModeledEconomicReplayResult concurrent = Replay(concurrentPolicy, [first, second],
            [Trade("entry", 1, 100m, 1m), Trade("later", 2, 95m, 1m)]);
        Assert.Equal(EconomicPositionState.Rejected, concurrent.Positions[1].State);
        Assert.Contains("concurrent-position-cap", concurrent.Positions[1].Reason, StringComparison.Ordinal);
        Assert.Contains(concurrent.PortfolioSamples, sample => sample.GrossExposure.Amount > 0m);

        EconomicReplayPolicy lossPolicy = Policy(0m, 0m, 0m, 0m,
            maximumConcurrentPositions: 2, maximumLoss: 1m, maximumDrawdown: 1m);
        EconomicPositionRequest delayed = Request(Direction.Short, "delayed", 1m, 100m, 110m, 90m,
            Market(), Market(), Market(), 2, decisionMinute: 2);
        ModeledEconomicReplayResult loss = Replay(lossPolicy, [first, delayed],
            [Trade("entry", 1, 100m, 1m), Trade("drawdown", 2, 95m, 1m), Trade("attempt", 3, 95m, 1m)]);
        Assert.Equal(EconomicPositionState.Rejected, loss.Positions[1].State);
        Assert.Contains("loss-or-drawdown", loss.Positions[1].Reason, StringComparison.Ordinal);
        Assert.True(loss.MaximumDrawdown.Amount >= 5m);
    }

    [Fact]
    public void PartialLimitPathAndAmbiguousOhlcRemainNonNettable()
    {
        EconomicReplayPolicy policy = Policy(0m, 0m, 0m, 0m);
        EconomicPositionRequest request = Request(Direction.Long, "ambiguous", 1m, 99m, 95m, 105m,
            Limit(99m, EconomicLiquidity.Maker, 0.4m), Market(), Market(), 1);
        ModeledEconomicReplayResult result = Replay(policy, [request],
        [
            Trade("partial-1", 1, 99m, 1m, 98.9m, 99.1m),
            Trade("partial-2", 2, 99m, 1m, 98.9m, 99.1m),
            Bar("ambiguous-bar", 4, 100m, 106m, 94m, 100m)
        ]);

        ModeledEconomicPositionResult position = Assert.Single(result.Positions);
        Assert.Equal(EconomicPositionState.Ambiguous, position.State);
        Assert.Equal(0.8m, position.ModeledQuantity.Value);
        Assert.Equal(EconomicValueState.Unknown, position.ModeledNet.State);
        Assert.Contains("same-OHLC", position.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void LatencyAndMissingObservedBookRemainCandidateLocalUnknown()
    {
        EconomicReplayPolicy latencyPolicy = Policy(0m, 0m, 0m, 0m);
        EconomicPositionRequest delayed = Request(Direction.Long, "delayed", 1m, 100m, 95m, 110m,
            Market(TimeSpan.FromMinutes(2)), Market(), Market(), 1);
        ModeledEconomicReplayResult latency = Replay(latencyPolicy, [delayed], [Trade("too-early", 1, 100m, 1m)]);
        Assert.Equal(EconomicPositionState.Unknown, Assert.Single(latency.Positions).State);

        EconomicCostPolicy observedCosts = new("observed-costs-v1", EconomicSpreadSource.ObservedBook,
            null, 0m, 0m, 0m);
        EconomicReplayPolicy observedPolicy = Policy(observedCosts);
        EconomicPositionRequest observed = Request(Direction.Long, "missing-book", 1m, 100m, 95m, 110m,
            Market(), Market(), Market(), 1);
        ModeledEconomicReplayResult missing = Replay(observedPolicy, [observed], [Trade("no-book", 1, 100m, 1m)]);
        Assert.Equal(EconomicPositionState.Unknown, Assert.Single(missing.Positions).State);
        Assert.Equal(EconomicValueState.Unknown, missing.ModeledNet.State);
    }

    [Fact]
    public void ReplayIsStableAcrossPermutationAndExactDuplicateObservation()
    {
        EconomicReplayPolicy policy = Policy(0m, 0m, 0m, 0m);
        EconomicPositionRequest request = Request(Direction.Long, "stable", 1m, 100m, 95m, 110m,
            Market(), Market(), Market(), 1);
        EconomicTradeObservation entry = Trade("entry", 1, 100m, 1m);
        EconomicTradeObservation exit = Trade("exit", 2, 110m, 1m);
        ModeledEconomicReplayResult ordered = Replay(policy, [request], [entry, exit, entry]);
        ModeledEconomicReplayResult permuted = Replay(policy, [request], [exit, entry]);

        Assert.Equal(ordered.ModeledNet, permuted.ModeledNet);
        Assert.Equal(ordered.FinalEquity, permuted.FinalEquity);
        Assert.Equal(ordered.Positions[0].Fills.Select(fill => fill.ExecutionPrice.Value),
            permuted.Positions[0].Fills.Select(fill => fill.ExecutionPrice.Value));
        Assert.Equal(ordered.PortfolioSamples.Select(sample => sample.StableSequence),
            permuted.PortfolioSamples.Select(sample => sample.StableSequence));
    }

    [Fact]
    public void InvalidActualEntryIsRejectedInsteadOfRemainingUnexplainedUnknown()
    {
        EconomicPositionRequest request = Request(Direction.Long, "gap", 1m, 100m, 95m, 110m,
            Market(), Market(), Market(), 1);
        ModeledEconomicPositionResult position = Assert.Single(Replay(Policy(0m, 0m, 0m, 0m),
            [request], [Trade("gap-through-target", 1, 111m, 1m)]).Positions);
        Assert.Equal(EconomicPositionState.Rejected, position.State);
        Assert.Equal("actual-entry-invalidates-predeclared-geometry", position.Reason);
        Assert.Empty(position.Fills);
    }

    [Fact]
    public void RejectedRemainderCannotEraseAlreadyFilledExposure()
    {
        EconomicPositionRequest request = Request(Direction.Long, "partial", 1m, 99m, 95m, 105m,
            Limit(99m, EconomicLiquidity.Maker, 0.5m), Market(), Market(), 1);
        ModeledEconomicPositionResult position = Assert.Single(Replay(Policy(0m, 0m, 0m, 0m), [request],
            [Trade("partial", 1, 99m, 1m, 98.9m, 99.1m),
             Trade("marketable", 2, 99m, 1m, 98m, 99m),
             Trade("protect-filled", 3, 94m, 1m)]).Positions);
        Assert.Equal(EconomicPositionState.Closed, position.State);
        Assert.Equal(0.5m, position.ModeledQuantity.Value);
        Assert.Equal(-2.5m, position.ModeledNet.Amount);
    }

    [Fact]
    public void PartialTargetLeavesProtectedRemainderAndTrailingChangesAreMonotonic()
    {
        EconomicPositionRequest request = Request(Direction.Long, "trail", 1m, 100m, 90m, 105m,
            Market(), Market(), Market(), 1, management: EconomicExitManagement.PartialTargetTrailing13);
        List<EconomicReplayObservation> observations = [Trade("entry", 1, 100m, 1m)];
        for (int index = 2; index <= 14; index++) observations.Add(Bar("bar-" + index, index, 101m, 104m, 99m, 102m));
        observations.Add(Trade("partial-target", 15, 105m, 1m));
        observations.Add(Trade("remainder-stop", 16, 98m, 1m));
        ModeledEconomicPositionResult position = Assert.Single(Replay(Policy(0m, 0m, 0m, 0m), [request], observations).Positions);
        Assert.Equal(EconomicPositionState.Closed, position.State);
        Assert.Equal([0.5m, 0.5m], position.Fills.Where(fill => fill.Role != EconomicFillRole.Entry).Select(fill => fill.Quantity.Value));
        Assert.Equal(1.5m, position.ModeledNet.Amount);
        Assert.All(position.StopAmendments, change => Assert.True(change.NextStop >= change.PreviousStop));
        Assert.Contains(position.StopAmendments, change => change.NextStop == 99m);
    }


    private static ModeledEconomicReplayResult Replay(EconomicReplayPolicy policy,
        IReadOnlyList<EconomicPositionRequest> requests,
        IReadOnlyList<EconomicReplayObservation> observations) =>
        ModeledEconomicReplayCoordinator.Replay(policy, requests, observations, TestContext.Current.CancellationToken);

    private static EconomicReplayPolicy Policy(decimal spread, decimal slippage,
        decimal makerFee, decimal takerFee, EconomicInstrumentRules? rules = null,
        int maximumConcurrentPositions = 10, decimal maximumLoss = 1000m,
        decimal maximumDrawdown = 1000m) =>
        Policy(new EconomicCostPolicy("cost-v1", EconomicSpreadSource.ScenarioAssumption,
            spread, slippage, makerFee, takerFee), rules, maximumConcurrentPositions,
            maximumLoss, maximumDrawdown);

    private static EconomicReplayPolicy Policy(EconomicCostPolicy costs,
        EconomicInstrumentRules? rules = null, int maximumConcurrentPositions = 10,
        decimal maximumLoss = 1000m, decimal maximumDrawdown = 1000m) =>
        new("dataset-fixture", "policy-fixture", "policy-v1", new Money(1000m, "USDT"),
            new Money(1000m, "USDT"), maximumConcurrentPositions, new Money(maximumLoss, "USDT"),
            new Money(maximumDrawdown, "USDT"), rules ?? new EconomicInstrumentRules(new Price(0.1m),
                new Quantity(0.1m), new Quantity(0.1m), new Money(1m, "USDT")), costs,
            new EconomicFundingPolicy(EconomicFundingMode.AssumeNoPayment),
            EconomicSameTimestampOrdering.ExitsBeforeEntries);

    private static EconomicPositionRequest Request(Direction direction, string id, decimal quantity,
        decimal reference, decimal stop, decimal? target, EconomicExecutionPolicy entry,
        EconomicExecutionPolicy targetPolicy, EconomicExecutionPolicy stopPolicy, long sequence,
        int decisionMinute = 0, EconomicExitManagement management = EconomicExitManagement.Fixed) =>
        new(id, Instrument, direction, At(decisionMinute), sequence,
            new Quantity(quantity), new Price(reference), new Price(stop),
            target is null ? null : new Price(target.Value), entry, targetPolicy, stopPolicy,
            new EconomicManagementPolicy("management-v1", management,
                management == EconomicExitManagement.PartialTargetTrailing13 ? 0.5m : null));

    private static EconomicExecutionPolicy Market(TimeSpan? latency = null) =>
        new(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, latency ?? TimeSpan.Zero);

    private static EconomicExecutionPolicy Limit(decimal price, EconomicLiquidity liquidity,
        decimal participation) =>
        new(EconomicOrderType.Limit, liquidity, new Price(price), participation, TimeSpan.Zero);

    private static EconomicTradeObservation Trade(string id, int minute, decimal price, decimal quantity,
        decimal? bid = null, decimal? ask = null, long? sequence = null) =>
        new(id, Instrument, At(minute), At(minute), sequence ?? minute, new Price(price), new Quantity(quantity),
            bid is null ? null : new Price(bid.Value), ask is null ? null : new Price(ask.Value));

    private static EconomicFundingObservation Funding(string id, int minute, decimal rate,
        decimal mark, long sequence) =>
        new(id, Instrument, At(minute), At(minute), sequence, rate, new Price(mark));

    private static EconomicBarObservation Bar(string id, int minute, decimal open, decimal high,
        decimal low, decimal close) =>
        new(id, Instrument, At(minute - 1), At(minute), At(minute), minute,
            new Price(open), new Price(high), new Price(low), new Price(close));

    private static UtcTimestamp At(int minute) => new(BaseTime.AddMinutes(minute));

}
