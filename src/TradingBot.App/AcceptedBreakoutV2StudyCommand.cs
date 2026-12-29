using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>
/// Read-only offline comparative replay command for accepted-close-breakout vs accepted-close-breakout-v2.
/// Never modifies live journals, starts transports, or submits orders.
/// </summary>
internal static class AcceptedBreakoutV2StudyCommand
{
    internal const string SubcommandName = "accepted-breakout-v2-study";
    private const int MaximumZipBytes = 16 * 1024 * 1024;
    private const int MaximumReceiptBytes = 16 * 1024;

    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private sealed record LedgerPayload(int FormatVersion, string Symbol, BinanceKline Kline,
        BinanceKlineSourceMetadata SourceMetadata);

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
                barsBySymbol = LoadFromArchives(fullArchives, cancellationToken);
                datasetLabel = $"binance-archives:{Path.GetFileName(fullArchives.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}";
            }
            else
            {
                string fullDb = Path.GetFullPath(nativeBarsPath!);
                if (!File.Exists(fullDb))
                    throw new FileNotFoundException($"Native bars SQLite not found: {fullDb}");
                barsBySymbol = LoadFromNativeBarsReadOnly(fullDb, cancellationToken);
                datasetLabel = $"okx-native-bars:{Path.GetFileName(fullDb)}";
            }

            AcceptedBreakoutV2StudyReport report = AcceptedBreakoutV2Replay.RunStudy(
                datasetLabel, barsBySymbol, AcceptedBreakoutV2Replay.DefaultArms, cancellationToken);

            Directory.CreateDirectory(fullOutput);
            string reportPath = Path.Combine(fullOutput, "report.json");
            string csvPath = Path.Combine(fullOutput, "summary.csv");

            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, ReportJson), new UTF8Encoding(false));
            File.WriteAllText(csvPath, BuildSummaryCsv(report), new UTF8Encoding(false));

            output.WriteLine($"Dataset: {report.DatasetLabel} | Symbols: {report.SymbolCount} | Bars: {report.TotalHourlyBars} | Range: {report.DataStartUtc:yyyy-MM-dd}..{report.DataEndUtc:yyyy-MM-dd}");
            foreach (ArmReport arm in report.Arms)
            {
                PortfolioMetrics eq = arm.EqualWeight;
                PortfolioMetrics cn = arm.ClusterNormalized;
                PeriodSliceMetrics? h1 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H1");
                PeriodSliceMetrics? h2 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H2");
                output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {arm.Policy.VariantName,-38} | n={eq.ClosedTrades,4} WR={eq.WinRatePercent,5:0.0}% | EQ: Net={eq.SumNetPercent,+7:0.00}% Comp={eq.CompoundedReturnPercent,+6:0.00}% R={eq.SumR,+6:0.0} PF={eq.ProfitFactorR,4:0.00} DD={eq.MaxDrawdownR,5:0.0} | C1/N: Net={cn.SumNetPercent,+7:0.00}% Comp={cn.CompoundedReturnPercent,+6:0.00}% R={cn.SumR,+6:0.0} PF={cn.ProfitFactorR,4:0.00} DD={cn.MaxDrawdownR,5:0.0} (pH1:{h1?.ClusterNormalized.SumR ?? 0m,+5:0.0} pH2:{h2?.ClusterNormalized.SumR ?? 0m,+5:0.0})"));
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

    internal static Dictionary<string, IReadOnlyList<ScreenerBar>> LoadFromArchives(
        string archivesDir,
        CancellationToken cancellationToken)
    {
        var filesBySymbol = new Dictionary<string, List<(DateOnly Month, string ZipPath)>>(StringComparer.Ordinal);
        foreach (string zipPath in Directory.EnumerateFiles(archivesDir, "*-1h-*.zip", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileNameWithoutExtension(zipPath);
            string[] parts = name.Split('-');
            if (parts.Length != 4 || parts[1] != "1h")
                continue;
            string symbol = parts[0];
            if (!FourHourUniverse.IsApprovedSymbol(symbol))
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

        if (filesBySymbol.Count == 0)
            throw new InvalidDataException($"No approved *-1h-YYYY-MM.zip archives found in {archivesDir}.");

        var result = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal);
        foreach ((string symbol, var entries) in filesBySymbol.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = new List<ArchiveKline>();
            foreach ((DateOnly month, string zipPath) in entries.OrderBy(static e => e.Month))
            {
                string fileName = Path.GetFileName(zipPath);
                string expectedRelative = $"data/futures/um/monthly/klines/{symbol}/1h/{fileName}";
                string receiptPath = zipPath + ".receipt.json";
                byte[] receiptBytes = ReadBounded(receiptPath, MaximumReceiptBytes);
                ArchiveCapture receipt = CoreJsonSerializer.Deserialize<ArchiveCapture>(Encoding.UTF8.GetString(receiptBytes));
                if (receipt.RelativePath != expectedRelative || receipt.State != "Verified" || receipt.Sha256 is null)
                    throw new InvalidDataException($"Invalid receipt for {fileName}.");
                byte[] payload = ReadBounded(zipPath, MaximumZipBytes);
                string actualSha = Convert.ToHexStringLower(SHA256.HashData(payload));
                if (!string.Equals(actualSha, receipt.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 mismatch for {fileName}.");
                ImmutableValueList<ArchiveKline> parsed = BinanceArchiveKlines.Parse(payload, symbol, "1h", month);
                rows.AddRange(parsed);
            }

            rows.Sort(static (a, b) => a.OpenMilliseconds.CompareTo(b.OpenMilliseconds));
            var bars = new List<ScreenerBar>(rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                ArchiveKline row = rows[i];
                if (i > 0 && rows[i - 1].ExchangeCloseMilliseconds + 1 != row.OpenMilliseconds)
                    throw new InvalidDataException($"Hourly gap detected for {symbol} at {row.OpenMilliseconds}.");
                UtcTimestamp open = new(DateTimeOffset.FromUnixTimeMilliseconds(row.OpenMilliseconds));
                UtcTimestamp close = new(DateTimeOffset.FromUnixTimeMilliseconds(row.ExchangeCloseMilliseconds + 1));
                Bar bar = new($"archive:{symbol}:1h:{row.OpenMilliseconds}", new(symbol), close, open, close,
                    new(row.Open), new(row.High), new(row.Low), new(row.Close), new(row.Volume));
                bars.Add(new("official-binance-archive", bar, row.QuoteVolume, close, close, i + 1L));
            }
            result[symbol] = bars;
        }

        return result;
    }

    internal static Dictionary<string, IReadOnlyList<ScreenerBar>> LoadFromNativeBarsReadOnly(
        string sqlitePath,
        CancellationToken cancellationToken)
    {
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.OpenReadOnly(sqlitePath, commandTimeoutSeconds: 5);
        var result = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal);

        foreach (string symbol in FourHourUniverse.AllSymbols.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string stream = SignalOnlyStreamId.For(symbol, "1h");
            NativeBarInputLedgerSnapshot snapshot = ledger.Read(stream);
            if (snapshot.Receipts.Count == 0)
                continue;

            var hours = new List<(Bar Bar, decimal Quote)>();
            foreach (NativeBarInputLedgerReceipt receipt in snapshot.Receipts)
            {
                if (receipt.Status is NativeBarInputReceiptStatus.Invalid or NativeBarInputReceiptStatus.Correction)
                    throw new InvalidDataException($"Invalid or corrected receipt in {stream} at seq {receipt.IntakeSequence}.");
                if (receipt.Status == NativeBarInputReceiptStatus.Duplicate)
                    continue;
                LedgerPayload? input = JsonSerializer.Deserialize<LedgerPayload>(receipt.PayloadJson, ReceiptJson);
                if (input is not { FormatVersion: 1 } || input.Symbol != symbol || input.Kline.Timeframe is not ("1h" or "4h"))
                    throw new InvalidDataException($"Unexpected receipt payload in {stream} at seq {receipt.IntakeSequence}.");
                if (input.Kline.Timeframe == "4h")
                    continue;
                var evaluated = BinanceKlineIngestionBoundary.Evaluate(symbol, input.Kline, input.SourceMetadata);
                if (evaluated.CoreBar is not { } bar)
                    throw new InvalidDataException($"Invalid kline bar in {stream} at seq {receipt.IntakeSequence}.");
                hours.Add((bar, input.Kline.QuoteAssetVolume));
            }

            if (hours.Count == 0)
                continue;

            hours.Sort(static (a, b) => a.Bar.OpenTime.Value.CompareTo(b.Bar.OpenTime.Value));
            var modeled = new List<ScreenerBar>(hours.Count);
            for (int i = 0; i < hours.Count; i++)
            {
                var hour = hours[i];
                if (modeled.Count > 0 && modeled[^1].CloseTime != hour.Bar.OpenTime)
                    throw new InvalidDataException($"Hourly gap detected in {stream} at {hour.Bar.OpenTime.Value:O}.");
                // Match ConfirmedBreakoutObserver modelCloseOrder: true so baseline reproduces unified_variant_trades.
                modeled.Add(new(stream, hour.Bar, hour.Quote, hour.Bar.CloseTime, hour.Bar.CloseTime, i + 1L));
            }

            result[symbol] = modeled;
        }

        if (result.Count == 0)
            throw new InvalidDataException($"No hourly streams found in {sqlitePath}.");
        return result;
    }

    private static string BuildSummaryCsv(AcceptedBreakoutV2StudyReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("variant,htf_filter,be_trigger_pct,closed,active,wins,losses,wr_pct,eq_sum_net_pct,eq_avg_net_pct,eq_gross_profit_pct,eq_gross_loss_pct,eq_sum_r,eq_avg_r,eq_pf_r,eq_max_dd_r,eq_cost_drag_pct,eq_cost_drag_r,eq_comp_ret_pct,eq_max_eq_dd_pct,c1n_sum_net_pct,c1n_avg_net_pct,c1n_sum_r,c1n_avg_r,c1n_pf_r,c1n_max_dd_r,c1n_comp_ret_pct,c1n_max_eq_dd_pct,c1n_eff_clusters,period_h1_c1n_r,period_h2_c1n_r,period_h1_eq_r,period_h2_eq_r");
        foreach (ArmReport arm in report.Arms)
        {
            PortfolioMetrics eq = arm.EqualWeight;
            PortfolioMetrics cn = arm.ClusterNormalized;
            PeriodSliceMetrics? h1 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H1");
            PeriodSliceMetrics? h2 = arm.EqualHalves.FirstOrDefault(static s => s.Label == "Period-H2");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{arm.Policy.VariantName},{arm.Policy.HtfFilter},{arm.Policy.BreakevenTriggerPercent?.ToString(CultureInfo.InvariantCulture) ?? ""},{eq.ClosedTrades},{eq.ActiveTrades},{eq.Wins},{eq.Losses},{eq.WinRatePercent:0.0000},{eq.SumNetPercent:0.0000},{eq.AvgNetPercent:0.0000},{eq.GrossProfitPercent:0.0000},{eq.GrossLossPercent:0.0000},{eq.SumR:0.0000},{eq.AvgR:0.0000},{eq.ProfitFactorR:0.0000},{eq.MaxDrawdownR:0.0000},{eq.TotalCostDragPercent:0.0000},{eq.TotalCostDragR:0.0000},{eq.CompoundedReturnPercent:0.0000},{eq.MaxEquityDrawdownPercent:0.0000},{cn.SumNetPercent:0.0000},{cn.AvgNetPercent:0.0000},{cn.SumR:0.0000},{cn.AvgR:0.0000},{cn.ProfitFactorR:0.0000},{cn.MaxDrawdownR:0.0000},{cn.CompoundedReturnPercent:0.0000},{cn.MaxEquityDrawdownPercent:0.0000},{cn.EffectiveClusters:0.0000},{h1?.ClusterNormalized.SumR ?? 0m:0.0000},{h2?.ClusterNormalized.SumR ?? 0m:0.0000},{h1?.EqualWeight.SumR ?? 0m:0.0000},{h2?.EqualWeight.SumR ?? 0m:0.0000}"));
        }
        return sb.ToString();
    }

    private static byte[] ReadBounded(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length <= 0 || info.Length > maxBytes)
            throw new InvalidDataException($"Missing, linked or oversized file: {info.Name}");
        return File.ReadAllBytes(path);
    }
}
