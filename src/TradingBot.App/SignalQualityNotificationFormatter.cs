using System.Globalization;
using TradingBot.Core;

namespace TradingBot.App;

public enum TradeNotificationKind { NewSignal, Execution, Management, PositionClosed }
public sealed record PositionNotification(TradeNotificationKind Kind, string Instrument,
    Direction Direction, string PositionId, string EventId, UtcTimestamp At, string ConfirmedFact);

public static class SignalQualityNotificationFormatter
{
    public static string Format(SignalQualityDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        SignalQualityDecisionMaterial data = decision.Evidence;
        if (data.State != TradePlanState.Ready || data.Plan.Economics is not { } economics)
            return $"Диагностика исследования — НЕ торговый сигнал\n{data.Baseline.Identity.InstrumentId.Value} / {data.Variant.Version}: {data.State}\n{data.ConfirmationReason}\n{string.Join(", ", data.Plan.Reasons)}\nАвтоматическое исполнение запрещено.";
        return string.Join('\n',
            $"НОВЫЙ СИГНАЛ · ИССЛЕДОВАНИЕ\n{data.Baseline.Identity.InstrumentId.Value} — {data.Baseline.Identity.Direction.ToString().ToUpperInvariant()}",
            $"Стратегия: {data.Baseline.Identity.Family} / {data.Variant.Version}",
            $"Setup TF: {data.Local.Timeline.Timeframe} · Context TF: {data.Higher.Timeline.Timeframe} · Режим: {data.LocalRegime.Confirmed} (shadow)",
            $"Entry: {Number(data.Plan.Entry)}\nStop Loss: {Number(data.Plan.StopLoss!.Value)}\nTake Profit: {Number(data.Plan.TakeProfit!.Value)}",
            $"Risk: {Number(economics.RiskDistancePercent)}% · Potential net return: {Number(economics.NetPotentialPercent)}% · Net R/R: {Number(economics.NetRiskReward)}",
            $"Расходы round-trip: {Number(economics.TargetRoundTripCostsPercent)}% (оценка; без плеча)",
            $"Причина: {data.ConfirmationReason}",
            $"Контекст: HTF {data.Higher.Direction}; {data.Plan.TargetLevel!.Timeframe} {data.Plan.TargetLevel.Role} {Number(data.Plan.TargetLevel.Anchor)}",
            $"Отмена: закрытие {data.Local.Timeline.Timeframe} {(data.Plan.Direction == Direction.Long ? "ниже" : "выше")} {Number(data.Plan.Direction == Direction.Long ? data.Plan.InvalidationLevel!.Lower : data.Plan.InvalidationLevel!.Upper)}",
            $"Подтверждение: {data.Baseline.DecisionAt.Value:yyyy-MM-dd HH:mm:ss} UTC",
            "Не ордер. Автоматическое исполнение запрещено.");
    }

    public static string FormatScenario(SignalScenarioEvent scenario, SignalQualityDecision decision)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(decision);
        if (scenario.SignalId != decision.Evidence.Baseline.Identity.SignalId
            || scenario.Kind is not (SignalScenarioEventKind.Canceled or SignalScenarioEventKind.Expired))
            throw new ArgumentException("A scenario notice requires the matching cancellation or expiry event.");
        string category = scenario.Kind == SignalScenarioEventKind.Canceled ? "СЦЕНАРИЙ ОТМЕНЁН" : "СРОК СЦЕНАРИЯ ИСТЁК";
        return $"{category}\n{decision.Evidence.Baseline.Identity.InstrumentId.Value} — {decision.Evidence.Baseline.Identity.Direction}\n{scenario.AvailabilityTime.Value:yyyy-MM-dd HH:mm:ss} UTC\nЭто не уведомление об исполнении или закрытии позиции.";
    }

    public static string FormatPosition(PositionNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (notification.Kind == TradeNotificationKind.NewSignal || !Enum.IsDefined(notification.Kind)
            || string.IsNullOrWhiteSpace(notification.PositionId) || string.IsNullOrWhiteSpace(notification.EventId)
            || string.IsNullOrWhiteSpace(notification.Instrument) || string.IsNullOrWhiteSpace(notification.ConfirmedFact))
            throw new ArgumentException("A position notice requires a confirmed lifecycle fact and correlation identifiers.");
        string category = notification.Kind switch
        {
            TradeNotificationKind.Execution => "ИСПОЛНЕНИЕ",
            TradeNotificationKind.Management => "СОПРОВОЖДЕНИЕ",
            TradeNotificationKind.PositionClosed => "ПОЗИЦИЯ ЗАКРЫТА",
            _ => throw new ArgumentOutOfRangeException(nameof(notification))
        };
        return $"{category}\n{notification.Instrument} — {notification.Direction.ToString().ToUpperInvariant()}\n{notification.ConfirmedFact}\nПозиция: {notification.PositionId}\n{notification.At.Value:yyyy-MM-dd HH:mm:ss} UTC";
    }

    private static string Number(decimal value) => value.ToString("0.########", CultureInfo.InvariantCulture);
}
