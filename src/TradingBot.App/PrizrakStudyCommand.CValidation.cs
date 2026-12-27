using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    private const int ValidationCellCount = (1 + 2 * 3 * 3) * 3 * 3;

    internal static StudyPeriod? ValidationPeriod(string name) => name switch
    {
        "parity" => Development,
        "forward" => new(name, new(2025, 10, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            "78b24cbf48452ed8c4c0e9b87a842a6f5a5be13df197c33e18e82ddd1a4d9c85"),
        "2022" => new(name, new(2022, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2023, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "9cdb6d13fea2b9475c1389bce11c7a0a26a38361d38419df4f5e1da65c1ccf9c"),
        "2023" => new(name, new(2023, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "093fe706692039658b7d7ea8c21b4dff71935d8add42c1098537e16eb24ba22a"),
        "2024" => new(name, new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "24333557d914d8616eef312db36cd7c62163d71b0c40d2168dea7b7ac3062e0a"),
        _ => null
    };

    private static void RequireValidationFilters(IReadOnlyDictionary<string, ResearchSymbolFilters> filters)
    {
        if (filters["BTCUSDT"] != new ResearchSymbolFilters(0.1m, 0.001m, 0.001m, 100m)
            || filters["ETHUSDT"] != new ResearchSymbolFilters(0.01m, 0.001m, 0.001m, 20m)
            || filters["SOLUSDT"] != new ResearchSymbolFilters(0.01m, 0.01m, 0.01m, 5m)
            || filters["BNBUSDT"] != new ResearchSymbolFilters(0.01m, 0.01m, 0.01m, 5m)
            || filters["XRPUSDT"] != new ResearchSymbolFilters(0.0001m, 0.1m, 0.1m, 5m))
            throw new InvalidDataException("Symbol filters differ from the original C study.");
    }

    internal static void RequireCValidation(PrizrakCValidationReport report, StudyPeriod period)
    {
        if (report.StartUtc != period.EntryStart || report.EndUtc != period.EntryEnd
            || report.InitialEquity != 10_000m || !report.Symbols.SequenceEqual(Symbols.Order(StringComparer.Ordinal))
            || report.Cells.Count != ValidationCellCount)
            throw new InvalidDataException("Unexpected validation period, capital, symbols or scenario count.");

        var seen = new HashSet<(int Mask, string Direction, decimal Offset, int Lifetime, decimal Stress)>();
        foreach (PrizrakCValidationCell cell in report.Cells)
        {
            PrizrakRun run = cell.Run;
            bool validOrder = cell.Mask switch
            {
                0 => cell.OffsetAtr == 0m && cell.LifetimeHours == 0,
                24 or 25 => cell.OffsetAtr is 0.10m or 0.25m or 0.50m && cell.LifetimeHours is 1 or 2 or 4,
                _ => false
            };
            if (!validOrder || cell.Direction is not ("both" or "long" or "short")
                || run.Family != "C" || run.Exit != "common" || run.Stress is not (1m or 1.5m or 2m)
                || !seen.Add((cell.Mask, cell.Direction, cell.OffsetAtr, cell.LifetimeHours, run.Stress))
                || run.HourlyEquity.Count != (period.DataEnd - period.EntryStart).TotalHours + 1
                || cell.SubmittedUtc.Count != run.Trades.Count || run.Candidates != run.Trades.Count + run.Skipped.Values.Sum())
                throw new InvalidDataException("Incomplete or inconsistent C validation scenario.");

            for (int i = 0; i < run.Trades.Count; i++)
            {
                PrizrakTrade trade = run.Trades[i];
                DateTimeOffset submitted = cell.SubmittedUtc[i];
                if (submitted < report.StartUtc || submitted > trade.EntryUtc || trade.EntryUtc >= report.EndUtc
                    || (cell.Mask == 0 ? submitted != trade.EntryUtc : trade.EntryUtc >= submitted.AddHours(cell.LifetimeHours))
                    || trade.ExitUtc < trade.EntryUtc || trade.ExitUtc > trade.EntryUtc.AddHours(PrizrakComparison.MaximumHours)
                    || trade.Side is not ("Long" or "Short") || (cell.Direction == "long" && trade.Side != "Long")
                    || (cell.Direction == "short" && trade.Side != "Short"))
                    throw new InvalidDataException("Trade violates submission, entry, holding or direction constraints.");
            }
        }
    }

    internal static string Summary(PrizrakCValidationReport report)
    {
        StringBuilder csv = new("mask,flags,direction,offsetAtr,lifetimeHours," + CRunColumns);
        foreach (PrizrakCValidationCell cell in report.Cells)
        {
            string dimensions = string.Create(CultureInfo.InvariantCulture,
                $"{cell.Direction},{cell.OffsetAtr},{cell.LifetimeHours},");
            AppendCRow(csv, cell.Mask, cell.Run, dimensions);
        }
        return csv.ToString();
    }

    private static void AddSupplementDetails(JsonObject root, StudyPeriod period)
    {
        if (period.HasDailySupplement)
        {
            root["dailyDatasetSha256"] = DailyDatasetSha256;
            root["dailySupplement"] = "20 daily ZIPs after the monthly archives, sorted by relative path. SOLUSDT and XRPUSDT 1h and 4h on 2022-02-26 through 2022-02-28 and 2022-04-01 through 2022-04-02. No overlap or interpolation.";
            root["fundingTransition"] = "SOLUSDT 2022-11-10 UTC: the 00:00 settlement reports 4h and the 04:00 settlement reports 2h. All 165 November records are preserved. No 02:00 settlement was imputed.";
        }
    }

    internal static string AddCValidationProtocol(string manifest, StudyPeriod period)
    {
        JsonObject root = JsonNode.Parse(manifest)!.AsObject();
        root["period"] = period.Name;
        root["disjointFromCSelection"] = period != Development;
        root["frozenProtocol"] = "docs/research/PRIZRAK_C_VALIDATION_PROTOCOL.md";
        root["frozenProtocolSha256"] = "7e0c09806c5078fd211e75d173406c9002db2d9ac55b4855e7649375c5a70a21";
        AddSupplementDetails(root, period);
        root["matrix"] = new JsonObject
        {
            ["exit"] = "common",
            ["directions"] = new JsonArray("both", "long", "short"),
            ["control"] = "Mask 0 is unchanged C with market entry, zero offset and zero lifetime.",
            ["passiveMasks"] = new JsonArray(25, 24),
            ["offsetAtr"] = new JsonArray(0.10m, 0.25m, 0.50m),
            ["lifetimeHours"] = new JsonArray(1, 2, 4),
            ["primaryOffsetAtr"] = 0.25m,
            ["primaryLifetimeHours"] = 1,
            ["higherCut"] = "4h close at or before 1h open and available by 1h decision close",
            ["factors"] = new JsonArray(CFactors.Where(f => f.Bit is 1 or 8 or 16).Select(f => new JsonObject
            {
                ["bit"] = f.Bit,
                ["name"] = f.Name,
                ["rule"] = f.Bit == 16
                    ? "Fixed ATR14 offset at submission, rounded away from market. Reject if marketable at first open. Reserve capacity until strict trade-through or expiry, capped by entry end. Maker entry, taker exits. No target in fill hour."
                    : f.Rule
            }).ToArray()),
            ["submittedUtc"] = "Submission time for each filled trade, in run.trades order.",
            ["independentPortfolios"] = true,
            ["expectedCells"] = ValidationCellCount
        };
        return root.ToJsonString();
    }
}
