using System.Globalization;
using System.Text;
using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>
/// Stage 4 Shadow-to-Replay Parity CLI command and journal/replay projectors.
/// Reads live shadow SQLite read-only and compares signals, SL/TP levels, and Lane B/C vetoes
/// against quality-replay observations on the exact same UTC interval with fail-closed gating.
/// </summary>
public static class SignalShadowParityCommand
{
    public const string SubcommandName = "shadow-parity";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        string? journalPath = null;
        string? replayPath = null;
        string? startText = null;
        string? endText = null;
        string? outputDir = null;
        string? trialFilter = null;
        double maxSignalMismatch = 0.0;
        decimal maxLevelBps = 1.0m;
        double maxVetoMismatch = 0.0;
        int timestampToleranceSeconds = 0;

        try
        {
            if (args.Length < 12 || args[0] != SignalOnlyCommand.CommandName || args[1] != SubcommandName)
            {
                PrintUsage(error);
                return 2;
            }

            for (int i = 2; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length)
                {
                    PrintUsage(error);
                    return 2;
                }

                string flag = args[i];
                string val = args[i + 1];
                switch (flag)
                {
                    case "--journal": journalPath = val; break;
                    case "--replay-observations": replayPath = val; break;
                    case "--start": startText = val; break;
                    case "--end": endText = val; break;
                    case "--output": outputDir = val; break;
                    case "--trial": trialFilter = val; break;
                    case "--max-signal-mismatch": maxSignalMismatch = double.Parse(val, CultureInfo.InvariantCulture); break;
                    case "--max-level-bps": maxLevelBps = decimal.Parse(val, CultureInfo.InvariantCulture); break;
                    case "--max-veto-mismatch": maxVetoMismatch = double.Parse(val, CultureInfo.InvariantCulture); break;
                    case "--timestamp-tolerance-seconds": timestampToleranceSeconds = int.Parse(val, CultureInfo.InvariantCulture); break;
                    default:
                        PrintUsage(error);
                        return 2;
                }
            }

            if (string.IsNullOrWhiteSpace(journalPath) || string.IsNullOrWhiteSpace(replayPath)
                || string.IsNullOrWhiteSpace(startText) || string.IsNullOrWhiteSpace(endText)
                || string.IsNullOrWhiteSpace(outputDir))
            {
                PrintUsage(error);
                return 2;
            }

