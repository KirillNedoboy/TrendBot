using System.Globalization;
using System.Text;
using System.Xml.Linq;
using TradingBot.Core;

namespace TradingBot.App;

internal sealed record SignalOnlyExperimentalChartInput(
    SignalRecord? Signal,
    decimal? InitialStop,
    decimal? FixedTarget,
    MarketStructureEvidence Local,
    MarketStructureEvidence Higher,
    MarketRegimeSnapshot LocalRegime,
    MarketRegimeSnapshot HigherRegime,
    IReadOnlyList<BoberResearchPoint> Features,
    IReadOnlyList<BoberExitResearchPoint> ExitFeatures,
    IReadOnlyList<SignalScenarioEvent> Events);

/// <summary>Renders only the already-calculated causal market and Bober evidence.</summary>
public static partial class SignalDecisionChartRenderer
{
    private static readonly int[] ChannelPeriods = [13, 21, 55, 89];

    internal static string RenderExperimental(SignalOnlyExperimentalChartInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Local);
        ArgumentNullException.ThrowIfNull(input.Higher);
        ArgumentNullException.ThrowIfNull(input.Features);
        ArgumentNullException.ThrowIfNull(input.ExitFeatures);
        ArgumentNullException.ThrowIfNull(input.Events);

        SignalRecord? signal = input.Signal;
        PriceContextStructureTimeline local = input.Local.Timeline;
        PriceContextStructureTimeline higher = input.Higher.Timeline;
        PriceContextStructureFrame[] frames = local.Frames.TakeLast(144).ToArray();
        if (frames.Length == 0 || input.Features.Count != local.Frames.Count
            || input.ExitFeatures.Count != local.Frames.Count
            || local.Cursor != higher.Cursor
            || signal is not null && (local.InstrumentId != signal.Identity.InstrumentId
                || local.Timeframe != signal.Identity.SetupTimeframe)
            || higher.Timeframe != PublicSignalTimeframes.ContextForSetup(local.Timeframe)
            || frames.Any(frame => frame.Bar.ClosedValueAvailableAt.Value > local.Cursor.AsOf.Value
                || frame.Bar.StableSequence > local.Cursor.MaxStableSequence))
            throw new ArgumentException("The chart requires matching saved causal signal and feature evidence.", nameof(input));
        for (int index = 0; index < local.Frames.Count; index++)
        {
            ScreenerBar bar = local.Frames[index].Bar;
            if (input.Features[index].SourceEventId != bar.Bar.EventId
                || input.ExitFeatures[index].SourceEventId != bar.Bar.EventId
                || input.Features[index].AvailableAt != bar.ClosedValueAvailableAt
                || input.ExitFeatures[index].AvailableAt != bar.ClosedValueAvailableAt
                || input.Features[index].StableSequence != bar.StableSequence
                || input.ExitFeatures[index].StableSequence != bar.StableSequence)
                throw new ArgumentException("Foreign or future saved Bober chart evidence.", nameof(input));
        }

        Dictionary<string, DateTimeOffset> barTimes = local.Frames.ToDictionary(
            static frame => frame.Bar.Bar.EventId, static frame => frame.Bar.CloseTime.Value,
            StringComparer.Ordinal);
        DateTimeOffset start = frames[0].Bar.Bar.OpenTime.Value;
        DateTimeOffset end = local.Cursor.AsOf.Value;
        if (end <= start)
            throw new ArgumentException("The chart evidence has no positive visible interval.", nameof(input));
        decimal[] domain = frames.SelectMany(static frame =>
                new[] { frame.Bar.Bar.Low.Value, frame.Bar.Bar.High.Value })
            .Concat(input.Local.ActiveZones.SelectMany(static zone => new[] { zone.Lower, zone.Upper }))
            .Concat(input.Higher.ActiveZones.SelectMany(static zone => new[] { zone.Lower, zone.Upper }))
            .Concat(input.Features.TakeLast(frames.Length).SelectMany(static point =>
                new[] { point.KemadAtr?.Lower, point.KemadAtr?.Center, point.KemadAtr?.Upper }
                    .Where(static value => value.HasValue).Select(static value => value!.Value)))
            .Concat(input.ExitFeatures.TakeLast(frames.Length).SelectMany(static point =>
                new[] { point.OriginalPivotLower, point.OriginalPivotUpper }
                    .Where(static value => value.HasValue).Select(static value => value!.Value)))
            .Concat(signal is null ? [] : new[] { signal.ReferencePrice.Price.Value })
            .Concat(input.InitialStop is { } stop ? [stop] : [])
            .Concat(input.FixedTarget is { } target ? [target] : [])
            .Concat(signal?.PriceLevels is { State: SignalPriceLevelsState.Ready } levels
                ? new[] { levels.TakeProfit1, levels.TakeProfit2 }.Where(static value => value.HasValue)
                    .Select(static value => value!.Value)
                : [])
            .ToArray();
        decimal minimum = domain.Min();
        decimal maximum = domain.Max();
        decimal padding = (maximum - minimum) / 20m;
        if (padding == 0m)
            padding = Math.Max(maximum / 1000m, 0.00000001m);
        minimum -= padding;
        maximum += padding;

