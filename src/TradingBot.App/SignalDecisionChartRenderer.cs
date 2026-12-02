using System.Globalization;
using System.Text;
using System.Xml.Linq;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>Pure SVG projection of saved Core values. No indicator or structure calculation lives here.</summary>
public static partial class SignalDecisionChartRenderer
{
    private const string Support = "var(--success,green)";
    private const string Resistance = "var(--error,red)";
    private const string Center = "var(--c3,teal)";
    private const string Entry = "var(--accent,purple)";
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private static readonly int[] DonchianPeriods = [13, 21, 34, 55, 89, 144];

    public static string Render(SignalQualityDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        SignalQualityDecisionMaterial evidence = decision.Evidence;
        PriceContextStructureFrame[] frames = evidence.Local.Timeline.Frames.TakeLast(144).ToArray();
        XElement root = new(Svg + "svg", new XAttribute("viewBox", "0 0 1000 790"),
            new XAttribute("width", 1000), new XAttribute("height", 790),
            new XAttribute("role", "img"), new XAttribute("aria-label", "Causal signal decision evidence"));
        root.Add(new XElement(Svg + "title", $"{evidence.Baseline.Identity.InstrumentId.Value} {evidence.Baseline.Identity.Direction}: {evidence.Variant.Version}"));
        root.Add(new XElement(Svg + "metadata", CoreJsonSerializer.Serialize(new
        {
            decision.DecisionId,
            decision.ContentHash,
            evidence.Local.Timeline.Cursor,
            evidence.Variant,
            NoIndependentIndicatorCalculation = true
        })));
        Text(18, 25, $"{evidence.Baseline.Identity.InstrumentId.Value} — {evidence.Baseline.Identity.Direction} · {evidence.Baseline.Identity.SetupTimeframe}/{evidence.Higher.Timeline.Timeframe} · {evidence.LocalRegime.Confirmed} / HTF {evidence.HigherRegime.Confirmed}");
        Text(18, 47, $"{evidence.Variant.Version} · {evidence.State} · RESEARCH ONLY · {evidence.Baseline.DecisionAt.Value:yyyy-MM-dd HH:mm:ss} UTC", 12);
        if (frames.Length == 0)
        {
            Text(18, 90, "UNKNOWN: no causal closed bars");
            return root.ToString(SaveOptions.DisableFormatting);
        }
        DateTimeOffset begin = frames[0].Bar.Bar.OpenTime.Value;
        DateTimeOffset end = evidence.Local.Timeline.Cursor.AsOf.Value;
        decimal maximum = frames.Max(frame => frame.Bar.Bar.High.Value);
        decimal minimum = frames.Min(frame => frame.Bar.Bar.Low.Value);
        double span = Math.Max(1d, (end - begin).TotalSeconds
            + (frames[^1].Bar.CloseTime.Value - frames[^1].Bar.Bar.OpenTime.Value).TotalSeconds * 6d);
        Include(evidence.Plan.Entry); Include(evidence.Plan.StopLoss); Include(evidence.Plan.TakeProfit);
        foreach (StructuralZone zone in evidence.Local.ActiveZones.Concat(evidence.Higher.ActiveZones))
        { Include(zone.Lower); Include(zone.Upper); }
        foreach (PriceContextChannelPoint point in evidence.Local.Timeline.ChannelTrace)
            if (point.AvailableAt.Value >= begin) { Include(point.Lower); Include(point.Upper); }
        decimal padding = (maximum - minimum) / 20m;
        if (padding == 0m) padding = maximum / 100m;
        minimum -= padding; maximum += padding;
        const double left = 62, right = 755, top = 82, bottom = 510;
        double X(DateTimeOffset time) => left + Math.Clamp((time - begin).TotalSeconds / span, 0d, 1d) * (right - left);
        double Y(decimal price) => bottom - (double)((price - minimum) / (maximum - minimum)) * (bottom - top);
        for (int step = 0; step <= 5; step++)
        {
            decimal price = minimum + (maximum - minimum) * step / 5m;
            Line(left, Y(price), right, Y(price), "currentColor", 0.12);
            Text(3, Y(price) + 4, price.ToString("G6", CultureInfo.InvariantCulture), 10);
        }
        Line(left, top, left, bottom, "currentColor"); Line(left, bottom, right, bottom, "currentColor");
        Text(62, 70, "Structure markers use availability time; hover for extrema/confirmation. Seed history is not hindsight evidence.", 10);
        double candleWidth = Math.Max(1d, Math.Min(8d, (right - left) / frames.Length * 0.65));
        foreach (PriceContextStructureFrame frame in frames)
        {
            ScreenerBar bar = frame.Bar;
            double x = X(bar.CloseTime.Value);
            string color = bar.Close.Value >= bar.Bar.Open.Value ? Support : Resistance;
            XElement group = new(Svg + "g", new XAttribute("data-event-id", bar.Bar.EventId));
            group.Add(new XElement(Svg + "title", $"{bar.CloseTime.Value:O} O={Price(bar.Bar.Open.Value)} H={Price(bar.Bar.High.Value)} L={Price(bar.Bar.Low.Value)} C={Price(bar.Close.Value)}"));
            group.Add(ElementLine(x, Y(bar.Bar.High.Value), x, Y(bar.Bar.Low.Value), color));
            group.Add(new XElement(Svg + "rect", A("x", x - candleWidth / 2), A("y", Math.Min(Y(bar.Bar.Open.Value), Y(bar.Close.Value))),
                A("width", candleWidth), A("height", Math.Max(1d, Math.Abs(Y(bar.Close.Value) - Y(bar.Bar.Open.Value)))),
                new XAttribute("fill", color)));
            root.Add(group);
        }
        DrawStructure(evidence.Local, false);
        DrawStructure(evidence.Higher, true);
        Channel("ATR upper", point => point.Upper);
        Channel("ATR center", point => point.Center);
        Channel("ATR lower", point => point.Lower);
        if (evidence.Baseline.Identity.Family == SetupType.DonchianFlowBreakout)
        {
            foreach (int period in DonchianPeriods)
            {
                DrawDonchian(period, false); DrawDonchian(period, true);
            }
        }
        PlanLine("Entry", evidence.Plan.Entry, Entry);
        PlanLine("Stop Loss", evidence.Plan.StopLoss, Resistance);
        PlanLine("Take Profit", evidence.Plan.TakeProfit, Support);
        StructuralSwing? anchorSwing = evidence.Local.Swings.LastOrDefault(item => item.Pivot.PivotBar.Bar.EventId == evidence.Baseline.Identity.SetupEventId);
        ScreenerBar? anchorBar = evidence.Local.Timeline.Frames.FirstOrDefault(frame => frame.Bar.Bar.EventId == evidence.Baseline.Identity.SetupEventId)?.Bar;
        if (anchorSwing is not null) Marker(anchorSwing.Pivot.ConfirmationTime.Value, "anchor available", "var(--warning,orange)", 535);
        else if (anchorBar is not null) Marker(anchorBar.ClosedValueAvailableAt.Value, "anchor available", "var(--warning,orange)", 535);
        Marker(evidence.Baseline.DecisionAt.Value, "confirmed", Entry, 555);
        if (evidence.SetupDetection is { } detection)
            Marker(detection.AvailableAt.Value, "setup detected (Core replay)", "var(--warning,orange)", 570);
        else Text(62, 570, "Setup detection: UNKNOWN (no verified detector event)", 9);
        DrawIndicators();
        Text(62, 750, $"Window: {begin:yyyy-MM-dd HH:mm} — {end:yyyy-MM-dd HH:mm:ss} UTC. Levels start at availability, never at future pivot extremes.", 11);
        Text(62, 773, $"Evidence SHA-256: {decision.ContentHash}", 10);
        return root.ToString(SaveOptions.DisableFormatting);

        void Include(decimal? price) { if (price is { } value) { minimum = Math.Min(minimum, value); maximum = Math.Max(maximum, value); } }
        void DrawStructure(MarketStructureEvidence structure, bool htf)
        {
            string tf = structure.Timeline.Timeframe;
            for (int roleIndex = 0; roleIndex < 2; roleIndex++)
            {
                bool support = roleIndex == 0;
                StringBuilder path = new();
                double? priorY = null;
                foreach (PriceContextStructureFrame frame in structure.Timeline.Frames)
                {
                    if (!frame.CertainAfter) { priorY = null; continue; }
                    PriceContextStructuralLevel? level = support ? frame.SupportAfter : frame.ResistanceAfter;
                    DateTimeOffset available = frame.Bar.ClosedValueAvailableAt.Value;
                    if (level is null || available < begin || available > end) continue;
                    double x = X(available), y = Y(level.Anchor);
                    path.Append(priorY is null ? $"M{N(x)},{N(y)}" : $"H{N(x)}V{N(y)}");
                    priorY = y;
                }
                if (priorY is not null) path.Append(CultureInfo.InvariantCulture, $"H{N(right)}");
                root.Add(new XElement(Svg + "path", new XAttribute("d", path.ToString()),
                    new XAttribute("fill", "none"), new XAttribute("stroke", support ? Support : Resistance),
                    new XAttribute("stroke-width", htf ? 2.3 : 1.2), new XAttribute("stroke-dasharray", htf ? "7 4" : "none"),
                    new XAttribute("data-type", "structural-step"), new XAttribute("data-timeframe", tf)));
            }
            int row = htf ? 0 : 2;
            foreach (StructuralZone zone in structure.ActiveZones)
            {
                double start = X(zone.RoleAvailableAt.Value);
                root.Add(new XElement(Svg + "rect", A("x", start), A("y", Y(zone.Upper)), A("width", right - start),
                    A("height", Math.Max(1d, Y(zone.Lower) - Y(zone.Upper))), new XAttribute("fill", zone.Role == PriceContextLevelRole.Support ? Support : Resistance),
                    new XAttribute("opacity", 0.10), new XAttribute("data-level-id", zone.LevelId),
                    new XAttribute("data-available-at", zone.RoleAvailableAt.Value.ToString("O", CultureInfo.InvariantCulture))));
                Text(770, 100 + row++ * 20, $"{(htf ? "HTF" : "Local")} {tf} {zone.Role} {Price(zone.Anchor)}", 10);
            }
            foreach (StructuralSwing swing in structure.Swings)
            {
                DateTimeOffset available = swing.Pivot.ConfirmationTime.Value;
                if (available < begin || available > end) continue;
                string color = swing.Pivot.Kind == PriceContextPivotKind.High ? Resistance : Support;
                XElement marker = new(Svg + "circle", A("cx", X(available)), A("cy", Y(swing.Pivot.Anchor)),
                    A("r", htf ? 3 : 1.7), new XAttribute("fill", htf ? "none" : color), new XAttribute("stroke", color),
                    new XAttribute("data-type", "confirmed-swing"), new XAttribute("data-timeframe", tf));
                marker.Add(new XElement(Svg + "title", $"{tf}:{swing.Classification} {Price(swing.Pivot.Anchor)}; extreme {swing.Pivot.PivotBar.Bar.OpenTime.Value:O}; available {available:O}"));
                root.Add(marker);
            }
            foreach (StructuralEvent item in structure.Events)
            {
                if (item.AvailableAt.Value < begin || item.AvailableAt.Value > end) continue;
                XElement marker = new(Svg + "rect", A("x", X(item.AvailableAt.Value) - 2),
                    A("y", Y(item.Price) - 2), A("width", 4), A("height", 4),
                    new XAttribute("fill", item.Direction == Direction.Long ? Support : Resistance),
                    new XAttribute("data-type", item.Kind.ToString()), new XAttribute("data-timeframe", tf),
                    new XElement(Svg + "title", $"{tf}:{item.Kind} {Price(item.Price)}; available {item.AvailableAt.Value:O}"));
                root.Add(marker);
            }
            StructuralSwing? high = structure.Swings.LastOrDefault(item => item.Pivot.Kind == PriceContextPivotKind.High);
            StructuralSwing? low = structure.Swings.LastOrDefault(item => item.Pivot.Kind == PriceContextPivotKind.Low);
            int legendY = htf ? 180 : 208;
            if (high is not null) Text(770, legendY, $"{tf} {high.Classification}: {Price(high.Pivot.Anchor)}", 9, Resistance);
            if (low is not null) Text(770, legendY + 14, $"{tf} {low.Classification}: {Price(low.Pivot.Anchor)}", 9, Support);
            StructuralEvent? lastEvent = structure.Events.LastOrDefault(item => item.AvailableAt.Value >= begin && item.AvailableAt.Value <= end);
            if (lastEvent is not null) Text(770, htf ? 565 : 580, $"{tf} {lastEvent.Kind}: {Price(lastEvent.Price)}", 10);
        }
        void Channel(string name, Func<PriceContextChannelPoint, decimal> value)
        {
            PriceContextChannelPoint[] points = evidence.Local.Timeline.ChannelTrace.Where(point => point.AvailableAt.Value >= begin && point.AvailableAt.Value <= end).ToArray();
            if (points.Length == 0) return;
            Polyline(points.Select(point => (X(point.AvailableAt.Value), Y(value(point)))), Center, name, evidence.Local.Timeline.Timeframe);
            int row = name == "ATR upper" ? 0 : name == "ATR center" ? 1 : 2;
            Text(770, 300 + row * 16, $"{name} {value(points[^1]).ToString("G10", CultureInfo.InvariantCulture)} · {evidence.Local.Timeline.Timeframe}", 10, Center);
        }
        void DrawDonchian(int period, bool upper)
        {
            StringBuilder path = new();
            decimal? last = null;
            foreach (DonchianChannelStep step in evidence.Local.DonchianTrace)
            {
                if (step.AvailableAt.Value < begin || step.AvailableAt.Value > end) continue;
                DonchianChannelEvidence channel = step.Channels.Single(item => item.Period == period);
                decimal? price = upper ? channel.Upper : channel.Lower;
                if (price is null) continue;
                path.Append(last is null ? $"M{N(X(step.AvailableAt.Value))},{N(Y(price.Value))}" : $"H{N(X(step.AvailableAt.Value))}V{N(Y(price.Value))}");
                last = price;
            }
            if (last is null) return;
            string name = $"Donchian {period} {(upper ? "upper" : "lower")} {evidence.Local.Timeline.Timeframe}";
            int row = Array.IndexOf(DonchianPeriods, period);
            Text(770, 360 + row * 32 + (upper ? 0 : 14), $"{name}: {Price(last.Value)}", 9, upper ? Resistance : Support);
            XElement plot = new(Svg + "path", new XAttribute("d", path.ToString()), new XAttribute("fill", "none"),
                new XAttribute("stroke", upper ? Resistance : Support), new XAttribute("opacity", 0.45),
                new XAttribute("data-type", name), new XElement(Svg + "title", $"{name}: {Price(last.Value)}"));
            root.Add(plot);
        }
        void PlanLine(string name, decimal? price, string color)
        {
            double labelY = name == "Entry" ? 244 : name == "Stop Loss" ? 260 : 276;
            if (price is null) { Text(770, labelY, name + ": UNKNOWN", 11); return; }
            double start = X(evidence.Baseline.DecisionAt.Value);
            XElement line = ElementLine(start, Y(price.Value), right + 8, Y(price.Value), color);
            line.Add(new XAttribute("data-type", name), new XAttribute("data-price", Price(price.Value)));
            root.Add(line);
            Text(770, labelY, $"{name} {Price(price.Value)} · {evidence.Local.Timeline.Timeframe}", 11, color);
            if (name == "Entry") root.Add(new XElement(Svg + "circle", A("cx", start), A("cy", Y(price.Value)), A("r", 5), new XAttribute("fill", color)));
        }
        void Marker(DateTimeOffset at, string name, string color, double labelY)
        {
            if (at < begin || at > end) return;
            XElement marker = ElementLine(X(at), top, X(at), bottom, color, 0.45);
            marker.Add(new XAttribute("data-type", name), new XAttribute("data-available-at", at.ToString("O", CultureInfo.InvariantCulture)));
            root.Add(marker);
            Text(left, labelY, $"{name}: {at:yyyy-MM-dd HH:mm:ss} UTC", 10, color);
        }
        void DrawIndicators()
        {
            Text(62, 584, "Core indicator evidence (no reconstruction)", 11);
            SignalIndicatorPoint[] points = evidence.IndicatorTrace.Where(point => point.Value is not null && point.AvailableAt.Value >= begin && point.AvailableAt.Value <= end).ToArray();
            if (points.Length == 0) { Text(62, 620, "UNKNOWN / not used by this family", 12); return; }
            decimal min = points.Min(point => point.Value!.Value), max = points.Max(point => point.Value!.Value);
            if (min == max) { min -= 1m; max += 1m; }
            int index = 0;
            foreach (IGrouping<string, SignalIndicatorPoint> group in points.GroupBy(point => point.Name, StringComparer.Ordinal))
            {
                string color = index++ == 0 ? Center : Entry;
                Polyline(group.Select(point => (X(point.AvailableAt.Value), 716d - (double)((point.Value!.Value - min) / (max - min)) * 105d)), color, group.Key, evidence.Local.Timeline.Timeframe);
                Text(770, 610 + index * 20, $"{group.Key}: {group.Last().Value!.Value.ToString("G10", CultureInfo.InvariantCulture)}", 10, color);
            }
            Line(left, 720, right, 720, "currentColor", 0.4);
        }
        void Polyline(IEnumerable<(double X, double Y)> points, string color, string name, string timeframe) =>
            root.Add(new XElement(Svg + "polyline", new XAttribute("points", string.Join(" ", points.Select(point => $"{N(point.X)},{N(point.Y)}"))),
                new XAttribute("fill", "none"), new XAttribute("stroke", color), new XAttribute("stroke-width", 1.2),
                new XAttribute("data-type", name), new XAttribute("data-timeframe", timeframe), new XElement(Svg + "title", name + " " + timeframe)));
        void Text(double x, double y, string text, int size = 14, string color = "currentColor") =>
            root.Add(new XElement(Svg + "text", A("x", x), A("y", y), new XAttribute("font-family", "sans-serif"), new XAttribute("font-size", size), new XAttribute("fill", color), text));
        void Line(double x1, double y1, double x2, double y2, string color, double opacity = 1) =>
            root.Add(ElementLine(x1, y1, x2, y2, color, opacity));
    }

    private static XElement ElementLine(double x1, double y1, double x2, double y2, string color, double opacity = 1) =>
        new(Svg + "line", A("x1", x1), A("y1", y1), A("x2", x2), A("y2", y2), new XAttribute("stroke", color), new XAttribute("opacity", N(opacity)));
    private static XAttribute A(string name, double value) => new(name, N(value));
    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Price(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
