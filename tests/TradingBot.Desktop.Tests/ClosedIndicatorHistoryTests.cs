using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ClosedIndicatorHistoryTests
{
    [Theory]
    [InlineData("30m")]
    [InlineData("1h")]
    public void FullWarmupProducesAll240VisibleIndicatorPoints(string timeframe)
    {
        ScreenerBar[] bars = Bars(timeframe, 600);
        CausalEventCursor cut = Cut(bars[^1]);
        ClosedIndicatorHistory history = NativeClosedIndicatorHistory.Calculate(new(bars, null), Profile(timeframe), cut);
        DesktopFrame frame = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: timeframe));
        DesktopCandle[] visible = Visible(bars);
        SavedOverlayPoint[] points = SavedStateReader.ReadOverlays(frame.Snapshot, visible, cut, history);
        Assert.Equal(240, points.Length);
        Assert.All(points, point =>
        {
            Assert.NotNull(point.Features!.Atr8);
            Assert.NotNull(point.Features.Mtr8);
            Assert.NotNull(point.Features.KemadMtr);
            Assert.NotNull(point.ExitFeatures!.ObvHma22);
            Assert.NotNull(point.ExitFeatures.PlusDi60);
            Assert.NotNull(point.Donchian.Single(c => c.Period == 89).Upper);
            Assert.True(point.Reconstructed);
        });
        Assert.NotEqual(0m, points[0].ExitFeatures!.Obv);
    }

    [Fact]
    public void FutureClosesAvailabilityAndSequenceCannotChangeTheEligiblePrefix()
    {
        ScreenerBar[] bars = Bars("30m", 400);
        CausalEventCursor cut = Cut(bars[199]);
        PublicSignalProfileConfiguration profile = Profile("30m");
        ClosedIndicatorHistory expected = NativeClosedIndicatorHistory.Calculate(new(bars[..200], null), profile, cut);
        ClosedIndicatorHistory actual = NativeClosedIndicatorHistory.Calculate(new(bars, null), profile, cut);
        Assert.Equal(expected.Features, actual.Features);
        Assert.Equal(expected.Exits, actual.Exits);
        Assert.Equal(expected.Channels, actual.Channels);
        Assert.Equal(200, actual.Features.Count);
        Assert.All(actual.Exits, point => Assert.True(point.PivotConfirmedAt is null || point.PivotConfirmedAt.Value <= cut.AsOf.Value));
    }

    [Fact]
    public void GapsRewarmTheExistingAlgorithmsInsteadOfInventingIndicatorHistory()
    {
        ScreenerBar[] bars = Bars("30m", 320).Where((_, i) => i != 200).ToArray();
        ClosedIndicatorHistory history = NativeClosedIndicatorHistory.Calculate(new(bars, null), Profile("30m"), Cut(bars[^1]));
        Assert.Equal(bars[200].Bar.EventId, history.Features[200].SourceEventId);
        Assert.True(history.Features[200].GapReset);
        Assert.Null(history.Features[200].Atr8);
        Assert.Null(history.Features[200].Mtr8);
        Assert.Equal(0m, history.Exits[200].Obv);
        Assert.Null(history.Exits[200].PlusDi60);
        Assert.Equal(bars.Length, history.Features.Count);
    }

    [Fact]
    public void OriginalJournalPointsOverrideReconstructionWithoutChangingTheirValues()
    {
        ScreenerBar[] bars = Bars("30m", 400);
        CausalEventCursor cut = Cut(bars[^1]);
        ClosedIndicatorHistory history = NativeClosedIndicatorHistory.Calculate(new(bars, null), Profile("30m"), cut);
        BoberResearchPoint feature = history.Features[^1] with { Atr8 = 777.125m };
        BoberExitResearchPoint exit = history.Exits[^1] with { Obv = 888.25m };
        DesktopFrame frame = DesktopFixtures.Frame();
        SignalJournalDiagnostic saved = SignalJournalDiagnostic.Create(frame.Selection.StreamId, "saved-point", new string('c', 64),
            "experimental-market-state", boberFeatures: feature, boberExitFeatures: exit);
        var snapshot = frame.Snapshot with { Diagnostics = new([saved]) };
        SavedOverlayPoint[] points = SavedStateReader.ReadOverlays(snapshot, Visible(bars), cut, history);
        Assert.Same(feature, points[^1].Features);
        Assert.Same(exit, points[^1].ExitFeatures);
        Assert.False(points[^1].Reconstructed);
        Assert.Equal(777.125m, points[^1].Features!.Atr8);
        Assert.Equal(888.25m, points[^1].ExitFeatures!.Obv);
        Assert.True(points[0].Reconstructed);
    }

    private static ScreenerBar[] Bars(string timeframe, int count)
    {
        TimeSpan interval = timeframe == "30m" ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(1);
        return Enumerable.Range(0, count).Select(i =>
        {
            decimal wave = i % 80 <= 40 ? i % 80 : 80 - i % 80;
            decimal price = 100m + wave / 10m + i / 100m;
            UtcTimestamp open = new(DesktopFixtures.Origin + interval * i);
            UtcTimestamp end = new(open.Value + interval);
            Bar bar = new("closed-" + i, new("BTCUSDT"), end, open, end, new(price), new(price + 1m),
                new(price - 1m), new(price), new(10m + i % 3));
            return new ScreenerBar("native-history-fixture", bar, price * bar.Volume.Value, end, end, i + 1);
        }).ToArray();
    }

    private static DesktopCandle[] Visible(ScreenerBar[] bars) => bars.TakeLast(240).Select(b => new DesktopCandle(
        b.Bar.EventId, b.Bar.OpenTime.Value, b.CloseTime.Value, b.Bar.Open.Value, b.Bar.High.Value, b.Bar.Low.Value,
        b.Close.Value, b.Bar.Volume.Value, b.AvailabilityTime.Value, b.StableSequence)).ToArray();
    private static CausalEventCursor Cut(ScreenerBar bar) => new(bar.ClosedValueAvailableAt, bar.StableSequence);

    private static PublicSignalProfileConfiguration Profile(string timeframe)
    {
        PublicSignalTimeframeConfiguration Timing(string tf, int warmup) => new(tf,
            PublicSignalDataSource.BinanceUsdMNativeKlines, "native-fixture-v1", DesktopFixtures.Origin,
            "history-fixture-v1", warmup, "seed-fixture-v1", warmup, "warmup-fixture-v1", "freshness-fixture-v1",
            TimeSpan.FromHours(2), TimeSpan.FromHours(2));
        PublicSignalIndicatorConfiguration indicators = new("price-context-v4", "feature-quality-v1", "lane-a-v1",
            2, 2, 14, PriceContextAtrMode.Rma, PublicSignalValueUnit.Price, PriceContextChannelCenterKind.Ema, 20,
            PriceContextMovingAverageKind.Ema, PublicSignalValueUnit.Price, PriceContextChannelWidthKind.Atr, 14, 1m,
            PublicSignalValueUnit.Price, PublicSignalMultiplierUnit.Dimensionless, 1m, PublicSignalMultiplierUnit.Dimensionless,
            9, 21, PriceContextMovingAverageKind.Ema, 2, PublicSignalValueUnit.Price, .1m, PublicSignalValueUnit.Price);
        return new(2, "native-closed-history-fixture", Timing(timeframe, 56), Timing(timeframe == "30m" ? "1h" : "4h", 23),
            indicators, new("fixture-universe-v1", 1, 5));
    }
}
