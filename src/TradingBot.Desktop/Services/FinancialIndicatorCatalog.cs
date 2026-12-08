using TradingBot.Core;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

public sealed record FinancialFigure(string Key, string Title, string Color);
public sealed record FinancialIndicator(string Id, string Name, bool Price, string Layer,
    string[] Timeframes, FinancialFigure[] Figures, bool DefaultEnabled, string Source);

/// <summary>Presentation metadata and selectors only. No indicator formula or strategy configuration.</summary>
public static class FinancialIndicatorCatalog
{
    private sealed record Entry(FinancialIndicator Definition, Func<SavedOverlayPoint, int, decimal?> Read);
    private static readonly string[] Colors = ["#B0BEC5", "#E3B76D", "#63BC9A"];
    private static readonly string[] ResearchTimeframes = ["15m", "30m", "1h"];
    private static readonly string[] ContextTimeframes = ["15m", "30m", "1h", "4h"];
    private static readonly Entry[] Entries = Build();
    public static IReadOnlyList<FinancialIndicator> All { get; } = Entries.Select(e => e.Definition).ToArray();

    public static Dictionary<string, decimal?> Values(SavedOverlayPoint point, decimal volume)
    {
        Dictionary<string, decimal?> values = new(StringComparer.Ordinal) { ["volume"] = volume };
        foreach (Entry entry in Entries)
        {
            if (entry.Definition.Id == "CORE_VOLUME") continue;
            for (int i = 0; i < entry.Definition.Figures.Length; i++)
                values[entry.Definition.Figures[i].Key] = entry.Read(point, i);
        }
        return values;
    }

    private static Entry[] Build()
    {
        List<Entry> entries = [];
        foreach (int period in new[] { 13, 21, 34, 55, 89, 144 })
        {
            string key = "d" + period;
            Add("CORE_DONCHIAN_" + period, "Donchian " + period, true, "donchian", [key + "Upper", key + "Lower"],
                (p, i) => Donchian(p, period, upper: i == 0),
                false, "MarketStructureEvaluator.DonchianTrace", ContextTimeframes);
        }
        Channel("CORE_KEMAD_MTR", "KEMAD / MTR", "kemad", p => p.Features?.KemadMtr);
        Channel("CORE_EMA_ATR", "EMA / ATR", "emaAtr", p => p.Features?.EmaAtr);
        Channel("CORE_KEMAD_ATR", "KEMAD / ATR", "kemadAtr", p => p.Features?.KemadAtr);
        Channel("CORE_EMA_MTR", "EMA / MTR", "emaMtr", p => p.Features?.EmaMtr);
        Channel("CORE_LAG_ATR", "Lag-matched / ATR", "lagAtr", p => p.Features?.LagMatchedAtr);
        Channel("CORE_LAG_MTR", "Lag-matched / MTR", "lagMtr", p => p.Features?.LagMatchedMtr);
        Add("CORE_PIVOT", "Подтверждённый Pivot SuperTrend", true, "pivot", ["pivot"], (p, _) => Pivot(p.ExitFeatures), false, "BoberExitResearch.OriginalPivotLower/Upper");
        Add("CORE_PIVOT_CENTERS", "Центры Pivot: HL2 / structural", true, "pivot", ["pivotCenter", "structuralPivotCenter"],
            (p, i) => i == 0 ? p.ExitFeatures?.OriginalPivotCenter : p.ExitFeatures?.StructuralPivotCenter, false, "BoberExitResearch");
        Add("CORE_OBV", "OBV OHLC4 / HMA22 [11/22/4]", false, "obv", ["obv", "hma"], (p, i) => i == 0 ? p.ExitFeatures?.Obv : p.ExitFeatures?.ObvHma22, false, "BoberExitResearch");
        Add("CORE_DI", "DI+ / DI− 60", false, "di", ["plusDi", "minusDi"], (p, i) => i == 0 ? p.ExitFeatures?.PlusDi60 : p.ExitFeatures?.MinusDi60, false, "BoberExitResearch");
        Add("CORE_RANGE", "ATR8 / MTR8", false, "range", ["atr", "mtr"], (p, i) => i == 0 ? p.Features?.Atr8 : p.Features?.Mtr8, false, "BoberResearchAccumulator");
        Add("CORE_TR", "True Range", false, "tr", ["tr"], (p, _) => p.Features?.TrueRange, false, "BoberResearchAccumulator");
        Add("CORE_MEDIANS", "MTR14 / MTR50", false, "medians", ["mtr14", "mtr50"], (p, i) => i == 0 ? p.Features?.Mtr14 : p.Features?.Mtr50, false, "BoberResearchAccumulator");
        Add("CORE_ATR_MTR", "ATR8 / MTR8 · отношение", false, "ratio", ["atrMtr"], (p, _) => p.Features?.AtrMtr, false, "BoberResearchAccumulator.AtrMtr");
        Add("CORE_TR_PRIOR_MTR", "TR / предыдущий MTR8", false, "trRatio", ["trPriorMtr"], (p, _) => p.Features?.CurrentTrPriorMtr, false, "BoberResearchAccumulator.CurrentTrPriorMtr");
        Add("CORE_MEDIAN_RATIO", "MTR14 / MTR50 · отношение", false, "medianRatio", ["mtrRatio"], (p, _) => p.Features?.Mtr14Mtr50, false, "BoberResearchAccumulator.Mtr14Mtr50");
        Add("CORE_PRICE_CHANNEL", "Ценовой канал · frozen profile", true, "priceContext", ["priceCenter", "priceUpper", "priceLower"],
            (p, i) => Field(p, i switch { 0 => "priceCenter", 1 => "priceUpper", _ => "priceLower" }), false, "PriceContextFeatureCalculator.ChannelTrace", ContextTimeframes);
        Add("CORE_CONTEXT_RANGE", "Режим · нормализованные ATR / ширина", false, "contextRange", ["normalizedAtr", "normalizedWidth"],
            (p, i) => Field(p, i == 0 ? "normalizedAtr" : "normalizedWidth"), false, "MarketStructureEvaluator");
        Add("CORE_CONTEXT_POSITION", "Режим · наклон / close location / range ATR", false, "contextPosition", ["centerSlope", "closeLocation", "candleRangeAtr"],
            (p, i) => Field(p, i switch { 0 => "centerSlope", 1 => "closeLocation", _ => "candleRangeAtr" }), false, "MarketStructureEvaluator");
        foreach (string name in new[] { "Stochastic", "RSI", "ATR" })
        {
            string key = "flow" + name;
            Add("CORE_FLOW_" + name.ToUpperInvariant(), "Flow " + name, false, key, [key], (p, _) => Field(p, key), false, "SignalResearchStrategyEvaluator.TraceIndicators · frozen policy");
        }
        entries.Add(new(new("CORE_VOLUME", "Объём · базовый актив", false, "volume", ["15m", "30m", "1h", "4h", "1d", "1w", "1M"],
            [new("volume", "Объём", "#63bc9a")], true, "Bar.Volume"), (_, _) => null));
        return entries.ToArray();

        void Channel(string id, string title, string key, Func<SavedOverlayPoint, ResearchChannelValue?> read, bool enabled = false) =>
            Add(id, title, true, key == "kemad" ? "kemad" : key, [key, key + "Upper", key + "Lower"],
                (p, i) => { ResearchChannelValue? channel = read(p); return i switch { 0 => channel?.Center, 1 => channel?.Upper, _ => channel?.Lower }; }, enabled, "BoberResearchAccumulator");
        void Add(string id, string title, bool price, string layer, string[] keys, Func<SavedOverlayPoint, int, decimal?> read, bool enabled, string source, string[]? timeframes = null) =>
            entries.Add(new(new(id, title, price, layer, timeframes ?? ResearchTimeframes,
                keys.Select((key, i) => new FinancialFigure(key, FigureTitle(key), Colors[i % Colors.Length])).ToArray(), enabled, source), read));

        static decimal? Field(SavedOverlayPoint point, string key) => point.IndicatorValues?.GetValueOrDefault(key);
    }

