using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static class SignalOnlyJournalRenderer
{
    private static readonly string[] ConfigurationUnavailableReasons =
        ["public-configuration-unavailable"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static string RenderJson(string streamId, SignalJournalSnapshot snapshot) =>
        JsonSerializer.Serialize(CreateView(streamId, snapshot), JsonOptions);

    public static string RenderConsole(string streamId, SignalJournalSnapshot snapshot)
    {
        SignalOnlyJournalView view = CreateView(streamId, snapshot);
        StringBuilder output = new();
        output.AppendLine(CultureInfo.InvariantCulture,
            $"Committed signal journal: {streamId}");
        output.AppendLine(CultureInfo.InvariantCulture,
            $"Signals: {view.Signals.Length}; diagnostics: {view.Diagnostics.Length}; pending outputs: {view.PendingOutputCount}");

        if (view.ExperimentLabel is not null)
            output.AppendLine(view.ExperimentLabel);
        if (view.ExitScenarios.Length > 0)
        {
            output.AppendLine("EXPERIMENTAL — EDGE NOT CONFIRMED. Alternative exits share entries; returns must not be summed as independent trades.");
            foreach (SignalOnlyExitScenarioView exit in view.ExitScenarios)
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"EXIT {exit.Data.SignalId} {exit.Data.PolicyKey} {exit.State}; initialSL={exit.Data.InitialStop}; SL={exit.Data.CurrentStop}; gross%={exit.Data.GrossPriceReturnPercent}; modeled net Base/Elevated/Stress%={exit.Data.NetBasePercent}/{exit.Data.NetElevatedPercent}/{exit.Data.NetStressPercent}; reason={exit.Data.TerminalReason ?? exit.Data.OutcomeState}");
            foreach (SignalOnlyExitStatistics stats in view.ExitStatistics)
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"STATS {stats.Family}/{stats.Timeframe}/{stats.PolicyKey}: confirmed opportunities={stats.ConfirmedOpportunities}; active={stats.Active}; completed={stats.Completed}; modeled Base wins/losses={stats.Profitable}/{stats.Losing}; mean gross/Base/Elevated/Stress%={stats.MeanGrossPercent}/{stats.MeanNetBasePercent}/{stats.MeanNetElevatedPercent}/{stats.MeanNetStressPercent}; ambiguous={stats.Ambiguous}; unknown={stats.Unknown}; expired={stats.Expired}; rejected={stats.Rejected}; censored={stats.Censored}");
        }
        if (view.CurrentMarketState is { } market)
            output.AppendLine(CultureInfo.InvariantCulture,
                $"MARKET {market.SetupTimeframe}/{market.HigherTimeframe} at {market.Cursor.AsOf.Value:O}; structure={market.LocalDirection}/{market.HigherDirection}; regime={market.LocalRegime.Confirmed}/{market.HigherRegime.Confirmed}; regime reason={market.LocalRegime.UnknownReason}; saved charts={string.Join(", ", view.LatestCharts.Select(static chart => chart.FileName))}");
        foreach (SignalOnlyEntryStatistics entry in view.EntryStatistics)
        {
            output.AppendLine(CultureInfo.InvariantCulture,
                $"ENTRY {entry.Family}/{entry.Timeframe} recovery={entry.IsRecovery}: bars={entry.ClosedBars}; directional evaluations={entry.DirectionalEvaluations}; confirmed unique={entry.ConfirmedOpportunities}; no setup={entry.NoSetup}; awaiting confirmation={entry.Pending}; rejected={entry.Rejected}; unknown={entry.Unknown}; historical suppressed={entry.RecoverySuppressed}");
            foreach (var reason in entry.ReasonCounts.OrderByDescending(static item => item.Value).ThenBy(static item => item.Key, StringComparer.Ordinal))
                output.AppendLine(CultureInfo.InvariantCulture, $"  REASON {reason.Key}: {reason.Value}");
        }
        foreach (SignalOnlySignalCard card in view.Signals)
        {
            output.AppendLine(CultureInfo.InvariantCulture,
                $"{card.Direction} {card.Family} {card.SetupTimeframe} — {card.AssessmentState}; {card.ResearchStatus}; statistical validation: {card.StatisticalValidation}");
            output.AppendLine(CultureInfo.InvariantCulture, $"  SignalId: {card.SignalId}");
            output.AppendLine(CultureInfo.InvariantCulture,
                $"  RecordHash: {card.RecordHash}; evidence: {card.EvidenceState} ({card.EvidenceHash})");
            output.AppendLine(CultureInfo.InvariantCulture,
                $"  Interval: [{card.Interval.OpenTime}, {card.Interval.CloseTime}]");
            output.AppendLine(CultureInfo.InvariantCulture,
                $"  Decision cut: {card.DecisionCut.AsOf} / seq {card.DecisionCut.MaxStableSequence}");
            if (card.HigherTimeframeCut is { } higherTimeframeCut)
            {
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  HTF cut: {higherTimeframeCut.AsOf} / seq {higherTimeframeCut.MaxStableSequence}");
            }
            output.AppendLine(CultureInfo.InvariantCulture,
                $"  Scenario anchor: {card.ScenarioAnchor.EventId}; alert: {card.Scenario?.AlertEventId ?? "unknown"}; state: {card.Scenario?.State ?? "unknown"}");
            output.AppendLine(CultureInfo.InvariantCulture,
                $"  Scenario reference only: {card.ReferencePrice.Price} from {card.ReferencePrice.SourceId}/{card.ReferencePrice.EventId} at {card.ReferencePrice.ObservedAt}");
            if (card.PriceLevels.State == "Ready")
            {
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  Indicative SL: {card.PriceLevels.StopLoss}; TP1: {card.PriceLevels.TakeProfit1}; TP2: {card.PriceLevels.TakeProfit2}");
                output.AppendLine("  Levels are research estimates, not orders or guaranteed fills; exchange tick rounding is not applied.");
            }
            else
            {
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  SL/TP: unknown ({card.PriceLevels.UnknownReason})");
            }
            output.AppendLine(CultureInfo.InvariantCulture,
                $"  Quality reasons: {(card.QualityReasons.Length == 0 ? "none" : string.Join(", ", card.QualityReasons))}");
            if (card.MultiLane is { } lanes)
            {
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  Lane B: {lanes.LaneB}; Lane C: {lanes.LaneC}; policy: {lanes.AlgorithmVersion}");
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  Lane reasons: {string.Join(", ", lanes.Reasons)}");
            }
            if (card.MarketContext is { } context)
            {
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  UTC-session VWAP: {context.Vwap.Value?.ToString(CultureInfo.InvariantCulture) ?? context.Vwap.UnknownReason}; through {Iso(context.Vwap.WindowEnd)}");
                output.AppendLine(CultureInfo.InvariantCulture,
                    $"  Observed-trade POC bin: {context.Poc.Price?.ToString(CultureInfo.InvariantCulture) ?? context.Poc.UnknownReason}; bin size: {context.Poc.BinSize}; trades: {context.Poc.TradeCount}");
                if (context.LatestLiquidation is { } liquidation)
                {
                    output.AppendLine(CultureInfo.InvariantCulture,
                        $"  Sampled liquidation: {liquidation.Side} {liquidation.Quantity} @ {liquidation.Price}; event: {Iso(liquidation.EventTime)}; not complete market flow");
                }
                else
                {
                    output.AppendLine("  Sampled liquidations: none observed in the POC window; coverage is incomplete");
                }
            }
            output.AppendLine("  Output receipt: none; publishedAt: —");
        }

        foreach (SignalOnlyDiagnosticView diagnostic in view.Diagnostics)
        {
            output.AppendLine(CultureInfo.InvariantCulture,
                $"DIAGNOSTIC {diagnostic.Code} input={diagnostic.InputEventId}; reasons: {string.Join(", ", diagnostic.ReasonCodes)}");
            foreach (SignalOnlyEntryEvaluationView entry in diagnostic.EntryEvaluations ?? [])
                foreach (SignalEntryStage stage in entry.Stages)
                    output.AppendLine(CultureInfo.InvariantCulture,
                        $"  EVALUATION {entry.Family}/{entry.Direction} {entry.Status}; {stage.Stage}={stage.State}; {string.Join(", ", stage.ReasonCodes)}");
        }

        foreach (SignalOnlyScenarioEventView scenarioEvent in view.ScenarioEvents)
        {
            output.AppendLine(CultureInfo.InvariantCulture,
                $"SCENARIO {scenarioEvent.Kind} signal={scenarioEvent.SignalId}; related={scenarioEvent.RelatedSignalId ?? "none"}; alert={scenarioEvent.EpisodeAlertEventId ?? "none"}; event={scenarioEvent.EventId}");
        }

        return output.ToString();
    }

    public static string ConfigurationUnavailableDiagnosticJson() =>
        JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            kind = "diagnostic",
            code = "public-configuration-unavailable",
            configurationState = "UnknownConfiguration",
            reasonCodes = ConfigurationUnavailableReasons,
            signal = (object?)null,
            direction = (string?)null,
            outputReceipt = (object?)null,
            publishedAt = (string?)null
        }, JsonOptions);

    private static SignalOnlyJournalView CreateView(string streamId,
        SignalJournalSnapshot snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        ArgumentNullException.ThrowIfNull(snapshot);
        Dictionary<string, SignalScenarioEpisode> episodes =
            snapshot.ScenarioSnapshot is { } scenario
                ? scenario.Episodes.ToDictionary(
                    static episode => episode.Identity.SignalId,
                    StringComparer.Ordinal)
                : new Dictionary<string, SignalScenarioEpisode>(StringComparer.Ordinal);
        HashSet<string> experimentalSignals = snapshot.ScenarioSnapshot is { } experimentalState
            ? experimentalState.ExitScenarioStates.Select(static item => item.Data.SignalId)
                .ToHashSet(StringComparer.Ordinal) : new(StringComparer.Ordinal);
        SignalOnlySignalCard[] signals = snapshot.Signals
            .Select(item => CreateCard(item, episodes, experimentalSignals.Contains(item.Signal.Identity.SignalId)))
            .OrderBy(static card => card.DecisionAt, StringComparer.Ordinal)
            .ThenBy(static card => card.SignalId, StringComparer.Ordinal)
            .ToArray();
        SignalOnlyDiagnosticView[] diagnostics = snapshot.Diagnostics
            .Select(static item => new SignalOnlyDiagnosticView(item.DiagnosticId,
                item.Code, item.InputEventId, item.InputHash,
                item.ReasonCodes.ToArray(), item.BoberFeatures, item.BoberExitFeatures,
                item.SavedCharts?.ToArray(), item.EntryEvaluations?.Select(static entry => new SignalOnlyEntryEvaluationView(
                    entry.Family.ToString(), entry.Direction.ToString(), entry.Status, entry.SignalId,
                    entry.IsRecovery, entry.Stages.ToArray(), entry.DiagnosticContext)).ToArray()))
            .ToArray();
        SignalOnlyScenarioEventView[] scenarioEvents = snapshot.ScenarioEvents
            .Select(CreateScenarioEvent)
            .ToArray();
        SignalOnlyCheckpointView? checkpoint = snapshot.Checkpoint is { } current
            ? new SignalOnlyCheckpointView(current.InputSequence, current.InputEventId,
                current.InputHash, Iso(current.EventTime), Iso(current.AvailabilityTime),
                current.StableSequence, current.CommitHash, current.ScenarioSnapshotHash)
            : null;
        SignalExitScenarioData[] exits = snapshot.ScenarioSnapshot?.ExitScenarioStates
            .Select(static item => item.Data).ToArray() ?? [];
        Dictionary<string, SignalRecord> sources = snapshot.Signals.ToDictionary(
            static item => item.Signal.Identity.SignalId, static item => item.Signal,
            StringComparer.Ordinal);
        SignalOnlyExitStatistics[] statistics = exits.GroupBy(data => (
                sources[data.SignalId].Identity.Family,
                Timeframe: sources[data.SignalId].Identity.SetupTimeframe,
                data.PolicyKey, data.PolicyVersion))
            .OrderBy(static group => group.Key.Family).ThenBy(static group => group.Key.Timeframe,
                StringComparer.Ordinal).ThenBy(static group => group.Key.PolicyKey, StringComparer.Ordinal)
            .Select(group => new SignalOnlyExitStatistics(group.Key.Family.ToString(),
                group.Key.Timeframe, group.Key.PolicyKey, group.Key.PolicyVersion,
                group.Select(static data => data.SignalId).Distinct(StringComparer.Ordinal).Count(),
                snapshot.ScenarioSnapshot?.ProcessedInputs.Count(item =>
                    item.EventId.StartsWith("scenario-confirm:", StringComparison.Ordinal)
                    && item.EventId.Contains(":" + group.Key.Family + ":", StringComparison.Ordinal)) ?? 0,
                snapshot.Diagnostics.Where(item => item.InputEventId.StartsWith("scenario-confirm:", StringComparison.Ordinal)
                        && item.InputEventId.Contains(":" + group.Key.Family + ":", StringComparison.Ordinal)
                        && item.Code != "experimental-signal-entry")
                    .GroupBy(static item => item.Code, StringComparer.Ordinal)
                    .ToDictionary(static items => items.Key, static items => items.Count(), StringComparer.Ordinal),
                group.Count(static data => data.State == SignalExitScenarioState.Active),
                group.Count(static data => data.State is SignalExitScenarioState.Closed or SignalExitScenarioState.Expired),
                group.Count(static data => data.NetBasePercent > 0m),
                group.Count(static data => data.NetBasePercent < 0m),
                group.Count(static data => data.State == SignalExitScenarioState.Ambiguous),
                group.Count(static data => data.State == SignalExitScenarioState.Unknown),
                group.Count(static data => data.State == SignalExitScenarioState.Expired),
                group.Count(static data => data.State == SignalExitScenarioState.Rejected),
                group.Count(static data => data.State == SignalExitScenarioState.Active
                    && data.OutcomeState.Contains("Censored", StringComparison.Ordinal)),
                group.Average(static data => data.GrossPriceReturnPercent),
                group.Average(static data => data.NetBasePercent),
                group.Average(static data => data.NetElevatedPercent),
                group.Average(static data => data.NetStressPercent)))
            .ToArray();
        SignalJournalDiagnostic? latestMarket = snapshot.Diagnostics
            .LastOrDefault(static item => item.MarketState is not null);
        var entryRows = snapshot.Diagnostics.Where(static diagnostic => diagnostic.EntryEvaluations is not null)
            .SelectMany(static diagnostic => diagnostic.EntryEvaluations!.Select(entry => (diagnostic.InputEventId, Entry: entry))).ToArray();
        SignalOnlyEntryStatistics[] entryStatistics = entryRows.GroupBy(static item => (item.Entry.Family, item.Entry.IsRecovery))
            .OrderBy(static group => group.Key.Family).ThenBy(static group => group.Key.IsRecovery)
            .Select(group => new SignalOnlyEntryStatistics(group.Key.Family.ToString(),
                streamId[(streamId.LastIndexOf(':') + 1)..], group.Key.IsRecovery,
                group.Select(static item => item.InputEventId).Distinct(StringComparer.Ordinal).Count(), group.Count(),
                group.Where(static item => item.Entry.Status == "Confirmed").Select(static item => item.Entry.SignalId)
                    .Where(static id => id is not null).Distinct(StringComparer.Ordinal).Count(),
                group.Count(static item => item.Entry.Status == "NoSetup"),
                group.Count(static item => item.Entry.Status == "AwaitingReclaim"),
                group.Count(static item => item.Entry.Status == "Rejected"),
                group.Count(static item => item.Entry.Status is "Unknown" or "NotEvaluated"),
                group.Count(static item => item.Entry.Status == "RecoverySuppressed"),
                group.SelectMany(static item => item.Entry.Stages.Where(static stage => stage.State is "Failed" or "Unknown" or "Pending")
                    .SelectMany(static stage => stage.ReasonCodes.Select(reason => stage.Stage + ":" + reason)))
                    .GroupBy(static reason => reason, StringComparer.Ordinal)
                    .ToDictionary(static reasons => reasons.Key, static reasons => reasons.Count(), StringComparer.Ordinal)))
            .ToArray();
        return new SignalOnlyJournalView(1, streamId, checkpoint, signals,
            diagnostics, scenarioEvents, [], snapshot.Outbox.Count,
            exits.Select(static data => new SignalOnlyExitScenarioView(data.State.ToString(), data)).ToArray(),
            statistics, latestMarket?.MarketState, latestMarket?.SavedCharts?.ToArray() ?? [],
            snapshot.Diagnostics.GroupBy(static item => item.Code, StringComparer.Ordinal)
                .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal),
            latestMarket is null ? null : "EXPERIMENTAL — EDGE NOT CONFIRMED", entryStatistics);
    }

    private static SignalOnlySignalCard CreateCard(SignalJournalSignal item,
        IReadOnlyDictionary<string, SignalScenarioEpisode> episodes, bool experimental)
    {
        SignalRecord signal = item.Signal;
        SignalIdentity identity = signal.Identity;
        SignalProvenance provenance = item.Evidence.Provenance;
        SignalScenarioEpisode? episode = episodes.GetValueOrDefault(identity.SignalId);
        return new SignalOnlySignalCard(identity.SignalId, signal.RecordHash,
            item.Evidence.RecordHash, identity.InstrumentId.Value, identity.Venue,
            identity.Direction.ToString(), identity.Family.ToString(),
            identity.SetupTimeframe, identity.ProfileVersion,
            identity.FamilyAlgorithmVersion, signal.AssessmentState.ToString(),
            item.Evidence.State.ToString(), experimental ? "EXPERIMENTAL — EDGE NOT CONFIRMED" : "RESEARCH", "UNKNOWN",
            new SignalOnlyIntervalView(identity.SetupTimeframe,
                Iso(signal.BarInterval.OpenTime), Iso(signal.BarInterval.CloseTime)),
            Iso(signal.DecisionAt), CreateCut(provenance.DecisionCut),
            provenance.FormatVersion == SignalProvenance.SetupOnlyFormatVersion
                ? null : CreateCut(provenance.HigherTimeframeCut),
            new SignalOnlyScenarioAnchorView(identity.SetupEventId,
                FindAnchor(provenance, identity.SetupEventId)),
            new SignalOnlyReferenceView("scenario-reference-only",
                signal.ReferencePrice.SourceId, signal.ReferencePrice.SourceVersion,
                signal.ReferencePrice.EventId, Iso(signal.ReferencePrice.ObservedAt),
                signal.ReferencePrice.Price.Value),
            CreatePriceLevelsView(signal.PriceLevels, identity.Family),
            provenance.InputReferences.Select(CreateInputReference).ToArray(),
            item.Evidence.QualityReasons.ToArray(),
            episode is null ? null : CreateEpisode(episode), null, null,
            CreateMultiLaneView(item.Evidence.MultiLaneInput), item.Evidence.MarketContext);
    }

    private static SignalOnlyPriceLevelsView CreatePriceLevelsView(SignalPriceLevels? levels,
        SetupType family) =>
        levels is null
            ? new SignalOnlyPriceLevelsView("Unknown", null, null, null, null, null, null,
                null, family == SetupType.DonchianFlowBreakout
                    ? "channel-levels-in-evidence" : "not-recorded-for-legacy-signal")
            : new SignalOnlyPriceLevelsView(levels.State.ToString(), levels.FormulaVersion,
                levels.PolicyVersion, levels.AtrPeriodBars, levels.Atr, levels.StopLoss,
                levels.TakeProfit1, levels.TakeProfit2, levels.UnknownReason);

    private static SignalOnlyMultiLaneView? CreateMultiLaneView(SignalMultiLaneInput? input)
    {
        if (input is null)
        {
            return null;
        }
        SignalMultiLaneAssessment result = SignalMultiLaneResearchEvaluator.Evaluate(input);
        return new SignalOnlyMultiLaneView(input.Policy.AlgorithmVersion, Iso(input.DecisionAt),
            result.LaneB.ToString(), result.LaneC.ToString(), result.Reasons.ToArray());
    }

    private static SignalOnlyInputReferenceView FindAnchor(
        SignalProvenance provenance, string eventId)
    {
        SignalInputReference anchor = provenance.InputReferences.First(reference =>
            StringComparer.Ordinal.Equals(reference.EventId, eventId)
            && reference.Role == SignalInputRole.Setup);
        return CreateInputReference(anchor);
    }

    private static SignalOnlyInputReferenceView CreateInputReference(
        SignalInputReference reference) => new(reference.Role.ToString(),
        reference.Timeframe, reference.SourceId, reference.SourceVersion,
        reference.EventId, reference.PayloadHash, Iso(reference.EventTime),
        Iso(reference.AvailabilityTime), reference.StableSequence);

    private static SignalOnlyCausalCutView CreateCut(CausalEventCursor cut) =>
        new(Iso(cut.AsOf), cut.MaxStableSequence);

    private static SignalOnlyScenarioEpisodeView CreateEpisode(
        SignalScenarioEpisode episode) => new(episode.Identity.SignalId,
        episode.State.ToString(), episode.AlertEventId, Iso(episode.CreatedAt),
        Iso(episode.ExpiresAt), episode.TerminalAt is null ? null : Iso(episode.TerminalAt),
        episode.TerminalEventId);

    private static SignalOnlyScenarioEventView CreateScenarioEvent(
        SignalScenarioEvent scenarioEvent) => new(scenarioEvent.EventId,
        scenarioEvent.Kind.ToString(), scenarioEvent.SignalId,
        scenarioEvent.RelatedSignalId, scenarioEvent.EpisodeAlertEventId,
        scenarioEvent.RelatedEpisodeAlertEventId, scenarioEvent.CauseEventId,
        Iso(scenarioEvent.EventTime), Iso(scenarioEvent.AvailabilityTime),
        scenarioEvent.StableSequence,
        scenarioEvent.EffectiveAt is null ? null : Iso(scenarioEvent.EffectiveAt),
        scenarioEvent.ReasonCode);

    private static string Iso(UtcTimestamp timestamp) =>
        timestamp.Value.ToString("O", CultureInfo.InvariantCulture);
}

