using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class BoberCausalExitTests
{
    [Theory]
    [InlineData(Direction.Long, 90)]
    [InlineData(Direction.Short, 110)]
    public void ReversalClosesAtNextOpenNotAtEarlierExtreme(Direction direction, int stop)
    {
        ScreenerBar[] bars = Bars();
        ResearchReversal reversal = new(bars[2].Bar.EventId, bars[2].ClosedValueAvailableAt, bars[2].StableSequence);
        ResearchHoldingOutcome outcome = SignalHoldingOutcomeObserver.ObserveCausalReversal(direction,
            bars[0].Bar.OpenTime, stop, bars, Policy(), reversal);
        Assert.Equal(ResearchHoldingState.Closed, outcome.State);
        Assert.Equal(bars[3].Bar.OpenTime, outcome.ExitedAt);
        Assert.Equal(0m, outcome.GrossPriceReturnPercent);
        Assert.Equal(stop, outcome.LastStop);
        Assert.Equal("causal-reversal-next-open", outcome.Reason);
    }

    [Fact]
    public void InitialProtectionRemainsActiveBeforeTheReversal()
    {
        ScreenerBar[] bars = Bars();
        ResearchReversal reversal = new(bars[3].Bar.EventId, bars[3].ClosedValueAvailableAt, bars[3].StableSequence);
        ResearchHoldingOutcome outcome = SignalHoldingOutcomeObserver.ObserveCausalReversal(Direction.Long,
            bars[0].Bar.OpenTime, 99.5m, bars, Policy(), reversal);
        Assert.Equal(-0.5m, outcome.GrossPriceReturnPercent);
        Assert.Equal(bars[0].CloseTime, outcome.ExitedAt);
        Assert.Contains("stop", outcome.Reason);
    }

    [Fact]
    public void ForeignReversalAndMissingNextOpenCannotBecomeSuccessfulExits()
    {
        ScreenerBar[] bars = Bars();
        Assert.Throws<ArgumentException>(() => SignalHoldingOutcomeObserver.ObserveCausalReversal(Direction.Long,
            bars[0].Bar.OpenTime, 90m, bars, Policy(), new("foreign", bars[1].CloseTime, bars[1].StableSequence)));
        ResearchHoldingOutcome censored = SignalHoldingOutcomeObserver.ObserveCausalReversal(Direction.Long,
            bars[0].Bar.OpenTime, 90m, bars, Policy(), new(bars[^1].Bar.EventId, bars[^1].ClosedValueAvailableAt, bars[^1].StableSequence));
        Assert.Equal(ResearchHoldingState.Censored, censored.State);
        Assert.Null(censored.GrossPriceReturnPercent);
        Assert.Equal(ResearchHoldingState.Rejected, SignalHoldingOutcomeObserver.ObserveCausalReversal(Direction.Long,
            bars[0].Bar.OpenTime, 101m, bars, Policy(), null).State);
    }

    private static ResearchHoldingPolicy Policy() => new("causal-fixture-v1", ResearchHoldingExit.Reverse55, TimeSpan.FromHours(24), 0.5m, null);
    private static ScreenerBar[] Bars() => Enumerable.Range(0, 5).Select(index =>
    {
        UtcTimestamp open = new(new DateTimeOffset(2023, 8, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(15 * index));
        UtcTimestamp close = new(open.Value.AddMinutes(15));
        Bar bar = new("exit-" + index, new("TESTUSDT"), close, open, close, new(100m), new(101m), new(99m), new(100m), new(1m));
        return new ScreenerBar("synthetic", bar, 100m, close, close, index + 1);
    }).ToArray();
}
