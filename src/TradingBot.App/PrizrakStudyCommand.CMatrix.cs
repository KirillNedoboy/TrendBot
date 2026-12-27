using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    private static readonly (int Bit, string Name, string Rule)[] CFactors =
    [
        (1, "side", "Long requires a 1h close above EMA34. Short requires a close below EMA34 and a fresh bearish 4h candidate below falling EMA21."),
        (2, "strength", "4h EMA21 and EMA55 must align with the regime and be separated by at least one positive 4h ATR14."),
        (4, "reentry", "After a fill in the same symbol and regime, require an intervening 1h close beyond the previous filled signal's impulse extreme."),
        (8, "adaptive", "Replace channel trailing with best close minus 2 ATR14 and confirmed 3+3 pivot low minus 0.15 ATR14, mirrored for shorts. Tighten only, using completed 1h bars. Native trailing starts after TP1. Exit at the next open on an opposite 4h regime even before TP1."),
        (16, "passive", "Post only at signal close minus 0.25 ATR14 rounded down to tick for longs, mirrored for shorts. Reject a marketable limit including equality at the next open. Reserve capacity for one hour and require strict trade-through. Maker fee on entry, taker exits. Allow entry-hour stop but no target.")
    ];

    internal static void RequireCMatrix(PrizrakCMatrixReport report)
    {
        var seen = new HashSet<(int Mask, string Exit, decimal Stress)>();
        if (report.StartUtc != Development.EntryStart || report.EndUtc != Development.EntryEnd || report.Cells.Count != 32 * 2 * 3
            || report.Cells.Any(c => c.Mask is < 0 or > 31 || c.Run.Family != "C"
                || c.Run.Exit is not ("common" or "native") || c.Run.Stress is not (1m or 1.5m or 2m)
                || !seen.Add((c.Mask, c.Run.Exit, c.Run.Stress))
                || c.Run.HourlyEquity.Count != (Development.DataEnd - Development.EntryStart).TotalHours + 1))
        {
            throw new InvalidDataException("Expected all 192 distinct C scenarios and complete hourly mark-to-market coverage.");
        }
    }

    private const string CRunColumns = "exit,stress,candidates,trades,gross,fees,spread,slippage,funding,net,returnPercent,winRatePercent,profitFactor,maxDrawdownPercent,maxDrawdownQuote,longTrades,shortTrades,longNet,shortNet,unfilled,marketable,capitalExhaustedAtUtc\n";

    internal static string Summary(PrizrakCMatrixReport report)
    {
        StringBuilder csv = new("mask,flags," + CRunColumns);
        foreach ((int mask, PrizrakRun run) in report.Cells)
            AppendCRow(csv, mask, run);
        return csv.ToString();
    }

    private static void AppendCRow(StringBuilder csv, int mask, PrizrakRun run, string dimensions = "", string? flags = null)
    {
        flags ??= mask == 0 ? "baseline" : string.Join('+', CFactors.Where(f => (mask & f.Bit) != 0).Select(f => f.Name));
        PrizrakTrade[] longs = run.Trades.Where(t => t.Side == nameof(Direction.Long)).ToArray();
        PrizrakTrade[] shorts = run.Trades.Where(t => t.Side == nameof(Direction.Short)).ToArray();
        int unfilled = run.Skipped.GetValueOrDefault("rejected-limit-unfilled");
        int marketable = run.Skipped.GetValueOrDefault("rejected-limit-marketable");
        csv.Append(CultureInfo.InvariantCulture,
            $"{mask},{flags},{dimensions}{run.Exit},{run.Stress},{run.Candidates},{run.Trades.Count},{run.Gross},{run.Fees},{run.Spread},{run.Slippage},{run.Funding},{run.Net},{run.ReturnPercent},{run.WinRatePercent},{run.ProfitFactor},{run.MaxDrawdownPercent},{run.MaxDrawdownQuote},{longs.Length},{shorts.Length},{longs.Sum(t => t.Net)},{shorts.Sum(t => t.Net)},{unfilled},{marketable},{run.CapitalExhaustedAtUtc?.UtcDateTime:O}\n");
    }

    private static string AddCMatrixProtocol(string manifest)
    {
        JsonObject root = JsonNode.Parse(manifest)!.AsObject();
        root["matrix"] = new JsonObject
        {
            ["maskRange"] = "0..31 inclusive, 0 is unchanged C",
            ["factors"] = new JsonArray(CFactors.Select(f => new JsonObject
            {
                ["bit"] = f.Bit,
                ["name"] = f.Name,
                ["rule"] = f.Rule
            }).ToArray()),
            ["exits"] = new JsonArray("common", "native"),
            ["higherCut"] = "4h close at or before 1h open and available by 1h decision close",
            ["entry"] = "Next open, taker unless passive enabled. Intrahour passive fills are modeled on the hourly grid.",
            ["independentPortfolios"] = true,
            ["expectedCells"] = 192
        };
        return root.ToJsonString();
    }
}
