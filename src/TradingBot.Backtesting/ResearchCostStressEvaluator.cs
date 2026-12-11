using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record ResearchNetStressMetrics(
    decimal StressMultiplier,
    int TotalObservations,
    int Closed,
    int Ambiguous,
    int Censored,
    int MissingPath,
    int Rejected,
    int Unknown,
    int IntrabarCollisions,
    int RejectedVenueMinimums,
    int UnknownFunding,
    int UnknownAtrOrFilters,
    decimal? GrossExpectancyPercent,
    decimal? NetExpectancyPercent,
    decimal? MeanNetReturnOnNotional,
    decimal? MeanNetRMultiple,
    decimal? NetProfitFactor,
    decimal? NetWinRate,
    decimal? MedianNetReturnPercent,
    decimal? FifthPercentileNetReturnPercent,
    decimal TotalGrossQuotePnl,
    decimal TotalNetQuotePnl,
    ResearchNetCostBreakdown TotalCosts,
    string EconomicState);

public sealed record ResearchCostStressSuiteSummary(
    ImmutableValueList<ResearchNetStressMetrics> Profiles,
    bool StressMonotonicityVerified,
    string OverallEconomicState);

/// <summary>
/// Evaluates and summarizes mandatory 1.0x / 1.5x / 2.0x variable-cost stress profiles.
/// Fails closed to UNKNOWN whenever required filters, causal ATR, or funding coverage are absent.
/// </summary>
public static class ResearchCostStressEvaluator
{
    public static readonly decimal[] MandatoryMultipliers = [1.0m, 1.5m, 2.0m];

    public static decimal[] ValidateMultipliers(IReadOnlyList<decimal> multipliers)
    {
        ArgumentNullException.ThrowIfNull(multipliers);
        decimal[] ordered = multipliers.Distinct().Order().ToArray();
        if (ordered.Length != multipliers.Count || ordered.Any(static m => m <= 0m))
        {
            throw new ArgumentException("Stress multipliers must be unique and positive.", nameof(multipliers));
        }

        foreach (decimal required in MandatoryMultipliers)
        {
            if (!ordered.Contains(required))
            {
                throw new ArgumentException(
                    $"Mandatory stress multiplier {required:0.0}x is required (1.0x, 1.5x, 2.0x).",
                    nameof(multipliers));
            }
        }

        return ordered;
    }

    public static ImmutableValueList<ResearchNetHoldingOutcome> EvaluateStressSuite(
        Direction direction,
        UtcTimestamp confirmedAt,
        decimal initialStop,
        decimal? target,
        IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<decimal?> causalAtrByBarIndex,
        ResearchHoldingPolicy policy,
        ResearchExecutionCostProfile baseCostProfile,
        ResearchSymbolFilters? symbolFilters,
        ResearchSizingPolicy sizingPolicy,
        ResearchFundingSeries? fundingSeries,
        IntrabarCollisionPolicy collisionPolicy,
        IReadOnlyList<decimal>? stressMultipliers = null)
    {
        ArgumentNullException.ThrowIfNull(baseCostProfile);
        decimal[] multipliers = ValidateMultipliers(stressMultipliers ?? MandatoryMultipliers);
        List<ResearchNetHoldingOutcome> results = new(multipliers.Length);
        foreach (decimal multiplier in multipliers)
        {
            ResearchExecutionCostProfile stressed = baseCostProfile.WithStressMultiplier(multiplier);
            results.Add(SignalNetHoldingEvaluator.Evaluate(
                direction, confirmedAt, initialStop, target, bars, causalAtrByBarIndex,
                policy, stressed, symbolFilters, sizingPolicy, fundingSeries, collisionPolicy));
        }

        return new(results);
    }

