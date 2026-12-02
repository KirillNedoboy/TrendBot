using System.Globalization;
using System.Text;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>Geometry over saved causal values only; no indicator recalculation or signal admission.</summary>
public static class BoberResearchChartRenderer
{
    public static string Render(BoberResearchCell saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (saved.Bars.Count == 0 || saved.Bars.Count != saved.Features.Count || saved.Bars.Count != saved.ExitFeatures.Count)
            throw new ArgumentException("Matching saved causal evidence required.", nameof(saved));
        for (int i = 0; i < saved.Bars.Count; i++)
            if (saved.Features[i].SourceEventId != saved.Bars[i].Bar.EventId
                || saved.ExitFeatures[i].SourceEventId != saved.Bars[i].Bar.EventId
                || saved.Features[i].AvailableAt != saved.Bars[i].ClosedValueAvailableAt
                || saved.ExitFeatures[i].AvailableAt != saved.Bars[i].ClosedValueAvailableAt
                || saved.Features[i].StableSequence != saved.Bars[i].StableSequence)
                throw new ArgumentException("Foreign or future chart evidence.", nameof(saved));
        StringBuilder svg = new("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 1000 850\" font-family=\"sans-serif\" font-size=\"14\">");
        svg.Append("<rect width=\"1000\" height=\"850\" fill=\"#fff\"/><g fill=\"#111\">");
        Text(20, 25, "EXPERIMENTAL / OFFLINE / NOT PUBLISHED — " + saved.Symbol + " " + saved.Timeframe);
        Text(20, 47, "Frozen development " + saved.Period + "; " + saved.Bars[0].CloseTime.Value.ToString("u", CultureInfo.InvariantCulture));
        Text(20, 69, "Dataset " + saved.DatasetHash);
        Panel(100, 260, "Price / KEMAD center + ATR bands / confirmed HL2 Pivot SuperTrend", Enumerable.Range(0, saved.Bars.Count)
            .SelectMany(i => new decimal?[] { saved.Bars[i].Close.Value, saved.Features[i].KemadAtr?.Center,
                saved.Features[i].KemadAtr?.Lower, saved.Features[i].KemadAtr?.Upper, saved.ExitFeatures[i].OriginalPivotLower,
                saved.ExitFeatures[i].OriginalPivotUpper }),
            [Enumerable.Range(0, saved.Bars.Count).Select(i => (decimal?)saved.Bars[i].Close.Value).ToArray(),
             saved.Features.Select(p => p.KemadAtr?.Center).ToArray(), saved.Features.Select(p => p.KemadAtr?.Lower).ToArray(),
             saved.Features.Select(p => p.KemadAtr?.Upper).ToArray(), saved.ExitFeatures.Select(p => p.OriginalPivotDirection == ResearchChannelDirection.Bullish
                ? p.OriginalPivotLower : p.OriginalPivotUpper).ToArray()], ["#222", "#06c", "#c60", "#c60", "#808"]);
        for (int i = 1; i < saved.Features.Count; i++)
        {
            int x = 50 + 920 * i / Math.Max(1, saved.Bars.Count - 1);
            if (saved.Features[i].KemadAtr?.Direction != saved.Features[i - 1].KemadAtr?.Direction)
                Text(x, 380, saved.Features[i].KemadAtr?.Direction == ResearchChannelDirection.Bullish ? "B" : "S");
            if (saved.ExitEvents.Any(exit => exit.SourceEventId == saved.Bars[i].Bar.EventId))
                Text(x, 395, "E");
        }
        Text(20, 395, "B/S: saved state flip; E: saved causal exit event");
        Panel(420, 130, "ATR8 (blue) / MTR8 (orange); prior-window shock ratio saved in JSON", saved.Features.SelectMany(p => new[] { p.Atr8, p.Mtr8 }),
            [saved.Features.Select(p => p.Atr8).ToArray(), saved.Features.Select(p => p.Mtr8).ToArray()], ["#06c", "#c60"]);
        Panel(610, 130, "OBV OHLC4 (black) / HMA22 [11/22/4] (purple); not CVD", saved.ExitFeatures.SelectMany(p => new decimal?[] { p.Obv, p.ObvHma22 }),
            [saved.ExitFeatures.Select(p => (decimal?)p.Obv).ToArray(), saved.ExitFeatures.Select(p => p.ObvHma22).ToArray()], ["#222", "#808"]);
        Text(20, 800, "Native closed bars only. Unknowns are gaps. Strict HL2 ties / HMA Pine parity UNVERIFIED.");
        Text(20, 825, "Saved feature evidence is research-only; no qualified publication, orders or demonstrated edge.");
        return svg.Append("</g></svg>").ToString();

        void Text(int x, int y, string text) => svg.Append(CultureInfo.InvariantCulture,
            $"<text x=\"{x}\" y=\"{y}\">{System.Security.SecurityElement.Escape(text)}</text>");
        void Panel(int top, int height, string label, IEnumerable<decimal?> domain, decimal?[][] series, string[] colors)
        {
            Text(20, top - 12, label);
            decimal[] values = domain.Where(v => v.HasValue).Select(v => v!.Value).ToArray();
            if (values.Length == 0) { Text(40, top + 30, "UNKNOWN — insufficient saved warmup"); return; }
            decimal low = values.Min(), span = Math.Max(values.Max() - low, 0.00000001m);
            svg.Append(CultureInfo.InvariantCulture, $"<path d=\"M50 {top}V{top + height}H970\" fill=\"none\" stroke=\"#aaa\"/>");
            for (int s = 0; s < series.Length; s++)
            {
                StringBuilder path = new(); bool move = true;
                for (int i = 0; i < series[s].Length; i++)
                {
                    if (series[s][i] is not { } value) { move = true; continue; }
                    decimal x = 50m + 920m * i / Math.Max(1, saved.Bars.Count - 1), y = top + height - height * (value - low) / span;
                    path.Append(CultureInfo.InvariantCulture, $"{(move ? 'M' : 'L')}{x:F2},{y:F2} "); move = false;
                }
                svg.Append(CultureInfo.InvariantCulture, $"<path d=\"{path}\" fill=\"none\" stroke=\"{colors[s]}\" stroke-width=\"1.5\"/>");
            }
        }
    }
}
