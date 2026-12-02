using System.Globalization;
using TradingBot.Core;

namespace TradingBot.App;

public enum TradeNotificationKind { NewSignal, Execution, Management, PositionClosed }
public sealed record PositionNotification(TradeNotificationKind Kind, string Instrument,
    Direction Direction, string PositionId, string EventId, UtcTimestamp At, string ConfirmedFact);

public static class SignalQualityNotificationFormatter
{
    public static string Format(SignalQualityDecision decision, SignalScenarioEpisode? episode = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        SignalQualityDecisionMaterial data = decision.Evidence;
        if (episode is not null && episode.Identity != data.Baseline.Identity)
            throw new ArgumentException("Notification expiry must bind the same signal.", nameof(episode));
        if (data.State != TradePlanState.Ready || data.Plan.Economics is not { } economics)
            return $"Диагностика исследования — НЕ торговый сигнал\n{data.Baseline.Identity.InstrumentId.Value} / {data.Variant.Version}: {data.State}\n{data.ConfirmationReason}\n{string.Join(", ", data.Plan.Reasons)}\nАвтоматическое исполнение запрещено.";
        return string.Join('\n',
            $"СИГНАЛ · RESEARCH · {data.Baseline.Identity.InstrumentId.Value} {data.Baseline.Identity.Direction.ToString().ToUpperInvariant()}",
            $"ID: {data.Baseline.Identity.SignalId}",
            $"{data.Baseline.Identity.Family} · {data.Local.Timeline.Timeframe}/{data.Higher.Timeline.Timeframe} · {data.LocalRegime.Confirmed} (shadow)",
            $"Reference entry: {Number(data.Plan.Entry)} (не гарантированный вход)",
            $"SL: {Number(data.Plan.StopLoss!.Value)} · TP: {Number(data.Plan.TakeProfit!.Value)}",
            $"Стоп: {Number(economics.RiskDistancePercent)}% · Цель: {Number(economics.GrossPotentialPercent)}%",
            $"Gross R/R: {Number(economics.GrossPotentialPercent / economics.RiskDistancePercent)} · Modeled net R/R: {Number(economics.NetRiskReward)}",
            $"Net potential: {Number(economics.NetPotentialPercent)}% · Расходы: {Number(economics.TargetRoundTripCostsPercent)}%",
            $"Причина: {data.ConfirmationReason}",
            $"Отмена: закрытие {(data.Plan.Direction == Direction.Long ? "ниже" : "выше")} {Number(data.Plan.Direction == Direction.Long ? data.Plan.InvalidationLevel!.Lower : data.Plan.InvalidationLevel!.Upper)}",
            $"UTC: {data.Baseline.DecisionAt.Value:yyyy-MM-dd HH:mm:ss} · До: {(episode is null ? "UNKNOWN" : episode.ExpiresAt.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}",
            "Не ордер. Фактическая прибыль неизвестна.");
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
