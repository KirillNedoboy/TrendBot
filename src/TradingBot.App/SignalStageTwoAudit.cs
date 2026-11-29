using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalGeometryAudit(string Scope, string Trial, string Timeframe, string Split, string Dimension,
    int Observations, int Unique, int Repeated, int OrderedGeometry, decimal? MedianConfirmationHours,
    decimal? MedianStopPercent, decimal? MedianTargetPercent, decimal? MedianGrossRewardRisk,
    decimal? MedianEntryDisplacementPercent, SignalResearchMetrics FixedTarget);
public sealed record SignalExitPairAudit(string Trial, string Timeframe, string Split, string Alternative,
    int Opportunities, int PairedClosed, int Unpaired, decimal? ControlMeanPercent,
    decimal? AlternativeMeanPercent, decimal? PairedDifferencePercent);
public sealed record SignalEntryMatchAudit(SetupType Family, string Timeframe, string Split, int DetectorKeys,
    int OneToOne, int AmbiguousKeys, int BothClosed, decimal? BaselineMeanPercent,
    decimal? StructuralMeanPercent, decimal? CombinedDifferencePercent);
public sealed record SignalStageTwoAuditReport(string Version, int Observations, int Unique, int Repeated,
    ImmutableValueList<SignalGeometryAudit> Geometry, ImmutableValueList<SignalExitPairAudit> ExitPairs,
    ImmutableValueList<SignalEntryMatchAudit> EntryMatches, ImmutableValueList<string> Limitations)
{
    public bool FreshOutOfSampleClaim { get; }
    public bool EconomicEdgeEstablished { get; }
    public bool AutomaticExecutionAllowed { get; }
}

/// <summary>Descriptive analysis of already viewed immutable observations, not a new confirmation study.</summary>
public static class SignalStageTwoAudit
{
    private const string FixedExit = "ohlc-reference-FixedTarget-v1";

