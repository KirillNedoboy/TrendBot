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
                    stochastic, rsi, atr, compression, candidates, unknown,
                    onObservation: onObservation, htfContext: context.HtfContext);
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
        decimal?[]? causalVolumeMean = reclaim && policy.FailedReclaim?.MinSweepVolumeRatio is not null
            ? ComputeCausalPriorVolumeMeanSeries(bars, 20)
            : null;
        PreviousUtcDayLevels[]? previousDayLevels = reclaim && policy.FailedReclaim?.IncludePreviousUtcDayExtremes == true
            ? ComputePreviousUtcDayLevels(bars)
            : null;
        PriceContextPivotEvidence? support = null;
        PriceContextPivotEvidence? resistance = null;
        StructuralEpisode longReclaim = default;
        StructuralEpisode shortReclaim = default;
        StructuralEpisode longPdlReclaim = default;
        StructuralEpisode shortPdhReclaim = default;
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
                decimal? priorClose = index == 0 ? null : bars[index - 1].Close.Value;
                decimal? priorVolMean = causalVolumeMean is null ? null : causalVolumeMean[index];
                decimal? barVolRatio = priorVolMean is > 0m ? bar.Bar.Volume.Value / priorVolMean.Value : null;
                int beforeLong = candidates.Count;
                if (previousDayLevels is not null)
                {
                    PreviousUtcDayLevels dayLevels = previousDayLevels[index];
                    ApplyReclaimLevel(ref longPdlReclaim, dayLevels.LowBar, dayLevels.LowPrice,
                        Direction.Long, bar, priorClose, index, policy.StructuralMaximumAgeBars,
                        policy.FailedReclaim, barAtr, barVolRatio, context.HtfContext, current,
                        candidates, levelSource: "previous-utc-day", onObservation: null);
                }
                bool pdlConfirmed = candidates.Count > beforeLong;
                ApplyReclaimLevel(ref longReclaim, support?.PivotBar, support?.Anchor,
                    Direction.Long, bar, priorClose, index, policy.StructuralMaximumAgeBars,
                    policy.FailedReclaim, barAtr, barVolRatio, context.HtfContext, current,
                    candidates, levelSource: null, onObservation: pdlConfirmed ? null : onObservation,
                    suppressCandidate: pdlConfirmed);
                if (current && pdlConfirmed && onObservation is not null)
                {
                    onObservation(new(SetupType.FailedBreakoutReclaim, Direction.Long,
                        "ConfirmedCandidate", new(["failed-breakout-reclaimed"])));
                }

                int beforeShort = candidates.Count;
                if (previousDayLevels is not null)
                {
                    PreviousUtcDayLevels dayLevels = previousDayLevels[index];
                    ApplyReclaimLevel(ref shortPdhReclaim, dayLevels.HighBar, dayLevels.HighPrice,
                        Direction.Short, bar, priorClose, index, policy.StructuralMaximumAgeBars,
                        policy.FailedReclaim, barAtr, barVolRatio, context.HtfContext, current,
                        candidates, levelSource: "previous-utc-day", onObservation: null);
                }
                bool pdhConfirmed = candidates.Count > beforeShort;
                ApplyReclaimLevel(ref shortReclaim, resistance?.PivotBar, resistance?.Anchor,
                    Direction.Short, bar, priorClose, index, policy.StructuralMaximumAgeBars,
                    policy.FailedReclaim, barAtr, barVolRatio, context.HtfContext, current,
                    candidates, levelSource: null, onObservation: pdhConfirmed ? null : onObservation,
                    suppressCandidate: pdhConfirmed);
                if (current && pdhConfirmed && onObservation is not null)
                {
                    onObservation(new(SetupType.FailedBreakoutReclaim, Direction.Short,
                        "ConfirmedCandidate", new(["failed-breakout-reclaimed"])));
                }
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

    private readonly record struct PreviousUtcDayLevels(
        ScreenerBar? LowBar, decimal? LowPrice, ScreenerBar? HighBar, decimal? HighPrice);

    private static PreviousUtcDayLevels[] ComputePreviousUtcDayLevels(ScreenerBar[] bars)
    {
        PreviousUtcDayLevels[] result = new PreviousUtcDayLevels[bars.Length];
        if (bars.Length == 0)
        {
            return result;
        }
        DateTime currentDay = bars[0].Bar.OpenTime.Value.UtcDateTime.Date;
        DateTimeOffset currentDayStart = new(currentDay, TimeSpan.Zero);
        bool dayStartedAtMidnight = bars[0].Bar.OpenTime.Value == currentDayStart;
        ScreenerBar dayLowBar = bars[0];
        ScreenerBar dayHighBar = bars[0];
        PreviousUtcDayLevels previousComplete = default;

        for (int index = 0; index < bars.Length; index++)
        {
            ScreenerBar bar = bars[index];
            DateTime barDay = bar.Bar.OpenTime.Value.UtcDateTime.Date;
            if (barDay > currentDay)
            {
                ScreenerBar priorBar = bars[index - 1];
                bool completedDay = dayStartedAtMidnight && priorBar.CloseTime.Value == currentDayStart.AddDays(1);
                previousComplete = completedDay
                    ? new PreviousUtcDayLevels(dayLowBar, dayLowBar.Bar.Low.Value, dayHighBar, dayHighBar.Bar.High.Value)
                    : default;
                currentDay = barDay;
                currentDayStart = new(currentDay, TimeSpan.Zero);
                dayStartedAtMidnight = bar.Bar.OpenTime.Value == currentDayStart;
                dayLowBar = bar;
                dayHighBar = bar;
            }
            else
            {
                if (bar.Bar.Low.Value < dayLowBar.Bar.Low.Value) dayLowBar = bar;
                if (bar.Bar.High.Value > dayHighBar.Bar.High.Value) dayHighBar = bar;
            }
            result[index] = previousComplete;
        }
        return result;
    }

    private static decimal?[] ComputeCausalPriorVolumeMeanSeries(ScreenerBar[] bars, int period)
    {
        decimal?[] values = new decimal?[bars.Length];
        if (period <= 0 || bars.Length <= period)
        {
            return values;
        }
        decimal rolling = 0m;
        try
        {
            for (int index = 0; index < bars.Length; index++)
            {
                if (index >= period)
                {
                    values[index] = rolling / period;
                    rolling = checked(rolling - bars[index - period].Bar.Volume.Value);
                }
                rolling = checked(rolling + bars[index].Bar.Volume.Value);
            }
        }
        catch (OverflowException)
        {
            return new decimal?[bars.Length];
        }
        return values;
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

    private static void ApplyReclaimLevel(ref StructuralEpisode episode,
        ScreenerBar? availableBar, decimal? availableAnchor, Direction direction, ScreenerBar bar,
        decimal? priorClose, int index, int maximumAge, FailedReclaimProfile? reclaimProfile,
        decimal? barAtr, decimal? barVolumeRatio, PriceContextHtfContext htfContext, bool current,
        List<SignalResearchStrategyCandidate> candidates, string? levelSource,
        Action<SignalResearchEntryObservation>? onObservation, bool suppressCandidate = false)
    {
        bool isLong = direction == Direction.Long;
        int effectiveMaxAge = reclaimProfile?.MaxReclaimAgeBars ?? maximumAge;
        bool expired = false;
        if (episode.AnchorBar is { } anchorBar)
        {
            decimal anchorLevel = episode.AnchorPrice;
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
                if (barVolumeRatio is { } volRatio && volRatio > episode.MaxSweepVolumeRatio)
                {
                    episode.MaxSweepVolumeRatio = volRatio;
                }
                if (reclaimProfile is not null)
                {
                    if (barAtr is not > 0m)
                    {
                        Observe("Unknown", "failed-reclaim-atr-unavailable");
                        return;
                    }
                    decimal sweepDepth = isLong
                        ? anchorLevel - updatedExtreme
                        : updatedExtreme - anchorLevel;
                    if (sweepDepth > reclaimProfile.MaxBreachAtr * barAtr.Value)
                    {
                        episode = default;
                        Observe("NoSetup", "failed-breakout-breach-too-deep");
                        return;
                    }
                }
                bool reclaimed = isLong
                    ? bar.Close.Value > anchorLevel : bar.Close.Value < anchorLevel;
                if (reclaimed)
                {
                    if (reclaimProfile is not null)
                    {
                        decimal atr = barAtr!.Value;
                        decimal sweepDepth = isLong
                            ? anchorLevel - updatedExtreme
                            : updatedExtreme - anchorLevel;
                        if (sweepDepth < reclaimProfile.MinBreachAtr * atr)
                        {
                            episode = default;
                            Observe("NoSetup", "failed-breakout-sweep-too-shallow");
                            return;
                        }
                        if (reclaimProfile.MinSweepVolumeRatio is { } minVolumeRatio)
                        {
                            if (episode.MaxSweepVolumeRatio < 0m)
                            {
                                episode = default;
                                Observe("Unknown", "failed-reclaim-volume-baseline-unavailable");
                                return;
                            }
                            if (episode.MaxSweepVolumeRatio < minVolumeRatio)
                            {
                                episode = default;
                                Observe("NoSetup", "failed-breakout-low-sweep-volume");
                                return;
                            }
                        }
                        decimal range = bar.Bar.High.Value - bar.Bar.Low.Value;
                        if (range <= 0m)
                        {
                            episode = default;
                            Observe("NoSetup", "failed-breakout-reclaim-flat-bar");
                            return;
                        }
                        if (reclaimProfile.MaxWhipsawRangeAtr is { } maxWhipsawRangeAtr
                            && reclaimProfile.MaxWhipsawBodyRatio is { } maxWhipsawBodyRatio)
                        {
                            decimal prevClose = priorClose ?? bar.Bar.Open.Value;
                            decimal trueRange = Math.Max(range,
                                Math.Max(Math.Abs(bar.Bar.High.Value - prevClose),
                                    Math.Abs(bar.Bar.Low.Value - prevClose)));
                            decimal bodyRatio = Math.Abs(bar.Close.Value - bar.Bar.Open.Value) / range;
                            decimal opposingWick = isLong
                                ? bar.Bar.High.Value - Math.Max(bar.Bar.Open.Value, bar.Close.Value)
                                : Math.Min(bar.Bar.Open.Value, bar.Close.Value) - bar.Bar.Low.Value;
                            if (trueRange >= maxWhipsawRangeAtr * atr
                                && bodyRatio <= maxWhipsawBodyRatio
                                && opposingWick / range >= 0.30m)
                            {
                                episode = default;
                                Observe("NoSetup", "failed-breakout-whipsaw-candle");
                                return;
                            }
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
                            ? bar.Close.Value - anchorLevel
                            : anchorLevel - bar.Close.Value;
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
                        if (current && !suppressCandidate)
                        {
                            List<string> extraReasons =
                            [
                                $"reclaim-age:{(index - episode.StartIndex).ToString(CultureInfo.InvariantCulture)}",
                                $"sweep-depth-atr:{(sweepDepth / atr).ToString("0.####", CultureInfo.InvariantCulture)}"
                            ];
                            if (levelSource is not null)
                            {
                                extraReasons.Add($"level-source:{levelSource}");
                            }
                            if (episode.MaxSweepVolumeRatio >= 0m)
                            {
                                extraReasons.Add($"sweep-volume-ratio:{episode.MaxSweepVolumeRatio.ToString("0.####", CultureInfo.InvariantCulture)}");
                            }
                            if (reclaimProfile.UseSweepExtremeStop)
                            {
                                extraReasons.Add($"sweep-extreme:{updatedExtreme.ToString(CultureInfo.InvariantCulture)}");
                            }
                            candidates.Add(Candidate(SetupType.FailedBreakoutReclaim, direction,
                                "failed-breakout-reclaim-v2", anchorBar, bar,
                                anchorLevel, episode.StartBar!, extraReasons: extraReasons));
                        }
                        episode = default;
                        Observe("ConfirmedCandidate", "failed-breakout-reclaimed");
                        return;
                    }
                    if (current && !suppressCandidate)
                    {
                        candidates.Add(Candidate(SetupType.FailedBreakoutReclaim, direction,
                            "failed-breakout-reclaim-v1", anchorBar, bar,
                            anchorLevel, episode.StartBar!));
                    }
                    episode = default;
                }
                Observe(reclaimed ? "ConfirmedCandidate" : "AwaitingReclaim",
                    reclaimed ? "failed-breakout-reclaimed" : "breach-awaiting-close-back-across-level");
                return;
            }
        }
        if (availableBar is null || availableAnchor is not { } level)
        {
            Observe("Unknown", isLong ? "confirmed-support-unavailable" : "confirmed-resistance-unavailable");
            return;
        }
        bool breached = isLong
            ? bar.Bar.Open.Value >= level && bar.Close.Value <= level
                && bar.Bar.Low.Value < level
            : bar.Bar.Open.Value <= level && bar.Close.Value >= level
                && bar.Bar.High.Value > level;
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
                    ? level - initialExtreme
                    : initialExtreme - level;
                if (depth > reclaimProfile.MaxBreachAtr * barAtr.Value)
                {
                    Observe("NoSetup", "failed-breakout-breach-too-deep");
                    return;
                }
            }
            episode = new StructuralEpisode(null, availableBar, level, index, bar, 0,
                initialExtreme, barVolumeRatio ?? -1m);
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
            episode = new StructuralEpisode(available, available.PivotBar, available.Anchor, index, bar, 0, 0m, -1m);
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

    private struct StructuralEpisode(PriceContextPivotEvidence? anchor, ScreenerBar? anchorBar,
        decimal anchorPrice, int startIndex, ScreenerBar startBar, int phase,
        decimal retestExtreme, decimal maxSweepVolumeRatio)
    {
        public PriceContextPivotEvidence? Anchor = anchor;
        public ScreenerBar? AnchorBar = anchorBar;
        public decimal AnchorPrice = anchorPrice;
        public int StartIndex = startIndex;
        public ScreenerBar? StartBar = startBar;
        public int Phase = phase;
        public decimal RetestExtreme = retestExtreme;
        public decimal MaxSweepVolumeRatio = maxSweepVolumeRatio;
    }
}
