using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class CausalStructureCacheTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly int[] Cuts = [1, 14, 21, 22, 32, 64, 128, 256];

    [Theory]
    [InlineData(PriceContextAtrMode.Sma, 32, "14746094b5d908870f2c8f007e0f856653f1495db8812111198c9fb4ec2fc917")]
    [InlineData(PriceContextAtrMode.Sma, 64, "a5e4d69557c4c8d63605fa8c86d906c8efbfd68efe926039d458571553b46541")]
    [InlineData(PriceContextAtrMode.Sma, 128, "45b474cac2dc4729294a22b0da5292c5a7bfedd899b8cb0ba0821bb5e24327e1")]
    [InlineData(PriceContextAtrMode.Sma, 256, "61ff7bceeb563ed3e2363548749e9c73aee51d73f2b258247215f1612e6faecb")]
    [InlineData(PriceContextAtrMode.Rma, 32, "97043700efcb320fb07da63dd22e6d492e2657ae464dfc4f001d6f4c447dc6b8")]
    [InlineData(PriceContextAtrMode.Rma, 64, "7503587a5c3e4437db8f3e377f558bc87f6e3b702f1348840a92eae564837e7d")]
    [InlineData(PriceContextAtrMode.Rma, 128, "0d502ddec023abfe14d6acb8577806774b0396d5d063a08f416af5ba3e1bdaa9")]
    [InlineData(PriceContextAtrMode.Rma, 256, "3332daf51309051d474a7513f4d3ad9ba1ea568e6e20fe63ca6f6c318cf80357")]
    public void FrozenBaselinePublicContractRetainsItsNumericAndProvenanceBytes(PriceContextAtrMode mode, int count, string expected)
    {
        var (input, bars) = Input();
        PriceContextFeatureResult result = PriceContextFeatureCalculator.Calculate(input, new(bars[count - 1].CloseTime, 4096), Configuration(mode));
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(result)))).ToLowerInvariant();
        Assert.Equal(expected, hash);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 24)]
    [InlineData(true, 24)]
    public void PrefixSeriesEqualsOrdinaryCoreIncludingWarmupPivotsAndHistoricalChannels(bool higher, int pivotWindow)
    {
        var (input, bars) = Input();
        PriceContextFeatureConfiguration config = Configuration(PriceContextAtrMode.Rma, pivotWindow);
        MarketStructureSeries series = new(input, config, higher);
        foreach (int count in Cuts)
        {
            CausalEventCursor cut = new(bars[count - 1].CloseTime, count);
            PriceContextStructureTimeline timeline = PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, config, higher);
            Assert.Equal(CoreJsonSerializer.Serialize(MarketStructureEvaluator.EvaluateCurrent(timeline)), CoreJsonSerializer.Serialize(series.At(cut)));
            if (count is 128 or 256) Assert.Equal(CoreJsonSerializer.Serialize(MarketStructureEvaluator.Evaluate(timeline)), CoreJsonSerializer.Serialize(series.At(cut, true)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObservedReplayPrefixMatchesConsumerInputWithoutFutureArchiveDiagnostics(bool higher)
    {
        var (input, bars) = Input();
        PriceContextFeatureConfiguration config = Configuration(PriceContextAtrMode.Rma);
        MarketStructureSeries series = new(input, config, higher);
        foreach (int count in Cuts)
        {
            CausalEventCursor cut = new(bars[count - 1].CloseTime, count);
            PriceContextFeatureInput prefix = new(input.SourceId, input.InstrumentId, input.SetupTimeframe, input.SetupHistoryStart,
                new(input.SetupBars.Where(bar => bar.IsEligible(cut))), input.HtfTimeframe, input.HtfHistoryStart,
                new(input.HtfBars.Where(bar => bar.IsEligible(cut))), input.Trades);
            PriceContextStructureTimeline timeline = PriceContextFeatureCalculator.CalculateStructureTimeline(prefix, cut, config, higher);
            Assert.Equal(CoreJsonSerializer.Serialize(MarketStructureEvaluator.EvaluateCurrent(timeline)), CoreJsonSerializer.Serialize(series.ObservedAt(cut)));
            if (count is 128 or 256) Assert.Equal(CoreJsonSerializer.Serialize(MarketStructureEvaluator.Evaluate(timeline)), CoreJsonSerializer.Serialize(series.ObservedAt(cut, true)));
        }
    }

    [Theory]
    [InlineData("future-gap")]
    [InlineData("delay")]
    [InlineData("future-price")]
    public void UnsupportedFutureQualityAndDelayedAvailabilityCannotContaminateEarlierPrefixes(string change)
    {
        var (input, bars) = Input();
        ScreenerBar[] changed = bars.ToArray();
        if (change == "future-gap") changed = changed.Where((_, index) => index != 200).ToArray();
        else if (change == "delay")
        {
            ScreenerBar old = changed[100];
            UtcTimestamp delayed = new(old.CloseTime.Value.AddHours(3));
            changed[100] = new(old.SourceId, old.Bar, old.QuoteVolume, delayed, delayed, old.StableSequence);
        }
        else
        {
            ScreenerBar old = changed[240];
            Bar bar = new(old.Bar.EventId, old.InstrumentId, old.EventTime, old.Bar.OpenTime, old.CloseTime,
                new(500m), new(501m), new(499m), new(500m), old.Bar.Volume);
            changed[240] = new(old.SourceId, bar, old.QuoteVolume, old.ReceiveTime, old.AvailabilityTime, old.StableSequence);
        }
        PriceContextFeatureInput altered = new(input.SourceId, input.InstrumentId, input.SetupTimeframe, input.SetupHistoryStart,
            changed, input.HtfTimeframe, input.HtfHistoryStart, input.HtfBars, []);
        PriceContextFeatureConfiguration config = Configuration(PriceContextAtrMode.Rma);
        MarketStructureSeries series = new(altered, config, false);
        foreach (int count in new[] { 64, 128, 224 })
        {
            CausalEventCursor cut = new(bars[count - 1].CloseTime, count);
            Assert.Equal(CoreJsonSerializer.Serialize(MarketStructureEvaluator.EvaluateCurrent(PriceContextFeatureCalculator.CalculateStructureTimeline(altered, cut, config, false))),
                CoreJsonSerializer.Serialize(series.At(cut)));
        }
        CausalEventCursor early = new(bars[63].CloseTime, 64);
        Assert.Equal(CoreJsonSerializer.Serialize(new MarketStructureSeries(input, config, false).At(early)), CoreJsonSerializer.Serialize(series.At(early)));
    }

    [Theory]
    [InlineData(SetupType.FlowAtrRecovery)]
    [InlineData(SetupType.FlowStochasticRecovery)]
    [InlineData(SetupType.FlowRsiRecovery)]
    public void CachedFullWaveTraceHasExactlyTheSamePastValuesAsClosedPrefixCalculation(SetupType family)
    {
        var (input, bars) = Input();
        PriceContextFeatureConfiguration config = Configuration(PriceContextAtrMode.Rma);
        ImmutableValueList<string> tf = new(["15m"]);
        SignalResearchStrategyPolicy policy = new(1, "fixture", tf, tf, tf, tf, tf, tf, tf, tf, 96, 14, 3, 30m, 70m, 2m, 14);
        PriceContextFeatureResult full = PriceContextFeatureCalculator.Calculate(input, new(bars[^1].CloseTime, 256), config);
        ImmutableValueList<SignalIndicatorPoint> complete = SignalResearchStrategyEvaluator.TraceIndicators(full, policy, family, out _);
        foreach (int count in new[] { 32, 64, 128 })
        {
            CausalEventCursor cut = new(bars[count - 1].CloseTime, count);
            PriceContextFeatureResult prefix = PriceContextFeatureCalculator.Calculate(input, cut, config);
            ImmutableValueList<SignalIndicatorPoint> expected = SignalResearchStrategyEvaluator.TraceIndicators(prefix, policy, family, out _);
            Assert.Equal(expected, new ImmutableValueList<SignalIndicatorPoint>(complete.Where(point => point.AvailableAt.Value <= cut.AsOf.Value && point.StableSequence <= cut.MaxStableSequence)));
        }
    }

    [Fact]
    public void UsedInputRegimeFingerprintsPreserveClassificationAndLegacyRecovery()
    {
        var (input, bars) = Input();
        MarketRegimePolicy policy = new("fixture", 14, 2);
        MarketRegimeSnapshot modern = MarketRegimeSnapshot.Initial(input.InstrumentId, "15m", policy);
        MarketRegimeSnapshot legacy = modern with { InputFingerprintVersion = null };
        foreach (int count in new[] { 32, 64, 128 })
        {
            CausalEventCursor cut = new(bars[count - 1].CloseTime, count);
            MarketStructureEvidence evidence = MarketStructureEvaluator.EvaluateCurrent(
                PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, Configuration(PriceContextAtrMode.Rma), false));
            modern = MarketRegimeProjector.Apply(modern, evidence, policy).Snapshot;
            legacy = MarketRegimeProjector.Apply(legacy, evidence, policy).Snapshot;
            Assert.Equal(legacy with { InputHash = null }, modern with { InputHash = null, InputFingerprintVersion = null });
            MarketRegimeSnapshot reopened = CoreJsonSerializer.Deserialize<MarketRegimeSnapshot>(CoreJsonSerializer.Serialize(legacy));
            Assert.Equal(MarketRegimeTransitionStatus.Duplicate, MarketRegimeProjector.Apply(reopened, evidence, policy).Status);
        }
    }

    private static PriceContextFeatureConfiguration Configuration(PriceContextAtrMode mode, int pivot = 2) =>
        new("15m", "1h", new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion), pivot, pivot, 14, mode,
            PriceContextChannelCenterKind.Ema, 20, null, PriceContextChannelWidthKind.Atr, 14, 1m, 1m,
            9, 21, PriceContextMovingAverageKind.Ema, 2, null, null, null);

    private static (PriceContextFeatureInput Input, ScreenerBar[] Bars) Input()
    {
        ScreenerBar[] local = Bars(15, 256), higher = Bars(60, 64);
        return (new("fixture", new("TESTUSDT"), "15m", local[0].Bar.OpenTime, local,
            "1h", higher[0].Bar.OpenTime, higher, []), local);
    }

    private static ScreenerBar[] Bars(int minutes, int count) => Enumerable.Range(0, count).Select(index =>
    {
        decimal price = 100m + index % 11 + index / 11 * 0.1m;
        UtcTimestamp open = new(Start.AddMinutes(index * minutes)), close = new(open.Value.AddMinutes(minutes));
        Bar bar = new($"fixture-{minutes}-{index}", new("TESTUSDT"), close, open, close,
            new(price), new(price + 0.2m), new(price - 0.2m), new(price), new(10m));
        return new ScreenerBar("fixture", bar, 100m, close, close, index + 1);
    }).ToArray();
}
