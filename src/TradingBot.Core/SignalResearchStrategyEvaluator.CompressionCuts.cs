namespace TradingBot.Core;

public sealed record CompressionArchiveCut(int Index, Direction Side, decimal? Stop, string? UnknownReason);

public static partial class SignalResearchStrategyEvaluator
{
    /// <summary>
    /// Scan a validated UTC-aligned 1h/4h archive. Apply the production detector
    /// before and after its native HTF veto. Only the causal channel ATR enters levels.
    /// </summary>
    public static IReadOnlyList<CompressionArchiveCut> FindCompressionCuts(IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<ScreenerBar> higher, PriceContextFeatureConfiguration configuration,
        SignalResearchStrategyPolicy policy, SignalPriceLevelPolicy levels, DateTimeOffset startUtc,
        DateTimeOffset endUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(higher);
        ArgumentNullException.ThrowIfNull(levels);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(policy);
        if (configuration is not
            {
                CenterKind: PriceContextChannelCenterKind.Ema, CenterPeriod: > 0,
                WidthKind: PriceContextChannelWidthKind.Atr, AtrMode: PriceContextAtrMode.Rma,
                ChannelWidthPeriod: > 0, ChannelWidthMultiplier: > 0m, SetupTimeframe: "1h", HtfTimeframe: "4h"
            } || levels.AtrPeriodBars != configuration.ChannelWidthPeriod || policy.CompressionTimeframes is not ["1h"]
            || policy.Compression is not { RequireHtfTrendAlignment: true })
            throw new ArgumentException("Compression requires a configured EMA and RMA ATR channel.", nameof(configuration));

        RunningAverage center = new(configuration.CenterPeriod.Value, rma: false);
        RunningAverage atr = new(configuration.ChannelWidthPeriod.Value, rma: true);
        CompressionExpansionProfile box = new(policy.Compression.BoxBreakoutBars, false);
        int length = Math.Max(policy.CompressionLookbackBars + 2, box.BoxBreakoutBars + 1);
        if (length > bars.Count) return [];
        ScreenerBar[] window = new ScreenerBar[length];
        decimal?[] widths = new decimal?[bars.Count];
        List<CompressionArchiveCut> cuts = [];
        List<SignalResearchStrategyCandidate> found = [];
        for (int i = 0; i < bars.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Bar bar = bars[i].Bar;
            if (bar.CloseTime.Value >= endUtc) break;
            decimal previous = (i == 0 ? bar : bars[i - 1].Bar).Close.Value;
            decimal range = Math.Max(bar.High.Value - bar.Low.Value,
                Math.Max(Math.Abs(bar.High.Value - previous), Math.Abs(bar.Low.Value - previous)));
            decimal? basis = center.Add(bar.Close.Value), width = atr.Add(range);
            if (basis is not > 0m || width is null || i < configuration.ChannelWidthPeriod.Value) continue;
            widths[i] = 2m * width.Value * configuration.ChannelWidthMultiplier.Value / basis.Value;
            if (i + 1 < length || !(widths[i] > widths[i - 1] && widths[i - 1] < widths[i - 2])) continue;
            if (bars[i - 1].CloseTime.Value < startUtc) continue;

            int start = i + 1 - length;
            for (int j = 0; j < length; j++) window[j] = bars[start + j];
            found.Clear();
            EvaluateCompression(window, widths[start..(i + 1)], policy.CompressionLookbackBars, box, null, found, []);
            if (found.Count == 0) continue;
            Direction side = found.Single().Direction;
            var signal = bars[i];
            var cursor = new CausalEventCursor(signal.CloseTime, signal.StableSequence);
            int count = (i + 1) / 4;
            if (count == 0 || count > higher.Count || !signal.IsEligible(cursor)
                || !higher[count - 1].IsEligible(cursor) || higher[count - 1].CloseTime.Value > signal.CloseTime.Value
                || signal.CloseTime.Value - higher[count - 1].CloseTime.Value >= TimeSpan.FromHours(4))
                throw new InvalidDataException("Invalid compression archive alignment.");
            PriceContextFeatureInput input = new(signal.SourceId, signal.InstrumentId, "1h", bar.OpenTime,
                new[] { signal }, "4h", higher[0].Bar.OpenTime, higher.Take(count), []);
            var htf = PriceContextFeatureCalculator.CalculateArchiveHtf(input, cursor, configuration);
            found.Clear();
            List<string> unknown = [];
            EvaluateCompression(window, widths[start..(i + 1)], policy.CompressionLookbackBars,
                policy.Compression, htf, found, unknown);
            if (unknown.Count != 0)
            {
                cuts.Add(new(i, side, null, unknown.Single()));
                continue;
            }
            if (found.Count == 0) continue;
            var parameters = levels.ForFamily(SetupType.VolatilityCompressionExpansion);
            var price = SignalPriceLevels.Calculate(levels, parameters, "1h", side, signal, width.Value);
            cuts.Add(new(i, side, price.StopLoss, price.UnknownReason));
        }
        return cuts;
    }
}
