using Xunit;

namespace TradingBot.Core.Tests;

public sealed class PrizrakC45Tests
{
    [Fact]
    public void DailyAggregationDropsPartialDaysAndWaitsForEveryNativeInput()
    {
        ScreenerBar[] bars = Enumerable.Range(1, 16).Select(i => Candle(i * 4, 100m + i, 4, volume: i)).ToArray();
        bars[6] = Candle(28, 107m, 4, delay: 20, low: 80m, high: 130m, volume: 7m);
        var day = Assert.Single(PrizrakResearch.DailyFromFourHour(bars));
        Assert.Equal(bars[5].Bar.OpenTime, day.Bar.OpenTime);
        Assert.Equal(bars[10].CloseTime, day.CloseTime);
        Assert.Equal(bars[6].ReceiveTime, day.ReceiveTime);
        Assert.Equal(bars[6].ClosedValueAvailableAt, day.ClosedValueAvailableAt);
        Assert.Equal(bars[10].StableSequence, day.StableSequence);
        Assert.Equal((106m, 130m, 80m, 111m, 51m), (day.Bar.Open.Value, day.Bar.High.Value,
            day.Bar.Low.Value, day.Close.Value, day.Bar.Volume.Value));
        Assert.Equal(bars[5..11].Sum(b => b.QuoteVolume), day.QuoteVolume);
        Assert.Equal(day, Assert.Single(PrizrakResearch.DailyFromFourHour(bars[5..11])));
        Assert.Empty(PrizrakResearch.DailyFromFourHour(bars[..10]));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.DailyFromFourHour([bars[5], bars[7]]));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.DailyFromFourHour([Candle(1, hours: 4)]));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.DailyFromFourHour(Flat(24)));
    }

    [Fact]
    public void FourHourDecisionsUseDailyEmaOnlyAfterCloseAndExpireStaleDays()
    {
        ScreenerBar[] setup = Enumerable.Range(0, 16 * 6 + 1).Select(i => Candle(i * 4, 100m + i, 4)).ToArray();
        var daily = PrizrakResearch.DailyFromFourHour(setup).Take(14).ToArray();
        daily[13] = Candle(13 * 24, 190m, 24, delay: 5);
        var frames = PrizrakResearch.C45FourHourFrames(setup, daily);
        Assert.All(frames, f => Assert.Null(f.Trend));
        Assert.All(frames.Take(13 * 6), f => Assert.Null(f.Daily));
        Assert.All(frames.Skip(13 * 6).Take(6), f => Assert.Equal(Direction.Long, f.Daily));
        Assert.Null(frames[14 * 6].Daily);
        Assert.Equal(Direction.Long, frames[14 * 6 + 1].Daily);
        Assert.Null(frames[15 * 6].Daily);
        Assert.Equal(frames.Take(14 * 6), PrizrakResearch.C45FourHourFrames(setup[..(14 * 6)], daily[..13]));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45FourHourFrames(Flat(1), daily));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45FourHourFrames(setup, setup));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45FourHourFrames([Candle(0, hours: 4, delay: 1)], daily));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45Frames(setup, daily));
    }

    [Fact]
    public void ConfirmationVolumeAndAsymmetricEntriesCountNativeSetupBars()
    {
        ScreenerBar[] Setup(int step) => Enumerable.Range(0, 23)
            .Select(i => Candle(i * step, i == 22 ? 90m : 100m + i, step, open: i == 22 ? 91m : null,
                high: i == 22 ? 92m : null, volume: i == 21 ? 11m : 10m)).ToArray();
        var hourly = PrizrakResearch.C45Frames(Setup(1), []);
        var four = PrizrakResearch.C45FourHourFrames(Setup(4), []);
        Assert.Equal(hourly, four);
        Assert.False(four[20].HighVolume);
        Assert.True(four[21].HighVolume);
        Assert.True(four[21].LongPass);
        Assert.True(four[22].ShortPass);
    }

    [Theory]
    [InlineData(Direction.Long, 1)]
    [InlineData(Direction.Short, -1)]
    public void DailyUsesOnlyFullUtcDaysAndSeedsWithTenDayMean(Direction side, int sign)
    {
        // First ten closes average 200. A first-close EMA seed would still point the other way.
        ScreenerBar[] setup = Enumerable.Range(1, 15 * 24).Select(hour =>
        {
            int day = hour / 24;
            decimal delta = day switch { 0 => -150m, 1 => 90m, <= 10 => -10m, <= 13 => 2m, _ => -50m };
            return Candle(hour, 200m + sign * delta);
        }).ToArray();
        var frames = PrizrakResearch.C45Frames(setup, []);
        int ready = 14 * 24 - 1;
        Assert.All(frames.Take(ready), frame => Assert.Null(frame.Daily));
        Assert.All(frames.Skip(ready).Take(24), frame => Assert.Equal(side, frame.Daily));
        Assert.Equal(side == Direction.Long ? Direction.Short : Direction.Long, frames[^1].Daily);
    }

    [Fact]
    public void DailyRejectsCloseAgainstSlopeAndFlatAverage()
    {
        ScreenerBar[] setup = Enumerable.Range(0, 15 * 24 + 1).Select(hour =>
            Candle(hour, (hour / 24) switch { 13 => 160m, 14 => 105m, _ => 100m })).ToArray();
        var frames = PrizrakResearch.C45Frames(setup, []);
        Assert.Null(frames[13 * 24].Daily);
        Assert.Equal(Direction.Long, frames[14 * 24].Daily);
        Assert.Null(frames[15 * 24].Daily);
    }

    [Theory]
    [InlineData(Direction.Long, 1)]
    [InlineData(Direction.Short, -1)]
    public void FourHourTrendRequiresFiftyBarsAndExpiresUntilNextSnapshotArrives(Direction side, int sign)
    {
        ScreenerBar[] higher = Enumerable.Range(0, 51)
            .Select(i => Candle(i * 4, 100m + sign * i, hours: 4, delay: i == 50 ? 2 : 0)).ToArray();
        var frames = PrizrakResearch.C45Frames(Flat(209), higher);
        Assert.All(frames.Take(200), frame => Assert.Null(frame.Trend));
        Assert.All(frames.Skip(200).Take(4), frame => Assert.Equal(side, frame.Trend));
        Assert.Null(frames[204].Trend);
        Assert.Equal(side, frames[205].Trend);
        Assert.Equal(side, frames[207].Trend);
        Assert.Null(frames[208].Trend);
    }

    [Fact]
    public void ZeroDirectionalMovementSeedsZeroAdxThenFourthDirectionalBarCrossesTwenty()
    {
        ScreenerBar[] higher = Enumerable.Range(0, 54)
            .Select(i => Candle(i * 4, 100m + 10m * Math.Max(0, i - 49), hours: 4)).ToArray();
        var frames = PrizrakResearch.C45Frames(Flat(217), higher);
        // The 3rd DX of 100 gives 100*(1-(13/14)^3) = 19.9344..., the 4th gives 25.653...
        Assert.Null(frames[212].Trend);
        Assert.Equal(Direction.Long, frames[216].Trend);
    }

    [Fact]
    public void WidthIncludesLatestBarAndAcceptsExactlyFourAtr()
    {
        Direction? Trend(decimal width)
        {
            ScreenerBar[] higher = Enumerable.Range(0, 50).Select(i =>
            {
                decimal close = 100m + 3m * i;
                return Candle(i * 4, close, hours: 4, low: close - width / 2, high: close + width / 2);
            }).ToArray();
            return PrizrakResearch.C45Frames(Flat(201), higher)[^1].Trend;
        }

        // Last 20 bars span 19 steps of 3 plus one bar's width, with constant TR.
        Assert.Equal(Direction.Long, Trend(19m));
        Assert.Null(Trend(19.01m));
    }

    [Fact]
    public void VolatilityContractionVetoesAnOtherwiseWideDirectionalMove()
    {
        ScreenerBar[] higher = Enumerable.Range(0, 50).Select(i =>
        {
            decimal close = 100m + i;
            decimal radius = i < 25 ? 10m : 1m;
            return Candle(i * 4, close, hours: 4, low: close - radius, high: close + radius);
        }).ToArray();
        // ATR14 = 2 + 18*(13/14)^25 < 5, ATR50 = 11, range = 21.
        Assert.Null(PrizrakResearch.C45Frames(Flat(201), higher)[^1].Trend);
    }

    [Fact]
    public void VolumeExcludesCurrentAndUsesPreviousTwentyBaseVolumesStrictly()
    {
        ScreenerBar[] setup = Flat(23);
        setup[0] = Candle(0, 100m, volume: 30m);
        setup[19] = Candle(19, 100m, volume: 50m);
        setup[20] = Candle(20, 200m, volume: 13m);
        setup[21] = Candle(21, 50m, volume: 12.16m);
        setup[22] = Candle(22, 100m, volume: 12.25m);
        var frames = PrizrakResearch.C45Frames(setup, []);
        Assert.All(frames.Take(21), frame => Assert.False(frame.HighVolume));
        Assert.True(frames[21].HighVolume);
        Assert.False(frames[22].HighVolume);
    }

    [Fact]
    public void EntryGatesRequireRisingThreeHourEmaOrBearishCloseInBottomThird()
    {
        ScreenerBar[] setup = [Candle(0, 100m), Candle(1, 80m), Candle(2, 80m), Candle(3, 99m),
            Candle(4, 120m), Candle(5, 90m, open: 91m, low: 89m, high: 92m),
            Candle(6, 90m, open: 91m, low: 89m, high: 91.99m), Candle(7, 90m, open: 90m, low: 89m, high: 92m),
            Candle(8, 110m, open: 111m, low: 109m, high: 112m)];
        var frames = PrizrakResearch.C45Frames(setup, []);
        Assert.False(frames[3].LongPass);
        Assert.True(frames[4].LongPass);
        Assert.True(frames[5].ShortPass);
        Assert.False(frames[6].ShortPass);
        Assert.False(frames[7].ShortPass);
        Assert.False(frames[8].ShortPass);
    }

    [Fact]
    public void TruncatingBothSeriesAtDecisionLeavesAllComputedFramesUnchanged()
    {
        ScreenerBar[] setup = Enumerable.Range(0, 370).Select(i => Candle(i, 100m + i, volume: i + 1m)).ToArray();
        ScreenerBar[] higher = Enumerable.Range(0, 100).Select(i => Candle(4 * i, 100m + i, hours: 4)).ToArray();
        var frames = PrizrakResearch.C45Frames(setup, higher);
        foreach (int count in new[] { 1, 20, 21, 199, 200, 201, 312, 313, 316, 317, 369 })
        {
            Assert.Equal(frames.Take(count), PrizrakResearch.C45Frames(setup[..count], higher[..((count - 1) / 4)]));
        }
    }

    [Fact]
    public void RejectsHolesLateSetupAndWrongOrMisalignedTimeframes()
    {
        Assert.Empty(PrizrakResearch.C45Frames([], []));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45Frames([Candle(0), Candle(2)], []));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45Frames([Candle(0, delay: 1)], []));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45Frames([Candle(0, hours: 2)], []));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45Frames(Flat(1), [Candle(0, hours: 8)]));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.C45Frames(Flat(1), [Candle(1, hours: 4)]));
    }

    private static ScreenerBar[] Flat(int count) => Enumerable.Range(0, count).Select(i => Candle(i)).ToArray();

    private static ScreenerBar Candle(int hour, decimal close = 100m, int hours = 1, int delay = 0,
        decimal? open = null, decimal? low = null, decimal? high = null, decimal volume = 10m)
    {
        UtcTimestamp start = new(DateTimeOffset.UnixEpoch.AddHours(hour));
        UtcTimestamp end = new(start.Value.AddHours(hours));
        UtcTimestamp available = new(end.Value.AddHours(delay));
        Bar bar = new($"fixture-{hours}-{hour}", new("TESTUSDT"), end, start, end, new(open ?? close),
            new(high ?? close + 1m), new(low ?? close - 1m), new(close), new(volume));
        return new("fixture", bar, volume * close, available, available, hour + 1);
    }
}
