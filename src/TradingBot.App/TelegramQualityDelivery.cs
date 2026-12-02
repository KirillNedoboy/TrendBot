using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public sealed partial class TelegramOutboxDeliveryService
{
    internal async Task<SignalOutboxDeliverySnapshot?> DispatchQualityNextAsync(string streamId,
        SignalQualityArtifactIndex artifacts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        cancellationToken.ThrowIfCancellationRequested();
        SignalOutboxLease? lease = _deliveryStore.ClaimNext(_signalJournal, streamId, _policy, _timeProvider.GetUtcNow());
        if (lease is null) return null;
        SignalQualityDecision? decision = artifacts.ReadReady(lease.Signal);
        if (decision is null) return Suppress("quality-plan-not-admitted");
        if (decision.Evidence.BaselineEvidence.RecordHash != lease.Evidence.RecordHash)
            throw new InvalidDataException("Publication evidence differs from its source journal.");
        SignalPublicationOpportunity opportunity = SignalPublicationOpportunity.Create(decision);
        string destination = SignalQualityArtifactIndex.DestinationFingerprint(_botToken, _chatId);
        string caption;
        byte[]? chart = null;
        if (lease.Item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated)
        {
            SignalScenarioProjectionSnapshot? snapshot = _signalJournal.ReadCurrentState(streamId).ScenarioSnapshot;
            SignalScenarioEpisode? episode = snapshot?.Episodes.FirstOrDefault(item => item.Identity.SignalId == lease.Signal.Identity.SignalId);
            if (episode is null || episode.State != SignalScenarioEpisodeState.Active
                || episode.AlertEventId != lease.Item.ScenarioEvent.EventId || episode.ExpiresAt.Value <= _timeProvider.GetUtcNow())
                return Suppress("scenario-no-longer-active");
            caption = SignalQualityNotificationFormatter.Format(decision, episode);
            if (caption.Length > 1024) return Suppress("quality-caption-exceeds-telegram-limit");
            chart = artifacts.ReadChart(decision);
        }
        else if (lease.Item.ScenarioEvent.Kind is SignalScenarioEventKind.Canceled or SignalScenarioEventKind.Expired)
        {
            if (!_deliveryStore.OwnsPublication(destination, opportunity.OpportunityId, streamId, lease.Signal.Identity.SignalId))
                return Suppress("scenario-was-not-published-by-this-source");
            caption = SignalQualityNotificationFormatter.FormatScenario(lease.Item.ScenarioEvent, decision);
        }
        else return Suppress("research-event-not-a-new-signal");
        artifacts.Bind(lease.Item.OutboxId, decision.ContentHash, caption, chart, destination);
        cancellationToken.ThrowIfCancellationRequested();
        bool begun = chart is null
            ? _deliveryStore.BeginAttempt(lease, _policy, _timeProvider.GetUtcNow())
            : _deliveryStore.BeginPublicationAttempt(lease, _policy, _timeProvider.GetUtcNow(), destination, opportunity.OpportunityId);
        if (!begun)
            return FindDelivery(lease.StreamId, lease.Item.OutboxId);
        TelegramSendResult result = chart is null
            ? await TelegramBotApiClient.SendMessageAsync(_httpClient, _botToken, _chatId, caption, cancellationToken).ConfigureAwait(false)
            : await TelegramBotApiClient.SendDocumentAsync(_httpClient, _botToken, _chatId, caption, chart,
                decision.DecisionId + ".svg", cancellationToken).ConfigureAwait(false);
        RecordResult(lease, result, _timeProvider.GetUtcNow());
        return FindDelivery(lease.StreamId, lease.Item.OutboxId);

        SignalOutboxDeliverySnapshot? Suppress(string reason)
        {
            _deliveryStore.SuppressUnsent(lease, _policy, _timeProvider.GetUtcNow(), reason);
            return FindDelivery(lease.StreamId, lease.Item.OutboxId);
        }
    }
}
