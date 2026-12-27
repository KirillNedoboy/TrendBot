using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalPrizrakFourHourActivationTests
{
    private const int Breakout = 162;

    [Theory]
    [InlineData(false, Direction.Long, 101, 99)]
    [InlineData(true, Direction.Short, 119, 121)]
    public void FullPolicyDispatchesOnlyOnTheConfirmedFreshClose(bool mirror, Direction side, int level, int stop)
    {
        ScreenerBar[] history = History(mirror);
        Assert.DoesNotContain(Dispatch(history[..^1]).Candidates, hit => hit.Strategy == "Prizrak");

        var dispatch = Dispatch(history);
        Assert.Equal("evaluated-fresh-close", dispatch.Readiness.Prizrak);
        Assert.Equal("warmup-insufficient-okx-history", dispatch.Readiness.Retest);
        var hit = Assert.Single(dispatch.Candidates);
        Assert.Equal("Prizrak", hit.Strategy);
        Assert.Equal("confirmed-level-retest", hit.Variant);
        Assert.Equal("BTCUSDT", hit.Symbol);
        Assert.Equal("4H", hit.Timeframe);
        Assert.Equal(side, hit.Side);
        Assert.Equal((decimal)level, hit.Reference);
        Assert.Equal((decimal)stop, hit.Stop);
        Assert.Equal(history[Breakout].CloseTime.Value, hit.AnchorUtc);
        Assert.Equal(history[^1].CloseTime.Value, hit.CloseUtc);
        Assert.Equal(history[^1].ClosedValueAvailableAt.Value, hit.AvailableUtc);
        Assert.NotEqual(hit.CloseUtc, hit.AvailableUtc);

        var recovery = Dispatch(history, fresh: false);
        Assert.Equal("waiting-for-fresh-4h-close", recovery.Readiness.Prizrak);
        Assert.Empty(recovery.Candidates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SamePriceAtPriorMeanCannotConfirmAndLateRetestCannotBackdate(bool mirror)
    {
        ScreenerBar[] history = History(mirror, confirmationVolume: 10m);
        var lowVolume = Dispatch(history);
        Assert.Equal("evaluated-fresh-close", lowVolume.Readiness.Prizrak);
        Assert.Empty(lowVolume.Candidates);

        history = History(mirror);
        var retest = history[Breakout + 1];
        UtcTimestamp late = history[^1].CloseTime;
        history[Breakout + 1] = new(retest.SourceId, retest.Bar, retest.QuoteVolume, late, late, retest.StableSequence);
        var lateRetest = Dispatch(history);
        Assert.Equal("blocked-late-4h-history", lateRetest.Readiness.Prizrak);
        Assert.Empty(lateRetest.Candidates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmaArmKeepsItsSeedAfterLevelArmHasAlreadyConfirmed(bool mirror)
    {
        var prefix = History(mirror);
        Assert.Equal("confirmed-level-retest", Assert.Single(Dispatch(prefix).Candidates).Variant);
        var retest = Append(prefix, mirror, 101m, 105m, 99.8m, 104m, 10m);
        Assert.Empty(Dispatch(retest).Candidates);
        var confirmation = Append(retest, mirror, 104m, 108m, 103m, 107m, 20m);
        var separate = Assert.Single(Dispatch(confirmation).Candidates);
        Assert.Equal("confirmed-ema34-pullback", separate.Variant);
        Assert.Equal(prefix[Breakout].CloseTime.Value, separate.AnchorUtc);
        Assert.Equal(confirmation[^1].CloseTime.Value, separate.CloseUtc);
        Assert.Empty(Dispatch(confirmation, fresh: false).Candidates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoincidentRetestAndConfirmationIsOneSharedCandidate(bool mirror)
    {
        var prefix = History(mirror)[..(Breakout + 1)];
        var retest = Append(prefix, mirror, 101m, 105m, 99.8m, 104m, 10m);
        Assert.Empty(Dispatch(retest).Candidates);
        var confirmation = Append(retest, mirror, 104m, 108m, 103m, 107m, 20m);
        var shared = Assert.Single(Dispatch(confirmation).Candidates);
        Assert.Equal("confirmed-level-and-ema34", shared.Variant);
        Assert.Equal(mirror ? Direction.Short : Direction.Long, shared.Side);
        var evidence = Assert.IsType<StrategyProposalSignalScanner.PrizrakRetestEvidence>(shared.PrizrakEvidence);
        Assert.Equal(shared.Reference, evidence.Level);
        Assert.NotEqual(evidence.Level, evidence.Ema34Center);
        Assert.Equal(retest[^1].CloseTime.Value, evidence.RetestCloseUtc);
        Assert.Equal(retest[^1].ClosedValueAvailableAt.Value, evidence.RetestAvailableUtc);
        Assert.True(evidence.RetestAvailableUtc < shared.AvailableUtc);
        var data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(shared, ProposalCompareCommand.Json);
        Assert.Equal(shared, System.Text.Json.JsonSerializer.Deserialize<StrategyProposalSignalScanner.ProposalHit>(
            data, ProposalCompareCommand.Json));
    }

    private static ScreenerBar[] Append(ScreenerBar[] prefix, bool mirror, decimal open, decimal high,
        decimal low, decimal close, decimal volume)
    {
        if (mirror)
            (open, high, low, close) = (220m - open, 220m - low, 220m - high, 220m - close);
        var from = prefix[^1].CloseTime;
        UtcTimestamp end = new(from.Value.AddHours(4));
        UtcTimestamp seen = new(end.Value.AddSeconds(1));
        var bar = new Bar($"synthetic-branch:{prefix.Length}", new("BTCUSDT"), end, from, end,
            new(open), new(high), new(low), new(close), new(volume));
        return [.. prefix, new ScreenerBar(prefix[^1].SourceId, bar, close * volume, seen, seen, prefix.Length + 1)];
    }

    private static StrategyProposalSignalScanner.FourHourDispatch Dispatch(ScreenerBar[] history, bool fresh = true)
    {
        var latest = history[^1];
        return StrategyProposalSignalScanner.DispatchVerifiedFourHour(history, latest.CloseTime.Value, fresh,
            latest.ClosedValueAvailableAt.Value, (_, _, _, _) => 0.01m);
    }

    private static ScreenerBar[] History(bool mirror, decimal confirmationVolume = 20m) =>
        Enumerable.Range(0, Breakout + 3).Select(i =>
        {
            // Rising complete UTC days and a confirmed daily pivot establish the higher regime
            // before a flat channel; no external higher bars, seeded breakout, or disabled gates.
            decimal c = Math.Min(100m, 50m + 3m * (i / 6));
            (decimal open, decimal high, decimal low, decimal close, decimal volume) = i switch
            {
                Breakout => (100m, 112m, 100m, 110m, 10m),
                Breakout + 1 => (101m, 105m, 100.8m, 104m, 10m),
                Breakout + 2 => (104m, 108m, 103m, 107m, confirmationVolume),
                14 * 6 => (c, c + 1m, 72m, c, 10m),
                _ => (c, c + 1m, c - 1m, c, 10m),
            };
            if (mirror)
                (open, high, low, close) = (220m - open, 220m - low, 220m - high, 220m - close);

            UtcTimestamp from = new(DateTimeOffset.UnixEpoch.AddHours(i * 4));
            UtcTimestamp end = new(from.Value.AddHours(4));
            UtcTimestamp available = new(end.Value.AddSeconds(1));
            var bar = new Bar($"synthetic-prizrak-dispatch:{i}", new("BTCUSDT"), end, from, end,
                new(open), new(high), new(low), new(close), new(volume));
            return new ScreenerBar("okx-usdt-swap:BTCUSDT", bar, close * volume, available, available, i + 1);
        }).ToArray();
}
