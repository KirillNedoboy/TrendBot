using System.Globalization;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Deterministic Shadow-to-Replay parity verifier. Compares live shadow signals, SL/TP levels,
/// and Lane B/C vetoes against quality-replay on the exact same UTC interval with fail-closed gating.
/// </summary>
public static class ShadowReplayParityEvaluator
{
    public const string ReportVersion = "shadow-replay-parity-v1";

    public static ShadowParityReport Compare(
        DateTimeOffset intervalStartUtc,
        DateTimeOffset intervalEndUtc,
        IReadOnlyList<ShadowParitySignalRecord> shadowRecords,
        IReadOnlyList<ShadowParitySignalRecord> replayRecords,
        ShadowParityThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(shadowRecords);
        ArgumentNullException.ThrowIfNull(replayRecords);
        ArgumentNullException.ThrowIfNull(thresholds);
        if (intervalStartUtc.Offset != TimeSpan.Zero || intervalEndUtc.Offset != TimeSpan.Zero || intervalEndUtc <= intervalStartUtc)
        {
            throw new ArgumentException("Parity interval requires explicit UTC timestamps with EndUtc > StartUtc.");
        }

        ShadowParitySignalRecord[] shadow = shadowRecords
            .Where(r => r.BarCloseUtc.Value >= intervalStartUtc && r.BarCloseUtc.Value <= intervalEndUtc)
            .OrderBy(static r => r.BarCloseUtc.Value)
            .ThenBy(static r => r.Symbol, StringComparer.Ordinal)
            .ThenBy(static r => r.SetupTimeframe, StringComparer.Ordinal)
            .ThenBy(static r => r.Family)
            .ThenBy(static r => r.Direction)
            .ToArray();

        ShadowParitySignalRecord[] replay = replayRecords
            .Where(r => r.BarCloseUtc.Value >= intervalStartUtc && r.BarCloseUtc.Value <= intervalEndUtc)
            .OrderBy(static r => r.BarCloseUtc.Value)
            .ThenBy(static r => r.Symbol, StringComparer.Ordinal)
            .ThenBy(static r => r.SetupTimeframe, StringComparer.Ordinal)
            .ThenBy(static r => r.Family)
            .ThenBy(static r => r.Direction)
            .ToArray();

        bool[] replayMatched = new bool[replay.Length];
        List<(ShadowParitySignalRecord Shadow, ShadowParitySignalRecord Replay)> matchedPairs = [];
        List<ShadowParityMismatch> mismatches = [];
        int missingInReplay = 0;

        foreach (ShadowParitySignalRecord s in shadow)
        {
            int bestIdx = -1;
            double bestDeltaSeconds = double.MaxValue;
            for (int j = 0; j < replay.Length; j++)
            {
                if (replayMatched[j])
                {
                    continue;
                }

                ShadowParitySignalRecord r = replay[j];
                if (!StringComparer.Ordinal.Equals(s.Symbol, r.Symbol)
                    || !StringComparer.Ordinal.Equals(s.SetupTimeframe, r.SetupTimeframe)
                    || s.Family != r.Family
                    || s.Direction != r.Direction)
                {
                    continue;
                }

                double deltaSeconds = Math.Abs((s.BarCloseUtc.Value - r.BarCloseUtc.Value).TotalSeconds);
                if (deltaSeconds <= thresholds.TimestampToleranceSeconds && deltaSeconds < bestDeltaSeconds)
                {
                    bestDeltaSeconds = deltaSeconds;
                    bestIdx = j;
                }
            }

            if (bestIdx >= 0)
            {
                replayMatched[bestIdx] = true;
                matchedPairs.Add((s, replay[bestIdx]));
            }
            else
            {
                missingInReplay++;
                mismatches.Add(new ShadowParityMismatch(
                    ShadowParityMismatchKind.MissingInReplay,
                    s.Symbol, s.SetupTimeframe, s.Family, s.Direction, s.BarCloseUtc,
                    s.ReferenceId ?? "present", null, null,
                    "Live shadow signal absent from quality-replay on the same interval."));
            }
        }

        int missingInShadow = 0;
        for (int j = 0; j < replay.Length; j++)
        {
            if (!replayMatched[j])
            {
                ShadowParitySignalRecord r = replay[j];
                missingInShadow++;
                mismatches.Add(new ShadowParityMismatch(
                    ShadowParityMismatchKind.MissingInShadow,
                    r.Symbol, r.SetupTimeframe, r.Family, r.Direction, r.BarCloseUtc,
                    null, r.ReferenceId ?? "present", null,
                    "quality-replay signal absent from live shadow journal on the same interval."));
            }
        }

        int slCompared = 0, slMismatches = 0;
        decimal maxSlBps = 0m;
        int tpCompared = 0, tpMismatches = 0;
        decimal maxTpBps = 0m;
        int laneBCCompared = 0, laneBCMismatches = 0;

        foreach (var (s, r) in matchedPairs)
        {
            // Compare SL
            if (s.StopLoss is not null || r.StopLoss is not null)
            {
                slCompared++;
                if (s.StopLoss is null || r.StopLoss is null)
                {
                    slMismatches++;
                    mismatches.Add(new ShadowParityMismatch(
                        ShadowParityMismatchKind.StopLossDivergence,
                        s.Symbol, s.SetupTimeframe, s.Family, s.Direction, s.BarCloseUtc,
                        FormatDec(s.StopLoss), FormatDec(r.StopLoss), null,
                        "One side produced StopLoss while the other was null."));
                }
                else
                {
                    decimal bps = ComputeDivergenceBps(s.StopLoss.Value, r.StopLoss.Value);
                    if (bps > maxSlBps)
                    {
                        maxSlBps = bps;
                    }
                    if (bps > thresholds.MaxPriceLevelDivergenceBps)
                    {
                        slMismatches++;
                        mismatches.Add(new ShadowParityMismatch(
                            ShadowParityMismatchKind.StopLossDivergence,
                            s.Symbol, s.SetupTimeframe, s.Family, s.Direction, s.BarCloseUtc,
                            FormatDec(s.StopLoss), FormatDec(r.StopLoss), bps,
                            $"StopLoss diverged by {bps.ToString("0.####", CultureInfo.InvariantCulture)} bps (> {thresholds.MaxPriceLevelDivergenceBps.ToString("0.####", CultureInfo.InvariantCulture)} bps)."));
                    }
                }
            }

            // Compare TP
            if (s.TakeProfit is not null || r.TakeProfit is not null)
            {
                tpCompared++;
                if (s.TakeProfit is null || r.TakeProfit is null)
                {
                    tpMismatches++;
                    mismatches.Add(new ShadowParityMismatch(
                        ShadowParityMismatchKind.TakeProfitDivergence,
                        s.Symbol, s.SetupTimeframe, s.Family, s.Direction, s.BarCloseUtc,
                        FormatDec(s.TakeProfit), FormatDec(r.TakeProfit), null,
                        "One side produced TakeProfit while the other was null."));
                }
                else
                {
                    decimal bps = ComputeDivergenceBps(s.TakeProfit.Value, r.TakeProfit.Value);
                    if (bps > maxTpBps)
                    {
                        maxTpBps = bps;
                    }
                    if (bps > thresholds.MaxPriceLevelDivergenceBps)
                    {
                        tpMismatches++;
                        mismatches.Add(new ShadowParityMismatch(
                            ShadowParityMismatchKind.TakeProfitDivergence,
                            s.Symbol, s.SetupTimeframe, s.Family, s.Direction, s.BarCloseUtc,
                            FormatDec(s.TakeProfit), FormatDec(r.TakeProfit), bps,
                            $"TakeProfit diverged by {bps.ToString("0.####", CultureInfo.InvariantCulture)} bps (> {thresholds.MaxPriceLevelDivergenceBps.ToString("0.####", CultureInfo.InvariantCulture)} bps)."));
                    }
                }
            }

            // Compare Lane B/C veto decision
            if (s.LaneBCVetoed is not null || r.LaneBCVetoed is not null)
            {
                laneBCCompared++;
                if (s.LaneBCVetoed != r.LaneBCVetoed)
                {
                    laneBCMismatches++;
                    mismatches.Add(new ShadowParityMismatch(
                        ShadowParityMismatchKind.LaneBCVetoDivergence,
                        s.Symbol, s.SetupTimeframe, s.Family, s.Direction, s.BarCloseUtc,
                        FormatBool(s.LaneBCVetoed), FormatBool(r.LaneBCVetoed), null,
                        "Live shadow and quality-replay disagreed on Lane B/C veto state."));
                }
            }
        }

        int unionCount = matchedPairs.Count + missingInReplay + missingInShadow;
        double signalMismatchFraction = unionCount == 0 ? 0.0 : (double)(missingInReplay + missingInShadow) / unionCount;
        double vetoMismatchFraction = laneBCCompared == 0 ? 0.0 : (double)laneBCMismatches / laneBCCompared;

        List<string> failedChecks = [];
        ShadowParityVerdict verdict;
        string verdictText;

        if (thresholds.RequireNonEmptyInterval && unionCount == 0)
        {
            verdict = ShadowParityVerdict.FailEmptyInterval;
            verdictText = "PARITY_FAILED_EMPTY_INTERVAL";
            failedChecks.Add("empty-parity-interval-zero-signals-cannot-pass");
        }
        else
        {
            if (signalMismatchFraction > thresholds.MaxSignalMismatchFraction)
            {
                failedChecks.Add($"signal-mismatch-fraction-exceeded:{signalMismatchFraction.ToString("0.####", CultureInfo.InvariantCulture)}>{thresholds.MaxSignalMismatchFraction.ToString("0.####", CultureInfo.InvariantCulture)}");
            }
            if (slMismatches > 0)
            {
                failedChecks.Add($"stop-loss-divergence-count:{slMismatches}");
            }
            if (tpMismatches > 0)
            {
                failedChecks.Add($"take-profit-divergence-count:{tpMismatches}");
            }
            if (vetoMismatchFraction > thresholds.MaxLaneBCVetoMismatchFraction)
            {
                failedChecks.Add($"lane-bc-veto-mismatch-exceeded:{vetoMismatchFraction.ToString("0.####", CultureInfo.InvariantCulture)}>{thresholds.MaxLaneBCVetoMismatchFraction.ToString("0.####", CultureInfo.InvariantCulture)}");
            }

            verdict = failedChecks.Count == 0
                ? ShadowParityVerdict.Pass
                : ShadowParityVerdict.FailDivergenceExceeded;
            verdictText = verdict == ShadowParityVerdict.Pass
                ? "PARITY_VERIFIED_NO_EXECUTION_AUTHORITY"
                : "PARITY_FAILED_DIVERGENCE_EXCEEDED";
        }

        return new ShadowParityReport(
            ReportVersion,
            new UtcTimestamp(intervalStartUtc),
            new UtcTimestamp(intervalEndUtc),
            thresholds,
            shadow.Length,
            replay.Length,
            matchedPairs.Count,
            missingInReplay,
            missingInShadow,
            slCompared,
            slMismatches,
            maxSlBps,
            tpCompared,
            tpMismatches,
            maxTpBps,
            laneBCCompared,
            laneBCMismatches,
            signalMismatchFraction,
            vetoMismatchFraction,
            verdict,
            verdictText,
            AutomaticExecutionAllowed: false,
            new ImmutableValueList<string>(failedChecks),
            new ImmutableValueList<ShadowParityMismatch>(mismatches));
    }

    private static decimal ComputeDivergenceBps(decimal a, decimal b)
    {
        decimal denom = Math.Max(Math.Abs(a), Math.Abs(b));
        if (denom <= 0m)
        {
            return 0m;
        }
        return checked(Math.Abs(a - b) / denom * 10_000m);
    }

    private static string FormatDec(decimal? value) =>
        value?.ToString("0.########", CultureInfo.InvariantCulture) ?? "null";

    private static string FormatBool(bool? value) =>
        value is null ? "Unknown" : value.Value ? "Vetoed" : "Allowed";
}
