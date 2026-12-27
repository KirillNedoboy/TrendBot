using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchRetestStartupTests
{
    private const string Id = "BTC-USDT-SWAP";
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewPostCutoverSetupCanConfirmUsingThirtySeedDays(bool shortSide)
    {
        var (seed, live, known) = Path(180, shortSide);
        var last = Run(seed, live, known);
        var order = Assert.IsType<RetestStudyOrder>(last.Order);
        Assert.Equal("confirmed", last.State);
        Assert.Equal(180, last.SetupIndex);
        Assert.Equal(shortSide ? Direction.Short : Direction.Long, order.Side);
        Assert.Equal(live[^1].ClosedValueAvailableAt.Value, last.DecisionAt);
        Assert.Equal(last.DecisionAt, order.DecisionAt);
        Assert.Equal(last.DecisionAt.AddHours(1), order.ExpiresAt);
    }

    [Theory]
    [InlineData(181)]
    [InlineData(182)]
    public void SeedBreakoutOrRetestMustNotBecomeLivePending(int seedCount)
    {
        var (seed, live, known) = Path(seedCount, false);
        var last = Run(seed, live, known);
        Assert.Null(last.Order);
        Assert.NotEqual("confirmed", last.State);
        Assert.True(last.SetupIndex is null || last.SetupIndex >= seedCount);
    }

    [Fact]
    public void ContinuingSeedBreakoutIsNotAFreshOpportunity()
    {
        var (seed, live, known) = Path(181, false);
        live[0] = Row(181, 124m, 122m, 126m, 10m, false, live[0].ReceiveTime.Value);
        var first = Run(seed, [live[0]], known);
        Assert.Null(first.SetupIndex);
        Assert.Null(first.Order);
    }

    [Theory]
    [InlineData("wrong-contract")]
    [InlineData("wrong-source")]
    [InlineData("unverified")]
    [InlineData("backdated-seed")]
    [InlineData("short")]
    [InlineData("partial-days")]
    [InlineData("gap")]
    [InlineData("stale")]
    [InlineData("not-yet-received")]
    public void BadEvidenceCannotStart(string kind)
    {
        var (seed, live, known) = Path(180, false);
        DateTimeOffset now = live[^1].ClosedValueAvailableAt.Value;
        string id = Id;
        if (kind == "wrong-contract") id = "ETH-USDT-SWAP";
        if (kind == "wrong-source") seed[0] = new("binance", seed[0].Bar, seed[0].QuoteVolume,
            seed[0].ReceiveTime, seed[0].AvailabilityTime, seed[0].StableSequence);
        if (kind == "backdated-seed") seed[0] = new(seed[0].SourceId, seed[0].Bar, seed[0].QuoteVolume,
            seed[0].CloseTime, seed[0].CloseTime, seed[0].StableSequence);
        if (kind == "short") seed = seed[1..];
        if (kind == "partial-days") (seed, live, known) = Path(180, false, 1);
        if (kind == "gap") live = live[1..];
        if (kind == "stale") now = live[^1].CloseTime.Value.AddMinutes(5);
        if (kind == "not-yet-received") now = live[^1].CloseTime.Value;
        Assert.Throws<ArgumentException>(() => ResearchRetest.LatestStartupV1(id, seed, known,
            (_, _, _) => kind != "unverified", live, now, RetestEntry.MarketConfirmation));
    }

    private static RetestStudyFrame Run(ScreenerBar[] seed, ScreenerBar[] live, DateTimeOffset known) =>
        ResearchRetest.LatestStartupV1(Id, seed, known, (id, cut, rows) => id == Id && cut == known && rows.SequenceEqual(seed),
            live, live[^1].ClosedValueAvailableAt.Value, RetestEntry.MarketConfirmation);

    private static (ScreenerBar[], ScreenerBar[], DateTimeOffset) Path(int count, bool shortSide, int shift = 0)
    {
        DateTimeOffset known = Epoch.AddHours((count + shift) * 4).AddSeconds(7);
        var all = Enumerable.Range(0, 183).Select(i =>
        {
            decimal close = 100m + i / 10m, wick = i < 130 ? 2m : 1m;
            var (price, low, high, volume) = i switch
            {
                180 => (120m, 119m, 122m, 10m),
                181 => (119.5m, 118.9m, 120m, 10m),
                182 => (123m, 122.5m, 125m, 12m),
                _ => (close, close - wick, close + wick, 10m)
            };
            return Row(i + shift, price, low, high, volume, shortSide, i < count ? known : Epoch.AddHours((i + shift + 1) * 4).AddSeconds(2));
        }).ToArray();
        return (all[..count], all[count..], known);
    }

    private static ScreenerBar Row(int index, decimal price, decimal low, decimal high, decimal volume,
        bool shortSide, DateTimeOffset received)
    {
        if (shortSide) (price, low, high) = (300m - price, 300m - high, 300m - low);
        var start = new UtcTimestamp(Epoch.AddHours(4 * index));
        var end = new UtcTimestamp(Epoch.AddHours(4 * (index + 1)));
        var bar = new Bar($"seed-test-{index}", new("BTCUSDT"), end, start, end,
            new(price), new(high), new(low), new(price), new(volume));
        return new("okx-usdt-swap:BTCUSDT", bar, price * volume, new(received), new(received), index);
    }
}