        const double left = 62d;
        const double right = 960d;
        const double priceTop = 90d;
        const double priceBottom = 455d;
        const double priceHeight = priceBottom - priceTop;
        double span = Math.Max(1d, (end - start).TotalSeconds
            + (frames[^1].Bar.CloseTime.Value - frames[^1].Bar.Bar.OpenTime.Value).TotalSeconds * 6d);
        double X(DateTimeOffset time) => left + Math.Clamp((time - start).TotalSeconds / span, 0d, 1d) * (right - left);
        double Y(decimal price) => priceBottom - (double)((price - minimum) / (maximum - minimum)) * priceHeight;

        XElement root = new(Svg + "svg", new XAttribute("viewBox", "0 0 1000 1045"),
            new XAttribute("width", 1000), new XAttribute("height", 1045),
            new XAttribute("font-family", "sans-serif"), new XAttribute("role", "img"),
            new XAttribute("aria-label", "Experimental causal market and exit evidence"));
        root.Add(new XElement(Svg + "defs", new XElement(Svg + "clipPath",
            new XAttribute("id", "experimental-price-clip"),
            new XElement(Svg + "rect", A("x", left), A("y", priceTop),
                A("width", right - left), A("height", priceHeight)))));
        XElement priceLayer = new(Svg + "g",
            new XAttribute("clip-path", "url(#experimental-price-clip)"));
        root.Add(priceLayer);
        root.Add(new XElement(Svg + "title",
            $"EXPERIMENTAL — EDGE NOT CONFIRMED — {local.InstrumentId.Value} {local.Timeframe}"));
        root.Add(new XElement(Svg + "metadata", CoreJsonSerializer.Serialize(new
        {
            SignalId = signal?.Identity.SignalId,
            Cursor = local.Cursor,
            SetupTimeframe = local.Timeframe,
            HigherTimeframe = higher.Timeframe,
            FeaturesAreSavedCausalInputs = true,
            IndicatorRecalculationInRenderer = false,
            SeriesTimeAxis = "native-bar-close; saved availability is separate",
        })));
        Text(18, 25, "EXPERIMENTAL — EDGE NOT CONFIRMED", 18);
        Text(18, 47, $"{local.InstrumentId.Value} · {local.Timeframe} / HTF {higher.Timeframe} · {signal?.Identity.Family.ToString() ?? "market state — no signal"} {signal?.Identity.Direction}");
        Text(18, 68, $"Structure {input.Local.Direction} / HTF {input.Higher.Direction}; regime {input.LocalRegime.Confirmed} / HTF {input.HigherRegime.Confirmed}; cut {end:yyyy-MM-dd HH:mm:ss} UTC", 10);
        Text(18, 84, "Entry: existing setup/HTF evidence. Alternative exits: OBV/DI and confirmed Pivot. KEMAD/MTR: diagnostics only.", 10);

        Line(left, priceTop, left, priceBottom, "currentColor", 0.55);
        Line(left, priceBottom, right, priceBottom, "currentColor", 0.55);
        for (int step = 0; step <= 4; step++)
        {
            decimal price = minimum + (maximum - minimum) * step / 4m;
            double y = Y(price);
            Line(left, y, right, y, "currentColor", 0.12);
            Text(2, y + 4, price.ToString("G7", CultureInfo.InvariantCulture), 9);
        }

