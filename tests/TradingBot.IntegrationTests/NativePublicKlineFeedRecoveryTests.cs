using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Theory]
    [InlineData("30m", 30, false)]
    [InlineData("30m", 30, true)]
    [InlineData("1h", 60, false)]
    [InlineData("1h", 60, true)]
    public async Task CompositeExperimentalDonchianUsesHtfProvenanceAndDoesNotGateOnAuxiliaryOrBoberReadiness(
        string timeframe, int minutes, bool shortSide)
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync(timeframe, minutes, shortSide,
            composite: true, laneMode: "unknown");
        await fixture.AcceptAsync(145, 100m, shortSide ? 101m : 104m,
            shortSide ? 79m : 98m, shortSide ? 90m : 101m, 30m);
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        SignalJournalSignal signal = Assert.Single(snapshot.Signals);
        Assert.Equal(SignalProvenance.HtfDonchianFormatVersion, signal.Evidence.Provenance.FormatVersion);
        Assert.Contains(signal.Evidence.Provenance.InputReferences, item => item.Role == SignalInputRole.HigherTimeframe);
        signal.Signal.ValidateEvidence(signal.Evidence);
        Assert.Null(signal.Evidence.MultiLaneInput);
        Assert.Equal(timeframe == "30m" ? 3 : 5, snapshot.ScenarioSnapshot!.ExitScenarioStates.Count);
        Assert.All(snapshot.ScenarioSnapshot.ExitScenarioStates, item =>
        {
            Assert.Equal(SignalExitScenarioState.Active, item.Data.State);
            Assert.Equal(shortSide ? 102m : 98m, item.Data.InitialStop);
        });
        SignalEntryEvaluation attempt = Assert.Single(snapshot.Diagnostics.Single(item => item.Code == "entry-evaluation").EntryEvaluations!,
            item => item.Family == SetupType.DonchianFlowBreakout && item.Direction == (shortSide ? Direction.Short : Direction.Long));
        Assert.Equal("Confirmed", attempt.Status);
        Assert.Equal(signal.Signal.Identity.SignalId, attempt.SignalId);
        Assert.NotNull(attempt.DiagnosticContext);
        Assert.False(SignalMultiLaneResearchEvaluator.Evaluate(attempt.DiagnosticContext).IsAllowed);
        Assert.All(attempt.Stages, stage => Assert.Equal("Passed", stage.State));
        Assert.Null(snapshot.Diagnostics.Last(item => item.BoberExitFeatures is not null).BoberExitFeatures!.OriginalPivotUpper);
        Assert.Single(snapshot.Outbox, item => item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated);
        fixture.Restart();
        Assert.Equal(signal.Signal.RecordHash, Assert.Single(fixture.Journal.Read(fixture.StreamId).Signals).Signal.RecordHash);
    }

    [Fact]
    public async Task ExperimentalNoEntryAuditKeepsPerFamilyReasonsAndAllFiveStages()
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync("30m", 30, false,
            composite: true, enableFailedReclaim: true);
        await fixture.AcceptAsync(145, 100m, 102m, 98m, 101m, 10m);
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        SignalJournalDiagnostic audit = Assert.Single(snapshot.Diagnostics, item => item.Code == "entry-evaluation");
        Assert.Equal(4, audit.EntryEvaluations!.Count);
        Assert.All(audit.EntryEvaluations, attempt => Assert.Equal(
            ["readiness", "htf", "geometry", "confirmation", "qualification"], attempt.Stages.Select(static stage => stage.Stage)));
        Assert.All(audit.EntryEvaluations.Where(item => item.Family == SetupType.DonchianFlowBreakout), attempt =>
        {
            Assert.Equal("NoSetup", attempt.Status);
            Assert.Contains("volume-not-above-1.5x-20-bar-mean", attempt.Stages.Single(item => item.Stage == "confirmation").ReasonCodes);
            Assert.DoesNotContain(attempt.Stages.SelectMany(static stage => stage.ReasonCodes),
                reason => reason.Contains("configuration-poc-window", StringComparison.Ordinal));
        });
        Assert.All(audit.EntryEvaluations.Where(item => item.Family == SetupType.FailedBreakoutReclaim), attempt =>
        {
            Assert.Equal("Unknown", attempt.Status);
            Assert.Contains(attempt.Stages.Single(item => item.Stage == "confirmation").ReasonCodes,
                reason => reason is "confirmed-support-unavailable" or "confirmed-resistance-unavailable");
        });
        fixture.Restart();
        Assert.Equal(audit, fixture.Journal.Read(fixture.StreamId).Diagnostics.Single(item => item.Code == "entry-evaluation"));
        using JsonDocument json = JsonDocument.Parse(SignalOnlyJournalRenderer.RenderJson(fixture.StreamId, snapshot));
        Assert.Equal(2, json.RootElement.GetProperty("entryStatistics").GetArrayLength());
        Assert.Empty(snapshot.Signals);
    }

    [Fact]
    public async Task FailedBreakoutReclaimAuditReachesGeometryAndQualificationWithoutDonchianEntry()
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync("30m", 30, false,
            composite: true, laneMode: "confirmed", reclaimSeed: true, enableFailedReclaim: true);
        await fixture.AcceptAsync(145, 100m, 102m, 98m, 101m, 10m);
        await fixture.AcceptAsync(146, 100m, 101m, 94m, 95m, 15m);
        await fixture.AcceptAsync(147, 95m, 99m, 94.5m, 97m, 12m);
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        SignalEntryEvaluation attempt = snapshot.Diagnostics.Last(item => item.Code == "entry-evaluation").EntryEvaluations!
            .Single(item => item.Family == SetupType.FailedBreakoutReclaim && item.Direction == Direction.Long);
        Assert.Equal("Passed", attempt.Stages.Single(item => item.Stage == "confirmation").State);
        Assert.Contains("failed-breakout-reclaimed", attempt.Stages.Single(item => item.Stage == "confirmation").ReasonCodes);
        Assert.Equal("Passed", attempt.Stages.Single(item => item.Stage == "geometry").State);
        Assert.Equal("Passed", attempt.Stages.Single(item => item.Stage == "qualification").State);
        Assert.Equal(SetupType.FailedBreakoutReclaim, Assert.Single(snapshot.Signals).Signal.Identity.Family);
        Assert.Single(snapshot.ScenarioSnapshot!.ExitScenarioStates);
    }

    [Fact]
    public async Task ExperimentalLocal1hAuditTracksDonchianAndVolatilityCompressionExpansion()
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync("1h", 60, false, composite: true);
        await fixture.AcceptAsync(145, 100m, 102m, 98m, 101m, 10m);
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        SignalJournalDiagnostic audit = Assert.Single(snapshot.Diagnostics, item => item.Code == "entry-evaluation");
        Assert.Equal(4, audit.EntryEvaluations!.Count);
        Assert.All(audit.EntryEvaluations, attempt => Assert.Equal(
            ["readiness", "htf", "geometry", "confirmation", "qualification"],
            attempt.Stages.Select(static stage => stage.Stage)));
        Assert.All(audit.EntryEvaluations.Where(item => item.Family == SetupType.VolatilityCompressionExpansion), attempt =>
        {
            Assert.Equal("NoSetup", attempt.Status);
            SignalEntryStage confirmation = attempt.Stages.Single(item => item.Stage == "confirmation");
            Assert.Equal("Failed", confirmation.State);
            Assert.Contains("compression-not-new-minimum", confirmation.ReasonCodes);
        });
        string console = SignalOnlyJournalRenderer.RenderConsole(fixture.StreamId, snapshot);
        Assert.Contains("ENTRY DonchianFlowBreakout/1h", console, StringComparison.Ordinal);
        Assert.Contains("ENTRY VolatilityCompressionExpansion/1h", console, StringComparison.Ordinal);
        using JsonDocument json = JsonDocument.Parse(SignalOnlyJournalRenderer.RenderJson(fixture.StreamId, snapshot));
        Assert.Equal(2, json.RootElement.GetProperty("entryStatistics").GetArrayLength());
        fixture.Restart();
        Assert.Equal(audit, fixture.Journal.Read(fixture.StreamId).Diagnostics.Single(item => item.Code == "entry-evaluation"));
    }

    [Fact]
    public async Task VolatilityCompressionExpansion1hAuditReachesGeometryExitScenariosAndRestartWithoutDonchianEntry()
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync("1h", 60, false,
            composite: true, laneMode: "confirmed", compressionSeed: true);
        await fixture.AcceptAsync(145, 100m, 106m, 99.9m, 105m, 10m);
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        SignalEntryEvaluation attempt = snapshot.Diagnostics.Last(item => item.Code == "entry-evaluation").EntryEvaluations!
            .Single(item => item.Family == SetupType.VolatilityCompressionExpansion && item.Direction == Direction.Long);
        Assert.Equal("Confirmed", attempt.Status);
        Assert.Equal("Passed", attempt.Stages.Single(item => item.Stage == "confirmation").State);
        Assert.Contains("compression-expansion-breakout-confirmed", attempt.Stages.Single(item => item.Stage == "confirmation").ReasonCodes);
        Assert.Equal("Passed", attempt.Stages.Single(item => item.Stage == "geometry").State);
        Assert.Equal("Passed", attempt.Stages.Single(item => item.Stage == "qualification").State);
        SignalJournalSignal signal = Assert.Single(snapshot.Signals);
        Assert.Equal(SetupType.VolatilityCompressionExpansion, signal.Signal.Identity.Family);
        Assert.Equal(2, snapshot.ScenarioSnapshot!.ExitScenarioStates.Count);
        Assert.Contains(snapshot.ScenarioSnapshot.ExitScenarioStates, item => item.Data.PolicyKey == "fixed-target");
        Assert.Contains(snapshot.ScenarioSnapshot.ExitScenarioStates, item => item.Data.PolicyKey == "trailing21");
        fixture.Restart();
        Assert.Equal(signal.Signal.RecordHash, Assert.Single(fixture.Journal.Read(fixture.StreamId).Signals).Signal.RecordHash);
    }

    [Fact]
    public async Task MultiLaneBlockedVolatilityCompressionRetainsDiagnosticContextOnRejectedAttempt()
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync("1h", 60, false,
            composite: true, laneMode: "unknown", compressionSeed: true);
        await fixture.AcceptAsync(145, 100m, 106m, 99.9m, 105m, 10m);
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        Assert.Empty(snapshot.Signals);
        Assert.Contains(snapshot.Diagnostics, item => item.Code == "multi-lane-blocked");
        SignalEntryEvaluation attempt = snapshot.Diagnostics.Last(item => item.Code == "entry-evaluation").EntryEvaluations!
            .Single(item => item.Family == SetupType.VolatilityCompressionExpansion && item.Direction == Direction.Long);
        Assert.Equal("Rejected", attempt.Status);
        Assert.Equal("Failed", attempt.Stages.Single(item => item.Stage == "qualification").State);
        Assert.NotNull(attempt.DiagnosticContext);
    }

    [Theory]
    [InlineData("30m", 30)]
    [InlineData("1h", 60)]
    public async Task PendingSavedDonchianCandidateRecoversWithoutHistoricalEntryPublication(string timeframe, int minutes)
    {
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync(timeframe, minutes, false,
            composite: true, laneMode: "unknown");
        await fixture.Consumer.CaptureExperimentalMarketStateAsync(TestContext.Current.CancellationToken);
        fixture.PersistUnprocessed(145, 100m, 104m, 98m, 101m, 30m);
        fixture.Restart();
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        Assert.Empty(snapshot.Signals);
        Assert.Empty(snapshot.Outbox);
        SignalEntryEvaluation attempt = snapshot.Diagnostics.Single(item => item.Code == "entry-evaluation").EntryEvaluations!
            .Single(item => item.Family == SetupType.DonchianFlowBreakout && item.Direction == Direction.Long);
        Assert.True(attempt.IsRecovery);
        Assert.Equal("RecoverySuppressed", attempt.Status);
        Assert.NotNull(attempt.SignalId);
        Assert.Contains("historical-recovery-entry-not-published", attempt.Stages.Single(item => item.Stage == "qualification").ReasonCodes);
        string checkpoint = CoreJsonSerializer.Serialize(snapshot);
        fixture.Restart();
        Assert.Equal(checkpoint, CoreJsonSerializer.Serialize(fixture.Journal.Read(fixture.StreamId)));
    }

    [Fact]
    public async Task RestGapRecoveryAuditsEveryMissingCloseWithoutFutureBarsOrStaleAlerts()
    {
        RecoveryClock clock = new(HistoryStart.AddMinutes(145 * 30 + 29));
        using ExperimentalFixture fixture = await ExperimentalFixture.CreateAsync("30m", 30, false,
            composite: true, clock: clock);
        await fixture.Consumer.CaptureExperimentalMarketStateAsync(TestContext.Current.CancellationToken);
        fixture.AddRestCandle(145, 100m, 104m, 98m, 101m, 30m);
        fixture.AddRestCandle(146, 101m, 110m, 99m, 108m, 40m);
        fixture.AddRestContext(72);
        clock.Now = HistoryStart.AddMinutes(147 * 30 + 1);
        await fixture.Consumer.BackfillAsync(TestContext.Current.CancellationToken);
        SignalJournalSnapshot snapshot = fixture.Journal.Read(fixture.StreamId);
        SignalJournalDiagnostic[] audits = snapshot.Diagnostics.Where(item => item.Code == "entry-evaluation").ToArray();
        Assert.Equal(2, audits.Length);
        Assert.All(audits, audit => Assert.All(audit.EntryEvaluations!, row => Assert.True(row.IsRecovery)));
        Assert.Empty(snapshot.Signals);
        Assert.Empty(snapshot.Outbox);
        NativeBarInputLedgerReceipt first = fixture.Ledger.Read(fixture.StreamId).Receipts.Single(item => item.EventId == audits[0].InputEventId);
        NativePublicKlineEvaluation evaluation = fixture.Feed.ReplayHistoricalReceipt(first).Update.Evaluation!;
        Assert.All(evaluation.Input.SetupBars, bar => Assert.True(bar.CloseTime.Value <= evaluation.TriggerRevision.CoreBar.EventTime.Value));
        Assert.DoesNotContain(evaluation.Input.SetupBars, bar => bar.Bar.High.Value == 110m);
        Assert.True(fixture.Feed.HasCompleteHistoryNow());
        fixture.Restart();
        Assert.Equal(2, fixture.Journal.Read(fixture.StreamId).Diagnostics.Count(item => item.Code == "entry-evaluation"));
    }

    private sealed class RecoveryClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
