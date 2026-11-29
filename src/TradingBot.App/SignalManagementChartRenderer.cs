using System.Globalization;
using System.Xml.Linq;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>Retrospective reference path and saved stop amendments, never a decision-time forecast.</summary>
public static class SignalManagementChartRenderer
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    public static string Render(SignalEntryExitExperimentRow row, IReadOnlyList<ScreenerBar> source)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(source);
        ResearchHoldingTrace trace = row.ReferenceOutcome ?? throw new ArgumentException("Saved holding trace required.", nameof(row));
        ResearchHoldingOutcome outcome = trace.Outcome;
        UtcTimestamp start = outcome.EnteredAt ?? throw new ArgumentException("Saved entry clock required.", nameof(row));
        UtcTimestamp end = outcome.ExitedAt ?? throw new ArgumentException("Saved follow-up clock required.", nameof(row));
        ScreenerBar[] bars = source.Where(bar => bar.Bar.OpenTime.Value >= start.Value && bar.Bar.OpenTime.Value < end.Value).Take(400).ToArray();
        if (bars.Length == 0 || row.Stop is null || outcome.Entry is null) throw new ArgumentException("Saved bounded path and geometry required.", nameof(row));
        if (trace.StopChanges.Any(change => change.EvidenceAvailableAt.Value > change.EffectiveAt.Value
            || change.EffectiveAt.Value < start.Value || change.EffectiveAt.Value > end.Value))
            throw new ArgumentException("Stop changes must be causally available within the saved path.", nameof(row));
        decimal low = Math.Min(bars.Min(bar => bar.Bar.Low.Value), row.Stop.Value);
        decimal high = Math.Max(bars.Max(bar => bar.Bar.High.Value), row.Stop.Value);
        if (row.Target is { } target) { low = Math.Min(low, target); high = Math.Max(high, target); }
        low = Math.Min(low, outcome.Entry.Value); high = Math.Max(high, outcome.Entry.Value);
        decimal padding = Math.Max((high - low) / 15m, 0.000001m);
        low -= padding; high += padding;
        double span = Math.Max(1d, (end.Value - start.Value).TotalSeconds);
        XElement root = new(Svg + "svg", new XAttribute("viewBox", "0 0 1000 590"), new XAttribute("width", 1000),
            new XAttribute("height", 590), new XAttribute("role", "img"), new XAttribute("aria-label", "Saved retrospective holding path and causal stop changes"));
        root.Add(new XElement(Svg + "title", row.Instrument + " " + row.ExitVersion),
            new XElement(Svg + "metadata", CoreJsonSerializer.Serialize(new { Row = row, IndependentIndicatorCalculation = false })));
        Text(16, 24, $"{row.Instrument} {row.Timeframe} {row.Direction} · {row.EntryVersion}", 14);
        Text(16, 46, row.ExitVersion + " · " + outcome.State + " · OHLC reference, not economic fills", 12);
        for (int index = 0; index <= 4; index++)
        {
            decimal price = low + (high - low) * index / 4m;
            Line(65, Y(price), 815, Y(price), "currentColor", "2 6");
            Text(4, Y(price) + 4, P(price), 10);
        }
        double width = Math.Clamp(750d / bars.Length * 0.6d, 1d, 10d);
        foreach (ScreenerBar bar in bars)
        {
            double x = X(bar.CloseTime.Value);
            string color = bar.Close.Value >= bar.Bar.Open.Value ? "var(--success,currentColor)" : "var(--error,currentColor)";
            Line(x, Y(bar.Bar.Low.Value), x, Y(bar.Bar.High.Value), color);
            root.Add(new XElement(Svg + "rect", A("x", x - width / 2), A("y", Math.Min(Y(bar.Bar.Open.Value), Y(bar.Close.Value))),
                A("width", width), A("height", Math.Max(1d, Math.Abs(Y(bar.Bar.Open.Value) - Y(bar.Close.Value)))), new XAttribute("fill", color),
                new XElement(Svg + "title", $"{bar.CloseTime.Value:O} O={P(bar.Bar.Open.Value)} H={P(bar.Bar.High.Value)} L={P(bar.Bar.Low.Value)} C={P(bar.Close.Value)}")));
        }
        Level("Entry", outcome.Entry.Value, "var(--accent,currentColor)", "4 4");
        if (row.Target is { } goal) Level("Reference TP", goal, "var(--success,currentColor)", "6 3");
        decimal stop = row.Stop.Value;
        DateTimeOffset from = start.Value;
        foreach (ResearchStopChange change in trace.StopChanges)
        {
            Line(X(from), Y(stop), X(change.EffectiveAt.Value), Y(stop), "var(--error,currentColor)");
            Line(X(change.EffectiveAt.Value), Y(stop), X(change.EffectiveAt.Value), Y(change.NextStop), "var(--error,currentColor)");
            from = change.EffectiveAt.Value; stop = change.NextStop;
        }
        Line(X(from), Y(stop), X(end.Value), Y(stop), "var(--error,currentColor)");
        Text(824, Y(stop) - 4, "Last SL " + P(stop), 11);
        Text(65, 505, $"{start.Value:yyyy-MM-dd HH:mm} — {end.Value:yyyy-MM-dd HH:mm} UTC · saved stop changes {trace.StopChanges.Count}", 11);
        Text(16, 531, $"Gross reference % {P(outcome.GrossPriceReturnPercent)} · net UNKNOWN · MAE/MFE OHLC bounds {P(outcome.MaximumAdversePercent)} / {P(outcome.MaximumFavorablePercent)}", 12);
        Text(16, 553, "Stop steps begin at saved effective time, after source availability. Reference TP is inactive for pure trailing/reverse exits.", 11);
        Text(16, 575, "Dataset SHA-256 " + row.DatasetHash, 10);
        return root.ToString(SaveOptions.DisableFormatting);

        double X(DateTimeOffset time) => 65d + Math.Clamp((time - start.Value).TotalSeconds / span, 0d, 1d) * 750d;
        double Y(decimal price) => 475d - (double)((price - low) / (high - low)) * 390d;
        void Level(string title, decimal price, string color, string dash)
        { Line(65, Y(price), 815, Y(price), color, dash); Text(824, Y(price) + 4, title + " " + P(price), 11); }
        void Line(double x1, double y1, double x2, double y2, string color, string dash = "") => root.Add(new XElement(Svg + "line",
            A("x1", x1), A("y1", y1), A("x2", x2), A("y2", y2), new XAttribute("stroke", color), new XAttribute("stroke-dasharray", dash)));
        void Text(double x, double y, string text, int size) => root.Add(new XElement(Svg + "text", A("x", x), A("y", y),
            new XAttribute("fill", "currentColor"), new XAttribute("font-family", "sans-serif"), new XAttribute("font-size", size), text));
    }
    private static XAttribute A(string name, double value) => new(name, value.ToString("0.###", CultureInfo.InvariantCulture));
    private static string P(decimal? value) => value?.ToString("0.#####", CultureInfo.InvariantCulture) ?? "UNKNOWN";
}
