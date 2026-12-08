using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

/// <summary>Copies named outputs of the existing Core calculators; no mathematical reconstruction.</summary>
public static class FinancialCoreSeries
{
    public static Dictionary<string, Dictionary<string, decimal?>> Values(ClosedIndicatorHistory history)
    {
        Dictionary<string, Dictionary<string, decimal?>> result = new(StringComparer.Ordinal);
        if (history.Structure is { } structure)
        {
            foreach (var point in structure.Timeline.ChannelTrace)
            {
                var values = At(point.SourceEventId);
                values["priceCenter"] = point.Center;
                values["priceUpper"] = point.Upper;
                values["priceLower"] = point.Lower;
            }
            if (structure.Timeline.Frames.Count != 0)
            {
                var frame = structure.Timeline.Frames[^1];
                var values = At(frame.Bar.Bar.EventId);
                values["normalizedAtr"] = structure.NormalizedAtr;
                values["normalizedWidth"] = structure.NormalizedChannelWidth;
                values["centerSlope"] = structure.CenterSlope;
                values["closeLocation"] = structure.CloseLocation;
                values["candleRangeAtr"] = structure.CandleRangeAtr;
            }
        }
        if (history.Indicators is { } indicators)
            foreach (var point in indicators)
            {
                string key = point.Name switch
                {
                    "Flow Stochastic" => "flowStochastic",
                    "Flow RSI" => "flowRSI",
                    "Flow ATR" => "flowATR",
                    _ => throw new InvalidDataException("Unregistered Core indicator output.")
                };
                At(point.SourceEventId)[key] = point.Value;
            }
        return result;

        Dictionary<string, decimal?> At(string source)
        {
            if (!result.TryGetValue(source, out var values)) result[source] = values = new(StringComparer.Ordinal);
            return values;
        }
    }
}
