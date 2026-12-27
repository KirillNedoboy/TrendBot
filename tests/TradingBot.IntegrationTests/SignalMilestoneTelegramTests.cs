using System.Net;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class TelegramOutboxDeliveryTests
{
    [Theory]
    [InlineData("1,2,3,5", "Live", true, true)]
    [InlineData("1,2,3,5", "History", true, false)]
    [InlineData("1,2,3,5", "Recovery", true, false)]
    [InlineData("1,2,3,5", "Live", false, false)]
    [InlineData("", "Live", true, false)]
    [InlineData("2,3,5", "Live", true, false)]
    [InlineData("1,4", "Live", true, false)]
    public async Task TargetMilestoneRequiresProspectiveLiveOptInAndSurvivesRestart(
        string selected, string origin, bool afterActivation, bool expected)
    {
        using TemporaryDatabase journalDatabase = new("milestone-source");
        using TemporaryDatabase deliveryDatabase = new("milestone-sender");
        ScenarioFixture fixture = new(closedReference: true);
        using SqliteSignalJournalStore journal = CreateJournal(journalDatabase.Path, fixture);
        var subscription = SignalMilestoneSubscription.Parse(selected, At(afterActivation ? 15 : 17));
        var created = MilestoneCommit(fixture.FirstCommit, origin, false);
        var closed = MilestoneCommit(created, origin, true);
        var ev = Assert.Single(closed.NewScenarioEvents);
        Assert.True(journal.Append(created));
        var allowed = subscription.Admitted([ev], "bar-17", At(16), At(17));
        Assert.True(journal.Append(closed, allowed));
        Assert.False(journal.Append(closed, new HashSet<string> { ev.EventId })); // no retroactive enqueue
        Assert.Equal(expected ? 2 : 1, journal.Read(StreamId).Outbox.Count);
        Assert.Empty(subscription.Admitted([ev], "different-bar", At(16), At(17)) ?? new HashSet<string>());
        int calls = 0;
        using HttpClient fake = new(new DelegateHandler(async (request, token) =>
        {
            calls++;
            string body = await request.Content!.ReadAsStringAsync(token);
            Assert.Contains("+1%", System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("text").GetString());
            return JsonResponse(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":987}}""");
        }));
        var clock = new MutableTimeProvider(At(17));
        using (var delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path))
        {
            // Preexisting original signal alert; no HTTP request in its fixture.
            var baseAlert = Assert.IsType<SignalOutboxLease>(delivery.ClaimNext(journal, StreamId, CreatePolicy(), At(17)));
            Assert.True(delivery.BeginAttempt(baseAlert, CreatePolicy(), At(17)));
            delivery.RecordAcknowledgement(baseAlert, CreatePolicy(), At(17), "base-receipt");
            var sender = new TelegramOutboxDeliveryService(journal, delivery, fake, CreatePolicy(), TestBotToken, TestChatId, clock)
            { Milestones = subscription };
            var sent = await sender.DispatchTimeframesAsync([StreamId], TimeSpan.Zero, CancellationToken.None);
            if (expected) Assert.Equal(SignalOutboxDeliveryStatus.Acknowledged, Assert.Single(sent).Status);
            else Assert.Empty(sent);
        }
        using var reopened = SqliteSignalOutboxDeliveryStore.Open(deliveryDatabase.Path);
        var restarted = new TelegramOutboxDeliveryService(journal, reopened, fake, CreatePolicy(), TestBotToken, TestChatId, clock)
        { Milestones = subscription };
        Assert.Null(await restarted.DispatchNextAsync(StreamId, TestContext.Current.CancellationToken));
        Assert.Equal(expected ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(1, Direction.Long)]
    [InlineData(2, Direction.Short)]
    [InlineData(3, Direction.Long)]
    [InlineData(5, Direction.Short)]
    public void MilestoneLevelsUseModeledDirectionAndIgnoreAmbiguity(int level, Direction direction)
    {
        var fixture = new ScenarioFixture(closedReference: true, direction: direction);
        var creation = MilestoneCommit(fixture.FirstCommit, "Live", false, level, direction);
        var hit = MilestoneCommit(creation, "Live", true, level, direction);
        var config = SignalMilestoneSubscription.Parse("1,2,3,5", At(15));
        var ev = Assert.Single(hit.NewScenarioEvents);
        Assert.Equal(level, SignalMilestoneEvent.ReachedLevel(ev));
        Assert.Contains(ev.EventId, config.Admitted([ev], "bar-17", At(16), At(17))!);
        Assert.Null(SignalMilestoneEvent.ReachedLevel(Assert.Single(creation.NewScenarioEvents)));
        var ambiguous = MilestoneCommit(creation, "Live", true, level, direction, true);
        Assert.Null(SignalMilestoneEvent.ReachedLevel(Assert.Single(ambiguous.NewScenarioEvents)));
        var recovered = MilestoneCommit(creation, "Live", true, level, direction, recoverySeen: true);
        Assert.Null(SignalMilestoneEvent.ReachedLevel(Assert.Single(recovered.NewScenarioEvents)));
    }

    private static SignalJournalCommit MilestoneCommit(SignalJournalCommit previous, string origin, bool closed,
        int level = 1, Direction direction = Direction.Long, bool ambiguous = false, bool recoverySeen = false)
    {
        var prior = previous.ScenarioSnapshot;
        var episode = Assert.Single(prior.Episodes);
        string signalId = episode.Identity.SignalId;
        string key = $"fixed-tp-{level}pct";
        const string version = SignalMilestoneEvent.ModelVersion;
        decimal target = direction == Direction.Long ? 100m + level : 100m - level;
        decimal stop = direction == Direction.Long ? 96m : 104m;
        int m = closed ? 17 : 16;
        UtcTimestamp now = UtcAt(m);
        long sequence = previous.StableSequence + 1;
        string bar = $"bar-{m}";
        var input = SignalScenarioInput.Observe(StreamId, $"experimental-state:{bar}", now, now, sequence);
        var projected = new SignalScenarioProjectionEngine(prior.Policies).Apply(prior, input).NextSnapshot;
        var data = new SignalExitScenarioData(SignalExitScenarioData.ComputeScenarioId(signalId, key, version),
            signalId, key, version, direction, ambiguous ? SignalExitScenarioState.Ambiguous : closed ? SignalExitScenarioState.Closed : SignalExitScenarioState.Active,
            UtcAt(16), now, now, sequence, bar, stop, stop, target, 100m, UtcAt(16), closed ? now : null,
            closed && !ambiguous ? level : null, null, null, null, null, null, null, closed ? "Closed" : "Active",
            ambiguous ? "intrabar-order-unknown" : closed ? "fixed-target-intrabar" : null, exitPrice: closed && !ambiguous ? target : null, modelTickSize: 0.1m,
            reachedPercent: new ImmutableValueList<int>(closed && !ambiguous ? [level] : []), filledExitOrigin: origin, filledExitRecoveryObserved: recoverySeen ? true : null);
        var ev = SignalScenarioEvent.CreateExitScenarioEvent(closed ? SignalScenarioEventKind.ExitScenarioCompleted :
            SignalScenarioEventKind.ExitScenarioCreated, episode.AlertEventId, input, data, prior.Policies);
        var snapshot = new SignalScenarioProjectionSnapshot(projected.FormatVersion, projected.ProjectionVersion,
            projected.Policies, projected.ProcessedCursor, projected.ProcessedAvailabilityTime, projected.ProcessedInputs,
            projected.Episodes, new ImmutableValueList<SignalScenarioEvent>(projected.Events.Append(ev)),
            new ImmutableValueList<SignalExitScenarioSnapshot>([new SignalExitScenarioSnapshot(data, ev.EventId)]));
        return new SignalJournalCommit(StreamId, previous.InputSequence, previous.InputSequence + 1,
            input.EventId, new string('f', 64), now, now, sequence, input.InputHash, snapshot, [ev]);
    }
}
