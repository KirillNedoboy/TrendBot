using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>
/// Read-only offline independent audit command for the 3 frozen candidate strategies.
/// Supports Binance archives (+ optional official funding ZIPs) and OKX native-bars.sqlite (+ optional symbol subset).
/// Never modifies live journals, starts transports, or submits orders.
/// </summary>
internal static class StrategyValidationAuditCommand
{
    internal const string SubcommandName = "strategy-validation-audit";
    private const int MaximumFundingZipBytes = 4 * 1024 * 1024;
    private const int MaximumReceiptBytes = 16 * 1024;

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? archivesDir = null;
        string? fundingDir = null;
        string? nativeBarsPath = null;
        string? symbolsSubsetCsv = null;
        string? outputDir = null;

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--archives" when i + 1 < args.Length:
                    archivesDir = args[++i];
                    break;
                case "--funding-archives" when i + 1 < args.Length:
                    fundingDir = args[++i];
                    break;
                case "--native-bars" when i + 1 < args.Length:
                    nativeBarsPath = args[++i];
                    break;
                case "--symbols-subset" when i + 1 < args.Length:
                    symbolsSubsetCsv = args[++i];
                    break;
                case "--output" when i + 1 < args.Length:
                    outputDir = args[++i];
                    break;
                default:
                    error.WriteLine($"Unknown or incomplete option: {args[i]}");
                    error.WriteLine($"Usage: signal-only {SubcommandName} (--archives <dir> [--funding-archives <dir>] | --native-bars <sqlite-path> [--symbols-subset <csv>]) --output <dir>");
                    return 2;
            }
        }

        if ((archivesDir is null) == (nativeBarsPath is null) || string.IsNullOrWhiteSpace(outputDir))
        {
            error.WriteLine($"Usage: signal-only {SubcommandName} (--archives <dir> [--funding-archives <dir>] | --native-bars <sqlite-path> [--symbols-subset <csv>]) --output <dir>");
            return 2;
        }

        try
        {
            string fullOutput = Path.GetFullPath(outputDir);
            Dictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol;
            Dictionary<string, IReadOnlyList<ResearchFundingRateObservation>>? fundingBySymbol = null;
            string datasetLabel;
            string note;

            if (archivesDir is not null)
            {
                string fullArchives = Path.GetFullPath(archivesDir);
                if (!Directory.Exists(fullArchives))
                    throw new DirectoryNotFoundException($"Archives directory not found: {fullArchives}");
                barsBySymbol = AcceptedBreakoutV2StudyCommand.LoadFromArchives(fullArchives, cancellationToken);
                datasetLabel = $"binance-archives:{Path.GetFileName(fullArchives.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}";
                note = "RESEARCH/DEV SAMPLE (NOT untouched OOS): Binance 2024-12..2025-12 archives were previously used during variant selection.";

                if (fundingDir is not null)
                {
                    string fullFunding = Path.GetFullPath(fundingDir);
                    if (!Directory.Exists(fullFunding))
                        throw new DirectoryNotFoundException($"Funding archives directory not found: {fullFunding}");
                    fundingBySymbol = LoadFundingArchives(fullFunding, barsBySymbol.Keys, cancellationToken);
                }
            }
            else
            {
                string fullDb = Path.GetFullPath(nativeBarsPath!);
                if (!File.Exists(fullDb))
                    throw new FileNotFoundException($"Native bars SQLite not found: {fullDb}");
                barsBySymbol = AcceptedBreakoutV2StudyCommand.LoadFromNativeBarsReadOnly(fullDb, cancellationToken);
                string subsetLabel = "all";
                if (!string.IsNullOrWhiteSpace(symbolsSubsetCsv))
                {
                    var allowed = symbolsSubsetCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(static s => s.ToUpperInvariant())
                        .ToHashSet(StringComparer.Ordinal);
                    barsBySymbol = barsBySymbol
                        .Where(kv => allowed.Contains(kv.Key))
                        .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
                    if (barsBySymbol.Count == 0)
                        throw new InvalidDataException($"Symbols subset matched no streams: {symbolsSubsetCsv}");
                    subsetLabel = $"subset-{barsBySymbol.Count}";
                }
                datasetLabel = $"okx-native-bars:{Path.GetFileName(fullDb)}:{subsetLabel}";
                note = "RESEARCH/DEV SAMPLE (NOT untouched OOS): OKX 2026-11..2026-12 native-bars were previously used during variant selection; funding/OI archives unavailable offline.";
            }

            StrategyValidationAuditReport report = StrategyValidationAudit.RunAudit(
                datasetLabel, barsBySymbol, fundingBySymbol, isUntouchedOos: false, note, cancellationToken);

            Directory.CreateDirectory(fullOutput);
            // Write compact summary report without embedding full per-trade arrays in top-level summary CSV; trades go to trades.csv.
            File.WriteAllText(Path.Combine(fullOutput, "report.json"),
                JsonSerializer.Serialize(report, ReportJson), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(fullOutput, "summary.csv"),
                BuildSummaryCsv(report), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(fullOutput, "trades.csv"),
                BuildTradesCsv(report), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(fullOutput, "portfolios.csv"),
                BuildPortfoliosCsv(report), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(fullOutput, "exclusions.csv"),
                BuildExclusionsCsv(report), new UTF8Encoding(false));

            output.WriteLine($"Dataset: {report.DatasetLabel} | OOS={report.IsUntouchedOos} | Syms={report.SymbolCount} | Bars={report.TotalHourlyBars} | Range={report.DataStartUtc:yyyy-MM-ddTHH:mmZ}..{report.DataEndUtc:yyyy-MM-ddTHH:mmZ}");
            decimal v2Ready = report.CompressionV2Diagnostics.TotalHourlyBars > 0
                ? (decimal)report.CompressionV2Diagnostics.ReadyHtfHours / report.CompressionV2Diagnostics.TotalHourlyBars * 100m : 0m;
            decimal v4Ready = report.CompressionV4Diagnostics.TotalHourlyBars > 0
                ? (decimal)report.CompressionV4Diagnostics.ReadyHtfHours / report.CompressionV4Diagnostics.TotalHourlyBars * 100m : 0m;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  HTF Ready: v2={v2Ready:0.0}% ({report.CompressionV2Diagnostics.ReadyHtfHours}/{report.CompressionV2Diagnostics.TotalHourlyBars}) | v4={v4Ready:0.0}% ({report.CompressionV4Diagnostics.ReadyHtfHours}/{report.CompressionV4Diagnostics.TotalHourlyBars})"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  Baseline {report.BaselineAcceptedBreakoutV1.Variant}: n={report.BaselineAcceptedBreakoutV1.EqualWeight.ClosedTrades} EQ R={report.BaselineAcceptedBreakoutV1.EqualWeight.SumR:+0.0;-0.0;0.0} Net={report.BaselineAcceptedBreakoutV1.EqualWeight.SumNetPercent:+0.0;-0.0;0.0}% Comp={report.BaselineAcceptedBreakoutV1.EqualWeight.CompoundedReturnPercent:+0.0;-0.0;0.0}% | C1N R={report.BaselineAcceptedBreakoutV1.ClusterNormalized.SumR:+0.0;-0.0;0.0}"));

            foreach (StrategyAuditResult s in report.Strategies)
            {
                PortfolioMetrics eq = s.EqualWeight;
                PortfolioMetrics cn = s.ClusterNormalized;
                PortfolioMetrics em = s.ExposureMatchedEqualWeight;
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {s.StrategyId,-38} | n={eq.ClosedTrades,3} WR={eq.WinRatePercent,5:0.0}% | EQ: R={eq.SumR,+6:0.0} PF={eq.ProfitFactorR,4:0.00} DD={eq.MaxDrawdownR,4:0.0}R Net={eq.SumNetPercent,+7:0.0}% Comp={eq.CompoundedReturnPercent,+6:0.0}% | C1N: R={cn.SumR,+6:0.0} PF={cn.ProfitFactorR,4:0.00} DD={cn.MaxDrawdownR,4:0.0}R | ExpMatchEQ: R={em.SumR,+6:0.0} PF={em.ProfitFactorR,4:0.00} | BootP+={s.Bootstrap.ClusterNormalized.ProbPositivePercent,4:0.0}%"));
                if (s.Funding is { } f)
                {
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"    Funding: trades={f.TradesWithFunding} events={f.TotalFundingEvents} effR={f.TotalFundingEffectR:+0.00;-0.00;0.00}R | EQ+F R={f.EqualWeightWithFunding.SumR:+0.0;-0.0;0.0} | C1N+F R={f.ClusterNormalizedWithFunding.SumR:+0.0;-0.0;0.0}"));
                }
            }

            foreach (CombinedPortfolioAudit cp in report.CombinedPortfolios)
            {
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  PORTFOLIO {cp.PortfolioLabel} | RB-Norm: R={cp.RiskBudgetNormalized.SumR,+6:0.0} PF={cp.RiskBudgetNormalized.ProfitFactorR,4:0.00} DD={cp.RiskBudgetNormalized.MaxDrawdownR,4:0.0}R Comp={cp.RiskBudgetNormalized.CompoundedReturnPercent,+6:0.0}% | maxPos={cp.MaxConcurrentPositions} maxRisk={cp.MaxConcurrentRiskUnits:0.00} overlaps={cp.SameSymbolSameSideOverlaps} opp={cp.SameSymbolOppositeConflicts}"));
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

    private static Dictionary<string, IReadOnlyList<ResearchFundingRateObservation>> LoadFundingArchives(
        string fundingDir,
        IEnumerable<string> approvedSymbols,
        CancellationToken cancellationToken)
    {
        var symbolSet = approvedSymbols.ToHashSet(StringComparer.Ordinal);
        var filesBySymbol = new Dictionary<string, List<(DateOnly Month, string ZipPath)>>(StringComparer.Ordinal);

        foreach (string zipPath in Directory.EnumerateFiles(fundingDir, "*-fundingRate-*.zip", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileNameWithoutExtension(zipPath);
            string[] parts = name.Split('-');
            if (parts.Length != 4 || parts[1] != "fundingRate")
                continue;
            string symbol = parts[0];
            if (!symbolSet.Contains(symbol))
                continue;
            if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int year)
                || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int month))
                continue;
            if (!filesBySymbol.TryGetValue(symbol, out var list))
            {
                list = [];
                filesBySymbol[symbol] = list;
            }
            list.Add((new DateOnly(year, month, 1), zipPath));
        }

        var result = new Dictionary<string, IReadOnlyList<ResearchFundingRateObservation>>(StringComparer.Ordinal);
        foreach ((string symbol, var entries) in filesBySymbol.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new List<ResearchFundingRateObservation>();
            foreach ((DateOnly month, string zipPath) in entries.OrderBy(static e => e.Month))
            {
                string fileName = Path.GetFileName(zipPath);
                string expectedRelative = $"data/futures/um/monthly/fundingRate/{symbol}/{fileName}";
                string receiptPath = zipPath + ".receipt.json";
                ArchiveFundingCapture receipt = CoreJsonSerializer.Deserialize<ArchiveFundingCapture>(
                    Encoding.UTF8.GetString(ReadBounded(receiptPath, MaximumReceiptBytes)));
                if (receipt.RelativePath != expectedRelative || receipt.State != "Verified" || receipt.Sha256 is null)
                    throw new InvalidDataException($"Invalid funding receipt for {fileName}.");
                byte[] payload = ReadBounded(zipPath, MaximumFundingZipBytes);
                string actualSha = Convert.ToHexStringLower(SHA256.HashData(payload));
                if (!string.Equals(actualSha, receipt.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 mismatch for funding archive {fileName}.");
                rows.AddRange(BinanceArchiveFundingRates.Parse(payload, symbol, month));
            }
            rows.Sort(static (a, b) => a.SettlementTime.Value.CompareTo(b.SettlementTime.Value));
            result[symbol] = rows;
        }
        return result;
    }

    private static string BuildSummaryCsv(StrategyValidationAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("strategy_id,closed,wins,losses,wr_pct,eq_sum_r,eq_avg_r,eq_pf_r,eq_max_dd_r,eq_sum_net_pct,eq_comp_ret_pct,eq_max_eq_dd_pct,eq_cost_drag_r,c1n_sum_r,c1n_avg_r,c1n_pf_r,c1n_max_dd_r,c1n_sum_net_pct,c1n_comp_ret_pct,c1n_eff_clusters,exp_match_eq_sum_r,exp_match_eq_pf_r,boot_c1n_p05_r,boot_c1n_p50_r,boot_c1n_p95_r,boot_c1n_prob_pos_pct,funding_eq_r,funding_c1n_r");
        foreach (StrategyAuditResult s in report.Strategies)
        {
            PortfolioMetrics eq = s.EqualWeight;
            PortfolioMetrics cn = s.ClusterNormalized;
            PortfolioMetrics em = s.ExposureMatchedEqualWeight;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{s.StrategyId},{eq.ClosedTrades},{eq.Wins},{eq.Losses},{eq.WinRatePercent:0.0000},{eq.SumR:0.0000},{eq.AvgR:0.0000},{eq.ProfitFactorR:0.0000},{eq.MaxDrawdownR:0.0000},{eq.SumNetPercent:0.0000},{eq.CompoundedReturnPercent:0.0000},{eq.MaxEquityDrawdownPercent:0.0000},{eq.TotalCostDragR:0.0000},{cn.SumR:0.0000},{cn.AvgR:0.0000},{cn.ProfitFactorR:0.0000},{cn.MaxDrawdownR:0.0000},{cn.SumNetPercent:0.0000},{cn.CompoundedReturnPercent:0.0000},{cn.EffectiveClusters:0.0000},{em.SumR:0.0000},{em.ProfitFactorR:0.0000},{s.Bootstrap.ClusterNormalized.P05R:0.0000},{s.Bootstrap.ClusterNormalized.P50R:0.0000},{s.Bootstrap.ClusterNormalized.P95R:0.0000},{s.Bootstrap.ClusterNormalized.ProbPositivePercent:0.0000},{s.Funding?.EqualWeightWithFunding.SumR.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""},{s.Funding?.ClusterNormalizedWithFunding.SumR.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""}"));
        }
        return sb.ToString();
    }

    private static string BuildTradesCsv(StrategyValidationAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("strategy_id,signal_id,symbol,side,decision_utc,entry_utc,exit_utc,entry_price,initial_stop,exit_price,risk_pct,gross_pct,net_pct,net_r,mfe_pct,mae_pct,state,reason,be_triggered,cluster_size,cluster_weight");
        foreach (StrategyAuditResult s in report.Strategies)
        {
            foreach (AuditTradeRecord t in s.Trades)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{t.StrategyId},{t.SignalId},{t.Symbol},{t.Side},{t.DecisionUtc:O},{t.EntryUtc?.ToString("O") ?? ""},{t.ExitUtc?.ToString("O") ?? ""},{Fmt(t.EntryPrice)},{t.InitialStop},{Fmt(t.ExitPrice)},{Fmt(t.RiskPercent)},{Fmt(t.GrossPercent)},{Fmt(t.NetPercent)},{Fmt(t.NetR)},{t.MfePercent:0.0000},{t.MaePercent:0.0000},{t.State},{t.Reason},{t.BreakevenTriggered},{t.ClusterSize},{t.ClusterWeight:0.000000}"));
            }
        }
        return sb.ToString();
    }

    private static string BuildPortfoliosCsv(StrategyValidationAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("portfolio,closed,eq_sum_r,eq_pf_r,eq_max_dd_r,cross_c1n_sum_r,cross_c1n_pf_r,cross_c1n_max_dd_r,rb_sum_r,rb_pf_r,rb_max_dd_r,rb_comp_ret_pct,rb_max_eq_dd_pct,rb_funding_sum_r,max_concurrent_pos,max_concurrent_risk,same_side_overlaps,opposite_conflicts,multi_cluster_events");
        foreach (CombinedPortfolioAudit cp in report.CombinedPortfolios)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{cp.PortfolioLabel},{cp.EqualWeight.ClosedTrades},{cp.EqualWeight.SumR:0.0000},{cp.EqualWeight.ProfitFactorR:0.0000},{cp.EqualWeight.MaxDrawdownR:0.0000},{cp.CrossStrategyClusterNormalized.SumR:0.0000},{cp.CrossStrategyClusterNormalized.ProfitFactorR:0.0000},{cp.CrossStrategyClusterNormalized.MaxDrawdownR:0.0000},{cp.RiskBudgetNormalized.SumR:0.0000},{cp.RiskBudgetNormalized.ProfitFactorR:0.0000},{cp.RiskBudgetNormalized.MaxDrawdownR:0.0000},{cp.RiskBudgetNormalized.CompoundedReturnPercent:0.0000},{cp.RiskBudgetNormalized.MaxEquityDrawdownPercent:0.0000},{cp.RiskBudgetNormalizedWithFunding?.SumR.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""},{cp.MaxConcurrentPositions},{cp.MaxConcurrentRiskUnits:0.0000},{cp.SameSymbolSameSideOverlaps},{cp.SameSymbolOppositeConflicts},{cp.MultiClusterEvents}"));
        }
        return sb.ToString();
    }

    private static string BuildExclusionsCsv(StrategyValidationAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("strategy_id,kind,excluded,closed,eq_sum_r,eq_pf_r,c1n_sum_r,c1n_pf_r");
        foreach (StrategyAuditResult s in report.Strategies)
        {
            foreach (ExclusionAudit e in s.LeaveOneSymbolOut)
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{s.StrategyId},LOSO,{e.ExcludedLabel},{e.EqualWeight.ClosedTrades},{e.EqualWeight.SumR:0.0000},{e.EqualWeight.ProfitFactorR:0.0000},{e.ClusterNormalized.SumR:0.0000},{e.ClusterNormalized.ProfitFactorR:0.0000}"));
            foreach (ExclusionAudit e in s.LeaveTwoSymbolsOut)
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{s.StrategyId},LTSO,{e.ExcludedLabel},{e.EqualWeight.ClosedTrades},{e.EqualWeight.SumR:0.0000},{e.EqualWeight.ProfitFactorR:0.0000},{e.ClusterNormalized.SumR:0.0000},{e.ClusterNormalized.ProfitFactorR:0.0000}"));
            foreach (TopTradeRemovalAudit tr in s.TopTradeRemovals)
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"{s.StrategyId},TOP-{tr.RemovedCount},{tr.RemovedSumR:0.0000}R,{tr.EqualWeight.ClosedTrades},{tr.EqualWeight.SumR:0.0000},{tr.EqualWeight.ProfitFactorR:0.0000},{tr.ClusterNormalized.SumR:0.0000},{tr.ClusterNormalized.ProfitFactorR:0.0000}"));
        }
        return sb.ToString();
    }

    private static string Fmt(decimal? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static byte[] ReadBounded(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length <= 0 || info.Length > maxBytes)
            throw new InvalidDataException($"Missing, linked or oversized file: {info.Name}");
        return File.ReadAllBytes(path);
    }
}
