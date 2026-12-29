using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>
/// Read-only offline comparative replay command for Compression arms under price-context-v2 vs price-context-v4.
/// Never modifies live journals, starts transports, or submits orders.
/// </summary>
internal static class CompressionV4StudyCommand
{
    internal const string SubcommandName = "compression-v4-study";

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? archivesDir = null;
        string? nativeBarsPath = null;
        string? outputDir = null;

        switch (args)
        {
            case ["signal-only", SubcommandName, "--archives", var dir, "--output", var outDir]:
                archivesDir = dir;
                outputDir = outDir;
                break;
            case ["signal-only", SubcommandName, "--native-bars", var db, "--output", var outDir]:
                nativeBarsPath = db;
                outputDir = outDir;
                break;
            default:
                error.WriteLine($"Usage: signal-only {SubcommandName} (--archives <dir> | --native-bars <sqlite-path>) --output <dir>");
                return 2;
        }

        if (string.IsNullOrWhiteSpace(outputDir))
        {
            error.WriteLine("Output directory is required.");
            return 2;
        }

        try
        {
            string fullOutput = Path.GetFullPath(outputDir);
            Dictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol;
            string datasetLabel;

            if (archivesDir is not null)
            {
                string fullArchives = Path.GetFullPath(archivesDir);
                if (!Directory.Exists(fullArchives))
                    throw new DirectoryNotFoundException($"Archives directory not found: {fullArchives}");
                barsBySymbol = AcceptedBreakoutV2StudyCommand.LoadFromArchives(fullArchives, cancellationToken);
                datasetLabel = $"binance-archives:{Path.GetFileName(fullArchives.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}";
            }
            else
            {
                string fullDb = Path.GetFullPath(nativeBarsPath!);
                if (!File.Exists(fullDb))
                    throw new FileNotFoundException($"Native bars SQLite not found: {fullDb}");
                barsBySymbol = AcceptedBreakoutV2StudyCommand.LoadFromNativeBarsReadOnly(fullDb, cancellationToken);
                datasetLabel = $"okx-native-bars:{Path.GetFileName(fullDb)}";
            }

            CompressionV4StudyReport report = CompressionV4Replay.RunStudy(
                datasetLabel, barsBySymbol, CompressionV4Replay.DefaultArms, cancellationToken);

            Directory.CreateDirectory(fullOutput);
            File.WriteAllText(Path.Combine(fullOutput, "report.json"),
                JsonSerializer.Serialize(report, ReportJson), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(fullOutput, "summary.csv"),
                BuildSummaryCsv(report), new UTF8Encoding(false));

            output.WriteLine($"Dataset: {report.DatasetLabel} | Symbols: {report.SymbolCount} | Bars: {report.TotalHourlyBars} | Range: {report.DataStartUtc:yyyy-MM-dd}..{report.DataEndUtc:yyyy-MM-dd}");
            foreach (CompressionArmReport arm in report.Arms)
            {
                CompressionHtfDiagnostics d = arm.Diagnostics;
                decimal readyPct = d.TotalHourlyBars > 0 ? (decimal)d.ReadyHtfHours / d.TotalHourlyBars * 100m : 0m;
                PortfolioMetrics eq = arm.EqualWeight;
                PortfolioMetrics cn = arm.ClusterNormalized;
                PeriodSliceMetrics? h1 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H1");
                PeriodSliceMetrics? h2 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H2");
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {arm.Policy.ArmName,-34} | ready={readyPct,5:0.0}% comp={d.CompressedTransitions,4} cf={d.ConfirmedTransitions,4} | n={eq.ClosedTrades,4} WR={eq.WinRatePercent,5:0.0}% | EQ: Net={eq.SumNetPercent,+7:0.00}% Comp={eq.CompoundedReturnPercent,+6:0.00}% R={eq.SumR,+6:0.0} PF={eq.ProfitFactorR,4:0.00} DD={eq.MaxDrawdownR,5:0.0} | C1/N: R={cn.SumR,+6:0.0} PF={cn.ProfitFactorR,4:0.00} (pH1:{h1?.EqualWeight.SumR ?? 0m,+5:0.0} pH2:{h2?.EqualWeight.SumR ?? 0m,+5:0.0})"));
            }
            output.WriteLine($"Artifacts written to: {fullOutput}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            error.WriteLine($"{SubcommandName} failed ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    private static string BuildSummaryCsv(CompressionV4StudyReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("arm,context_version,entry,box_stop,be_pct,ready_htf_hours,total_hours,compressed,breakouts,confirmed,closed,active,wins,losses,wr_pct,eq_sum_net_pct,eq_avg_net_pct,eq_sum_r,eq_avg_r,eq_pf_r,eq_max_dd_r,eq_comp_ret_pct,c1n_sum_net_pct,c1n_sum_r,c1n_pf_r,c1n_max_dd_r,c1n_comp_ret_pct,period_h1_eq_r,period_h2_eq_r,period_h1_c1n_r,period_h2_c1n_r");
        foreach (CompressionArmReport arm in report.Arms)
        {
            CompressionV4Policy p = arm.Policy;
            CompressionHtfDiagnostics d = arm.Diagnostics;
            PortfolioMetrics eq = arm.EqualWeight;
            PortfolioMetrics cn = arm.ClusterNormalized;
            PeriodSliceMetrics? h1 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H1");
            PeriodSliceMetrics? h2 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H2");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{p.ArmName},{p.PriceContextVersion},{p.CompressionPolicy.Entry},{p.UseBoxExtremeStopFloor},{p.BreakevenTriggerPercent?.ToString(CultureInfo.InvariantCulture) ?? ""},{d.ReadyHtfHours},{d.TotalHourlyBars},{d.CompressedTransitions},{d.BreakoutTransitions},{d.ConfirmedTransitions},{eq.ClosedTrades},{eq.ActiveTrades},{eq.Wins},{eq.Losses},{eq.WinRatePercent:0.0000},{eq.SumNetPercent:0.0000},{eq.AvgNetPercent:0.0000},{eq.SumR:0.0000},{eq.AvgR:0.0000},{eq.ProfitFactorR:0.0000},{eq.MaxDrawdownR:0.0000},{eq.CompoundedReturnPercent:0.0000},{cn.SumNetPercent:0.0000},{cn.SumR:0.0000},{cn.ProfitFactorR:0.0000},{cn.MaxDrawdownR:0.0000},{cn.CompoundedReturnPercent:0.0000},{h1?.EqualWeight.SumR ?? 0m:0.0000},{h2?.EqualWeight.SumR ?? 0m:0.0000},{h1?.ClusterNormalized.SumR ?? 0m:0.0000},{h2?.ClusterNormalized.SumR ?? 0m:0.0000}"));
        }
        return sb.ToString();
    }
}