        int firstIndex = local.Frames.Count - frames.Length;
        for (int index = 0; index < frames.Length; index++)
        {
            PriceContextStructureFrame frame = frames[index];
            ScreenerBar bar = frame.Bar;
            double x = X(bar.CloseTime.Value);
            string color = bar.Close.Value >= bar.Bar.Open.Value
                ? "var(--success,green)" : "var(--error,red)";
            XElement candle = new(Svg + "g", new XAttribute("data-event-id", bar.Bar.EventId),
                new XElement(Svg + "title", $"{bar.CloseTime.Value:O} O={bar.Bar.Open.Value} H={bar.Bar.High.Value} L={bar.Bar.Low.Value} C={bar.Close.Value}"));
            candle.Add(ElementLine(x, Y(bar.Bar.High.Value), x, Y(bar.Bar.Low.Value), color, 1));
            candle.Add(new XElement(Svg + "rect", A("x", x - 2.2),
                A("y", Math.Min(Y(bar.Bar.Open.Value), Y(bar.Close.Value))),
                A("width", 4.4), A("height", Math.Max(1d, Math.Abs(Y(bar.Bar.Open.Value) - Y(bar.Close.Value)))),
                new XAttribute("fill", color)));
            priceLayer.Add(candle);
        }

        DrawDonchian();
        DrawStructure(input.Local, false);
        DrawStructure(input.Higher, true);
        DrawHigherTimeframeClose();
        DrawFeatureSeries(input.Features, static point => point.KemadAtr?.Center, "var(--c4,purple)", 1.8);
        DrawFeatureSeries(input.ExitFeatures, static point => point.OriginalPivotDirection == ResearchChannelDirection.Bullish
            ? point.OriginalPivotLower : point.OriginalPivotUpper, "var(--c6,teal)", 1.4);
        if (signal is not null)
            PriceLine(signal.ReferencePrice.Price.Value, "Entry reference / signal close", "var(--accent,purple)");
        if (input.InitialStop is { } initialStop)
            PriceLine(initialStop, "Initial protective SL (retained)", "var(--error,red)");
        if (input.FixedTarget is { } fixedTarget)
            PriceLine(fixedTarget, "Fixed TP", "var(--success,green)");
        if (signal?.PriceLevels is { State: SignalPriceLevelsState.Ready } priceLevels)
        {
            if (priceLevels.TakeProfit1 is { } target1)
                PriceLine(target1, "TP1", "var(--success,green)");
            if (priceLevels.TakeProfit2 is { } target2)
                PriceLine(target2, "TP2", "var(--success,green)");
        }
        DrawCausalEvents();
        Text(68, 476, $"HTF {higher.Timeframe} close: {(higher.Frames.Count == 0 ? "unknown" : higher.Frames[^1].Bar.Close.Value.ToString(CultureInfo.InvariantCulture))}; availability-causal structural levels and pivots shown.", 10);

