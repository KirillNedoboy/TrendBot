using System.Globalization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalResearchMetrics(int Observations, int Unique, int Repeated, int RejectedGeometry, int UnknownGeometry,
    int Closed, int Ambiguous, int Censored, int MissingPath, int RejectedNextOpen,
    decimal? GrossExpectancyPercent, decimal? NetExpectancyPercent, decimal? GrossProfitFactor,
    decimal? GrossWinRate, decimal? AverageGrossWinPercent, decimal? AverageGrossLossPercent,
    decimal? MedianGrossReturnPercent, decimal? FifthPercentileGrossReturn, decimal? MeanMaePercent,
    decimal? MeanMfePercent, decimal? MeanDurationHours, decimal? MaximumNetDrawdownPercent,
    decimal? NetPnl, string EconomicState)
{
    public int ReferencePaths => Closed + Ambiguous + Censored + MissingPath + RejectedNextOpen;
    public decimal? AmbiguousPathFraction => ReferencePaths == 0 ? null : (decimal)Ambiguous / ReferencePaths;
    public decimal? UnknownPathFraction => ReferencePaths == 0 ? null : (decimal)(Ambiguous + Censored + MissingPath) / ReferencePaths;
    public decimal? UnknownGeometryFraction => Unique == 0 ? null : (decimal)UnknownGeometry / Unique;
}
public sealed record SignalResearchMetricCell(string Period, string Split, string Instrument, string SetupTimeframe,
    string Trial, SetupType Family, Direction Direction, MarketRegime Regime, string Exit, SignalResearchMetrics Metrics);

public static class SignalRetrospectiveReport
{
    private static readonly string[] SetupTimeframes = ["15m", "30m", "1h"];
    private static readonly string[] Splits = ["validation", "oos"];

    public static SignalResearchMetrics Calculate(IReadOnlyList<SignalResearchObservation> records, string exit)
    {
        ArgumentNullException.ThrowIfNull(records);
        ResearchHoldingOutcome[] outcomes = records.SelectMany(record => record.HoldingOutcomes).Where(item => item.PolicyVersion == exit).ToArray();
        decimal[] gross = outcomes.Where(item => item.State == ResearchHoldingState.Closed && item.GrossPriceReturnPercent is not null)
            .Select(item => item.GrossPriceReturnPercent!.Value).Order().ToArray();
        decimal[] net = outcomes.Where(item => item.State == ResearchHoldingState.Closed && item.NetPriceReturnPercent is not null)
            .Select(item => item.NetPriceReturnPercent!.Value).ToArray();
        decimal[] wins = gross.Where(value => value > 0m).ToArray(), losses = gross.Where(value => value < 0m).ToArray();
        return new(records.Count, records.Count(item => !item.Repeated), records.Count(item => item.Repeated),
            records.Count(item => !item.Repeated && item.GeometryState == TradePlanState.Rejected),
            records.Count(item => !item.Repeated && item.GeometryState == TradePlanState.Unknown), gross.Length,
            outcomes.Count(item => item.State == ResearchHoldingState.Ambiguous), outcomes.Count(item => item.State == ResearchHoldingState.Censored),
            outcomes.Count(item => item.State == ResearchHoldingState.MissingPath), outcomes.Count(item => item.State == ResearchHoldingState.Rejected),
            Mean(gross), net.Length == gross.Length && gross.Length != 0 ? Mean(net) : null,
            losses.Length != 0 ? wins.Sum() / -losses.Sum() : null, gross.Length != 0 ? (decimal)wins.Length / gross.Length : null,
            Mean(wins), Mean(losses), Quantile(gross, 0.5m), Quantile(gross, 0.05m),
            Mean(outcomes.Where(item => item.MaximumAdversePercent is not null).Select(item => item.MaximumAdversePercent!.Value).ToArray()),
            Mean(outcomes.Where(item => item.MaximumFavorablePercent is not null).Select(item => item.MaximumFavorablePercent!.Value).ToArray()),
            Mean(outcomes.Where(item => item.DurationHours is not null).Select(item => item.DurationHours!.Value).ToArray()),
            null, null, "UNKNOWN-costs-funding-fills-and-account-sizing;gross-is-conditional-OHLC-reference-not-PnL");
    }