    public static ResearchNetStressMetrics SummarizeMultiplier(
        decimal stressMultiplier, IReadOnlyList<ResearchNetHoldingOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        int closed = 0, ambiguous = 0, censored = 0, missing = 0, rejected = 0, unknown = 0;
        int collisions = 0, rejectedVenue = 0, unknownFunding = 0, unknownAtrOrFilters = 0;
        List<decimal> grossPct = [];
        List<decimal> netPct = [];
        List<decimal> netOnNotional = [];
        List<decimal> netR = [];
        decimal totalGrossQuote = 0m, totalNetQuote = 0m;
        decimal totalFees = 0m, totalSpread = 0m, totalSlippage = 0m, totalFunding = 0m;

        foreach (ResearchNetHoldingOutcome item in outcomes)
        {
            if (item.IntrabarCollisionOccurred)
            {
                collisions++;
            }

            switch (item.State)
            {
                case ResearchNetOutcomeState.Closed:
                    closed++;
                    if (item.GrossReturnPercent is { } gp)
                    {
                        grossPct.Add(gp);
                    }

                    if (item.NetReturnPercent is { } np)
                    {
                        netPct.Add(np);
                    }

                    if (item.NetReturnOnNotional is { } nr)
                    {
                        netOnNotional.Add(nr);
                    }

                    if (item.NetRMultiple is { } r)
                    {
                        netR.Add(r);
                    }

                    totalGrossQuote = checked(totalGrossQuote + (item.GrossQuotePnl ?? 0m));
                    totalNetQuote = checked(totalNetQuote + (item.NetQuotePnl ?? 0m));
                    totalFees = checked(totalFees + item.Costs.Fees);
                    totalSpread = checked(totalSpread + item.Costs.Spread);
                    totalSlippage = checked(totalSlippage + item.Costs.Slippage);
                    totalFunding = checked(totalFunding + item.Costs.Funding);
                    break;
                case ResearchNetOutcomeState.Ambiguous:
                    ambiguous++;
                    break;
                case ResearchNetOutcomeState.Censored:
                    censored++;
                    break;
                case ResearchNetOutcomeState.MissingPath:
                    missing++;
                    break;
                case ResearchNetOutcomeState.Rejected:
                    rejected++;
                    if (item.Reason == "quantity-or-notional-below-venue-minimum")
                    {
                        rejectedVenue++;
                    }

                    break;
                case ResearchNetOutcomeState.Unknown:
                    unknown++;
                    if (item.Reason is "funding-coverage-unknown" or "funding-bar-close-unavailable")
                    {
                        unknownFunding++;
                    }
                    else
                    {
                        unknownAtrOrFilters++;
                    }

                    break;
            }
        }

        bool failClosedUnknown = unknown > 0;
        string economicState = failClosedUnknown
            ? "UNKNOWN-incomplete-cost-atr-filter-or-funding-coverage"
            : ambiguous > 0
                ? "PARTIAL-ambiguous-intrabar-paths-present"
                : closed == 0
                    ? "MODELED_NET_NO_CLOSED_TRADES"
                    : "MODELED_NET_COMPLETE_NO_EXECUTION_AUTHORITY";

        decimal[] sortedNet = netPct.Order().ToArray();
        decimal winsQuote = 0m, lossesQuote = 0m;
        int winCount = 0;
        foreach (ResearchNetHoldingOutcome item in outcomes)
        {
            if (item.State == ResearchNetOutcomeState.Closed && item.NetQuotePnl is { } pnl)
            {
                if (pnl > 0m)
                {
                    winsQuote = checked(winsQuote + pnl);
                    winCount++;
                }
                else if (pnl < 0m)
                {
                    lossesQuote = checked(lossesQuote - pnl);
                }
            }
        }

        decimal? netPf = !failClosedUnknown && lossesQuote > 0m ? winsQuote / lossesQuote : null;
        decimal? netWinRate = !failClosedUnknown && closed > 0 ? (decimal)winCount / closed : null;

        return new ResearchNetStressMetrics(
            stressMultiplier,
            outcomes.Count,
            closed,
            ambiguous,
            censored,
            missing,
            rejected,
            unknown,
            collisions,
            rejectedVenue,
            unknownFunding,
            unknownAtrOrFilters,
            Mean(grossPct),
            failClosedUnknown ? null : Mean(netPct),
            failClosedUnknown ? null : Mean(netOnNotional),
            failClosedUnknown ? null : Mean(netR),
            netPf,
            netWinRate,
            failClosedUnknown ? null : Quantile(sortedNet, 0.5m),
            failClosedUnknown ? null : Quantile(sortedNet, 0.05m),
            totalGrossQuote,
            totalNetQuote,
            new ResearchNetCostBreakdown(totalFees, totalSpread, totalSlippage, totalFunding),
            economicState);
    }

    public static ResearchCostStressSuiteSummary Summarize(IReadOnlyList<ResearchNetHoldingOutcome> allOutcomes)
    {
        ArgumentNullException.ThrowIfNull(allOutcomes);
        decimal[] multipliers = allOutcomes.Select(static o => o.StressMultiplier).Distinct().Order().ToArray();
        ValidateMultipliers(multipliers);

        List<ResearchNetStressMetrics> profiles = new(multipliers.Length);
        foreach (decimal m in multipliers)
        {
            ResearchNetHoldingOutcome[] slice = allOutcomes.Where(o => o.StressMultiplier == m).ToArray();
            profiles.Add(SummarizeMultiplier(m, slice));
        }

        bool anyUnknown = profiles.Any(static p => p.Unknown > 0);
        bool anyAmbiguous = profiles.Any(static p => p.Ambiguous > 0);
        bool allNoClosed = profiles.All(static p => p.Closed == 0);

        bool monotonic = true;
        if (!anyUnknown)
        {
            for (int i = 1; i < profiles.Count; i++)
            {
                if (profiles[i - 1].NetExpectancyPercent is { } prev
                    && profiles[i].NetExpectancyPercent is { } curr
                    && curr > prev)
                {
                    monotonic = false;
                    break;
                }
            }
        }
        else
        {
            monotonic = false;
        }

        string overall = anyUnknown
            ? "UNKNOWN-incomplete-cost-atr-filter-or-funding-coverage"
            : anyAmbiguous
                ? "PARTIAL-ambiguous-intrabar-paths-present"
                : allNoClosed
                    ? "MODELED_NET_NO_CLOSED_TRADES"
                    : "MODELED_NET_COMPLETE_NO_EXECUTION_AUTHORITY";

        return new ResearchCostStressSuiteSummary(new(profiles), monotonic, overall);
    }

    private static decimal? Mean(List<decimal> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        decimal sum = 0m;
        foreach (decimal v in values)
        {
            sum = checked(sum + v);
        }

        return sum / values.Count;
    }

    private static decimal? Quantile(decimal[] sorted, decimal probability)
    {
        if (sorted.Length == 0)
        {
            return null;
        }

        decimal position = (sorted.Length - 1) * probability;
        int lower = (int)decimal.Floor(position);
        int upper = (int)decimal.Ceiling(position);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }
}