        Panel(505, 135, "KEMAD diagnostics · ATR8 / MTR8", input.Features.TakeLast(frames.Length)
            .SelectMany(static point => new[] { point.Atr8, point.Mtr8 }),
            [input.Features.TakeLast(frames.Length).Select(static point => point.Atr8).ToArray(),
             input.Features.TakeLast(frames.Length).Select(static point => point.Mtr8).ToArray()],
            ["var(--c1,blue)", "var(--c2,orange)"]);
        Panel(665, 135, "OBV OHLC4 / HMA22 [11/22/4] · exit diagnostic", input.ExitFeatures.TakeLast(frames.Length)
            .SelectMany(static point => new decimal?[] { point.Obv, point.ObvHma22 }),
            [input.ExitFeatures.TakeLast(frames.Length).Select(static point => (decimal?)point.Obv).ToArray(),
             input.ExitFeatures.TakeLast(frames.Length).Select(static point => point.ObvHma22).ToArray()],
            ["currentColor", "var(--c4,purple)"]);
        Panel(825, 125, "DI60 + / - · alternative exit evidence", input.ExitFeatures.TakeLast(frames.Length)
            .SelectMany(static point => new[] { point.PlusDi60, point.MinusDi60 }),
            [input.ExitFeatures.TakeLast(frames.Length).Select(static point => point.PlusDi60).ToArray(),
             input.ExitFeatures.TakeLast(frames.Length).Select(static point => point.MinusDi60).ToArray()],
            ["var(--success,green)", "var(--error,red)"]);
        BoberResearchPoint lastFeature = input.Features[^1];
        Text(18, 970, $"Saved diagnostics: ATR8/MTR8={lastFeature.AtrMtr?.ToString("G6", CultureInfo.InvariantCulture) ?? "UNKNOWN"}; TR/prior MTR8={lastFeature.CurrentTrPriorMtr?.ToString("G6", CultureInfo.InvariantCulture) ?? "UNKNOWN"}; MTR14/MTR50={lastFeature.Mtr14Mtr50?.ToString("G6", CultureInfo.InvariantCulture) ?? "UNKNOWN"}", 10);
        Text(18, 989, "Native closed bars. Modeled levels, not orders/fills. MAE/MFE are whole-OHLC-bar bounds. KEMAD/MTR never gate entry.", 10);
        Text(18, 1007, $"Signal ID {signal?.Identity.SignalId ?? "none"} · causal window {start:yyyy-MM-dd HH:mm}—{end:yyyy-MM-dd HH:mm:ss} UTC", 9);
        Text(18, 1026, "Series x-axis: native bar close; historical REST warmup is not point-in-time evidence. Signal/exit markers use saved availability.", 9);
        return root.ToString(SaveOptions.DisableFormatting);

        void DrawDonchian()
        {
            string[] colors = ["var(--c1,blue)", "var(--c2,orange)", "var(--c3,teal)", "var(--c5,brown)"];
            foreach (int period in ChannelPeriods)
            {
                int colorIndex = Array.IndexOf(ChannelPeriods, period);
                foreach (bool upper in new[] { false, true })
                {
                    StringBuilder path = new();
                    bool move = true;
                    foreach (DonchianChannelStep step in input.Local.DonchianTrace
                        .Where(item => item.AvailableAt.Value <= local.Cursor.AsOf.Value
                            && item.StableSequence <= local.Cursor.MaxStableSequence))
                    {
                        DonchianChannelEvidence? channel = step.Channels.FirstOrDefault(item => item.Period == period);
                        decimal? value = upper ? channel?.Upper : channel?.Lower;
                        if (value is null || !barTimes.TryGetValue(step.SourceEventId, out DateTimeOffset closedAt)
                            || closedAt < start)
                        {
                            move = true;
                            continue;
                        }
                        path.Append(CultureInfo.InvariantCulture,
                            $"{(move ? 'M' : 'L')}{X(closedAt):F2},{Y(value.Value):F2} ");
                        move = false;
                    }
                    if (path.Length > 0)
                        priceLayer.Add(new XElement(Svg + "path", new XAttribute("d", path.ToString()),
                            new XAttribute("fill", "none"), new XAttribute("stroke", colors[colorIndex]),
                            new XAttribute("stroke-width", period == 55 ? 1.8 : 0.8),
                            new XAttribute("stroke-dasharray", upper ? "none" : "4 3"),
                            new XAttribute("data-donchian-period", period),
                            new XAttribute("data-side", upper ? "upper" : "lower")));
                }
            }
        }

