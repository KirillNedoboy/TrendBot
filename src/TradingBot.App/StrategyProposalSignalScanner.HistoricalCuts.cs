using System.Globalization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    internal static DonchianFlowSignalPolicy ReadHistoricalDonchian() =>
        ReadPolicy<DonchianFlowSignalPolicy>("signal-only.experimental-local.example.json", "donchianFlowPolicy");
}

internal static partial class StrategyProposalSignalScanner
{
    internal sealed record HistoricalCut(string Family, string Variant, string Symbol, string Timeframe,
        DateTimeOffset CloseUtc, string Stage, string Reason, ProposalHistoricalOrder? Order = null,
        Direction? Side = null, string? OpportunityId = null, bool IsRepeat = false, string? Membership = null);

    // Histories are a single previously admitted archive segment. Timestamps model availability at
    // exchange close, not observed live latency. Decision interval is [firstDecisionUtc, endUtc).
    // Native H4 for T019 Compression must be passed separately, never silently substituted by derived H4.
    internal static IEnumerable<HistoricalCut> HistoricalCuts(IReadOnlyList<ScreenerBar> hourly,
        DateTimeOffset firstDecisionUtc, DateTimeOffset endUtc, ResearchSymbolFilters? filters,
        PrizrakFixedTickEvidence? fixedTickCoverage = null,
        bool declaredFilterScenario = false, IReadOnlyList<ScreenerBar>? nativeFourHour = null, bool rollingCompression = false, CancellationToken token = default)
    {
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in HistoricalCutsCore(hourly, firstDecisionUtc, endUtc, filters, fixedTickCoverage,
                     declaredFilterScenario, nativeFourHour, rollingCompression, token))
        {
            observed.Add(row.Variant);
            yield return row;
        }
        var tail = hourly.LastOrDefault(b => b.CloseTime.Value < endUtc);
        if (tail is null) yield break;
        // Sparse transitions must not silently remove a family from coverage. These summary rows
        // are neither setups nor orders. Missing complete 4H is never a tested negative.
        bool four = hourly.Any(b => b.CloseTime.Value < endUtc && b.CloseTime.Value >= firstDecisionUtc
            && b.CloseTime.Value.UtcTicks % TimeSpan.FromHours(4).Ticks == 0
            && b.CloseTime.Value - hourly[0].Bar.OpenTime.Value >= TimeSpan.FromHours(4));
        foreach (var (family, arm, tf) in new[]
        {
            ("Donchian", "T019-Donchian", "1H"), ("Donchian", "accepted-close-breakout", "1H"),
            ("Donchian", "failed-breakout-reversal-candidate", "1H"), ("Compression", "T019-Compression", "1H"),
            ("Compression", "fixed-box-breakout", "1H"), ("Compression", "fixed-box-first-retest", "1H"),
            ("Compression", "fixed-box-price-volume-retest", "1H"), ("Retest", "T019-Retest", "4H"),
            ("Retest", "Confirm First / Limit", "4H"), ("Retest", "Confirm First / Market Confirmation", "4H"),
            ("Prizrak", "T019-C134", "4H"), ("Prizrak", "confirmed-level-retest", "4H"),
            ("Prizrak", "confirmed-ema34-pullback", "4H"), ("Prizrak", "confirmed-level-and-ema34", "4H"),
            ("Prizrak", "Prizrak-Startup-v1", "4H"), ("Retest", "Retest-Startup-v1", "4H")
        })
        {
            if (observed.Contains(arm)) continue;
            bool missing = tf == "4H" && !four || arm.EndsWith("-Startup-v1", StringComparison.Ordinal)
                || tail.CloseTime.Value < firstDecisionUtc;
            yield return new(family, arm, tail.InstrumentId.Value, tf, tail.CloseTime.Value,
                missing ? "Unavailable" : "NoSignal", missing ? "no-complete-eligible-cut-or-startup-evidence" : "zero-transitions-in-window");
        }
    }

    private static IEnumerable<HistoricalCut> HistoricalCutsCore(IReadOnlyList<ScreenerBar> hourly,
        DateTimeOffset firstDecisionUtc, DateTimeOffset endUtc, ResearchSymbolFilters? filters,
        PrizrakFixedTickEvidence? fixedTickCoverage,
        bool declaredFilterScenario, IReadOnlyList<ScreenerBar>? nativeFourHour, bool rollingCompression, CancellationToken token)
    {
        if (hourly.Count == 0 || firstDecisionUtc.Offset != TimeSpan.Zero || endUtc.Offset != TimeSpan.Zero
            || firstDecisionUtc >= endUtc) throw new ArgumentException("An ordered UTC decision window is required.");
        var source = hourly[0].SourceId;
        var instrument = hourly[0].InstrumentId;

        // Reject bad chronology; a later appended observation is never a historical decision.
        var hours = hourly.TakeWhile(b => b.CloseTime.Value < endUtc).ToArray();
        if (hours.Length == 0) yield break;
        Validate(hourly.ToArray(), TimeSpan.FromHours(1));
        var four = AggregateFourHour(hours).ToArray();
        var control = PrizrakStudyCommand.ReadBreakoutControl();
        var policy = PrizrakStudyCommand.ReadHistoricalDonchian();
        if (policy != new DonchianFlowSignalPolicy(0.000001m, 13, 89, new(14, 1.25m, 2m, 0.25m)))
            throw new InvalidDataException("T019 control configuration differs.");
        const string accepted = "accepted-close-breakout", failed = "failed-breakout-reversal-candidate";
        var lastAnchor = new Dictionary<(string, Direction), string>();
        for (int i = 0; i < hours.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var b = hours[i];
            var cut = new CausalEventCursor(b.ClosedValueAvailableAt, b.StableSequence);
            bool eligible = b.CloseTime.Value >= firstDecisionUtc;
            var decoded = ResearchDonchian.Detect(hours, cut, i);
            if (eligible)
            {
                if (i < 144) yield return Row("Donchian", "T019-Donchian", b, "Unavailable", "145-hour-warmup");
                else
                {
                    var c = DonchianFlowSignalEvaluator.Evaluate(new ArraySegment<ScreenerBar>(hours, i - 144, 145), cut, policy);
                    if (c.State != DonchianFlowSignalState.Ready) yield return Row("Donchian", "T019-Donchian", b, "Unavailable", c.State.ToString());
                    else if (c.Direction is { } side)
                    {
                        var e = decoded.Events.FirstOrDefault(x => x.Direction == side);
                        var key = Key("Donchian", e?.AnchorBarId ?? b.Bar.EventId, side);
                        yield return Row("Donchian", "T019-Donchian", b, "Setup", "T019-flow", side, key);
                        yield return Candidate("Donchian", "T019-Donchian", b, side, key,
                            side == Direction.Long ? c.Lower13 : c.Upper13, side == Direction.Long ? c.Upper89 : c.Lower89,
                            EconomicExitManagement.Fixed, null, "T019-native-SL13-TP89", targetRequired: true);
                    }
                }
            }
            if (decoded.Status != DonchianResearchStatus.Ready)
            {
                if (eligible) foreach (string v in new[] { accepted, failed })
                    yield return Row("Donchian", v, b, "Unavailable", decoded.Status.ToString());
                continue;
            }
            if (decoded.Events.Count != 1 || decoded.Events[0].IsOutsideBar) continue;
            var ev = decoded.Events[0];
            var tradeSide = ev.Kind == DonchianBreakoutKind.Accepted ? ev.Direction : ev.FailedBreakoutReversalSide;
            if (tradeSide is not { } d) continue;
            var arm = ev.Kind == DonchianBreakoutKind.Accepted ? accepted : failed;
            string anchor = Key("Donchian", ev.AnchorBarId, ev.Direction);
            bool repeat = lastAnchor.TryGetValue((arm, d), out var previous) && previous == anchor;
            lastAnchor[(arm, d)] = anchor;
            if (!eligible) continue;
            yield return Row("Donchian", arm, b, "Setup", "one-sided-wick", d, anchor) with { IsRepeat = repeat };
            decimal? target = null, stop;
            EconomicExitManagement exit;
            if (arm == accepted)
            {
                var prior = DonchianFlowSignalEvaluator.PriorChannel(hours, i, 13, cut);
                stop = d == Direction.Long ? prior.Lower : prior.Upper;
                exit = EconomicExitManagement.Trailing21;
            }
            else
            {
                stop = TickAt(b) is { } tick ? ev.Extreme + (d == Direction.Short ? tick : -tick) : null;
                target = ev.Level + (ev.OppositeLevel - ev.Level) / 2m;
                exit = EconomicExitManagement.Fixed;
            }
            yield return Candidate("Donchian", arm, b, d, anchor, stop, target, exit, null,
                stop is null ? "tick-metadata-unavailable" : arm == accepted ? "SL13-trailing21" : "false-extreme-one-tick-channel-midpoint",
                targetRequired: arm == failed) with
            { IsRepeat = repeat };
        }

        var higher = nativeFourHour?.TakeWhile(b => b.CloseTime.Value < endUtc).ToArray();
        if (higher is { Length: > 0 }) Validate(higher, TimeSpan.FromHours(4));
        bool aligned = higher is { Length: > 0 } && hours[0].Bar.OpenTime.Value.UtcTicks % TimeSpan.FromHours(4).Ticks == 0
            && four.Length != 0 && higher[0].Bar.OpenTime == hours[0].Bar.OpenTime && higher[^1].CloseTime == four[^1].CloseTime && higher.Length == four.Length;
        if (aligned)
        {
            foreach (var c in SignalResearchStrategyEvaluator.FindCompressionCuts(hours, higher!, control.Features, control.Research,
                         control.Levels, firstDecisionUtc, endUtc, token))
            {
                var b = hours[c.Index];
                var key = Key("Compression", hours[c.Index - 1].CloseTime.Value.UtcTicks.ToString(CultureInfo.InvariantCulture), null);
                yield return Row("Compression", "T019-Compression", b, "Setup", "strict-minimum-box", c.Side, key);
                if (c.UnknownReason is not null) yield return Row("Compression", "T019-Compression", b, "Unavailable", c.UnknownReason, c.Side, key);
                else yield return Candidate("Compression", "T019-Compression", b, c.Side, key, c.Stop, null,
                    EconomicExitManagement.Trailing21, null, "T019-native-HTF-trailing21");
            }
        }
        else yield return Row("Compression", "T019-Compression", hours[^1], "Unavailable", "exact-aligned-native-H4-baseline-missing");

        if (aligned)
        {
            int differences = higher!.Zip(four).Count(pair => pair.First.Bar.Open != pair.Second.Bar.Open
                || pair.First.Bar.High != pair.Second.Bar.High || pair.First.Bar.Low != pair.Second.Bar.Low
                || pair.First.Close != pair.Second.Close || pair.First.Bar.Volume != pair.Second.Bar.Volume
                || pair.First.QuoteVolume != pair.Second.QuoteVolume);
            yield return Row("Data", "native-4H-vs-derived-4H", hours[^1], "Diagnostic",
                FormattableString.Invariant($"compared={four.Length};ohlcv-disagreements={differences};H4-strategies-use-derived-T019-contract"));
        }
        var compressionRows = rollingCompression ? HistoricalRollingCompression(hours, control, firstDecisionUtc, token)
            : HistoricalCompression(hours, four, control, firstDecisionUtc, token);
        foreach (var row in compressionRows) yield return row;
        if (four.Length == 0) yield break;
        var exitPath = hours.Length == hourly.Count ? four : AggregateFourHour(hourly).ToArray();
        foreach (var row in HistoricalFour(hours, four, exitPath, firstDecisionUtc, filters, TickAt, token)) yield return row;

        decimal? TickAt(ScreenerBar b)
        {
            if (filters is null) return null;
            if (declaredFilterScenario) return filters.TickSize; // Explicit counterfactual, not PIT evidence.
            var x = fixedTickCoverage;
            return x is not null && x.SourceId == source && x.Instrument == instrument && x.Tick == filters.TickSize
                && x.StartUtc <= hours[0].Bar.OpenTime.Value && x.EndUtc >= b.CloseTime.Value
                && x.KnownAtUtc <= b.ClosedValueAvailableAt.Value && x.Sha256 is { Length: 64 } && x.Sha256.All(Uri.IsHexDigit)
                ? filters.TickSize : null;
        }

        void Validate(ScreenerBar[] bars, TimeSpan duration)
        {
            for (int i = 0; i < bars.Length; i++)
            {
                var b = bars[i];
                if (b.SourceId != source || b.InstrumentId != instrument || b.CloseTime.Value.UtcTicks % duration.Ticks != 0
                    || b.CloseTime.Value - b.Bar.OpenTime.Value != duration || b.ClosedValueAvailableAt != b.CloseTime
                    || i > 0 && (b.Bar.OpenTime != bars[i - 1].CloseTime || b.StableSequence <= bars[i - 1].StableSequence))
                    throw new InvalidDataException("Expected a single exact contiguous, UTC aligned archive source at modeled close.");
            }
        }
    }

    private static string Key(string family, string anchor, Direction? side) => $"{family}:{anchor}:{side}";
    private static HistoricalCut Row(string family, string variant, ScreenerBar b, string stage, string reason,
        Direction? side = null, string? anchor = null) => new(family, variant, b.InstrumentId.Value,
            b.CloseTime.Value - b.Bar.OpenTime.Value == TimeSpan.FromHours(4) ? "4H" : "1H", b.CloseTime.Value,
            stage, reason, null, side, anchor is null ? null : $"{b.SourceId}:{b.InstrumentId.Value}:{anchor}");

    private static HistoricalCut Candidate(string family, string arm, ScreenerBar b, Direction d, string anchor,
        decimal? stop, decimal? target, EconomicExitManagement exit, decimal? limit, string reason,
        bool targetRequired = false)
    {
        var row = Row(family, arm, b, "Candidate", reason, d, anchor);
        decimal entry = limit ?? b.Close.Value;
        if (stop is not > 0m) return row with { Reason = reason + ":missing-or-invalid-stop" };
        if (entry <= 0m || (d == Direction.Long ? stop >= entry : stop <= entry)
            || targetRequired && !target.HasValue || target.HasValue && (target <= 0m || (d == Direction.Long ? target <= entry : target >= entry)))
            return row with { Reason = "invalid-geometry:" + reason };
        // Decision time as well as shared setup identity makes repeated attempts distinguishable.
        return row with
        {
            Order = new ProposalHistoricalOrder($"{row.OpportunityId}:{b.CloseTime.Value.UtcTicks}", arm,
            b.InstrumentId, d, b.ClosedValueAvailableAt, entry, stop.Value, target, exit, limit, TimeSpan.FromHours(limit.HasValue ? 1 : 2))
            { MaximumHold = TimeSpan.FromHours(PrizrakComparison.MaximumHours) }
        };
    }
}
