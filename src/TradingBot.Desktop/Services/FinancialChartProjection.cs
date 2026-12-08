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
        List<FinancialOverlay> result = [];
        if (frame.View.CurrentMarketState is { } market)
        {
            Zones(result, market.LocalZones, "structure", frame.Candles[0].ClosedAt, cut);
            Zones(result, market.HigherZones, "htf", frame.Candles[0].ClosedAt, cut);
            if (market.Context is { } context && context.AsOf.Value <= cut)
            {
                Level("context-vwap", "context", context.Vwap.WindowStart.Value, context.Vwap.WindowEnd.Value, context.Vwap.Value, "VWAP · сохранённый context", "#91a9ce");
                Level("context-poc", "context", context.Poc.WindowStart.Value, context.Poc.WindowEnd.Value, context.Poc.Price, "POC · observed trades", "#e3b76d");
                if (context.LatestLiquidation is { } liquidation && liquidation.AvailabilityTime.Value <= cut)
                    Marker("liquidation-" + liquidation.EventId, "context", liquidation.AvailabilityTime.Value, liquidation.Price, "Наблюдаемая ликвидация · не полный поток", "#de7c87");
            }
        }
        SignalOnlySignalCard? selected = frame.View.Signals.FirstOrDefault(s => s.SignalId == signalId);
        if (selected is not null && Decision(selected) is { } decision && decision <= cut)
        {
            SignalExitScenarioData[] scenarios = frame.View.ExitScenarios.Where(e => e.Data.SignalId == signalId).Select(e => e.Data).ToArray();
            decimal? initialStop = scenarios.FirstOrDefault()?.InitialStop ?? selected.PriceLevels.StopLoss;
            Level("entry", "levels", decision, cut, selected.ReferencePrice.Price, "Entry · модельный reference", "#91a9ce");
            Level("initial-stop", "levels", decision, cut, initialStop, "Initial protective SL", "#de7c87");
            Level("tp1", "levels", decision, cut, selected.PriceLevels.TakeProfit1, "TP1 · модельный", "#63bc9a");
            Level("tp2", "levels", decision, cut, selected.PriceLevels.TakeProfit2, "TP2 · модельный", "#63bc9a");
            foreach (SignalExitScenarioData scenario in scenarios)
            {
                Level("target-" + scenario.ScenarioId, "levels", decision, cut, scenario.Target, scenario.PolicyKey + " target", "#63bc9a");
                if (scenario.CurrentStop != initialStop)
                    Level("stop-" + scenario.ScenarioId, "levels", scenario.UpdatedAt.Value, cut, scenario.CurrentStop, scenario.PolicyKey + " stop", "#de7c87");
            }
        }
        foreach (SignalOnlySignalCard signal in frame.View.Signals.Where(s => signalId is null || s.SignalId == signalId))
            if (Decision(signal) is { } at && at <= cut)
                Marker("entry-" + signal.SignalId, "events", at, signal.ReferencePrice.Price, "Вход · " + signal.SignalId, "#91a9ce");
        Dictionary<string, DesktopCandle> candles = frame.Candles.ToDictionary(c => c.EventId, StringComparer.Ordinal);
        foreach (SignalScenarioEvent e in frame.Snapshot.ScenarioEvents.Where(e => e.Kind == SignalScenarioEventKind.ExitScenarioCompleted
            && e.ExitScenario is not null && (signalId is null || e.SignalId == signalId) && e.AvailabilityTime.Value <= cut))
            if (candles.TryGetValue(e.ExitScenario!.SourceEventId, out DesktopCandle? source))
                result.Add(new("exit-" + e.EventId, "events", "exit", e.AvailabilityTime.Value.ToUnixTimeMilliseconds(),
                    e.AvailabilityTime.Value.ToUnixTimeMilliseconds(), source.Close, "Модельное завершение · " + e.ExitScenario.PolicyKey, "#e3b76d"));
        return result.ToArray();

        void Level(string id, string layer, DateTimeOffset start, DateTimeOffset end, decimal? value, string label, string color)
        {
            if (value is { } price && start <= end && start <= cut)
                result.Add(new(id, layer, "line", start.ToUnixTimeMilliseconds(), (end > cut ? cut : end).ToUnixTimeMilliseconds(), price, label, color));
        }
        void Marker(string id, string layer, DateTimeOffset at, decimal price, string label, string color) =>
            result.Add(new(id, layer, "entry", at.ToUnixTimeMilliseconds(), at.ToUnixTimeMilliseconds(), price, label, color));
    }

    public static FinancialOverlay[] Structure(MarketStructureEvidence evidence, DateTimeOffset cut)
    {
        List<FinancialOverlay> result = [];
        DateTimeOffset first = evidence.Timeline.Frames.Count == 0 ? cut : evidence.Timeline.Frames[0].Bar.CloseTime.Value;
        Zones(result, evidence.ActiveZones, "structure", first, cut);
        foreach (StructuralSwing swing in evidence.Swings.Where(s => s.Pivot.AvailabilityTime.Value <= cut))
        {
            var pivot = swing.Pivot;
            result.Add(new("swing-" + pivot.PivotBar.Bar.EventId + "-" + pivot.Kind, "swings", "entry",
                pivot.AvailabilityTime.Value.ToUnixTimeMilliseconds(), pivot.AvailabilityTime.Value.ToUnixTimeMilliseconds(),
                pivot.Anchor, swing.Classification + " · экстремум " + pivot.PivotBar.CloseTime.Value.ToString("u", CultureInfo.InvariantCulture), "#91a9ce"));
        }
        foreach (StructuralEvent e in evidence.Events.Where(e => e.AvailableAt.Value <= cut))
            result.Add(new(e.EventId, "structureEvents", "entry", e.AvailableAt.Value.ToUnixTimeMilliseconds(), e.AvailableAt.Value.ToUnixTimeMilliseconds(),
                e.Price, e.Kind + " · " + e.Direction, "#e3b76d"));
        return result.ToArray();
    }

    private static void Zones(List<FinancialOverlay> result, IEnumerable<StructuralZone> zones, string layer, DateTimeOffset first, DateTimeOffset cut)
    {
        foreach (StructuralZone zone in zones.Where(z => z.Active && z.AvailableAt.Value <= cut && z.RoleAvailableAt.Value <= cut))
        {
            DateTimeOffset start = zone.RoleAvailableAt.Value > first ? zone.RoleAvailableAt.Value : first;
            if (start > cut) continue;
            result.Add(new(layer + "-" + zone.LevelId, layer, "line", start.ToUnixTimeMilliseconds(), cut.ToUnixTimeMilliseconds(),
                zone.Anchor, layer + " · " + zone.Timeframe + " · " + zone.Role, layer == "htf" ? "#e3b76d" : "#91a9ce", zone.Lower, zone.Upper));
        }
    }

    private static DateTimeOffset? Decision(SignalOnlySignalCard signal) => DateTimeOffset.TryParse(signal.DecisionAt,
        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset decision) ? decision : null;
}
