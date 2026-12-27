using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    private const string BreakoutProtocol = "docs/research/CONFIRMED_BREAKOUT_PROTOCOL.md";
    private const string BreakoutProtocolHash = "045c3aea60edc3602ade1a66705382ed184cf7ee4dfa93257d460f87e4e63886";
    private static readonly string[] BreakoutStrategies = ["Expansion", "Continuation", "Retest", "Donchian", "Compression", "C134"];

    internal static CompressionControl ReadBreakoutControl()
    {
        if (Hash(ReadBounded(RepositoryFile(BreakoutProtocol), 1024 * 1024)) != BreakoutProtocolHash)
            throw new InvalidDataException("Unexpected confirmed breakout protocol SHA-256.");
        const string file = "signal-only.experimental-local.example.json";
        var profile = ReadPolicy<PublicSignalProfileConfiguration>(file, "profile");
        var research = ReadPolicy<SignalResearchStrategyPolicy>(file, "researchStrategies");
        var levels = ReadPolicy<SignalPriceLevelPolicy>(file, "priceLevelsPolicy");
        if (!profile.IsReady || profile.Setup?.Timeframe != "1h" || profile.Context?.Timeframe != "4h"
            || research.CompressionTimeframes is not ["1h"] || research.CompressionLookbackBars != 72
            || research.Compression is not { BoxBreakoutBars: 12, RequireHtfTrendAlignment: true })
            throw new InvalidDataException("Unexpected 1h/4h compression control policy.");
        return new(profile.CreatePriceContextConfiguration(), research, levels);
    }

    internal static void RequireBreakouts(ConfirmedBreakoutReport report, StudyPeriod period)
    {
        if (period != C45Period("full") || report.InitialEquity != 10_000m
            || !report.Symbols.SequenceEqual(Symbols.Order(StringComparer.Ordinal)) || report.Cells.Count != 54)
            throw new InvalidDataException("Unexpected confirmed breakout period, capital, symbols or scenario count.");

        var seen = new HashSet<(string Window, string Strategy, decimal Stress)>();
        var decisions = new Dictionary<(string Window, string Strategy), int>();
        foreach (var cell in report.Cells)
        {
            var run = cell.Run;
            var key = (cell.Window, cell.Strategy);
            bool hourly = cell.Strategy is "Donchian" or "Compression";
            if (!PrizrakComparison.BreakoutWindows.Contains(new(cell.Window, cell.StartUtc, cell.EndUtc))
                || !BreakoutStrategies.Contains(cell.Strategy, StringComparer.Ordinal)
                || run.Family != (cell.Strategy == "C134" ? "C" : cell.Strategy)
                || run.Exit != (cell.Strategy == "Donchian" ? "native" : "common")
                || run.Stress is not (1m or 1.5m or 2m) || !seen.Add((cell.Window, cell.Strategy, run.Stress))
                || (!decisions.TryAdd(key, run.Candidates) && decisions[key] != run.Candidates)
                || run.HourlyEquity.Count != (cell.EndUtc - cell.StartUtc).TotalHours + PrizrakComparison.MaximumHours + 1
                || cell.SubmittedUtc.Count != run.Trades.Count || run.Skipped.Values.Any(n => n < 0)
                || run.Candidates != run.Trades.Count + run.Skipped.Values.Sum())
                throw new InvalidDataException("Incomplete or inconsistent confirmed breakout scenario.");

            for (int i = 0; i < run.Trades.Count; i++)
            {
                PrizrakTrade trade = run.Trades[i];
                if (trade.EntryUtc != cell.SubmittedUtc[i] || trade.EntryUtc < cell.StartUtc || trade.EntryUtc >= cell.EndUtc
                    || trade.EntryUtc.UtcTicks % TimeSpan.FromHours(hourly ? 1 : 4).Ticks != 0
                    || trade.ExitUtc.UtcTicks % TimeSpan.TicksPerHour != 0 || trade.ExitUtc < trade.EntryUtc
                    || trade.ExitUtc > trade.EntryUtc.AddHours(PrizrakComparison.MaximumHours)
                    || trade.Side is not ("Long" or "Short") || !Symbols.Contains(trade.Symbol, StringComparer.Ordinal))
                    throw new InvalidDataException("Trade violates breakout decision, fill or holding constraints.");
            }
        }
    }

    internal static string Summary(ConfirmedBreakoutReport report)
    {
        StringBuilder csv = new("window,strategy,startUtc,endUtc," + RunColumns);
        foreach (var cell in report.Cells)
        {
            csv.Append(CultureInfo.InvariantCulture,
                $"{cell.Window},{cell.Strategy},{cell.StartUtc.UtcDateTime:O},{cell.EndUtc.UtcDateTime:O},");
            AppendRun(csv, cell.Run);
        }
        return csv.ToString();
    }

    internal static string AddBreakoutProtocol(string manifest, StudyPeriod period, CompressionControl compression)
    {
        JsonObject root = JsonNode.Parse(manifest)!.AsObject();
        root["period"] = period.Name;
        root["previouslyViewed"] = true;
        root["promotionAllowed"] = false;
        root["frozenProtocol"] = BreakoutProtocol;
        root["frozenProtocolSha256"] = BreakoutProtocolHash;
        root["compressionControl"] = JsonNode.Parse(CoreJsonSerializer.Serialize(compression));
        AddSupplementDetails(root, period);
        root.Remove("setup");
        root.Remove("higher");
        root["entryStartUtc"] = PrizrakComparison.BreakoutWindows.Min(w => w.StartUtc);
        root["entryEndExclusiveUtc"] = PrizrakComparison.BreakoutWindows.Max(w => w.EndUtc);
        root["matrix"] = new JsonObject
        {
            ["windows"] = JsonNode.Parse(CoreJsonSerializer.Serialize(PrizrakComparison.BreakoutWindows)),
            ["strategies"] = new JsonArray(BreakoutStrategies.Select(s => JsonValue.Create(s)).ToArray()),
            ["direction"] = "both",
            ["stressMultipliers"] = new JsonArray(1m, 1.5m, 2m),
            ["executionHours"] = 1,
            ["hourly"] = "Donchian SL13 TP89 and Compression trailing 21 use market entry. Compression uses native 4h context.",
            ["fourHour"] = "Expansion, Continuation, Retest and C134 use 4h setup from 1h and UTC days from six complete 4h bars.",
            ["entry"] = "4h decisions use maker limits at 0.25 ATR14 for one hour, reject marketable opens and require trade-through.",
            ["submittedUtc"] = "Decision close for each filled trade in run.trades order.",
            ["independentPortfolios"] = true,
            ["expectedCells"] = 54
        };
        return root.ToJsonString();
    }
}