            DateTimeOffset startUtc = DateTimeOffset.Parse(startText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            DateTimeOffset endUtc = DateTimeOffset.Parse(endText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            string fullOutput = Path.GetFullPath(outputDir);
            if (File.Exists(fullOutput) || Directory.Exists(fullOutput))
            {
                throw new ArgumentException("A new isolated output directory is required.");
            }

            ShadowParityThresholds thresholds = new(
                maxSignalMismatch, maxLevelBps, maxVetoMismatch, timestampToleranceSeconds, requireNonEmptyInterval: true);

            ImmutableValueList<ShadowParitySignalRecord> shadowRecords = LoadShadowJournalRecords(journalPath, startUtc, endUtc);
            ImmutableValueList<SignalResearchObservation> replayObs = CoreJsonSerializer.Deserialize<ImmutableValueList<SignalResearchObservation>>(
                await File.ReadAllTextAsync(Path.GetFullPath(replayPath), cancellationToken).ConfigureAwait(false));
            ImmutableValueList<ShadowParitySignalRecord> replayRecords = ProjectReplayObservations(replayObs, trialFilter);

            ShadowParityReport report = ShadowReplayParityEvaluator.Compare(
                startUtc, endUtc, shadowRecords, replayRecords, thresholds);

            Directory.CreateDirectory(fullOutput);
            WriteReport(fullOutput, report);

            if (report.Verdict == ShadowParityVerdict.Pass)
            {
                output.WriteLine(
                    $"shadow-parity PASS; matched={report.MatchedSignalCount}; maxSlBps={report.MaxObservedStopLossBps.ToString("0.####", CultureInfo.InvariantCulture)}; maxTpBps={report.MaxObservedTakeProfitBps.ToString("0.####", CultureInfo.InvariantCulture)}; vetoMismatches={report.LaneBCMismatchCount}; execution=false");
                return 0;
            }

            error.WriteLine(
                $"shadow-parity FAIL ({report.VerdictText}); shadow={report.ShadowSignalCount}; replay={report.ReplaySignalCount}; matched={report.MatchedSignalCount}; mismatches={report.Mismatches.Count}; failedChecks={string.Join(",", report.FailedChecks)}");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or FormatException or InvalidOperationException)
        {
            error.WriteLine($"shadow-parity error ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    public static ImmutableValueList<ShadowParitySignalRecord> LoadShadowJournalRecords(
        string journalPath,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        using SqliteSignalJournalStore store = SqliteSignalJournalStore.OpenReadOnly(journalPath);
        ImmutableValueList<string> streams = store.ListStreamIds();

        List<ShadowParitySignalRecord> results = [];
        HashSet<(string Symbol, string Tf, SetupType Family, Direction Direction, DateTimeOffset CloseUtc)> publishedKeys = [];

        foreach (string streamId in streams)
        {
            SignalJournalSnapshot snapshot = store.Read(streamId);

            // 1. Committed published signals
            foreach (SignalJournalSignal entry in snapshot.Signals)
            {
                DateTimeOffset closeUtc = entry.Signal.BarInterval.CloseTime.Value;
                if (closeUtc < startUtc || closeUtc > endUtc)
                {
                    continue;
                }

                string symbol = entry.Signal.Identity.InstrumentId.Value;
                string tf = entry.Signal.Identity.SetupTimeframe;
                SetupType family = entry.Signal.Identity.Family;
                Direction direction = entry.Signal.Identity.Direction;

                publishedKeys.Add((symbol, tf, family, direction, closeUtc));
                bool? laneBCVetoed = entry.Evidence.MultiLaneInput is not null ? false : (bool?)false;
                results.Add(new ShadowParitySignalRecord(
                    "shadow-live",
                    symbol,
                    tf,
                    family,
                    direction,
                    entry.Signal.BarInterval.CloseTime,
                    entry.Signal.PriceLevels?.StopLoss,
                    entry.Signal.PriceLevels?.TakeProfit2,
                    laneBCVetoed,
                    entry.Evidence.QualityReasons,
                    entry.Signal.Identity.SignalId));
            }

            // 2. Lane B/C vetoed entries recorded in diagnostics
            foreach (SignalJournalDiagnostic diag in snapshot.Diagnostics)
            {
                if (diag.EntryEvaluations is null || diag.MarketState is null)
                {
                    continue;
                }

                DateTimeOffset closeUtc = diag.MarketState.Cursor.AsOf.Value;
                if (closeUtc < startUtc || closeUtc > endUtc)
                {
                    continue;
                }

                string symbol = diag.MarketState.InstrumentId.Value;
                string tf = diag.MarketState.SetupTimeframe;

                foreach (SignalEntryEvaluation eval in diag.EntryEvaluations)
                {
                    SignalEntryStage? qual = eval.Stages.FirstOrDefault(static s => StringComparer.Ordinal.Equals(s.Stage, "qualification"));
                    SignalEntryStage? conf = eval.Stages.FirstOrDefault(static s => StringComparer.Ordinal.Equals(s.Stage, "confirmation"));
                    if (conf is null || !StringComparer.Ordinal.Equals(conf.State, "Passed")
                        || qual is null || !StringComparer.Ordinal.Equals(qual.State, "Failed"))
                    {
                        continue;
                    }

                    if (publishedKeys.Contains((symbol, tf, eval.Family, eval.Direction, closeUtc)))
                    {
                        continue;
                    }

                    results.Add(new ShadowParitySignalRecord(
                        "shadow-live",
                        symbol,
                        tf,
                        eval.Family,
                        eval.Direction,
                        diag.MarketState.Cursor.AsOf,
                        stopLoss: null,
                        takeProfit: null,
                        laneBCVetoed: true,
                        qual.ReasonCodes,
                        diag.DiagnosticId));
                }
            }
        }

        return new ImmutableValueList<ShadowParitySignalRecord>(results);
    }

    public static ImmutableValueList<ShadowParitySignalRecord> ProjectReplayObservations(
        IReadOnlyList<SignalResearchObservation> observations,
        string? trialFilter = null)
    {
        ArgumentNullException.ThrowIfNull(observations);
        List<ShadowParitySignalRecord> projected = [];
        foreach (SignalResearchObservation obs in observations)
        {
            if (obs.Repeated)
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(trialFilter)
                && !StringComparer.Ordinal.Equals(obs.Trial, trialFilter))
            {
                continue;
            }

            bool? laneBCVetoed = obs.Reasons.Contains("ablation-lane-bc-rejected")
                ? true
                : obs.Reasons.Contains("ablation-lane-bc-coverage-unavailable")
                    ? null
                    : obs.Reasons.Contains("ablation-lane-bc-passed") || obs.GeometryState == TradePlanState.Ready
                        ? false
                        : null;

            projected.Add(new ShadowParitySignalRecord(
                "quality-replay",
                obs.Instrument,
                obs.SetupTimeframe,
                obs.Family,
                obs.Direction,
                obs.ConfirmedAt,
                obs.StopLoss,
                obs.TakeProfit,
                laneBCVetoed,
                obs.Reasons,
                obs.OpportunityId));
        }

        return new ImmutableValueList<ShadowParitySignalRecord>(projected);
    }

    public static void WriteReport(string root, ShadowParityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        SignalQualityStudyCommand.WriteImmutable(
            Path.Combine(root, "shadow-parity-report.json"),
            CoreJsonSerializer.Serialize(report));

        StringBuilder md = new();
        md.AppendLine("# Stage 4 — Shadow-to-Replay Parity Report");
        md.AppendLine();
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Verdict:** `{report.VerdictText}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Automatic Execution Allowed:** `{report.AutomaticExecutionAllowed}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Interval (UTC):** `{report.IntervalStartUtc.Value:O}` .. `{report.IntervalEndUtc.Value:O}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Signals:** shadow=`{report.ShadowSignalCount}`, replay=`{report.ReplaySignalCount}`, matched=`{report.MatchedSignalCount}`, missingInReplay=`{report.MissingInReplayCount}`, missingInShadow=`{report.MissingInShadowCount}`, mismatchFraction=`{report.SignalMismatchFraction:0.####}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **SL Parity:** compared=`{report.StopLossComparedCount}`, mismatches=`{report.StopLossMismatchCount}`, maxBps=`{report.MaxObservedStopLossBps:0.####}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **TP Parity:** compared=`{report.TakeProfitComparedCount}`, mismatches=`{report.TakeProfitMismatchCount}`, maxBps=`{report.MaxObservedTakeProfitBps:0.####}`");
        md.AppendLine(CultureInfo.InvariantCulture, $"- **Lane B/C Veto Parity:** compared=`{report.LaneBCComparedCount}`, mismatches=`{report.LaneBCMismatchCount}`, mismatchFraction=`{report.LaneBCVetoMismatchFraction:0.####}`");
        if (report.FailedChecks.Count > 0)
        {
            md.AppendLine(CultureInfo.InvariantCulture, $"- **Failed Checks:** `{string.Join("; ", report.FailedChecks)}`");
        }
        md.AppendLine();
        if (report.Mismatches.Count > 0)
        {
            md.AppendLine("| Kind | Symbol | TF | Family | Dir | BarCloseUtc | Shadow | Replay | Bps | Detail |");
            md.AppendLine("|---|---|---|---|---|---|---|---|---:|---|");
            foreach (ShadowParityMismatch m in report.Mismatches)
            {
                string bps = m.DivergenceBps?.ToString("0.####", CultureInfo.InvariantCulture) ?? "-";
                md.AppendLine(CultureInfo.InvariantCulture,
                    $"| {m.Kind} | {m.Symbol} | {m.SetupTimeframe} | {m.Family} | {m.Direction} | {m.BarCloseUtc.Value:O} | {m.ShadowValue ?? "-"} | {m.ReplayValue ?? "-"} | {bps} | {m.Detail} |");
            }
        }
        else
        {
            md.AppendLine("Zero divergences detected across signals, SL/TP levels, and Lane B/C vetoes.");
        }

        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "shadow-parity-summary.md"), md.ToString());
    }

    private static void PrintUsage(TextWriter error) =>
        error.WriteLine("Usage: signal-only shadow-parity --journal <signal-journal.sqlite> --replay-observations <observations.json> --start <utc-iso> --end <utc-iso> --output <new-isolated-directory> [--trial <id>] [--max-signal-mismatch <frac>] [--max-level-bps <bps>] [--max-veto-mismatch <frac>]");
}