internal sealed record SignalOnlyJournalView(int FormatVersion, string StreamId,
    SignalOnlyCheckpointView? Checkpoint, SignalOnlySignalCard[] Signals,
    SignalOnlyDiagnosticView[] Diagnostics,
    SignalOnlyScenarioEventView[] ScenarioEvents,
    SignalOnlyDeliveryReceiptView[] OutputReceipts, int PendingOutputCount,
    SignalOnlyExitScenarioView[] ExitScenarios, SignalOnlyExitStatistics[] ExitStatistics,
    SignalJournalMarketState? CurrentMarketState, SignalJournalChartReference[] LatestCharts,
    IReadOnlyDictionary<string, int> DiagnosticCounts, string? ExperimentLabel,
    SignalOnlyEntryStatistics[] EntryStatistics);

internal sealed record SignalOnlyCheckpointView(long InputSequence,
    string InputEventId, string InputHash, string EventTime,
    string AvailabilityTime, long StableSequence, string CommitHash,
    string ScenarioSnapshotHash);

internal sealed record SignalOnlySignalCard(string SignalId, string RecordHash,
    string EvidenceHash, string Instrument, string Venue, string Direction,
    string Family, string SetupTimeframe, string ProfileVersion,
    string FamilyAlgorithmVersion, string AssessmentState, string EvidenceState,
    string ResearchStatus, string StatisticalValidation,
    SignalOnlyIntervalView Interval, string DecisionAt,
    SignalOnlyCausalCutView DecisionCut, SignalOnlyCausalCutView? HigherTimeframeCut,
    SignalOnlyScenarioAnchorView ScenarioAnchor,
    SignalOnlyReferenceView ReferencePrice,
    SignalOnlyPriceLevelsView PriceLevels,
    SignalOnlyInputReferenceView[] InputReferences, string[] QualityReasons,
    SignalOnlyScenarioEpisodeView? Scenario,
    SignalOnlyDeliveryReceiptView? OutputReceipt, string? PublishedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SignalOnlyMultiLaneView? MultiLane,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SignalMarketContext? MarketContext);