    private static string FigureTitle(string key) => key switch
    {
        "pivot" => "Pivot SuperTrend",
        "pivotCenter" => "Центр HL2",
        "structuralPivotCenter" => "Структурный центр",
        "obv" => "OBV OHLC4",
        "hma" => "HMA22",
        "plusDi" => "DI+60",
        "minusDi" => "DI−60",
        "atr" => "ATR8",
        "mtr" => "MTR8",
        "tr" => "TR",
        "mtr14" => "MTR14",
        "mtr50" => "MTR50",
        "atrMtr" => "ATR8 / MTR8",
        "trPriorMtr" => "TR / предыдущий MTR8",
        "mtrRatio" => "MTR14 / MTR50",
        "normalizedAtr" => "Нормализованный ATR",
        "normalizedWidth" => "Нормализованная ширина",
        "centerSlope" => "Наклон центра",
        "closeLocation" => "Положение закрытия",
        "candleRangeAtr" => "Диапазон / ATR",
        "flowStochastic" => "Flow Stochastic",
        "flowRSI" => "Flow RSI",
        "flowATR" => "Flow ATR",
        _ when key.EndsWith("Upper", StringComparison.Ordinal) => "Верхняя граница",
        _ when key.EndsWith("Lower", StringComparison.Ordinal) => "Нижняя граница",
        _ => "Центр"
    };

    private static decimal? Donchian(SavedOverlayPoint point, int period, bool upper)
    {
        for (int i = 0; i < point.Donchian.Count; i++)
            if (point.Donchian[i].Period == period) return upper ? point.Donchian[i].Upper : point.Donchian[i].Lower;
        return null;
    }

    private static decimal? Pivot(BoberExitResearchPoint? exit) => exit?.OriginalPivotDirection switch
    {
        ResearchChannelDirection.Bullish => exit.OriginalPivotLower,
        ResearchChannelDirection.Bearish => exit.OriginalPivotUpper,
        _ => null
    };
}
