using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakC45Tests
{
    private static readonly DateTimeOffset Start = new(2025, 1, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResearchExecutionCostProfile Costs = new("fixture", 2m, 5m, 1m,
        new(1m, 0m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
    private static readonly DonchianFlowSignalPolicy Guarded = new(0.000001m, 13, 89, new(14, 1.25m, 2m, 0.25m));
    private static readonly ResearchSizingPolicy Sizing = new(10_000m, 0.005m, 5_000m);

    [Fact]
    public void BothGridsReplayExactValidationControlsAndAllocateDirectionsIndependently()
    {
        PrizrakMarket[] markets = [Market("Z", true), Market("C"), Market("B"), Market("A")];
        decimal[] stresses = [1m, 1.5m, 2m];
        var original = PrizrakComparison.RunCValidation(markets, Start, Start.AddHours(2), Costs, Sizing,
            stresses, Guarded, TestContext.Current.CancellationToken);
        foreach (bool deep in new[] { false, true })
        {
            var report = Replay(markets, deep: deep, stresses: stresses);
            Assert.Equal(original.Symbols, report.Symbols);
            Assert.Equal(deep ? 144 : 153, report.Cells.Count);
            Assert.Equal(report.Cells.Count, report.Cells.DistinctBy(c => (c.Mask, c.Direction, c.Run.Stress)).Count());
            Assert.All(report.Cells, cell =>
            {
                Assert.InRange(cell.Mask, deep ? 0 : -1, 15);
                Assert.Contains(cell.Run.Stress, stresses);
                Assert.Equal(cell.Mask == -1 ? (0m, 0) : deep ? (0.50m, 4) : (0.25m, 1),
                    (cell.OffsetAtr, cell.LifetimeHours));
                Assert.Equal(cell.Direction switch { "both" => 4, "long" => 3, "short" => 1, _ => -1 },
                    cell.SourceCandidates);
                Assert.InRange(cell.Run.Candidates, 0, cell.SourceCandidates);
                Assert.Equal(cell.Run.Candidates, cell.Run.Skipped.Values.Sum() + cell.Run.Trades.Count);
                Assert.Equal(cell.Run.Trades.Count, cell.SignalUtc.Count);
                Assert.Equal(cell.Run.Trades.Count, cell.SubmittedUtc.Count);
                if (cell.Mask > 0) return;
                var control = Assert.Single(original.Cells, c => c.Direction == cell.Direction
                    && c.Run.Stress == cell.Run.Stress && c.Mask == (cell.Mask == -1 ? 0 : 24)
                    && c.OffsetAtr == cell.OffsetAtr && c.LifetimeHours == cell.LifetimeHours);
                Assert.Equal(JsonSerializer.Serialize(control.Run), JsonSerializer.Serialize(cell.Run));
                Assert.Equal(control.SubmittedUtc, cell.SubmittedUtc);
                Assert.Equal(cell.SubmittedUtc, cell.SignalUtc);
            });
            Assert.Equal(["A", "B", "C"], Cell(report, 4).Run.Trades.Select(t => t.Symbol));
            Assert.Equal("Z", Assert.Single(Cell(report, 4, "short").Run.Trades).Symbol);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmationRepricesAtDecisionAndAsymmetryChangesTheActualExit(bool shortSide)
    {
        var market = Market("A", shortSide);
        var report = Replay([market]);
        var cell = Cell(report, 12);
        var trade = Assert.Single(cell.Run.Trades);
        Assert.Equal(Start, Assert.Single(cell.SignalUtc));
        Assert.Equal(Start.AddHours(1), Assert.Single(cell.SubmittedUtc));
        Assert.Equal(Start.AddHours(1), trade.EntryUtc);
        Assert.Equal(shortSide ? 101m : 99m, trade.InitialStop);
        var frames = PrizrakResearch.CFrames(market.Setup, market.Higher);
        decimal limit = decimal.Floor((104m - 0.25m * frames[160].Atr!.Value) * 100m) / 100m;
        Assert.Equal(shortSide ? 200m - limit : limit, trade.EntryReference);
        Direction side = shortSide ? Direction.Short : Direction.Long;
        decimal distance = (shortSide ? 1.5m : 2.5m) * frames[161].Atr!.Value;
        decimal expected = shortSide ? 90m + distance : 110m - distance;
        Assert.Equal(market.Filters.ConservativePrice(side, ResearchFillRole.Stop, expected), trade.LastStop);
        Assert.NotEqual(Assert.Single(Cell(report, 4).Run.Trades).LastStop, trade.LastStop);
        Assert.Equal("gap-through-stop-open-reference", trade.Reason);
        Assert.Equal(0, Cell(report, 5).Run.Candidates);
        Assert.Equal(0, Cell(report, 6).Run.Candidates);
        Assert.Equal(0, Cell(Replay([market], hours: 1), 4).Run.Candidates);
    }

    [Fact]
    public void RejectedFirstConfirmationCannotRetryOnALaterValidShortBar()
    {
        var market = Market("A", true, veto: true);
        var context = PrizrakResearch.C45Frames(market.Setup, market.Higher);
        Assert.True(context[159].ShortPass);
        Assert.False(context[160].ShortPass);
        Assert.True(context[161].ShortPass && context[161].HighVolume);
        var report = Replay([market], hours: 3);
        Assert.Equal(1, Cell(report, 8).Run.Candidates);
        Assert.Equal(1, Cell(report, 4).Run.Candidates);
        Assert.Equal(0, Cell(report, 12).Run.Candidates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmationRequiresStrictBreakAndVolumeBeforeExpiryOrReplacement(bool shortSide)
    {
        var market = Market("A", shortSide);
        Direction side = shortSide ? Direction.Short : Direction.Long;
        decimal stop = shortSide ? 103m : 97m;
        var bars = market.Setup.Skip(159).Take(5).ToArray();
        var regimes = Enumerable.Repeat(new PrizrakCFrame(side, 1, 100m, 2m, true, true, null, null), 5).ToArray();
        var context = Enumerable.Repeat(new PrizrakC45Frame(null, null, true, false, false), 5).ToArray();
        int? Decide(int next = 5) => PrizrakComparison.C45Confirmation(bars, regimes, context,
            0, side, stop, next, Start.AddHours(5));
        Assert.Equal(1, Decide());
        Assert.Null(Decide(1));
        // Equal close at the first cut, no volume at the second, strict break at the third.
        bars[1] = Candle("A", Start, 102m, 104m, 100m, 103m, shortSide);
        context[2] = context[2] with { HighVolume = false };
        bars[3] = Candle("A", Start.AddHours(2), 103m, 105m, 98m, 104m, shortSide);
        bars[4] = Candle("A", Start.AddHours(3), 103m, 105m, 98m, 104m, shortSide);
        Assert.Equal(3, Decide());
        Assert.Null(Decide(3));
        context[3] = context[3] with { HighVolume = false };
        Assert.Null(Decide());
        context[3] = context[3] with { HighVolume = true };
        regimes[2] = regimes[2] with { Regime = null };
        Assert.Null(Decide());
        regimes[2] = regimes[1];
        bars[3] = Candle("A", Start.AddHours(2), 103m, 105m, 97m, 104m, shortSide);
        Assert.Null(Decide());
        bars[1] = Candle("A", Start, 102m, 104m, 100m, 104m, shortSide);
        Assert.Equal(1, Decide());
    }

    [Fact]
    public void SolCutoverRemainsRestrictedToTheAuditedTransition()
    {
        DateTimeOffset start = new(2022, 11, 10, 0, 0, 0, TimeSpan.Zero);
        var trade = Assert.Single(Cell(Replay([Transition("SOLUSDT")], hours: 1, start: start), -1).Run.Trades);
        Assert.True(trade.FundingEvents > 0);
        Assert.Throws<InvalidDataException>(() => Replay([Transition("ETHUSDT")], hours: 1, start: start));
        Assert.Throws<InvalidDataException>(() => Replay([Transition("SOLUSDT", true)], hours: 1, start: start));

        PrizrakMarket Transition(string symbol, bool gap = false)
        {
            var rows = Enumerable.Range(0, 49).Where(i => i != 1 && (!gap || i != 3)).Select(i =>
                ResearchFundingRateObservation.Create(symbol, start.AddHours(i * 2).ToUnixTimeMilliseconds(),
                    i == 0 ? 4 : 2, 0.001m));
            return Market(symbol, start: start, flat: true) with { Funding = new(symbol, new(["2022-11"]), new(rows)) };
        }
    }

    private static PrizrakC45Cell Cell(PrizrakC45Report report, int mask, string direction = "both") =>
        Assert.Single(report.Cells, c => c.Mask == mask && c.Direction == direction && c.Run.Stress == 1m);

    private static PrizrakC45Report Replay(PrizrakMarket[] markets, int hours = 2, bool deep = false,
        decimal[]? stresses = null, DateTimeOffset? start = null) =>
        PrizrakComparison.RunC45(markets, start ?? Start, (start ?? Start).AddHours(hours), Costs, Sizing,
            stresses ?? [1m], Guarded, deep, TestContext.Current.CancellationToken);

    private static PrizrakMarket Market(string symbol, bool shortSide = false, bool veto = false,
        DateTimeOffset? start = null, bool flat = false)
    {
        DateTimeOffset origin = (start ?? Start).AddHours(-160);
        ScreenerBar Hour(int i, decimal open, decimal high, decimal low, decimal close, decimal volume = 10m) =>
            Candle(symbol, origin.AddHours(i), open, high, low, close, shortSide, volume);
        var bars = Enumerable.Range(0, 272).Select(i => i < 160
            ? Hour(i, 100m, 101m, 99m, 100m) : Hour(i, 102m, 103m, 101m, 102m)).ToArray();
        bars[146] = Hour(146, 100m, 101m, 97m, 100m);
        bars[158] = Hour(158, 100m, 105m, 99.5m, 102m);
        bars[159] = Hour(159, 100m, 103m, 99.5m, 102m);
        if (!flat)
        {
            bars[160] = Hour(160, veto ? 104.25m : 102m, 104.5m, 98m, 104m, 20m);
            bars[161] = Hour(161, 104m, 112m, 102m, 110m, 30m);
            bars[162] = Hour(162, 90m, 92m, 89m, 90m);
        }
        var higher = Enumerable.Range(0, 68).Select(i => Candle(symbol, origin.AddHours(i * 4),
            100m + i, 101m + i, i == 10 ? 90m : 99m + i, 100m + i, shortSide, hours: 4)).ToArray();
        var funding = new ResearchFundingSeries(symbol, new(["2025-01"]), new(Enumerable.Range(0, 34).Select(i =>
            ResearchFundingRateObservation.Create(symbol, Start.AddHours(8 * i - 160).ToUnixTimeMilliseconds(), 8, 0.001m))));
        return new(symbol, bars, higher, funding, new(0.01m, 0.001m, 0.001m, 5m));
    }

    private static ScreenerBar Candle(string symbol, DateTimeOffset at, decimal open, decimal high, decimal low,
        decimal close, bool shortSide, decimal volume = 10m, int hours = 1)
    {
        if (shortSide) (open, high, low, close) = (200m - open, 200m - low, 200m - high, 200m - close);
        UtcTimestamp start = new(at), end = new(at.AddHours(hours));
        Bar bar = new($"{symbol}-{hours}-{at.Ticks}", new(symbol), end, start, end,
            new(open), new(high), new(low), new(close), new(volume));
        return new("fixture", bar, volume * close, end, end, at.Ticks);
    }
}
