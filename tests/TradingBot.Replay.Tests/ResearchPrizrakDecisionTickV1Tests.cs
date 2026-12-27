using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchPrizrakDecisionTickV1Tests
{
    private static readonly ResearchPrizrakPolicy Policy = new(RequirePriceConfirmation: false,
        RequireVolumeConfirmation: false, ApplyDailyEntryGate: false, ApplyAsymmetricEntryGate: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConstantTicksMatchFixedControlIncludingNonemptyDecisions(bool shortSide)
    {
        var (bars, daily, ticks) = Fixture(shortSide);
        var control = ResearchPrizrak.Evaluate(bars, daily, 0.01m, Policy);
        var actual = ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, ticks, bars[^1].CloseTime.Value, Policy);
        Assert.Single(control.Decisions);
        Assert.Equal(control.Decisions, actual.Decisions);
        Assert.Equal(control.Retests, actual.Retests);
    }

    [Fact]
    public void ChangingOnlyEarlierTickChangesPressureGateDespiteSameFinalTick()
    {
        var (bars, daily, ticks) = Fixture(false);
        var cutoff = bars[^1].CloseTime.Value;
        Assert.Single(ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, ticks, cutoff, Policy).Decisions);
        // Exaggerated synthetic transition isolates the tick floor in the breakout pressure term.
        ticks[100] = ticks[100] with { TickSize = 10000m };
        Assert.Equal(0.01m, ticks[^1].TickSize);
        var variable = ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, ticks, cutoff, Policy);
        Assert.Empty(variable.Retests);
        Assert.Empty(variable.Decisions);
        Assert.Single(ResearchPrizrak.Evaluate(bars, daily, ticks[^1].TickSize, Policy).Decisions);
    }

    [Fact]
    public void DecisionCarriesActualReceiptAndRejectsDecisionNotYetAvailable()
    {
        var (bars, daily, ticks) = Fixture(false);
        var b = bars[^1];
        var received = new UtcTimestamp(b.CloseTime.Value.AddSeconds(3));
        bars[^1] = new(b.SourceId, b.Bar, b.QuoteVolume, received, received, b.StableSequence);
        ticks[^1] = ticks[^1] with { TickObservedUtc = received.Value.AddSeconds(-1) };
        var result = ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, ticks, received.Value, Policy);
        Assert.Equal(received.Value, Assert.Single(result.Decisions).KnownUtc);
        Assert.Throws<ArgumentException>(() =>
            ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, ticks, received.Value.AddTicks(-1), Policy));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("missing")]
    [InlineData("negative")]
    [InlineData("future")]
    [InlineData("stale")]
    [InlineData("foreign")]
    [InlineData("source")]
    [InlineData("wrong-close")]
    [InlineData("gap")]
    public void UnmatchedOrNoncausalHistoricalRowIsNotReplacedByFinalQuote(string fault)
    {
        var (bars, daily, ticks) = Fixture(false);
        int i = 37;
        switch (fault)
        {
            case "short": ticks = ticks[..^1]; break;
            case "missing": ticks[i] = default; break;
            case "negative": ticks[i] = ticks[i] with { TickSize = -0.1m }; break;
            case "future": ticks[i] = ticks[i] with { TickObservedUtc = ticks[i].CloseUtc.AddTicks(1) }; break;
            case "stale": ticks[i] = ticks[i] with { TickObservedUtc = ticks[i].CloseUtc.AddTicks(-1) }; break;
            case "foreign": ticks[i] = ticks[i] with { Symbol = "OTHERUSDT" }; break;
            case "source": ticks[i] = ticks[i] with { SourceId = "other" }; break;
            case "wrong-close": ticks[i] = ticks[i + 1]; break;
            case "gap":
                bars = [.. bars[..i], .. bars[(i + 1)..]];
                ticks = [.. ticks[..i], .. ticks[(i + 1)..]];
                break;
        }
        Assert.Throws<ArgumentException>(() =>
            ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, ticks, bars[^1].CloseTime.Value, Policy));
    }

    private static (ScreenerBar[], ScreenerBar[], ResearchPrizrakDecisionTick[]) Fixture(bool shortSide)
    {
        ScreenerBar Candle(int i, int hours, decimal o, decimal h, decimal l, decimal c)
        {
            if (shortSide) (o, h, l, c) = (200m - o, 200m - l, 200m - h, 200m - c);
            var start = new UtcTimestamp(DateTimeOffset.UnixEpoch.AddHours(i * hours));
            var end = new UtcTimestamp(start.Value.AddHours(hours));
            var bar = new Bar($"decision-ticks:{hours}:{i}", new("TESTUSDT"), end, start, end,
                new(o), new(h), new(l), new(c), new(10m));
            return new("synthetic", bar, c * 10m, end, end, i + 1);
        }
        var bars = Enumerable.Range(0, 102).Select(i => i switch
        {
            99 => Candle(i, 4, 101m, 101m, 99m, 100m),
            100 => Candle(i, 4, 100m, 112m, 100m, 110m),
            101 => Candle(i, 4, 101m, 105m, 100.8m, 104m),
            _ => Candle(i, 4, 100m, 101m, 99m, 100m),
        }).ToArray();
        var daily = Enumerable.Range(0, 18).Select(i =>
            Candle(i, 24, 100m + i, 101m + i, i == 10 ? 90m : 99m + i, 100m + i)).ToArray();
        var ticks = bars.Select(b => new ResearchPrizrakDecisionTick(b.SourceId, b.InstrumentId.Value,
            b.CloseTime.Value, b.CloseTime.Value, 0.01m)).ToArray();
        return (bars, daily, ticks);
    }
}
