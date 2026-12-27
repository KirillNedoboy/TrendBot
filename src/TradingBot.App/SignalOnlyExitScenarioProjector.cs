using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>Experimental exit scenarios share a confirmed signal and initial stop, but never share lifecycle state.</summary>
internal static class SignalOnlyExitScenarioProjector
{
    public const string Version = "trendbot-bober-native-exit-set-v1";

    private static readonly SignalValidationCost BaseCost = new(
        "base-hypothetical-no-payment", 4m, 4m, 1m, 1m, 0m);
    private static readonly SignalValidationCost ElevatedCost = new(
        "elevated-hypothetical-no-payment", 6m, 6m, 2m, 3m, 0m);
    private static readonly SignalValidationCost StressCost = new(
        "stress-hypothetical-no-payment", 10m, 10m, 5m, 10m, 0m);

    private sealed record ExitPolicy(string Key, string Version,
        ResearchHoldingExit Exit, bool UsesBoberReversal);

    public static bool TryReadGeometry(SignalRecord signal,
        SignalEvidenceRecord evidence, out decimal stop, out decimal? target)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(evidence);
        decimal? foundStop;
        decimal? foundTarget;
        if (signal.Identity.Family == SetupType.DonchianFlowBreakout)
        {
            foundStop = ReadEvidenceLevel(evidence, "model-stop:");
            foundTarget = ReadEvidenceLevel(evidence, "model-target:");
        }
        else if (signal.Identity.Family is SetupType.FailedBreakoutReclaim
            or SetupType.VolatilityCompressionExpansion)
        {
            foundStop = signal.PriceLevels?.StopLoss;
            foundTarget = signal.PriceLevels?.TakeProfit2;
        }
        else
        {
            stop = 0m;
            target = null;
            return false;
        }

        if (foundStop is not { } parsedStop || parsedStop <= 0m
            || (signal.Identity.Direction == Direction.Long
                ? parsedStop >= signal.ReferencePrice.Price.Value
                : parsedStop <= signal.ReferencePrice.Price.Value))
        {
            stop = 0m;
            target = null;
            return false;
        }

