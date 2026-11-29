namespace TradingBot.Core;

public enum RevisedContextMode { StructuralSpace, TrendAligned, RangeOrConfirmedReversal }
public enum RevisedFlowMode { TrendPullback, CounterTrendReversal }
public enum RevisedPatternPhase { AwaitingRecovery, AwaitingPrice, AwaitingReclaim, AwaitingRetest, AwaitingContinuation, AwaitingExpansion }

public sealed record RevisedSetupPolicy(string Version, SetupType Family, SignalResearchStrategyPolicy Research,
    decimal WickBufferAtr, RevisedContextMode ContextMode, RevisedFlowMode FlowMode, DonchianResearchPolicy? Donchian);
public sealed record RevisedPendingPattern(Direction Direction, RevisedPatternPhase Phase,
    ScreenerBar DetectedBar, ScreenerBar ExtremeBar, StructuralZone Level, StructuralZone? OpportunityAnchor,
    long StartStep, decimal? RetestHigh = null, decimal? RetestLow = null, decimal? CompressedWidth = null);
public sealed record RevisedSetupSnapshot(InstrumentId Instrument, string Timeframe, RevisedSetupPolicy Policy,
    CausalEventCursor? Cursor, UtcTimestamp? LastClosedAt, string? LastEventId, string? LastInputHash, long Steps,
    ImmutableValueList<StructuralZone> PriorZones, ImmutableValueList<RevisedPendingPattern> Patterns)
{
    public static RevisedSetupSnapshot Initial(InstrumentId instrument, string timeframe, RevisedSetupPolicy policy) =>
        new(instrument, timeframe, policy, null, null, null, null, 0, new([]), new([]));
}
public sealed record RevisedSetupInput(MarketStructureEvidence Local, MarketStructureEvidence Higher,
    decimal? WaveValue, DonchianFlowSignalResult? Donchian, ImmutableValueList<string> QualityReasons);
public sealed record RevisedSetupCandidate(string AlgorithmVersion, SetupType Family, Direction Direction,
    ScreenerBar DetectedBar, ScreenerBar SignalBar, StructuralZone OpportunityAnchor,
    StructuralZone Invalidation, string Reason)
{
    public bool AutomaticExecutionAllowed { get; }
}
public sealed record RevisedSetupEvaluation(SignalScenarioTransitionStatus Status, RevisedSetupSnapshot Snapshot,
    ImmutableValueList<RevisedSetupCandidate> Candidates, ImmutableValueList<string> Diagnostics);

