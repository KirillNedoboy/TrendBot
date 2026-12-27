using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class StrategyProposalComparisonTests
{
    private static readonly UtcTimestamp SetupTime = Time(0);
    private static readonly InstrumentId Instrument = new("BTC-USDT-SWAP");
    private static readonly EconomicExecutionPolicy Market = new(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, TimeSpan.FromTicks(1));

    private static readonly EconomicExecutionPolicy Exit = new(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, TimeSpan.Zero);

    [Fact]
    public void MatchedArmsUseIndependentPortfoliosAndCommonCostsWithoutInferringHistoricalNet()
    {
        var result = StrategyProposalComparison.Compare(Policy(), [new("event", Instrument, SetupTime)],
            [new("late", [new("event", Request(1), null)]), new("early", [new("event", Request(0), null)])],
            [Tick("entry", 1, 100m, 1), Tick("next", 2, 101m, 2), Tick("target", 3, 110m, 3)],
            TestContext.Current.CancellationToken);
        Assert.Equal(["early", "late", StrategyProposalComparison.CashArmId], result.Select(x => x.Id));
        foreach (ProposalComparisonArm arm in result.Take(2))
        {
            var fill = Assert.Single(arm.Decisions).Position!;
            Assert.Equal(EconomicPositionState.Closed, fill.State);
            Assert.Equal(arm.Id == "early" ? 10m : 9m, fill.GrossPnl);
            Assert.Equal(arm.Id == "early" ? 7.58m : 6.578m, fill.ModeledNet.Amount);
            Assert.Equal(EconomicValueState.Unknown, fill.ActualHistoricalNet.State);
            Assert.False(arm.Replay.AutomaticExecutionAllowed);
        }
        Assert.Equal(1000m, result[^1].Replay.FinalEquity.Amount);
        Assert.Empty(result[^1].Replay.Ledger);
    }

    [Fact]
    public void MissingDecisionIsNotAbstentionAndMissingEvidenceIsNotCashBenchmark()
    {
        Assert.Throws<ArgumentException>(() => StrategyProposalComparison.Compare(Policy(),
            [new("event", Instrument, SetupTime)], [new("skip", [])], [], TestContext.Current.CancellationToken));
        var result = StrategyProposalComparison.Compare(Policy(), [new("event", Instrument, SetupTime)],
            [new("skip", [new("event", null, "insufficient-evidence")])], [], TestContext.Current.CancellationToken);
        Assert.Equal("insufficient-evidence", Assert.Single(result[0].Decisions).NonEntryReason);
        Assert.Null(Assert.Single(result[0].Decisions).Position);
        Assert.Equal("cash-benchmark", Assert.Single(result[1].Decisions).NonEntryReason);
    }

    [Fact]
    public void RejectsBackdatedAndRelabeledDecisions()
    {
        Assert.Throws<ArgumentException>(() => StrategyProposalComparison.Compare(Policy(),
            [new("event", Instrument, Time(1))], [new("invalid", [new("event", Request(0), null)])], [], TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => StrategyProposalComparison.Compare(Policy(),
            [new("different", Instrument, SetupTime)], [new("invalid", [new("different", Request(0), null)])], [], TestContext.Current.CancellationToken));
    }

    private static UtcTimestamp Time(int minute) => new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute));

    private static EconomicPositionRequest Request(int minute) => new("event", Instrument, Direction.Long, Time(minute),
        1, new(1m), new(100m), new(95m), new(110m), Market, Exit, Exit, new("fixed", EconomicExitManagement.Fixed));

    private static EconomicTradeObservation Tick(string id, int minute, decimal price, int sequence) =>
        new(id, Instrument, Time(minute), Time(minute), sequence, new(price), new(1m));

    private static EconomicReplayPolicy Policy() => new("synthetic", "matched", "1", new(1000m, "USDT"), new(1000m, "USDT"),
        2, new(1000m, "USDT"), new(1000m, "USDT"), new(new(0.1m), new(0.01m), new(0.01m), new(1m, "USDT")),
        new("costs", EconomicSpreadSource.ScenarioAssumption, 1m, 0.5m, 0m, 0.002m),
        new(EconomicFundingMode.AssumeNoPayment), EconomicSameTimestampOrdering.ExitsBeforeEntries);
}
