using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchCompressionTests
{
    private static readonly DateTimeOffset Epoch = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResearchCompressionPolicy Direct = new(3, 2, ResearchCompressionEntry.Direct,
        ResearchCompressionHtfFilter.AlignedOnly, LookbackBars: 2, BoxBars: 2, VolumeLookback: 2);

    [Fact]
    public void MaintainsFrozenBoxThroughLaterExpansionAndBreakout()
    {
        var result = ResearchCompression.Evaluate(
            [B(0), B(1), B(2, width: 1m), B(3, high: 120m, width: 2m), B(4, 108m, 109m, 98m, 2m)], Direct);
        Assert.Equal(
            [ResearchCompressionStage.Compressed, ResearchCompressionStage.Armed, ResearchCompressionStage.Breakout,
                ResearchCompressionStage.Confirmed],
            result.Select(x => x.Stage));
        Assert.All(result, x =>
        {
            Assert.Equal(105m, x.BoxHigh);
            Assert.Equal(95m, x.BoxLow);
            Assert.Equal(Epoch.AddHours(2), x.AnchorUtc);
        });
        Assert.Equal(Epoch.AddHours(4), result[^1].NowUtc);
    }

    [Fact]
    public void EqualMinimumAndMissingWidthsCannotArm()
    {
        Assert.Empty(ResearchCompression.Evaluate([B(0), B(1, width: 4m), B(2, width: 4m)], Direct));
        Assert.Empty(ResearchCompression.Evaluate([B(0), B(1, width: null), B(2, width: 1m)], Direct));
    }

    [Fact]
    public void OneBarCutExpiresAndLastEligibleCutMayBreakOut()
    {
        ResearchCompressionBar[] bars =
            [B(0), B(1), B(2, width: 1m), B(3, width: 2m), B(4, 108m, 109m, 98m, 2m)];
        var one = ResearchCompression.Evaluate(bars, Direct with { WaitBars = 1 });
        Assert.Equal(ResearchCompressionStage.Expired, one[^1].Stage);
        var three = ResearchCompression.Evaluate(bars, Direct);
        Assert.Equal(ResearchCompressionStage.Confirmed, three[^1].Stage);
        var lastEligible = ResearchCompression.Evaluate(
            [B(0), B(1), B(2, width: 1m), B(3, width: 2m), B(4, width: 2m), B(5, 108m, 110m, 97m, 2m)], Direct);
        Assert.Equal(ResearchCompressionStage.Confirmed, lastEligible[^1].Stage);
        Assert.Equal(Epoch.AddHours(5), lastEligible[^1].NowUtc);
    }

    [Fact]
    public void ConsecutiveStrictMinimaReplacePriorAnchorWithoutLosingNewSetup()
    {
        var verdict = ResearchCompression.Evaluate(
            [B(0), B(1), B(2, width: 2m), B(3, high: 107m, width: 1m), B(4, 108m, 109m, 98m, 2m)], Direct);
        Assert.Equal(ResearchCompressionStage.Invalidated, verdict[1].Stage);
        Assert.Equal(Epoch.AddHours(2), verdict[1].AnchorUtc);
        Assert.Equal(ResearchCompressionStage.Compressed, verdict[2].Stage);
        Assert.Equal(ResearchCompressionStage.Confirmed, verdict[^1].Stage);
        Assert.Equal(Epoch.AddHours(3), verdict[^1].AnchorUtc);
        Assert.Equal(107m, verdict[^1].BoxHigh);
    }

    [Fact]
    public void PriceOutsideBeforeExpansionInvalidatesOpportunity()
    {
        var verdict = ResearchCompression.Evaluate(
            [B(0), B(1), B(2, width: 1m), B(3, 107m, 109m, 98m, 1m), B(4, 110m, 115m, 98m, 2m)], Direct);
        Assert.Equal([ResearchCompressionStage.Compressed, ResearchCompressionStage.Invalidated],
            verdict.Select(x => x.Stage));
        Assert.Equal("breakout-before-expansion", verdict[^1].Reason);
    }

    [Theory]
    [InlineData(ResearchCompressionHtf.Bull, ResearchCompressionAlignment.Aligned, true)]
    [InlineData(ResearchCompressionHtf.Neutral, ResearchCompressionAlignment.Neutral, true)]
    [InlineData(ResearchCompressionHtf.Bear, ResearchCompressionAlignment.Opposed, false)]
    [InlineData(ResearchCompressionHtf.Unknown, ResearchCompressionAlignment.Unknown, false)]
    public void HtfBucketsAreDistinct(ResearchCompressionHtf htf, ResearchCompressionAlignment category, bool passes)
    {
        var policy = Direct with { HtfFilter = ResearchCompressionHtfFilter.AlignedOrNeutral };
        var verdict = ResearchCompression.Evaluate(
            [B(0), B(1), B(2, width: 1m), B(3, 107m, 109m, 98m, 2m, htf: htf)], policy);
        Assert.Equal(category, verdict[^1].Htf);
        Assert.Equal(passes ? ResearchCompressionStage.Confirmed : ResearchCompressionStage.Failed, verdict[^1].Stage);
        Assert.Equal(category, verdict[^2].Htf);
    }

    [Fact]
    public void FirstRetestNeverUsesBreakoutBarAndAcceptsShortOnItsDeadline()
    {
        var policy = Direct with { Entry = ResearchCompressionEntry.FirstRetest };
        ResearchCompressionBar[] bars =
        [
            B(0), B(1), B(2, width: 1m), B(3, 93m, 101m, 90m, 2m, htf: ResearchCompressionHtf.Bear),
            B(4, 92m, 94m, 89m, 2m) with { Open = 93m }, B(5, 92m, 96m, 89m, 2m) with { Open = 93m }
        ];
        var verdict = ResearchCompression.Evaluate(bars, policy);
        Assert.Equal(ResearchCompressionStage.Breakout, verdict[2].Stage);
        Assert.Equal(ResearchCompressionStage.RetestTouched, verdict[3].Stage);
        Assert.Equal(ResearchCompressionStage.Confirmed, verdict[4].Stage);
        Assert.Equal(Direction.Short, verdict[4].Side);
        Assert.Equal(Epoch.AddHours(5), verdict[4].NowUtc);
    }

    [Fact]
    public void FailedVolumeReclaimMayConfirmAtNextBarUsingOnlyItsPriorAverage()
    {
        var policy = Direct with { Entry = ResearchCompressionEntry.PriceVolumeRetest, VolumeMultiplier = 1.5m };
        ResearchCompressionBar[] bars =
        [
            B(0), B(1), B(2, width: 1m), B(3, 107m, 110m, 96m, 2m),
            B(4, 108m, 110m, 104m, 2m, volume: 10m) with { Open = 107m },
            B(5, 111m, 112m, 107m, 2m, volume: 15m) with { Open = 107m }
        ];
        var early = ResearchCompression.Evaluate(bars[..5], policy);
        Assert.Equal(ResearchCompressionStage.RetestTouched, early[^1].Stage);
        var full = ResearchCompression.Evaluate(bars, policy);
        Assert.Equal(early, full.Take(early.Count));
        Assert.Equal(ResearchCompressionStage.Confirmed, full[^1].Stage);
        Assert.Equal(Epoch.AddHours(5), full[^1].NowUtc);
        Assert.Equal("reclaimed-breakout-edge-with-prior-volume-confirmation", full[^1].Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExtremeOrZeroPriorVolumeCannotCreateOverflowOrConfirmation(bool maximal)
    {
        decimal volume = maximal ? decimal.MaxValue : 0m;
        var policy = Direct with { Entry = ResearchCompressionEntry.PriceVolumeRetest, VolumeMultiplier = 3m };
        ResearchCompressionBar[] bars =
        [
            B(0), B(1), B(2, width: 1m), B(3, 107m, 110m, 96m, 2m, volume: volume),
            B(4, 108m, 110m, 104m, 2m, volume: volume) with { Open = 107m },
            B(5, 111m, 112m, 107m, 2m, volume: decimal.MaxValue) with { Open = 107m }
        ];
        var result = ResearchCompression.Evaluate(bars, policy);
        Assert.Equal(ResearchCompressionStage.Expired, result[^1].Stage);
        Assert.DoesNotContain(result, x => x.Stage == ResearchCompressionStage.Confirmed);
    }

    [Fact]
    public void OppositeEdgeFailsBeforeRetestAndUnreclaimedTouchExpires()
    {
        var policy = Direct with { Entry = ResearchCompressionEntry.FirstRetest, RetestBars = 1 };
        ResearchCompressionBar[] prefix = [B(0), B(1), B(2, width: 1m), B(3, 107m, 110m, 96m, 2m)];
        var failed = ResearchCompression.Evaluate([.. prefix, B(4, 94m, 108m, 90m, 3m)], policy);
        Assert.Equal(ResearchCompressionStage.Failed, failed[^1].Stage);
        Assert.DoesNotContain(failed, x => x.Stage == ResearchCompressionStage.RetestTouched);
        var expired = ResearchCompression.Evaluate([.. prefix, B(4, 104m, 109m, 102m, 3m) with { Open = 107m }], policy);
        Assert.Equal(ResearchCompressionStage.RetestTouched, expired[^2].Stage);
        Assert.Equal(ResearchCompressionStage.Expired, expired[^1].Stage);
    }

    [Fact]
    public void DuplicateOrGapIsNotSilentlyTreatedAsNextClosedBar()
    {
        Assert.Throws<ArgumentException>(() => ResearchCompression.Evaluate([B(0), B(0)], Direct));
        Assert.Throws<ArgumentException>(() => ResearchCompression.Evaluate([B(0), B(2)], Direct));
        Assert.Throws<ArgumentOutOfRangeException>(() => ResearchCompression.Evaluate([], Direct with
        {
            Entry = ResearchCompressionEntry.PriceVolumeRetest
        }));
    }

    [Fact]
    public void ConditionalDiagnosticsSeparateMissingNegativeAndCensoredObservations()
    {
        ResearchCompressionBar[] bars =
        [
            B(0), B(1), B(2, width: 1m), B(3, 107m, 111m, 98m, 2m), B(4, 106m, 109m, 97m, 3m),
            B(5, width: 1m), B(6, width: null), B(7, width: 3m), B(8, width: 3m),
            B(9, width: 2m), B(10, width: 2m), B(11, width: 2m), B(12, width: 2m),
            B(13, width: 1m), B(14, 107m, 109m, 98m, 2m)
        ];
        var result = ResearchCompression.Measure(bars, Direct, continuationBars: 1);
        Assert.Equal(new ResearchCompressionConditionalCount(1, 1, 1, 1), result.ExpansionAfterCompression);
        Assert.Equal(.5m, result.ExpansionAfterCompression.Rate);
        Assert.Equal(new ResearchCompressionConditionalCount(0, 1, 1, 0), result.DirectionalContinuationAfterBreakout);
        Assert.Equal(0m, result.DirectionalContinuationAfterBreakout.Rate);
    }

    [Fact]
    public void CoreAdapterUsesExactCausalCutAndDoesNotBorrowLateHigherBar()
    {
        var instrument = new InstrumentId("TESTUSDT");
        ScreenerBar Candle(int openHour, int hours, decimal price, int lagSeconds = 0)
        {
            var open = new UtcTimestamp(Epoch.AddHours(openHour));
            var close = new UtcTimestamp(Epoch.AddHours(openHour + hours));
            return new("synthetic", new Bar($"synthetic-{openHour}-{hours}", instrument, close, open, close,
                new(price), new(price + 1m), new(price - 1m), new(price), new(10m)), price * 10m,
                close, new(close.Value.AddSeconds(lagSeconds)), 10 * (openHour + hours) + hours);
        }

        var setup = Enumerable.Range(18, 7).Select(i => Candle(i, 1, 100m)).ToArray();
        var higher = new decimal[] { 10, 8, 14, 16, 18, 20 }.Select((p, i) =>
            Candle(4 * i, 4, p, i == 5 ? 1 : 0)).ToArray();
        var cursor = new CausalEventCursor(setup[^1].CloseTime, setup[^1].StableSequence);
        var settings = new PriceContextFeatureConfiguration("1h", "4h",
            new PriceContextFeatureVersion(PriceContextFeatureCalculator.CurrentAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 2, 3,
            PriceContextMovingAverageKind.Ema, 2, null, null, null);
        PriceContextFeatureResult Features(CausalEventCursor cut, IEnumerable<ScreenerBar> htf) =>
            PriceContextFeatureCalculator.Calculate(new PriceContextFeatureInput("synthetic", instrument, "1h",
                setup[0].Bar.OpenTime, setup, "4h", higher[0].Bar.OpenTime, htf, []), cut, settings);

        var withoutFuture = Features(cursor, higher);
        var withFuture = Features(cursor, [.. higher, Candle(24, 4, 2m)]);
        var projected = ResearchCompression.FromCore(setup[^1], withoutFuture);
        Assert.Equal(projected, ResearchCompression.FromCore(setup[^1], withFuture));
        Assert.Equal(withoutFuture.Channel.Width / withoutFuture.Channel.Center, projected.Width);
        Assert.Equal(withoutFuture.Channel.Atr, projected.Atr);
        Assert.Equal(Epoch.AddHours(25), projected.CloseUtc);
        Assert.Throws<ArgumentException>(() => ResearchCompression.FromCore(setup[^2], withFuture));

        var beforeLate = new CausalEventCursor(setup[^2].CloseTime, setup[^2].StableSequence);
        var eligible = Features(beforeLate, higher);
        Assert.Equal(Epoch.AddHours(20), eligible.Quality.EligibleHtfBars[^1].CloseTime.Value);
        Assert.Equal(ResearchCompression.FromCore(setup[^2], Features(beforeLate, higher[..^1])),
            ResearchCompression.FromCore(setup[^2], eligible));
    }

    private static ResearchCompressionBar B(int hour, decimal close = 100m, decimal high = 105m,
        decimal low = 95m, decimal? width = 4m, decimal volume = 10m, ResearchCompressionHtf htf = ResearchCompressionHtf.Bull) =>
        new(Epoch.AddHours(hour), 100m, high, low, close, volume, width, 2m, htf);
}