        void DrawStructure(MarketStructureEvidence evidence, bool isHigher)
        {
            string color = isHigher ? "var(--c5,brown)" : "var(--c3,teal)";
            int legendRow = isHigher ? 2 : 0;
            foreach (bool support in new[] { true, false })
            {
                StringBuilder levels = new();
                foreach (PriceContextStructureFrame frame in evidence.Timeline.Frames)
                {
                    if (!frame.CertainAfter || frame.Bar.CloseTime.Value < start) continue;
                    PriceContextStructuralLevel? level = support ? frame.SupportAfter : frame.ResistanceAfter;
                    if (level is null) continue;
                    levels.Append(CultureInfo.InvariantCulture,
                        $"{(levels.Length == 0 ? 'M' : 'L')}{X(frame.Bar.CloseTime.Value):F2},{Y(level.Anchor):F2} ");
                }
                if (levels.Length > 0)
                    priceLayer.Add(new XElement(Svg + "path", new XAttribute("d", levels.ToString()),
                        new XAttribute("fill", "none"), new XAttribute("stroke", color),
                        new XAttribute("stroke-width", isHigher ? 1.8 : 1),
                        new XAttribute("stroke-dasharray", support ? "3 3" : "7 4")));
            }
            foreach (StructuralZone zone in evidence.ActiveZones)
            {
                if (!zone.Active || zone.RoleAvailableAt.Value > end)
                    continue;
                priceLayer.Add(new XElement(Svg + "rect", A("x", X(zone.RoleAvailableAt.Value)),
                    A("y", Y(zone.Upper)), A("width", right - X(zone.RoleAvailableAt.Value)),
                    A("height", Math.Max(1d, Y(zone.Lower) - Y(zone.Upper))),
                    new XAttribute("fill", zone.Role == PriceContextLevelRole.Support
                        ? "var(--success,green)" : "var(--error,red)"),
                    new XAttribute("opacity", isHigher ? 0.10 : 0.06),
                    new XAttribute("data-timeframe", zone.Timeframe),
                    new XAttribute("data-level-id", zone.LevelId)));
                Text(770, 108 + legendRow++ * 13,
                    $"{(isHigher ? "HTF" : "Local")} {zone.Role} {zone.Anchor.ToString("G7", CultureInfo.InvariantCulture)}", 9);
            }
            foreach (StructuralSwing swing in evidence.Swings)
            {
                DateTimeOffset available = swing.Pivot.AvailabilityTime.Value;
                if (available < start || available > end)
                    continue;
                XElement marker = new(Svg + "circle", A("cx", X(available)),
                    A("cy", Y(swing.Pivot.Anchor)), A("r", isHigher ? 3.2 : 2),
                    new XAttribute("fill", isHigher ? "none" : color),
                    new XAttribute("stroke", color),
                    new XAttribute("data-confirmed-pivot", swing.Pivot.Kind.ToString()),
                    new XAttribute("data-available-at", available.ToString("O", CultureInfo.InvariantCulture)));
                marker.Add(new XElement(Svg + "title", $"{swing.Classification}; extreme {swing.Pivot.PivotBar.Bar.OpenTime.Value:O}; confirmed {available:O}"));
                priceLayer.Add(marker);
            }
            foreach (StructuralEvent item in evidence.Events.Where(item => item.AvailableAt.Value >= start
                && item.AvailableAt.Value <= end))
            {
                priceLayer.Add(new XElement(Svg + "path", new XAttribute("d",
                        FormattableString.Invariant($"M{X(item.AvailableAt.Value):F2},{Y(item.Price):F2} l4,-4 l4,4 l-4,4 z")),
                    new XAttribute("fill", item.Direction == Direction.Long
                        ? "var(--success,green)" : "var(--error,red)"),
                    new XAttribute("data-structure-event", item.Kind.ToString()),
                    new XElement(Svg + "title", $"{item.Kind} {item.Price}; available {item.AvailableAt.Value:O}")));
            }
        }

        void DrawHigherTimeframeClose()
        {
            StringBuilder path = new();
            bool move = true;
            foreach (PriceContextStructureFrame frame in higher.Frames)
            {
                DateTimeOffset available = frame.Bar.CloseTime.Value;
                if (available < start || available > end)
                    continue;
                path.Append(CultureInfo.InvariantCulture,
                    $"{(move ? 'M' : 'L')}{X(available):F2},{Y(frame.Bar.Close.Value):F2} ");
                move = false;
            }
            if (path.Length > 0)
                priceLayer.Add(new XElement(Svg + "path", new XAttribute("d", path.ToString()),
                    new XAttribute("fill", "none"), new XAttribute("stroke", "var(--c6,teal)"),
                    new XAttribute("stroke-width", 1.3), new XAttribute("stroke-dasharray", "7 4"),
                    new XAttribute("data-series", "causal-htf-close")));
        }

