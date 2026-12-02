using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalValidationCost(string Version, decimal EntryFeeBps, decimal ExitFeeBps,
    decimal HalfSpreadBpsPerLeg, decimal SlippageBpsPerLeg, decimal? FundingCostPercent);
public sealed record SignalValidationMetrics(int Opportunities, int Closed, int Ambiguous, int Censored,
    int MissingPath, int Rejected, int UnknownNet, decimal? GrossExpectancyPercent, decimal? ModeledNetExpectancyPercent,
    decimal? GrossProfitFactor, decimal? ModeledNetProfitFactor, decimal? WinRate, decimal? AverageWin,
    decimal? AverageLoss, decimal? PayoffRatio, decimal? Median, decimal? FifthPercentile,
    decimal? MeanMae, decimal? MeanMfe, decimal? MeanHoldingHours);
public sealed record SignalValidationCell(string Scope, string Dimension, string Trial, string Timeframe,
    string Exit, string CostVersion, SignalValidationMetrics Metrics);

/// <summary>Price-equivalent scenario returns, not fills or account returns. Unknown paths stay in denominators.</summary>
public static class SignalValidationAnalysis
{
    public static void Validate(SignalValidationCost cost)
    {
        ArgumentNullException.ThrowIfNull(cost);
        ArgumentException.ThrowIfNullOrWhiteSpace(cost.Version);
        if (cost.EntryFeeBps < 0m || cost.ExitFeeBps < 0m || cost.HalfSpreadBpsPerLeg < 0m
            || cost.SlippageBpsPerLeg < 0m || cost.FundingCostPercent < 0m)
            throw new ArgumentException("Scenario costs must be explicit and nonnegative.", nameof(cost));
    }

    public static decimal? ModeledNet(Direction direction, decimal? grossPercent, SignalValidationCost cost)
    {
        Validate(cost);
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (grossPercent is not { } gross || cost.FundingCostPercent is not { } funding) return null;
        decimal exitRatio = 1m + (direction == Direction.Long ? gross : -gross) / 100m;
        if (exitRatio <= 0m) return null;
        decimal entryCosts = (cost.EntryFeeBps + cost.HalfSpreadBpsPerLeg + cost.SlippageBpsPerLeg) / 100m;
        decimal exitCosts = exitRatio * (cost.ExitFeeBps + cost.HalfSpreadBpsPerLeg + cost.SlippageBpsPerLeg) / 100m;
        return checked(gross - entryCosts - exitCosts - funding);
    }

    public static SignalValidationMetrics Calculate(IReadOnlyList<SignalResearchObservation> rows,
        string exit, SignalValidationCost cost)
    {
        Validate(cost);
        List<ResearchHoldingOutcome> outcomes = [];
        List<decimal> gross = [], net = [];
        int missing = 0;
        foreach (SignalResearchObservation row in rows)
        {
            if (row.Repeated) continue;
            ResearchHoldingOutcome? outcome = row.HoldingOutcomes.SingleOrDefault(item => item.PolicyVersion == exit);
            if (outcome is null) { missing++; continue; }
            outcomes.Add(outcome);
            if (outcome.State != ResearchHoldingState.Closed || outcome.GrossPriceReturnPercent is not { } value) continue;
            gross.Add(value);
            if (ModeledNet(row.Direction, value, cost) is { } modeled) net.Add(modeled);
        }
        decimal[] sorted = net.Order().ToArray();
        decimal[] wins = net.Where(value => value > 0m).ToArray(), losses = net.Where(value => value < 0m).ToArray();
        decimal? averageWin = Mean(wins), averageLoss = Mean(losses);
        return new(rows.Count(row => !row.Repeated), gross.Count,
            outcomes.Count(item => item.State == ResearchHoldingState.Ambiguous),
            outcomes.Count(item => item.State == ResearchHoldingState.Censored),
            missing + outcomes.Count(item => item.State == ResearchHoldingState.MissingPath),
            outcomes.Count(item => item.State == ResearchHoldingState.Rejected), gross.Count - net.Count,
            Mean(gross), net.Count == gross.Count ? Mean(net) : null, ProfitFactor(gross),
            net.Count == gross.Count ? ProfitFactor(net) : null, net.Count == 0 ? null : (decimal)wins.Length / net.Count,
            averageWin, averageLoss, averageLoss is < 0m && averageWin is { } gain ? gain / -averageLoss : null,
            Quantile(sorted, 0.5m), Quantile(sorted, 0.05m),
            Mean(outcomes.Where(item => item.MaximumAdversePercent is not null).Select(item => item.MaximumAdversePercent!.Value)),
            Mean(outcomes.Where(item => item.MaximumFavorablePercent is not null).Select(item => item.MaximumFavorablePercent!.Value)),
            Mean(outcomes.Where(item => item.DurationHours is not null).Select(item => item.DurationHours!.Value)));
    }

    public static IEnumerable<SignalValidationCell> Cells(IReadOnlyList<SignalResearchObservation> source,
        IReadOnlyList<SignalValidationCost> costs)
    {
        foreach (var scope in new (string Name, Func<SignalResearchObservation, string> Key)[]
        {
            ("all", _ => "all"), ("instrument", row => row.Instrument), ("direction", row => row.Direction.ToString()),
            ("regime", row => row.Regime.ToString()), ("period", row => row.Period),
            ("instrument-direction-regime", row => row.Instrument + "/" + row.Direction + "/" + row.Regime)
        })
            foreach (var group in source.GroupBy(row => (row.Trial, row.SetupTimeframe, Dimension: scope.Key(row)))
                .OrderBy(group => group.Key.Trial, StringComparer.Ordinal).ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal)
                .ThenBy(group => group.Key.Dimension, StringComparer.Ordinal))
            {
                SignalResearchObservation[] rows = group.ToArray();
                foreach (ResearchHoldingExit exit in Enum.GetValues<ResearchHoldingExit>())
                    foreach (SignalValidationCost cost in costs)
                        yield return new(scope.Name, group.Key.Dimension, group.Key.Trial, group.Key.SetupTimeframe,
                            "ohlc-reference-" + exit + "-v1", cost.Version, Calculate(rows, "ohlc-reference-" + exit + "-v1", cost));
            }
    }

    private static decimal? Mean(IEnumerable<decimal> values)
    {
        decimal sum = 0m; int count = 0;
        foreach (decimal value in values) { sum = checked(sum + value); count++; }
        return count == 0 ? null : sum / count;
    }
    private static decimal? ProfitFactor(IEnumerable<decimal> values)
    {
        decimal wins = 0m, losses = 0m;
        foreach (decimal value in values) if (value > 0m) wins += value; else losses -= value;
        return losses == 0m ? null : wins / losses;
    }
    private static decimal? Quantile(decimal[] sorted, decimal probability)
    {
        if (sorted.Length == 0) return null;
        decimal index = probability * (sorted.Length - 1);
        int lower = (int)decimal.Floor(index), upper = (int)decimal.Ceiling(index);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }
}