internal sealed record SignalOnlyMultiLaneView(string AlgorithmVersion, string DecisionAt,
    string LaneB, string LaneC, string[] Reasons);

internal sealed record SignalOnlyIntervalView(string Timeframe, string OpenTime,
    string CloseTime);

internal sealed record SignalOnlyCausalCutView(string AsOf, long MaxStableSequence);

internal sealed record SignalOnlyScenarioAnchorView(string EventId,
    SignalOnlyInputReferenceView CausalInput);

internal sealed record SignalOnlyReferenceView(string Kind, string SourceId,
    string SourceVersion, string EventId, string ObservedAt, decimal Price);

internal sealed record SignalOnlyPriceLevelsView(string State, string? FormulaVersion,
    string? PolicyVersion, int? AtrPeriodBars, decimal? Atr, decimal? StopLoss,
    decimal? TakeProfit1, decimal? TakeProfit2, string? UnknownReason);

internal sealed record SignalOnlyInputReferenceView(string Role, string Timeframe,
    string SourceId, string SourceVersion, string EventId, string PayloadHash,
    string EventTime, string AvailabilityTime, long StableSequence);


internal sealed record SignalOnlyScenarioEpisodeView(string SignalId, string State,
    string AlertEventId, string CreatedAt, string ExpiresAt, string? TerminalAt,
    string? TerminalEventId);