    internal static void Write(string root, SignalRetrospectiveRequest request, IReadOnlyList<SignalResearchObservation> observations,
        IReadOnlyList<string> exclusions, int cells)
    {
        string[] exits = Enum.GetValues<ResearchHoldingExit>().Select(exit => "ohlc-reference-" + exit + "-v1").ToArray();
        SignalResearchMetricCell[] detailed = observations.GroupBy(row => (row.Period, row.Split, row.Instrument, row.SetupTimeframe, row.Trial, row.Family, row.Direction, row.Regime))
            .OrderBy(group => group.Key.Period, StringComparer.Ordinal).ThenBy(group => group.Key.Instrument, StringComparer.Ordinal)
            .ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal).ThenBy(group => group.Key.Trial, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Direction).ThenBy(group => group.Key.Regime).SelectMany(group => exits.Select(exit =>
                new SignalResearchMetricCell(group.Key.Period, group.Key.Split, group.Key.Instrument, group.Key.SetupTimeframe,
                    group.Key.Trial, group.Key.Family, group.Key.Direction, group.Key.Regime, exit, Calculate(group.ToArray(), exit)))).ToArray();
        SignalResearchTrial[] registered = CoreJsonSerializer.Deserialize<ImmutableValueList<SignalResearchTrial>>(File.ReadAllText(Path.Combine(root, "trials.json"))).ToArray();
        var comparisons = registered.SelectMany(trial => SetupTimeframes
            .Where(timeframe => timeframe != "15m" || trial.Family != SetupType.DonchianFlowBreakout)
            .SelectMany(timeframe => Splits.SelectMany(split => exits.Select(exit => new
            {
                Trial = trial.Version,
                trial.Family,
                SetupTimeframe = timeframe,
                Split = split,
                Exit = exit,
                Metrics = Calculate(observations.Where(row => row.Trial == trial.Version && row.SetupTimeframe == timeframe && row.Split == split).ToArray(), exit)
            })))).ToArray();
        int sameInstrumentOverlap = 0, crossInstrumentOverlap = 0, oppositeConflicts = 0;
        SignalResearchObservation[] unique = observations.Where(row => !row.Repeated).OrderBy(row => row.ConfirmedAt.Value).ToArray();
        // The diagnostic horizon is fixed before replay; it is not optimized to observed exits.
        List<SignalResearchObservation> active = [];
        foreach (SignalResearchObservation row in unique)
        {
            active.RemoveAll(prior => prior.Period != row.Period || prior.ConfirmedAt.Value.AddHours(request.FollowupHours) <= row.ConfirmedAt.Value);
            foreach (SignalResearchObservation prior in active)
            {
                if (prior.Trial == row.Trial && prior.SetupTimeframe == row.SetupTimeframe) continue;
                if (prior.Instrument == row.Instrument)
                {
                    sameInstrumentOverlap++;
                    if (prior.Direction != row.Direction) oppositeConflicts++;
                }
                else crossInstrumentOverlap++;
            }
            active.Add(row);
        }
        var qualityAssociations = unique.Where(row => row.Family == SetupType.DonchianFlowBreakout)
            .GroupBy(row => (row.Trial, row.SetupTimeframe, row.Split)).Select(group => new
            {
                group.Key.Trial,
                group.Key.SetupTimeframe,
                group.Key.Split,
                Samples = group.Count(),
                MeanDirectionalClose = Mean(group.Where(row => row.DirectionalCloseLocation is not null).Select(row => row.DirectionalCloseLocation!.Value).ToArray()),
                MeanEntryFrom55Atr = Mean(group.Where(row => row.EntryFromDonchian55Atr is not null).Select(row => row.EntryFromDonchian55Atr!.Value).ToArray()),
                CloseReturnCorrelation = Correlation(group, row => row.DirectionalCloseLocation),
                DistanceReturnCorrelation = Correlation(group, row => row.EntryFromDonchian55Atr),
                Interpretation = "descriptive-conditional-association-not-causal-admission-threshold"
            }).ToArray();
        ResearchCostStressSuiteSummary? netCostSummary = null;
        object[]? netCostStressComparisons = null;
        if (request.NetCostPolicy is not null)
        {
            ResearchNetHoldingOutcome[] allNetOutcomes = observations
                .Where(row => !row.Repeated && row.NetHoldingOutcomes is not null)
                .SelectMany(row => row.NetHoldingOutcomes!)
                .ToArray();
            netCostSummary = allNetOutcomes.Length == 0
                ? new ResearchCostStressSuiteSummary(
                    new(ResearchCostStressEvaluator.ValidateMultipliers(request.NetCostPolicy.StressMultipliers)
                        .Select(m => ResearchCostStressEvaluator.SummarizeMultiplier(m, []))),
                    true,
                    "MODELED_NET_NO_CLOSED_TRADES")
                : ResearchCostStressEvaluator.Summarize(allNetOutcomes);
            netCostStressComparisons = registered.SelectMany(trial => SetupTimeframes
                .Where(timeframe => timeframe != "15m" || trial.Family != SetupType.DonchianFlowBreakout)
                .SelectMany(timeframe => Splits.SelectMany(split => exits.Select(exit =>
                {
                    ResearchNetHoldingOutcome[] slice = observations
                        .Where(row => !row.Repeated && row.Trial == trial.Version && row.SetupTimeframe == timeframe && row.Split == split
                            && row.NetHoldingOutcomes is not null)
                        .SelectMany(row => row.NetHoldingOutcomes!)
                        .Where(o => o.PolicyVersion == exit)
                        .ToArray();
                    ResearchCostStressSuiteSummary suite = slice.Length == 0
                        ? new ResearchCostStressSuiteSummary(
                            new(ResearchCostStressEvaluator.ValidateMultipliers(request.NetCostPolicy.StressMultipliers)
                                .Select(m => ResearchCostStressEvaluator.SummarizeMultiplier(m, []))),
                            true,
                            "MODELED_NET_NO_CLOSED_TRADES")
                        : ResearchCostStressEvaluator.Summarize(slice);
                    return (object)new
                    {
                        Trial = trial.Version,
                        trial.Family,
                        SetupTimeframe = timeframe,
                        Split = split,
                        Exit = exit,
                        StressSummary = suite
                    };
                })))).ToArray();
        }
        object report = new
        {
            Version = request.Version,
            State = request.NetCostPolicy is null
                ? "DESCRIPTIVE_COMPLETE_PROMOTION_UNKNOWN"
                : "MODELED_NET_COMPLETE_PROMOTION_UNKNOWN",
            EconomicState = netCostSummary?.OverallEconomicState
                ?? "UNKNOWN-costs-funding-fills-and-account-sizing;gross-is-conditional-OHLC-reference-not-PnL",
            ActualCells = cells,
            ExpectedCells = request.Periods.Count * 3 * SignalOnlyConfiguration.Load(request.BaselineConfiguration).Symbols.Count,
            MissingCells = exclusions,
            AutomaticExecutionAllowed = false,
            StatisticalImprovementEstablished = false,
            PercentBasis = StructuralTradePlanEvaluator.ReturnBasis,
            Periods = request.Periods,
            NetCostAssumptions = request.NetCostPolicy is null ? null : new
            {
                request.NetCostPolicy.CostProfile,
                request.NetCostPolicy.StressMultipliers,
                request.NetCostPolicy.Sizing,
                request.NetCostPolicy.IntrabarCollision,
                FundingAccrualBasis = ResearchFundingSeries.AccrualBasis,
                VenueFilterBasis = ResearchSymbolFilters.DefaultSourceBasis
            },
            NetCostSummary = netCostSummary,
            NetCostStressComparisons = netCostStressComparisons,
            Comparisons = comparisons,
            Cells = detailed,
            DonchianQualityAssociations = qualityAssociations,
            Overlap = new
            {
                SameInstrumentPairs = sameInstrumentOverlap,
                CrossInstrumentPairs = crossInstrumentOverlap,
                OppositeDirectionPairs = oppositeConflicts,
                HorizonHours = request.FollowupHours,
                IndependentSampleAssumption = false,
                PortfolioNetDrawdown = (decimal?)null,
                Reason = "Independent overlapping opportunities are not additive account PnL. Cross-symbol portfolio aggregation is addressed in Stage 3."
            },
            Limitations = new[]
            {
                "Seven manually predeclared bounded windows are not verified regime labels or full historical market coverage.",
                "Current symbol shortlist is conditional; missing archives retained. Historical full universe/listing/filter snapshots unknown.",
                "Availability/zero processing latency modeled at exclusive close; actual archive retrieval and exchange inclusive-close stored separately.",
                "OHLC stop/target events are price references, not guaranteed fills; under PessimisticStopFirst, same-bar SL/TP collisions resolve to SL.",
                "Baseline records are formula candidates, not reconstructed live admission: historical OI, prints, book and original B/C veto inputs are unavailable.",
                "Per-cell diagnostics retain evaluated bars, regime/quality states and rejection reasons independently of published candidates.",
                "Gross descriptive metrics use only resolved paths; excluded unknown paths are counted, not treated as zero or losses.",
                "Modeled net metrics use declared venue snapshots (not PIT), close-proxy funding, and causal ATR volatility-scaled slippage; they are not observed brokerage fills.",
                "Partial fraction 0.5 is a frozen research assumption, not author Pine parity or an approved execution policy.",
                "All registered entry and holding axes reported; no post-OOS tuning. A lower signal count is not evidence of improvement."
            }
        };
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "report.json"), CoreJsonSerializer.Serialize(report));
        List<string> markdown =
        [
            "# Frozen signal-quality retrospective",
            "",
            "DESCRIPTIVE_COMPLETE; promotion/economic edge: UNKNOWN; automatic execution: false.",
            $"Cells: {cells}; missing cells: {exclusions.Count}; observations: {observations.Count}; unique: {unique.Length}.",
            "",
            "Gross OHLC price-reference returns are not net executed returns or account PnL. Unknown/ambiguous/censored paths remain explicit. No statistical improvement established.",
            "",
            "| Trial | TF | Split | Unique | Repeated | Resolved | Gross mean % | Ambiguous | Censored |",
            "|---|---|---|---:|---:|---:|---:|---:|---:|"
        ];
        foreach (var comparison in comparisons.Where(item => item.Exit == "ohlc-reference-FixedTarget-v1"))
        {
            SignalResearchMetrics m = comparison.Metrics;
            markdown.Add($"| {comparison.Trial} | {comparison.SetupTimeframe} | {comparison.Split} | {m.Unique} | {m.Repeated} | {m.Closed} | {m.GrossExpectancyPercent?.ToString("0.####", CultureInfo.InvariantCulture) ?? "UNKNOWN"} | {m.Ambiguous} | {m.Censored} |");
        }
        if (netCostSummary is not null)
        {
            markdown.AddRange([
                "",
                $"## Modeled Net-Cost Stress Summary ({netCostSummary.OverallEconomicState})",
                "",
                "| Stress | Closed | Unknown | Collisions | Net Mean % | Net PF | Total Fees | Total Spread | Total Slippage | Total Funding | Total Net Quote |",
                "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|"
            ]);
            foreach (ResearchNetStressMetrics p in netCostSummary.Profiles)
            {
                markdown.Add($"| {p.StressMultiplier.ToString("0.0", CultureInfo.InvariantCulture)}x | {p.Closed} | {p.Unknown} | {p.IntrabarCollisions} | {p.NetExpectancyPercent?.ToString("0.####", CultureInfo.InvariantCulture) ?? "UNKNOWN"} | {p.NetProfitFactor?.ToString("0.####", CultureInfo.InvariantCulture) ?? "UNKNOWN"} | {p.TotalCosts.Fees.ToString("0.####", CultureInfo.InvariantCulture)} | {p.TotalCosts.Spread.ToString("0.####", CultureInfo.InvariantCulture)} | {p.TotalCosts.Slippage.ToString("0.####", CultureInfo.InvariantCulture)} | {p.TotalCosts.Funding.ToString("0.####", CultureInfo.InvariantCulture)} | {p.TotalNetQuotePnl.ToString("0.####", CultureInfo.InvariantCulture)} |");
            }
        }
        markdown.AddRange(["", "Full per-instrument/family/TF/direction/regime/period/exit metrics, ambiguous/unknown fractions and limitations: report.json. All-bar regime/quality/rejection counters: diagnostics/. Input snapshots, checksums, frozen replay manifests, OOS view receipts, observations and bounded representative saved Core-evidence charts are adjacent."]);
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "report.md"), string.Join(Environment.NewLine, markdown));
    }

    private static decimal? Mean(decimal[] values) => values.Length == 0 ? null : values.Average();
    private static decimal? Quantile(decimal[] sorted, decimal probability)
    {
        if (sorted.Length == 0) return null;
        decimal position = (sorted.Length - 1) * probability;
        int lower = (int)decimal.Floor(position), upper = (int)decimal.Ceiling(position);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    private static double? Correlation(IEnumerable<SignalResearchObservation> source, Func<SignalResearchObservation, decimal?> select)
    {
        var pairs = source.Select(row => (X: select(row), Y: row.HoldingOutcomes.FirstOrDefault(outcome => outcome.PolicyVersion == "ohlc-reference-FixedTarget-v1")?.GrossPriceReturnPercent))
            .Where(pair => pair.X is not null && pair.Y is not null).Select(pair => (X: (double)pair.X!.Value, Y: (double)pair.Y!.Value)).ToArray();
        if (pairs.Length < 3) return null;
        double x = pairs.Average(pair => pair.X), y = pairs.Average(pair => pair.Y);
        double numerator = 0, xx = 0, yy = 0;
        foreach (var pair in pairs) { double dx = pair.X - x, dy = pair.Y - y; numerator += dx * dy; xx += dx * dx; yy += dy * dy; }
        return xx > 0 && yy > 0 ? numerator / Math.Sqrt(xx * yy) : null;
    }
}
