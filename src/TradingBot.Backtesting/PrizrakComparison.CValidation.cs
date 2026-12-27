using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record PrizrakCValidationCell(int Mask, string Direction, decimal OffsetAtr,
    int LifetimeHours, PrizrakRun Run)
{
    /// <summary>Signal cuts paired by index with Run.Trades, in submission order.</summary>
    public required IReadOnlyList<DateTimeOffset> SubmittedUtc { get; init; }
}

public sealed record PrizrakCValidationReport(DateTimeOffset StartUtc, DateTimeOffset EndUtc, decimal InitialEquity,
    IReadOnlyList<string> Symbols, IReadOnlyList<PrizrakCValidationCell> Cells);

public static partial class PrizrakComparison
{
    // The audited Binance November archive labels 04:00 with the new 2h interval.
    // Its previous settlement was still on the 4h schedule. Preserve both raw rows.
    private static bool IsSolFundingTransition(ResearchFundingRateObservation prior,
        ResearchFundingRateObservation current) =>
        current.Symbol == "SOLUSDT" && prior.FundingIntervalHours == 4 && current.FundingIntervalHours == 2
        && prior.SettlementTime.Value == new DateTimeOffset(2022, 11, 10, 0, 0, 0, TimeSpan.Zero)
        && current.SettlementTime.Value == new DateTimeOffset(2022, 11, 10, 4, 0, 0, TimeSpan.Zero);

    /// <summary>Common-exit controls and two frozen passive variants. Each direction allocates independently.</summary>
    public static PrizrakCValidationReport RunCValidation(IReadOnlyList<PrizrakMarket> markets, DateTimeOffset startUtc,
        DateTimeOffset endUtc, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing,
        IReadOnlyList<decimal> stressMultipliers, DonchianFlowSignalPolicy donchian,
        CancellationToken cancellationToken = default)
    {
        CInputs inputs = PrepareCInputs(markets, startUtc, endUtc, costs, sizing, stressMultipliers,
            donchian, Study.CValidation, cancellationToken);
        List<PrizrakCValidationCell> cells = [];
        const CFactor passive = CFactor.Adaptive | CFactor.Limit;
        AddDirection("both", inputs.Candidates);
        AddDirection("long", inputs.Candidates.Where(c => c.Side == Direction.Long).ToArray());
        AddDirection("short", inputs.Candidates.Where(c => c.Side == Direction.Short).ToArray());
        return new(startUtc, endUtc, sizing.InitialEquityUsdt, inputs.Symbols, cells);

        void AddDirection(string direction, Candidate[] candidates)
        {
            AddScenario(CFactor.None, 0m, 0);
            foreach (CFactor factors in new[] { CFactor.Direction | passive, passive })
            {
                foreach (decimal offset in new[] { 0.10m, 0.25m, 0.50m })
                {
                    foreach (int lifetime in new[] { 1, 2, 4 })
                    {
                        AddScenario(factors, offset, lifetime);
                    }
                }
            }

            void AddScenario(CFactor factors, decimal offset, int lifetime)
            {
                ResearchExecutionCostProfile profile = factors == CFactor.None ? costs : inputs.Passive;
                foreach (decimal stress in inputs.Stresses)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    List<DateTimeOffset> submissions = [];
                    PrizrakRun run = Simulate(candidates, "C", "common", startUtc, endUtc,
                        profile.WithStressMultiplier(stress), sizing, cancellationToken, factors, offset,
                        lifetime, submissions);
                    cells.Add(new((int)factors, direction, offset, lifetime, run) { SubmittedUtc = submissions });
                }
            }
        }
    }
}