        void DrawFeatureSeries<T>(IReadOnlyList<T> values, Func<T, decimal?> selector,
            string color, double width)
        {
            StringBuilder path = new();
            bool move = true;
            for (int index = firstIndex; index < local.Frames.Count; index++)
            {
                T item = values[index];
                decimal? value = selector(item);
                if (value is null)
                {
                    move = true;
                    continue;
                }
                double x = X(local.Frames[index].Bar.CloseTime.Value);
                path.Append(CultureInfo.InvariantCulture,
                    $"{(move ? 'M' : 'L')}{x:F2},{Y(value.Value):F2} ");
                move = false;
            }
            if (path.Length > 0)
                priceLayer.Add(new XElement(Svg + "path", new XAttribute("d", path.ToString()),
                    new XAttribute("fill", "none"), new XAttribute("stroke", color),
                    new XAttribute("stroke-width", width),
                    new XAttribute("data-diagnostic-series", typeof(T).Name)));
        }

        void DrawCausalEvents()
        {
            foreach (SignalScenarioEvent item in input.Events.Where(item =>
                signal is not null && item.SignalId == signal.Identity.SignalId))
            {
                DateTimeOffset available = item.AvailabilityTime.Value;
                if (available < start || available > end)
                    continue;
                double x = X(available);
                Line(x, priceTop, x, priceBottom, "var(--warning,orange)", 0.65, "3 3");
                string label = item.Kind switch
                {
                    SignalScenarioEventKind.AlertCreated => "entry confirmed",
                    SignalScenarioEventKind.ExitScenarioUpdated => item.ExitScenario?.PolicyKey + " updated",
                    SignalScenarioEventKind.ExitScenarioCompleted => item.ExitScenario!.PolicyKey + " " + item.ExitScenario.State,
                    _ => item.Kind.ToString()
                };
                Text(Math.Clamp((int)x + 2, 65, 900), 106 + (int)(Math.Abs(item.StableSequence) % 4) * 13, label, 8);
            }
        }

        void PriceLine(decimal price, string label, string color)
        {
            double y = Y(price);
            Line(left, y, right, y, color, 1.4, "6 3");
            Text(770, y - 3, $"{label}: {price.ToString("G8", CultureInfo.InvariantCulture)}", 9);
        }

        void Panel(int top, int height, string label, IEnumerable<decimal?> domainValues,
            decimal?[][] series, string[] colors)
        {
            Text(62, top - 8, label, 11);
            decimal[] panelValues = domainValues.Where(static value => value.HasValue)
                .Select(static value => value!.Value).ToArray();
            if (panelValues.Length == 0)
            {
                Text(68, top + 28, "UNKNOWN — saved warmup insufficient", 9);
                return;
            }
            decimal low = panelValues.Min();
            decimal range = Math.Max(panelValues.Max() - low, 0.00000001m);
            Line(left, top, left, top + height, "currentColor", 0.45);
            Line(left, top + height, right, top + height, "currentColor", 0.45);
            for (int index = 0; index < series.Length; index++)
            {
                StringBuilder path = new();
                bool move = true;
                for (int pointIndex = 0; pointIndex < series[index].Length; pointIndex++)
                {
                    if (series[index][pointIndex] is not { } value)
                    {
                        move = true;
                        continue;
                    }
                    double x = left + (right - left) * pointIndex / Math.Max(1, frames.Length - 1);
                    double y = top + height - height * (double)((value - low) / range);
                    path.Append(CultureInfo.InvariantCulture,
                        $"{(move ? 'M' : 'L')}{x:F2},{y:F2} ");
                    move = false;
                }
                if (path.Length > 0)
                    root.Add(new XElement(Svg + "path", new XAttribute("d", path.ToString()),
                        new XAttribute("fill", "none"), new XAttribute("stroke", colors[index]),
                        new XAttribute("stroke-width", 1.35)));
            }
        }

        void Text(double x, double y, string value, double size = 10) =>
            root.Add(new XElement(Svg + "text", A("x", x), A("y", y), A("font-size", size), value));

        void Line(double x1, double y1, double x2, double y2, string color,
            double opacity = 1, string? dash = null) =>
            root.Add(ElementLine(x1, y1, x2, y2, color, opacity, dash));
    }

    private static XElement ElementLine(double x1, double y1, double x2, double y2,
        string color, double opacity, string? dash) =>
        new(Svg + "line", A("x1", x1), A("y1", y1), A("x2", x2), A("y2", y2),
            new XAttribute("stroke", color), new XAttribute("stroke-opacity", N(opacity)),
            new XAttribute("stroke-width", 1), dash is null ? null : new XAttribute("stroke-dasharray", dash));

}
