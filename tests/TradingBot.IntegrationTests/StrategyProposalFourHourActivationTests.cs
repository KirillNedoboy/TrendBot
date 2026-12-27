using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalFourHourActivationTests
{
    [Fact]
    public void AdmittedCloseDispatchesActualRetestArmsOnlyAtLastUtcBoundary()
    {
        var bars = SyntheticRetest();
        var last = bars[^1];
        var close = last.CloseTime.Value;
        var asOf = last.ClosedValueAvailableAt.Value;
        decimal? Metadata(string symbol, DateTimeOffset first, DateTimeOffset lastClose, DateTimeOffset known)
        {
            Assert.Equal("BTCUSDT", symbol);
            Assert.Equal(bars[0].Bar.OpenTime.Value, first);
            Assert.Equal(close, lastClose);
            Assert.Equal(asOf, known);
            return 0.1m;
        }

        var active = StrategyProposalSignalScanner.DispatchVerifiedFourHour(bars, close, true, asOf, Metadata);
        Assert.Equal("evaluated-fresh-close", active.Readiness.Retest);
        var hits = active.Candidates.Where(hit => hit.Strategy == "Retest").ToArray();
        Assert.Equal(2, hits.Length);
        Assert.All(hits, hit =>
        {
            Assert.Equal(Direction.Long, hit.Side);
            Assert.Equal(close, hit.CloseUtc);
            Assert.Equal(asOf, hit.AvailableUtc);
            Assert.Equal("4H", hit.Timeframe);
        });

        foreach (var (hour, fresh) in new[] { (close, false), (close.AddHours(1), true) })
        {
            var notDue = StrategyProposalSignalScanner.DispatchVerifiedFourHour(bars, hour, fresh,
                hour.AddSeconds(1), Metadata);
            Assert.Equal("waiting-for-fresh-4h-close", notDue.Readiness.Retest);
            Assert.Empty(notDue.Candidates);
        }
    }

    [Fact]
    public void MissingInvalidOrNotYetKnownInputsNeverProduceCandidates()
    {
        var bars = SyntheticRetest();
        var last = bars[^1];
        foreach (decimal? tick in new decimal?[] { null, 0, -1 })
        {
            var result = StrategyProposalSignalScanner.DispatchVerifiedFourHour(bars, last.CloseTime.Value, true,
                last.ClosedValueAvailableAt.Value, (_, _, _, _) => tick);
            Assert.Empty(result.Candidates);
            Assert.Equal("blocked-instrument-metadata", result.Readiness.Retest);
        }
        var noProvider = StrategyProposalSignalScanner.DispatchVerifiedFourHour(bars, last.CloseTime.Value, true,
            last.ClosedValueAvailableAt.Value, null);
        Assert.Empty(noProvider.Candidates);
        int calls = 0;
        var futureBar = StrategyProposalSignalScanner.DispatchVerifiedFourHour(bars, last.CloseTime.Value, true,
            last.CloseTime.Value, (_, _, _, _) => { calls++; return 1m; });
        Assert.Empty(futureBar.Candidates);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ShorterPrizrakWarmupDoesNotUnlockRetest()
    {
        var bars = SyntheticRetest()[..79];
        var last = bars[^1];
        var result = StrategyProposalSignalScanner.DispatchVerifiedFourHour(bars, last.CloseTime.Value, true,
            last.ClosedValueAvailableAt.Value, (_, _, _, _) => 0.1m);
        Assert.Equal("evaluated-fresh-close", result.Readiness.Prizrak);
        Assert.Equal("warmup-insufficient-okx-history", result.Readiness.Retest);
        Assert.DoesNotContain(result.Candidates, hit => hit.Strategy == "Retest");
    }

    [Fact]
    public void LocalEvidenceFailureCannotEscapeOptionalFourHourBranch()
    {
        var bars = SyntheticRetest();
        var last = bars[^1];
        var result = StrategyProposalSignalScanner.DispatchVerifiedFourHour(bars, last.CloseTime.Value, true,
            last.ClosedValueAvailableAt.Value, (_, _, _, _) => throw new IOException("Synthetic evidence removed"));
        Assert.Empty(result.Candidates);
        Assert.Equal("blocked-4h-input:IOException", result.Readiness.Prizrak);
        Assert.Equal(result.Readiness.Prizrak, result.Readiness.Retest);
    }

    // Same distinguishing breakout/retest geometry as the offline ConfirmFirst control;
    // here it must cross the actual observer boundary with a separate availability clock.
    private static ScreenerBar[] SyntheticRetest() => Enumerable.Range(0, 183).Select(i =>
    {
        decimal c = 100m + i / 10m, wick = i < 130 ? 2m : 1m;
        (decimal close, decimal low, decimal high, decimal vol) = i switch
        {
            180 => (120m, 119m, 122m, 10m),
            181 => (119.5m, 118.9m, 120m, 10m),
            182 => (123m, 122.5m, 125m, 12m),
            _ => (c, c - wick, c + wick, 10m)
        };
        UtcTimestamp open = new(DateTimeOffset.UnixEpoch.AddHours(4 * i));
        UtcTimestamp end = new(open.Value.AddHours(4)), availability = new(end.Value.AddSeconds(1));
        Bar bar = new($"synthetic-activation:{i}", new InstrumentId("BTCUSDT"), end, open, end,
            new(close), new(high), new(low), new(close), new(vol));
        return new ScreenerBar("okx-usdt-swap:BTCUSDT", bar, close * vol, availability, availability, i + 1);
    }).ToArray();
}
