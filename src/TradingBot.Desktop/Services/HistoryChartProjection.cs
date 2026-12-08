using System.Globalization;

using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Desktop.Models;
using TradingBot.Exchange.Binance.History;
using TradingBot.Infrastructure;
using TradingBot.Infrastructure.History;

namespace TradingBot.Desktop.Services;

public sealed record HistoryChartData(HistoryChartBar[] Bars, FinancialOverlay[] Overlays);

public sealed record HistoryChartBar(long Timestamp, decimal Open, decimal High, decimal Low, decimal Close,
    decimal Volume, IReadOnlyDictionary<string, decimal?> Core, string Exact, bool Preview = false);

/// <summary>Rendering DTOs only. The existing Core calculators own every analytical value.</summary>
public static class HistoryChartProjection
{
    public static HistoryChartBar[] Create(HistoryReadBar[] bars, MarketSeriesKey series,
        DateTimeOffset cut, PublicSignalProfileConfiguration? profile, SignalResearchStrategyPolicy? research = null) =>
        Project(bars, series, cut, profile, research).Bars;

    public static HistoryChartData Project(HistoryReadBar[] bars, MarketSeriesKey series,
        DateTimeOffset cut, PublicSignalProfileConfiguration? profile, SignalResearchStrategyPolicy? research = null)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (bars.Any(b => b.EndExclusiveUtc > cut || b.AvailableAt > cut))
            throw new InvalidDataException("Future data cannot enter the chart projection.");
        ClosedIndicatorHistory? calculated = null;
        if (bars.Length != 0 && series.Interval.Code is "1h" or "4h" && profile is not null && bars.All(b => b.Values.QuoteVolume is not null))
        {
            string source = "history-chart/" + series.Identity;
            ScreenerBar[] input = bars.Select((b, i) => new ScreenerBar(source,
                new Bar(b.RevisionHash + "/" + b.OpenUtc.ToUnixTimeMilliseconds(), new(series.Instrument),
                    new(b.EndExclusiveUtc), new(b.OpenUtc), new(b.EndExclusiveUtc),
                    new(b.Values.Open), new(b.Values.High), new(b.Values.Low), new(b.Values.Close), new(b.Values.Volume)),
                b.Values.QuoteVolume.GetValueOrDefault(),
                new(b.AvailableAt), new(b.AvailableAt), i + 1L)).ToArray();
            if (series.Interval.Code == "1h")
                calculated = NativeClosedIndicatorHistory.CalculateVisual(new(input, null), profile, new(new(cut), input.Length), research);
            else
            {
                PriceContextFeatureInput context = new(source, new(series.Instrument), profile.Setup!.Timeframe!,
                    new(profile.Setup.HistoryStartUtc!.Value), [], profile.Context!.Timeframe!, input[0].Bar.OpenTime, input, []);
                var timeline = PriceContextFeatureCalculator.CalculateStructureTimeline(context, new(new(cut), input.Length),
                    profile.CreatePriceContextConfiguration(), higherTimeframe: true);
                var htfStructure = MarketStructureEvaluator.Evaluate(timeline);
                calculated = new(new([]), new([]), htfStructure.DonchianTrace, htfStructure);
            }
        }
        Dictionary<string, BoberResearchPoint> features = calculated?.Features.ToDictionary(p => p.SourceEventId, StringComparer.Ordinal) ?? [];
        Dictionary<string, BoberExitResearchPoint> exits = calculated?.Exits.ToDictionary(p => p.SourceEventId, StringComparer.Ordinal) ?? [];
        Dictionary<string, DonchianChannelStep> channels = calculated?.Channels.ToDictionary(p => p.SourceEventId, StringComparer.Ordinal) ?? [];
        var indicatorValues = calculated is null ? [] : FinancialCoreSeries.Values(calculated);
        HistoryChartBar[] projected = bars.Select(b =>
        {
            string key = b.RevisionHash + "/" + b.OpenUtc.ToUnixTimeMilliseconds();
            features.TryGetValue(key, out BoberResearchPoint? feature);
            exits.TryGetValue(key, out BoberExitResearchPoint? exit);
            channels.TryGetValue(key, out DonchianChannelStep? channel);
            var values = FinancialIndicatorCatalog.Values(new(key, b.EndExclusiveUtc, feature, exit,
                channel?.Channels ?? new([]), Reconstructed: true, IndicatorValues: indicatorValues.GetValueOrDefault(key)), b.Values.Volume);
            return Bar(b.OpenUtc, b.Values, values, Exact(b), preview: false);
        }).ToArray();
        return new(projected, calculated?.Structure is { } structure
            ? FinancialChartProjection.Structure(structure, cut) : []);
    }
    public static int PricePrecision(IEnumerable<HistoryReadBar> bars, int fallback = 2)
    {
        ArgumentNullException.ThrowIfNull(bars);
        Span<int> bits = stackalloc int[4];
        int precision = Math.Clamp(fallback, 0, 8);
        foreach (HistoryReadBar bar in bars)
        {
            IncludePrecision(bar.Values.Open, bits, ref precision);
            IncludePrecision(bar.Values.High, bits, ref precision);
            IncludePrecision(bar.Values.Low, bits, ref precision);
            IncludePrecision(bar.Values.Close, bits, ref precision);
        }
        return precision;
    }

    public static int PricePrecision(IEnumerable<DesktopCandle> candles, int fallback = 2)
    {
        ArgumentNullException.ThrowIfNull(candles);
        Span<int> bits = stackalloc int[4];
        int precision = Math.Clamp(fallback, 0, 8);
        foreach (DesktopCandle candle in candles)
        {
            IncludePrecision(candle.Open, bits, ref precision);
            IncludePrecision(candle.High, bits, ref precision);
            IncludePrecision(candle.Low, bits, ref precision);
            IncludePrecision(candle.Close, bits, ref precision);
        }
        return precision;
    }

    private static void IncludePrecision(decimal value, Span<int> bits, ref int precision)
    {
        decimal.GetBits(value, bits);
        int scale = Math.Min((bits[3] >> 16) & 0x7F, 8);
        while (scale > 0 && decimal.Round(value, scale - 1) == value) scale--;
        precision = Math.Max(precision, scale);
    }

    public static HistoryChartBar Preview(HistoryDisplayBar bar) => Bar(bar.OpenUtc, bar.Values, new Dictionary<string, decimal?>(),
        DisplayExact(bar), preview: true);

    public static string DisplayExact(HistoryDisplayBar bar) => string.Create(CultureInfo.InvariantCulture,
        $"{bar.Series.Product} · НАТИВНЫЙ DISPLAY · closed={bar.IsClosed} · {bar.OpenUtc:yyyy-MM-dd HH:mm} UTC · O {bar.Values.Open} H {bar.Values.High} L {bar.Values.Low} C {bar.Values.Close} V {bar.Values.Volume} · exchange {bar.ExchangeAt:HH:mm:ss.fff} · receive {bar.ReceivedAt:HH:mm:ss.fff} · payload {bar.PayloadHash[..12]} · NOT STORED / NO SIGNAL INPUT");

    private static HistoryChartBar Bar(DateTimeOffset open, HistoryBarValues values, IReadOnlyDictionary<string, decimal?> core,
        string exact, bool preview) => new(open.ToUnixTimeMilliseconds(), values.Open, values.High, values.Low,
            values.Close, values.Volume, core, exact, preview);

    private static string Exact(HistoryReadBar bar) => string.Create(CultureInfo.InvariantCulture,
        $"{bar.OpenUtc:yyyy-MM-dd HH:mm} UTC · O {bar.Values.Open} H {bar.Values.High} L {bar.Values.Low} C {bar.Values.Close} V {bar.Values.Volume} · Quote {bar.Values.QuoteVolume} · trades {bar.Values.TradeCount} · taker {bar.Values.TakerBuyBaseVolume}/{bar.Values.TakerBuyQuoteVolume} · revision {bar.RevisionHash[..12]}");
}
