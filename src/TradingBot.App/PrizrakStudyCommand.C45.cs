using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TradingBot.Backtesting;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    private static readonly (int Bit, string Name)[] C45Factors =
        [(1, "daily"), (2, "sideways"), (4, "confirmation"), (8, "asymmetric")];

    internal static StudyPeriod? C45Period(string name) => name == "full"
        ? new(name, new(2022, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            "49944b619843e6276db485e31951f58b9025fc6115a8c7080cdf178699517701")
        : ValidationPeriod(name);

    private static int C45CellCount(bool deep) => (deep ? 16 : 17) * 3 * 3;

    internal static void RequireC45(PrizrakC45Report report, StudyPeriod period, bool deep)
    {
        if (report.StartUtc != period.EntryStart || report.EndUtc != period.EntryEnd
            || report.InitialEquity != 10_000m || !report.Symbols.SequenceEqual(Symbols.Order(StringComparer.Ordinal))
            || report.Cells.Count != C45CellCount(deep))
            throw new InvalidDataException("Unexpected C 4+5 period, capital, symbols or scenario count.");

        var seen = new HashSet<(int Mask, string Direction, decimal Stress)>();
        Dictionary<string, int> sources = new(StringComparer.Ordinal);
        foreach (PrizrakC45Cell cell in report.Cells)
        {
            PrizrakRun run = cell.Run;
            bool validOrder = cell.Mask switch
            {
                -1 => !deep && cell.OffsetAtr == 0m && cell.LifetimeHours == 0,
                >= 0 and <= 15 => cell.OffsetAtr == (deep ? 0.50m : 0.25m) && cell.LifetimeHours == (deep ? 4 : 1),
                _ => false
            };
            if (!validOrder || cell.Direction is not ("both" or "long" or "short")
                || run.Family != "C" || run.Exit != "common" || run.Stress is not (1m or 1.5m or 2m)
                || !seen.Add((cell.Mask, cell.Direction, run.Stress))
                || run.HourlyEquity.Count != (period.DataEnd - period.EntryStart).TotalHours + 1
                || cell.SubmittedUtc.Count != run.Trades.Count || cell.SignalUtc.Count != run.Trades.Count
                || run.Candidates != run.Trades.Count + run.Skipped.Values.Sum() || run.Skipped.Values.Any(n => n < 0)
                || cell.SourceCandidates < run.Candidates || (cell.Mask <= 0 && cell.SourceCandidates != run.Candidates)
                || (!sources.TryAdd(cell.Direction, cell.SourceCandidates) && sources[cell.Direction] != cell.SourceCandidates))
                throw new InvalidDataException("Incomplete or inconsistent C 4+5 scenario.");

            bool delayed = cell.Mask > 0 && (cell.Mask & 4) != 0;
            for (int i = 0; i < run.Trades.Count; i++)
            {
                PrizrakTrade trade = run.Trades[i];
                DateTimeOffset submitted = cell.SubmittedUtc[i], signal = cell.SignalUtc[i];
                double delay = (submitted - signal).TotalHours;
                if (signal < report.StartUtc || (delayed ? delay is not (1 or 2 or 3) : delay != 0)
                    || submitted > trade.EntryUtc || trade.EntryUtc >= report.EndUtc
                    || (cell.Mask == -1 ? submitted != trade.EntryUtc : trade.EntryUtc >= submitted.AddHours(cell.LifetimeHours))
                    || trade.ExitUtc < trade.EntryUtc || trade.ExitUtc > trade.EntryUtc.AddHours(PrizrakComparison.MaximumHours)
                    || trade.Side is not ("Long" or "Short") || (cell.Direction == "long" && trade.Side != "Long")
                    || (cell.Direction == "short" && trade.Side != "Short"))
                    throw new InvalidDataException("Trade violates retest, decision, fill, holding or direction constraints.");
            }
        }
        if (sources["both"] != sources["long"] + sources["short"])
            throw new InvalidDataException("C 4+5 directional candidate totals disagree.");
    }

    internal static string Summary(PrizrakC45Report report)
    {
        StringBuilder csv = new("mask,flags,direction,offsetAtr,lifetimeHours,sourceCandidates," + CRunColumns);
        foreach (PrizrakC45Cell cell in report.Cells)
            AppendC45Row(csv, cell);
        return csv.ToString();
    }

    private static void AppendC45Row(StringBuilder csv, PrizrakC45Cell cell)
    {
        string flags = cell.Mask switch
        {
            -1 => "market-C",
            0 => "4+5",
            _ => string.Join('+', C45Factors.Where(f => (cell.Mask & f.Bit) != 0).Select(f => f.Name))
        };
        string dimensions = string.Create(CultureInfo.InvariantCulture,
            $"{cell.Direction},{cell.OffsetAtr},{cell.LifetimeHours},{cell.SourceCandidates},");
        AppendCRow(csv, cell.Mask, cell.Run, dimensions, flags);
    }

    internal static string AddC45Protocol(string manifest, StudyPeriod period, bool deep)
    {
        JsonObject root = JsonNode.Parse(manifest)!.AsObject();
        root["period"] = period.Name;
        root["profile"] = deep ? "deep" : "standard";
        root["previouslyViewed"] = true;
        root["frozenProtocol"] = "docs/research/PRIZRAK_C45_PROTOCOL.md";
        root["frozenProtocolSha256"] = "e7feb91a398372f410f0fe7ecac5bec2ca9b3ae413d98233d4790e1ac3d0ebd1";
        AddSupplementDetails(root, period);
        root["matrix"] = new JsonObject
        {
            ["exit"] = "common",
            ["directions"] = new JsonArray("both", "long", "short"),
            ["control"] = "Mask 0 is unchanged C 4+5. Standard also includes mask -1, unchanged market C with zero offset and lifetime.",
            ["passiveMasks"] = new JsonArray(Enumerable.Range(0, 16).Select(n => JsonValue.Create(n)).ToArray()),
            ["offsetAtr"] = deep ? 0.50m : 0.25m,
            ["lifetimeHours"] = deep ? 4 : 1,
            ["higherCut"] = "4h and aggregated UTC daily closes at or before the 1h decision bar open",
            ["factors"] = new JsonArray(C45Factors.Select(f => new JsonObject { ["bit"] = f.Bit, ["name"] = f.Name }).ToArray()),
            ["sourceCandidates"] = "C retests in the selected direction before the four changes.",
            ["signalUtc"] = "Original C retest close for each filled trade in run.trades order.",
            ["submittedUtc"] = "Decision close for each filled trade in run.trades order, delayed by 1 to 3 hours only with confirmation.",
            ["independentPortfolios"] = true,
            ["expectedCells"] = C45CellCount(deep)
        };
        return root.ToJsonString();
    }
}
