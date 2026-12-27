using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakCMatrixTests
{
    private static readonly DateTimeOffset Origin = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResearchExecutionCostProfile Costs = new("fixture", 2m, 5m, 1m,
        new(1m, 0m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
    private static readonly DonchianFlowSignalPolicy Guarded = new(0.000001m, 13, 89, new(14, 1.25m, 2m, 0.25m));
    private static readonly ResearchSizingPolicy Sizing = new(10_000m, 0.01m, 5_000m);

    [Fact]
    public void AllMasksReconcileAndMaskZeroExactlyReplaysBothOriginalExitsAtEveryStress()
    {
        PrizrakMarket[] markets = [Market("Z"), Market("A", shortSide: true)];
        decimal[] stresses = [1m, 1.5m, 2m];
        var baseline = PrizrakComparison.Run(markets, Origin.AddHours(160), Origin.AddHours(161),
            Costs, Sizing, stresses, Guarded, TestContext.Current.CancellationToken);
        var matrix = Matrix(markets, stresses: stresses);
        Assert.Equal(["A", "Z"], matrix.Symbols);
        Assert.Equal(192, matrix.Cells.Count);
        Assert.Equal(JsonSerializer.Serialize(baseline.Runs.Where(r => r.Family == "C")),
            JsonSerializer.Serialize(matrix.Cells.Where(c => c.Mask == 0).Select(c => c.Run)));
        Assert.Equal(Enumerable.Range(0, 32), matrix.Cells.Select(c => c.Mask).Distinct());
        Assert.Equal(192, matrix.Cells.DistinctBy(c => (c.Mask, c.Run.Exit, c.Run.Stress)).Count());
        Assert.All(matrix.Cells, cell =>
        {
            PrizrakRun run = cell.Run;
            Assert.Equal("C", run.Family);
            Assert.Equal(2, run.Candidates);
            Assert.Equal(run.Candidates, run.Skipped.Values.Sum() + run.Trades.Count);
            Assert.Equal(98, run.HourlyEquity.Count);
            Assert.Equal(run.Net, run.Gross - run.Fees - run.Spread - run.Slippage - run.Funding, 12);
            Assert.Equal(matrix.InitialEquity + run.Net, run.HourlyEquity[^1], 12);
        });
    }

    [Fact]
    public void StaleShortAndWeakTrendAreIndependentlyRejected()
    {
        var stale = Market("S", shortSide: true);
        ((ScreenerBar[])stale.Higher)[38] = Candle("S", 152, 80m, 81m, 79m, 80m, 4);
        var weak = Market("W", slope: 0.01m);
        var matrix = Matrix([weak, stale]);
        Assert.Equal(2, Cell(matrix, 0).Trades.Count);
        Assert.Equal("W", Assert.Single(Cell(matrix, 1).Trades).Symbol);
        Assert.Equal("S", Assert.Single(Cell(matrix, 2).Trades).Symbol);
        Assert.Empty(Cell(matrix, 3).Trades);
        Assert.Equal(1, Cell(matrix, 3).Skipped["direction-filter"]);
        Assert.Equal(1, Cell(matrix, 3).Skipped["strength-filter"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAnInterveningCloseStrictlyBeyondTheFilledImpulseRearmsTheCorrection(bool shortSide)
    {
        var same = Matrix([Repeated(shortSide, 105m)], end: 164);
        var fresh = Matrix([Repeated(shortSide, 105.01m)], end: 164);
        foreach (string exit in new[] { "common", "native" })
        {
            Assert.Equal(2, Cell(same, 0, exit).Trades.Count);
            Assert.Single(Cell(same, 4, exit).Trades);
            Assert.Equal(1, Cell(same, 4, exit).Skipped["same-correction"]);
            Assert.Equal(2, Cell(fresh, 4, exit).Trades.Count);
        }
    }

    [Fact]
    public void AConfirmedRegimeChangeClearsThePreviousFilledImpulse()
    {
        var market = Market("R");
        Set(market, 160, 102m, 103m, 98m, 102m);
        for (int i = 40; i < market.Higher.Count; i++)
        {
            ((ScreenerBar[])market.Higher)[i] = Candle("R", i * 4, 80m, 81m, 79m, 80m, 4);
        }
        Set(market, 201, 101m, 102m, 95m, 97m);
        Set(market, 202, 101m, 102m, 96m, 97m);
        Set(market, 203, 97m, 98m, 96m, 97m);
        var run = Cell(Matrix([market], end: 204), 4);
        Assert.Equal(["Long", "Short"], run.Trades.Select(t => t.Side));
    }

    [Fact]
    public void ExpiredOrderDoesNotConsumeTheCorrectionAndItsReservationExpires()
    {
        var market = Repeated(false, 105m);
        Set(market, 160, 102m, 103m, 101.9m, 102m);
        var run = Cell(Matrix([market], end: 164), 20);
        Assert.Equal(1, run.Skipped["rejected-limit-unfilled"]);
        Assert.Equal(Origin.AddHours(163), Assert.Single(run.Trades).EntryUtc);
    }

    [Fact]
    public void MissesReserveSlotsForTheWholeCutButMarketableOrdersDoNot()
    {
        var a = Market("A");
        var b = Market("B");
        var c = Market("C");
        var d = Market("D");
        Set(a, 160, 102m, 103m, 101.9m, 102m);
        Set(b, 160, 102m, 103m, 98m, 102m);
        var held = Cell(Matrix([d, b, c, a]), 16);
        Assert.Equal(["B", "C"], held.Trades.Select(t => t.Symbol));
        Assert.Equal(1, held.Skipped["rejected-limit-unfilled"]);
        Assert.Equal(1, held.Skipped["position-cap"]);
        Set(a, 160, 101m, 103m, 100m, 102m);
        var released = Cell(Matrix([d, b, c, a]), 16);
        Assert.Equal(["B", "C", "D"], released.Trades.Select(t => t.Symbol));
        Assert.Equal(1, released.Skipped["rejected-limit-marketable"]);
    }

    [Fact]
    public void GrossCapAppliesBeforeBothMissesAndFillsAndReleasesAtNextCut()
    {
        var a = Market("A");
        var b = Market("B");
        Set(a, 160, 102m, 103m, 101.9m, 102m);
        Set(b, 160, 102m, 103m, 101.9m, 102m);
        var run = Cell(Matrix([Market("C"), b, a, Market("D", shift: 1)], end: 162,
            sizing: new(10_000m, 0.04m, 9_500m)), 16);
        Assert.Equal(1, run.Skipped["rejected-limit-unfilled"]);
        Assert.Equal(2, run.Skipped["gross-cap"]);
        Assert.Equal("D", Assert.Single(run.Trades).Symbol);
    }

    [Fact]
    public void PassiveFillMarksFeesAndPnlOnlyWhenTheBarClosesIncludingImmediateStops()
    {
        var market = Market("A");
        var run = Cell(Matrix([market]), 16);
        var trade = Assert.Single(run.Trades);
        Assert.Equal(Origin.AddHours(160), trade.EntryUtc);
        Assert.Equal(trade.EntryReference, trade.EntryFill);
        Assert.Equal(10_000m, run.HourlyEquity[0]);
        Assert.Equal(10_000m - trade.EntryNotional * 0.0002m + trade.Quantity * (102m - trade.EntryFill),
            run.HourlyEquity[1], 12);
        Set(market, 160, 102m, 103m, 98m, 102m);
        var stopped = Cell(Matrix([market]), 16);
        Assert.Equal(Origin.AddHours(161), Assert.Single(stopped.Trades).ExitUtc);
        Assert.Equal(10_000m, stopped.HourlyEquity[0]);
        Assert.Equal(10_000m + stopped.Net, stopped.HourlyEquity[1], 12);
    }

    [Fact]
    public void FullHigherRunoffAndCancellationAreRequired()
    {
        var market = Market("A");
        Assert.Throws<InvalidDataException>(() => Matrix([market with { Higher = market.Higher.Take(62).ToArray() }]));
        Assert.Throws<OperationCanceledException>(() => PrizrakComparison.RunCMatrix([market],
            Origin.AddHours(160), Origin.AddHours(161), Costs, Sizing, [1m], Guarded, new(true)));
    }

    private static PrizrakCMatrixReport Matrix(PrizrakMarket[] markets, int end = 161,
        ResearchSizingPolicy? sizing = null, decimal[]? stresses = null) =>
        PrizrakComparison.RunCMatrix(markets, Origin.AddHours(160), Origin.AddHours(end), Costs,
            sizing ?? Sizing, stresses ?? [1m], Guarded, TestContext.Current.CancellationToken);

    private static PrizrakRun Cell(PrizrakCMatrixReport matrix, int mask, string exit = "common") =>
        Assert.Single(matrix.Cells, c => c.Mask == mask && c.Run.Exit == exit && c.Run.Stress == 1m).Run;

    private static PrizrakMarket Repeated(bool shortSide, decimal intervening)
    {
        var market = Market("A", shortSide);
        Set(market, 160, 102m, 103m, 98m, 102m, shortSide);
        Set(market, 161, 102m, 108m, 101m, intervening, shortSide);
        Set(market, 162, 104m, 107m, 102m, 106m, shortSide);
        Set(market, 163, 106m, 107m, 104m, 106m, shortSide);
        return market;
    }

    private static PrizrakMarket Market(string symbol, bool shortSide = false, decimal slope = 1m, int shift = 0)
    {
        var bars = Enumerable.Range(0, 320).Select(i => i < 160 + shift
            ? Candle(symbol, i, 100m, 101m, 99m, 100m)
            : Candle(symbol, i, 102m, 103m, 101m, 102m, shortSide: shortSide)).ToArray();
        var higher = Enumerable.Range(0, 80).Select(i =>
            Candle(symbol, i * 4, 100m + i * slope, 101m + i * slope, i == 10 ? 90m : 99m + i * slope,
                100m + i * slope, 4, shortSide)).ToArray();
        var funding = new ResearchFundingSeries(symbol, new(["2025-01"]), new(Enumerable.Range(0, 40).Select(i =>
            ResearchFundingRateObservation.Create(symbol, Origin.AddHours(8 * i).ToUnixTimeMilliseconds(), 8, 0.001m))));
        var market = new PrizrakMarket(symbol, bars, higher, funding, new(0.01m, 0.001m, 0.001m, 5m));
        Set(market, 158 + shift, 100m, 105m, 99.5m, 102m, shortSide);
        Set(market, 159 + shift, 100m, 103m, 99.5m, 102m, shortSide);
        return market;
    }

    private static void Set(PrizrakMarket market, int i, decimal open, decimal high, decimal low, decimal close,
        bool shortSide = false) =>
        ((ScreenerBar[])market.Setup)[i] = Candle(market.Symbol, i, open, high, low, close, shortSide: shortSide);

    private static ScreenerBar Candle(string symbol, int i, decimal open, decimal high, decimal low, decimal close,
        int hours = 1, bool shortSide = false)
    {
        if (shortSide) (open, high, low, close) = (200m - open, 200m - low, 200m - high, 200m - close);
        UtcTimestamp start = new(Origin.AddHours(i)), end = new(Origin.AddHours(i + hours));
        Bar bar = new($"{symbol}-{hours}-{i}", new(symbol), end, start, end,
            new(open), new(high), new(low), new(close), new(10m));
        return new("fixture", bar, 10m * close, end, end, i + 1);
    }
}
