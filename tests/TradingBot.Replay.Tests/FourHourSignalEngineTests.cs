using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class FourHourSignalEngineTests
{
    private const int Decision = 365 * 4;
    private const string Symbol = "ETHUSDT";
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MissingHoursWrongSymbolAndCancellationCannotProduceSignals()
    {
        Assert.Empty(Evaluate([]).Signals);
        Assert.Equal("warmup", Evaluate([Hour(1), Hour(2), Hour(3)]).PrizrakState);
        Assert.Throws<ArgumentException>(() => Evaluate([Hour(1), Hour(3)]));
        Assert.Throws<ArgumentException>(() => FourHourSignalEngine.Evaluate("BTCUSDT", [Hour(1)],
            TestContext.Current.CancellationToken));
        Assert.Throws<OperationCanceledException>(() => FourHourSignalEngine.Evaluate(Symbol, [], new(true)));
    }

    [Fact]
    public void WarmupCountsOnlyDaysAlreadyCompleteAtTheFourHourOpen()
    {
        // The series begins inside day one. That day never becomes a daily observation.
        var hours = Enumerable.Range(1, 31 * 24 + 3).Select(i => Hour(i)).ToArray();
        Check(16 * 24 + 3, "warmup", "warmup");
        Check(16 * 24 + 4, "neutral", "warmup");
        Check(31 * 24 + 3, "neutral", "warmup");
        Check(31 * 24 + 4, "neutral", "neutral");

        void Check(int close, string prizrak, string retest)
        {
            var result = Evaluate(hours[..(close - 1)]);
            Assert.Empty(result.Signals);
            Assert.Equal(prizrak, result.PrizrakState);
            Assert.Equal(retest, result.RetestState);
        }
    }

    [Fact]
    public void RetestRemainsIndependentWhenOnlyTheLongerPrizrakChannelBlocksABreakout()
    {
        var hours = History(false);
        // This peak is outside the Retest lookback of 20 bars and inside Prizrak's 55.
        const int peak = 335 * 4;
        hours[peak] = Hour(peak, open: 100m, high: 106m, low: 99m, close: 100m);
        var result = Evaluate(hours);
        Assert.Equal("confirmed", result.RetestState);
        Assert.Equal(FourHourStrategies.Retest, Assert.Single(result.Signals).Strategy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConcurrentDecisionsAreStableAcrossPrefixesAndRequireStrictTradeThrough(bool mirror)
    {
        var hours = History(mirror);
        var before = Evaluate(hours[..^1]);
        Assert.Empty(before.Signals);
        Assert.Equal("awaiting-confirmation", before.PrizrakState);
        Assert.Equal("awaiting-confirmation", before.RetestState);
        var result = Evaluate(hours);
        Assert.Equal("confirmed", result.PrizrakState);
        Assert.Equal("confirmed", result.RetestState);
        Assert.Equal([FourHourStrategies.Prizrak, FourHourStrategies.Retest], result.Signals.Select(s => s.Strategy));
        Assert.Equal(2, result.Signals.DistinctBy(s => s.SignalId).Count());
        decimal limit = result.Signals[0].Limit;
        decimal touch = mirror ? 200m - limit : limit;
        Assert.All(result.Signals, s =>
        {
            Assert.Equal(mirror ? "Short" : "Long", s.Side);
            Assert.Equal("Pending", s.State);
            Assert.Equal(Start.AddHours(Decision), s.DecisionUtc);
            Assert.Equal(s.DecisionUtc.AddHours(1), s.ExpiresUtc);
            Assert.Equal(mirror ? 101m : 99m, s.InitialStop);
            Assert.Equal(limit, s.Limit);
            Assert.Null(s.EntryUtc);
        });

        Check(Hour(Decision, mirror, low: touch), "Expired");
        Check(Hour(Decision, mirror, open: touch, low: touch - 1m), "Rejected");
        Check(Hour(Decision, mirror, low: touch - 0.01m), "Active");
        Check(Hour(Decision, mirror, low: 99m), "Closed");

        void Check(ScreenerBar first, string state)
        {
            var follow = Evaluate([.. hours, first]).Signals;
            Assert.Equal(result.Signals.Select(s => s.SignalId), follow.Select(s => s.SignalId));
            Assert.All(follow, s =>
            {
                Assert.Equal(state, s.State);
                Assert.Equal(state is "Active" or "Closed" ? s.ExpiresUtc : (DateTimeOffset?)null, s.EntryUtc);
                Assert.Equal(state == "Closed" ? s.ExpiresUtc : (DateTimeOffset?)null, s.ExitUtc);
                if (state == "Closed")
                    Assert.True(s.NetPercent < s.GrossPercent && s.GrossPercent < 0m);
                else
                    Assert.Null(s.NetPercent);
            });
            if (state == "Active") return;

            // A later strict trade-through must not reopen expired/rejected signals or revise a stop exit.
            var appended = Enumerable.Range(Decision + 1, 24).Select(i => Hour(i, mirror, low: 95m));
            var extended = Evaluate([.. hours, first, .. appended]).Signals.ToDictionary(s => s.SignalId);
            foreach (var prior in follow)
            {
                var current = extended[prior.SignalId];
                Assert.Equal(prior.Stops.ToArray(), current.Stops.ToArray());
                Assert.Equal(prior, current with { Stops = prior.Stops });
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TimeExitAndTrailingGapMatchT019OnBothSides(bool mirror, bool gap)
    {
        // A partial first UTC block must not shift the hourly execution clock.
        var history = History(mirror)[1..];
        var follow = Enumerable.Range(Decision, 97).Select(i => Hour(i, mirror)).ToArray();
        if (gap)
        {
            follow[3] = Hour(Decision + 3, mirror, high: 112m, close: 110m);
            follow[4] = Hour(Decision + 4, mirror, open: 100m, low: 100m);
        }
        int boundary = gap ? 4 : 96;
        var active = Evaluate([.. history, .. follow[..boundary]]).Signals;
        Assert.All(active, signal =>
        {
            Assert.Equal("Active", signal.State);
            Assert.Null(signal.ExitUtc);
            Assert.Null(signal.NetPercent);
            if (gap)
                Assert.Equal(Start.AddHours(Decision + 4), signal.Stops[^1].AtUtc);
        });
        ScreenerBar[] hours = [.. history, .. follow];
        var actual = Evaluate(hours).Signals;
        Assert.Equal(2, actual.Count);
        Assert.Equal(active.Select(s => s.SignalId), actual.Select(s => s.SignalId));
        var setup = ConfirmedBreakoutStrategy.AggregateFourHour(hours);
        foreach (var signal in actual)
        {
            Assert.Equal("Closed", signal.State);
            Assert.Equal(gap ? "gap-through-stop-open-reference" : "declared-time-exit-next-open", signal.Reason);
            Assert.Equal(Start.AddHours(Decision + boundary), signal.ExitUtc);
            var frames = signal.Strategy == FourHourStrategies.Prizrak
                ? PrizrakResearch.CFrames(setup, PrizrakResearch.DailyFromFourHour(setup))
                : ConfirmedBreakoutStrategy.Evaluate(setup, ConfirmedBreakoutMode.Retest).Select(f => f.Exit).ToArray();
            NetHoldingTrace trace = new(null, false);
            var original = SignalNetHoldingEvaluator.Evaluate(mirror ? Direction.Short : Direction.Long,
                new(Start.AddHours(Decision)), mirror ? 101m : 99m, null, hours, SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hours),
                new("test", ResearchHoldingExit.Trailing21, TimeSpan.FromHours(96), 0.5m, null),
                new("test", 2m, 5m, 1.5m, new(1m, 0.05m), ResearchLiquidityRole.Maker,
                    ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker),
                new(0.01m, 0.001m, 0.001m, 20m), new(10_000m, 0.005m, 5_000m),
                new(Symbol, new(["2025-03"]), new([])), IntrabarCollisionPolicy.PessimisticStopFirst,
                trace, new(frames, 363, true, true, AsymmetricExit: true, FourHourSetup: setup));
            Assert.Equal(ResearchNetOutcomeState.Closed, original.State);
            Assert.Equal(original.EntryFillPrice, signal.Limit);
            Assert.Equal(original.LastStop, signal.CurrentStop);
            Assert.Equal(original.ExitedAtUtc!.Value, signal.ExitUtc);
            Assert.Equal(Assert.Single(trace.Legs).Fill, signal.ExitPrice);
            Assert.Equal(original.Reason, signal.Reason);
            Assert.Equal(original.NetReturnPercent, signal.NetPercent);
            Assert.Equal(original.GrossReturnPercent, signal.GrossPercent);
        }
    }

    private static FourHourEvaluation Evaluate(ScreenerBar[] hours) =>
        FourHourSignalEngine.Evaluate(Symbol, hours, TestContext.Current.CancellationToken);

    private static ScreenerBar[] History(bool mirror) => Enumerable.Range(0, Decision).Select(i =>
    {
        decimal price = Math.Min(100m, 80m + i / 24);
        return (i / 4) switch
        {
            348 => Hour(i, mirror, 100m, 101m, 97m, 100m),
            360 => Hour(i, mirror, 100m, 105m, 99.5m, 102m),
            361 => Hour(i, mirror, 100m, 103m, 99.5m, 102m),
            362 or 363 => Hour(i, mirror, 102m, 103m, 101m, 102m),
            364 => Hour(i, mirror, 102m, 104.5m, 98m, 104m, 20m),
            // Leave 14 complete days before the daily pivot confirms even with a partial first UTC day.
            _ => Hour(i, mirror, price, price + 1m, i == 264 ? 70m : price - 1m, price)
        };
    }).ToArray();

    private static ScreenerBar Hour(int i, bool mirror = false, decimal open = 104m, decimal high = 105m,
        decimal low = 103m, decimal close = 104m, decimal volume = 10m)
    {
        if (mirror) (open, high, low, close) = (200m - open, 200m - low, 200m - high, 200m - close);
        UtcTimestamp from = new(Start.AddHours(i)), until = new(from.Value.AddHours(1));
        Bar bar = new($"bar-{i}", new(Symbol), until, from, until, new(open), new(high), new(low), new(close), new(volume));
        return new("fixture", bar, volume * close, until, until, i + 1);
    }
}
