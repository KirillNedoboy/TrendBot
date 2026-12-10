using System.Globalization;

namespace TradingBot.Core;

/// <summary>A causally anchored research-only candidate at one closed bar.</summary>
public sealed record SignalResearchStrategyCandidate(SetupType Family, Direction Direction,
    string AlgorithmVersion, ScreenerBar AnchorBar, ScreenerBar SignalBar,
    [property: System.Text.Json.Serialization.JsonIgnore] ScreenerBar SetupDetectionBar,
    ImmutableValueList<string> Reasons);

/// <summary>Additional candidates and unavailable-input diagnostics for one cut.</summary>
public sealed record SignalResearchStrategyEvaluation(
    ImmutableValueList<SignalResearchStrategyCandidate> Candidates,
    ImmutableValueList<string> UnknownReasons);

/// <summary>Independent closed-bar research strategies without execution side effects.</summary>
public static partial class SignalResearchStrategyEvaluator
{
    public static SignalResearchStrategyEvaluation Evaluate(PriceContextFeatureResult context,
        SignalResearchStrategyPolicy policy, Action<SignalResearchEntryObservation>? onObservation = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(policy);
        string timeframe = context.Input.SetupTimeframe;
        bool reclaim = policy.FailedReclaimTimeframes.Contains(timeframe);
        bool retest = policy.BreakoutRetestTimeframes.Contains(timeframe);
        bool stochastic = policy.FlowStochasticTimeframes.Contains(timeframe);
        bool rsi = policy.FlowRsiTimeframes.Contains(timeframe);
        bool atr = policy.FlowAtrTimeframes.Contains(timeframe);
        bool compression = policy.CompressionTimeframes.Contains(timeframe);
        List<SignalResearchStrategyCandidate> candidates = [];
        List<string> unknown = [];
        if (!(reclaim || retest || stochastic || rsi || atr || compression))
        {
            return Result(candidates, unknown);
        }

        ScreenerBar[] bars = context.Input.SetupBars
            .Where(bar => bar.IsEligible(context.Cursor)).ToArray();
        if (bars.Length == 0)
        {
            unknown.Add("research-current-bar-unavailable");
            return Result(candidates, unknown);
        }
        for (int index = 1; index < bars.Length; index++)
        {
            if (bars[index - 1].CloseTime.Value != bars[index].Bar.OpenTime.Value)
            {
                unknown.Add("research-history-gap-or-duplicate");
                return Result(candidates, unknown);
            }
        }

        if (reclaim || retest)
        {
            if (!context.ConfirmedPivots.IsReady)
            {
                unknown.Add("research-structural-pivots-unavailable");
            }
            else
            {
                EvaluateStructural(bars, context, policy,
                    reclaim, retest, candidates, unknown, onObservation);
            }
        }
        if (stochastic || rsi || atr || compression)
        {
            try
            {
                EvaluateWavesAndCompression(bars, context.Configuration, policy,
                    stochastic, rsi, atr, compression, candidates, unknown);
            }
            catch (OverflowException)
            {
                unknown.Add("research-wave-or-compression-overflow");
            }
        }
        return Result(candidates, unknown);
    }