    public static SignalStageTwoAuditReport Analyze(IReadOnlyList<SignalResearchObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        if (observations.Count > 100_000) throw new ArgumentException("The bounded audit accepts at most 100000 observations.", nameof(observations));
        List<SignalGeometryAudit> geometry = [];
        foreach ((string scope, Func<SignalResearchObservation, string> dimension) in Dimensions())
            foreach (var group in observations.GroupBy(row => (row.Trial, row.SetupTimeframe, row.Split, Dimension: dimension(row)))
                .OrderBy(group => group.Key.Trial, StringComparer.Ordinal).ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal)
                .ThenBy(group => group.Key.Split, StringComparer.Ordinal).ThenBy(group => group.Key.Dimension, StringComparer.Ordinal))
            {
                SignalResearchObservation[] all = group.ToArray();
                SignalResearchObservation[] unique = all.Where(row => !row.Repeated).ToArray();
                SignalResearchObservation[] ordered = unique.Where(IsOrdered).ToArray();
                geometry.Add(new(scope, group.Key.Trial, group.Key.SetupTimeframe, group.Key.Split, group.Key.Dimension,
                    all.Length, unique.Length, all.Length - unique.Length, ordered.Length,
                    Median(unique.Select(row => (decimal)(row.ConfirmedAt.Value - row.DetectedAt.Value).TotalHours)),
                    Median(ordered.Select(row => Math.Abs(row.EntryReference - row.StopLoss!.Value) / row.EntryReference * 100m)),
                    Median(ordered.Select(row => Math.Abs(row.TakeProfit!.Value - row.EntryReference) / row.EntryReference * 100m)),
                    Median(ordered.Select(row => Math.Abs((row.TakeProfit!.Value - row.EntryReference) / (row.EntryReference - row.StopLoss!.Value)))),
                    Median(unique.SelectMany(row => row.HoldingOutcomes.Where(outcome => outcome.PolicyVersion == FixedExit && outcome.Entry is not null)
                        .Select(outcome => (row.Direction == Direction.Long ? 1m : -1m) * (outcome.Entry!.Value - row.EntryReference) / row.EntryReference * 100m))),
                    SignalRetrospectiveReport.Calculate(unique, FixedExit)));
            }
        SignalResearchObservation[] independentRows = observations.Where(row => !row.Repeated).ToArray();
        List<SignalExitPairAudit> pairs = [];
        foreach (var group in independentRows.GroupBy(row => (row.Trial, row.SetupTimeframe, row.Split))
            .OrderBy(group => group.Key.Trial, StringComparer.Ordinal).ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Split, StringComparer.Ordinal))
            foreach (string alternative in Enum.GetValues<ResearchHoldingExit>().Where(exit => exit != ResearchHoldingExit.FixedTarget)
                .Select(exit => "ohlc-reference-" + exit + "-v1"))
            {
                List<decimal> control = [], treatment = [];
                foreach (SignalResearchObservation row in group)
                {
                    decimal? first = Closed(row, FixedExit), second = Closed(row, alternative);
                    if (first is null || second is null) continue;
                    control.Add(first.Value);
                    treatment.Add(second.Value);
                }
                pairs.Add(new(group.Key.Trial, group.Key.SetupTimeframe, group.Key.Split, alternative,
                    group.Count(), control.Count, group.Count() - control.Count, Mean(control), Mean(treatment),
                    control.Count == 0 ? null : checked(treatment.Sum() - control.Sum()) / control.Count));
            }
        return new("signal-stage-two-descriptive-v1", observations.Count, independentRows.Length,
            observations.Count - independentRows.Length, new(geometry), new(pairs), new(MatchEntries(independentRows)), new([
                "Previously viewed validation/OOS are development evidence only; no independent confirmation or profitable-policy selection.",
                "Stop, target and reward/risk medians use ordered Ready reference geometry only; rejected/unknown counts remain in denominators.",
                "Detector-key matches compare the combined entry/exit change, not isolated causal entry effects; ambiguous many-to-one matches are excluded.",
                "Exit comparisons pair the same saved entry and require both paths closed; unpaired coverage is reported separately.",
                "Whole-OHLC MAE/MFE are bounds and can include post-exit extremes; touches are not fills.",
                "Observed historical net, fee/funding/slippage attribution and account drawdown remain UNKNOWN without their point-in-time inputs.",
                "Correlated symbols and overlapping opportunities are not independent executed trades or additive account returns."
            ]));
    }

    private static IEnumerable<(string Scope, Func<SignalResearchObservation, string> Dimension)> Dimensions()
    {
        yield return ("all", _ => "all");
        yield return ("instrument", row => row.Instrument);
        yield return ("direction", row => row.Direction.ToString());
        yield return ("regime", row => row.Regime.ToString());
        yield return ("period", row => row.Period);
    }

    private static IEnumerable<SignalEntryMatchAudit> MatchEntries(SignalResearchObservation[] rows)
    {
        foreach (var group in rows.Where(row => row.Trial.StartsWith("baseline-", StringComparison.Ordinal)
                || row.Trial.StartsWith("structural-", StringComparison.Ordinal) || row.Trial == "donchian-structural-space-v1")
            .GroupBy(row => (row.Family, row.SetupTimeframe, row.Split)).OrderBy(group => group.Key.Family)
            .ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal).ThenBy(group => group.Key.Split, StringComparer.Ordinal))
        {
            int keys = 0, matched = 0, ambiguous = 0;
            List<decimal> baseline = [], structural = [];
            foreach (var detector in group.GroupBy(row => (row.Period, row.Instrument, row.Direction, row.DetectedAt)))
            {
                keys++;
                SignalResearchObservation[] first = detector.Where(row => row.Trial.StartsWith("baseline-", StringComparison.Ordinal)).ToArray();
                SignalResearchObservation[] second = detector.Where(row => row.Trial.StartsWith("structural-", StringComparison.Ordinal)
                    || row.Trial == "donchian-structural-space-v1").ToArray();
                if (first.Length > 1 || second.Length > 1) { ambiguous++; continue; }
                if (first.Length != 1 || second.Length != 1) continue;
                matched++;
                decimal? a = Closed(first[0], FixedExit), b = Closed(second[0], FixedExit);
                if (a is null || b is null) continue;
                baseline.Add(a.Value);
                structural.Add(b.Value);
            }
            yield return new(group.Key.Family, group.Key.SetupTimeframe, group.Key.Split, keys, matched, ambiguous,
                baseline.Count, Mean(baseline), Mean(structural), baseline.Count == 0 ? null : (structural.Sum() - baseline.Sum()) / baseline.Count);
        }
    }

    private static bool IsOrdered(SignalResearchObservation row) => row.GeometryState == TradePlanState.Ready
        && row.EntryReference > 0m && row.StopLoss is > 0m && row.TakeProfit is > 0m
        && (row.Direction == Direction.Long ? row.StopLoss < row.EntryReference && row.TakeProfit > row.EntryReference
            : row.StopLoss > row.EntryReference && row.TakeProfit < row.EntryReference);
    private static decimal? Closed(SignalResearchObservation row, string exit) => row.HoldingOutcomes
        .SingleOrDefault(outcome => outcome.PolicyVersion == exit && outcome.State == ResearchHoldingState.Closed)?.GrossPriceReturnPercent;
    private static decimal? Mean(List<decimal> values) => values.Count == 0 ? null : values.Average();
    private static decimal? Median(IEnumerable<decimal> values)
    {
        decimal[] ordered = values.Order().ToArray();
        return ordered.Length == 0 ? null : ordered.Length % 2 == 1 ? ordered[ordered.Length / 2]
            : ordered[ordered.Length / 2 - 1] / 2m + ordered[ordered.Length / 2] / 2m;
    }
}
