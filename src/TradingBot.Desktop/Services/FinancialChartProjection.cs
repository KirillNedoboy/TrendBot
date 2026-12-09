using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

public sealed record FinancialOverlay(string Id, string Layer, string Kind, long Start, long End,
    decimal Value, string Label, string Color, decimal? Lower = null, decimal? Upper = null);

/// <summary>Maps existing evidence to drawings. Prices and event classifications are never inferred by the renderer.</summary>
public static class FinancialChartProjection
{
    public static HistoryChartBar[] Bars(DesktopFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        Dictionary<string, SavedOverlayPoint> points = frame.Overlays.ToDictionary(p => p.EventId, StringComparer.Ordinal);
        return frame.Candles.Select(c => new HistoryChartBar(c.OpenAt.ToUnixTimeMilliseconds(), c.Open, c.High, c.Low,
            c.Close, c.Volume, FinancialIndicatorCatalog.Values(points.GetValueOrDefault(c.EventId)
                ?? new(c.EventId, c.ClosedAt, null, null, []), c.Volume),
            string.Create(CultureInfo.InvariantCulture, $"{c.OpenAt:yyyy-MM-dd HH:mm} → {c.ClosedAt:HH:mm} UTC · O {c.Open} H {c.High} L {c.Low} C {c.Close} V {c.Volume} · {c.EventId}"))).ToArray();
    }

