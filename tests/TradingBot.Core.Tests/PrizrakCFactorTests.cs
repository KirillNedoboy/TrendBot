using Xunit;

namespace TradingBot.Core.Tests;

public sealed class PrizrakCFactorTests
{
    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void GatesAndIndicatorsUseOnlyClosedAvailablePrefixes(Direction side)
    {
        ScreenerBar[] setup = Flat(69);
        setup[61] = Candle(61, side == Direction.Long ? 102m : 98m);
        setup[62] = Candle(62, side == Direction.Long ? 98m : 102m);
        ScreenerBar[] higher = Higher(side);
        var frames = PrizrakResearch.CFrames(setup, higher);
        Assert.Equal(setup.Length, frames.Count);
        Assert.Null(frames[12].Atr);
        Assert.Equal(2m, frames[13].Atr);
        Assert.All(frames.Take(60), frame =>
        {
            Assert.Null(frame.Regime);
            Assert.Equal(0, frame.RegimeId);
            Assert.False(frame.DirectionPass);
            Assert.False(frame.StrengthPass);
        });
        Assert.Equal(side, frames[60].Regime);
        Assert.Equal(1, frames[60].RegimeId);
        Assert.False(frames[60].DirectionPass);
        Assert.True(frames[60].StrengthPass);
        Assert.True(frames[61].DirectionPass);
        Assert.Equal(100m + (side == Direction.Long ? 4m : -4m) / 35m, frames[61].Center);
        Assert.Equal(2m + 1m / 14m, frames[61].Atr);
        Assert.False(frames[62].DirectionPass);
        for (int count = 1; count <= setup.Length; count++)
        {
            Assert.Equal(frames.Take(count), PrizrakResearch.CFrames(setup[..count], higher[..((count - 1) / 4)]));
        }
    }

    [Fact]
    public void DelayedSnapshotSplitsAnOtherwiseUnchangedEpisodeAndExpires()
    {
        ScreenerBar[] higher = Higher(Direction.Long)[..16];
        higher[15] = Candle(15, 115m, hours: 4, delay: 2);
        var frames = PrizrakResearch.CFrames(Flat(69), higher);
        Assert.Equal(1, frames[63].RegimeId);
        Assert.Null(frames[64].Regime);
        Assert.False(frames[64].StrengthPass);
        Assert.Equal(Direction.Long, frames[65].Regime);
        Assert.Equal(2, frames[65].RegimeId);
        Assert.Equal(2, frames[67].RegimeId);
        Assert.Null(frames[68].Regime);
    }

    [Fact]
    public void SustainedReversalChangesEpisodeAndRejectsMisalignedStrength()
    {
        ScreenerBar[] higher = Higher(Direction.Long);
        higher[15] = Candle(15, 30m, hours: 4);
        higher[16] = Candle(16, 29m, hours: 4);
        var frames = PrizrakResearch.CFrames(Flat(69), higher);
        Assert.Equal(Direction.Long, frames[64].Regime);
        Assert.False(frames[64].StrengthPass);
        Assert.Equal(Direction.Short, frames[68].Regime);
        Assert.Equal(2, frames[68].RegimeId);
    }

    [Fact]
    public void ShortRequiresFreshBearishConfirmationEvenWhenRegimePersists()
    {
        ScreenerBar[] higher = Higher(Direction.Short);
        higher[15] = Candle(15, 96m, hours: 4);
        higher[16] = Candle(16, 84m, hours: 4);
        ScreenerBar[] setup = Flat(69);
        for (int i = 60; i < setup.Length; i++)
        {
            setup[i] = Candle(i, 98m);
        }
        var frames = PrizrakResearch.CFrames(setup, higher);
        Assert.All(frames.Skip(60), frame => Assert.Equal(Direction.Short, frame.Regime));
        Assert.True(frames[63].DirectionPass);
        Assert.False(frames[64].DirectionPass);
        Assert.True(frames[68].DirectionPass);
        Assert.Equal(1, frames[68].RegimeId);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void WideHigherBarsFailStrengthWithoutFailingDirection(Direction side)
    {
        ScreenerBar[] setup = Flat(61);
        setup[60] = Candle(60, side == Direction.Long ? 102m : 98m);
        ScreenerBar[] higher = Higher(side);
        higher[10] = Candle(10, side == Direction.Long ? 110m : 90m, 60m, 140m, hours: 4);
        PrizrakCFrame frame = PrizrakResearch.CFrames(setup, higher)[60];
        Assert.Equal(side, frame.Regime);
        Assert.True(frame.DirectionPass);
        Assert.False(frame.StrengthPass);
    }

    [Fact]
    public void EqualExtremesUseMostRecentPivotAndPersistFromThirdRightClose()
    {
        ScreenerBar[] setup = Flat(15);
        setup[3] = Candle(3, 100m, 90m, 110m);
        setup[4] = Candle(4, 100m, 90m, 110m);
        setup[10] = Candle(10, 100m, 95m, 105m);
        var frames = PrizrakResearch.CFrames(setup, []);
        Assert.All(frames.Take(7), frame =>
        {
            Assert.Null(frame.PivotLow);
            Assert.Null(frame.PivotHigh);
        });
        Assert.All(frames.Skip(7).Take(6), frame =>
        {
            Assert.Equal(90m, frame.PivotLow);
            Assert.Equal(110m, frame.PivotHigh);
        });
        Assert.Equal(95m, frames[13].PivotLow);
        Assert.Equal(105m, frames[13].PivotHigh);
        Assert.All(frames, frame => Assert.Null(frame.Regime));
    }

    [Fact]
    public void SetupHolesDelayedClosesAndInvalidHigherStepsFailClosed()
    {
        ScreenerBar[] setup = Flat(3);
        ScreenerBar[] higher = Higher(Direction.Long);
        Assert.Throws<ArgumentException>(() => PrizrakResearch.CFrames([setup[0], setup[2]], higher));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.CFrames(setup, setup));
        Assert.Throws<ArgumentException>(() => PrizrakResearch.CFrames([Candle(0, 100m, delay: 1)], higher));
    }

    private static ScreenerBar[] Flat(int count) =>
        Enumerable.Range(0, count).Select(i => Candle(i, 100m)).ToArray();

    private static ScreenerBar[] Higher(Direction side) => Enumerable.Range(0, 18)
        .Select(i => side == Direction.Long
            ? Candle(i, 100m + i, low: i == 10 ? 90m : null, hours: 4)
            : Candle(i, 100m - i, high: i == 10 ? 110m : null, hours: 4)).ToArray();

    private static ScreenerBar Candle(int index, decimal close, decimal? low = null, decimal? high = null,
        int hours = 1, int delay = 0)
    {
        UtcTimestamp open = new(DateTimeOffset.UnixEpoch.AddHours(index * hours));
        UtcTimestamp end = new(open.Value.AddHours(hours));
        UtcTimestamp available = new(end.Value.AddHours(delay));
        Bar bar = new($"fixture-{hours}-{index}", new("TESTUSDT"), end, open, end, new(close),
            new(high ?? close + 1m), new(low ?? close - 1m), new(close), new(10m));
        return new("fixture", bar, 10m * close, available, available, index + 1);
    }
}