    private static SignalResearchStrategyEvaluation Result(
        IEnumerable<SignalResearchStrategyCandidate> candidates, IEnumerable<string> unknown) =>
        new(new ImmutableValueList<SignalResearchStrategyCandidate>(candidates
                .OrderBy(static candidate => candidate.Family)
                .ThenBy(static candidate => candidate.Direction)),
            new ImmutableValueList<string>(unknown.Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)));

    public static bool TryParseSweepExtreme(IReadOnlyList<string>? reasons, out decimal sweepExtreme)
    {
        if (reasons is not null)
        {
            for (int index = 0; index < reasons.Count; index++)
            {
                string reason = reasons[index];
                if (reason.StartsWith("sweep-extreme:", StringComparison.Ordinal)
                    && decimal.TryParse(reason.AsSpan("sweep-extreme:".Length),
                        NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed)
                    && parsed > 0m)
                {
                    sweepExtreme = parsed;
                    return true;
                }
            }
        }
        sweepExtreme = 0m;
        return false;
    }

    private static void EvaluateStructural(ScreenerBar[] bars,
        PriceContextFeatureResult context, SignalResearchStrategyPolicy policy,
        bool reclaim, bool retest, List<SignalResearchStrategyCandidate> candidates,
        List<string> unknown, Action<SignalResearchEntryObservation>? onObservation)
    {
        PriceContextPivotEvidence[] ordered = context.ConfirmedPivots.Pivots
            .OrderBy(static pivot => pivot.ConfirmationTime.Value)
            .ThenBy(static pivot => pivot.ConfirmationSequence)
            .ThenBy(static pivot => pivot.Kind).ToArray();
        decimal?[]? causalAtr = reclaim && policy.FailedReclaim is not null
            ? ComputeCausalAtrSeries(bars, context.Configuration)
            : null;
        PriceContextPivotEvidence? support = null;
        PriceContextPivotEvidence? resistance = null;
        StructuralEpisode longReclaim = default;
        StructuralEpisode shortReclaim = default;
        StructuralEpisode longRetest = default;
        StructuralEpisode shortRetest = default;
        int pivotIndex = 0;
        int first = Math.Max(1, bars.Length - policy.StructuralMaximumAgeBars - 1);
        for (int index = first; index < bars.Length; index++)
        {
            ScreenerBar bar = bars[index];
            while (pivotIndex < ordered.Length
                && ordered[pivotIndex].ConfirmationTime.Value <= bar.Bar.OpenTime.Value)
            {
                PriceContextPivotEvidence pivot = ordered[pivotIndex++];
                if (pivot.ConfirmationSequence >= bar.StableSequence)
                {
                    unknown.Add("research-pivot-sequence-after-bar");
                    return;
                }
                if (pivot.Kind == PriceContextPivotKind.Low)
                {
                    support = pivot;
                }
                else
                {
                    resistance = pivot;
                }
            }
            bool current = index == bars.Length - 1;
            if (reclaim)
            {
                decimal? barAtr = causalAtr is null || index == 0 ? null : causalAtr[index - 1];
                ApplyReclaim(ref longReclaim, support, Direction.Long, bar, index,
                    policy.StructuralMaximumAgeBars, policy.FailedReclaim, barAtr,
                    context.HtfContext, current, candidates, onObservation);
                ApplyReclaim(ref shortReclaim, resistance, Direction.Short, bar, index,
                    policy.StructuralMaximumAgeBars, policy.FailedReclaim, barAtr,
                    context.HtfContext, current, candidates, onObservation);
            }
            if (retest)
            {
                ApplyRetest(ref longRetest, resistance, Direction.Long, bars[index - 1],
                    bar, index, policy.StructuralMaximumAgeBars, current, candidates);
                ApplyRetest(ref shortRetest, support, Direction.Short, bars[index - 1],
                    bar, index, policy.StructuralMaximumAgeBars, current, candidates);
            }
        }
        if (support is null || resistance is null)
        {
            unknown.Add("research-confirmed-structural-level-unavailable");
        }
    }

    private static decimal?[] ComputeCausalAtrSeries(ScreenerBar[] bars,
        PriceContextFeatureConfiguration configuration)
    {
        decimal?[] values = new decimal?[bars.Length];
        if (configuration.WidthKind != PriceContextChannelWidthKind.Atr
            || configuration.ChannelWidthPeriod is not (> 0 and int period))
        {
            return values;
        }
        RunningAverage atr = new(period, rma: configuration.AtrMode == PriceContextAtrMode.Rma);
        try
        {
            for (int index = 0; index < bars.Length; index++)
            {
                ScreenerBar bar = bars[index];
                decimal previous = index == 0 ? bar.Close.Value : bars[index - 1].Close.Value;
                decimal trueRange = Math.Max(checked(bar.Bar.High.Value - bar.Bar.Low.Value),
                    Math.Max(Math.Abs(checked(bar.Bar.High.Value - previous)),
                        Math.Abs(checked(bar.Bar.Low.Value - previous))));
                values[index] = atr.Add(trueRange);
            }
        }
        catch (OverflowException)
        {
            return new decimal?[bars.Length];
        }
        return values;
    }

    private static void ApplyReclaim(ref StructuralEpisode episode,
        PriceContextPivotEvidence? available, Direction direction, ScreenerBar bar,
        int index, int maximumAge, FailedReclaimProfile? reclaimProfile, decimal? barAtr,
        PriceContextHtfContext htfContext, bool current,
        List<SignalResearchStrategyCandidate> candidates,
        Action<SignalResearchEntryObservation>? onObservation)
    {
        bool isLong = direction == Direction.Long;
        int effectiveMaxAge = reclaimProfile?.MaxReclaimAgeBars ?? maximumAge;
        bool expired = false;
        if (episode.Anchor is { } anchor)
        {
            if (index - episode.StartIndex > effectiveMaxAge)
            {
                episode = default;
                expired = true;
            }
            else
            {
                decimal updatedExtreme = isLong
                    ? Math.Min(episode.RetestExtreme, bar.Bar.Low.Value)
                    : Math.Max(episode.RetestExtreme, bar.Bar.High.Value);
                episode.RetestExtreme = updatedExtreme;
                if (reclaimProfile is not null)
                {
                    if (barAtr is not > 0m)
                    {
                        Observe("Unknown", "failed-reclaim-atr-unavailable");
                        return;
                    }
                    decimal sweepDepth = isLong
                        ? anchor.Anchor - updatedExtreme
                        : updatedExtreme - anchor.Anchor;
                    if (sweepDepth > reclaimProfile.MaxBreachAtr * barAtr.Value)
                    {
                        episode = default;
                        Observe("NoSetup", "failed-breakout-breach-too-deep");
                        return;
                    }
                }
                bool reclaimed = isLong
                    ? bar.Close.Value > anchor.Anchor : bar.Close.Value < anchor.Anchor;
                if (reclaimed)
                {
                    if (reclaimProfile is not null)
                    {
                        decimal atr = barAtr!.Value;
                        decimal sweepDepth = isLong
                            ? anchor.Anchor - updatedExtreme
                            : updatedExtreme - anchor.Anchor;
                        if (sweepDepth < reclaimProfile.MinBreachAtr * atr)
                        {
                            episode = default;
                            Observe("NoSetup", "failed-breakout-sweep-too-shallow");
                            return;
                        }
                        decimal range = bar.Bar.High.Value - bar.Bar.Low.Value;
                        if (range <= 0m)
                        {
                            episode = default;
                            Observe("NoSetup", "failed-breakout-reclaim-flat-bar");
                            return;
                        }
                        decimal closeLocation = isLong
                            ? (bar.Close.Value - bar.Bar.Low.Value) / range
                            : (bar.Bar.High.Value - bar.Close.Value) / range;
                        if (closeLocation < reclaimProfile.MinDirectionalCloseLocation)
                        {
                            episode = default;
                            Observe("NoSetup", "failed-breakout-reclaim-weak-close");
                            return;
                        }
                        decimal extension = isLong
                            ? bar.Close.Value - anchor.Anchor
                            : anchor.Anchor - bar.Close.Value;
                        if (extension > reclaimProfile.MaxReclaimExtensionAtr * atr)
                        {
                            episode = default;
                            Observe("NoSetup", "failed-breakout-reclaim-overextended");
                            return;
                        }
                        if (current && reclaimProfile.RejectCounterHtfTrend)
                        {
                            if (htfContext.State != PriceContextFeatureState.Ready)
                            {
                                episode = default;
                                Observe("Unknown", "failed-breakout-htf-context-unavailable");
                                return;
                            }
                            bool counterTrend = isLong
                                ? htfContext.ConfirmedRegime == PriceContextHtfRegime.Bear
                                : htfContext.ConfirmedRegime == PriceContextHtfRegime.Bull;
                            if (counterTrend)
                            {
                                episode = default;
                                Observe("NoSetup", "failed-breakout-counter-htf-trend");
                                return;
                            }
                        }
                        if (current)
                        {
                            List<string> extraReasons =
                            [
                                $"reclaim-age:{(index - episode.StartIndex).ToString(CultureInfo.InvariantCulture)}",
                                $"sweep-depth-atr:{(sweepDepth / atr).ToString("0.####", CultureInfo.InvariantCulture)}"
                            ];
                            if (reclaimProfile.UseSweepExtremeStop)
                            {
                                extraReasons.Add($"sweep-extreme:{updatedExtreme.ToString(CultureInfo.InvariantCulture)}");
                            }
                            candidates.Add(Candidate(SetupType.FailedBreakoutReclaim, direction,
                                "failed-breakout-reclaim-v2", anchor.PivotBar, bar,
                                anchor.Anchor, episode.StartBar!, extraReasons: extraReasons));
                        }
                        episode = default;
                        Observe("ConfirmedCandidate", "failed-breakout-reclaimed");
                        return;
                    }
                    if (current)
                    {
                        candidates.Add(Candidate(SetupType.FailedBreakoutReclaim, direction,
                            "failed-breakout-reclaim-v1", anchor.PivotBar, bar,
                            anchor.Anchor, episode.StartBar!));
                    }
                    episode = default;
                }
                Observe(reclaimed ? "ConfirmedCandidate" : "AwaitingReclaim",
                    reclaimed ? "failed-breakout-reclaimed" : "breach-awaiting-close-back-across-level");
                return;
            }
        }
        if (available is null)
        {
            Observe("Unknown", isLong ? "confirmed-support-unavailable" : "confirmed-resistance-unavailable");
            return;
        }
        bool breached = isLong
            ? bar.Bar.Open.Value >= available.Anchor && bar.Close.Value <= available.Anchor
                && bar.Bar.Low.Value < available.Anchor
            : bar.Bar.Open.Value <= available.Anchor && bar.Close.Value >= available.Anchor
                && bar.Bar.High.Value > available.Anchor;
        if (breached)
        {
            decimal initialExtreme = isLong ? bar.Bar.Low.Value : bar.Bar.High.Value;
            if (reclaimProfile is not null)
            {
                if (barAtr is not > 0m)
                {
                    Observe("Unknown", "failed-reclaim-atr-unavailable");
                    return;
                }
                decimal depth = isLong
                    ? available.Anchor - initialExtreme
                    : initialExtreme - available.Anchor;
                if (depth > reclaimProfile.MaxBreachAtr * barAtr.Value)
                {
                    Observe("NoSetup", "failed-breakout-breach-too-deep");
                    return;
                }
            }
            episode = new StructuralEpisode(available, index, bar, 0, initialExtreme);
        }
        Observe(breached ? "AwaitingReclaim" : "NoSetup", breached ? "failed-breakout-breach-awaiting-reclaim"
            : expired ? "reclaim-window-expired" : "no-failed-breakout-breach");

        void Observe(string state, string reason)
        {
            if (current && onObservation is not null)
                onObservation(new(SetupType.FailedBreakoutReclaim, direction, state, new([reason])));
        }
    }

    private static void ApplyRetest(ref StructuralEpisode episode,
        PriceContextPivotEvidence? available, Direction direction, ScreenerBar previous,
        ScreenerBar bar, int index, int maximumAge, bool current,
        List<SignalResearchStrategyCandidate> candidates)
    {
        if (episode.Anchor is { } anchor)
        {
            bool invalidated = direction == Direction.Long
                ? bar.Close.Value < anchor.Anchor : bar.Close.Value > anchor.Anchor;
            if (index - episode.StartIndex > maximumAge || invalidated)
            {
                episode = default;
                return;
            }
            if (episode.Phase == 0)
            {
                bool touched = direction == Direction.Long
                    ? bar.Bar.Low.Value <= anchor.Anchor : bar.Bar.High.Value >= anchor.Anchor;
                if (touched)
                {
                    episode.Phase = 1;
                    episode.RetestExtreme = direction == Direction.Long
                        ? bar.Bar.High.Value : bar.Bar.Low.Value;
                }
            }
            else
            {
                bool continued = direction == Direction.Long
                    ? bar.Close.Value > episode.RetestExtreme
                    : bar.Close.Value < episode.RetestExtreme;
                if (continued)
                {
                    if (current)
                    {
                        candidates.Add(Candidate(SetupType.BreakoutRetestContinuation, direction,
                            "breakout-retest-continuation-v1", anchor.PivotBar, bar,
                            anchor.Anchor, episode.StartBar!));
                    }
                    episode = default;
                }
            }
            return;
        }
        if (available is null)
        {
            return;
        }
        bool broke = direction == Direction.Long
            ? previous.Close.Value <= available.Anchor && bar.Close.Value > available.Anchor
            : previous.Close.Value >= available.Anchor && bar.Close.Value < available.Anchor;
        if (broke)
        {
            episode = new StructuralEpisode(available, index, bar, 0, 0m);
        }
    }

    private static SignalResearchStrategyCandidate Candidate(SetupType family,
        Direction direction, string version, ScreenerBar anchor, ScreenerBar signal,
        decimal reference, ScreenerBar detection, string referenceKind = "level",
        decimal? observedValue = null, IReadOnlyList<string>? extraReasons = null)
    {
        List<string> reasons =
        [
            $"strategy:{version}",
            $"{referenceKind}:{reference.ToString(CultureInfo.InvariantCulture)}",
            $"trigger:{detection.Bar.EventId}"
        ];
        if (observedValue is { } value)
        {
            reasons.Add($"observed-value:{value.ToString(CultureInfo.InvariantCulture)}");
        }
        if (extraReasons is not null)
        {
            reasons.AddRange(extraReasons);
        }
        return new SignalResearchStrategyCandidate(family, direction, version,
            anchor, signal, detection, new ImmutableValueList<string>(reasons));
    }

    private struct StructuralEpisode(PriceContextPivotEvidence anchor, int startIndex,
        ScreenerBar startBar, int phase, decimal retestExtreme)
    {
        public PriceContextPivotEvidence? Anchor = anchor;
        public int StartIndex = startIndex;
        public ScreenerBar? StartBar = startBar;
        public int Phase = phase;
        public decimal RetestExtreme = retestExtreme;
    }
}