    public static FinancialOverlay[] Overlays(DesktopFrame frame, string? signalId)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Candles.Count == 0 || frame.CapturedAt is not { } cut) return [];
        DateTimeOffset? visibleThrough = null;
        foreach (DesktopCandle candle in frame.Candles)
            if (candle.OpenAt <= cut && candle.ClosedAt <= cut && candle.AvailableAt <= cut
                && (visibleThrough is not { } current || candle.OpenAt > current))
                visibleThrough = candle.OpenAt;
        if (visibleThrough is not { } chartEnd) return [];
        List<FinancialOverlay> result = [];
        if (frame.View.CurrentMarketState is { } market)
        {
            Zones(result, market.LocalZones, "structure", frame.Candles[0].ClosedAt, cut, chartEnd);
            Zones(result, market.HigherZones, "htf", frame.Candles[0].ClosedAt, cut, chartEnd);
            if (market.Context is { } context && context.AsOf.Value <= cut)
            {
                Level("context-vwap", "context", context.Vwap.WindowStart.Value, context.Vwap.WindowEnd.Value, context.Vwap.Value, "VWAP · сохранённый context", "#91a9ce");
                Level("context-poc", "context", context.Poc.WindowStart.Value, context.Poc.WindowEnd.Value, context.Poc.Price, "POC · observed trades", "#e3b76d");
                if (context.LatestLiquidation is { } liquidation && liquidation.AvailabilityTime.Value <= cut)
                    Marker("liquidation-" + liquidation.EventId, "context", liquidation.AvailabilityTime.Value, liquidation.Price, "Наблюдаемая ликвидация · не полный поток", "#de7c87");
            }
        }
        if (signalId is not null && frame.View.Signals.FirstOrDefault(s => s.SignalId == signalId) is { } signal
            && Decision(signal) is { } decision && decision <= cut)
        {
            SignalScenarioEvent[] events = frame.Snapshot.ScenarioEvents.Where(e => e.SignalId == signalId
                    && e.EventTime.Value <= cut && e.AvailabilityTime.Value <= cut)
                .OrderBy(e => e.AvailabilityTime.Value).ThenBy(e => e.StableSequence).ToArray();
            SignalExitScenarioData[] snapshots = events.Where(e => e.ExitScenario is not null)
                .Select(e => e.ExitScenario!).ToArray();
            decimal? initialStop = snapshots.FirstOrDefault()?.InitialStop ?? signal.PriceLevels.StopLoss;
            string direction = signal.Direction.ToUpperInvariant();
            decimal entry = signal.ReferencePrice.Price;
            DateTimeOffset signalEnd = events.Where(e => e.Kind is SignalScenarioEventKind.Canceled or SignalScenarioEventKind.Expired)
                .Select(e => e.AvailabilityTime.Value).DefaultIfEmpty(cut).Max();
            Level("signal-entry", "signal", decision, signalEnd, entry, direction + " · Entry", "#91a9ce");
            Level("signal-initial-stop", "signal", decision, signalEnd, initialStop, "Initial SL", "#de7c87");
            Level("signal-tp1", "signal", decision, signalEnd, signal.PriceLevels.TakeProfit1, "TP1", "#63bc9a");
            Level("signal-tp2", "signal", decision, signalEnd, signal.PriceLevels.TakeProfit2, "TP2", "#63bc9a");
            Marker("signal-entry-marker", "signal", decision, entry, direction + " · Entry", "#91a9ce");
            decimal? target = signal.PriceLevels.TakeProfit1 ?? signal.PriceLevels.TakeProfit2;
            bool longSignal = signal.Direction.Equals("Long", StringComparison.OrdinalIgnoreCase);
            bool shortSignal = signal.Direction.Equals("Short", StringComparison.OrdinalIgnoreCase);
            if (initialStop is { } stop && (longSignal && stop < entry || shortSignal && stop > entry))
                Band("signal-risk-zone", decision, signalEnd, entry, stop, direction + " · risk", "#de7c87");
            if (target is { } takeProfit && (longSignal && takeProfit > entry || shortSignal && takeProfit < entry))
                Band("signal-reward-zone", decision, signalEnd, entry, takeProfit, direction + " · reward", "#63bc9a");
            foreach (SignalExitScenarioData scenario in snapshots.GroupBy(s => s.ScenarioId, StringComparer.Ordinal).Select(group => group.First()))
                if (scenario.Target is { } scenarioTarget)
                    Level("signal-target-" + scenario.ScenarioId, "signal", decision, signalEnd, scenarioTarget,
                        "TP · " + scenario.PolicyKey, "#63bc9a");
            foreach (SignalExitScenarioEventGroup group in ScenarioGroups(events, cut))
            {
                if (group.Value.CurrentStop is not { } currentStop) continue;
                Level("signal-current-stop-" + group.Value.ScenarioId + "-" + group.Sequence, "signal", group.At, group.End, currentStop,
                    "Current SL · " + group.Value.PolicyKey, "#de7c87");
            }
            Dictionary<string, DesktopCandle> candles = frame.Candles.Where(c => c.ClosedAt <= cut && c.AvailableAt <= cut)
                .ToDictionary(c => c.EventId, StringComparer.Ordinal);
            foreach (SignalScenarioEvent e in events.Where(e => e.Kind == SignalScenarioEventKind.ExitScenarioCompleted
                && e.ExitScenario is not null))
                if (candles.TryGetValue(e.ExitScenario!.SourceEventId, out DesktopCandle? source))
                    Marker("signal-exit-" + e.EventId, "signal", e.AvailabilityTime.Value, source.Close,
                        "Завершение · " + (e.ExitScenario.TerminalReason ?? e.ExitScenario.OutcomeState), "#e3b76d", "exit");
        }
        return result.ToArray();

        void Level(string id, string layer, DateTimeOffset start, DateTimeOffset end, decimal? value, string label, string color)
        {
            if (value is { } price && start <= end && start <= chartEnd)
                result.Add(new(id, layer, "line", start.ToUnixTimeMilliseconds(), (end > chartEnd ? chartEnd : end).ToUnixTimeMilliseconds(), price, label, color));
        }

        void Band(string id, DateTimeOffset start, DateTimeOffset end, decimal first, decimal second, string label, string color)
        {
            decimal lower = Math.Min(first, second), upper = Math.Max(first, second);
            if (start <= end && start <= chartEnd)
                result.Add(new(id, "signal", "zone", start.ToUnixTimeMilliseconds(), (end > chartEnd ? chartEnd : end).ToUnixTimeMilliseconds(),
                    (lower + upper) / 2m, label, color, lower, upper));
        }

        void Marker(string id, string layer, DateTimeOffset at, decimal price, string label, string color, string kind = "entry")
        {
            if (at <= chartEnd)
                result.Add(new(id, layer, kind, at.ToUnixTimeMilliseconds(), at.ToUnixTimeMilliseconds(), price, label, color));
        }
    }

    private sealed record SignalExitScenarioEventGroup(DateTimeOffset At, DateTimeOffset End, long Sequence, SignalExitScenarioData Value);

    private static List<SignalExitScenarioEventGroup> ScenarioGroups(IReadOnlyList<SignalScenarioEvent> events, DateTimeOffset cut)
    {
        List<SignalExitScenarioEventGroup> groups = [];
        foreach (IGrouping<string, SignalScenarioEvent> scenarioEvents in events.Where(e => e.ExitScenario is not null)
            .GroupBy(e => e.ExitScenario!.ScenarioId, StringComparer.Ordinal))
        {
            SignalScenarioEvent[] ordered = scenarioEvents.ToArray();
            DateTimeOffset terminalAt = ordered.Where(e => e.ExitScenario!.State != SignalExitScenarioState.Active)
                .Select(e => e.AvailabilityTime.Value).DefaultIfEmpty(cut).Min();
            for (int i = 0; i < ordered.Length; i++)
            {
                SignalScenarioEvent item = ordered[i];
                SignalExitScenarioData scenario = item.ExitScenario!;
                if (scenario.CurrentStop is not { } stop || stop == scenario.InitialStop) continue;
                bool changed = i == 0 || ordered[i - 1].ExitScenario?.CurrentStop != scenario.CurrentStop;
                if (!changed) continue;
                DateTimeOffset end = terminalAt;
                for (int next = i + 1; next < ordered.Length; next++)
                    if (ordered[next].ExitScenario?.CurrentStop != scenario.CurrentStop)
                    {
                        if (ordered[next].AvailabilityTime.Value < end) end = ordered[next].AvailabilityTime.Value;
                        break;
                    }
                groups.Add(new(item.AvailabilityTime.Value, end, item.StableSequence, scenario));
            }
        }
        return groups;
    }

    public static FinancialOverlay[] Structure(MarketStructureEvidence evidence, DateTimeOffset cut)
    {
        List<FinancialOverlay> result = [];
        DateTimeOffset first = evidence.Timeline.Frames.Count == 0 ? cut : evidence.Timeline.Frames[0].Bar.CloseTime.Value;
        Zones(result, evidence.ActiveZones, "structure", first, cut);
        foreach (StructuralSwing swing in evidence.Swings.Where(s => s.Pivot.EventTime.Value <= cut
            && s.Pivot.ConfirmationTime.Value <= cut && s.Pivot.AvailabilityTime.Value <= cut))
        {
            var pivot = swing.Pivot;
            result.Add(new("swing-" + pivot.PivotBar.Bar.EventId + "-" + pivot.Kind, "swings", "entry",
                pivot.AvailabilityTime.Value.ToUnixTimeMilliseconds(), pivot.AvailabilityTime.Value.ToUnixTimeMilliseconds(),
                pivot.Anchor, swing.Classification + " · экстремум " + pivot.PivotBar.CloseTime.Value.ToString("u", CultureInfo.InvariantCulture), "#91a9ce"));
        }
        foreach (StructuralEvent e in evidence.Events.Where(e => e.OccurredAt.Value <= cut && e.AvailableAt.Value <= cut))
            result.Add(new(e.EventId, "structureEvents", "entry", e.AvailableAt.Value.ToUnixTimeMilliseconds(), e.AvailableAt.Value.ToUnixTimeMilliseconds(),
                e.Price, e.Kind + " · " + e.Direction, "#e3b76d"));
        return result.ToArray();
    }

    private static void Zones(List<FinancialOverlay> result, IEnumerable<StructuralZone> zones, string layer, DateTimeOffset first,
        DateTimeOffset cut, DateTimeOffset? visualEnd = null)
    {
        DateTimeOffset end = visualEnd is { } visible && visible < cut ? visible : cut;
        foreach (StructuralZone zone in zones.Where(z => z.Active && z.ConfirmedAt.Value <= cut
            && z.AvailableAt.Value <= cut && z.RoleAvailableAt.Value <= cut))
        {
            DateTimeOffset start = zone.RoleAvailableAt.Value > first ? zone.RoleAvailableAt.Value : first;
            if (start > end) continue;
            result.Add(new(layer + "-" + zone.LevelId, layer, "line", start.ToUnixTimeMilliseconds(), end.ToUnixTimeMilliseconds(),
                zone.Anchor, layer + " · " + zone.Timeframe + " · " + zone.Role, layer == "htf" ? "#e3b76d" : "#91a9ce", zone.Lower, zone.Upper));
        }
    }

    private static DateTimeOffset? Decision(SignalOnlySignalCard signal) => DateTimeOffset.TryParse(signal.DecisionAt,
        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset decision) ? decision : null;
}