        bool targetIsValid = foundTarget is { } parsedTarget && parsedTarget > 0m
            && (signal.Identity.Direction == Direction.Long
                ? parsedTarget > signal.ReferencePrice.Price.Value
                : parsedTarget < signal.ReferencePrice.Price.Value);
        stop = parsedStop;
        target = targetIsValid ? foundTarget : null;
        return true;
    }

    public static SignalScenarioProjectionSnapshot AddCreated(
        SignalScenarioProjectionSnapshot snapshot, SignalScenarioInput input,
        SignalRecord signal, decimal initialStop, decimal? fixedTarget,
        SignalScenarioPolicySet policies, out SignalScenarioEvent[] createdEvents,
        bool includeFilledAlternatives = false, decimal? modelTick = null, string? origin = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(policies);
        SignalScenarioEpisode? episode = snapshot.Episodes.FirstOrDefault(item =>
            item.Identity.SignalId == signal.Identity.SignalId);
        ExitPolicy[] exitPolicies = PoliciesFor(signal);
        if (episode is null || exitPolicies.Length == 0)
        {
            createdEvents = [];
            return snapshot;
        }

        List<SignalExitScenarioSnapshot> states = snapshot.ExitScenarioStates.ToList();
        List<SignalScenarioEvent> events = [];
        if (includeFilledAlternatives)
            exitPolicies = [.. exitPolicies, .. FilledSignalExitModels.Keys.Select(key =>
                new ExitPolicy(key, FilledSignalExitModels.Version, ResearchHoldingExit.FixedTarget, false))];
        foreach (ExitPolicy policy in exitPolicies)
        {
            string scenarioId = SignalExitScenarioData.ComputeScenarioId(
                signal.Identity.SignalId, policy.Key, policy.Version);
            if (states.Any(item => item.Data.ScenarioId == scenarioId))
                throw new InvalidDataException("An exit scenario was already created for this signal policy.");
            SignalExitScenarioData data = new(scenarioId, signal.Identity.SignalId,
                policy.Key, policy.Version, signal.Identity.Direction,
                SignalExitScenarioState.Active, input.EventTime, input.EventTime,
                input.AvailabilityTime, input.StableSequence,
                signal.ReferencePrice.EventId, initialStop, initialStop,
                policy.Version != FilledSignalExitModels.Version && policy.Exit == ResearchHoldingExit.FixedTarget ? fixedTarget : null,
                entry: null, enteredAt: null, exitedAt: null,
                grossPriceReturnPercent: null, netBasePercent: null,
                netElevatedPercent: null, netStressPercent: null,
                maximumAdversePercent: null, maximumFavorablePercent: null,
                durationHours: null, outcomeState: "Active:AwaitingNextNativeOpen",
                terminalReason: null, modelTickSize: policy.Version == FilledSignalExitModels.Version ? modelTick : null,
                filledExitOrigin: policy.Version == FilledSignalExitModels.Version ? origin : null);
            SignalScenarioEvent created = SignalScenarioEvent.CreateExitScenarioEvent(
                SignalScenarioEventKind.ExitScenarioCreated, episode.AlertEventId,
                input, data, policies);
            events.Add(created);
            states.Add(new SignalExitScenarioSnapshot(data, created.EventId));
        }

        createdEvents = [.. events];
        return Copy(snapshot, states, snapshot.Events.Concat(events));
    }

    public static (SignalScenarioProjectionSnapshot Snapshot,
        SignalScenarioEvent[] Events) Advance(
        SignalScenarioProjectionEngine engine, SignalScenarioProjectionSnapshot snapshot,
        SignalScenarioInput input, SignalScenarioPolicySet policies,
        IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<BoberExitResearchPoint> exitFeatures,
        IReadOnlyDictionary<string, SignalJournalSignal> signals, Action<string>? onSignal = null, bool isRecovery = false)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(exitFeatures);
        ArgumentNullException.ThrowIfNull(signals);

        SignalScenarioProjectionTransition projection = engine.Apply(snapshot, input);
        if (projection.Status is SignalScenarioTransitionStatus.Late
            or SignalScenarioTransitionStatus.UnknownPolicy
            or SignalScenarioTransitionStatus.IdentityConflict)
            throw new InvalidOperationException("Experimental exit input was not accepted by the scenario projection.");
        if (projection.Status == SignalScenarioTransitionStatus.Duplicate)
            return (snapshot, []);

        SignalScenarioProjectionSnapshot next = projection.NextSnapshot;
        List<SignalExitScenarioSnapshot> states = next.ExitScenarioStates.ToList();
        List<SignalScenarioEvent> emitted = [.. projection.EmittedEvents];
        if (bars.Count != exitFeatures.Count)
            throw new InvalidDataException("Experimental Bober exit features must match the causal native path.");
        for (int index = 0; index < bars.Count; index++)
        {
            if (bars[index].Bar.EventId != exitFeatures[index].SourceEventId
                || bars[index].ClosedValueAvailableAt != exitFeatures[index].AvailableAt
                || bars[index].StableSequence != exitFeatures[index].StableSequence)
                throw new InvalidDataException("Foreign or future Bober exit evidence cannot advance a scenario.");
        }
        if (bars.Count == 0)
            return (next, [.. emitted]);

        for (int index = 0; index < states.Count; index++)
        {
            SignalExitScenarioSnapshot checkpoint = states[index];
            SignalExitScenarioData before = checkpoint.Data;
            if (before.State != SignalExitScenarioState.Active
                || !signals.TryGetValue(before.SignalId, out SignalJournalSignal? source))
                continue;
            SignalRecord signal = source.Signal;
            if (bars[^1].CloseTime.Value <= before.CreatedAt.Value
                || StringComparer.Ordinal.Equals(before.SourceEventId, bars[^1].Bar.EventId))
                continue;
            onSignal?.Invoke(before.SignalId);

            SignalExitScenarioData after;
            if (before.PolicyVersion == FilledSignalExitModels.Version)
                after = ObserveFilled(before, signal, input, bars, isRecovery);
            else
            {
                ExitPolicy policy = PoliciesFor(signal).SingleOrDefault(item =>
                    item.Key == before.PolicyKey && item.Version == before.PolicyVersion)
                    ?? throw new InvalidDataException("A persisted exit scenario has no registered policy.");
                UtcTimestamp confirmedAt = signal.BarInterval.CloseTime;
                TimeSpan maximumHold = signal.Identity.SetupTimeframe == "30m"
                    ? TimeSpan.FromHours(48) : TimeSpan.FromHours(96);
                ResearchHoldingPolicy holding = new(policy.Version, policy.Exit,
                    maximumHold, 0.5m, null);
                ResearchHoldingOutcome outcome;
                if (policy.UsesBoberReversal)
                {
                    ResearchReversal? reversal = FindBoberReversal(before, signal,
                        bars, exitFeatures);
                    outcome = SignalHoldingOutcomeObserver.ObserveCausalReversal(
                        signal.Identity.Direction, confirmedAt, before.InitialStop!.Value,
                        bars, holding, reversal);
                }
                else
                {
                    ResearchHoldingTrace trace = SignalHoldingOutcomeObserver.ObserveWithTrace(
                        signal.Identity.Direction, confirmedAt, before.InitialStop!.Value,
                        before.Target, bars, holding);
                    outcome = trace.Outcome;
                }

                after = FromOutcome(before, outcome, input,
                    bars[^1].Bar.EventId);
            }
            bool stopChanged = before.CurrentStop != after.CurrentStop;
            bool entryChanged = before.Entry != after.Entry;
            bool terminal = after.State != SignalExitScenarioState.Active;
            string? changeReason = terminal ? null : stopChanged
                ? "trailing21-prior-channel-stop-step"
                : entryChanged ? "reference-entry-next-native-open" : null;
            string lastEventId = checkpoint.LastEventId;
            if (terminal || changeReason is not null)
            {
                SignalScenarioEpisode episode = next.Episodes.Single(item =>
                    item.Identity.SignalId == before.SignalId);
                SignalScenarioEvent update = SignalScenarioEvent.CreateExitScenarioEvent(
                    terminal ? SignalScenarioEventKind.ExitScenarioCompleted
                        : SignalScenarioEventKind.ExitScenarioUpdated,
                    episode.AlertEventId, input, after, policies, changeReason);
                emitted.Add(update);
                lastEventId = update.EventId;
            }
            states[index] = new SignalExitScenarioSnapshot(after, lastEventId);
        }

        SignalScenarioProjectionSnapshot result = Copy(next, states,
            next.Events.Concat(emitted.Skip(projection.EmittedEvents.Count)));
        return (result, [.. emitted]);
    }

    private static SignalExitScenarioData ObserveFilled(SignalExitScenarioData before, SignalRecord signal,
        SignalScenarioInput input, IReadOnlyList<ScreenerBar> bars, bool isRecovery)
    {
        var confirmed = signal.BarInterval.CloseTime;
        var first = bars.FirstOrDefault(b => b.Bar.OpenTime.Value >= confirmed.Value);
        // Legacy confirmed hourly/half-hour signals share the strict immediate next open;
        // never use the candidate's reference price or a later available substitute.
        if (first is null || first.Bar.OpenTime.Value != confirmed.Value)
        {
            var missing = new ResearchHoldingOutcome(before.PolicyVersion, ResearchHoldingState.MissingPath,
                before.EnteredAt, null, before.Entry, before.InitialStop, null, null,
                before.MaximumAdversePercent, before.MaximumFavorablePercent, null, "immediate-next-open-missing");
            return FromOutcome(before, missing, input, bars[^1].Bar.EventId, isRecovery: isRecovery);
        }
        var result = FilledSignalExitModels.Observe(before.PolicyKey, before.Direction,
            first.Bar.Open.Value, first.Bar.OpenTime, before.InitialStop!.Value, before.ModelTickSize,
            bars, input.AvailabilityTime);
        // A rejected policy (including a gap across the initial stop) is never a filled position.
        return FromOutcome(before, result.Holding, input, bars[^1].Bar.EventId, result, isRecovery);
    }

    private static SignalExitScenarioData FromOutcome(SignalExitScenarioData before,
        ResearchHoldingOutcome outcome, SignalScenarioInput input, string sourceEventId,
        FilledSignalExitResult? modeled = null, bool isRecovery = false)
    {
        SignalExitScenarioState state = outcome.State switch
        {
            ResearchHoldingState.Closed when outcome.Reason == "declared-time-exit-next-open" =>
                SignalExitScenarioState.Expired,
            ResearchHoldingState.Closed => SignalExitScenarioState.Closed,
            ResearchHoldingState.Ambiguous => SignalExitScenarioState.Ambiguous,
            ResearchHoldingState.Rejected => SignalExitScenarioState.Rejected,
            ResearchHoldingState.MissingPath => SignalExitScenarioState.Unknown,
            ResearchHoldingState.Censored => SignalExitScenarioState.Active,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        decimal currentStop = outcome.LastStop ?? before.CurrentStop!.Value;
        UtcTimestamp? exitedAt = state == SignalExitScenarioState.Active
            ? null : outcome.ExitedAt ?? outcome.EnteredAt ?? input.EventTime;
        string? terminalReason = state == SignalExitScenarioState.Active
            ? null : outcome.Reason;
        decimal? duration = outcome.DurationHours;
        if (state != SignalExitScenarioState.Active && duration is null
            && (before.PolicyVersion != FilledSignalExitModels.Version || state == SignalExitScenarioState.Closed)
            && outcome.EnteredAt is { } entered)
            duration = (decimal)(exitedAt!.Value - entered.Value).TotalHours;
        return new SignalExitScenarioData(before.ScenarioId, before.SignalId,
            before.PolicyKey, before.PolicyVersion, before.Direction, state,
            before.CreatedAt, input.EventTime, input.AvailabilityTime,
            input.StableSequence, sourceEventId, before.InitialStop, currentStop,
            modeled?.Target ?? before.Target, outcome.Entry, outcome.EnteredAt, exitedAt,
            outcome.GrossPriceReturnPercent,
            SignalValidationAnalysis.ModeledNet(before.Direction,
                outcome.GrossPriceReturnPercent, BaseCost),
            SignalValidationAnalysis.ModeledNet(before.Direction,
                outcome.GrossPriceReturnPercent, ElevatedCost),
            SignalValidationAnalysis.ModeledNet(before.Direction,
                outcome.GrossPriceReturnPercent, StressCost),
            outcome.MaximumAdversePercent, outcome.MaximumFavorablePercent,
            duration, state == SignalExitScenarioState.Active
                ? "Active:" + outcome.State + ":" + outcome.Reason
                : state + ":" + outcome.Reason, terminalReason,
            exitPrice: modeled?.ExitPrice, modelTickSize: before.ModelTickSize, markPrice: modeled?.MarkPrice,
            markedAt: modeled?.MarkedAt, markGrossPercent: modeled?.MarkGrossPercent,
            reachedPercent: modeled is null ? null : new(modeled.ReachedPercent),
            unknownPercent: modeled is null ? null : new(modeled.UnknownPercent),
            filledExitOrigin: before.FilledExitOrigin,
            filledExitRecoveryObserved: before.FilledExitRecoveryObserved == true || isRecovery ? true : null);
    }

    private static ResearchReversal? FindBoberReversal(SignalExitScenarioData scenario,
        SignalRecord signal, IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<BoberExitResearchPoint> points)
    {
        int signalIndex = -1;
        for (int index = 0; index < bars.Count; index++)
        {
            if (bars[index].Bar.EventId == signal.ReferencePrice.EventId)
            {
                signalIndex = index;
                break;
            }
        }
        if (signalIndex < 1)
            return null;

        bool longSide = scenario.Direction == Direction.Long;
        ResearchChannelDirection same = longSide
            ? ResearchChannelDirection.Bullish : ResearchChannelDirection.Bearish;
        ResearchChannelDirection opposite = longSide
            ? ResearchChannelDirection.Bearish : ResearchChannelDirection.Bullish;
        for (int index = signalIndex + 1; index < bars.Count; index++)
        {
            BoberExitResearchPoint previous = points[index - 1];
            BoberExitResearchPoint current = points[index];
            if (current.AvailableAt.Value <= signal.BarInterval.CloseTime.Value)
                continue;
            bool reversal = scenario.PolicyKey switch
            {
                "obv-di" => longSide
                    ? current.ObvCrossDown && current.MinusDi60 > current.PlusDi60
                    : current.ObvCrossUp && current.PlusDi60 > current.MinusDi60,
                "pivot-supertrend" => previous.OriginalPivotDirection == same
                    && current.OriginalPivotDirection == opposite,
                _ => throw new InvalidDataException("A Bober exit policy is not registered.")
            };
            if (reversal)
                return new ResearchReversal(current.SourceEventId,
                    current.AvailableAt, current.StableSequence);
        }
        return null;
    }

    private static ExitPolicy[] PoliciesFor(SignalRecord signal)
    {
        string timeframe = signal.Identity.SetupTimeframe;
        if (signal.Identity.Family == SetupType.DonchianFlowBreakout
            && timeframe == "1h")
        {
            return [
                new("fixed-target", "ohlc-reference-FixedTarget-v1",
                    ResearchHoldingExit.FixedTarget, false),
                new("reverse55", "ohlc-reference-Reverse55-v1",
                    ResearchHoldingExit.Reverse55, false),
                new("trailing21", "ohlc-reference-Trailing21-v1",
                    ResearchHoldingExit.Trailing21, false),
                new("obv-di", BoberExitResearch.Version + "/obv-cross-di",
                    ResearchHoldingExit.Reverse55, true),
                new("pivot-supertrend", BoberExitResearch.Version + "/pivot-hl2",
                    ResearchHoldingExit.Reverse55, true)
            ];
        }
        if (signal.Identity.Family == SetupType.DonchianFlowBreakout
            && timeframe == "30m")
        {
            return [
                new("fixed-target", "ohlc-reference-FixedTarget-v1",
                    ResearchHoldingExit.FixedTarget, false),
                new("trailing21", "ohlc-reference-Trailing21-v1",
                    ResearchHoldingExit.Trailing21, false),
                new("obv-di", BoberExitResearch.Version + "/obv-cross-di",
                    ResearchHoldingExit.Reverse55, true)
            ];
        }
        if (signal.Identity.Family == SetupType.FailedBreakoutReclaim
            && timeframe == "30m")
        {
            return [new("fixed-target", "ohlc-reference-FixedTarget-v1",
                ResearchHoldingExit.FixedTarget, false)];
        }
        if (signal.Identity.Family == SetupType.VolatilityCompressionExpansion
            && timeframe == "1h")
        {
            return [
                new("fixed-target", "ohlc-reference-FixedTarget-v1",
                    ResearchHoldingExit.FixedTarget, false),
                new("trailing21", "ohlc-reference-Trailing21-v1",
                    ResearchHoldingExit.Trailing21, false)
            ];
        }
        return [];
    }

    private static decimal? ReadEvidenceLevel(SignalEvidenceRecord evidence,
        string prefix)
    {
        foreach (string reason in evidence.QualityReasons)
        {
            if (reason.StartsWith(prefix, StringComparison.Ordinal)
                && decimal.TryParse(reason.AsSpan(prefix.Length),
                    System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out decimal value))
                return value;
        }
        return null;
    }

    private static SignalScenarioProjectionSnapshot Copy(
        SignalScenarioProjectionSnapshot source,
        IEnumerable<SignalExitScenarioSnapshot> exits,
        IEnumerable<SignalScenarioEvent> events) =>
        new(source.FormatVersion, source.ProjectionVersion, source.Policies,
            source.ProcessedCursor, source.ProcessedAvailabilityTime,
            source.ProcessedInputs, source.Episodes,
            new ImmutableValueList<SignalScenarioEvent>(events),
            new ImmutableValueList<SignalExitScenarioSnapshot>(exits
                .OrderBy(static item => item.Data.ScenarioId, StringComparer.Ordinal)));
}
