using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TradingBot.Backtesting;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    private static readonly int[] TimeframeMasks = [0, 4, 8, 9, 12, 13];
    private static readonly Dictionary<string, (int Setup, int Lifetime, int Hold)> TimeframeProfiles = new(StringComparer.Ordinal)
    {
        ["parity"] = (1, 1, 96),
        ["hourly"] = (1, 1, 96),
        ["four"] = (4, 4, 96),
        ["ttl1"] = (4, 1, 96),
        ["hold384"] = (4, 4, 384)
    };

    internal static void RequireTimeframes(PrizrakTimeframeReport report, StudyPeriod period)
    {
        if (period != C45Period("full") || report.StartUtc != period.DataStart.AddDays(60)
            || report.EndUtc != period.DataEnd.AddHours(-384) || report.InitialEquity != 10_000m
            || !report.Symbols.SequenceEqual(Symbols.Order(StringComparer.Ordinal)) || report.Cells.Count != 73)
            throw new InvalidDataException("Unexpected timeframe study window, capital, symbols or scenario count.");

        var seen = new HashSet<(string Profile, int Mask, decimal Stress)>();
        var sources = new Dictionary<(bool Parity, int Setup), int>();
        var decisions = new Dictionary<(bool Parity, int Setup, int Mask), int>();
        foreach (PrizrakTimeframeCell cell in report.Cells)
        {
            var result = cell.Result;
            var run = result.Run;
            bool parity = cell.Profile == "parity";
            if (!TimeframeProfiles.TryGetValue(cell.Profile, out var profile)
                || (cell.SetupHours, result.LifetimeHours, cell.HoldingHours) != profile
                || cell.StartUtc != (parity ? period.EntryStart : report.StartUtc)
                || cell.EndUtc != (parity ? period.EntryEnd : report.EndUtc)
                || (parity ? result.Mask != 13 || run.Stress != 1m
                    : !TimeframeMasks.Contains(result.Mask) || run.Stress is not (1m or 1.5m or 2m))
                || !seen.Add((cell.Profile, result.Mask, run.Stress))
                || result.Direction != "both" || result.OffsetAtr != 0.25m || run.Family != "C" || run.Exit != "common"
                || run.HourlyEquity.Count != (cell.EndUtc - cell.StartUtc).TotalHours + cell.HoldingHours + 1
                || result.SubmittedUtc.Count != run.Trades.Count || result.SignalUtc.Count != run.Trades.Count
                || run.Candidates != run.Trades.Count + run.Skipped.Values.Sum() || run.Skipped.Values.Any(n => n < 0)
                || result.SourceCandidates < run.Candidates || (result.Mask == 0 && result.SourceCandidates != run.Candidates))
                throw new InvalidDataException("Incomplete or inconsistent timeframe scenario.");

            var sourceKey = (parity, cell.SetupHours);
            var decisionKey = (parity, cell.SetupHours, result.Mask);
            if ((!sources.TryAdd(sourceKey, result.SourceCandidates) && sources[sourceKey] != result.SourceCandidates)
                || (!decisions.TryAdd(decisionKey, run.Candidates) && decisions[decisionKey] != run.Candidates))
                throw new InvalidDataException("Order lifetime, holding cap or cost stress changed the signal stream.");

            for (int i = 0; i < run.Trades.Count; i++)
            {
                PrizrakTrade trade = run.Trades[i];
                DateTimeOffset submitted = result.SubmittedUtc[i], signal = result.SignalUtc[i];
                double delayBars = (submitted - signal).TotalHours / cell.SetupHours;
                if (signal < cell.StartUtc || signal.UtcTicks % TimeSpan.FromHours(cell.SetupHours).Ticks != 0
                    || ((result.Mask & 4) != 0 ? delayBars is not (1 or 2 or 3) : delayBars != 0)
                    || submitted > trade.EntryUtc || trade.EntryUtc >= cell.EndUtc
                    || trade.EntryUtc >= submitted.AddHours(result.LifetimeHours)
                    || trade.EntryUtc.UtcTicks % TimeSpan.TicksPerHour != 0 || trade.ExitUtc.UtcTicks % TimeSpan.TicksPerHour != 0
                    || trade.ExitUtc < trade.EntryUtc || trade.ExitUtc > trade.EntryUtc.AddHours(cell.HoldingHours)
                    || trade.Side is not ("Long" or "Short") || !Symbols.Contains(trade.Symbol, StringComparer.Ordinal))
                    throw new InvalidDataException("Trade violates timeframe, confirmation, fill or holding constraints.");
            }
        }
    }

    internal static string Summary(PrizrakTimeframeReport report)
    {
        StringBuilder csv = new("profile,setupHours,higherHours,holdingHours,startUtc,endUtc," +
            "mask,flags,direction,offsetAtr,lifetimeHours,sourceCandidates," + CRunColumns);
        foreach (PrizrakTimeframeCell cell in report.Cells)
        {
            csv.Append(CultureInfo.InvariantCulture,
                $"{cell.Profile},{cell.SetupHours},{(cell.SetupHours == 1 ? 4 : 24)},{cell.HoldingHours},{cell.StartUtc.UtcDateTime:O},{cell.EndUtc.UtcDateTime:O},");
            AppendC45Row(csv, cell.Result);
        }
        return csv.ToString();
    }

    internal static string AddTimeframeProtocol(string manifest, StudyPeriod period)
    {
        JsonObject root = JsonNode.Parse(manifest)!.AsObject();
        root["period"] = period.Name;
        root["previouslyViewed"] = true;
        root["promotionAllowed"] = false;
        root["frozenProtocol"] = "docs/research/PRIZRAK_C_TIMEFRAME_PROTOCOL.md";
        root["frozenProtocolSha256"] = "ac2ee3c68ecb792015ffb43345b1bfe04c58b8ca87fa7abd26ca177eb1deadc5";
        AddSupplementDetails(root, period);
        root.Remove("setup");
        root.Remove("higher");
        root.Remove("maximumHoldingHours");
        DateTimeOffset start = period.DataStart.AddDays(60), end = period.DataEnd.AddHours(-384);
        root["entryStartUtc"] = start;
        root["entryEndExclusiveUtc"] = end;
        JsonArray profiles = [];
        foreach (var (name, profile) in TimeframeProfiles)
        {
            bool parity = name == "parity";
            profiles.Add(new JsonObject
            {
                ["profile"] = name,
                ["setupHours"] = profile.Setup,
                ["higherHours"] = profile.Setup == 1 ? 4 : 24,
                ["lifetimeHours"] = profile.Lifetime,
                ["holdingHours"] = profile.Hold,
                ["entryStartUtc"] = parity ? period.EntryStart : start,
                ["entryEndExclusiveUtc"] = parity ? period.EntryEnd : end,
                ["masks"] = parity ? new JsonArray(13) : new JsonArray(TimeframeMasks.Select(m => JsonValue.Create(m)).ToArray()),
                ["stressMultipliers"] = parity ? new JsonArray(1m) : new JsonArray(1m, 1.5m, 2m)
            });
        }
        root["matrix"] = new JsonObject
        {
            ["profiles"] = profiles,
            ["exit"] = "common",
            ["direction"] = "both",
            ["offsetAtr"] = 0.25m,
            ["executionHours"] = 1,
            ["higherCut"] = "Higher bars must close by setup open and be available by decision close. 1D aggregates six complete native 4h bars per UTC day.",
            ["factors"] = new JsonArray(C45Factors.Where(f => f.Bit != 2)
                .Select(f => new JsonObject { ["bit"] = f.Bit, ["name"] = f.Name }).ToArray()),
            ["entry"] = "Maker limit from decision close using setup ATR14. Confirmation waits 1 to 3 setup bars. Rule 1 retains daily EMA10.",
            ["risk"] = "Trail at setup closes. Hourly fills, stops, taker costs using hourly ATR14, historical funding and equity marks.",
            ["independentPortfolios"] = true,
            ["expectedCells"] = 73
        };
        return root.ToJsonString();
    }
}
