using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record PrizrakCCell(int Mask, PrizrakRun Run);

public sealed record PrizrakCMatrixReport(DateTimeOffset StartUtc, DateTimeOffset EndUtc, decimal InitialEquity,
    IReadOnlyList<string> Symbols, IReadOnlyList<PrizrakCCell> Cells);

public static partial class PrizrakComparison
{
    [Flags]
    private enum CFactor
    {
        None = 0,
        Direction = 1,
        Strength = 2,
        OnePerCorrection = 4,
        Adaptive = 8,
        Limit = 16
    }

    private sealed record CInputs(Candidate[] Candidates, History[] Histories, string[] Symbols, decimal[] Stresses,
        ResearchExecutionCostProfile Passive);

    private static CInputs PrepareCInputs(IReadOnlyList<PrizrakMarket> markets, DateTimeOffset startUtc,
        DateTimeOffset endUtc, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing,
        IReadOnlyList<decimal> stressMultipliers, DonchianFlowSignalPolicy donchian,
        Study study, CancellationToken cancellationToken)
    {
        ValidateArguments(markets, startUtc, endUtc, costs, sizing, stressMultipliers, donchian);
        cancellationToken.ThrowIfCancellationRequested();
        decimal[] stresses = stressMultipliers.ToArray();
        PrizrakMarket[] ordered = markets.OrderBy(m => m.Symbol, StringComparer.Ordinal)
            .Select(m => m with { Setup = m.Setup.ToArray(), Higher = m.Higher.ToArray() }).ToArray();
        Dictionary<string, List<Candidate>> groups = new(StringComparer.Ordinal) { ["C"] = [] };
        History[] histories = new History[ordered.Length];
        for (int i = 0; i < ordered.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            histories[i] = Collect(ordered[i], startUtc, endUtc, donchian, groups, cancellationToken, study);
        }

        Candidate[] sorted = groups["C"].OrderBy(c => c.At).ThenBy(c => c.Symbol, StringComparer.Ordinal).ToArray();
        ResearchExecutionCostProfile passive = new(costs.Version, costs.MakerFeeBps, costs.TakerFeeBps,
            costs.HalfSpreadBps, costs.Slippage, ResearchLiquidityRole.Maker, ResearchLiquidityRole.Taker,
            ResearchLiquidityRole.Taker, costs.StressMultiplier);
        return new(sorted, histories, ordered.Select(m => m.Symbol).ToArray(), stresses, passive);
    }

    /// <summary>Independent C portfolios on one frozen signal stream, ordered by mask, exit and stress.</summary>
    public static PrizrakCMatrixReport RunCMatrix(IReadOnlyList<PrizrakMarket> markets, DateTimeOffset startUtc,
        DateTimeOffset endUtc, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing,
        IReadOnlyList<decimal> stressMultipliers, DonchianFlowSignalPolicy donchian,
        CancellationToken cancellationToken = default)
    {
        CInputs inputs = PrepareCInputs(markets, startUtc, endUtc, costs, sizing, stressMultipliers,
            donchian, Study.CMatrix, cancellationToken);
        List<PrizrakCCell> cells = [];
        for (int mask = 0; mask < 32; mask++)
        {
            CFactor factors = (CFactor)mask;
            ResearchExecutionCostProfile profile = factors.HasFlag(CFactor.Limit) ? inputs.Passive : costs;
            foreach (string exit in new[] { "common", "native" })
            {
                foreach (decimal stress in inputs.Stresses)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    cells.Add(new(mask, Simulate(inputs.Candidates, "C", exit, startUtc, endUtc,
                        profile.WithStressMultiplier(stress), sizing, cancellationToken, factors)));
                }
            }
        }
        return new(startUtc, endUtc, sizing.InitialEquityUsdt, inputs.Symbols, cells);
    }

    private static string? Filter(Candidate candidate, CFactor factors, Dictionary<string, Candidate> lastFill)
    {
        PrizrakCFrame frame = candidate.History.Frames[candidate.Index];
        if (factors.HasFlag(CFactor.Direction) && !frame.DirectionPass) return "direction-filter";
        if (factors.HasFlag(CFactor.Strength) && !frame.StrengthPass) return "strength-filter";
        if (!factors.HasFlag(CFactor.OnePerCorrection)
            || !lastFill.TryGetValue(candidate.Symbol, out Candidate? previous)
            || frame.RegimeId != previous.History.Frames[previous.Index].RegimeId)
        {
            return null;
        }

        // The retest cannot advance its own impulse. Only a completed intervening
        // close strictly beyond the previous filled signal's target starts a new correction.
        for (int i = previous.Index + 1; i < candidate.Index; i++)
        {
            decimal close = candidate.History.Bars[i].Close.Value;
            if (previous.Side == Direction.Long ? close > previous.NativeTarget : close < previous.NativeTarget)
            {
                return null;
            }
        }
        return "same-correction";
    }
}
