using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakComparisonTests
{
    private static readonly DateTimeOffset Origin = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResearchExecutionCostProfile Costs = new("fixture", 2m, 5m, 1m,
        new(1m, 0m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
    private static readonly DonchianFlowSignalPolicy Guarded = new(0.000001m, 13, 89, new(14, 1.25m, 2m, 0.25m));

    [Fact]
    public void LastPermittedOpenRunsOffForNinetySixHoursAndAccountsForEveryStressCell()
    {
        PrizrakReport result = Run([Market()], stresses: [1m, 1.5m, 2m]);
        Assert.Equal(24, result.Runs.Count);
        var trade = Assert.Single(Cell(result, "A").Trades);
        Assert.Equal(Origin.AddHours(160), trade.EntryUtc);
        Assert.Equal(Origin.AddHours(256), trade.ExitUtc);
        Assert.Equal("declared-time-exit-next-open", trade.Reason);
        Assert.Equal(12, trade.FundingEvents);
        Assert.All(result.Runs, run =>
        {
            Assert.Equal(run.Candidates, run.Trades.Count + run.Skipped.Values.Sum());
            Assert.Equal(98, run.HourlyEquity.Count);
            Assert.Equal(run.Net, run.Gross - run.Fees - run.Spread - run.Slippage - run.Funding, 12);
            Assert.Equal(result.InitialEquity + run.Net, run.HourlyEquity[^1], 12);
        });
        Assert.DoesNotContain(Run([Market(shift: 2)]).Runs, run => run.Candidates != 0);
    }

    [Fact]
    public void EquityMarksEntryFeesPartialProceedsSettlementAndRemainingQuantityAtTheCorrectHour()
    {
        PrizrakMarket market = Market();
        Set(market, 167, 102m, 104m, 101m, 103.5m);
        Set(market, 168, 103.5m, 106m, 103m, 105m);
        PrizrakRun cell = Cell(Run([market]), "A");
        PrizrakTrade trade = Assert.Single(cell.Trades);
        Assert.Equal(2, trade.Legs.Count);
        PrizrakExitLeg partial = trade.Legs[0];
        Assert.Equal(Origin.AddHours(168), partial.TimeUtc);
        Assert.Equal(Origin.AddHours(169), trade.ExitUtc);
        Assert.Equal(trade.Quantity, trade.Legs.Sum(l => l.Quantity));
        Assert.Equal(trade.Quantity * 103.5m * 0.001m, trade.Funding);
        decimal entryCost = trade.EntryNotional * 0.0005m + trade.Quantity * (trade.EntryFill - trade.EntryReference);
        Assert.Equal(10_000m - entryCost, cell.HourlyEquity[0], 12);
        Assert.Equal(cell.HourlyEquity[0], cell.HourlyEquity[7]);
        Assert.Equal(cell.HourlyEquity[0] + partial.Gross - partial.ExecutionCosts - trade.Funding
            + (trade.Quantity - partial.Quantity) * 1.5m, cell.HourlyEquity[8], 12);
        Assert.Equal(10_000m + trade.Net, cell.HourlyEquity[9], 12);
        Assert.Equal(entryCost, cell.MaxDrawdownQuote, 12);
        Assert.Equal(entryCost / 100m, cell.MaxDrawdownPercent, 12);
    }

    [Fact]
    public void StopTakesPriorityOverBothTargetsAndTheSlotRemainsReservedForTheEntryHour()
    {
        var markets = new[] { Market("D"), Market("C"), Market("A"), Market("B") };
        foreach (var market in markets) Set(market, 160, 102m, 110m, 96m, 104m);
        PrizrakRun cell = Cell(Run(markets), "A");
        Assert.Equal(["A", "B", "C"], cell.Trades.Select(t => t.Symbol));
        Assert.Equal(1, cell.Skipped["position-cap"]);
        Assert.All(cell.Trades, t =>
        {
            Assert.True(t.Collision);
            Assert.Equal("Stop", Assert.Single(t.Legs).Role);
            Assert.Equal(t.InitialStop, t.Legs[0].Reference);
            Assert.Equal(Origin.AddHours(161), t.ExitUtc);
        });
        Assert.Equal(-cell.Net, cell.MaxDrawdownQuote, 12);
        Assert.Equal(0m, cell.ProfitFactor);
    }

    [Fact]
    public void GrossLimitReleasesOnlyTheExecutedPartialAtTheNextCut()
    {
        ResearchSizingPolicy large = new(10_000m, 0.04m, 9_500m);
        PrizrakMarket first = Market("A");
        PrizrakMarket later = Market("B", 1);
        Set(later, 159, 100m, 105m, 99.5m, 100m);
        PrizrakRun held = Cell(Run([later, first], end: 162, sizing: large), "A");
        Assert.Equal(1, held.Skipped["gross-cap"]);
        Assert.Single(held.Trades);
        Set(first, 160, 102m, 104m, 101m, 103m);
        PrizrakRun reduced = Cell(Run([later, first], end: 162, sizing: large), "A");
        Assert.Equal(["A", "B"], reduced.Trades.Select(t => t.Symbol));
        Assert.Equal(reduced.Trades[1].EntryUtc, reduced.Trades[0].Legs[0].TimeUtc);
        Assert.True(reduced.Trades[0].ExitUtc > reduced.Trades[1].EntryUtc);
    }

    [Fact]
    public void HybridTrailWaitsForImpulseExitAndUsesOnlyPreviousThirteenBars()
    {
        PrizrakMarket market = Market();
        Set(market, 174, 102m, 103m, 100.25m, 102m);
        Set(market, 175, 102m, 106m, 101m, 104m);
        Set(market, 176, 104m, 105m, 99.7m, 101m);
        var trade = Assert.Single(Cell(Run([market]), "C").Trades);
        Assert.Equal(2, trade.Legs.Count);
        Assert.Equal(105m, trade.Legs[0].Reference);
        Assert.Equal(Origin.AddHours(176), trade.Legs[0].TimeUtc);
        Assert.Equal(100.25m, trade.LastStop);
        Assert.Equal(Origin.AddHours(177), trade.ExitUtc);
        Assert.Equal("Stop", trade.Legs[1].Role);
    }

    [Fact]
    public void PriorPositionMustExitBeforeTheNextSignalCanReenterTheSameSymbol()
    {
        PrizrakMarket market = Market();
        var held = Cell(Run([market], start: 159), "A");
        Assert.Equal(1, held.Skipped["symbol-busy"]);
        Set(market, 159, 100m, 103m, 99m, 102m);
        var reentry = Cell(Run([market], start: 159), "A");
        Assert.Equal(2, reentry.Trades.Count);
        Assert.Equal(reentry.Trades[0].ExitUtc, reentry.Trades[1].EntryUtc);
    }

    [Fact]
    public void DonchianRejectsNativeTargetBehindSignalWhileKeepingTheCommonEntry()
    {
        PrizrakMarket market = Market();
        Set(market, 158, 100m, 105m, 99.5m, 102m, 200_000_000m);
        var result = Run([market], start: 159, end: 160);
        Assert.Single(Cell(result, "Donchian", "common").Trades);
        Assert.Equal(1, Cell(result, "Donchian").Skipped["rejected-target-not-ahead"]);
    }

    [Fact]
    public void NonpositiveEquityStopsEntriesEvenIfRunoffLaterRestoresCapital()
    {
        var first = WithFundingShock(Market("A"), 4m);
        var noMoreSignals = Cell(Run([first]), "A");
        Assert.Equal(Origin.AddHours(168), noMoreSignals.CapitalExhaustedAtUtc);
        Assert.True(noMoreSignals.HourlyEquity[8] < 0m);
        Assert.True(noMoreSignals.HourlyEquity[16] > 0m);
        Assert.True(noMoreSignals.MaxDrawdownPercent > 100m);
        var later = Market("B", 18);
        var stopped = Cell(Run([first, later], end: 179), "A");
        Assert.Equal(noMoreSignals.CapitalExhaustedAtUtc, stopped.CapitalExhaustedAtUtc);
        Assert.Equal(2, stopped.Skipped["capital-exhausted"]);
        Assert.Equal(noMoreSignals.Net, stopped.Net);
        Assert.Equal(10_000m + stopped.Net, stopped.HourlyEquity[^1], 12);
    }

    [Fact]
    public void EntryCostsCanConsumeRemainingCashAndBlockLaterAlphabeticalEntriesAtSameCut()
    {
        var first = Market("A");
        PrizrakRun control = Cell(Run([first]), "A");
        decimal shock = (control.HourlyEquity[0] - 0.01m) / (control.Trades[0].Quantity * 102m);
        var second = Market("B", 8);
        var third = Market("C", 8);
        Set(second, 166, 100m, 105m, 99.5m, 100m);
        Set(third, 166, 100m, 105m, 99.5m, 100m);
        var stopped = Cell(Run([third, second, WithFundingShock(first, shock)], end: 169), "A");
        Assert.Equal(["A", "B"], stopped.Trades.Select(t => t.Symbol));
        Assert.Equal(Origin.AddHours(168), stopped.CapitalExhaustedAtUtc);
        Assert.Equal(1, stopped.Skipped["capital-exhausted"]);
        Assert.True(stopped.HourlyEquity[8] <= 0m);
    }

    private static PrizrakMarket WithFundingShock(PrizrakMarket market, decimal rate)
    {
        var observations = market.Funding.Observations.Select(o =>
            ResearchFundingRateObservation.Create(market.Symbol, o.RawCalcTimeMilliseconds, 8,
                o.SettlementTime.Value == Origin.AddHours(168) ? rate
                    : o.SettlementTime.Value == Origin.AddHours(176) ? -rate : o.FundingRate));
        return market with { Funding = new(market.Symbol, new(["2025-01"]), new(observations)) };
    }

    [Fact]
    public void GapsCoverageMismatchesAndDuplicatesCannotSilentlyImproveTheReport()
    {
        var market = Market();
        Assert.Throws<ArgumentException>(() => Run([market, market]));
        Assert.Throws<InvalidDataException>(() => Run([market with { Setup = market.Setup.Take(256).ToArray() }]));
        Assert.Throws<InvalidDataException>(() => Run([market with { Setup = market.Setup.Where((_, i) => i != 170).ToArray() }]));
        Assert.Throws<InvalidDataException>(() => Run([market with { Symbol = "OTHER" }]));
        Assert.Throws<InvalidDataException>(() => Run([market with { Higher = market.Higher.Skip(25).ToArray() }]));
        Assert.Equal(1, Cell(Run([market with { Higher = market.Higher.Take(39).ToArray() }]), "A").Candidates);
        var funding = new ResearchFundingSeries(market.Symbol, new(["2025-01"]),
            new(market.Funding.Observations.Where(o => o.SettlementTime.Value != Origin.AddHours(168))));
        Assert.Throws<InvalidDataException>(() => Run([market with { Funding = funding }]));
        Assert.Throws<OperationCanceledException>(() => PrizrakComparison.Run([market], Origin.AddHours(160),
            Origin.AddHours(161), Costs, new(10_000m, 0.01m, 5_000m), [1m], Guarded, new(true)));
    }

    private static PrizrakReport Run(IReadOnlyList<PrizrakMarket> markets, int start = 160, int end = 161,
        ResearchSizingPolicy? sizing = null, decimal[]? stresses = null) =>
        PrizrakComparison.Run(markets, Origin.AddHours(start), Origin.AddHours(end), Costs,
            sizing ?? new(10_000m, 0.01m, 5_000m), stresses ?? [1m], Guarded);

    private static PrizrakRun Cell(PrizrakReport report, string family, string exit = "native") =>
        Assert.Single(report.Runs, c => c.Family == family && c.Exit == exit && c.Stress == 1m);

    private static PrizrakMarket Market(string symbol = "BTCUSDT", int shift = 0)
    {
        var bars = Enumerable.Range(0, 288).Select(i => i < 160 + shift
            ? Candle(symbol, i, 100m, 101m, 99m, 100m) : Candle(symbol, i, 102m, 103m, 101m, 102m)).ToArray();
        var higher = Enumerable.Range(0, 72).Select(i =>
            Candle(symbol, i * 4, 100m + i, 101m + i, i == 10 ? 90m : 99m + i, 100m + i, hours: 4)).ToArray();
        var funding = new ResearchFundingSeries(symbol, new(["2025-01"]), new(Enumerable.Range(0, 36).Select(i =>
            ResearchFundingRateObservation.Create(symbol, Origin.AddHours(8 * i).ToUnixTimeMilliseconds(), 8, 0.001m))));
        var market = new PrizrakMarket(symbol, bars, higher, funding, new(0.01m, 0.001m, 0.001m, 5m));
        Set(market, 158 + shift, 100m, 105m, 99.5m, 102m);
        Set(market, 159 + shift, 100m, 103m, 99.5m, 102m);
        return market;
    }

    private static void Set(PrizrakMarket market, int i, decimal open, decimal high, decimal low, decimal close,
        decimal volume = 10m) =>
        ((ScreenerBar[])market.Setup)[i] = Candle(market.Symbol, i, open, high, low, close, volume);

    private static ScreenerBar Candle(string symbol, int i, decimal open, decimal high, decimal low, decimal close,
        decimal volume = 10m, int hours = 1)
    {
        UtcTimestamp start = new(Origin.AddHours(i)), end = new(Origin.AddHours(i + hours));
        Bar bar = new($"{symbol}-{hours}-{i}", new(symbol), end, start, end,
            new(open), new(high), new(low), new(close), new(volume));
        return new("fixture", bar, volume * close, end, end, i + 1);
    }
}
