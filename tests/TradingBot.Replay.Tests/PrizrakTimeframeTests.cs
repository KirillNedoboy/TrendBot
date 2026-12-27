using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakTimeframeTests
{
    private static readonly DateTimeOffset Start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(77);
    private static readonly ResearchExecutionCostProfile Costs = new("fixture", 2m, 5m, 1m,
        new(1m, 0.05m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);
    private static readonly DonchianFlowSignalPolicy Guarded = new(0.000001m, 13, 89, new(14, 1.25m, 2m, 0.25m));
    private static readonly ResearchSizingPolicy Sizing = new(10_000m, 0.005m, 5_000m);

    [Fact]
    public void IntrahourProtectionUsesHourlySlippageBeforeTheNextSetupClose()
    {
        var market = Market(false, earlyStop: true);
        var report = Replay(market);
        var cell = Assert.Single(report.Cells, c => c.Profile == "four" && c.Result.Mask == 13 && c.Result.Run.Stress == 1m);
        var trade = Assert.Single(cell.Result.Run.Trades);
        Assert.Equal(report.EndUtc.AddHours(-4), trade.EntryUtc);
        Assert.Equal(trade.EntryUtc.AddHours(2), trade.ExitUtc);
        Assert.Equal("intrabar-stop-price-reference-time-bounded-by-bar", trade.Reason);
        Assert.Equal(99m, trade.LastStop);
        decimal entryHourAtr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(market.Setup)[1460]!.Value;
        decimal stopFill = decimal.Floor((99m * (1m - 0.0002m) - 0.05m * entryHourAtr) * 100m) / 100m;
        Assert.Equal(stopFill, Assert.Single(trade.Legs).Fill);
    }

    [Fact]
    public void OriginalControlAndMatchedHourlyPortfolioReproduceC45WithIndependentEntryWindows()
    {
        PrizrakMarket market = Market(false);
        var report = Replay(market);
        Assert.Equal((Start.AddDays(60), End.AddHours(-384)), (report.StartUtc, report.EndUtc));
        Assert.Equal(73, report.Cells.Count);
        Assert.Equal(73, report.Cells.DistinctBy(c => (c.Profile, c.Result.Mask, c.Result.Run.Stress)).Count());
        Assert.All(report.Cells, cell =>
        {
            Assert.Equal("both", cell.Result.Direction);
            Assert.Equal(0.25m, cell.Result.OffsetAtr);
            Assert.Equal(cell.Profile is "hourly" or "parity" ? 1 : 4, cell.SetupHours);
            Assert.Equal(cell.Profile is "four" or "hold384" ? 4 : 1, cell.Result.LifetimeHours);
            Assert.Equal(cell.Profile == "hold384" ? 384 : 96, cell.HoldingHours);
            Assert.Equal((int)(cell.EndUtc - cell.StartUtc).TotalHours + cell.HoldingHours + 1,
                cell.Result.Run.HourlyEquity.Count);
            Assert.Equal(report.InitialEquity + cell.Result.Run.Net, cell.Result.Run.HourlyEquity[^1]);
        });
        var parity = Assert.Single(report.Cells, c => c.Profile == "parity");
        Assert.Equal((Start.AddDays(14), End.AddHours(-96)), (parity.StartUtc, parity.EndUtc));
        Assert.NotEmpty(parity.Result.Run.Trades);
        Assert.Contains(parity.Result.SignalUtc, at => at < report.StartUtc);
        foreach (string name in new[] { "parity", "hourly" })
        {
            var scenario = Assert.Single(report.Cells, c => c.Profile == name && c.Result.Mask == 13 && c.Result.Run.Stress == 1m);
            var reference = PrizrakComparison.RunC45([market], scenario.StartUtc, scenario.EndUtc, Costs, Sizing,
                [1m], Guarded, false, TestContext.Current.CancellationToken);
            var expected = Assert.Single(reference.Cells, c => c.Mask == 13 && c.Direction == "both");
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(scenario.Result));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThirdFourHourConfirmationRepricesAndLastHourlyFillGetsFullRunoff(bool shortSide)
    {
        PrizrakMarket market = Market(shortSide);
        var report = Replay(market);
        PrizrakC45Cell Cell(string name) =>
            Assert.Single(report.Cells, c => c.Profile == name && c.Result.Mask == 13 && c.Result.Run.Stress == 1m).Result;
        DateTimeOffset submitted = report.EndUtc.AddHours(-4);
        var daily = PrizrakResearch.DailyFromFourHour(market.Higher);
        var frame = PrizrakResearch.CFrames(market.Higher, daily)[364];
        decimal limit = decimal.Floor((104m - 0.25m * frame.Atr!.Value) * 100m) / 100m;
        Assert.Equal(1, Cell("ttl1").Run.Skipped["rejected-limit-unfilled"]);
        foreach (string profile in new[] { "four", "hold384" })
        {
            var cell = Cell(profile);
            int hold = profile == "four" ? 96 : 384;
            var trade = Assert.Single(cell.Run.Trades);
            Assert.Equal(submitted.AddHours(-12), Assert.Single(cell.SignalUtc));
            Assert.Equal(submitted, Assert.Single(cell.SubmittedUtc));
            Assert.Equal(shortSide ? 101m : 99m, trade.InitialStop);
            Assert.Equal(shortSide ? 200m - limit : limit, trade.EntryReference);
            Assert.Equal(submitted.AddHours(3), trade.EntryUtc);
            Assert.Equal(trade.EntryUtc.AddHours(hold), trade.ExitUtc);
            Assert.Equal("declared-time-exit-next-open", trade.Reason);
            Assert.Equal(hold / 8, trade.FundingEvents);
            decimal close = shortSide ? 96m : 104m;
            decimal funding = (shortSide ? -1 : 1) * trade.Quantity * close * 0.001m;
            Assert.Equal(trade.FundingEvents * funding, trade.Funding);
            Assert.Equal(Sizing.InitialEquityUsdt, cell.Run.HourlyEquity[23]);
            Assert.Equal(Sizing.InitialEquityUsdt - trade.EntryNotional * 0.0002m - funding
                + trade.Quantity * (104m - limit), cell.Run.HourlyEquity[24]);
        }
    }

    [Fact]
    public void FourthHourFillCanRatchetAtThatSetupCloseAndGapOutAtTheNextOpen()
    {
        var market = Market(false, lateRatchet: true);
        var report = Replay(market);
        var cell = Assert.Single(report.Cells, c => c.Profile == "four" && c.Result.Mask == 13 && c.Result.Run.Stress == 1m);
        var trade = Assert.Single(cell.Result.Run.Trades);
        Assert.Equal(report.EndUtc.AddHours(-1), trade.EntryUtc);
        Assert.Equal(report.EndUtc, trade.ExitUtc);
        Assert.Equal("gap-through-stop-open-reference", trade.Reason);
        var daily = PrizrakResearch.DailyFromFourHour(market.Higher);
        var frame = PrizrakResearch.CFrames(market.Higher, daily)[365];
        decimal expected = market.Filters.ConservativePrice(Direction.Long, ResearchFillRole.Stop, 110m - 2.5m * frame.Atr!.Value);
        Assert.Equal(expected, trade.LastStop);
        Assert.Equal(100m, Assert.Single(trade.Legs).Reference);
    }

    [Fact]
    public void MissingFinalHourlyOpenOrIncompleteFourHourArchiveRejectsTheStudy()
    {
        var market = Market(false);
        Assert.Throws<InvalidDataException>(() => Replay(market with { Setup = market.Setup.SkipLast(1).ToArray() }));
        Assert.Throws<InvalidDataException>(() => Replay(market with { Higher = market.Higher.SkipLast(1).ToArray() }));
    }

    private static PrizrakTimeframeReport Replay(PrizrakMarket market) =>
        PrizrakComparison.RunTimeframes([market], Start, End, Costs, Sizing, [1m, 1.5m, 2m],
            Guarded, TestContext.Current.CancellationToken);

    private static PrizrakMarket Market(bool shortSide, bool earlyStop = false, bool lateRatchet = false)
    {
        ScreenerBar Candle(int index, int hours, decimal open, decimal high, decimal low, decimal close, decimal volume = 10m)
        {
            if (shortSide) (open, high, low, close) = (200m - open, 200m - low, 200m - high, 200m - close);
            UtcTimestamp start = new(Start.AddHours(index * hours)), end = new(start.Value.AddHours(hours));
            Bar bar = new($"fixture-{hours}-{index}", new("A"), end, start, end,
                new(open), new(high), new(low), new(close), new(volume));
            return new("fixture", bar, volume * close, end, end, index + 1);
        }

        ScreenerBar Base(int i, int hours)
        {
            decimal price = Math.Min(100m, 80m + i * hours / 24);
            return Candle(i, hours, price, price + 1m, i * hours == 240 ? 70m : price - 1m, price);
        }
        var setup = Enumerable.Range(0, 77 * 6).Select(i => i < 362 ? Base(i, 4)
            : i < 365 ? Candle(i, 4, 102m, 103m, 101m, 102m) : Candle(i, 4, 104m, 105m, 103m, 104m)).ToArray();
        setup[348] = Candle(348, 4, 100m, 101m, 97m, 100m);
        setup[360] = Candle(360, 4, 100m, 105m, 99.5m, 102m);
        setup[361] = Candle(361, 4, 100m, 103m, 99.5m, 102m);
        setup[364] = Candle(364, 4, 102m, 104.5m, 98m, 104m, 20m);
        var hourly = Enumerable.Range(0, 77 * 24).Select(i => i < 1460 ? Base(i, 1)
            : Candle(i, 1, 104m, 105m, i < 1463 ? 103.9m : 103m, 104m)).ToArray();
        hourly[798] = Candle(798, 1, 100m, 105m, 99.5m, 102m);
        hourly[799] = Candle(799, 1, 100m, 103m, 99.5m, 102m);
        hourly[800] = Candle(800, 1, 102m, 104.5m, 99.5m, 104m, 20m);
        hourly[801] = Candle(801, 1, 104m, 105m, 102m, 104m);
        if (earlyStop)
        {
            hourly[1460] = Candle(1460, 1, 104m, 112m, 103m, 111m);
            hourly[1461] = Candle(1461, 1, 111m, 112m, 98m, 104m);
            setup[365] = Candle(365, 4, 104m, 112m, 98m, 104m);
        }
        if (lateRatchet)
        {
            hourly[1463] = Candle(1463, 1, 104m, 112m, 103m, 110m);
            hourly[1464] = Candle(1464, 1, 100m, 105m, 100m, 104m);
            setup[365] = Candle(365, 4, 104m, 112m, 103m, 110m);
        }
        var funding = new ResearchFundingSeries("A", new(["2025-01", "2025-02", "2025-03"]),
            new(Enumerable.Range(0, 77 * 3).Select(i =>
                ResearchFundingRateObservation.Create("A", Start.AddHours(i * 8).ToUnixTimeMilliseconds(), 8, 0.001m))));
        return new("A", hourly, setup, funding, new(0.01m, 0.001m, 0.001m, 5m));
    }
}
