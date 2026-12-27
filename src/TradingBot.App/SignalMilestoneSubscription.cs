using System.Globalization;
using System.Text;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>Opt-in at session startup. Only a complete prospective live bar may create an outbox item.</summary>
internal sealed class SignalMilestoneSubscription
{
    internal const string EnvironmentKey = "TRADINGBOT_TELEGRAM_TARGET_LEVELS";
    internal static SignalMilestoneSubscription Current { get; } = Parse(Environment.GetEnvironmentVariable(EnvironmentKey), DateTimeOffset.UtcNow);
    private readonly int _mask;
    private readonly DateTimeOffset _enabledAt;
    private SignalMilestoneSubscription(int mask, DateTimeOffset enabledAt) => (_mask, _enabledAt) = (mask, enabledAt);

    internal static SignalMilestoneSubscription Parse(string? value, DateTimeOffset enabledAt)
    {
        int mask = 0;
        if (!string.IsNullOrWhiteSpace(value))
            foreach (string part in value.Split(',', StringSplitOptions.TrimEntries))
                mask |= part switch { "1" => 2, "2" => 4, "3" => 8, "5" => 32, _ => 0x100 };
        // Malformed configuration never enables a partial subscription.
        return new((mask & 0x100) == 0 ? mask : 0, enabledAt);
    }

    internal bool Contains(int level) => level is 1 or 2 or 3 or 5 && (_mask & (1 << level)) != 0;
    internal IReadOnlySet<string>? Admitted(IEnumerable<SignalScenarioEvent> events, ScreenerBar? bar)
    {
        return bar is null ? null : Admitted(events, bar.Bar.EventId, bar.Bar.OpenTime.Value, bar.CloseTime.Value);
    }

    internal IReadOnlySet<string>? Admitted(IEnumerable<SignalScenarioEvent> events, string sourceId,
        DateTimeOffset openTime, DateTimeOffset closeTime)
    {
        if (_mask == 0 || openTime < _enabledAt || closeTime <= openTime) return null;
        return events.Where(e => SignalMilestoneEvent.ReachedLevel(e) is int level && Contains(level) &&
            e.ExitScenario!.SourceEventId == sourceId && e.ExitScenario.ExitedAt!.Value ==
                (e.ExitScenario.TerminalReason == "fixed-target-intrabar" ? closeTime : openTime))
            .Select(e => e.EventId).ToHashSet(StringComparer.Ordinal);
    }
}

public sealed partial class TelegramOutboxDeliveryService
{
    internal SignalMilestoneSubscription Milestones { get; init; } =
        SignalMilestoneSubscription.Current;

    private bool BeginDelivery(SignalOutboxLease lease)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        var ev = lease.Item.ScenarioEvent;
        if (!SignalMilestoneEvent.IsModel(ev)) return _deliveryStore.BeginAttempt(lease, _policy, now);
        if (SignalMilestoneEvent.ReachedLevel(ev) is not int level || !Milestones.Contains(level))
        {
            _deliveryStore.SuppressUnsent(lease, _policy, now, "target-notification-disabled-or-ineligible");
            return false;
        }
        // One logical notification per SignalId and level, even if credentials change.
        var destination = SignalQualityArtifactIndex.Hash("signal-target-outbox-v1"u8.ToArray());
        var opportunity = SignalQualityArtifactIndex.Hash(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"signal-target-v1:{ev.SignalId}:{level}")));
        return _deliveryStore.BeginPublicationAttempt(lease, _policy, now, destination, opportunity);
    }

    private static string MilestoneCaption(SignalOutboxLease lease, int level)
    {
        var d = lease.Item.ScenarioEvent.ExitScenario!;
        return string.Create(CultureInfo.InvariantCulture,
            $"{lease.Signal.Identity.InstrumentId.Value} · {d.Direction} · +{level}% от модельного входа\nВход: {d.Entry:G29} · Цель: {d.Target:G29} · {d.ExitedAt!.Value:yyyy-MM-dd HH:mm} UTC\nМодельный уровень до издержек, не биржевая сделка.\nSignalId: {d.SignalId}");
    }
}
