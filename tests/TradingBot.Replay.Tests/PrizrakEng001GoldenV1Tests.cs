using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

// Synthetic source baseline for the public 4H engine used by the current observer.
// It does not load the installed observer, an exchange feed, or stored data.
public sealed class PrizrakEng001GoldenV1Tests
{
    private const string Symbol = "ETHUSDT";
    private const int Decision = 365 * 4;
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void C134StrictVolumeBoundaryAndExactDecisionCut(bool mirror)
    {
        // Price and calendar path shared with the concurrent-decision fixture in
        // FourHourSignalEngineTests; change only one hour's volume across the boundary.
        var hours = History(mirror);

        FourHourEvaluation Run(ScreenerBar[] prefix) =>
            FourHourSignalEngine.Evaluate(Symbol, prefix, TestContext.Current.CancellationToken);

        var atMean = Run(hours);
        Assert.DoesNotContain(atMean.Signals, s => s.Strategy == FourHourStrategies.Prizrak);
        const int last = Decision - 1;
        hours[last] = Hour(last, mirror, 102m, 104.5m, 98m, 104m, 10.01m);

        var incomplete = Run(hours[..^1]);
        Assert.Equal("awaiting-confirmation", incomplete.PrizrakState);
        Assert.DoesNotContain(incomplete.Signals, s => s.Strategy == FourHourStrategies.Prizrak);

        var confirmed = Run(hours);
        Assert.Equal("confirmed", confirmed.PrizrakState);
        var signal = Assert.Single(confirmed.Signals, s => s.Strategy == FourHourStrategies.Prizrak);
        Assert.Equal(mirror ? "Short" : "Long", signal.Side);
        Assert.Equal(Start.AddHours(Decision), signal.DecisionUtc);
        Assert.Equal(Start.AddHours(Decision + 1), signal.ExpiresUtc);
        Assert.Equal(mirror ? 101m : 99m, signal.InitialStop);
        Assert.Equal("Pending", signal.State);
        Assert.Null(signal.EntryUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReconstructedClosedPrefixKeepsIdentityAndUnfilledExpiry(bool mirror)
    {
        FourHourEvaluation Run(ScreenerBar[] prefix) =>
            FourHourSignalEngine.Evaluate(Symbol, prefix, TestContext.Current.CancellationToken);
        FourHourSignal Pick(FourHourEvaluation result) =>
            Assert.Single(result.Signals, s => s.Strategy == FourHourStrategies.Prizrak);

        ScreenerBar[] ConfirmedPrefix()
        {
            var prefix = History(mirror);
            prefix[^1] = Hour(Decision - 1, mirror, 102m, 104.5m, 98m, 104m, 10.01m);
            return prefix;
        }

        var first = Pick(Run(ConfirmedPrefix()));
        // Simulate a fresh process rebuilding the hourly prefix without carrying any engine state.
        // At the next hour's open no closed hour is available to decide whether the limit filled.
        var atOpen = Pick(Run(ConfirmedPrefix()));
        Assert.Equal(first, atOpen with { Stops = first.Stops });
        Assert.Equal(first.Stops.ToArray(), atOpen.Stops.ToArray());
        Assert.Equal("Pending", atOpen.State);
        Assert.Null(atOpen.EntryUtc);

        decimal touch = mirror ? 200m - first.Limit : first.Limit;
        FourHourSignal ReconstructExpiry() => Pick(Run(
            [.. ConfirmedPrefix(), Hour(Decision, mirror, touch + 1m, touch + 2m, touch, touch + 1m)]));
        var expired = ReconstructExpiry();
        var restarted = ReconstructExpiry();
        Assert.Equal(first.SignalId, expired.SignalId);
        Assert.Equal("Expired", expired.State);
        Assert.Equal("limit-unfilled", expired.Reason);
        Assert.Null(expired.EntryUtc);
        Assert.Equal(expired, restarted with { Stops = expired.Stops });
        Assert.Equal(expired.Stops.ToArray(), restarted.Stops.ToArray());
    }

    private static ScreenerBar[] History(bool mirror) =>
        Enumerable.Range(0, Decision).Select(i =>
        {
            decimal price = Math.Min(100m, 80m + i / 24);
            return (i / 4) switch
            {
                348 => Hour(i, mirror, 100m, 101m, 97m, 100m),
                360 => Hour(i, mirror, 100m, 105m, 99.5m, 102m),
                361 => Hour(i, mirror, 100m, 103m, 99.5m, 102m),
                362 or 363 => Hour(i, mirror, 102m, 103m, 101m, 102m),
                364 => Hour(i, mirror, 102m, 104.5m, 98m, 104m),
                _ => Hour(i, mirror, price, price + 1m, i == 264 ? 70m : price - 1m, price)
            };
        }).ToArray();

    private static ScreenerBar Hour(int i, bool mirror, decimal open, decimal high, decimal low, decimal close,
        decimal volume = 10m)
    {
        if (mirror) (open, high, low, close) = (200m - open, 200m - low, 200m - high, 200m - close);
        UtcTimestamp from = new(Start.AddHours(i)), until = new(from.Value.AddHours(1));
        Bar bar = new($"bar-{i}", new(Symbol), until, from, until, new(open), new(high), new(low), new(close), new(volume));
        return new("fixture", bar, volume * close, until, until, i + 1);
    }
}
