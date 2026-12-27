using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class ProposalHistoricalDetectorTests
{
    private static readonly DateTimeOffset Origin = new(2023, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResearchSymbolFilters Declared = new(.25m, .01m, .01m, 1m);

    [Fact]
    public void FailedUpperWickTradesShortWithFrozenMidpointAndOneTickBeyondActualExtreme()
    {
        var bars = Bars(60);
        var c = Assert.Single(Run(bars, 56), x => x.Variant == "failed-breakout-reversal-candidate" && x.CloseUtc == Origin.AddHours(56) && x.Stage == "Candidate");
        Assert.Equal(Direction.Short, c.Side);
        Assert.Equal(112.25m, c.Order!.Stop);
        Assert.Equal(100m, c.Order.Target);
        Assert.Equal(EconomicExitManagement.Fixed, c.Order.Exit);
        Assert.Equal(104m, c.Order.ReferenceEntry);
        Assert.DoesNotContain(Run(bars, 56), x => x.Stage == "Candidate" && x.CloseUtc == Origin.AddHours(58));
        var future = Bars(65);
        Assert.Equal(c, Assert.Single(Run(future, 56), x => x.Variant == c.Variant && x.Stage == "Candidate"
            && x.CloseUtc == c.CloseUtc));
    }

    [Fact]
    public void AcceptedCloseAndDoubleWickCannotBeTurnedIntoTheSameCandidate()
    {
        var rows = Run(Bars(60), 56);
        var candidate = Assert.Single(rows, x => x.Variant == "accepted-close-breakout" && x.Stage == "Candidate");
        Assert.Equal(Origin.AddHours(57), candidate.CloseUtc);
        Assert.Equal(Direction.Long, candidate.Order!.Direction);
        Assert.Equal(90m, candidate.Order.Stop);
        Assert.Equal(EconomicExitManagement.Trailing21, candidate.Order.Exit);
        Assert.Null(candidate.Order.Target);
        Assert.DoesNotContain(rows, r => r.Stage == "Candidate" && r.CloseUtc == Origin.AddHours(58));
        Assert.Contains(rows, r => r.Variant == "T019-Compression" && r.Stage == "Unavailable");
        Assert.Contains(rows, r => r.Variant == "Retest-Startup-v1" && r.Stage == "Unavailable");
        Assert.Contains(rows, r => r.Variant == "T019-C134" && r.Stage == "Unavailable");
    }

    [Fact]
    public void UnattestedTickIsNotBorrowedFromASnapshotOrASecondSource()
    {
        var bars = Bars(60);
        var strict = StrategyProposalSignalScanner.HistoricalCuts(bars, Origin.AddHours(56),
            Origin.AddHours(60), Declared, token: TestContext.Current.CancellationToken).ToArray();
        var missing = Assert.Single(strict, x => x.Variant == "failed-breakout-reversal-candidate" && x.Stage == "Candidate");
        Assert.Null(missing.Order);
        Assert.Contains("tick-metadata-unavailable", missing.Reason, StringComparison.Ordinal);
        var b = bars[54];
        bars[54] = new ScreenerBar("other", b.Bar, b.QuoteVolume, b.CloseTime, b.CloseTime, b.StableSequence);
        Assert.Throws<InvalidDataException>(() => Run(bars, 56));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThreeCompressionOrdersBindToOneUndirectedFrozenAnchorAtThreeDifferentCloses(bool rolling)
    {
        var bars = Enumerable.Range(0, 128).Select(i =>
        {
            var (o, h, l, c, v) = i switch
            {
                120 => (100m, 101m, 99m, 100m, 10m),
                121 => (100m, 111m, 98m, 108m, 10m),
                122 => (108m, 112m, 104m, 109m, 10m),
                123 => (109m, 116m, 107m, 114m, 60m),
                124 or 125 => (114m, 116m, 113m, 115m, 10m),
                126 => (115m, 116m, 37m, 40m, 10m),
                _ => (100m, 105m, 95m, 100m, 10m)
            };
            var a = new UtcTimestamp(Origin.AddHours(i)); var e = new UtcTimestamp(Origin.AddHours(i + 1));
            var bar = new Bar($"box-{i}", new("BTCUSDT"), e, a, e, new(o), new(h), new(l), new(c), new(v));
            return new ScreenerBar("synthetic-box", bar, v * c, e, e, i + 1);
        }).ToArray();
        var rows = StrategyProposalSignalScanner.HistoricalCuts(bars, Origin.AddHours(120), Origin.AddHours(129),
            Declared, declaredFilterScenario: true, rollingCompression: rolling, token: TestContext.Current.CancellationToken).Where(x => x.Family == "Compression" && x.Variant.StartsWith("fixed-box-", StringComparison.Ordinal)).ToArray();
        var setups = rows.Where(x => x.Stage == "Setup" && x.CloseUtc == Origin.AddHours(121)).ToArray();
        Assert.Equal(3, setups.Length);
        string? anchor = Assert.Single(setups.Select(x => x.OpportunityId).Distinct());
        Assert.All(setups, x => Assert.Null(x.Side));
        var candidates = rows.Where(x => x.Stage == "Candidate" && x.OpportunityId == anchor).ToArray();
        Assert.Equal(3, candidates.Length);
        var expected = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["fixed-box-breakout"] = 122,
            ["fixed-box-first-retest"] = 123,
            ["fixed-box-price-volume-retest"] = 124
        };
        var executable = bars.Select(b => new EconomicBarObservation(b.Bar.EventId, b.InstrumentId, b.Bar.OpenTime,
            b.CloseTime, b.ClosedValueAvailableAt, b.StableSequence, b.Bar.Open, b.Bar.High, b.Bar.Low, b.Bar.Close)).ToArray();
        var costs = new EconomicReplayPolicy("synthetic-box", "native", "test", new(10_000m, "USDT"), new(5_000m, "USDT"),
            1, new(10_000m, "USDT"), new(10_000m, "USDT"), new(new(.25m), new(.01m), new(.01m), new(1m, "USDT")),
            new("scenario", EconomicSpreadSource.ScenarioAssumption, .1m, .05m, .0002m, .0005m),
            new(EconomicFundingMode.RequireObserved, new(Origin), bars[^1].CloseTime), EconomicSameTimestampOrdering.ExitsBeforeEntries);
        foreach (var x in candidates)
        {
            Assert.Equal(Origin.AddHours(expected[x.Variant]), x.CloseUtc);
            var order = Assert.IsType<ProposalHistoricalOrder>(x.Order);
            Assert.Equal(x.CloseUtc, order.DecisionTime.Value);
            Assert.True(order.Stop > 0m && order.Stop < order.ReferenceEntry);
            Assert.Equal(EconomicExitManagement.Trailing21, order.Exit);
            Assert.Null(order.LimitPrice);
            var result = ProposalHistoricalEconomics.Evaluate(order, executable, costs, 50m, []);
            Assert.Equal("Closed", result.Disposition);
            var trade = Assert.IsType<ModeledEconomicPositionResult>(result.Position);
            Assert.True(trade.EnteredAt!.Value > order.DecisionTime.Value);
            Assert.True(trade.ExitedAt!.Value >= trade.EnteredAt.Value);
            Assert.Equal(trade.GrossPnl - trade.Costs.Total, trade.ModeledNet.Amount);
            Assert.NotNull(result.NetR);
        }
    }
    private static StrategyProposalSignalScanner.HistoricalCut[] Run(ScreenerBar[] h, int startHour) =>
        StrategyProposalSignalScanner.HistoricalCuts(h, Origin.AddHours(startHour), h[^1].CloseTime.Value.AddHours(1),
            Declared, declaredFilterScenario: true, token: TestContext.Current.CancellationToken).ToArray();

    private static ScreenerBar[] Bars(int count) => Enumerable.Range(0, count).Select(i =>
    {
        decimal high = i switch { 55 => 112m, 56 => 116m, 57 => 120m, _ => 110m };
        decimal close = i switch { 55 => 104m, 56 => 113m, _ => 100m };
        var openUtc = new UtcTimestamp(Origin.AddHours(i)); var endUtc = new UtcTimestamp(Origin.AddHours(i + 1));
        var candle = new Bar($"test-{i}", new("BTCUSDT"), endUtc, openUtc, endUtc, new(100m),
            new(high), new(i == 57 ? 80m : 90m), new(close), new(1m));
        return new ScreenerBar("synthetic-reference", candle, close, endUtc, endUtc, i + 1);
    }).ToArray();
}
