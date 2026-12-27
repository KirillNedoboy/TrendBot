using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakCValidationTests
{
    private static readonly DateTimeOffset Origin = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Start = Origin.AddHours(160);
    private static readonly ResearchExecutionCostProfile Costs = new("fixture", 2m, 5m, 1m,
        new(1m, 0m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
    private static readonly DonchianFlowSignalPolicy Guarded = new(0.000001m, 13, 89, new(14, 1.25m, 2m, 0.25m));
    private static readonly ResearchSizingPolicy Sizing = new(10_000m, 0.01m, 5_000m);

    [Fact]
    public void FrozenGridMatchesExistingControlsAndFiltersDirectionBeforeAllocation()
    {
        PrizrakMarket[] markets = [Market("Z", shortSide: true), Market("C"), Market("B"), Market("A")];
        decimal[] stresses = [1m, 1.5m, 2m];
        var matrix = PrizrakComparison.RunCMatrix(markets, Start, Start.AddHours(1), Costs, Sizing,
            stresses, Guarded, TestContext.Current.CancellationToken);
        var report = Run(markets, 1, stresses: stresses);
        Assert.Equal(matrix.Symbols, report.Symbols);
        Assert.Equal(171, report.Cells.Count);
        Assert.Equal(171, report.Cells.DistinctBy(c =>
            (c.Direction, c.Mask, c.OffsetAtr, c.LifetimeHours, c.Run.Stress)).Count());
        Assert.All(report.Cells, cell =>
        {
            var run = cell.Run;
            Assert.Equal("common", run.Exit);
            Assert.Equal(run.Candidates, run.Trades.Count + run.Skipped.Values.Sum());
            Assert.Equal(run.Trades.Select(t => t.EntryUtc), cell.SubmittedUtc);
            Assert.Equal(report.InitialEquity + run.Net, run.HourlyEquity[^1], 12);
            if (cell.Mask == 0)
            {
                Assert.Equal((0m, 0), (cell.OffsetAtr, cell.LifetimeHours));
            }
            else
            {
                Assert.True(cell.Mask is 24 or 25);
                Assert.True(cell.OffsetAtr is 0.10m or 0.25m or 0.50m);
                Assert.True(cell.LifetimeHours is 1 or 2 or 4);
            }
            if (cell.Direction == "both" && (cell.Mask == 0 || (cell.OffsetAtr == 0.25m && cell.LifetimeHours == 1)))
            {
                var original = Assert.Single(matrix.Cells, c => c.Mask == cell.Mask && c.Run.Stress == run.Stress
                    && c.Run.Exit == run.Exit);
                Assert.Equal(JsonSerializer.Serialize(original.Run), JsonSerializer.Serialize(run));
            }
        });
        var controls = report.Cells.Where(c => c.Mask == 0 && c.Run.Stress == 1m).ToDictionary(c => c.Direction);
        Assert.Equal(1, controls["both"].Run.Skipped["position-cap"]);
        Assert.Equal(3, controls["long"].Run.Candidates);
        Assert.Equal("Z", Assert.Single(controls["short"].Run.Trades).Symbol);
        Assert.DoesNotContain(controls["both"].Run.Trades, trade => trade.Symbol == "Z");
    }

    [Fact]
    public void OnlyValidationAllowsTheExactSolNovemberFundingTransition()
    {
        DateTimeOffset start = new(2022, 11, 10, 0, 0, 0, TimeSpan.Zero);
        PrizrakMarket market = Transition("SOLUSDT", start);
        var validation = Replay(market, start);
        var trade = Assert.Single(Cell(validation, 1).Run.Trades);
        Assert.Equal(start.AddHours(96), trade.ExitUtc);
        Assert.Equal(47, trade.FundingEvents);
        Assert.Equal(trade.Quantity * 102m * 0.047m, trade.Funding);
        Assert.Throws<InvalidDataException>(() => PrizrakComparison.RunCMatrix([market], start,
            start.AddHours(1), Costs, Sizing, [1m], Guarded, TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => PrizrakComparison.Run([market], start,
            start.AddHours(1), Costs, Sizing, [1m], Guarded, TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => Replay(Transition("ETHUSDT", start), start));
        Assert.Throws<InvalidDataException>(() => Replay(Transition("SOLUSDT", start.AddDays(1)), start.AddDays(1)));
        Assert.Throws<InvalidDataException>(() => Replay(Transition("SOLUSDT", start, previousHours: 8), start));
        Assert.Throws<InvalidDataException>(() => Replay(Transition("SOLUSDT", start, skipSix: true), start));

        static PrizrakCValidationReport Replay(PrizrakMarket market, DateTimeOffset at) =>
            PrizrakComparison.RunCValidation([market], at, at.AddHours(1), Costs, Sizing, [1m], Guarded,
                TestContext.Current.CancellationToken);

        static PrizrakMarket Transition(string symbol, DateTimeOffset at, int previousHours = 4, bool skipSix = false)
        {
            var market = Market(symbol, origin: at.AddHours(-160));
            var rows = Enumerable.Range(0, 49).Where(i => i != 1 && (!skipSix || i != 3)).Select(i =>
                ResearchFundingRateObservation.Create(symbol, at.AddHours(i * 2).ToUnixTimeMilliseconds(),
                    i == 0 ? previousHours : 2, 0.001m));
            return market with { Funding = new(symbol, new(["2022-11"]), new(rows)) };
        }
    }

    [Fact]
    public void DelayedExecutionMarksTheActualFillBarAndCannotEnterDuringRunoff()
    {
        var market = Market("A", delay: 3);
        var clipped = Cell(Run([market], 3), 4);
        Assert.Empty(clipped.Run.Trades);
        Assert.Empty(clipped.SubmittedUtc);
        Assert.Equal(1, clipped.Run.Skipped["rejected-limit-unfilled"]);
        var filled = Cell(Run([market], 4), 4);
        var trade = Assert.Single(filled.Run.Trades);
        Assert.Equal(Start, Assert.Single(filled.SubmittedUtc));
        Assert.Equal(Start.AddHours(3), trade.EntryUtc);
        Assert.Equal(trade.EntryUtc.AddHours(96), trade.ExitUtc);
        Assert.All(filled.Run.HourlyEquity.Take(4), value => Assert.Equal(10_000m, value));
        Assert.Equal(10_000m - trade.EntryNotional * 0.0002m + trade.Quantity * (102m - trade.EntryFill),
            filled.Run.HourlyEquity[4], 12);
        Assert.Equal(10_000m + trade.Net, filled.Run.HourlyEquity[^1], 12);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissesAndDelayedFillsReserveCapacityUntilExpiryOrExit(bool grossCap)
    {
        List<PrizrakMarket> markets = [Market("A", delay: 3), Market("D", shift: 1), Market("E", shift: 2)];
        if (!grossCap) markets.AddRange([Market("B", delay: 3), Market("C", delay: 3)]);
        var report = Run(markets, 4, grossCap ? new(10_000m, 0.04m, 9_500m) : Sizing);
        string reason = grossCap ? "gross-cap" : "position-cap";
        var expired = Cell(report, 2).Run;
        Assert.Equal(1, expired.Skipped[reason]);
        Assert.Equal(grossCap ? 1 : 3, expired.Skipped["rejected-limit-unfilled"]);
        Assert.Equal("E", Assert.Single(expired.Trades).Symbol);
        var delayed = Cell(report, 4).Run;
        Assert.Equal(2, delayed.Skipped[reason]);
        Assert.Equal(grossCap ? 1 : 3, delayed.Trades.Count);
        Assert.All(delayed.Trades, t => Assert.Equal(Start.AddHours(3), t.EntryUtc));
    }

    private static PrizrakCValidationCell Cell(PrizrakCValidationReport report, int lifetime) =>
        Assert.Single(report.Cells, c => c.Mask == 24 && c.Direction == "both" && c.OffsetAtr == 0.25m
            && c.LifetimeHours == lifetime);

    private static PrizrakCValidationReport Run(IReadOnlyList<PrizrakMarket> markets, int hours,
        ResearchSizingPolicy? sizing = null, decimal[]? stresses = null) =>
        PrizrakComparison.RunCValidation(markets, Start, Start.AddHours(hours), Costs,
            sizing ?? Sizing, stresses ?? [1m], Guarded, TestContext.Current.CancellationToken);

    private static PrizrakMarket Market(string symbol, int shift = 0, int delay = 0, bool shortSide = false,
        DateTimeOffset? origin = null)
    {
        int signal = 160 + shift;
        var bars = Enumerable.Range(0, 272).Select(i => i < signal
            ? Candle(i, 100m, 101m, 99m, 100m)
            : i < signal + delay ? Candle(i, 102m, 103m, 101.9m, 102.5m)
            : Candle(i, 102m, 103m, 101m, 102m)).ToArray();
        bars[signal - 2] = Candle(signal - 2, 100m, 105m, 99.5m, shift == 0 ? 102m : 100m);
        bars[signal - 1] = Candle(signal - 1, 100m, 103m, 99.5m, 102m);
        var higher = Enumerable.Range(0, 68).Select(i =>
            Candle(i * 4, 100m + i, 101m + i, i == 10 ? 90m : 99m + i, 100m + i, 4)).ToArray();
        var funding = new ResearchFundingSeries(symbol, new(["2025-01"]), new(Enumerable.Range(0, 34).Select(i =>
            ResearchFundingRateObservation.Create(symbol, Origin.AddHours(8 * i).ToUnixTimeMilliseconds(), 8, 0.001m))));
        return new(symbol, bars, higher, funding, new(0.01m, 0.001m, 0.001m, 5m));

        ScreenerBar Candle(int i, decimal open, decimal high, decimal low, decimal close, int hours = 1)
        {
            if (shortSide) (open, high, low, close) = (200m - open, 200m - low, 200m - high, 200m - close);
            UtcTimestamp start = new((origin ?? Origin).AddHours(i)), end = new((origin ?? Origin).AddHours(i + hours));
            Bar bar = new($"{symbol}-{hours}-{i}", new(symbol), end, start, end,
                new(open), new(high), new(low), new(close), new(10m));
            return new("fixture", bar, 10m * close, end, end, i + 1);
        }
    }
}
