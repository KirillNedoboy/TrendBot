using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchPrizrakStartupTests
{
    private const string Contract = "BTC-USDT-SWAP", Symbol = "BTCUSDT", Okx = "okx-usdt-swap:BTCUSDT";
    private const int Breakout = 180;
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch.AddYears(55);

    [Theory]
    [InlineData(false, Direction.Long)]
    [InlineData(true, Direction.Short)]
    public void WarmIndicatorsNeverNeedPastTickAndCandidatesRequireNewLiveSetup(bool mirror, Direction side)
    {
        var fixture = Path(Breakout, mirror);
        var before = Run(fixture, liveCount: 1);
        Assert.Empty(before.Retests);
        Assert.Empty(before.Decisions);
        var touch = Run(fixture, liveCount: 2);
        Assert.Equal(Breakout + 1, Assert.Single(touch.Retests).RetestIndex);
        Assert.Empty(touch.Decisions);
        var confirmation = Run(fixture);
        var decision = Assert.Single(confirmation.Decisions);
        Assert.Empty(confirmation.Retests);
        Assert.Equal((Breakout, Breakout + 1, Breakout + 2, side),
            (decision.Retest.BreakoutIndex, decision.Retest.RetestIndex, decision.DecisionIndex, decision.Retest.Side));
        Assert.Equal(fixture.Live[^1].ClosedValueAvailableAt.Value, decision.KnownUtc);
        Assert.True(decision.DailyPass && decision.PricePass && decision.VolumePass && decision.AsymmetricEntryPass);
    }

    [Theory]
    [InlineData(181)]
    [InlineData(182)]
    public void HistoricalBreakoutAndRetestCannotBecomeLiveState(int seedCount)
    {
        var fixture = Path(seedCount, mirror: false);
        var result = Run(fixture);
        Assert.Empty(result.Retests);
        Assert.Empty(result.Decisions);
    }

    [Fact]
    public void SimulationNeverReturnsThePriorConfirmedSignalAtLaterClose()
    {
        var fixture = Path(Breakout, mirror: false, total: 184);
        Assert.Single(Run(fixture, liveCount: 3).Decisions);
        Assert.Empty(Run(fixture).Decisions);
    }

    [Theory]
    [InlineData("wrong-contract")]
    [InlineData("seed-unverified")]
    [InlineData("seed-loaded-too-late")]
    [InlineData("seed-backdated")]
    [InlineData("unexpected-live-source")]
    [InlineData("missed-bar")]
    [InlineData("stale-close")]
    [InlineData("tick-before-close")]
    [InlineData("tick-future")]
    [InlineData("tick-wrong-symbol")]
    [InlineData("tick-wrong-source")]
    [InlineData("tick-wrong-cut")]
    [InlineData("missing-live-tick")]
    [InlineData("no-live-candle")]
    public void InvalidInputsCannotCreateStartupCandidate(string fault)
    {
        var f = Path(Breakout, mirror: false);
        DateTimeOffset asOf = f.Live[^1].ClosedValueAvailableAt.Value;
        string contract = Contract;
        if (fault == "wrong-contract") contract = "ETH-USDT-SWAP";
        if (fault == "seed-backdated")
        {
            var row = f.Seed[0];
            f.Seed[0] = new(row.SourceId, row.Bar, row.QuoteVolume, row.CloseTime, row.CloseTime, row.StableSequence);
        }
        if (fault == "seed-loaded-too-late")
        {
            var now = f.Live[0].CloseTime.Value.AddSeconds(1);
            f = f with
            {
                Known = now,
                Seed = f.Seed.Select(row => new ScreenerBar(Okx, row.Bar, row.QuoteVolume,
                new(now), new(now), row.StableSequence)).ToArray()
            };
        }
        if (fault == "unexpected-live-source")
        {
            var row = f.Live[0];
            f.Live[0] = new("foreign-source", row.Bar, row.QuoteVolume, row.ReceiveTime, row.AvailabilityTime, row.StableSequence);
        }
        if (fault == "missed-bar") f = f with { Live = f.Live[1..], Ticks = f.Ticks[1..] };
        if (fault == "stale-close") asOf = f.Live[^1].CloseTime.Value.AddMinutes(5);
        if (fault == "tick-before-close") f.Ticks[0] = f.Ticks[0] with { TickObservedUtc = f.Ticks[0].CloseUtc.AddSeconds(-1) };
        if (fault == "tick-future") f.Ticks[^1] = f.Ticks[^1] with { TickObservedUtc = asOf.AddTicks(1) };
        if (fault == "tick-wrong-symbol") f.Ticks[1] = f.Ticks[1] with { Symbol = "ETHUSDT" };
        if (fault == "tick-wrong-source") f.Ticks[1] = f.Ticks[1] with { SourceId = "foreign-source" };
        if (fault == "tick-wrong-cut") f.Ticks[1] = f.Ticks[1] with { CloseUtc = f.Ticks[0].CloseUtc };
        if (fault == "missing-live-tick") f = f with { Ticks = f.Ticks[..^1] };
        if (fault == "no-live-candle") f = f with { Ticks = [], Live = [] };
        Assert.Throws<ArgumentException>(() => ResearchPrizrak.EvaluateStartupV1(contract, f.Seed, f.Known,
            (_, _, _) => fault != "seed-unverified", f.Live, f.Ticks, asOf, new(EligibleReturns: ResearchPrizrakReturn.Level)));
    }

    private static ResearchPrizrakResult Run(Fixture f, int? liveCount = null)
    {
        int count = liveCount ?? f.Live.Length;
        return ResearchPrizrak.EvaluateStartupV1(Contract, f.Seed, f.Known,
            (id, known, bars) => id == Contract && known == f.Known && bars.SequenceEqual(f.Seed),
            f.Live[..count], f.Ticks[..count], f.Live[count - 1].ClosedValueAvailableAt.Value,
            new(EligibleReturns: ResearchPrizrakReturn.Level));
    }

    private sealed record Fixture(ScreenerBar[] Seed, ScreenerBar[] Live, ResearchPrizrakDecisionTick[] Ticks, DateTimeOffset Known);

    private static Fixture Path(int seedCount, bool mirror, int total = Breakout + 3)
    {
        var seedReceipt = Epoch.AddHours(seedCount * 4).AddMinutes(20);
        var all = Enumerable.Range(0, total).Select(i =>
        {
            decimal c = Math.Min(100m, 50m + 3m * (i / 6));
            (decimal open, decimal high, decimal low, decimal close, decimal volume) = i switch
            {
                Breakout => (100m, 112m, 100m, 110m, 10m),
                Breakout + 1 => (101m, 105m, 100.8m, 104m, 10m),
                Breakout + 2 => (104m, 108m, 103m, 107m, 20m),
                Breakout + 3 => (107m, 109m, 106m, 108m, 10m),
                14 * 6 => (c, c + 1m, 72m, c, 10m),
                _ => (c, c + 1m, c - 1m, c, 10m),
            };
            if (mirror) (open, high, low, close) = (220m - open, 220m - low, 220m - high, 220m - close);
            UtcTimestamp start = new(Epoch.AddHours(i * 4));
            UtcTimestamp end = new(start.Value.AddHours(4));
            UtcTimestamp seen = new(i < seedCount ? seedReceipt : end.Value.AddSeconds(2));
            var bar = new Bar($"synthetic-startup-c45:{i}", new(Symbol), end, start, end,
                new(open), new(high), new(low), new(close), new(volume));
            return new ScreenerBar(Okx, bar, close * volume, seen, seen, i + 1);
        }).ToArray();
        var live = all[seedCount..];
        var ticks = live.Select((bar, i) => new ResearchPrizrakDecisionTick(Okx, Symbol, bar.CloseTime.Value,
            bar.CloseTime.Value.AddSeconds(1), i % 2 == 0 ? 0.01m : 0.02m)).ToArray();
        return new(all[..seedCount], live, ticks, seedReceipt);
    }
}