/// <summary>Pattern evidence only. Confirmed episodes/publication still use SignalScenarioProjectionEngine.</summary>
public static class RevisedSignalSetupEvaluator
{
    public static RevisedSetupEvaluation Apply(RevisedSetupSnapshot state, RevisedSetupInput input, RevisedSetupPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(policy.Research);
        ArgumentNullException.ThrowIfNull(input.Local);
        ArgumentNullException.ThrowIfNull(input.Higher);
        ArgumentNullException.ThrowIfNull(input.QualityReasons);
        ArgumentNullException.ThrowIfNull(state.Patterns);
        ArgumentNullException.ThrowIfNull(state.PriorZones);
        ContractGuard.RequireText(policy.Version, nameof(policy));
        if (policy.Family is not (SetupType.BoundaryRejection or SetupType.CenterRetest or SetupType.FailedBreakoutReclaim
            or SetupType.BreakoutRetestContinuation or SetupType.FlowAtrRecovery or SetupType.FlowStochasticRecovery
            or SetupType.FlowRsiRecovery or SetupType.VolatilityCompressionExpansion or SetupType.DonchianFlowBreakout))
            throw new ArgumentException("Unsupported revised research family.", nameof(policy));
        ContractGuard.RequireDefined(policy.ContextMode, nameof(policy));
        ContractGuard.RequireDefined(policy.FlowMode, nameof(policy));
        ArgumentOutOfRangeException.ThrowIfNegative(policy.WickBufferAtr);
        MarketStructureEvidence local = input.Local, higher = input.Higher;
        CausalEventCursor cut = local.Timeline.Cursor;
        if (state.Policy != policy || state.Instrument != local.Timeline.InstrumentId || state.Timeframe != local.Timeline.Timeframe
            || higher.Timeline.InstrumentId != state.Instrument || higher.Timeline.Cursor != cut
            || higher.Timeline.Timeframe != PublicSignalTimeframes.ContextForSetup(state.Timeframe))
            return Result(SignalScenarioTransitionStatus.Rejected, state, [], ["pattern-partition-policy-or-cut-mismatch"]);
        if (local.Timeline.Frames.Count == 0)
            return Result(SignalScenarioTransitionStatus.Rejected, state, [], ["closed-local-bar-unavailable"]);
        PriceContextStructureFrame frame = local.Timeline.Frames[^1];
        ScreenerBar bar = frame.Bar;
        if (!bar.IsEligible(cut)) return Result(SignalScenarioTransitionStatus.Rejected, state, [], ["open-or-unavailable-bar"]);
        string inputHash = SignalContractHash.Compute(new
        {
            bar,
            input.WaveValue,
            input.Donchian,
            local.Direction,
            local.Atr,
            local.ChannelCenter,
            local.ActiveZones,
            HigherDirection = higher.Direction,
            HigherZones = higher.ActiveZones,
            input.QualityReasons
        });
        if (state.LastEventId == bar.Bar.EventId)
            return Result(state.LastInputHash == inputHash ? SignalScenarioTransitionStatus.Duplicate : SignalScenarioTransitionStatus.IdentityConflict,
                state, [], ["duplicate-or-conflicting-pattern-input"]);
        if (state.Cursor is { } previous && (cut.AsOf.Value < previous.AsOf.Value || cut.MaxStableSequence <= previous.MaxStableSequence))
            return Result(SignalScenarioTransitionStatus.Late, state, [], ["late-pattern-input"]);
        long step = checked(state.Steps + 1);
        List<RevisedPendingPattern> pending = [];
        List<RevisedSetupCandidate> candidates = [];
        List<string> diagnostics = [];
        bool gap = state.LastClosedAt is { } closed && closed.Value != bar.Bar.OpenTime.Value;
        bool localReady = local.Timeline.State == PriceContextFeatureState.Ready && frame.CertainBefore && local.Atr is > 0m;
        if (gap) diagnostics.Add("pattern-history-gap-resets-pending");
        bool flow = policy.Family is SetupType.FlowAtrRecovery or SetupType.FlowStochasticRecovery or SetupType.FlowRsiRecovery;
        try
        {
            Observe(Direction.Long);
            Observe(Direction.Short);
        }
        catch (OverflowException)
        {
            pending.Clear();
            candidates.Clear();
            diagnostics.Add("pattern-decimal-overflow");
        }
        RevisedSetupSnapshot next = new(state.Instrument, state.Timeframe, policy, cut, bar.CloseTime, bar.Bar.EventId,
            inputHash, step, local.ActiveZones, new(pending));
        return Result(SignalScenarioTransitionStatus.Applied, next, candidates, diagnostics);

        void Observe(Direction direction)
        {
            bool isLong = direction == Direction.Long;
            RevisedPendingPattern? pattern = null;
            if (!gap && localReady)
                foreach (RevisedPendingPattern item in state.Patterns)
                    if (item.Direction == direction) pattern = item;
            if (pattern is not null && step - pattern.StartStep > policy.Research.StructuralMaximumAgeBars)
            {
                diagnostics.Add("pending-pattern-expired");
                pattern = null;
            }
            if (!localReady) { diagnostics.Add("local-structure-or-atr-unavailable"); return; }
            if (pattern is not null)
            {
                bool broken = policy.Family != SetupType.FailedBreakoutReclaim
                    && (isLong ? bar.Close.Value < pattern.Level.Lower : bar.Close.Value > pattern.Level.Upper);
                if (broken) { diagnostics.Add("pending-structural-invalidation"); return; }
                if (flow)
                {
                    if (input.WaveValue is not { } wave) { diagnostics.Add("wave-unavailable"); pending.Add(pattern); return; }
                    if (isLong ? wave >= policy.Research.FlowUpperExtreme : wave <= policy.Research.FlowLowerExtreme)
                    { diagnostics.Add("recovery-crossed-opposite-extreme"); return; }
                    if (wave > policy.Research.FlowLowerExtreme && wave < policy.Research.FlowUpperExtreme)
                        pattern = pattern with { Phase = RevisedPatternPhase.AwaitingPrice };
                    if (pattern.Phase == RevisedPatternPhase.AwaitingPrice && Reaction(pattern.Level, bar, direction)
                        && ContextAllows(direction, pattern.DetectedBar.ClosedValueAvailableAt))
                    { Emit(pattern, pattern.OpportunityAnchor ?? pattern.Level, pattern.Level, "structural-price-reaction-after-wave-recovery"); return; }
                }
                else if (policy.Family == SetupType.FailedBreakoutReclaim)
                {
                    if (isLong ? bar.Bar.Low.Value < pattern.ExtremeBar.Bar.Low.Value : bar.Bar.High.Value > pattern.ExtremeBar.Bar.High.Value)
                        pattern = pattern with { ExtremeBar = bar };
                    bool reclaimed = isLong ? bar.Close.Value > pattern.Level.Upper : bar.Close.Value < pattern.Level.Lower;
                    StructuralZone? restored = FindActive(pattern.Level.LevelId, direction);
                    if (reclaimed && restored is not null && ContextAllows(direction, pattern.DetectedBar.ClosedValueAvailableAt))
                    { Emit(pattern, pattern.Level, ExtremeZone(pattern.ExtremeBar, direction, "failed-breakout-extremum"), "closed-reclaim-of-confirmed-structure"); return; }
                }
                else if (pattern.Phase == RevisedPatternPhase.AwaitingExpansion)
                {
                    bool expansion = local.NormalizedChannelWidth > pattern.CompressedWidth;
                    bool broke = isLong ? bar.Close.Value > pattern.DetectedBar.Bar.High.Value : bar.Close.Value < pattern.DetectedBar.Bar.Low.Value;
                    if (expansion && broke && ContextAllows(direction, pattern.DetectedBar.ClosedValueAvailableAt))
                    { Emit(pattern, pattern.Level, pattern.Level, "closed-expansion-from-frozen-compressed-range"); return; }
                }
                else if (pattern.Phase == RevisedPatternPhase.AwaitingRetest)
                {
                    if (Reaction(pattern.Level, bar, direction))
                    {
                        if (policy.Family == SetupType.DonchianFlowBreakout && ContextAllows(direction, pattern.DetectedBar.ClosedValueAvailableAt))
                        { EmitDonchian(pattern, "later-closed-retest-after-qualified-donchian-break"); return; }
                        pattern = pattern with
                        {
                            Phase = RevisedPatternPhase.AwaitingContinuation,
                            RetestHigh = bar.Bar.High.Value,
                            RetestLow = bar.Bar.Low.Value,
                            ExtremeBar = bar
                        };
                    }
                }
                else if (pattern.Phase == RevisedPatternPhase.AwaitingContinuation)
                {
                    bool invalidRetest = isLong ? bar.Bar.Low.Value < pattern.RetestLow : bar.Bar.High.Value > pattern.RetestHigh;
                    if (invalidRetest) { diagnostics.Add("retest-extremum-invalidated-before-entry"); return; }
                    bool continuation = isLong ? bar.Close.Value > pattern.RetestHigh : bar.Close.Value < pattern.RetestLow;
                    if (continuation && ContextAllows(direction, pattern.DetectedBar.ClosedValueAvailableAt))
                    { Emit(pattern, pattern.OpportunityAnchor ?? pattern.Level, ExtremeZone(pattern.ExtremeBar, direction, "retest-extremum"), "closed-continuation-after-later-retest"); return; }
                }
                pending.Add(pattern);
                return;
            }

            if (policy.Family == SetupType.DonchianFlowBreakout)
            {
                if (input.Donchian is not { State: DonchianFlowSignalState.Ready } donchian || donchian.Direction != direction) return;
                StructuralZone? anchor = Before(direction, false);
                if (anchor is null) { diagnostics.Add("donchian-confirmed-opportunity-anchor-unavailable"); return; }
                decimal? level = isLong ? donchian.Upper55 : donchian.Lower55;
                if (level is null) return;
                StructuralZone breakout = PriceZone(bar, direction, level.Value, 0m, "donchian-55-break");
                RevisedPendingPattern setup = new(direction, RevisedPatternPhase.AwaitingRetest, bar, bar, breakout, anchor, step);
                if (policy.Donchian?.Trigger == DonchianEntryTrigger.Retest) pending.Add(setup);
                else if (ContextAllows(direction, bar.ClosedValueAvailableAt)) EmitDonchian(setup, "closed-donchian-pattern-evaluation");
                return;
            }
            if (policy.Family == SetupType.VolatilityCompressionExpansion)
            {
                if (!NewCompression()) return;
                StructuralZone anchor = ExtremeZone(bar, direction, "compressed-range");
                pending.Add(new(direction, RevisedPatternPhase.AwaitingExpansion, bar, bar, anchor, anchor, step,
                    CompressedWidth: local.NormalizedChannelWidth));
                return;
            }
            bool breakoutFamily = policy.Family == SetupType.BreakoutRetestContinuation;
            StructuralZone? zone = Before(direction, breakoutFamily);
            if (zone is null) { diagnostics.Add("pre-bar-structural-anchor-unavailable"); return; }
            if (flow)
            {
                if (input.WaveValue is { } wave && (isLong ? wave < policy.Research.FlowLowerExtreme : wave > policy.Research.FlowUpperExtreme))
                    pending.Add(new(direction, RevisedPatternPhase.AwaitingRecovery, bar, bar, zone, zone, step));
                return;
            }
            if (policy.Family == SetupType.FailedBreakoutReclaim)
            {
                bool breach = isLong ? bar.Bar.Open.Value >= zone.Anchor && bar.Close.Value < zone.Lower
                    : bar.Bar.Open.Value <= zone.Anchor && bar.Close.Value > zone.Upper;
                if (breach) pending.Add(new(direction, RevisedPatternPhase.AwaitingReclaim, bar, bar, zone, null, step));
                return;
            }
            if (breakoutFamily)
            {
                if (local.Timeline.Frames.Count < 2) return;
                decimal priorClose = local.Timeline.Frames[^2].Bar.Close.Value;
                bool broke = isLong ? priorClose <= zone.Upper && bar.Close.Value > zone.Upper
                    : priorClose >= zone.Lower && bar.Close.Value < zone.Lower;
                StructuralZone? changed = FindActive(zone.LevelId, direction);
                if (broke && changed is not null)
                    pending.Add(new(direction, RevisedPatternPhase.AwaitingRetest, bar, bar, changed, changed, step));
                return;
            }
            decimal? boundary = policy.Family == SetupType.CenterRetest ? local.ChannelCenter : isLong ? local.ChannelLower : local.ChannelUpper;
            bool touched = boundary is { } price && (isLong ? bar.Bar.Low.Value <= price && bar.Close.Value > price
                : bar.Bar.High.Value >= price && bar.Close.Value < price);
            if (touched && Reaction(zone, bar, direction) && ContextAllows(direction, bar.ClosedValueAvailableAt))
                Emit(new(direction, RevisedPatternPhase.AwaitingPrice, bar, bar, zone, zone, step), zone, zone,
                    policy.Family == SetupType.CenterRetest ? "closed-center-pullback-at-structure" : "closed-boundary-rejection-at-structure");
        }

        bool ContextAllows(Direction direction, UtcTimestamp detectedAt)
        {
            if (input.QualityReasons.Count != 0 || higher.Timeline.State != PriceContextFeatureState.Ready || higher.Timeline.Frames.Count == 0)
            { diagnostics.Add("candidate-local-quality-or-closed-htf-unavailable"); return false; }
            StructuralDirection expected = direction == Direction.Long ? StructuralDirection.Up : StructuralDirection.Down;
            bool choch = local.Events.Any(item => item.Kind == StructureEventKind.Choch && item.Direction == direction
                && item.AvailableAt.Value >= detectedAt.Value && item.AvailableAt.Value <= cut.AsOf.Value);
            if (flow && policy.FlowMode == RevisedFlowMode.CounterTrendReversal)
                return higher.Direction == (direction == Direction.Long ? StructuralDirection.Down : StructuralDirection.Up) && choch;
            if (flow || policy.ContextMode == RevisedContextMode.TrendAligned)
            {
                if (higher.Direction != expected) { diagnostics.Add("opposing-or-unknown-htf-trend"); return false; }
                decimal higherClose = higher.Timeline.Frames[^1].Bar.Close.Value;
                foreach (StructuralZone zone in higher.ActiveZones)
                    if (zone.Role == (direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance)
                        && StructuralTradePlanEvaluator.IsZoneEligible(zone, cut)
                        && (direction == Direction.Long ? higherClose >= zone.Lower && bar.Close.Value >= zone.Lower
                            : higherClose <= zone.Upper && bar.Close.Value <= zone.Upper)) return true;
                diagnostics.Add("htf-structure-already-broken");
                return false;
            }
            return policy.ContextMode == RevisedContextMode.StructuralSpace || higher.Direction is StructuralDirection.Range
                || higher.Direction == expected || choch;
        }
        StructuralZone? Before(Direction direction, bool breakout)
        {
            bool support = (direction == Direction.Long) != breakout;
            PriceContextStructuralLevel? level = support ? frame.SupportBefore : frame.ResistanceBefore;
            if (level is null) return null;
            StructuralZone? Find(ImmutableValueList<StructuralZone> zones)
            {
                foreach (StructuralZone zone in zones)
                    if (zone.Role == level.Role && zone.Anchor == level.Anchor && zone.ExtremeAt == level.Pivot.PivotBar.Bar.OpenTime
                        && zone.RoleAvailableAt.Value <= bar.Bar.OpenTime.Value && zone.RoleAvailableSequence < bar.StableSequence) return zone;
                return null;
            }
            return Find(state.PriorZones) ?? Find(local.ActiveZones);
        }
        StructuralZone? FindActive(string id, Direction direction) => local.ActiveZones.FirstOrDefault(zone => zone.LevelId == id
            && zone.Role == (direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance));
        StructuralZone ExtremeZone(ScreenerBar source, Direction direction, string method) => PriceZone(source, direction,
            direction == Direction.Long ? source.Bar.Low.Value : source.Bar.High.Value, checked(local.Atr!.Value * policy.WickBufferAtr), method);
        StructuralZone PriceZone(ScreenerBar source, Direction direction, decimal price, decimal buffer, string method)
        {
            string id = SignalContractHash.Compute(new { source.Bar.EventId, method, state.Timeframe });
            return new(id, source.SourceId, method + "-v1", state.Timeframe,
                direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance,
                price, price - buffer, price + buffer, source.Bar.OpenTime, bar.CloseTime,
                bar.ClosedValueAvailableAt, bar.StableSequence, bar.ClosedValueAvailableAt, bar.StableSequence,
                true, direction == Direction.Long ? "closed-close-below-frozen-structural-boundary" : "closed-close-above-frozen-structural-boundary");
        }
        void Emit(RevisedPendingPattern pattern, StructuralZone anchor, StructuralZone stop, string reason)
        {
            if (stop.Lower <= 0m || anchor.Role != (pattern.Direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance))
            { diagnostics.Add("invalid-structural-invalidation"); return; }
            candidates.Add(new(policy.Version, policy.Family, pattern.Direction, pattern.DetectedBar, bar, anchor, stop, reason));
        }
        void EmitDonchian(RevisedPendingPattern pattern, string reason)
        {
            if (policy.Donchian is null || pattern.OpportunityAnchor is null)
            { diagnostics.Add("donchian-policy-or-opportunity-anchor-unavailable"); return; }
            foreach (DonchianChannelEvidence channel in local.Donchian)
            {
                if (channel.Period != policy.Donchian.StopChannelBars || channel.UnknownReason is not null) continue;
                string? id = pattern.Direction == Direction.Long ? channel.LowerSourceEventId : channel.UpperSourceEventId;
                decimal? price = pattern.Direction == Direction.Long ? channel.Lower : channel.Upper;
                if (price is null || channel.AvailableAt is null || channel.AvailableAt.Value > cut.AsOf.Value || channel.AvailableSequence > cut.MaxStableSequence) continue;
                foreach (PriceContextStructureFrame point in local.Timeline.Frames)
                    if (point.Bar.Bar.EventId == id)
                    {
                        Emit(pattern, pattern.OpportunityAnchor!, PriceZone(point.Bar, pattern.Direction, price.Value, 0m,
                            "donchian-prior-" + policy.Donchian.StopChannelBars.ToString(System.Globalization.CultureInfo.InvariantCulture)), reason);
                        return;
                    }
            }
            diagnostics.Add("donchian-structural-stop-unavailable");
        }
        bool NewCompression()
        {
            int count = local.Timeline.ChannelTrace.Count;
            int lookback = policy.Research.CompressionLookbackBars;
            if (count <= lookback || local.NormalizedChannelWidth is not { } width) return false;
            for (int index = count - lookback - 1; index < count - 1; index++)
            {
                PriceContextChannelPoint point = local.Timeline.ChannelTrace[index];
                if (point.Center <= 0m || width >= (point.Upper - point.Lower) / point.Center) return false;
            }
            return true;
        }
    }

    private static bool Reaction(StructuralZone zone, ScreenerBar bar, Direction direction) => direction == Direction.Long
        ? bar.Bar.Low.Value <= zone.Upper && bar.Close.Value > zone.Anchor && bar.Close.Value > bar.Bar.Open.Value
        : bar.Bar.High.Value >= zone.Lower && bar.Close.Value < zone.Anchor && bar.Close.Value < bar.Bar.Open.Value;

    private static RevisedSetupEvaluation Result(SignalScenarioTransitionStatus status, RevisedSetupSnapshot snapshot,
        IEnumerable<RevisedSetupCandidate> candidates, IEnumerable<string> diagnostics) =>
        new(status, snapshot, new(candidates), new(diagnostics.Distinct(StringComparer.Ordinal)));
}
