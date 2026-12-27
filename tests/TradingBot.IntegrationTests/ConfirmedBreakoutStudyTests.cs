using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class ConfirmedBreakoutStudyTests
{
    [Fact]
    public void ArchiveAveragesReproduceOriginalContextAtEveryCutIncludingWarmupAndReversals()
    {
        var config = PrizrakStudyCommand.ReadBreakoutControl().Features;
        var start = DateTimeOffset.UnixEpoch;
        var one = Enumerable.Range(0, 4 * 80).Select(i =>
        {
            decimal price = 100m + ((i * 7) % 23) + Math.Abs(i - 150) / 3m;
            UtcTimestamp open = new(start.AddHours(i)), close = new(start.AddHours(i + 1));
            Bar bar = new($"bar-{i}", new("BTCUSDT"), close, open, close, new(price), new(price + 1),
                new(price - 1), new(price), new(10));
            return new ScreenerBar("fixture", bar, price * 10, close, close, 2 * i + 2);
        }).ToArray();
        var four = ConfirmedBreakoutStrategy.AggregateFourHour(one).Select(bar =>
            new ScreenerBar("fixture", bar.Bar, bar.QuoteVolume, bar.CloseTime, bar.CloseTime, bar.StableSequence - 1)).ToArray();
        HashSet<PriceContextHtfRegime> regimes = [];
        foreach (var candle in four)
        {
            CausalEventCursor cut = new(candle.CloseTime, candle.StableSequence + 1);
            PriceContextFeatureInput input = new("fixture", new("BTCUSDT"), "1h", new(start),
                one.Where(b => b.IsEligible(cut)), "4h", new(start), four.Where(b => b.IsEligible(cut)), []);
            var original = PriceContextFeatureCalculator.Calculate(input, cut, config);
            var archive = PriceContextFeatureCalculator.CalculateArchiveHtf(input, cut, config);
            Assert.Equal(original.HtfContext, archive);
            if (archive.ConfirmedRegime is { } regime) regimes.Add(regime);
        }
        Assert.Contains(PriceContextHtfRegime.Bull, regimes);
        Assert.Contains(PriceContextHtfRegime.Bear, regimes);
    }

    [Fact]
    public void CompressionSweepMatchesFullDetectorAndRetainsUnknownVetoes()
    {
        var policy = PrizrakStudyCommand.ReadBreakoutControl();
        DateTimeOffset start = DateTimeOffset.UnixEpoch;
        var one = Enumerable.Range(0, 480).Select(i =>
        {
            int phase = i % 120;
            decimal price = 150m + i / 12m + (phase == 119 ? 6m : 0m);
            decimal width = phase < 30 ? 5m : phase == 119 ? 4m : 1m;
            if (i >= 120 && phase < 30) price += (i / 4 % 4) * 2m;
            UtcTimestamp open = new(start.AddHours(i)), close = new(start.AddHours(i + 1));
            Bar bar = new($"bar-{i}", new("BTCUSDT"), close, open, close, new(price), new(price + width),
                new(price - width), new(price), new(10));
            return new ScreenerBar("fixture", bar, price * 10, close, close, 2 * i + 2);
        }).ToArray();
        var four = ConfirmedBreakoutStrategy.AggregateFourHour(one).Select(bar =>
            new ScreenerBar("fixture", bar.Bar, bar.QuoteVolume, bar.CloseTime, bar.CloseTime, bar.StableSequence - 1)).ToArray();
        var actual = SignalResearchStrategyEvaluator.FindCompressionCuts(one, four, policy.Features, policy.Research,
            policy.Levels, start.AddHours(100), start.AddHours(481), TestContext.Current.CancellationToken);
        Assert.Contains(actual, item => item.UnknownReason == "compression-htf-context-unavailable" && item.Stop is null);
        Assert.Contains(actual, item => item.Stop > 0 && item.UnknownReason is null);
        foreach (int i in new[] { 118, 119, 239, 359, 479 })
        {
            PriceContextFeatureInput input = new("fixture", new("BTCUSDT"), "1h", new(start), one.Take(i + 1),
                "4h", new(start), four.Take((i + 1) / 4), []);
            var context = PriceContextFeatureCalculator.Calculate(input, new(one[i].CloseTime, one[i].StableSequence), policy.Features);
            var expected = SignalResearchStrategyEvaluator.Evaluate(context, policy.Research);
            var signal = actual.SingleOrDefault(item => item.Index == i);
            if (expected.UnknownReasons.Count != 0)
                Assert.Equal(Assert.Single(expected.UnknownReasons), signal?.UnknownReason);
            else if (expected.Candidates.Count == 0)
                Assert.Null(signal);
            else
            {
                var candidate = Assert.Single(expected.Candidates);
                Assert.Equal(candidate.Direction, signal?.Side);
                var levels = SignalPriceLevelEvaluator.Evaluate(context, one[i], candidate.Family, candidate.Direction, policy.Levels);
                Assert.Equal(levels.StopLoss, signal?.Stop);
            }
        }
    }

    [Fact]
    public async Task RejectsUnplannedOverridesAndExternalDelivery()
    {
        string[] args = ["signal-only", "confirmed-breakout-study", "--input", "archive", "--output", "new"];
        foreach (string flag in new[] { "--telegram", "--period", "--mode" })
        {
            int result = await SignalOnlyCommand.RunAsync([.. args, flag, "other"], TextWriter.Null, TextWriter.Null,
                TestContext.Current.CancellationToken);
            Assert.Equal(2, result);
        }
    }

    [Fact]
    public void FixedControlAndWindowsMatchTheProtocol()
    {
        var compression = PrizrakStudyCommand.ReadBreakoutControl();
        Assert.Equal(12, compression.Research.Compression!.BoxBreakoutBars);
        Assert.True(compression.Research.Compression.RequireHtfTrendAlignment);
        var period = PrizrakStudyCommand.C45Period("full")!;
        using var doc = JsonDocument.Parse(PrizrakStudyCommand.AddBreakoutProtocol("{}", period, compression));
        var root = doc.RootElement;
        Assert.True(root.GetProperty("previouslyViewed").GetBoolean());
        Assert.False(root.GetProperty("promotionAllowed").GetBoolean());
        Assert.Equal(54, root.GetProperty("matrix").GetProperty("expectedCells").GetInt32());
        var windows = PrizrakComparison.BreakoutWindows;
        Assert.Equal(windows[0].EndUtc.AddHours(96), windows[1].StartUtc);
        Assert.Equal(windows[0].StartUtc, windows[2].StartUtc);
        Assert.Equal(windows[1].EndUtc, windows[2].EndUtc);
    }

    [Fact]
    public void MatrixChecksUniqueCellsDecisionTimesAndIdenticalCandidateCountsAcrossCosts()
    {
        var period = PrizrakStudyCommand.C45Period("full")!;
        List<ConfirmedBreakoutCell> cells = [];
        foreach (var w in PrizrakComparison.BreakoutWindows)
        {
            var marks = Enumerable.Repeat(10_000m, (int)(w.EndUtc - w.StartUtc).TotalHours + 97).ToArray();
            foreach (string name in new[] { "Expansion", "Continuation", "Retest", "Donchian", "Compression", "C134" })
            {
                foreach (decimal stress in new[] { 1m, 1.5m, 2m })
                {
                    PrizrakRun run = new(name == "C134" ? "C" : name, name == "Donchian" ? "native" : "common", stress,
                        1, new Dictionary<string, int> { ["symbol-busy"] = 1 }, [], marks, 0, 0, 0, 0, 0, 0, 0,
                        null, null, 0, 0, null);
                    cells.Add(new(w.Name, name, w.StartUtc, w.EndUtc, [], run));
                }
            }
        }
        ConfirmedBreakoutReport report = new(10_000m, ["BNBUSDT", "BTCUSDT", "ETHUSDT", "SOLUSDT", "XRPUSDT"], cells);
        PrizrakStudyCommand.RequireBreakouts(report, period);
        Assert.Equal(55, PrizrakStudyCommand.Summary(report).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        var original = cells[0];
        Reject(cells[1]);
        Reject(original with { Run = original.Run with { Candidates = 0, Skipped = new Dictionary<string, int>() } });
        Reject(original with { Run = original.Run with { HourlyEquity = [] } });
        DateTimeOffset at = original.StartUtc.AddHours(1);
        PrizrakTrade trade = new("BTCUSDT", "Long", at, at.AddHours(1), 1, 100, 100, 100, 90, 90, null, 0, 0,
            0, 0, 0, 0, 0, false, "fixture", []);
        Reject(original with
        {
            Run = original.Run with { Trades = [trade], Skipped = new Dictionary<string, int>() },
            SubmittedUtc = [at]
        });
        void Reject(ConfirmedBreakoutCell invalid)
        {
            cells[0] = invalid;
            Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireBreakouts(report, period));
            cells[0] = original;
        }
    }
}