internal sealed record SignalOnlyDiagnosticView(string DiagnosticId, string Code,
    string InputEventId, string InputHash, string[] ReasonCodes,
    BoberResearchPoint? BoberFeatures, BoberExitResearchPoint? BoberExitFeatures,
    SignalJournalChartReference[]? SavedCharts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SignalOnlyEntryEvaluationView[]? EntryEvaluations);

internal sealed record SignalOnlyScenarioEventView(string EventId, string Kind,
    string SignalId, string? RelatedSignalId, string? EpisodeAlertEventId,
    string? RelatedEpisodeAlertEventId, string CauseEventId, string EventTime,
    string AvailabilityTime, long StableSequence, string? EffectiveAt,
    string? ReasonCode);

internal sealed record SignalOnlyDeliveryReceiptView(string ReceiptId,
    string SignalId, string SignalRecordHash, string Channel, string Status,
    string OccurredAt);

internal sealed record SignalOnlyExitScenarioView(string State, SignalExitScenarioData Data);

internal sealed record SignalOnlyExitStatistics(string Family, string Timeframe,
    string PolicyKey, string PolicyVersion, int ConfirmedOpportunities,
    int DetectedClosedBarCandidates, IReadOnlyDictionary<string, int> RejectionReasonCounts, int Active,
    int Completed, int Profitable, int Losing, int Ambiguous, int Unknown,
    int Expired, int Rejected, int Censored, decimal? MeanGrossPercent,
    decimal? MeanNetBasePercent, decimal? MeanNetElevatedPercent,
    decimal? MeanNetStressPercent);

internal sealed record SignalOnlyEntryEvaluationView(string Family, string Direction, string Status,
    string? SignalId, bool IsRecovery, SignalEntryStage[] Stages, SignalMultiLaneInput? DiagnosticContext);

internal sealed record SignalOnlyEntryStatistics(string Family, string Timeframe, bool IsRecovery,
    int ClosedBars, int DirectionalEvaluations, int ConfirmedOpportunities, int NoSetup, int Pending,
    int Rejected, int Unknown, int RecoverySuppressed, IReadOnlyDictionary<string, int> ReasonCounts);
